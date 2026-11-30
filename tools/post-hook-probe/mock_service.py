# -*- coding: utf-8 -*-
"""模拟"图像处理服务"——用来验证 ScandTool 后处理钩子的可行性。

协议（先用最简单的）：
    POST http://127.0.0.1:18080/process?vol=1801230&page=3
    multipart/form-data，文件字段名 file
    响应：
        {
          "ok": true,
          "ms": 123,                 # 服务侧处理耗时
          "w": 1675, "h": 2336,      # 处理后尺寸
          "dpi": [200, 200],
          "ops": ["autocrop:12,8,1651,2320"],
          "image_b64": "..."         # 处理后的 JPEG（base64），可为 null
        }

启动：
    python mock_service.py --port 18080 [--out D:\\tmp\\out]
"""
import argparse, base64, io, json, os, sys, time, traceback
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

from PIL import Image

OUT = None


def process(raw):
    """真正的"图像处理"：这里只做一个可验证的保守操作——去白边，尺寸/分辨率可核对。"""
    t0 = time.time()
    im = Image.open(io.BytesIO(raw))
    im.load()
    dpi = im.info.get("dpi", (200, 200))
    ops = []

    g = im.convert("L")
    w, h = g.size            # PIL 的 size 是 (宽, 高)
    px = g.load()
    stepx = max(1, w // 200)
    stepy = max(1, h // 200)
    xs = list(range(0, w, stepx))
    ys = list(range(0, h, stepy))

    def row_blank(y, th=250, ratio=0.985):
        n = 0
        for x in xs:
            if px[x, y] >= th:
                n += 1
        return n >= ratio * len(xs)

    def col_blank(x, th=250, ratio=0.985):
        n = 0
        for y in ys:
            if px[x, y] >= th:
                n += 1
        return n >= ratio * len(ys)

    top = 0
    while top < h // 4 and row_blank(top):
        top += 1
    bot = h - 1
    while bot > h * 3 // 4 and row_blank(bot):
        bot -= 1
    left = 0
    while left < w // 4 and col_blank(left):
        left += 1
    right = w - 1
    while right > w * 3 // 4 and col_blank(right):
        right -= 1

    box = (left, top, right + 1, bot + 1)
    if box != (0, 0, w, h):
        im = im.crop(box)
        ops.append("autocrop:%d,%d,%d,%d" % box)

    buf = io.BytesIO()
    im.save(buf, "JPEG", quality=90, dpi=dpi)
    data = buf.getvalue()
    return {
        "ok": True,
        "ms": int((time.time() - t0) * 1000),
        "w": im.size[0], "h": im.size[1],
        "dpi": [int(dpi[0]), int(dpi[1])],
        "ops": ops,
        "image_b64": base64.b64encode(data).decode("ascii"),
    }


class H(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, fmt, *a):
        sys.stderr.write("[svc] " + (fmt % a) + "\n")

    def do_GET(self):
        body = b'{"ok":true,"service":"mock-image-processor","version":1}'
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_POST(self):
        t0 = time.time()
        if not self.path.startswith("/process"):
            self.send_error(404)
            return
        ctype = self.headers.get("Content-Type", "")
        n = int(self.headers.get("Content-Length", "0"))
        raw = self.rfile.read(n)
        file_bytes = None
        if "multipart/form-data" in ctype:
            boundary = ctype.split("boundary=")[-1].strip('"').encode()
            for part in raw.split(b"--" + boundary):
                if b'name="file"' in part:
                    i = part.find(b"\r\n\r\n")
                    if i > 0:
                        file_bytes = part[i + 4:]
                        if file_bytes.endswith(b"\r\n"):
                            file_bytes = file_bytes[:-2]
                    break
        else:
            file_bytes = raw
        if not file_bytes:
            self.send_error(400, "no file")
            return
        try:
            res = process(file_bytes)
        except Exception as ex:
            traceback.print_exc()
            res = {"ok": False, "error": repr(ex)}
        if OUT and res.get("image_b64"):
            os.makedirs(OUT, exist_ok=True)
            with open(os.path.join(OUT, "out-%d.jpg" % int(time.time() * 1000)), "wb") as f:
                f.write(base64.b64decode(res["image_b64"]))
        res["total_ms"] = int((time.time() - t0) * 1000)
        res["in_bytes"] = len(file_bytes)
        body = json.dumps(res).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)


def main():
    global OUT
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, default=18080)
    ap.add_argument("--out", default=None)
    a = ap.parse_args()
    OUT = a.out
    srv = ThreadingHTTPServer(("127.0.0.1", a.port), H)
    print("listening on 127.0.0.1:%d" % a.port, flush=True)
    srv.serve_forever()


if __name__ == "__main__":
    main()
