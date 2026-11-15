using System.Net.Sockets;
using System.Text;
using RemoteDesk.Core.Models;
using RemoteDesk.Core.Proxy;
using RemoteDesk.Core.Rdp;
using RemoteDesk.Core.Security;
using RemoteDesk.Core.Tunnel;

namespace RemoteDesk.SelfTest;

internal static class Program
{
    private static int _pass;
    private static int _fail;

    private static async Task<int> Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.WriteLine("RemoteDesk 自测 —— 代理协议与隧道转发");
        Console.WriteLine(new string('-', 62));

        await Test("HTTP CONNECT（无认证）建立隧道并回显", async () =>
        {
            await using var echo = new EchoServer();
            await using var proxy = new HttpProxyMock();
            var connector = new HttpConnectConnector("127.0.0.1", proxy.Port, null, null);
            await using var conn = await connector.ConnectAsync("127.0.0.1", echo.Port, Ct(5));
            Assert(await EchoRoundTripAsync(conn.Stream, Ct(5)), "回显内容不一致");
        });

        await Test("HTTP CONNECT（Basic 认证）带上正确的 Proxy-Authorization", async () =>
        {
            await using var echo = new EchoServer();
            await using var proxy = new HttpProxyMock("proxyuser", "p@ss word");
            var connector = new HttpConnectConnector("127.0.0.1", proxy.Port, "proxyuser", "p@ss word");
            await using var conn = await connector.ConnectAsync("127.0.0.1", echo.Port, Ct(5));
            Assert(await EchoRoundTripAsync(conn.Stream, Ct(5)), "回显内容不一致");
            var expected = "Basic " + Convert.ToBase64String(
                Encoding.UTF8.GetBytes("proxyuser:p@ss word"));
            Assert(proxy.LastAuthHeader == expected, $"认证头不符：{proxy.LastAuthHeader}");
        });

        await Test("HTTP CONNECT（密码错误）应抛出可读的 407 错误", async () =>
        {
            await using var echo = new EchoServer();
            await using var proxy = new HttpProxyMock("proxyuser", "correct");
            var connector = new HttpConnectConnector("127.0.0.1", proxy.Port, "proxyuser", "wrong");
            try
            {
                await using var conn = await connector.ConnectAsync("127.0.0.1", echo.Port, Ct(5));
                throw new Exception("预期抛异常但没有");
            }
            catch (ProxyException ex)
            {
                Assert(ex.Message.Contains("407"), $"错误信息里没有 407：{ex.Message}");
            }
        });

        await Test("SOCKS5（无认证）建立隧道并回显", async () =>
        {
            await using var echo = new EchoServer();
            await using var proxy = new Socks5ProxyMock();
            var connector = new Socks5Connector("127.0.0.1", proxy.Port, null, null);
            await using var conn = await connector.ConnectAsync("127.0.0.1", echo.Port, Ct(5));
            Assert(await EchoRoundTripAsync(conn.Stream, Ct(5)), "回显内容不一致");
            Assert(proxy.LastAtyp == 0x01, $"IP 目标的 ATYP 应为 1，实际 {proxy.LastAtyp}");
        });

        await Test("SOCKS5（用户名/密码认证）握手成功", async () =>
        {
            await using var echo = new EchoServer();
            await using var proxy = new Socks5ProxyMock("suser", "spass");
            var connector = new Socks5Connector("127.0.0.1", proxy.Port, "suser", "spass");
            await using var conn = await connector.ConnectAsync("127.0.0.1", echo.Port, Ct(5));
            Assert(await EchoRoundTripAsync(conn.Stream, Ct(5)), "回显内容不一致");
        });

        await Test("SOCKS5（密码错误）应被代理拒绝", async () =>
        {
            await using var echo = new EchoServer();
            await using var proxy = new Socks5ProxyMock("suser", "right");
            var connector = new Socks5Connector("127.0.0.1", proxy.Port, "suser", "bad");
            try
            {
                await using var conn = await connector.ConnectAsync("127.0.0.1", echo.Port, Ct(5));
                throw new Exception("预期抛异常但没有");
            }
            catch (ProxyException ex)
            {
                Assert(ex.Message.Contains("认证"), $"错误信息不含认证提示：{ex.Message}");
            }
        });

