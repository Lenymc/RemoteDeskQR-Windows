using System.Runtime.CompilerServices;
using Microsoft.CSharp.RuntimeBinder;

namespace RemoteDesk.App.Interop;

/// <summary>
/// 按名字读写 COM 对象成员（走 IDispatch 后期绑定）。
///
/// 为什么不用强类型互操作：内嵌 RDP 需要 mstscax.dll 的 COM 接口，而生成
/// 互操作程序集要 aximp/tlbimp（随 Windows SDK 提供，本机没有）。
/// MsRdpClient 是 dual 接口，IDispatch 通道完整可用，所以直接用后期绑定，
/// 顺带还能做到「某个属性在当前版本不存在就跳过」——不同 Windows 版本暴露的
/// AdvancedSettings 层数不一样，强类型反而更难兼容。
///
/// 每个成员名要各自的 CallSite：绑定器把「名字」编译进委托，复用同一个站点
/// 等于所有属性都写到第一个名字上。
/// </summary>
internal static class ComDyn
{
    private static readonly Dictionary<string, CallSite<Action<CallSite, object, object?>>> SetSites =
        new(StringComparer.Ordinal);

    private static readonly Dictionary<string, CallSite<Func<CallSite, object, object?>>> GetSites =
        new(StringComparer.Ordinal);

    private static readonly Dictionary<string, CallSite<Action<CallSite, object>>> InvokeSites =
        new(StringComparer.Ordinal);

    /// <summary>
    /// 七个入参的方法调用站点（目前只有 UpdateSessionDisplaySettings 用）。
    /// 单独一套是因为 CallSite 的参数个数在建站点时就固定了，没法复用无参那一套。
    /// </summary>
    private static readonly Dictionary<string, CallSite<Action<CallSite,
        object, object?, object?, object?, object?, object?, object?, object?>>> Invoke7Sites =
        new(StringComparer.Ordinal);

    public static bool TrySet(object target, string name, object? value)
    {
        try
        {
            var site = GetSetSite(name);
            site.Target(site, target, value);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static object? TryGet(object target, string name)
    {
        try
        {
            var site = GetGetSite(name);
            return site.Target(site, target);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>无参方法调用（Connect / Disconnect 这类）。</summary>
    public static bool TryInvoke(object target, string name)
    {
        try
        {
            var site = GetInvokeSite(name);
            site.Target(site, target);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>带 7 个入参的方法调用（IDispatch 的方法参数个数是固定签名的）。</summary>
    public static bool TryInvoke7(object target, string name,
        object? a1, object? a2, object? a3, object? a4, object? a5, object? a6, object? a7)
    {
        try
        {
            var site = GetInvoke7Site(name);
            site.Target(site, target, a1, a2, a3, a4, a5, a6, a7);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>支持 "AdvancedSettings3.AudioRedirectionMode" 这种路径写法。</summary>
    public static bool TrySetPath(object root, string path, object? value)
    {
        var dot = path.LastIndexOf('.');
        if (dot < 0)
        {
            return TrySet(root, path, value);
        }

        var owner = TryGetPath(root, path[..dot]);
        return owner is not null && TrySet(owner, path[(dot + 1)..], value);
    }

    public static object? TryGetPath(object root, string path)
    {
        object? current = root;
        foreach (var segment in path.Split('.'))
        {
            if (current is null)
            {
                return null;
            }

            current = TryGet(current, segment);
        }

        return current;
    }

    /// <summary>依次尝试若干路径，第一个成功即返回。用于版本差异的属性。</summary>
    public static bool TrySetFirst(object root, object? value, params string[] paths)
    {
        foreach (var path in paths)
        {
            if (TrySetPath(root, path, value))
            {
                return true;
            }
        }

        return false;
    }

    private static CallSite<Action<CallSite, object, object?>> GetSetSite(string name)
    {
        lock (SetSites)
        {
            if (SetSites.TryGetValue(name, out var cached))
            {
                return cached;
            }

            var site = CallSite<Action<CallSite, object, object?>>.Create(
                Binder.SetMember(
                    CSharpBinderFlags.None,
                    name,
                    typeof(ComDyn),
                    new[]
                    {
                        CSharpArgumentInfo.Create(CSharpArgumentInfoFlags.None, null),
                        CSharpArgumentInfo.Create(CSharpArgumentInfoFlags.None, null)
                    }));

            SetSites[name] = site;
            return site;
        }
    }

    private static CallSite<Func<CallSite, object, object?>> GetGetSite(string name)
    {
        lock (GetSites)
        {
            if (GetSites.TryGetValue(name, out var cached))
            {
                return cached;
            }

            var site = CallSite<Func<CallSite, object, object?>>.Create(
                Binder.GetMember(
                    CSharpBinderFlags.None,
                    name,
                    typeof(ComDyn),
                    new[] { CSharpArgumentInfo.Create(CSharpArgumentInfoFlags.None, null) }));

            GetSites[name] = site;
            return site;
        }
    }

    private static CallSite<Action<CallSite, object>> GetInvokeSite(string name)
    {
        lock (InvokeSites)
        {
            if (InvokeSites.TryGetValue(name, out var cached))
            {
                return cached;
            }

            var site = CallSite<Action<CallSite, object>>.Create(
                Binder.InvokeMember(
                    CSharpBinderFlags.None,
                    name,
                    null,
                    typeof(ComDyn),
                    new[] { CSharpArgumentInfo.Create(CSharpArgumentInfoFlags.None, null) }));

            InvokeSites[name] = site;
            return site;
        }
    }

    private static CallSite<Action<CallSite,
        object, object?, object?, object?, object?, object?, object?, object?>> GetInvoke7Site(string name)
    {
        lock (Invoke7Sites)
        {
            if (Invoke7Sites.TryGetValue(name, out var cached))
            {
                return cached;
            }

            var infos = new CSharpArgumentInfo[8];
            for (var i = 0; i < infos.Length; i++)
            {
                infos[i] = CSharpArgumentInfo.Create(CSharpArgumentInfoFlags.None, null);
            }

            var site = CallSite<Action<CallSite,
                object, object?, object?, object?, object?, object?, object?, object?>>.Create(
                Binder.InvokeMember(CSharpBinderFlags.None, name, null, typeof(ComDyn), infos));

            Invoke7Sites[name] = site;
            return site;
        }
    }
}
