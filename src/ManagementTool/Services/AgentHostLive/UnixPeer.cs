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

    /// <summary>The real user id of this process (getuid), whatever peer check a caller injects.</summary>
    public static uint RealUid() => GetUid();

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

/// <summary>
///     What lstat says about a path without following a link: the type and permission bits of <c>st_mode</c>, the
///     owner's user id, and the device and inode that identify the file itself. Read through the runtime's own
///     System.Native shim, whose <c>FileStatus</c> has the same layout on macOS and Linux (Flags, Mode, Uid, Gid, Size,
///     six time fields, BirthTime and its nanoseconds, Dev, RDev, Ino, UserFlags: the fields .NET's own file APIs read),
///     so no per-platform layout of libc's <c>struct stat</c> is needed. The offsets are pinned by a test against
///     <c>/usr/bin/stat</c>.
/// </summary>
public readonly record struct UnixFileStatus(int Mode, uint Uid, long Device = 0, long Inode = 0)
{
    private const int TypeMask = 0xF000; // S_IFMT
    private const int DirectoryType = 0x4000; // S_IFDIR
    private const int LinkType = 0xA000; // S_IFLNK
    private const int RegularType = 0x8000; // S_IFREG
    private const int SocketType = 0xC000; // S_IFSOCK

    private const int ModeOffset = 4;
    private const int UidOffset = 8;
    private const int DeviceOffset = 88;
    private const int InodeOffset = 104;

    /// <summary>Whether the path itself is a directory (a link to one is not).</summary>
    public bool IsDirectory => (Mode & TypeMask) == DirectoryType;

    /// <summary>Whether the path itself is a symbolic link.</summary>
    public bool IsLink => (Mode & TypeMask) == LinkType;

    /// <summary>Whether the path itself is a regular file.</summary>
    public bool IsRegularFile => (Mode & TypeMask) == RegularType;

    /// <summary>Whether the path itself is a Unix domain socket.</summary>
    public bool IsSocket => (Mode & TypeMask) == SocketType;

    /// <summary>The permission bits (rwx for user, group and other).</summary>
    public UnixFileMode Permissions => (UnixFileMode)(Mode & 0x1FF);

    /// <summary>True when <paramref name="other" /> is the same file: same device and inode.</summary>
    public bool IsSameFile(UnixFileStatus other) => Device == other.Device && Inode == other.Inode;

    /// <summary>lstat of <paramref name="path" />; <c>null</c> when nothing is there or it cannot be read.</summary>
    public static UnixFileStatus? LStat(string path)
    {
        // FileStatus is 120 bytes in .NET 10; the buffer leaves room for fields a later runtime appends
        var buffer = new byte[512];
        if (SystemNativeLStat(path, buffer) != 0) return null;
        return new UnixFileStatus(BitConverter.ToInt32(buffer, ModeOffset), BitConverter.ToUInt32(buffer, UidOffset),
            BitConverter.ToInt64(buffer, DeviceOffset), BitConverter.ToInt64(buffer, InodeOffset));
    }

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_LStat", SetLastError = true)]
    private static extern int SystemNativeLStat([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [Out] byte[] output);
}
