# -*- coding: utf-8 -*-
"""在 SMX-3 上诊断 Pillow / numpy 能否从 .\libs 导入"""
import os
import sys
import traceback

HERE = os.path.dirname(os.path.abspath(__file__))
LIBS = os.path.join(HERE, "libs")
print("HERE:", HERE)
print("LIBS:", LIBS, "exists:", os.path.isdir(LIBS))
if os.path.isdir(LIBS):
    sys.path.insert(0, LIBS)
for m in ("PIL", "PIL.Image", "numpy"):
    try:
        mod = __import__(m, fromlist=["*"])
        print("%-12s OK  %s" % (m, getattr(mod, "__version__", "")))
    except Exception:
        print("%-12s FAIL" % m)
        traceback.print_exc()

try:
    import scand_post_service as svc
    print("service module: HAVE_PIL=%s HAVE_MAGICK=%s" % (svc.HAVE_PIL, svc.HAVE_MAGICK))
except Exception:
    traceback.print_exc()
