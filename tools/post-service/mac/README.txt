扫描件图像后处理服务（Mac 端）　v0.3.0
=========================================

ScandTool 每归档一页就把 JPEG 发过来，这边纠偏（可选 jpegli 编码）后回传，ScandTool 原子覆盖原文件。

【怎么用】
  双击「扫描后处理.command」→ 出现菜单：
    1 启动   2 停止   3 重启   4 切换编码器(jpegli ⇄ ImageMagick)
    5 健康检查   6 看最近日志   7 用样例图跑一次(测速+验 DPI)
    8 打开文件夹   9 设置 jpegli 质量   0 退出
  菜单顶部实时显示：服务是否在跑、PID、端口、当前编码器。

  也可以不带菜单直接调：
    ./扫描后处理.command --status | --start | --stop | --toggle
    ./扫描后处理.command --test /path/to/page.jpg

【环境（都在本文件夹里）】
  scand_post_service.py   服务本体（只用标准库 + ImageMagick + Pillow）
  settings.conf           配置（端口、是否 jpegli、质量、采样、纠偏阈值…）
  jpegli/                 你放的 jpegli 包（解压后放这里，服务会自动找 jpegli-*/bin/cjpegli）
  service.log             运行日志
  service.pid             运行中的进程号

【编码器两条路】
  ImageMagick（JPEGLI=0）：magick -deskew 40% -quality 85 直接出 JPEG
  jpegli（JPEGLI=1）    ：magick 纠偏 → PPM 管道 → cjpegli -q 92 --chroma_subsampling 444
                          （像素走管道，不落中间文件）

【DPI 问题怎么解决的】  cjpegli 不写 JFIF density，ImageMagick 又会写成 DPCM（读出来 198.12 dpi）。
  服务统一这么做：先从原图读 DPI（JFIF APP0 / EXIF / PNG pHYs），编码完**自己把 JFIF APP0 的
  unit/X/Y 改回整数值**；所以两条路的输出都是干净的 200×200 / 300×300 dpi。
  实测：源 200dpi → 输出 200dpi；源 300dpi → 输出 300dpi（Pillow 与 jpegli-show-dpi 双重核对）。

【实测（M4，同一张 3° 倾斜的 200dpi A4 彩色页；"整页"=服务端从收到到出结果）】
  编码器            输出体积      编码耗时    整页耗时      输出 DPI
  ImageMagick q85    702 KB      382 ms     434 ms      200×200
  jpegli q90 / 420   674 KB      415 ms     472 ms      200×200   ← 体积最小
  jpegli q90 / 444   765 KB      424 ms     523 ms      200×200   ← 体积小 + 全色度
  jpegli q92 / 444   864 KB      436 ms     495 ms      200×200   ← 默认
  jpegli q95 / 444  1071 KB      443 ms     499 ms      200×200
  直的页（<≈0.2°）  不动          0 ms        63 ms      —          ← skip:straight，一个字节都不改
  300dpi 大页(3599×2639, jpegli q92/444)：2.14 MB → 1.50 MB，编码 719 ms

  Windows → Mac 端到端往返：直页 181 ms｜3° 页 888 ms｜300dpi 页 1.19 s

  结论：加 jpegli 只多花 40~60 ms/页（相对 ImageMagick），而 q90/420 的体积比旧路径还小 4%；
        直页因为新加的"直页检测"反而更快（63 ms，以前要 ~500 ms 才判断完）。

  补充：jpegli 默认 progressive（-p 2）。若某个老看图/老系统对渐进式不友好，
        在 settings.conf 里把 JPEGLI_PROGRESSIVE 改成 0（基线式），体积会略大一点。

【无损中间件（ScandTool 里那个勾选）】
  开启后 ScandTool 不再先压 JPEG，而是把 TIFF（无损、LZW）发过来，这边一次编成 jpegli JPEG 回传，
  这样最终图只压一代、全程 4:4:4。服务端为此支持：
    · 输入可以是 JPEG / PNG / TIFF（按文件头识别，不看扩展名）
    · 查询参数 dpi=200     —— 显式指定输出 DPI（TIFF 里读不到时靠它）
    · 查询参数 always=1    —— 强制编码，不许回 skip:straight（无损模式必须拿到一张 JPEG）
  实测：TIFF 输入 501 ms/页（JPEG 输入 390 ms，多出来的是 TIFF 解码）。

【常见问题】
  - 端口被占：菜单里先 2 停止，再 1 启动。
  - 提示连不上：确认 Mac 没休眠、和 Windows 同一网段。
  - 找不到 jpegli：把 jpegli 的 zip 解压到本文件夹下的 jpegli/ 里（保持 jpegli-xxx/bin 与 lib 同级）。
  - 改了 settings.conf：菜单里按 3 重启（或者用 4/9，它们会自动重启）。
