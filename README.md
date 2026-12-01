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
2. **远程画面直接画在程序自己的标签页里**，不弹独立的 mstsc 窗口，可同时开多个会话来回切换。

首次启动不预置任何主机、账号或口令：在「主页 → 新建连接」录入目标信息；目标密码与代理密码用 Windows DPAPI 加密后仅保存在本机（`%APPDATA%\RemoteDesk`）。公开仓库不含任何内网地址、测试凭据或历史截图。

## 版本与依赖

| 项目 | 版本 | 说明 |
| --- | --- | --- |
| RemoteDeskQR | **v1.12.1a** | 当前发布版本（2026-12-01） |
| .NET | 10.0（`net10.0-windows`） | 运行时与 UI 框架（WPF + WinForms） |
| RDP 引擎 | `mstscax.dll`（Windows 自带） | 与系统 mstsc 用的同一个控件 |
| 第三方 NuGet 包 | 无 | 未引用任何第三方依赖 |
| 运行环境 | Windows 10 / 11 x64 | 框架依赖发布，需 .NET 10 桌面运行时 |

安装包见 [Releases](https://github.com/Lenymc/RemoteDeskQR-Windows/releases/latest)。

## 主要功能

- **代理**：HTTP CONNECT（Basic）/ SOCKS5 / SOCKS4a / 直连，支持多条全局代理并复用；目标域名可交给代理端解析
- **多会话**：左侧会话列表 + 多标签页，画面内嵌显示，可并行连接、随时切换；首页九宫格一键连接
- **远程桌面**：动态 / 固定分辨率、颜色深度、剪贴板 / 驱动器 / 打印机 / 智能卡 / 音频重定向、RemoteApp、NLA 开关
- **显示与交互**：最大化、全屏、悬浮气泡（可拖动、调大小、改颜色）、全局快捷键、窗口位置与侧栏宽度记忆
- **开机唤醒**：连接前探测目标主机，不在线时经 SOCKS5 中继让服务端发开机魔包，等 PVE 上线后再建会话
- **安全**：密码不写入 `.rdp` 文件、不进命令行，DPAPI 加密落盘；连接前先做通道探测并给出可读诊断

## 使用

1. 运行 `publish/RemoteDeskQR.exe`（需 .NET 10 桌面运行时），首页点「新建连接」填目标地址与端口。
2. 在「代理」页选直连或配置 HTTP / SOCKS 代理；域名解析方式按代理能力选择。
3. 首页右键卡片 →「测试连通性」确认链路，再右键 →「连接」，画面直接出现在标签页里。

配置与日志存 `%APPDATA%\RemoteDesk\`（`profiles.json` / `ui.json` / `logs`）。

## 已知限制

- 经代理时 RDP 的 UDP 传输不可用，自动回退 TCP；弱网下延迟略高。
- HTTP 代理仅支持 Basic 认证；SOCKS4 不支持 IPv6。
- 域环境 + NLA 走 Kerberos 时可能因 SPN 不匹配失败，建议用本地账户或在「高级」页关闭 NLA。
- 依赖系统自带的 `mstscax.dll`；精简版系统若缺失，可用「用系统远程桌面打开」降级（代理隧道照常生效）。

## 许可

原创代码采用 **Apache License 2.0**（见 `LICENSE`）。项目不分发任何第三方二进制；RDP 引擎复用 Windows 自带的 `mstscax.dll`，运行时依赖 .NET 10 Desktop Runtime。组件清单与许可全文见 `THIRD_PARTY_NOTICES.md` 和 `licenses/`，再分发时请一并保留。
