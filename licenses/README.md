# licenses/ 目录说明

- `DOTNET-RUNTIME-MIT.txt`：.NET 10 SDK / Desktop Runtime 的 MIT 许可证全文。
  仅作为构建 / 运行依赖被引用，本仓库与发布包都不分发 .NET 运行时二进制。
- 根目录 `LICENSE`：本仓库原创代码采用的 Apache License 2.0 全文。
- 其它运行时依赖（Windows 自带的 `mstscax.dll`、Windows SDK 的 Win32 / COM API、
  Windows 凭据管理器与 DPAPI）属于目标机器 Windows 的组件，受 Microsoft 软件许可
  条款约束，不由本项目分发，因此没有需要随附的第三方许可证全文；详见
  `THIRD_PARTY_NOTICES.md`。

本仓库不含任何第三方二进制，也没有从其它开源项目移植的源码文件。
若以后引入第三方组件，请在此目录放入对应许可证全文，并同步更新
`THIRD_PARTY_NOTICES.md`。
