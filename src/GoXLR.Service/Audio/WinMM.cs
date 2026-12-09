using System.Runtime.InteropServices;

namespace GoXLR.Service.Audio;

/// <summary>Windows multimedia (waveIn/waveOut) interop. These run on top of the Windows audio engine,
/// so they reach the GoXLR "Sample" endpoints like any other app.</summary>
internal static class WinMM
{
    public const int CallbackEvent = 0x00050000;
    public const int WaveMapper = -1;
    public const int WhdrDone = 0x1;

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    public struct WaveFormatEx
    {
        public ushort wFormatTag, nChannels;
        public uint nSamplesPerSec, nAvgBytesPerSec;
        public ushort nBlockAlign, wBitsPerSample, cbSize;

        public static WaveFormatEx Pcm(int rate, int channels, int bits) => new()
        {
            wFormatTag = 1, nChannels = (ushort)channels, nSamplesPerSec = (uint)rate,
            nBlockAlign = (ushort)(channels * bits / 8), nAvgBytesPerSec = (uint)(rate * channels * bits / 8),
            wBitsPerSample = (ushort)bits, cbSize = 0,
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WaveHdr
    {
        public IntPtr lpData;
        public uint dwBufferLength, dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags, dwLoops;
        public IntPtr lpNext, reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WaveOutCaps
    {
        public ushort wMid, wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szPname;
        public uint dwFormats;
        public ushort wChannels, wReserved1;
        public uint dwSupport;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WaveInCaps
    {
        public ushort wMid, wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szPname;
        public uint dwFormats;
        public ushort wChannels, wReserved1;
    }

    [DllImport("winmm.dll")] public static extern int waveOutGetNumDevs();
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] public static extern int waveOutGetDevCapsW(IntPtr id, out WaveOutCaps caps, int size);
    [DllImport("winmm.dll")] public static extern int waveOutOpen(out IntPtr h, int id, ref WaveFormatEx fmt, IntPtr cb, IntPtr inst, int flags);
    [DllImport("winmm.dll")] public static extern int waveOutPrepareHeader(IntPtr h, IntPtr hdr, int size);
    [DllImport("winmm.dll")] public static extern int waveOutUnprepareHeader(IntPtr h, IntPtr hdr, int size);
    [DllImport("winmm.dll")] public static extern int waveOutWrite(IntPtr h, IntPtr hdr, int size);
    [DllImport("winmm.dll")] public static extern int waveOutReset(IntPtr h);
    [DllImport("winmm.dll")] public static extern int waveOutClose(IntPtr h);

    [DllImport("winmm.dll")] public static extern int waveInGetNumDevs();
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] public static extern int waveInGetDevCapsW(IntPtr id, out WaveInCaps caps, int size);
    [DllImport("winmm.dll")] public static extern int waveInOpen(out IntPtr h, int id, ref WaveFormatEx fmt, IntPtr cb, IntPtr inst, int flags);
    [DllImport("winmm.dll")] public static extern int waveInPrepareHeader(IntPtr h, IntPtr hdr, int size);
    [DllImport("winmm.dll")] public static extern int waveInUnprepareHeader(IntPtr h, IntPtr hdr, int size);
    [DllImport("winmm.dll")] public static extern int waveInAddBuffer(IntPtr h, IntPtr hdr, int size);
    [DllImport("winmm.dll")] public static extern int waveInStart(IntPtr h);
    [DllImport("winmm.dll")] public static extern int waveInStop(IntPtr h);
    [DllImport("winmm.dll")] public static extern int waveInReset(IntPtr h);
    [DllImport("winmm.dll")] public static extern int waveInClose(IntPtr h);

    /// <summary>Finds the device whose name contains one of the needles (the official app looks for
    /// "Sample", then the legacy "Reserved").</summary>
    public static int FindOutput(params string[] needles)
    {
        int n = waveOutGetNumDevs();
        foreach (var needle in needles)
            for (int i = 0; i < n; i++)
                if (waveOutGetDevCapsW(i, out var c, Marshal.SizeOf<WaveOutCaps>()) == 0 &&
                    c.szPname.Contains(needle, StringComparison.OrdinalIgnoreCase))
                    return i;
        return -2;
    }

    public static int FindInput(params string[] needles)
    {
        int n = waveInGetNumDevs();
        foreach (var needle in needles)
            for (int i = 0; i < n; i++)
                if (waveInGetDevCapsW(i, out var c, Marshal.SizeOf<WaveInCaps>()) == 0 &&
                    c.szPname.Contains(needle, StringComparison.OrdinalIgnoreCase))
                    return i;
        return -2;
    }

    public static IEnumerable<string> OutputNames()
    {
        int n = waveOutGetNumDevs();
        for (int i = 0; i < n; i++)
            if (waveOutGetDevCapsW(i, out var c, Marshal.SizeOf<WaveOutCaps>()) == 0) yield return c.szPname;
    }

    public static IEnumerable<string> InputNames()
    {
        int n = waveInGetNumDevs();
        for (int i = 0; i < n; i++)
            if (waveInGetDevCapsW(i, out var c, Marshal.SizeOf<WaveInCaps>()) == 0) yield return c.szPname;
    }
}

/// <summary>A queue of fixed-size native buffers for waveIn/waveOut.</summary>
internal sealed class WaveBuffer : IDisposable
{
    public readonly IntPtr Header;
    public readonly IntPtr Data;
    public readonly int Size;

    public WaveBuffer(int size)
    {
        Size = size;
        Data = Marshal.AllocHGlobal(size);
        Header = Marshal.AllocHGlobal(Marshal.SizeOf<WinMM.WaveHdr>());
        Reset(size);
    }

    public void Reset(int length)
    {
        var h = new WinMM.WaveHdr { lpData = Data, dwBufferLength = (uint)length };
        Marshal.StructureToPtr(h, Header, false);
    }

    public WinMM.WaveHdr Read() => Marshal.PtrToStructure<WinMM.WaveHdr>(Header);
    public bool Done => (Read().dwFlags & WinMM.WhdrDone) != 0;

    public void Dispose()
    {
        Marshal.FreeHGlobal(Header);
        Marshal.FreeHGlobal(Data);
    }
}
