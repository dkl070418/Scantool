// HookProbe —— 后处理钩子可行性探针（.NET 4.0 / x86，和 ScandTool 同一套编译方式）
//
// 目的：用和 ScandTool 完全相同的技术栈（csc 4.0、x86、无第三方库）验证两种钩子
//       ① exec：拉起任意程序（python 脚本），按 --in/--out 约定交换文件
//       ② http：把图 POST 到本机/局域网图像处理服务，收 JSON（含 base64 图）
// 并测出「每页额外耗时」这个关键指标。
//
// 用法：
//   HookProbe.exe --mode exec --in <目录> --out <目录> --cmd <python> --script <脚本> [--extra "..."]
//   HookProbe.exe --mode http --in <目录> --out <目录> --url http://127.0.0.1:18080/process
// 公共参数：--vol 1801230 --startpage 1 --timeout 30000
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;

static class HookProbe
{
    static string Mode = "exec", InDir, OutDir, Cmd = "python", Script = "", Extra = "";
    static string Url = "http://127.0.0.1:18080/process";
    static string Vol = "probe";
    static int StartPage = 1, Timeout = 30000;

    static int Main(string[] argv)
    {
        try
        {
            for (int i = 0; i < argv.Length; i++)
            {
                string a = argv[i];
                if (a == "--mode") Mode = argv[++i];
                else if (a == "--in") InDir = argv[++i];
                else if (a == "--out") OutDir = argv[++i];
                else if (a == "--cmd") Cmd = argv[++i];
                else if (a == "--script") Script = argv[++i];
                else if (a == "--extra") Extra = argv[++i];
                else if (a == "--url") Url = argv[++i];
                else if (a == "--vol") Vol = argv[++i];
                else if (a == "--startpage") StartPage = int.Parse(argv[++i]);
                else if (a == "--timeout") Timeout = int.Parse(argv[++i]);
            }
            if (string.IsNullOrEmpty(InDir) || string.IsNullOrEmpty(OutDir))
            {
                Console.WriteLine("用法见文件头注释"); return 2;
            }
            Directory.CreateDirectory(OutDir);

            var files = Directory.GetFiles(InDir)
                .Where(f => new[] { ".jpg", ".jpeg", ".tif", ".tiff", ".png", ".bmp" }
                    .Contains(Path.GetExtension(f).ToLowerInvariant()))
                .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                .ToList();
            Console.WriteLine("[probe] 模式=" + Mode + " 输入 " + files.Count + " 张 → " + OutDir);

            int page = StartPage, ok = 0, drop = 0, keep = 0, fail = 0;
            double totalMs = 0;
            foreach (var f in files)
            {
                string target = Path.Combine(OutDir, Vol + "-" + page + ".jpg");
                var sw = Stopwatch.StartNew();
                string status;
                try
                {
                    if (Mode == "http") status = DoHttp(f, target, page);
                    else status = DoExec(f, target, page);
                }
                catch (Exception ex)
                {
                    status = "EXC " + ex.Message;
                }
                sw.Stop();
                totalMs += sw.Elapsed.TotalMilliseconds;
                if (status.StartsWith("OK")) ok++;
                else if (status == "DROP") drop++;
                else if (status == "KEEP") keep++;
                else fail++;
                Console.WriteLine(string.Format("  {0} {1}  {2,6:N0} ms  {3}",
                    Path.GetFileName(f), page, sw.Elapsed.TotalMilliseconds, status));
                page++;
            }
            Console.WriteLine(string.Format(
                "[probe] 成功 {0} / 丢弃 {1} / 保留原样 {2} / 失败 {3}；总耗时 {4:N0} ms，平均 {5:N0} ms/页",
                ok, drop, keep, fail, totalMs, files.Count == 0 ? 0 : totalMs / files.Count));
            return fail == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("[probe] 崩了：" + ex);
            return 3;
        }
    }

    // ---------- ① exec：约定 --in/--out + 退出码 ----------
    static string DoExec(string src, string dst, int page)
    {
        string args = Script;
        if (!string.IsNullOrEmpty(Extra)) args += " " + Extra;
        args += " --in \"" + src + "\" --out \"" + dst + "\" --vol " + Vol + " --page " + page;
        var psi = new ProcessStartInfo(Cmd, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(Script)) ?? Directory.GetCurrentDirectory()
        };
        psi.EnvironmentVariables["SCAND_VOL"] = Vol;
        psi.EnvironmentVariables["SCAND_PAGE"] = page.ToString(CultureInfo.InvariantCulture);
        psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";

