# post-hook-probe —— 后处理钩子可行性探针

用**和 ScandTool 完全相同的技术栈**（`csc.exe` 4.0、`/platform:x86`、无第三方库、无 NuGet）
把"扫完的图能不能交给 Python 脚本 / HTTP 图像处理服务"这件事测穿，并量出每页开销。

结论与数据见 `notes\06-后处理钩子可行性.md`。

## 快速跑

```powershell
.\build-hookprobe.ps1                      # 编译 HookProbe.exe（已忽略进版本库）

# 起一个模拟服务（另开窗口）
python mock_service.py --port 18080

# ① http 钩子：把目录里的图 POST 给服务，收回处理后的图
.\HookProbe.exe --mode http --in D:\tmp\x\in --out D:\tmp\x\out `
                --url http://127.0.0.1:18080/process --vol 1801230 --startpage 155

# ② exec 钩子：每页拉一个进程，按 --in/--out 约定
.\HookProbe.exe --mode exec --in D:\tmp\x\in --out D:\tmp\x\out `
                --cmd python --script .\proc_simple.py

# ③ 协议分支与超时
.\HookProbe.exe --mode exec --in D:\tmp\x\in --out D:\tmp\x\out `
                --cmd python --script .\proc_codes.py --extra "--mode drop"
```

## 文件

| 文件 | 作用 |
|---|---|
| `HookProbe.cs` | 探针主体：exec / http 两种钩子、退出码语义（0/10/20/其它）、超时 Kill、stderr 截断进日志 |
| `build-hookprobe.ps1` | 用 csc 4.0 x86 编译（纯 ASCII，避免 PS5.1 中文脚本解析坑） |
| `mock_service.py` | 模拟图像处理服务：multipart 收图 → 去白边 → base64 返回（Pillow） |
| `client_test.py` | 纯 python 客户端往返测速（对比 C# 侧开销） |
| `proc_simple.py` | exec 钩子示例：灰度 + 中值滤波，保持尺寸/分辨率 |
| `proc_codes.py` | 协议边界：drop=10 / keep=20 / fail=3 / slow=睡眠 5 s 测超时 |
| `make_heavy.py` | 造 2.78 MB 的重页，测钩子随体积伸缩 |

## 实测（本机，A4 200dpi 彩色真实页 1.19 MB）

| 方式 | 每页耗时 |
|---|---|
| http | 110 ~ 130 ms（2.78 MB 时 203 ~ 232 ms） |
| exec（每页一个进程） | 636 ~ 651 ms |
| 超时 Kill | 无孤儿进程残留 |
| 服务不可达 | 约 2.1 s 才报错（要设短超时） |

参照 fi-7460 单面 70 ppm ≈ 857 ms/页：http 钩子异步跑满速无感，exec 每页拉进程会慢约 75%。
