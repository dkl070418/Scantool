// 32 位进程内存上限实测：块大小可调，用来区分"地址空间上限"和"LOH 碎片"
// 编译：csc /platform:x86 /out:MemProbe.exe MemProbe.cs
// 用法：MemProbe.exe <目标MB> [块MB]
using System;
using System.Collections.Generic;
using System.Diagnostics;

static class MemProbe
{
    static void Report(string tag)
    {
        var p = Process.GetCurrentProcess();
        p.Refresh();
        Console.WriteLine("  " + tag + "：峰值虚拟 " + (p.PeakVirtualMemorySize64 >> 20) + " MB，私有 " + (p.PrivateMemorySize64 >> 20) + " MB");
    }

    static int Main(string[] a)
    {
        int targetMb = a.Length > 0 ? int.Parse(a[0]) : 2200;
        int step = a.Length > 1 ? int.Parse(a[1]) : 64;
        Console.WriteLine("目标 " + targetMb + " MB，块大小 " + step + " MB，" + (Environment.Is64BitProcess ? "64 位进程" : "32 位进程"));
        var chunks = new List<byte[]>();
        int mb = 0;
        try
        {
            while (mb < targetMb)
            {
                chunks.Add(new byte[step * 1024 * 1024]);
                mb += step;
                if (mb % 512 == 0) Console.WriteLine("  已占用 " + mb + " MB");
            }
            Console.WriteLine("OK 成功占用 " + mb + " MB");
            Report("结束");
            chunks.Clear();
            return 0;
        }
        catch (OutOfMemoryException)
        {
            Console.WriteLine("OOM：只占到 " + mb + " MB");
            Report("OOM 时");
            chunks.Clear();
            return 1;
        }
    }
}
