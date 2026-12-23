
# AGENTS.md



> 面向 AI 编码智能体（ADE）的工程规范与架构约束文档。在创建文件、引入依赖或编写代码前，请先完整阅读本文件及关联文档。

>

> **关联规范**：

> - `@DESIGN.md` — 桌面客户端与单页网页管理台的界面设计规范、布局层级、状态矩阵、交互契约与设计禁区（修改任何 UI 前须先阅读）。

> - `@docs/awaui-rules.md` — AwAUI 官方 Agent 语法规则（来源：`https://awaui.com/llms/rules.txt?locale=zh-CN`）。

> - `@docs/awaui-quickstart.md` — AwAUI 快速开始、语法、状态与样式规范（来源：`https://awaui.com/llms/quickstart.txt?locale=zh-CN`）。

> - `@docs/awaui-platforms.md` — 多窗口、桌面宿主、OS 服务、`IWindowDragDropEvents` 与 NativeAOT（来源：`https://awaui.com/llms/platforms.txt?locale=zh-CN`）。

> - `@docs/awaui-visuals.md` — `DrawingContext`、`DrawingSurface`、Lucide 精选图标与 60fps 零重建规范（来源：`https://awaui.com/llms/visuals.txt?locale=zh-CN`）。

> - `@docs/awaui-shadcn.md` — AwAUI.Shadcn 组件与主题规范（来源：`https://awaui.com/llms/shadcn.txt?locale=zh-CN`；体积约 175K tokens，请按组件名局部检索，勿整文件全量载入上下文）。



## 1. 项目概述



`RemoteDeck` 是一款个人自用的跨平台桌面**临时远程协助与双向文件传输**软件，包含统一的桌面客户端与配套的无数据库单节点中继服务端。



- **定位与核心边界**：

  - 面向跨公网 NAT、对方免装代理、用完即走的临时远程协助场景。

  - 客户端无账号、无登录、无长期设备凭据、无订阅限制；服务端网页管理台使用独立单管理员 TOTP 动态口令鉴权。

  - 对双方本地网络环境尽量不作改动（不装虚拟网卡驱动、不要求修改客户端路由器或防火墙），客户端参数保持最少。

  - **目标平台**：仅限官方仍在维护的桌面三端（**Windows 10+/11、macOS、Linux**）；x86/x64 硬件基线为 `x86-64-v2`。

  - **运行生命周期**：不做无人值守模式（无系统托盘常驻、无开机自启、无关闭窗口最小化到托盘）；关闭主窗口即断开会话并退出。

  - **服务端部署**：运行于 **Alpine Linux** 最小环境，适配家庭宽带（如 2000M 下行 / 200M 上行）防 QoS 场景。外部由 **Lucky** 反向代理终结 HTTPS/WSS 并映射单个自定义公网端口（示例 `9443`）；`RemoteDeck.RelayServer` 自身监听单个内网 HTTP/WS 端口，统一承载 `/ws/relay` 中继、`/` 单页网页管理台与 `/healthz` 探活。

  - **持久化**：无数据库。配置与管理员 TOTP 密钥落盘于单一 `server.json`（权限 `0600`）；首次初始化或重置时单独生成一次性 `totp-setup.txt`（含 ASCII/块字符二维码、`otpauth://` 链接与 Base32 密钥，权限 `0600`，首次成功登录后自动删除）；临时配对码、活跃会话与 IP 封禁表驻留内存；审计日志使用内存环形缓冲（可选写入滚动 `.jsonl` 文件）。



## 2. 架构边界与禁止项



除非用户显式变更需求，否则不要引入或实现以下内容：



- 不引入任何数据库、数据库驱动或 ORM（如 SQLite、PostgreSQL、EF Core、Dapper）。

- 不实现固定设备管理、设备列表、`DeviceToken`、设备 ACL、远程全盘目录浏览器或静默拉取文件（文件传输限双向主动发送，且需接收方确认并选择保存目录）。

- 不实现基于 `Ctrl+C` / `Ctrl+V` 的剪贴板文件检测或传输、RDP 延迟渲染（`MS-RDPECLIP`）、COM `IDataObject`/`IStream` 虚拟文件或用户态虚拟文件系统（FUSE）。

- 外部文件拖入窗口时**不得松手后直接静默开传**（须打开/前置独立文件传输窗口并预填待发列表，由用户确认后点击发送）。

- 不集成或调用第三方/商业远控服务及协议，不引入 SSH、SFTP、内网端口转发、RDP 客户端拉起或 WoL。

- 不引入 WebRTC、UDP 打洞或媒体协议栈；传输层仅使用传统 TCP（公网外层统一 WSS，经反向代理转为内网 WS）。

- 不引入 Android、iOS、HarmonyOS 或 WebAssembly 客户端宿主；不拆分独立的仅被控端构建目标。

- `RelayServer` 不自行配置 Kestrel TLS、证书生成或 ACME 逻辑（TLS 由前端 Lucky 终结）；默认不将监听地址硬编码为 `127.0.0.1`。

