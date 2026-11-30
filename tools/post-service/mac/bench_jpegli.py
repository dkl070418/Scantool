# -*- coding: utf-8 -*-
"""Mac 端：对比 magick 直出 JPEG 与 jpegli 编码的体积/耗时，并核对 DPI 是否保住。"""
import os
import subprocess
import sys
import time

from PIL import Image

ROOT = os.path.expanduser("~/Documents/扫描后处理")
BIN = os.path.join(ROOT, "jpegli", "jpegli-redux-mac-arm64-0.1.1-9bc5bec", "bin")
LIB = os.path.join(ROOT, "jpegli", "jpegli-redux-mac-arm64-0.1.1-9bc5bec", "lib")
WORK = os.path.join(ROOT, "bench")
SRC = os.path.join(ROOT, "bench-page.jpg")
MAGICK = "/opt/homebrew/bin/magick"

env = dict(os.environ)
env["DYLD_LIBRARY_PATH"] = LIB


def run(cmd, **kw):
    t0 = time.time()
    r = subprocess.run(cmd, capture_output=True, text=True, env=env, **kw)
    dt = (time.time() - t0) * 1000
    if r.returncode != 0:
        print("  FAIL:", " ".join(cmd)[:120], r.stderr[:200])
    return dt, r


def size_of(p):
    return os.path.getsize(p) if os.path.exists(p) else -1


def dpi_of(p):
    try:
        im = Image.open(p)
        return im.info.get("dpi", None), im.size
    except Exception as e:
        return ("ERR " + str(e), None)


def show_dpi(p):
    r = subprocess.run([os.path.join(BIN, "jpegli-show-dpi"), p], capture_output=True, text=True, env=env)
    return (r.stdout or r.stderr).strip()


def main():
    os.makedirs(WORK, exist_ok=True)
    src_dpi = dpi_of(SRC)[0]
    print("源：%s  %d B  尺寸 %s  DPI %s" % (os.path.basename(SRC), size_of(SRC), dpi_of(SRC)[1], src_dpi))

    # 1) 先纠偏到 PNG（无损中间件）
    png = os.path.join(WORK, "desk.png")
    dt, _ = run([MAGICK, SRC, "-background", "white", "-deskew", "40%", "-gravity", "center", png])
    print("magick 纠偏→PNG : %6.0f ms  %9d B  DPI %s" % (dt, size_of(png), dpi_of(png)[0]))

    # 2) 现役：magick 从 PNG 出 JPEG q85（4:2:0）
    a = os.path.join(WORK, "magick-q85.jpg")
    dt_a, _ = run([MAGICK, png, "-quality", "85", a])
    print("magick →JPEG q85 : %6.0f ms  %9d B  DPI %s  %s" % (dt_a, size_of(a), dpi_of(a)[0], show_dpi(a)))

    # 3) jpegli 各种参数
    rows = []
    for q, ss in ((90, "420"), (92, "444"), (95, "444"), (90, "444")):
        out = os.path.join(WORK, "jpegli-q%d-%s.jpg" % (q, ss))
        dt, r = run([os.path.join(BIN, "jpegli-encode-dpi"), png, out, "200", "--", "-q", str(q),
                     "--chroma_subsampling", ss])
        rows.append((dt, q, ss, out))

    # 4) 对照：原生 cjpegli（不写 DPI）
    raw = os.path.join(WORK, "cjpegli-raw.jpg")
    dt_raw, _ = run([os.path.join(BIN, "cjpegli"), png, raw, "-q", "92", "--chroma_subsampling", "444"])

    print("\n%-22s %9s %8s %10s" % ("候选", "字节", "耗时ms", "DPI"))
    print("%-22s %9d %8.0f %10s" % ("magick q85 420（现役）", size_of(a), dt_a, dpi_of(a)[0]))
    for dt, q, ss, out in rows:
        print("%-22s %9d %8.0f %10s  %s" % ("jpegli q%d %s" % (q, ss), size_of(out), dt, dpi_of(out)[0], show_dpi(out)))
    print("%-22s %9d %8.0f %10s  %s" % ("cjpegli 裸调 q92 444", size_of(raw), dt_raw, dpi_of(raw)[0], show_dpi(raw)))


if __name__ == "__main__":
    main()
