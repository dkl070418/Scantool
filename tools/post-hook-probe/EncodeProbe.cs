// EncodeProbe —— 量一下"工具侧最后那一步 JPEG 编码"到底花多少时间、出多大文件
// 和 ScandTool 完全同一套：csc 4.0 / x86 / System.Drawing（GDI+）
// 用法：EncodeProbe.exe <源图> [质量,逗号分隔]
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;

static class EncodeProbe
{
    static int Main(string[] a)
    {
        if (a.Length < 1) { Console.WriteLine("用法: EncodeProbe.exe <src.jpg> [94,85,80]"); return 2; }
        string src = a[0];
        int[] qs = (a.Length > 1 ? a[1] : "94,90,85,80").Split(',').Select(int.Parse).ToArray();
        var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        using (var bmp = new Bitmap(src))
        {
            Console.WriteLine("源图 " + Path.GetFileName(src) + " " + bmp.Width + "x" + bmp.Height + " " +
                              bmp.PixelFormat + "  " + new FileInfo(src).Length + " B");
            foreach (var q in qs)
            {
                string outPath = Path.Combine(Path.GetTempPath(),
                    "enc-" + q + "-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".jpg");
                var sw = Stopwatch.StartNew();
                using (var ep = new EncoderParameters(1))
                {
                    ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)q);
                    bmp.Save(outPath, codec, ep);
                }
                sw.Stop();
                var fi = new FileInfo(outPath);
                double bpp = fi.Length * 8.0 / (bmp.Width * (double)bmp.Height);
                Console.WriteLine(string.Format("  q={0,-3} {1,9:N0} B  {2,7:N0} ms  {3:N2} bit/px  → {4}",
                    q, fi.Length, sw.Elapsed.TotalMilliseconds, bpp, outPath));
            }
            // 复测一次 q=94，看冷/热差别
            string again = Path.Combine(Path.GetTempPath(), "enc-again.jpg");
            var sw2 = Stopwatch.StartNew();
            using (var ep = new EncoderParameters(1))
            {
                ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)qs[0]);
                bmp.Save(again, codec, ep);
            }
            sw2.Stop();
            Console.WriteLine("  复测 q=" + qs[0] + " " + sw2.Elapsed.TotalMilliseconds.ToString("N0") + " ms");
        }
        return 0;
    }
}