- `ATTACH_DATA` 配对完成后服务端直接执行双向盲转发，不叠加内层 TLS；控制端与被控端不得复用同一枚 `SessionToken`（须拆分为带角色校验的 `CallerToken` / `CalleeToken`）。

- `IpBanGuard` 不拉黑 `KnownProxies` 中的反向代理 IP、`IpAllowList` 白名单，且不拦截 `/healthz`。

- 不实现系统托盘常驻、开机自启或最小化到托盘。

- 不自研复杂的流多路复用协议栈，不把硬件视频编码（NVENC/QSV/AMF/VideoToolbox/VA-API）或 GPU 零拷贝纹理作为主干依赖。

- v1 不实现音频传输、远程打印、跨平台系统剪贴板图片/富文本/大文件同步、Windows UAC 安全桌面 / 锁屏界面控制（纯文本剪贴板纳入 v1）。

- 不使用反射驱动序列化、Blazor Server、MVC、OData、Spa 中间件或依赖反射/`DataProtection` 的默认 Cookie 认证中间件。

- 远控会话顶部控制栏不使用基于鼠标悬停的自动隐藏逻辑（须永久固定、仅限水平拖拽，见 `@DESIGN.md` 第 6.2 节）。

- Linux Wayland 下不调用 X11/XWayland 抓屏，也不依赖 `SharpHook` 做输入注入。



## 3. 技术栈与关键依赖



- **运行时**：最新 `.NET`（当前目标 `net11.0`）+ `PublishAot=true`（x86/x64 最低要求 `x86-64-v2`：SSE3/SSSE3/SSE4.1/SSE4.2/POPCNT/CX16）。

  - 构建阶段须核对 `AwAUI`、`SimdCodecs`、`SharpHook`（含三端及 `arm64` 原生库打包）与 Alpine SDK 镜像在 `net11.0` + `PublishAot=true` 下的还原、发布和运行情况；如遇第三方包阻断，先反馈确认再调整。

- **桌面 GUI**：`AwAUI`（模板安装：`dotnet new install AwAUI.Templates --prerelease`、`dotnet new awaui-app -n <Name>`）。

  - 桌面端引用 `AwAUI.Desktop.App`、`AwAUI.Markup` 与 `AwAUI.Shadcn`（配合 `AwAUI.Tailwind`、`AwAUI.Icons.Lucide`）；`.csproj` 须设置 `<AwAUIMarkupBuiltInNamespaces>none</AwAUIMarkupBuiltInNamespaces>` 防与 `AwAUI.Controls` 标签冲突。初始化阶段须先调用 `ShadcnTheme.Register()`，窗口级暗色切换调用 `ShadcnTheme.SetDark(root, dark)`。`AwAUI.Icons.Lucide` 仅含精选 33 个图标及别名，缺失图标改用内联 `<svg>` / `Svg`。

  - `AwAUI.Graphics` 提供 `DrawingContext` 与 `Bitmap`；`AwAUI.UI` 提供 `DrawingSurface`（支持分块缓存）；`AwAUI.Render` 提供 GPU 默认管线与纯 C# 软件渲染回退。

  - 调用任何标签、渲染回退或绘制重载前，先核对 `docs/awaui-rules.md`、`docs/awaui-quickstart.md`、`docs/awaui-platforms.md`、`docs/awaui-visuals.md`、`docs/awaui-shadcn.md`（按需检索）及本地已安装包源码/XML，避免臆测 HTML 标签或 API 名称。

- **图像编解码**：`sdcb/SimdCodecs`（纯 C#、无原生依赖、兼容 NativeAOT、支持 SIMD 与标量回退），按需使用 `Qoi`（RGB/RGBA）、`Webp`（无损/有损）与 `Jpeg`。

- **键鼠注入**：

  - Windows / macOS / Linux X11：`SharpHook`（封装 `libuiohook`；macOS 需授权 Accessibility）或按平台编写薄原生封装。

  - Linux Wayland：协同使用 `xdg-desktop-portal` 的 **`RemoteDesktop` Portal**。

- **网络、加密、压缩与校验**：全部优先使用 BCL 内置 API（`ClientWebSocket` / `WebSocket`、`Socket.NoDelay`、`HMACSHA1` 实现 RFC 6238 TOTP、`CryptographicOperations.FixedTimeEquals`、`RandomNumberGenerator`、`SHA256.HashDataAsync`、`ZstandardStream` / `BrotliStream` / `GZipStream`）。二维码文本矩阵可使用轻量纯托管库（需验证 NativeAOT）或内置最小实现，不引入原生图形库。可选引入 `System.IO.Hashing` 做非加密分块快速检错（不可替代 SHA-256）。

