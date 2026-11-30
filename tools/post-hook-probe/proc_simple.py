# -*- coding: utf-8 -*-
"""exec 型钩子示例：ScandTool 直接拉起本脚本，约定协议见下。

协议（v1）：
    python proc_simple.py --in "<输入.jpg>" --out "<输出.jpg>" [--vol V --page N]
退出码：
    0   成功，输出文件已写好 → 用输出图归档
    10  本页应当丢弃（空白页/重复页）→ 不归档
    20  本页保持原样（脚本自愿跳过）→ 用原图归档
    其它 失败 → 按配置的 OnError 策略处理

这里演示一个保守的、肉眼可验证的处理：灰度化 + 轻微去噪（不改变尺寸和分辨率）。
"""
import argparse, os, sys, time

from PIL import Image, ImageFilter


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--in", dest="src", required=True)
    ap.add_argument("--out", dest="dst", required=True)
    ap.add_argument("--vol", default="")
    ap.add_argument("--page", default="")
    a = ap.parse_args()

    t0 = time.time()
    im = Image.open(a.src)
    dpi = im.info.get("dpi", (200, 200))
    im = im.convert("L").filter(ImageFilter.MedianFilter(3))
    im.save(a.dst, "JPEG", quality=90, dpi=dpi)
    sys.stderr.write("proc_simple: %s -> %s  %.0f ms\n" % (
        os.path.basename(a.src), os.path.basename(a.dst), (time.time() - t0) * 1000))
    return 0


if __name__ == "__main__":
    sys.exit(main())
