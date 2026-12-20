using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;

/// <summary>
///     The Windows file system rights the binary rule looks at, with the bit values of <see cref="FileSystemRights" />
///     (whose members the analyzer marks Windows-only), so the rule runs and is tested on every platform.
/// </summary>
[Flags]
public enum AgentHostFileRights
{
    /// <summary>No right.</summary>
    None = 0,

    /// <summary>WriteData on a file, CreateFiles on a folder.</summary>
    WriteData = 0x2,

    /// <summary>AppendData on a file, CreateDirectories on a folder.</summary>
    AppendData = 0x4,

    /// <summary>Delete children of a folder.</summary>
    DeleteSubdirectoriesAndFiles = 0x40,

    /// <summary>Delete the object.</summary>
    Delete = 0x10000,

    /// <summary>Change its access control list.</summary>
    ChangePermissions = 0x40000,

    /// <summary>Take ownership.</summary>
    TakeOwnership = 0x80000,

    /// <summary>GENERIC_ALL: every right.</summary>
    GenericAll = 0x10000000,

    /// <summary>GENERIC_WRITE: every write right.</summary>
    GenericWrite = 0x40000000
}

/// <summary>One access control entry of a file or folder (Windows).</summary>
/// <param name="Sid">The SID the entry is for.</param>
/// <param name="Rights">The rights it grants or denies.</param>
/// <param name="Allow">True for an Allow entry, false for a Deny entry.</param>
/// <param name="InheritOnly">True when the entry only passes to children and does not apply to the object itself.</param>
public sealed record AgentHostAce(string Sid, AgentHostFileRights Rights, bool Allow, bool InheritOnly);

/// <summary>Owner and access control entries of a file or folder (Windows).</summary>
/// <param name="OwnerSid">The SID of the owner.</param>
/// <param name="Aces">The entries of its access control list, inherited ones included.</param>
public sealed record AgentHostPathSecurity(string OwnerSid, IReadOnlyList<AgentHostAce> Aces);

/// <summary>
///     Reads owner and access control list of a path (Windows). Injected so the rule
///     <see cref="AgentHostWindowsBinaryRule" /> is tested without a Windows machine.
/// </summary>
public interface IAgentHostFileSecurity
{
    /// <summary>Owner and entries of the file or folder; throws when they cannot be read.</summary>
    AgentHostPathSecurity Read(string path, bool isDirectory);
}

/// <summary>The Windows implementation over <see cref="FileSystemAclExtensions" />.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsAgentHostFileSecurity : IAgentHostFileSecurity
{
    /// <inheritdoc />
    public AgentHostPathSecurity Read(string path, bool isDirectory)
    {
        FileSystemSecurity security = isDirectory
            ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access)
            : new FileInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        var owner = security.GetOwner(typeof(SecurityIdentifier))?.Value
                    ?? throw new InvalidOperationException("no owner");
        var aces = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Select(rule => new AgentHostAce(rule.IdentityReference.Value, (AgentHostFileRights)(int)rule.FileSystemRights,
                rule.AccessControlType == AccessControlType.Allow,
                (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0))
            .ToList();
        return new AgentHostPathSecurity(owner, aces);
    }
}

/// <summary>Stands in on macOS and Linux, where no Windows access control list exists.</summary>
public sealed class UnsupportedAgentHostFileSecurity : IAgentHostFileSecurity
{
    /// <inheritdoc />
    public AgentHostPathSecurity Read(string path, bool isDirectory) =>
        throw new PlatformNotSupportedException("Windows access control lists exist on Windows only.");
}

/// <summary>
///     The Windows rule for the octo-cli binary the background job runs (AB#11178): from the binary up to and including
///     the first folder owned by Administrators, SYSTEM or TrustedInstaller, every path belongs to the installing user or
///     one of those three, and no Allow entry that applies to the path itself gives Users, Everyone or Authenticated
///     Users a right to change it. The binary: write or append data, delete, change permissions, take ownership. Its
///     folder: those and delete children (create files and folders are the write and append data bits). Higher folders:
///     delete children, delete, change permissions, take ownership (a rename of the folder swaps the binary). Deny
///     entries are ignored (they only narrow access); generic write and generic all count as every right.
/// </summary>
public static class AgentHostWindowsBinaryRule
{
    /// <summary>The SIDs whose ownership ends the walk upwards: Administrators, SYSTEM, TrustedInstaller.</summary>
    public static readonly IReadOnlyDictionary<string, string> TrustedOwners = new Dictionary<string, string>
    {
        ["S-1-5-32-544"] = "Administrators",
        ["S-1-5-18"] = "SYSTEM",
        ["S-1-5-80-956008885-3425870976-2919713306-2463063180-2008891898"] = "TrustedInstaller"
    };