        await Test("SOCKS5（RemoteDns=true）域名交给代理，ATYP 应为 3", async () =>
        {
            await using var echo = new EchoServer();
            await using var proxy = new Socks5ProxyMock();
            var connector = new Socks5Connector("127.0.0.1", proxy.Port, null, null, remoteDns: true);
            await using var conn = await connector.ConnectAsync("localhost", echo.Port, Ct(5));
            Assert(proxy.LastAtyp == 0x03, $"域名的 ATYP 应为 3，实际 {proxy.LastAtyp}");
            Assert(proxy.LastHost == "localhost", $"代理收到的域名不对：{proxy.LastHost}");
            Assert(await EchoRoundTripAsync(conn.Stream, Ct(5)), "回显内容不一致");
        });

        await Test("SOCKS5（RemoteDns=false）本地解析，ATYP 应为 1", async () =>
        {
            await using var echo = new EchoServer();
            await using var proxy = new Socks5ProxyMock();
            var connector = new Socks5Connector("127.0.0.1", proxy.Port, null, null, remoteDns: false);
            await using var conn = await connector.ConnectAsync("localhost", echo.Port, Ct(5));
            Assert(proxy.LastAtyp == 0x01, $"本地解析后 ATYP 应为 1，实际 {proxy.LastAtyp}");
        });

        await Test("SOCKS4a（域名）建立隧道并回显", async () =>
        {
            await using var echo = new EchoServer();
            await using var proxy = new Socks4ProxyMock();
            var connector = new Socks4Connector("127.0.0.1", proxy.Port, "testuser", remoteDns: true);
            await using var conn = await connector.ConnectAsync("localhost", echo.Port, Ct(5));
            Assert(proxy.LastHost == "localhost", $"SOCKS4a 应把域名传给代理，实际 {proxy.LastHost}");
            Assert(proxy.LastUserId == "testuser", $"USERID 不对：{proxy.LastUserId}");
            Assert(await EchoRoundTripAsync(conn.Stream, Ct(5)), "回显内容不一致");
        });

        await Test("隧道端到端：本地端口 → SOCKS5 → 目标，双向数据一致", async () =>
        {
            await using var echo = new EchoServer();
            await using var proxy = new Socks5ProxyMock();

            var settings = new ProxySettings
            {
                Type = ProxyType.Socks5,
                Host = "127.0.0.1",
                Port = proxy.Port,
                RemoteDns = true
            };

            var connector = ProxyConnectorFactory.Create(settings);
            await using var tunnel = TunnelServer.Start(connector, "127.0.0.1", echo.Port);

            Assert(tunnel.LocalPort > 0, "隧道未分配到端口");

            using var client = new TcpClient();
            await client.ConnectAsync("127.0.0.1", tunnel.LocalPort, Ct(5));
            Assert(await EchoRoundTripAsync(client.GetStream(), Ct(5)), "隧道回显内容不一致");
        });

        await Test("隧道并发：3 条连接各自独立转发", async () =>
        {
            await using var echo = new EchoServer();
            await using var proxy = new Socks5ProxyMock();
            var settings = new ProxySettings
            {
                Type = ProxyType.HttpConnect,
                Host = "127.0.0.1",
                Port = 0
            };

            await using var httpProxy = new HttpProxyMock();
            settings.Port = httpProxy.Port;

            var connector = ProxyConnectorFactory.Create(settings);
            await using var tunnel = TunnelServer.Start(connector, "127.0.0.1", echo.Port);

            var tasks = Enumerable.Range(0, 3).Select(async _ =>
            {
                using var c = new TcpClient();
                await c.ConnectAsync("127.0.0.1", tunnel.LocalPort, Ct(8));
                return await EchoRoundTripAsync(c.GetStream(), Ct(8));
            }).ToArray();

            var results = await Task.WhenAll(tasks);
            Assert(results.All(r => r), "有连接的数据不一致");
        });

