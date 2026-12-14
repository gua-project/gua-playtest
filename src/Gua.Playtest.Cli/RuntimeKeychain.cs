using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Gua.Execution;
using Gua.Playtest.GuaIntegration;

namespace Gua.Playtest.Cli;

internal static class RuntimeKeychain
{
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const string Service = "Gua.Playtest.RuntimeNetwork";
    private const int DuplicateItem = -25299;

    // Both service and derived account contain ASCII only.
    internal static async Task<byte[]> ReadAsync(string account, CancellationToken token)
    {
        byte[] key;
        try { key = await new MacRuntimeKeyStore().ReadAsync(account, token); }
        catch (InvalidDataException error) { throw new InvalidDataException("InvalidRuntimeKey", error); }
        if (RuntimeNetworkObservation.ValidKey(key)) return key;
        CryptographicOperations.ZeroMemory(key);
        throw new InvalidDataException("InvalidRuntimeKey");
    }

    internal static bool Store(string account, byte[] key, int size)
    {
        int result = SecKeychainAddGenericPassword(IntPtr.Zero, Service.Length, Service, account.Length, account,
            size, key, IntPtr.Zero);
        if (result != DuplicateItem) return result == 0;
        result = FindItem(IntPtr.Zero, Service.Length, Service, account.Length, account, IntPtr.Zero, IntPtr.Zero, out var item);
        if (result != 0) return false;
        try { return SecKeychainItemModifyAttributesAndData(item, IntPtr.Zero, size, key) == 0; }
        finally { CFRelease(item); }
    }

    internal static void Forget(string account)
    {
        if (FindItem(IntPtr.Zero, Service.Length, Service, account.Length, account, IntPtr.Zero, IntPtr.Zero, out var item) != 0) return;
        try { SecKeychainItemDelete(item); }
        finally { CFRelease(item); }
    }

    [DllImport(Security)]
    private static extern int SecKeychainItemDelete(IntPtr item);

    internal static async Task<int> ReadInputAsync(byte[] target, CancellationToken ct)
    {
        if (!Console.IsInputRedirected) return -1;
        using var input = Console.OpenStandardInput();
        int total = 0;
        while (total < target.Length)
        {
            int count = await input.ReadAsync(target.AsMemory(total), ct);
            if (count == 0) break;
            total += count;
        }
        return total;
    }

    [DllImport(Security, EntryPoint = "SecKeychainFindGenericPassword")]
    private static extern int FindItem(IntPtr keychain, int serviceLength, string service,
        int accountLength, string account, IntPtr size, IntPtr data, out IntPtr item);
    [DllImport(Security)]
    private static extern int SecKeychainAddGenericPassword(IntPtr keychain, int serviceLength, string service,
        int accountLength, string account, int size, byte[] key, IntPtr item);
    [DllImport(Security)]
    private static extern int SecKeychainItemModifyAttributesAndData(IntPtr item, IntPtr attributes, int size, byte[] key);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern void CFRelease(IntPtr item);
}
