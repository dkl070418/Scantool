# -*- coding: utf-8 -*-
"""继续对比：magick 输出不同无损中间件（PPM/PNG1/PNG）再交给 jpegli，找最快的组合。"""
import os
import subprocess
import time

from PIL import Image

ROOT = os.path.expanduser("~/Documents/扫描后处理")
PKG = os.path.join(ROOT, "jpegli", "jpegli-redux-mac-arm64-0.1.1-9bc5bec")
BIN = os.path.join(PKG, "bin")
LIB = os.path.join(PKG, "lib")
WORK = os.path.join(ROOT, "bench")
SRC = os.path.join(ROOT, "bench-page.jpg")
MAGICK = "/opt/homebrew/bin/magick"
env = dict(os.environ, DYLD_LIBRARY_PATH=LIB)


def t(cmd, **kw):
    t0 = time.time()
    r = subprocess.run(cmd, capture_output=True, text=True, env=env, **kw)
    dt = (time.time() - t0) * 1000
    if r.returncode != 0:
        print("   FAIL", r.stderr[:200])
    return dt, r


def sz(p):
    return os.path.getsize(p) if os.path.exists(p) else -1


def dpi(p):
    try:
        return Image.open(p).info.get("dpi")
    except Exception as e:
        return "ERR"


def main():
    os.makedirs(WORK, exist_ok=True)
    print("源 %d B  DPI %s" % (sz(SRC), dpi(SRC)))

    # A. 现役：magick 就地纠偏 + q85
    a = os.path.join(WORK, "A-magick-inplace.jpg")
    subprocess.run(["/bin/cp", SRC, a])
    dt, _ = t([MAGICK, a, "-background", "white", "-deskew", "40%", "-gravity", "center", "-quality", "85", a])
    print("A 现役 magick 就地≤q85      : %6.0f ms  %9d B  DPI %s" % (dt, sz(a), dpi(a)))

    # B. magick → PNG(默认) → jpegli
    png = os.path.join(WORK, "B.png")
    dt1, _ = t([MAGICK, SRC, "-background", "white", "-deskew", "40%", "-gravity", "center", png])
    b = os.path.join(WORK, "B-jpegli.jpg")
    dt2, _ = t([os.path.join(BIN, "jpegli-encode-dpi"), png, b, "200", "--", "-q", "92", "--chroma_subsampling", "444"])
    print("B magick→PNG(默认) →jpegli   : %6.0f + %5.0f = %6.0f ms  %9d B  DPI %s  (中间件 %d B)"
          % (dt1, dt2, dt1 + dt2, sz(b), dpi(b), sz(png)))

    # C. magick → PNG(压缩级别 1) → jpegli
    png1 = os.path.join(WORK, "C.png")
    dt1, _ = t([MAGICK, SRC, "-background", "white", "-deskew", "40%", "-gravity", "center",
                "-define", "png:compression-level=1", png1])
    c = os.path.join(WORK, "C-jpegli.jpg")
    dt2, _ = t([os.path.join(BIN, "jpegli-encode-dpi"), png1, c, "200", "--", "-q", "92", "--chroma_subsampling", "444"])
    print("C magick→PNG(level1) →jpegli : %6.0f + %5.0f = %6.0f ms  %9d B  DPI %s  (中间件 %d B)"
          % (dt1, dt2, dt1 + dt2, sz(c), dpi(c), sz(png1)))

    # D. magick → PPM（不压缩）→ jpegli
    ppm = os.path.join(WORK, "D.ppm")
    dt1, _ = t([MAGICK, SRC, "-background", "white", "-deskew", "40%", "-gravity", "center", ppm])
    d = os.path.join(WORK, "D-jpegli.jpg")
    dt2, _ = t([os.path.join(BIN, "jpegli-encode-dpi"), ppm, d, "200", "--", "-q", "92", "--chroma_subsampling", "444"])
    print("D magick→PPM         →jpegli : %6.0f + %5.0f = %6.0f ms  %9d B  DPI %s  (中间件 %d B)"
          % (dt1, dt2, dt1 + dt2, sz(d), dpi(d), sz(ppm)))

    # E. 管道：magick 出 ppm 到 stdout，cjpegli 直接读（若支持 -）
    e = os.path.join(WORK, "E-pipe.jpg")
    t0 = time.time()
    p1 = subprocess.Popen([MAGICK, SRC, "-background", "white", "-deskew", "40%", "-gravity", "center", "ppm:-"],
                          stdout=subprocess.PIPE, env=env)
    p2 = subprocess.run([os.path.join(BIN, "cjpegli"), "-", e, "-q", "92", "--chroma_subsampling", "444"],
                        stdin=p1.stdout, capture_output=True, text=True, env=env)
    p1.stdout.close()
    p1.wait()
    dt = (time.time() - t0) * 1000
    note = "" if p2.returncode == 0 else ("（管道不支持：" + p2.stderr.strip()[:80] + "）")
    print("E 管道 magick|→cjpegli      : %6.0f ms  %9d B  DPI %s %s" % (dt, sz(e), dpi(e), note))


if __name__ == "__main__":
    main()
