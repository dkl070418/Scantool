# -*- coding: utf-8 -*-
"""纠偏服务端的成本估算：在本机（i5-6400，偏弱）跑一遍"典型纠偏"流程，分段计时。

流程：解码 → 灰度/二值化取前景 → minAreaRect 估角度 → warpAffine 纠偏 → 存 JPEG
（这是最小可行版本；真正的服务可以换成 Hough / 投影法 / 深度学习去扭曲）
"""
import argparse, os, time

import cv2
import numpy as np


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("src")
    ap.add_argument("--out", default=None)
    a = ap.parse_args()

    t = {}
    t0 = time.time()
    img = cv2.imdecode(np.fromfile(a.src, dtype=np.uint8), cv2.IMREAD_COLOR)
    t["解码"] = (time.time() - t0) * 1000

    t0 = time.time()
    gray = cv2.cvtColor(img, cv2.COLOR_BGR2GRAY)
    # 反相 + 阈值：把纸上的字当成前景（纸是白、字是黑）
    _, bw = cv2.threshold(gray, 0, 255, cv2.THRESH_BINARY_INV + cv2.THRESH_OTSU)
    ys, xs = np.nonzero(bw)
    t["二值化/前景"] = (time.time() - t0) * 1000

    t0 = time.time()
    if len(xs) > 100:
        pts = np.column_stack([xs, ys]).astype(np.int32)
        angle = cv2.minAreaRect(pts)[-1]
        if angle > 45:
            angle -= 90
        elif angle < -45:
            angle += 90
    else:
        angle = 0.0
    t["估角"] = (time.time() - t0) * 1000

    t0 = time.time()
    h, w = img.shape[:2]
    M = cv2.getRotationMatrix2D((w / 2.0, h / 2.0), angle, 1.0)
    out = cv2.warpAffine(img, M, (w, h), flags=cv2.INTER_CUBIC, borderMode=cv2.BORDER_REPLICATE)
    t["旋转(重采样)"] = (time.time() - t0) * 1000

    t0 = time.time()
    ok, buf = cv2.imencode(".jpg", out, [int(cv2.IMWRITE_JPEG_QUALITY), 94])
    t["JPEG 编码 q94"] = (time.time() - t0) * 1000
    if a.out:
        with open(a.out, "wb") as f:
            f.write(buf.tobytes())

    t0 = time.time()
    png = cv2.imencode(".png", out, [int(cv2.IMWRITE_PNG_COMPRESSION), 6])[1]
    t["PNG 编码(无损)"] = (time.time() - t0) * 1000

    print("估计角度 %.2f°" % angle)
    for k, v in t.items():
        print("  %-16s %7.1f ms" % (k, v))
    print("  合计             %7.1f ms" % sum(t.values()))
    print("  JPEG 大小 %d B / PNG(无损) %d B" % (len(buf), len(png)))


if __name__ == "__main__":
    main()
