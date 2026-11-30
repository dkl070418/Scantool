# -*- coding: utf-8 -*-
"""给 32 位 PE 打上 / 去掉 LARGE_ADDRESS_AWARE 标记（DllCharacteristics bit 0x20）。

用法：
    python set-laa.py <exe> [--off]
说明：
    csc 没有 /largeaddressaware 开关（那是 link.exe 的），所以只能直接改 PE 头。
    打开后，32 位进程在 64 位 Windows 上可用地址空间从 2 GB 变成 4 GB，
    对「内存缓冲」这种大块托管内存的场景很关键。
"""
import struct
import sys


def patch(path, enable=True):
    with open(path, "rb") as f:
        data = bytearray(f.read())
    if data[:2] != b"MZ":
        raise SystemExit("不是 PE 文件：" + path)
    e_lfanew = struct.unpack("<I", data[0x3C:0x40])[0]
    if data[e_lfanew:e_lfanew + 4] != b"PE\0\0":
        raise SystemExit("PE 签名不对：" + path)
    machine = struct.unpack("<H", data[e_lfanew + 4:e_lfanew + 6])[0]
    opt = e_lfanew + 24
    magic = struct.unpack("<H", data[opt:opt + 2])[0]
    if magic not in (0x10B, 0x20B):
        raise SystemExit("未知可选头：" + hex(magic))
    dllchar_off = opt + (70 if magic == 0x10B else 70)   # PE32/PE32+ 的 DllCharacteristics 都在 +70
    val = struct.unpack("<H", data[dllchar_off:dllchar_off + 2])[0]
    old = bool(val & 0x20)
    if enable:
        val |= 0x20
    else:
        val &= ~0x20
    data[dllchar_off:dllchar_off + 2] = struct.pack("<H", val)
    with open(path, "wb") as f:
        f.write(data)
    return machine, old, bool(val & 0x20)


if __name__ == "__main__":
    if len(sys.argv) < 2:
        raise SystemExit(__doc__)
    p = sys.argv[1]
    on = not (len(sys.argv) > 2 and sys.argv[2] == "--off")
    machine, old, new = patch(p, on)
    name = {0x14C: "x86", 0x8664: "x64", 0xAA64: "arm64"}.get(machine, hex(machine))
    print("%s (%s)：LAA %s → %s" % (p, name, old, new))
