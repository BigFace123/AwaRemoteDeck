#!/usr/bin/env bash
set -euo pipefail

CONTAINER="${CONTAINER:-remotedeck-relay}"
IMAGE="${IMAGE:-ghcr:bigface123/remotedeck-relayserver:latest}"
HEALTH_URL="${HEALTH_URL:-http://127.0.0.1:9444/healthz}"
LOCK_FILE="${LOCK_FILE:-/run/lock/update-remotedeck-relay.lock}"

exec 9>"${LOCK_FILE}"
if ! flock -n 9; then
  echo "[remotedeck-update] Another update is already running; exiting."
  exit 0
fi

get_remote_fp() {
  incus image info "${IMAGE}" | awk '/^Fingerprint:/ {print $2; exit}'
}

get_current_fp() {
  incus config get "${CONTAINER}" volatile.base_image 2>/dev/null || true
}

REMOTE_FP="$(get_remote_fp)"
CURRENT_FP="$(get_current_fp)"

if [[ -z "${REMOTE_FP}" ]]; then
  echo "[remotedeck-update] Failed to read remote fingerprint for ${IMAGE}" >&2
  exit 1
fi

if [[ "${REMOTE_FP}" == "${CURRENT_FP}" ]]; then
  echo "[remotedeck-update] Up to date (${CURRENT_FP})."
  exit 0
fi

echo "[remotedeck-update] Update detected: ${CURRENT_FP:-none} -> ${REMOTE_FP}"

if [[ -n "${CURRENT_FP}" ]]; then
  incus image refresh "${CURRENT_FP}" || true
fi

incus rebuild "${IMAGE}" "${CONTAINER}" --force

NEW_FP="$(get_current_fp)"
echo "[remotedeck-update] Rebuilt ${CONTAINER}; volatile.base_image=${NEW_FP}"

for i in $(seq 1 20); do
  if curl -fsS --max-time 2 "${HEALTH_URL}" >/dev/null 2>&1; then
    echo "[remotedeck-update] Health check OK (${HEALTH_URL})."
    exit 0
  fi
  sleep 1
done

echo "[remotedeck-update] Health check FAILED after 20s: ${HEALTH_URL}" >&2
incus console --show-log "${CONTAINER}" || true
exit 1
