// NtProbe.cs - 用成熟 TWAIN 库 NTwain 验证「只有驱动、没有 ScandAll」能不能扫描（x86 控制台 + WinForms 泵）
// 编译： tools\twain-probe\build-ntprobe.ps1
// 用法： NtProbe.exe [输出目录] [页数]
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using NTwain;
using NTwain.Data;

static class NtProbe
{
    static int saved;
    static string outDir;

    [STAThread]
    static int Main(string[] args)
    {
        outDir = args.Length > 0 ? args[0] : Path.Combine(Path.GetTempPath(), "ntprobe");
        bool doScan = args.Contains("--scan");
        int maxPages = 1;
        if (args.Length > 1) int.TryParse(args[1], out maxPages);
        if (maxPages < 1) maxPages = 1;
        Directory.CreateDirectory(outDir);
        Console.WriteLine("=== NtProbe 32位=" + (!Environment.Is64BitProcess) + " 输出=" + outDir);

        var appId = TWIdentity.CreateFromAssembly(DataGroups.Image, Assembly.GetExecutingAssembly());
        var session = new TwainSession(appId);
        session.StateChanged += (s, e) => Console.WriteLine("  [session] " + e);
        session.TransferError += (s, e) => Console.WriteLine("  [xfer error] " + e.ReturnCode);

        var form = new Form { Text = "NtProbe", Width = 200, Height = 100, ShowInTaskbar = false, Visible = false };
        Console.WriteLine("模式：" + (doScan ? "真扫" : "只读信息（不启用扫描仪）"));
        IntPtr hwnd = form.Handle;

        ReturnCode rc = session.Open();
        Console.WriteLine("session.Open() → " + rc);
        if (rc != ReturnCode.Success) return 1;

        try
        {
            var sources = session.GetSources().ToList();
            Console.WriteLine("数据源 " + sources.Count + " 个：");
            foreach (var s in sources) Console.WriteLine("  - " + s.Name + " / " + s.Manufacturer + " (proto " + s.ProtocolVersion + ")");
            var ds = sources.FirstOrDefault(x => x.Name.IndexOf("PaperStream", StringComparison.OrdinalIgnoreCase) >= 0)
                     ?? sources.FirstOrDefault(x => x.Name.IndexOf("fi-", StringComparison.OrdinalIgnoreCase) >= 0)
                     ?? sources.FirstOrDefault();
            if (ds == null) { Console.WriteLine("没有数据源"); return 1; }
            Console.WriteLine("选中：" + ds.Name);

            rc = ds.Open();
            Console.WriteLine("ds.Open() → " + rc);
            if (rc != ReturnCode.Success) return 1;

            var caps = ds.SupportedCaps;
            Console.Out.Flush();
            Console.WriteLine("支持能力数 = " + caps.Count);
            var ids = caps.Select(c => (int)c).ToList();
            Console.WriteLine("含 4362(漂白)=" + ids.Contains(4362) + " 40985(清除颜色)=" + ids.Contains(40985) +
                              " 32817(多页进纸)=" + ids.Contains(32817) + " 41044(续扫)=" + ids.Contains(41044));
            Console.WriteLine("CAP_CUSTOMDSDATA(4117) 是否支持 = " + ids.Contains(4117));

            session.DataTransferred += (s, e) =>
            {
                try
                {
                    saved++;
                    string path = Path.Combine(outDir, "nt-" + saved.ToString("00") + ".jpg");
                    if (e.NativeData != IntPtr.Zero)
                    {
                        // TWAIN native 传输给的是 DIB（BITMAPINFOHEADER + 调色板 + 像素），不是 HBITMAP
                        int bitCount, pxW, pxH;
                        using (var bmp = DibToBitmap(e.NativeData, out bitCount, out pxW, out pxH))
                        {
                            var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
                            using (var ep = new EncoderParameters(1))
                            {
                                ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 85L);
                                bmp.Save(path, codec, ep);
                            }
                            Console.WriteLine("  → native DIB " + path + "  " + pxW + "x" + pxH + "  " + bitCount + "bpp");
                        }
                    }
                    else if (e.MemoryData != null && e.MemoryData.Length > 0)
                    {
                        File.WriteAllBytes(path, e.MemoryData);
                        Console.WriteLine("  → memory " + path + " " + e.MemoryData.Length + " 字节");
                    }
                    else if (!string.IsNullOrEmpty(e.FileDataPath))
                    {
                        File.Copy(e.FileDataPath, path, true);
                        Console.WriteLine("  → file " + path);
                    }
                    else Console.WriteLine("  → 未知传输类型（NativeData/MemoryData/FileDataPath 都空）");
                }
                catch (Exception ex) { Console.WriteLine("  存图失败：" + ex.Message); }
            };

            // 扫够页数就让驱动结束，避免它一直等续纸
            session.TransferReady += (s, e) =>
            {
                if (saved >= maxPages) { e.CancelAll = true; Console.WriteLine("  [transferready] 已达到页数上限，CancelAll"); }
            };

            if (!doScan) { Console.WriteLine("只读模式结束（不启用扫描仪，避免无纸时卡住）"); ds.Close(); return 0; }

            // 尽量明确：彩色 + 200dpi（DIB 就固定 24bpp，省得处理调色板）
            try { ds.CapImagePixelType.Set(PixelType.RGB); Console.WriteLine("已设 ICAP_PIXELTYPE=RGB"); }
            catch (Exception ex) { Console.WriteLine("设 PIXELTYPE 失败（继续）：" + ex.Message); }
            try { ds.CapImageXResolution.Set(200); ds.CapImageYResolution.Set(200); Console.WriteLine("已设 DPI=200"); }
            catch (Exception ex) { Console.WriteLine("设 DPI 失败（继续）：" + ex.Message); }

            try { Console.WriteLine("ADF 有纸 = " + ds.CapFeederLoaded.GetCurrent()); } catch (Exception ex) { Console.WriteLine("读 ADF 状态失败：" + ex.Message); }

            bool done = false;
            session.SourceDisabled += (s, e) => { done = true; Console.WriteLine("  [source disabled]"); };

            rc = ds.Enable(SourceEnableMode.NoUI, false, hwnd);
            Console.WriteLine("ds.Enable(NoUI) → " + rc);
            if (rc != ReturnCode.Success) return 1;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!done && saved < maxPages && sw.Elapsed.TotalSeconds < 40)
            {
                Application.DoEvents();
                System.Threading.Thread.Sleep(20);
            }
            Console.WriteLine("循环结束：已存 " + saved + " 页，用时 " + Math.Round(sw.Elapsed.TotalSeconds, 1) + " 秒");
            try { ds.Close(); } catch { }
            return saved > 0 ? 0 : 2;
        }
        finally
        {
            try { session.Close(); } catch { }
            form.Dispose();
        }
    }

    // TWAIN native 传输的数据是 DIB：BITMAPINFOHEADER + 调色板 + 像素（高度为正表示自底向上）
    static Bitmap DibToBitmap(IntPtr dib, out int bitCount, out int width, out int height)
    {
        int hdrSize = Marshal.ReadInt32(dib, 0);
        width = Marshal.ReadInt32(dib, 4);
        int h = Marshal.ReadInt32(dib, 8);
        bitCount = (ushort)Marshal.ReadInt16(dib, 14);
        int clrUsed = Marshal.ReadInt32(dib, 32);
        int stride = ((width * bitCount + 31) / 32) * 4;
        int palEntries = bitCount <= 8 ? (clrUsed > 0 ? clrUsed : 1 << bitCount) : 0;
        IntPtr bits = new IntPtr(dib.ToInt64() + hdrSize + palEntries * 4);
        PixelFormat pf = bitCount == 32 ? PixelFormat.Format32bppRgb
                       : bitCount == 24 ? PixelFormat.Format24bppRgb
                       : bitCount == 8 ? PixelFormat.Format8bppIndexed
                       : PixelFormat.Format1bppIndexed;
        var bmp = new Bitmap(width, Math.Abs(h), stride, pf, bits);
        if (bitCount <= 8)
        {
            var pal = bmp.Palette;
            int n = Math.Min(256, Math.Max(2, palEntries));
            for (int i = 0; i < n; i++)
            {
                int b = Marshal.ReadByte(dib, hdrSize + i * 4);
                int g = Marshal.ReadByte(dib, hdrSize + i * 4 + 1);
                int r = Marshal.ReadByte(dib, hdrSize + i * 4 + 2);
                pal.Entries[i] = Color.FromArgb(r, g, b);
            }
            bmp.Palette = pal;
        }
        if (h > 0) bmp.RotateFlip(RotateFlipType.RotateNoneFlipY);
        height = Math.Abs(h);
        return bmp;
    }
}
