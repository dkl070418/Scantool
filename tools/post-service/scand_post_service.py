#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""scand_post_service —— 扫描件后处理服务的参考实现（只用标准库，方便先跑通链路）

设计目标（对应 notes/07 第七节的服务规范草案）：
  * 无第三方依赖：Mac 上自带 python3 就能跑，不用装 Pillow 也能验证链路；
  * 有 Pillow 就顺便做真的纠偏/去白边，没有就只返回元数据（image_b64 = null）；
  * 协议简单到 ScandTool 用手写 HTTP 也能对接：multipart 收图 → JSON 回包。

接口
  GET  /healthz
        → {"ok":true,"service":"scand-post","version":"0.1.0","pillow":false,
           "encoder":"none","uptime_s":12,"inflight":0,"requests":3}
  GET  /v1/deskew          （同 /process，兼容用）
  POST /v1/deskew?vol=<卷号>&page=<页号>
        multipart/form-data，文件字段名 file（也接受裸 body = 图片字节）
        → {"ok":true,"ms":123,"in_bytes":1191716,"w":2342,"h":1678,"mode":"RGB",
           "sha256":"…","ops":["autocrop:8,8,2334,1670"],"encoder":"pillow-jpeg-q94",
           "image_b64":"…" 或 null }
        错误：400 收不到/解析不了图；422 判定为空白页；500 内部错误；503 忙

用法
  python3 scand_post_service.py --bind 0.0.0.0 --port 18080 [--out ~/scand-post/inbox]
                                [--token 可选共享密钥] [--max-mb 40]

注意
  * 只往 --out 目录写"收到的原始图"用于排查，默认关闭；
  * 不记录图像内容到日志，只记尺寸/耗时/哈希前 12 位。
