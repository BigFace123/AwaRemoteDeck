# AwaRemoteDeck

个人自用的跨平台**临时远程协助与双向文件传输**工具，包含统一桌面客户端（主控 / 被控双角色）与无数据库单节点中继服务端。

> **定位**：面向跨公网 NAT、对方免装代理、用完即走的临时协助场景。无账号、无数据库、无托盘常驻、关闭主窗口即断开并退出。

---

## 核心特性

- **双角色统一客户端**（`AwAUI` + `.NET 11` + `NativeAOT`）：启动页直达「我是主控 / 我是被控」，切换前台角色不会静默断开活跃会话。
- **无数据库单节点中继**（`RemoteDeck.RelayServer`）：单二进制运行于 Alpine Linux，监听单个内网 HTTP/WS 端口，统一承载 `/ws/relay` 中继、`/` 嵌入式单页管理台与 `/healthz` 探活。
- **安全边界清晰**：
  - 控制连接与数据连接分离，配对后使用独立一次性 32 字节角色令牌（`CallerToken` / `CalleeToken`）校验并执行双向盲转发。
  - 前置 `IpBanGuard`（IPv4 `/32` + IPv6 `/64` 聚合、阶梯封禁、白名单与 `/healthz` 豁免）。
  - 单管理员 RFC 6238 TOTP 动态口令登录（防重放、全局冷却、首次绑定文件 `totp-setup.txt` 阅后即焚、CLI `--reset-admin-totp` 重置）。
  - 双向主动文件传输（独立通道、接收方确认选目录、路径穿越防护、`.part` 断点续传与 `SHA-256` 校验）。
- **低延迟与防 QoS**：64×64 双缓冲脏块比对 + 静止 300ms 无损补帧、桌面优先且防饿死的全局共享令牌桶限速。

---

## 架构概览

```text
[公网侧]
  主控客户端 / 被控客户端 / 管理浏览器
         │  HTTPS / WSS（自定义公网端口）
         ▼
[反向代理，例如 Lucky]
  终结 TLS + 转发 X-Forwarded-For / X-Forwarded-Proto + 开启 WebSocket Upgrade
         │  HTTP / WS（内网端口 9444，防火墙仅放行反代 IP）
         ▼
[Alpine Linux / Incus：RemoteDeck.RelayServer（无数据库 · NativeAOT）]
  ├── /healthz        ── 极简探活（豁免封禁）
  ├── /               ── 嵌入式单页网页管理台（TOTP + SSE）
  ├── /api/admin/*    ── 管理 API（新配对码开关 / 强断 / 作废 / 解封 / 热调）
  └── /ws/relay       ── 配对登记与桌面/文件独立盲转发通道
```

---

## 下载与使用

前往 [GitHub Releases](https://github.com/BigFace123/AwaRemoteDeck/releases) 下载对应平台产物（均为免解压直接打开格式）：

| 平台 | 产物 | 首次运行说明 |
| :--- | :--- | :--- |
| **Windows (`win-x64`)** | `AwaRemoteDeck-<tag>-win-x64.exe` | 纯单文件 NativeAOT，无需解压直接运行（未签名可能触发 SmartScreen 提示） |
| **Linux (`linux-x64`)** | `AwaRemoteDeck-<tag>-x86_64.AppImage` | `chmod +x` 后直接双击运行，无需解压 |
| **macOS (`osx-arm64`)** | `AwaRemoteDeck-<tag>-osx-arm64.dmg` | 打开后将 `RemoteDeck.app` 拖入 Applications 或直接运行；未公证时若拦截可执行 `xattr -cr <应用路径>` |

> 公开 Release 构建**不包含**任何内置中继地址，首次运行请在界面中输入自建中继的 `wss://` 地址（如 `wss://relay.example.com:9443`）。

---

## 服务端部署（GHCR + Incus）

服务端容器镜像发布于 GHCR：

```text
ghcr.io/bigface123/remotedeck-relayserver:latest
```

快速初始化、网络模式与 `KnownProxies` 对照、Lucky 反向代理与防火墙核对、systemd 自动更新定时器、TOTP 首次绑定与重置等完整命令请参阅 [deploy/README.md](deploy/README.md)。

---

## 本地构建与测试

依赖：**.NET 11 SDK**。

```bash
# 构建整个解决方案
dotnet build RemoteDeck.slnx

# 运行全部单元测试
dotnet test RemoteDeck.slnx

# 运行中继服务端
dotnet run --project src/RemoteDeck.RelayServer

# 重置管理员 TOTP 密钥（仅生成新绑定引导文件并退出）
dotnet run --project src/RemoteDeck.RelayServer -- --reset-admin-totp

# 启动桌面客户端（可选参数：--role=controller|host、--software）
dotnet run --project src/RemoteDeck.App
```

### 私有朋友包（编译期内置默认中继地址）

```bash
dotnet publish src/RemoteDeck.App/RemoteDeck.App.csproj \
  -c Release \
  -r win-x64 \
  -p:PublishAot=true \
  -p:StripSymbols=true \
  -p:DefaultServerUrl=wss://relay.example.com:9443 \
  -o out/friend-win-x64
```

> 请勿将真实中继域名或密钥提交到公开仓库。

---

## 目录结构

```text
├── src/
│   ├── RemoteDeck.Protocol/      # 二进制帧头、消息契约与源生成 JSON
│   ├── RemoteDeck.RelayServer/   # 单端口无数据库服务端与嵌入式单页管理台
│   ├── RemoteDeck.Codec/         # 64×64 脏块 diff 与静止无损补帧
│   ├── RemoteDeck.FileTransfer/  # 路径安全校验、.part 断点续传与 SHA-256
│   ├── RemoteDeck.Capture/       # 抓屏抽象与合成测试源
│   ├── RemoteDeck.Input/         # 输入注入抽象（Windows SendInput / 非 Windows SharpHook）
│   ├── RemoteDeck.Clipboard/     # 纯文本剪贴板同步与防回环
│   ├── RemoteDeck.Session/       # 传输客户端与桌面优先共享令牌桶限速
│   └── RemoteDeck.App/           # AwAUI 双角色桌面客户端
├── tests/                        # 协议、服务端安全、文件传输与编解码单元测试
├── deploy/                       # Incus 部署脚本、systemd 定时器与运维手册
├── AGENTS.md                     # 工程架构与安全约束规范
└── DESIGN.md                     # 界面设计与交互规范
```

---

## 开源协议

见仓库根目录 [LICENSE](LICENSE)。
