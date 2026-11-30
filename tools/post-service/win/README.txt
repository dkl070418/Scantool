扫描后处理服务（Windows 版 / SMX-3）
=====================================

和 Mac 版是同一个服务本体（scand_post_service.py），差别只有三点：
1. 编码器用 **ImageMagick**（这台机器没有 jpegli 的 Windows 构建）；
2. 依赖 **Pillow / numpy 装在本文件夹的 libs\ 里**（服务启动时会自己把它加进 sys.path，不动系统 Python）；
3. 用 **计划任务** 常驻，SSH 断开也不会被杀掉。

【目录】
  scand_post_service.py   服务本体（README 里的协议，与 Mac 版一致）
  settings.conf           配置：端口、纠偏阈值、编码质量、MAGICK 路径、JPEGLI=0
  libs\                   Pillow 13.0.0 + numpy 2.5.5（--target 安装，不污染系统 Python）
  service.log             运行日志
  service.err.log         错误输出 + 每个请求的访问日志
  scand-post.cmd          控制台菜单（双击运行：状态/启停/健康检查/看日志）
  start-service.ps1       启动（前台方式，关掉 SSH 会被杀，仅调试用）
  stop-service.ps1        停止
  run-service.cmd         计划任务调用的外壳（带日志重定向）

【日常怎么用】
  双击 scand-post.cmd（或右键用 PowerShell 跑 start-service.ps1）：
    1 启动   2 停止   3 重启   4 健康检查   5 看日志   6 打开文件夹
  命令行方式：
    schtasks /run   /tn ScandPostService      # 启动（分离进程，SSH 断开不影响）
    schtasks /end   /tn ScandPostService      # 停止
    curl http://127.0.0.1:18080/healthz       # 自检

【开机自启】
  已建计划任务 ScandPostService（/sc ONSTART，SYSTEM 身份），开机自动起。

【防火墙】
  已加放行规则：`netsh advfirewall firewall add rule name=ScandPost18080 dir=in action=allow protocol=TCP localport=18080`
  （这条是加过的，重装系统后需要重新加。）

【实测（SMX-3，200dpi A4 彩色页）】
  直页（无需纠偏） : 135 ms，回 skip:straight，原文件不动
  2.5° 倾斜页      : **674~855 ms**（Pillow 后端）／1893 ms（ImageMagick 后端）
                     720,814 B → 512,503 B，输出 DPI 200×200（JFIF 写回）
  对比 Mac(M4)     : 同类页约 0.5 s（jpegli）
  结论：这台开了 Pillow 后端后约 0.7 s/页，能跟上本机 0.86 s/页的扫描节奏。

【后端怎么选（settings.conf）】
  DESKEW_ENGINE=pillow   纯 Pillow：估角+旋转+libjpeg-turbo 编码，老机器上最快（当前就是它）
  DESKEW_ENGINE=magick   交给 ImageMagick（-deskew 40%），慢约 2.5 倍，但和 mac.py 完全同一条命令
  DESKEW_ENGINE=auto     有 magick 就用 magick
  PILLOW_QUALITY / PILLOW_SUBSAMPLING   Pillow 后端的质量与采样（默认 85 / 444）

【注意】
  - 这台没有 jpegli，`settings.conf` 里 `JPEGLI=0`；想要 jpegli 只能在 Mac 上跑；
  - 服务本身已修好跨平台：`host` 用 platform.node()、`magick` 路径在读完 settings.conf 后重新探测；
  - 中文路径没有使用，全部是 C:\Users\Admin\scand-post\，避免脚本编码问题。
