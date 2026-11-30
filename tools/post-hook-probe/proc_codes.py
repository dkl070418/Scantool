# -*- coding: utf-8 -*-
"""协议边界测试：按 --mode 返回约定的退出码，验证 ScandTool 侧的三种处理分支。

    python proc_codes.py --mode drop  ...  → exit 10（丢弃本页）
    python proc_codes.py --mode keep  ...  → exit 20（保持原样）
    python proc_codes.py --mode fail  ...  → exit 3 （失败，带错误输出）
"""
import argparse, os, sys, time

ap = argparse.ArgumentParser()
ap.add_argument("--in", dest="src", required=True)
ap.add_argument("--out", dest="dst", required=True)
ap.add_argument("--vol", default="")
ap.add_argument("--page", default="")
ap.add_argument("--mode", default="drop")
a = ap.parse_args()

if a.mode == "slow":
    sys.stderr.write("模拟：服务卡住 5 秒\n")
    time.sleep(5)
    sys.exit(0)

if a.mode == "drop":
    sys.stderr.write("模拟：判定为空白页，丢弃\n")
    sys.exit(10)
if a.mode == "keep":
    sys.stderr.write("模拟：不需要处理，保留原图\n")
    sys.exit(20)
sys.stderr.write("模拟：服务连不上 127.0.0.1:18080 (ConnectionRefused)\n")
sys.exit(3)
