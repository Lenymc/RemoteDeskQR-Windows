using System.Diagnostics;
using System.IO;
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

            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                _ = RunUiConnectAsync(host, port, user, password, report, cycle, resize, menuCheck);
            }));

            return;
        }

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }

    /// <summary>真实拉起一条内嵌会话，截屏确认画面确实渲染在标签页里。</summary>
    private async Task RunUiConnectAsync(string host, int port, string user, string password,
        string reportPath, bool cycle = false, bool resize = false, bool menuCheck = false)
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

            if (resize)
            {
                // 缩小窗口，验证远端分辨率是否跟着变（而不是把画面拉伸变形）
                report.AppendLine("---- 缩放测试 ----");
                report.AppendLine($"BEFORE={window.ActiveSessionState}");
                window.Width -= 220;
                window.Height -= 160;
                window.UpdateLayout();

                for (var i = 0; i < 12; i++)
                {
                    await Task.Delay(500);
                }

                report.AppendLine($"AFTER={window.ActiveSessionState}");

                var pngPath3 = Path.Combine(
                    Path.GetDirectoryName(pngPath) ?? ".",
                    Path.GetFileNameWithoutExtension(pngPath) + ".resized.png");
                report.AppendLine($"SCREENSHOT_AFTER_RESIZE={CaptureScreen(window, pngPath3)}");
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

    private static string CaptureScreen(Window window, string pngPath)
    {
        try
        {
            var w = (int)Math.Ceiling(window.ActualWidth);
            var h = (int)Math.Ceiling(window.ActualHeight);
            if (w <= 0 || h <= 0)
            {
                return $"skipped (size {w}x{h})";
            }

            using var bmp = new System.Drawing.Bitmap(w, h);
            using var g = System.Drawing.Graphics.FromImage(bmp);
            g.CopyFromScreen((int)window.Left, (int)window.Top, 0, 0,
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

            // 再截一张「代理」页，验证嵌套布局（代理配置区 + 说明卡片）
            var tabs = FindTabControl(window);
            if (tabs is not null && tabs.Items.Count > 1)
            {
                tabs.SelectedIndex = 1;
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
                Capture(window, Path.ChangeExtension(outputPath, ".proxy.png"));
                tabs.SelectedIndex = 0;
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
