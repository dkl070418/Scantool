# -*- coding: utf-8 -*-
"""链路自检：从 Windows 这边打 Mac 上的后处理服务，验证"收图→纠偏→回图"整条链。

    python test_link.py --url http://192.168.1.202:18080/v1/deskew --file <一页真实扫描件>

检查项：
  1. GET /healthz 通不通、版本/ImageMagick 有没有；
  2. 正页（0°）→ 服务应回 skip:straight 且**不重编码**（image_b64 为 null）；
  3. 人为旋转 3° 的页 → 服务应报出角度、回传纠偏后的图；
  4. 把回传图再送一次 → 应变成 skip:straight（说明真的被掰正了）。
"""
import argparse
import base64
import io
import json
import os
import sys
import time
import urllib.request
import uuid

from PIL import Image


def http_json(url, data=None, headers=None, timeout=120):
    req = urllib.request.Request(url, data=data, headers=headers or {})
    t0 = time.time()
    with urllib.request.urlopen(req, timeout=timeout) as r:
        body = json.loads(r.read().decode("utf-8"))
    body["_roundtrip_ms"] = int((time.time() - t0) * 1000)
    return body


def post_page(url, path, vol="test", page=1):
    boundary = "----scand" + uuid.uuid4().hex
    with open(path, "rb") as f:
        raw = f.read()
    name = os.path.basename(path)
    body = b"".join([
        ("--%s\r\n" % boundary).encode(),
        ('Content-Disposition: form-data; name="file"; filename="%s"\r\n' % name).encode(),
        b"Content-Type: image/jpeg\r\n\r\n", raw, b"\r\n",
        ("--%s--\r\n" % boundary).encode(),
    ])
    u = "%s?vol=%s&page=%s" % (url, vol, page)
    return http_json(u, body, {"Content-Type": "multipart/form-data; boundary=" + boundary})


def brief(d):
    return {k: v for k, v in d.items() if k != "image_b64"}


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--url", default="http://192.168.1.202:18080/v1/deskew")
    ap.add_argument("--file", required=True)
    ap.add_argument("--work", default=os.environ.get("TEMP", "."))
    a = ap.parse_args()
    base = a.url.split("/v1/")[0]

    print("== 1) healthz ==")
    h = http_json(base + "/healthz")
    print("  ", json.dumps(brief(h), ensure_ascii=False))

    print("== 2) 正页（期望 skip:straight、不回图） ==")
    r1 = post_page(a.url, a.file, page=1)
    print("  ", json.dumps(brief(r1), ensure_ascii=False))
    straight_ok = "skip:straight" in (r1.get("ops") or []) and not r1.get("image_b64")

    print("== 3) 旋转 3° 的页（期望报角度并回图） ==")
    rot = os.path.join(a.work, "rotated-3deg.jpg")
    im = Image.open(a.file)
    dpi = im.info.get("dpi", (200, 200))
    im = im.convert("RGB").rotate(3.0, resample=Image.BICUBIC, expand=True, fillcolor=(255, 255, 255))
    im.save(rot, "JPEG", quality=94, dpi=dpi)
    r2 = post_page(a.url, rot, page=2)
    print("  ", json.dumps(brief(r2), ensure_ascii=False))
    got_angle = r2.get("angle")
    has_img = bool(r2.get("image_b64"))
    out = os.path.join(a.work, "deskewed.jpg")
    if has_img:
        with open(out, "wb") as f:
            f.write(base64.b64decode(r2["image_b64"]))
        print("   回传图已存:", out, os.path.getsize(out), "字节")

    print("== 4) 把回传图再送一次（期望变成 skip:straight） ==")
    fixed_ok = False
    if has_img:
        r3 = post_page(a.url, out, page=3)
        print("  ", json.dumps(brief(r3), ensure_ascii=False))
        fixed_ok = "skip:straight" in (r3.get("ops") or [])

    print("\n结论：")
    print("  正页不重编码        :", "PASS" if straight_ok else "FAIL")
    print("  倾斜页被检出并纠偏  :", "PASS" if (has_img and got_angle is not None) else "FAIL",
          "(angle=%s)" % got_angle)
    print("  纠偏后复检为直页    :", "PASS" if fixed_ok else "FAIL")
    ok = straight_ok and has_img and got_angle is not None and fixed_ok
    print("  总体                :", "PASS" if ok else "FAIL")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
