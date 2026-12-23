# AwaRemoteDeck

面向个人及小规模自建场景的跨平台**临时远程协助与双向文件传输**软件，包含统一桌面客户端（主控 / 被控双角色）与无数据库单节点中继服务端。

> **项目定位**：适用于跨公网 NAT、被控端无需预装常驻后台服务的临时远程协助场景。系统不设账号体系、不依赖数据库、不驻留系统托盘，关闭主窗口即断开会话并退出。

---

## 核心特性

- **双角色统一客户端**（`AwAUI` + `.NET 11` + `NativeAOT`）：启动界面直接提供「我是主控 / 我是被控」入口，切换前台视图不会静默中断活跃会话。
- **无数据库单节点中继**（`RemoteDeck.RelayServer`）：以单二进制文件运行于 Alpine Linux 容器中，仅监听单个内网 HTTP/WS 端口，统一承载 `/ws/relay` 中继、`/` 嵌入式单页管理台与 `/healthz` 健康检查接口。
- **完善的安全边界**：
  - 控制连接与数据连接分离。会话确认后签发相互独立的一次性 32 字节角色令牌（`CallerToken` / `CalleeToken`），校验通过后执行双向透明转发。
  - 前置 `IpBanGuard` 防护中间件，支持 IPv4 `/32` 与 IPv6 `/64` 前缀聚合统计、阶梯式封禁、白名单与 `/healthz` 豁免。
  - 单管理员 RFC 6238 TOTP 动态口令鉴权，支持防重放与全局失败冷却；首次绑定引导文件 `totp-setup.txt` 在首次成功登录后自动销毁，支持通过 CLI 参数 `--reset-admin-totp` 重置。
  - 双向主动文件传输，采用独立数据通道，须经接收方确认并指定保存目录，内置路径穿越校验、`.part` 断点续传与 `SHA-256` 完整性校验。
- **低延迟与带宽调度**：采用 64×64 双缓冲脏块比对及静止 300ms 无损补帧机制，配合桌面通道优先、文件通道保留最低保底配额的全局共享令牌桶限速策略。

---

## 架构概览

```text
[公网侧]
  主控客户端 / 被控客户端 / 管理员浏览器
         │  HTTPS / WSS（自定义公网端口）
         ▼
[反向代理，例如 Lucky / Nginx / Caddy]
  终结 TLS + 转发 X-Forwarded-For / X-Forwarded-Proto + 开启 WebSocket Upgrade
         │  HTTP / WS（内网端口 9444，防火墙仅放行反向代理 IP）
         ▼
[Docker / Alpine Linux：RemoteDeck.RelayServer（无数据库 · NativeAOT）]
  ├── /healthz        ── 健康检查接口（豁免封禁策略）
  ├── /               ── 嵌入式单页管理台（TOTP + SSE）
  ├── /api/admin/*    ── 管理接口（配对码全局开关 / 强制断开 / 撤销 / 解封 / 参数热调整）
  └── /ws/relay       ── 配对登记与桌面/文件独立透明转发通道
```

---

## 下载与使用