- **服务端 Web 与实时推送**：

  - `WebApplication.CreateSlimBuilder(args)` + Minimal APIs + `System.Text.Json` Source Generator（`JsonSerializerContext`）。

  - 实时推送：`Results.ServerSentEvents` / `TypedResults.ServerSentEvents`（基于 `IAsyncEnumerable<T>`）。

  - 中继入口：`UseWebSockets(new WebSocketOptions { KeepAliveInterval = ... })` + `AcceptWebSocketAsync()`。

  - 静态前端：轻量原生 HTML/CSS/JS（无前端运行时依赖），以 `EmbeddedResource` 编入单二进制并通过 `ManifestEmbeddedFileProvider` + `UseStaticFiles` 提供服务。

  - 代理与限流：`UseForwardedHeaders`（`KnownProxies` / CIDR 仅信任 Lucky 所在 IP）+ 自研 `IpBanGuard` + `RateLimiting`（IPv4 按 `/32`，IPv6 按 `/64` 前缀分桶）。

- **序列化**：全项目统一使用 `System.Text.Json` Source Generator，发布前验证目标平台 NativeAOT 编译通过。



## 4. 总体架构



采用**单公网端口（Lucky 终结 HTTPS/WSS）→ 服务端单内网 HTTP/WS 端口**与**控制连接 / 数据连接分离**架构：



```text

[公网侧]

  主控客户端 / 被控客户端 / 管理浏览器

         │  HTTPS / WSS（自定义公网端口，如 9443）

         ▼

[路由器：Lucky 反向代理]

  终结 TLS（公共/ACME 证书）+ 转发 X-Forwarded-For / X-Forwarded-Proto + 开启 WebSocket 升级

         │  HTTP / WS（内网监听地址与端口，如 0.0.0.0:9444，防火墙仅放行 Lucky IP）

         ▼

[Alpine Linux：RemoteDeck.RelayServer（单二进制 NativeAOT · 无数据库）]

  ├── /healthz        ── 极简容器探活（豁免封禁校验，不返回版本或内部状态）

  ├── IpBanGuard      ── 前置拦截已拉黑 IP / IPv6 /64（豁免 KnownProxies、IpAllowList 与 /healthz）

  ├── /               ── 嵌入式单页网页管理台（单管理员 TOTP + Opaque Session Cookie）

  ├── /api/admin/*    ── 管理 Minimal APIs + /events (SSE) + 会话/配对码/封禁表/配置热调

  └── /ws/relay       ── 控制连接（配对登记/接入）+ 数据连接（ATTACH_DATA + 角色令牌）

                           ├── 通道 1（RemoteDesktop）：脏矩形画面 + 键鼠 + 纯文本剪贴板

                           └── 通道 2（FileTransfer） ：双向主动分块发送 + 断点续传

```



### 解决方案目录结构



```text

RemoteDeck.slnx

├── AGENTS.md

├── DESIGN.md

├── docs/

│   ├── awaui-rules.md               # AwAUI 官方 Agent 规则

│   ├── awaui-quickstart.md          # AwAUI 快速开始、语法、状态与样式规范

│   ├── awaui-platforms.md           # 多窗口、桌面宿主、OS 服务与 NativeAOT

│   ├── awaui-visuals.md             # DrawingContext、图标与 60fps 零重建规范

│   └── awaui-shadcn.md              # AwAUI.Shadcn 组件与主题规范（按需检索）

├── src/

│   ├── RemoteDeck.Protocol/         # Binary 帧头、消息契约、ProtocolVersion、JsonSerializerContext

│   ├── RemoteDeck.RelayServer/      # 单端口 HTTP/WS 无数据库服务端（Kestrel CreateSlimBuilder + 单页管理台）

│   │   ├── State/                   # ServerConfigStore(server.json)、AdminTotpAuth、PairCodeRegistry、SessionRegistry、IpBanGuard、AuditRingBuffer

│   │   └── wwwroot/                 # 极简原生静态单页管理台（EmbeddedResource 打包）

│   ├── RemoteDeck.Capture/          # IScreenCapture 抽象及三端实现（Win / macOS / Linux X11 & Wayland Portal）+ 合成测试源

│   ├── RemoteDeck.Input/            # IInputInjector 抽象及三端实现（含 Wayland RemoteDesktop Portal + restore_token）

│   ├── RemoteDeck.Clipboard/        # 纯文本剪贴板双向同步抽象及三端实现

│   ├── RemoteDeck.Codec/            # IFrameCodec 抽象：双缓冲 64×64 脏块 diff + SimdCodecs + 静止无损补帧

│   ├── RemoteDeck.FileTransfer/     # 独立数据连接分块发送/接收、.part 断点续传、SHA-256、冲突询问、路径校验

│   ├── RemoteDeck.Session/          # 主控/被控会话状态机、配对流程、全局共享令牌桶限速（桌面优先+防饿死）

│   └── RemoteDeck.App/              # AwAUI 双入口统一主程序（启动页 / 主控 UI / 被控 UI / 独立文件传输窗口，支持 DefaultServerUrl，无托盘/自启）

└── tests/

    ├── RemoteDeck.Protocol.Tests/   # 帧头解析、越界长度拒绝、ProtocolVersion 不匹配与角色令牌契约

    ├── RemoteDeck.RelayServer.Tests/# IpBanGuard、TOTP 标准向量/防重放/冷却、防同侧抢位、5s 未鉴权超时、停用新码开关

    ├── RemoteDeck.FileTransfer.Tests/# 路径穿越、同名冲突与断点续传源文件变更校验

    └── RemoteDeck.Codec.Tests/      # 64×64 脏块 diff、JPEG 切换及静止 300ms 无损补帧

```



