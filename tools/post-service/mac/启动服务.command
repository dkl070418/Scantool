#!/bin/bash
# 双击启动「扫描件图像后处理服务」
# 关掉这个终端窗口 = 停止服务
cd "$(dirname "$0")" || exit 1

echo "==============================================="
echo "  ScandTool 图像后处理服务"
IP=$(ipconfig getifaddr en0 2>/dev/null || ipconfig getifaddr en1 2>/dev/null || echo "127.0.0.1")
echo "  局域网地址: http://$IP:18080/v1/deskew"
echo "  健康检查  : http://$IP:18080/healthz"
echo "  停止服务  : 关闭本窗口，或双击“停止服务.command”"
echo "==============================================="
echo

# 先清掉可能残留的旧进程，避免端口被占
pkill -f scand_post_service.py 2>/dev/null
sleep 0.5

exec python3 scand_post_service.py --bind 0.0.0.0 --port 18080
