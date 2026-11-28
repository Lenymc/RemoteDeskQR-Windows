using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace RemoteDesk.App;

public partial class App : Application
{
    private bool _isSmokeTest;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (_isSmokeTest)
            {
                return;
            }

            if (args.ExceptionObject is Exception ex)
            {
                MessageBox.Show($"发生未处理异常：\n{ex.Message}", "RemoteDeskQR",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        };

        // 隐藏诊断开关：RemoteDeskQR.exe --smoke-test <报告路径>
        // 真实加载 XAML、捕获数据绑定错误并输出一张界面截图，用于构建后自检。
        var idx = Array.FindIndex(e.Args, a =>
            a.Equals("--smoke-test", StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
        {
            _isSmokeTest = true;
            var outputPath = idx + 1 < e.Args.Length
                ? e.Args[idx + 1]
                : Path.Combine(Path.GetTempPath(), "remotedesk-smoke.txt");

            // 等消息循环跑起来再建窗口，否则 Show() 会卡在 OnStartup 里
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                try
                {
                    RunSmokeTest(outputPath);
                }
                catch (Exception ex)
                {
                    TryWrite(outputPath, $"XAML_LOAD=FAILED\n{ex}");
                    Shutdown(5);
                }
            }));

            return;
        }

        // 隐藏诊断开关：RemoteDeskQR.exe --rdp-probe <报告路径>
        // 不建窗口，只探测本机内嵌 RDP 控件各版本的可用性。
        // 换一台电脑出现「ClassFactory 无法供应请求的类 (0x80040111)」时，
        // 用它导出报告即可定位是哪个 CLSID / 哪一份 mstscax.dll 出了问题。
        var probeIdx = Array.FindIndex(e.Args, a =>
            a.Equals("--rdp-probe", StringComparison.OrdinalIgnoreCase));
        if (probeIdx >= 0)
        {
            _isSmokeTest = true;
            var probeReportPath = probeIdx + 1 < e.Args.Length
                ? e.Args[probeIdx + 1]
                : Path.Combine(Path.GetTempPath(), "remotedesk-rdp-probe.txt");

            // 附加 --probe-failfirst 会在候选最前面插一个必然失败的 CLSID，
            // 用于回归验证「不可用版本会被跳过」，正常诊断不要带这个参数。
            if (e.Args.Any(a => a.Equals("--probe-failfirst", StringComparison.OrdinalIgnoreCase)))
            {
                Interop.RdpControlProbe.SimulateUnavailableFirst = true;
            }

            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                try
                {
                    TryWrite(probeReportPath, Interop.RdpControlProbe.Report);
                }
                catch (Exception ex)
                {
                    TryWrite(probeReportPath, $"PROBE_FAILED\n{ex}");
                }

                Shutdown(0);
            }));

            return;
        }

        // 隐藏诊断开关：RemoteDeskQR.exe --ui-no-control <报告路径> [配置名]
        // 模拟内嵌控件全部不可用，验证失败覆盖层的降级按钮与中文提示。
        var noControlIdx = Array.FindIndex(e.Args, a =>
            a.Equals("--ui-no-control", StringComparison.OrdinalIgnoreCase));
        if (noControlIdx >= 0)
        {
            _isSmokeTest = true;
            var noControlReport = noControlIdx + 1 < e.Args.Length
                ? e.Args[noControlIdx + 1]
                : Path.Combine(Path.GetTempPath(), "remotedesk-no-control.txt");
            var noControlProfile = noControlIdx + 2 < e.Args.Length
                ? e.Args[noControlIdx + 2]
                : "UI 自检会话";

            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                _ = RunUiNoControlAsync(noControlReport, noControlProfile);
            }));

            return;
        }

        // 隐藏诊断开关：RemoteDeskQR.exe --ui-stall <报告路径> [配置名]
        // 模拟「控件激活成功但拨号后毫无反应」（另一台电脑的白屏），验证超时后
        // 会给出中文诊断 + 一键降级，而不是永远停在「正在连接…」。
        var stallIdx = Array.FindIndex(e.Args, a =>
            a.Equals("--ui-stall", StringComparison.OrdinalIgnoreCase));
        if (stallIdx >= 0)
        {
            _isSmokeTest = true;
            var stallReport = stallIdx + 1 < e.Args.Length
                ? e.Args[stallIdx + 1]
                : Path.Combine(Path.GetTempPath(), "remotedesk-stall.txt");
            var stallProfile = stallIdx + 2 < e.Args.Length
                ? e.Args[stallIdx + 2]
                : "UI 自检会话";

            RemoteDesk.App.Sessions.EmbeddedSession.SimulateNoDial = true;
            RemoteDesk.App.Sessions.EmbeddedSession.ConnectTimeoutSeconds = 4;

            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                _ = RunUiStallAsync(stallReport, stallProfile);
            }));

            return;
        }

        // 隐藏诊断开关，用于验证侧栏分隔条真的拖得动：
        //   RemoteDeskQR.exe --ui-drag <报告路径> [位移像素]
        var dragIdx = Array.FindIndex(e.Args, a =>
            a.Equals("--ui-drag", StringComparison.OrdinalIgnoreCase));
        if (dragIdx >= 0)
        {
            _isSmokeTest = true;
            var dragReport = dragIdx + 1 < e.Args.Length
                ? e.Args[dragIdx + 1]
                : Path.Combine(Path.GetTempPath(), "remotedesk-drag.txt");
            var delta = dragIdx + 2 < e.Args.Length && int.TryParse(e.Args[dragIdx + 2], out var d)
                ? d
                : 120;

            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                _ = RunUiDragAsync(dragReport, delta);
            }));

            return;
        }

        // 隐藏诊断开关，用于验证「最大化 / 全屏」两种显示模式：
        //   RemoteDeskQR.exe --ui-modes <报告路径> [配置名]
        // 给了配置名就先连上这台主机——气泡是一台主机一颗，没有会话就没有气泡可测。
        var modesIdx = Array.FindIndex(e.Args, a =>
            a.Equals("--ui-modes", StringComparison.OrdinalIgnoreCase));
        if (modesIdx >= 0)
        {
            _isSmokeTest = true;
            var modesReport = modesIdx + 1 < e.Args.Length
                ? e.Args[modesIdx + 1]
                : Path.Combine(Path.GetTempPath(), "remotedesk-modes.txt");
            var modesProfile = modesIdx + 2 < e.Args.Length ? e.Args[modesIdx + 2] : null;

            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                _ = RunUiModesAsync(modesReport, modesProfile);
            }));

            return;
        }

        // 隐藏诊断开关，用于验证「首页九宫格 + 单击卡片走常规模式连接」：
        //   RemoteDeskQR.exe --ui-home <配置名> <报告路径>
        var homeIdx = Array.FindIndex(e.Args, a =>
            a.Equals("--ui-home", StringComparison.OrdinalIgnoreCase));
        if (homeIdx >= 0 && homeIdx + 2 < e.Args.Length)
        {
            _isSmokeTest = true;
            var homeProfile = e.Args[homeIdx + 1];
            var homeReport = e.Args[homeIdx + 2];

            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                _ = RunUiHomeAsync(homeProfile, homeReport);
            }));

            return;
        }

        // 隐藏诊断开关，用于验证「一台主机一颗气泡 + 双击切换」：
        //   RemoteDeskQR.exe --ui-bubbles <主机A配置名> <主机B配置名> <报告路径>
        var bubblesIdx = Array.FindIndex(e.Args, a =>
            a.Equals("--ui-bubbles", StringComparison.OrdinalIgnoreCase));
        if (bubblesIdx >= 0 && bubblesIdx + 3 < e.Args.Length)
        {
            _isSmokeTest = true;
            var first = e.Args[bubblesIdx + 1];
            var second = e.Args[bubblesIdx + 2];
            var bubblesReport = e.Args[bubblesIdx + 3];

            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                _ = RunUiBubblesAsync(first, second, bubblesReport);
            }));

            return;
        }

        // 隐藏诊断开关，用于验证「窗口位置与尺寸记忆」：
        //   RemoteDeskQR.exe --ui-geom <报告路径>
        // 测试前后会备份并还原 ui.json / profiles.json，不污染真实配置。
        var geomIdx = Array.FindIndex(e.Args, a =>
            a.Equals("--ui-geom", StringComparison.OrdinalIgnoreCase));
        if (geomIdx >= 0)
        {
            _isSmokeTest = true;
            var geomReport = geomIdx + 1 < e.Args.Length
                ? e.Args[geomIdx + 1]
                : Path.Combine(Path.GetTempPath(), "remotedesk-geom.txt");

            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                _ = RunUiGeometryAsync(geomReport);
            }));

            return;
        }

        // 隐藏诊断开关，用于验证侧栏右键菜单：
        //   RemoteDeskQR.exe --ui-menu <报告路径>
        var menuIdx = Array.FindIndex(e.Args, a =>
            a.Equals("--ui-menu", StringComparison.OrdinalIgnoreCase));
        if (menuIdx >= 0)
        {
            _isSmokeTest = true;
            var menuReport = menuIdx + 1 < e.Args.Length
                ? e.Args[menuIdx + 1]
                : Path.Combine(Path.GetTempPath(), "remotedesk-menu.txt");

            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                _ = RunUiMenuAsync(menuReport);
            }));

            return;
        }

        // 隐藏诊断开关，用于验证「测试连通性」的结果写进状态栏而不是弹窗：
        //   RemoteDeskQR.exe --ui-test <配置名> <报告路径>
        var testIdx = Array.FindIndex(e.Args, a =>
            a.Equals("--ui-test", StringComparison.OrdinalIgnoreCase));
        if (testIdx >= 0 && testIdx + 2 < e.Args.Length)
        {
            _isSmokeTest = true;
            var testProfile = e.Args[testIdx + 1];
            var testReport = e.Args[testIdx + 2];

            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                _ = RunUiTestStatusAsync(testProfile, testReport);
            }));

            return;
        }

        // 隐藏诊断开关，用于验证配置页「代理来源」下拉显示的是全局代理名称：
        //   RemoteDeskQR.exe --ui-proxy <报告路径>
        var proxyIdx = Array.FindIndex(e.Args, a =>
            a.Equals("--ui-proxy", StringComparison.OrdinalIgnoreCase));
        if (proxyIdx >= 0)
        {
            _isSmokeTest = true;
            var proxyReport = proxyIdx + 1 < e.Args.Length
                ? e.Args[proxyIdx + 1]
                : Path.Combine(Path.GetTempPath(), "remotedesk-proxy.txt");

            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                _ = RunUiProxyAsync(proxyReport);
            }));

            return;
        }

        // 隐藏诊断开关，用于验证「全局快捷键可自定义 + 热键最小化 / 恢复」：
        //   RemoteDeskQR.exe --hotkeys <报告路径>
        var hotkeyIdx = Array.FindIndex(e.Args, a =>
            a.Equals("--hotkeys", StringComparison.OrdinalIgnoreCase));
        if (hotkeyIdx >= 0)
        {
            _isSmokeTest = true;
            var hotkeyReport = hotkeyIdx + 1 < e.Args.Length
                ? e.Args[hotkeyIdx + 1]
                : Path.Combine(Path.GetTempPath(), "remotedesk-hotkeys.txt");

            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                _ = RunUiHotkeysAsync(hotkeyReport);
            }));

            return;
        }

        // 隐藏诊断开关，用于验证「断开连接后是否退出全屏并回主页」：
        //   RemoteDeskQR.exe --ui-disconnect <报告路径> [配置名]
        var discIdx = Array.FindIndex(e.Args, a =>
            a.Equals("--ui-disconnect", StringComparison.OrdinalIgnoreCase));
        if (discIdx >= 0 && discIdx + 1 < e.Args.Length)
        {
            _isSmokeTest = true;
            var discReport = e.Args[discIdx + 1];
            var discProfile = discIdx + 2 < e.Args.Length ? e.Args[discIdx + 2] : null;

            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                _ = RunUiDisconnectAsync(discReport, discProfile);
            }));

            return;
        }

        // 隐藏诊断开关，用于验证「远程缩放真的改变了远端画布」：
        //   RemoteDeskQR.exe --ui-scale <档位> <报告路径> [配置名]
        var scaleIdx = Array.FindIndex(e.Args, a =>
            a.Equals("--ui-scale", StringComparison.OrdinalIgnoreCase));
        if (scaleIdx >= 0 && scaleIdx + 2 < e.Args.Length)
        {
            _isSmokeTest = true;
            var scalePercent = int.Parse(e.Args[scaleIdx + 1]);
            var scaleReport = e.Args[scaleIdx + 2];
            var scaleProfile = scaleIdx + 3 < e.Args.Length ? e.Args[scaleIdx + 3] : null;

            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                _ = RunUiScaleAsync(scalePercent, scaleReport, scaleProfile);
            }));

            return;
        }

        // 隐藏诊断开关，用于验证「内嵌桌面真的画在标签页里」：
        //   RemoteDeskQR.exe --ui-connect <host> <port> <user> <报告路径> [密码]
        // 附带 --ui-cycle 时还会再走一遍「断开 → 重连」，验证控件释放顺序。
        var uiIdx = Array.FindIndex(e.Args, a =>
            a.Equals("--ui-connect", StringComparison.OrdinalIgnoreCase));
        if (uiIdx >= 0 && uiIdx + 4 < e.Args.Length)
        {
            _isSmokeTest = true;
            var host = e.Args[uiIdx + 1];
            var port = int.Parse(e.Args[uiIdx + 2]);
            var user = e.Args[uiIdx + 3];
            var report = e.Args[uiIdx + 4];
            var password = uiIdx + 5 < e.Args.Length ? e.Args[uiIdx + 5] : string.Empty;
            var cycle = e.Args.Any(a => a.Equals("--ui-cycle", StringComparison.OrdinalIgnoreCase));
            var resize = e.Args.Any(a => a.Equals("--ui-resize", StringComparison.OrdinalIgnoreCase));
            var menuCheck = e.Args.Any(a =>
                a.Equals("--ui-menu-disconnect", StringComparison.OrdinalIgnoreCase));
            var fullscreen = e.Args.Any(a => a.Equals("--ui-fs", StringComparison.OrdinalIgnoreCase));
            // 诊断用：强制关闭 NLA，验证「目标拒绝 SSL 时凭据是否丢失」。
            var noNla = e.Args.Any(a => a.Equals("--ui-no-nla", StringComparison.OrdinalIgnoreCase));

            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                _ = RunUiConnectAsync(host, port, user, password, report, cycle, resize,
                    menuCheck, fullscreen, noNla);
            }));

            return;
        }

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }

    /// <summary>真实拉起一条内嵌会话，截屏确认画面确实渲染在标签页里。</summary>
    private async Task RunUiConnectAsync(string host, int port, string user, string password,
        string reportPath, bool cycle = false, bool resize = false, bool menuCheck = false,
        bool fullscreen = false, bool noNla = false)
    {
        var buffer = new StringWriter();
        var listener = new TextWriterTraceListener(buffer);
        Trace.Listeners.Add(listener);
        PresentationTraceSources.Refresh();
        PresentationTraceSources.DataBindingSource.Listeners.Add(listener);
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;

        var window = new MainWindow
        {
            SuppressConfigSave = true,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = 0,
            Top = 0,
            Width = 1280,
            Height = 800,
            ShowInTaskbar = false
        };
        window.Topmost = true;

        var report = new StringBuilder();
        var exitCode = 0;

        try
        {
            window.Show();
            window.Activate();

            var profile = new RemoteDesk.Core.Models.ConnectionProfile
            {
                Name = "UI 自检会话",
                Host = host,
                Port = port,
                UserName = user,
                Password = password,
                Proxy = new RemoteDesk.Core.Models.ProxySettings
                {
                    Type = RemoteDesk.Core.Models.ProxyType.None,
                    Host = string.Empty,
                    Port = 0
                }
            };

            if (noNla)
            {
                profile.Options.EnableNla = false;
                report.AppendLine("NOTE=已按 --ui-no-nla 关闭 NLA");
            }

            report.AppendLine($"CONNECT_STATE={await window.TestConnectAsync(profile)}");
            // 给 RDP 协商留时间（登录界面通常在 3~10 秒内出现）
            for (var i = 0; i < 24; i++)
            {
                await Task.Delay(500);
            }

            report.AppendLine($"SESSION={window.ActiveSessionState}");
            report.AppendLine("---- 运行日志 ----");
            report.AppendLine(window.DumpLog(40));

            var pngPath = Path.ChangeExtension(reportPath, ".png");
            report.AppendLine($"SCREENSHOT={CaptureScreen(window, pngPath)}");

            if (fullscreen)
            {
                // 验证「最大化布局」与「全屏」下 RDP 控件真的跟着铺满，退出后连接仍然活着
                report.AppendLine("---- 最大化布局测试 ----");
                window.SetLayoutMaximizedForTest(true);
                await Task.Delay(1500);
                report.AppendLine(window.ModeSnapshot("MAXIMIZED"));
                report.AppendLine($"MAX_SESSION={window.ActiveSessionState}");
                report.AppendLine(
                    $"SHOT_MAX={CaptureScreen(window, Path.ChangeExtension(reportPath, ".max.png"))}");

                report.AppendLine("---- 全屏测试 ----");
                window.SetFullscreenForTest(true);
                await Task.Delay(1800);
                report.AppendLine(window.ModeSnapshot("FULLSCREEN"));
                report.AppendLine($"FS_SESSION={window.ActiveSessionState}");
                report.AppendLine(
                    $"SHOT_FULL={CaptureScreen(window, Path.ChangeExtension(reportPath, ".full.png"))}");

                // 气泡面板：改一次固定分辨率，再切回自适应，验证远端画布真的跟着变
                report.AppendLine("---- 气泡面板测试 ----");
                window.ToggleBubblePanelForTest();
                await Task.Delay(700);
                report.AppendLine(window.ModeSnapshot("BUBBLE_PANEL"));
                report.AppendLine($"SHOT_PANEL={CaptureScreen(window, Path.ChangeExtension(reportPath, ".panel.png"))}");

                await window.ChooseBubbleResolutionForTestAsync(1600, 900);
                await Task.Delay(2600);
                report.AppendLine($"AFTER_FIXED_RES={window.ActiveSessionState}");

                await window.ChooseBubbleResolutionForTestAsync(0, 0);
                await Task.Delay(2600);
                report.AppendLine($"AFTER_AUTO_RES={window.ActiveSessionState}");

                window.ToggleBubblePanelForTest();
                await Task.Delay(300);

                window.SetFullscreenForTest(false);
                window.SetLayoutMaximizedForTest(false);
                await Task.Delay(1400);
                report.AppendLine(window.ModeSnapshot("RESTORED"));
                report.AppendLine($"FS_SESSION_AFTER={window.ActiveSessionState}");
            }

            if (resize)
            {
                // 缩小窗口，验证远端分辨率是否跟着变（而不是把画面拉伸变形）
                report.AppendLine("---- 缩放测试 ----");
                report.AppendLine($"BEFORE={window.ActiveSessionState}");
                report.AppendLine("RECTS_BEFORE:\n" + window.DumpNativeRects());

                window.Width -= 220;
                window.Height -= 160;
                window.UpdateLayout();

                for (var i = 0; i < 12; i++)
                {
                    await Task.Delay(500);
                }

                report.AppendLine($"AFTER={window.ActiveSessionState}");
                report.AppendLine("RECTS_AFTER:\n" + window.DumpNativeRects());

                var pngPath3 = Path.Combine(
                    Path.GetDirectoryName(pngPath) ?? ".",
                    Path.GetFileNameWithoutExtension(pngPath) + ".resized.png");
                report.AppendLine($"SCREENSHOT_AFTER_RESIZE={CaptureScreen(window, pngPath3)}");

                // 再缩到很窄，复现「画面溢出到侧栏/状态栏下面」的场景
                window.Width = 860;
                window.Height = 900;
                window.UpdateLayout();
                await Task.Delay(3000);

                report.AppendLine($"NARROW={window.ActiveSessionState}");
                report.AppendLine("RECTS_NARROW:\n" + window.DumpNativeRects());

                var pngPath4 = Path.Combine(
                    Path.GetDirectoryName(pngPath) ?? ".",
                    Path.GetFileNameWithoutExtension(pngPath) + ".narrow.png");
                report.AppendLine($"SCREENSHOT_NARROW={CaptureScreen(window, pngPath4)}");
            }

            if (cycle)
            {
                // 走一遍「断开 → 重连」：验证关会话时先断开再析构的顺序没把控件弄坏。
                report.AppendLine("---- 重连测试 ----");
                var ok = await window.ReconnectActiveForTestAsync();
                report.AppendLine($"RECONNECT={(ok ? "ok" : "FAILED")}");

                for (var i = 0; i < 24; i++)
                {
                    await Task.Delay(500);
                }

                report.AppendLine($"SESSION_AFTER_CYCLE={window.ActiveSessionState}");

                var pngPath2 = Path.Combine(
                    Path.GetDirectoryName(pngPath) ?? ".",
                    Path.GetFileNameWithoutExtension(pngPath) + ".reconnect.png");
                report.AppendLine($"SCREENSHOT_AFTER_CYCLE={CaptureScreen(window, pngPath2)}");
            }

            if (menuCheck)
            {
                // 已连接状态下走一遍「右键 → 菜单显示状态 → 点『断开』」
                report.AppendLine("---- 右键菜单测试 ----");
                report.AppendLine(await window.TestSessionMenuAsync(keepOpen: false));
                report.AppendLine(await window.TestMenuDisconnectAsync());
            }
        }
        catch (Exception ex)
        {
            report.AppendLine($"ERROR={ex.GetType().Name}: {ex.Message}");
            report.AppendLine(ex.StackTrace);
            exitCode = 6;
        }
        finally
        {
            listener.Flush();
            var errors = buffer.ToString();
            var count = string.IsNullOrWhiteSpace(errors)
                ? 0
                : errors.Split('\n').Count(l =>
                    l.Contains("System.Windows.Data Error", StringComparison.Ordinal));
            report.AppendLine($"BINDING_ERRORS={count}");

            Trace.Listeners.Remove(listener);
            listener.Dispose();

            TryWrite(reportPath, report.ToString());
            window.Close();
            Shutdown(exitCode);
        }
    }

    /// <summary>
    /// 自检：远程缩放是否真的改变了远端画布。
    /// 先在 100% 连一次记下基线，再切到目标档位（落盘 + 自动重连），
    /// 前后各截一张图并读出「请求的 / 控件回读的」分辨率，用来区分
    /// 「请求没变」和「服务端没接受」这两种完全不同的失败。
    /// </summary>
    private async Task RunUiScaleAsync(int percent, string reportPath, string? profileName)
    {
        var report = new StringBuilder();
        var exitCode = 0;
        var window = new MainWindow
        {
            SuppressConfigSave = true,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = 0,
            Top = 0,
            Width = 1280,
            Height = 800,
            ShowInTaskbar = false
        };
        window.Topmost = true;

        try
        {
            window.Show();
            window.Activate();
            await Task.Delay(700);

            var profile = profileName is null
                ? window.FirstProfileForTest
                : window.FindProfileByName(profileName);

            if (profile is null)
            {
                report.AppendLine($"PROFILE={(profileName ?? "(first)")} NOT_FOUND");
                report.AppendLine("RESULT=fail");
                exitCode = 8;
            }
            else
            {
                report.AppendLine($"PROFILE={profile.DisplayTitle}");
                // 基线固定用 100%，免得上一轮留下的档位把对比搞乱
                profile.Options.ScalePercent = 100;
                profile.Options.DynamicResolution = true;

                report.AppendLine($"CONNECT_STATE={await window.TestConnectAsync(profile)}");
                await WaitConnectedAsync(window, 40);
                // 远端绘制第一帧要时间，太早截图只能拍到黑屏
                await Task.Delay(2600);

                report.AppendLine($"BEFORE={window.ScaleProbeForTest()}");
                report.AppendLine(
                    $"BEFORE_SHOT={CaptureScreen(window, Path.ChangeExtension(reportPath, ".before.png"))}");

                await window.SetBubbleScaleForTestAsync(percent);
                await WaitConnectedAsync(window, 40);
                await Task.Delay(2500);

                report.AppendLine($"AFTER={window.ScaleProbeForTest()}");
                report.AppendLine(
                    $"AFTER_SHOT={CaptureScreen(window, Path.ChangeExtension(reportPath, ".after.png"))}");

                report.AppendLine("---- 运行日志 ----");
                report.AppendLine(window.DumpLog(60));
            }
        }
        catch (Exception ex)
        {
            report.AppendLine($"ERROR={ex.GetType().Name}: {ex.Message}");
            report.AppendLine(ex.StackTrace);
            exitCode = 6;
        }
        finally
        {
            TryWrite(reportPath, report.ToString());
            window.Close();
            Shutdown(exitCode);
        }
    }

    /// <summary>
    /// 自检：「断开连接」之后应该立刻退出全屏并回主页。
    /// 全屏时侧栏、标签栏、状态栏都藏着，留在一块静止的桌面上没有任何出口。
    /// </summary>
    private async Task RunUiDisconnectAsync(string reportPath, string? profileName)
    {
        var report = new StringBuilder();
        var exitCode = 0;
        var window = new MainWindow
        {
            SuppressConfigSave = true,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = 0,
            Top = 0,
            Width = 1280,
            Height = 800,
            ShowInTaskbar = false
        };
        window.Topmost = true;

        try
        {
            window.Show();
            window.Activate();
            await Task.Delay(700);

            var profile = profileName is null
                ? window.FirstProfileForTest
                : window.FindProfileByName(profileName);

            if (profile is null)
            {
                report.AppendLine($"PROFILE={(profileName ?? "(first)")} NOT_FOUND");
                report.AppendLine("RESULT=fail");
                exitCode = 8;
            }
            else
            {
                report.AppendLine($"CONNECT_STATE={await window.TestConnectAsync(profile)}");
                await WaitConnectedAsync(window, 40);
                await Task.Delay(1200);

                window.SetFullscreenForTest(true);
                await Task.Delay(1400);
                report.AppendLine("BEFORE_DISCONNECT=" + window.ModeSnapshot("FULLSCREEN"));

                await window.DisconnectActiveForTestAsync();
                await Task.Delay(1800);
                report.AppendLine("AFTER_DISCONNECT=" + window.ModeSnapshot("DISCONNECTED"));
                report.AppendLine(
                    $"SHOT={CaptureScreen(window, Path.ChangeExtension(reportPath, ".png"))}");
                report.AppendLine("---- 运行日志 ----");
                report.AppendLine(window.DumpLog(24));
            }
        }
        catch (Exception ex)
        {
            report.AppendLine($"ERROR={ex.GetType().Name}: {ex.Message}");
            exitCode = 6;
        }
        finally
        {
            TryWrite(reportPath, report.ToString());
            window.Close();
            Shutdown(exitCode);
        }
    }

    /// <summary>等会话真的进入 Connected（最多约 20 秒）。</summary>
    private static async Task WaitConnectedAsync(MainWindow window, int rounds)
    {
        for (var i = 0; i < rounds; i++)
        {
            if (window.ActiveSessionState.Contains("|Connected|", StringComparison.Ordinal))
            {
                return;
            }

            await Task.Delay(500);
        }
    }

    private static string CaptureScreen(Window window, string pngPath)
    {
        try
        {
            // 只用客户区尺寸：Window.ActualHeight 含标题栏与边框，按它取景会把窗口
            // 下方/右侧的桌面内容一起截进来。全屏时 WindowStyle=None + Maximized
            // 又会让 Left/Top 不可靠，所以取景点也用客户区左上角的屏幕坐标。
            var root = window.Content as FrameworkElement;
            var w = (int)Math.Ceiling(root?.ActualWidth ?? window.ActualWidth);
            var h = (int)Math.Ceiling(root?.ActualHeight ?? window.ActualHeight);
            if (w <= 0 || h <= 0)
            {
                return $"skipped (size {w}x{h})";
            }

            var origin = window.PointToScreen(new Point(0, 0));

            using var bmp = new System.Drawing.Bitmap(w, h);
            using var g = System.Drawing.Graphics.FromImage(bmp);
            g.CopyFromScreen((int)Math.Round(origin.X), (int)Math.Round(origin.Y), 0, 0,
                new System.Drawing.Size(w, h));
            bmp.Save(pngPath, System.Drawing.Imaging.ImageFormat.Png);
            return $"ok {w}x{h}";
        }
        catch (Exception ex)
        {
            return $"failed: {ex.Message}";
        }
    }

    /// <summary>
    /// 自检：把侧栏分隔条用真实鼠标事件拖动一段距离，量拖动前后的侧栏宽度。
    /// 窗口必须真正显示在屏幕内并激活，否则注入的鼠标事件落不到控件上。
    /// </summary>
    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    private const uint KeyEventKeyUp = 0x0002;

    /// <summary>模拟按下并松开 Ctrl+Alt+Break（全屏退出热键）。</summary>
    private static void SendCtrlAltBreak()
    {
        const byte vkControl = 0x11;
        const byte vkMenu = 0x12;
        const byte vkCancel = 0x03;

        keybd_event(vkControl, 0, 0, UIntPtr.Zero);
        keybd_event(vkMenu, 0, 0, UIntPtr.Zero);
        keybd_event(vkCancel, 0, 0, UIntPtr.Zero);
        keybd_event(vkCancel, 0, KeyEventKeyUp, UIntPtr.Zero);
        keybd_event(vkMenu, 0, KeyEventKeyUp, UIntPtr.Zero);
        keybd_event(vkControl, 0, KeyEventKeyUp, UIntPtr.Zero);
    }

    /// <summary>
    /// 自检：模拟「这台电脑一个可实例化的内嵌 RDP 控件都没有」，
    /// 验证连接失败时给出的是可操作的中文提示 + 一键降级到系统 mstsc 的按钮，
    /// 而不是一句 COM HRESULT。
    /// </summary>
    private async Task RunUiNoControlAsync(string reportPath, string profileName)
    {
        var report = new StringBuilder();
        Interop.RdpControlProbe.SimulateAllUnavailable = true;

        var window = new MainWindow
        {
            SuppressConfigSave = true,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = 0,
            Top = 0,
            Width = 1280,
            Height = 800,
            ShowInTaskbar = false,
            Topmost = true
        };

        try
        {
            window.Show();
            window.Activate();
            await Task.Delay(700);

            var profile = window.FindProfileByName(profileName);
            if (profile is null)
            {
                report.AppendLine($"PROFILE={profileName} NOT_FOUND");
                report.AppendLine("RESULT=fail");
                TryWrite(reportPath, report.ToString());
                window.Close();
                Shutdown(9);
                return;
            }

            report.AppendLine($"PROFILE={profile.DisplayTitle} {profile.TargetEndpoint}");

            // 走真实的「首页卡片单击 → 连接」路径
            window.ClickHomeCardForTest(profile);

            var visible = false;
            for (var i = 0; i < 120; i++)
            {
                await Task.Delay(250);
                if (window.FailureFallbackVisibleForTest)
                {
                    visible = true;
                    break;
                }
            }

            await Task.Delay(400);
            var text = window.FailureTextForTest.Replace(Environment.NewLine, " / ");
            report.AppendLine($"FALLBACK_VISIBLE={visible}");
            report.AppendLine($"FAILURE_TEXT={text}");
            report.AppendLine($"SHOT={CaptureScreen(window, Path.ChangeExtension(reportPath, ".failure.png"))}");

            var ok = visible && text.Contains("系统远程桌面");
            report.AppendLine($"RESULT={(ok ? "ok" : "fail")}");
            TryWrite(reportPath, report.ToString());
            window.Close();
            Shutdown(ok ? 0 : 8);
        }
        catch (Exception ex)
        {
            report.AppendLine($"RESULT=exception: {ex.Message}");
            TryWrite(reportPath, report.ToString());
            window.Close();
            Shutdown(9);
        }
        finally
        {
            Interop.RdpControlProbe.SimulateAllUnavailable = false;
        }
    }

    /// <summary>
    /// 自检：控件创建成功、Connect 却毫无反应（模拟另一台电脑「不报错但白屏」）。
    /// 期望超时后显示带诊断的失败页与「用系统远程桌面打开」按钮。
    /// </summary>
    private async Task RunUiStallAsync(string reportPath, string profileName)
    {
        var report = new StringBuilder();
        var window = new MainWindow
        {
            SuppressConfigSave = true,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = 0,
            Top = 0,
            Width = 1280,
            Height = 800,
            ShowInTaskbar = false,
            Topmost = true
        };

        try
        {
            window.Show();
            window.Activate();
            await Task.Delay(700);

            var profile = window.FindProfileByName(profileName);
            if (profile is null)
            {
                report.AppendLine($"PROFILE={profileName} NOT_FOUND");
                report.AppendLine("RESULT=fail");
                TryWrite(reportPath, report.ToString());
                window.Close();
                Shutdown(9);
                return;
            }

            report.AppendLine($"PROFILE={profile.DisplayTitle} {profile.TargetEndpoint}");
            window.ClickHomeCardForTest(profile);

            var visible = false;
            for (var i = 0; i < 100; i++)
            {
                await Task.Delay(250);
                if (window.FailureFallbackVisibleForTest)
                {
                    visible = true;
                    break;
                }
            }

            await Task.Delay(300);
            var text = window.FailureTextForTest.Replace(Environment.NewLine, " / ");
            report.AppendLine($"FALLBACK_VISIBLE={visible}");
            report.AppendLine($"FAILURE_TEXT={text}");
            report.AppendLine($"SESSION_STATE={window.ActiveSessionState}");
            report.AppendLine($"SHOT={CaptureScreen(window, Path.ChangeExtension(reportPath, ".failure.png"))}");

            var ok = visible && text.Contains("系统远程桌面");
            report.AppendLine($"RESULT={(ok ? "ok" : "fail")}");
            TryWrite(reportPath, report.ToString());
            window.Close();
            Shutdown(ok ? 0 : 8);
        }
        catch (Exception ex)
        {
            report.AppendLine($"RESULT=exception: {ex}");
            TryWrite(reportPath, report.ToString());
            window.Close();
            Shutdown(9);
        }
        finally
        {
            RemoteDesk.App.Sessions.EmbeddedSession.SimulateNoDial = false;
            RemoteDesk.App.Sessions.EmbeddedSession.ConnectTimeoutSeconds = 30;
        }
    }

    /// <summary>
    /// 自检：依次走「普通 → 最大化布局 → 全屏 → 还原」，量每一步的面板可见性与窗口样式。
    /// </summary>
    private async Task RunUiModesAsync(string reportPath, string? profileName = null)
    {
        var report = new StringBuilder();

        try
        {
            var window = new MainWindow
            {
                SuppressConfigSave = true,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.CenterScreen
            };

            window.Show();
            window.Activate();
            window.UpdateLayout();
            await Task.Delay(700);

            var stem = Path.Combine(
                Path.GetDirectoryName(reportPath) ?? Path.GetTempPath(),
                Path.GetFileNameWithoutExtension(reportPath));

            report.AppendLine(window.ModeSnapshot("INIT"));
            report.AppendLine($"BUTTONS_ENABLED_INIT={window.ModeButtonsEnabled}");
            var initOk = window.SidebarVisible && window.StatusBarVisible
                         && window.TabBarVisible && !window.BubbleVisible;
            var normalContentWidth = window.ContentWidth;

            // 气泡是「一台主机一颗」，所以要先真连一台；没给配置名就跑纯布局那部分
            var hasSession = false;
            if (!string.IsNullOrWhiteSpace(profileName)
                && window.FindProfileByName(profileName) is { } profile)
            {
                var connecting = window.ConnectFromHomeForTestAsync(profile, maximize: true);

                for (var i = 0; i < 60; i++)
                {
                    await Task.Delay(500);
                    if (window.ActiveSessionConnected)
                    {
                        break;
                    }
                }

                await connecting;
                await Task.Delay(1200);
                hasSession = true;
                report.AppendLine($"SESSION={window.ActiveSessionState} bubbles={window.BubbleCountForTest}");
                report.AppendLine(window.BubbleSnapshotForTest());
            }

            // 最大化布局：侧栏、状态栏、标签栏全藏，只留画面 + 右缘的悬浮气泡
            window.SetLayoutMaximizedForTest(true);
            await Task.Delay(700);
            report.AppendLine(window.ModeSnapshot("MAX"));
            report.AppendLine($"SHOT_MAX={CaptureScreen(window, stem + ".max.png")}");

            // 没连会话时气泡不该展开，等它收回半圆后再拍一张，确认形状是贴在边上的半圆
            await Task.Delay(1200);
            report.AppendLine($"SHOT_MAX_COLLAPSED={CaptureScreen(window, stem + ".collapsed.png")}");

            var maxOk = !window.SidebarVisible && !window.StatusBarVisible
                        && !window.TabBarVisible && window.BubbleVisible
                        && window.ContentWidth > normalContentWidth;

            // 真实鼠标把气泡往下拖 60px：验证拖动链路（松手后吸回右边缘、竖直位置跟着走）
            var (dragBefore, dragAfter, dragDuring, dragPanel) =
                await window.DragBubbleForTestAsync(60);
            report.AppendLine(
                $"BUBBLE_DRAG={dragBefore:F0}->{dragDuring:F0}->{dragAfter:F0} panel={dragPanel}");
            var dragOk = Math.Abs(dragAfter - dragBefore) > 20;

            // 真在气泡上按右键：它是个独立顶层窗口，验证鼠标确实落在它上面（而不是被 RDP 控件吃掉），
            // 并且能弹出功能面板
            // 真在气泡上按右键：面板必须打开（悬停 250ms 自动弹、右键也弹，两条路都通）
            var bubbleOk = await window.RightClickBubbleForTestAsync();
            report.AppendLine(window.ModeSnapshot("BUBBLE_MENU"));
            report.AppendLine($"SHOT_BUBBLE={CaptureScreen(window, stem + ".bubble.png")}");
            bubbleOk = bubbleOk && window.BubbleVisible;

            // 右键辅助方法已把光标移开：悬停离开后面板要自动收起（右键不再是开关）
            await Task.Delay(1100);
            var menuToggleOk = !window.BubblePanelOpen;
            report.AppendLine($"HOVER_CLOSE_OK={menuToggleOk}");

            // 面板里的透明度滑杆（拉到 25%）
            window.SetBubbleOpacityForTest(25);
            await Task.Delay(500);
            report.AppendLine($"SHOT_OPACITY={CaptureScreen(window, stem + ".opacity.png")}");
            window.SetBubbleOpacityForTest(50);
            await Task.Delay(300);

            // 面板里的「最小化」：窗口收进任务栏、气泡跟着藏；从任务栏还原后气泡要自己回来
            window.InvokeBubbleMinimizeForTest();
            await Task.Delay(800);
            report.AppendLine(
                $"MINIMIZED: state={window.StateForTest} bubble={window.BubbleVisible}");
            var minimizeOk = window.StateForTest == WindowState.Minimized && !window.BubbleVisible;

            window.StateForTest = WindowState.Normal;
            await Task.Delay(1000);
            report.AppendLine(window.ModeSnapshot("RESTORED_FROM_MIN"));
            minimizeOk = minimizeOk && window.BubbleVisible && !window.TabBarVisible;

            // 面板里的「退出最大化」
            window.InvokeBubbleExitForTest();
            await Task.Delay(600);
            report.AppendLine(window.ModeSnapshot("BUBBLE_EXIT"));
            // 常态也显示气泡：连了会话就该还在；没连会话（纯布局模式）才应该收起
            var bubbleInNormal = window.BubbleVisible == hasSession;
            bubbleOk = bubbleOk && window.SidebarVisible && window.StatusBarVisible
                       && window.TabBarVisible && bubbleInNormal;

            if (!bubbleOk)
            {
                window.SetLayoutMaximizedForTest(false);
                await Task.Delay(400);
            }

            window.SetLayoutMaximizedForTest(true);
            await Task.Delay(600);

            window.SetFullscreenForTest(true);
            await Task.Delay(1400);
            report.AppendLine(window.ModeSnapshot("FULL"));
            report.AppendLine($"SHOT_FULL={CaptureScreen(window, stem + ".full.png")}");
            var fullOk = !window.SidebarVisible && !window.StatusBarVisible && !window.TabBarVisible
                         && window.BubbleVisible
                         && window.WindowStyle == WindowStyle.None
                         && window.WindowState == WindowState.Maximized;

            // 全屏后窗口上没有任何按钮，退出只能靠系统级热键，所以真的按两次 Ctrl+Alt+Break：
            // 第一次回到最大化布局，第二次回到普通布局
            SendCtrlAltBreak();
            await Task.Delay(1200);
            report.AppendLine(window.ModeSnapshot("HOTKEY_1"));
            var hotkeyOk = window.WindowStyle == WindowStyle.SingleBorderWindow
                           && !window.TabBarVisible && window.BubbleVisible;

            if (!hotkeyOk)
            {
                window.SetFullscreenForTest(false);
                await Task.Delay(400);
            }

            SendCtrlAltBreak();
            await Task.Delay(1000);
            report.AppendLine(window.ModeSnapshot("HOTKEY_2"));
            hotkeyOk = hotkeyOk && window.TabBarVisible && window.BubbleVisible == hasSession;

            // 退出最大化布局：原生窗口必须跟着缩回内容区，否则会盖住状态栏和侧栏底部
            window.SetLayoutMaximizedForTest(false);
            await Task.Delay(1600);
            report.AppendLine("RECTS_AFTER_RESTORE:" + Environment.NewLine + window.DumpNativeRects());
            report.AppendLine(window.ModeSnapshot("AFTER_RESTORE"));
            report.AppendLine(
                $"SHOT_RESTORED={CaptureScreen(window, Path.ChangeExtension(reportPath, ".restored.png"))}");

            window.SetLayoutMaximizedForTest(false);
            await Task.Delay(600);
            report.AppendLine(window.ModeSnapshot("RESTORED"));
            var restoredOk = window.SidebarVisible && window.StatusBarVisible
                             && window.TabBarVisible
                             && window.WindowStyle == WindowStyle.SingleBorderWindow
                             && window.WindowState == WindowState.Normal;

            // 单击气泡 = 最小化整个程序（新语义）：真的点一下，等过双击判定时间再收紧
            var clickMinOk = !hasSession || await window.ClickBubbleForTestAsync();
            report.AppendLine($"CLICK_MIN_OK={clickMinOk}");

            if (window.StateForTest == WindowState.Minimized)
            {
                window.StateForTest = WindowState.Normal;
                await Task.Delay(900);
            }

            // 真双击：只切换画面，不能被当成单击把窗口最小化
            var dblClickOk = !hasSession || await window.DoubleClickBubbleForTestAsync();
            report.AppendLine($"DBLCLICK_OK={dblClickOk}");

            var pass = initOk && maxOk && dragOk && bubbleOk && menuToggleOk && minimizeOk
                       && clickMinOk && dblClickOk && fullOk && hotkeyOk && restoredOk;

            report.AppendLine($"INIT_OK={initOk}");
            report.AppendLine($"MAX_OK={maxOk}");
            report.AppendLine($"DRAG_OK={dragOk}");
            report.AppendLine($"BUBBLE_OK={bubbleOk}");
            report.AppendLine($"MENU_TOGGLE_OK={menuToggleOk}");
            report.AppendLine($"MINIMIZE_OK={minimizeOk}");
            report.AppendLine($"FULL_OK={fullOk}");
            report.AppendLine($"HOTKEY_OK={hotkeyOk}");
            report.AppendLine($"RESTORED_OK={restoredOk}");
            report.AppendLine($"RESULT={(pass ? "ok" : "fail")}");

            TryWrite(reportPath, report.ToString());
            window.Close();
            Shutdown(pass ? 0 : 8);
        }
        catch (Exception ex)
        {
            report.AppendLine($"RESULT=exception: {ex.Message}");
            TryWrite(reportPath, report.ToString());
            Shutdown(9);
        }
    }

    /// <summary>
    /// 验证首页九宫格：按名字找到配置 → 走「单击卡片」这条真实路径 → 等连上 →
    /// 确认是常规模式（侧栏/状态栏/标签栏都在、窗口是普通窗口，不再自动最大化）。
    /// </summary>
    private async Task RunUiHomeAsync(string profileName, string reportPath)
    {
        var report = new StringBuilder();
        var window = new MainWindow
        {
            SuppressConfigSave = true,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = 0,
            Top = 0,
            Width = 1280,
            Height = 800,
            ShowInTaskbar = false,
            Topmost = true
        };

        try
        {
            window.Show();
            window.Activate();
            await Task.Delay(700);

            report.AppendLine($"HOME_VISIBLE={window.HomeVisible}");
            report.AppendLine($"HOME_TAB={window.ActiveTabName}");
            report.AppendLine($"HOME_CARDS={window.HomeCardCount}");
            report.AppendLine($"SHOT_HOME={CaptureScreen(window, Path.ChangeExtension(reportPath, ".home.png"))}");

            var profile = window.FindProfileByName(profileName);
            if (profile is null)
            {
                report.AppendLine($"PROFILE={profileName} NOT_FOUND");
                report.AppendLine("RESULT=fail");
                TryWrite(reportPath, report.ToString());
                return;
            }

            report.AppendLine($"PROFILE={profile.DisplayTitle} {profile.TargetEndpoint}");

            // 首页单击卡片：现在的行为是「常规模式连接」，不再自动进最大化
            window.ClickHomeCardForTest(profile);

            for (var i = 0; i < 60; i++)
            {
                await Task.Delay(500);
                if (window.ActiveSessionConnected)
                {
                    break;
                }
            }

            await Task.Delay(1800);

            report.AppendLine($"SESSION={window.ActiveSessionState}");
            report.AppendLine(window.ModeSnapshot("AFTER_CARD_CLICK"));
            report.AppendLine($"SHOT_CONNECTED={CaptureScreen(window, Path.ChangeExtension(reportPath, ".connected.png"))}");

            var ok = window.ActiveSessionConnected && window.SidebarVisible
                     && window.StatusBarVisible && window.TabBarVisible
                     && window.WindowStyle == WindowStyle.SingleBorderWindow
                     && window.WindowState == WindowState.Normal
                     && window.BubbleVisible;

            report.AppendLine($"CARD_CLICK_NORMAL_MODE={ok}");
            report.AppendLine($"CONNECTED={window.ActiveSessionConnected}");
            report.AppendLine($"RESULT={(ok ? "ok" : "fail")}");

            // 动态分辨率探针：改一次固定分辨率，看控件 DesktopWidth 是否真的跟着变
            report.AppendLine($"RES_BEFORE={window.ActiveSessionState}");
            var forced = window.ForceDisplaySizeForTest(1200, 700);
            await Task.Delay(2500);
            report.AppendLine($"RES_FORCED={forced}");
            report.AppendLine($"RES_AFTER={window.ActiveSessionState}");
            report.AppendLine(
                $"SHOT_FORCED={CaptureScreen(window, Path.ChangeExtension(reportPath, ".forced.png"))}");

            // 退出最大化布局：原生画面窗口必须跟着缩回内容区，否则会盖住状态栏 / 侧栏底部
            window.SetLayoutMaximizedForTest(false);
            await Task.Delay(1800);
            report.AppendLine("RECTS_AFTER_RESTORE:" + Environment.NewLine + window.DumpNativeRects());
            report.AppendLine(window.ModeSnapshot("AFTER_RESTORE"));
            report.AppendLine(
                $"SHOT_RESTORED={CaptureScreen(window, Path.ChangeExtension(reportPath, ".restored.png"))}");

            // ---- 常态也显示气泡 + 面板三个按钮（全屏 / 恢复 / 最小化）----
            report.AppendLine("---- 常驻气泡与三个按钮 ----");
            report.AppendLine($"BUBBLE_IN_NORMAL={window.BubbleVisible}");
            var (actFull, actRestore, actMin) = window.BubbleActionsForTest;
            report.AppendLine($"BUBBLE_ACTIONS_NORMAL={actFull},{actRestore},{actMin}");

            window.InvokeBubbleFullscreenForTest();
            await Task.Delay(1300);
            report.AppendLine(window.ModeSnapshot("BUBBLE_FULLSCREEN"));
            report.AppendLine(
                $"SHOT_BUBBLE_FULL={CaptureScreen(window, Path.ChangeExtension(reportPath, ".bubblefull.png"))}");
            (actFull, actRestore, actMin) = window.BubbleActionsForTest;
            report.AppendLine($"BUBBLE_ACTIONS_FULL={actFull},{actRestore},{actMin}");
            var fullFromBubble = window.WindowStyle == WindowStyle.None
                                 && window.WindowState == WindowState.Maximized
                                 && window.BubbleVisible;

            window.InvokeBubbleExitForTest();
            await Task.Delay(1300);
            report.AppendLine(window.ModeSnapshot("BUBBLE_RESTORED"));
            report.AppendLine(
                $"SHOT_BUBBLE_RESTORED={CaptureScreen(window, Path.ChangeExtension(reportPath, ".bubblerestored.png"))}");
            (actFull, actRestore, actMin) = window.BubbleActionsForTest;
            report.AppendLine($"BUBBLE_ACTIONS_RESTORED={actFull},{actRestore},{actMin}");
            var restoreFromBubble = window.SidebarVisible && window.StatusBarVisible
                                    && window.TabBarVisible && window.BubbleVisible
                                    && window.WindowStyle == WindowStyle.SingleBorderWindow
                                    && window.WindowState == WindowState.Normal;

            report.AppendLine($"FULL_FROM_BUBBLE={fullFromBubble}");
            report.AppendLine($"RESTORE_FROM_BUBBLE={restoreFromBubble}");

            // ---- 圆点延迟分级配色 ----
            report.AppendLine(window.LatencyDotColorsForTest());
            report.AppendLine(window.LatencyAverageForTest());
            report.AppendLine(await window.RefreshLatencyDotForTestAsync());
            report.AppendLine(
                $"SHOT_DOT={CaptureScreen(window, Path.ChangeExtension(reportPath, ".dot.png"))}");

            // ---- 断开后自动重连（最多 15 秒）----
            report.AppendLine("---- 自动重连 ----");
            await window.DisconnectActiveForTestAsync();
            await Task.Delay(1500);
            report.AppendLine(window.ModeSnapshot("DISCONNECTED"));

            for (var i = 0; i < 40; i++)
            {
                await Task.Delay(500);
                if (window.ActiveSessionConnected)
                {
                    break;
                }
            }

            report.AppendLine($"AUTO_RECONNECT_OK={window.ActiveSessionConnected}");
            report.AppendLine($"AFTER_AUTO_RECONNECT={window.ActiveSessionState}");

            // ---- 关掉自动重连，验证「断开超 15 秒自动退出最大化」----
            report.AppendLine("---- 断开超时退出最大化 ----");
            window.AutoReconnectEnabled = false;
            window.SetLayoutMaximizedForTest(true);
            await Task.Delay(900);
            report.AppendLine(window.ModeSnapshot("MAX_BEFORE_DISCONNECT"));

            await window.DisconnectActiveForTestAsync();
            await Task.Delay(2500);
            report.AppendLine(window.ModeSnapshot("DISCONNECTED_2S"));

            for (var i = 0; i < 40; i++)
            {
                await Task.Delay(500);
                if (window.SidebarVisible)
                {
                    break;
                }
            }

            report.AppendLine(window.ModeSnapshot("DISCONNECTED_17S"));
            report.AppendLine($"MODE_EXIT_ON_DISCONNECT={window.SidebarVisible && window.StatusBarVisible}");
            report.AppendLine($"MODE_BUTTONS_ENABLED={window.ModeButtonsEnabled}");
            report.AppendLine($"ACTIVE_TAB_AFTER_DISCONNECT={window.ActiveTabName}");
            report.AppendLine($"HOME_AFTER_DISCONNECT={window.HomeVisible && window.ActiveTabName == "主页"}");
            report.AppendLine($"BUBBLE_AFTER_DISCONNECT={window.BubbleVisible}");
            report.AppendLine(
                $"SHOT_AFTER_DISCONNECT={CaptureScreen(window, Path.ChangeExtension(reportPath, ".disconnect.png"))}");
        }
        catch (Exception ex)
        {
            report.AppendLine($"ERROR={ex.GetType().Name}: {ex.Message}");
            report.AppendLine(ex.StackTrace);
            report.AppendLine("RESULT=fail");
        }
        finally
        {
            TryWrite(reportPath, report.ToString());
            window.Close();
            Shutdown();
        }
    }

    /// <summary>
    /// 验证「一台主机一颗气泡」：
    /// 先连一台真机（会有真实画面），再连一台连不上的（只留下失败会话），
    /// 然后核对气泡数量、颜色是否等于各自主机卡片色、竖着是否不重叠，
    /// 最后用双击（切换）把它们来回切一遍。
    /// </summary>
    private async Task RunUiBubblesAsync(string firstName, string secondName, string reportPath)
    {
        var report = new StringBuilder();

        var window = new MainWindow
        {
            SuppressConfigSave = true,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = 0,
            Top = 0,
            Width = 1280,
            Height = 800,
            ShowInTaskbar = false,
            Topmost = true
        };

        try
        {
            window.Show();
            window.Activate();
            await Task.Delay(700);

            var first = window.FindProfileByName(firstName);
            var second = window.FindProfileByName(secondName);

            if (first is null || second is null)
            {
                report.AppendLine($"PROFILE_MISSING first={first is null} second={second is null}");
                report.AppendLine("RESULT=fail");
                try
                {
                    return;
                }
                finally
                {
                    TryWrite(reportPath, report.ToString());
                }
            }

            // 第一台：真连，等到画面出来
            var connecting = window.ConnectFromHomeForTestAsync(first!, maximize: true);
            for (var i = 0; i < 60; i++)
            {
                await Task.Delay(500);
                if (window.ActiveSessionConnected)
                {
                    break;
                }
            }

            await connecting;
            await Task.Delay(1200);

            report.AppendLine($"A_CONNECTED={window.ActiveSessionConnected}");
            report.AppendLine($"BUBBLES_AFTER_A={window.BubbleCountForTest}");
            report.AppendLine(window.BubbleSnapshotForTest());

            // 第二台：故意指到一个不可达地址（TEST-NET-1），只求留下一个会话页 → 多一颗气泡。
            // 不这么改的话空主机名会被 ValidateProfile 拦下并弹框。
            second!.Host = "192.0.2.9";
            second.Port = 3399;

            // 第二台：连不上也无所谓，只要留下一个会话页就该多一颗气泡
            await window.ConnectFromHomeForTestAsync(second, maximize: true);
            await Task.Delay(4000);

            report.AppendLine($"ACTIVE_AFTER_B={window.ActiveTabName}");
            report.AppendLine($"BUBBLES_AFTER_B={window.BubbleCountForTest}");
            report.AppendLine(window.BubbleSnapshotForTest());
            report.AppendLine($"COLOR_A={first!.CardColorHex} COLOR_B={second!.CardColorHex}");

            // ui.json 里上次存下来的透明度可能很高（几乎全透），截图前先调到看得清的档
            window.SetBubbleOpacityForTest(60);
            await Task.Delay(300);
            report.AppendLine(
                $"SHOT_BUBBLES={CaptureScreen(window, Path.ChangeExtension(reportPath, ".bubbles.png"))}");

            // 双击 A（等价于双击那颗气泡）：应该切回 A 的画面
            window.SwitchBubbleForTest(first.DisplayTitle);
            await Task.Delay(900);
            report.AppendLine($"AFTER_SWITCH_TO_A={window.ActiveTabName}");
            report.AppendLine(window.BubbleSnapshotForTest());
            report.AppendLine(
                $"SHOT_SWITCHED={CaptureScreen(window, Path.ChangeExtension(reportPath, ".switched.png"))}");

            // 右键 B：先切到 B 的画面，再弹 B 的面板（面板里的选项只作用于正在显示的画面）
            window.OpenBubbleMenuForTest(second.DisplayTitle);
            await Task.Delay(700);
            report.AppendLine($"AFTER_RIGHTCLICK_B={window.ActiveTabName}");
            report.AppendLine($"PANEL_OPEN_B={window.BubblePanelOpen}");

            report.AppendLine("RESULT=ok");
        }
        catch (Exception ex)
        {
            report.AppendLine($"ERROR={ex.GetType().Name}: {ex.Message}");
            report.AppendLine("RESULT=fail");
        }
        finally
        {
            TryWrite(reportPath, report.ToString());
            window.Close();
            Shutdown();
        }
    }

    /// <summary>
    /// 验证窗口位置/尺寸记忆：摆一个特定矩形 → 落盘 → 新开一个窗口看是否还原；
    /// 再验证「最大化时存的是还原态矩形而不是撑满后的屏幕尺寸」。
    /// </summary>
    private async Task RunUiGeometryAsync(string reportPath)
    {
        var report = new StringBuilder();

        // 下面要关掉第一个窗口再开第二个（模拟重启），默认的「最后一个窗口关闭即退出」会
        // 直接把进程干掉、报告都来不及写，所以这里改成显式退出。
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RemoteDesk");
        var uiFile = Path.Combine(dir, "ui.json");
        var profileFile = Path.Combine(dir, "profiles.json");

        // 这个开关会真的写配置，所以先备份，结束后原样还原
        var uiBackup = ReadOrNull(uiFile);
        var profileBackup = ReadOrNull(profileFile);

        const double targetLeft = 236;
        const double targetTop = 152;
        const double targetWidth = 1180;
        const double targetHeight = 812;

        try
        {
            var first = new MainWindow { ShowInTaskbar = false, Topmost = true };
            first.Show();
            first.Activate();
            first.UpdateLayout();
            first.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
            await Task.Delay(600);

            first.SetWindowGeometryForTest(targetLeft, targetTop, targetWidth, targetHeight);
            await Task.Delay(400);
            report.AppendLine($"APPLIED={FormatRect(first.WindowGeometry)}");

            // 这里刻意不手动落盘：等 0.8 秒的防抖计时器自己写，才是真实拖窗口走的路径
            await Task.Delay(1400);

            var saved = UiState.Load();
            var saveOk = Near(saved.WindowLeft, targetLeft) && Near(saved.WindowTop, targetTop)
                         && Near(saved.WindowWidth, targetWidth) && Near(saved.WindowHeight, targetHeight)
                         && !saved.WindowMaximized;
            report.AppendLine(
                $"SAVED={saved.WindowLeft:F0},{saved.WindowTop:F0},{saved.WindowWidth:F0},{saved.WindowHeight:F0}"
                + $" maximized={saved.WindowMaximized}");
            report.AppendLine($"SAVE_OK={saveOk}");

            // 最大化：写进去的必须是还原态矩形（1180×812），不是屏幕尺寸
            first.WindowState = WindowState.Maximized;
            await Task.Delay(700);
            first.CaptureWindowGeometryForTest();
            await Task.Delay(300);

            var savedWhenMax = UiState.Load();
            var saveMaxOk = savedWhenMax.WindowMaximized
                            && Near(savedWhenMax.WindowWidth, targetWidth)
                            && Near(savedWhenMax.WindowHeight, targetHeight);
            report.AppendLine(
                $"SAVED_WHEN_MAX={savedWhenMax.WindowWidth:F0}x{savedWhenMax.WindowHeight:F0}"
                + $" maximized={savedWhenMax.WindowMaximized}");
            report.AppendLine($"SAVE_MAX_OK={saveMaxOk}");

            first.WindowState = WindowState.Normal;
            await Task.Delay(400);
            var showShot = Capture(first, Path.ChangeExtension(reportPath, ".first.png"));
            report.AppendLine($"SHOT_FIRST={showShot}");
            first.Close();
            await Task.Delay(600);

            // 把「上次是最大化」清掉，单独验还原态的尺寸/位置
            var reset = UiState.Load();
            reset.WindowMaximized = false;
            reset.Save();

            // 新开一个窗口 ≙ 重新启动程序
            var second = new MainWindow { ShowInTaskbar = false, Topmost = true };
            second.Show();
            second.UpdateLayout();
            await Task.Delay(800);

            var restored = second.WindowGeometry;
            report.AppendLine($"RESTORED={FormatRect(restored)}");

            var restoreOk = Near(restored.Left, targetLeft) && Near(restored.Top, targetTop)
                            && Near(restored.Width, targetWidth) && Near(restored.Height, targetHeight);
            report.AppendLine($"RESTORE_OK={restoreOk}");
            report.AppendLine($"SHOT_RESTORED={Capture(second, Path.ChangeExtension(reportPath, ".restored.png"))}");

            second.Close();
            await Task.Delay(300);

            report.AppendLine($"RESULT={(saveOk && saveMaxOk && restoreOk ? "ok" : "fail")}");
            TryWrite(reportPath, report.ToString());
        }
        catch (Exception ex)
        {
            TryWrite(reportPath, report.Append($"{ex}\nRESULT=fail").ToString());
        }
        finally
        {
            RestoreOrDelete(uiFile, uiBackup);
            RestoreOrDelete(profileFile, profileBackup);
            Shutdown();
        }
    }

    private static bool Near(double? actual, double expected) =>
        actual is { } v && Math.Abs(v - expected) <= 2;

    private static string FormatRect((double Left, double Top, double Width, double Height, bool Maximized) r) =>
        $"left={r.Left:F0} top={r.Top:F0} size={r.Width:F0}x{r.Height:F0} maximized={r.Maximized}";

    private static byte[]? ReadOrNull(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void RestoreOrDelete(string path, byte[]? backup)
    {
        try
        {
            if (backup is null)
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }

                return;
            }

            File.WriteAllBytes(path, backup);
        }
        catch (Exception)
        {
            // 自检收尾失败不值得把进程弄崩
        }
    }

    private async Task RunUiDragAsync(string reportPath, int delta)
    {
        var report = new StringBuilder();

        try
        {
            var window = new MainWindow
            {
                SuppressConfigSave = true,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Topmost = true
            };

            window.Show();
            window.Activate();
            window.UpdateLayout();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);

            await Task.Delay(700);

            var (before, after) = await window.DragSidebarForTestAsync(delta);

            report.AppendLine($"DRAG_DELTA={delta}");
            report.AppendLine($"SIDEBAR_BEFORE={before:F0}");
            report.AppendLine($"SIDEBAR_AFTER={after:F0}");
            report.AppendLine($"DRAG={(Math.Abs(after - before) > 8 ? "ok" : "no-effect")}");

            var pngPath = Path.ChangeExtension(reportPath, ".png");
            report.AppendLine($"SCREENSHOT={Capture(window, pngPath)}");

            TryWrite(reportPath, report.ToString());
            window.Close();
            Shutdown(Math.Abs(after - before) > 8 ? 0 : 7);
        }
        catch (Exception ex)
        {
            report.AppendLine($"DRAG=exception: {ex.Message}");
            TryWrite(reportPath, report.ToString());
            Shutdown(6);
        }
    }

    /// <summary>
    /// 自检：「测试连通性」不弹窗，结果只出现在状态栏那一行。
    /// 先测一台真实主机（应出「连通正常 · 建链 xx ms」），再拿一条不完整的配置测一次（应出提示而不是对话框）。
    /// </summary>
    private async Task RunUiTestStatusAsync(string profileName, string reportPath)
    {
        var report = new StringBuilder();
        var window = new MainWindow
        {
            SuppressConfigSave = true,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = 0,
            Top = 0,
            Width = 1280,
            Height = 800,
            ShowInTaskbar = false,
            Topmost = true
        };

        try
        {
            window.Show();
            window.Activate();
            await Task.Delay(700);

            if (window.FindProfileByName(profileName) is not { } profile)
            {
                report.AppendLine($"PROFILE={profileName} NOT_FOUND");
                report.AppendLine("RESULT=fail");
                TryWrite(reportPath, report.ToString());
                window.Close();
                Shutdown(8);
                return;
            }

            window.SelectProfileForTest(profile);
            await Task.Delay(400);

            report.AppendLine($"PROFILE={profile.DisplayTitle} {profile.TargetEndpoint}");
            report.AppendLine(await window.TestConnectivityForTestAsync());
            report.AppendLine(
                $"SHOT_STATUS={CaptureScreen(window, Path.ChangeExtension(reportPath, ".status.png"))}");

            // 再拿一条缺主机地址的配置试：以前会弹「配置不完整」对话框，现在也只写状态栏
            var broken = window.FindProfileByName("连接 2");
            if (broken is not null)
            {
                window.SelectProfileForTest(broken);
                await Task.Delay(300);
                report.AppendLine("---- 不完整配置 ----");
                report.AppendLine(await window.TestConnectivityForTestAsync());
            }

            report.AppendLine("RESULT=ok");
            TryWrite(reportPath, report.ToString());
            window.Close();
            Shutdown(0);
        }
        catch (Exception ex)
        {
            report.AppendLine($"ERROR={ex.GetType().Name}: {ex.Message}");
            report.AppendLine("RESULT=fail");
            TryWrite(reportPath, report.ToString());
            Shutdown(9);
        }
    }

    /// <summary>
    /// 自检：全局快捷键。既验证「热键消息能把窗口收起/还原」，也验证「改成自定义组合后
    /// 立刻生效并落盘」。改的是真 ui.json，所以前后备份还原。
    /// </summary>
    private async Task RunUiHotkeysAsync(string reportPath)
    {
        var report = new StringBuilder();

        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RemoteDesk");
        var uiFile = Path.Combine(dir, "ui.json");
        var uiBackup = ReadOrNull(uiFile);

        MainWindow? window = null;

        try
        {
            window = new MainWindow
            {
                SuppressConfigSave = true,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = 60,
                Top = 60,
                Width = 1180,
                Height = 760,
                ShowInTaskbar = false,
                Topmost = true
            };

            window.Show();
            window.Activate();
            await Task.Delay(800);

            report.AppendLine($"HOTKEY_DEFAULT={window.HotkeyStateForTest}");

            // 1) 默认组合：走真正的 WM_HOTKEY 分发路径把窗口收起来，再按一次还原
            window.SimulateHotkeyForTest(window.MinimizeHotkeyIdForTest);
            await Task.Delay(600);
            var minOk = window.StateForTest == WindowState.Minimized;
            report.AppendLine($"MINIMIZED_BY_HOTKEY={minOk}");

            window.SimulateHotkeyForTest(window.MinimizeHotkeyIdForTest);
            await Task.Delay(900);
            var restoreOk = window.StateForTest != WindowState.Minimized;
            report.AppendLine($"RESTORED_BY_HOTKEY={restoreOk}");

            // 1.5) 轮询切换热键：注册上了没有；没有会话时按一下不能崩，也不该动窗口状态
            var cycleRegistered = window.CycleHotkeyRegisteredForTest;
            report.AppendLine($"CYCLE_REGISTERED={cycleRegistered}");
            window.SimulateHotkeyForTest(window.CycleHotkeyIdForTest);
            await Task.Delay(300);
            var cycleSafe = window.StateForTest != WindowState.Minimized;
            report.AppendLine($"CYCLE_NO_SESSION_SAFE={cycleSafe}");

            // 2) 改成自定义组合：注册要成功，并且新组合立刻能用
            var error = window.SetHotkeysForTest("Ctrl+Shift+F9", "Ctrl+Alt+Break");
            report.AppendLine($"CUSTOM_REGISTERED={error is null}");
            report.AppendLine($"HOTKEY_CUSTOM={window.HotkeyStateForTest}");

            await Task.Delay(200);
            var saved = UiState.Load().MinimizeHotkey;
            report.AppendLine($"SAVED_MIN={saved}");
            report.AppendLine($"SAVED_OK={saved == "Ctrl+Shift+F9"}");

            window.SimulateHotkeyForTest(window.MinimizeHotkeyIdForTest);
            await Task.Delay(600);
            var customMinOk = window.StateForTest == WindowState.Minimized;
            report.AppendLine($"MINIMIZED_BY_CUSTOM={customMinOk}");

            window.SimulateHotkeyForTest(window.MinimizeHotkeyIdForTest);
            await Task.Delay(900);

            // 3) 全局设置标签页本身：此时三条热键都是真实的组合，截一张看排版
            window.OpenSettingsForTest();
            await Task.Delay(800);
            report.AppendLine(
                $"SHOT_SETTINGS={CaptureScreen(window, Path.ChangeExtension(reportPath, ".settings.png"))}");

            // 再滚到底，把「全局快捷键」区一起拍下来核对排版
            window.ScrollSettingsToEndForTest();
            await Task.Delay(500);
            report.AppendLine(
                $"SHOT_SETTINGS_BOTTOM={CaptureScreen(window, Path.ChangeExtension(reportPath, ".settings-bottom.png"))}");
            window.CloseSettingsForTest();

            // 4) 允许「不要热键」：空串应解析成不注册，而不是回落到默认值
            var disableError = window.SetHotkeysForTest(string.Empty, string.Empty, string.Empty);
            report.AppendLine($"DISABLE_APPLIED={disableError is null}");
            report.AppendLine($"HOTKEY_DISABLED={window.HotkeyStateForTest}");
            var disabledOk = window.HotkeyStateForTest == "min=none;esc=none;cycle=none";

            var pass = minOk && restoreOk && error is null && saved == "Ctrl+Shift+F9"
                       && customMinOk && disabledOk
                       && cycleRegistered && cycleSafe;
            report.AppendLine($"RESULT={(pass ? "ok" : "fail")}");
            TryWrite(reportPath, report.ToString());
        }
        catch (Exception ex)
        {
            report.AppendLine($"ERROR={ex.GetType().Name}: {ex.Message}");
            report.AppendLine("RESULT=fail");
            TryWrite(reportPath, report.ToString());
        }
        finally
        {
            window?.Close();
            RestoreOrDelete(uiFile, uiBackup);
            Shutdown();
        }
    }

    /// <summary>
    /// 自检：在侧栏第一项上打真实右键，检查菜单是否弹出、三项的可用状态，并截一张含菜单的图。
    /// 菜单是独立的弹出窗口，必须用屏幕拷贝而不是 RenderTargetBitmap 才拍得到。
    /// </summary>
    private async Task RunUiMenuAsync(string reportPath)
    {
        var report = new StringBuilder();

        try
        {
            var window = new MainWindow
            {
                SuppressConfigSave = true,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Topmost = true
            };

            window.Show();
            window.Activate();
            window.UpdateLayout();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);

            await Task.Delay(700);

            report.AppendLine(await window.TestSessionMenuAsync());

            var pngPath = Path.ChangeExtension(reportPath, ".png");
            report.AppendLine($"SCREENSHOT={CaptureScreen(window, pngPath)}");

            // 再把首页卡片的右键菜单弹出来（含「卡片颜色」配色子菜单），顺带试一次改色
            window.CloseSidebarMenuForTest();
            await Task.Delay(300);
            report.AppendLine(window.TestHomeCardMenu());
            await Task.Delay(500);
            report.AppendLine(
                $"SCREENSHOT_CARD_MENU={CaptureScreen(window, Path.ChangeExtension(reportPath, ".card.png"))}");

            // 配置页可关闭：叉掉再「编辑」挂回来，标题应带主机名
            window.CloseAllMenusForTest();
            await Task.Delay(300);
            report.AppendLine(window.TestConfigTab());
            await Task.Delay(300);
            report.AppendLine(
                $"SCREENSHOT_CONFIG_TAB={CaptureScreen(window, Path.ChangeExtension(reportPath, ".config.png"))}");

            // 侧栏拖动排序：挪动再还原，顺带确认顺序落到了配置里
            var orderBefore = window.ProfileOrder;
            report.AppendLine($"ORDER_BEFORE={orderBefore}");
            report.AppendLine(window.MoveProfileForTest(0, window.ProfileCount - 1));
            report.AppendLine($"ORDER_AFTER={window.ProfileOrder}");
            window.RestoreProfileOrderForTest(orderBefore);
            report.AppendLine($"ORDER_RESTORED={window.ProfileOrder}");

            TryWrite(reportPath, report.ToString());
            window.Close();
            Shutdown(0);
        }
        catch (Exception ex)
        {
            report.AppendLine($"MENU=exception: {ex.Message}");
            TryWrite(reportPath, report.ToString());
            Shutdown(6);
        }
    }

    /// <summary>
    /// 自检用：打开配置页，读「代理来源」下拉里每行文字，并把下拉展开截一张图。
    /// 用来确认显示的是全局代理的自定义名称，而不是「全局代理 1 / 2」这种序号。
    /// </summary>
    private async Task RunUiProxyAsync(string reportPath)
    {
        var report = new StringBuilder();

        try
        {
            var window = new MainWindow
            {
                SuppressConfigSave = true,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Topmost = true
            };

            window.Show();
            window.Activate();
            window.UpdateLayout();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);

            await Task.Delay(700);

            report.AppendLine(window.TestProxySourceItems());
            report.AppendLine(
                $"SCREENSHOT_PROXY_PAGE={CaptureScreen(window, Path.ChangeExtension(reportPath, ".proxy.png"))}");

            window.SetProxySourceDropDownForTest(true);
            await Task.Delay(500);
            report.AppendLine(
                $"SCREENSHOT_PROXY_DROPDOWN={CaptureScreen(window, Path.ChangeExtension(reportPath, ".proxy-open.png"))}");
            window.SetProxySourceDropDownForTest(false);

            TryWrite(reportPath, report.ToString());
            window.Close();
            Shutdown(0);
        }
        catch (Exception ex)
        {
            report.AppendLine($"PROXY=exception: {ex.Message}");
            TryWrite(reportPath, report.ToString());
            Shutdown(6);
        }
    }

    private void RunSmokeTest(string outputPath)
    {
        var buffer = new StringWriter();
        var listener = new TextWriterTraceListener(buffer);
        var exitCode = 0;

        try
        {
            Trace.Listeners.Add(listener);
            PresentationTraceSources.Refresh();
            PresentationTraceSources.DataBindingSource.Listeners.Add(listener);
            PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;

            // 放到屏幕外，避免用户看到一闪而过的窗口
            var window = new MainWindow
            {
                SuppressConfigSave = true,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                Top = -20000
            };

            window.Show();
            window.UpdateLayout();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);

            var pngPath = Path.ChangeExtension(outputPath, ".png");
            var screenshotNote = Capture(window, pngPath);

            // 再截「配置」页：主窗口标签条是自绘的，先切到配置页，
            // 然后把编辑器里的每个分页逐页截图，用于人工核对表单密度与对齐。
            try
            {
                window.TestConfigTab();
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
                Capture(window, Path.ChangeExtension(outputPath, ".config.png"));

                var tabs = FindTabControl(window);
                if (tabs is not null && tabs.Items.Count > 1)
                {
                    for (var i = 0; i < tabs.Items.Count; i++)
                    {
                        tabs.SelectedIndex = i;
                        window.UpdateLayout();
                        window.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
                        Capture(window, Path.ChangeExtension(outputPath, $".config-{i}.png"));
                    }

                    tabs.SelectedIndex = 0;
                }
            }
            catch (Exception ex)
            {
                screenshotNote += " | 配置页截图失败：" + ex.Message;
            }

            window.Hide();

            listener.Flush();
            var bindingErrors = buffer.ToString();
            var count = string.IsNullOrWhiteSpace(bindingErrors)
                ? 0
                : bindingErrors.Split('\n').Count(l =>
                    l.Contains("System.Windows.Data Error", StringComparison.Ordinal));

            var report = new StringBuilder();
            report.AppendLine("XAML_LOAD=ok");
            report.AppendLine($"BINDING_ERRORS={count}");
            report.AppendLine($"GLOBALIZATION={DescribeGlobalizationMode()}");
            report.AppendLine($"SCREENSHOT={screenshotNote}");
            if (count > 0)
            {
                report.AppendLine("==== 绑定错误明细 ====");
                report.AppendLine(bindingErrors);
            }

            File.WriteAllText(outputPath, report.ToString(), Encoding.UTF8);
            exitCode = count == 0 ? 0 : 3;
        }
        catch (Exception ex)
        {
            TryWrite(outputPath, $"XAML_LOAD=FAILED\n{ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
            exitCode = 2;
        }
        finally
        {
            Trace.Listeners.Remove(listener);
            listener.Dispose();
        }

        Shutdown(exitCode);
    }

    private static TabControl? FindTabControl(DependencyObject root)
    {
        if (root is TabControl found)
        {
            return found;
        }

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var hit = FindTabControl(VisualTreeHelper.GetChild(root, i));
            if (hit is not null)
            {
                return hit;
            }
        }

        return null;
    }

    private static string Capture(Window window, string pngPath)
    {
        try
        {
            var w = (int)Math.Ceiling(window.ActualWidth);
            var h = (int)Math.Ceiling(window.ActualHeight);
            if (w <= 0 || h <= 0)
            {
                return $"skipped (size {w}x{h})";
            }

            var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(window);

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            using var fs = File.Create(pngPath);
            encoder.Save(fs);
            return $"ok {w}x{h}";
        }
        catch (Exception ex)
        {
            return $"failed: {ex.Message}";
        }
    }

    /// <summary>
    /// 自检用：确认部署目录的 runtimeconfig.json 真的带着 UseNls 开关（Issue #1 的 ICU 启动崩溃就走这条），
    /// 顺带打出当前文化，用来确认改用 NLS 后中文环境没受影响。
    /// </summary>
    private static string DescribeGlobalizationMode()
    {
        string mode;
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "RemoteDeskQR.runtimeconfig.json");
            if (!File.Exists(path))
            {
                mode = "no-runtimeconfig";
            }
            else if (File.ReadAllText(path).Contains("\"System.Globalization.UseNls\": true", StringComparison.Ordinal))
            {
                mode = "UseNls";
            }
            else
            {
                mode = "not-set";
            }
        }
        catch (Exception ex)
        {
            mode = "error:" + ex.GetType().Name;
        }

        return $"{mode}|culture={CultureInfo.CurrentCulture.Name}|ui={CultureInfo.CurrentUICulture.Name}";
    }

    private static void TryWrite(string path, string content)
    {
        try
        {
            File.WriteAllText(path, content, Encoding.UTF8);
        }
        catch (Exception)
        {
            // 报告写不了就只能靠退出码
        }
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (_isSmokeTest)
        {
            e.Handled = true;
            Shutdown(4);
            return;
        }

        MessageBox.Show($"操作失败：\n{e.Exception.Message}", "RemoteDeskQR",
            MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
