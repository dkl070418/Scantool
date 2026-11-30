#!/bin/bash
# 扫描后处理服务 · 单脚本控制台
# 双击运行：看状态、启停、切换编码器（jpegli / ImageMagick）、健康检查、看日志、跑样例测试
# 所有东西都在这个文件夹里：服务本体 scand_post_service.py、配置 settings.conf、jpegli/、日志 service.log

cd "$(dirname "$0")" || exit 1
HERE="$(pwd)"
SETTINGS="$HERE/settings.conf"
LOGFILE="$HERE/service.log"
PIDFILE="$HERE/service.pid"
SERVICE="$HERE/scand_post_service.py"

# ---------- 小工具 ----------
get_cfg() { grep -E "^$1=" "$SETTINGS" 2>/dev/null | head -1 | cut -d= -f2- | tr -d '[:space:]'; }
set_cfg() {
  local k="$1" v="$2"
  [ -f "$SETTINGS" ] || : > "$SETTINGS"
  if grep -qE "^$k=" "$SETTINGS"; then
    /usr/bin/sed -i '' "s/^$k=.*/$k=$v/" "$SETTINGS"
  else
    echo "$k=$v" >> "$SETTINGS"
  fi
}
PORT="$(get_cfg PORT)"; [ -z "$PORT" ] && PORT=18080
JPEGLI_ON="$(get_cfg JPEGLI)"; [ -z "$JPEGLI_ON" ] && JPEGLI_ON=1
JQ="$(get_cfg JPEGLI_QUALITY)"; [ -z "$JQ" ] && JQ=92
JSS="$(get_cfg JPEGLI_SUBSAMPLING)"; [ -z "$JSS" ] && JSS=444
MQ="$(get_cfg JPEG_QUALITY)"; [ -z "$MQ" ] && MQ=85

pid_of() {
  if [ -f "$PIDFILE" ]; then
    local p; p="$(cat "$PIDFILE" 2>/dev/null)"
    if [ -n "$p" ] && kill -0 "$p" 2>/dev/null; then echo "$p"; return; fi
  fi
  pgrep -f "scand_post_service.py" | head -1
}

is_running() { [ -n "$(pid_of)" ]; }

healthz() { curl -s --max-time 4 "http://127.0.0.1:$PORT/healthz" 2>/dev/null; }

start_service() {
  if is_running; then echo "已经在运行（PID $(pid_of)），不用重复启动。"; return; fi
  echo "启动中…"
  nohup python3 "$SERVICE" >> "$LOGFILE" 2>&1 &
  echo $! > "$PIDFILE"
  sleep 1.5
  if is_running; then
    echo "已启动（PID $(pid_of)，端口 $PORT）"
    local h; h="$(healthz)"
    [ -n "$h" ] && echo "自检：$h"
  else
    echo "启动失败！最近日志："
    tail -15 "$LOGFILE"
  fi
}

stop_service() {
  local p; p="$(pid_of)"
  if [ -z "$p" ]; then echo "当前没有在运行。"; rm -f "$PIDFILE"; return; fi
  echo "停止中（PID $p）…"
  kill "$p" 2>/dev/null
  for i in 1 2 3 4 5 6 7 8 9 10; do
    kill -0 "$p" 2>/dev/null || break
    sleep 0.3
  done
  kill -0 "$p" 2>/dev/null && kill -9 "$p" 2>/dev/null
  pkill -f "scand_post_service.py" 2>/dev/null
  rm -f "$PIDFILE"
  echo "已停止。"
}

status_line() {
  if is_running; then
    local h; h="$(healthz)"
    echo "服务状态 : 运行中（PID $(pid_of)，端口 $PORT）"
    if [ -n "$h" ]; then
      echo "健康检查 : $h"
    else
      echo "健康检查 : 端口通了但 /healthz 没回应（看日志）"
    fi
  else
    echo "服务状态 : 未运行"
  fi
  if [ "$JPEGLI_ON" = "1" ]; then
    echo "编码器   : jpegli（q$JQ / 采样 $JSS）"
  else
    echo "编码器   : ImageMagick（q$MQ）"
  fi
}

toggle_encoder() {
  if [ "$JPEGLI_ON" = "1" ]; then
    set_cfg JPEGLI 0; JPEGLI_ON=0
    echo "已切换为 ImageMagick（q$MQ）：快、体积小；DPI 一样会写回。"
  else
    if [ -x "$HERE"/jpegli/jpegli-*/bin/cjpegli ]; then
      set_cfg JPEGLI 1; JPEGLI_ON=1
      echo "已切换为 jpegli（q$JQ / 采样 $JSS）：画质更好，体积略大。"
    else
      echo "没找到 jpegli（$HERE/jpegli/jpegli-*/bin/cjpegli），不能启用。"
      echo "把 jpegli 的 zip 解压到 $HERE/jpegli/ 下再试。"
      return
    fi
  fi
  if is_running; then echo "正在重启服务让设置生效…"; stop_service; start_service; fi
}

show_log() { echo "---- $LOGFILE 最后 25 行 ----"; tail -25 "$LOGFILE" 2>/dev/null || echo "(没有日志)"; }

