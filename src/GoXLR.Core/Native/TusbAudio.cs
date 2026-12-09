using System.Runtime.InteropServices;

namespace GoXLR.Core.Native;

/// <summary>
/// P/Invoke surface of TC-Helicon's driver API (goxlr_audioapi_x64.dll, Thesycon TUSBAUDIO).
/// Only the calls the official app uses for device control are declared here.
/// Argument order for the vendor requests matches the official app's call sites
/// (FUN_00621560 / FUN_00621660 in GoXLR App 1.6.4): handle, recipient=1, type=0,
/// bRequest, wValue = audio control interface number, wIndex=0, length, buffer
/// bytesTransferred, timeout.
/// </summary>
internal static partial class TusbAudio
{
    public const string DllName = "goxlr_audioapi_x64.dll";
    public const string DriverDir = @"C:\Program Files\TC-Helicon\GoXLR_Audio_Driver\x64";

    public const int StatusSuccess = 0;

    static TusbAudio()
    {
        // The DLL lives in the driver folder, not on PATH.
        NativeLibrary.SetDllImportResolver(typeof(TusbAudio).Assembly, (name, asm, path) =>
        {
            if (name != DllName) return IntPtr.Zero;
            var full = Path.Combine(DriverDir, DllName);
            return File.Exists(full) && NativeLibrary.TryLoad(full, out var h) ? h : IntPtr.Zero;
        });
    }

    public static bool IsInstalled => File.Exists(Path.Combine(DriverDir, DllName));

    [LibraryImport(DllName)] public static partial uint TUSBAUDIO_GetApiVersion();
    [LibraryImport(DllName)] public static partial int TUSBAUDIO_CheckApiVersion(uint major, uint minor);
    [LibraryImport(DllName)] public static partial int TUSBAUDIO_EnumerateDevices();
    [LibraryImport(DllName)] public static partial uint TUSBAUDIO_GetDeviceCount();
    [LibraryImport(DllName)] public static partial int TUSBAUDIO_OpenDeviceByIndex(uint index, out IntPtr handle);
    [LibraryImport(DllName)] public static partial int TUSBAUDIO_CloseDevice(IntPtr handle);

    /// <summary>Fills TUsbAudioDeviceProperties. Layout observed in FUN_00620620:
    /// u32 vid, u32 pid, u32 rev, wchar serial[128], wchar manufacturer[128], wchar product[128],
    /// u32 flags, u32 audioControlInterface (offset 784, copied to bus entry +0x6c).</summary>
    [LibraryImport(DllName)] public static partial int TUSBAUDIO_GetDeviceProperties(IntPtr handle, byte[] props);

    [LibraryImport(DllName)]
    public static partial int TUSBAUDIO_ClassVendorRequestOut(IntPtr handle, int recipient, int requestType,
        byte request, ushort value, ushort index, uint length, byte[]? buffer, out uint transferred, uint timeoutMs);

    [LibraryImport(DllName)]
    public static partial int TUSBAUDIO_ClassVendorRequestIn(IntPtr handle, int recipient, int requestType,
        byte request, ushort value, ushort index, uint length, byte[] buffer, out uint transferred, uint timeoutMs);

    /// <summary>Observed call: (handle, 0xFFFFFFFF, eventHandle, 0) in FUN_006217d0.</summary>
    [LibraryImport(DllName)]
    public static partial int TUSBAUDIO_RegisterDeviceNotification(IntPtr handle, uint categoryFilter, IntPtr sleepEvent, uint flags);

    [LibraryImport(DllName)]
    public static partial int TUSBAUDIO_ReadDeviceNotification(IntPtr handle, byte[] eventStruct, byte[] data, uint dataSize, out uint returned);

    [LibraryImport(DllName)] public static partial IntPtr TUSBAUDIO_StatusCodeStringA(int status);

    /// <summary>Observed call: (handle, wcharBuffer, bufferChars) in FUN_006217d0, used to build the device mutex name.</summary>
    [LibraryImport(DllName)]
    public static partial int TUSBAUDIO_GetDeviceInstanceIdString(IntPtr handle, byte[] buffer, uint bufferChars);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateMutexW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial IntPtr CreateMutex(IntPtr attributes, [MarshalAs(UnmanagedType.Bool)] bool initialOwner, string name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseHandle(IntPtr handle);

    public const int ErrorAlreadyExists = 183;

    public static string StatusText(int status)
    {
        try { return $"{Marshal.PtrToStringAnsi(TUSBAUDIO_StatusCodeStringA(status))} (0x{status:X8})"; }
        catch { return $"0x{status:X8}"; }
    }
}
