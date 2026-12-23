(() => {
  const loginView = document.getElementById("login-view");
  const dashboardView = document.getElementById("dashboard-view");
  const loginForm = document.getElementById("login-form");
  const totpInput = document.getElementById("totp-input");
  const loginError = document.getElementById("login-error");
  const loginBtn = document.getElementById("login-btn");

  const serviceBadge = document.getElementById("service-badge");
  const topSessionCount = document.getElementById("top-session-count");
  const pairToggle = document.getElementById("pair-toggle");
  const pairToggleText = document.getElementById("pair-toggle-text");
  const logoutBtn = document.getElementById("logout-btn");

  const relayRate = document.getElementById("relay-rate");
  const relayTotal = document.getElementById("relay-total");
  const bwKbps = document.getElementById("bw-kbps");
  const fileShare = document.getElementById("file-share");
  const saveBwBtn = document.getElementById("save-bw-btn");

  const banWindow = document.getElementById("ban-window");
  const banMax = document.getElementById("ban-max");
  const banMinutes = document.getElementById("ban-minutes");
  const saveBanBtn = document.getElementById("save-ban-btn");
  const logFilter = document.getElementById("log-filter");

  let sse = null;
  let lastSnapshot = null;
  let initializedInputs = false;

  function formatBytes(bytes) {
    if (bytes < 1024) return `${bytes} B`;
    if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
    if (bytes < 1024 * 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
    return `${(bytes / (1024 * 1024 * 1024)).toFixed(2)} GB`;
  }

  function formatDuration(sec) {
    sec = Math.max(0, Math.floor(sec));
    const m = Math.floor(sec / 60);
    const s = sec % 60;
    return `${String(m).padStart(2, "0")}:${String(s).padStart(2, "0")}`;
  }

  function showLogin(msg = "") {
    if (sse) {
      sse.close();
      sse = null;
    }
    dashboardView.classList.add("hidden");
    loginView.classList.remove("hidden");
    if (msg) {
      loginError.textContent = msg;
      loginError.classList.remove("hidden");
    } else {
      loginError.classList.add("hidden");
    }
  }

  function showDashboard() {
    loginView.classList.add("hidden");
    dashboardView.classList.remove("hidden");
    connectEvents();
  }

  function connectEvents() {
    if (sse) sse.close();
    sse = new EventSource("/api/admin/events");
    sse.onmessage = (ev) => {
      const snap = JSON.parse(ev.data);
      render(snap);
    };
    sse.onerror = () => {
      serviceBadge.textContent = "▲ 连接中断";
      serviceBadge.className = "badge badge-warn";
    };
  }

  function render(s) {
    lastSnapshot = s;
    const nowSec = s.serverTimeUnixSeconds;

    serviceBadge.textContent = s.allowNewPairCodes ? "● 运行中" : "▲ 已暂停新码";
    serviceBadge.className = s.allowNewPairCodes ? "badge badge-ok" : "badge badge-warn";
    pairToggle.checked = s.allowNewPairCodes;
    pairToggleText.textContent = s.allowNewPairCodes ? "允许生成新配对码" : "已暂停新配对码";

    topSessionCount.textContent = String(s.activeSessionCount);
    relayRate.textContent = `${formatBytes(s.relayBytesPerSecond)}/s`;
    relayTotal.textContent = formatBytes(s.totalBytesRelayed);

    if (!initializedInputs) {
      initializedInputs = true;
      bwKbps.value = s.globalBandwidthKbps;
      fileShare.value = s.fileMinSharePercent;
      banWindow.value = s.banWindowSeconds;
      banMax.value = s.banMaxFailures;
      banMinutes.value = s.banDefaultMinutes;
    }

    renderSessions(s.sessions, nowSec);
    renderPairs(s.pairCodes, nowSec);
    renderBans(s.bans, nowSec);
    renderLogs(s.logs);
  }

  function renderSessions(items, nowSec) {
    document.getElementById("session-count-label").textContent = `${items.length} 个`;
    const empty = document.getElementById("sessions-empty");
    const table = document.getElementById("sessions-table");
    const tbody = table.querySelector("tbody");
    tbody.innerHTML = "";
    if (!items.length) {
      empty.classList.remove("hidden");
      table.classList.add("hidden");
      return;
    }
    empty.classList.add("hidden");
    table.classList.remove("hidden");
    for (const item of items) {
      const tr = document.createElement("tr");
      const age = nowSec - Math.floor(new Date(item.createdAt).getTime() / 1000);
      tr.innerHTML = `
        <td class="mono">${item.sessionId}</td>
        <td class="mono">${item.callerIpKey}</td>
        <td class="mono">${item.calleeIpKey}</td>
        <td class="tabular">${formatDuration(age)}</td>
        <td class="tabular">${formatBytes(item.bytesRelayed)}</td>
        <td class="tabular">${item.activeDataChannels}</td>
        <td><button type="button" class="btn btn-danger" data-disconnect="${item.sessionId}">强制断开</button></td>
      `;
      tr.querySelector("button").addEventListener("click", async () => {
        const res = await fetch(`/api/admin/sessions/${encodeURIComponent(item.sessionId)}/disconnect`, { method: "POST" });
        if (res.ok) render(await res.json());
      });
      tbody.appendChild(tr);
    }
  }

  function renderPairs(items, nowSec) {
    document.getElementById("pair-count-label").textContent = `${items.length} 个`;
    const empty = document.getElementById("pairs-empty");
    const table = document.getElementById("pairs-table");
    const tbody = table.querySelector("tbody");
    tbody.innerHTML = "";
    if (!items.length) {
      empty.classList.remove("hidden");
      table.classList.add("hidden");
      return;
    }
    empty.classList.add("hidden");
    table.classList.remove("hidden");
    for (const item of items) {
      const tr = document.createElement("tr");
      const rem = Math.floor(new Date(item.expiresAt).getTime() / 1000) - nowSec;
      tr.innerHTML = `
        <td class="mono">${item.code}</td>
        <td class="mono">${item.hostIpKey}</td>
        <td>${item.hostName}</td>
        <td class="tabular">${formatDuration(rem)}</td>
        <td class="tabular">${item.attempts}</td>
        <td>${item.inUse ? "使用中" : "等待接入"}</td>
        <td><button type="button" class="btn btn-danger">作废</button></td>
      `;
      tr.querySelector("button").addEventListener("click", async () => {
        const res = await fetch(`/api/admin/pair-codes/${encodeURIComponent(item.code)}/revoke`, { method: "POST" });
        if (res.ok) render(await res.json());
      });
      tbody.appendChild(tr);
    }
  }

  function renderBans(items, nowSec) {
    document.getElementById("ban-count-label").textContent = `${items.length} 个`;
    const empty = document.getElementById("bans-empty");
    const table = document.getElementById("bans-table");
    const tbody = table.querySelector("tbody");
    tbody.innerHTML = "";
    if (!items.length) {
      empty.classList.remove("hidden");
      table.classList.add("hidden");
      return;
    }
    empty.classList.add("hidden");
    table.classList.remove("hidden");
    for (const item of items) {
      const tr = document.createElement("tr");
      const rem = Math.floor(new Date(item.expiresAt).getTime() / 1000) - nowSec;
      tr.innerHTML = `
        <td class="mono">${item.key}</td>
        <td>${item.reason}</td>
        <td class="tabular">${item.failureCount}</td>
        <td class="tabular">${formatDuration(rem)}</td>
        <td><button type="button" class="btn btn-outline">解封</button></td>
      `;
      tr.querySelector("button").addEventListener("click", async () => {
        const res = await fetch(`/api/admin/bans/unban?key=${encodeURIComponent(item.key)}`, { method: "POST" });
        if (res.ok) render(await res.json());
      });
      tbody.appendChild(tr);
    }
  }

  function renderLogs(items) {
    const filter = logFilter.value;
    const filtered = filter === "all" ? items : items.filter(e => e.category === filter);
    const empty = document.getElementById("logs-empty");
    const table = document.getElementById("logs-table");
    const tbody = table.querySelector("tbody");
    tbody.innerHTML = "";
    if (!filtered.length) {
      empty.classList.remove("hidden");
      table.classList.add("hidden");
      return;
    }
    empty.classList.add("hidden");
    table.classList.remove("hidden");
    for (const e of filtered.slice(0, 80)) {
      const tr = document.createElement("tr");
      const t = new Date(e.timestamp).toLocaleTimeString("zh-CN", { hour12: false });
      tr.innerHTML = `
        <td class="mono muted">${t}</td>
        <td>${e.category}</td>
        <td class="mono muted">${e.sourceKey || "-"}</td>
        <td>${e.message}</td>
      `;
      tbody.appendChild(tr);
    }
  }

  loginForm.addEventListener("submit", async (e) => {
    e.preventDefault();
    const code = totpInput.value.replace(/\s+/g, "");
    if (!code) return;
    loginBtn.disabled = true;
    loginError.classList.add("hidden");
    try {
      const res = await fetch("/api/admin/login", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ code })
      });
      if (res.status === 429) {
        loginError.textContent = "验证失败次数过多，请稍后再试";
        loginError.classList.remove("hidden");
      } else if (!res.ok) {
        loginError.textContent = "动态口令无效或已过期";
        loginError.classList.remove("hidden");
      } else {
        totpInput.value = "";
        showDashboard();
      }
    } finally {
      loginBtn.disabled = false;
    }
  });

  pairToggle.addEventListener("change", async () => {
    const res = await fetch("/api/admin/pair-toggle", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ allowNewPairCodes: pairToggle.checked })
    });
    if (res.ok) render(await res.json());
  });

  saveBwBtn.addEventListener("click", async () => {
    const res = await fetch("/api/admin/bandwidth", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        globalBandwidthKbps: parseInt(bwKbps.value, 10) || 16000,
        fileMinSharePercent: parseInt(fileShare.value, 10) || 15
      })
    });
    if (res.ok) render(await res.json());
  });

  saveBanBtn.addEventListener("click", async () => {
    const res = await fetch("/api/admin/ban-policy", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        windowSeconds: parseInt(banWindow.value, 10) || 60,
        maxFailures: parseInt(banMax.value, 10) || 5,
        defaultBanMinutes: parseInt(banMinutes.value, 10) || 15
      })
    });
    if (res.ok) render(await res.json());
  });

  logoutBtn.addEventListener("click", async () => {
    await fetch("/api/admin/logout", { method: "POST" });
    showLogin();
  });

  logFilter.addEventListener("change", () => {
    if (lastSnapshot) renderLogs(lastSnapshot.logs);
  });

  fetch("/api/admin/me").then(res => {
    if (res.ok) showDashboard();
    else showLogin();
  }).catch(() => showLogin());
})();
