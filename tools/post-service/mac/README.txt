扫描件图像后处理服务（Mac 端）
=================================

这是给 ScandTool 的「图像后处理」用的常驻服务：ScandTool 每扫完一页就把 JPEG 发过来，
这边用 ImageMagick 纠偏后把图回传，ScandTool 再覆盖掉原文件。

算法跟 ~/Documents/mac.py 是同一套（阈值 40%、JPEG 质量 85、照片页跳过、蓝图底色补边），
区别只是：mac.py 是扫完手动拖文件夹批量跑；这个服务是边扫边处理，一页一次请求。

【怎么启动】
  双击「启动服务.command」→ 会自动打开一个终端窗口并开始监听 18080。
  这个窗口别关；关掉就是停服务。
  想停也可以双击「停止服务.command」。

【自检】
  双击「测试连接.command」：会打印本机/局域网健康检查、ImageMagick 版本、进程号。

【Windows 那边填什么】
  服务地址：http://<这台 Mac 的局域网 IP>:18080/v1/deskew
  点 ScandTool 里的「测试连接」，看到版本号和 ImageMagick 版本就说明通了。

【常见问题】
  - 端口被占：先双击「停止服务.command」，再启动。
  - 提示连不上：确认 Mac 没休眠（系统设置 → 电池 → 防止自动休眠）、和 Windows 在同一网段。
  - 纠偏不准：改 scand_post_service.py 顶上的配置区（DESKEW_THRESHOLD / LARGE_ANGLE_WARN 等），
    改完重启服务。参数含义跟 mac.py 完全一样。
  - 不想让它动某些页（比如照片页）：不用设，服务会自己跳过彩色照片页（彩色占比 > 5%）。

【文件清单】
  scand_post_service.py   服务本体（只用标准库 + ImageMagick + Pillow）
  启动服务.command        双击启动（关窗口=停止）
  停止服务.command        双击停止
  测试连接.command        双击自检
  service.log             启动服务.command 之外手动跑时可能产生的日志（可删）