前往 [GitHub Releases](https://github.com/BigFace123/AwaRemoteDeck/releases) 下载对应平台产物（均为免解压直接运行格式）：

| 平台 | 产物 | 首次运行说明 |
| :--- | :--- | :--- |
| **Windows (`win-x64`)** | `AwaRemoteDeck-<tag>-win-x64.exe` | 单文件 NativeAOT 可执行程序，可直接运行；未代码签名的二进制文件可能触发 SmartScreen 提示 |
| **Linux (`linux-x64`)** | `AwaRemoteDeck-<tag>-x86_64.AppImage` | 赋予执行权限（`chmod +x`）后即可直接运行 |
| **macOS (`osx-arm64`)** | `AwaRemoteDeck-<tag>-osx-arm64.dmg` | 挂载磁盘镜像后将 `RemoteDeck.app` 拖入「应用程序」目录或直接运行；未公证应用如被系统拦截，可执行 `xattr -cr <应用路径>` |

> 公开 Release 构建**不包含**任何预置中继地址，首次启动时请在界面中输入自建中继的 `wss://` 地址（例如 `wss://relay.example.com:9443`）。

---

## 服务端部署（Docker）

服务端镜像发布于 GitHub Container Registry：

```text
ghcr.io/bigface123/remotedeck-relayserver:latest
```

### 1. 创建持久化数据目录

容器默认以非 root 用户 `10001:10001` 运行，请提前创建数据目录并设置所有权与权限：

```bash
mkdir -p /srv/remotedeck/data
chown 10001:10001 /srv/remotedeck/data
chmod 0700 /srv/remotedeck/data
```

### 2. 启动容器

**方式一：使用 `docker run`**

```bash
docker run -d \
  --name remotedeck-relay \
  --restart unless-stopped \
  -p 9444:9444 \
  -v /srv/remotedeck/data:/data \
  ghcr.io/bigface123/remotedeck-relayserver:latest
```

**方式二：使用 `compose.yaml`**

```yaml
services:
  remotedeck-relay:
    image: ghcr.io/bigface123/remotedeck-relayserver:latest
    container_name: remotedeck-relay
    restart: unless-stopped
    ports:
      - "9444:9444"
    volumes:
      - /srv/remotedeck/data:/data
```

```bash
docker compose up -d
```

> 镜像内置环境变量 `REMOTEDECK_CONFIG=/data/server.json` 与 `ASPNETCORE_URLS=http://0.0.0.0:9444`，并已配置 `/healthz` 健康检查。

### 3. 配置反向代理与防火墙

- **TLS 终结**：服务端不直接处理 TLS，请通过反向代理（如 Lucky、Nginx、Caddy）对外提供 `HTTPS / WSS`。
- **代理要求**：开启 **WebSocket Upgrade**，正确透传 `X-Forwarded-For` 与 `X-Forwarded-Proto`，并适当调大长连接空闲超时时间（建议 ≥ 120s）。
- **可信代理配置**：在 `/srv/remotedeck/data/server.json` 中将反向代理 IP 写入 `KnownProxies`；变更后重启容器生效。
- **访问控制**：宿主机防火墙应仅允许反向代理 IP 访问内网 `9444/tcp` 端口。

### 4. 首次绑定与日常维护

- **查看首次 TOTP 绑定引导**：
  ```bash
  docker exec remotedeck-relay cat /data/totp-setup.txt
  ```
  使用验证器扫码绑定并在管理台首次登录成功后，系统会自动删除 `totp-setup.txt`（及若存在的 `totp-setup.svg`）。
- **重置管理员 TOTP 密钥**：
  ```bash
  docker exec remotedeck-relay /app/RemoteDeck.RelayServer --reset-admin-totp
  docker restart remotedeck-relay
  ```
- **升级镜像**：
  ```bash
  docker pull ghcr.io/bigface123/remotedeck-relayserver:latest
  docker compose up -d   # 或重新执行 docker run
  ```

---

## 本地构建与测试

环境要求：**.NET 11 SDK**。

```bash
# 构建解决方案
dotnet build RemoteDeck.slnx

# 运行全部单元测试
dotnet test RemoteDeck.slnx

# 启动中继服务端
dotnet run --project src/RemoteDeck.RelayServer

# 重置管理员 TOTP 密钥（仅生成新的绑定引导文件并退出）
dotnet run --project src/RemoteDeck.RelayServer -- --reset-admin-totp

# 启动桌面客户端（可选参数：--role=controller|host、--software）
dotnet run --project src/RemoteDeck.App
```

### 定制构建（编译期预置默认中继地址）

如需在受信任的分发场景中预置默认中继地址，可通过 MSBuild 属性在编译期注入：

```bash
dotnet publish src/RemoteDeck.App/RemoteDeck.App.csproj \
  -c Release \
  -r win-x64 \
  -p:PublishAot=true \
  -p:StripSymbols=true \
  -p:DefaultServerUrl=wss://relay.example.com:9443 \
  -o out/custom-win-x64
```

> 请勿将真实中继域名、密钥或凭据提交至公开仓库。

---

## 目录结构

```text
├── src/
│   ├── RemoteDeck.Protocol/      # 二进制帧头、消息契约与源生成 JSON
│   ├── RemoteDeck.RelayServer/   # 单端口无数据库服务端与嵌入式单页管理台
│   ├── RemoteDeck.Codec/         # 64×64 脏块比对与静止无损补帧
│   ├── RemoteDeck.FileTransfer/  # 路径安全校验、.part 断点续传与 SHA-256 校验
│   ├── RemoteDeck.Capture/       # 屏幕采集抽象与合成测试源
│   ├── RemoteDeck.Input/         # 输入注入抽象（Windows SendInput / 非 Windows SharpHook）
│   ├── RemoteDeck.Clipboard/     # 纯文本剪贴板同步与防回环
│   ├── RemoteDeck.Session/       # 会话传输客户端与桌面优先共享令牌桶限速
│   └── RemoteDeck.App/           # AwAUI 双角色桌面客户端
├── tests/                        # 协议、服务端安全、文件传输与编解码单元测试
├── deploy/                       # 部署脚本与运维文档
├── AGENTS.md                     # 工程架构与安全约束规范
└── DESIGN.md                     # 界面设计与交互规范
```

---

## 开源协议

见仓库根目录 [LICENSE](LICENSE)。
