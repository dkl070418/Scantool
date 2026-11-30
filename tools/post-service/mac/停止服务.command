#!/bin/bash
# 双击停止「扫描件图像后处理服务」
pkill -f scand_post_service.py 2>/dev/null
if [ $? -eq 0 ]; then
  echo "已停止图像后处理服务。"
else
  echo "没有发现正在运行的服务。"
fi
sleep 1