## 5. 各模块技术规范



### 5.1 协议帧契约、版本协商与传输保活



- **消息边界**：统一采用 **`1 条协议帧 = 1 条 WebSocket Binary 消息`**，禁止使用 Text 消息承载二进制载荷。

- **二进制帧头**（多字节整数使用 **Little-Endian**）：

  ```text

  Magic(2B: 0x52 0x44 "RD") | Version(1B) | MsgType(1B) | Flags(1B) | Reserved(1B) | PayloadLen(4B, UInt32 LE) | Payload

  ```

  - 接收端须校验 `Magic`、确认 `PayloadLen` 等于当前 WebSocket 完整消息剩余长度，并按消息类型执行 `MaxFrameBytes` 上限（控制 JSON 帧 `<= 64 KiB`、文件块帧 `<= 2 MiB`、画面帧按分辨率与硬上限拦截），防整数溢出与超大内存分配。

  - 首帧握手携带 **`ProtocolVersion`**；版本不兼容时先向对端回发版本不匹配错误帧再断开，客户端提示“版本不匹配，请更新客户端或服务端”。

- **临时配对与盲转发状态机**：

  1. 被控端经 `/ws/relay` 提交 `ProtocolVersion` 与请求配对码首帧；若服务端处于“允许生成新配对码”关闭状态，拒绝并返回明确提示。校验通过后服务端签发带 TTL 与尝试次数上限的一次性配对码，写入 `PairCodeRegistry`。

  2. 主控端经 `/ws/relay` 提交 `ProtocolVersion` 与目标配对码。服务端核验配对码存在、未过期且未被占用后，转发协助请求；**被控端弹窗显式点击「允许控制」**后才正式建立会话。

  3. 会话确认后，服务端签发**一对独立的一次性高熵 32 字节角色令牌**：`CallerToken`（主控专用）与 `CalleeToken`（被控专用），**`30s` TTL**，单端超时未配齐自动回收。

  4. 两端按需新开 `/ws/relay` 连接，首帧携带 `ATTACH_DATA` + **各自对应的角色令牌与角色位**（`Caller` / `Callee`）。

  5. 服务端使用 `CryptographicOperations.FixedTimeEquals` 核对并确保角色唯一且无重复占用（拒绝同侧重复连入自配对）；配齐后回发 `ATTACH_READY`，随后停止解析载荷并直接执行双向透明转发。

- **并发与断线联动**：

  - 同一配对码/被控端会话最多允许 **1 个活跃主控接入**；重复接入拒绝并返回“该协助码正在使用中”。

  - 控制连接断开、被控端一键断开或管理台强制踢出时，服务端联动关闭关联的全部桌面与文件数据连接，并清理 `PairCodeRegistry` 与 `SessionRegistry` 中的残留记录。

- **保活与防 QoS 限速**：

  - 桌面静止时不发送重复画面帧；所有控制连接与数据连接均须启用周期性 WebSocket `Ping/Pong` 保活（`KeepAliveInterval` 默认 `20–30s`），避免空闲连接被 Lucky 反代或 NAT 断开。

  - 两端底层 Socket 开启 `NoDelay = true`；控制低并发连接数（单会话 1 条桌面连接 + 按需 1 条串行文件连接）。

  - **全局共享令牌桶限速（桌面优先 + 防饿死保底）**：桌面通道优先级高于文件通道；桌面静止时文件通道可动态占用剩余配额，桌面高运动期间给文件通道保留可调最小保底配额（如总上限的 10%–20%），防止文件传输饿死并避免打满受限上行带宽触发 QoS。

  - 部署建议：Alpine/Linux 宿主机内核在 `4.9+` 时可启用 BBR（`net.core.default_qdisc=fq`、`net.ipv4.tcp_congestion_control=bbr`）。



### 5.2 IP 拉黑防爆破（`IpBanGuard`）、反代安全与单页管理台



- **真实来源 IP 解析与免封边界**：

  - 监听地址与端口通过配置/环境变量指定（如 `0.0.0.0:9444` 或 Alpine 内网 IP）。宿主机防火墙须仅允许 Lucky 路由器 IP 访问该端口，`UseForwardedHeaders` 仅将 Lucky IP/CIDR 列入 `KnownProxies`，防止局域网主机伪造 `X-Forwarded-For` / `X-Forwarded-Proto` 或窃听内网明文流量。

  - **聚合键**：IPv4 按 `/32`，IPv6 按 **`/64` 前缀**归并统计与封禁。

  - **免封白名单**：`KnownProxies`、显式配置的 `IpAllowList`（可选内网 CIDR）以及 `/healthz` 不计入失败次数、不受封禁拦截。

