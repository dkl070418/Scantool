// 打印本进程可用的用户地址空间上界（判断 LAA 是否真的生效）
// 无 LAA：约 0x7FFEFFFF（2 GB）；有 LAA：约 0xFFFEFFFF（4 GB）
using System;
using System.Runtime.InteropServices;

static class MaxAddr
{
    [StructLayout(LayoutKind.Sequential)]
    struct SYSTEM_INFO
    {
        public ushort wProcessorArchitecture;
        public ushort wReserved;
        public uint dwPageSize;
        public IntPtr lpMinimumApplicationAddress;
        public IntPtr lpMaximumApplicationAddress;
        public IntPtr dwActiveProcessorMask;
        public uint dwNumberOfProcessors;
        public uint dwProcessorType;
        public uint dwAllocationGranularity;
        public ushort wProcessorLevel;
        public ushort wProcessorRevision;
    }

    [DllImport("kernel32.dll")]
    static extern void GetSystemInfo(out SYSTEM_INFO si);

    static void Main()
    {
        SYSTEM_INFO si;
        GetSystemInfo(out si);
        long max = si.lpMaximumApplicationAddress.ToInt64();
        Console.WriteLine("32 位进程=" + !Environment.Is64BitProcess +
                          "  用户地址空间上界=0x" + max.ToString("X") +
                          "  约 " + (max >> 30) + "." + ((max >> 20) % 1024 * 100 / 1024) + " GB");
        if (max > 0x80000000L) Console.WriteLine("→ LAA 已生效（可用 4 GB 地址空间）");
        else Console.WriteLine("→ 仍是 2 GB 上限（LAA 未生效）");
    }
}
