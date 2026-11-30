# -*- coding: utf-8 -*-
"""编码器/参数对照：同一页、同一份像素，不同编码器与参数出多大、多少失真、多少时间。

参考真值：把源 JPEG 解码后存 PNG（无损），后续所有候选都和它比 SSIM。
    python enc_bench.py <源.jpg> [--work D:\\tmp\\x]
输出：每行一个候选的体积、bits/px、编码耗时、SSIM、以及 JPEG 采样因子。
"""
import argparse, io, json, os, struct, time

import numpy as np
from PIL import Image, ImageOps
from skimage.metrics import structural_similarity as ssim


def sof_subsampling(path):
    """从 JPEG 里读 SOF0/SOF1/SOF2 的采样因子，判断是 4:4:4 / 4:2:2 / 4:2:0。"""
    with open(path, "rb") as f:
        data = f.read()
    i = 2
    while i < len(data) - 1:
        if data[i] != 0xFF:
            i += 1
            continue
        marker = data[i + 1]
        if marker in (0xD8, 0xD9) or 0xD0 <= marker <= 0xD7:
            i += 2
            continue
        seglen = struct.unpack(">H", data[i + 2:i + 4])[0]
        if marker in (0xC0, 0xC1, 0xC2):
            n = data[i + 9]
            samples = []
            for k in range(n):
                off = i + 10 + k * 3
                samples.append((data[off + 1] >> 4, data[off + 1] & 0x0F))
            if len(samples) >= 2 and samples[0] == (2, 2):
                return "4:2:0"
            if len(samples) >= 2 and samples[0] == (2, 1):
                return "4:2:2"
            if len(samples) >= 2 and samples[0] == (1, 1):
                return "4:4:4"
            return str(samples)
        i += 2 + seglen
    return "?"


def enc_pil(im, q, subsampling, **kw):
    buf = io.BytesIO()
    t0 = time.time()
    im.save(buf, "JPEG", quality=q, subsampling=subsampling, optimize=True, **kw)
    ms = (time.time() - t0) * 1000
    return buf.getvalue(), ms


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("src")
    ap.add_argument("--work", default=r"D:\tmp")
    a = ap.parse_args()
    os.makedirs(a.work, exist_ok=True)
    tag = os.path.splitext(os.path.basename(a.src))[0]

    src_im = Image.open(a.src)
    src_im.load()
    dpi = src_im.info.get("dpi", (200, 200))
    ref_img = src_im.convert("RGB")
    w, h = ref_img.size
    ref_png = os.path.join(a.work, tag + "-ref.png")
    t0 = time.time()
    ref_img.save(ref_png)
    print("参考：%dx%d, 源 JPEG %d B, PNG 真值 %d B（存 PNG 用 %.0f ms）" % (
        w, h, os.path.getsize(a.src), os.path.getsize(ref_png), (time.time() - t0) * 1000))
    ref = np.asarray(ref_img)

    cands = []
    # GDI+（ScandTool 现在用的）：文件已经由 C# 侧生成，这里只读现成的
    cands.append(("GDI+ 现在用的 q94", a.src))
    for q in (94, 90, 85):
        for ss, nm in ((0, "4:4:4"), (2, "4:2:0")):
            data, ms = enc_pil(src_im, q, ss)
            p = os.path.join(a.work, "%s-pil-q%d-%s.jpg" % (tag, q, nm.replace(":", "")))
            open(p, "wb").write(data)
            cands.append(("libjpeg-turbo q%d %s" % (q, nm), p, ms))

    print("\n%-26s %10s %8s %8s %7s %6s" % ("候选", "字节", "bit/px", "编码ms", "SSIM", "采样"))
    base = None
    for c in cands:
        name, path = c[0], c[1]
        ms = c[2] if len(c) > 2 else float("nan")
        n = os.path.getsize(path)
        dec = np.asarray(Image.open(path).convert("RGB"))
        s = ssim(ref, dec, channel_axis=2, data_range=255)
        print("%-26s %10d %8.2f %8.1f %7.4f %6s" % (
            name, n, n * 8.0 / (w * h), ms, s, sof_subsampling(path)))

    # 二次编码（工具先存 q94，服务解码纠偏后再存一次）到底损失多少
    tmp = os.path.join(a.work, tag + "-gen2.jpg")
    g1 = Image.open(a.src)
    data2, _ = enc_pil(g1, 94, 2)
    open(tmp, "wb").write(data2)
    g2 = Image.open(tmp)
    data3, _ = enc_pil(g2, 94, 2)
    p3 = os.path.join(a.work, tag + "-gen3.jpg")
    open(p3, "wb").write(data3)
    s2 = ssim(ref, np.asarray(g2.convert("RGB")), channel_axis=2, data_range=255)
    s3 = ssim(ref, np.asarray(Image.open(p3).convert("RGB")), channel_axis=2, data_range=255)
    print("\n二次编码（同一页再压一遍 q94 4:2:0）：第1代 %.4f / 第2代 %.4f，体积 %d → %d B" % (
        s2, s3, os.path.getsize(tmp), os.path.getsize(p3)))


if __name__ == "__main__":
    main()
