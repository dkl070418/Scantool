# make-ico.ps1 - build a multi-size .ico from a transparent PNG (C# implementation, robust)
param(
  [string]$Src = 'H:\Software\Scand\icon\icon.png',
  [string]$Out = 'H:\Software\Scand\icon\scantool.ico',
  [string]$Sizes = '256,128,64,48,32,24,16'
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

public class IcoMaker
{
    public static string Log = "";

    static Rectangle ContentBox(Bitmap img)
    {
        int w = img.Width, h = img.Height;
        Rectangle full = new Rectangle(0, 0, w, h);
        Bitmap b32 = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(b32)) g.DrawImage(img, new Rectangle(0, 0, w, h));
        BitmapData bd = b32.LockBits(full, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        byte[] buf = new byte[bd.Stride * h];
        Marshal.Copy(bd.Scan0, buf, 0, buf.Length);
        b32.UnlockBits(bd);

        int minX = w, minY = h, maxX = -1, maxY = -1;
        for (int y = 0; y < h; y += 2)
        {
            int row = y * bd.Stride;
            for (int x = 0; x < w; x += 2)
            {
                byte a = buf[row + x * 4 + 3];
                if (a > 16)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }
        b32.Dispose();
        if (maxX < 0) return full;
        return Rectangle.FromLTRB(minX, minY, maxX + 1, maxY + 1);
    }

    public static string Build(string srcPath, string outPath, int[] sizes)
    {
        Log = "";
        using (Bitmap img = new Bitmap(srcPath))
        {
            Log += string.Format("source {0}x{1}\n", img.Width, img.Height);
            Rectangle box = ContentBox(img);
            Log += string.Format("content box {0},{1} {2}x{3}\n", box.X, box.Y, box.Width, box.Height);

            int side = Math.Max(box.Width, box.Height);
            using (Bitmap square = new Bitmap(side, side, PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(square))
                {
                    g.Clear(Color.Transparent);
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    int dx = (side - box.Width) / 2;
                    int dy = (side - box.Height) / 2;
                    g.DrawImage(img, new Rectangle(dx, dy, box.Width, box.Height), box, GraphicsUnit.Pixel);
                }

                var blobs = new List<byte[]>();
                foreach (int s in sizes)
                {
                    using (Bitmap b = new Bitmap(s, s, PixelFormat.Format32bppArgb))
                    {
                        using (Graphics g = Graphics.FromImage(b))
                        {
                            g.Clear(Color.Transparent);
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            g.SmoothingMode = SmoothingMode.HighQuality;
                            g.DrawImage(square, 0, 0, s, s);
                        }
                        using (MemoryStream ms = new MemoryStream())
                        {
                            b.Save(ms, ImageFormat.Png);
                            blobs.Add(ms.ToArray());
                        }
                    }
                }

                using (FileStream fs = File.Create(outPath))
                using (BinaryWriter bw = new BinaryWriter(fs))
                {
                    bw.Write((ushort)0);
                    bw.Write((ushort)1);
                    bw.Write((ushort)sizes.Length);
                    int offset = 6 + 16 * sizes.Length;
                    for (int i = 0; i < sizes.Length; i++)
                    {
                        int s = sizes[i];
                        byte dim = (byte)(s >= 256 ? 0 : s);
                        bw.Write(dim);
                        bw.Write(dim);
                        bw.Write((byte)0);
                        bw.Write((byte)0);
                        bw.Write((ushort)1);
                        bw.Write((ushort)32);
                        bw.Write((uint)blobs[i].Length);
                        bw.Write((uint)offset);
                        offset += blobs[i].Length;
                    }
                    foreach (byte[] blob in blobs) bw.Write(blob);
                }
                Log += string.Format("ico written {0} ({1} sizes)\n", outPath, sizes.Length);
            }
        }
        return Log;
    }
}
'@

$sizeArr = $Sizes.Split(',') | ForEach-Object { [int]$_.Trim() }
$log = [IcoMaker]::Build($Src, $Out, $sizeArr)
Write-Output $log

foreach ($s in @(16, 32, 48, 256)) {
  $ic = New-Object System.Drawing.Icon($Out, $s, $s)
  Write-Output ("  request {0} -> {1}x{2}" -f $s, $ic.Width, $ic.Height)
  $ic.Dispose()
}
