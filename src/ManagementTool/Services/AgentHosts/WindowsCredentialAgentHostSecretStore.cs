using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;

namespace Meshmakers.Octo.Frontend.ManagementTool.Services.AgentHosts;

/// <summary>A generic credential of the current Windows user: its comment (the owner mark) and its secret.</summary>
public sealed record WindowsCredential(string Comment, string Secret);

/// <summary>
///     The Windows Credential Manager calls the store needs (<c>CredWriteW</c>, <c>CredReadW</c>, <c>CredDeleteW</c>).
///     Injected so tests run on every platform without a real credential store.
/// </summary>
public interface IWindowsCredentialApi
{
    /// <summary>True when the Credential Manager is available on this machine.</summary>
    bool IsAvailable { get; }

    /// <summary>Writes (or replaces) the generic credential <paramref name="target" /> of the current user.</summary>
    void Write(string target, string userName, string comment, string secret);

    /// <summary>The comment of the credential without its secret, or null when there is none.</summary>
    string? ReadComment(string target);

    /// <summary>The credential, or null when there is none.</summary>
    WindowsCredential? Read(string target);

    /// <summary>True: deleted; false: there was none.</summary>
    bool Delete(string target);
}

/// <summary>
///     The Windows Credential Manager of the current user (AB#11178): the host secret is a generic credential with the
///     target <c>octo-cli.agent-host/&lt;account&gt;</c>, persisted for this user on this machine, the owner mark (the
///     context it belongs to) in its comment. The secret goes to and from the store only through the Win32 API in this
///     process, never as a process argument or in an environment, and is read only when a token is requested. As with
///     the macOS Keychain, a process running as the same user can read it (residual risk named in the PR).
/// </summary>
public sealed partial class WindowsCredentialAgentHostSecretStore(IWindowsCredentialApi api) : IAgentHostSecretStore
{
    /// <summary>The target prefix; the same service name as the macOS Keychain item.</summary>
    public const string TargetPrefix = MacKeychainAgentHostSecretStore.ServiceName + "/";

    /// <inheritdoc />
    public string Name => "the Windows Credential Manager";

    /// <summary>The credential target of an account.</summary>
    public static string Target(string account)
    {
        if (!AccountPattern().IsMatch(account))
        {
            throw new ToolException("Invalid credential account.");
        }

        return TargetPrefix + account;
    }

