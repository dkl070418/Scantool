// TwainProbe.cs - 不装 ScandAll PRO 也能不能扫？TWAIN 直连驱动的可行性探针（x86 控制台）
//
// 目的（P1 原型）：证明「只有 PaperStream IP 驱动、没有 ScandAll PRO」时整条扫描链路能不能打通。
//   1) 列数据源并打开驱动自己的 .ds（C:\Windows\twain_32\Fjicube\Fjic4800.ds）；
//   2) CAP_SUPPORTEDCAPS 枚举能力，确认 179 项私有能力照样能读；
//   3) DAT_CUSTOMDSDATA 把 template\base.dsi 的 XML 直接喂驱动（ScandAll 内部就是这一步），读回 DPI 校验；
//   4) --scan 真扫：native 传输拿 HBITMAP，自己用 GDI+ 存 JPEG（不依赖 ScandAll 的命名与落盘）。
//
// 实现要点（踩过就知道）：
//   * 所有 TWAIN 结构体必须 Pack = 2（twain.h 里是 #pragma pack(2)），否则 DSM 读到垃圾直接 TWRC_FAILURE；
//   * 调用 DSM 时 pDest 在"DSM 级"调用（OPENDSM/GETFIRST/STATUS）必须传 NULL，DS 级调用才传 &ds；
//   * MSG_ENABLEDS = 0x0502、MSG_DISABLEDS = 0x0501（和直觉相反的）；
//   * 2.x DSM 要求在 OPENDSM 前 DAT_ENTRYPOINT MSG_SET；这里用 TWAIN 1.0 协议走老路径，先不碰这个。
//
// 编译/用法见 tools\twain-probe\build.ps1 与 README.md。

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace TwainProbe
{
    static class Program
    {
        // ---- 常量（取自 notes\_ref\twain.h）----
        const uint DG_CONTROL = 0x0001, DG_IMAGE = 0x0002;
        const ushort DAT_CAPABILITY = 0x0001, DAT_EVENT = 0x0002, DAT_IDENTITY = 0x0003, DAT_PARENT = 0x0004,
                       DAT_PENDINGXFERS = 0x0005, DAT_STATUS = 0x0008, DAT_USERINTERFACE = 0x0009, DAT_CUSTOMDSDATA = 0x000C,
                       DAT_IMAGENATIVEXFER = 0x0104, DAT_ENTRYPOINT = 0x0403;
        const ushort MSG_GET = 0x0001, MSG_GETCURRENT = 0x0002, MSG_GETFIRST = 0x0004, MSG_GETNEXT = 0x0005,
                       MSG_SET = 0x0006, MSG_OPENDSM = 0x0301, MSG_CLOSEDSM = 0x0302,
                       MSG_OPENDS = 0x0401, MSG_CLOSEDS = 0x0402,
                       MSG_DISABLEDS = 0x0501, MSG_ENABLEDS = 0x0502, MSG_PROCESSEVENT = 0x0601, MSG_ENDXFER = 0x0701,
                       MSG_XFERREADY = 0x0101, MSG_CLOSEDSREQ = 0x0102, MSG_CLOSEDSOK = 0x0103;
        const ushort TWON_ARRAY = 3, TWON_ONEVALUE = 5;
        const ushort CAP_SUPPORTEDCAPS = 0x1005, ICAP_XFERMECH = 0x0103, ICAP_XRESOLUTION = 0x1118, ICAP_YRESOLUTION = 0x1119;
        const short TWRC_SUCCESS = 0, TWRC_FAILURE = 1, TWRC_DSEVENT = 4, TWRC_XFERDONE = 6;
        const ushort TWSX_NATIVE = 0;

        // ---- 结构体：一律 Pack = 2（twain.h 是 #pragma pack(2)）----
        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        struct TW_VERSION
        {
            public ushort MajorNum, MinorNum, Language, Country;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 34)] public byte[] Info;
        }
        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        struct TW_IDENTITY
        {
            public uint Id;
            public TW_VERSION Version;
            public ushort ProtocolMajor, ProtocolMinor;
            public uint SupportedGroups;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 34)] public byte[] Manufacturer;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 34)] public byte[] Family;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 34)] public byte[] ProductName;
        }
        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        struct TW_USERINTERFACE { public ushort ShowUI, ModalUI; public IntPtr hParent; }
        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        struct TW_CAPABILITY { public ushort Cap, ConType; public IntPtr hContainer; }
        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        struct TW_CUSTOMDSDATA { public uint InfoLength; public IntPtr hData; }
        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        struct TW_EVENT { public IntPtr pEvent; public ushort TWMessage; }
        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        struct TW_PENDINGXFERS { public ushort Count; public uint EOJ; }

        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        struct TW_ENTRYPOINT
        {
            public uint Size, DSMVersion;
            public IntPtr DSMEntry;
            public IntPtr Allocate, Free, Lock, Unlock;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        delegate short DsmFn(IntPtr origin, IntPtr dest, uint dg, ushort dat, ushort msg, IntPtr data);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr LoadLibrary(string path);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        static extern IntPtr GetProcAddress(IntPtr mod, string name);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern uint GetModuleFileName(IntPtr mod, StringBuilder sb, uint size);

        // ---- TWAIN 2.x 入口点：App 必须提供 allocate/free/lock/unlock 四个回调 ----
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate IntPtr TwainAllocFn(uint size);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void TwainFreeFn(IntPtr h);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate IntPtr TwainLockFn(IntPtr h);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int TwainUnlockFn(IntPtr h);

        static readonly TwainAllocFn epAlloc = size => GlobalAlloc(0x0042, (UIntPtr)size);
        static readonly TwainFreeFn epFree = h => { GlobalFree(h); };
        static readonly TwainLockFn epLock = h => GlobalLock(h);
        static readonly TwainUnlockFn epUnlock = h => { GlobalUnlock(h); return 1; };
        static readonly List<IntPtr> keepAlive = new List<IntPtr>();

        static DsmFn dsm;
        static IntPtr dsmModule;

        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr GlobalLock(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool GlobalUnlock(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr GlobalFree(IntPtr h);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr hObject);

        static Form owner;
        static IntPtr appPtr, dsPtr;
        static TW_IDENTITY app, ds;
        static bool dsmOpen, dsOpen;

        static void Log(string s) { Console.WriteLine(s); }

        static byte[] Str(string s)
        {
            var b = new byte[34];
            var raw = Encoding.Default.GetBytes(s);
            Array.Copy(raw, b, Math.Min(raw.Length, 33));
            return b;
        }
        static string UnStr(byte[] b)
        {
            if (b == null) return "";
            int n = Array.IndexOf(b, (byte)0);
            if (n < 0) n = b.Length;
            return Encoding.Default.GetString(b, 0, n);
        }

        static void StoreApp()
        {
            Marshal.StructureToPtr(app, appPtr, false);
        }
        static void StoreDs()
        {
            Marshal.StructureToPtr(ds, dsPtr, false);
        }
        static void LoadDs()
        {
            ds = (TW_IDENTITY)Marshal.PtrToStructure(dsPtr, typeof(TW_IDENTITY));
        }

        // destIsDs=true 时 pDest=&ds，否则传 NULL（DSM 级调用）
        static short Dsm(uint dg, ushort dat, ushort msg, IntPtr data, bool destIsDs)
        {
            return dsm(appPtr, destIsDs ? dsPtr : IntPtr.Zero, dg, dat, msg, data);
        }

        // 显式装载 DSM 并解析入口：拿到真实路径与函数地址，避免 .NET 按名字猜错 DLL
        static bool LoadDsm()
        {
            string[] cands = { @"C:\Windows\SysWOW64\TWAINDSM.dll", @"C:\Windows\twain_32.dll", "twain_32.dll" };
            foreach (var c in cands)
            {
                dsmModule = LoadLibrary(c);
                if (dsmModule == IntPtr.Zero) { Log("LoadLibrary 失败：" + c + " err=" + Marshal.GetLastWin32Error()); continue; }
                var sb = new StringBuilder(512);
                GetModuleFileName(dsmModule, sb, 512);
                Log("DSM 已装载：" + sb + "（请求名 " + c + "）");
                string[] names = { "DSM_Entry", "DSM_EntryA", "_DSM_Entry@24", "DSM_EntryW" };
                foreach (var n in names)
                {
                    IntPtr p = GetProcAddress(dsmModule, n);
                    if (p == IntPtr.Zero) continue;
                    dsm = (DsmFn)Marshal.GetDelegateForFunctionPointer(p, typeof(DsmFn));
                    Log("  导出 " + n + " 地址=0x" + p.ToString("X8"));
                    return true;
                }
                Log("  这个 DLL 里找不到 DSM_Entry 导出（试过 DSM_Entry/DSM_EntryA/_DSM_Entry@24/DSM_EntryW）");
            }
            return false;
        }

        static short DsmStruct<T>(uint dg, ushort dat, ushort msg, ref T val, bool destIsDs) where T : struct
        {
            IntPtr p = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(T)));
            try
            {
                Marshal.StructureToPtr(val, p, false);
                short rc = Dsm(dg, dat, msg, p, destIsDs);
                val = (T)Marshal.PtrToStructure(p, typeof(T));
                return rc;
            }
            finally { Marshal.FreeHGlobal(p); }
        }

        [STAThread]
        static int Main(string[] args)
        {
            bool doList = args.Contains("--list"), doApply = args.Contains("--apply"), doScan = args.Contains("--scan"), doAll = args.Contains("--all");
            string outDir = null;
            int pages = 1;
            string dsiPath = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "base.dsi");
            for (int i = 0; i < args.Length; i++)
            {
                if ((args[i] == "--scan" || args[i] == "--all") && i + 1 < args.Length && !args[i + 1].StartsWith("--")) outDir = args[i + 1];
                if (args[i] == "--dsi" && i + 1 < args.Length) dsiPath = args[i + 1];
                if (args[i] == "--pages" && i + 1 < args.Length) int.TryParse(args[i + 1], out pages);
            }
            if (doAll || (!doList && !doApply && !doScan)) { doList = doApply = true; if (doAll && outDir != null) doScan = true; }

            Log("=== TwainProbe  32位=" + (!Environment.Is64BitProcess));
            Log("TW_IDENTITY 结构大小 = " + Marshal.SizeOf(typeof(TW_IDENTITY)) + "（twain.h: pack(2) 下 154/156 都算正常，见图纸）");

            app = new TW_IDENTITY
            {
                Id = 0,
                Version = new TW_VERSION { MajorNum = 1, MinorNum = 0, Language = 0, Country = 0, Info = Str("ScandTool Twain Probe") },
                ProtocolMajor = 2, ProtocolMinor = 4,
                SupportedGroups = DG_CONTROL | DG_IMAGE,
                Manufacturer = Str("ScandTool"),
                Family = Str("Probe"),
                ProductName = Str("TwainProbe")
            };
            ds = new TW_IDENTITY();
            if (ds.Version.Info == null) ds.Version.Info = new byte[34];
            if (ds.Manufacturer == null) ds.Manufacturer = new byte[34];
            if (ds.Family == null) ds.Family = new byte[34];
            if (ds.ProductName == null) ds.ProductName = new byte[34];

            appPtr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(TW_IDENTITY)));
            dsPtr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(TW_IDENTITY)));
            StoreApp(); StoreDs();

            owner = new Form { Text = "TwainProbe", Width = 200, Height = 100, ShowInTaskbar = false, Visible = false };
            IntPtr hwnd = owner.Handle;
            Log("owner hwnd = " + hwnd);

            int fail = 0;
            try
            {
                if (!LoadDsm()) { Log("DSM 装载失败，无法继续"); return 1; }

                foreach (System.Diagnostics.ProcessModule m in System.Diagnostics.Process.GetCurrentProcess().Modules)
                    if (m.ModuleName.IndexOf("twain", StringComparison.OrdinalIgnoreCase) >= 0)
                        Log("已加载模块：" + m.FileName + "  ver=" + m.FileVersionInfo.FileVersion);

                // TWAIN 2.x DSM：OPENDSM 之前必须 DAT_ENTRYPOINT/MSG_SET 登记 App 的入口点（含 4 个内存回调）
                var ep = new TW_ENTRYPOINT
                {
                    Size = (uint)Marshal.SizeOf(typeof(TW_ENTRYPOINT)),
                    DSMVersion = 0,
                    DSMEntry = Marshal.GetFunctionPointerForDelegate(dsm),
                    Allocate = Marshal.GetFunctionPointerForDelegate(epAlloc),
                    Free = Marshal.GetFunctionPointerForDelegate(epFree),
                    Lock = Marshal.GetFunctionPointerForDelegate(epLock),
                    Unlock = Marshal.GetFunctionPointerForDelegate(epUnlock)
                };
                Log("TW_ENTRYPOINT 大小 = " + ep.Size + "，DSMEntry=0x" + ep.DSMEntry.ToString("X8"));
                short rce2 = DsmStruct(DG_CONTROL, DAT_ENTRYPOINT, MSG_SET, ref ep, false);
                Log("DAT_ENTRYPOINT MSG_SET rc=" + rce2);

                // 把 app 身份结构的内存打出来，确认真的按 pack(2) 写进去了（偏移：44/46/48 是协议号，50 是 SupportedGroups，122 是 ProductName）
                Log("appPtr 内存：Id=" + Marshal.ReadInt32(appPtr, 0) +
                    " ProtoMajor=" + Marshal.ReadInt16(appPtr, 46) +
                    " ProtoMinor=" + Marshal.ReadInt16(appPtr, 48) +
                    " Groups=0x" + Marshal.ReadInt32(appPtr, 50).ToString("X"));
                var pn = new byte[34];
                Marshal.Copy(new IntPtr(appPtr.ToInt64() + 122), pn, 0, 34);
                Log("  ProductName@122=[" + UnStr(pn) + "]");

                short rc = Dsm(DG_CONTROL, DAT_PARENT, MSG_OPENDSM, hwnd, false);
                Log("MSG_OPENDSM rc=" + rc);                if (rc != TWRC_SUCCESS) { DumpStatus(); return 1; }
                dsmOpen = true;

                if (doList && !ListAndOpen()) { DumpStatus(); return 1; }
                if (doApply && !ApplyCustomDsData(dsiPath)) fail++;
                if (doScan && outDir != null && !ScanPages(outDir, pages)) fail++;
            }
            finally
            {
                if (dsOpen) { DsmStruct(DG_CONTROL, DAT_IDENTITY, MSG_CLOSEDS, ref ds, true); Log("MSG_CLOSEDS"); }
                if (dsmOpen) { Dsm(DG_CONTROL, DAT_PARENT, MSG_CLOSEDSM, IntPtr.Zero, false); Log("MSG_CLOSEDSM"); }
                Marshal.FreeHGlobal(appPtr); Marshal.FreeHGlobal(dsPtr);
                owner.Dispose();
            }

            Log(fail == 0 ? "=== 通过 ===" : ("=== 有 " + fail + " 步失败 ==="));
            return fail == 0 ? 0 : 1;
        }

        static void DumpStatus()
        {
            IntPtr buf = Marshal.AllocHGlobal(8);
            try
            {
                Marshal.WriteInt16(buf, 0, 0); Marshal.WriteInt16(buf, 2, 0);
                short rc = Dsm(DG_CONTROL, DAT_STATUS, MSG_GET, buf, dsOpen);
                Log("  DAT_STATUS rc=" + rc + " conditionCode=0x" + Marshal.ReadInt16(buf, 0).ToString("X4"));
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        static bool ListAndOpen()
        {
            var ids = new List<TW_IDENTITY>();
            TW_IDENTITY cur = new TW_IDENTITY
            {
                Version = new TW_VERSION { Info = new byte[34] },
                Manufacturer = new byte[34], Family = new byte[34], ProductName = new byte[34]
            };
            short rc = DsmStruct(DG_CONTROL, DAT_IDENTITY, MSG_GETFIRST, ref cur, false);
            Log("MSG_GETFIRST rc=" + rc);
            int guard = 0;
            while (rc == TWRC_SUCCESS && guard++ < 32)
            {
                ids.Add(cur);
                Log("  DS " + guard + "：product=[" + UnStr(cur.ProductName) + "]  manufacturer=[" + UnStr(cur.Manufacturer) + "]");
                TW_IDENTITY next = new TW_IDENTITY
                {
                    Version = new TW_VERSION { Info = new byte[34] },
                    Manufacturer = new byte[34], Family = new byte[34], ProductName = new byte[34]
                };
                rc = DsmStruct(DG_CONTROL, DAT_IDENTITY, MSG_GETNEXT, ref next, false);
                if (rc == TWRC_SUCCESS) cur = next;
            }

            TW_IDENTITY pick = ids.FirstOrDefault(x => UnStr(x.ProductName).IndexOf("PaperStream", StringComparison.OrdinalIgnoreCase) >= 0);
            if (UnStr(pick.ProductName).Length == 0) pick = ids.FirstOrDefault(x => UnStr(x.ProductName).IndexOf("fi-", StringComparison.OrdinalIgnoreCase) >= 0);
            if (UnStr(pick.ProductName).Length == 0 && ids.Count > 0) pick = ids[0];
            if (UnStr(pick.ProductName).Length == 0) { Log("没找到任何数据源"); return false; }

            Log("选中：" + UnStr(pick.ProductName));
            ds = pick; StoreDs();
            rc = DsmStruct(DG_CONTROL, DAT_IDENTITY, MSG_OPENDS, ref ds, true);
            LoadDs();
            Log("MSG_OPENDS rc=" + rc + " → " + UnStr(ds.ProductName));
            if (rc != TWRC_SUCCESS) return false;
            dsOpen = true;
            DumpSupportedCaps();
            return true;
        }

        static void DumpSupportedCaps()
        {
            var cap = new TW_CAPABILITY { Cap = CAP_SUPPORTEDCAPS, ConType = TWON_ARRAY, hContainer = IntPtr.Zero };
            short rc = DsmStruct(DG_CONTROL, DAT_CAPABILITY, MSG_GET, ref cap, true);
            Log("CAP_SUPPORTEDCAPS rc=" + rc + " conType=" + cap.ConType);
            if (rc != TWRC_SUCCESS || cap.hContainer == IntPtr.Zero) return;
            IntPtr p = GlobalLock(cap.hContainer);
            try
            {
                ushort itemType = (ushort)Marshal.ReadInt16(p, 0);
                int count = Marshal.ReadInt32(p, 2);          // Pack=2：ItemType 2 字节后紧跟 NumItems
                Log("支持的能力数量 = " + count + "（itemType=" + itemType + "）");
                var list = new List<int>();
                for (int i = 0; i < count; i++) list.Add(Marshal.ReadInt16(p, 6 + i * 2));
                Log("前 20 个：" + string.Join(", ", list.Take(20).Select(x => x.ToString()).ToArray()));
                Log("含 4362(漂白)=" + list.Contains(4362) + "  40985(清除颜色)=" + list.Contains(40985) +
                    "  32817(多页进纸)=" + list.Contains(32817) + "  41044(续扫等待)=" + list.Contains(41044));
            }
            finally { GlobalUnlock(cap.hContainer); GlobalFree(cap.hContainer); }
        }

        static bool ApplyCustomDsData(string dsiPath)
        {
            if (!File.Exists(dsiPath)) { Log("找不到 .dsi：" + dsiPath); return false; }
            byte[] xml = File.ReadAllBytes(dsiPath);
            Log("下发 " + Path.GetFileName(dsiPath) + "（" + xml.Length + " 字节）作为 DAT_CUSTOMDSDATA");
            bool ok = SendCds(xml, false);
            if (!ok) { Log("（不带结尾 0 失败，改试带一个 0）"); ok = SendCds(xml, true); }
            if (!ok) return false;
            int x = ReadCapInt(ICAP_XRESOLUTION), y = ReadCapInt(ICAP_YRESOLUTION);
            Log("校验 ICAP_XRESOLUTION=" + x + " ICAP_YRESOLUTION=" + y + (x > 0 ? "  → CUSTOMDSDATA 生效" : "  → 读回失败"));
            return x > 0;
        }

        static bool SendCds(byte[] xml, bool nul)
        {
            int len = xml.Length + (nul ? 1 : 0);
            IntPtr h = GlobalAlloc(0x0042, (UIntPtr)(uint)len);
            if (h == IntPtr.Zero) { Log("GlobalAlloc 失败"); return false; }
            IntPtr p = GlobalLock(h);
            Marshal.Copy(xml, 0, p, xml.Length);
            if (nul) Marshal.WriteByte(p, xml.Length, 0);
            GlobalUnlock(h);
            var cds = new TW_CUSTOMDSDATA { InfoLength = (uint)len, hData = h };
            short rc = DsmStruct(DG_CONTROL, DAT_CUSTOMDSDATA, MSG_SET, ref cds, true);
            Log("DAT_CUSTOMDSDATA MSG_SET rc=" + rc + "（len=" + len + "，结尾0=" + nul + "）");
            GlobalFree(h);
            return rc == TWRC_SUCCESS;
        }

        static int ReadCapInt(ushort capId)
        {
            var cap = new TW_CAPABILITY { Cap = capId, ConType = TWON_ONEVALUE, hContainer = IntPtr.Zero };
            short rc = DsmStruct(DG_CONTROL, DAT_CAPABILITY, MSG_GETCURRENT, ref cap, true);
            if (rc != TWRC_SUCCESS || cap.hContainer == IntPtr.Zero) return -1;
            IntPtr p = GlobalLock(cap.hContainer);
            try
            {
                ushort itemType = (ushort)Marshal.ReadInt16(p, 0);
                int v;
                switch (itemType)
                {
                    case 2: v = Marshal.ReadInt16(p, 2); break;                    // INT16
                    case 5: v = (ushort)Marshal.ReadInt16(p, 2); break;            // UINT16
                    case 3: case 6: v = Marshal.ReadInt32(p, 2); break;            // INT32/UINT32
                    case 8: v = (int)(Marshal.ReadInt32(p, 2) + (uint)Marshal.ReadInt32(p, 6) / 65536.0); break;   // FIX32
                    default: Log("  cap " + capId + " itemType=" + itemType + "（未处理）"); return -1;
                }
                return v;
            }
            finally { GlobalUnlock(cap.hContainer); GlobalFree(cap.hContainer); }
        }

        static bool SetCapInt(ushort capId, int value)
        {
            IntPtr h = GlobalAlloc(0x0042, (UIntPtr)6);
            IntPtr p = GlobalLock(h);
            Marshal.WriteInt16(p, 0, 5);                 // TWTY_UINT16
            Marshal.WriteInt16(p, 2, (short)value);
            GlobalUnlock(h);
            var cap = new TW_CAPABILITY { Cap = capId, ConType = TWON_ONEVALUE, hContainer = h };
            short rc = DsmStruct(DG_CONTROL, DAT_CAPABILITY, MSG_SET, ref cap, true);
            GlobalFree(h);
            if (rc != TWRC_SUCCESS) Log("  MSG_SET cap " + capId + "=" + value + " rc=" + rc);
            return rc == TWRC_SUCCESS;
        }

        static bool ScanPages(string outDir, int maxPages)
        {
            Directory.CreateDirectory(outDir);
            SetCapInt(ICAP_XFERMECH, TWSX_NATIVE);
            var ui = new TW_USERINTERFACE { ShowUI = 0, ModalUI = 0, hParent = owner.Handle };
            short rc = DsmStruct(DG_CONTROL, DAT_USERINTERFACE, MSG_ENABLEDS, ref ui, true);
            Log("MSG_ENABLEDS rc=" + rc);
            if (rc != TWRC_SUCCESS) return false;

            int saved = 0;
            IntPtr msgBuf = Marshal.AllocHGlobal(128);
            try
            {
                bool running = true;
                int idle = 0;
                while (running && saved < maxPages && idle < 600)
                {
                    Application.DoEvents();
                    for (int i = 0; i < 128; i++) Marshal.WriteByte(msgBuf, i, 0);
                    var ev = new TW_EVENT { pEvent = msgBuf, TWMessage = 0 };
                    short rce = DsmStruct(DG_CONTROL, DAT_EVENT, MSG_PROCESSEVENT, ref ev, true);
                    if (rce == TWRC_DSEVENT)
                    {
                        idle = 0;
                        if (ev.TWMessage == MSG_XFERREADY)
                        {
                            TransferNative(outDir, ref saved);
                            var pend = new TW_PENDINGXFERS();
                            short rcp = DsmStruct(DG_CONTROL, DAT_PENDINGXFERS, MSG_ENDXFER, ref pend, true);
                            Log("MSG_ENDXFER rc=" + rcp + " 剩余=" + pend.Count);
                            if (pend.Count == 0) running = false;
                        }
                        else if (ev.TWMessage == MSG_CLOSEDSREQ || ev.TWMessage == MSG_CLOSEDSOK) running = false;
                    }
                    else { idle++; System.Threading.Thread.Sleep(50); }
                }
            }
            finally { Marshal.FreeHGlobal(msgBuf); }

            var uiOff = new TW_USERINTERFACE { ShowUI = 0, ModalUI = 0, hParent = IntPtr.Zero };
            short rcd = DsmStruct(DG_CONTROL, DAT_USERINTERFACE, MSG_DISABLEDS, ref uiOff, true);
            Log("MSG_DISABLEDS rc=" + rcd + "，已保存 " + saved + " 页到 " + outDir);
            return saved > 0;
        }

        static void TransferNative(string outDir, ref int saved)
        {
            IntPtr hbmp = IntPtr.Zero;
            short rc = DsmStruct(DG_IMAGE, DAT_IMAGENATIVEXFER, MSG_GET, ref hbmp, true);
            Log("DAT_IMAGENATIVEXFER rc=" + rc + " hBitmap=" + hbmp);
            if (rc != TWRC_XFERDONE || hbmp == IntPtr.Zero) return;
            try
            {
                using (var bmp = Image.FromHbitmap(hbmp))
                {
                    saved++;
                    string path = Path.Combine(outDir, "probe-" + saved.ToString("00") + ".jpg");
                    var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
                    using (var ep = new EncoderParameters(1))
                    {
                        ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 85L);
                        bmp.Save(path, codec, ep);
                    }
                    Log("  → " + path + "  " + bmp.Width + "x" + bmp.Height);
                }
            }
            catch (Exception ex) { Log("  存图失败：" + ex.Message); }
            finally { DeleteObject(hbmp); }
        }
    }
}
