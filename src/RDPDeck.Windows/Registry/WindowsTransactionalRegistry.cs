using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace RDPDeck.Windows.Registry;

public sealed class SafeTransactionHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public SafeTransactionHandle()
        : base(ownsHandle: true)
    {
    }

    protected override bool ReleaseHandle() => CloseHandle(handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}

/// <summary>
/// Thin native Win32 wrapper for Microsoft's Kernel Transaction Manager (ktmw32.dll)
/// and Transactional Registry (advapi32.dll: RegOpenKeyTransactedW / RegCreateKeyTransactedW).
/// Used to empirically validate TxR semantics under HKCU on Windows 11 x64 and ARM64 without
/// administrator privileges (RDP-003).
/// </summary>
public static class WindowsTransactionalRegistry
{
    public const uint KeyQueryValue = 0x0001;
    public const uint KeySetValue = 0x0002;
    public const uint KeyRead = 0x20019;
    public const uint KeyWrite = 0x20006;
    public const uint KeyReadWrite = KeyRead | KeySetValue;

    public const int ErrorSuccess = 0;
    public const int ErrorFileNotFound = 2;
    public const int ErrorProcNotFound = 127;
    public const int ErrorTransactionAborted = 6700;
    public const int ErrorTransactionNotActive = 6701;
    public const int ErrorRmNotActive = 6801;

    public static bool TryBeginTransaction(
        string? description,
        [NotNullWhen(true)] out SafeTransactionHandle? transaction,
        out int win32Error,
        uint timeoutMs = 10_000)
    {
        SafeTransactionHandle handle;
        try
        {
            handle = CreateTransaction(
                lpTransactionAttributes: IntPtr.Zero,
                uow: IntPtr.Zero,
                createOptions: 0,
                isolationLevel: 0,
                isolationFlags: 0,
                timeout: timeoutMs,
                description: description);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException)
        {
            transaction = null;
            win32Error = ErrorProcNotFound;
            return false;
        }

        if (handle.IsInvalid)
        {
            win32Error = Marshal.GetLastWin32Error();
            handle.Dispose();
            transaction = null;
            return false;
        }

        transaction = handle;
        win32Error = ErrorSuccess;
        return true;
    }

    public static bool TryOpenCurrentUserSubKeyTransacted(
        SafeTransactionHandle transaction,
        string subKeyPath,
        uint samDesired,
        [NotNullWhen(true)] out RegistryKey? key,
        out int win32Error)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentException.ThrowIfNullOrWhiteSpace(subKeyPath);

        SafeRegistryHandle safeKeyHandle;
        try
        {
            win32Error = RegOpenKeyTransactedW(
                Microsoft.Win32.Registry.CurrentUser.Handle,
                subKeyPath,
                ulOptions: 0,
                samDesired: samDesired,
                out safeKeyHandle,
                transaction,
                IntPtr.Zero);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException)
        {
            key = null;
            win32Error = ErrorProcNotFound;
            return false;
        }

        if (win32Error != ErrorSuccess || safeKeyHandle.IsInvalid)
        {
            safeKeyHandle.Dispose();
            key = null;
            return false;
        }

        key = RegistryKey.FromHandle(safeKeyHandle);
        return true;
    }

    public static bool TryCreateCurrentUserSubKeyTransacted(
        SafeTransactionHandle transaction,
        string subKeyPath,
        uint samDesired,
        [NotNullWhen(true)] out RegistryKey? key,
        out int win32Error)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentException.ThrowIfNullOrWhiteSpace(subKeyPath);

        SafeRegistryHandle safeKeyHandle;
        try
        {
            win32Error = RegCreateKeyTransactedW(
                Microsoft.Win32.Registry.CurrentUser.Handle,
                subKeyPath,
                reserved: 0,
                lpClass: null,
                dwOptions: 0,
                samDesired: samDesired,
                lpSecurityAttributes: IntPtr.Zero,
                out safeKeyHandle,
                out _,
                transaction,
                IntPtr.Zero);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException)
        {
            key = null;
            win32Error = ErrorProcNotFound;
            return false;
        }

        if (win32Error != ErrorSuccess || safeKeyHandle.IsInvalid)
        {
            safeKeyHandle.Dispose();
            key = null;
            return false;
        }

        key = RegistryKey.FromHandle(safeKeyHandle);
        return true;
    }

    public static bool TryCommitTransaction(SafeTransactionHandle transaction, out int win32Error)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        try
        {
            if (CommitTransaction(transaction))
            {
                win32Error = ErrorSuccess;
                return true;
            }

            win32Error = Marshal.GetLastWin32Error();
            return false;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException)
        {
            win32Error = ErrorProcNotFound;
            return false;
        }
    }

    public static bool TryRollbackTransaction(SafeTransactionHandle transaction, out int win32Error)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        try
        {
            if (RollbackTransaction(transaction))
            {
                win32Error = ErrorSuccess;
                return true;
            }

            win32Error = Marshal.GetLastWin32Error();
            return false;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException)
        {
            win32Error = ErrorProcNotFound;
            return false;
        }
    }

    [DllImport("ktmw32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeTransactionHandle CreateTransaction(
        IntPtr lpTransactionAttributes,
        IntPtr uow,
        uint createOptions,
        uint isolationLevel,
        uint isolationFlags,
        uint timeout,
        string? description);

    [DllImport("ktmw32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CommitTransaction(SafeTransactionHandle transactionHandle);

    [DllImport("ktmw32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RollbackTransaction(SafeTransactionHandle transactionHandle);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyTransactedW(
        SafeRegistryHandle hKey,
        string lpSubKey,
        uint ulOptions,
        uint samDesired,
        out SafeRegistryHandle phkResult,
        SafeTransactionHandle hTransaction,
        IntPtr pExtendedParameter);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegCreateKeyTransactedW(
        SafeRegistryHandle hKey,
        string lpSubKey,
        uint reserved,
        string? lpClass,
        uint dwOptions,
        uint samDesired,
        IntPtr lpSecurityAttributes,
        out SafeRegistryHandle phkResult,
        out uint lpdwDisposition,
        SafeTransactionHandle hTransaction,
        IntPtr pExtendedParameter);
}