    /// <inheritdoc />
    public Task EnsureWritableAsync(string? keychain, CancellationToken cancellationToken = default)
    {
        RefuseKeychain(keychain);
        if (!api.IsAvailable)
        {
            throw new ToolException("The Windows Credential Manager is not available on this machine.");
        }

        const string probe = TargetPrefix + "probe";
        try
        {
            api.Write(probe, "probe", "octo-cli probe", "probe-not-a-secret");
            api.Delete(probe);
        }
        catch (Exception e) when (e is Win32Exception or ExternalException)
        {
            throw new ToolException(
                $"The Windows Credential Manager cannot be written ({e.GetType().Name}); nothing was enrolled.");
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StoreAsync(string account, string secret, string owner, string? keychain,
        CancellationToken cancellationToken = default)
    {
        RefuseKeychain(keychain);
        if (!AgentHostValues.MachineSecret().IsMatch(secret))
        {
            throw new ToolException("The AI service returned no valid client secret.");
        }

        if (!OwnerPattern().IsMatch(owner))
        {
            throw new ToolException("Invalid credential owner.");
        }

        var target = Target(account);
        try
        {
            api.Delete(target); // never keep an item another process of this user planted
            api.Write(target, account, owner, secret);
        }
        catch (Exception e) when (e is Win32Exception or ExternalException)
        {
            throw new ToolException($"Storing the secret in the Windows Credential Manager failed ({e.GetType().Name}).");
        }

        if (api.ReadComment(target) != owner)
        {
            throw new ToolException("Storing the secret in the Windows Credential Manager failed (not found after writing).");
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<string?> OwnerAsync(string account, string? keychain, CancellationToken cancellationToken = default)
    {
        RefuseKeychain(keychain);
        return Task.FromResult(Guard(() => api.ReadComment(Target(account)), "Reading the credential"));
    }

    /// <inheritdoc />
    public Task<string?> ReadAsync(string account, string? keychain, CancellationToken cancellationToken = default)
    {
        RefuseKeychain(keychain);
        var credential = Guard(() => api.Read(Target(account)), "Reading the secret from the Windows Credential Manager");
        if (credential == null)
        {
            return Task.FromResult<string?>(null);
        }

        if (credential.Secret.Length == 0 || credential.Secret.Contains('\n'))
        {
            throw new ToolException("Reading the secret from the Windows Credential Manager failed (invalid item).");
        }

        return Task.FromResult<string?>(credential.Secret);
    }

    /// <inheritdoc />
    public Task<bool> DeleteAsync(string account, string? keychain, CancellationToken cancellationToken = default)
    {
        RefuseKeychain(keychain);
        return Task.FromResult(Guard(() => api.Delete(Target(account)),
            "Removing the credential from the Windows Credential Manager"));
    }

    private static T Guard<T>(Func<T> call, string what)
    {
        try
        {
            return call();
        }
        catch (Exception e) when (e is Win32Exception or ExternalException)
        {
            throw new ToolException($"{what} failed ({e.GetType().Name}).");
        }
    }

    private static void RefuseKeychain(string? keychain)
    {
        if (keychain != null)
        {
            throw new ToolException("--keychain is for the macOS Keychain only.");
        }
    }

    [GeneratedRegex("^[a-z0-9_/-]{3,140}$")]
    private static partial Regex AccountPattern();

    [GeneratedRegex("^octo-cli context [a-z0-9][a-z0-9._-]{0,63}$")]
    private static partial Regex OwnerPattern();
}

/// <summary>The Win32 Credential Manager API (advapi32) for generic credentials of the current user.</summary>
[SupportedOSPlatform("windows")]
public sealed class NativeWindowsCredentialApi : IWindowsCredentialApi
{
    private const int CredTypeGeneric = 1;
    private const int CredPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;

    /// <inheritdoc />
    public bool IsAvailable => OperatingSystem.IsWindows();

    /// <inheritdoc />
    public void Write(string target, string userName, string comment, string secret)
    {
        var bytes = Encoding.UTF8.GetBytes(secret);
        var blob = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var credential = new NativeCredential
            {
                Type = CredTypeGeneric, TargetName = target, Comment = comment, CredentialBlobSize = bytes.Length,
                CredentialBlob = blob, Persist = CredPersistLocalMachine, UserName = userName
            };
            if (!CredWrite(ref credential, 0))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }
        finally
        {
            Array.Clear(bytes);
            Marshal.Copy(new byte[bytes.Length], 0, blob, bytes.Length);
            Marshal.FreeHGlobal(blob);
        }
    }

    /// <inheritdoc />
    public string? ReadComment(string target) => ReadCore(target, withSecret: false)?.Comment;

    /// <inheritdoc />
    public WindowsCredential? Read(string target) => ReadCore(target, withSecret: true);

    /// <inheritdoc />
    public bool Delete(string target)
    {
        if (CredDelete(target, CredTypeGeneric, 0))
        {
            return true;
        }

        var error = Marshal.GetLastWin32Error();
        return error == ErrorNotFound ? false : throw new Win32Exception(error);
    }

    private static WindowsCredential? ReadCore(string target, bool withSecret)
    {
        if (!CredRead(target, CredTypeGeneric, 0, out var pointer))
        {
            var error = Marshal.GetLastWin32Error();
            return error == ErrorNotFound ? null : throw new Win32Exception(error);
        }

        try
        {
            var credential = Marshal.PtrToStructure<NativeCredential>(pointer);
            var secret = string.Empty;
            if (withSecret && credential.CredentialBlobSize > 0)
            {
                var bytes = new byte[credential.CredentialBlobSize];
                Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
                secret = Encoding.UTF8.GetString(bytes);
                Array.Clear(bytes);
            }

            return new WindowsCredential(credential.Comment ?? string.Empty, secret);
        }
        finally
        {
            CredFree(pointer);
        }
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref NativeCredential credential, int flags);

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, int type, int flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, int type, int flags);

    [DllImport("advapi32.dll", EntryPoint = "CredFree")]
    private static extern void CredFree(IntPtr buffer);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public int Flags;
        public int Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist;
        public int AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }
}
