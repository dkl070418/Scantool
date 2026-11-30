# -*- coding: utf-8 -*-
"""客户端侧：模拟 ScandTool 把一张图交给"图像处理服务"，把结果落盘。

用法：
    python client_test.py --file <输入图> [--url http://127.0.0.1:18080/process]
                          [--out <输出图>] [--vol 1801230] [--page 1] [--repeat 1]
"""
import argparse, base64, json, os, time, urllib.request, uuid


def post_file(url, path, vol, page, timeout=60):
    boundary = "----scandtool" + uuid.uuid4().hex
    with open(path, "rb") as f:
        data = f.read()
    name = os.path.basename(path)
    body = b"".join([
        ("--%s\r\n" % boundary).encode(),
        ('Content-Disposition: form-data; name="file"; filename="%s"\r\n' % name).encode(),
        b"Content-Type: image/jpeg\r\n\r\n", data, b"\r\n",
        ("--%s--\r\n" % boundary).encode(),
    ])
    req = urllib.request.Request(
        "%s?vol=%s&page=%s" % (url, vol, page),
        data=body,
        headers={"Content-Type": "multipart/form-data; boundary=" + boundary},
    )
    t0 = time.time()
    with urllib.request.urlopen(req, timeout=timeout) as r:
        res = json.loads(r.read().decode("utf-8"))
    res["roundtrip_ms"] = int((time.time() - t0) * 1000)
    return res


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--file", required=True)
    ap.add_argument("--url", default="http://127.0.0.1:18080/process")
    ap.add_argument("--out", default=None)
    ap.add_argument("--vol", default="probe")
    ap.add_argument("--page", default="1")
    ap.add_argument("--repeat", type=int, default=1)
    a = ap.parse_args()
    for i in range(a.repeat):
        r = post_file(a.url, a.file, a.vol, a.page)
        brief = {k: v for k, v in r.items() if k != "image_b64"}
        print("[%d] %s" % (i + 1, json.dumps(brief, ensure_ascii=False)))
        if a.out and r.get("image_b64"):
            with open(a.out, "wb") as f:
                f.write(base64.b64decode(r["image_b64"]))
            print("     saved ->", a.out, os.path.getsize(a.out), "bytes")


if __name__ == "__main__":
    main()
