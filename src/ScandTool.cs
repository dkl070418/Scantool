using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using System.Xml;

namespace ScandTool
{
    static class Program
    {
        // 便携：工作目录跟着 exe 走（本机 exe 就在 H:\Software\Scand，行为不变）
        public static readonly string Base = ResolveBase();
        // ScandAll PRO 安装目录：按常见位置依次探测，不写死盘符
        public static readonly string AppDir = FindScandAllApp();
        public static readonly string ApiDir = Path.Combine(AppDir, "API");
        public static readonly string ProfileDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            @"ScandAllPRO\public_profiles");
        public const string ProfileName = "ScanTool";
        public const string ToolVersion = "1.1.6";            // 工具版本：能力快照会记录它，载入时用来提示版本差异

        // 32 位进程的用户地址空间上界：无 LAA = 0x7FFEFFFF（2 GB），有 LAA = 0xFFFEFFFF（4 GB）。
        // 内存缓冲、A3@300 大页都吃这个空间，所以环境检查里要显式报出来（v1.1.3）。
        [StructLayout(LayoutKind.Sequential)]
        struct SYSINFO_LAA
        {
            public ushort arch, reserved;
            public uint pageSize;
            public IntPtr minAddr;
            public IntPtr maxAddr;
            public IntPtr mask;
            public uint numProc, procType, granularity;
            public ushort level, revision;
        }
        [DllImport("kernel32.dll")] static extern void GetSystemInfo(out SYSINFO_LAA si);

        static string laaInfo = null;
        static bool? laaOk = null;
        public static string LaaInfo
        {
            get
            {
                if (laaInfo == null)
                {
                    try
                    {
                        var si = new SYSINFO_LAA();
                        GetSystemInfo(out si);
                        long max = unchecked((uint)si.maxAddr.ToInt64());
                        laaOk = max > 0x80000000L;
                        laaInfo = laaOk.Value ? "4 GB（LAA 已生效）" : "2 GB（LAA 未生效）";
                    }
                    catch { laaInfo = "未知"; laaOk = false; }
                }
                return laaInfo;
            }
        }
        public static bool LaaOk { get { var _ = LaaInfo; return laaOk == true; } }

        // 纸张大小 → 驱动能力：4386 ICAP_SUPPORTEDSIZES + 4368 ICAP_ORIENTATION
        //   A4 横向 = 4386=1(A4) + 4368=3(TWOR_LANDSCAPE)
        // 依据 2026-12-04 在 PaperStream IP 里存的两个预设逐项比对：
        //   FTS_EX000004（A4横向）与 FTS_EX000005（A4竖向）只差 cap4368（3 vs 0），其余差异与方向无关。
        // PaperSize 取值：0=A3 1=A4竖向 2=长页 3=A4横向（2 仍是长页，旧配置不会被解释错）
        public static void PaperCaps(int paperVal, out int supportedSize, out int orientation)
        {
            switch (paperVal)
            {
                case 1: supportedSize = 1; orientation = 0; break;      // A4 竖向
                case 3: supportedSize = 1; orientation = 3; break;      // A4 横向
                case 2: supportedSize = 0; orientation = 0; break;      // 长页（最大/自定义）
                default: supportedSize = 11; orientation = 0; break;    // A3
            }
        }

        public static string PaperName(int paperVal)
        {
            switch (paperVal)
            {
                case 1: return "A4竖向";
                case 3: return "A4横向";
                case 2: return "长页";
                default: return "A3";
            }
        }

        // 卷号校验（2026-12-08 起不再要求 7 位数字：任意内容都行）
        // 只拦 Windows 文件名本身的硬限制，否则 Path.Combine / 建目录会直接抛异常。
        public static bool ValidVolName(string vol, out string why)
        {
            why = "";
            if (string.IsNullOrEmpty(vol)) { why = "卷号不能为空。"; return false; }
            if (vol.Length > 64) { why = "卷号太长了（最多 64 个字符）。"; return false; }
            var bad = new List<char>();
            foreach (char c in vol)
                if (c < 32 || "\\/:*?\"<>|".IndexOf(c) >= 0) bad.Add(c);
            if (bad.Count > 0)
            {
                var parts = new List<string>();
                foreach (var c in bad) { string s = "‘" + c + "’"; if (!parts.Contains(s)) parts.Add(s); }
                why = "卷号里不能包含这些字符（Windows 文件名不允许）：" + string.Join(" ", parts.ToArray());
                return false;
            }
            if (vol.EndsWith(".") || vol.EndsWith(" "))
            {
                why = "卷号不能以点或空格结尾（Windows 文件名限制）。";
                return false;
            }
            return true;
        }

        // NTwain.dll 以嵌入资源随 exe 一起分发（单文件运行）：程序集解析失败时从内存加载它
        static Program()
        {
            AppDomain.CurrentDomain.AssemblyResolve += ResolveEmbeddedAssembly;
        }

