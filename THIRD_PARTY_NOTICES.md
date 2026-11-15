# 第三方组件与许可声明

本仓库的原创代码采用 **Apache License 2.0**（见根目录 `LICENSE`）。
**本仓库及发布包不包含任何第三方二进制**：RDP 引擎复用目标机器 Windows 自带的
`mstscax.dll`，界面与运行时依赖目标机器已安装的 .NET 10 Desktop Runtime；
二者都由系统 / 运行时提供，不随本项目分发。下面列出全部外部依赖、版权归属与许可证出处。

## 1. 构建与运行时依赖（均不随仓库分发）

| 组件 | 版本 / 来源 | 用途 | 许可证 | 许可证全文 |
| --- | --- | --- | --- | --- |
| .NET 10 SDK / Desktop Runtime | Microsoft .NET 10（`net10.0-windows`） | WPF / WindowsForms 界面、CLR、基础类库 | MIT | `licenses/DOTNET-RUNTIME-MIT.txt` |
| Microsoft RDP Client ActiveX（`mstscax.dll`） | 目标机器 Windows 自带，与系统 mstsc 同一控件 | RDP 协议栈、认证与画面渲染 | Microsoft 软件许可条款（Windows 系统组件） | 不由本项目分发，无需随附 |
| Windows SDK / Win32 与 COM API | 目标机器 Windows | DPAPI、凭据管理器（CredWrite/CredRead）、UI Automation、SendInput、WH_CBT 等互操作声明 | Microsoft 软件许可条款；仅使用公开头文件 / 文档中的常量与函数签名 | 不由本项目分发，无需随附 |
| Microsoft Open Specifications（MS-RDPBCGR、MS-CSSP 等） | 公开协议文档 | X.224 安全协商探测、`.rdp` 键名、性能标志位定义 | 文档仅作实现参考，未复制文档或第三方代码 | 不适用 |

发布包为**依赖框架（framework-dependent）**产物，只含本项目自行编译的
`RemoteDeskQR.exe`、`RemoteDesk.Core.dll`、调试符号与运行配置；目标机器需自行安装
.NET 10 Desktop Runtime。工程文件里没有任何 `PackageReference`，仓库内也没有随附的
第三方 DLL、静态库或原生库。与同系列 Android 版不同，Windows 版**不使用** FreeRDP /
OpenSSL 及其二进制。

**版权归属**：.NET 及 Windows SDK 归 Microsoft / .NET Foundation 及其贡献者；
`mstscax.dll` 归 Microsoft。本项目不主张对上述组件的任何权利。

## 2. 源码归属与改写说明

- 全部 C# / XAML 源码为本项目原创：代理握手（HTTP CONNECT、SOCKS4/4a、SOCKS5）、
  本地回环隧道、RDP 控件宿主与后期绑定、X.224 协商探测、凭据框自动填充等实现，
  均依据公开协议文档与 Windows API 文档独立编写，未复制第三方源码。
- 未从 FreeRDP、OpenSSL 或其它开源项目移植任何源文件，因此没有需要保留的上游
  版权声明，也没有需要随附的 `NOTICE` 文件。
- `tests/RemoteDesk.SelfTest` 中的账号与口令均为本地 mock 的占位字符串，不是真实凭据。

## 3. 商标与名称

`RemoteDeskQR` 与程序图标为本项目自有标识。Microsoft、Windows、.NET、
「远程桌面连接 / mstsc」等名称仅在文档中作描述性引用，不表示获得 Microsoft 授权或背书；
RDP 协议格式依据公开的 Microsoft Open Specifications 实现。

## 4. 再分发注意事项

重新分发本项目的源码或发布包时，请一并保留 `LICENSE`、本文件以及 `licenses/` 目录，
发布包（zip）中同样附带了这些文件。若日后引入第三方 NuGet 包 / 原生库，或改为自带运行时
（self-contained）发布，必须同步更新本清单并补齐相应许可证全文与 NOTICE。
