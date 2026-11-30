# -*- coding: utf-8 -*-
"""SMX-3 环境探测：Python / Pillow / numpy / ImageMagick / 端口 / 目录"""
import os, socket, subprocess, sys

print("python:", sys.version.replace("\n", " "))
print("exe  :", sys.executable)
ok = True
for m in ("PIL", "numpy"):
    try:
        mod = __import__(m)
        print("%-6s %s" % (m, getattr(mod, "__version__", "?")))
    except Exception as e:
        ok = False
        print("%-6s 缺失：%s" % (m, e))

magick = r"C:\Program Files\ImageMagick-7.1.2-Q16-HDRI\magick.exe"
print("magick 存在:", os.path.exists(magick))
if os.path.exists(magick):
    r = subprocess.run([magick, "-version"], capture_output=True, text=True)
    print("  ", (r.stdout or "").splitlines()[0] if r.stdout else r.stderr[:100])

s = socket.socket()
try:
    s.bind(("0.0.0.0", 18080))
    s.listen(1)
    print("端口 18080: 可用")
finally:
    s.close()

print("当前目录:", os.getcwd())
print("C:\\Users\\Admin 可写:", os.access(r"C:\Users\Admin", os.W_OK))