        static Assembly ResolveEmbeddedAssembly(object sender, ResolveEventArgs e)
        {
            try
            {
                if (e.Name == null || e.Name.IndexOf("NTwain", StringComparison.OrdinalIgnoreCase) < 0) return null;
                var asm = Assembly.GetExecutingAssembly();
                using (var st = asm.GetManifestResourceStream("NTwain.dll"))
                {
                    if (st == null) { Log.W("[asm] 找不到嵌入的 NTwain.dll"); return null; }
                    var buf = new byte[st.Length];
                    int read = 0;
                    while (read < buf.Length)
                    {
                        int n = st.Read(buf, read, buf.Length - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    Log.W("[asm] 从嵌入资源加载 NTwain.dll（" + buf.Length + " 字节）");
                    return Assembly.Load(buf);
                }
            }
            catch (Exception ex) { Log.W("[asm] 加载嵌入的 NTwain.dll 失败：" + ex.Message); return null; }
        }

        static string ResolveBase()
        {
            try
            {
                string exeDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                if (!string.IsNullOrEmpty(exeDir)) return exeDir;
            }
            catch { }
            return @"H:\Software\Scand";
        }

        static string FindScandAllApp()
        {
            var cands = new List<string>();
            try
            {
                string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
                string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                if (!string.IsNullOrEmpty(pf86)) cands.Add(Path.Combine(pf86, @"fiScanner\ScandAll PRO"));
                if (!string.IsNullOrEmpty(pf)) cands.Add(Path.Combine(pf, @"fiScanner\ScandAll PRO"));
            }
            catch { }
            cands.Add(@"C:\Program Files (x86)\fiScanner\ScandAll PRO");
            foreach (var c in cands) { try { if (Directory.Exists(Path.Combine(c, "API"))) return c; } catch { } }
            return cands[cands.Count - 1];
        }
        public static readonly string LiveCaps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Fujitsu\iCube\FJIC4800.xml");
        public static readonly string TemplateDir = Path.Combine(Base, "template");
        public static readonly string StagingDir = Path.Combine(Base, "staging");
        public static readonly string ConfigDir = Path.Combine(Base, "config");
        public static readonly string LogDir = Path.Combine(Base, "logs");
        public static readonly string SnapDir = Path.Combine(Base, "caps");
        public static readonly string SavedDir = Path.Combine(SnapDir, "saved");   // 用户命名的能力快照（必须在 SnapDir 之后）
        public static readonly string ConfigFile = Path.Combine(ConfigDir, "config.ini");
        public static readonly string LogFile = Path.Combine(LogDir, "tool.log");

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool SetDllDirectory(string lpPathName);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool SetCurrentDirectory(string lpPathName);

        // ---- 进程完整性级别 ----
        // 以「受限（低完整性）」身份启动时（例如被某个沙箱/受限宿主拉起），
        // 写 C:\ProgramData\ScandAllPRO\public_profiles 会被拒绝、扫描仪也可能枚举不到，
        // 报错却是"访问被拒绝"，很难看出原因。启动时把级别打进日志。
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr h, uint acc, out IntPtr tok);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool GetTokenInformation(IntPtr tok, int cls, IntPtr buf, int len, out int ret);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("advapi32.dll")] static extern IntPtr GetSidSubAuthority(IntPtr sid, int idx);
        [DllImport("advapi32.dll")] static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);

        // 返回 0x1000=低 0x2000=中 0x3000=高 0x4000=系统；-1 = 读不到
        public static int IntegrityRid()
        {
            IntPtr tok = IntPtr.Zero, buf = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(GetCurrentProcess(), 0x0008, out tok)) return -1;
                buf = Marshal.AllocHGlobal(256);
                int need;
                if (!GetTokenInformation(tok, 25, buf, 256, out need)) return -1;   // 25 = TokenIntegrityLevel
                IntPtr sid = Marshal.ReadIntPtr(buf);
                int n = Marshal.ReadByte(GetSidSubAuthorityCount(sid), 0) - 1;
                return Marshal.ReadInt32(GetSidSubAuthority(sid, n), 0);
            }
            catch { return -1; }
            finally
            {
                if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
                if (tok != IntPtr.Zero) CloseHandle(tok);
            }
        }

        public static string IntegrityName(int rid)
        {
            if (rid < 0) return "未知";
            if (rid < 0x2000) return "低（受限）";
            if (rid < 0x3000) return "中";
            if (rid < 0x4000) return "高";
            return "系统";
        }

        // 往 ScandAll 配置目录写 .ini/.dsi。权限或占用问题在这里换成能看懂的说法，
        // 否则界面只显示一句"对路径…的访问被拒绝"，看不出是身份受限还是被 ScandAll 占着。
        public static void WriteProfile(string name, string text, Encoding enc)
        {
            string path = Path.Combine(ProfileDir, name);
            try { File.WriteAllText(path, text, enc); }
            catch (UnauthorizedAccessException ex)
            {
                int rid = IntegrityRid();
                string why = rid >= 0 && rid < 0x2000
                    ? "本程序以受限（低完整性）身份运行，不能写这个目录"
                    : "当前账户没有这个目录的写权限（或被安全软件挡住）";
                throw new Exception("写配置文件被拒绝：" + path + "　→ " + why +
                                    "。从资源管理器正常启动 ScandTool 再试。（原始错误：" + ex.Message + "）");
            }
            catch (IOException ex)
            {
                throw new Exception("配置文件被占用或写入失败：" + path +
                                    "。先关掉 ScandAll PRO（或点「清理 ScandAll 进程」）再试。（原始错误：" + ex.Message + "）");
            }
        }

        // ---- 把驱动设置窗口钉到固定位置/尺寸 ----
        // 自动化点击是按 UIA 坐标算的，窗口一移动/缩放就会点到窗口外（曾点到任务栏）。
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")]
        static extern bool EnumWindows(EnumProc cb, IntPtr l);
        delegate bool EnumProc(IntPtr h, IntPtr l);

        public const int DriverWinX = 0, DriverWinY = 0, DriverWinW = 760, DriverWinH = 1010;

        // 找标题以 PaperStream IP (TWAIN) 开头的窗口（Qt 顶层窗口，类名不稳定，按标题找）
        static IntPtr FindDriverWindow()
        {
            IntPtr found = IntPtr.Zero;
            EnumWindows((h, l) =>
            {
                var sb = new StringBuilder(512);
                GetWindowText(h, sb, 512);
                if (sb.ToString().StartsWith("PaperStream IP (TWAIN)")) { found = h; return false; }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        // 在驱动对话框出现后把它钉到固定位置（另起线程，因为主线程此时阻塞在原生调用里）
        public static void PinDriverWindowAsync()
        {
            var t = new Thread(() =>
            {
                try
                {
                    for (int i = 0; i < 120; i++)     // 最多等 24 秒
                    {
                        var h = FindDriverWindow();
                        if (h != IntPtr.Zero)
                        {
                            Thread.Sleep(400);         // 等它把自己摆好，再覆盖
                            SetWindowPos(h, IntPtr.Zero, DriverWinX, DriverWinY, DriverWinW, DriverWinH, 0x44);
                            Log.W("[driver] 驱动窗口已钉到 " + DriverWinX + "," + DriverWinY + " 尺寸 " + DriverWinW + "x" + DriverWinH);
                            return;
                        }
                        Thread.Sleep(200);
                    }
                    Log.W("[driver] 未找到驱动窗口，未能钉位置");
                }
                catch (Exception ex) { Log.W("[driver] 钉窗口失败：" + ex.Message); }
            });
            t.IsBackground = true;
            t.Start();
        }

        // ---- 单实例：把已在运行的窗口弹到前面 ----
        static Mutex instanceMutex;

        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, IntPtr pid);
        [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] static extern bool AttachThreadInput(uint a, uint b, bool att);

        static void ActivateRunningInstance()
        {
            IntPtr target = IntPtr.Zero;
            EnumWindows((h, l) =>
            {
                var sb = new StringBuilder(512);
                GetWindowText(h, sb, 512);
                if (sb.ToString().StartsWith("扫描控制台")) { target = h; return false; }
                return true;
            }, IntPtr.Zero);
            if (target == IntPtr.Zero) { Log.W("[main] 没找到已运行的窗口"); return; }

            if (IsIconic(target)) ShowWindow(target, 9);      // SW_RESTORE
            ShowWindow(target, 5);                            // SW_SHOW
            // 抢前台：AttachThreadInput 到当前前台线程，否则 SetForegroundWindow 常被系统忽略
            IntPtr fg = GetForegroundWindow();
            uint fgThread = fg == IntPtr.Zero ? 0 : GetWindowThreadProcessId(fg, IntPtr.Zero);
            uint me = GetCurrentThreadId();
            bool attached = fgThread != 0 && fgThread != me && AttachThreadInput(me, fgThread, true);
            SetForegroundWindow(target);
            BringWindowToTop(target);
            if (attached) AttachThreadInput(me, fgThread, false);
            Log.W("[main] 已把已运行的窗口抬到前台");
        }

        [STAThread]
        static void Main()
        {
            try
            {
                foreach (var d in new[] { Base, TemplateDir, StagingDir, ConfigDir, LogDir, SnapDir, SavedDir })
                    Directory.CreateDirectory(d);
                EnsureTemplates();
                // HTTP 后处理：第一次请求会触发 .NET 的代理自动探测（WPAD/IE 设置），实测能卡 8 秒。
                // 这里一次性关掉代理与期望-100，避免"测试连接"和扫描前预检莫名其妙超时。
                try
                {
                    ServicePointManager.Expect100Continue = false;
                    ServicePointManager.UseNagleAlgorithm = false;
                    ServicePointManager.DefaultConnectionLimit = 8;
                    WebRequest.DefaultWebProxy = null;
                }
                catch { }
                try
                {
                    var fi = new FileInfo(LogFile);
                    if (fi.Exists && fi.Length > 2 * 1024 * 1024)
                    {
                        string bak = Path.Combine(LogDir, "tool.1.log");
                        if (File.Exists(bak)) File.Delete(bak);
                        File.Move(LogFile, bak);
                    }
                }
                catch { }
                if (!File.Exists(Path.Combine(TemplateDir, "base.ini")) || !File.Exists(Path.Combine(TemplateDir, "base.dsi")))
                {
                    MessageBox.Show("缺少模板文件：\n" + TemplateDir, "扫描工具", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                SetDllDirectory(ApiDir);
                SetCurrentDirectory(AppDir);
                var argv = Environment.GetCommandLineArgs();
                if (argv.Length > 1 && argv[1] == "--selftest") { SelfTest.Run(argv.Length > 2 ? argv[2] : "scan"); return; }
                if (argv.Length > 1 && argv[1] == "--envcheck") { RunEnvCheckCli(); return; }

                // 单实例：GUI 只允许开一个；已经有实例就把它的窗口弹到最前面，本进程退出
                bool firstInstance;
                instanceMutex = new Mutex(true, @"Local\ScandTool_SingleInstance_v1", out firstInstance);
                if (!firstInstance)
                {
                    Log.W("[main] 已有实例在运行，尝试把它的窗口弹出来");
                    ActivateRunningInstance();
                    return;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm());
            }
            catch (Exception ex)
            {
                MessageBox.Show("启动失败：\n" + ex.Message, "扫描工具", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        // 模板以嵌入资源随 exe 分发：拷到哪都能自己补齐 template\base.ini / base.dsi（真正"带着走"）
        public static void EnsureTemplates()
        {
            foreach (var n in new[] { "base.ini", "base.dsi" })
            {
                string path = Path.Combine(TemplateDir, n);
                try
                {
                    if (File.Exists(path) && new FileInfo(path).Length > 0) continue;
                    var asm = Assembly.GetExecutingAssembly();
                    using (var st = asm.GetManifestResourceStream("tpl_" + n))
                    {
                        if (st == null) { Log.W("[setup] 缺少嵌入模板 tpl_" + n); continue; }
                        var buf = new byte[st.Length];
                        int read = 0;
                        while (read < buf.Length) { int k = st.Read(buf, read, buf.Length - read); if (k <= 0) break; read += k; }
                        Directory.CreateDirectory(TemplateDir);
                        File.WriteAllBytes(path, buf);
                        Log.W("[setup] 已从嵌入资源恢复模板：" + path + "（" + buf.Length + " 字节）");
                    }
                }
                catch (Exception ex) { Log.W("[setup] 恢复模板失败 " + path + "：" + ex.Message); }
            }
        }

        // 命令行环境自检：ScandTool.exe --envcheck（结果写 logs\envcheck.txt 与 tool.log）
        static void RunEnvCheckCli()
        {
            var c = new Cfg();
            c.Load();
            IScanEngine eng = new TwainScanner();
            try
            {
                eng.SetFilter(c.Get("ScannerFilter", "FUJITSU;fi-;PaperStream"));
                eng.Init();
            }
            catch (Exception ex) { Log.W("[envcheck] 引擎初始化失败：" + ex.Message); eng = null; }
            try
            {
                string report = EnvCheck.Format(EnvCheck.Run(eng, c, 0, "（命令行模式不探测能力表）", null));
                File.WriteAllText(Path.Combine(LogDir, "envcheck.txt"), report, Encoding.UTF8);
            }
            catch (Exception ex) { Log.W("[envcheck] 检查失败：" + ex.Message); }
            finally { try { if (eng != null) eng.Exit(); } catch { } }
            // 硬退出：跳过 AppDomain 关闭钩子，否则 NTwain 的 WPF 消息钩子在卸载时会抛"无效的窗口句柄"
            Process.GetCurrentProcess().Kill();   // 立即结束：跳过 NTwain/WPF 的 ProcessExit 钩子（否则报"无效的窗口句柄"）
        }
    }

    static class Log
    {
        static readonly object gate = new object();
        public static void W(string msg)
        {
            lock (gate)
            {
                try { File.AppendAllText(Program.LogFile, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + msg + Environment.NewLine, Encoding.UTF8); }
                catch { }
            }
        }
    }

    static class Caps
    {
        public static Dictionary<int, string> Read(string path)
        {
            var d = new Dictionary<int, string>();
            if (!File.Exists(path)) return d;
            var doc = new XmlDocument(); doc.Load(path);
            var nodes = doc.SelectNodes("/Capabilities/capability");
            if (nodes == null) return d;
            foreach (XmlNode n in nodes)
            {
                var idn = n.SelectSingleNode("name");
                int id; if (idn == null || !int.TryParse(idn.InnerText.Trim(), out id)) continue;
                var ve = n.SelectSingleNode("value"); var we = n.SelectSingleNode("whole"); var ie = n.SelectSingleNode("item");
                d[id] = ve != null ? ve.InnerText.Trim() : (we != null ? we.InnerText.Trim() : (ie != null ? "[..]" : ""));
            }
            return d;
        }
        // 把模板头（<version>/<scanner>）同步成驱动当前报告的版本与设备名。
        // 驱动升级后模板不必手改：材质化时自动跟随，避免 .dsi 版本号与已装驱动不一致。
        public static string SyncHeader(string dsi, string livePath, out string fromVer, out string toVer)
        {
            fromVer = toVer = null;
            try
            {
                var mv = Regex.Match(dsi, @"<version>([^<]*)</version>");
                if (mv.Success) fromVer = mv.Groups[1].Value.Trim();
                if (!File.Exists(livePath)) { toVer = fromVer; return dsi; }
                var doc = new XmlDocument(); doc.Load(livePath);
                var vn = doc.SelectSingleNode("/Capabilities/version");
                var sn = doc.SelectSingleNode("/Capabilities/scanner");
                string ver = vn == null ? null : vn.InnerText.Trim();
                string scn = sn == null ? null : sn.InnerText.Trim();
                if (ver != null && Regex.IsMatch(ver, @"^\d+(\.\d+)+$"))
                    dsi = Regex.Replace(dsi, @"<version>[^<]*</version>", "<version>" + ver + "</version>");
                if (!string.IsNullOrEmpty(scn))
                    dsi = Regex.Replace(dsi, @"<scanner>[^<]*</scanner>", "<scanner>" + scn.Replace("&", "&amp;").Replace("<", "&lt;") + "</scanner>");
                var mv2 = Regex.Match(dsi, @"<version>([^<]*)</version>");
                toVer = mv2.Success ? mv2.Groups[1].Value.Trim() : null;
            }
            catch { toVer = fromVer; }
            return dsi;
        }

        // 把 live（驱动当前状态）合并进指定文件并写回
        public static int MergeFile(string path, Dictionary<int, string> live, out List<string> changed)
        {
            changed = new List<string>();
            var doc = new XmlDocument();
            doc.PreserveWhitespace = true;
            doc.Load(path);
            var nodes = doc.SelectNodes("/Capabilities/capability");
            int n2 = 0;
            foreach (XmlNode n in nodes)
            {
                var idn = n.SelectSingleNode("name");
                int id; if (idn == null || !int.TryParse(idn.InnerText.Trim(), out id)) continue;
                string nv; if (!live.TryGetValue(id, out nv) || nv == "" || nv == "[..]") continue;
                var ve = n.SelectSingleNode("value"); var we = n.SelectSingleNode("whole");
                if (ve != null) { if (ve.InnerText.Trim() != nv) { changed.Add(id + ": " + ve.InnerText.Trim() + " -> " + nv); ve.InnerText = nv; n2++; } }
                else if (we != null) { if (we.InnerText.Trim() != nv) { changed.Add(id + ": " + we.InnerText.Trim() + " -> " + nv); we.InnerText = nv; n2++; } }
            }
            return n2;
        }
    }

    // 无界面自检：ScandTool.exe --selftest [scan|dialog]
    static class SelfTest
    {
        [StructLayout(LayoutKind.Sequential)]
        struct SYSINFO
        {
            public ushort arch, reserved;
            public uint pageSize;
            public IntPtr minAddr;
            public IntPtr maxAddr;
            public IntPtr mask;
            public uint numProc, procType, granularity;
            public ushort level, revision;
        }
        [DllImport("kernel32.dll")] static extern void GetSystemInfo(out SYSINFO si);

        public static void Run(string what)
        {
            var sb = new StringBuilder();
            string sf = Path.Combine(Program.LogDir, "selftest.txt");
            try { File.WriteAllText(sf, ""); } catch { }
            Action<string> w = s =>
            {
                string line = DateTime.Now.ToString("HH:mm:ss") + "  " + s;
                sb.AppendLine(line);
                Log.W("[selftest] " + s);
                try { File.AppendAllText(sf, line + Environment.NewLine, Encoding.UTF8); } catch { }
            };
            w("=== selftest start: " + what + " ===");
            if (what == "membuf")
            {
                // 内存缓冲自检：证明"页字节用完后能被 GC 收回去"，不会越积越多
                //   ScandTool.exe --selftest membuf [轮数]
                try
                {
                    int rounds = 120;
                    try
                    {
                        var argv = Environment.GetCommandLineArgs();
                        if (argv.Length > 3) int.TryParse(argv[3], out rounds);
                    }
                    catch { }
                    if (rounds < 10) rounds = 10;

                    // 找个真实页面做 TIFF 数据（没有就用合成的）
                    string src = null;
                    try
                    {
                        foreach (var d in Directory.GetDirectories(@"E:\扫描专区"))
                        {
                            var f = Directory.GetFiles(d, "*.jpg");
                            if (f.Length > 0) { src = f[0]; break; }
                        }
                    }
                    catch { }
                    byte[] tifBytes;
                    var tifCodec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == System.Drawing.Imaging.ImageFormat.Tiff.Guid);
                    if (src != null)
                    {
                        using (var bmp = new Bitmap(src))
                        using (var ms = new MemoryStream())
                        {
                            using (var ep = new EncoderParameters(1))
                            {
                                ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Compression, (long)EncoderValue.CompressionLZW);
                                bmp.Save(ms, tifCodec, ep);
                            }
                            tifBytes = ms.ToArray();
                        }
                        w("样本：真实页 " + Path.GetFileName(src) + " → TIFF " + (tifBytes.Length / 1024 / 1024) + " MB");
                    }
                    else
                    {
                        // 没找到真实页时，用合成图（A4 200dpi 白底 + 几条线）压成 TIFF。
                        // 不能拿随机字节冒充：随机数据不是合法 TIFF，后面"本地编码兜底"必然失败，
                        // 自检就变成假 FAIL（2026-12-04 扫完清空 E:\扫描专区 后踩到）。
                        using (var bmp = new Bitmap(1654, 2339, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
                        {
                            using (var g = Graphics.FromImage(bmp))
                            {
                                g.Clear(Color.White);
                                using (var pen = new Pen(Color.Black, 3))
                                    for (int y = 200; y < 2200; y += 120) g.DrawLine(pen, 150, y, 1500, y + 40);
                            }
                            // 下半张铺噪声：白纸压出来的 TIFF 只有几十 KB，缓冲测试就没什么意义了。
                            // 噪声让 LZW 压不动，得到几 MB 的页，才接近真实扫描（A4/200dpi ≈ 2~5.5 MB）。
                            try
                            {
                                var rect = new Rectangle(0, 1169, 1654, 1170);
                                var bd = bmp.LockBits(rect, ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                                try
                                {
                                    int n = Math.Abs(bd.Stride) * bd.Height;
                                    var buf = new byte[n];
                                    new Random(7).NextBytes(buf);
                                    Marshal.Copy(buf, 0, bd.Scan0, n);
                                }
                                finally { bmp.UnlockBits(bd); }
                            }
                            catch { }
                            try { bmp.SetResolution(200, 200); } catch { }
                            using (var ms = new MemoryStream())
                            {
                                using (var ep = new EncoderParameters(1))
                                {
                                    ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Compression, (long)EncoderValue.CompressionLZW);
                                    bmp.Save(ms, tifCodec, ep);
                                }
                                tifBytes = ms.ToArray();
                            }
                        }
                        w("样本：合成 A4/200dpi 图 → TIFF " + (tifBytes.Length / 1024) + " KB（没找到真实页）");
                    }

                    long baseMem = GC.GetTotalMemory(true);
                    long peak = baseMem;
                    int held = 0;
                    var queue = new List<byte[]>();
                    for (int i = 1; i <= rounds; i++)
                    {
                        queue.Add((byte[])tifBytes.Clone());    // 每轮一份独立拷贝（更接近真实：每页一个新数组）
                        held = queue.Count * (tifBytes.Length / (1024 * 1024));
                        if (i % 20 == 0)
                        {
                            long m = GC.GetTotalMemory(true);
                            if (m > peak) peak = m;
                            w("  第 " + i + " 轮：缓冲中 " + queue.Count + " 页（约 " + held + " MB），托管内存 " +
                              (m / 1024 / 1024) + " MB（基线 " + (baseMem / 1024 / 1024) + " MB，峰值 " + (peak / 1024 / 1024) + " MB）");
                        }
                        if (queue.Count >= 20) queue.Clear();   // 模拟处理完、释放引用
                    }
                    queue.Clear();
                    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                    long endMem = GC.GetTotalMemory(true);
                    long growth = (endMem - baseMem) / (1024 * 1024);
                    var p = Process.GetCurrentProcess();
                    p.Refresh();
                    w("收尾：托管内存 " + (endMem / 1024 / 1024) + " MB，增长 " + growth + " MB；进程工作集 " + (p.WorkingSet64 / 1024 / 1024) + " MB");

                    // 再用真实 TIFF 走一遍"本地编码兜底"，确认解码路径不漏句柄
                    string dir2 = Path.Combine(Program.Base, "temp");
                    Directory.CreateDirectory(dir2);
                    string outJpg = Path.Combine(dir2, "selftest-membuf.jpg");
                    string d3;
                    bool encOk = PostProcess.EncodeLocalToJpegFromBytes(tifBytes, outJpg, 200, 94, out d3);
                    w("字节→JPEG（本地兜底）: " + (encOk ? "PASS" : "FAIL") + "｜" + d3);
                    try { File.Delete(outJpg); } catch { }

                    bool pass = growth <= 40 && encOk;
                    w(pass ? "RESULT: PASS (membuf)" : "RESULT: FAIL (membuf)：内存增长 " + growth + " MB");
                }
                catch (Exception ex) { w("EXCEPTION: " + ex.GetType().Name + ": " + ex.Message); }
                finally { File.WriteAllText(Path.Combine(Program.LogDir, "selftest.txt"), sb.ToString(), Encoding.UTF8); }
                return;
            }
            if (what == "post")
            {
                // 后处理自检：不需要扫描仪，直接打服务/跑脚本的链路
                //   ScandTool.exe --selftest post [url] [一页 jpg]
                string url = @"http://192.168.1.202:18080/v1/deskew", file = null;
                try
                {
                    var argv = Environment.GetCommandLineArgs();
                    if (argv.Length > 3 && argv[3].Length > 0) url = argv[3];
                    if (argv.Length > 4 && argv[4].Length > 0) file = argv[4];
                }
                catch { }
                try
                {
                    w("目标：" + url);
                    string summary, json;
                    var sw = Stopwatch.StartNew();
                    bool ok = PostProcess.Healthz(url, 5000, out summary, out json);
                    sw.Stop();
                    w("healthz: " + (ok ? "PASS" : "FAIL") + "｜" + summary + "｜" + sw.ElapsedMilliseconds + " ms");
                    if (ok && json.Length > 0) w("healthz 原始回包：" + (json.Length > 400 ? json.Substring(0, 400) + "…" : json));

                    if (!string.IsNullOrEmpty(file) && File.Exists(file))
                    {
                        string detail;
                        byte[] image;
                        bool isTif = file.EndsWith(".tif", StringComparison.OrdinalIgnoreCase);
                        var sw2 = Stopwatch.StartNew();
                        bool ok2 = PostProcess.SendPage(url, file, "9999999", 1, 60000, out detail, out image,
                                                        isTif ? 200 : 0, isTif);
                        sw2.Stop();
                        w("送页: " + (ok2 ? "PASS" : "FAIL") + "｜" + detail + "｜" + sw2.ElapsedMilliseconds + " ms｜回图 " +
                          (image == null ? "无（服务认为无需改动）" : image.Length + " 字节"));

                        if (isTif)
                        {
                            // 无损中间件模式的收尾：写 .jpg（新文件）+ 本地编码兜底
                            string dir = Path.Combine(Program.Base, "temp");
                            Directory.CreateDirectory(dir);
                            if (image != null)
                            {
                                string jpg = Path.Combine(dir, "selftest-lossless.jpg");
                                string r1;
                                w("无损写盘: " + (PostProcess.WriteNewVerified(jpg, image, out r1) ? "PASS" : "FAIL") +
                                  "｜" + r1);
                            }
                            string jpg2 = Path.Combine(dir, "selftest-localencode.jpg");
                            string r2;
                            bool okLoc = PostProcess.EncodeLocalToJpeg(file, jpg2, 200, 94, out r2);
                            string dims = "";
                            if (okLoc) { try { using (var b = new Bitmap(jpg2)) dims = b.Width + "×" + b.Height + " @" + (int)b.HorizontalResolution + "dpi"; } catch { } }
                            w("本地编码兜底: " + (okLoc ? "PASS" : "FAIL") + "｜" + r2 + "｜" + dims);
                        }
                        else if (image != null)
                        {
                            string tmp = Path.Combine(Program.Base, "temp", "selftest-post-out.jpg");
                            Directory.CreateDirectory(Path.GetDirectoryName(tmp));
                            File.WriteAllBytes(tmp, image);
                            w("回图已存：" + tmp);
                            try
                            {
                                using (var bmp = new Bitmap(tmp))
                                    w("回图尺寸：" + bmp.Width + "×" + bmp.Height + "（能正常解码）");
                            }
                            catch (Exception ex) { w("回图解不开：" + ex.Message); }
                        }
                    }

                    // 反向用例：指向一个没人监听的端口，必须"优雅失败"而不是抛异常
                    string sum2;
                    string bad = @"http://127.0.0.1:9/v1/deskew";
                    bool ok3 = PostProcess.Healthz(bad, 2000, out sum2, out json);
                    w("不可用服务: " + (ok3 ? "FAIL（本该失败）" : "PASS（优雅失败）") + "｜" + sum2);

                    // 待处理清单（断网/断电后用来补跑的那份文件）
                    try
                    {
                        string pend = PostProcess.WritePendingList(Program.LogDir, "9999999",
                            new List<string> { @"E:\扫描专区\9999999\9999999-1.jpg", @"E:\扫描专区\9999999\9999999-2.jpg" });
                        bool exist = File.Exists(pend) && new FileInfo(pend).Length > 50;
                        w("待处理清单: " + (exist ? "PASS" : "FAIL") + "｜" + pend);
                        if (exist) File.Delete(pend);
                    }
                    catch (Exception ex) { w("待处理清单异常：" + ex.Message); }
                    w(ok && !ok3 ? "RESULT: PASS (post)" : "RESULT: CHECK ABOVE (post)");
                }
                catch (Exception ex) { w("EXCEPTION: " + ex.GetType().Name + ": " + ex.Message); }
                finally { File.WriteAllText(Path.Combine(Program.LogDir, "selftest.txt"), sb.ToString(), Encoding.UTF8); }
                return;
            }
            if (what == "archive")
            {
                // 归档自检：不接扫描仪，用假文件验证「边扫边归档」的命名规则、页号连续性、防撞名
                string root = Path.Combine(Program.Base, "temp", "selftest-archive");
                try
                {
                    if (Directory.Exists(root)) Directory.Delete(root, true);
                    string staging = Path.Combine(root, "staging");
                    Directory.CreateDirectory(staging);
                    const string vol = "9999999";
                    int total = 25;
                    for (int i = 1; i <= total; i++)
                        File.WriteAllText(Path.Combine(staging, i.ToString("0000") + ".jpg"), "fake-page-" + i);

                    // 场景 1：每 10 页归档一次（10 + 10 + 5），起始页号 100
                    string target = Path.Combine(root, "out", vol);
                    int page = 100, lastPage = 99;
                    var failed = new List<string>();
                    var all = Directory.GetFiles(staging)
                        .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase).ToList();
                    foreach (var chunk in new[] { 10, 10, 5 })
                    {
                        var part = all.Take(chunk).ToList();
                        all = all.Skip(chunk).ToList();
                        var dsts = Archiver.Flush(part, target, vol, ref page, ref lastPage, failed);
                        w("flush " + part.Count + " 页 → 成功 " + dsts.Count + "，下一页号 " + page + "，本批末页 " + lastPage);
                    }
                    var got = Directory.GetFiles(target).Select(Path.GetFileName)
                        .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
                    var expect = Enumerable.Range(100, total).Select(n => vol + "-" + n + ".jpg").ToList();
                    bool okCount = got.Count == total;
                    bool okSeq = got.SequenceEqual(expect);
                    bool okStaging = Directory.GetFiles(staging).Length == 0;
                    w("产物 " + got.Count + " 个（期望 " + total + "）首尾 " + (got.Count > 0 ? got.First() + " … " + got.Last() : "<空>"));
                    w("页号连续=" + okSeq + " 暂存区已清空=" + okStaging + " 失败=" + failed.Count);

                    // 场景 2：目标目录里已经有 9999999-100.jpg，应从 101 开始接着放（不能覆盖）
                    string target2 = Path.Combine(root, "out2", vol);
                    Directory.CreateDirectory(target2);
                    File.WriteAllText(Path.Combine(target2, vol + "-100.jpg"), "existing");
                    for (int i = 1; i <= 2; i++)
                        File.WriteAllText(Path.Combine(staging, i.ToString("0000") + ".jpg"), "again-" + i);
                    int p2 = 100, l2 = 99;
                    var f2 = new List<string>();
                    var d2 = Archiver.Flush(Directory.GetFiles(staging).OrderBy(x => x).ToList(), target2, vol, ref p2, ref l2, f2);
                    var got2 = Directory.GetFiles(target2).Select(Path.GetFileName).OrderBy(x => x).ToList();
                    bool okNoOverwrite = got2.Contains(vol + "-100.jpg") && got2.Contains(vol + "-101.jpg") && got2.Contains(vol + "-102.jpg")
                                         && File.ReadAllText(Path.Combine(target2, vol + "-100.jpg")) == "existing";
                    w("撞名处理：产物 " + string.Join(",", got2) + "　原有页未被覆盖=" + okNoOverwrite);

                    bool pass = okCount && okSeq && okStaging && failed.Count == 0 && okNoOverwrite;

                    // 场景 3：无损中间件命名（.tif），且已有同名 .jpg 时要跳号
                    string target3 = Path.Combine(root, "out3", vol);
                    Directory.CreateDirectory(target3);
                    File.WriteAllText(Path.Combine(target3, vol + "-1.jpg"), "existing");
                    for (int i = 1; i <= 2; i++)
                        File.WriteAllText(Path.Combine(staging, i.ToString("0000") + ".tif"), "tif-" + i);
                    int p3 = 1, l3 = 0;
                    var f3 = new List<string>();
                    var d3 = Archiver.Flush(Directory.GetFiles(staging).OrderBy(x => x).ToList(), target3, vol, ref p3, ref l3, f3, ".tif");
                    var got3 = d3.Select(Path.GetFileName).OrderBy(x => x).ToList();
                    bool okTif = got3.Count == 2 && got3.All(x => x.EndsWith(".tif")) &&
                                 got3.Contains(vol + "-2.tif") && got3.Contains(vol + "-3.tif");
                    w("无损命名：产物 " + string.Join(",", got3) + "　（已有 " + vol + "-1.jpg）规则正确=" + okTif);
                    pass = pass && okTif;

                    w(pass ? "RESULT: PASS (archive)" : "RESULT: FAIL (archive)");
                }
                catch (Exception ex) { w("EXCEPTION: " + ex.GetType().Name + ": " + ex.Message); }
                finally
                {
                    try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
                    File.WriteAllText(Path.Combine(Program.LogDir, "selftest.txt"), sb.ToString(), Encoding.UTF8);
                }
                return;
            }
            if (what == "twain")
            {
                // 纯驱动自检：开 DSM、列数据源、把 base.dsi 用 CUSTOMDSDATA 下发（不需要纸、不启动扫描）
                try
                {
                    w("engine: TWAIN direct (NTwain)");
                    var t = new TwainScanner();
                    t.Init(); w("Init OK");
                    var names = t.ListScanners(IntPtr.Zero);
                    w("sources(" + names.Length + "): " + string.Join(" | ", names));
                    if (names.Length == 0) { w("RESULT: FAIL (no source)"); return; }
                    t.SetScannerName(names.FirstOrDefault(n => n.IndexOf("PaperStream", StringComparison.OrdinalIgnoreCase) >= 0) ?? names[0]);
                    string dsi = File.ReadAllText(Path.Combine(Program.TemplateDir, "base.dsi"), Encoding.UTF8);
                    t.ApplyProfileXml(dsi);
                    w("about to push custom ds data (" + dsi.Length + " chars)");
                    var dsProbe = typeof(TwainScanner).GetMethod("PushCustomDsDataForTest", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                    var msg = dsProbe.Invoke(t, null);
                    w("push result: " + msg);
                    t.Exit();
                    w("RESULT: PASS (twain)");
                }
                catch (Exception ex) { w("EXCEPTION: " + ex.Message); }
                finally { File.WriteAllText(Path.Combine(Program.LogDir, "selftest.txt"), sb.ToString(), Encoding.UTF8); }
                return;
            }
            if (what == "hwlog")
            {
                // 驱动硬件错误日志自检：ScandTool.exe --selftest hwlog
                // 验证"能不能从 ftErlog.log 里取出本批那一条并翻成中文"，同时量一下它的开销。
                try
                {
                    w("驱动日志：" + DriverHw.LogFile + "（存在=" + File.Exists(DriverHw.LogFile) + "）");
                    w("最近 30 天最后一条：" + (DriverHw.LastSince(DateTime.Now.AddDays(-30)) ?? "<没有>"));
                    w("最近 1 秒内：" + (DriverHw.LastSince(DateTime.Now.AddMilliseconds(-1000)) ?? "<没有>"));

                    var sw = Stopwatch.StartNew();
                    for (int i = 0; i < 1000; i++) DriverHw.LastSince(DateTime.Now.AddDays(1));   // 必然短路
                    sw.Stop();
                    w("1000 次「文件没动过」短路：共 " + sw.Elapsed.TotalMilliseconds.ToString("0.0") +
                      " ms，平均 " + (sw.Elapsed.TotalMilliseconds / 1000).ToString("0.0000") + " ms/次");

                    sw = Stopwatch.StartNew();
                    for (int i = 0; i < 100; i++) DriverHw.LastSince(DateTime.Now.AddDays(-30));  // 真读尾部 8KB + 解析
                    sw.Stop();
                    w("100 次「真读尾部 8KB + 解析」：共 " + sw.Elapsed.TotalMilliseconds.ToString("0.0") +
                      " ms，平均 " + (sw.Elapsed.TotalMilliseconds / 100).ToString("0.000") + " ms/次");

                    sw = Stopwatch.StartNew();
                    for (int i = 0; i < 100; i++) DriverWait.FindDialogs();
                    sw.Stop();
                    w("100 次 FindDialogs（枚举窗口）：共 " + sw.Elapsed.TotalMilliseconds.ToString("0.0") +
                      " ms，平均 " + (sw.Elapsed.TotalMilliseconds / 100).ToString("0.000") + " ms/次");

                    w("RESULT: PASS (hwlog)");
                }
                catch (Exception ex) { w("RESULT: FAIL (hwlog)：" + ex.Message); }
                finally { File.WriteAllText(Path.Combine(Program.LogDir, "selftest.txt"), sb.ToString(), Encoding.UTF8); }
                return;
            }

            if (what == "waitdlg")
            {
                // 假驱动框自检（不需要扫描仪）：自己造一个标题为「PaperStream IP」的窗口，验证 P0 那条链路
                //   1) FindDialogs 看得见它  2) Classify 认出「确定」= 错误框  3) ClickButton 真能点掉
                try
                {
                    IntPtr fakeHwnd = IntPtr.Zero;
                    var th = new Thread(() =>
                    {
                        try
                        {
                            var f = new Form
                            {
                                Text = "PaperStream IP",
                                Width = 420,
                                Height = 170,
                                StartPosition = FormStartPosition.Manual,
                                Location = new Point(80, 80)
                            };
                            var b = new Button { Text = "确定", Left = 300, Top = 80, Width = 90, Height = 30 };
                            b.Click += (s2, e2) => { try { f.Close(); } catch { } };
                            f.Controls.Add(b);
                            f.Shown += (s2, e2) => { try { fakeHwnd = f.Handle; } catch { } };
                            Application.Run(f);
                        }
                        catch (Exception ex) { Log.W("[selftest] 假框线程异常：" + ex.Message); }
                    });
                    th.SetApartmentState(ApartmentState.STA);
                    th.IsBackground = true;
                    th.Start();
                    Thread.Sleep(1500);

                    var found = DriverWait.FindDialogs();
                    w("FindDialogs 看到 " + found.Count + " 个「PaperStream IP」框（期望 ≥1）");
                    if (found.Count == 0) { w("RESULT: FAIL (waitdlg)：没看到自造的框"); }
                    else
                    {
                        IntPtr h = fakeHwnd != IntPtr.Zero ? fakeHwnd : found[found.Count - 1];
                        string kind = DriverWait.Classify(h);
                        w("识别类型：" + (kind == "" ? "<空>" : kind) + "（期望 error）");
                        bool clicked = DriverWait.ClickButton(h, "确定", "OK");
                        w("点「确定」：" + (clicked ? "成功" : "失败"));
                        Thread.Sleep(600);
                        w("点完剩余的框：" + DriverWait.FindDialogs().Count + " 个（期望 0）");

                        // 第二个假框：确定+取消（像驱动设置窗）→ 必须判成 dialog，不能被当成硬件错误框
                        IntPtr h2 = IntPtr.Zero;
                        var th2 = new Thread(() =>
                        {
                            try
                            {
                                var f2 = new Form
                                {
                                    Text = "PaperStream IP",
                                    Width = 420,
                                    Height = 170,
                                    StartPosition = FormStartPosition.Manual,
                                    Location = new Point(120, 140)
                                };
                                var ok2 = new Button { Text = "确定", Left = 190, Top = 80, Width = 90, Height = 30 };
                                var cc2 = new Button { Text = "取消", Left = 300, Top = 80, Width = 90, Height = 30 };
                                ok2.Click += (s2, e2) => { try { f2.Close(); } catch { } };
                                cc2.Click += (s2, e2) => { try { f2.Close(); } catch { } };
                                f2.Controls.Add(ok2);
                                f2.Controls.Add(cc2);
                                f2.Shown += (s2, e2) => { try { h2 = f2.Handle; } catch { } };
                                Application.Run(f2);
                            }
                            catch (Exception ex) { Log.W("[selftest] 假框2线程异常：" + ex.Message); }
                        });
                        th2.SetApartmentState(ApartmentState.STA);
                        th2.IsBackground = true;
                        th2.Start();
                        Thread.Sleep(1500);
                        string kind2 = h2 != IntPtr.Zero ? DriverWait.Classify(h2) : "<没拿到句柄>";
                        w("识别「确定+取消」框：" + (kind2 == "" ? "<空>" : kind2) + "（期望 dialog）");
                        if (h2 != IntPtr.Zero) DriverWait.ClickButton(h2, "取消", "Cancel");
                        Thread.Sleep(600);

                        bool pass = (kind == "error") && clicked && (kind2 == "dialog");
                        w(pass ? "RESULT: PASS (waitdlg)" : "RESULT: FAIL (waitdlg)");
                    }
                }
                catch (Exception ex) { w("RESULT: FAIL (waitdlg)：" + ex.Message); }
                finally { File.WriteAllText(Path.Combine(Program.LogDir, "selftest.txt"), sb.ToString(), Encoding.UTF8); }
                return;
            }

            if (what == "volname")
            {
                // 卷号校验自检：ScandTool.exe --selftest volname
                // 2026-12-08 起卷号不再要求 7 位数字，只拦 Windows 文件名本身的非法字符。
                try
                {
                    var ok = new[] { "1805960", "TEST-2026", "扫描2026A", "a b", "X", "2026_12-08 归档" };
                    var bad = new[] { "", "a/b", "a\\b", "a?b", "a*b", "a|b", "a:b", "a\"b", "a<b", "a>b", "trail.", "trail ", new string('x', 65) };
                    bool all = true;
                    foreach (var s in ok)
                    {
                        string why;
                        bool good = Program.ValidVolName(s, out why);
                        if (!good) all = false;
                        w("  应通过: 「" + s + "」→ " + (good ? "通过" : "被拦：" + why));
                    }
                    foreach (var s in bad)
                    {
                        string why;
                        bool good = Program.ValidVolName(s, out why);
                        if (good) all = false;
                        w("  应拦截: 「" + (s.Length > 12 ? s.Substring(0, 12) + "…" : s) + "」→ " + (good ? "错误地通过" : "拦截：" + why));
                    }
                    w(all ? "RESULT: PASS (volname)" : "RESULT: FAIL (volname)：有判错的用例");
                }
                catch (Exception ex) { w("RESULT: FAIL (volname)：" + ex.Message); }
                finally { File.WriteAllText(Path.Combine(Program.LogDir, "selftest.txt"), sb.ToString(), Encoding.UTF8); }
                return;
            }

            if (what == "paper")
            {
                // 纸张映射自检：ScandTool.exe --selftest paper
                // 只验证"界面选项 → config 值 → 驱动 cap"这条换算，不需要扫描仪。
                try
                {
                    w("界面下拉（顺序）→ config PaperSize → 驱动 cap4386 / cap4368");
                    var uiText = new[] { "A3", "A4竖向", "A4横向", "长页" };
                    var uiVal = new[] { 0, 1, 3, 2 };
                    for (int i = 0; i < uiText.Length; i++)
                    {
                        int size, orient;
                        Program.PaperCaps(uiVal[i], out size, out orient);
                        w("  [" + i + "] " + uiText[i] + " → PaperSize=" + uiVal[i] +
                          " → 4386=" + size + " 4368=" + orient + "（" + Program.PaperName(uiVal[i]) + "）");
                    }
                    int s1, o1, s3, o3;
                    Program.PaperCaps(1, out s1, out o1);
                    Program.PaperCaps(3, out s3, out o3);
                    bool ok = (s1 == 1 && o1 == 0) && (s3 == 1 && o3 == 3);
                    w(ok ? "RESULT: PASS (paper)" : "RESULT: FAIL (paper)：A4竖向/A4横向 的 cap 组合不对");
                }
                catch (Exception ex) { w("RESULT: FAIL (paper)：" + ex.Message); }
                finally { File.WriteAllText(Path.Combine(Program.LogDir, "selftest.txt"), sb.ToString(), Encoding.UTF8); }
                return;
            }

            if (what == "memlimit")
            {
                // 地址空间自检：ScandTool.exe --selftest memlimit
                // 用来证明 LARGE_ADDRESS_AWARE 真的生效（2 GB → 4 GB），以及实际能吃到多少。
                // 会真的申请内存，最多 3 GB；只在排查 OOM 时手动跑。
                try
                {
                    var si = new SYSINFO();
                    GetSystemInfo(out si);
                    // 64 位系统上 32 位进程的 lpMaximumApplicationAddress 会被符号扩展：
                    // 无 LAA = 0xFFFFFFFFFFFEFFFF（低 32 位 0x7FFEFFFF），有 LAA = 0xFFFFFFFFFFFFEFFFF 的低 32 位 0xFFFEFFFF
                    long max = unchecked((uint)si.maxAddr.ToInt64());
                    w("32 位进程=" + (!Environment.Is64BitProcess) + "　用户地址空间上界=0x" + max.ToString("X") +
                      "（约 " + (max >> 30) + " GB）");
                    w(max > 0x80000000L ? "→ LAA 已生效（4 GB 地址空间）" : "→ 仍是 2 GB 上限（LAA 未生效！）");

                    long total = 0;
                    const int Block = 64 * 1024 * 1024;
                    const long Cap = 3L * 1024 * 1024 * 1024;
                    var hold = new List<byte[]>();
                    try
                    {
                        while (total < Cap)
                        {
                            var b = new byte[Block];
                            b[0] = 1; b[Block - 1] = 1;      // 真提交，别让系统只留虚拟地址
                            hold.Add(b);
                            total += Block;
                        }
                    }
                    catch (OutOfMemoryException) { }
                    w("实际可申请：约 " + (total >> 20) + " MB（上限测试封顶 " + (Cap >> 20) + " MB）");
                    hold.Clear();
                    w("RESULT: PASS (memlimit)");
                }
                catch (Exception ex) { w("RESULT: FAIL (memlimit)：" + ex.Message); }
                finally { File.WriteAllText(Path.Combine(Program.LogDir, "selftest.txt"), sb.ToString(), Encoding.UTF8); }
                return;
            }

            try
            {
                // 1. 生成 ScanTool 配置（200dpi -> staging）
                string dsi = File.ReadAllText(Path.Combine(Program.TemplateDir, "base.dsi"), Encoding.UTF8);
                dsi = Regex.Replace(dsi, @"(<name>437[67]</name><containerType>\d+</containerType><valueType>\d+</valueType><whole>)\d+(</whole>)",
                                    m => m.Groups[1].Value + "200" + m.Groups[2].Value);
                Program.WriteProfile(Program.ProfileName + ".dsi", dsi, new UTF8Encoding(false));
                string ini = File.ReadAllText(Path.Combine(Program.TemplateDir, "base.ini"), Encoding.GetEncoding(936));
                ini = Regex.Replace(ini, @"(?m)^PROFILENAME=.*$", "PROFILENAME=" + Program.ProfileName);
                ini = Regex.Replace(ini, @"(?m)^SCANCONTINUE=.*$", "SCANCONTINUE=0");
                Program.WriteProfile(Program.ProfileName + ".ini", ini, Encoding.GetEncoding(936));
                w("profile materialized (200dpi)");

                // 2. API
                var s = new Scanner();
                s.Init(); w("Init OK");
                w("profiles: " + string.Join(", ", s.ListProfiles()));

                // 3. 正确顺序：Load -> 枚举 -> 覆盖名字
                s.LoadProfile(Program.ProfileName); w("Load OK");
                w("ScannerName after load: [" + s.GetScannerNameRaw() + "]");
                s.SetJPEGQuality(6); w("SetJPEGQuality(6) OK");
                using (var f = new Form { Text = "selftest", Width = 200, Height = 100 })
                {
                    IntPtr h = f.Handle;
                    w("owner handle = " + h);
                    var list = s.ListScanners(h);
                    w("scanners: " + (list == null ? "<null>" : string.Join(", ", list)));
                    if (list == null || list.Length == 0) { w("RESULT: FAIL (no scanner)"); return; }
                    s.SetScannerName(list[0]);
                    w("ScannerName forced: [" + s.GetScannerNameRaw() + "]");

                    if (what == "dialog")
                    {
                        w("opening driver dialog (blocks until closed) ...");
                        s.ShowDriverDialog(h);
                        w("RESULT: dialog closed normally");
                    }
                    else
                    {
                        w("RESULT: PASS (all pre-scan steps OK)");
                    }
                }
            }
            catch (Exception ex) { w("EXCEPTION: " + Scanner.Describe(ex)); }
            finally
            {
                File.WriteAllText(Path.Combine(Program.LogDir, "selftest.txt"), sb.ToString(), Encoding.UTF8);
            }
        }
    }

    // ---------------- 环境自检：驱动、依赖、目录、配置是否齐全 ----------------
    static class EnvCheck
    {
        public class Item
        {
            public string Level;      // OK / WARN / FAIL / INFO
            public string Text;
            public Item(string l, string t) { Level = l; Text = t; }
        }

        static void Add(List<Item> list, string level, string text) { list.Add(new Item(level, text)); Log.W("[envcheck] " + level + " " + text); }

        static string Ver(string path)
        {
            try { if (!File.Exists(path)) return null; return FileVersionInfo.GetVersionInfo(path).FileVersion; }
            catch { return null; }
        }

        static bool Writable(string dir)
        {
            try
            {
                Directory.CreateDirectory(dir);
                string probe = Path.Combine(dir, ".write-test-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                File.WriteAllText(probe, "x");
                File.Delete(probe);
                return true;
            }
            catch { return false; }
        }

        public static List<Item> Run(IScanEngine engine, Cfg cfg, int capCount, string capSource, string hotkeyInfo = null)
        {
            var L = new List<Item>();
            // 1) 本体
            string exe = Application.ExecutablePath;
            Add(L, "OK", "程序：" + exe + "　版本 " + Program.ToolVersion + "　" + (new FileInfo(exe).Length / 1024) + " KB");
            // 地址空间：内存缓冲/A3 大页能不能扛，全看这个（v1.1.3 起 build.ps1 自动打 LAA）
            Add(L, Program.LaaOk ? "OK" : "WARN", "进程地址空间：" + Program.LaaInfo +
                (Program.LaaOk ? "" : "　→ 只有 2 GB，内存缓冲 + A3@300 容易 GDI+ 内存不足；请用 tools\\build.ps1 重新编译"));
            Add(L, "OK", "数据目录（跟 exe 走）：" + Program.Base);
            int rid = Program.IntegrityRid();
            Add(L, rid >= 0 && rid < 0x2000 ? "WARN" : "OK",
                "进程完整性级别：" + Program.IntegrityName(rid) + (rid >= 0 && rid < 0x2000 ? "（受限，可能写不了系统目录 / 枚举不到扫描仪，建议从资源管理器正常启动）" : ""));

            // 2) 引擎
            string wantEngine = (cfg.Get("Engine", "twain") ?? "twain");
            Add(L, "OK", "扫描引擎：配置 Engine=" + wantEngine + "，实际使用 " + (engine == null ? "（未初始化）" : engine.EngineName));

            // 3) TWAIN 组件
            string dsm1 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "twain_32.dll");
            string dsm2 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"SysWOW64\TWAINDSM.dll");
            string v1 = Ver(dsm1), v2 = Ver(dsm2);
            if (v2 != null) Add(L, "OK", "TWAIN DSM：" + dsm2 + "（" + v2 + "）");
            else if (v1 != null) Add(L, "WARN", "TWAIN DSM：只有旧版 " + dsm1 + "（" + v1 + "），没有 TWAINDSM.dll");
            else Add(L, "FAIL", "找不到 TWAIN DSM（twain_32.dll / TWAINDSM.dll 都没有）");

            string[] dsFiles = { @"C:\Windows\twain_32\Fjicube\Fjic4800.ds", @"C:\Windows\twain_32\Fjicube" };
            bool dsFound = false;
            try { dsFound = Directory.Exists(dsFiles[1]) && Directory.GetFiles(dsFiles[1], "*.ds").Length > 0; } catch { }
            Add(L, dsFound ? "OK" : "WARN", dsFound ? "PaperStream 数据源：" + dsFiles[1] + " 下有 " + Directory.GetFiles(dsFiles[1], "*.ds").Length + " 个 .ds（含 fi-7460 的 Fjic4800.ds）" : "没找到 C:\\Windows\\twain_32\\Fjicube\\ 下的数据源文件（驱动可能没装好）");

            // 4) 驱动服务 / 运行时镜像 / 设置槽
            try
            {
                var svc = System.ServiceProcess.ServiceController.GetServices().FirstOrDefault(x => x.ServiceName == "FJTWSVIC");
                if (svc == null) Add(L, "WARN", "驱动服务 FJTWSVIC 未注册（若确认只装了驱动，可能服务名不同）");
                else Add(L, svc.Status == System.ServiceProcess.ServiceControllerStatus.Running ? "OK" : "WARN", "驱动服务 FJTWSVIC：" + svc.Status);
            }
            catch (Exception ex) { Add(L, "WARN", "查询驱动服务失败：" + ex.Message); }

            if (File.Exists(Program.LiveCaps))
            {
                string ver = Regex.Match(File.ReadAllText(Program.LiveCaps, Encoding.UTF8), "<version>([^<]*)</version>").Groups[1].Value;
                string scan = Regex.Match(File.ReadAllText(Program.LiveCaps, Encoding.UTF8), "<scanner>([^<]*)</scanner>").Groups[1].Value;
                Add(L, "OK", "驱动运行时镜像：" + Program.LiveCaps + "（驱动 " + ver + " / " + scan + "）");
            }
            else Add(L, "WARN", "驱动运行时镜像不存在：" + Program.LiveCaps + "（打开一次 PaperStream 设置后才会生成，能力灰显会退化为按 FTS 槽探测）");

            try
            {
                string fts = @"C:\ProgramData\Fujitsu\iCube\FTS";
                int n = Directory.Exists(fts) ? Directory.GetFiles(fts, "FTS_EX*.xml").Length : 0;
                Add(L, n > 0 ? "OK" : "WARN", "驱动设置槽：" + fts + " 下 " + n + " 个 FTS_EX*.xml");
            }
            catch (Exception ex) { Add(L, "WARN", "读取驱动设置槽失败：" + ex.Message); }

            // 5) 能力探测
            Add(L, capCount > 20 ? "OK" : "WARN", "能力探测：" + capCount + " 项，来源 " + (string.IsNullOrEmpty(capSource) ? "<未知>" : capSource));

            // 5b) 全局热键状态
            if (!string.IsNullOrEmpty(hotkeyInfo))
                foreach (var line in hotkeyInfo.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    Add(L, "INFO", line.TrimEnd());

            // 6) 数据源枚举
            if (engine != null)
            {
                try
                {
                    var names = engine.ListScanners(IntPtr.Zero);
                    Add(L, names != null && names.Length > 0 ? "OK" : "FAIL",
                        "数据源枚举：" + (names == null || names.Length == 0 ? "0 台（扫描仪没开机？驱动没装好？）" : names.Length + " 台 → " + string.Join(" | ", names)));
                    string saved = cfg.Get("Scanner", "");
                    if (!string.IsNullOrEmpty(saved) && names != null && names.Length > 0)
                        Add(L, names.Contains(saved) ? "OK" : "WARN", "配置里的扫描仪「" + saved + "」" + (names.Contains(saved) ? "在列表中" : "不在列表中（扫描时会改用第一台并记日志）"));
                }
                catch (Exception ex) { Add(L, "FAIL", "数据源枚举失败：" + ex.Message); }
            }

            // 7) 模板与配置
            foreach (var n in new[] { "base.ini", "base.dsi" })
            {
                string p = Path.Combine(Program.TemplateDir, n);
                if (File.Exists(p) && new FileInfo(p).Length > 0) Add(L, "OK", "模板：" + p + "（" + new FileInfo(p).Length + " 字节）");
                else Add(L, "FAIL", "模板缺失：" + p + "（嵌入资源会自动补，重启一次程序即可）");
            }
            try
            {
                string dsi = File.ReadAllText(Path.Combine(Program.TemplateDir, "base.dsi"), Encoding.UTF8);
                string tv = Regex.Match(dsi, "<version>([^<]*)</version>").Groups[1].Value;
                string driveVer = File.Exists(Program.LiveCaps) ? Regex.Match(File.ReadAllText(Program.LiveCaps, Encoding.UTF8), "<version>([^<]*)</version>").Groups[1].Value : "";
                if (!string.IsNullOrEmpty(driveVer) && !string.IsNullOrEmpty(tv) && tv != driveVer)
                    Add(L, "WARN", "模板头版本与驱动不一致：模板 " + tv + " / 驱动 " + driveVer + "（每次扫描会自动同步，一般不用管）");
                else if (!string.IsNullOrEmpty(tv)) Add(L, "OK", "模板版本：兼容驱动 " + tv);
            }
            catch { }

            if (File.Exists(Program.ConfigFile)) Add(L, "OK", "配置：" + Program.ConfigFile + "（" + new FileInfo(Program.ConfigFile).Length + " 字节）");
            else Add(L, "WARN", "配置不存在：" + Program.ConfigFile + "（下次启动会用默认值并自动生成）");
            if (cfg != null)
            {
                string vol = cfg.Get("Volume", "1804341");
                string volWhy;
                bool volOk = Program.ValidVolName(vol, out volWhy);
                Add(L, volOk ? "OK" : "WARN", "当前卷号：" + vol + (volOk ? "" : "（" + volWhy + "）"));
                string root = cfg.Get("OutRoot", @"E:\扫描专区");
                Add(L, Writable(root) ? "OK" : "FAIL", "输出根目录：" + root + (Writable(root) ? "（可写）" : "（不可写/不存在，无法归档）"));
            }

            // 8) 工作目录可写
            foreach (var pair in new[] { new[] { "config", Program.ConfigDir }, new[] { "logs", Program.LogDir }, new[] { "staging", Program.StagingDir }, new[] { "caps", Program.SnapDir } })
                Add(L, Writable(pair[1]) ? "OK" : "FAIL", "目录 " + pair[0] + "：" + pair[1] + (Writable(pair[1]) ? "" : "（不可写）"));

            // 9) 暂存区残留
            try
            {
                int left = Directory.Exists(Program.StagingDir)
                    ? Directory.GetFiles(Program.StagingDir).Count(f => Regex.IsMatch(Path.GetExtension(f), @"\.(jpe?g|tif?f|png|bmp)$", RegexOptions.IgnoreCase))
                    : 0;
                if (left > 0) Add(L, "WARN", "暂存区残留 " + left + " 张图（下次扫描会先移到 staging-recover\\，不会丢）");
                else Add(L, "OK", "暂存区干净");
            }
            catch { }

            // 10) 内嵌资源
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                bool tpl = asm.GetManifestResourceInfo("tpl_base.dsi") != null;
                bool ntw = asm.GetManifestResourceInfo("NTwain.dll") != null;
                Add(L, tpl && ntw ? "OK" : "WARN", "内嵌资源：模板 " + (tpl ? "有" : "缺") + "，NTwain " + (ntw ? "有" : "缺"));
            }
            catch { }

            return L;
        }

        public static string Format(List<Item> items)
        {
            var sb = new StringBuilder();
            int ok = items.Count(x => x.Level == "OK"), warn = items.Count(x => x.Level == "WARN"), fail = items.Count(x => x.Level == "FAIL");
            sb.AppendLine("环境检查　" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("正常 " + ok + " 项　警告 " + warn + " 项　失败 " + fail + " 项");
            sb.AppendLine(new string('-', 72));
            foreach (var it in items) sb.AppendLine("[" + it.Level + "] " + it.Text);
            return sb.ToString();
        }
    }

    // 扫描引擎接口：ScandAll API 版（Scanner）与 TWAIN 直连版（TwainScanner）都实现它
    interface IScanEngine
    {
        string EngineName { get; }
        void Init();
        void Exit();
        string[] ListProfiles();
        void LoadProfile(string name);
        string[] ListScanners(IntPtr hwnd);
        void SetFilter(string keywords);                                           // 数据源关键字过滤（只留 fi 系列那类高速机）；ScandAll 版忽略
        void SetFilter(string keywords, bool allowFallback);                       // 过滤器没匹配到时是否回退为全部（默认不回退）
        void SetScannerName(string name);
        string GetScannerNameRaw();
        void SetJPEGQuality(int rate1to7);
        void ApplyProfileXml(string xml);          // TWAIN 用：把 .dsi 内容直接交给驱动；ScandAll 版忽略
        void BatchScan(string tmpFolder, IntPtr hwnd);
        void ShowDriverDialog(IntPtr hwnd);
        // 每写完一页就回调一次（参数是该页在暂存区的完整路径）；
        // 用于「边扫边归档」：攒够 N 页就把它们改名进卷目录。引擎不支持逐页回调时保持 null（如 ScandAll 版）。
        Action<string> PageSaved { get; set; }
        // 无损中间件：true 时暂存区写 TIFF（不先压 JPEG），交给后处理服务一次性编码成最终 JPEG
        bool LosslessStaging { get; set; }
        // 内存模式：TIFF 不落盘，直接以字节交给后处理（受 PostQueueMax / PostMemMaxMB 双重限制）
        bool BufferInMemory { get; set; }
        Action<byte[], int> PageInMemory { get; set; }
    }

    // ---------------- 归档：暂存区 → 卷目录改名 ----------------
    // 抽成单独一个类的原因：分批归档和「批次结束/中断」的收尾必须用同一套命名规则，
    // 而且可以用 --selftest archive 在不接扫描仪的情况下验证页号连续性。
    static class Archiver
    {
        // 把 files 按顺序搬进 target，命名 <vol>-<page>.jpg；page 自增，lastPage 记最后一页的页号。
        // 返回成功搬走的完整路径（按摆放顺序）；失败的留在原处并放进 failed。
        // 失败时不推进页号：宁可让这一页稍后落到后排（页号仍连续），也不留窟窿。
        public static List<string> Flush(IEnumerable<string> files, string target, string vol,
                                         ref int page, ref int lastPage, List<string> failed, string ext = ".jpg")
        {
            var dsts = new List<string>();
            if (files == null) return dsts;
            if (failed == null) failed = new List<string>();
            if (string.IsNullOrEmpty(ext)) ext = ".jpg";
            foreach (var f in files)
            {
                if (string.IsNullOrEmpty(f) || !File.Exists(f)) continue;
                if (!Directory.Exists(target)) Directory.CreateDirectory(target);
                // 逐页按来源定后缀：无损中间件整批是 .tif，但内存不足降级出来的那一页是 .jpg，
                // 不能给它起名 <卷号>-<页号>.tif（2026-12-04 加的兜底路径）。
                string srcExt = Path.GetExtension(f);
                string useExt = (string.Equals(srcExt, ".jpg", StringComparison.OrdinalIgnoreCase)
                              || string.Equals(srcExt, ".jpeg", StringComparison.OrdinalIgnoreCase)) ? ".jpg" : ext;
                string dst = Path.Combine(target, vol + "-" + page + useExt);
                while (File.Exists(dst) || File.Exists(Path.ChangeExtension(dst, ".jpg"))) { page++; dst = Path.Combine(target, vol + "-" + page + useExt); }
                bool ok = false;
                for (int attempt = 1; attempt <= 3 && !ok; attempt++)
                {
                    try { File.Move(f, dst); ok = true; }
                    catch (Exception ex)
                    {
                        if (attempt == 3) Log.W("[archive] 归档失败 " + Path.GetFileName(f) + " → " + Path.GetFileName(dst) + "：" + ex.Message);
                        else { try { Thread.Sleep(200); } catch { } }
                    }
                }
                if (ok) { dsts.Add(dst); lastPage = page; page++; }
                else failed.Add(f);
            }
            return dsts;
        }
    }

    // ---------------- 图像后处理（1.1）：把归档好的页送去纠偏/处理 ----------------
    // 设计底线：后处理永远不能拖累扫描。
    //   * 归档线程只做"入队"（微秒级），真正的 HTTP/脚本调用在后台单线程 worker 里跑；
    //   * 任何失败（服务没开、超时、回包不是图、图坏了）都只是"保留原图 + 记日志"，
    //     不抛异常、不阻塞扫描、不动已归档的文件；
    //   * 覆盖原文件用"临时文件 + 校验能解码 + File.Replace"，校验不过就不覆盖。
    class PostJob
    {
        public string Vol;
        public int Page;
        public string Path;
        public int Batch;      // 属于哪一批（避免上一批残留的队列污染本批小结）
        public bool Lossless;  // true：Path 是 TIFF 中间件，处理完要落一张 .jpg 并删掉它
        public string Target;  // 最终 JPEG 的完整路径（内存/溢出模式下提前占好名）
        public byte[] Bytes;   // 内存模式：TIFF 内容（不落盘）；处理完置 null，让 GC 回收
        public int Dpi;        // 原图 DPI（无损模式要显式告诉服务端）
    }

    static class PostProcess
    {
        // 把 URL 规整成接口地址：允许用户只填 http://host:port 或 ..../v1/deskew
        public static string NormalizeDeskewUrl(string raw)
        {
            string u = (raw ?? "").Trim();
            if (u.Length == 0) return "";
            if (!u.StartsWith("http://") && !u.StartsWith("https://")) u = "http://" + u;
            u = u.TrimEnd('/');
            if (u.IndexOf("/v1/deskew", StringComparison.OrdinalIgnoreCase) >= 0) return u;
            if (u.IndexOf("/process", StringComparison.OrdinalIgnoreCase) >= 0) return u;
            return u + "/v1/deskew";
        }

        public static string BaseUrl(string deskewUrl)
        {
            string u = deskewUrl ?? "";
            int i = u.IndexOf("/v1/", StringComparison.OrdinalIgnoreCase);
            if (i > 0) return u.Substring(0, i);
            i = u.IndexOf("/process", StringComparison.OrdinalIgnoreCase);
            if (i > 0) return u.Substring(0, i);
            return u.TrimEnd('/');
        }

        // 用一次 2 秒的 TCP 探测代替"等 60 秒超时"：
        // Mac 断电/断网时 ARP 没人应，socket 会一直挂着，实测能把一页拖满整个超时时间。
        public static bool ProbeTcp(string deskewUrl, int timeoutMs, out string err)
        {
            err = "";
            try
            {
                string u = NormalizeDeskewUrl(deskewUrl);
                if (u.Length == 0) { err = "没填服务地址"; return false; }
                var uri = new Uri(u);
                int port = uri.Port > 0 ? uri.Port : (uri.Scheme == "https" ? 443 : 80);
                using (var c = new System.Net.Sockets.TcpClient())
                {
                    var ar = c.BeginConnect(uri.Host, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(timeoutMs))
                    {
                        err = "连接超时（" + timeoutMs + " ms，主机不在或网络不通）";
                        return false;
                    }
                    c.EndConnect(ar);
                    return true;
                }
            }
            catch (Exception ex)
            {
                err = "连接失败：" + ex.Message;
                return false;
            }
        }

        // 健康检查：GET /healthz，返回 (ok, 一行摘要, 原始 JSON)
        public static bool Healthz(string deskewUrl, int timeoutMs, out string summary, out string json)
        {
            summary = ""; json = "";
            string url = BaseUrl(NormalizeDeskewUrl(deskewUrl));
            if (url.Length == 0) { summary = "没填服务地址"; return false; }
            string tcpErr;
            if (!ProbeTcp(deskewUrl, Math.Min(2000, timeoutMs), out tcpErr))
            {
                summary = "连不上：" + tcpErr;
                return false;
            }
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                try
                {
                    var req = (HttpWebRequest)WebRequest.Create(url + "/healthz");
                    req.Method = "GET";
                    req.Timeout = timeoutMs;
                    req.ReadWriteTimeout = timeoutMs;
                    req.Proxy = null;
                    req.KeepAlive = false;
                    var sw = Stopwatch.StartNew();
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                        json = sr.ReadToEnd();
                    sw.Stop();
                    bool okField = json.IndexOf("\"ok\": true", StringComparison.Ordinal) >= 0
                                || json.IndexOf("\"ok\":true", StringComparison.Ordinal) >= 0;
                    string ver = JsonString(json, "version"), magick = JsonString(json, "magick_version");
                    bool hasMagick = json.IndexOf("\"magick\": true", StringComparison.Ordinal) >= 0;
                    bool hasJpegli = json.IndexOf("\"jpegli\": true", StringComparison.Ordinal) >= 0;
                    string enc = JsonString(json, "encoder");
                    summary = (okField ? "可用" : "回包 ok=false")
                            + "｜版本 " + (string.IsNullOrEmpty(ver) ? "?" : ver)
                            + "｜ImageMagick " + (hasMagick ? "有" : "没有（纠偏可能不可用）")
                            + (json.IndexOf("\"jpegli\"", StringComparison.Ordinal) >= 0
                                ? "｜jpegli " + (hasJpegli ? "有" : "没有") : "")
                            + (string.IsNullOrEmpty(enc) ? "" : "｜编码 " + enc)
                            + "｜" + sw.ElapsedMilliseconds + " ms";
                    if (!string.IsNullOrEmpty(magick) && magick.Length > 60) { /* 只用于日志 */ }
                    return okField;
                }
                catch (Exception ex)
                {
                    summary = "连不上：" + Short(ex);
                    // 首次请求偶尔会卡在 .NET 初始化上（实测 8 秒），重试一次基本就好了
                    bool retryable = ex is WebException &&
                                     (((WebException)ex).Status == WebExceptionStatus.Timeout ||
                                      ((WebException)ex).Status == WebExceptionStatus.KeepAliveFailure);
                    if (!retryable || attempt == 2) return false;
                    Thread.Sleep(300);
                }
            }
            return false;
        }

        static string Short(Exception ex)
        {
            var we = ex as WebException;
            if (we != null)
            {
                if (we.Status == WebExceptionStatus.Timeout) return "超时";
                if (we.Status == WebExceptionStatus.ConnectFailure) return "连接被拒绝（服务没开？端口不对？）";
                if (we.Status == WebExceptionStatus.NameResolutionFailure) return "域名解析失败";
                return we.Status + "：" + we.Message;
            }
            return ex.Message;
        }

        // 送一页：返回 (ok, 说明, 处理后的图或 null)
        // 内存模式：直接发字节（TIFF 不落盘），其余逻辑与文件版一致
        public static bool SendPageBytes(string deskewUrl, byte[] raw, string fileName, string vol, int page,
                                         int timeoutMs, out string detail, out byte[] image,
                                         int dpi = 0, bool always = false)
        {
            detail = ""; image = null;
            string url = NormalizeDeskewUrl(deskewUrl);
            if (url.Length == 0) { detail = "没填服务地址"; return false; }
            if (raw == null || raw.Length == 0) { detail = "内存里的图像为空"; return false; }
            string tcpErr;
            if (!ProbeTcp(deskewUrl, 2000, out tcpErr)) { detail = "连不上（2 秒探测）：" + tcpErr; return false; }
            try
            {
                string boundary = "----scandtool" + Guid.NewGuid().ToString("N");
                var ms = new MemoryStream();
                Action<string> w = s => { var b = Encoding.UTF8.GetBytes(s); ms.Write(b, 0, b.Length); };
                w("--" + boundary + "\r\n");
                w("Content-Disposition: form-data; name=\"file\"; filename=\"" + fileName + "\"\r\n");
                w("Content-Type: application/octet-stream\r\n\r\n");
                ms.Write(raw, 0, raw.Length);
                w("\r\n--" + boundary + "--\r\n");
                byte[] body = ms.ToArray();

                var req = (HttpWebRequest)WebRequest.Create(url + (url.Contains("?") ? "&" : "?") +
                                                           "vol=" + Uri.EscapeDataString(vol) + "&page=" + page +
                                                           (dpi > 0 ? "&dpi=" + dpi : "") +
                                                           (always ? "&always=1" : ""));
                req.Method = "POST";
                req.ContentType = "multipart/form-data; boundary=" + boundary;
                req.ContentLength = body.Length;
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.Proxy = null;
                req.KeepAlive = true;
                var sw = Stopwatch.StartNew();
                using (var s = req.GetRequestStream()) s.Write(body, 0, body.Length);
                string json;
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    json = sr.ReadToEnd();
                sw.Stop();

                if (json.IndexOf("\"ok\": false", StringComparison.Ordinal) >= 0)
                {
                    detail = "服务端报错：" + JsonString(json, "error");
                    return false;
                }
                string b64 = JsonString(json, "image_b64");
                string ops = JsonStringArray(json, "ops");
                string svcMs = JsonNumber(json, "total_ms");
                detail = sw.ElapsedMilliseconds + " ms" + (ops.Length > 0 ? "｜" + ops : "")
                       + (svcMs.Length > 0 ? "｜服务端 " + svcMs + " ms" : "");
                if (!string.IsNullOrEmpty(b64))
                {
                    try { image = Convert.FromBase64String(b64); }
                    catch (Exception) { detail += "｜base64 解析失败"; return false; }
                }
                return true;
            }
            catch (Exception ex) { detail = Short(ex); return false; }
        }

        public static bool SendPage(string deskewUrl, string file, string vol, int page, int timeoutMs,
                                    out string detail, out byte[] image, int dpi = 0, bool always = false)
        {
            detail = ""; image = null;
            string url = NormalizeDeskewUrl(deskewUrl);
            if (url.Length == 0) { detail = "没填服务地址"; return false; }
            string tcpErr;
            if (!ProbeTcp(deskewUrl, 2000, out tcpErr))
            {
                detail = "连不上（2 秒探测）：" + tcpErr;
                return false;
            }
            try
            {
                byte[] raw = File.ReadAllBytes(file);
                string boundary = "----scandtool" + Guid.NewGuid().ToString("N");
                var ms = new MemoryStream();
                Action<string> w = s => { var b = Encoding.UTF8.GetBytes(s); ms.Write(b, 0, b.Length); };
                w("--" + boundary + "\r\n");
                w("Content-Disposition: form-data; name=\"file\"; filename=\"" + Path.GetFileName(file) + "\"\r\n");
                w("Content-Type: image/jpeg\r\n\r\n");
                ms.Write(raw, 0, raw.Length);
                w("\r\n--" + boundary + "--\r\n");
                byte[] body = ms.ToArray();

                var req = (HttpWebRequest)WebRequest.Create(url + (url.Contains("?") ? "&" : "?") +
                                                           "vol=" + Uri.EscapeDataString(vol) + "&page=" + page +
                                                           (dpi > 0 ? "&dpi=" + dpi : "") +
                                                           (always ? "&always=1" : ""));
                req.Method = "POST";
                req.ContentType = "multipart/form-data; boundary=" + boundary;
                req.ContentLength = body.Length;
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.Proxy = null;
                req.KeepAlive = true;
                var sw = Stopwatch.StartNew();
                using (var s = req.GetRequestStream()) s.Write(body, 0, body.Length);
                string json;
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    json = sr.ReadToEnd();
                sw.Stop();

                if (json.IndexOf("\"ok\": false", StringComparison.Ordinal) >= 0)
                {
                    detail = "服务端报错：" + JsonString(json, "error");
                    return false;
                }
                string b64 = JsonString(json, "image_b64");
                string ops = JsonStringArray(json, "ops");
                string svcMs = JsonNumber(json, "total_ms");
                detail = sw.ElapsedMilliseconds + " ms"
                       + (ops.Length > 0 ? "｜" + ops : "")
                       + (svcMs.Length > 0 ? "｜服务端 " + svcMs + " ms" : "")
                       + (string.IsNullOrEmpty(b64) ? "｜无需改动" : "");
                if (!string.IsNullOrEmpty(b64))
                {
                    try { image = Convert.FromBase64String(b64); }
                    catch (Exception) { detail += "｜base64 解析失败"; return false; }
                }
                return true;
            }
            catch (Exception ex)
            {
                detail = Short(ex);
                return false;
            }
        }

        // 用脚本处理一页：约定 --in/--out + 退出码
        public static bool RunScript(string scriptPath, string file, string vol, int page, int timeoutMs,
                                     out string detail, out string outFile)
        {
            detail = ""; outFile = Path.Combine(Path.GetTempPath(), "scandpost-" + Guid.NewGuid().ToString("N") + ".jpg");
            if (!File.Exists(scriptPath)) { detail = "脚本不存在：" + scriptPath; return false; }
            try
            {
                string exe = scriptPath;
                string args = "--in \"" + file + "\" --out \"" + outFile + "\" --vol " + vol + " --page " + page;
                if (scriptPath.EndsWith(".py", StringComparison.OrdinalIgnoreCase))
                {
                    exe = "python.exe";
                    args = "\"" + scriptPath + "\" " + args;
                }
                var psi = new ProcessStartInfo(exe, args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(scriptPath)) ?? Program.Base
                };
                psi.EnvironmentVariables["SCAND_VOL"] = vol;
                psi.EnvironmentVariables["SCAND_PAGE"] = page.ToString();
                psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
                var p = new Process { StartInfo = psi };
                var err = new StringBuilder();
                p.ErrorDataReceived += (s, e) => { if (e.Data != null && err.Length < 2000) err.AppendLine(e.Data); };
                p.Start();
                p.BeginErrorReadLine();
                var sw = Stopwatch.StartNew();
                if (!p.WaitForExit(timeoutMs))
                {
                    try { p.Kill(); } catch { }
                    detail = "脚本超时（" + timeoutMs + " ms）";
                    return false;
                }
                p.WaitForExit();
                sw.Stop();
                string tail = err.ToString().Trim();
                if (tail.Length > 200) tail = tail.Substring(tail.Length - 200);
                switch (p.ExitCode)
                {
                    case 0:
                        if (!File.Exists(outFile)) { detail = "脚本退出 0 但没写输出文件"; return false; }
                        detail = sw.ElapsedMilliseconds + " ms";
                        return true;
                    case 10:
                        detail = "脚本判定丢弃本页（退出码 10），保留原图";
                        return false;
                    case 20:
                        detail = "脚本判定无需处理（退出码 20）";
                        return false;
                    default:
                        detail = "脚本退出码 " + p.ExitCode + (tail.Length > 0 ? "｜" + tail : "");
                        return false;
                }
            }
            catch (Exception ex)
            {
                detail = "脚本启动失败：" + ex.Message;
                return false;
            }
        }

        // 把没处理成的页写成清单（抽成静态方法，方便自检直接调用）
        public static string WritePendingList(string logDir, string vol, List<string> items)
        {
            if (items == null || items.Count == 0) return "";
            string file = Path.Combine(logDir, "post-pending-" + vol + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt");
            var sb = new StringBuilder();
            sb.AppendLine("# 这些页没有做后处理（原图都在，只是没纠偏）");
            sb.AppendLine("# 时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "　卷号：" + vol + "　共 " + items.Count + " 页");
            foreach (var p in items) sb.AppendLine(p);
            File.WriteAllText(file, sb.ToString(), Encoding.UTF8);
            return file;
        }

        // 无损中间件模式：写入一个"还不存在"的正式文件名（.jpg），同样先临时文件再校验
        public static bool WriteNewVerified(string target, byte[] image, out string detail)
        {
            detail = "";
            string dir = Path.GetDirectoryName(target);
            string tmp = Path.Combine(dir, "." + Path.GetFileName(target) + ".tmp");
            try
            {
                File.WriteAllBytes(tmp, image);
                using (var bmp = new Bitmap(tmp))
                {
                    if (bmp.Width < 50 || bmp.Height < 50 || bmp.Width > 40000 || bmp.Height > 40000)
                    {
                        detail = "回传图尺寸异常";
                        File.Delete(tmp);
                        return false;
                    }
                }
                if (File.Exists(target)) File.Delete(target);
                File.Move(tmp, target);
                detail = "已写入（" + new FileInfo(target).Length + " B）";
                return true;
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                detail = "写入失败：" + ex.Message;
                return false;
            }
        }

        // 后处理失败时的保底：用工具自己的 GDI+ 把无损中间件压成 JPEG（至少保证有一张图）
        public static bool EncodeLocalToJpegFromBytes(byte[] tif, string dst, int dpi, int quality, out string detail)
        {
            detail = "";
            if (tif == null || tif.Length == 0) { detail = "内存里没有图像数据"; return false; }
            string dir = Path.GetDirectoryName(dst);
            string tmp = Path.Combine(dir, "." + Path.GetFileName(dst) + ".tmp");
            try
            {
                var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
                using (var ms = new MemoryStream(tif))
                using (var bmp = new Bitmap(ms))
                using (var ep = new EncoderParameters(1))
                {
                    try { if (dpi > 0) bmp.SetResolution(dpi, dpi); } catch { }
                    ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)Math.Max(10, Math.Min(100, quality)));
                    bmp.Save(tmp, codec, ep);
                }
                if (File.Exists(dst)) File.Delete(dst);
                File.Move(tmp, dst);
                detail = "本地编码（q" + quality + "，" + new FileInfo(dst).Length + " B）";
                return true;
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                detail = "本地编码失败：" + ex.Message;
                return false;
            }
        }

        public static bool EncodeLocalToJpeg(string src, string dst, int dpi, int quality, out string detail)
        {
            detail = "";
            string dir = Path.GetDirectoryName(dst);
            string tmp = Path.Combine(dir, "." + Path.GetFileName(dst) + ".tmp");
            try
            {
                var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
                using (var bmp = new Bitmap(src))
                using (var ep = new EncoderParameters(1))
                {
                    try { if (dpi > 0) bmp.SetResolution(dpi, dpi); } catch { }
                    ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)Math.Max(10, Math.Min(100, quality)));
                    bmp.Save(tmp, codec, ep);
                }
                if (File.Exists(dst)) File.Delete(dst);
                File.Move(tmp, dst);
                detail = "本地编码（q" + quality + "，" + new FileInfo(dst).Length + " B）";
                return true;
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                detail = "本地编码失败：" + ex.Message;
                return false;
            }
        }

        // 用校验过的新图覆盖原文件：临时文件 → 能解码 → File.Replace
        public static bool ReplaceVerified(string target, byte[] image, out string detail)
        {
            detail = "";
            string dir = Path.GetDirectoryName(target);
            string tmp = Path.Combine(dir, "." + Path.GetFileName(target) + ".tmp");
            try
            {
                File.WriteAllBytes(tmp, image);
                using (var bmp = new Bitmap(tmp))
                {
                    if (bmp.Width < 50 || bmp.Height < 50) { detail = "回传图尺寸异常"; File.Delete(tmp); return false; }
                    if (bmp.Width > 40000 || bmp.Height > 40000) { detail = "回传图尺寸异常"; File.Delete(tmp); return false; }
                }
                var orig = new FileInfo(target);
                var now = new FileInfo(tmp);
                if (now.Length < 1024 || now.Length > orig.Length * 4)
                {
                    detail = "回传图体积异常（原 " + orig.Length + " B → 新 " + now.Length + " B）";
                    File.Delete(tmp);
                    return false;
                }
                File.Replace(tmp, target, null);
                detail = "已覆盖（" + orig.Length + " B → " + now.Length + " B）";
                return true;
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                detail = "覆盖失败：" + ex.Message;
                return false;
            }
        }

        // ---------------- 极简 JSON 取值（不引第三方库） ----------------
        public static string JsonString(string json, string key)
        {
            if (string.IsNullOrEmpty(json)) return "";
            int i = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (i < 0) return "";
            int c = json.IndexOf(':', i);
            if (c < 0) return "";
            int q = json.IndexOf('"', c + 1);
            if (q < 0) return "";
            // 允许 null
            if (json.IndexOf("null", c + 1, Math.Max(0, q - c - 1), StringComparison.Ordinal) >= 0) return "";
            int e = q + 1;
            while (e < json.Length && json[e] != '"') { if (json[e] == '\\') e++; e++; }
            if (e >= json.Length) return "";
            return json.Substring(q + 1, e - q - 1);
        }

        public static string JsonNumber(string json, string key)
        {
            if (string.IsNullOrEmpty(json)) return "";
            int i = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (i < 0) return "";
            int c = json.IndexOf(':', i);
            if (c < 0) return "";
            int s = c + 1;
            while (s < json.Length && char.IsWhiteSpace(json[s])) s++;
            int e = s;
            while (e < json.Length && (char.IsDigit(json[e]) || json[e] == '.' || json[e] == '-')) e++;
            return e > s ? json.Substring(s, e - s) : "";
        }

        public static string JsonStringArray(string json, string key)
        {
            if (string.IsNullOrEmpty(json)) return "";
            int i = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (i < 0) return "";
            int a = json.IndexOf('[', i), b = json.IndexOf(']', i);
            if (a < 0 || b < a) return "";
            var parts = json.Substring(a + 1, b - a - 1).Split(',');
            var list = new List<string>();
            foreach (var p in parts)
            {
                string t = p.Trim().Trim('"');
                if (t.Length > 0) list.Add(t);
            }
            return string.Join(", ", list.ToArray());
        }
    }

    class Scanner : IScanEngine
    {
        Assembly asm; Type tBP, tScan; object bp, sc;
        public string EngineName { get { return "ScandAll PRO API"; } }
        public void ApplyProfileXml(string xml) { }     // ScandAll 版靠 public_profiles 里的 .ini/.dsi，不需要单独下发
        public Action<string> PageSaved { get; set; }    // ScandAll 自己写盘，没有逐页回调 → 保持 null，批次结束统一归档
        public bool LosslessStaging { get; set; }        // ScandAll 版写盘格式由 .ini 决定，这里忽略（会记日志）
        public bool BufferInMemory { get; set; }
        public Action<byte[], int> PageInMemory { get; set; }
        public void SetFilter(string keywords) { }      // ScandAll 的 GetScannerList 本来就只返回它认得的机器
        public void SetFilter(string keywords, bool allowFallback) { }

        public void Init()
        {
            asm = Assembly.LoadFrom(Path.Combine(Program.ApiDir, "PFU.ScandAllPRO.dll"));
            tBP = asm.GetType("PFU.ScandAllPRO.BatchProfile");
            tScan = asm.GetType("PFU.ScandAllPRO.Scan");
            tBP.GetMethod("Init", Type.EmptyTypes).Invoke(null, null);
            bp = Activator.CreateInstance(tBP);
            sc = Activator.CreateInstance(tScan);
            Log.W("API 初始化完成，版本 " + (string)tBP.GetMethod("GetVersion", Type.EmptyTypes).Invoke(null, null));
        }
        public string[] ListProfiles() { return (string[])tBP.GetMethod("GetList").Invoke(bp, new object[] { (short)0 }); }
        public void LoadProfile(string n) { tBP.GetMethod("Load").Invoke(bp, new object[] { n, (short)0 }); }
        public string[] ListScanners(IntPtr h) { return (string[])tBP.GetMethod("GetScannerList").Invoke(bp, new object[] { h }); }
        public void SetScannerName(string n) { tBP.GetProperty("ScannerName").SetValue(bp, n, null); }
        public string GetScannerNameRaw() { try { return (string)tBP.GetProperty("ScannerName").GetValue(bp, null); } catch { return "<err>"; } }
        public void SetJPEGQuality(int rate1to7)
        {
            var p = tBP.GetProperty("JPEGQuality"); if (p == null) return;
            short v = (short)Math.Max(0, Math.Min(6, rate1to7 - 1));
            object val = p.PropertyType.IsEnum ? Enum.ToObject(p.PropertyType, v) : Convert.ChangeType(v, p.PropertyType);
            p.SetValue(bp, val, null);
        }
        public void Exit() { try { tBP.GetMethod("Exit", Type.EmptyTypes).Invoke(null, null); } catch { } }
        public void ShowDriverDialog(IntPtr h) { tBP.GetMethod("ShowScannerSettingsDialog").Invoke(bp, new object[] { h }); }
        public void BatchScan(string tmp, IntPtr h)
        {
            var m = tScan.GetMethods().First(x => x.Name == "BatchScan" && x.GetParameters().Length == 3);
            m.Invoke(sc, new object[] { bp, tmp, h });
        }
        // 把常见错误码翻译成人话
        public static string Hint(Exception ex)
        {
            try
            {
                while (ex is TargetInvocationException && ex.InnerException != null) ex = ex.InnerException;
                var dc = ex.GetType().GetMethod("GetDetailCode");
                string d = dc == null ? "" : Convert.ToString(dc.Invoke(ex, null));
                if (d == "SA01016E") return "　→ 纸道里没有纸";
                if (d == "SA01032E") return "　→ 扫描被取消：通常是纸道里没有纸，或扫描仪侧报错";
                if (d == "SA01005Q") return "　→ 没有载入文档或扫描已结束";
                if (d == "SA01020E") return "　→ 打不开扫描仪：确认已开机、且 ScandAll 没在占用";
                if (d == "SA01066Q") return "　→ 卡纸，请清理后继续";
            }
            catch { }
            return "";
        }

        public static string Describe(Exception ex)
        {
            while (ex is TargetInvocationException && ex.InnerException != null) ex = ex.InnerException;
            var sb = new StringBuilder(ex.Message);
            try
            {
                var ec = ex.GetType().GetMethod("GetErrorCode"); var dc = ex.GetType().GetMethod("GetDetailCode");
                if (ec != null) { sb.Append("  [ECode=" + ec.Invoke(ex, null)); if (dc != null) sb.Append(" Detail=" + dc.Invoke(ex, null)); sb.Append("]"); }
            }
            catch { }
            return sb.ToString();
        }
    }

    class Cfg
    {
        Dictionary<string, string> kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public string Get(string k, string def = "") { string v; return kv.TryGetValue(k, out v) ? v : def; }
        public void Set(string k, string v) { kv[k] = v; }
        public int GetInt(string k, int def) { int n; return int.TryParse(Get(k), out n) ? n : def; }
        public string Dump()
        {
            var sb = new StringBuilder();
            foreach (var k in kv.Keys) sb.Append(k + "=" + kv[k] + "; ");
            return sb.ToString();
        }
        public void Load()
        {
            try
            {
                if (!File.Exists(Program.ConfigFile)) return;
                foreach (var line in File.ReadAllLines(Program.ConfigFile))
                {
                    if (line.TrimStart().StartsWith("#")) continue;
                    int i = line.IndexOf('='); if (i <= 0) continue;
                    kv[line.Substring(0, i).Trim()] = line.Substring(i + 1).Trim();
                }
            }
            catch { }
        }
        public void Save()
        {
            try
            {
                var sb = new StringBuilder();
                foreach (var k in kv.Keys) sb.AppendLine(k + "=" + kv[k]);
                File.WriteAllText(Program.ConfigFile, sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }
    }

    // ---------------- 全局热键（Win32 RegisterHotKey） ----------------
    static class HotkeyApi
    {
        public const int MOD_ALT = 0x0001, MOD_CONTROL = 0x0002, MOD_SHIFT = 0x0004, MOD_WIN = 0x0008, MOD_NOREPEAT = 0x4000;

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        // 解析 "Ctrl+F1" / "PgDn" / "Pause" / "Alt+1" → 修饰键 + 虚拟键码
        public static bool TryParse(string text, out uint mods, out uint vk)
        {
            mods = 0; vk = 0;
            if (string.IsNullOrEmpty(text)) return false;
            string[] parts = text.Split('+');
            string last = parts[parts.Length - 1].Trim();
            for (int i = 0; i < parts.Length - 1; i++)
            {
                switch (parts[i].Trim().ToLowerInvariant())
                {
                    case "ctrl": case "control": mods |= MOD_CONTROL; break;
                    case "alt": mods |= MOD_ALT; break;
                    case "shift": mods |= MOD_SHIFT; break;
                    case "win": mods |= MOD_WIN; break;
                    default: return false;
                }
            }
            if (last.Length == 0) return false;
            string k = last, low = last.ToLowerInvariant();
            if (low == "pgdn" || low == "pagedown" || low == "next") k = "PageDown";
            else if (low == "pgup" || low == "pageup" || low == "prior") k = "PageUp";
            else if (low == "esc") k = "Escape";
            else if (low == "del") k = "Delete";
            else if (low == "ins") k = "Insert";
            else if (low == "space") k = "Space";
            else if (low == "enter" || low == "return") k = "Return";
            else if (low == "break") k = "Pause";
            else if (low == "screenlock" || low == "screen_lock" || low == "sleep") k = "Sleep";   // 老板键默认用 ScreenLock
            else if (k.Length == 1 && k[0] >= '0' && k[0] <= '9') k = "D" + k;
            else if (k.Length == 1 && char.IsLetter(k[0])) k = k.ToUpperInvariant();
            Keys parsed;
            if (!Enum.TryParse(k, true, out parsed)) return false;
            vk = (uint)parsed;
            return vk != 0;
        }
    }

    // ---------------- 驱动「要继续扫描…」等待框自动完成 ----------------
    // 连续扫描时驱动会弹「要继续扫描，请在扫描仪上载入文档」的框，点「完成」才结束本批。
    // 该框是 CustomLanguage.exe 画的 Qt 窗口，标题固定为 "PaperStream IP"，按钮文字 完成/确定。
    // 只能按按钮文字区分：完成=续扫提示（到点自动点掉）；确定=硬件错误提示
    //   （默认不自动点，只记录日志 + 把界面文字改成"等驱动确认…"；config 里 ErrorBoxAutoOk=N 才自动点）。
    static class DriverWait
    {
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr h);
        delegate bool EnumProc(IntPtr h, IntPtr l);

        static Thread worker;
        static volatile bool running;
        // 每个驱动框的状态：第一次看到的时间、类型（error=只有「确定」/continue=有「完成」/dialog=确定+取消/progress=只有「取消」）
        class DlgState { public DateTime First; public string Kind; public DateTime LastNote; }
        static readonly Dictionary<IntPtr, DlgState> dq = new Dictionary<IntPtr, DlgState>();

        public static volatile int WaitSeconds = 5;      // 续扫提示「完成」：等 N 秒自动点；0 = 不自动点
        public static volatile int ErrorBoxAutoOk = 0;   // 硬件错误框「确定」：等 N 秒自动点；0 = 不自动点（默认）
        public static volatile int DialogCount;          // 当前可见驱动框数量：扫描等待循环用它区分"在等人点框"和"真卡死"
        public static volatile int ErrorBoxCount;        // 其中"硬件错误框"（有「确定」）的数量
        public static Action<string> Report;        // 日志回调（切回 UI 线程）
        public static Action<string> Status;        // 状态回调（切回 UI 线程）：文字；null = 恢复正常

        public static List<IntPtr> FindDialogs()
        {
            var list = new List<IntPtr>();
            EnumWindows((h, l) =>
            {
                if (!IsWindowVisible(h)) return true;
                var sb = new StringBuilder(256);
                GetWindowTextW(h, sb, 256);
                if (sb.ToString() == "PaperStream IP" && IsWindowEnabled(h)) list.Add(h);
                return true;
            }, IntPtr.Zero);
            return list;
        }

        public static void Start()
        {
            if (running) return;
            running = true;
            worker = new Thread(Loop);
            worker.IsBackground = true;
            worker.SetApartmentState(ApartmentState.MTA);
            worker.Start();
            Log.W("[waitdlg] 自动完成监听已启动，等待阈值 " + WaitSeconds + " 秒");
        }

        public static void Stop() { running = false; }

        static void Loop()
        {
            while (running)
            {
                try { Tick(); }
                catch (Exception ex) { Log.W("[waitdlg] 监听异常：" + ex.Message); }
                Thread.Sleep(500);
            }
        }

        static int tickCount = 0;
        static int lastCount = -1;
        static void Tick()
        {
            var now = FindDialogs();
            DialogCount = now.Count;
            tickCount++;
            if (now.Count != lastCount) { lastCount = now.Count; Log.W("[waitdlg] 驱动提示窗口数=" + now.Count); }

            // 已经消失的框：错误框消失时把界面文字恢复
            foreach (var k in new List<IntPtr>(dq.Keys))
            {
                if (now.Contains(k)) continue;
                var gone = dq[k];
                dq.Remove(k);
                if (gone.Kind == "error")
                {
                    Log.W("[waitdlg] 驱动错误提示框已关闭");
                    var st0 = Status; if (st0 != null) { try { st0(null); } catch { } }
                }
            }

            foreach (var h in now)
            {
                DlgState st;
                if (!dq.TryGetValue(h, out st))
                {
                    st = new DlgState { First = DateTime.Now, Kind = Classify(h) };
                    st.LastNote = st.First;
                    dq[h] = st;
                    if (st.Kind == "error")
                    {
                        // 硬件错误框：驱动在等一个人点「确定」，整个扫描会挂在这里。
                        // 2026-12-03 实测：框弹出后静默 112 秒，TWAIN 只回了个 Cancel，日志上看不出是硬件故障。
                        Log.W("[waitdlg] ⚠ 驱动弹出硬件错误提示框（有「确定」按钮）：扫描被驱动挂起，点掉它才会继续");
                        var rep0 = Report; if (rep0 != null) { try { rep0("⚠ 驱动弹出硬件错误提示框，扫描已挂起（等驱动确认；框在屏幕上，标题 PaperStream IP）"); } catch { } }
                        var stat = Status; if (stat != null) { try { stat("等驱动确认（硬件错误）…"); } catch { } }
                    }
                }

                double age = (DateTime.Now - st.First).TotalSeconds;

                if (st.Kind == "error")
                {
                    // 每 30 秒留一行痕迹：别再出现「日志里 112 秒什么都没有」
                    if ((DateTime.Now - st.LastNote).TotalSeconds >= 30)
                    {
                        st.LastNote = DateTime.Now;
                        Log.W("[waitdlg] 驱动错误框仍在等待确认（已 " + (int)age + " 秒）");
                    }
                    // 默认不自动点（硬件错误该让人看一眼）；config 里 ErrorBoxAutoOk=N 才点
                    if (ErrorBoxAutoOk > 0 && age >= ErrorBoxAutoOk && ClickButton(h, "确定", "OK"))
                    {
                        Log.W("[waitdlg] 已自动点「确定」（硬件错误框等 " + ErrorBoxAutoOk + " 秒）");
                        dq.Remove(h);
                    }
                    continue;      // 错误框绝不走「完成」那条续扫逻辑
                }

                if (WaitSeconds <= 0) continue;
                if (age < WaitSeconds) continue;

                // 只处理「完成」按钮（续扫提示）
                if (ClickButton(h, "完成"))
                {
                    dq.Remove(h);
                    Log.W("[waitdlg] 已自动点「完成」，结束本批");
                    var rep = Report; if (rep != null) { try { rep("驱动「要继续扫描」提示已自动完成（等待 " + WaitSeconds + " 秒无续纸），本批正常结束"); } catch { } }
                }
            }

            // 供扫描等待循环判断：屏幕上还有几个"硬件错误框"（这类框要给人处理，不能无限挂住）
            int errs = 0;
            foreach (var kv in dq) if (kv.Value.Kind == "error") errs++;
            ErrorBoxCount = errs;
        }

        // 按按钮文字判断这个框是哪一类：
        //   完成=续扫提示；只有「确定」=硬件错误框（实测截图只有这一个按钮）；
        //   确定+取消=别的对话框（例如驱动设置），不当错误框处理；只有取消=进度框（正在扫描/正在处理）
        internal static string Classify(IntPtr hwnd)
        {
            var names = ButtonNames(hwnd);
            bool ok = names.Contains("确定") || names.Contains("OK");
            bool cancel = names.Contains("取消") || names.Contains("Cancel");
            bool fin = names.Contains("完成");
            if (fin) return "continue";
            if (ok && !cancel) return "error";
            if (ok && cancel) return "dialog";
            if (cancel) return "progress";
            return "";
        }

        static List<string> ButtonNames(IntPtr hwnd)
        {
            var names = new List<string>();
            try
            {
                var root = System.Windows.Automation.AutomationElement.FromHandle(hwnd);
                if (root == null) return names;
                var cond = new System.Windows.Automation.PropertyCondition(
                    System.Windows.Automation.AutomationElement.ControlTypeProperty,
                    System.Windows.Automation.ControlType.Button);
                foreach (System.Windows.Automation.AutomationElement b in root.FindAll(System.Windows.Automation.TreeScope.Descendants, cond))
                    try { names.Add(b.Current.Name); } catch { }
            }
            catch (Exception ex) { Log.W("[waitdlg] 读取按钮失败：" + ex.Message); }
            return names;
        }

        internal static bool ClickButton(IntPtr hwnd, params string[] captions)
        {
            try
            {
                var root = System.Windows.Automation.AutomationElement.FromHandle(hwnd);
                if (root == null) return false;
                var cond = new System.Windows.Automation.PropertyCondition(
                    System.Windows.Automation.AutomationElement.ControlTypeProperty,
                    System.Windows.Automation.ControlType.Button);
                var buttons = root.FindAll(System.Windows.Automation.TreeScope.Descendants, cond);
                foreach (System.Windows.Automation.AutomationElement b in buttons)
                {
                    string nm; try { nm = b.Current.Name; } catch { continue; }
                    bool want = false;
                    foreach (var c in captions) if (nm == c) { want = true; break; }
                    if (!want || !b.Current.IsEnabled) continue;
                    var inv = b.GetCurrentPattern(System.Windows.Automation.InvokePattern.Pattern)
                              as System.Windows.Automation.InvokePattern;
                    if (inv != null) { inv.Invoke(); return true; }
                }
            }
            catch (Exception ex) { Log.W("[waitdlg] 点击失败：" + ex.Message); }
            return false;
        }
    }

    // 驱动僵住的专用异常：BatchScan 见到它不重试（往已经卡住的 DS 里再灌一次 .dsi 只会更糟），
    // 上层 catch 到就按"中断"处理，并提示点框或做深度复位。
    class ScanWedgedException : Exception
    {
        public ScanWedgedException(string msg) : base(msg) { }
    }

    // ---------------- 驱动自己的硬件错误日志 ----------------
    // C:\ProgramData\Fujitsu\Fjtwain\Dump\ftErlog.log 里记着每次硬件故障的真名，例如：
    //   20261203120808=fi-7460 ,848005c3,00000097,Background changeover unit failure
    // TWAIN 层只能把这类故障降级成一个 Cancel（我们翻成"开盖/卡纸/纸道无纸/用户取消"），
    // 从工具日志上根本看不出是硬件。所以每批结束时读一次"本批期间的最后一条"，翻成中文补进日志。
    //
    // 成本控制（重要）：
    //   1) 先看文件修改时间 —— 本批期间驱动没写过就直接返回，只花一次 stat（微秒级），不读文件；
    //   2) 真读过也只读尾部 8 KB（这份文件长期只有几 KB，且每条一行）；
    //   3) 只在"批次结束/中断"调用一次，不在扫描过程中轮询。
    static class DriverHw
    {
        public static string LogFile = @"C:\ProgramData\Fujitsu\Fjtwain\Dump\ftErlog.log";
        static readonly Encoding Enc = Encoding.GetEncoding(936);   // 驱动按 GBK 写（内容是英文+设备名）

        // 取"since 之后"的最后一条；没有就返回 null。永不抛异常（读不到就当没有）。
        public static string LastSince(DateTime since)
        {
            try
            {
                var fi = new FileInfo(LogFile);
                if (!fi.Exists || fi.Length == 0) return null;
                // 早于本批开始写的，一律不算（避免把上一批/昨天的错误算到这一批头上）
                if (fi.LastWriteTime < since.AddSeconds(-1)) return null;

                const int Tail = 8192;
                long start = Math.Max(0, fi.Length - Tail);
                byte[] buf;
                using (var fs = new FileStream(LogFile, FileMode.Open, FileAccess.Read,
                                               FileShare.ReadWrite | FileShare.Delete))
                {
                    fs.Seek(start, SeekOrigin.Begin);
                    int n = (int)Math.Min(Tail, fs.Length - start);
                    buf = new byte[n];
                    int got = 0;
                    while (got < n)
                    {
                        int r = fs.Read(buf, got, n - got);
                        if (r <= 0) break;
                        got += r;
                    }
                    if (got != n) Array.Resize(ref buf, got);
                }

                string best = null;
                DateTime bestAt = DateTime.MinValue;
                foreach (var raw in Enc.GetString(buf).Split('\n'))
                {
                    string line = raw.TrimEnd('\r').Trim();
                    int eq = line.IndexOf('=');
                    if (eq != 14) continue;                       // 只要 yyyyMMddHHmmss=... 这种行
                    DateTime t;
                    if (!DateTime.TryParseExact(line.Substring(0, 14), "yyyyMMddHHmmss",
                                                CultureInfo.InvariantCulture, DateTimeStyles.None, out t)) continue;
                    if (t < since) continue;
                    if (t >= bestAt) { bestAt = t; best = line.Substring(eq + 1); }
                }
                if (best == null) return null;

                // 字段：设备名 , 代码 , 状态 , 英文说明（右侧补空格）
                var parts = best.Split(',');
                string code = parts.Length > 1 ? parts[1].Trim() : "";
                string msg = parts.Length > 3 ? parts[3].Trim() : best.Trim();
                string zh = Zh(msg);
                var sb = new StringBuilder("驱动记录：").Append(zh);
                if (code.Length > 0) sb.Append("（").Append(code).Append(" @ ").Append(bestAt.ToString("HH:mm:ss")).Append("）");
                if (zh != msg) sb.Append("，原文 ").Append(msg);
                return sb.ToString();
            }
            catch (Exception ex)
            {
                Log.W("[hw] 读驱动硬件日志失败（忽略）：" + ex.Message);
                return null;
            }
        }

        // 驱动硬件术语 → 中文（认识的说清楚，不认识的原文照抄，别编）
        static string Zh(string msg)
        {
            switch (msg)
            {
                case "Cover open": return "开盖（上盖/ADF 盖没合好）";
                case "Document jam": return "卡纸";
                case "Multifeed": return "多页进纸";
                case "No document has been loaded.": return "纸道里没有纸";
                case "Feed mode switched": return "进纸模式切换（正面/背面）";
                case "Background changeover unit failure":
                    return "背面转接（背景切换）机构故障——硬件错误，不是卡纸/缺纸；装好外壳或查该机构连杆/传感器";
                default: return msg;
            }
        }
    }

    // ---------------- 热键录入框：按下组合键即填入 ----------------
    // 点进输入框 → 按下想用的组合键（如 Ctrl+F1）→ 框里直接显示 "Ctrl+F1"，不用再手打键名。
    //   Esc        恢复进框前的值
    //   裸 Tab/回车 照常离开输入框（带修饰键的组合照常录入）
    // 想手打键名时用右键菜单切到「手动输入」。
    class HotkeyBox : TextBox
    {
        public string Saved = "";
        public Func<string> Revert;                        // 取回该框"已生效"的键位（Esc 用，按 config 里的值）
        public event EventHandler CaptureStarted;          // 开始录入（MainForm 借此临时释放全局热键）
        public event EventHandler CaptureEnded;
        bool typingMode;                                   // true = 普通输入框，手打键名
        const int WM_KEYDOWN = 0x0100, WM_SYSKEYDOWN = 0x0104;

        public HotkeyBox()
        {
            ShortcutsEnabled = false;                       // 关掉 Ctrl+V 之类，免得和录入打架
            try { ImeMode = ImeMode.Disable; } catch { }
            var menu = new ContextMenuStrip();
            menu.Items.Add("按键录入（点这里，然后按下组合键）", null, (s, e) => SetTyping(false));
            menu.Items.Add("手动输入（键盘敲键名，如 Ctrl+F1）", null, (s, e) => SetTyping(true));
            ContextMenuStrip = menu;
        }

        bool conflict;
        public bool Conflict
        {
            get { return conflict; }
            set { conflict = value; ApplyBackColor(); }
        }

        void ApplyBackColor()
        {
            BackColor = conflict ? Color.FromArgb(255, 205, 205)
                      : typingMode ? Color.FromArgb(255, 255, 224) : Color.White;
        }

        void SetTyping(bool on)
        {
            typingMode = on;
            ApplyBackColor();
            if (on) Log.W("[hotkey] 录入框切到手动输入");
            if (Focused) SelectAll(); else Focus();
        }

        protected override void OnEnter(EventArgs e)
        {
            Saved = Text;
            base.OnEnter(e);
            SelectAll();
            if (CaptureStarted != null) CaptureStarted(this, EventArgs.Empty);
        }

        protected override void OnLeave(EventArgs e)
        {
            base.OnLeave(e);
            if (CaptureEnded != null) CaptureEnded(this, EventArgs.Empty);
        }

        protected override void WndProc(ref Message m)
        {
            // 修饰键的"抬起"吃掉：否则松开 Alt 会让窗口进入菜单激活状态，后续按键录不进来
            if (!typingMode && (m.Msg == 0x0101 || m.Msg == 0x0105))       // WM_KEYUP / WM_SYSKEYUP
            {
                Keys up = (Keys)(int)m.WParam.ToInt64();
                if (OnlyModifiers(up)) return;
            }
            // WM_SYSCHAR 也要吃掉：TranslateMessage 会单独生成它，窗体拿它去跑助记符
            if (!typingMode && m.Msg == 0x0106) return;
            base.WndProc(ref m);
        }

        // 录键放在 ProcessCmdKey 里做：WinForms 的助记符（Alt+M、Alt+P 这些）
        // 是在消息派发前的预处理阶段处理的，等消息到 WndProc 时焦点已经被抢走了。
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (!typingMode && (msg.Msg == WM_KEYDOWN || msg.Msg == WM_SYSKEYDOWN))
            {
                Keys key = keyData & Keys.KeyCode;
                bool ctrl = (keyData & Keys.Control) == Keys.Control;
                bool alt = (keyData & Keys.Alt) == Keys.Alt;
                bool shift = (keyData & Keys.Shift) == Keys.Shift;

                if (OnlyModifiers(key)) return true;                     // 单按修饰键：吞掉，不触发助记符
                if (key == Keys.Escape)
                {
                    // Esc = 丢掉还没应用的改动，回到配置里的键位
                    Text = Revert != null ? Revert() : Saved;
                    SelectAll();
                    return true;
                }
                // 裸 Tab / 回车 交回系统做焦点切换，否则这个框就出不去了
                if (!ctrl && !alt && !shift && (key == Keys.Tab || key == Keys.Enter)) return base.ProcessCmdKey(ref msg, keyData);

                Text = ComboText(ctrl, alt, shift, key);
                SelectAll();
                Log.W("[hotkey] 录入键位 → " + Text);
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        static bool OnlyModifiers(Keys k)
        {
            return k == Keys.ShiftKey || k == Keys.LShiftKey || k == Keys.RShiftKey
                || k == Keys.ControlKey || k == Keys.LControlKey || k == Keys.RControlKey
                || k == Keys.Menu || k == Keys.LMenu || k == Keys.RMenu
                || k == Keys.LWin || k == Keys.RWin;
        }

        // 组合键写成 HotkeyApi.TryParse 认的格式（Ctrl/Alt/Shift + 键名）
        static string ComboText(bool ctrl, bool alt, bool shift, Keys key)
        {
            var sb = new StringBuilder();
            if (ctrl) sb.Append("Ctrl+");
            if (alt) sb.Append("Alt+");
            if (shift) sb.Append("Shift+");
            sb.Append(KeyName(key));
            return sb.ToString();
        }

        // 键名用 TryParse 认的写法（PgUp/PgDn/Ins/Del/Esc/Space/Enter/ScreenLock/数字/字母/F1…）
        static string KeyName(Keys key)
        {
            switch (key)
            {
                case Keys.PageUp: return "PgUp";
                case Keys.PageDown: return "PgDn";
                case Keys.Insert: return "Ins";
                case Keys.Delete: return "Del";
                case Keys.Escape: return "Esc";
                case Keys.Space: return "Space";
                case Keys.Enter: return "Enter";
                case Keys.Sleep: return "ScreenLock";       // 老板键：VK_SLEEP = 0x5F
                case Keys.Pause: return "Pause";
            }
            if (key >= Keys.D0 && key <= Keys.D9) return ((char)('0' + (key - Keys.D0))).ToString();
            if (key >= Keys.NumPad0 && key <= Keys.NumPad9) return "NumPad" + (key - Keys.NumPad0);
            return key.ToString();
        }
    }

    class MainForm : Form
    {
        Cfg cfg = new Cfg();
        TextBox txtVolume, txtOutRoot;
        NumericUpDown numPage, numHighlight, numJpeg;
        ComboBox cboDpi, cboWb, cboFeeder;
        CheckBox chkMultiFeed, chkContinue;
        CheckBox chkMarginFix, chkPadding, chkHole, chkBlank, chkAutoFinish;
        NumericUpDown numPadMm, numBlankMm;
        NumericUpDown numBlankSens;       // 40970 空白页检测·内容灵敏度（-5..+5，驱动「检测空白页 → 内容灵敏度」那一条）
        Label lblBlankSens;
        NumericUpDown numCropMm;          // 41000 边缘裁剪·边距（FIX32，mm）
        Label lblCrop, lblCropHint;
        NumericUpDown numAutoFinishSec;   // 续扫提示自动完成的等待秒数（AutoFinishWait）
        Label lblAutoFinishSec;
        NumericUpDown numArchiveEvery;    // 边扫边归档：每 N 页写一次卷目录（1=每页都归档）
        Label lblArchiveEvery, lblArchiveEveryHint;
        Label lblQueueCap; ComboBox cboQueueCap;   // 后处理队列上限（只数"还没处理"的页）
        CheckBox chkPostMem; ComboBox cboMemMB;    // 内存缓冲开关 + 上限（MB）

        // ---- 图像后处理（1.1）----
        CheckBox chkPostEnable;
        CheckBox chkPostLossless;         // 无损中间件：扫描件先存 TIFF，交给服务一次编码成 JPEG（只压一代）
        ComboBox cboPostKind;             // 0=脚本 1=HTTP 服务
        TextBox txtPostScript, txtPostUrl;
        Button btnPostBrowse, btnPostTest;
        NumericUpDown numPostTimeout;
        Label lblPostKind, lblPostTarget, lblPostTimeout;
        readonly Queue<PostJob> postQueue = new Queue<PostJob>();
        readonly object postLock = new object();
        Thread postWorker;
        volatile bool postStop;
        int postOkCount, postFailCount, postFailStreak;
        bool postBatchOff;                // 本批因连续失败已关掉后处理
        int postBatchNo;                  // 批次号（job 带着它，避免上一批残留污染本批计数）
        readonly List<string> postPending = new List<string>();   // 没处理成的页（写清单用）
        bool postLosslessThisBatch;       // 本批是否用无损中间件（TIFF → 服务端一次编码）
        volatile bool postLosslessActive; // 运行中可被"连续失败"关掉：关掉后新页直接写 JPEG
        int postDpiThisBatch = 200;       // 本批 DPI（无损模式显式传给服务）
        // ---- 内存模式（config.ini 的 PostMemBuffer=1）：TIFF 留在内存，不落盘 ----
        bool postMemMode;
        int postMemPages;                 // 当前驻留内存的页数
        long postMemBytes;                // 当前驻留内存的字节数
        int postMemMaxPages = 50;         // 页数上限（PostQueueMax）
        long postMemMaxBytes = 256L << 20;// 字节上限（PostMemMaxMB，默认 256 MB）
        int postSpilled;                  // 因内存满而溢出到磁盘的页数
        ComboBox cboHoleFill, cboHoleMode;
        ComboBox cboDrop;                 // 40985 清除颜色：0=无 1=自动 2=白色
        NumericUpDown numSmooth;          // 40960(自动)/41061(白色) 光滑度 -5..5
        Button btnScanner;

        Button btnScan, btnOpen, btnBrowse, btnDriver;
        Button btnWeak, btnMid, btnStrong, btnSoft, btnAuto;
        Panel pnlAdv;

        Label lblDpi, lblJpeg, lblWb, lblFeeder, lblBleachNow;
        Label lblPaper; ComboBox cboPaper;          // 纸张大小：A3 / A4竖向 / A4横向 / 长页（长页不做后处理）

        // 纸张下拉顺序（A3 / A4竖向 / A4横向 / 长页）↔ config 里的 PaperSize 值。
        // 值保持历史含义不变：0=A3 1=A4竖向 2=长页，新增 3=A4横向 —— 这样旧配置不会被解释成别的纸张。
        static readonly int[] PaperMap = { 0, 1, 3, 2 };
        static int PaperUiToVal(int uiIdx) { return PaperMap[Math.Max(0, Math.Min(PaperMap.Length - 1, uiIdx))]; }
        static int PaperValToUi(int val) { for (int i = 0; i < PaperMap.Length; i++) if (PaperMap[i] == val) return i; return 0; }
        Label lblVersion;                           // 右下角版本号
        Label lblDrop, lblSmooth, lblSmoothHint;
        Label lblHoleFill, lblHoleMode;
        Label lblSnap;
        ComboBox cboSnap;
        Button btnLoadSnap, btnLoadFile, btnSaveSnap;
        CheckBox chkHkArm;
        bool loadingSnapshot;                  // 载入快照期间抑制各控件的即时保存
        Label lblPadMm, lblPadHint, lblBlankMm;
        HashSet<int> capSupport;            // 本机驱动报告的能力集；null = 未知（不做灰显）
        string capProbeSource = "";
        readonly List<string> capGated = new List<string>();
        ToolTip tipHint = new ToolTip();
        HotkeyBox txtHkScan, txtHkVolume, txtHkFront, txtHkEnable, txtHkDisable, txtHkHide;
        readonly Dictionary<int, string> hkRegistered = new Dictionary<int, string>();   // id → 实际注册成功的键位
        string lastBadHotkeys;                                                          // 上次的冲突汇总（用于去重日志）

        Button btnHkApply;
        bool hkArmed;
        const int HK_ENABLE = 0x9001, HK_DISABLE = 0x9002, HK_SCAN = 0x9003, HK_VOLUME = 0x9004, HK_FRONT = 0x9005, HK_HIDE = 0x9006;
        TextBox txtLog;
        bool busy;
        bool autoOkLogged;      // 「硬件错误框自动点确定」阈值只在启动/改动时记一次日志
        bool loading = true;
        string lastSuggestKey = "";      // 上次推算页号时的 根目录|卷号
        bool suppressPageEvent;          // 程序改页号时不当作"用户手改"
        bool pageEditedByUser;           // 用户是否自己改过页号
        bool lastAborted;
        int lastSalvaged;
        IScanEngine scanner = new Scanner();
        bool apiReady;
        const int DefaultStartPage = 100;
        const int CollapsedWidth = 620;
        const int ExpandedWidth = 1020;
        const int ClientHeight = 880;
        const int LeftPanelRight = 620;

        public MainForm()
        {
            Text = "扫描控制台";
            // 标题栏/任务栏图标跟 exe 内嵌图标保持一致（不设就退回 WinForms 那个彩色方块默认图标）
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch (Exception ex) { Log.W("[ui] 设置窗口图标失败：" + ex.Message); }
            // 控件都是固定坐标布局，允许拖动改变大小只会留出一大片空白，所以把窗口尺寸锁死
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            ClientSize = new Size(ExpandedWidth, ClientHeight);
            MinimumSize = new Size(ExpandedWidth, ClientHeight);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 9F);

            // ---------- 目标 ----------
            var g1 = new GroupBox { Text = "目标", Left = 12, Top = 6, Width = 596, Height = 92 };
            g1.Controls.Add(new Label { Text = "卷号", Left = 16, Top = 26, AutoSize = true });
            txtVolume = new TextBox { Left = 58, Top = 22, Width = 100, MaxLength = 64 };   // 卷号不再限 7 位，最长 64 个字符
            g1.Controls.Add(txtVolume);
            g1.Controls.Add(new Label { Text = "起始页号", Left = 176, Top = 26, AutoSize = true });
            numPage = new NumericUpDown { Left = 246, Top = 22, Width = 80, Maximum = 9999999, Minimum = 1 };
            g1.Controls.Add(numPage);
            g1.Controls.Add(new Label { Text = "输出根目录", Left = 16, Top = 60, AutoSize = true });
            txtOutRoot = new TextBox { Left = 94, Top = 56, Width = 400 };
            g1.Controls.Add(txtOutRoot);
            btnBrowse = new Button { Text = "浏览…", Left = 500, Top = 54, Width = 80, Height = 26 };
            btnBrowse.Click += (s, e) => BrowseRoot();
            g1.Controls.Add(btnBrowse);
            Controls.Add(g1);

            // ---------- 扫描参数 ----------
            var g2 = new GroupBox { Text = "扫描参数", Left = 12, Top = 100, Width = 596, Height = 96 };
            lblPaper = new Label { Text = "纸张", Left = 14, Top = 26, AutoSize = true };
            g2.Controls.Add(lblPaper);
            cboPaper = new ComboBox { Left = 46, Top = 22, Width = 92, DropDownStyle = ComboBoxStyle.DropDownList };
            // 顺序固定为：A3 / A4竖向 / A4横向 / 长页；和 config 里 PaperSize 的换算见 PaperValToUi/PaperUiToVal
            cboPaper.Items.AddRange(new object[] { "A3", "A4竖向", "A4横向", "长页" });
            cboPaper.SelectedIndexChanged += (s2, e2) => { if (!loading) SaveCfg(); };
            g2.Controls.Add(cboPaper);
            lblDpi = new Label { Text = "DPI", Left = 146, Top = 26, AutoSize = true };
            g2.Controls.Add(lblDpi);
            cboDpi = new ComboBox { Left = 48, Top = 22, Width = 84, DropDownStyle = ComboBoxStyle.DropDownList };
            cboDpi.Items.AddRange(new object[] { "200", "300", "600", "1200" });
            g2.Controls.Add(cboDpi);

            lblJpeg = new Label { Text = "JPG 画质", Left = 150, Top = 26, AutoSize = true };
            g2.Controls.Add(lblJpeg);
            numJpeg = new NumericUpDown { Left = 216, Top = 22, Width = 52, Minimum = 1, Maximum = 7, Value = 7 };
            g2.Controls.Add(numJpeg);

            chkMultiFeed = new CheckBox { Text = "多页进纸检测", Left = 300, Top = 24, AutoSize = true };
            g2.Controls.Add(chkMultiFeed);

            // 进纸来源（4115 ICAP_DUPLEXENABLED + 32818：正面 0/0，背面 0/2，双面 1/0）
            lblFeeder = new Label { Text = "进纸来源", Left = 14, Top = 60, AutoSize = true };
            g2.Controls.Add(lblFeeder);
            cboFeeder = new ComboBox { Left = 82, Top = 56, Width = 170, DropDownStyle = ComboBoxStyle.DropDownList };
            cboFeeder.Items.AddRange(new object[] { "正面（单面）", "背面", "双面" });
            cboFeeder.SelectedIndexChanged += (s, e) => SaveCfg();
            g2.Controls.Add(cboFeeder);

            // 边扫边归档：每 N 页把已扫页改名进卷目录（1 = 每页立刻归档）
            lblArchiveEvery = new Label { Text = "每", Left = 268, Top = 60, AutoSize = true };
            g2.Controls.Add(lblArchiveEvery);
            numArchiveEvery = new NumericUpDown { Left = 292, Top = 56, Width = 52, Minimum = 1, Maximum = 500, Value = 10 };
            numArchiveEvery.ValueChanged += (s, e) => { if (!loading) SaveCfg(); };
            g2.Controls.Add(numArchiveEvery);
            lblArchiveEveryHint = new Label { Text = "页归档一次", Left = 348, Top = 60, AutoSize = true };
            g2.Controls.Add(lblArchiveEveryHint);
            Controls.Add(g2);

            // ---------- 漂白设定 ----------
            var g3 = new GroupBox { Text = "漂白设定　·　清除颜色", Left = 12, Top = 202, Width = 596, Height = 138 };
            // 顺序：柔和 → 自动 → 弱 → 中 → 强；弱/中/强做得更宽更突出（常用档位）
            btnSoft = new Button { Text = "柔和", Left = 14, Top = 22, Width = 92, Height = 30 };
            btnAuto = new Button { Text = "自动", Left = 112, Top = 22, Width = 92, Height = 30 };
            btnWeak = new Button { Text = "弱 230", Left = 210, Top = 22, Width = 120, Height = 30 };
            btnMid = new Button { Text = "中 215", Left = 336, Top = 22, Width = 120, Height = 30 };
            btnStrong = new Button { Text = "强 200", Left = 462, Top = 22, Width = 120, Height = 30 };
            btnWeak.Click += (s, e) => SetMode(230);
            btnMid.Click += (s, e) => SetMode(215);
            btnStrong.Click += (s, e) => SetMode(200);
            btnSoft.Click += (s, e) => SetSoft();
            btnAuto.Click += (s, e) => SetMode(-1);
            g3.Controls.Add(btnWeak); g3.Controls.Add(btnMid); g3.Controls.Add(btnStrong);
            g3.Controls.Add(btnSoft); g3.Controls.Add(btnAuto);

            // 常显的当前漂白读数（扫描进行中也能看到，避免调错档）
            lblBleachNow = new Label
            {
                Text = "当前：",
                Left = 400, Top = 62, Width = 184, Height = 24,
                AutoSize = false,
                TextAlign = ContentAlignment.MiddleRight,
                Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold),
                ForeColor = Color.FromArgb(0, 90, 160)
            };
            g3.Controls.Add(lblBleachNow);

            g3.Controls.Add(new Label { Text = "漂白值", Left = 14, Top = 66, AutoSize = true });
            numHighlight = new NumericUpDown { Left = 68, Top = 62, Width = 58, Minimum = 0, Maximum = 255, Value = 215 };
            numHighlight.ValueChanged += (s, e) => { if (loading) return; cfg.Set("AutoMode", "0"); cfg.Set("TonePreset", "5"); UpdateBleachNow(); SaveCfg(); };
            g3.Controls.Add(numHighlight);

            // 白平衡跟踪（驱动「清理」页 → ICAP 40995：0=禁用 1=启用 2=自动）
            lblWb = new Label { Text = "白平衡跟踪", Left = 152, Top = 66, AutoSize = true };
            g3.Controls.Add(lblWb);
            cboWb = new ComboBox { Left = 230, Top = 62, Width = 72, DropDownStyle = ComboBoxStyle.DropDownList };
            cboWb.Items.AddRange(new object[] { "禁用", "启用", "自动" });
            cboWb.SelectedIndexChanged += (s, e) => SaveCfg();
            g3.Controls.Add(cboWb);

            // 清除颜色（驱动「清理」页 → PFU 私有能力 40985：0=无 1=自动 2=白色）
            // 名字与驱动界面一致：无(E) / 自动(A) / 白色(W)
            lblDrop = new Label { Text = "清除颜色", Left = 14, Top = 104, AutoSize = true };
            g3.Controls.Add(lblDrop);
            cboDrop = new ComboBox { Left = 80, Top = 100, Width = 76, DropDownStyle = ComboBoxStyle.DropDownList };
            cboDrop.Items.AddRange(new object[] { "无", "自动", "白色" });
            cboDrop.SelectedIndexChanged += (s, e) => { if (!loading) SaveCfg(); UpdateDropNow(); };
            g3.Controls.Add(cboDrop);

            // 光滑度（40960 = 自动时生效，41061 = 白色时生效；两者同写，避免驱动按模式各存一份时错位）
            lblSmooth = new Label { Text = "光滑度", Left = 176, Top = 104, AutoSize = true };
            g3.Controls.Add(lblSmooth);
            numSmooth = new NumericUpDown { Left = 232, Top = 100, Width = 54, Minimum = -5, Maximum = 5, Value = -5 };
            numSmooth.ValueChanged += (s, e) => { if (!loading) SaveCfg(); UpdateDropNow(); };
            g3.Controls.Add(numSmooth);
            lblSmoothHint = new Label { Text = "低 ←→ 高", Left = 292, Top = 104, AutoSize = true, ForeColor = Color.FromArgb(95, 95, 95) };
            g3.Controls.Add(lblSmoothHint);
            Controls.Add(g3);

            // ---------- 图像后处理（1.1）----------
            // 位置：四个操作按钮上方。日志框相应下移并压缩 92px。
            var gPost = new GroupBox { Text = "图像后处理", Left = 12, Top = 348, Width = 596, Height = 92 };
            chkPostEnable = new CheckBox { Text = "启用", Left = 14, Top = 24, AutoSize = true };
            chkPostEnable.CheckedChanged += (s, e) => { UpdatePostUi(); if (!loading) SaveCfg(); };
            gPost.Controls.Add(chkPostEnable);

            cboPostKind = new ComboBox { Left = 72, Top = 22, Width = 96, DropDownStyle = ComboBoxStyle.DropDownList };
            cboPostKind.Items.AddRange(new object[] { "HTTP 服务", "本地脚本" });
            cboPostKind.SelectedIndexChanged += (s, e) => { UpdatePostUi(); if (!loading) SaveCfg(); };
            gPost.Controls.Add(cboPostKind);

            chkPostLossless = new CheckBox { Text = "无损中间件", Left = 176, Top = 24, AutoSize = true };
            chkPostLossless.CheckedChanged += (s, e) => { if (!loading) SaveCfg(); };
            gPost.Controls.Add(chkPostLossless);

            lblQueueCap = new Label { Text = "队列", Left = 268, Top = 26, AutoSize = true };
            gPost.Controls.Add(lblQueueCap);
            cboQueueCap = new ComboBox { Left = 302, Top = 22, Width = 56, DropDownStyle = ComboBoxStyle.DropDownList };
            cboQueueCap.Items.AddRange(new object[] { "50", "100", "200" });
            cboQueueCap.SelectedIndexChanged += (s, e) => { if (!loading) SaveCfg(); };
            gPost.Controls.Add(cboQueueCap);

            chkPostMem = new CheckBox { Text = "内存缓冲", Left = 370, Top = 24, AutoSize = true };
            chkPostMem.CheckedChanged += (s, e) => { UpdatePostUi(); if (!loading) SaveCfg(); };
            gPost.Controls.Add(chkPostMem);
            cboMemMB = new ComboBox { Left = 452, Top = 22, Width = 86, DropDownStyle = ComboBoxStyle.DropDownList };
            cboMemMB.Items.AddRange(new object[] { "128 MB", "256 MB", "512 MB" });   // 32 位进程别超过 512 MB
            cboMemMB.SelectedIndexChanged += (s, e) => { if (!loading) SaveCfg(); };
            gPost.Controls.Add(cboMemMB);

            lblPostTarget = new Label { Text = "地址", Left = 14, Top = 60, AutoSize = true };
            gPost.Controls.Add(lblPostTarget);
            txtPostUrl = new TextBox { Left = 52, Top = 56, Width = 300 };
            txtPostUrl.Leave += (s, e) => { if (!loading) SaveCfg(); };
            gPost.Controls.Add(txtPostUrl);
            txtPostScript = new TextBox { Left = 52, Top = 56, Width = 286, Visible = false };
            gPost.Controls.Add(txtPostScript);
            btnPostBrowse = new Button { Text = "…", Left = 344, Top = 55, Width = 30, Height = 25, Visible = false };
            btnPostBrowse.Click += (s, e) =>
            {
                using (var d = new OpenFileDialog { Filter = "脚本 (*.py;*.bat;*.cmd;*.exe)|*.py;*.bat;*.cmd;*.exe|所有文件 (*.*)|*.*" })
                    if (d.ShowDialog(this) == DialogResult.OK) { txtPostScript.Text = d.FileName; SaveCfg(); }
            };
            gPost.Controls.Add(btnPostBrowse);
            btnPostTest = new Button { Text = "测试连接", Left = 358, Top = 54, Width = 84, Height = 26 };
            btnPostTest.Click += (s, e) => TestPostInteractive();
            gPost.Controls.Add(btnPostTest);
            lblPostTimeout = new Label { Text = "超时(秒)", Left = 448, Top = 60, AutoSize = true };
            gPost.Controls.Add(lblPostTimeout);
            numPostTimeout = new NumericUpDown { Left = 500, Top = 56, Width = 56, Minimum = 5, Maximum = 300, Value = 60 };
            numPostTimeout.ValueChanged += (s, e) => { if (!loading) SaveCfg(); };
            gPost.Controls.Add(numPostTimeout);
            Controls.Add(gPost);

            // ---------- 操作 ----------
            btnScan = new Button { Text = "开 始 扫 描", Left = 12, Top = 446, Width = 190, Height = 46, Font = new Font("Microsoft YaHei UI", 11F, FontStyle.Bold) };
            btnScan.Click += BtnScan_Click;
            Controls.Add(btnScan);
            btnOpen = new Button { Text = "打开输出目录", Left = 208, Top = 446, Width = 100, Height = 46 };
            btnOpen.Click += (s, e) => OpenFolder();
            Controls.Add(btnOpen);
            btnScanner = new Button { Text = "选择扫描仪", Left = 314, Top = 446, Width = 110, Height = 46 };
            btnScanner.Click += (s, e) => ChooseScanner();
            tipHint.SetToolTip(btnScanner, "只列出配置里 ScannerFilter 命中的机器（默认只留富士通 fi 系列高速机）\r\n本机另外装着的平板/别家扫描仪不会出现在这里；要放开就改 config.ini 的 ScannerFilter");
            Controls.Add(btnScanner);
            btnDriver = new Button { Text = "PaperStreamIP", Left = 430, Top = 446, Width = 178, Height = 46 };
            btnDriver.Click += BtnDriver_Click;
            Controls.Add(btnDriver);

            // 状态行已取消：扫描仪名显示在标题栏，进度看「开始扫描」按钮与日志框

            txtLog = new TextBox { Left = 12, Top = 498, Width = 596, Height = ClientHeight - 510, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BackColor = Color.FromArgb(250, 250, 250) };
            Controls.Add(txtLog);

            // ---------- 右侧可展开面板 ----------
            pnlAdv = new FlowLayoutPanel { Left = LeftPanelRight, Top = 6, Width = 380, Height = ClientHeight - 18, Visible = true,
                                           FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true };
            var p1 = new GroupBox { Text = "扫描流程", Width = 360, Height = 80, Margin = new Padding(0, 0, 0, 8) };
            chkContinue = new CheckBox { Text = "连续扫描", Left = 14, Top = 20, AutoSize = true };
            chkContinue.CheckedChanged += (s, e) => SaveCfg();
            p1.Controls.Add(chkContinue);
            chkAutoFinish = new CheckBox { Text = "续扫提示自动完成", Left = 14, Top = 48, AutoSize = true, Checked = true };
            chkAutoFinish.CheckedChanged += (s, e) => { ApplyAutoFinish(); SaveCfg(); };
            p1.Controls.Add(chkAutoFinish);
            // 等待阈值（config.ini 的 AutoFinishWait）：改完立刻生效，不用重启
            numAutoFinishSec = new NumericUpDown { Left = 150, Top = 44, Width = 56, Minimum = 0, Maximum = 120, Value = 5 };
            numAutoFinishSec.ValueChanged += (s, e) => { ApplyAutoFinish(); SaveCfg(); };
            p1.Controls.Add(numAutoFinishSec);
            lblAutoFinishSec = new Label { Text = "秒（0=不自动点）", Left = 212, Top = 48, AutoSize = true, ForeColor = Color.FromArgb(95, 95, 95) };
            p1.Controls.Add(lblAutoFinishSec);
            pnlAdv.Controls.Add(p1);

            var p2 = new GroupBox { Text = "页边距", Width = 360, Height = 132, Margin = new Padding(0, 0, 0, 8) };
            // 41024 = 边缘修复（0/1）
            chkMarginFix = new CheckBox { Text = "边缘修复", Left = 14, Top = 22, AutoSize = true, Checked = true };
            chkMarginFix.CheckedChanged += (s, e) => SaveCfg();
            p2.Controls.Add(chkMarginFix);
            // 40996 = 页边填补（0/1）
            chkPadding = new CheckBox { Text = "页边填补", Left = 14, Top = 46, AutoSize = true, Checked = true };
            chkPadding.CheckedChanged += (s, e) => SaveCfg();
            p2.Controls.Add(chkPadding);
            // 40998 = 填补区域四边幅度（FIX32 数组，0.1 = 1mm）
            lblPadMm = new Label { Text = "填补幅度", Left = 14, Top = 74, AutoSize = true };
            p2.Controls.Add(lblPadMm);
            numPadMm = new NumericUpDown { Left = 84, Top = 70, Width = 56, Minimum = 0, Maximum = 10, DecimalPlaces = 1, Increment = 0.5M, Value = 1M };
            numPadMm.ValueChanged += (s, e) => SaveCfg();
            p2.Controls.Add(numPadMm);
            lblPadHint = new Label { Text = "mm（四边相同）", Left = 144, Top = 74, AutoSize = true, ForeColor = Color.FromArgb(95, 95, 95) };
            p2.Controls.Add(lblPadHint);
            // 41000 = 边缘裁剪·边距（FIX32，单位 mm；驱动「边缘裁剪」页 → 输出大小=边距 → 边距(R)）
            lblCrop = new Label { Text = "裁切边距", Left = 14, Top = 102, AutoSize = true };
            p2.Controls.Add(lblCrop);
            numCropMm = new NumericUpDown { Left = 84, Top = 98, Width = 56, Minimum = 0M, Maximum = 5M, DecimalPlaces = 1, Increment = 0.5M, Value = 0M };
            numCropMm.ValueChanged += (s, e) => SaveCfg();
            p2.Controls.Add(numCropMm);
            lblCropHint = new Label { Text = "mm（边缘裁剪用）", Left = 144, Top = 102, AutoSize = true, ForeColor = Color.FromArgb(95, 95, 95) };
            p2.Controls.Add(lblCropHint);
            pnlAdv.Controls.Add(p2);

            var p3 = new GroupBox { Text = "消除装订孔", Width = 360, Height = 100, Margin = new Padding(0, 0, 0, 8) };
            // 33009 = 0 禁用 / 1 启用+白色填充 / 2 启用+背景色填充；41093 = 模式 0 标准 1 高级
            chkHole = new CheckBox { Text = "启用", Left = 14, Top = 22, AutoSize = true, Checked = true };
            chkHole.CheckedChanged += (s, e) => SaveCfg();
            p3.Controls.Add(chkHole);
            lblHoleFill = new Label { Text = "填充颜色", Left = 14, Top = 46, AutoSize = true };
            p3.Controls.Add(lblHoleFill);
            cboHoleFill = new ComboBox { Left = 104, Top = 42, Width = 108, DropDownStyle = ComboBoxStyle.DropDownList };
            cboHoleFill.Items.AddRange(new object[] { "白色", "背景色" });
            cboHoleFill.SelectedIndexChanged += (s, e) => SaveCfg();
            p3.Controls.Add(cboHoleFill);
            lblHoleMode = new Label { Text = "模式", Left = 14, Top = 74, AutoSize = true };
            p3.Controls.Add(lblHoleMode);
            cboHoleMode = new ComboBox { Left = 104, Top = 70, Width = 108, DropDownStyle = ComboBoxStyle.DropDownList };
            cboHoleMode.Items.AddRange(new object[] { "标准", "高级" });
            cboHoleMode.SelectedIndexChanged += (s, e) => SaveCfg();
            p3.Controls.Add(cboHoleMode);
            pnlAdv.Controls.Add(p3);

            var pBlank = new GroupBox { Text = "空白页检测", Width = 360, Height = 76, Margin = new Padding(0, 0, 0, 8) };
            // 4404：-2=禁用 -1=启用；41085：判定边距（整数毫米）
            chkBlank = new CheckBox { Text = "跳过空白页", Left = 14, Top = 22, AutoSize = true, Checked = true };
            chkBlank.CheckedChanged += (s, e) => SaveCfg();
            pBlank.Controls.Add(chkBlank);
            lblBlankMm = new Label { Text = "判定边距", Left = 14, Top = 48, AutoSize = true };
            pBlank.Controls.Add(lblBlankMm);
            numBlankMm = new NumericUpDown { Left = 84, Top = 44, Width = 56, Minimum = 0, Maximum = 30, Value = 4 };
            numBlankMm.ValueChanged += (s, e) => SaveCfg();
            pBlank.Controls.Add(numBlankMm);
            pBlank.Controls.Add(new Label { Text = "mm", Left = 146, Top = 48, AutoSize = true, ForeColor = Color.FromArgb(95, 95, 95) });
            // 40970：内容灵敏度（-5..+5，驱动「检测空白页 → 内容灵敏度」）。数值越大越容易判成"有内容"。
            lblBlankSens = new Label { Text = "内容灵敏度", Left = 180, Top = 48, AutoSize = true };
            pBlank.Controls.Add(lblBlankSens);
            numBlankSens = new NumericUpDown { Left = 254, Top = 44, Width = 52, Minimum = -5, Maximum = 5, Value = -3 };
            numBlankSens.ValueChanged += (s, e) => SaveCfg();
            pBlank.Controls.Add(numBlankSens);
            pnlAdv.Controls.Add(pBlank);

            var p5 = new GroupBox { Text = "维护", Width = 360, Height = 128, Margin = new Padding(0, 0, 0, 8) };
            var btnEnv = new Button { Text = "环境检查", Left = 12, Top = 22, Width = 336, Height = 30 };
            btnEnv.Name = "btnEnvCheck";
            btnEnv.Click += (s, e) => RunEnvCheck();
            p5.Controls.Add(btnEnv);
            tipHint.SetToolTip(btnEnv, "检查驱动/DSM/数据源/模板/配置/目录是否齐全，结果同时写 logs\\envcheck-*.txt");
            var btnDeep = new Button { Text = "深度复位", Left = 12, Top = 58, Width = 336, Height = 30 };
            btnDeep.Name = "btnDeep";
            btnDeep.Click += (s, e) => { if (MessageBox.Show("深度复位会结束驱动宿主进程并重建接口（也会顺手结束 ScandAll PRO），正在扫描时会中断。继续？", "扫描工具", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) == DialogResult.OK) DeepReset(); };
            p5.Controls.Add(btnDeep);
            p5.Controls.Add(new Label { Text = "卡住/异常时用「深度复位」（会自动重启）", Left = 12, Top = 98, AutoSize = true, ForeColor = Color.FromArgb(120, 120, 120) });
            pnlAdv.Controls.Add(p5);

            // ---------- 预设配置（能力快照的保存 / 载入） ----------
            var pSnap = new GroupBox { Text = "预设配置", Width = 360, Height = 96, Margin = new Padding(0, 0, 0, 8) };
            lblSnap = new Label { Text = "载入设置", Left = 14, Top = 26, AutoSize = true };
            pSnap.Controls.Add(lblSnap);
            cboSnap = new ComboBox { Left = 82, Top = 22, Width = 184, DropDownStyle = ComboBoxStyle.DropDownList };
            cboSnap.SelectedIndexChanged += (s, e) => { if (!loading && cboSnap.SelectedIndex > 0) LoadNamedSnapshot(cboSnap.SelectedItem.ToString()); };
            pSnap.Controls.Add(cboSnap);
            btnLoadFile = new Button { Text = "…", Left = 272, Top = 21, Width = 34, Height = 26 };
            btnLoadFile.Click += (s, e) => LoadSnapshotFromFile();
            pSnap.Controls.Add(btnLoadFile);
            tipHint.SetToolTip(btnLoadFile, "从其它位置载入能力快照文件（.xml）");
            btnLoadSnap = new Button { Text = "载入", Left = 12, Top = 58, Width = 168, Height = 30 };
            btnLoadSnap.Click += (s, e) =>
            {
                if (cboSnap.SelectedIndex <= 0) { AddLog("先在「载入设置」下拉里选一个快照。"); return; }
                LoadNamedSnapshot(cboSnap.SelectedItem.ToString());
            };
            pSnap.Controls.Add(btnLoadSnap);
            btnSaveSnap = new Button { Text = "保存预设", Left = 188, Top = 58, Width = 168, Height = 30 };
            btnSaveSnap.Click += (s, e) => SaveSnapshotInteractive();
            pSnap.Controls.Add(btnSaveSnap);
            pnlAdv.Controls.Add(pSnap);

            // ---------- 热键（右下角：开关 + 六个全局键位） ----------
            var p6 = new GroupBox { Text = "热键", Width = 360, Height = 178, Margin = new Padding(0, 0, 0, 8) };
            chkHkArm = new CheckBox { Text = "启用全局热键", Left = 14, Top = 22, AutoSize = true };
            chkHkArm.CheckedChanged += (s, e) => { if (!loading) ApplyArm(chkHkArm.Checked); };
            p6.Controls.Add(chkHkArm);

            p6.Controls.Add(new Label { Text = "扫描", Left = 14, Top = 54, AutoSize = true });
            txtHkScan = new HotkeyBox { Left = 52, Top = 50, Width = 96 };
            p6.Controls.Add(txtHkScan);
            p6.Controls.Add(new Label { Text = "卷号", Left = 162, Top = 54, AutoSize = true });
            txtHkVolume = new HotkeyBox { Left = 200, Top = 50, Width = 96 };
            p6.Controls.Add(txtHkVolume);

            // 顺序（2026-12-08 按要求调整）：扫描/卷号 → 置顶/隐藏 → 启用/禁用（启用固定在左下角）
            p6.Controls.Add(new Label { Text = "置顶", Left = 14, Top = 80, AutoSize = true });
            txtHkFront = new HotkeyBox { Left = 52, Top = 76, Width = 96 };
            p6.Controls.Add(txtHkFront);
            p6.Controls.Add(new Label { Text = "隐藏", Left = 162, Top = 80, AutoSize = true });
            txtHkHide = new HotkeyBox { Left = 200, Top = 76, Width = 96 };
            p6.Controls.Add(txtHkHide);

            p6.Controls.Add(new Label { Text = "启用", Left = 14, Top = 106, AutoSize = true });
            txtHkEnable = new HotkeyBox { Left = 52, Top = 102, Width = 96 };
            p6.Controls.Add(txtHkEnable);
            p6.Controls.Add(new Label { Text = "禁用", Left = 162, Top = 106, AutoSize = true });
            txtHkDisable = new HotkeyBox { Left = 200, Top = 102, Width = 96 };
            p6.Controls.Add(txtHkDisable);

            btnHkApply = new Button { Text = "应用", Left = 12, Top = 136, Width = 336, Height = 30 };
            p6.Controls.Add(btnHkApply);
            btnHkApply.Click += (s, e) => ApplyHotkeySettings();
            var hkBoxes = new[] {
                new KeyValuePair<HotkeyBox,int>(txtHkScan, HK_SCAN),
                new KeyValuePair<HotkeyBox,int>(txtHkVolume, HK_VOLUME),
                new KeyValuePair<HotkeyBox,int>(txtHkFront, HK_FRONT),
                new KeyValuePair<HotkeyBox,int>(txtHkEnable, HK_ENABLE),
                new KeyValuePair<HotkeyBox,int>(txtHkDisable, HK_DISABLE),
                new KeyValuePair<HotkeyBox,int>(txtHkHide, HK_HIDE)
            };
            foreach (var pair in hkBoxes)
            {
                var hb = pair.Key; int hid = pair.Value;
                hb.CaptureStarted += (s, e) => HotkeyCaptureBegin();
                hb.CaptureEnded += (s, e) => { HotkeyCaptureEnd(); ProbeHotkeyBox(hb, hid); };
                tipHint.SetToolTip(hb, "点进来后直接按下要用的组合键（Ctrl+F1 / PgDn / ScreenLock …）\r\n录入期间全局热键会临时释放，离开输入框自动恢复\r\nEsc 恢复原值；右键可切「手动输入」");
            }
            txtHkScan.Revert = () => Hk("HK_Scan", "PgDn");
            txtHkVolume.Revert = () => Hk("HK_Volume", "PgUp");
            txtHkFront.Revert = () => Hk("HK_Front", "Pause");
            txtHkEnable.Revert = () => Hk("HK_Enable", "Ctrl+F1");
            txtHkDisable.Revert = () => Hk("HK_Disable", "Alt+F1");
            txtHkHide.Revert = () => Hk("HK_Hide", "ScreenLock");
            p6.Controls.Add(btnHkApply);
            tipHint.SetToolTip(p6, "全局热键：\r\n扫描=开始扫描  卷号=呼出并删卷号末位  置顶=呼出并置顶\r\n隐藏=取消置顶并最小化（老板键），再按一次恢复\r\n\r\n改键位：点进输入框，直接按下要用的组合键（如 Ctrl+F1）即自动填入；\r\nEsc 恢复原值；右键可切「手动输入」自己敲键名。\r\n写法：PgDn / Pause / Ctrl+F1 / ScreenLock");
            pnlAdv.Controls.Add(p6);
            Controls.Add(pnlAdv);

            // ---------- 右下角版本号（方便一眼认出跑的是哪一版；窗口缩放/收起面板时自动跟着走） ----------
            lblVersion = new Label
            {
                Name = "lblVersion",
                Text = "v" + Program.ToolVersion,
                AutoSize = false,
                Width = 96,
                Height = 16,
                Left = ClientSize.Width - 108,
                Top = ClientSize.Height - 20,
                TextAlign = ContentAlignment.MiddleRight,
                ForeColor = Color.FromArgb(150, 150, 150),
                Font = new Font("Microsoft YaHei UI", 8F),
                Anchor = AnchorStyles.Bottom | AnchorStyles.Right
            };
            Controls.Add(lblVersion);
            lblVersion.BringToFront();

            // 给控件加 ASCII 自动化 ID，便于 UIAutomation 脚本测试（也方便以后写自动化）
            btnScan.Name = "btnScan"; btnOpen.Name = "btnOpen"; btnBrowse.Name = "btnBrowse";
            btnDriver.Name = "btnDriver";
            btnWeak.Name = "btnWeak"; btnMid.Name = "btnMid"; btnStrong.Name = "btnStrong"; btnAuto.Name = "btnAuto";
            btnDeep.Name = "btnDeep";
            txtLog.Name = "txtLog"; txtVolume.Name = "txtVolume"; txtOutRoot.Name = "txtOutRoot";
            numPage.Name = "numPage"; numHighlight.Name = "numHighlight"; numJpeg.Name = "numJpeg";
            numArchiveEvery.Name = "numArchiveEvery";
            chkPostEnable.Name = "chkPostEnable"; cboPostKind.Name = "cboPostKind";
            chkPostLossless.Name = "chkPostLossless";
            lblQueueCap.Name = "lblQueueCap"; cboQueueCap.Name = "cboQueueCap";
            chkPostMem.Name = "chkPostMem"; cboMemMB.Name = "cboMemMB";
            txtPostUrl.Name = "txtPostUrl"; txtPostScript.Name = "txtPostScript";
            btnPostTest.Name = "btnPostTest"; btnPostBrowse.Name = "btnPostBrowse";
            numPostTimeout.Name = "numPostTimeout";
            cboDpi.Name = "cboDpi"; chkMultiFeed.Name = "chkMultiFeed";
            lblPaper.Name = "lblPaper"; cboPaper.Name = "cboPaper";
            cboWb.Name = "cboWb"; cboFeeder.Name = "cboFeeder";
            cboDrop.Name = "cboDrop"; numSmooth.Name = "numSmooth";
            cboSnap.Name = "cboSnap"; btnLoadFile.Name = "btnLoadFile"; btnLoadSnap.Name = "btnLoadSnap"; btnSaveSnap.Name = "btnSaveSnap";
            chkHkArm.Name = "chkHkArm"; txtHkHide.Name = "txtHkHide";
            chkMarginFix.Name = "chkMarginFix"; chkPadding.Name = "chkPadding"; numPadMm.Name = "numPadMm"; numCropMm.Name = "numCropMm";
            chkHole.Name = "chkHole"; chkBlank.Name = "chkBlank"; lblBlankSens.Name = "lblBlankSens"; numBlankSens.Name = "numBlankSens"; chkAutoFinish.Name = "chkAutoFinish"; numBlankMm.Name = "numBlankMm"; numAutoFinishSec.Name = "numAutoFinishSec"; cboHoleFill.Name = "cboHoleFill"; cboHoleMode.Name = "cboHoleMode"; btnSoft.Name = "btnSoft"; pnlAdv.Name = "pnlAdv";

            // 布局自检（递归：分组框/面板里的子控件也要检查是否越界）
            CheckLayout();

            cfg.Load();
            txtVolume.Text = cfg.Get("Volume", "1804341");
            txtOutRoot.Text = cfg.Get("OutRoot", @"E:\扫描专区");
            numHighlight.Value = Math.Max(0, Math.Min(255, cfg.GetInt("Highlight", 215)));
            numJpeg.Value = Math.Max(1, Math.Min(7, cfg.GetInt("JpegQuality", 7)));
            numArchiveEvery.Value = Math.Max(1, Math.Min(500, cfg.GetInt("ArchiveEvery", 10)));

            // 图像后处理
            chkPostEnable.Checked = cfg.Get("PostEnable", "0") == "1";
            chkPostLossless.Checked = cfg.Get("PostLossless", "0") == "1";
            {
                int qcap = cfg.GetInt("PostQueueMax", 50);
                cboQueueCap.SelectedIndex = qcap <= 50 ? 0 : (qcap <= 100 ? 1 : 2);
            }
            chkPostMem.Checked = cfg.Get("PostMemBuffer", "0") == "1";
            {
                int mb = cfg.GetInt("PostMemMaxMB", 256);
                cboMemMB.SelectedIndex = mb <= 128 ? 0 : (mb <= 256 ? 1 : 2);
            }
            cboPostKind.SelectedIndex = Math.Max(0, Math.Min(1, cfg.GetInt("PostKind", 0)));
            txtPostUrl.Text = cfg.Get("PostUrl", "http://192.168.1.202:18080/v1/deskew");
            txtPostScript.Text = cfg.Get("PostScript", "");
            numPostTimeout.Value = Math.Max(5M, Math.Min(300M, cfg.GetInt("PostTimeoutSec", 60)));
            UpdatePostUi();
            string dpi = cfg.Get("Dpi", "200");
            if (!cboDpi.Items.Contains(dpi)) dpi = "200";
            cboDpi.SelectedItem = dpi;
            cboPaper.SelectedIndex = PaperValToUi(cfg.GetInt("PaperSize", 0));
            chkMultiFeed.Checked = cfg.Get("MultiFeed", "0") == "1";
            chkContinue.Checked = cfg.Get("Continue", "0") == "1";

            cboWb.SelectedIndex = Math.Max(0, Math.Min(2, cfg.GetInt("WbFollower", 0)));
            cboDrop.SelectedIndex = Math.Max(0, Math.Min(2, cfg.GetInt("DropColor", 0)));
            numSmooth.Value = Math.Max(-5M, Math.Min(5M, cfg.GetInt("Smoothness", -5)));
            cboFeeder.SelectedIndex = Math.Max(0, Math.Min(2, cfg.GetInt("Feeder", 2)));
            chkMarginFix.Checked = cfg.Get("MarginFix", "1") == "1";
            chkPadding.Checked = cfg.Get("Padding", "1") == "1";
            numPadMm.Value = Math.Max(0M, Math.Min(10M, (decimal)cfg.GetInt("PadMm10", 10) / 10M));
            numCropMm.Value = Math.Max(0M, Math.Min(5M, (decimal)cfg.GetInt("CropMm10", 0) / 10M));
            chkHole.Checked = cfg.GetInt("Hole", 1) > 0;
            cboHoleFill.SelectedIndex = Math.Max(0, Math.Min(1, cfg.GetInt("HoleFill", 0)));
            cboHoleMode.SelectedIndex = Math.Max(0, Math.Min(1, cfg.GetInt("HoleMode", 0)));
            chkBlank.Checked = cfg.Get("Blank", "1") == "1";
            chkAutoFinish.Checked = cfg.Get("AutoFinish", "1") == "1";
            numAutoFinishSec.Value = Math.Max(0M, Math.Min(120M, cfg.GetInt("AutoFinishWait", 5)));
            numBlankMm.Value = Math.Max(0M, Math.Min(30M, cfg.GetInt("BlankMm", 4)));
            numBlankSens.Value = Math.Max(-5M, Math.Min(5M, cfg.GetInt("BlankSens", -3)));
            if (cfg.Get("AutoMode", "0") == "1") SetMode(-1, false);
            else if (cfg.GetInt("TonePreset", 5) == 1) SetSoft(false);
                else AddLog("漂白：" + (int)numHighlight.Value + "（手动）");
            UpdateBleachNow();
            UpdateDropNow();

            txtVolume.Leave += (s, e) => { SuggestPageStart(); SaveCfg(); };
            txtOutRoot.Leave += (s, e) => { SuggestPageStart(); SaveCfg(); };
            numPage.ValueChanged += (s, e) => { if (!suppressPageEvent) pageEditedByUser = true; SaveCfg(); };
            numJpeg.ValueChanged += (s, e) => SaveCfg();
            cboDpi.SelectedIndexChanged += (s, e) => SaveCfg();
            chkMultiFeed.CheckedChanged += (s, e) => SaveCfg();
            chkContinue.CheckedChanged += (s, e) => SaveCfg();

            Shown += MainForm_Shown;
            FormClosing += MainForm_FormClosing;
            loading = false;
        }

        void SetMode(int highlight, bool save = true)
        {
            if (highlight < 0)
            {
                cfg.Set("AutoMode", "1");
                AddLog("漂白：自动（不覆盖漂白值，沿用驱动侧设定）"); UpdateBleachNow();
                if (save) AddLog("已切到「自动」模式：不再覆盖漂白值，沿用驱动侧设定");
            }
            else
            {
                cfg.Set("AutoMode", "0");
                cfg.Set("TonePreset", "5");   // 41021=5 = 普通色调曲线（与历史设置槽一致）
                numHighlight.Value = highlight;
                AddLog("漂白：" + highlight + "（手动）"); UpdateBleachNow();
                if (save) AddLog("漂白 = " + highlight + "（手动，色调预设=普通）");
            }
            if (save) SaveCfg();
        }

        // 刷新「当前：…」读数（组内常显）
        void UpdateBleachNow()
        {
            try
            {
                if (lblBleachNow == null) return;
                int preset = cfg.GetInt("TonePreset", 5);
                string text;
                if (AutoMode) text = "当前：自动（不覆盖漂白）";
                else if (preset == 1) text = "当前：柔和（不吃漂白）";
                else text = "当前：自定义　漂白 " + (int)numHighlight.Value;   // 只有自定义模式漂白才生效
                lblBleachNow.Text = text;
                Log.W("[ui] 当前漂白读数：" + text);
            }
            catch { }
        }

        // 光滑度只在「自动 / 白色」下起作用；选「无」时驱动会忽略它，提示行里写清楚免得调了以为有用
        void UpdateDropNow()
        {
            try
            {
                if (lblSmoothHint == null || cboDrop == null) return;
                int drop = Math.Max(0, cboDrop.SelectedIndex);
                lblSmoothHint.Text = drop == 0 ? "低 ←→ 高　（选自动/白色才生效）" : "低 ←→ 高";
            }
            catch { }
        }

        // 柔和：色调调节预设 = 柔和（4352=0，41021=1），不覆盖漂白值
        void SetSoft(bool save = true)
        {
            cfg.Set("AutoMode", "0");
            cfg.Set("TonePreset", "1");
                AddLog("漂白：柔和（色调预设=柔和，不改漂白值）"); UpdateBleachNow();
            if (save) { AddLog("已切到「柔和」：色调预设=柔和（41021=1），漂白值不覆盖"); SaveCfg(); }
        }

        // ---------- 能力探测与灰显 ----------
        // 目的：老驱动/别的机型缺某些能力时，把对应控件灰掉，避免"能调但没效果"
        void LoadCapProbe()
        {
            capSupport = null; capProbeSource = "";
            var files = new List<string>();
            try
            {
                string over = cfg.Get("CapProbePath", "");
                if (!string.IsNullOrEmpty(over)) files.Add(over);
                files.Add(Program.LiveCaps);
                string fts = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                                          @"Fujitsu\iCube\FTS");
                if (Directory.Exists(fts))
                {
                    // 优先用驱动的默认槽（001 = fi-默认），它代表这台机器驱动支持的完整能力集；
                    // 其它槽可能是"防漏专用"之类改过的配置，能力集不一定完整
                    string s1 = Path.Combine(fts, "FTS_EX000001.xml");
                    if (File.Exists(s1)) files.Add(s1);
                    files.AddRange(Directory.GetFiles(fts, "FTS_EX*.xml")
                                            .OrderByDescending(f => File.GetLastWriteTime(f)).Take(3));
                }
            }
            catch (Exception ex) { Log.W("[cap] 收集探测源失败：" + ex.Message); }

            foreach (var f in files)
            {
                var set = TryReadCapIds(f);
                if (set != null) { capSupport = set; capProbeSource = f; break; }
            }
            Log.W("[cap] 能力探测：" + (capSupport == null
                    ? "未知（不做灰显）"
                    : capSupport.Count + " 项，来源 " + capProbeSource));
        }

        static HashSet<int> TryReadCapIds(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
                var set = new HashSet<int>();
                foreach (Match m in Regex.Matches(File.ReadAllText(path), @"<name>(\d+)</name>"))
                {
                    int id; if (int.TryParse(m.Groups[1].Value, out id)) set.Add(id);
                }
                return set.Count >= 20 ? set : null;   // 太少说明不是能力快照
            }
            catch { return null; }
        }

        void ApplyCapabilityGating()
        {
            try
            {
                capGated.Clear();
                bool known = capSupport != null;
                Func<int[], bool> any = ids => !known || ids.Any(i => capSupport.Contains(i));
                // name 只给"功能名"用（同一功能的多个控件传同一个名字，日志里只报一次）；给 null 表示纯装饰性标签
                Action<Control, int[], string> gate = (c, ids, name) =>
                {
                    if (c == null) return;
                    bool ok = any(ids);
                    c.Enabled = ok;
                    if (!ok && name != null && capGated.IndexOf(name) < 0) capGated.Add(name);
                };

                gate(chkMultiFeed, new[] { 32817 }, "多页进纸检测");
                gate(lblWb, new[] { 40995 }, null); gate(cboWb, new[] { 40995 }, "白平衡跟踪");
                gate(lblDrop, new[] { 40985 }, null); gate(cboDrop, new[] { 40985 }, "清除颜色");
                gate(lblSmooth, new[] { 40960, 41061 }, null);
                gate(numSmooth, new[] { 40960, 41061 }, "光滑度");
                gate(lblSmoothHint, new[] { 40960, 41061 }, null);
                gate(lblFeeder, new[] { 4115, 32818 }, null); gate(cboFeeder, new[] { 4115, 32818 }, "进纸来源");
                gate(chkMarginFix, new[] { 41024 }, "边缘修复");
                gate(chkPadding, new[] { 40996 }, "页边填补");
                gate(lblPadMm, new[] { 40998 }, null); gate(numPadMm, new[] { 40998 }, "填补幅度");
                gate(lblPadHint, new[] { 40998 }, null);
                gate(lblCrop, new[] { 41000 }, null); gate(numCropMm, new[] { 41000 }, "裁切边距");
                gate(lblCropHint, new[] { 41000 }, null);
                gate(chkHole, new[] { 33009 }, "消除装订孔");
                gate(lblHoleFill, new[] { 33009 }, null); gate(cboHoleFill, new[] { 33009 }, null);
                gate(lblHoleMode, new[] { 41093 }, null); gate(cboHoleMode, new[] { 41093 }, "装订孔模式");
                gate(chkBlank, new[] { 4404 }, "跳过空白页");
                gate(lblBlankMm, new[] { 41085 }, null); gate(numBlankMm, new[] { 41085 }, "空白页判定边距");
                gate(lblBlankSens, new[] { 40970 }, null); gate(numBlankSens, new[] { 40970 }, "空白页内容灵敏度");
                gate(chkContinue, new[] { 41044 }, "连续扫描");
                gate(btnWeak, new[] { 4362 }, null); gate(btnMid, new[] { 4362 }, null);
                gate(btnStrong, new[] { 4362 }, null); gate(numHighlight, new[] { 4362 }, "漂白");
                gate(btnSoft, new[] { 41021 }, "柔和预设"); gate(btnAuto, new[] { 4352 }, "色调自动");
                gate(cboDpi, new[] { 4376 }, "DPI");

                if (!known) return;
                if (capGated.Count > 0)
                {
                    AddLog("⚠ 本机驱动缺少 " + capGated.Count + " 项能力，已灰显不可调：" + string.Join("、", capGated.ToArray()));
                    Log.W("[cap] 已灰显：" + string.Join(" | ", capGated.ToArray()) + "（来源 " + capProbeSource + "）");
                }
                else Log.W("[cap] 全部功能可用（探测 " + capSupport.Count + " 项，来源 " + capProbeSource + "）");
            }
            catch (Exception ex) { Log.W("[cap] 灰显失败：" + ex.Message); }
        }

        // 递归检查控件是否超出窗口/父容器
        void CheckLayout()
        {
            CheckLayoutIn(this, ClientSize);
        }

        void CheckLayoutIn(Control parent, Size limit)
        {
            foreach (Control c in parent.Controls)
            {
                if (c.Visible && (c.Bottom > limit.Height || c.Right > limit.Width))
                    Log.W("[layout] 控件超出容器: " + c.GetType().Name + " [" + c.Text + "] bounds=" + c.Bounds +
                          " 容器=" + limit + " 父=" + parent.GetType().Name);
                if (c.Controls.Count > 0) CheckLayoutIn(c, c.Size);
            }
        }

        void MainForm_Shown(object sender, EventArgs e)
        {
            AddLog("工具目录：" + Program.Base + "　版本 " + Program.ToolVersion);
            int ilRid = Program.IntegrityRid();
            AddLog("[env] 进程完整性级别：" + Program.IntegrityName(ilRid) + (ilRid < 0 ? "" : "（0x" + ilRid.ToString("X4") + "）"));
            if (ilRid >= 0 && ilRid < 0x2000)
                AddLog("⚠ 本程序以受限（低完整性）身份运行：写 " + Program.ProfileDir +
                       " 会被拒绝、扫描仪也可能枚举不到。请从资源管理器正常启动 ScandTool。");
            LoadCapProbe();
            ApplyCapabilityGating();
            try
            {
                scanner = CreateEngine();
                scanner.SetFilter(cfg.Get("ScannerFilter", "FUJITSU;fi-;PaperStream"), cfg.GetInt("ScannerFilterFallback", 0) == 1);
                scanner.Init(); apiReady = true;
                AddLog("扫描引擎：" + scanner.EngineName);
                var profs = scanner.ListProfiles();
                if (profs != null && profs.Length > 0) AddLog("ScandAll 配置：" + string.Join(", ", profs));
                if (scanner is TwainScanner)
                {
    
                    AddLog("TWAIN 模式：参数通过 CUSTOMDSDATA 直接交给驱动，不写 C:\\ProgramData，也不需要 ScandAll PRO");
                }
                SuggestPageStart();
                CheckScanners(true);
            }
            catch (Exception ex) { apiReady = false; AddLog("API 初始化失败：" + Scanner.Describe(ex)); }
            if (Process.GetProcessesByName("ScandAllPro").Length > 0)
                AddLog(scanner is TwainScanner
                    ? "提示：ScandAll PRO 正在运行，TWAIN 直连不受影响（实测不冲突）。"
                    : "⚠ ScandAll PRO 正在运行 —— 扫描前需要关掉它（或用「深度复位」一键清理）。");
            AddLog("参数映射：色调自动=4352，色调预设=41021（5普通/1柔和），多页进纸=32817，白平衡跟踪=40995，清除颜色=40985，光滑度=40960(自动)+41061(白色)，进纸来源=4115+32818（可在 config.ini 调整）");
            AddLog("[cfg] 读入: " + cfg.Dump());
            AddLog("[cfg] 控件: JPG=" + (int)numJpeg.Value + " DPI=" + (cboDpi.SelectedItem ?? "<null>") + " 多页=" + chkMultiFeed.Checked + " 连续=" + chkContinue.Checked + " 归档=" + (int)numArchiveEvery.Value + "页/次 自动=" + AutoMode + " 预设=" + cfg.GetInt("TonePreset", 5) + " 漂白=" + (int)numHighlight.Value + " 白平衡=" + (cboWb.SelectedItem ?? "<null>") + " 清除颜色=" + (cboDrop.SelectedItem ?? "<null>") + "/光滑度" + (int)numSmooth.Value + " 右侧面板=" + (pnlAdv.Visible ? "展开" : "收起") + " 卷号=" + txtVolume.Text + " 页号=" + (int)numPage.Value);
            HotkeyInit();
            ApplyAutoFinish();
            RefreshSnapList();
        }


        // 选扫描引擎：config.ini 的 Engine=twain（默认，只要驱动）| scandall（老路子，要装 ScandAll PRO）
        IScanEngine CreateEngine()
        {
            string want = (cfg.Get("Engine", "twain") ?? "twain").Trim().ToLowerInvariant();
            Log.W("[engine] config Engine=" + want);
            if (want == "scandall")
            {
                if (Directory.Exists(Program.ApiDir)) return new Scanner();
                AddLog("⚠ Engine=scandall 但没找到 " + Program.ApiDir + "　→ 改用 TWAIN 直连");
            }
            return new TwainScanner();
        }

        void SaveCfg()
        {
            // 载入配置的过程中绝不能写盘：那时还有一半控件是默认值（比如 进纸来源 还是 -1），
            // 一旦写下去就会把配置文件里的好值改成默认值（历史上"每次都变回正面单面"就是这个原因）。
            if (loading || IsDisposed) return;
            cfg.Set("Volume", txtVolume.Text.Trim());
            cfg.Set("OutRoot", txtOutRoot.Text.Trim());
            cfg.Set("Page", ((int)numPage.Value).ToString());
            cfg.Set("Highlight", ((int)numHighlight.Value).ToString());
            cfg.Set("JpegQuality", ((int)numJpeg.Value).ToString());
            cfg.Set("ArchiveEvery", ((int)numArchiveEvery.Value).ToString());
            cfg.Set("PostEnable", chkPostEnable.Checked ? "1" : "0");
            cfg.Set("PostLossless", chkPostLossless.Checked ? "1" : "0");
            cfg.Set("PostQueueMax", (cboQueueCap.SelectedItem == null ? "50" : cboQueueCap.SelectedItem.ToString()));
            cfg.Set("PostMemBuffer", chkPostMem.Checked ? "1" : "0");
            cfg.Set("PostMemMaxMB", MemMbFromUi().ToString());
            cfg.Set("PostKind", Math.Max(0, cboPostKind.SelectedIndex).ToString());
            cfg.Set("PostUrl", txtPostUrl.Text.Trim());
            cfg.Set("PostScript", txtPostScript.Text.Trim());
            cfg.Set("PostTimeoutSec", ((int)numPostTimeout.Value).ToString());
            cfg.Set("Dpi", (string)cboDpi.SelectedItem ?? "200");
            cfg.Set("PaperSize", PaperUiToVal(Math.Max(0, cboPaper.SelectedIndex)).ToString());
            cfg.Set("MultiFeed", chkMultiFeed.Checked ? "1" : "0");
            cfg.Set("Continue", chkContinue.Checked ? "1" : "0");
            cfg.Set("WbFollower", Math.Max(0, cboWb.SelectedIndex).ToString());
            cfg.Set("DropColor", Math.Max(0, cboDrop.SelectedIndex).ToString());
            cfg.Set("Smoothness", ((int)numSmooth.Value).ToString());
            cfg.Set("Feeder", Math.Max(0, cboFeeder.SelectedIndex).ToString());
            cfg.Set("MarginFix", chkMarginFix.Checked ? "1" : "0");
            cfg.Set("Padding", chkPadding.Checked ? "1" : "0");
            cfg.Set("PadMm10", ((int)Math.Round(numPadMm.Value * 10M)).ToString());
            cfg.Set("CropMm10", ((int)Math.Round(numCropMm.Value * 10M)).ToString());
            cfg.Set("Hole", chkHole.Checked ? "1" : "0");
            cfg.Set("HoleFill", Math.Max(0, cboHoleFill.SelectedIndex).ToString());
            cfg.Set("HoleMode", Math.Max(0, cboHoleMode.SelectedIndex).ToString());
            cfg.Set("Blank", chkBlank.Checked ? "1" : "0");
            cfg.Set("AutoFinish", chkAutoFinish.Checked ? "1" : "0");
            cfg.Set("AutoFinishWait", ((int)numAutoFinishSec.Value).ToString());
            cfg.Set("BlankMm", ((int)numBlankMm.Value).ToString());
            cfg.Set("BlankSens", ((int)numBlankSens.Value).ToString());


            cfg.Save();
        }

        string RootDir { get { var r = txtOutRoot.Text.Trim(); return r.Length == 0 ? @"E:\扫描专区" : r; } }
        string VolumeDir { get { return Path.Combine(RootDir, txtVolume.Text.Trim()); } }
        bool AutoMode { get { return cfg.Get("AutoMode", "0") == "1"; } }
        int Dpi { get { int n; return int.TryParse((string)cboDpi.SelectedItem, out n) ? n : 200; } }

        void BrowseRoot()
        {
            using (var d = new FolderBrowserDialog())
            {
                d.Description = "选择扫描件输出根目录（卷号子目录会自动创建）";
                d.SelectedPath = RootDir;
                if (d.ShowDialog(this) == DialogResult.OK) { txtOutRoot.Text = d.SelectedPath; SuggestPageStart(); SaveCfg(); }
            }
        }

        // 启动时检查一下当前配置的扫描仪是否还在，并刷新提示行
        void CheckScanners(bool log)
        {
            try
            {
                var list = scanner.ListScanners(Handle);
                if (list == null || list.Length == 0)
                {
                    if (log) AddLog("没有检测到 fi 系列扫描仪：请确认高速扫描仪已开机、USB 已连接。其它品牌/平板设备已按 ScannerFilter 排除，不会被误用。");
                    return;
                }
                string saved = cfg.Get("Scanner", "");
                if (log) AddLog("可用扫描仪（" + list.Length + "）：" + string.Join(" | ", list));
                if (!string.IsNullOrEmpty(saved) && !list.Contains(saved) && log)
                    AddLog("  注意：配置里的「" + saved + "」不在列表里，扫描时会自动改用列表第一台（可点「选择扫描仪」重选）。");
                UpdateInfo();
            }
            catch (Exception ex) { if (log) AddLog("枚举扫描仪失败：" + Scanner.Describe(ex)); }
        }

        void UpdateInfo()
        {
            string s = cfg.Get("Scanner", "");
            Text = string.IsNullOrEmpty(s) ? "扫描控制台" : "扫描控制台   ——" + s;   // 扫描仪名显示在标题栏
            try { trayTip.Text = Text; } catch { }
        }

        // 「扫描仪…」按钮：弹窗选择
        void ChooseScanner()
        {
            string[] list;
            try { list = scanner.ListScanners(Handle); }
            catch (Exception ex) { AddLog("枚举扫描仪失败：" + Scanner.Describe(ex)); return; }
            if (list == null || list.Length == 0)
            {
                MessageBox.Show("没有检测到 fi 系列扫描仪。\n\n请确认高速扫描仪已开机、USB 已连接。\n本机的其它品牌/平板设备已按 ScannerFilter 排除，不会被误用。", "选择扫描仪",
                                MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            using (var dlg = new Form
            {
                Text = "选择扫描仪",
                ClientSize = new Size(430, 210),
                StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false, MinimizeBox = false,
                Font = this.Font
            })
            {
                var lb = new ListBox { Left = 12, Top = 12, Width = 406, Height = 130 };
                foreach (var s in list) lb.Items.Add(s);
                string saved = cfg.Get("Scanner", "");
                int idx = string.IsNullOrEmpty(saved) ? -1 : lb.Items.IndexOf(saved);
                lb.SelectedIndex = idx >= 0 ? idx : 0;
                var ok = new Button { Text = "确定", Left = 246, Top = 156, Width = 84, Height = 30, DialogResult = DialogResult.OK };
                var cancel = new Button { Text = "取消", Left = 334, Top = 156, Width = 84, Height = 30, DialogResult = DialogResult.Cancel };
                dlg.Controls.Add(lb); dlg.Controls.Add(ok); dlg.Controls.Add(cancel);
                dlg.AcceptButton = ok; dlg.CancelButton = cancel;
                if (dlg.ShowDialog(this) == DialogResult.OK && lb.SelectedItem != null)
                {
                    string pick = lb.SelectedItem.ToString();
                    cfg.Set("Scanner", pick);
                    SaveCfg();
                    UpdateInfo();
                    AddLog("已选择扫描仪：" + pick);
                }
            }
        }
        void SuggestPageStart()
        {
            string v = txtVolume.Text.Trim();
            if (v.Length == 0) return;
            string whyNot;
            if (!Program.ValidVolName(v, out whyNot)) return;     // 含非法字符时不推算页号，避免建出奇怪的路径
            string dir = Path.Combine(RootDir, v);
            // 页号从「卷号-页号.xxx」里取；卷号不再固定 7 位数字，所以按当前卷号做转义匹配
            var pageRe = new Regex("^" + Regex.Escape(v) + @"-(\d+)$");
            int next = DefaultStartPage, count = 0, max = 0;
            if (Directory.Exists(dir))
            {
                foreach (var f in Directory.GetFiles(dir))
                {
                    var m = pageRe.Match(Path.GetFileNameWithoutExtension(f));
                    int n;
                    if (!m.Success || !int.TryParse(m.Groups[1].Value, out n)) continue;
                    count++; if (n > max) max = n;
                }
                if (count > 0) next = max + 1;
                AddLog(count > 0
                    ? "「" + v + "」已有 " + count + " 张（最大页号 " + max + "），下一张从 " + next + " 开始"
                    : "「" + v + "」还没有扫描件，页号从 " + next + " 开始");
            }
            else AddLog("「" + v + "」目录不存在，扫描时自动创建，页号从 " + next + " 开始");
            suppressPageEvent = true;
            numPage.Value = next;
            suppressPageEvent = false;
            pageEditedByUser = false;
            lastSuggestKey = RootDir + "|" + v;
        }

        // ---------- 进程清理 ----------
        int CleanupProcesses(bool verbose)
        {
            int n = 0;
            // 只结束上层应用；绝不碰 FJTWMKIC（它是 DS 宿主，杀了会让当前 API 实例失效）
            foreach (var name in new[] { "ScandAllPro", "ScandAllPDFProc" })
            {
                foreach (var p in Process.GetProcessesByName(name))
                {
                    try { p.Kill(); n++; if (verbose) AddLog("已结束 " + name + " (PID " + p.Id + ")"); }
                    catch (Exception ex) { if (verbose) AddLog("结束 " + name + " 失败：" + ex.Message); }
                }
            }
            if (n > 0) Thread.Sleep(900);
            else if (verbose) AddLog("没有需要结束的进程。");
            return n;
        }

        // 深度复位：连 DS 宿主一起清掉，然后重建 API 实例（仅在普通流程反复失败时用）
        // 环境检查：驱动/DSM/数据源/模板/配置/目录，全查一遍，结果落到日志 + 弹窗
        void RunEnvCheck()
        {
            string report;
            try
            {
                var items = EnvCheck.Run(scanner, cfg, capSupport == null ? 0 : capSupport.Count, capProbeSource, HotkeyStatusText());
                report = EnvCheck.Format(items);
            }
            catch (Exception ex) { report = "环境检查自身出错：" + ex.Message; }
            try { File.WriteAllText(Path.Combine(Program.LogDir, "envcheck-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt"), report, Encoding.UTF8); } catch { }
            AddLog("—— 环境检查 ——");
            foreach (var line in report.Split(new[] { '\n' })) if (line.Trim().Length > 0) AddLog("  " + line.TrimEnd());
            ShowTextDialog("环境检查", report);
        }

        void ShowTextDialog(string title, string text)
        {
            using (var dlg = new Form
            {
                Text = title,
                ClientSize = new Size(780, 540),
                StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.SizableToolWindow,
                MinimizeBox = false,
                ShowInTaskbar = false,
                Font = this.Font
            })
            {
                var tb = new TextBox
                {
                    Left = 10, Top = 10, Width = 760, Height = 480,
                    Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false,
                    Font = new Font("Consolas", 9F), Text = text.Replace("\n", "\r\n")
                };
                dlg.Controls.Add(tb);
                var btnCopy = new Button { Text = "复制", Left = 570, Top = 498, Width = 90, Height = 30 };
                btnCopy.Click += (s2, e2) => { try { Clipboard.SetText(text); btnCopy.Text = "已复制"; } catch { } };
                dlg.Controls.Add(btnCopy);
                var btnClose = new Button { Text = "关闭", Left = 670, Top = 498, Width = 90, Height = 30, DialogResult = DialogResult.OK };
                dlg.Controls.Add(btnClose);
                dlg.AcceptButton = btnClose; dlg.CancelButton = btnClose;
                dlg.ShowDialog(this);
            }
        }

        // 深度复位：连 DS 宿主一起清掉，然后按当前配置重建引擎（TWAIN 版会重开会话）
        void DeepReset()
        {
            AddLog("执行深度复位…（引擎：" + scanner.EngineName + "）");
            CleanupProcesses(true);
            foreach (var name in new[] { "FJTWMKIC", "wiawow64" })
                foreach (var p in Process.GetProcessesByName(name))
                    try { p.Kill(); AddLog("已结束 " + name + " (PID " + p.Id + ")"); } catch { }
            SaveCfg();                       // 先保住卷号/页号/参数，重启后接着用
            Thread.Sleep(600);
            // 关键：不要在进程内 CLOSEDS/CLOSEDSM —— 那会把 fjictwin.dll 从本进程卸载，
            // 驱动若还有线程在跑就会 0xC0000005（2026-11-27 实测两次，出现在"开设置→取消"之后）。
            // 干脆重启自己：新进程拿到的是一套全新的 DSM/DS 状态，最干净也最安全。
            try
            {
                string exe = Application.ExecutablePath;
                var psi = new ProcessStartInfo("cmd.exe", "/c timeout /t 2 >nul & start \"\" \"" + exe + "\"")
                { CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, UseShellExecute = false };
                Process.Start(psi);
                AddLog("已安排自动重启（约 2 秒后重开），本进程即将退出。");
            }
            catch (Exception ex)
            {
                AddLog("安排重启失败：" + ex.Message + "　请手动关掉工具再打开。");
                return;
            }
            Application.Exit();
        }

        // ---------- 扫描 ----------
        void BtnScan_Click(object sender, EventArgs e)
        {
            if (busy) return;
            string vol = txtVolume.Text.Trim();
            string volWhy;
            if (!Program.ValidVolName(vol, out volWhy))
            {
                MessageBox.Show(volWhy, "扫描工具", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                txtVolume.Focus(); return;
            }
            // 用热键改了卷号但焦点还在输入框里时，Leave 不会触发，页号会沿用旧卷的；
            // 这里补一次：卷号/根目录变了且用户没手改页号，就重新按新目录推算。
            string key = RootDir + "|" + vol;
            if (key != lastSuggestKey && !pageEditedByUser) SuggestPageStart();
            if (!apiReady) { MessageBox.Show("扫描接口未就绪，请看日志。", "扫描工具", MessageBoxButtons.OK, MessageBoxIcon.Error); return; }

            // ScandAll PRO 开着不冲突（2026-11-27 实测：TWAIN 直连照样能 Open/Enable 并正常扫描）；
            // 只有走 scandall 引擎时才需要它先让路。
            bool scandallRunning = Process.GetProcessesByName("ScandAllPro").Length > 0;
            if (scandallRunning && !(scanner is TwainScanner))
            {
                MessageBox.Show("当前用的是 ScandAll 引擎，但 ScandAll PRO 正在运行。\n请先关掉它（或用「深度复位」一键清理）再扫描。", "扫描工具", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (scandallRunning) AddLog("提示：ScandAll PRO 正在运行，TWAIN 直连不受影响（实测不冲突）。");
            // 图像后处理预检：服务/脚本没准备好时先问一句；选「是」就照常扫描（本批不做后处理）
            if (!PostPreflight()) { AddLog("已取消本次扫描（图像后处理预检未通过，且选择先不扫）"); return; }
            busy = true; btnScan.Enabled = false; btnScan.Text = "扫描中…";
            int hl = (int)numHighlight.Value, start = (int)numPage.Value, jq = (int)numJpeg.Value, dpi = Dpi;
            bool mf = chkMultiFeed.Checked && chkMultiFeed.Enabled, auto = AutoMode;
            AddLog("—— 开始：卷号 " + vol + "，页号 " + start + " 起，" + (auto ? "漂白=自动" : "漂白=" + hl) + "，DPI=" + dpi + "，JPG 画质 " + jq + (mf ? "，多页进纸检测 开" : "") + " ——");
            // 原生 CreateScanWindow 只在主线程 + 主线程创建的窗口上稳定工作，故在 UI 线程直接执行
            var owner = new Form { Text = "ScanOwner", Width = 240, Height = 120 };
            IntPtr h = owner.Handle;
            try
            {
                btnScan.Text = "扫描中…";
                Application.DoEvents();
                try { DoScanCore(h, vol, start, hl, jq, dpi, mf, auto); }
                catch (Exception ex) { AddLog("出错：" + Scanner.Describe(ex)); }
                if (lastAborted)
                    AddLog("扫描中断，已归档的页面见上；要继续请再点「开始扫描」。");
            }
            finally
            {
                try { owner.Dispose(); } catch { }
                btnScan.Enabled = true; btnScan.Text = "开 始 扫 描"; busy = false; SaveCfg();
            }
        }

        // 线程体：建窗体并跑消息泵（原生 CreateScanWindow 需要同线程的窗口 + 消息循环）
        void DoScan(string vol, int startPage, int hl, int jq, int dpi, bool multifeed, bool auto, IntPtr unused)
        {
            Form owner = null;
            try
            {
                owner = MakeWorkerForm("ScanWorker");
                owner.Shown += (ss, ee) =>
                {
                    try { DoScanCore(owner.Handle, vol, startPage, hl, jq, dpi, multifeed, auto); }
                    catch (Exception ex) { Ui(() => AddLog("出错：" + Scanner.Describe(ex))); }
                    finally { try { owner.BeginInvoke((Action)(() => owner.Close())); } catch { } }
                };
                Application.Run(owner);
            }
            catch (Exception ex) { Ui(() => AddLog("出错：" + Scanner.Describe(ex))); }
            finally
            {
                if (owner != null) { try { owner.Dispose(); } catch { } }
                Ui(() => { btnScan.Enabled = true; btnScan.Text = "开 始 扫 描"; busy = false; SaveCfg(); });
            }
        }

        static Form MakeWorkerForm(string title)
        {
            return new Form
            {
                Text = title,
                Width = 320,
                Height = 160,
                ShowInTaskbar = false,
                StartPosition = FormStartPosition.Manual,
                Location = new Point(-32000, -32000),
                FormBorderStyle = FormBorderStyle.FixedToolWindow
            };
        }

        void DoScanCore(IntPtr hwndOwner, string vol, int startPage, int hl, int jq, int dpi, bool multifeed, bool auto)
        {
            // 暂存区里如果还有上次残留的图片，说明上次归档没走完，不能直接删——挪到恢复目录留证
            if (!Directory.Exists(Program.StagingDir)) Directory.CreateDirectory(Program.StagingDir);
            var leftover = Directory.GetFiles(Program.StagingDir)
                .Where(f => Regex.IsMatch(Path.GetExtension(f), @"\.(jpe?g|tif?f|png|bmp)$", RegexOptions.IgnoreCase))
                .ToList();
            if (leftover.Count > 0)
            {
                string rescue = Path.Combine(Program.Base, "staging-recover",
                                             DateTime.Now.ToString("yyyyMMdd-HHmmss"));
                try
                {
                    Directory.CreateDirectory(rescue);
                    foreach (var f in leftover) File.Move(f, Path.Combine(rescue, Path.GetFileName(f)));
                    Ui(() => AddLog("⚠ 暂存区里有上次残留的 " + leftover.Count + " 张图，已移到 " + rescue + "（没有删除）"));
                }
                catch (Exception ex)
                {
                    Ui(() => AddLog("⚠ 暂存区残留文件转移失败：" + ex.Message + "　这些文件将被保留在原处"));
                }
            }
            // 只清非图片文件（INDEX.TXT 之类）；图片要么已经转移走，要么因为转移失败要留着
            foreach (var f in Directory.GetFiles(Program.StagingDir))
                if (!Regex.IsMatch(Path.GetExtension(f), @"\.(jpe?g|tif?f|png|bmp)$", RegexOptions.IgnoreCase))
                    try { File.Delete(f); } catch { }

            Ui(() => AddLog("[1] 生成专用配置（漂白 " + (auto ? "自动" : hl.ToString()) + "，DPI " + dpi + "）"));
            MaterializeProfile(hl, dpi, multifeed, auto, chkContinue.Checked, jq);
            Ui(() => AddLog("[2] 载入配置 " + Program.ProfileName));
            scanner.LoadProfile(Program.ProfileName);
            Ui(() => AddLog("[3] 设置 JPG 画质 " + jq));
            scanner.SetJPEGQuality(jq);
            Ui(() => AddLog("[4] 枚举扫描仪（owner hwnd=" + hwndOwner + "）"));
            var list = scanner.ListScanners(hwndOwner);
            if (list == null || list.Length == 0) throw new Exception("枚举不到 fi 系列扫描仪（按 ScannerFilter 过滤后为空）。请确认高速扫描仪已开机；其它品牌设备不会被自动选用。");
            string want = cfg.Get("Scanner", "");
            string pick = list[0];
            if (!string.IsNullOrEmpty(want))
            {
                var hit = list.FirstOrDefault(x => x == want);
                if (hit != null) pick = hit;
                else Ui(() => AddLog("⚠ 配置的扫描仪「" + want + "」不在列表里，改用「" + pick + "」"));
            }
            Ui(() => AddLog("[5] 使用扫描仪 → " + pick + "（列表共 " + list.Length + " 台）"));
            scanner.SetScannerName(pick);
            cfg.Set("Scanner", pick);
            Ui(() => { cfg.Set("Scanner", pick); UpdateInfo(); });
            Ui(() => AddLog("使用扫描仪：" + list[0] + "　基座能力集：" + (auto ? "自动模式" : "手动")));

            string target = Path.Combine(RootDir, vol);
            Directory.CreateDirectory(target);
            Ui(() => btnScan.Text = "扫描中…");   // 整个扫描过程统一显示「扫描中…」

            // ---- 边扫边归档 ----
            // TWAIN 引擎每写完一页就回调 PageSaved，这里攒够 every 页就把它们改名进卷目录。
            // 好处：扫描过程中资源管理器里就能看到正式文件，可以边扫边抽查；
            //       中途崩掉也只影响最后不足 every 页的命名（不足的部分由批次收尾补上）。
            // ScandAll 引擎没有逐页回调，仍然是批次结束统一归档。
            int every = Math.Max(1, Math.Min(500, cfg.GetInt("ArchiveEvery", 10)));
            var pending = new List<string>();
            int page = startPage, moved = 0, lastPage = startPage - 1;
            var failedAll = new List<string>();

            // 无损中间件：只有"图像后处理已启用 + 勾了无损 + 本批没被预检关掉 + 用的是 TWAIN 引擎"时才生效。
            // 生效时暂存区写 TIFF，归档时先占住 <卷号>-<页号>.tif，后台 worker 处理完落 .jpg 并删掉 .tif。
            bool longPage = cfg.GetInt("PaperSize", 0) == 2;
            if (longPage && chkPostEnable.Checked)
            {
                postBatchOff = true;
                Ui(() => AddLog("[后处理] 纸张=长页 → 本批不做图像后处理，扫出来什么样就什么样"));
            }
            bool lossless = chkPostEnable.Checked && chkPostLossless.Checked && !postBatchOff && (scanner is TwainScanner);
            postLosslessThisBatch = lossless;
            postLosslessActive = lossless;
            postDpiThisBatch = dpi;
            try { if (scanner != null) scanner.LosslessStaging = lossless; } catch { }
            if (lossless)
                Ui(() => AddLog("[后处理] 无损中间件：暂存区写 TIFF（约 " + "5.5 MB/页），由服务端一次编码成 JPEG（只压一代）"));
            else if (chkPostEnable.Checked && chkPostLossless.Checked)
                Ui(() => AddLog("[后处理] 无损中间件未生效（" + (postBatchOff ? "本批服务不可用" : "当前引擎不支持") + "），本批仍先压 JPEG"));

            Action flushPending = () =>
            {
                if (pending.Count == 0) return;
                var batchFiles = new List<string>(pending);
                pending.Clear();
                var failed = new List<string>();
                var dsts = Archiver.Flush(batchFiles, target, vol, ref page, ref lastPage, failed,
                                          postLosslessActive ? ".tif" : ".jpg");
                failedAll.AddRange(failed);
                moved += dsts.Count;
                foreach (var d in dsts) { string nm = Path.GetFileName(d); Ui(() => AddLog("  → " + nm)); }
                foreach (var d in dsts) EnqueuePost(d, PostPageOf(d));
                foreach (var f in failed)
                {
                    string nm = Path.GetFileName(f);
                    Ui(() => AddLog("  ✗ 归档失败（留在暂存区）：" + nm));
                }
                if (dsts.Count > 0)
                {
                    int p = lastPage;
                    // 这是工具自己推进页号，不能算成"用户手改"，否则换卷号后不会重算
                    Ui(() =>
                    {
                        suppressPageEvent = true;
                        numPage.Value = Math.Min((decimal)p + 1, numPage.Maximum);
                        suppressPageEvent = false;
                        btnScan.Text = "扫描中… 已归档 " + moved + " 页";
                    });
                }
            };

            var sw = Stopwatch.StartNew();
            bool scanOk = true;
            lastAborted = false; lastSalvaged = 0;
            postOkCount = 0; postFailCount = 0; postFailStreak = 0;   // 本批后处理统计（postBatchOff 由预检决定，别覆盖）
            postBatchNo++;                                             // 新批号：上一批残留队列的成败不计入本批
            WritePostPendingList();                                    // 上一批迟到的失败也先落盘，别被下面清掉
            lock (postLock) postPending.Clear();
            int stray = CleanStrayTmpFiles(target);                    // 上次异常退出可能留下 .<页名>.jpg.tmp
            if (stray > 0) Ui(() => AddLog("[后处理] 清理了 " + stray + " 个残留临时文件"));
            int healed = HealLeftoverTifs(target, dpi);                 // 上次没转完的 .tif：本地补成 jpg
            if (healed > 0) Ui(() => AddLog("[后处理] 上次遗留的 " + healed + " 个 .tif 已本地编码补成 jpg"));
            if (every > 1) Ui(() => AddLog("[归档] 边扫边归档：每 " + every + " 页写一次卷目录"));
            scanner.PageSaved = p => { pending.Add(p); if (pending.Count >= every) flushPending(); };

            // 内存模式（config.ini: PostMemBuffer=1）：TIFF 不进暂存区，直接以字节入队；
            // 超过 PostQueueMax 页 / PostMemMaxMB 字节就溢出到暂存区排队，等前面的处理完再继续。
            postMemMode = lossless && chkPostMem.Checked;
            try
            {
                if (scanner != null)
                {
                    scanner.BufferInMemory = postMemMode;
                    if (postMemMode)
                    {
                        postMemMaxPages = Math.Max(1, cfg.GetInt("PostQueueMax", 50));
                        postMemMaxBytes = Math.Max(64, MemMbFromUi()) * 1024L * 1024;
                        postMemPages = 0; postMemBytes = 0; postSpilled = 0;
                        scanner.PageInMemory = (bytes, pageDpi) =>
                        {
                            string jpg;
                            while (true)
                            {
                                jpg = Path.Combine(target, vol + "-" + page + ".jpg");
                                if (!File.Exists(jpg) && !File.Exists(Path.ChangeExtension(jpg, ".tif"))) break;
                                page++;
                            }
                            int p = page; page++; lastPage = p; moved++;
                            EnqueueMemoryJob(new PostJob
                            {
                                Vol = vol, Page = p, Target = jpg, Batch = postBatchNo,
                                Lossless = true, Dpi = pageDpi, Bytes = bytes
                            });
                            Ui(() =>
                            {
                                suppressPageEvent = true;
                                numPage.Value = Math.Min((decimal)p + 1, numPage.Maximum);
                                suppressPageEvent = false;
                                btnScan.Text = "扫描中… 已收 " + moved + " 页";
                            });
                        };
                        Ui(() => AddLog("[后处理] 内存模式：TIFF 不落盘，缓冲上限 " + postMemMaxPages +
                                        " 页 / " + (postMemMaxBytes >> 20) + " MB，超出溢出到暂存区排队"));
                        // 大页自动降级（2026-12-04）：面积超过阈值的页不进内存缓冲，直接落磁盘 TIFF。
                        // 依据：A3@300 = 17.4 Mpx，24bpp DIB 52 MB，单页瞬时 130~150 MB，2 GB 地址空间几页就崩。
                        if (scanner is TwainScanner)
                        {
                            int spillMpx = Math.Max(4, Math.Min(60, cfg.GetInt("PostMemSpillMpx", 12)));
                            ((TwainScanner)scanner).SpillAreaThreshold = (long)spillMpx * 1000000L;
                            int smpx = spillMpx;
                            Ui(() => AddLog("[后处理] 大页降级：面积 > " + smpx + " Mpx（如 A3@300 = 17.4）的页改走磁盘 TIFF，不进内存缓冲"));
                        }
                    }
                    else scanner.PageInMemory = null;
                }
            }
            catch (Exception ex) { Log.W("[post] 内存模式初始化失败：" + ex.Message); }
            DateTime batchStart = DateTime.Now;   // 只用来判断"驱动硬件日志里哪条属于本批"
            try { if (scanner is TwainScanner) ((TwainScanner)scanner).ResetBatchStats(); } catch { }
            try { scanner.BatchScan(Program.StagingDir, hwndOwner); }
            catch (Exception ex)
            {
                scanOk = false; lastAborted = true;
                Ui(() => AddLog("扫描中断：" + Scanner.Describe(ex) + Scanner.Hint(ex)));
                if (ex is ScanWedgedException)
                    Ui(() => AddLog("　→ 请先在屏幕上点掉 PaperStream IP 的弹框；驱动若已僵住，用「深度复位」（会重启本工具）"));
            }
            finally { scanner.PageSaved = null; }
            // 本批有没有页彻底没存下来（内存不足降级也失败）：必须让人看见，这些页要补扫
            try
            {
                if (scanner is TwainScanner && ((TwainScanner)scanner).SaveFailures > 0)
                {
                    int sf = ((TwainScanner)scanner).SaveFailures;
                    Ui(() => AddLog("⚠ 本批有 " + sf + " 页没能存下来（多为内存不足），这几页需要补扫；" +
                                    "可考虑关掉「内存缓冲」或把上限调小"));
                }
            }
            catch { }
            // 把驱动自己的硬件错误日志翻成一行补进工具日志：本批期间驱动没写过就只花一次 stat，不读文件
            string hwNote = DriverHw.LastSince(batchStart);
            if (!string.IsNullOrEmpty(hwNote)) Ui(() => AddLog("[硬件] " + hwNote));
            Ui(() => AddLog("扫描" + (scanOk ? "结束" : "中断") + "，用时 " + Math.Round(sw.Elapsed.TotalSeconds, 1) + " 秒"));

            // 收尾：先把不足 every 页的余数归档，再把暂存区里剩下的（中断时已落盘的、或 ScandAll 引擎写的）一并归档
            flushPending();
            var files = Directory.GetFiles(Program.StagingDir)
                .Where(f => Regex.IsMatch(Path.GetExtension(f), @"\.(jpe?g|tif?f|png|bmp)$", RegexOptions.IgnoreCase))
                .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase).ToList();
            if (files.Count > 0)
            {
                var failed2 = new List<string>();
                var dsts2 = Archiver.Flush(files, target, vol, ref page, ref lastPage, failed2,
                                           postLosslessActive ? ".tif" : ".jpg");
                failedAll.AddRange(failed2);
                moved += dsts2.Count;
                foreach (var d in dsts2) { string nm = Path.GetFileName(d); Ui(() => AddLog("  → " + nm)); }
                foreach (var d in dsts2) EnqueuePost(d, PostPageOf(d));
            }

            if (moved == 0)
            {
                Ui(() => AddLog(scanOk ? "没有扫到页面（纸道可能是空的）。" : "中断时暂存区里没有可用页面。"));
                Ui(() => btnScan.Text = scanOk ? "无输出" : "已中断");
                PostFinishBatch(scanOk);
                return;
            }
            lastSalvaged = moved;
            if (failedAll.Count > 0)
                Ui(() => AddLog("⚠ 有 " + failedAll.Count + " 张没能归档，仍留在 " + Program.StagingDir));
            Ui(() => AddLog((scanOk ? "完成" : "已抢救") + "：共 " + moved + " 张，页号 " + startPage + " → " + lastPage));
            Ui(() => btnScan.Text = (scanOk ? "完成 " : "抢救 ") + moved + " 张");
            PostFinishBatch(scanOk);
        }

        // 从 "<卷号>-<页号>.jpg" 里取回页号（后处理要用）
        static int PostPageOf(string dst)
        {
            try
            {
                string name = Path.GetFileNameWithoutExtension(dst);
                int i = name.LastIndexOf('-');
                int n;
                if (i >= 0 && int.TryParse(name.Substring(i + 1), out n)) return n;
            }
            catch { }
            return 0;
        }

        void MaterializeProfile(int highlight, int dpi, bool multifeed, bool auto, bool cont, int jpegQuality = 7)
        {
            Directory.CreateDirectory(Program.ProfileDir);
            string ini = File.ReadAllText(Path.Combine(Program.TemplateDir, "base.ini"), Encoding.GetEncoding(936));
            MatchEvaluator repl = m => m.Groups[1].Value + Program.StagingDir;
            foreach (var k in new[] { "SAVEFOLDER", "SAVEFOLDER_2", "SAVESUBFOLDER", "SAVESUBFOLDER_2" })
                ini = Regex.Replace(ini, @"(?m)^(" + k + @"=).*$", repl);
            ini = Regex.Replace(ini, @"(?m)^PROFILENAME=.*$", "PROFILENAME=" + Program.ProfileName);
            ini = Regex.Replace(ini, @"(?m)^PREPROFILENAME=.*$", "PREPROFILENAME=" + Program.ProfileName);
            ini = Regex.Replace(ini, @"(?m)^SCANCONTINUE=.*$", cont ? "SCANCONTINUE=1" : "SCANCONTINUE=0");
            ini = Regex.Replace(ini, @"(?m)^SAVEFILEEXT=.*$", "SAVEFILEEXT=.jpg");
            // 多页进纸检测同步写进 [DRIVER] 段（与 .dsi 的 32817 保持一致）
            ini = Regex.Replace(ini, @"(?m)^DRIVERDOUBLEFEED=.*$",
                  "DRIVERDOUBLEFEED=" + (multifeed ? cfg.Get("MF_On", "2") : cfg.Get("MF_Off", "0")));
            ini = Regex.Replace(ini, @"(?m)^JPEGQUALITY=.*$", "JPEGQUALITY=" + jpegQuality);
            if (!(scanner is TwainScanner))
                Program.WriteProfile(Program.ProfileName + ".ini", ini, Encoding.GetEncoding(936));

            string dsi = File.ReadAllText(Path.Combine(Program.TemplateDir, "base.dsi"), Encoding.UTF8);
            // 配置头跟随已装驱动（版本/设备名），驱动升级后无需手改模板
            string vFrom, vTo;
            dsi = Caps.SyncHeader(dsi, Program.LiveCaps, out vFrom, out vTo);
            if (vFrom != null && vTo != null && vFrom != vTo)
                Log.W("[materialize] 配置头已跟随驱动：" + vFrom + " → " + vTo);
            // 色调自动开关：ICAP_AUTOBRIGHT(4352)，1=自动 0=手动
            dsi = SetCap(dsi, 4352, auto ? "1" : "0");
            if (!auto)
            {
                dsi = SetCap(dsi, 4362, highlight.ToString());
                // 色调预设：41021 = 5(普通) / 1(柔和)；与 4352=0 配合使用
                dsi = SetCap(dsi, 41021, cfg.GetInt("TonePreset", 5).ToString());
            }
            else
            {
                string caps = cfg.Get("AUTO_CAPS", "");
                foreach (var pair in caps.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var kv = pair.Split('=');
                    int id, val;
                    if (kv.Length == 2 && int.TryParse(kv[0], out id) && int.TryParse(kv[1], out val))
                        dsi = SetCap(dsi, id, val.ToString());
                }
            }
            // 纸张：尺寸 ICAP_SUPPORTEDSIZES(4386) A3=11 / A4=1 / 长页(最大)=0；
            //       方向 ICAP_ORIENTATION(4368) 0=竖向 / 3=横向（A4横向 = 4386=1 + 4368=3）
            // 依据：2026-12-04 在 PaperStream 里存的两个预设 FTS_EX000004(A4横向) 与 FTS_EX000005(A4竖向)
            //       逐项比对后，二者只差 cap4368（0 vs 3），其余差异都跟方向无关。
            int paperVal = Math.Max(0, Math.Min(3, cfg.GetInt("PaperSize", 0)));
            int pSize, pOrient;
            Program.PaperCaps(paperVal, out pSize, out pOrient);
            dsi = SetCap(dsi, 4386, pSize.ToString());
            dsi = SetCap(dsi, 4368, pOrient.ToString());
            dsi = SetCap(dsi, 4376, dpi.ToString());
            dsi = SetCap(dsi, 4377, dpi.ToString());

            // 驱动侧「继续扫描/等待续纸」：PFU 私有能力 41044（1=开 0=关）
            dsi = SetCap(dsi, 41044, cont ? "1" : "0");

            // 多页进纸检测：PFU 私有能力 32817（2=开 0=关，可通过配置改）
            string mfCap = cfg.Get("MF_Cap", "32817");
            int mfId;
            if (int.TryParse(mfCap, out mfId))
                dsi = SetCap(dsi, mfId, multifeed ? cfg.Get("MF_On", "2") : cfg.Get("MF_Off", "0"));
            else
                Log.W("[materialize] MF_Cap 配置不是数字，已忽略：" + mfCap);

            // 白平衡跟踪：驱动「清理」页，PFU 私有能力 40995（0=禁用 1=启用 2=自动）
            int wb = cboWb == null ? 0 : Math.Max(0, cboWb.SelectedIndex);
            dsi = SetCap(dsi, 40995, wb.ToString());

            // 清除颜色：驱动「清理」页，PFU 私有能力 40985（0=无 1=自动 2=白色）
            // 光滑度：40960 在「自动」时生效、41061 在「白色」时生效（驱动按模式各存一份），两个一起写同样的值
            int drop = cboDrop == null ? 0 : Math.Max(0, cboDrop.SelectedIndex);
            int smooth = numSmooth == null ? -5 : (int)numSmooth.Value;
            if (smooth < -5) smooth = -5;
            if (smooth > 5) smooth = 5;
            dsi = SetCap(dsi, 40985, drop.ToString());
            dsi = SetCap(dsi, 40960, smooth.ToString());
            dsi = SetCap(dsi, 41061, smooth.ToString());

            // 进纸来源：4115 = ICAP_DUPLEXENABLED，32818 = 正/背面选择
            //   正面 = 4115:0 32818:0 ｜ 背面 = 4115:0 32818:2 ｜ 双面 = 4115:1 32818:0
            int feeder = cfg.GetInt("Feeder", 2);
            dsi = SetCap(dsi, 4115, feeder == 2 ? "1" : "0");
            dsi = SetCap(dsi, 32818, feeder == 1 ? "2" : "0");

            // 页边距：41024 边缘修复、40996 页边填补
            bool marginFix = chkMarginFix == null || chkMarginFix.Checked;
            bool padding = chkPadding == null || chkPadding.Checked;
            dsi = SetCap(dsi, 41024, marginFix ? "1" : "0");
            dsi = SetCap(dsi, 40996, padding ? "1" : "0");
            // 40998 = 填补区域四边幅度（FIX32 数组，0.1 = 1mm）。四边写同一值。
            double padMm = numPadMm == null ? 1.0 : (double)numPadMm.Value;
            if (padMm < 0.0) padMm = 0.0;
            if (padMm > 10.0) padMm = 10.0;
            double padV = padMm / 10.0;
            int padWhole = (int)Math.Floor(padV);
            int padFrac = (int)Math.Round((padV - padWhole) * 65536.0);
            if (padFrac >= 65536) { padWhole++; padFrac = 0; }
            var padSb = new StringBuilder();
            for (int i = 0; i < 4; i++) padSb.Append(padWhole).Append(',').Append(padFrac).Append(',');
            dsi = SetCapArray(dsi, 40998, padSb.ToString());

            // 边缘裁剪·边距：PFU 私有能力 41000，FIX32、单位 mm（驱动「边缘裁剪」→ 输出大小=边距 → 边距(R)）
            decimal cropMm = numCropMm == null ? 0M : numCropMm.Value;
            if (cropMm < 0M) cropMm = 0M;
            if (cropMm > 5M) cropMm = 5M;
            int cropWhole = (int)Math.Floor(cropMm);
            int cropFrac = (int)Math.Round((cropMm - cropWhole) * 65536M);
            if (cropFrac >= 65536) { cropWhole++; cropFrac = 0; }
            dsi = SetCapFix32(dsi, 41000, cropWhole, cropFrac);

            // 消除装订孔：33009（0=禁用 1=启用+白填充 2=启用+背景色填充）、41093 模式（0=标准 1=高级）
            bool holeOn = chkHole != null && chkHole.Checked;
            int holeFill = cboHoleFill == null ? 0 : Math.Max(0, cboHoleFill.SelectedIndex);
            int hole = !holeOn ? 0 : (holeFill == 1 ? 2 : 1);
            int holeMode = (cboHoleMode != null && cboHoleMode.SelectedIndex == 1) ? 1 : 0;
            dsi = SetCap(dsi, 33009, hole.ToString());
            dsi = SetCap(dsi, 41093, holeMode.ToString());

            // 空白页检测：4404（-2=禁用 -1=启用）、41085 判定边距（整数毫米）、
            // 40970 内容灵敏度（INT8，-5..+5；越大越容易判成"有内容"）。
            // 依据 2026-12-08 用户在 PaperStream 里存的三个预设 FTS_EX000002(-5)/000006(0)/000012(5)：
            // 三者逐项比对后只差 cap40970，取值正好是 -5 / 0 / +5。
            bool blank = chkBlank == null || chkBlank.Checked;
            int blankMm = numBlankMm == null ? 4 : (int)numBlankMm.Value;
            int blankSens = numBlankSens == null ? -3 : (int)numBlankSens.Value;
            if (blankSens < -5) blankSens = -5;
            if (blankSens > 5) blankSens = 5;
            dsi = SetCap(dsi, 4404, blank ? "-1" : "-2");
            dsi = SetCap(dsi, 41085, blankMm.ToString());
            dsi = SetCap(dsi, 40970, blankSens.ToString());

            if (scanner is TwainScanner)
            {
                // TWAIN 直连：整份 XML 通过 DAT_CUSTOMDSDATA 交给驱动，完全不碰 C:\ProgramData
                scanner.ApplyProfileXml(dsi);
                Log.W("[materialize] TWAIN 模式：.dsi 通过 CUSTOMDSDATA 下发（未写 public_profiles）");
            }
            else Program.WriteProfile(Program.ProfileName + ".dsi", dsi, new UTF8Encoding(false));

            // 把实际写入的关键参数记到日志，便于核对
            string[] ids = { "4352", "4386", "4368", "32817", "41044", "4362", "4376", "40995", "40985", "40960", "41061", "41021", "4115", "32818", "41024", "40996", "41000", "33009", "41093", "4404", "41085", "40970" };
            var sb = new StringBuilder();
            foreach (var id in ids)
            {
                var m = Regex.Match(dsi, "<name>" + id + @"</name><containerType>\d+</containerType><valueType>\d+</valueType><(?:value|whole)>(-?\d+)<");
                if (m.Success) sb.Append("cap" + id + "=" + m.Groups[1].Value + "  ");
            }
            Log.W("[materialize] 漂白=" + (auto ? "自动" : highlight.ToString()) + " 色调预设=" + (auto ? "—" : (cfg.GetInt("TonePreset", 5) == 1 ? "柔和" : "普通")) + " DPI=" + dpi +
                  " 多页进纸=" + (multifeed ? "开" : "关") + "(DRIVERDOUBLEFEED=" + (multifeed ? cfg.Get("MF_On", "2") : cfg.Get("MF_Off", "0")) + ") 连续扫描=" + (cont ? "开" : "关") +
                  " 白平衡=" + (wb == 0 ? "禁用" : (wb == 1 ? "启用" : "自动")) +
                  " 清除颜色=" + (drop == 0 ? "无" : (drop == 1 ? "自动" : "白色")) + "/光滑度" + smooth +
                  " 进纸=" + (feeder == 0 ? "正面" : (feeder == 1 ? "背面" : "双面")) +
                  " 页边距修复=" + (marginFix ? "开" : "关") + " 填补=" + (padding ? "开" : "关") + "(" + padMm.ToString("0.0") + "mm = " + padWhole + "+" + padFrac + "/65536)" + " 裁切边距=" + cropMm.ToString("0.0") + "mm" +
                  " 装订孔=" + (hole == 0 ? "禁用" : (hole == 1 ? "启用/白" : "启用/背景色")) + " 模式=" + (holeMode == 0 ? "标准" : "高级") +
                  " 空白页检测=" + (blank ? ("开/" + blankMm + "mm/灵敏度" + blankSens) : "关") + "  " + sb);
            Ui(() => AddLog("  实际写入：" + sb.ToString().Trim() + "　连续扫描=" + (cont ? "开" : "关") + "　白平衡=" + (wb == 0 ? "禁用" : (wb == 1 ? "启用" : "自动")) + "　进纸=" + (feeder == 0 ? "正面" : (feeder == 1 ? "背面" : "双面")) +
                         "　纸张=" + Program.PaperName(paperVal)));
        }

        // 数组型能力（containerType=3）：重写 <item> 列表
        static string SetCapArray(string dsi, int id, string items)
        {
            string p = @"(<name>" + id + @"</name><containerType>\d+</containerType><valueType>\d+</valueType>(?:<numItem>\d+</numItem>)?<item>)[^<]*(</item>)";
            if (Regex.IsMatch(dsi, p)) return Regex.Replace(dsi, p, m => m.Groups[1].Value + items + m.Groups[2].Value);
            return dsi;
        }

        // FIX32 型能力：写 <whole> 和 <frac>（frac 是 /65536 的小数部分）
        static string SetCapFix32(string dsi, int id, int whole, int frac)
        {
            string p = @"(<name>" + id + @"</name><containerType>\d+</containerType><valueType>7</valueType><whole>)-?\d+(</whole><frac>)-?\d+(</frac>)";
            if (Regex.IsMatch(dsi, p))
                return Regex.Replace(dsi, p, m => m.Groups[1].Value + whole + m.Groups[2].Value + frac + m.Groups[3].Value);
            return dsi;
        }

        // 通用：改某个能力的数值（同时兼容 <value> 与 <whole>/<frac> 两种写法）
        static string SetCap(string dsi, int id, string val)
        {
            string p1 = @"(<name>" + id + @"</name><containerType>\d+</containerType><valueType>\d+</valueType><value>)[^<]*(</value>)";
            if (Regex.IsMatch(dsi, p1)) return Regex.Replace(dsi, p1, m => m.Groups[1].Value + val + m.Groups[2].Value);
            string p2 = @"(<name>" + id + @"</name><containerType>\d+</containerType><valueType>\d+</valueType><whole>)\d+(</whole>)";
            if (Regex.IsMatch(dsi, p2)) return Regex.Replace(dsi, p2, m => m.Groups[1].Value + val + m.Groups[2].Value);
            return dsi;
        }

        // ---------- PaperStream 设置 ----------
        void BtnDriver_Click(object sender, EventArgs e)
        {
            if (busy) return;
            if (!apiReady) { MessageBox.Show("扫描接口未就绪。", "扫描工具", MessageBoxButtons.OK, MessageBoxIcon.Error); return; }

            busy = true; btnDriver.Enabled = false;
            var owner = new Form { Text = "DriverOwner", Width = 240, Height = 120 };
            IntPtr hw = owner.Handle;
            try
            {
                Application.DoEvents();
                DoDriverCore(hw);
            }
            catch (Exception ex) { AddLog("出错：" + Scanner.Describe(ex)); }
            finally { try { owner.Dispose(); } catch { } btnDriver.Enabled = true; busy = false; }
        }

        void DoDriverCore(IntPtr hw)
        {
            MaterializeProfile((int)numHighlight.Value, Dpi, false, AutoMode, chkContinue.Checked, (int)numJpeg.Value);
            scanner.LoadProfile(Program.ProfileName);
            var list = scanner.ListScanners(hw);
            if (list == null || list.Length == 0) { Ui(() => AddLog("枚举不到扫描仪，无法打开设置。请确认扫描仪已开机；必要时用「深度复位」。")); return; }
            scanner.SetScannerName(list[0]);
            var before = Caps.Read(Program.LiveCaps);
            Ui(() => AddLog("正在打开 PaperStream 设置…（关掉对话框后会自动记录变化）"));

            try { Program.PinDriverWindowAsync(); scanner.ShowDriverDialog(hw); }
            catch (Exception dex) { Ui(() => AddLog("打开设置对话框失败：" + Scanner.Describe(dex))); return; }

            Thread.Sleep(900);
            var after = Caps.Read(Program.LiveCaps);
            var diffs = new List<string>();
            foreach (var kv in after)
            {
                string ov;
                if (!before.TryGetValue(kv.Key, out ov)) continue;
                if (ov != kv.Value && kv.Value != "" && kv.Value != "[..]") diffs.Add("cap " + kv.Key + " : " + ov + "  →  " + kv.Value);
            }
            if (diffs.Count == 0) { Ui(() => AddLog("没有检测到能力变化（可能点了取消）。")); return; }
            Ui(() => { AddLog("检测到 " + diffs.Count + " 项能力变化："); foreach (var d in diffs) AddLog("  " + d); });

            // 只记录，不自动改模板。
            // 以前这里会把对话框里的值 MergeFile 进 base.dsi，等于把"随手一改"永久固化成扫描基线，
            // 还会连带把未知能力一起写成默认（今天已两次踩到）。模板只能由显式控制的参数改动。
            Snapshot("驱动界面");
            // 驱动刚把当前能力写进 LiveCaps，重新探测一次（打开过驱动界面后灰显状态会随之更新）
            LoadCapProbe(); ApplyCapabilityGating();
            Ui(() => AddLog("（只记录变化，不改模板）如需把某项固化为默认，告诉我单独处理。"));
        }

        string SafeScannerName(IntPtr h)
        {
            try { var l = scanner.ListScanners(h); if (l != null && l.Length > 0) return l[0]; }
            catch { }
            return null;
        }

        void Snapshot(string tag)
        {
            try
            {
                if (!File.Exists(Program.LiveCaps)) { AddLog("驱动状态文件不存在：" + Program.LiveCaps); return; }
                string dst = Path.Combine(Program.SnapDir, "caps-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + tag + ".xml");
                File.Copy(Program.LiveCaps, dst, true);
                AddLog("已保存能力快照：" + Path.GetFileName(dst));
            }
            catch (Exception ex) { AddLog("快照失败：" + ex.Message); }
        }

        // ================= 能力快照：命名保存 / 载入 =================
        // 快照 = 驱动当时的能力全集（FJIC4800.xml 的副本）；旁边配一个 .meta 记录工具版本/驱动版本/机型，
        // 载入时靠它给出"是不是旧版工具/别的机型存的"这类警告。载入只改界面+配置，不动模板。

        void SaveSnapshotInteractive()
        {
            try
            {
                if (!File.Exists(Program.LiveCaps)) { AddLog("驱动状态文件不存在，无法保存快照：" + Program.LiveCaps); return; }
                string def = "快照-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                string name = PromptText("保存能力快照", "给这份快照起个名字（之后可在「载入设置」里选）：", def);
                if (name == null) { AddLog("已取消保存快照。"); return; }
                name = name.Trim();
                if (name.Length == 0) { AddLog("快照名不能为空，已取消。"); return; }
                foreach (char bad in Path.GetInvalidFileNameChars()) name = name.Replace(bad, '_');
                string dst = Path.Combine(Program.SavedDir, name + ".xml");
                Directory.CreateDirectory(Program.SavedDir);
                if (File.Exists(dst))
                {
                    if (MessageBox.Show("已存在同名快照：「" + name + "」\n覆盖它吗？", "保存能力快照",
                                        MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) { AddLog("已取消覆盖。"); return; }
                }
                File.Copy(Program.LiveCaps, dst, true);
                WriteSnapMeta(dst);
                AddLog("已保存能力快照：" + name + "（" + Path.GetFileName(dst) + "）");
                RefreshSnapList();
            }
            catch (Exception ex) { AddLog("保存快照失败：" + ex.Message); }
        }

        void WriteSnapMeta(string snapPath)
        {
            try
            {
                var caps = ReadSnapCaps(snapPath);
                string ver = "", scn = "";
                try
                {
                    string txt = File.ReadAllText(snapPath);
                    var m1 = Regex.Match(txt, @"<version>([^<]*)</version>"); if (m1.Success) ver = m1.Groups[1].Value.Trim();
                    var m2 = Regex.Match(txt, @"<scanner>([^<]*)</scanner>"); if (m2.Success) scn = m2.Groups[1].Value.Trim();
                }
                catch { }
                var sb = new StringBuilder();
                sb.AppendLine("Tool=" + Program.ToolVersion);
                sb.AppendLine("Driver=" + ver);
                sb.AppendLine("Scanner=" + scn);
                sb.AppendLine("Saved=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                sb.AppendLine("Caps=" + caps.Count);
                File.WriteAllText(Path.ChangeExtension(snapPath, ".meta"), sb.ToString(), Encoding.UTF8);
            }
            catch (Exception ex) { Log.W("[snap] 写 meta 失败：" + ex.Message); }
        }

        static string ReadSnapMeta(string snapPath, string key)
        {
            try
            {
                string m = Path.ChangeExtension(snapPath, ".meta");
                if (!File.Exists(m)) return "";
                foreach (var line in File.ReadAllLines(m))
                {
                    int i = line.IndexOf('=');
                    if (i > 0 && line.Substring(0, i).Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                        return line.Substring(i + 1).Trim();
                }
            }
            catch { }
            return "";
        }

        void RefreshSnapList()
        {
            try
            {
                if (cboSnap == null) return;
                loadingSnapshot = true;
                string keep = cboSnap.SelectedItem == null ? "" : cboSnap.SelectedItem.ToString();
                cboSnap.Items.Clear();
                cboSnap.Items.Add("（选择快照…）");
                if (Directory.Exists(Program.SavedDir))
                    foreach (var f in Directory.GetFiles(Program.SavedDir, "*.xml").OrderByDescending(x => File.GetLastWriteTime(x)))
                        cboSnap.Items.Add(Path.GetFileNameWithoutExtension(f));
                cboSnap.SelectedIndex = 0;
                if (keep.Length > 0 && cboSnap.Items.Contains(keep)) cboSnap.SelectedItem = keep;
            }
            catch (Exception ex) { Log.W("[snap] 刷新快照列表失败：" + ex.Message); }
            finally { loadingSnapshot = false; }
        }

        void LoadNamedSnapshot(string name)
        {
            if (loadingSnapshot) return;
            string path = Path.Combine(Program.SavedDir, name + ".xml");
            if (!File.Exists(path)) { AddLog("快照文件不存在：" + path); RefreshSnapList(); return; }
            ApplySnapshot(path, name);
        }

        void LoadSnapshotFromFile()
        {
            using (var d = new OpenFileDialog())
            {
                d.Title = "载入能力快照";
                d.Filter = "能力快照 (*.xml)|*.xml|所有文件 (*.*)|*.*";
                d.InitialDirectory = Directory.Exists(Program.SavedDir) ? Program.SavedDir : Program.SnapDir;
                if (d.ShowDialog(this) != DialogResult.OK) return;
                ApplySnapshot(d.FileName, Path.GetFileNameWithoutExtension(d.FileName));
            }
        }

        // 把一份快照里的能力尽量映射回界面；不认识/本机驱动不支持的项跳过并汇总告知
        void ApplySnapshot(string path, string label)
        {
            try
            {
                var caps = ReadSnapCaps(path);
                if (caps == null || caps.Count < 10)
                {
                    MessageBox.Show("这个文件里没有可用的能力数据（可能不是能力快照）：\n" + path, "载入设置",
                                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                string snapVer = "", snapScan = "", curVer = "", curScan = "";
                try
                {
                    string txt = File.ReadAllText(path);
                    var a = Regex.Match(txt, @"<version>([^<]*)</version>"); if (a.Success) snapVer = a.Groups[1].Value.Trim();
                    var b = Regex.Match(txt, @"<scanner>([^<]*)</scanner>"); if (b.Success) snapScan = b.Groups[1].Value.Trim();
                }
                catch { }
                try
                {
                    if (File.Exists(Program.LiveCaps))
                    {
                        string txt = File.ReadAllText(Program.LiveCaps);
                        var a = Regex.Match(txt, @"<version>([^<]*)</version>"); if (a.Success) curVer = a.Groups[1].Value.Trim();
                        var b = Regex.Match(txt, @"<scanner>([^<]*)</scanner>"); if (b.Success) curScan = b.Groups[1].Value.Trim();
                    }
                }
                catch { }

                // —— 版本/机型核对 ——
                string metaTool = ReadSnapMeta(path, "Tool");
                var warn = new List<string>();
                if (string.IsNullOrEmpty(metaTool))
                    warn.Add("这份快照没有工具版本信息（可能是别的机器直接拷过来的驱动状态文件）");
                else if (metaTool != Program.ToolVersion)
                    warn.Add("快照由 ScandTool " + metaTool + " 保存，当前是 " + Program.ToolVersion + "；只应用能识别的项");
                if (!string.IsNullOrEmpty(snapVer) && !string.IsNullOrEmpty(curVer) && snapVer != curVer)
                    warn.Add("快照的驱动版本是 " + snapVer + "，当前驱动是 " + curVer + "；能力集可能不同");
                if (!string.IsNullOrEmpty(snapScan) && !string.IsNullOrEmpty(curScan) && snapScan != curScan)
                    warn.Add("快照来自机型「" + snapScan + "」，当前是「" + curScan + "」");

                if (warn.Count > 0)
                {
                    string msg = string.Join("\n", warn.ToArray()) + "\n\n仍然载入吗？（只应用能识别的项，不会改动模板）";
                    if (MessageBox.Show(msg, "载入设置 — 版本提示", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
                    { AddLog("已取消载入快照：" + label); return; }
                }

                Func<int, string> G = id => { string v; return caps.TryGetValue(id, out v) ? v.Trim() : null; };
                Func<int, int?> I = id =>
                {
                    var s = G(id);
                    double d;
                    if (s != null && s.Length > 0 &&
                        double.TryParse(s, System.Globalization.NumberStyles.Float,
                                        System.Globalization.CultureInfo.InvariantCulture, out d))
                        return (int)Math.Round(d);
                    return null;
                };
                Func<int, double?> D = id => { var s = G(id); double d; if (s != null && s.Length > 0 && double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d)) return d; return null; };
                Func<int, bool> driverOk = id => capSupport == null || capSupport.Contains(id);

                int applied = 0;
                var skipped = new List<string>();
                loadingSnapshot = true; loading = true;
                try
                {
                    Action<int, NumericUpDown, string> setNum = (id, ctl, nm) =>
                    {
                        if (ctl == null) return;
                        var v = I(id);
                        if (v == null) { skipped.Add(nm + "（快照无此项）"); return; }
                        if (!driverOk(id)) { skipped.Add(nm + "（本机驱动不支持）"); return; }
                        decimal d = v.Value;
                        if (d < ctl.Minimum) d = ctl.Minimum;
                        if (d > ctl.Maximum) d = ctl.Maximum;
                        ctl.Value = d; applied++;
                    };
                    Action<int, ComboBox, string> setIdx = (id, ctl, nm) =>
                    {
                        if (ctl == null) return;
                        var v = I(id);
                        if (v == null) { skipped.Add(nm + "（快照无此项）"); return; }
                        if (!driverOk(id)) { skipped.Add(nm + "（本机驱动不支持）"); return; }
                        int k = v.Value;
                        if (k < 0) k = 0;
                        if (k >= ctl.Items.Count) k = ctl.Items.Count - 1;
                        ctl.SelectedIndex = k; applied++;
                    };
                    Action<int, CheckBox, string> setChk = (id, ctl, nm) =>
                    {
                        if (ctl == null) return;
                        var v = I(id);
                        if (v == null) { skipped.Add(nm + "（快照无此项）"); return; }
                        if (!driverOk(id)) { skipped.Add(nm + "（本机驱动不支持）"); return; }
                        ctl.Checked = v.Value != 0; applied++;
                    };

                    setChk(32817, chkMultiFeed, "多页进纸检测");
                    setIdx(40995, cboWb, "白平衡跟踪");
                    setIdx(40985, cboDrop, "清除颜色");
                    setChk(41024, chkMarginFix, "边缘修复");
                    setChk(40996, chkPadding, "页边填补");
                    setChk(41044, chkContinue, "连续扫描");
                    setChk(4404, chkBlank, "跳过空白页");
                    // 空白页：-2 禁用 / -1 启用
                    var bl = I(4404);
                    if (bl != null && driverOk(4404) && chkBlank != null) chkBlank.Checked = bl.Value == -1;
                    setNum(41085, numBlankMm, "空白页判定边距");
                    setNum(40970, numBlankSens, "空白页内容灵敏度");
                    setNum(4376, null, "");   // DPI 是下拉，单独处理
                    // DPI（下拉里没有就回退 200 并提示）
                    var dpi = I(4376);
                    if (dpi != null && driverOk(4376) && cboDpi != null)
                    {
                        string want = dpi.Value.ToString();
                        if (cboDpi.Items.Contains(want)) { cboDpi.SelectedItem = want; applied++; }
                        else skipped.Add("DPI=" + want + "（本机不支持该档）");
                    }
                    // 进纸来源：4115 + 32818
                    var dup = I(4115); var side = I(32818);
                    if (dup != null && side != null && driverOk(4115) && driverOk(32818) && cboFeeder != null)
                    {
                        cboFeeder.SelectedIndex = (dup.Value == 1 && side.Value == 0) ? 2 : (side.Value == 2 ? 1 : 0);
                        applied++;
                    }
                    // 色调：4352 自动 / 4362 漂白 / 41021 预设
                    var ab = I(4352);
                    if (ab != null && driverOk(4352)) { cfg.Set("AutoMode", ab.Value == 1 ? "1" : "0"); applied++; }
                    setNum(4362, numHighlight, "漂白值");
                    var tp = I(41021);
                    if (tp != null && driverOk(41021)) { cfg.Set("TonePreset", tp.Value.ToString()); applied++; }
                    // 光滑度：40960(自动档)/41061(白色档)
                    var sm = I(40960) ?? I(41061);
                    if (sm != null && (driverOk(40960) || driverOk(41061)) && numSmooth != null)
                    {
                        decimal d = sm.Value;
                        if (d < numSmooth.Minimum) d = numSmooth.Minimum;
                        if (d > numSmooth.Maximum) d = numSmooth.Maximum;
                        numSmooth.Value = d; applied++;
                    }
                    // 填补幅度：40998 数组，取第一对 whole,frac → mm = (w + frac/65536) * 10
                    var pad = G(40998);
                    if (pad != null && driverOk(40998) && numPadMm != null)
                    {
                        var parts = pad.Split(',');
                        double w = 0, f = 0;
                        if (parts.Length >= 2 && double.TryParse(parts[0], out w) && double.TryParse(parts[1], out f))
                        {
                            decimal mm = (decimal)((w + f / 65536.0) * 10.0);
                            if (mm < numPadMm.Minimum) mm = numPadMm.Minimum;
                            if (mm > numPadMm.Maximum) mm = numPadMm.Maximum;
                            numPadMm.Value = mm; applied++;
                        }
                        else skipped.Add("填补幅度（数组格式无法解析）");
                    }
                    // 裁切边距：41000 whole.frac → mm
                    var crop = D(41000);
                    if (crop != null && driverOk(41000) && numCropMm != null)
                    {
                        decimal mm = (decimal)crop.Value;
                        if (mm < numCropMm.Minimum) mm = numCropMm.Minimum;
                        if (mm > numCropMm.Maximum) mm = numCropMm.Maximum;
                        numCropMm.Value = mm; applied++;
                    }
                    // 装订孔：33009 = 0 禁用 / 1 启用+白 / 2 启用+背景色；41093 模式
                    var hole = I(33009);
                    if (hole != null && driverOk(33009))
                    {
                        if (chkHole != null) chkHole.Checked = hole.Value != 0;
                        if (cboHoleFill != null) cboHoleFill.SelectedIndex = hole.Value == 2 ? 1 : 0;
                        applied++;
                    }
                    setIdx(41093, cboHoleMode, "装订孔模式");
                }
                finally { loading = false; loadingSnapshot = false; }

                SaveCfg();
                UpdateBleachNow();
                UpdateDropNow();
                AddLog("已载入快照「" + label + "」：应用 " + applied + " 项"
                       + (skipped.Count > 0 ? "，跳过 " + skipped.Count + " 项（" + string.Join("、", skipped.ToArray()) + "）" : ""));
                Log.W("[snap] 载入 " + path + " → 应用 " + applied + "，跳过 " + skipped.Count);
            }
            catch (Exception ex) { AddLog("载入快照失败：" + ex.Message); }
        }

        static Dictionary<int, string> ReadSnapCaps(string path)
        {
            var d = new Dictionary<int, string>();
            try
            {
                string txt = File.ReadAllText(path);
                foreach (Match m in Regex.Matches(txt, @"<capability>(.*?)</capability>", RegexOptions.Singleline))
                {
                    string body = m.Groups[1].Value;
                    var nm = Regex.Match(body, @"<name>(\d+)</name>");
                    if (!nm.Success) continue;
                    int id;
                    if (!int.TryParse(nm.Groups[1].Value, out id)) continue;
                    var iv = Regex.Match(body, @"<item>([^<]*)</item>");
                    var wf = Regex.Match(body, @"<whole>(-?\d+)</whole>\s*<frac>(-?\d+)</frac>");
                    var vv = Regex.Match(body, @"<value>([^<]*)</value>");
                    if (vv.Success) d[id] = vv.Groups[1].Value.Trim();
                    else if (wf.Success)
                    {
                        // FIX32：值 = whole + frac/65536，必须换算成小数，不能把 "2.32768" 当字符串拼
                        double w, f;
                        if (double.TryParse(wf.Groups[1].Value, out w) && double.TryParse(wf.Groups[2].Value, out f))
                            d[id] = (w + f / 65536.0).ToString("0.0####", System.Globalization.CultureInfo.InvariantCulture);
                    }
                    else if (iv.Success) d[id] = iv.Groups[1].Value.Trim().TrimEnd(',');
                }
            }
            catch (Exception ex) { Log.W("[snap] 解析快照失败：" + ex.Message); }
            return d;
        }

        // 简易文本输入框（WinForms 没有内置 InputBox）
        string PromptText(string title, string prompt, string def)
        {
            using (var dlg = new Form
            {
                Text = title,
                ClientSize = new Size(430, 150),
                StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false,
                Font = this.Font
            })
            {
                dlg.Controls.Add(new Label { Text = prompt, Left = 14, Top = 16, Width = 400, Height = 20 });
                var tb = new TextBox { Left = 14, Top = 42, Width = 400, Text = def };
                dlg.Controls.Add(tb);
                var ok = new Button { Text = "确定", Left = 246, Top = 100, Width = 84, Height = 30, DialogResult = DialogResult.OK };
                var cancel = new Button { Text = "取消", Left = 336, Top = 100, Width = 78, Height = 30, DialogResult = DialogResult.Cancel };
                dlg.Controls.Add(ok); dlg.Controls.Add(cancel);
                dlg.AcceptButton = ok; dlg.CancelButton = cancel;
                tb.SelectAll();
                return dlg.ShowDialog(this) == DialogResult.OK ? tb.Text : null;
            }
        }


        void OpenFolder()
        {
            string d = VolumeDir;
            if (!Directory.Exists(d)) { AddLog("目录还不存在：" + d + "（扫描时自动创建）"); return; }
            Process.Start("explorer.exe", "\"" + d + "\"");
        }

        // ================= 热键 =================
        string Hk(string key, string def) { return cfg.Get(key, def); }
        string Hint(string key, string def) { string s = cfg.Get(key, def); return string.IsNullOrEmpty(s) ? "" : "  (" + s + ")"; }

        bool IsKey(Keys keyData, string cfgKey, string def)
        {
            uint mods, vk;
            if (!HotkeyApi.TryParse(cfg.Get(cfgKey, def), out mods, out vk)) return false;
            Keys want = Keys.None;
            if ((mods & HotkeyApi.MOD_ALT) != 0) want |= Keys.Alt;
            if ((mods & HotkeyApi.MOD_CONTROL) != 0) want |= Keys.Control;
            if ((mods & HotkeyApi.MOD_SHIFT) != 0) want |= Keys.Shift;
            return (keyData & Keys.Modifiers) == want && (keyData & Keys.KeyCode) == (Keys)vk;
        }

        bool RegHot(int id, string text, bool silent = false)
        {
            uint mods, vk;
            if (!HotkeyApi.TryParse(text, out mods, out vk))
            {
                Log.W("[hotkey] 键位无法解析：" + text);
                if (!silent) AddLog("⚠ 热键配置无法解析：" + text);
                return false;
            }
            bool ok = HotkeyApi.RegisterHotKey(Handle, id, mods | HotkeyApi.MOD_NOREPEAT, vk);
            if (!ok)
            {
                Log.W("[hotkey] 注册失败(被占用?)：" + text + " id=" + id);
                if (!silent) AddLog("⚠ 热键注册失败（可能被别的程序占用）：" + text);
            }
            else { Log.W("[hotkey] 注册成功：" + text + " id=" + id); hkRegistered[id] = text; }
            if (!ok) hkRegistered.Remove(id);
            return ok;
        }

        void UnregHot(int id) { try { HotkeyApi.UnregisterHotKey(Handle, id); } catch { } hkRegistered.Remove(id); }

        string NameOfHk(int id)
        {
            switch (id)
            {
                case HK_SCAN: return "开始扫描";
                case HK_VOLUME: return "改卷号";
                case HK_FRONT: return "置顶";
                case HK_ENABLE: return "启用热键";
                case HK_DISABLE: return "禁用热键";
                case HK_HIDE: return "隐藏窗口";
                default: return "id=" + id;
            }
        }

        KeyValuePair<int, string>[] HkRows()
        {
            return new[]
            {
                new KeyValuePair<int, string>(HK_ENABLE,  Hk("HK_Enable",  "Ctrl+F1")),
                new KeyValuePair<int, string>(HK_DISABLE, Hk("HK_Disable", "Alt+F1")),
                new KeyValuePair<int, string>(HK_HIDE,    Hk("HK_Hide",    "ScreenLock")),
                new KeyValuePair<int, string>(HK_SCAN,    Hk("HK_Scan",    "PgDn")),
                new KeyValuePair<int, string>(HK_VOLUME,  Hk("HK_Volume",  "PgUp")),
                new KeyValuePair<int, string>(HK_FRONT,   Hk("HK_Front",   "Pause"))
            };
        }

        // 给「环境检查」用的热键状态文本
        string HotkeyStatusText()
        {
            var sb = new StringBuilder();
            foreach (var kv in HkRows())
            {
                string st = hkRegistered.ContainsKey(kv.Key) ? "已注册"
                          : (kv.Key == HK_SCAN || kv.Key == HK_VOLUME || kv.Key == HK_FRONT) && !hkArmed ? "未注册（全局热键处于禁用状态）"
                          : "未注册（被占用或写法有问题，见日志）";
                sb.AppendLine("热键 " + NameOfHk(kv.Key) + " = " + kv.Value + "　→ " + st);
            }
            sb.AppendLine("提示：按键精灵 / AutoHotkey 这类工具用键盘钩子抢键，RegisterHotKey 不会报冲突；要确认请用「热键测试」真按一下。");
            return sb.ToString();
        }

        // ---- 热键冲突可视化：启动自检 + 录入后即时探测，冲突的输入框底色标红 ----
        // 探测直接用主窗口句柄 + 独立 id（另起隐藏窗体曾导致输入框丢焦点）
        IntPtr HkProbeHwnd() { return Handle; }

        // 用独立的隐藏窗体 + 独立 id 去试注册，不干扰当前已注册的键
        bool HotkeyAvailable(string text, out string why)
        {
            why = "";
            uint mods, vk;
            if (!HotkeyApi.TryParse(text, out mods, out vk)) { why = "写法无法识别（写法：Ctrl+F1 / PgDn / ScreenLock）"; return false; }
            const int PROBE_ID = 0x9FF1;
            bool ok = HotkeyApi.RegisterHotKey(HkProbeHwnd(), PROBE_ID, mods | HotkeyApi.MOD_NOREPEAT, vk);
            if (ok) HotkeyApi.UnregisterHotKey(HkProbeHwnd(), PROBE_ID);
            if (!ok) why = "被系统或别的程序占用（RegisterHotKey 层面）";
            return ok;
        }

        // 启动 / 启停全局热键 / 应用之后刷新红底
        void UpdateHotkeyConflictVisual()
        {
            try
            {
                var bad = new List<string>();
                // 同一个结果只在首次/变化时记日志，避免反复刷新刷屏
                MarkHotkeyBox(txtHkScan, HK_SCAN, Hk("HK_Scan", "PgDn"), hkArmed, bad);
                MarkHotkeyBox(txtHkVolume, HK_VOLUME, Hk("HK_Volume", "PgUp"), hkArmed, bad);
                MarkHotkeyBox(txtHkFront, HK_FRONT, Hk("HK_Front", "Pause"), hkArmed, bad);
                MarkHotkeyBox(txtHkEnable, HK_ENABLE, Hk("HK_Enable", "Ctrl+F1"), true, bad);
                MarkHotkeyBox(txtHkDisable, HK_DISABLE, Hk("HK_Disable", "Alt+F1"), true, bad);
                MarkHotkeyBox(txtHkHide, HK_HIDE, Hk("HK_Hide", "ScreenLock"), true, bad);
                string sig = string.Join("|", bad.ToArray());
                if (sig != lastBadHotkeys)      // 只在结果变化时记，避免反复刷新刷屏
                {
                    lastBadHotkeys = sig;
                    if (bad.Count > 0)
                        AddLog("⚠ 有 " + bad.Count + " 个全局热键注册失败（被占用，已标红）：" + sig + "　点进对应框按新组合键即可改");
                    else AddLog("全局热键：全部注册正常");
                }
            }
            catch (Exception ex) { Log.W("[hotkey] 刷新冲突标记失败：" + ex.Message); }
        }

        void MarkHotkeyBox(HotkeyBox box, int id, string text, bool shouldRegister, List<string> bad)
        {
            if (box == null) return;
            bool conflict = shouldRegister && !hkRegistered.ContainsKey(id);
            box.Conflict = conflict;
            if (conflict) bad.Add(text);
            tipHint.SetToolTip(box, conflict
                ? "⚠ " + text + " 没注册成功：被系统或别的程序占用\r\n（按键精灵这类键盘钩子不会在这里显示，得真按一下才知道）\r\n点进来按下新组合键即可改；Esc 恢复原值"
                : "点进来后直接按下要用的组合键（Ctrl+F1 / PgDn / ScreenLock …）\r\n录入期间全局热键会临时释放，离开输入框自动恢复\r\nEsc 恢复原值；右键可切「手动输入」");
        }

        // 录入一个键位、离开输入框时立刻探测这次改的键
        void ProbeHotkeyBox(HotkeyBox box, int id)
        {
            if (box == null) return;
            string text = (box.Text ?? "").Trim();
            if (text.Length == 0) { box.Conflict = false; return; }
            string cur = "";
            if (hkRegistered.TryGetValue(id, out cur) && string.Equals(cur, text, StringComparison.OrdinalIgnoreCase))
            {
                box.Conflict = false;      // 没改过，不用探测（否则会和自己撞上）
                return;
            }
            string why;
            bool ok = HotkeyAvailable(text, out why);
            box.Conflict = !ok;
            if (!ok) AddLog("⚠ 键位「" + text + "」" + why + "　请换一个，或点「应用」让系统再确认一次");
            else AddLog("[hotkey] 键位「" + text + "」可用（点「应用」后生效）");
        }
        // ---- 录入键位期间临时释放全局热键 ----
        // 不释放的话，已经在用的键（PgDn / PgUp / Pause / Ctrl+F1 …）按下时会被系统直接送给本窗口处理，
        // 既录不进输入框，还会顺手触发一次扫描/隐藏窗口。
        int hkEditCount;

        void HotkeyCaptureBegin()
        {
            hkEditCount++;
            if (hkEditCount != 1) return;
            UnregHot(HK_ENABLE); UnregHot(HK_DISABLE); UnregHot(HK_HIDE);
            UnregHot(HK_SCAN); UnregHot(HK_VOLUME); UnregHot(HK_FRONT);
            Log.W("[hotkey] 正在录入键位：全局热键已临时释放");
        }

        void HotkeyCaptureEnd()
        {
            if (hkEditCount > 0) hkEditCount--;
            if (hkEditCount > 0) return;
            RegHot(HK_ENABLE, Hk("HK_Enable", "Ctrl+F1"), true);
            RegHot(HK_DISABLE, Hk("HK_Disable", "Alt+F1"), true);
            RegHot(HK_HIDE, Hk("HK_Hide", "ScreenLock"), true);
            if (hkArmed)
            {
                RegHot(HK_SCAN, Hk("HK_Scan", "PgDn"), true);
                RegHot(HK_VOLUME, Hk("HK_Volume", "PgUp"), true);
                RegHot(HK_FRONT, Hk("HK_Front", "Pause"), true);
            }
            Log.W("[hotkey] 键位录入结束：全局热键已恢复（启用=" + (hkArmed ? "是" : "否") + "）");
        }

        void HotkeyInit()
        {
            RegHot(HK_ENABLE, Hk("HK_Enable", "Ctrl+F1"));
            RegHot(HK_DISABLE, Hk("HK_Disable", "Alt+F1"));
            RegHot(HK_HIDE, Hk("HK_Hide", "ScreenLock"));     // 老板键常驻：不受「启用全局热键」勾选影响
            UpdateHotkeyUi();
            ApplyArm(cfg.Get("HK_Armed", "0") == "1", false);
            UpdateHotkeyConflictVisual();                    // 启动自检：注册失败的键位标红
        }

        void ApplyArm(bool on, bool save = true)
        {
            // 状态没变就直接返回：否则已启用时再按一次「启用」会重复注册 → 刷出一堆"注册失败"假警报
            if (on == hkArmed)
            {
                UpdateHotkeyUi(); UpdateHotkeyConflictVisual();
                if (save) { cfg.Set("HK_Armed", on ? "1" : "0"); SaveCfg(); }
                return;
            }
            if (on)
            {
                var bad = new List<string>();
                // 同一个结果只在首次/变化时记日志，避免反复刷新刷屏
                if (!RegHot(HK_SCAN, Hk("HK_Scan", "PgDn"))) bad.Add(Hk("HK_Scan", "PgDn"));
                if (!RegHot(HK_VOLUME, Hk("HK_Volume", "PgUp"))) bad.Add(Hk("HK_Volume", "PgUp"));
                if (!RegHot(HK_FRONT, Hk("HK_Front", "Pause"))) bad.Add(Hk("HK_Front", "Pause"));
                hkArmed = true;
                Log.W("[hotkey] 全局热键已启用" + (bad.Count > 0 ? "（失败 " + string.Join("、", bad.ToArray()) + "）" : ""));
                if (bad.Count > 0)
                    AddLog("全局热键部分启用失败（被占用）：" + string.Join("、", bad.ToArray()) + "　其余已生效");
                else
                    AddLog("全局热键已启用：" + Hk("HK_Scan", "PgDn") + " 开始扫描 ｜ " + Hk("HK_Volume", "PgUp") + " 改卷号 ｜ " + Hk("HK_Front", "Pause") + " 置顶");
            }
            else
            {
                UnregHot(HK_SCAN); UnregHot(HK_VOLUME); UnregHot(HK_FRONT);
                hkArmed = false;
                Log.W("[hotkey] 全局热键已禁用");
                AddLog("全局热键已禁用（" + Hk("HK_Enable", "Ctrl+F1") + " 可再启用）");
            }
            UpdateHotkeyUi(); UpdateHotkeyConflictVisual();
            if (save) { cfg.Set("HK_Armed", on ? "1" : "0"); SaveCfg(); }
        }

        void HotkeyVolume()
        {
            ShowUpFront();
            txtVolume.Focus();
            string s = txtVolume.Text ?? "";
            if (s.Length > 0) txtVolume.Text = s.Substring(0, s.Length - 1);
            txtVolume.SelectionStart = txtVolume.TextLength;
            txtVolume.SelectionLength = 0;
            AddLog("改卷号：已删去末位，补完按 " + Hk("HK_Scan", "PgDn") + " 开始扫描");
        }

        void ShowUpFront()
        {
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Show(); Activate(); BringToFront();
        }

        void HotkeyFront()
        {
            ShowUpFront();
            TopMost = !TopMost;
            AddLog(TopMost ? "控制台已置顶" : "已取消置顶");
        }

        // ---- 老板键：隐藏 / 恢复 ----
        NotifyIcon trayTip;
        bool hiddenByBoss;

        void ToggleHide()
        {
            try
            {
                if (hiddenByBoss || WindowState == FormWindowState.Minimized)
                {
                    // 恢复：取消最小化、抬到前面
                    hiddenByBoss = false;
                    ShowUpFront();
                    AddLog("窗口已恢复显示");
                    return;
                }

                TopMost = false;
                hiddenByBoss = true;
                WindowState = FormWindowState.Minimized;
                string combo = Hk("HK_Hide", "ScreenLock");
                AddLog("窗口已隐藏，按 " + combo + " 恢复");

                // 系统通知（气泡）：右下角弹一条，几秒后自动消失
                if (trayTip == null)
                {
                    trayTip = new NotifyIcon();
                    try { trayTip.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
                    catch { trayTip.Icon = SystemIcons.Application; }
                    trayTip.Text = "扫描控制台";
                    trayTip.Visible = true;
                }
                trayTip.BalloonTipTitle = "扫描控制台";
                trayTip.BalloonTipText = "窗口已隐藏，按 " + combo + " 恢复";
                trayTip.BalloonTipIcon = ToolTipIcon.Info;
                trayTip.ShowBalloonTip(4000);
            }
            catch (Exception ex) { Log.W("[boss] 隐藏失败：" + ex.Message); }
        }

        bool ToggleByKey(Keys keyData)
        {
            if (IsKey(keyData, "HK_MultiFeed", "Alt+M")) { chkMultiFeed.Checked = !chkMultiFeed.Checked; AddLog("多页进纸检测 → " + (chkMultiFeed.Checked ? "开" : "关")); return true; }
            if (IsKey(keyData, "HK_Continue", "Alt+L")) { chkContinue.Checked = !chkContinue.Checked; AddLog("连续扫描 → " + (chkContinue.Checked ? "开" : "关")); return true; }

            if (IsKey(keyData, "HK_MarginFix", "Alt+R")) { chkMarginFix.Checked = !chkMarginFix.Checked; AddLog("边缘修复 → " + (chkMarginFix.Checked ? "开" : "关")); return true; }
            if (IsKey(keyData, "HK_Padding", "Alt+P")) { chkPadding.Checked = !chkPadding.Checked; AddLog("页边填补 → " + (chkPadding.Checked ? "开" : "关")); return true; }
            if (IsKey(keyData, "HK_Hole", "Alt+H")) { chkHole.Checked = !chkHole.Checked; AddLog("消除装订孔 → " + (chkHole.Checked ? "开" : "关")); return true; }
            if (IsKey(keyData, "HK_Blank", "Alt+B")) { chkBlank.Checked = !chkBlank.Checked; AddLog("跳过空白页 → " + (chkBlank.Checked ? "开" : "关")); return true; }
            if (IsKey(keyData, "HK_Wb", "Alt+W")) { cboWb.SelectedIndex = (cboWb.SelectedIndex + 1) % 3; AddLog("白平衡跟踪 → " + cboWb.SelectedItem); return true; }
            if (IsKey(keyData, "HK_Drop", "Alt+E"))
            {
                cboDrop.SelectedIndex = (cboDrop.SelectedIndex + 1) % 3;
                AddLog("清除颜色 → " + cboDrop.SelectedItem + (cboDrop.SelectedIndex == 0 ? "（此时光滑度不生效）" : "　光滑度 " + (int)numSmooth.Value));
                return true;
            }
            if (IsKey(keyData, "HK_Smooth", "Alt+S"))
            {
                numSmooth.Focus(); numSmooth.Select(0, numSmooth.Text.Length);
                AddLog("光滑度：直接输 -5..5 后按回车（当前 " + (int)numSmooth.Value + "，清除颜色选「自动/白色」才生效）");
                return true;
            }
            if (IsKey(keyData, "HK_Feeder", "Alt+F")) { cboFeeder.SelectedIndex = (cboFeeder.SelectedIndex + 1) % 3; AddLog("进纸来源 → " + cboFeeder.SelectedItem); return true; }
            if (IsKey(keyData, "HK_HoleFill", "Alt+G")) { cboHoleFill.SelectedIndex = 1 - cboHoleFill.SelectedIndex; AddLog("填充颜色 → " + cboHoleFill.SelectedItem); return true; }
            if (IsKey(keyData, "HK_HoleMode", "Alt+O")) { cboHoleMode.SelectedIndex = 1 - cboHoleMode.SelectedIndex; AddLog("装订孔模式 → " + cboHoleMode.SelectedItem); return true; }
            if (IsKey(keyData, "HK_Dpi", "Alt+D")) { cboDpi.SelectedIndex = (cboDpi.SelectedIndex + 1) % cboDpi.Items.Count; AddLog("DPI → " + cboDpi.SelectedItem); return true; }
            if (IsKey(keyData, "HK_Jpeg", "Alt+J")) { int v = (int)numJpeg.Value; numJpeg.Value = v >= 7 ? 1 : v + 1; AddLog("JPG 画质 → " + (int)numJpeg.Value); return true; }
            if (IsKey(keyData, "HK_Bleach1", "Alt+1")) { SetMode(230); return true; }
            if (IsKey(keyData, "HK_Bleach2", "Alt+2")) { SetMode(215); return true; }
            if (IsKey(keyData, "HK_Bleach3", "Alt+3")) { SetMode(200); return true; }
            if (IsKey(keyData, "HK_Bleach4", "Alt+4")) { SetSoft(); return true; }
            if (IsKey(keyData, "HK_Bleach5", "Alt+5")) { SetMode(-1); return true; }
            return false;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (ToggleByKey(keyData)) return true;
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0312)   // WM_HOTKEY
            {
                int id = m.WParam.ToInt32();
                Log.W("[hotkey] WM_HOTKEY id=" + id);
                switch (id)
                {
                    case HK_ENABLE: ApplyArm(true); break;
                    case HK_DISABLE: ApplyArm(false); break;
                    case HK_SCAN:
                        if (!hkArmed) break;
                        if (busy) { AddLog("正在扫描，忽略 " + Hk("HK_Scan", "PgDn")); break; }
                        BtnScan_Click(null, EventArgs.Empty);
                        break;
                    case HK_VOLUME: if (hkArmed) HotkeyVolume(); break;
                    case HK_FRONT: if (hkArmed) HotkeyFront(); break;
                    case HK_HIDE: ToggleHide(); break;
                }
                return;
            }
            base.WndProc(ref m);
        }

        // 老式助记符风格：Alt+字母 → "(&M)"（显示为下划线 M）；其它组合照原样显示
        string HintM(string cfgKey, string def)
        {
            string combo = cfg.Get(cfgKey, def);
            uint mods, vk;
            if (!HotkeyApi.TryParse(combo, out mods, out vk)) return "";
            if (mods == HotkeyApi.MOD_ALT)
            {
                string[] parts = combo.Split('+');
                return " (&" + parts[parts.Length - 1].Trim() + ")";
            }
            return " (" + combo + ")";
        }

        void UpdateHotkeyUi()
        {
            try
            {
                
                if (txtHkScan != null) txtHkScan.Text = Hk("HK_Scan", "PgDn");
                if (txtHkVolume != null) txtHkVolume.Text = Hk("HK_Volume", "PgUp");
                if (txtHkFront != null) txtHkFront.Text = Hk("HK_Front", "Pause");
                if (txtHkEnable != null) txtHkEnable.Text = Hk("HK_Enable", "Ctrl+F1");
                if (txtHkDisable != null) txtHkDisable.Text = Hk("HK_Disable", "Alt+F1");
                if (txtHkHide != null) txtHkHide.Text = Hk("HK_Hide", "ScreenLock");
                if (chkHkArm != null)
                {
                    if (chkHkArm.Checked != hkArmed) chkHkArm.Checked = hkArmed;
                    chkHkArm.ForeColor = hkArmed ? Color.ForestGreen : Color.FromArgb(120, 120, 120);
                }

                chkMultiFeed.Text = "多页进纸检测" + HintM("HK_MultiFeed", "Alt+M");
                chkContinue.Text = "连续扫描" + HintM("HK_Continue", "Alt+L");

                chkMarginFix.Text = "边缘修复" + HintM("HK_MarginFix", "Alt+R");
                chkPadding.Text = "页边填补" + HintM("HK_Padding", "Alt+P");
                chkHole.Text = "启用" + HintM("HK_Hole", "Alt+H");
                chkBlank.Text = "跳过空白页" + HintM("HK_Blank", "Alt+B");
                btnWeak.Text = "弱 230" + HintM("HK_Bleach1", "Alt+1");
                btnMid.Text = "中 215" + HintM("HK_Bleach2", "Alt+2");
                btnStrong.Text = "强 200" + HintM("HK_Bleach3", "Alt+3");
                btnSoft.Text = "柔和" + HintM("HK_Bleach4", "Alt+4");
                btnAuto.Text = "自动" + HintM("HK_Bleach5", "Alt+5");
                if (lblDpi != null) lblDpi.Text = "DPI" + HintM("HK_Dpi", "Alt+D");
                if (lblJpeg != null) lblJpeg.Text = "JPG 画质" + HintM("HK_Jpeg", "Alt+J");
                if (lblWb != null) lblWb.Text = "白平衡跟踪" + HintM("HK_Wb", "Alt+W");
                if (lblDrop != null) lblDrop.Text = "清除颜色" + HintM("HK_Drop", "Alt+E");
                if (lblSmooth != null) lblSmooth.Text = "光滑度" + HintM("HK_Smooth", "Alt+S");
                if (lblFeeder != null) lblFeeder.Text = "进纸来源" + HintM("HK_Feeder", "Alt+F");
                if (lblHoleFill != null) lblHoleFill.Text = "填充颜色" + HintM("HK_HoleFill", "Alt+G");
                if (lblHoleMode != null) lblHoleMode.Text = "模式" + HintM("HK_HoleMode", "Alt+O");
                tipHint.SetToolTip(btnWeak, "手动漂白 230　" + Hk("HK_Bleach1", "Alt+1"));
                tipHint.SetToolTip(btnMid, "手动漂白 215　" + Hk("HK_Bleach2", "Alt+2"));
                tipHint.SetToolTip(btnStrong, "手动漂白 200　" + Hk("HK_Bleach3", "Alt+3"));
                tipHint.SetToolTip(btnSoft, "色调预设：柔和　" + Hk("HK_Bleach4", "Alt+4"));
                tipHint.SetToolTip(btnAuto, "色调：自动　" + Hk("HK_Bleach5", "Alt+5"));
                tipHint.SetToolTip(cboWb, "循环切换 禁用/启用/自动　" + Hk("HK_Wb", "Alt+W"));
                tipHint.SetToolTip(cboDrop, "清除颜色：无/自动/白色（驱动「清理」页 40985）\r\n循环切换　" + Hk("HK_Drop", "Alt+E"));
                tipHint.SetToolTip(numSmooth, "光滑度 -5..5（40960 自动时生效 / 41061 白色时生效）\r\n清除颜色选「无」时驱动忽略它　" + Hk("HK_Smooth", "Alt+S"));
                tipHint.SetToolTip(cboFeeder, "循环切换 正面/背面/双面　" + Hk("HK_Feeder", "Alt+F"));
                tipHint.SetToolTip(cboHoleFill, "白色：用纯白色填补；背景色：用纸张背景色填补");
                tipHint.SetToolTip(cboHoleMode, "标准：填充直径在8mm以下的装订孔；高级：填充直径在13mm以下的装订孔");
                tipHint.SetToolTip(cboDpi, "循环 200/300/600/1200　" + Hk("HK_Dpi", "Alt+D"));
                tipHint.SetToolTip(numJpeg, "循环 1..7　" + Hk("HK_Jpeg", "Alt+J"));
                tipHint.SetToolTip(numArchiveEvery,
                    "边扫边归档：每攒够 N 页就把它们从暂存区改名进卷目录（E:\\扫描专区\\<卷号>\\<卷号>-<页号>.jpg）。\r\n" +
                    "1 = 每页立刻归档（输出目录里马上能看到，最直观）\r\n" +
                    "10 = 默认，每 10 页写一批（写盘更成块，界面上偶尔跳一下）\r\n" +
                    "扫描中断时，不足 N 页的余数会在批次结束时自动补归档，不会丢。");
                tipHint.SetToolTip(chkPostEnable,
                    "图像后处理：每归档一页就把它送去纠偏/处理（HTTP 服务或本地脚本），处理完覆盖原文件。\r\n" +
                    "任何失败都只保留原图 + 记日志，不会影响扫描；开始扫描前会先测一次服务。");
                tipHint.SetToolTip(cboPostKind,
                    "HTTP 服务：把图 POST 给另一台机器上的服务（推荐，Mac 上那套就是）\r\n" +
                    "本地脚本：拉起 --in/--out 约定的脚本；退出码 0=用输出图、10=丢弃本页、20=保留原样");
                tipHint.SetToolTip(txtPostUrl,
                    "例：http://192.168.1.202:18080/v1/deskew\r\n只填 http://主机:端口 也可以，点「测试连接」会自动补 /v1/deskew");
                tipHint.SetToolTip(txtPostScript,
                    "脚本会收到 --in <原图> --out <输出图> --vol <卷号> --page <页号>\r\n" +
                    ".py 会用 python.exe 跑，其它后缀直接执行");
                tipHint.SetToolTip(chkPostLossless,
                    "无损中间件：扫描件先存 TIFF（不先压 JPEG），交给后处理服务一次性编码成最终 JPEG。\r\n" +
                    "好处：最终图只压一代（GDI+ 先压会抽成 4:2:0，服务端再 444 也补不回来）。\r\n" +
                    "代价：每页扫描线程多 230~310 ms、传输从 1.2 MB 涨到 5.5 MB；\r\n" +
                    "服务失败时自动用工具本地编码保底（仍是单代压缩），卷目录不会缺页。\r\n" +
                    "只有勾了「启用」才生效。");
                tipHint.SetToolTip(btnPostTest,
                    "HTTP 模式打 /healthz（版本 / ImageMagick / 往返毫秒）；\r\n脚本模式检查路径是否存在。不会真的处理扫描件。");

                LayoutHints();
            }
            catch (Exception ex) { Log.W("[hotkey] 更新提示失败：" + ex.Message); }
        }

        // 标签是自动宽度的，加了助记符提示后必须按实际宽度重排紧跟其后的控件，否则会互相压盖
        void LayoutHints()
        {
            try
            {
                if (lblDpi != null && cboDpi != null) cboDpi.Left = lblDpi.Right + 6;
                if (lblJpeg != null && cboDpi != null) lblJpeg.Left = cboDpi.Right + 16;
                if (lblJpeg != null && numJpeg != null) numJpeg.Left = lblJpeg.Right + 6;

                if (chkMultiFeed != null)
                {
                    int left = numJpeg.Right + 20;
                    if (left < 300) left = 300;
                    chkMultiFeed.Left = left;
                }
                if (lblWb != null && cboWb != null) cboWb.Left = lblWb.Right + 8;
                if (lblDrop != null && cboDrop != null) cboDrop.Left = lblDrop.Right + 8;
                if (cboDrop != null && lblSmooth != null) lblSmooth.Left = cboDrop.Right + 18;
                if (lblSmooth != null && numSmooth != null) numSmooth.Left = lblSmooth.Right + 8;
                if (numSmooth != null && lblSmoothHint != null) lblSmoothHint.Left = numSmooth.Right + 10;
                if (lblFeeder != null && cboFeeder != null) cboFeeder.Left = lblFeeder.Right + 6;
                // 边扫边归档（跟在「进纸来源」后面，避免热键助记符把标签撑宽后互相压盖）
                if (cboFeeder != null && lblArchiveEvery != null) lblArchiveEvery.Left = cboFeeder.Right + 16;
                if (lblArchiveEvery != null && numArchiveEvery != null) numArchiveEvery.Left = lblArchiveEvery.Right + 6;
                if (numArchiveEvery != null && lblArchiveEveryHint != null) lblArchiveEveryHint.Left = numArchiveEvery.Right + 6;
                // 消除装订孔：两个下拉左边缘对齐（标签宽度不同，取较宽的那个作为起点）
                int holeLeft = 0;
                if (lblHoleFill != null) holeLeft = Math.Max(holeLeft, lblHoleFill.Right + 8);
                if (lblHoleMode != null) holeLeft = Math.Max(holeLeft, lblHoleMode.Right + 8);
                if (holeLeft > 0)
                {
                    if (cboHoleFill != null) cboHoleFill.Left = holeLeft;
                    if (cboHoleMode != null) cboHoleMode.Left = holeLeft;
                }
            }
            catch (Exception ex) { Log.W("[hotkey] 排版失败：" + ex.Message); }
        }

        // 应用右下角面板里的全局键位：先查语法、查自身重复、再实测注册（能发现被系统/别的程序占用）
        void ApplyHotkeySettings()
        {
            string sScan = txtHkScan.Text.Trim(), sVol = txtHkVolume.Text.Trim(), sFront = txtHkFront.Text.Trim();
            string sEn = txtHkEnable.Text.Trim(), sDis = txtHkDisable.Text.Trim(), sHide = txtHkHide.Text.Trim();

            var errs = new List<string>();
            var seen = new Dictionary<string, string>();
            var items = new[] {
                new KeyValuePair<string,string>("开始扫描", sScan),
                new KeyValuePair<string,string>("改卷号", sVol),
                new KeyValuePair<string,string>("置顶", sFront),
                new KeyValuePair<string,string>("启用热键", sEn),
                new KeyValuePair<string,string>("禁用热键", sDis),
                new KeyValuePair<string,string>("隐藏窗口", sHide)
            };
            foreach (var it in items)
            {
                uint mods, vk;
                if (!HotkeyApi.TryParse(it.Value, out mods, out vk)) { errs.Add("【" + it.Key + "】键位写法无法识别：" + it.Value); continue; }
                string norm = mods + ":" + vk;
                string prev;
                if (seen.TryGetValue(norm, out prev)) errs.Add("【" + it.Key + "】与【" + prev + "】撞键：" + it.Value);
                else seen[norm] = it.Key;
            }
            // 与窗口内 Alt 快捷键对撞
            string[] altKeys = { "HK_MultiFeed","HK_Continue","HK_MarginFix","HK_Padding","HK_Hole","HK_Blank",
                                 "HK_Wb","HK_Drop","HK_Smooth","HK_Feeder","HK_HoleFill","HK_HoleMode","HK_Dpi","HK_Jpeg",
                                 "HK_Bleach1","HK_Bleach2","HK_Bleach3","HK_Bleach4","HK_Bleach5" };
            var altSeen = new Dictionary<string, string>();
            foreach (var k in altKeys)
            {
                uint m2, v2;
                if (!HotkeyApi.TryParse(cfg.Get(k, ""), out m2, out v2)) continue;
                string norm = m2 + ":" + v2;
                string prev;
                if (altSeen.TryGetValue(norm, out prev)) errs.Add("窗口内快捷键重复：" + cfg.Get(k, "") + "（" + k + " 与 " + prev + "）");
                else altSeen[norm] = k;
                if (seen.ContainsKey(norm)) errs.Add("窗口内快捷键 " + cfg.Get(k, "") + " 与全局键撞车");
            }
            if (errs.Count > 0)
            {
                string msg = string.Join("\r\n", errs.ToArray());
                AddLog("热键设置未生效：" + msg.Replace("\r\n", "；"));
                MessageBox.Show(msg, "热键设置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // 实测注册：先全部注销，再按新值注册，失败就回滚
            UnregHot(HK_ENABLE); UnregHot(HK_DISABLE); UnregHot(HK_SCAN); UnregHot(HK_VOLUME); UnregHot(HK_FRONT); UnregHot(HK_HIDE);
            var fails = new List<string>();
            // 六个键都实注册一遍（哪怕当前未启用），这样能立刻发现被系统/别的程序占用
            if (!RegHot(HK_ENABLE, sEn, true)) fails.Add("启用热键 " + sEn);
            if (!RegHot(HK_DISABLE, sDis, true)) fails.Add("禁用热键 " + sDis);
            if (!RegHot(HK_SCAN, sScan, true)) fails.Add("开始扫描 " + sScan);
            if (!RegHot(HK_VOLUME, sVol, true)) fails.Add("改卷号 " + sVol);
            if (!RegHot(HK_FRONT, sFront, true)) fails.Add("置顶 " + sFront);
            if (!RegHot(HK_HIDE, sHide, true)) fails.Add("隐藏窗口 " + sHide);
            // 未启用时把这三个临时注销（探测用）；隐藏键常驻，不注销
            if (!hkArmed) { UnregHot(HK_SCAN); UnregHot(HK_VOLUME); UnregHot(HK_FRONT); }
            if (fails.Count > 0)
            {
                UnregHot(HK_ENABLE); UnregHot(HK_DISABLE); UnregHot(HK_SCAN); UnregHot(HK_VOLUME); UnregHot(HK_FRONT); UnregHot(HK_HIDE);
                RegHot(HK_ENABLE, Hk("HK_Enable", "Ctrl+F1"), true);
                RegHot(HK_DISABLE, Hk("HK_Disable", "Alt+F1"), true);
                if (hkArmed)
                {
                    RegHot(HK_SCAN, Hk("HK_Scan", "PgDn"), true);
                    RegHot(HK_VOLUME, Hk("HK_Volume", "PgUp"), true);
                    RegHot(HK_FRONT, Hk("HK_Front", "Pause"), true);
                }
                RegHot(HK_HIDE, Hk("HK_Hide", "ScreenLock"), true);
                string msg = "这些键位被系统或其它程序占用，未生效：\r\n" + string.Join("\r\n", fails.ToArray());
                AddLog("热键设置未生效：被占用 → " + string.Join("、", fails.ToArray()));
                MessageBox.Show(msg, "热键设置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            cfg.Set("HK_Enable", sEn); cfg.Set("HK_Disable", sDis);
            cfg.Set("HK_Scan", sScan); cfg.Set("HK_Volume", sVol); cfg.Set("HK_Front", sFront); cfg.Set("HK_Hide", sHide);
            SaveCfg(); UpdateHotkeyUi(); UpdateHotkeyConflictVisual();
            Log.W("[hotkey] 键位已更新：" + sScan + "/" + sVol + "/" + sFront + "/" + sEn + "/" + sDis + "/" + sHide);
            AddLog("热键键位已更新：" + sScan + " 扫描 ｜ " + sVol + " 卷号 ｜ " + sFront + " 置顶 ｜ " + sHide + " 隐藏 ｜ " + sEn + " 启用 ｜ " + sDis + " 禁用");
        }

        // 续扫提示自动完成：把界面开关同步到监听线程
        void ApplyAutoFinish()
        {
            try
            {
                int sec = numAutoFinishSec == null ? cfg.GetInt("AutoFinishWait", 5) : (int)numAutoFinishSec.Value;
                if (sec < 0) sec = 0;
                if (sec > 120) sec = 120;
                // 复选框关掉、或秒数填 0 → 都不自动点（工作线程留着但阈值 0 会直接跳过）
                int eff = chkAutoFinish.Checked ? sec : 0;
                bool changed = DriverWait.WaitSeconds != eff;
                DriverWait.WaitSeconds = eff;
                DriverWait.Report = s => { try { BeginInvoke((Action)(() => AddLog(s))); } catch { } };
                // 驱动弹错误框时把按钮文字改成"等驱动确认…"（框一关再还原），省得看着像自己卡死
                DriverWait.Status = s =>
                {
                    try
                    {
                        BeginInvoke((Action)(() =>
                        {
                            if (btnScan == null || !busy) return;
                            btnScan.Text = string.IsNullOrEmpty(s) ? "扫描中…" : s;
                        }));
                    }
                    catch { }
                };
                // 硬件错误框自动点「确定」：默认关（0）；config.ini 里 ErrorBoxAutoOk=N 秒才自动点
                int ebOk = cfg.GetInt("ErrorBoxAutoOk", 0);
                if (ebOk < 0) ebOk = 0;
                if (ebOk > 600) ebOk = 600;
                if (DriverWait.ErrorBoxAutoOk != ebOk || !autoOkLogged)
                {
                    autoOkLogged = true;
                    DriverWait.ErrorBoxAutoOk = ebOk;
                    Log.W("[waitdlg] 硬件错误框自动点「确定」=" + (ebOk == 0 ? "关（只记录，留给人工看）" : ebOk + " 秒"));
                }
                // 监听线程必须一直跑：即使不自动点「完成」，也要靠它发现"硬件错误框"并把状态反映到界面
                DriverWait.Start();     // Start() 是幂等的，线程已在跑就直接返回
                if (changed)
                    Log.W("[waitdlg] 等待阈值已改为 " + (eff == 0 ? "不自动点" : eff + " 秒") + "（工作线程每 0.5 秒读一次，立即生效）");
            }
            catch (Exception ex) { Log.W("[waitdlg] 应用设置失败：" + ex.Message); }
        }

        // ---------------- 图像后处理：界面/测试/后台 worker ----------------
        bool PostIsHttp { get { return cboPostKind == null || cboPostKind.SelectedIndex <= 0; } }
        string PostTarget { get { return PostIsHttp ? (txtPostUrl == null ? "" : txtPostUrl.Text.Trim())
                                                   : (txtPostScript == null ? "" : txtPostScript.Text.Trim()); } }
        int PostTimeoutMs { get { return Math.Max(5, (int)(numPostTimeout == null ? 60M : numPostTimeout.Value)) * 1000; } }
        int MemMbFromUi()
        {
            if (cboMemMB == null || cboMemMB.SelectedIndex < 0) return 256;
            switch (cboMemMB.SelectedIndex)
            {
                case 0: return 128;
                case 2: return 512;
                default: return 256;
            }
        }

        void UpdatePostUi()
        {
            bool on = chkPostEnable != null && chkPostEnable.Checked;
            bool http = PostIsHttp;
            if (lblPostTarget != null) lblPostTarget.Text = http ? "地址" : "脚本";
            if (txtPostUrl != null) { txtPostUrl.Visible = http; txtPostUrl.Enabled = on; }
            if (txtPostScript != null) { txtPostScript.Visible = !http; txtPostScript.Enabled = on; }
            if (btnPostBrowse != null) { btnPostBrowse.Visible = !http; btnPostBrowse.Enabled = on; }
            if (btnPostTest != null) { btnPostTest.Enabled = true; btnPostTest.Visible = http; }   // 脚本模式不需要"测试连接"
            if (lblPostTimeout != null) lblPostTimeout.Visible = http;
            if (numPostTimeout != null) { numPostTimeout.Visible = http; numPostTimeout.Enabled = on; }
            if (cboPostKind != null) cboPostKind.Enabled = on;
            if (chkPostLossless != null) { chkPostLossless.Enabled = on; chkPostLossless.ForeColor = on ? Color.FromArgb(0, 120, 60) : SystemColors.ControlText; }
            if (cboQueueCap != null) cboQueueCap.Enabled = on;
            if (lblQueueCap != null) lblQueueCap.Enabled = on;
            if (chkPostMem != null)
            {
                chkPostMem.Enabled = on;
                chkPostMem.ForeColor = on ? Color.FromArgb(0, 120, 60) : SystemColors.ControlText;
                if (cboMemMB != null) cboMemMB.Enabled = on && chkPostMem.Checked;
            }
            if (chkPostEnable != null)
                chkPostEnable.ForeColor = on ? Color.FromArgb(0, 120, 60) : SystemColors.ControlText;
        }

        // 测一次（不弹框）：HTTP 打 /healthz；脚本先看文件在不在、再试着跑 --probe
        bool PostCheck(out string msg)
        {
            if (!PostIsHttp)
            {
                string p = PostTarget;
                if (p.Length == 0) { msg = "还没填脚本路径"; return false; }
                if (!File.Exists(p)) { msg = "脚本不存在：" + p; return false; }
                msg = "脚本存在：" + Path.GetFileName(p) + "（轮到处理时会用 --in/--out 调用）";
                return true;
            }
            // 先做一次 TCP 连通性/健康检查，超时给 3 秒，别让"测试"按钮卡住界面
            string summary, json;
            bool ok = PostProcess.Healthz(PostTarget, Math.Min(3000, PostTimeoutMs), out summary, out json);
            msg = summary;
            return ok;
        }

        void TestPostInteractive()
        {
            string msg;
            var sw = Stopwatch.StartNew();
            bool ok = PostCheck(out msg);
            sw.Stop();
            AddLog((ok ? "[后处理] 测试通过：" : "[后处理] 测试失败：") + msg);
            MessageBox.Show((ok ? "后处理可用 ✔\r\n\r\n" : "后处理不可用 ✘\r\n\r\n") + msg +
                            "\r\n\r\n（即使不可用，扫描也可以照常进行——只是不做后处理）",
                            "图像后处理", MessageBoxButtons.OK,
                            ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }

        // 扫描前的预检：不可用就问一句，用户选"继续"就本批关掉后处理
        bool PostPreflight()
        {
            if (chkPostEnable == null || !chkPostEnable.Checked) return true;
            if (cfg.GetInt("PaperSize", 0) == 2)
            {
                AddLog("[后处理] 纸张=长页 → 本批跳过图像后处理（不测服务）");
                return true;
            }
            postBatchOff = false;
            string msg;
            if (PostCheck(out msg)) { AddLog("[后处理] 预检通过：" + msg); return true; }
            AddLog("[后处理] 预检失败：" + msg + "　→ 询问用户是否继续扫描");
            var r = MessageBox.Show("图像后处理当前不可用：\r\n　" + msg +
                                    "\r\n\r\n继续扫描吗？\r\n　• 「是」＝照常扫描，本批不做后处理（原图照常归档）" +
                                    "\r\n　• 「否」＝先不扫，去把服务/脚本准备好再扫",
                                    "图像后处理不可用", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (r != DialogResult.Yes) return false;
            postBatchOff = true;
            AddLog("[后处理] 已按你的选择：本批跳过图像后处理，只做归档");
            return true;
        }

        void StartPostWorker()
        {
            if (postWorker != null && postWorker.IsAlive) return;
            postStop = false;
            postWorker = new Thread(PostLoop);
            postWorker.IsBackground = true;
            postWorker.Name = "PostWorker";
            postWorker.Start();
        }

        // 归档完成一页后调用（在 UI 线程，只入队，微秒级）
        void EnqueuePost(string path, int page)
        {
            if (chkPostEnable == null || !chkPostEnable.Checked) return;
            if (postBatchOff) return;
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            StartPostWorker();
            // 注意：这里的 cap 是"磁盘队列的硬上限"，不是界面上的「队列」
            // （界面那个 PostQueueMax 表示内存里最多驻留几页，只对无损+内存缓冲模式生效）
            int cap = Math.Max(100, cfg.GetInt("PostQueueHardMax", 2000));
            lock (postLock)
            {
                if (postQueue.Count >= cap)
                {
                    postBatchOff = true;
                    postLosslessActive = false;      // 后续页直接写 JPEG，别再堆 .tif
                    postLosslessThisBatch = false;
                    try { if (scanner != null) scanner.LosslessStaging = false; } catch { }
                    bool stranded = false;
                    if (path.EndsWith(".tif", StringComparison.OrdinalIgnoreCase))
                    {
                        // 这一页已经按 .tif 归档了，必须就地补一张 jpg，不能留在卷目录
                        string d2;
                        var j = new PostJob { Vol = txtVolume.Text.Trim(), Page = page, Path = path, Batch = postBatchNo, Lossless = true, Dpi = postDpiThisBatch };
                        if (!FinishLosslessPage(j, null, out d2)) { postPending.Add(path); stranded = true; }
                    }
                    else postPending.Add(path);
                    if (postPending.Count == 1)
                        Ui(() => AddLog("[后处理] 积压超过 " + cap + " 页 → 本批不再后处理，只归档" +
                                        (stranded ? "（有 .tif 没补成 jpg，见待处理清单）" : "")));
                    return;
                }
                postQueue.Enqueue(new PostJob
                {
                    Vol = txtVolume.Text.Trim(),
                    Page = page,
                    Path = path,
                    Batch = postBatchNo,
                    Lossless = postLosslessThisBatch,
                    Dpi = postDpiThisBatch
                });
                Monitor.Pulse(postLock);
            }
        }

        // 上次异常退出（断电/被杀）时可能留下没转完的 .tif：本地编码补成 .jpg，保证卷目录不缺页
        int HealLeftoverTifs(string dir, int dpi)
        {
            int n = 0;
            try
            {
                if (!Directory.Exists(dir)) return 0;
                foreach (var f in Directory.GetFiles(dir, "*.tif"))
                {
                    string jpg = Path.ChangeExtension(f, ".jpg");
                    string detail;
                    if (File.Exists(jpg)) { try { File.Delete(f); } catch { } n++; continue; }
                    if (PostProcess.EncodeLocalToJpeg(f, jpg, dpi > 0 ? dpi : 200, 94, out detail))
                    {
                        try { File.Delete(f); } catch { }
                        n++;
                    }
                    else Log.W("[post] 遗留 .tif 本地编码失败 " + Path.GetFileName(f) + "：" + detail);
                }
            }
            catch (Exception ex) { Log.W("[post] 清理遗留 .tif 出错：" + ex.Message); }
            return n;
        }

        // 无损中间件：把一页变成 .jpg（image 优先；没有就用本地编码），成功后删掉 .tif
        bool FinishLosslessPage(PostJob job, byte[] image, out string detail)
        {
            detail = "";
            string jpg = string.IsNullOrEmpty(job.Target) ? Path.ChangeExtension(job.Path, ".jpg") : job.Target;
            // 降级页（内存不足时直接写成 JPEG 的那一页）本身就是最终 JPEG：服务没成功时别再压一代
            if (image == null || image.Length == 0)
            {
                try
                {
                    if (!string.IsNullOrEmpty(job.Path) && job.Bytes == null
                        && job.Path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(Path.GetFullPath(job.Path), Path.GetFullPath(jpg), StringComparison.OrdinalIgnoreCase))
                    {
                        detail = "已是 JPEG（降级页，跳过重复编码）";
                        return true;
                    }
                }
                catch { }
            }
            bool ok;
            if (image != null && image.Length > 0)
                ok = PostProcess.WriteNewVerified(jpg, image, out detail);
            else if (job.Bytes != null)
                ok = PostProcess.EncodeLocalToJpegFromBytes(job.Bytes, jpg, job.Dpi > 0 ? job.Dpi : 200, 94, out detail);
            else if (!string.IsNullOrEmpty(job.Path))
                ok = PostProcess.EncodeLocalToJpeg(job.Path, jpg, job.Dpi > 0 ? job.Dpi : 200, 94, out detail);
            else { detail = "既没有内存数据也没有中间文件"; return false; }
            if (ok && !string.IsNullOrEmpty(job.Path)) { try { File.Delete(job.Path); } catch { } }
            return ok;
        }

        // 触发停用后把队列清干净，并把剩下的页记进清单（否则会一页页空转到天荒地老）
        void DrainPostQueue(string why)
        {
            // 注意：本地编码一页要 0.3~0.5 秒，绝不能在持锁的时候做
            //（会让 UI 冻结十几秒，同时把 worker 的 dequeue 也挡住）。
            // 所以锁内只做"出队 + 扣内存计数"，锁外再一页一页处理。
            var drained = new List<PostJob>();
            lock (postLock)
            {
                while (postQueue.Count > 0)
                {
                    var j = postQueue.Dequeue();
                    if (j.Bytes != null)
                    {
                        postMemPages = Math.Max(0, postMemPages - 1);
                        postMemBytes = Math.Max(0, postMemBytes - j.Bytes.Length);
                    }
                    drained.Add(j);
                }
            }
            if (drained.Count == 0) return;

            int converted = 0, failed = 0;
            foreach (var j in drained)
            {
                try
                {
                    if (j.Lossless)
                    {
                        // 无损模式：队列里的还只是 .tif（或内存里的 TIFF），必须就地补一张 .jpg，否则卷目录会缺页
                        string d2;
                        if (FinishLosslessPage(j, null, out d2)) converted++;
                        else { lock (postLock) postPending.Add(j.Path ?? j.Target); failed++; }
                    }
                    else
                    {
                        lock (postLock) postPending.Add(j.Path ?? j.Target);
                    }
                }
                catch (Exception ex) { Log.W("[post] 清队列时处理单页出错（已跳过）：" + ex.Message); }
                finally { j.Bytes = null; }        // 及时释放引用
            }

            string extra = converted > 0 ? "，其中 " + converted + " 页已用本地编码补成 jpg" : "";
            if (failed > 0) extra += "，" + failed + " 页没补成（见待处理清单）";
            Ui(() => AddLog("[后处理] " + why + " → 清空队列 " + drained.Count + " 页" + extra));
        }

        // 没处理成的页写成清单，方便以后单独补跑（或在 Mac 上挑着跑 mac.py）
        void WritePostPendingList()
        {
            List<string> items;
            lock (postLock) { items = new List<string>(postPending); }
            if (items.Count == 0) return;
            try
            {
                string file = PostProcess.WritePendingList(Program.LogDir, txtVolume.Text.Trim(), items);
                AddLog("[后处理] 待处理清单已写：" + file + "（" + items.Count + " 页）");
            }
            catch (Exception ex) { Log.W("[post] 写待处理清单失败：" + ex.Message); }
        }

        // 清理上次异常退出留下的临时文件（.<页名>.jpg.tmp）
        int CleanStrayTmpFiles(string dir)
        {
            int n = 0;
            try
            {
                if (!Directory.Exists(dir)) return 0;
                foreach (var f in Directory.GetFiles(dir, ".*.jpg.tmp"))
                {
                    try { File.Delete(f); n++; } catch { }
                }
            }
            catch { }
            return n;
        }

        // 内存模式的入队：超过页数/字节上限就溢出到暂存区（写 .tif），排队等前面的处理完，绝不丢页
        void EnqueueMemoryJob(PostJob job)
        {
            StartPostWorker();
            long size = job.Bytes != null ? job.Bytes.Length : 0;
            lock (postLock)
            {
                bool full = postMemPages >= postMemMaxPages ||
                            (size > 0 && postMemBytes + size > postMemMaxBytes);
                if (full && job.Bytes != null)
                {
                    try
                    {
                        string tmp = Path.Combine(Program.StagingDir,
                                                  "mem-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tif");
                        File.WriteAllBytes(tmp, job.Bytes);
                        job.Path = tmp;
                        job.Bytes = null;
                        postSpilled++;
                        if (postSpilled == 1)
                            Ui(() => AddLog("[后处理] 内存缓冲已满（" + postMemMaxPages + " 页 / " +
                                            (postMemMaxBytes >> 20) + " MB）→ 后续页溢出到暂存区排队"));
                    }
                    catch (Exception ex)
                    {
                        Log.W("[post] 内存页溢出到磁盘失败（仍留在内存排队）：" + ex.Message);
                    }
                }
                if (job.Bytes != null) { postMemPages++; postMemBytes += size; }
                postQueue.Enqueue(job);
                Monitor.Pulse(postLock);
            }
        }

        void PostLoop()
        {
            while (!postStop)
            {
                PostJob job = null;
                lock (postLock)
                {
                    if (postQueue.Count == 0) Monitor.Wait(postLock, 300);
                    if (postQueue.Count > 0)
                    {
                        job = postQueue.Dequeue();
                        // 出队即从"驻留内存"里扣掉（正在处理的这一页不再计入缓冲上限）
                        if (job.Bytes != null)
                        {
                            postMemPages = Math.Max(0, postMemPages - 1);
                            postMemBytes = Math.Max(0, postMemBytes - job.Bytes.Length);
                        }
                    }
                }
                if (job == null) continue;
                try { DoPostOne(job); }
                catch (Exception ex) { Log.W("[post] worker 异常（已忽略）：" + ex.Message); }
                finally { job.Bytes = null; }   // 及时断开引用，交给 GC
            }
        }

        void DoPostOne(PostJob job)
        {
            string detail = "";
            byte[] image = null;
            bool ok;
            try
            {
                if (PostIsHttp)
                {
                    if (job.Bytes != null)
                        ok = PostProcess.SendPageBytes(PostTarget, job.Bytes, "page.tif", job.Vol, job.Page,
                                                       PostTimeoutMs, out detail, out image, job.Dpi,
                                                       job.Lossless);
                    else
                        ok = PostProcess.SendPage(PostTarget, job.Path, job.Vol, job.Page, PostTimeoutMs,
                                                  out detail, out image,
                                                  job.Lossless ? job.Dpi : 0, job.Lossless);
                }
                else
                {
                    string outFile;
                    ok = PostProcess.RunScript(PostTarget, job.Path, job.Vol, job.Page, PostTimeoutMs, out detail, out outFile);
                    if (ok && File.Exists(outFile))
                    {
                        image = File.ReadAllBytes(outFile);
                        try { File.Delete(outFile); } catch { }
                    }
                }
            }
            catch (Exception ex) { ok = false; detail = "调用异常：" + ex.Message; }

            bool mine = job.Batch == postBatchNo;   // 上一批残留的 job 不算进本批小结
            if (job.Lossless)
            {
                string nmL = Path.GetFileName(string.IsNullOrEmpty(job.Path) ? job.Target : job.Path)
                             + (job.Bytes != null ? "（内存）" : "");
                if (ok && image != null && image.Length > 0)
                {
                    string errL;
                    if (FinishLosslessPage(job, image, out errL))
                    {
                        postFailStreak = 0;
                        if (mine) postOkCount++;
                        Ui(() => AddLog("  [后处理] ✔ " + nmL + " → " +
                                        Path.GetFileName(string.IsNullOrEmpty(job.Target) ? Path.ChangeExtension(job.Path, ".jpg") : job.Target) + "　" + detail));
                        return;
                    }
                    detail += "｜" + errL;
                }
                postFailStreak++;
                string errL2;
                if (FinishLosslessPage(job, null, out errL2))
                {
                    if (mine) postFailCount++;
                    Ui(() => AddLog("  [后处理] ⚠ " + nmL + " 服务没成功（" + detail + "）→ 本地编码保底：" + errL2));
                }
                else
                {
                    if (mine) postFailCount++;
                    lock (postLock) postPending.Add(job.Path);
                    Ui(() => AddLog("  [后处理] ✗ " + nmL + "　" + detail + "｜" + errL2 + "（.tif 留在卷目录）"));
                }
                if (postFailStreak >= 3 && chkPostEnable.Checked && !postBatchOff)
                {
                    postBatchOff = true;
                    postLosslessThisBatch = false;
                    postLosslessActive = false;
                    try { if (scanner != null) scanner.LosslessStaging = false; } catch { }
                    Ui(() => AddLog("  [后处理] 连续 " + postFailStreak + " 页失败 → 本批停止后处理（扫描继续，后续页直接本地编码，仍是单代压缩）"));
                    DrainPostQueue("连续失败");
                }
                return;
            }

            if (!ok)
            {
                if (mine) { postFailCount++; }
                postFailStreak++;
                lock (postLock) postPending.Add(job.Path);
                string nm = Path.GetFileName(job.Path);
                Ui(() => AddLog("  [后处理] ✗ " + nm + "　" + detail + "　（保留原图）"));
                if (postFailStreak >= 3 && chkPostEnable.Checked && !postBatchOff)
                {
                    postBatchOff = true;
                    Ui(() => AddLog("  [后处理] 连续 " + postFailStreak + " 页失败 → 本批停止后处理（扫描继续，原图照常归档）"));
                    DrainPostQueue("连续失败");
                }
                return;
            }

            postFailStreak = 0;
            if (image == null || image.Length == 0)
            {
                if (mine) postOkCount++;
                Ui(() => AddLog("  [后处理] " + Path.GetFileName(job.Path) + " " + detail));
                return;
            }
            string rep;
            if (PostProcess.ReplaceVerified(job.Path, image, out rep))
            {
                if (mine) postOkCount++;
                string nm = Path.GetFileName(job.Path);
                Ui(() => AddLog("  [后处理] ✔ " + nm + "　" + detail + "　" + rep));
            }
            else
            {
                if (mine) postFailCount++;
                lock (postLock) postPending.Add(job.Path);
                string nm = Path.GetFileName(job.Path);
                Ui(() => AddLog("  [后处理] ✗ " + nm + "　" + rep + "　（保留原图）"));
            }
        }

        // 关窗口：后处理队列里还有页时问一句（退出后这些页就只保留原图了）
        void MainForm_FormClosing(object sender, FormClosingEventArgs e)
        {
            // 扫描同步跑在 UI 线程上（等待驱动时 DoEvents）。这时若让用户把窗口关掉，
            // 扫描循环还会继续跑；等它收尾时窗体已经 Dispose，TextBox.Text 读出来全是空，
            // 会把卷号/输出目录/后处理地址清空写回 config.ini（2026-12-16 实际发生）。
            // 所以用户点 X 时先拦住；深度复位/系统关机等非用户关闭仍放行（SaveCfg 会跳过已 Dispose 的窗体）。
            if (busy && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                MessageBox.Show("正在扫描，暂时不能关闭窗口。\n\n等这一批结束（或卡住时等自动超时）后再关；如果驱动卡死，请用「深度复位」。",
                                "扫描工具", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            int left;
            lock (postLock) left = postQueue.Count;
            if (left > 0)
            {
                var r = MessageBox.Show("图像后处理还有 " + left + " 页没处理完。\r\n" +
                                        "现在退出的话，这些页只保留原图（不纠偏），并会在 logs\\ 里留一份待处理清单。\r\n\r\n" +
                                        "仍要退出吗？", "图像后处理", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r != DialogResult.Yes) { e.Cancel = true; return; }
                DrainPostQueue("退出前放弃");
                WritePostPendingList();
            }
            DriverWait.Stop();
            SaveCfg();
            UnregHot(HK_ENABLE); UnregHot(HK_DISABLE); UnregHot(HK_SCAN);
            UnregHot(HK_VOLUME); UnregHot(HK_FRONT); UnregHot(HK_HIDE);
        }

        // 批次结束：等队列排空（最多 5 秒，再多就不等了，否则界面像卡住），并汇总一次
        void PostFinishBatch(bool scanOk)
        {
            if (chkPostEnable == null || !chkPostEnable.Checked) return;
            int waited = 0;
            while (true)
            {
                int n;
                lock (postLock) n = postQueue.Count;
                if (n == 0 || waited > 5000) break;
                System.Threading.Thread.Sleep(100);
                waited += 100;
            }
            int left;
            lock (postLock) left = postQueue.Count;
            int okN = postOkCount, badN = postFailCount;
            int pendN;
            lock (postLock) pendN = postPending.Count;
            if (okN == 0 && badN == 0 && left == 0 && pendN == 0) return;
            AddLog("[后处理] 本批小结：成功 " + okN + " 页，失败 " + badN + " 页" +
                   (left > 0 ? "，还有 " + left + " 页在后台继续处理（结果会陆续写日志）" : "") +
                   (postBatchOff ? "（已提前停止）" : ""));
            if (postMemMode || postSpilled > 0)
                AddLog("[后处理] 内存缓冲：当前驻留 " + postMemPages + " 页 / " + (postMemBytes >> 20) + " MB，溢出到磁盘 " + postSpilled + " 页");
            postMemMode = false;
            if (postLosslessThisBatch || left > 0)
            {
                try
                {
                    int tifs = Directory.Exists(VolumeDir) ? Directory.GetFiles(VolumeDir, "*.tif").Length : 0;
                    if (tifs > 0) AddLog("[后处理] 注意：卷目录里还有 " + tifs + " 个 .tif（下次开始扫描时会自动本地补成 jpg）");
                }
                catch { }
            }
            WritePostPendingList();
            // 2026-12-08：这里原来会弹「图像后处理小结」模态框，用户反馈它把整批的热键都卡住
            // （框是模态的、而 busy 要等它关掉才复位，PgDn 就被"正在扫描，忽略"吞了）。
            // 失败页本来就保留原图、不影响使用，改成只在日志里留一行醒目的记录。
            if (badN > 0)
                AddLog("[后处理] ⚠ 有 " + badN + " 页没成功（成功 " + okN + " 页）——失败页保留原图，归档文件都在；" +
                       "要排查点「测试连接」看服务是否正常");
        }

        void AddLog(string s)
        {
            Log.W(s);
            if (txtLog == null) return;
            if (txtLog.TextLength > 200000) txtLog.Clear();
            txtLog.AppendText(DateTime.Now.ToString("HH:mm:ss") + "  " + s + Environment.NewLine);
        }

        void Ui(Action a)
        {
            if (IsDisposed) return;
            if (InvokeRequired) { try { BeginInvoke(a); } catch { } }
            else a();
        }
    }
}
