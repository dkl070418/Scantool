#!/bin/bash
# 双击自检：看服务在不在、参数对不对（不需要扫描仪）
cd "$(dirname "$0")" || exit 1
IP=$(ipconfig getifaddr en0 2>/dev/null || ipconfig getifaddr en1 2>/dev/null || echo "127.0.0.1")

echo "1) 本机 127.0.0.1:18080"
curl -s --max-time 5 http://127.0.0.1:18080/healthz || echo "  ← 连不上（服务没启动？双击“启动服务.command”）"
echo
echo "2) 局域网 $IP:18080（Windows 上的 ScandTool 要用这个地址）"
curl -s --max-time 5 "http://$IP:18080/healthz" || echo "  ← 连不上（检查是否同一网段 / 防火墙）"
echo
echo "3) ImageMagick"
/opt/homebrew/bin/magick -version 2>/dev/null | head -1 || echo "  ← 没有 ImageMagick，纠偏不可用"
echo
echo "4) 当前进程"
pgrep -fl scand_post_service.py || echo "  （没有在跑）"