- **`IpBanGuard` 触发条件**（记入滑动窗口失败计数）：

  1. **握手与协议错误**：非法 WebSocket 升级请求、首帧 `Magic` 错误、帧长越界或与消息长度不符、载荷 JSON 解析失败、未鉴权状态发送非法 `MsgType`、或建连后 **`5s` 内**未提交合法首帧。

  2. **版本错误**：携带非法或未知 `ProtocolVersion`（先回发版本不匹配提示再计数；默认阈值较宽松，避免合法旧客户端单次重试即被封禁）。

  3. **令牌与配对码错误**：提交不存在/过期/已占用配对码，提交无效/过期/角色不符的 `CallerToken` 或 `CalleeToken`，或同侧重复抢位。

  4. **管理台登录错误**：`/api/admin/login` TOTP 校验失败、时间步重放，或触发全局失败冷却。

- **拉黑行为与默认参数**（均支持 `server.json` 与管理台热调）：

  - 同一 IP / IPv6 `/64` 在 **`60s` 滑动窗口**内累计失败达到 **`5 次`**，拉黑 **`15 分钟`**；解除后 `24 小时` 内再次触发则按阶梯延长（`15m → 1h → 6h → 24h` 上限）。

  - 封禁期间由前置中间件直接拦截（HTTP 返回 `429` 或 `403` 极简提示，不泄露阈值或策略；WS 在升级前直接拒绝），**不执行帧解析或 TOTP 校验**；对同一封禁 IP 的重复命中日志做采样节流。

  - 限制单 IP（`/32` 或 `/64`）与全局最大并发未鉴权 WebSocket 连接数。

  - 封禁表驻留内存并定时清理过期项（重启后自动清空）；管理台支持查看与手动解封。

- **公网闲置防护**：

  - `/healthz` 仅返回 `200 OK`，不输出版本、运行环境或内部细节。

  - 管理台提供 **「允许生成新配对码」总开关**（默认开启，持久化到 `server.json`）；关闭后拒绝新配对码申请，不影响已有会话与管理台操作。

- **被控端默认地址与冷启动**：

  - `RemoteDeck.App` 为单一构建目标，支持通过可选 MSBuild 属性 `-p:DefaultServerUrl=wss://...` 在编译时写入默认中继地址。

  - 已内置默认地址或本地已有配置时，进入「我是被控」直接请求并展示配对码（零输入框、零参数）；未内置且无本地配置时，仅露出唯一一个「粘贴中继地址」输入框。

  - 信任锚点为自家中继（外层 WSS + 一次性配对码）+ 被控端弹窗显式点击「允许控制」。

- **单页网页管理台鉴权与恢复（TOTP）**：

  - 采用 RFC 6238 TOTP 单管理员登录（默认 `SHA1`、`6` 位、`30s` 步长、允许 `±1` 步时钟漂移，支持在 `server.json` 中配置为 `8` 位），密钥比对与验证码比对统一使用 `CryptographicOperations.FixedTimeEquals`。

  - **首次启动与引导文件**：`server.json` 中 `SecretBase32` 为空时，自动生成高熵随机 Base32 密钥并写入 `server.json`（`UnixFileMode` 设为 `0600`，`SetupCompleted = false`）；同时在同目录输出 **`totp-setup.txt`**（`0600` 权限，包含 `otpauth://` URI、Base32 密钥及带 4 格空白边框、每模块 2 字符宽的 ASCII/块字符二维码，可选同步输出极简 `totp-setup.svg` 备用）并打印引导摘要到 stdout。

  - **阅后即焚**：首次 TOTP 登录成功后，原子将 `SetupCompleted` 更新为 `true` 并删除 `totp-setup.txt`（及若存在的 `totp-setup.svg`）。

  - **防重放与全局限流**：记录最近一次成功验证的时间步编号 `lastUsedStep = unixSeconds / PeriodSeconds`，拒绝任何 `step <= lastUsedStep` 的验证码；除按 IP / IPv6 `/64` 封禁外，叠加低频全局登录失败限流（默认每分钟超过 `20` 次触发 `300s` 冷却）。

  - **重置 CLI**：提供 **`--reset-admin-totp`** 参数，重新生成 Base32 密钥、重置 `SetupCompleted = false`、原子写回 `server.json`、重新生成 `totp-setup.txt`（并输出至 stdout）后立即退出，不启动 HTTP 服务。

  - **会话与时钟**：登录成功签发内存随机不透明 Token Cookie（`HttpOnly; SameSite=Strict`；经 `ForwardedHeaders` 确认为 `https` 时加 `Secure`，默认有效期 `12–24h`），容器重启后需重新登录。部署要求 Alpine 宿主机开启 NTP 保持 UTC 时间同步。

- **单页管理台功能**：

  1. 服务运行状态、实时带宽占用与 **「允许生成新配对码」** 总开关（SSE 推送）。

  2. 活跃会话列表（来源 IP、时长、实时速率、`强制断开`）。

  3. 当前未过期配对码（申请 IP、剩余 TTL、已试错次数、`作废`）。

  4. IP 封禁列表（被拉黑 IP / `/64`、原因摘要、失败次数、剩余倒计时、`解封`）及策略热调。

  5. 全局令牌桶上限热调与近期日志环形缓冲（不含画面内容、密钥、当前验证码或完整令牌）。



