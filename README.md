# RemoteDeskQR — 支持 HTTP / SOCKS 代理、桌面内嵌显示的远程桌面客户端

<p>
  <a href="https://github.com/Lenymc/RemoteDeskQR-Windows/releases/latest"><img alt="Release" src="https://img.shields.io/github/v/release/Lenymc/RemoteDeskQR-Windows?label=release&color=2ea043"></a>
  <img alt="Platform" src="https://img.shields.io/badge/platform-Windows%20x64-0078d4">
  <img alt=".NET" src="https://img.shields.io/badge/.NET-10-512bd4">
  <a href="https://github.com/Lenymc/RemoteDeskQR-Windows/blob/main/LICENSE"><img alt="License" src="https://img.shields.io/github/license/Lenymc/RemoteDeskQR-Windows"></a>
  <a href="https://github.com/Lenymc/RemoteDeskQR-Windows/stargazers"><img alt="Stars" src="https://img.shields.io/github/stars/Lenymc/RemoteDeskQR-Windows?style=social"></a>
</p>

一个 Windows 桌面程序，功能对标系统自带的「远程桌面连接（mstsc）」，区别有两点：

1. **可以配置 HTTP / SOCKS 代理，通过代理访问内网远程主机**——这是原生 mstsc 做不到的；
2. **远程画面直接画在程序自己的标签页里**，不弹独立的 mstsc 窗口，可以同时开多个会话来回切换。

首次启动不预置任何主机、账号或口令：在「主页 → 新建连接」录入目标信息；目标密码与代理密码
用 Windows DPAPI 加密后仅保存在本机（`%APPDATA%\RemoteDesk`）。公开快照不含任何内网地址、
测试凭据、工作日志或历史验收截图。

---

## 当前版本与依赖组件

| 项目 | 版本 | 说明 |
| --- | --- | --- |
| RemoteDeskQR | **v1.11.30c** | 当前发布版本（2026-11-30） |
| .NET | 10.0（`net10.0-windows`） | 运行时与 UI 框架（WPF + WinForms） |
| Microsoft RDP ActiveX | `mstscax.dll`（Windows 自带，随系统更新） | 实际承载 RDP 会话的 COM 控件 |
| 全球化后端 | Windows 原生 NLS | 不依赖任何 `icu*.dll` |
| 第三方 NuGet 包 | 无 | 未引用任何第三方依赖 |
| 运行环境 | Windows 10 / 11 x64 | 框架依赖发布，需 .NET 10 桌面运行时 |

