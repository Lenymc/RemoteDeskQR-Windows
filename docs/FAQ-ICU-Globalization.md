# FAQ：.NET 10 启动时 ICU 全球化加载失败

> 适用：RemoteDeskQR（.NET 10 / C# WPF）在 Windows 10 19045（22H2）及同类低版本系统上启动即退出。
> 记录日期：2026-11-22

## Q1：程序双击后闪退，日志显示 `Failed to load app-local ICU: icuuc72.dll`，这是 RDP 功能的问题吗？

不是。这是 .NET 运行时的**全球化组件（ICU）加载失败**，发生在 CLR 初始化阶段，还没进入任何业务代码。与代理、RDP 引擎、连接逻辑无关。

典型报错：

```
Process terminated.
Failed to load app-local ICU: icuuc72.dll
   at System.Globalization.GlobalizationMode.LoadAppLocalIcu(...)
   at System.Globalization.GlobalizationMode.LoadIcu()
```

## Q2：为什么装了 .NET 10 还是报 ICU 错？

Windows 10 19045 自带的 `C:\Windows\System32\icu.dll` 是 **ICU 64.2**（2023 年编译），而 .NET 10 的全球化组件需要更新的 ICU 数据格式。加载旧版时抛 `UErrorCode: 2`（数据格式不兼容），进程直接崩溃（退出码 `0xC0000409`）。

## Q3：程序目录里明明有 `icudt72.dll`，为什么删掉它就崩？

`icuuc72.dll` / `icuin72.dll` / `icudt72.dll` 是**配套的一套**（来自 `Microsoft.ICU.ICU4C.Runtime 72.1.0.3`），必须同时存在：

- `icuuc72.dll`：公共库
- `icuin72.dll`：国际化组件
- `icudt72.dll`：约 30MB 的数据文件

`icuuc72.dll` 内部依赖 `icudt72.dll`。数据文件一缺，`icuuc72.dll` 就加载失败；.NET 的报错文案只提"加载 icuuc72.dll 失败"，**与真正缺失的文件对不上**，很容易误导排查方向。

## Q4：能不能完全不带 ICU 文件启动？

能。.NET 有两套全球化后端：

- **ICU**：跨平台方案，需要 `icudt` / `icuuc` / `icuin` 一套数据文件；
- **NLS**：直接调用 Windows 系统 API，**零 ICU 文件依赖**。

把 `RemoteDeskQR.runtimeconfig.json` 的 `configProperties` 从：

```json
"System.Globalization.AppLocalIcu": "72"
```

改为：

```json
"System.Globalization.UseNls": true
```

即可删除三个 ICU DLL，程序照常启动，中文显示不受影响。

## Q5：实测数据

| 配置 | 结果 |
| --- | --- |
| `AppLocalIcu: "72"` + 三件套齐全 | 启动正常 |
| `AppLocalIcu: "72"` 但删掉 `icudt72.dll` | 立即崩溃（报 `icuuc72.dll` 加载失败） |
| 无配置 + 系统 ICU 64.2 | `UErrorCode: 2`，崩溃 |
| 无配置 + 全局 `APPLOCALICU=77` | 报 `icuuc77.dll` 找不到，崩溃 |
| **`UseNls: true` + 零 ICU 文件** | **正常启动，零 ICU 依赖** |

补充：`runtimeconfig.json` 中的 `UseNls` 优先级**高于**环境变量 `APPLOCALICU`，因此即使机器上设置了全局 ICU 环境变量，程序也不会被干扰（已实测验证）。

## Q6：给作者的建议

1. 在 `RemoteDeskQR.runtimeconfig.json` 中改用 `System.Globalization.UseNls: true`，不再随包分发三件套 ICU DLL（发布体积可减小约 35MB）；
2. 或至少在发布说明中标注：ICU 三件套必须成套存在、缺一不可，且报错文案可能指向另一个文件，避免误导用户；
3. 若构建机或用户机器上设置了用户级 `DOTNET_SYSTEM_GLOBALIZATION_APPLOCALICU`，不带 ICU 的旧版本会尝试加载不存在的 DLL——改用 NLS 可彻底规避此类环境变量冲突。
