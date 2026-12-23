# AwaRemoteDeck 发布与 Incus 部署手册

> 说明：本文中 `<仓库根目录>` 代表你本地克隆或存放仓库的目录；示例中的 `wss://relay.example.com:9443`、`<LUCKY_IP>` 与 `<CONTAINER_IP>` 均为占位符，请按实际环境替换。

---

## 1. 推送到 GitHub 公开仓库

首次推送前先审阅工作区，确保不含 `server.json`、`totp-setup.*`、`docs/awaui-*.md`、`PUBLISH_TASK.md` 与构建产物：

```bash
cd <仓库根目录>
git init
git branch -M main
git remote add origin https://github.com/BigFace123/AwaRemoteDeck.git
git status
git add .
git commit -m "chore: initial commit with relayserver and publish pipeline"
git push -u origin main
```

---

## 2. GitHub 网页端一次性设置

1. 打开仓库 `Settings → Actions → General → Workflow permissions`，选择 **`Read and write permissions`** 并保存。
2. 等待首次 `relayserver-ghcr.yml` 运行成功后，进入 GitHub Packages 页面找到 **`remotedeck-relayserver`**：
   - 确认已关联仓库 `BigFace123/AwaRemoteDeck`；
   - 在 `Package settings → Change visibility` 中将其切换为 **`Public`**。

---

## 3. 正式发版与私有朋友包构建

### 3.1 公开正式发版

打 `v*` tag 并推送，会同时触发客户端三端 Release（`win-x64` / `osx-arm64` / `linux-x64` + `SHA256SUMS.txt`）以及 GHCR 镜像（`<version>` 与 `<major>.<minor>` 标签）：

```bash
git tag v0.1.0
git push origin v0.1.0
```

### 3.2 本机打包内置默认中继地址的朋友包

> 请勿将真实中继域名写入仓库或公开 Release workflow。

```bash
dotnet publish src/RemoteDeck.App/RemoteDeck.App.csproj \
  -c Release \
  -r win-x64 \
  -p:PublishAot=true \
  -p:StripSymbols=true \
  -p:DefaultServerUrl=wss://relay.example.com:9443 \
  -o out/friend-win-x64
```

将 `win-x64` 替换为 `osx-arm64` 或 `linux-x64` 即可在对应平台打包；请**整目录打包**，避免遗漏 `SharpHook` 等原生动态库。

---

## 4. Incus 免鉴权初始化

```bash
# 添加 GHCR OCI 远端（公开镜像无需登录）
incus remote add ghcr https://ghcr.io --protocol=oci

# 创建持久化数据卷（匹配容器内非 root 用户 10001:10001）
incus storage volume create default remotedeck-data \
  initial.uid=10001 \
  initial.gid=10001 \
  initial.mode=0700

# 初始化实例并挂载 /data
incus init ghcr:bigface123/remotedeck-relayserver:latest remotedeck-relay
incus config set remotedeck-relay boot.autostart=true
incus config set remotedeck-relay limits.memory=256MiB
incus config device add remotedeck-relay data disk \
  pool=default source=remotedeck-data path=/data dependent=true
```

### 网络模式与 `KnownProxies` 对照

| 模式 | 配置示例 | 容器内看到的来源 IP | `server.json` 中 `KnownProxies` | 说明 |
| :--- | :--- | :--- | :--- | :--- |
| **`proxy`（`nat=true`，默认推荐）** | `incus config device add remotedeck-relay http proxy listen=tcp:0.0.0.0:9444 connect=tcp:0.0.0.0:9444 nat=true` | 真实 Lucky IP（或桥接网关 IP） | `["<LUCKY_IP>"]`（按实测来源 IP 填写） | 支持通过宿主机防火墙精确放行 |
| **`proxy`（非 NAT）** | `incus config device add remotedeck-relay http proxy listen=tcp:0.0.0.0:9444 connect=tcp:127.0.0.1:9444` | 始终为 `127.0.0.1` | `["127.0.0.1", "::1"]` | 容器无法区分转发前来源，须依赖宿主机防火墙只允许 Lucky IP 访问 `9444` |
| **`macvlan`** | 绑定独立局域网 NIC | 真实 Lucky IP | `["<LUCKY_IP>"]` | 更新脚本需设置环境变量 `HEALTH_URL=http://<CONTAINER_IP>:9444/healthz` |

启动实例：

```bash
incus start remotedeck-relay
incus exec remotedeck-relay -- ls -la /data
```

---

## 5. 防火墙与 Lucky 反向代理核对清单

- **宿主机防火墙**：仅允许 Lucky 路由器 IP（`<LUCKY_IP>`）访问 `9444/tcp`，阻止局域网其他主机直连内网 HTTP/WS 端口。
- **Lucky 反向代理**：
  - 外网配置 HTTPS/WSS 监听端口与 TLS 证书（ACME）；
  - 转发目标为内网 `http://<宿主机或容器IP>:9444`；
  - 开启 **WebSocket Upgrade** 支持；
  - 传递 **`X-Forwarded-For`** 与 **`X-Forwarded-Proto`** 请求头；
  - 适当调大长连接空闲超时（建议 ≥ 120s，配合客户端 25s Ping/Pong 保活）。

---

## 6. 自动更新定时器安装与验证

```bash
sudo cp <仓库根目录>/deploy/incus/update-remotedeck-relay.sh /usr/local/bin/update-remotedeck-relay.sh
sudo chmod 0750 /usr/local/bin/update-remotedeck-relay.sh

sudo cp <仓库根目录>/deploy/incus/remotedeck-update.service /etc/systemd/system/
sudo cp <仓库根目录>/deploy/incus/remotedeck-update.timer /etc/systemd/system/

sudo systemctl daemon-reload
sudo systemctl enable --now remotedeck-update.timer

# 查看定时器状态与手动触发一次
sudo systemctl list-timers remotedeck-update.timer
sudo systemctl start remotedeck-update.service
sudo journalctl -u remotedeck-update.service -n 50 --no-pager
```

---

## 7. 日常运维与安全提醒

- **首次绑定 TOTP**：
  ```bash
  incus exec remotedeck-relay -- cat /data/totp-setup.txt
  ```
  使用验证器扫码绑定并在网页管理台首次登录成功后，确认 `/data/totp-setup.txt`（及若存在的 `.svg`）已被自动删除。
- **重置管理员 TOTP**：
  ```bash
  incus exec remotedeck-relay -- /app/RemoteDeck.RelayServer --reset-admin-totp
  incus restart remotedeck-relay
  ```
- **升级失败回滚到历史版本**：
  ```bash
  incus rebuild ghcr:bigface123/remotedeck-relayserver:0.1.0 remotedeck-relay --force
  ```
- **健康检查说明**：Incus 默认不原生调度 Dockerfile 中的 `HEALTHCHECK` 指令，容器升级后的探活由 `update-remotedeck-relay.sh` 请求 `/healthz` 完成。
- **快照与备份提醒**：**不要对 `remotedeck-relay` 实例打快照**（实例快照会阻止 `incus rebuild`）。日常备份请针对 `remotedeck-data` 自定义持久化卷执行。
