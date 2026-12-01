#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
using System;
using System.Runtime.InteropServices;
#endif

internal static class ProcessMemory
{
    internal static void Snapshot(out long workingSetBytes, out long privateBytes)
    {
#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
        if (GetProcessMemoryInfo(GetCurrentProcess(), out var counters, (uint)Marshal.SizeOf<Counters>()) == 0)
            throw new InvalidOperationException("Could not query Windows process residency.");
        workingSetBytes = (long)counters.WorkingSetSize.ToUInt64();
        privateBytes = (long)counters.PrivateUsage.ToUInt64();
#else
        workingSetBytes = -1;
        privateBytes = -1;
#endif
    }

#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
    [StructLayout(LayoutKind.Sequential)]
    private struct Counters
    {
        public uint Size;
        public uint PageFaultCount;
        public UIntPtr PeakWorkingSetSize;
        public UIntPtr WorkingSetSize;
        public UIntPtr QuotaPeakPagedPoolUsage;
        public UIntPtr QuotaPagedPoolUsage;
        public UIntPtr QuotaPeakNonPagedPoolUsage;
        public UIntPtr QuotaNonPagedPoolUsage;
        public UIntPtr PagefileUsage;
        public UIntPtr PeakPagefileUsage;
        public UIntPtr PrivateUsage;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo", ExactSpelling = true)]
    private static extern int GetProcessMemoryInfo(IntPtr process, out Counters counters, uint size);
#endif
}