    /// <summary>The SIDs every user of the machine holds: Everyone, Authenticated Users, Users.</summary>
    public static readonly IReadOnlyDictionary<string, string> BroadPrincipals = new Dictionary<string, string>
    {
        ["S-1-1-0"] = "Everyone",
        ["S-1-5-11"] = "Authenticated Users",
        ["S-1-5-32-545"] = "Users"
    };

    /// <summary>Rights on the binary that let another user change what runs.</summary>
    public const AgentHostFileRights BinaryRights = AgentHostFileRights.WriteData | AgentHostFileRights.AppendData |
                                                   AgentHostFileRights.Delete | AgentHostFileRights.ChangePermissions |
                                                   AgentHostFileRights.TakeOwnership;

    /// <summary>Rights on the binary's folder that let another user change what runs.</summary>
    public const AgentHostFileRights BinaryFolderRights =
        BinaryRights | AgentHostFileRights.DeleteSubdirectoriesAndFiles; // CreateFiles/CreateDirectories = WriteData/AppendData

    /// <summary>Rights on a higher folder that let another user change what runs.</summary>
    public const AgentHostFileRights HigherFolderRights = AgentHostFileRights.DeleteSubdirectoriesAndFiles |
                                                         AgentHostFileRights.Delete | AgentHostFileRights.ChangePermissions |
                                                         AgentHostFileRights.TakeOwnership;

    /// <summary>Refuses with exit -2 when the binary or a folder of its walk breaks the rule; the message names path and fix.</summary>
    public static void Check(string cli, string userSid, IAgentHostFileSecurity fileSecurity)
    {
        var index = 0;
        for (var path = cli; !string.IsNullOrEmpty(path); path = Path.GetDirectoryName(path), index++)
        {
            AgentHostPathSecurity security;
            try
            {
                security = fileSecurity.Read(path, isDirectory: index > 0);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException
                                          or PlatformNotSupportedException or IdentityNotMappedException
                                          or ArgumentException)
            {
                throw new CommandExitException(-2,
                    $"Refused: the owner and permissions of {path} could not be read; the background job would run a file nobody checked. "
                    + "Install octo-cli in a folder you can read the permissions of.");
            }

            var trustedOwner = TrustedOwners.ContainsKey(security.OwnerSid);
            if (!trustedOwner && !string.Equals(security.OwnerSid, userSid, StringComparison.OrdinalIgnoreCase))
            {
                throw new CommandExitException(-2,
                    $"Refused: {path} belongs to another user ({security.OwnerSid}); the background job would run a file someone else can change. "
                    + "Install octo-cli in a folder of your own (e.g. below %LOCALAPPDATA%) or one administrators own (Program Files).");
            }

            var dangerous = index == 0 ? BinaryRights : index == 1 ? BinaryFolderRights : HigherFolderRights;
            foreach (var ace in security.Aces)
            {
                if (!ace.Allow || ace.InheritOnly || !BroadPrincipals.TryGetValue(ace.Sid, out var principal))
                {
                    continue;
                }

                var granted = (ace.Rights & (AgentHostFileRights.GenericAll | AgentHostFileRights.GenericWrite)) != 0 ? dangerous : ace.Rights & dangerous;
                if (granted != 0)
                {
                    throw new CommandExitException(-2,
                        $"Refused: {principal} may change {path} ({granted}); the background job would run a file someone else can change. "
                        + $"Remove that permission of {principal} on {path} or install octo-cli in a folder only you and administrators can change "
                        + "(e.g. below %LOCALAPPDATA% or Program Files).");
                }
            }

            if (index > 0 && trustedOwner)
            {
                return; // a folder administrators own: no ordinary user can swap what lies below it without its rights
            }
        }
    }
}
