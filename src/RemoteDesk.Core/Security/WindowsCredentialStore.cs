using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace RemoteDesk.Core.Security;

/// <summary>凭据类型，取值与 Win32 CRED_TYPE_* 一致。</summary>
public enum CredentialType : uint
{
    Generic = 1,
    DomainPassword = 2,
    DomainCertificate = 3
}

/// <summary>凭据持久化范围，取值与 Win32 CRED_PERSIST_* 一致。</summary>
public enum CredentialPersistence : uint
{
    Session = 1,
    LocalMachine = 2,
    Enterprise = 3
}

public sealed record StoredCredential(string UserName, string Password);

/// <summary>
/// Windows 凭据管理器（CredWrite / CredRead / CredDelete）的封装。
///
/// 关键点：mstsc 勾选「记住我」时写入的就是 <c>CRED_TYPE_DOMAIN_PASSWORD</c> 类型、
/// TargetName 为 <c>TERMSRV/&lt;主机&gt;</c> 的凭据，且 CredentialBlob 必须是 UTF-16 LE 编码的密码。
/// 这里原样复刻同样的格式，从而让 mstsc 在连接时自动取到凭据、不再弹密码框。
/// </summary>
public static class WindowsCredentialStore
{
    public const string RdpTargetPrefix = "TERMSRV/";

    /// <summary>
    /// 写入 RDP 凭据时使用的类型。
    ///
    /// 实测结论：Windows 11 上 CredWrite 写 CRED_TYPE_DOMAIN_PASSWORD 会返回
    /// 87 (ERROR_INVALID_PARAMETER)，用系统自带 cmdkey 写入同样失败；而 CRED_TYPE_GENERIC
    /// 可以正常写入/读取/删除。GENERIC 也正是社区长期使用的
    /// <c>cmdkey /generic:TERMSRV/&lt;host&gt;</c> 免密方案所用的类型，mstsc 能正常取用。
    /// 因此写入统一用 GENERIC，读取时两种类型都尝试，删除时两种都清掉。
    /// </summary>
    public const CredentialType RdpCredentialType = CredentialType.Generic;

    private static readonly CredentialType[] RdpReadOrder =
    {
        CredentialType.Generic,
        CredentialType.DomainPassword
    };

    private const int ErrorNotFound = 1168;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDENTIAL
    {
        public uint Flags;
        public uint Type;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string TargetName;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string? Comment;

        public long LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string? TargetAlias;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string? UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWriteW(ref CREDENTIAL credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredReadW(string target, uint type, uint reservedFlag, out IntPtr credentialPtr);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDeleteW(string target, uint type, uint flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);

    /// <summary>构造 RDP 凭据的目标名，例如 <c>TERMSRV/127.0.0.5</c>。注意不含端口。</summary>
    public static string RdpTarget(string host) => RdpTargetPrefix + host.Trim();

    /// <summary>写入（或覆盖）一条凭据。密码以 UTF-16 LE 存入，符合 DOMAIN_PASSWORD 的类型要求。</summary>
    public static void Write(string target, string userName, string password,
        CredentialType type = CredentialType.DomainPassword,
        CredentialPersistence persistence = CredentialPersistence.LocalMachine,
        string? comment = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target);

        var blob = string.IsNullOrEmpty(password) ? Array.Empty<byte>() : Encoding.Unicode.GetBytes(password);
        var blobPtr = blob.Length > 0 ? Marshal.AllocHGlobal(blob.Length) : IntPtr.Zero;

        try
        {
            if (blob.Length > 0)
            {
                Marshal.Copy(blob, 0, blobPtr, blob.Length);
            }

            var credential = new CREDENTIAL
            {
                Flags = 0,
                Type = (uint)type,
                TargetName = target,
                Comment = comment,
                CredentialBlobSize = (uint)blob.Length,
                CredentialBlob = blobPtr,
                Persist = (uint)persistence,
                AttributeCount = 0,
                Attributes = IntPtr.Zero,
                TargetAlias = null,
                UserName = userName ?? string.Empty
            };

            if (!CredWriteW(ref credential, 0))
            {
                var code = Marshal.GetLastWin32Error();
                throw new Win32Exception(code, DescribeWriteFailure(code));
            }
        }
        finally
        {
            if (blobPtr != IntPtr.Zero)
            {
                // 清零后再释放，避免密码残留在进程堆里
                for (var i = 0; i < blob.Length; i++)
                {
                    Marshal.WriteByte(blobPtr, i, 0);
                }

                Marshal.FreeHGlobal(blobPtr);
            }

            Array.Clear(blob);
        }
    }

    /// <summary>读取凭据；不存在或类型不匹配时返回 null。</summary>
    public static StoredCredential? TryRead(string target,
        CredentialType type = CredentialType.DomainPassword)
    {
        if (!CredReadW(target, (uint)type, 0, out var ptr))
        {
            return null;
        }

        try
        {
            var credential = Marshal.PtrToStructure<CREDENTIAL>(ptr);
            var size = (int)credential.CredentialBlobSize;
            var password = string.Empty;

            if (size > 0 && credential.CredentialBlob != IntPtr.Zero)
            {
                var buffer = new byte[size];
                Marshal.Copy(credential.CredentialBlob, buffer, 0, size);
                password = Encoding.Unicode.GetString(buffer);
                Array.Clear(buffer);
            }

            return new StoredCredential(credential.UserName ?? string.Empty, password);
        }
        finally
        {
            CredFree(ptr);
        }
    }

    /// <summary>删除凭据。本来就不存在也算成功。</summary>
    public static bool Delete(string target, CredentialType type = CredentialType.DomainPassword)
    {
        if (CredDeleteW(target, (uint)type, 0))
        {
            return true;
        }

        return Marshal.GetLastWin32Error() == ErrorNotFound;
    }

    public static void SaveRdpCredential(string host, string userName, string password)
        => Write(RdpTarget(host), userName, password, RdpCredentialType,
            CredentialPersistence.LocalMachine, "RemoteDesk 远程桌面凭据");

    /// <summary>按 GENERIC 优先、DOMAIN_PASSWORD 兜底的顺序读取。</summary>
    public static StoredCredential? TryReadRdpCredential(string host)
    {
        var target = RdpTarget(host);
        foreach (var type in RdpReadOrder)
        {
            var found = TryRead(target, type);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>两种类型都清掉，避免残留。</summary>
    public static bool DeleteRdpCredential(string host)
    {
        var target = RdpTarget(host);
        var anyDeleted = false;
        foreach (var type in RdpReadOrder)
        {
            if (Delete(target, type))
            {
                anyDeleted = true;
            }
        }

        return anyDeleted;
    }

    /// <summary>主机上是否已经存在同名的 RDP 凭据（用于覆盖前提示）。</summary>
    public static bool RdpCredentialExists(string host) => TryReadRdpCredential(host) is not null;

    private static string DescribeWriteFailure(int code) => code switch
    {
        5 => "写入凭据被拒绝（权限不足）。如果组策略禁用了凭据管理器，需要管理员放开。",
        87 => "凭据参数无效，请检查用户名与密码。",
        1312 => "当前会话不支持凭据管理（可能处于服务或无交互会话中）。",
        _ => $"写入 Windows 凭据失败，Win32 错误码 {code}。"
    };
}