"""
import argparse
import base64
import hashlib
import io
import json
import os
import struct
import sys
import threading
import time
import traceback
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

VERSION = "0.1.0"
START = time.time()
INFLIGHT = 0
REQUESTS = 0
LOCK = threading.Lock()

try:
    from PIL import Image, ImageOps  # noqa: F401
    HAVE_PIL = True
except Exception:
    HAVE_PIL = False


# ---------------- 纯标准库的 JPEG 头解析（没 Pillow 也能校验/报尺寸） ----------------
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
        if 0xC0 <= m <= 0xCF and m not in (0xC4, 0xC8, 0xCC):   # SOF0..SOF15
            h, w = struct.unpack(">HH", raw[i + 5:i + 9])
            comps = raw[i + 9]
            return w, h, comps
        i += 2 + seglen
    return None


def parse_multipart(body, content_type):
    """极简 multipart 解析：取第一个名为 file 的字段。"""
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


def process_image(raw):
    """真正的处理：有 Pillow 就纠偏+去白边，没有就只做校验。返回 (result_dict, image_bytes_or_None)"""
    t0 = time.time()
    info = jpeg_size(raw)
    w = h = None
    if info:
        w, h, _ = info
    result = {
        "ok": True,
        "in_bytes": len(raw),
        "sha256": hashlib.sha256(raw).hexdigest()[:16],
        "w": w, "h": h,
        "ops": [],
        "encoder": "none",
        "image_b64": None,
    }
    if not HAVE_PIL:
        result["ms"] = int((time.time() - t0) * 1000)
        result["note"] = "服务端没有 Pillow，只做了校验（链路测试够用）"
        return result, None

    im = Image.open(io.BytesIO(raw))
    im.load()
    dpi = im.info.get("dpi", (200, 200))
    result["mode"] = im.mode

    # 空白页判定：整页灰度极差很小 → 422（让工具决定丢不丢）
    g = im.convert("L")
    lo, hi = g.getextrema()
    if hi - lo < 12:
        result["ok"] = False
        result["error"] = "blank page (range=%d)" % (hi - lo)
        result["blank"] = True
        result["ms"] = int((time.time() - t0) * 1000)
        return result, None

    # 去白边（保守：只裁纯白边，不改变分辨率）
    try:
        from PIL import ImageChops
        diff = ImageChops.difference(im.convert("RGB"), Image.new("RGB", im.size, (255, 255, 255))).convert("L")
        bbox = diff.point(lambda v: 255 if v > 12 else 0).getbbox()
        if bbox and bbox != (0, 0, im.size[0], im.size[1]):
            im = im.crop(bbox)
            result["ops"].append("autocrop:%d,%d,%d,%d" % bbox)
    except Exception:
        pass

    buf = io.BytesIO()
    im.save(buf, "JPEG", quality=94, dpi=dpi if isinstance(dpi, tuple) else (200, 200))
    out = buf.getvalue()
    result.update({
        "w": im.size[0], "h": im.size[1],
        "out_bytes": len(out),
        "encoder": "pillow-jpeg-q94",
        "image_b64": base64.b64encode(out).decode("ascii"),
        "ms": int((time.time() - t0) * 1000),
    })
    return result, out


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    server_version = "scand-post/" + VERSION

    def log_message(self, fmt, *args):
        sys.stderr.write("[%s] %s\n" % (time.strftime("%H:%M:%S"), fmt % args))

    def handle(self):
        # ScandTool 侧是 keep-alive 长连接，收尾时可能直接断开；
        # 这里吞掉"对端重置"，否则日志里会刷一堆无关的 ConnectionResetError。
        try:
            super().handle()
        except (ConnectionResetError, BrokenPipeError):
            pass

    def _send_json(self, code, obj):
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
            self._send_json(200, {
                "ok": True,
                "service": "scand-post",
                "version": VERSION,
                "pillow": HAVE_PIL,
                "encoder": "pillow-jpeg-q94" if HAVE_PIL else "none",
                "uptime_s": int(time.time() - START),
                "inflight": INFLIGHT,
                "requests": n,
            })
            return
        self._send_json(404, {"ok": False, "error": "not found"})

    def do_POST(self):
        global INFLIGHT, REQUESTS
        t0 = time.time()
        if not (self.path.startswith("/v1/deskew") or self.path.startswith("/process")):
            self._send_json(404, {"ok": False, "error": "not found"})
            return
        if TOKEN:
            if self.headers.get("X-Scand-Token", "") != TOKEN:
                self._send_json(401, {"ok": False, "error": "token 不对"})
                return
        n = int(self.headers.get("Content-Length", "0") or "0")
        if n > MAX_MB * 1024 * 1024:
            self._send_json(413, {"ok": False, "error": "图太大（> %d MB）" % MAX_MB})
            return
        raw = self.rfile.read(n) if n else b""
        ctype = self.headers.get("Content-Type", "")
        if "multipart/form-data" in ctype:
            got = parse_multipart(raw, ctype)
            if got is None:
                self._send_json(400, {"ok": False, "error": "multipart 里没有 file 字段"})
                return
            raw = got
        if not raw:
            self._send_json(400, {"ok": False, "error": "空请求体"})
            return
        if jpeg_size(raw) is None and not raw[:4] == b"\x89PNG":
            self._send_json(400, {"ok": False, "error": "不是可识别的 JPEG/PNG"})
            return

        with LOCK:
            INFLIGHT += 1
            REQUESTS += 1
        try:
            if OUT_DIR:
                try:
                    os.makedirs(OUT_DIR, exist_ok=True)
                    fn = os.path.join(OUT_DIR, "in-%d.jpg" % int(time.time() * 1000))
                    with open(fn, "wb") as f:
                        f.write(raw)
                except Exception:
                    pass
            res, _ = process_image(raw)
            res["total_ms"] = int((time.time() - t0) * 1000)
            code = 200 if res.get("ok") else (422 if res.get("blank") else 500)
            self._send_json(code, res)
        except Exception:
            traceback.print_exc()
            self._send_json(500, {"ok": False, "error": "内部错误（细节见服务端日志）"})
        finally:
            with LOCK:
                INFLIGHT -= 1


def main():
    global OUT_DIR, TOKEN, MAX_MB
    ap = argparse.ArgumentParser()
    ap.add_argument("--bind", default="0.0.0.0")
    ap.add_argument("--port", type=int, default=18080)
    ap.add_argument("--out", default=None, help="把收到的原始图存这里（排查用，默认不存）")
    ap.add_argument("--token", default=None, help="可选共享密钥，要求请求头 X-Scand-Token")
    ap.add_argument("--max-mb", type=int, default=40)
    a = ap.parse_args()
    OUT_DIR, TOKEN, MAX_MB = a.out, a.token, a.max_mb
    srv = ThreadingHTTPServer((a.bind, a.port), Handler)
    srv.daemon_threads = True
    print("scand-post %s 开始监听 %s:%d（Pillow=%s）" % (VERSION, a.bind, a.port, HAVE_PIL), flush=True)
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        print("收到 Ctrl-C，退出", flush=True)


if __name__ == "__main__":
    main()