### 5.3 配置落盘与 Alpine 最小环境



- **`ServerConfigStore`**：唯一持久化文件为 `server.json`（权限 `0600`，含监听地址/端口、`KnownProxies`、`IpAllowList`、管理员 TOTP 密钥与参数及 `SetupCompleted`、全局限速、新配对码开关、`IpBan` 与全局登录冷却参数、可选滚动 `.jsonl` 日志开关）。写入采用临时文件（创建时即设 `0600`）+ 原子覆盖重命名（`server.json.tmp` → `File.Move(..., overwrite: true)`）。

- **优雅停机**：监听 `SIGTERM` / `SIGINT`，停止接收新连接，关闭活跃 WebSocket 会话并刷写可选滚动日志。

- **Alpine 构建与运行**：目标 `linux-musl-x64` / `linux-musl-arm64` + `<InvariantGlobalization>true</InvariantGlobalization>`，容器以非 root 用户运行。运行镜像仅需 `ca-certificates-bundle`、`libssl3`、`zlib`（如需本地时区日志再加 `tzdata`），持久化卷仅需挂载 `server.json` 与首次引导文件所在目录（如 `/data`）。



### 5.4 桌面端双入口渲染与交互（AwAUI）



- 严格遵守 `@DESIGN.md` 的 4 级不透明表面阶梯、语义化主题变量（业务视图禁止硬编码十六进制颜色）、等宽数字（`tabular-nums`）、状态矩阵及反模式黑名单。

- **双入口与状态解耦**：启动页提供 **`我是主控` / `我是被控`** 双卡片（可选记住选择及 `--role=controller|host`，两套 UI 顶栏提供轻量切换入口）。切换前台 UI 不得静默断开已有活跃会话；若存在活跃被控会话却切离被控 UI，须在当前窗口顶部常驻醒目提醒条（`正在被远程协助 · 返回被控 / 立即断开`）。

- **绘制主干**：统一采用位图绘制 + `DrawingSurface` 分块缓存/局部失效重绘（触发重绘调用 `DrawingSurfaceElement.InvalidatePaint()`）。在 `DrawingSurface` 绘制回调中，不得对传入的 `DrawingContext` 调用 `Finish()`、`Reset()` 或 `Dispose()`。

- **远控顶部控制栏**：永久固定、仅限水平拖拽（Pointer Capture 纯 X 轴拖动、视口夹紧、中线参考线与吸附、双击抓手居中、`xRatio` 比例持久化、拖动不透传远端点击、多屏时提供切屏控件、实时指标锁定 `min-width` + `tabular-nums`、专用 **`文件传输`** 按钮带活跃任务计数角标）。严禁在 `OnPointerMove` 或 60Hz 循环内修改 `State.Value`，拖拽须持 `Ref` 调用 `Element.SetStyleOverride(...)` 并在 `OnPointerUp`/`OnPointerCancel`/`OnUnmount` 释放捕获。

- **兼容模式与自检**：设置中提供「兼容模式（强制软件渲染）」（对应 `--software`）。视图完成后优先用 `AwAUI.Headless` 导出 PNG 截图对照 `@DESIGN.md` 第 11 节走查。



### 5.5 桌面抓屏、编解码、键鼠与纯文本剪贴板



- **三端抓屏与输入**：

  - **Windows**：抓屏首选 `DXGI Desktop Duplication` → 回退 GDI `BitBlt`（调用 `GetDIBits` 前须先将位图从 `memDC` 取消选中，否则持续输出 0 FPS）。

  - **macOS**：抓屏使用 `ScreenCaptureKit`（`CGDisplayCreateImage` 在 macOS 15.0 SDK 中已标记为 obsoleted）；键鼠注入需引导授权 Accessibility。

  - **Linux**：运行期检测会话类型。X11 抓屏用 `XShmGetImage` → `XGetImage`，键鼠用 X11/XTest 或 `SharpHook`；Wayland 协同走 `xdg-desktop-portal` 的 **`ScreenCast` + `RemoteDesktop` Portal** 与 **`PipeWire`**（需活跃 D-Bus 会话总线；仅提供 DMA-BUF 的合成器按需协商 `DRM_FORMAT_MOD_LINEAR`），并持久化保存 **`restore_token`** 以减少重复弹窗授权。

  - **合成测试源**：内置滚动色块与高对比文字画面源，用于无桌面权限环境下的链路验证。

- **脏矩形比对与静止补帧**：

  - 上一帧双缓冲按固定分块（默认 `64×64`）像素比对计算脏块（后端脏区提示作预筛选加速）。

  - 大面积变化或滚动切 `JPEG`；小块静态 UI/文字优先无损 `QOI` / 无损 `WebP`。

  - 某区域以 `JPEG` 发送后若连续静止约 **`300 ms`**，自动补发一帧无损 `QOI` / 无损 `WebP` 提升文字清晰度。

  - 发送队列仅保留最新待发帧/覆盖旧帧，高 RTT 时主动降帧率与 JPEG 质量。

