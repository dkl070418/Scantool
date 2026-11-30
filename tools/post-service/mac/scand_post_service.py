#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""扫描件后处理服务（Mac 端常驻，被 ScandTool 的「图像后处理」调用）

算法跟 ~/Documents/mac.py 完全一致（同为 ImageMagick -deskew 40%、quality 85、
照片页跳过、蓝图用底色补边），区别只是把"批量拖文件夹"换成"HTTP 一页一页处理"，
这样 ScandTool 扫完一页就能送过来，而不是等整批扫完再跑 mac.py。

启动：双击"启动服务.command"，或者  python3 scand_post_service.py
停止：双击"停止服务.command"，或者 pkill -f scand_post_service.py

接口（跟 ScandTool 端约定，见 README.txt）
  GET  /healthz
  POST /v1/deskew?vol=<卷号>&page=<页号>   multipart，字段名 file
"""
import argparse
import base64
import hashlib
import io
import json
import os
import struct
import subprocess
import sys
import tempfile
import threading
import time
import traceback
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

# ========================= 配置区（跟 ~/Documents/mac.py 对齐） =========================
MAGICK_PATH = "/opt/homebrew/bin/magick"
ENABLE_DESKEW = True
DESKEW_THRESHOLD = "40%"
JPEG_QUALITY = "85"
LARGE_ANGLE_WARN = 2.0          # 超过这个角度在日志里告警（仍然纠偏）
PHOTO_COLORFUL_FRAC = 0.05      # 彩色占比超此值判为照片页 → 跳过纠偏
SKIP_TINY_ANGLE = 0.2           # 角度小于此值视为不倾斜，不重编码（省一次有损；mac.py 里是 0.005，
                                # 但边扫边处理每页都跑一遍，0.15° 这种扫描器自带的微倾不值得再压一代）
ENABLE_BLANK_CHECK = False      # 空白页判定（默认关，交给 ScandTool 自己的"跳过空白页"）
# =====================================================================================

VERSION = "0.2.0"
START = time.time()
INFLIGHT = 0
REQUESTS = 0
LOCK = threading.Lock()
OUT_DIR = None
MAX_MB = 40

try:
    from PIL import Image
    import numpy as np
    HAVE_PIL = True
except Exception:
    HAVE_PIL = False


def have_magick():
    try:
        r = subprocess.run([MAGICK_PATH, "-version"], capture_output=True, text=True, timeout=10)
        return r.returncode == 0
    except Exception:
        return False


HAVE_MAGICK = have_magick()


def magick_version():
    try:
        r = subprocess.run([MAGICK_PATH, "-version"], capture_output=True, text=True, timeout=10)
        return (r.stdout or "").splitlines()[0].strip()
    except Exception:
        return ""


# ---------------- JPEG 头解析（不依赖 Pillow 也能报尺寸） ----------------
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
        seglen = struct.unpack(">H", raw[i + 2:i + 4])[0]
        if 0xC0 <= m <= 0xCF and m not in (0xC4, 0xC8, 0xCC):
            h, w = struct.unpack(">HH", raw[i + 5:i + 9])
            return w, h
        i += 2 + seglen
    return None


def page_kind(path):
    """照片页/蓝图页判定，逻辑同 mac.py 的 _page_kind。"""
    if not HAVE_PIL:
        return "text", None
    try:
        im = Image.open(path)
        im.draft("RGB", (800, 800))      # 判照片/蓝图只需要缩略图，别按满分辨率解码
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
        if colorful > PHOTO_COLORFUL_FRAC:
            return "photo", None
        return "text", None
    except Exception:
        return "text", None


def probe_angle(path):
    """用 ImageMagick 探角度（跟 mac.py 一样读 %[deskew:angle]）。"""
    try:
        r = subprocess.run([MAGICK_PATH, path, "-deskew", DESKEW_THRESHOLD,
                            "-format", "%[deskew:angle]", "info:"],
                           capture_output=True, text=True, timeout=120)
        t = (r.stdout or "").strip().replace('°', '').replace('deg', '')
        return float(t) if (r.returncode == 0 and t) else None
    except Exception:
        return None


def quick_angle(path):
    """快速估倾斜角（约 30~60 ms）：缩到 1200px 内 → Otsu 反相 → 前景最小外接矩形。
    只用来判断"要不要动 ImageMagick"；真要纠偏仍由 magick -deskew 负责。
    估不准（前景太少/太散）时返回 None，交给 magick 决定。"""
    if not HAVE_PIL:
        return None
    try:
        import cv2
    except Exception:
        return None
    try:
        im = Image.open(path)
        im.draft("L", (1200, 1200))          # 让 JPEG 解码器直接按 1/8 之类出图，省 10 倍解码时间
        im = im.convert("L")
        w, h = im.size
        scale = 1200.0 / max(w, h)
        if scale < 1.0:
            im = im.resize((max(1, int(w * scale)), max(1, int(h * scale))), Image.BILINEAR)
        g = np.asarray(im)
        _, bw = cv2.threshold(g, 0, 255, cv2.THRESH_BINARY_INV + cv2.THRESH_OTSU)
        ys, xs = np.nonzero(bw)
        if len(xs) < 200:
            return None
        if len(xs) > 40000:                   # minAreaRect 对百万点很慢，抽稀到 4 万点足够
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


def deskew_file(path):
    """就地纠偏（跟 mac.py 的 deskew_image 同一条命令）。返回 (ok, angle, ops, err)"""
    ops = []
    if not ENABLE_DESKEW:
        return True, 0.0, ["deskew-off"], ""
    if not HAVE_MAGICK:
        return False, None, [], "服务端没有 ImageMagick（%s）" % MAGICK_PATH

    kind, bg = page_kind(path)
    if kind == "photo":
        return True, 0.0, ["skip:photo"], ""

    # 先用便宜的方法估一下：本来就很直就别再压一代（扫一页 857 ms，一次 magick 要 0.5~1 s）
    fast = quick_angle(path)
    if fast is not None and abs(fast) < SKIP_TINY_ANGLE:
        return True, round(fast, 3), ["skip:straight"], ""

    angle = probe_angle(path)
    if angle is not None and abs(angle) < SKIP_TINY_ANGLE:
        return True, angle, ["skip:straight"], ""
    if angle is not None:
        ops.append("angle:%.2f" % angle)
        if abs(angle) >= LARGE_ANGLE_WARN:
            ops.append("warn:large-angle")
    else:
        ops.append("angle:unknown")

    bgstr = "white" if bg is None else "rgb(%d,%d,%d)" % bg
    if kind == "blueprint":
        ops.append("bg:blueprint")
    cmd = [MAGICK_PATH, path,
           "-background", bgstr,
           "-deskew", DESKEW_THRESHOLD,
           "-gravity", "center",
           "-quality", JPEG_QUALITY,
           path]
    r = subprocess.run(cmd, capture_output=True, text=True, timeout=180)
    if r.returncode != 0:
        return False, angle, ops, (r.stderr or "").strip()[:300]
    ops.append("encoder:magick-jpeg-q" + JPEG_QUALITY)
    return True, angle, ops, ""


def process(raw):
    """收图 → 纠偏 → 回图。返回 (result_dict, image_bytes_or_None)"""
    t0 = time.time()
    res = {"ok": True, "in_bytes": len(raw),
           "sha256": hashlib.sha256(raw).hexdigest()[:16],
           "ops": [], "image_b64": None}
    size = jpeg_size(raw)
    if size:
        res["w"], res["h"] = size

    fd, tmp = tempfile.mkstemp(suffix=".jpg", prefix="scand-post-")
    try:
        with os.fdopen(fd, "wb") as f:
            f.write(raw)
        ok, angle, ops, err = deskew_file(tmp)
        res["ops"] = ops
        if angle is not None:
            res["angle"] = round(angle, 3)
        if not ok:
            res["ok"] = False
            res["error"] = err or "纠偏失败"
            res["ms"] = int((time.time() - t0) * 1000)
            return res, None
        with open(tmp, "rb") as f:
            out = f.read()
        if out != raw:
            size2 = jpeg_size(out)
            if size2:
                res["w"], res["h"] = size2
            res["image_b64"] = base64.b64encode(out).decode("ascii")
            res["out_bytes"] = len(out)
        res["ms"] = int((time.time() - t0) * 1000)
        return res, (out if out != raw else None)
    finally:
        try:
            os.unlink(tmp)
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
                "host": os.uname().nodename,
                "magick": HAVE_MAGICK,
                "magick_version": magick_version(),
                "pillow": HAVE_PIL,
                "deskew": ENABLE_DESKEW,
                "threshold": DESKEW_THRESHOLD,
                "jpeg_quality": JPEG_QUALITY,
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
        if jpeg_size(raw) is None and raw[:4] != b"\x89PNG":
            self._json(400, {"ok": False, "error": "不是可识别的 JPEG/PNG"})
            return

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
            res, _ = process(raw)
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
    ap.add_argument("--bind", default="0.0.0.0")
    ap.add_argument("--port", type=int, default=18080)
    ap.add_argument("--out", default=None, help="把收到的原始图存这里（排查用）")
    ap.add_argument("--max-mb", type=int, default=40)
    a = ap.parse_args()
    OUT_DIR, MAX_MB = a.out, a.max_mb
    srv = ThreadingHTTPServer((a.bind, a.port), Handler)
    srv.daemon_threads = True
    print("scand-post %s 监听 %s:%d" % (VERSION, a.bind, a.port), flush=True)
    print("  ImageMagick: %s" % ("有 → " + magick_version() if HAVE_MAGICK else "没有！纠偏不可用"))
    print("  关键参数: 阈值 %s / JPEG 质量 %s / 照片页跳过 / 小角度(<%.3f°)不重编码"
          % (DESKEW_THRESHOLD, JPEG_QUALITY, SKIP_TINY_ANGLE), flush=True)
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        print("收到 Ctrl-C，退出", flush=True)


if __name__ == "__main__":
    main()