安装包见 [Releases](https://github.com/Lenymc/RemoteDeskQR-Windows/releases/latest)。

## 一、为什么是这个架构

RDP 客户端不能"从零手写"。完整的 RDP 协议栈涉及 X.224 / MCS 连接、CredSSP（NLA）认证、TLS、RDPDR 设备重定向、剪贴板/音频/打印机虚拟通道、RemoteFX 与 AVC444 显示编解码，属于数十人年的工程量（FreeRDP 是团队持续开发十几年的产物）。自己实现的结果只有两种：不稳定，或者功能残缺——都违背"与系统自带完全一致"这个前提。

因此本项目**不重写 RDP 引擎**，只做两件事：把 TCP 流塞进代理，把引擎的画面框进自己的窗口。

```
┌──────────────────────────────────────────┐
│ RemoteDeskQR (WPF)                       │
│                                          │
│  ┌────────────────────┐   ┌────────────┐ │        HTTP CONNECT
│  │ mstscax.dll        │   │ TunnelServer│ │ ─────────────────▶ ┌────────┐   3389   ┌────────────┐
│  │ (RDP ActiveX 控件)  │──▶│ 127.0.0.x  │ │   或 SOCKS5 / SOCKS4a│  Proxy │ ───────▶ │ 目标主机    │
│  │ 画面画在标签页里     │   │ 本地 TCP   │ │                     │ (正向代理)│         │ RDP Server │
│  └────────────────────┘   └────────────┘ │                     └────────┘          └────────────┘
└──────────────────────────────────────────┘
```

**关键点一：RDP 跑在纯 TCP 之上，隧道对它是完全透明的。** 控件以为自己在连一台 `127.0.0.x` 的本机服务器，实际上这条 TCP 流被代理转发到了内网目标。所以多显示器、剪贴板、驱动器、打印机、智能卡、音频重定向全部是**原生行为**，没有任何"仿制"失真。

**关键点二：画面用的是 Windows 自带的同一个 RDP 控件**（`mstscax.dll` 里的 `MsRdpClient`，就是 mstsc 自己用的那个 COM 组件），以 ActiveX 形式嵌进 WPF。因此功能集与系统 mstsc 完全同步，Windows 更新带来 RDP 新特性时程序自动获得，不需要跟着改代码。

代价只有一个：**RDP 的 UDP 传输层（UDP 3389）无法穿过代理**，会自动回退到 TCP。功能不受影响，弱网环境下画面延迟略高于直连。

---

## 二、功能

**界面**

- 不设独立顶栏：标签栏左端是标签，右端是「最大化 / 全屏 / 设置」；**「连接」「测试连通性」在首页卡片的右键菜单里**，桌面区域最大化
- **测试连通性不弹窗**：结果直接写在状态栏那一行（绿=通、红=不通），例如
  `UI 自检会话 · 连通正常 · 建链 27 ms`；完整的分段分析在那一行的 ToolTip 里，8 秒后自动让回端点信息。
  配置不完整（缺主机地址等）也只写这一行，不再弹「配置不完整」对话框
- **最大化**：侧栏、状态栏、标签栏全部隐藏，只剩窗口标题栏和整块远端画面
- **全屏**：连标题栏一起藏掉、铺满整块屏幕（含任务栏），等同于 mstsc 的全屏
- **悬浮气泡**（**常态、最大化、全屏都显示，形态一致**）：贴在画面右缘的半透明半圆，直径约 1cm；
  - 三种状态都是被右缘裁掉一半的半圆（露出约 0.4cm），常态下贴在内容区右缘、**不置顶**
    （切到别的程序不会浮在最前面挡人）；最大化 / 全屏时贴屏幕右缘并置顶到最前
  - 只有「当前标签是一个会话」时才出现：首页、配置页没有远端画面，气泡上的分辨率、颜色深度没有作用对象
  - **圆点就是建链耗时指示灯**：<1000ms 浅绿、1000–2000ms 橙、2000ms+ 红；每 10 秒静默探一次，
    **取 3 次平均、每 30 秒才核对一次颜色**（单次抖动不会让圆点乱闪）；测不到时保持中性灰
  - 不做周期性提示：**原来每 10 秒展开成胶囊刷一次延迟，太干扰视线，已去掉**；面板标题右侧那行
    「建链 xxx ms」与圆点同源（同一份 3 次平均），只有还没测过时才临时补测一次
  - **手势**：**单击 = 最小化整个程序**（会话不断，再点任务栏就回来）、**双击 = 切到这台主机的画面**、
    **悬停约 1.5 秒 = 自动弹设置面板**（移开自动收起）、**右键 = 打开面板**、**按住拖动 = 换位置**；
    气泡与面板不显示任何提示文字（白色说明浮层、面板底部提示行均已去掉）
  - 一台主机一颗气泡、竖着排在右缘，**颜色取这台主机在首页卡片上的底色**，一眼能和首页贴片对上号；
    「当前正在显示」的那颗边框更粗更亮
  - **大小与外观在「全局设置」里调**：直径三档 **小 30 / 中 36 / 大 42**；边框颜色可选预设（默认白、
    浅蓝、浅绿、琥珀、玫红、浅灰）或用系统取色盘自定义，全部气泡一起生效
  - **多颗气泡位置互相独立**：每颗各自记住自己的高度与贴边（按主机 Id 存 `ui.json`），拖动其中一颗
    不会带动别的
  - 设置面板里是：**分辨率**（自适应 / 1280×720 / 1600×900 / 1920×1080）、**颜色深度**（16 / 24 / 32 位）、
    **气泡透明度**（0%–90% 滑杆，只调气泡表面、不影响里面的文字）
  - 面板底部固定三个等宽按钮 **全屏 / 恢复 / 最小化**：按钮位置不随模式变化，只改可用性——
    「全屏」= 直接进全屏（已全屏时置灰），「恢复」= 退出最大化/全屏一步回到初始的常态窗口（常态时置灰），
    「最小化」= 把主窗口收进任务栏、会话保持连接
  - 松手吸回最近的左右边缘；位置、竖直比例、透明度都会记住（存 `ui.json`）
  - 退出这两种模式也可以直接按 **Ctrl+Alt+Break**（与 mstsc 一致）或 `Esc`（焦点在 WPF 上时）
- **全局设置是标签页（不弹窗）**：标签栏右上角「设置」打开「全局设置」标签，里面有三块——
  **全局代理**、**悬浮气泡（大小 / 边框颜色）**、**全局快捷键**；快捷键默认 **Ctrl+Alt+M = 最小化 / 恢复**、
  **Ctrl+Alt+Break = 逐级退出全屏与最大化布局**，改完立即生效并写进 `ui.json`
  （`MinimizeHotkey` / `EscapeHotkey`，空串 = 这条功能不要热键）；录制时必须带 Ctrl / Alt / Win 之一，
  与别的程序撞车时状态栏会提示「热键被占用」。走的是 `RegisterHotKey`，远程画面全屏、焦点在 RDP 控件里照样管用
- **全局代理**：在「全局设置 → 全局代理」里配一份（HTTP / SOCKS，密码 DPAPI 落盘），
  主机配置「代理」页把**代理来源**选成「使用全局代理」即共用这份配置（列表与卡片显示「全局 ××」）；
  选「自定义代理配置」则照旧用主机自己填的那份（存 `ui.json` 的 `GlobalProxy`、`connections.json` 的 `UseGlobalProxy`）
- **启动首页是九宫格**：把已配置的远程主机按三列摆开（名称 / 地址 / 代理 / 运行状态），
  卡片高 120px、内容垂直居中，**单击卡片以常规模式连上**（不再自动最大化，想直接铺满就右键「最大化连接」），
  右键有「连接 / 最大化连接 / 测试连通性 / 编辑 / 卡片颜色 / 断开 / 重新连接」；「新建连接」在右上角
- **每张卡片是纯色底**：颜色按主机 Id 算一个伪随机色并固定下来（同一台主机每次启动都是同一个颜色），
  右键「卡片颜色」可改成 12 种预设色之一、或「更多颜色…」用系统取色盘自定义，也可选「自动」交回随机分配（存 `connections.json` 的 `CardColor`）
- 左侧会话列表 + 右侧多标签页，每个会话一个标签，可并行连接、随时切换
- **侧栏顺序可拖**：按住主机上下拖动即可调整次序，松手立刻写回配置（`connections.json` 的条目顺序）
- **配置页是可关闭的标签**：标题显示「配置 · 主机名」，跟着左栏选中的主机变；叉掉后可以从侧栏右键「编辑」或「新建连接」再挂回来
- 会话上右键出菜单：**连接 / 最大化连接 / 编辑 / 复制 / 删除主机 / 断开 / 重新连接**；断开与重连只在该主机有活动会话时可点，
  「编辑」= 在配置标签页里打开这台主机，「最大化连接」= 连上之后直接进最大化布局，省得再点一次顶栏，
  「复制」= 按这台主机的配置复制一份（名称加「副本」，代理与显示选项一并复制，回环地址另分配），
  「删除主机」= 确认后删掉配置（有活动会话先断开、有 `TERMSRV` 密码记录一并清除）
- **断开连接后回到首页九宫格**：点状态栏「断开」、关会话标签、或右键「断开」都会回主页，
  想重连直接点卡片，不用留在一块已经断掉的黑屏上
- **没有连上的会话时，「最大化 / 全屏」按钮是灰的**——进去只会看到空白或残影，也没有退出的入口
- **连接断开超过 15 秒会自动退出最大化/全屏**，回到普通布局（重连成功则取消计时）
- **网络抖动导致掉线会自动重连**：每 2~3 秒重试一次，总预算 15 秒；期间重连成功就继续用，超时就断开
- 侧栏宽度可拖动调整，会记住上次的宽度（存 `%APPDATA%\RemoteDesk\ui.json`）
- **窗口大小与位置会记住**：拖过边框、挪过位置后关掉再开，回到原处；上次是最大化就还开成最大化
- 控件高度紧凑：标签栏 30px，输入框/下拉框/按钮的上下内边距压到 3~4px，一屏能多放两行配置
- 侧栏与内容之间只留 1px 分割线，分隔条底色与侧栏一致，不像一条亮缝
- 顶部标签栏、配置页内层的「目标 / 代理 / …」标签栏都用与侧栏同一套深色，连成一条深色顶条
- 配置页与运行中的会话页同处一套标签体系
- **会话页没有自己的工具条**：连接状态、目标/隧道端点、「重新连接 / 断开」全在底部状态栏，画面从标签栏下方直接开始
- 自绘深色主题，程序图标与窗口标题统一为 RemoteDeskQR

**代理支持**

| 类型 | CONNECT | 认证 | 域名解析 | 说明 |
|---|---|---|---|---|
| 直连 | — | — | 本地 | 不用代理，行为等同原生 mstsc |
| HTTP | CONNECT 隧道 | Basic | 本地 | Squid / CCProxy / nginx stream 等正向代理。不支持 NTLM/Negotiate |
| SOCKS5 | CONNECT | 无认证 / 用户名密码 | 本地或远端 | RFC 1928 + RFC 1929，支持 IPv4/IPv6/域名 |
| SOCKS4 / 4a | CONNECT | USERID | 本地或远端 | 4a 扩展支持域名；不支持 IPv6 |

**远程桌面**

- 内嵌显示；默认让远端分辨率跟随标签页的实际像素尺寸，拖动窗口边缘时动态改分辨率，画面不变形也不断线
- 也可以关掉「动态分辨率」用固定分辨率（画面会按比例拉伸以填满标签页）
- 自定义分辨率，颜色深度 15/16/24/32 位
- 剪贴板、驱动器（可指定盘符）、打印机、智能卡、串口、POS 设备重定向
- 音频输出方向可选，支持麦克风录制重定向
- 桌面体验开关：壁纸、字体平滑、桌面组合、窗口拖动、菜单动画、主题
- 网络级别身份验证（CredSSP / NLA）可开关，证书校验可关闭
- 连接类型（调制解调器 → LAN）与自动重连
- RemoteApp：填程序路径可直连单个应用而非完整桌面

**工程特性**

- 密码**不写入 `.rdp` 文件、不进命令行**；内嵌模式下通过 `ClearTextPassword` 在进程内交给控件，落盘的是 DPAPI 加密密文
- 代理密码与目标密码用 **Windows DPAPI** 加密存储，密文绑定当前用户账户，拷到别的机器解不开
- 可选**写入 Windows 凭据管理器**，供"用系统 mstsc 打开"的备选模式免手输密码；每个连接用独立的回环地址隔离凭据条目，不覆盖你已有的 `TERMSRV/127.0.0.1`
- 配置存 `%APPDATA%\RemoteDesk\profiles.json`，写入采用临时文件 + 原子替换，损坏自动备份
- 代理握手失败给出**可读的中文诊断**（407/403/502、SOCKS 各返回码分别解释），不是一句 "连接失败"
- 连接前先做通道探测，代理认证/端口策略/目标可达三类问题在发起 RDP 之前就暴露

---

## 三、使用

### 运行

```bash
dotnet run --project src/RemoteDesk.App
```

或直接运行发布产物 `publish/RemoteDeskQR.exe`（需要 .NET 10 桌面运行时）。

### 配置一个带代理的连接

1. **目标** 页：填目标主机的地址（例如文档示例 `192.0.2.10`）和端口 3389。域名不需要本机解析。
2. **代理** 页：
   - 想用全局代理：**代理来源**选「使用全局代理」，再到顶栏「设置」的「全局设置」页里配那份代理
   - 想单独配：保持「自定义代理配置」，类型选 `SOCKS5 代理`（内网穿透最通用，推荐），
     代理服务器填代理的 IP 和端口（例如文档示例 `198.51.100.10:1080`），有认证就填账号密码
   - 保持勾选「由代理解析目标域名」—— 这样即使目标域名只有内网 DNS 认识也能连
3. 回到**首页右键这张卡片 → 测试连通性**，结果会显示在窗口底部状态栏（不弹窗），能看到建链耗时与卡在哪一段。
4. **首页右键卡片 → 连接**（或直接单击卡片），画面直接在右侧标签页里出现，密码已填好的话会自动登录。

### 常见代理填法

| 场景 | 类型 | 地址示例 |
|---|---|---|
| 公司 Squid 正向代理 | HTTP | `proxy.corp.local:8080` |
| 自建 SSH 转 SOCKS（`ssh -D 1080`） | SOCKS5 | `127.0.0.1:1080` |
| 内网跳板机上的 dante / 3proxy | SOCKS5 | `198.51.100.5:1080` |
| 老式 SOCKS4 服务 | SOCKS4 | `198.51.100.6:1080` |

---

### 免手输密码（可选）

内嵌模式下，只要「目标」页里填了密码，程序就在连接时直接把密码通过 `ClearTextPassword` 交给 RDP 控件，**不需要写任何凭据条目**，也就不会动你系统里已有的 `TERMSRV/*` 记录。

「写入 Windows 凭据管理器」这个开关只对**备选模式**（配置页的「用系统 mstsc 打开」）有意义——那种模式会把凭据写进系统凭据库让 mstsc 自己取用。

**为什么不会覆盖你已有的凭据**

mstsc 的凭据条目名是 `TERMSRV/<主机>`，**不含端口**。如果所有连接都用 `127.0.0.1`，它们会互相覆盖，还会顶掉你原有的 `TERMSRV/127.0.0.1`。所以本程序给每个连接分配一个独立的回环地址：

| 连接 | 隧道入口 | 凭据条目 |
|---|---|---|
| A 公司跳板 | `127.0.0.2:52341` | `TERMSRV/127.0.0.2` |
| B 测试机 | `127.0.0.3:52342` | `TERMSRV/127.0.0.3` |
| 你原有的 SSH 隧道 | `127.0.0.1:33890` | `TERMSRV/127.0.0.1`（完全不受影响） |

Windows 整个 `127.0.0.0/8` 都是回环地址，所以每条连接都能有自己独立的入口 IP。地址在新建连接时分配、写入配置文件，同一连接始终用同一地址。

**安全边界**

凭据以当前 Windows 账户可解密的形式存于系统凭据库，任何能以你的账户运行的程序都能读回这条明文密码。这是凭据管理器的固有特性，不是本程序引入的额外风险。机器若不是个人独占，建议不要开启，手动输入更稳妥。

---

## 四、已知限制（请务必看）

1. **UDP 传输不可用**。RDP 会协商 UDP 3389 来降低延迟，经代理后无法转发，自动回退 TCP。功能齐全，只是弱网下体验略降。
2. **域环境 + NLA 可能失败**。控件连的是 `127.0.0.x`，CredSSP 协商时 SPN 会是 `TERMSRV/127.0.0.x` 而不是真实主机名。域账户走 Kerberos 时可能认证失败。处理办法：
   - 优先用 **本地账户** 或 `主机名\用户名` 形式登录（走 NTLM，不受 SPN 影响）
   - 若仍失败，在「高级」页**关闭网络级别身份验证**，回退到传统 RDP 安全层（目标端需允许，且会降低安全性）
3. **证书必然不匹配**。隧道入口是 `127.0.0.x`，服务器证书签发对象是真实主机名。「高级」页的「忽略服务器证书不匹配」默认开启，否则每次连接都会弹证书警告。
4. **依赖 `mstscax.dll`**。该组件随 Windows 自带，但部分精简版 / PE / 升级残留的系统里，注册表有 CLSID、DLL 却不支持该版本（`CLASS_E_CLASSNOTAVAILABLE`），或整个组件被裁掉。程序不会只看注册表：它会对每个候选 CLSID 做一次真实的 `CoCreateInstance` + `IOleObject` 检查，从新版到旧版跳过不可用的版本，还会枚举本机实际注册的 ProgID 以兼容 v13+ 或更老版本。一个都不可用时，失败页会给出「用系统远程桌面打开」按钮，改用系统 mstsc（代理隧道照常生效）。探测还会核对 `InprocServer32` 确实指向系统 `mstscax.dll`，避免选中第三方控件；version 10 以下的老控件排到最后。控件拨号后最多等 30 秒，若始终没连上，失败页会给出带隧道连接数 / CLSID / COM 状态的诊断和降级按钮，不再无限白屏。
5. **HTTP 代理仅支持 Basic 认证**。要求 NTLM/Negotiate 的代理需要换 SOCKS 或让代理侧放行。
6. **企业代理常按端口放行**。CONNECT 到 3389 可能被策略拦截，返回 403 或 502。这需要在代理侧开通，客户端无法绕过。
7. **SOCKS4 不支持 IPv6**，也没有密码字段（只有 USERID）。
8. **凭据类型限制**（仅影响备选模式）。写入用的是 `CRED_TYPE_GENERIC` 而非 `CRED_TYPE_DOMAIN_PASSWORD`，原因见第七节。

---

## 五、排障

| 现象 | 原因 | 处理 |
|---|---|---|
| 双击后进程立刻退出（窗口不出现），报 `Failed to load app-local ICU: icuuc72.dll` 或 `UErrorCode: 2` | 全球化后端走了 ICU：系统自带的 `icu.dll` 是 64.2（.NET 10 要求的版本更高），或 app-local 三件套缺 `icudt72.dll`，或机器上设了 `DOTNET_SYSTEM_GLOBALIZATION_APPLOCALICU` 与本机 DLL 版本冲突 | v1.11.22a 起改用 Windows 原生 NLS，零 `icu*.dll` 依赖。自行维护分支请在 csproj 里加 `<RuntimeHostConfigurationOption Include="System.Globalization.UseNls" Value="true" />`；成因与判定见 [docs/FAQ-ICU-Globalization.md](docs/FAQ-ICU-Globalization.md) |
| 测试连通性报 407 | 代理要认证，或账号密码错 | 核对代理账号；若代理是 NTLM 认证，客户端不支持 |
| 测试连通性报 403 | 代理策略禁止 CONNECT 该端口 | 代理侧放行 3389 |
| 测试连通性报 502 / 504 | 代理连不到目标 | 目标地址/端口错，或目标在代理侧不可达 |
| SOCKS5 报「主机不可达」 | 代理解析不到域名 | 勾选/取消「由代理解析域名」换一种解析方式试试 |
| 白屏，且日志里 `tunnelConns` 恒为 0（控件压根没向隧道发起过 TCP） | 进程缺少 comctl32 v6 的 SxS 激活上下文：自定义 `app.manifest` 覆盖了 SDK 默认清单，却没声明 `Microsoft.Windows.Common-Controls` 依赖。承载 `mstscax.dll` 的 ActiveX 控件在这种情况下能创建、能挂上窗口句柄、能读写 `Server` / `RDPPort`（回读一致），但 `Connect()` 静默不拨号 | v1.11.12a 已修复（`app.manifest` 补上 v6 依赖声明）。自行维护分支请确认清单里有 `<dependency>` → `Microsoft.Windows.Common-Controls` v6。判定方法：`%APPDATA%\RemoteDesk\logs` 当天日志反复出现 `tunnelConns=0, bytesTo=0` |
| 不报错但一直白屏、状态栏停在「正在连接…」 | 控件拨号后没连上本地隧道：`RDPPort` 属性在该系统的控件上写不进去（于是拨到默认 3389）、选中了过旧控件，或 RDP 握手卡在代理链路 | 新版会对 Server / 端口做写入与回读校验，并在 30 秒后给出明确诊断（区分「隧道 0 连接」「连上了但没发数据」「发了数据但无响应」）；点「用系统远程桌面打开」即可正常连接，再把配置目录 `logs` 里的当天日志发回进一步定位 |
| 标签页一直停在「正在连接…」且 30 秒后变「连接失败」 | 控件没拿到窗口句柄，或代理链路卡住 | 看状态栏的隧道入口是否分配成功；失败文字的悬停提示里有完整探测报告，见限制第 4 条 |
| 「连接失败：ClassFactory 无法供应请求的类 (0x80040111)」 | 注册表里有 v12 CLSID，但本机 `mstscax.dll` 的类工厂不支持该版本（系统升级残留 / 精简镜像 / 第三方 RDP 客户端覆盖注册） | 新版本会自动跳过该 CLSID、回退到可用版本；若仍失败，点「用系统远程桌面打开」，或管理员命令行执行 `regsvr32 %WINDIR%\System32\mstscax.dll` 后重试。用 `--rdp-probe` 导出诊断报告可看到每个 CLSID 的 HRESULT 与 DLL 位数 |
| 连上了但画面很卡 | 走了 TCP 回退 | 正常现象，见限制第 1 条；可把「连接类型」调成 LAN 提高压缩效率 |
| 每次都弹证书警告 | 「忽略服务器证书不匹配」被关了 | 「高级」页重新打开 |
| 程序启动后列表是空的 | 配置文件损坏 | 会在同目录留 `profiles.json.corrupt-<时间戳>` 备份，重新建连接即可 |
| 勾了「记住密码」，连上后仍停在登录界面要输密码（用户名已自动填好） | 两个原因叠加：① 目标只支持传统 RDP 安全层（拒绝 TLS/CredSSP），而配置里开着 NLA 时控件会静默降级，并且**不再把明文密码发出去**；② `ClearTextPassword` 是 non-scriptable 成员，后期绑定写不进去，必须走 `IMsTscNonScriptable` 强类型接口 | v1.11.12b 已修复：连接前先发 X.224 协商探测目标安全层，发现不支持 TLS 就自动关闭 NLA，并通过 `IMsTscNonScriptable` 交密码。当天日志会出现「目标只支持传统 RDP 安全层…已自动关闭 NLA」。仍要复现时可用 `--ui-no-nla` 强制关闭 NLA 对比 |

`%APPDATA%\RemoteDesk\` 是配置目录，界面右下角「打开配置目录」可直达。运行日志会自动写到其中的 `logs\yyyy-MM-dd.log`（含控件版本、端口回读、隧道连接数与字节数），排查另一台电脑的连接问题时把当天日志一起发回即可。

---

## 六、项目结构

```
RemoteDesk.sln
├─ src/
│  ├─ RemoteDesk.Core/                 核心库（无 UI 依赖，可单独复用）
│  │  ├─ Proxy/
│  │  │  ├─ IProxyConnector.cs         连接器抽象 + ProxyConnection
│  │  │  ├─ DirectConnector.cs         直连
│  │  │  ├─ HttpConnectConnector.cs    HTTP CONNECT + Basic 认证
│  │  │  ├─ Socks5Connector.cs         RFC 1928 / 1929
│  │  │  ├─ Socks4Connector.cs         SOCKS4 / 4a
│  │  │  ├─ ProxyIo.cs                 逐字节读取，避免吞掉隧道数据
│  │  │  ├─ ProxySocket.cs             带硬超时的 Socket 封装
│  │  │  └─ ProxyConnectorFactory.cs   工厂 + 参数校验
│  │  ├─ Tunnel/
│  │  │  ├─ TunnelServer.cs            本地 TCP 监听 + 全双工转发 + 字节统计
│  │  │  └─ LoopbackAddressPool.cs     回环地址分配（用于隔离凭据条目）
│  │  ├─ Rdp/
│  │  │  ├─ RdpFileBuilder.cs          .rdp 生成（UTF-16LE + BOM）
│  │  │  ├─ RdpLauncher.cs             备选模式：启动系统 mstsc
│  │  │  └─ ConnectivityTester.cs      通道探测
│  │  ├─ Models/                       ConnectionProfile / ProxySettings / RdpOptions / ProfileStore
│  │  └─ Security/
│  │     ├─ DpapiProtector.cs          P/Invoke CryptProtectData
│  │     └─ WindowsCredentialStore.cs  P/Invoke CredWrite / CredRead / CredDelete
│  └─ RemoteDesk.App/                  WPF 外壳
│     ├─ Interop/
│     │  ├─ RdpActiveXHost.cs          mstscax.dll 控件宿主（AxHost）
│     │  ├─ RdpControlProbe.cs         真实激活探测 + CLSID 回退 + 诊断报告
│     │  └─ ComDyn.cs                  IDispatch 后期绑定读写控件属性
│     ├─ Sessions/EmbeddedSession.cs   一条内嵌会话 = 隧道 + RDP 控件
│     ├─ Views/                        ProfileEditor / SessionTabView
│     └─ MainWindow.xaml               侧栏 + 多标签页 + 状态栏
└─ tests/
   └─ RemoteDesk.SelfTest/             内置 mock HTTP/SOCKS 代理的端到端自测
```

### 构建

```bash
dotnet build RemoteDesk.sln -c Release
dotnet publish src/RemoteDesk.App -c Release -o publish
```

### 自测

```bash
dotnet run --project tests/RemoteDesk.SelfTest
```

自测会启动真实的 mock 代理（HTTP、SOCKS5、SOCKS4a）与回显服务器，逐项验证握手字节、认证头、ATYP 取值、隧道双向转发与并发，以及回环地址绑定和 Windows 凭据的写入/读取/覆盖/删除，共 21 项。自测用的账号口令均为本地 mock 的占位字符串，不是真实凭据。

下面诊断命令里的地址都是 RFC 5737 文档网段示例（如 `192.0.2.10`），实际使用时由调用方传入真实主机；口令只作为命令行参数临时提供，不要写进仓库或脚本。

```bash
# 控件兼容性诊断（换一台电脑连不上时先跑这个，不需要界面、不联网）：
# 报告列出系统版本、进程位数、两份 mstscax.dll 的位数/版本，以及每个候选 CLSID
# 的 CoCreateInstance HRESULT；SELECTED 就是程序最终选用的控件版本
publish/RemoteDeskQR.exe --rdp-probe %TEMP%\rd-probe.txt

# 自检：模拟「本机一个可用控件都没有」，验证失败提示与「用系统远程桌面打开」按钮
publish/RemoteDeskQR.exe --ui-no-control %TEMP%\rd-no-control.txt

# 自检：模拟「控件能创建但拨号后毫无反应」（另一台电脑的白屏），
# 验证超时后会给出中文诊断与降级按钮，而不是永远停在「正在连接…」
publish/RemoteDeskQR.exe --ui-stall %TEMP%\rd-stall.txt

# 界面自检：加载 XAML、捕获数据绑定错误、输出截图
publish/RemoteDeskQR.exe --smoke-test %TEMP%\rd-smoke.txt

# 内嵌会话自检：真连一台主机，确认画面确实渲染在标签页里并截图
publish/RemoteDeskQR.exe --ui-connect 192.0.2.10 3389 user %TEMP%\rd-ui.txt <密码>

# 侧栏拖动自检：注入真实鼠标事件拖分隔条，比对拖动前后侧栏宽度
publish/RemoteDeskQR.exe --ui-drag %TEMP%\rd-drag.txt 120

# 右键菜单自检：在第一个会话上打真实右键，回读菜单状态并截图
publish/RemoteDeskQR.exe --ui-menu %TEMP%\rd-menu.txt

# 测试连通性自检：结果必须只出现在状态栏（不弹窗），另用一条不完整配置再测一次
publish/RemoteDeskQR.exe --ui-test "UI 自检会话" %TEMP%\rd-test.txt

# 全局快捷键自检：默认组合能把窗口收起/还原 → 改成 Ctrl+Shift+F9 后立刻生效并落盘 →
# 空串 = 不注册 → 打开「全局设置」标签页截图。测试前后自动备份并还原 ui.json
publish/RemoteDeskQR.exe --hotkeys %TEMP%\rd-hotkeys.txt

# 显示模式自检：普通 → 最大化布局 → 全屏 → 还原，量面板可见性与窗口样式；
# 中间用真实鼠标把悬浮气泡往下拖 60px、右键弹面板再右键收起、单击确认最小化、双击确认只切换、
# 拉一次透明度、最小化再从任务栏还原、点「退出最大化」，最后按两次 Ctrl+Alt+Break 验证热键逐级退出
publish/RemoteDeskQR.exe --ui-modes %TEMP%\rd-modes.txt

# 首页 / 最大化连接自检：确认首页九宫格、卡片数、点卡片连上并进入最大化布局；
# 随后验证「断开后自动重连」与「断开超 15 秒自动退出最大化」
publish/RemoteDeskQR.exe --ui-home "192.0.2.10" %TEMP%\rd-home.txt

# 窗口几何记忆自检：摆一个特定矩形 → 等防抖落盘 → 新开窗口验证还原 →
# 再验证「最大化时存的是还原态矩形」。测试前后自动备份并还原 ui.json / profiles.json
publish/RemoteDeskQR.exe --ui-geom %TEMP%\rd-geom.txt

# 活体会话下的全屏：连上后切最大化布局、全屏、再还原，比对远端分辨率是否跟随；
# 并在全屏里用气泡面板把远端分辨率改成 1600×900 再切回自适应
publish/RemoteDeskQR.exe --ui-connect 192.0.2.10 3389 user %TEMP%\rd-fs.txt <密码> --ui-fs
```

---

## 七、第三方组件与许可

原创代码采用 **Apache License 2.0**（见 `LICENSE`）。本仓库及发布包**不包含任何第三方二进制**：
RDP 引擎复用目标机器 Windows 自带的 `mstscax.dll`（Microsoft RDP Client ActiveX 控件），
界面与运行时依赖目标机器已安装的 .NET 10 Desktop Runtime（MIT）；两者都由系统/运行时提供，
不随本项目分发。协议格式依据公开的 Microsoft Open Specifications（MS-RDPBCGR、MS-CSSP 等）实现，
项目里的 COM / Win32 互操作声明依据公开 API 文档独立编写，未复制第三方源码。

组件清单、版权归属、运行时依赖与许可证全文见 `THIRD_PARTY_NOTICES.md` 和 `licenses/` 目录。
再分发源码或发布包时，请一并保留 `LICENSE`、`THIRD_PARTY_NOTICES.md` 与 `licenses/`。

---

## 八、实现要点备忘

**代理与隧道**

- **HTTP CONNECT 响应必须逐字节读**到 `\r\n\r\n`。用 StreamReader 会预读并吞掉隧道里的首批数据，导致 RDP 握手莫名卡死。
- **SOCKS5 应答里的 BND.ADDR/BND.PORT 必须读掉**，否则残留字节会污染后续 RDP 流。
- **回环地址是隔离凭据的唯一手段**。`TERMSRV/<host>` 不含端口，因此不能靠"换端口"区分连接，只能换 IP。`127.0.0.0/8` 整段都是 loopback，`TcpListener` 绑 `127.0.0.2` 可直接工作（已在自测中验证）。
- 隧道两个方向任一端 EOF 即整体结束——RDP 是长连接，不需要 TCP 半关闭语义。

**内嵌 RDP 控件（踩坑记录）**

- **控件必须在「已挂进可见父窗口」之后才创建句柄。** 如果在没有父窗口时调用 `CreateControl()`，AxHost 会做一次没有容器的 OLE 就地激活，之后即使再挂到 `WindowsFormsHost` 里，控件表面上还活着，但 `IsHandleCreated` 永远是 false、`Connect()` 静默无事发生。正确顺序是：`Panel.Controls.Add(ax)` → `WindowsFormsHost.Child = panel` → 布局完成 → 等 `HandleCreated` → 再 `Connect()`。
- **动态分辨率失败不要一票否决。** 连接刚建立、远端正在切换桌面时，`UpdateSessionDisplaySettings` 经常打不进去；
  早期实现第一次失败就把 `_resizeUnsupported` 置真，整场会话都退化成「按比例缩放 + 灰边留白」，
  远端任务栏被压到画面底边，看着就像本地状态栏花了。现在改成计失败次数、成功即清零，
  并在 `Connected` 之后补推一次，保证远端画布与控件尺寸一致。
- **`WindowsFormsHost` 不能是 `Collapsed`。** 隐藏状态下不会创建子窗口，上面的等待永远等不到。会话标签页一开始就让承载层可见，连接过程的画面由控件自己画（它本来就会显示系统原生的进度画面）。
- **WPF 里同时存在 `System.Windows.Application` 和 `System.Windows.Forms.Application`**，跨 `UseWPF` + `UseWindowsForms` 的项目里必须写全名，否则 CS0104。
- **不要用强类型互操作。** `aximp` / `tlbimp` 依赖 Windows SDK，且不同系统暴露的 `AdvancedSettings` 层数不一样（v2 / v3 / … / v9）。直接用 `IDispatch` 后期绑定，某个属性不存在就跳过，兼容性最好。
- **`CallSite` 必须按成员名各建一个。** 绑定器把名字编译进委托，复用同一个站点会让所有属性都写到第一个名字上。`SetMember` 用 `Action<CallSite, object, object>`，`InvokeMember` 用 `Action<CallSite, object>`，签名不能混。
- **桌面体验那 6 个开关在新版控件上已经不存在了。** `DisableWallpaper` / `DisableFullWindowDrag` / `DisableMenuAnims` / `DisableThemes` / `AllowFontSmoothing` / `AllowDesktopComposition` 在 v12 的 `IMsRdpClientAdvancedSettings` 里查不到，它们被合并成一个位掩码 `PerformanceFlags`（位定义见 MS-RDPBCGR 2.2.1.11）。`.rdp` 文件里仍然写独立的 `disable wallpaper:i:` 等键名，那是文件格式层，mstsc 自己会折算。
- **`ClearTextPassword` 挂在比较深的 `AdvancedSettings` 层**（实测 v12 是 `AdvancedSettings9`），逐层往下试。
- **动态改分辨率用 `UpdateSessionDisplaySettings`，它在 IDispatch 上是 7 个参数，不是文档写的 6 个。**
  第 7 个传 0 即可。参数是「宽、高、物理宽、物理高、桌面缩放因子、设备缩放因子、保留」，
  调用后 `DesktopWidth/DesktopHeight` 立即变成新值且连接不断——这是 mstsc 拖动窗口边框时的真实行为。
  直接给 `DesktopWidth/DesktopHeight` 赋值在已连接状态下会抛 COMException，只能连接前设。
- **`GridSplitter` 必须和目标列处于同一个 Grid。** 它的 `ResizeBehavior="PreviousAndNext"` 是按
  **直接父级 Grid 的列**解析相邻列的，一旦为了放一条 1px 视觉线而把它包进嵌套的 `Grid`/`Panel`，
  父级就变成只有隐式一列的容器，上一列／下一列都不存在，结果就是**鼠标按住完全没反应、且不报任何错**。
  正确写法：视觉线用一个 `Border`（`IsHitTestVisible="False"`）铺在底层，`GridSplitter` 作为主体 Grid 的
  直接子元素、`Grid.Column` 指到分隔列，两者叠在同一列。
- **`GridSplitter` 拖完会把两侧列都改成固定像素宽**，星号列因此失去弹性，窗口再放大右侧会空出来。
  处理办法是拖完把内容列重新设回 `new GridLength(1, GridUnitType.Star)`，只让侧栏保持固定宽度。
- **`GridSplitter` 拖动的自检只能靠注入真实鼠标事件。** `GridSplitter` 没有可编程的拖动 API，
  `--ui-drag` 用 `SetCursorPos` + `mouse_event` 分步移动来模拟拖动，再比对侧栏 `ActualWidth` 的前后值。
- **分隔条别用浅色。** 侧栏是深色、会话页也是深色，中间留一条浅色列会在两侧深色之间显成一道亮缝。
  做法是给分隔列铺一层与侧栏同色的 `Border`，只在右缘留 1px 分割线，视觉上分隔条直接并入侧栏；
  可见宽度 4px 就够，拖动热区用负 `Margin` 撑到约 10px。
- **`StaticResource` 只能引用同一字典里前面已定义的资源。** 在 `App.xaml` 里新增样式时若引用文件后段的
  画刷（如 `SidebarTextBrush`），解析结果是 `UnsetValue`，而且加载时不报错——要等窗口布局、把该样式应用到
  控件时才抛「`{DependencyProperty.UnsetValue}` 不是属性 'Foreground' 的有效值」。这类样式里的颜色直接
  写字面值最省事。
- **`App.xaml` 里的隐式 `TextBlock` 样式会盖掉从父元素继承来的前景色。** 它的 Setter 优先级高于继承值，
  所以深色底上的 `TabItem` 会变成「深底深字」。解决办法是在模板的 `ContentPresenter.Resources` 里再定一层
  隐式 `TextBlock` 样式（局部作用域胜出），用 `AncestorType` 绑定回控件的前景色；直接给 `ContentPresenter`
  设 `TextBlock.Foreground` 没用，那只是继承值。
- **关会话要先断开再析构。** `Panel.Dispose()` 会连带销毁 AxHost 持有的 COM 对象，之后 `Disconnect()` 就是在已释放对象上调用。顺序：移出可视树 → 控件自己走完 RDP 断开 → 再 Dispose。

**最大化布局 / 全屏**

- **全屏必须按「`WindowStyle=None` → 回到 `Normal` → `Maximized`」的顺序改。** 已经最大化的窗口直接改
  `WindowStyle` 会沿用按「带边框」算出的工作区尺寸，结果既铺不满屏幕、也盖不住任务栏。
- **全屏时不要指望 `Esc`。** 键盘被内嵌的 RDP 控件拿走，WPF 根本收不到按键，所以用 `RegisterHotKey`
  注册系统级热键 `Ctrl+Alt+Break`（与 mstsc 一致），在 `HwndSource` 的 `WndProc` 里处理 `WM_HOTKEY`。
  `Esc` 只作为焦点还在 WPF 上时的兜底。
- **录制热键之前必须先把已注册的组合注销掉。** `RegisterHotKey` 占住的组合会被系统直接吞掉，
  窗口根本收不到 `KeyDown`；不先 `UnregisterHotKey` 的话，用户在设置里按「当前正在用的那个」组合录不进去。
- **WPF 的 `Key` 枚举里没有 `Break`。** `VK_CANCEL`（0x03）那个键叫 `Key.Cancel`，配置里仍按习惯写成
  `Ctrl+Alt+Break`，解析时映射到 `Key.Cancel`——不映射的话这条会解析成 null，静默不注册（实测踩过）。
- **「最大化」与「全屏」是两个不同的东西**：前者只藏侧栏、状态栏、标签栏，保留窗口标题栏；后者连窗口边框、
  标题栏一起藏掉。两者都用同一套 `ApplyChrome()` 算可见性，避免状态互相打架。
- **折叠侧栏列时先放掉 `MinWidth`。** 列上设了 `MinWidth=180` 时，`Width=0` 依然会被撑到 180。
- **全屏后 RDP 控件会跟着变大**，走的是和拖动窗口边框同一条 `UpdateSessionDisplaySettings` 路径，
  实测 1264×720 → 1920×1080 → 退回 1042×686，全程 `Connected=1`、隧道端口不变。
- **截图取景要用客户区尺寸**（`window.Content` 的 `ActualWidth/Height`）和 `PointToScreen(0,0)`，
  `Window.ActualHeight` 会把标题栏高度算进去、连带截进窗口下方别的程序。

**悬浮气泡（常态 / 最大化 / 全屏都有）**

- **不能画在主窗口里。** 内嵌 RDP 控件是 `HwndHost` 子窗口，同一窗口里的 WPF 元素一律被它盖住（空域问题）。
  气泡做成独立的无边框透明 `Window`（`AllowsTransparency` + `ShowActivated=false`），自然浮在上面；
  `Topmost` 只在最大化/全屏时打开——常态下置顶会跑到别的程序前面挡人。
- **三种状态同一个形状。** 窗口宽 = 半径，`Border` 宽 = 窗口宽 + 半径、右 Margin = -半径，
  多出来的那一截被窗口边界裁掉，看上去就是贴在边上的半圆（露出 15×30 DIP）；
  常态只是把这块「窗口边缘」换成内容区右缘，所以看起来和全屏时完全一样。
- **拖动必须用屏幕坐标算位移。** 拿窗口内坐标算会出现「窗口跟着走、局部坐标不变」，位移被自我抵消（实测拖 60px 只走 30px）。
  改成 `GetCursorPos` 换 DIP 后，拖 60px 就是 60px。
- **改分辨率**直接调 `UpdateSessionDisplaySettings`（7 参），不断线；「自适应」= 打开 `DynamicResolution` 并按控件尺寸重设。
- **颜色深度不能在线改**，只能改 `Profile.Options.ColorDepth` 后重连，所以面板里先弹确认框。
- **「建链耗时」不是 RDP 的往返延迟。** 复用 `ConnectivityTester`：走同一条代理路径重新建立一次
  「本机 → 代理 → 目标 3389」的 TCP 连接，量的就是这个建链过程，天然比画面往返大（面板上所以写「建链」
  而不是「延时」）。驱动方式：`DispatcherTimer` **每 10 秒采一次、攒 3 个取平均、每 30 秒刷一次**
  （`TryAverageLatency`，三次都失败才转灰）；面板标题那行数字与圆点同源（`ApplyLatency` 一起写），
  只有还没测过时才在打开面板时临时补测一次。采样只在气泡可见且有已连接会话时运行，气泡收起 / 最小化就停。
- **透明度用 `Background` 的 alpha 调，不要设 `Opacity`。** 整块 `Opacity` 会把面板和圆点一起压暗，
  只改表面画刷的 alpha 才能做到「背景更透、内容还清楚」。
- **气泡面板里的「最小化」只是把主窗口收进任务栏**，会话与隧道都不动；从任务栏还原后靠 `StateChanged`
  把气泡重新贴回内容区右缘（owned 窗口在宿主最小化时会被系统一起藏起来）。
- **面板底部三个按钮位置固定，只改 `IsEnabled`**（全屏 / 恢复 / 最小化），文案不随模式变。
  「恢复」= `ExitFullscreen()` + `SetLayoutMaximized(false)`，一步回到常态，和「断开 15 秒」那条回收路径同源。
- **按钮文字的颜色要绑回 `Button.Foreground`。** App 级隐式 `TextBlock` 样式会把文字刷成深色，深底上等于隐形；
  只在模板的 `ContentPresenter.Resources` 里覆盖并不保险（实测对显式 `<TextBlock>` 内容不生效），
  得在 `TextBlock` 上写 `Foreground="{Binding Foreground, RelativeSource={RelativeSource AncestorType=Button}}"`，
  这样禁用态（`IsEnabled=False`）也能跟着一起变浅灰。
- **单击 / 双击要自己拆时序。** 单击是「最小化」，双击是「切换」，直接抬手就最小化会把双击的第一下当成单击；
  所以抬手后先起一个 `GetDoubleClickTime()` 的 `DispatcherTimer`，没等到第二下才真的最小化，
  双击的第二下 `MouseDown`（`ClickCount >= 2`）里停掉计时器并置 `_suppressClick`。
  位移超过 4px 记为拖动，抬手既不算单击也不算双击。
- **右键当开关时不能问 `IsOpen`。** `StaysOpen=False` 的 `Popup` 在「按下」阶段就把自己关了，
  等 `MouseUp` 再判断永远是「本来就是关着的」，结果右键关不掉面板。改成在 `Popup.Closed` 里记
  `Environment.TickCount64`，`MouseUp` 时若面板 400ms 内刚关过，就认定这次是「收起」，不再弹回来。

**首页九宫格**

- `UniformGrid Columns="3"` 就是九宫格；但**卡片要显式给 `Height` + `VerticalAlignment=Top`**，
  否则 `ScrollViewer` 会把内容拉到视口高度，一张卡片能把整行占满。
- 卡片用 `ItemsControl` 而不是 `ListBox`：不需要选中态，单击即连接；右键菜单里的 `DataContext`
  天然是那张卡片的 `ConnectionProfile`。
- 右键时先把该主机设成 `SelectedProfile`，否则主窗口的「断开/重连」会作用在别的配置上。

**连接生命周期**

- **自动重连**只针对「非用户发起」的 `Disconnected`：用户点断开/关闭标签会先 `CancelAutoReconnect`。
  循环里每次 `ReconnectAsync`（重建隧道 + 控件），预算 15 秒；成功即停，超时写一条日志后保持断开。
- **断开 15 秒退出最大化/全屏**与自动重连共用同一个 15 秒窗口：重连成功就取消计时，失败则由计时器
  把布局收回普通模式（全屏先退最大化，再退普通，与热键逐级退出保持一致）。
- 只有「真的连上过」才启动这个计时（`_sawConnectedSession`），否则只开过程序、没连过任何主机的场景
  会被无端踢出布局。

**窗口位置与尺寸记忆**

- 存的是**还原态矩形**：最大化/最小化时 `Left/Top` 是撑满或 -32000，只有 `RestoreBounds` 才是用户心里那个窗口尺寸；
  否则「最大化着关掉」会记下一整块屏幕，下次开窗就是满屏。
- **还原前必须夹回当前虚拟屏幕**（`SystemParameters.VirtualScreen*`）：换了分辨率、拔了副屏，旧坐标可能整块落在屏幕外，
  窗口看起来像没启动。还要保证至少 160×80 的标题栏留在屏内，用户才抓得住。
- **落盘要防抖**：`SizeChanged` / `LocationChanged` 在拖边框时每像素都触发，直接写文件会把磁盘刷爆；
  攒 0.8 秒再写，关窗时再强制写一次。
- 自检时先备份 `ui.json` / `profiles.json`，跑完原样还原，不让测试数据污染真实配置。
- 关掉第一个窗口再开第二个（模拟重启）时必须把 `ShutdownMode` 改成 `OnExplicitShutdown`，
  否则默认的「最后一个窗口关闭即退出」会直接把进程干掉，报告都来不及写。

**.rdp 与凭据**

- **`.rdp` 必须是 UTF-16 LE 带 BOM**，且行格式为 `key:type:value`，冒号后不能有空格。
- **写 RDP 凭据用 `CRED_TYPE_GENERIC`，不用 `CRED_TYPE_DOMAIN_PASSWORD`**。实测 Windows 11 上后者通过
  `CredWrite` 写入返回 87（ERROR_INVALID_PARAMETER），用系统自带 `cmdkey` 不带 `/generic` 写入同样失败；
  GENERIC 则读写删全部正常，且正是社区长期使用的 `cmdkey /generic:TERMSRV/<host>` 免密方案所用的类型。
  密码按 UTF-16 LE 存入 `CredentialBlob`。
