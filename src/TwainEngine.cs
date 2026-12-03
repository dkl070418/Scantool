// TwainEngine.cs - TWAIN 直连扫描引擎（基于 NTwain 3.1.0，MIT），不依赖 ScandAll PRO
//
// 与旧 Scanner 类实现同一套 IScanEngine 接口，MainForm 只要换引擎即可：
//   * 参数下发：MaterializeProfile 仍然拼那份 .dsi XML，但不再写 C:\ProgramData，
//     而是用 DG_CONTROL/DAT_CUSTOMDSDATA/MSG_SET 直接交给驱动（ScandAll 内部也是这一步）；
//   * 取图：TWSX_NATIVE 传输拿到的是 DIB（不是 HBITMAP），自己解析并存成 JPEG，
//     文件名沿用 ScandAll 的习惯（0001.jpg），所以上层的归档/改名逻辑一行都不用改。
//
// 踩过的坑（都写在 notes\00-总览与经验.md 里）：
//   1) native 传输是 DIB：BITMAPINFOHEADER + 调色板 + 像素；biHeight>0 表示自底向上，要 FlipY；
//   2) DIB 转出来的 Bitmap DPI 元数据是 96，必须按 biXPelsPerMeter 自己 SetResolution；
//   3) 设备被残留进程占着时 ds.Open() 直接 Failure —— 先结束 FJTWMKIC 并重启 FJTWSVIC 服务。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using NTwain;
using NTwain.Data;

namespace ScandTool
{
    class TwainScanner : IScanEngine
    {
        public string EngineName { get { return "TWAIN 直连（NTwain）"; } }