- **多屏、光标、输入与防卡键**：

  - 主屏优先；检测多屏时允许在远控顶部控制栏切换显示器。

  - 支持**本地光标 / 远端光标**切换（本地模式同步光标形状，只看模式隐藏本地控制光标）。

  - 释放键盘捕获快捷键默认 **`Right Ctrl`**（支持修改）；出站远控窗口失焦时强制向远端发送释放全部挂起按键与修饰键的事件。

  - 中文与可打印文本走 **Unicode 文本事件**，功能键与组合键走**扫描码（Scancode）**。

- **纯文本剪贴板（主动推送）**：

  - 仅同步 UTF-8 纯文本（复用 `RemoteDesktop` 数据通道）；若剪贴板同时含图片、富文本或文件，仅提取纯文本并忽略其余格式。

  - 设单条字节上限（默认 `1 MiB`）与来源标识/变更序号防回环标记；主控端「只看模式」或被控端未授权控制时禁止向远端写入。



### 5.6 独立文件传输窗口与传输协议



- **通道隔离**：使用**独立的 `ATTACH_DATA` 连接**（`ChannelType = FileTransfer`），与画面/键鼠/剪贴板隔离；调度优先级低于桌面通道（含防饿死保底配额）。

- **入口与交互契约**：

  - **主入口（全平台保底）**：远控顶部控制栏与被控端状态条均提供专用的 **`文件传输`** 按钮，点击打开/前置**独立文件传输窗口**（支持通过原生文件对话框添加待发文件、查看/移除待发项、点击 **`发送`**、管理进行中与已完成任务）。

  - **快捷入口（拖入预填）**：复用同一套拖放处理组件挂载于远控窗口与被控协助窗口（通过 `IWindowDragDropEvents` / `RawDragEvent` / `DataTransfer` 实现）。**外部文件拖入松手后，不直接发起传输，而是打开/前置独立文件传输窗口并将文件预填或追加至待发列表**。

  - **拖放过滤与输入隔离**：仅接受有效的本地文件路径，忽略选中文本、网页链接等非文件拖拽；外部拖拽悬停远控画布期间暂停向远端转发鼠标移动/点击事件，移出或取消时确保远端不遗留按下的按键状态。

  - **跨平台降级策略**：若阶段 0 实测显示某平台（如 Linux Wayland 特定合成器）下 `AwAUI` 拖放能力受限，将该平台拖入作为增强项优雅降级，主入口 **`文件传输`** 按钮保持完整可用。

  - **接收方确认**：接收方须弹窗明确接受/拒绝并指定保存目录；完成后在文件传输窗口提供「在文件夹中显示」（`Platform.Launcher.RevealAsync`）。

- **分块协议与断点续传**：

  - 控制连接协商 `FileOffer` / `FileAccept`（含 `TransferId`、`RelativePath`、`FileSize`、`Sha256`、`StartOffset`、`ConflictAction`）；数据连接按 `256 KiB–1 MiB` 分块传输。

  - 同名冲突默认询问用户（覆盖 / 跳过 / 自动重命名 / 断点续传）；断点续传须同时校验 **`TransferId` + 文件大小 + `SHA-256`**。

  - 接收端写同目录 `.part` 临时文件（`File.OpenHandle` + `RandomAccess.WriteAsync`），整文件 `SHA256.HashDataAsync` 校验通过后再原子重命名。

  - 跳过 `.zip`/`.mp4`/`.png`/`.jpg` 等已压缩格式，仅对文本类文件可选启用 `ZstandardStream` 或 `BrotliStream`。

- **路径穿越防护**：拒绝绝对路径、盘符、UNC 路径、`'\0'` 空字符及符号链接/硬链接；`Path.GetFullPath(relativePath, rootDir)` 规范化后校验前缀时确保 `fullRoot` 末尾带 `Path.DirectorySeparatorChar`（Windows `OrdinalIgnoreCase`，Linux/macOS `Ordinal`）。



## 6. 核心抽象接口



- `IpBanGuard`：前置 IP / IPv6 `/64` 滑动窗口计数、阶梯封禁、免封白名单校验、手动解封与日志节流。

- `AdminTotpAuth`：RFC 6238 TOTP 生成与验证、`lastUsedStep` 防重放、全局失败冷却、ASCII/块字符二维码及 `totp-setup.txt` 引导文件写入与首登销毁。

- `ServerConfigStore`：`server.json` 读取、内存快照原子替换与 `0600` 权限临时文件原子写回。

- `ITransportClient`：封装客户端 `WSS` 连接（系统证书校验 + 可选指纹钉扎 + `NoDelay` + `KeepAliveInterval`）。

- `IScreenCapture`：输出统一像素缓冲、显示器列表与可选脏区提示（含合成测试源）。

