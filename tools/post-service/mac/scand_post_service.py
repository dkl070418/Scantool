#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""扫描件后处理服务（Mac 端常驻，被 ScandTool 的「图像后处理」调用）v0.3.0

链路：ScandTool 把已经归档的 JPEG POST 过来 → 这边纠偏 → 用 ImageMagick 或 jpegli 重新编码
      → 按原图 DPI 写回 JFIF → 回传字节 → ScandTool 原子覆盖原文件。

编码器两种（settings.conf 里切）：
  JPEGLI=0  用 ImageMagick 直接出 JPEG（旧行为，快、体积小）
  JPEGLI=1  用 jpegli 出 JPEG（同等体积画质更好；用管道传像素，不落中间文件）

DPI 问题：jpegli 的 cjpegli 不写 JFIF density，ImageMagick 又会写成 DPCM（读出来 198.12 dpi）。
          这里统一做法：先从原图读出 DPI（JFIF APP0 / EXIF），编码后**自己把 JFIF APP0 的 unit/X/Y 改回来**，
          所以无论走哪条路，输出都是整 200/300 dpi。

配置：同目录 settings.conf（键=值），改了要重启服务（控制台脚本会帮你重启）。
"""
import argparse
import base64
import glob
import hashlib
import io
import json
import os
import platform
import struct
import subprocess
import sys
import tempfile
import threading
import time
import traceback
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

HERE = os.path.dirname(os.path.abspath(__file__))
VERSION = "0.3.0"

# 把同目录 libs/ 加进 sys.path：Windows 版把 Pillow / numpy 装在这里，不动系统 Python
_LIBS = os.path.join(HERE, "libs")
if os.path.isdir(_LIBS) and _LIBS not in sys.path:
    sys.path.insert(0, _LIBS)

START = time.time()
INFLIGHT = 0
REQUESTS = 0
LOCK = threading.Lock()
OUT_DIR = None
MAX_MB = 40

# ========================= 默认配置（会被 settings.conf 覆盖） =========================
DEFAULTS = {
    "PORT": "18080",
    "BIND": "0.0.0.0",
    "DESKEW": "1",              # 1=纠偏 0=只编码（不转）
    "DESKEW_THRESHOLD": "40%",  # 与 mac.py 一致
    "DESKEW_ENGINE": "auto",    # auto=有 magick 就用 magick；pillow=纯 Pillow（老机器上更快）
    "MAGICK": "/opt/homebrew/bin/magick",
    "JPEGLI": "1",              # 1=用 jpegli 编码 0=ImageMagick
    "JPEGLI_QUALITY": "92",
    "JPEGLI_SUBSAMPLING": "444",   # 444（文档/彩色文字推荐）/ 440 / 422 / 420（更小）
    "JPEGLI_PROGRESSIVE": "2",     # jpegli 的 -p：2=渐进式（默认）、0=基线式（老软件兼容）
    "JPEG_QUALITY": "85",       # 关闭 jpegli 时用的质量
    "SKIP_TINY_ANGLE": "0.2",   # 角度小于此值不重编码
    "LARGE_ANGLE_WARN": "2.0",
    "MAX_MB": "40",
}
CFG = dict(DEFAULTS)


def load_settings():
    path = os.path.join(HERE, "settings.conf")
    if not os.path.exists(path):
        return
    try:
        with open(path, "r", encoding="utf-8") as f:
            for line in f:
                line = line.strip()
                if not line or line.startswith("#") or "=" not in line:
                    continue
                k, v = line.split("=", 1)
                k = k.strip().upper()
                if k in CFG:
                    CFG[k] = v.strip()
    except Exception as e:
        print("读 settings.conf 失败（用默认值）：", e, flush=True)


def cfg_bool(k):
    return str(CFG.get(k, "")).strip() in ("1", "true", "True", "yes", "on")


def cfg_float(k, d):
    try:
        return float(CFG.get(k, d))
    except Exception:
        return d


# ---------------- jpegli 定位 ----------------
def find_jpegli_bin():
    """在 <脚本目录>/jpegli/jpegli-*/bin 里找 cjpegli；都找不到返回 None。"""
    pats = [os.path.join(HERE, "jpegli", "jpegli-*", "bin"),
            os.path.join(HERE, "jpegli", "bin")]
    for p in pats:
        for d in glob.glob(p):
            if os.path.exists(os.path.join(d, "cjpegli")):
                return d
    return None


JPEGLI_BIN = find_jpegli_bin()
HAVE_JPEGLI = JPEGLI_BIN is not None


def jpegli_env():
    env = dict(os.environ)
    lib = os.path.join(os.path.dirname(JPEGLI_BIN), "lib")
    if os.path.isdir(lib):
        env["DYLD_LIBRARY_PATH"] = lib + (":" + env["DYLD_LIBRARY_PATH"] if env.get("DYLD_LIBRARY_PATH") else "")
    return env


def have_magick():
    try:
        r = subprocess.run([CFG["MAGICK"], "-version"], capture_output=True, text=True, timeout=10)
        return r.returncode == 0
    except Exception:
        return False


HAVE_MAGICK = have_magick()

try:
    from PIL import Image
    import numpy as np
    HAVE_PIL = True
except Exception:
    HAVE_PIL = False


# ---------------- JPEG 头：尺寸 / DPI 读与写 ----------------
def jpeg_size(raw):
    if raw[:2] != b"\xff\xd8":
        return None
    i = 2
    while i < len(raw) - 9:
        if raw[i] != 0xFF:
            i += 1
            continue
        m = raw[i + 1]
        if m in (0xD8, 0xD9) or 0xD0 <= m <= 0xD7:
            i += 2
            continue
        if i + 4 > len(raw):
            break
        seglen = struct.unpack(">H", raw[i + 2:i + 4])[0]
        if 0xC0 <= m <= 0xCF and m not in (0xC4, 0xC8, 0xCC):
            h, w = struct.unpack(">HH", raw[i + 5:i + 9])
            return w, h
        i += 2 + seglen
    return None


def read_dpi(raw):
    """从 JFIF APP0 或 EXIF 读 DPI；读不到返回 (200,200)。"""
    try:
        if raw[:2] != b"\xff\xd8":
            # PNG：读 pHYs
            if raw[:8] == b"\x89PNG\r\n\x1a\n":
                pos = 8
                while pos + 16 <= len(raw):
                    ln = int.from_bytes(raw[pos:pos + 4], "big")
                    tag = raw[pos + 4:pos + 8]
                    if tag == b"pHYs" and ln >= 9:
                        x = int.from_bytes(raw[pos + 8:pos + 12], "big")
                        y = int.from_bytes(raw[pos + 12:pos + 16], "big")
                        unit = raw[pos + 16]
                        if unit == 1 and x and y:
                            return (max(1, round(x * 0.0254)), max(1, round(y * 0.0254)))
                        return (200, 200)
                    pos += 12 + ln
                    if tag == b"IEND":
                        break
            return (200, 200)
        i = 2
        while i + 4 < len(raw):
            if raw[i] != 0xFF:
                i += 1
                continue
            m = raw[i + 1]
            if m in (0xD8, 0xD9) or 0xD0 <= m <= 0xD7:
                i += 2
                continue
            seglen = struct.unpack(">H", raw[i + 2:i + 4])[0]
            payload = raw[i + 4:i + 2 + seglen]
            if m == 0xE0 and payload[:5] == b"JFIF\x00" and len(payload) >= 12:
                unit = payload[7]
                x = struct.unpack(">H", payload[8:10])[0]
                y = struct.unpack(">H", payload[10:12])[0]
                if unit == 1 and x and y:
                    return (x, y)
                if unit == 2 and x and y:                     # 像素/厘米
                    return (max(1, round(x * 2.54)), max(1, round(y * 2.54)))
                return (200, 200)
            if m == 0xE1 and payload[:6] == b"Exif\x00\x00":    # 兜底：从 EXIF 的 Resolution 读
                d = _exif_dpi(payload[6:])
                if d:
                    return d
            i += 2 + seglen
    except Exception:
        pass
    return (200, 200)


def _exif_dpi(tiff):
    try:
        bo = ">" if tiff[:2] == b"MM" else "<"
        ifd = struct.unpack(bo + "I", tiff[4:8])[0]
        n = struct.unpack(bo + "H", tiff[ifd:ifd + 2])[0]
        unit_v = None
        xres = yres = None
        for k in range(n):
            e = ifd + 2 + k * 12
            tag = struct.unpack(bo + "H", tiff[e:e + 2])[0]
            typ = struct.unpack(bo + "H", tiff[e + 2:e + 4])[0]
            cnt = struct.unpack(bo + "I", tiff[e + 4:e + 8])[0]
            val = struct.unpack(bo + "I", tiff[e + 8:e + 12])[0]
            if typ == 3 and cnt == 1:
                v = struct.unpack(bo + "H", tiff[e + 8:e + 10])[0]
                if tag == 0x0128:
                    unit_v = v
            elif typ == 5 and cnt == 1:
                off = val
                num, den = struct.unpack(bo + "II", tiff[off:off + 8])
                if den:
                    if tag == 0x011A:
                        xres = num / den
                    elif tag == 0x011B:
                        yres = num / den
        if xres and yres:
            return (max(1, round(xres)), max(1, round(yres)))
    except Exception:
        pass
    return None


def set_jfif_dpi(jpeg, x, y):
    """把输出 JPEG 的 JFIF APP0 的 unit/X/Y 改成整 DPI。没有 APP0 就插一个。"""
    try:
        if jpeg[:2] != b"\xff\xd8":
            return jpeg
        i = 2
        while i + 4 < len(jpeg):
            if jpeg[i] != 0xFF:
                break
            m = jpeg[i + 1]
            if m in (0xD8, 0xD9) or 0xD0 <= m <= 0xD7 or m == 0x01:
                i += 2
                continue
            seglen = struct.unpack(">H", jpeg[i + 2:i + 4])[0]
            payload = jpeg[i + 4:i + 2 + seglen]
            if m == 0xE0 and payload[:5] == b"JFIF\x00" and len(payload) >= 12:
                b = bytearray(jpeg)
                b[i + 4 + 7] = 1                                  # unit = 1 (dpi)
                b[i + 4 + 8:i + 4 + 10] = struct.pack(">H", int(x) & 0xFFFF)
                b[i + 4 + 10:i + 4 + 12] = struct.pack(">H", int(y) & 0xFFFF)
                return bytes(b)
            if m == 0xDA:      # 到 SOS 还没见 APP0 → 直接插在 SOI 后面
                break
            i += 2 + seglen
        # 插入 JFIF APP0
        app0_payload = b"JFIF\x00" + bytes([1, 1, 1]) + struct.pack(">HH", int(x) & 0xFFFF, int(y) & 0xFFFF) + b"\x00\x00"
        seg = b"\xff\xe0" + struct.pack(">H", len(app0_payload) + 2) + app0_payload
        return jpeg[:2] + seg + jpeg[2:]
    except Exception:
        return jpeg


# ---------------- 图像处理 ----------------
def page_kind(path):
    if not HAVE_PIL:
        return "text", None
    try:
        im = Image.open(path)
        im.draft("RGB", (800, 800))
        im = im.convert("RGB")
        if max(im.size) > 800:
            k = 800.0 / max(im.size)
            im = im.resize((max(1, int(im.size[0] * k)), max(1, int(im.size[1] * k))), Image.BILINEAR)
        a = np.asarray(im, dtype=np.float32)
        chroma = a.max(2) - a.min(2)
        lum = a[..., 0] * .299 + a[..., 1] * .587 + a[..., 2] * .114
        colorful = float(((chroma > 40) & (lum < 250)).mean())
        med = np.median(a.reshape(-1, 3), axis=0)
        if colorful > 0.5 and med[2] > med[0] + 30:
            return "blueprint", tuple(int(round(v)) for v in med)
        if colorful > 0.05:
            return "photo", None
        return "text", None
    except Exception:
        return "text", None


def quick_angle(path):
    if not HAVE_PIL:
        return None
    try:
        import cv2
    except Exception:
        return None
    try:
        im = Image.open(path)
        im.draft("L", (1200, 1200))
        im = im.convert("L")
        w, h = im.size
        k = 1200.0 / max(w, h)
        if k < 1.0:
            im = im.resize((max(1, int(w * k)), max(1, int(h * k))), Image.BILINEAR)
        g = np.asarray(im)
        _, bw = cv2.threshold(g, 0, 255, cv2.THRESH_BINARY_INV + cv2.THRESH_OTSU)
        ys, xs = np.nonzero(bw)
        if len(xs) < 200:
            return None
        if len(xs) > 40000:
            step = len(xs) // 40000 + 1
            xs, ys = xs[::step], ys[::step]
        pts = np.column_stack([xs, ys]).astype(np.int32)
        a = cv2.minAreaRect(pts)[-1]
        if a > 45:
            a -= 90
        elif a < -45:
            a += 90
        return float(a)
    except Exception:
        return None


def estimate_angle(path, lo=3.0, coarse=0.5, fine=0.1):
    """估倾斜角（返回 (角度, 是否本来就直)）：缩到 700px → 二值化 →
    在一组角度上旋转并比较"每行墨迹数的方差"，方差最大者就是摆正的角度。
    纯 PIL+numpy，一次约 60~120 ms（比 magick 探角快 3 倍以上）。"""
    if not HAVE_PIL:
        return None, None
    try:
        im = Image.open(path)
        im.draft("L", (900, 900))
        im = im.convert("L")
        w, h = im.size
        k = 700.0 / max(w, h)
        if k < 1.0:
            im = im.resize((max(1, int(w * k)), max(1, int(h * k))), Image.BILINEAR)
        a = np.asarray(im)
        cut = max(200, min(240, np.percentile(a, 12)))
        bin_im = Image.fromarray(((a <= cut).astype(np.uint8)) * 255)

        def score(ang):
            r = bin_im if ang == 0 else bin_im.rotate(ang, resample=Image.NEAREST, expand=False)
            return float(np.var((np.asarray(r) < 128).sum(axis=1)))

        s0 = score(0.0)
        best_a, best_s = 0.0, s0
        step = coarse
        ang = -lo
        while ang <= lo + 1e-9:
            if abs(ang) > 1e-9:
                sc = score(ang)
                if sc > best_s:
                    best_a, best_s = ang, sc
            ang += step
        # 细化
        for d in (-4, -3, -2, -1, 1, 2, 3, 4):
            cand = best_a + d * fine
            sc = score(cand)
            if sc > best_s:
                best_a, best_s = cand, sc
        straight = s0 >= best_s * 0.98
        return float(best_a), bool(straight)
    except Exception:
        return None, None


def looks_straight(path, margin=0.98):
    """判断"这一页本来就很直"（<≈0.2°）：不需要重编码。

    做法：缩到 800px → 二值化 → 把图像分别旋转 0/±0.5/±1.0/±1.5 度，比较"每行墨迹数的方差"。
    行投影在摆正时最"锐"（方差最大）。0° 的方差已经接近最好，就认定它是直的。
    纯 PIL+numpy，一次 15~20 ms（比再用一次 ImageMagick 探角度快 20 倍）。
    """
    if not HAVE_PIL:
        return None
    try:
        im = Image.open(path)
        im.draft("L", (900, 900))
        im = im.convert("L")
        w, h = im.size
        k = 800.0 / max(w, h)
        if k < 1.0:
            im = im.resize((max(1, int(w * k)), max(1, int(h * k))), Image.BILINEAR)
        a = np.asarray(im)
        thr = np.percentile(a, 12)                 # 取最暗的 12% 当墨迹
        cut = max(200, min(240, thr))
        im2 = Image.fromarray(((a <= cut).astype(np.uint8)) * 255)

        def score(ang):
            r = im2 if ang == 0 else im2.rotate(ang, resample=Image.NEAREST, expand=False)
            return float(np.var((np.asarray(r) < 128).sum(axis=1)))

        s0 = score(0)
        best = max(score(a_) for a_ in (-1.5, -1.0, -0.5, 0.5, 1.0, 1.5))
        return s0 >= best * margin
    except Exception:
        return None


def magick_probe_angle(path):
    """PIL 不可用时的兜底：让 ImageMagick 报一次角度。"""
    try:
        r = subprocess.run([CFG["MAGICK"], path, "-deskew", CFG["DESKEW_THRESHOLD"],
                            "-format", "%[deskew:angle]", "info:"],
                           capture_output=True, text=True, timeout=120)
        t = (r.stdout or "").strip().replace('°', '').replace('deg', '')
        return float(t) if (r.returncode == 0 and t) else None
    except Exception:
        return None


def magick_ppm_stdout(src, bg):
    """magick 纠偏后把 PPM 写到 stdout（不落中间文件）。"""
    cmd = [CFG["MAGICK"], src, "-background", bg, "-gravity", "center"]
    if cfg_bool("DESKEW"):
        cmd += ["-deskew", CFG["DESKEW_THRESHOLD"]]
    cmd += ["-depth", "8", "ppm:-"]
    return subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.PIPE)


def encode_with_jpegli(src, dst, dpi):
    """magick(纠偏) → PPM 管道 → cjpegli → 写 DPI。返回 (编码毫秒, 说明)"""
    if not HAVE_JPEGLI:
        raise RuntimeError("找不到 cjpegli")
    kind, bgc = page_kind(src)
    bg = "white" if bgc is None else "rgb(%d,%d,%d)" % bgc
    q = CFG["JPEGLI_QUALITY"]
    ss = CFG["JPEGLI_SUBSAMPLING"]
    p = CFG["JPEGLI_PROGRESSIVE"]
    p1 = magick_ppm_stdout(src, bg)
    t0 = time.time()
    try:
        p2 = subprocess.run([os.path.join(JPEGLI_BIN, "cjpegli"), "-", dst, "-q", q,
                             "--chroma_subsampling", ss, "-p", p],
                            stdin=p1.stdout, capture_output=True, env=jpegli_env(), timeout=180)
    finally:
        try:
            p1.stdout.close()
        except Exception:
            pass
        p1.wait()
    ms = int((time.time() - t0) * 1000)
    if p1.returncode != 0:
        raise RuntimeError("magick 纠偏失败：" + (p1.stderr.read() or b"").decode("utf-8", "ignore")[:200])
    if p2.returncode != 0:
        raise RuntimeError("cjpegli 失败：" + (p2.stderr or b"").decode("utf-8", "ignore")[:200])
    # 写回 DPI（cjpegli 不写，ImageMagick 会写成 DPCM）
    with open(dst, "rb") as f:
        data = f.read()
    fixed = set_jfif_dpi(data, dpi[0], dpi[1])
    if fixed != data:
        with open(dst, "wb") as f:
            f.write(fixed)
    return ms, "jpegli-q%s-%s-p%s" % (q, ss, p)


def encode_with_magick(src, dst, dpi):
    """ImageMagick 就地纠偏并出 JPEG（旧路径）。"""
    kind, bgc = page_kind(src)
    bg = "white" if bgc is None else "rgb(%d,%d,%d)" % bgc
    cmd = [CFG["MAGICK"], src, "-background", bg, "-gravity", "center"]
    if cfg_bool("DESKEW"):
        cmd += ["-deskew", CFG["DESKEW_THRESHOLD"]]
    cmd += ["-quality", CFG["JPEG_QUALITY"], dst]
    t0 = time.time()
    r = subprocess.run(cmd, capture_output=True, text=True, timeout=180)
    ms = int((time.time() - t0) * 1000)
    if r.returncode != 0:
        raise RuntimeError("magick 失败：" + (r.stderr or "")[:200])
    with open(dst, "rb") as f:
        data = f.read()
    fixed = set_jfif_dpi(data, dpi[0], dpi[1])
    if fixed != data:
        with open(dst, "wb") as f:
            f.write(fixed)
    return ms, "magick-q%s" % CFG["JPEG_QUALITY"]


def encode_with_pillow(src, dst, dpi, angle=None):
    """纯 Pillow 后端：估角 → 旋转（双三次）→ libjpeg-turbo 编码 → 写回 JFIF DPI。"""
    if not HAVE_PIL:
        raise RuntimeError("没有 Pillow")
    t0 = time.time()
    kind, bgc = page_kind(src)
    im = Image.open(src)
    im = im.convert("RGB")
    used = "none"
    if cfg_bool("DESKEW"):
        if angle is None:
            angle, _ = estimate_angle(src)
        if angle is not None and abs(angle) >= cfg_float("SKIP_TINY_ANGLE", 0.2):
            bg = (255, 255, 255) if bgc is None else tuple(int(v) for v in bgc)
            im = im.rotate(angle, resample=Image.BICUBIC, expand=True, fillcolor=bg)
            used = "rot%.2f" % angle
    q = int(cfg_float("PILLOW_QUALITY", 85))
    ss = (CFG.get("PILLOW_SUBSAMPLING") or "444").strip()
    sub = 0 if ss == "444" else (1 if ss in ("422", "440") else 2)
    im.save(dst, "JPEG", quality=q, subsampling=sub, optimize=True, dpi=(dpi[0], dpi[1]))
    with open(dst, "rb") as f:
        data = f.read()
    fixed = set_jfif_dpi(data, dpi[0], dpi[1])
    if fixed != data:
        with open(dst, "wb") as f:
            f.write(fixed)
    return int((time.time() - t0) * 1000), "pillow-q%d-%s" % (q, ss)


def encoder_label():
    """当前实际会用的编码器（healthz 和启动日志都显示这个）"""
    if cfg_bool("JPEGLI") and HAVE_JPEGLI:
        return "jpegli-q%s-%s-p%s" % (CFG["JPEGLI_QUALITY"], CFG["JPEGLI_SUBSAMPLING"], CFG["JPEGLI_PROGRESSIVE"])
    eng = (CFG.get("DESKEW_ENGINE") or "auto").strip().lower()
    if eng == "pillow" or (eng == "auto" and not HAVE_MAGICK):
        return "pillow-q%s-%s" % (CFG.get("PILLOW_QUALITY", "85"), CFG.get("PILLOW_SUBSAMPLING", "444"))
    return "magick-q" + CFG["JPEG_QUALITY"]


def process(raw, dpi_override=None, always=False):
    t_all = time.time()
    res = {"ok": True, "in_bytes": len(raw), "sha256": hashlib.sha256(raw).hexdigest()[:16],
           "ops": [], "image_b64": None}
    size = jpeg_size(raw)
    if size:
        res["w"], res["h"] = size
    dpi = tuple(dpi_override) if dpi_override else read_dpi(raw)
    res["dpi"] = [int(dpi[0]), int(dpi[1])]

    fd, src = tempfile.mkstemp(suffix=(".tif" if raw[:4] in (b"II*\x00", b"MM\x00*") else ".jpg"),
                               prefix="scand-post-in-")
    fd2, dst = tempfile.mkstemp(suffix=".jpg", prefix="scand-post-out-")
    os.close(fd2)
    try:
        with os.fdopen(fd, "wb") as f:
            f.write(raw)

        # 1) 判要不要动（always=1 时强制编码：无损中间件模式下必须拿回一张 JPEG）
        angle = None          # 注意：always=1 / DESKEW=0 时下面这段不会跑，必须先给默认值
        if cfg_bool("DESKEW") and not always:
            kind, _bg = page_kind(src)
            if kind == "photo":
                res["ops"] = ["skip:photo"]
                res["ms"] = int((time.time() - t_all) * 1000)
                return res, None
            angle, straight = estimate_angle(src)
            if straight is None:                      # 没有 Pillow 才退回 magick 探角
                angle = magick_probe_angle(src)
                straight = (angle is not None and abs(angle) < cfg_float("SKIP_TINY_ANGLE", 0.2))
            if angle is not None:
                res["angle"] = round(angle, 3)
            if straight:
                res["ops"] = ["skip:straight"]
                res["ms"] = int((time.time() - t_all) * 1000)
                return res, None

        # 2) 编码
        use_jpegli = cfg_bool("JPEGLI") and HAVE_JPEGLI
        engine = (CFG.get("DESKEW_ENGINE") or "auto").strip().lower()
        use_pillow = (not use_jpegli) and (engine == "pillow" or (engine == "auto" and not HAVE_MAGICK))
        enc_ms = 0
        try:
            if use_jpegli:
                enc_ms, enc = encode_with_jpegli(src, dst, dpi)
            elif use_pillow:
                enc_ms, enc = encode_with_pillow(src, dst, dpi, angle)
            else:
                enc_ms, enc = encode_with_magick(src, dst, dpi)
        except Exception as e:
            # 编码器挂了就退回：pillow → magick → 直接 Pillow
            res["ops"].append("fallback:" + type(e).__name__)
            try:
                enc_ms, enc = encode_with_magick(src, dst, dpi)
            except Exception:
                enc_ms, enc = encode_with_pillow(src, dst, dpi, angle)

        with open(dst, "rb") as f:
            out = f.read()
        out_dpi = read_dpi(out)
        out_size = jpeg_size(out)
        res["ops"].append("encoder:" + enc)
        res["ops"].append("dpi:%dx%d" % (out_dpi[0], out_dpi[1]))
        res["out_bytes"] = len(out)
        if out_size:
            res["w"], res["h"] = out_size
        res["encode_ms"] = enc_ms
        res["out_dpi"] = [int(out_dpi[0]), int(out_dpi[1])]
        res["image_b64"] = base64.b64encode(out).decode("ascii")
        res["ms"] = int((time.time() - t_all) * 1000)
        return res, out
    finally:
        for p in (src, dst):
            try:
                os.unlink(p)
            except Exception:
                pass


def parse_multipart(body, content_type):
    if "boundary=" not in content_type:
        return None
    boundary = content_type.split("boundary=", 1)[1].strip().strip('"').encode()
    for part in body.split(b"--" + boundary):
        if b'name="file"' not in part:
            continue
        j = part.find(b"\r\n\r\n")
        if j < 0:
            continue
        data = part[j + 4:]
        if data.endswith(b"\r\n"):
            data = data[:-2]
        return data
    return None


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    server_version = "scand-post/" + VERSION

    def log_message(self, fmt, *args):
        sys.stderr.write("[%s] %s\n" % (time.strftime("%H:%M:%S"), fmt % args))

    def handle(self):
        try:
            super().handle()
        except (ConnectionResetError, BrokenPipeError):
            pass

    def _json(self, code, obj):
        body = json.dumps(obj, ensure_ascii=False).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("X-Scand-Service", "scand-post/" + VERSION)
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        global REQUESTS
        if self.path.startswith("/healthz"):
            with LOCK:
                REQUESTS += 1
                n = REQUESTS
            self._json(200, {
                "ok": True,
                "service": "scand-post",
                "version": VERSION,
                "host": platform.node(),
                "magick": HAVE_MAGICK,
                "pillow": HAVE_PIL,
                "jpegli": HAVE_JPEGLI,
                "jpegli_bin": JPEGLI_BIN or "",
                "encoder": encoder_label(),
                "deskew": cfg_bool("DESKEW"),
                "deskew_engine": ("jpegli" if (cfg_bool("JPEGLI") and HAVE_JPEGLI)
                                  else ("pillow" if ((CFG.get("DESKEW_ENGINE") or "auto").lower() == "pillow"
                                                     or not HAVE_MAGICK) else "magick")),
                "threshold": CFG["DESKEW_THRESHOLD"],
                "dpi_policy": "按原图写回 JFIF",
                "uptime_s": int(time.time() - START),
                "inflight": INFLIGHT,
                "requests": n,
            })
            return
        self._json(404, {"ok": False, "error": "not found"})

    def do_POST(self):
        global INFLIGHT, REQUESTS
        t0 = time.time()
        if not (self.path.startswith("/v1/deskew") or self.path.startswith("/process")):
            self._json(404, {"ok": False, "error": "not found"})
            return
        n = int(self.headers.get("Content-Length", "0") or "0")
        if n > MAX_MB * 1024 * 1024:
            self._json(413, {"ok": False, "error": "图太大（> %d MB）" % MAX_MB})
            return
        raw = self.rfile.read(n) if n else b""
        ctype = self.headers.get("Content-Type", "")
        if "multipart/form-data" in ctype:
            got = parse_multipart(raw, ctype)
            if got is None:
                self._json(400, {"ok": False, "error": "multipart 里没有 file 字段"})
                return
            raw = got
        if not raw:
            self._json(400, {"ok": False, "error": "空请求体"})
            return
        is_tiff = raw[:4] in (b"II*\x00", b"MM\x00*")
        if jpeg_size(raw) is None and raw[:4] != b"\x89PNG" and not is_tiff:
            self._json(400, {"ok": False, "error": "不是可识别的 JPEG/PNG/TIFF"})
            return

        # 查询串：vol / page / dpi / always（无损中间件模式下用）
        q = {}
        try:
            from urllib.parse import urlparse, parse_qs
            q = {k: v[0] for k, v in parse_qs(urlparse(self.path).query).items()}
        except Exception:
            pass
        dpi_override = None
        try:
            if q.get("dpi"):
                d = int(q["dpi"])
                if d > 0:
                    dpi_override = (d, d)
        except Exception:
            dpi_override = None
        always = str(q.get("always", "0")) in ("1", "true", "yes")

        with LOCK:
            INFLIGHT += 1
            REQUESTS += 1
        try:
            if OUT_DIR:
                try:
                    os.makedirs(OUT_DIR, exist_ok=True)
                    with open(os.path.join(OUT_DIR, "in-%d.jpg" % int(time.time() * 1000)), "wb") as f:
                        f.write(raw)
                except Exception:
                    pass
            res, _ = process(raw, dpi_override, always)
            res["total_ms"] = int((time.time() - t0) * 1000)
            self._json(200 if res.get("ok") else 500, res)
        except Exception:
            traceback.print_exc()
            self._json(500, {"ok": False, "error": "内部错误（细节见服务端日志）"})
        finally:
            with LOCK:
                INFLIGHT -= 1


def main():
    global OUT_DIR, MAX_MB
    ap = argparse.ArgumentParser()
    ap.add_argument("--bind", default=None)
    ap.add_argument("--port", type=int, default=None)
    ap.add_argument("--out", default=None, help="把收到的原始图存这里（排查用）")
    a = ap.parse_args()
    load_settings()
    # 设置读进来之后再重新探测一次：Windows 上 magick 路径跟 macOS 不同，
    # 模块导入时（那时还没读 settings.conf）算出来的结果会是错的。
    global HAVE_MAGICK, HAVE_JPEGLI, JPEGLI_BIN
    HAVE_MAGICK = have_magick()
    JPEGLI_BIN = find_jpegli_bin()
    HAVE_JPEGLI = JPEGLI_BIN is not None
    OUT_DIR = a.out
    MAX_MB = int(cfg_float("MAX_MB", 40))
    bind = a.bind or CFG["BIND"]
    port = a.port or int(cfg_float("PORT", 18080))
    srv = ThreadingHTTPServer((bind, port), Handler)
    srv.daemon_threads = True
    print("scand-post %s 监听 %s:%d" % (VERSION, bind, port), flush=True)
    print("  ImageMagick: %s" % ("有" if HAVE_MAGICK else "没有！（纠偏不可用）"), flush=True)
    print("  jpegli     : %s" % ((JPEGLI_BIN if HAVE_JPEGLI else "无") +
                                 ("（启用：q%s/%s，-p%s）" % (CFG["JPEGLI_QUALITY"], CFG["JPEGLI_SUBSAMPLING"],
                                                               CFG["JPEGLI_PROGRESSIVE"])
                                  if cfg_bool("JPEGLI") else "（未启用）")), flush=True)
    print("  纠偏后端: %s" % (("jpegli" if (cfg_bool("JPEGLI") and HAVE_JPEGLI)
                              else ("pillow" if ((CFG.get("DESKEW_ENGINE") or "auto").lower() == "pillow"
                                                 or not HAVE_MAGICK) else "magick"))), flush=True)
    print("  纠偏阈值 %s / 小角度(<%s°)不重编码 / DPI 按原图写回" %
          (CFG["DESKEW_THRESHOLD"], CFG["SKIP_TINY_ANGLE"]), flush=True)
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        print("收到 Ctrl-C，退出", flush=True)


if __name__ == "__main__":
    main()
