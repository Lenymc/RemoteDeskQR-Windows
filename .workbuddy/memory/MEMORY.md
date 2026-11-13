# qr-remote-desktop 项目长期须知

## 版本号命名规则（Qiao 2026-11-12 定，必须遵守）

```
v<大版本>.<月>.<日><同日序号>
```

- 例：`v1.11.12a` = 大版本 1、11 月 12 日、当天第 a 个版本
- 同一天再发第二个版本就是 `b`，再下一个 `c`
- 月、日**不补零**（11 月写 `11`，12 日写 `12`；1 月写 `1`、5 日写 `5`）
- 不要用语义化 `MAJOR.MINOR.PATCH`（如 `v1.12.1`），本项目已明确弃用

发布流程：commit → `git push origin main` → `git tag -a <版本> -m ...` → push tag
→ Gitea API 建 release（`POST /api/v1/repos/qiao/qr-remote-desktop/releases`）
→ 传附件（字段名必须是 `attachment`，不是 `file`）。

- **Gitea 地址是本机内网** `http://192.168.43.32:3000`，凭据已内嵌在 `git remote origin`
  的 URL 里，取凭据请解析 remote URL，不要另存明文。
- **已获用户长期授权**（2026-11-13）：访问 `192.168.43.32:3000` 不再逐次申请权限、
  不再询问是否允许，直接执行。
- 建 release 用 Python 3.13（`~/.workbuddy/binaries/python`）的 urllib 更稳：
  body 写进临时 md 文件 → JSON 序列化 → 上传附件用 multipart，字段名 `attachment`。
  临时脚本放 `.tmp-test/`（已 gitignore），用完即删。

## 构建与发布环境

- .NET SDK：`D:\dotnet` 已不存在（2026-11-13 失效），`C:\Program Files\dotnet` 现为完整
  SDK（10.0.403），直接用 PATH 里的 `dotnet` 即可：`dotnet build RemoteDesk.sln -c Release`
- 发布统一**依赖框架（framework-dependent）**模式，不带运行时：
  `dotnet publish src/RemoteDesk.App -c Release -o publish`
- 分发包：`publish/RemoteDeskQR-<版本号>.zip`（2026-11-13 定，原名 publish.zip 已弃用），
  不入库（`.gitignore` 忽略 `publish/` 目录），作为 Gitea release 附件分发。
- Git 身份是**仓库级**配置：`qiao / qiao.dun@139.com`（全局未配）。

## 已解决的关键坑（改代码时别踩回去）

1. **白屏 + `tunnelConns=0`** → `app.manifest` 缺 `Microsoft.Windows.Common-Controls` v6 依赖，
   进程没 SxS 激活上下文，ActiveX 控件能创建但不拨号。清单里那段 `<dependency>` 不能删。
2. **连接前弹「网站正在尝试启动远程连接」** → `ConnectionWarningDialogGuard` 挂 WH_CBT 钩子
   自动点 IDOK。`GetCurrentThreadId` 的 DllImport 必须是 `kernel32.dll`，写成 user32 会直接连接失败。
3. 本机 `mstscax.dll` 只暴露到 `IMsRdpClient2` 时代 API：`ShowRedirectionWarningDialog` /
   `TrustedZoneSite` / `IMsRdpExtendedSettings` 全部不可用，别指望靠属性压掉弹窗。
4. **「存了密码仍要输密码」** = NLA 与目标安全层不匹配。服务器只支持传统 RDP 安全层时，
   开着 `EnableCredSspSupport` 会让控件静默降级且**不发密码**。已在 `ConfigureAndConnectAsync`
   里用 X.224 协商探测自动关 NLA；密码必须走 `IMsTscNonScriptable`（`AdvancedSettingsN.ClearTextPassword`
   后期绑定不报错但无效）。改探测代码时注意：X.224 class 字节填 `0x00`（`0x01` 会被 RST），
   协商 value 按小端解析。

## 用户偏好

- 不做变异测试；全量回归前必须先问。
- **每次代码改动完成后，自动发布 + 打包**（2026-11-13 定）：改完代码就 `dotnet publish`
  → 打 `RemoteDeskQR-<版本号>.zip`，不必等用户开口；版本号按当天序号顺延。
  不做反复复测（用户自会反馈问题）。
- 沟通用中文，简洁直接，不必反复确认。