- `IInputInjector`：区分扫描码按键与 Unicode 文本注入，含释放全部挂起键接口与 Wayland `RemoteDesktop` Portal `restore_token` 支持。

- `IClipboardSync`：双向纯文本剪贴板主动推送（带来源/序号防回环标识与字节上限）。

- `IFrameCodec`：64×64 双缓冲脏块比对 + `SimdCodecs`（`QOI`/`WebP`/`JPEG`）+ 静止 `300 ms` 无损补帧状态机。

- `IRemoteFrameSink`：主控端接收更新区域并触发 AwAUI `DrawingSurface` 局部重绘。



## 7. 构建、测试与实施顺序



### 常用命令



```bash

dotnet build RemoteDeck.slnx

dotnet test RemoteDeck.slnx

dotnet publish src/RemoteDeck.App -c Release -r <win-x64|osx-arm64|linux-x64> -p:PublishAot=true -p:DefaultServerUrl=wss://relay.example.com:9443

dotnet publish src/RemoteDeck.RelayServer -c Release -r linux-musl-x64 -p:PublishAot=true

```



### 建议实施顺序



1. **阶段 0 — 骨架、AOT 验证与 UI 静态壳**：建立 `RemoteDeck.slnx`、`AwAUI.Desktop.App` 静态壳（启动双选页、主控 UI、被控 UI、独立文件传输窗口、设置抽屉，用 Mock 数据渲染），验证各依赖（含原生库）在 `net11.0` + `PublishAot=true`（含 Alpine `linux-musl-x64`）下的编译与打包，并实测目标平台外部文件拖入（`IWindowDragDropEvents` / `RawDragEvent` / `DataTransfer`）可用性，完成离屏截图走查。

2. **阶段 1 — 无数据库服务端与单页管理台**：实现 `ServerConfigStore`、`AdminTotpAuth`（`totp-setup.txt` 生成与首登删除、防重放、全局冷却、`--reset-admin-totp` CLI）、`PairCodeRegistry`、`SessionRegistry`、`AuditRingBuffer`、协议帧解析与 `ProtocolVersion` 校验、双角色 `CallerToken`/`CalleeToken` 盲转发、WS `Ping/Pong` 保活、`IpBanGuard`、`/healthz` 及 SSE 单页管理台，并附 Lucky 反代与宿主机防火墙部署示例。

3. **阶段 2 — 桌面闭环**：先用合成测试源打通 `64×64` 脏块比对、`SimdCodecs` + `300 ms` 无损补帧、中继盲转发、`DrawingSurface` 与固定水平可拖拽控制栏；再接入三端抓屏与输入（含 Wayland `RemoteDesktop` Portal + `restore_token`）、多屏切换、双光标、`Right Ctrl` 释放捕获、Unicode/扫描码输入与纯文本剪贴板。同步细化 DPI/信箱边坐标映射、`1:1` 平移方式、跨平台快捷键语义与活跃会话防休眠。

4. **阶段 3 — 独立文件传输窗口与协助闭环**：接入独立 `FileTransfer` 通道、专用按钮与拖入预填待发列表、接收方确认选目录、同名冲突询问、`.part` 断点续传（`TransferId` + 大小 + `SHA-256`）、路径穿越单元测试，以及被控端零参数直出配对码与一键断开状态条。同步细化 Windows 非法文件名校验、未完成 `.part` 清理与诊断信息复制。

5. **阶段 4 — 三端兼容性与上线验收**：在 Windows（DXGI/GDI）、macOS（ScreenCaptureKit + Accessibility）、Linux（X11 与 Wayland `ScreenCast`/`RemoteDesktop` + PipeWire）实测回退链与拖放表现，配合 Lucky 反代与防火墙完成 IP 封禁演练、晚高峰 QoS 与断线恢复测试。



### 质量与安全检查要求



- 服务端鉴权与协议解析变更须配套单元测试：覆盖 `IpBanGuard`（非法 `Magic`/帧长、错误 `ProtocolVersion`、`5s` 未鉴权超时、错误配对码/错误 `CallerToken`/`CalleeToken`、同侧重复抢位、IPv6 `/64` 聚合、阶梯封禁、`KnownProxies` 免封、`/healthz` 免拦及封禁态跳过 TOTP 校验），以及 TOTP RFC 6238 标准向量、重放拒绝（`step <= lastUsedStep`）、全局失败冷却、首次登录自动删除 `totp-setup.txt` 与 `--reset-admin-totp`。

- 文件传输变更须配套路径穿越（`../../../etc/passwd`、`..\..\Windows\...`、同前缀兄弟目录、绝对路径、`'\0'`）、同名冲突与源文件变更续传拒绝测试。

- 凭证、Base32 密钥/验证码、配对码与 `CallerToken`/`CalleeToken` 比对统一使用 `CryptographicOperations.FixedTimeEquals`；不将密钥、当前验证码或完整 Token 明文写入运行日志。

- 每轮 UI 修改后执行 `awaui check && dotnet build && dotnet test` 校验诊断码与编译测试；每完成一个阶段，附带最小验证命令与预期现象。

