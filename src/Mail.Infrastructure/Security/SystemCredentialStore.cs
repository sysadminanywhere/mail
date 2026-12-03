using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Mail.Core.Abstractions;

namespace Mail.Infrastructure.Security;

public sealed class SystemCredentialStore : ICredentialStore
{
    private const string Service = "MailApp";
    private const int ItemNotFound = -25300;

    public Task<string?> GetPasswordAsync(Guid accountId, CancellationToken cancellationToken = default) =>
        OperatingSystem.IsMacOS()
            ? Task.Run(() => ReadMac(accountId), cancellationToken)
            : RunSecretToolAsync("lookup", accountId, null, cancellationToken);

    public Task SetPasswordAsync(Guid accountId, string password, CancellationToken cancellationToken = default) =>
        OperatingSystem.IsMacOS()
            ? Task.Run(() => WriteMac(accountId, password), cancellationToken)
            : RunSecretToolAsync("store", accountId, password, cancellationToken);

    public Task DeletePasswordAsync(Guid accountId, CancellationToken cancellationToken = default) =>
        OperatingSystem.IsMacOS()
            ? Task.Run(() => DeleteMac(accountId), cancellationToken)
            : RunSecretToolAsync("clear", accountId, null, cancellationToken);

    private static async Task<string?> RunSecretToolAsync(
        string command, Guid id, string? password, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var startInfo = new ProcessStartInfo("secret-tool")
        {
            RedirectStandardInput = password is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add(command);
        if (password is not null)
            startInfo.ArgumentList.Add("--label=Mail account");
        foreach (var argument in new[] { "application", Service, "account", id.ToString("D") })
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start the Linux Secret Service client.");
        using var cancellation = cancellationToken.Register(() =>
        {
            try { process.Kill(); }
            catch (InvalidOperationException) { }
        });
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        if (password is not null)
        {
            await process.StandardInput.WriteAsync(password.AsMemory(), cancellationToken);
            process.StandardInput.Close();
        }

        await process.WaitForExitAsync(cancellationToken);
        var message = await error;
        if (process.ExitCode == 0)
            return (await output).TrimEnd('\n');
        if (process.ExitCode == 1 && password is null && string.IsNullOrWhiteSpace(message))
            return null;
        throw new InvalidOperationException($"Linux Secret Service returned an error: {message.Trim()}");
    }

    private static string? ReadMac(Guid id)
    {
        var account = id.ToString("D");
        var result = Find(IntPtr.Zero, Service.Length, Service, account.Length, account,
            out var length, out var data, out var item);
        try
        {
            if (result == ItemNotFound) return null;
            Check(result);
            return Marshal.PtrToStringUTF8(data, length);
        }
        finally
        {
            if (data != IntPtr.Zero) FreeContent(IntPtr.Zero, data);
            if (item != IntPtr.Zero) Release(item);
        }
    }

    private static void WriteMac(Guid id, string password)
    {
        var account = id.ToString("D");
        var bytes = Encoding.UTF8.GetBytes(password);
        try
        {
            var result = Find(IntPtr.Zero, Service.Length, Service, account.Length, account,
                out _, out var data, out var item);
            try
            {
                if (result == ItemNotFound)
                {
                    Check(Add(IntPtr.Zero, Service.Length, Service, account.Length, account,
                        bytes.Length, bytes, IntPtr.Zero));
                    return;
                }
                Check(result);
                Check(Update(item, IntPtr.Zero, bytes.Length, bytes));
            }
            finally
            {
                if (data != IntPtr.Zero) FreeContent(IntPtr.Zero, data);
                if (item != IntPtr.Zero) Release(item);
            }
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static void DeleteMac(Guid id)
    {
        var account = id.ToString("D");
        var result = Find(IntPtr.Zero, Service.Length, Service, account.Length, account,
            out _, out var data, out var item);
        try
        {
            if (result == ItemNotFound) return;
            Check(result);
            Check(Delete(item));
        }
        finally
        {
            if (data != IntPtr.Zero) FreeContent(IntPtr.Zero, data);
            if (item != IntPtr.Zero) Release(item);
        }
    }

    private static void Check(int result)
    {
        if (result != 0)
            throw new InvalidOperationException($"macOS Keychain returned OSStatus {result}.");
    }

    private const string Security = "/System/Library/Frameworks/Security.framework/Security";

    [DllImport(Security, EntryPoint = "SecKeychainFindGenericPassword")]
    private static extern int Find(IntPtr keychain, int serviceLength, string service, int accountLength,
        string account, out int passwordLength, out IntPtr password, out IntPtr item);

    [DllImport(Security, EntryPoint = "SecKeychainAddGenericPassword")]
    private static extern int Add(IntPtr keychain, int serviceLength, string service, int accountLength,
        string account, int passwordLength, byte[] password, IntPtr item);

    [DllImport(Security, EntryPoint = "SecKeychainItemModifyAttributesAndData")]
    private static extern int Update(IntPtr item, IntPtr attributes, int passwordLength, byte[] password);

    [DllImport(Security, EntryPoint = "SecKeychainItemDelete")]
    private static extern int Delete(IntPtr item);

    [DllImport(Security, EntryPoint = "SecKeychainItemFreeContent")]
    private static extern int FreeContent(IntPtr attributes, IntPtr data);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFRelease")]
    private static extern void Release(IntPtr item);
}