        TwainSession session;
        DataSource src;
        bool srcOpen;                 // 数据源是否已打开（保持打开，避免 DLL 提前卸载）
        bool srcEnabled;              // 数据源是否处于 Enable 状态（没启用时调 ForceStepDown 会 AV）
        string wantedName = "";
        int jpegQuality = 7;          // 1..7，跟界面上「JPG 画质」一致
        string profileXml;            // 待下发的 .dsi 内容（MaterializeProfile 给的）
        public Action<string> PageSaved { get; set; }   // 每页写完后的回调（边扫边归档用）
        public bool LosslessStaging { get; set; }        // true：暂存区存 TIFF（无损中间件），交给后处理一次编码
        public bool BufferInMemory { get; set; }         // true：TIFF 直接留在内存里（不落盘），由后处理直接发出去
        public Action<byte[], int> PageInMemory { get; set; }   // 内存模式：每页的 TIFF 字节 + DPI

        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr GlobalLock(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool GlobalUnlock(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr GlobalFree(IntPtr h);

        // ---------------- 会话 ----------------
        public void Init()
        {
            if (session != null) return;
            var appId = TWIdentity.CreateFromAssembly(DataGroups.Image, typeof(TwainScanner).Assembly);
            var s = new TwainSession(appId);
            var rc = s.Open();
            if (rc != ReturnCode.Success) throw new Exception("TWAIN DSM 打开失败：" + rc);
            s.TransferError += (o, e) => Log.W("[twain] 传输错误：" + e.ReturnCode);
            session = s;
            Log.W("[twain] DSM 已打开（NTwain " + typeof(TwainSession).Assembly.GetName().Version + "）");
            var names = ListScanners(IntPtr.Zero);
            Log.W("[twain] 数据源 " + names.Length + " 个：" + string.Join(" | ", names));
        }

        public void Exit()
        {
            CloseSourceQuietly();
            try { if (session != null) session.Close(); } catch (Exception ex) { Log.W("[twain] 关闭会话失败：" + ex.Message); }
            session = null;
            src = null;
        }

        void EnsureSession()
        {
            if (session == null) throw new Exception("TWAIN 会话未初始化");
        }

        // 取一个"已打开"的数据源：同一个会话里重复使用，不再每批 Open/Close。
        // 原因（2026-11-27 实测）：每批 Close 会让 fjictwin.dll 在驱动线程还没收尾时被卸载，
        // 开盖中断之后过几十秒必崩 0xC0000005（faulting module = fjictwin.dll_unloaded）。
        DataSource EnsureSource()
        {
            EnsureSession();
            var want = PickSource();
            if (src != null && srcOpen && string.Equals(src.Name, want.Name, StringComparison.OrdinalIgnoreCase))
                return src;
            CloseSourceQuietly();
            var rc = want.Open();
            if (rc != ReturnCode.Success) throw new Exception("打开数据源失败：" + DescribeError(rc) + "（" + want.Name + "）");
            src = want;
            srcOpen = true;
            srcEnabled = false;
            Log.W("[twain] 已打开数据源：" + want.Name + "（会话内保持打开）");
            return src;
        }

        // 关数据源前先让驱动停下来（ForceStepDown + 等待），避免 DLL 卸载竞态
        void CloseSourceQuietly()
        {
            if (src == null) return;
            // 不要 ForceStepDown：它会 CLOSEDS，把 fjictwin.dll 从本进程卸掉，
            // 而驱动此刻可能还有线程在跑 → 立刻或稍后 0xC0000005（实测两次）
            if (srcEnabled) { srcEnabled = false; Thread.Sleep(1200); }   // 给驱动一点收尾时间
            try { if (srcOpen) src.Close(); } catch (Exception ex) { Log.W("[twain] 关闭数据源异常（忽略）：" + ex.Message); }
            Log.W("[twain] 数据源已关闭");
            src = null;
            srcOpen = false;
        }

        // ---------------- 数据源 ----------------
        // 只列"我们要的"扫描仪：TWAIN 管理器会把这台机上所有数据源都列出来
        // （本机还装着 Uniscan 平板、甚至别的厂商的 DS），旧 ScandAll 版只返回它自己认得的机器。
        // 过滤器来自 config.ini 的 ScannerFilter（分号分隔关键字，命中产品名/厂商/系列任一即可）。
        string filter = "FUJITSU;fi-;PaperStream";
        bool fallbackWhenEmpty;        // 默认 false：宁可报"没检测到"，也不能偷偷改用别家设备（平板）

        public void SetFilter(string keywords) { SetFilter(keywords, false); }

        public void SetFilter(string keywords, bool allowFallback)
        {
            filter = keywords == null ? "" : keywords.Trim();
            fallbackWhenEmpty = allowFallback;
            Log.W("[twain] 数据源过滤器 = " + (filter.Length == 0 ? "<不过滤>" : filter) +
                  "（过滤器没匹配到时" + (allowFallback ? "回退为全部" : "不回退，直接报没检测到") + "）");
        }

        bool MatchesFilter(DataSource x)
        {
            if (string.IsNullOrEmpty(filter)) return true;
            string hay = (x.Name ?? "") + " " + (x.Manufacturer ?? "") + " " + (x.ProductFamily ?? "");
            foreach (var k in filter.Split(new[] { ';', ',', '|' }, StringSplitOptions.RemoveEmptyEntries))
                if (hay.IndexOf(k.Trim(), StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        List<DataSource> FilteredSources()
        {
            EnsureSession();
            var all = session.GetSources().ToList();
            if (string.IsNullOrEmpty(filter)) return all;                  // 不过滤：全部列出
            var hit = all.Where(MatchesFilter).ToList();
            var excluded = all.Where(x => !hit.Contains(x)).Select(x => x.Name).ToList();
            if (excluded.Count > 0) Log.W("[twain] 已按过滤器排除：" + string.Join(" | ", excluded.ToArray()));
            if (hit.Count == 0 && all.Count > 0)
            {
                if (fallbackWhenEmpty)
                {
                    Log.W("[twain] 过滤器「" + filter + "」没匹配到，按配置（ScannerFilterFallback=1）回退为全部 " + all.Count + " 个");
                    return all;
                }
                // 严格模式：fi 系列不在（关机/没插）时，绝不偷偷改用平板等别家设备
                Log.W("[twain] ⚠ 没匹配到「" + filter + "」的扫描仪（当前可见：" + string.Join(" | ", all.Select(x => x.Name).ToArray()) +
                      "）—— 不会自动改用别家设备，请检查高速扫描仪是否开机");
            }
            return hit;
        }

        public string[] ListScanners(IntPtr hwnd)
        {
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                try
                {
                    var names = FilteredSources().Select(x => x.Name).ToArray();
                    if (names.Length > 0) return names;
                    if (attempt == 1) { Log.W("[twain] 枚举到 0 台，400ms 后重试一次"); Thread.Sleep(400); }
                    else return names;
                }
                catch (Exception ex)
                {
                    Log.W("[twain] 枚举数据源失败（第 " + attempt + " 次）：" + ex.Message);
                    if (attempt == 2) return new string[0];
                    Thread.Sleep(400);
                }
            }
            return new string[0];
        }

        public void SetScannerName(string n) { wantedName = n ?? ""; }
        public string GetScannerNameRaw() { return src == null ? (wantedName ?? "") : src.Name; }

        DataSource PickSource()
        {
            var all = FilteredSources();
            if (all.Count == 0) throw new Exception("枚举不到 TWAIN 数据源（驱动没装好、扫描仪没开机，或 ScannerFilter 把机器都过滤掉了）");
            DataSource pick = null;
            if (!string.IsNullOrEmpty(wantedName))
            {
                pick = all.FirstOrDefault(x => string.Equals(x.Name, wantedName, StringComparison.OrdinalIgnoreCase));
                if (pick == null) Log.W("[twain] 配置的「" + wantedName + "」不在列表里，改用列表第一台");
            }
            if (pick == null) pick = all[0];
            return pick;
        }

        // TWAIN 没有 ScandAll 那种 profile 概念：这两个方法只为接口对齐
        public string[] ListProfiles() { return new string[0]; }
        public void LoadProfile(string name) { }

        // ---------------- 参数 ----------------
        public void ApplyProfileXml(string xml) { profileXml = xml; }
        public void SetJPEGQuality(int rate1to7) { jpegQuality = Math.Max(1, Math.Min(7, rate1to7)); }

        void PushCustomDsData(DataSource ds)
        {
            if (string.IsNullOrEmpty(profileXml)) { Log.W("[twain] 没有待下发的 .dsi，跳过"); return; }
            byte[] xml = Encoding.UTF8.GetBytes(profileXml);
            // 驱动对 InfoLength/结尾 0/内存标志比较挑，几种组合都试一遍，谁成功用谁（成功即返回）
            var tries = new[] {
                new { Nul = false, Flags = 0x0042u },   // MOVEABLE|ZEROINIT，不带结尾 0
                new { Nul = true,  Flags = 0x0042u },
                new { Nul = false, Flags = 0x0002u },   // 纯 MOVEABLE
                new { Nul = true,  Flags = 0x0002u }
            };
            ReturnCode last = ReturnCode.Failure;
            foreach (var t in tries)
            {
                int len = xml.Length + (t.Nul ? 1 : 0);
                IntPtr h = GlobalAlloc(t.Flags, (UIntPtr)(uint)len);
                if (h == IntPtr.Zero) { Log.W("[twain] GlobalAlloc 失败"); continue; }
                IntPtr p = GlobalLock(h);
                Marshal.Copy(xml, 0, p, xml.Length);
                if (t.Nul) Marshal.WriteByte(p, xml.Length, 0);
                GlobalUnlock(h);
                var cds = new TWCustomDSData { InfoLength = (uint)len, hData = h };
                var rc = ds.DGControl.CustomDSData.Set(cds);
                Log.W("[twain] CUSTOMDSDATA 尝试 len=" + len + " nul=" + t.Nul + " flags=0x" + t.Flags.ToString("X") + " → " + rc);
                if (rc == ReturnCode.Success)
                {
                    Log.W("[twain] 已用 CUSTOMDSDATA 下发 " + xml.Length + " 字节（不写 C:\\ProgramData）");
                    return;
                }
                last = rc;
                GlobalFree(h);
            }
            throw new Exception("下发 .dsi（DAT_CUSTOMDSDATA）失败：" + last);
        }

        // ---------------- 扫描 ----------------
        // 自检用：不启动扫描，只把 .dsi 下发一次，返回结果字符串
        public string PushCustomDsDataForTest()
        {
            try { var ds = EnsureSource(); PushCustomDsData(ds); return "ok"; }
            catch (Exception ex) { return "failed: " + ex.Message; }
        }

        // 对外入口：开头失败（驱动刚取消/刚复位时常见）自动关掉数据源重来一次
        public void BatchScan(string tmpFolder, IntPtr hwnd)
        {
            try { BatchScanOnce(tmpFolder, hwnd); }
            catch (ScanWedgedException) { throw; }   // 驱动僵住/报错后不收尾：不重试（往卡住的 DS 里再灌一次 .dsi 只会更糟）
            catch (Exception ex)
            {
                Log.W("[twain] 本批启动失败，关闭数据源后重试一次：" + ex.Message);
                CloseSourceQuietly();
                Thread.Sleep(1500);
                BatchScanOnce(tmpFolder, hwnd);
            }
        }

        void BatchScanOnce(string tmpFolder, IntPtr hwnd)
        {
            EnsureSession();
            Directory.CreateDirectory(tmpFolder);
            var ds = EnsureSource();
            // 序号接着暂存区已有的往后排：本批重试（或边扫边归档后还剩几页没搬走）时，
            // 从 0001 重新数会把没搬走的页覆盖掉 —— 那是真丢页，必须避免。
            int seq = 0;
            try
            {
                foreach (var f in Directory.GetFiles(tmpFolder).Where(x =>
                         x.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                         x.EndsWith(".tif", StringComparison.OrdinalIgnoreCase)))
                {
                    int n;
                    if (int.TryParse(Path.GetFileNameWithoutExtension(f), out n) && n > seq) seq = n;
                }
                if (seq > 0) Log.W("[twain] 暂存区已有 " + seq + " 页，序号从 " + (seq + 1) + " 接着排");
            }
            catch { }
            bool done = false;
            bool aborted = false;
            string lastErr = "";
            var idle = Stopwatch.StartNew();      // 距上一次"有动静"（收到图/可传输/报错）多久：判定卡死用
            EventHandler<DataTransferredEventArgs> onData = null;
            EventHandler<TransferReadyEventArgs> onReady = null;
            EventHandler onDisabled = null;
            EventHandler<TransferErrorEventArgs> onError = null;
            try
            {
                PushCustomDsData(ds);
                try { ds.CapImageXferMech.Set(XferMech.Native); } catch (Exception ex) { Log.W("[twain] 设 native 传输失败（用驱动默认）：" + ex.Message); }

                onData = (o, e) =>
                {
                    try
                    {
                        idle.Restart();
                        seq++;
                        string path = Path.Combine(tmpFolder, seq.ToString("0000") + (LosslessStaging ? ".tif" : ".jpg"));
                        SaveDib(e.NativeData, path);
                        Log.W("[twain] 收到第 " + seq + " 页 → " + Path.GetFileName(path));
                        // 通知上层：这一页已经完整落盘，可以归档了（边扫边归档）。
                        // 回调里若抛异常，绝不能让它冒到驱动线程里，否则整批扫描会被打断。
                        var cb = PageSaved;
                        if (cb != null) { try { cb(path); } catch (Exception ex) { Log.W("[twain] 归档回调异常（已吞掉，继续扫）：" + ex.Message); } }
                    }
                    catch (Exception ex) { Log.W("[twain] 存图失败：" + ex.Message); }
                };
                onReady = (o, e) => { idle.Restart(); };   // 不主动 CancelAll：让驱动按 41044/续纸逻辑走
                onDisabled = (o, e) => { done = true; srcEnabled = false; };
                onError = (o, e) => { aborted = true; lastErr = DescribeError(e.ReturnCode); Log.W("[twain] 驱动报错：" + lastErr); };

                session.DataTransferred += onData;
                session.TransferReady += onReady;
                session.SourceDisabled += onDisabled;
                session.TransferError += onError;

                var rc = ds.Enable(SourceEnableMode.NoUI, false, hwnd);
                if (rc != ReturnCode.Success) throw new Exception("启动扫描失败：" + DescribeError(rc));
                srcEnabled = true;
                Log.W("[twain] 已启用扫描仪（NoUI）");

                // 等待本批结束。三条规矩（2026-12-03 拆机实测后定）：
                //   1) 驱动报错（TransferError）不能只记一笔就接着空等 —— 它可能既不收尾也不再来事件，
                //      界面就永远停在"扫描中"，这正是拆机时遇到的"停不了也继续不了"；
                //   2) 屏幕上有驱动框时算"在等人点框"，不算卡死：续扫提示（完成）可以等很久，
                //      硬件错误框（确定）最多等 10 分钟，超了放弃本批，别把工具挂死；
                //   3) 没有任何事件、也没有框，90 秒就判卡死（原来是 30 分钟，还要自动重试一次，最长能挂一小时）。
                var dlgCheck = Stopwatch.StartNew();
                var errSince = Stopwatch.StartNew();
                bool dlgVisible = false, errVisible = false, abortHandled = false;
                while (!done)
                {
                    Application.DoEvents();
                    Thread.Sleep(15);

                    // 每 0.5 秒看一次驱动框（EnumWindows 很便宜，但没必要每 15ms 跑）
                    if (dlgCheck.ElapsedMilliseconds >= 500)
                    {
                        dlgCheck.Restart();
                        bool dlg = DriverWait.DialogCount > 0;
                        if (!dlg) dlg = DriverWait.FindDialogs().Count > 0;
                        if (dlg && !dlgVisible) { dlgVisible = true; }
                        else if (!dlg && dlgVisible) { dlgVisible = false; idle.Restart(); }   // 框关了，重新计闲置

                        bool eb = DriverWait.ErrorBoxCount > 0;
                        if (eb && !errVisible) { errVisible = true; errSince.Restart(); }
                        else if (!eb) errVisible = false;
                    }

                    if (aborted && !abortHandled)
                    {
                        abortHandled = true;
                        // Cancel 之后驱动通常紧跟着 SourceDisabled，给它 8 秒自己收尾；收不了就判僵住
                        var grace = Stopwatch.StartNew();
                        while (!done && grace.ElapsedMilliseconds < 8000) { Application.DoEvents(); Thread.Sleep(15); }
                        if (!done)
                        {
                            Log.W("[twain] 驱动报错后没有收尾，提前结束等待：" + lastErr);
                            throw new ScanWedgedException("驱动报错后未收尾（已收 " + seq + " 页）：" + lastErr);
                        }
                        break;
                    }

                    if (!dlgVisible && idle.Elapsed.TotalSeconds >= 90)
                        throw new ScanWedgedException("驱动 90 秒没有任何事件（屏幕也没有提示框），判定卡死（已收 " + seq + " 页）");
                    if (errVisible && errSince.Elapsed.TotalSeconds >= 600)
                        throw new ScanWedgedException("驱动错误框 10 分钟无人处理，放弃本批（已收 " + seq + " 页）：请点掉扫描仪侧的弹框，或用「深度复位」");
                }
                if (done) Log.W("[twain] 驱动已结束本批，共 " + seq + " 页");
            }
            finally
            {
                if (onData != null) session.DataTransferred -= onData;
                if (onReady != null) session.TransferReady -= onReady;
                if (onDisabled != null) session.SourceDisabled -= onDisabled;
                if (onError != null) session.TransferError -= onError;

                // 中途被打断（开盖/卡纸/取消）时，先把驱动按下去再让后面的流程继续
                if (srcEnabled)
                {
                    // 中断了但驱动还没自己收尾：等它一下，绝不 CLOSEDS（会卸载 fjictwin.dll → 崩）
                    Log.W("[twain] 等待驱动收尾…");
                    srcEnabled = false;
                    Thread.Sleep(1500);
                }
                // 故意不 ds.Close()：每批都关会让 fjictwin.dll 在驱动线程还没收尾时被卸载，
                // 表现为"扫完几十秒后突然 0xC0000005"（2026-11-27 实测，开盖中断时必现）。
            }
        }

        // TWAIN 返回码翻成人话
        static string DescribeError(ReturnCode rc)
        {
            switch (rc)
            {
                case ReturnCode.Cancel: return "被取消（开盖 / 卡纸 / 纸道无纸 / 用户取消）";
                case ReturnCode.Failure: return "失败（驱动报错，通常是开盖、卡纸或设备忙）";
                case ReturnCode.Busy: return "设备忙（上一次扫描还没结束）";
                case ReturnCode.ScannerLocked: return "扫描仪被锁定（盖子打开 / 设备忙）";
                case ReturnCode.CheckStatus: return "需要检查状态（继续扫描？）";
                default: return rc.ToString();
            }
        }

        // ---------------- 驱动设置界面 ----------------
        public void ShowDriverDialog(IntPtr hwnd)
        {
            EnsureSession();
            var ds = EnsureSource();          // 复用已打开的数据源，不在这里 Open/Close
            PushCustomDsData(ds);
            bool done = false;
            bool ok = false;
            EventHandler onDisabled = (o, e) => { done = true; srcEnabled = false; };
            session.SourceDisabled += onDisabled;
            try
            {
                var rc = ds.Enable(SourceEnableMode.ShowUIOnly, false, hwnd);
                if (rc != ReturnCode.Success) throw new Exception("打开驱动界面失败：" + DescribeError(rc));
                srcEnabled = true;
                var sw = Stopwatch.StartNew();
                while (!done && sw.Elapsed.TotalMinutes < 30) { Application.DoEvents(); Thread.Sleep(20); }
                ok = true;
            }
            finally
            {
                session.SourceDisabled -= onDisabled;
                // 界面关掉后也要把数据源按下来，但保持打开（避免 fjictwin.dll 卸载竞态）
                // 界面正常关闭时驱动已自行 disable；异常退出也不要 CLOSEDS（见上面注释），只等一下
                if (srcEnabled) { srcEnabled = false; Thread.Sleep(1200); }
            }
        }

        // ---------------- 取图：DIB → JPEG（或无损 TIFF） ----------------
        void SaveDib(IntPtr dib, string path)
        {
            if (dib == IntPtr.Zero) { Log.W("[twain] 收到的图像数据为空"); return; }
            using (var bmp = DibToBitmap(dib))
            {
                if (LosslessStaging)
                {
                    // 无损中间件：存 TIFF（LZW 压缩），交给后处理服务一次性编码成 JPEG。
                    // 这样最终那张 JPEG 只压一代（GDI+ 出 JPEG 会先抽成 4:2:0，服务端再 444 也补不回来）。
                    var tif = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Tiff.Guid);
                    if (BufferInMemory)
                    {
                        // 内存模式：编码到内存，不落盘（后处理直接发字节；失败时本地编码保底）
                        byte[] bytes;
                        using (var ms = new MemoryStream())
                        {
                            using (var epm = new EncoderParameters(1))
                            {
                                epm.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Compression,
                                                                    (long)EncoderValue.CompressionLZW);
                                bmp.Save(ms, tif, epm);
                            }
                            bytes = ms.ToArray();
                        }
                        int dpi = 200;
                        try { dpi = (int)Math.Round(bmp.HorizontalResolution); } catch { }
                        var cb = PageInMemory;
                        if (cb != null) { try { cb(bytes, dpi); } catch (Exception ex) { Log.W("[twain] 内存页回调异常：" + ex.Message); } }
                        return;
                    }
                    using (var ep = new EncoderParameters(1))
                    {
                        ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Compression,
                                                           (long)EncoderValue.CompressionLZW);
                        bmp.Save(path, tif, ep);
                    }
                    return;
                }
                int q = 40 + (jpegQuality - 1) * 9;               // 1..7 → 40..94
                var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
                using (var ep2 = new EncoderParameters(1))
                {
                    ep2.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)q);
                    bmp.Save(path, codec, ep2);
                }
            }
        }

