# -*- coding: utf-8 -*-
"""生成一张"更重"的测试页，用来测钩子随文件体积的伸缩（模拟 300dpi 彩色）。"""
import sys
from PIL import Image

src, dst = sys.argv[1], sys.argv[2]
im = Image.open(src)
im = im.resize((im.size[0] * 3 // 2, im.size[1] * 3 // 2), Image.LANCZOS)
im.save(dst, "JPEG", quality=97, dpi=(300, 300))
print("wrote", dst)