        using (var p = new Process { StartInfo = psi })
        {
            var sbOut = new StringBuilder();
            var sbErr = new StringBuilder();
            p.OutputDataReceived += (s, e) => { if (e.Data != null) sbOut.AppendLine(e.Data); };
            p.ErrorDataReceived += (s, e) => { if (e.Data != null) sbErr.AppendLine(e.Data); };
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            if (!p.WaitForExit(Timeout))
            {
                try { p.Kill(); } catch { }
                return "TIMEOUT(" + Timeout + "ms)";
            }
            p.WaitForExit();          // 保证异步输出读完
            string tail = (sbErr.Length > 0 ? sbErr.ToString() : sbOut.ToString()).Trim();
            if (tail.Length > 200) tail = tail.Substring(tail.Length - 200);
            switch (p.ExitCode)
            {
                case 0:
                    if (!File.Exists(dst)) return "OK(无输出文件!退化为原图)";
                    return "OK " + new FileInfo(dst).Length + "B";
                case 10: try { if (File.Exists(dst)) File.Delete(dst); } catch { } return "DROP";
                case 20: return "KEEP";
                default: return "FAIL exit=" + p.ExitCode + " " + tail.Replace("\r", " ").Replace("\n", " | ");
            }
        }
    }

    // ---------- ② http：multipart 上传 → JSON(base64 图) ----------
    static string DoHttp(string src, string dst, int page)
    {
        string boundary = "----scandtool" + Guid.NewGuid().ToString("N");
        byte[] file = File.ReadAllBytes(src);
        string name = Path.GetFileName(src);
        var ms = new MemoryStream();
        Action<string> w = s => { var b = Encoding.UTF8.GetBytes(s); ms.Write(b, 0, b.Length); };
        w("--" + boundary + "\r\n");
        w("Content-Disposition: form-data; name=\"file\"; filename=\"" + name + "\"\r\n");
        w("Content-Type: image/jpeg\r\n\r\n");
        ms.Write(file, 0, file.Length);
        w("\r\n--" + boundary + "--\r\n");
        byte[] body = ms.ToArray();

        string url = Url + (Url.Contains("?") ? "&" : "?") + "vol=" + Uri.EscapeDataString(Vol) + "&page=" + page;
        var req = (HttpWebRequest)WebRequest.Create(url);
        req.Method = "POST";
        req.ContentType = "multipart/form-data; boundary=" + boundary;
        req.ContentLength = body.Length;
        req.Timeout = Timeout;
        req.ReadWriteTimeout = Timeout;
        req.Proxy = null;
        req.KeepAlive = true;
        using (var s = req.GetRequestStream()) s.Write(body, 0, body.Length);
        string json;
        using (var resp = (HttpWebResponse)req.GetResponse())
        using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            json = sr.ReadToEnd();

        if (json.IndexOf("\"ok\": false", StringComparison.Ordinal) >= 0)
            return "FAIL 服务报错 " + Excerpt(json, 160);
        string b64 = JsonString(json, "image_b64");
        if (string.IsNullOrEmpty(b64)) return "OK(仅 JSON，无图)";
        File.WriteAllBytes(dst, Convert.FromBase64String(b64));
        return "OK " + new FileInfo(dst).Length + "B (" + JsonNumber(json, "total_ms") + "ms 服务侧)";
    }

    static string Excerpt(string s, int n) { return s.Length <= n ? s : s.Substring(0, n) + "…"; }

    // 极简 JSON 取值：不引第三方库，够用就好（ScandTool 里同样不引）
    static string JsonString(string json, string key)
    {
        int i = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
        if (i < 0) return null;
        int q = json.IndexOf('"', json.IndexOf(':', i) + 1);
        if (q < 0) return null;
        int e = json.IndexOf('"', q + 1);
        if (e < 0) return null;
        return json.Substring(q + 1, e - q - 1);
    }

    static long JsonNumber(string json, string key)
    {
        int i = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
        if (i < 0) return 0;
        int c = json.IndexOf(':', i);
        int end = c + 1;
        while (end < json.Length && char.IsWhiteSpace(json[end])) end++;
        int start = end;
        while (end < json.Length && (char.IsDigit(json[end]) || json[end] == '-' || json[end] == '.')) end++;
        long v;
        long.TryParse(json.Substring(start, end - start), out v);
        return v;
    }
}