        await Test(".rdp 内容生成：地址、分辨率、证书策略、驱动器重定向", () =>
        {
            var opts = new RdpOptions
            {
                DesktopWidth = 2560,
                DesktopHeight = 1440,
                UseMultiMon = false,
                RedirectDrives = true,
                DriveList = "C,D",
                IgnoreServerCertificate = true
            };

            var content = RdpFileBuilder.Build(opts, "127.0.0.1", 39999, @"CORP\administrator");

            Assert(content.Contains("full address:s:127.0.0.1:39999"), "full address 不正确");
            Assert(content.Contains("desktopwidth:i:2560"), "宽度不正确");
            Assert(content.Contains("desktopheight:i:1440"), "高度不正确");
            Assert(content.Contains("authentication level:i:0"), "证书策略不正确");
            Assert(content.Contains(@"drivestoredirect:s:C:\;D:\"), "驱动器重定向格式不正确");
            Assert(content.Contains(@"username:s:CORP\administrator"), "用户名未以 DOMAIN\\user 形式写入");
            Assert(!content.Contains("domain:s:"), "不应再单独写 domain 项，避免与 username 冲突");
            return Task.CompletedTask;
        });

        await Test(".rdp 文件写盘为 UTF-16 LE 带 BOM", () =>
        {
            var path = Path.Combine(Path.GetTempPath(), $"rdp-test-{Guid.NewGuid():N}.rdp");
            RdpFileBuilder.WriteFile(path, RdpFileBuilder.Build(new RdpOptions(), "127.0.0.1", 1234));
            var bytes = File.ReadAllBytes(path);
            Assert(bytes.Length > 2 && bytes[0] == 0xFF && bytes[1] == 0xFE, "缺少 UTF-16 LE BOM");
            File.Delete(path);
            return Task.CompletedTask;
        });

        await Test("连通性探测：目标端口关闭时应返回失败而非抛异常", async () =>
        {
            var settings = new ProxySettings { Type = ProxyType.None, ConnectTimeoutSeconds = 3 };
            // 用一个几乎不可能有服务监听的端口
            var result = await ConnectivityTester.TestAsync(settings, "127.0.0.1", 1, Ct(8));
            Assert(!result.Success, "对关闭端口居然探测成功");
            Assert(result.Message.Length > 0, "没有错误说明");
        });

        await Test("回环地址池：分配不冲突，非法值被拒绝", () =>
        {
            var first = LoopbackAddressPool.Allocate(Array.Empty<string?>());
            Assert(first == "127.0.0.2", $"首个分配应为 127.0.0.2，实际 {first}");

            var second = LoopbackAddressPool.Allocate(new[] { "127.0.0.2" });
            Assert(second == "127.0.0.3", $"第二个分配应为 127.0.0.3，实际 {second}");

            Assert(!LoopbackAddressPool.IsValid("192.0.2.1"), "非回环地址不该通过校验");
            Assert(!LoopbackAddressPool.IsValid(string.Empty), "空值不该通过校验");
            Assert(!LoopbackAddressPool.IsValid("127.0.0.300"), "越界地址不该通过校验");
            Assert(LoopbackAddressPool.IsValid("127.0.0.9"), "127.0.0.9 应通过校验");
            return Task.CompletedTask;
        });

        await Test("凭据目标名按连接隔离（TERMSRV/回环地址）", () =>
        {
            var a = new ConnectionProfile { LoopbackAddress = "127.0.0.2" };
            var b = new ConnectionProfile { LoopbackAddress = "127.0.0.3" };
            var none = new ConnectionProfile { LoopbackAddress = string.Empty };

            Assert(a.CredentialTarget == "TERMSRV/127.0.0.2", $"实际 {a.CredentialTarget}");
            Assert(b.CredentialTarget == "TERMSRV/127.0.0.3", $"实际 {b.CredentialTarget}");
            Assert(a.CredentialTarget != b.CredentialTarget, "两个连接的凭据条目不该相同");
            Assert(none.CredentialTarget == "TERMSRV/127.0.0.1", $"未分配时应退回 127.0.0.1，实际 {none.CredentialTarget}");
            return Task.CompletedTask;
        });

        await Test("凭据用户名按域组合成 DOMAIN\\user", () =>
        {
            var withDomain = new ConnectionProfile { UserName = "admin", Domain = "CORP" };
            Assert(withDomain.CredentialUserName == @"CORP\admin", $"实际 {withDomain.CredentialUserName}");

            var plain = new ConnectionProfile { UserName = "administrator" };
            Assert(plain.CredentialUserName == "administrator", $"实际 {plain.CredentialUserName}");

            var already = new ConnectionProfile { UserName = @"CORP\admin", Domain = "OTHER" };
            Assert(already.CredentialUserName == @"CORP\admin", $"不该重复加域，实际 {already.CredentialUserName}");
            Assert(already.EffectiveDomain == string.Empty, $"用户名已带域时不该再传 Domain，实际 {already.EffectiveDomain}");
            Assert(withDomain.EffectiveDomain == "CORP", $"实际 {withDomain.EffectiveDomain}");
            return Task.CompletedTask;
        });

        await Test("隧道可绑定 127.0.0.2 并正常转发", async () =>
        {
            await using var echo = new EchoServer();
            await using var proxy = new Socks5ProxyMock();
            var connector = new Socks5Connector("127.0.0.1", proxy.Port, null, null);
            await using var tunnel = TunnelServer.Start(connector, "127.0.0.1", echo.Port, 0, "127.0.0.2");

            Assert(tunnel.BindAddress == "127.0.0.2", $"绑定地址为 {tunnel.BindAddress}");

            using var client = new TcpClient();
            await client.ConnectAsync("127.0.0.2", tunnel.LocalPort, Ct(5));
            Assert(await EchoRoundTripAsync(client.GetStream(), Ct(5)), "隧道回显内容不一致");
        });

        await Test("Windows 凭据：RDP 凭据写入 / 读取 / 删除往返（UTF-16 密码）", () =>
        {
            // 用独立的回环地址，避免污染真实配置的 TERMSRV 条目
            const string host = "127.0.0.240";
            const string user = @"TESTDOMAIN\probe";
            const string password = "P@ssw0rd-测试-123";

            try
            {
                WindowsCredentialStore.SaveRdpCredential(host, user, password);

                Assert(WindowsCredentialStore.RdpCredentialExists(host), "凭据写入后检测不到");

                var read = WindowsCredentialStore.TryReadRdpCredential(host);
                Assert(read is not null, "读不回刚写入的凭据");
                Assert(read!.UserName == user, $"用户名不符：{read.UserName}");
                Assert(read.Password == password, "密码不一致（CredentialBlob 必须是 UTF-16 LE）");

                // 覆盖写入应当更新而不是报错
                WindowsCredentialStore.SaveRdpCredential(host, user, "rotated-secret");
                Assert(WindowsCredentialStore.TryReadRdpCredential(host)!.Password == "rotated-secret",
                    "覆盖写入未生效");
            }
            finally
            {
                WindowsCredentialStore.DeleteRdpCredential(host);
            }

            Assert(!WindowsCredentialStore.RdpCredentialExists(host), "删除后仍能读到");
            return Task.CompletedTask;
        });

        await Test("Windows 凭据：目标名格式为 TERMSRV/<主机>", () =>
        {
            Assert(WindowsCredentialStore.RdpTarget("127.0.0.5") == "TERMSRV/127.0.0.5",
                "RDP 凭据目标名格式不正确");
            return Task.CompletedTask;
        });

        await Test("Windows 凭据：GENERIC 底层读写正常（RDP 凭据所依赖的写入类型）", () =>
        {
            var target = "RemoteDesk-SelfTest/" + Guid.NewGuid().ToString("N");
            const string user = "probe";
            const string password = "another-secret";

            try
            {
                WindowsCredentialStore.Write(target, user, password, CredentialType.Generic);
                var read = WindowsCredentialStore.TryRead(target, CredentialType.Generic);
                Assert(read is not null, "读不回 GENERIC 凭据");
                Assert(read!.Password == password, "GENERIC 凭据密码不一致");
            }
            finally
            {
                WindowsCredentialStore.Delete(target, CredentialType.Generic);
            }

            return Task.CompletedTask;
        });

        Console.WriteLine(new string('-', 62));
        Console.WriteLine($"通过 {_pass} 项，失败 {_fail} 项");
        return _fail == 0 ? 0 : 1;
    }

    private static CancellationToken Ct(int seconds) => new CancellationTokenSource(
        TimeSpan.FromSeconds(seconds)).Token;

    private static async Task Test(string name, Func<Task> body)
    {
        try
        {
            await body();
            _pass++;
            Console.WriteLine($"  PASS  {name}");
        }
        catch (Exception ex)
        {
            _fail++;
            Console.WriteLine($"  FAIL  {name}");
            Console.WriteLine($"        {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    /// <summary>往流里写一段随机载荷并读回，验证隧道真的把字节送到了目标侧。</summary>
    private static async Task<bool> EchoRoundTripAsync(Stream stream, CancellationToken ct)
    {
        var payload = Encoding.UTF8.GetBytes("RemoteDesk-Probe-" + Guid.NewGuid().ToString("N"));
        await stream.WriteAsync(payload, ct);
        await stream.FlushAsync(ct);

        var back = new byte[payload.Length];
        await NetIo.ReadExactAsync(stream, back, ct);
        return back.AsSpan().SequenceEqual(payload);
    }
}
