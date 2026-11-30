# post-service —— 扫描件后处理服务的参考实现（0.1.0）

给"另一台机（Mac）"用的最小可用服务：**只用 Python 标准库**就能跑通链路；机器上装了 Pillow 就顺便做真实的去白边/纠偏。
ScandTool 侧只要按 `notes\07-JPEG编码器与服务端编码.md` 第七节的协议对接即可，不需要任何 SDK。

## 一、协议（这就是 ScandTool 要实现的"规范"）

```
GET  /healthz
     → 200 {"ok":true,"service":"scand-post","version":"0.1.0",
            "pillow":true,"encoder":"pillow-jpeg-q94",
            "uptime_s":12,"inflight":0,"requests":7}

POST /v1/deskew?vol=<7位卷号>&page=<页号>
     Content-Type: multipart/form-data，文件字段名 file（也接受裸 body = 图片字节）
     可选请求头 X-Scand-Token: <共享密钥>（服务端用 --token 启动时才校验）
     → 200 {"ok":true,"in_bytes":1191716,"out_bytes":1173484,
            "sha256":"53a20fc250d41b46","w":2326,"h":1662,"mode":"RGB",
            "ops":["autocrop:8,8,2334,1670"],
            "encoder":"pillow-jpeg-q94","ms":91,"total_ms":114,
            "image_b64":"<处理后 JPEG 的 base64>"}      ← 没装 Pillow 时为 null
     → 400 收不到图 / 不是 JPEG-PNG
     → 413 超过 --max-mb
     → 422 判定为空白页（"blank":true），由工具决定丢不丢
     → 500 服务端异常
```

设计取向（照着 ScandTool 的约束来定的）：

- **回包是 JSON**，图放 `image_b64`。工具端只有 .NET 4.0，手写 multipart + 取 JSON 字段已经实测够用；
- **`image_b64` 为 null 表示"只回元数据、不改图"**，工具据此决定是否覆盖；
- **不做状态、不存客户图**（`--out` 只是排查用的开关，默认关）；
- 端口固定、只监听内网；生产上建议绑 `127.0.0.1` + SSH 隧道（见第四节），完全不开放入站端口。

## 二、在 Mac 上部署 / 启动 / 停止

```bash
# 1) 拷过去（从 Windows）
scp tools/post-service/scand_post_service.py dengkailin@192.168.1.202:~/scand-post/

# 2) 启动（后台常驻，日志在同目录）
cd ~/scand-post
nohup python3 scand_post_service.py --bind 0.0.0.0 --port 18080 \
      --out "$HOME/scand-post/inbox" >> "$HOME/scand-post/service.log" 2>&1 &

# 3) 自检
curl -s http://127.0.0.1:18080/healthz

# 4) 停止
pkill -f scand_post_service.py
```

本机（Mac）实测环境：macOS 27.2.1 / Apple M4 / 10 核 / 16 GB / Python 3.9.6 / Pillow 11.2.1 / 防火墙关闭。

> 想开机自启就写一个 `~/Library/LaunchAgents/com.scand.post.plist`（KeepAlive=true），
> 这属于部署细节，等正式版规范定了再补。

## 三、从 Windows 侧验证链路

```powershell
# 健康检查
curl.exe -s http://192.168.1.202:18080/healthz

# 传一页真实扫描件，看回包
curl.exe -s -F "file=@E:\扫描专区\1801230\1801230-154.jpg;type=image/jpeg" `
        "http://192.168.1.202:18080/v1/deskew?vol=1801230&page=154"

# 用和 ScandTool 同一套 C# 代码路径验证（tools\post-hook-probe）
.\tools\post-hook-probe\HookProbe.exe --mode http --in D:\tmp\x\in --out D:\tmp\x\out `
    --url http://192.168.1.202:18080/v1/deskew --vol 1801230 --startpage 400
```

## 四、SSH 隧道（不想开放入站端口时）

```powershell
# Windows 上开一条隧道：本地 18081 → Mac 的 127.0.0.1:18080
ssh -N -L 18081:127.0.0.1:18080 dengkailin@192.168.1.202
# 服务端改成只绑本机：--bind 127.0.0.1
# ScandTool 里就把地址填 http://127.0.0.1:18081/v1/deskew
```

## 五、实测数据（2026-11-30，本机 → Mac，千兆内网）

| 场景 | 结果 |
|---|---|
| `/healthz` 往返 | 629 ms（首次含 ARP/TCP 建立） |
| 一页 1.19 MB 真实扫描件：curl 往返 | **224 ms**（服务端处理 114 ms） |
| 同上，C# 客户端（HookProbe）第 2、3 页 | **91 / 92 ms**（服务端 46 ms） |
| 首次请求（C# 客户端） | 3,987 ms（建立连接 + 大 base64 首包，后续稳定在 90 ms 级） |
| 回传图校验 | 2342×1678 → 2326×1662（裁掉 8px 白边），200 dpi 保持 |

## 六、已知限制 / 下一步

- 只是**链路验证版**：纠偏算法还没上（现在只有保守去白边 + 空白页判定）；真纠偏要加 OpenCV 或最小面积矩形法。
- 没有并发限流、没有鉴权（可选 `--token`）、没有 TLS。
- 图像质量：服务端回的是 q94 JPEG；如果最终要"只压一次"，应该传无损中间件（BMP/PNG）并在服务端用 jpegli 编码，见 `notes\07`。