        static Bitmap DibToBitmap(IntPtr dib)
        {
            int hdrSize = Marshal.ReadInt32(dib, 0);
            int width = Marshal.ReadInt32(dib, 4);
            int h = Marshal.ReadInt32(dib, 8);
            int bitCount = (ushort)Marshal.ReadInt16(dib, 14);
            int clrUsed = Marshal.ReadInt32(dib, 32);
            int dpiX = (int)Math.Round(Marshal.ReadInt32(dib, 24) * 0.0254);
            int dpiY = (int)Math.Round(Marshal.ReadInt32(dib, 28) * 0.0254);

            int stride = ((width * bitCount + 31) / 32) * 4;
            int palEntries = bitCount <= 8 ? (clrUsed > 0 ? clrUsed : 1 << bitCount) : 0;
            IntPtr bits = new IntPtr(dib.ToInt64() + hdrSize + palEntries * 4);
            PixelFormat pf = bitCount == 32 ? PixelFormat.Format32bppRgb
                           : bitCount == 24 ? PixelFormat.Format24bppRgb
                           : bitCount == 8 ? PixelFormat.Format8bppIndexed
                           : PixelFormat.Format1bppIndexed;
            var bmp = new Bitmap(width, Math.Abs(h), stride, pf, bits);
            if (bitCount <= 8)
            {
                var pal = bmp.Palette;
                int n = Math.Min(256, Math.Max(2, palEntries));
                for (int i = 0; i < n; i++)
                {
                    int b = Marshal.ReadByte(dib, hdrSize + i * 4);
                    int g = Marshal.ReadByte(dib, hdrSize + i * 4 + 1);
                    int r = Marshal.ReadByte(dib, hdrSize + i * 4 + 2);
                    pal.Entries[i] = Color.FromArgb(r, g, b);
                }
                bmp.Palette = pal;
            }
            if (h > 0) bmp.RotateFlip(RotateFlipType.RotateNoneFlipY);   // 正高度 = 自底向上
            // DIB 头里的分辨率没被 Bitmap 带过来，必须显式设置，否则一律是 96dpi
            try { if (dpiX > 0 && dpiY > 0) bmp.SetResolution(dpiX, dpiY); } catch { }
            return bmp;
        }
    }
}
