using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHostLive;

/// <summary>
///     The user ids the local socket of the live host agent is checked against: this process's own user and the user of
///     the process on the other end of an accepted connection (getpeereid on macOS, SO_PEERCRED on Linux).
/// </summary>
public interface IUnixPeer
{
    /// <summary>The real user id of this process.</summary>
    uint OwnUid();

    /// <summary>The effective user id of the peer of a connected Unix socket, or <c>null</c> when it cannot be read.</summary>
    uint? PeerUid(Socket socket);
}

/// <summary>The operating system's answer (macOS and Linux only).</summary>
public sealed class UnixPeer : IUnixPeer
{
    private const int SolSocket = 1;
    private const int SoPeerCred = 17;

    /// <inheritdoc />
    public uint OwnUid() => GetUid();

    /// <inheritdoc />
    public uint? PeerUid(Socket socket)
    {
        var fd = (int)socket.SafeHandle.DangerousGetHandle();
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD())
        {
            return GetPeerEid(fd, out var euid, out _) == 0 ? euid : null;
        }

        if (OperatingSystem.IsLinux())
        {
            var cred = new UCred();
            var length = Marshal.SizeOf<UCred>();
            return GetSockOpt(fd, SolSocket, SoPeerCred, ref cred, ref length) == 0 ? cred.Uid : null;
        }

        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UCred
    {
        public int Pid;
        public uint Uid;
        public uint Gid;
    }

    [DllImport("libc", EntryPoint = "getuid")]
    private static extern uint GetUid();

    [DllImport("libc", EntryPoint = "getpeereid", SetLastError = true)]
    private static extern int GetPeerEid(int socket, out uint euid, out uint egid);

    [DllImport("libc", EntryPoint = "getsockopt", SetLastError = true)]
    private static extern int GetSockOpt(int socket, int level, int name, ref UCred value, ref int length);
}