set_quality() {
  echo "当前：q$JQ / 采样 $JSS / 渐进式 -p$(get_cfg JPEGLI_PROGRESSIVE)"
  echo "  （200dpi A4 彩色页、3° 倾斜时的实测体积，供参考）"
  echo "  1) q90 / 420   674 KB   体积最小（比 ImageMagick q85 还小 4%），色度被抽稀"
  echo "  2) q90 / 444   约 765 KB 体积小 + 全色度，字边和红章最划算"
  echo "  3) q92 / 444   864 KB   默认，文字最干净"
  echo "  4) q95 / 444  1071 KB   最接近原图"
  echo "  5) 自定义（自己输入 q 与采样）"
  printf "选择 [1-5]: "
  read -r q
  case "$q" in
    1) set_cfg JPEGLI_QUALITY 90; set_cfg JPEGLI_SUBSAMPLING 420 ;;
    2) set_cfg JPEGLI_QUALITY 90; set_cfg JPEGLI_SUBSAMPLING 444 ;;
    3) set_cfg JPEGLI_QUALITY 92; set_cfg JPEGLI_SUBSAMPLING 444 ;;
    4) set_cfg JPEGLI_QUALITY 95; set_cfg JPEGLI_SUBSAMPLING 444 ;;
    5)
      printf "质量 q (1-100，常用 88~96): "; read -r cq
      printf "采样 (444/440/422/420，默认 444): "; read -r cs
      case "$cq" in ''|*[!0-9]*) echo "质量不是数字，没改。"; return ;; esac
      if [ "$cq" -lt 1 ] || [ "$cq" -gt 100 ]; then echo "质量超出范围，没改。"; return; fi
      case "$cs" in 444|440|422|420) ;; '') cs=444 ;; *) echo "采样只能是 444/440/422/420，没改。"; return ;; esac
      set_cfg JPEGLI_QUALITY "$cq"; set_cfg JPEGLI_SUBSAMPLING "$cs"
      ;;
    *) echo "没改。"; return ;;
  esac
  JQ="$(get_cfg JPEGLI_QUALITY)"; JSS="$(get_cfg JPEGLI_SUBSAMPLING)"
  echo "已设为 q$JQ / 采样 $JSS"
  is_running && { echo "重启服务让设置生效…"; stop_service; start_service; }
}

sample_test() {
  local img="$1"
  if [ -z "$img" ]; then
    for c in "$HERE/bench-page.jpg" "$HERE/samples/test.jpg"; do [ -f "$c" ] && img="$c" && break; done
  fi
  if [ -z "$img" ] || [ ! -f "$img" ]; then
    echo "没有样例图：把一页扫描件放到 $HERE/bench-page.jpg，或在命令行里跑："
    echo "  $0 --test /path/to/page.jpg"
    return
  fi
  if ! is_running; then echo "服务没在运行，先启动。"; return; fi
  echo "送测：$img"
  curl -s --max-time 120 -F "file=@$img;type=image/jpeg" \
       "http://127.0.0.1:$PORT/v1/deskew?vol=0&page=0" \
  | python3 -c '
import json,sys,base64
d=json.load(sys.stdin)
img=d.pop("image_b64",None)
print("  ok        :",d.get("ok"))
print("  ops       :",", ".join(d.get("ops") or []))
print("  尺寸      : %sx%s  源 DPI %s  输出 DPI %s" % (d.get("w"),d.get("h"),d.get("dpi"),d.get("out_dpi")))
print("  体积      : %s B → %s B" % (d.get("in_bytes"), d.get("out_bytes")))
print("  耗时      : 编码 %s ms，整页 %s ms（服务端）" % (d.get("encode_ms"), d.get("total_ms")))
print("  回图      :", "有 %d B" % len(base64.b64decode(img)) if img else "无（无需改动）")
'
}

# 命令行用法：本脚本 --test <图片> / --start / --stop / --status
case "$1" in
  --test) sample_test "$2"; exit 0 ;;
  --start) start_service; exit 0 ;;
  --stop) stop_service; exit 0 ;;
  --status) status_line; exit 0 ;;
  --toggle) toggle_encoder; exit 0 ;;
  --quality) set_quality; exit 0 ;;
esac

# ---------- 交互菜单 ----------
while true; do
  clear 2>/dev/null
  echo "============================================================"
  echo "           扫描后处理服务（Mac 端）  v$(grep -o '"[0-9.]*"' "$SERVICE" | head -1 | tr -d '"')"
  echo "============================================================"
  status_line
  echo "------------------------------------------------------------"
  echo "  1) 启动服务"
  echo "  2) 停止服务"
  echo "  3) 重启服务"
  echo "  4) 切换编码器（现在是：$([ "$JPEGLI_ON" = "1" ] && echo jpegli || echo ImageMagick)）"
  echo "  5) 健康检查"
  echo "  6) 看最近日志"
  echo "  7) 用样例图跑一次（测速 + 验 DPI）"
  echo "  8) 打开所在文件夹"
  echo "  9) 设置 jpegli 质量（90/420 · 92/444 · 95/444）"
  echo "  0) 退出"
  echo "------------------------------------------------------------"
  printf "请选择 [0-9]: "
  read -r choice
  case "$choice" in
    1) start_service; read -r -p "回车继续…" _ ;;
    2) stop_service; read -r -p "回车继续…" _ ;;
    3) stop_service; start_service; read -r -p "回车继续…" _ ;;
    4) toggle_encoder; read -r -p "回车继续…" _ ;;
    5) echo; healthz; echo; read -r -p "回车继续…" _ ;;
    6) show_log; read -r -p "回车继续…" _ ;;
    7) sample_test; read -r -p "回车继续…" _ ;;
    8) open "$HERE"; echo "已打开：$HERE"; sleep 1 ;;
    9) set_quality; read -r -p "回车继续…" _ ;;
    0) exit 0 ;;
    *) ;;
  esac
done
