using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml;

namespace VPNSwitcher;

public class AddConnectionRequest
{
    public string Kind { get; set; } = "uni"; // "uni" or "inode"
    public string Name { get; set; } = "";
    public string Gateway { get; set; } = "";
    public string User { get; set; } = "";
    public string Password { get; set; } = "";
}

public class AddConnectionResult
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
}

public static class GatewayParser
{
    public static bool TryParse(string raw, int defaultPort, out string host, out int port)
    {
        host = ""; port = defaultPort;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim();
        string lower = s.ToLowerInvariant();
        foreach (string pfx in new[] { "https://", "http://", "sslvpn://", "vpn://" })
        {
            if (lower.StartsWith(pfx)) { s = s.Substring(pfx.Length); break; }
        }
        int slash = s.IndexOf('/');
        if (slash >= 0) s = s.Substring(0, slash);
        if (s.StartsWith("["))
        {
            int cb = s.IndexOf(']');
            if (cb < 0) return false;
            host = s.Substring(1, cb - 1);
            string rest = s.Substring(cb + 1);
            if (rest.StartsWith(":") && int.TryParse(rest.Substring(1), out int p6) && p6 >= 1 && p6 <= 65535) port = p6;
        }
        else if (s.Count(c => c == ':') == 1)
        {
            string[] parts = s.Split(':');
            host = parts[0].Trim();
            if (!int.TryParse(parts[1].Trim(), out port) || port < 1 || port > 65535) return false;
        }
        else
        {
            host = s.Trim();
        }
        if (string.IsNullOrWhiteSpace(host)) return false;
        if (host.IndexOfAny(new[] { ' ', '\t', '\r', '\n', '=', '<', '>' }) >= 0) return false;
        return true;
    }

    public static uint RemoteIPv4Le(string host)
    {
        if (IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] b = ip.GetAddressBytes();
            return (uint)(b[0] | (b[1] << 8) | (b[2] << 16) | (b[3] << 24));
        }
        try
        {
            var a = Dns.GetHostAddresses(host).FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork);
            if (a != null)
            {
                byte[] b = a.GetAddressBytes();
                return (uint)(b[0] | (b[1] << 8) | (b[2] << 16) | (b[3] << 24));
            }
        }
        catch { }
        return 0;
    }
}

public static class INodeConnectionAdder
{
    public static string FindINodeDir()
    {
        string dir = INodeKernel.ResolveINodeDir();
        if (!string.IsNullOrEmpty(dir) && File.Exists(Path.Combine(dir, "Data", "locations.xml")))
            return dir;
        return "";
    }

    private static bool IsAdmin()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    private static string EncryptPassword(string inoDir, string password)
    {
        string helper = Path.Combine(AppContext.BaseDirectory, "INodeCrypto32.exe");
        if (!File.Exists(helper)) throw new FileNotFoundException("缺少 32 位加密组件 INodeCrypto32.exe（请使用完整 zip 包解压运行）");

        var psi = new ProcessStartInfo(helper, $"\"{inoDir}\"")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
        };
        psi.Environment["PATH"] = inoDir + ";" + psi.Environment["PATH"];
        using var p = Process.Start(psi);
        if (p == null) throw new InvalidOperationException("无法启动加密组件");
        p.StandardInput.Write(password);
        p.StandardInput.Close();
        string outp = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit(15000);
        if (p.ExitCode != 0 || !outp.StartsWith("ENC:", StringComparison.Ordinal))
            throw new InvalidOperationException("iNode 厂家库加密密码失败：" + outp);
        return outp.Substring(4).Trim();
    }

    /// <summary>外部入口：可先非提权校验并加密，再按需触发 UAC 提权写入 Program Files</summary>
    public static (bool ok, string msg) Add(string name, string gateway, string user, string password)
    {
        try
        {
            string inoDir = FindINodeDir();
            if (string.IsNullOrEmpty(inoDir) || !KernelSetup.ServiceExists(KernelSetup.INodeServiceName) || !KernelSetup.TaskRunnerValid(KernelSetup.INodeTaskName, Path.Combine(KernelSetup.DefaultRunnerDir, "job.ps1")))
            {
                var r = INodeKernel.EnsureINodeReady();
                if (!r.ok) return (false, r.msg);
                inoDir = r.msg;
            }
            if (!File.Exists(Path.Combine(inoDir, "Data", "locations.xml")))
            {
                KernelSetup.EnsureMainCfgPaths(inoDir);
            }
            string cleanName = (name ?? "").Trim();
            if (string.IsNullOrEmpty(cleanName) || cleanName.Length > 40 || cleanName.IndexOfAny(new[] { '<', '>', '\n', '\r' }) >= 0)
                return (false, "场景名称不能为空，且不能包含 < > 或换行");
            if (!GatewayParser.TryParse(gateway, 10444, out string host, out int port))
                return (false, "网关地址格式不正确（示例：1.2.3.4:10444）");
            string cleanUser = (user ?? "").Trim();
            if (string.IsNullOrEmpty(cleanUser) || cleanUser.Length > 100) return (false, "用户名不能为空");
            if (string.IsNullOrEmpty(password) || Encoding.UTF8.GetByteCount(password) >= 120 || password.Contains('\n') || password.Contains('\r'))
                return (false, "密码不能为空、不超过 120 字节且不能含换行");

            string locPath = Path.Combine(inoDir, "Data", "locations.xml");
            string locXml = File.ReadAllText(locPath, Encoding.UTF8);
            if (Regex.IsMatch(locXml, $"<name>\\s*{Regex.Escape(System.Security.SecurityElement.Escape(cleanName))}\\s*</name>"))
                return (false, $"已存在同名 iNode 场景：{cleanName}");

            // 先在普通权限下用厂家 DLL 加密密码并自校验，拿到密文后再提权写文件（临时文件不含明文密码）
            string encPwd = EncryptPassword(inoDir, password);
            var req = new AddConnectionRequest { Name = cleanName, Gateway = host + ":" + port, User = cleanUser, Password = encPwd };
            string work = Path.Combine(Path.GetTempPath(), "vpnsw_inode_" + Guid.NewGuid().ToString("N"));
            string reqPath = work + ".json";
            string resPath = work + ".result.json";
            File.WriteAllText(reqPath, JsonSerializer.Serialize(new { inoDir, req }), new UTF8Encoding(false));

            try
            {
                if (IsAdmin())
                {
                    string msg = PerformElevatedWrite(reqPath);
                    bool ok = msg.StartsWith("OK:", StringComparison.Ordinal);
                    return (ok, ok ? msg.Substring(3) : msg);
                }

                var psi = new ProcessStartInfo(Environment.ProcessPath, $"--elevated-add-inode \"{reqPath}\" \"{resPath}\"")
                {
                    Verb = "runas",
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    WorkingDirectory = AppContext.BaseDirectory
                };
                using var p = Process.Start(psi);
                if (p == null) return (false, "无法启动提权写入进程");
                if (!p.WaitForExit(120000)) return (false, "提权写入超时（超过 120 秒未完成）");

                if (File.Exists(resPath))
                {
                    var r = JsonSerializer.Deserialize<AddConnectionResult>(File.ReadAllText(resPath, Encoding.UTF8));
                    return (r != null && r.Ok, r?.Message ?? "完成");
                }
                return (false, "提权写入未返回结果（可能 UAC 授权被取消）");
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return (false, "已取消管理员授权，未新增 iNode 场景");
            }
            finally
            {
                try { if (File.Exists(reqPath)) File.Delete(reqPath); } catch { }
                try { if (File.Exists(resPath)) File.Delete(resPath); } catch { }
            }
        }
        catch (Exception ex)
        {
            return (false, "新增 iNode 场景失败：" + ex.Message);
        }
    }

    private static void UpdateConnCfg(string dataDir, string newFileName)
    {
        string p = Path.Combine(dataDir, "conn_cfg.ini");
        string txt = File.Exists(p) ? File.ReadAllText(p, Encoding.Default) : "[7000]\r\nCfgSum=0\r\n[1100]\r\nCfgSum=0\r\n";
        if (txt.Contains(newFileName)) return;

        int mStart = txt.IndexOf("[7000]", StringComparison.Ordinal);
        int nextSection = mStart >= 0 ? txt.IndexOf("\n[", mStart + 6) : -1;
        string section = mStart >= 0 ? txt.Substring(mStart, (nextSection > 0 ? nextSection : txt.Length) - mStart) : "";

        var items = Regex.Matches(section, @"CfgItem\.\d+\s*=\s*([^\r\n]+)")
            .Cast<Match>().Select(m => m.Groups[1].Value.Trim()).ToList();
        if (!items.Contains(newFileName)) items.Add(newFileName);

        var sb = new StringBuilder();
        sb.Append("[7000]\r\nCfgSum=" + items.Count + "\r\n");
        for (int i = 0; i < items.Count; i++) sb.Append($"CfgItem.{i}={items[i]}\r\n");

        if (mStart >= 0)
        {
            string tail = nextSection > 0 ? txt.Substring(nextSection + 1) : "";
            txt = txt.Substring(0, mStart) + sb.ToString() + (tail.Length > 0 ? (tail.StartsWith("[") ? "" : "\r\n") + tail : "");
        }
        else txt = sb.ToString() + "\r\n" + txt.TrimStart('\r', '\n');

        File.WriteAllText(p, txt, Encoding.GetEncoding(936));
    }

    /// <summary>在提权子进程中执行，返回 OK: 或 ERR: 文本；同时由调用方包装为结果 JSON</summary>
    public static string PerformElevatedWrite(string reqPath)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(reqPath, Encoding.UTF8));
            string inoDir = doc.RootElement.GetProperty("inoDir").GetString()!;
            var req = JsonSerializer.Deserialize<AddConnectionRequest>(doc.RootElement.GetProperty("req").GetRawText())!;
            string cleanName = req.Name.Trim();
            string cleanUser = req.User;
            string encPwd = req.Password;
            string[] gp = req.Gateway.Split(':');
            string host = gp[0];
            int port = int.Parse(gp[1]);

            string dataDir = Path.Combine(inoDir, "Data");
            string cfgDir = Path.Combine(dataDir, "7000");
            Directory.CreateDirectory(cfgDir);
            string locPath = Path.Combine(dataDir, "locations.xml");
            if (!File.Exists(locPath))
                File.WriteAllText(locPath, "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\r\n<locations>\r\n  <currlocation></currlocation>\r\n</locations>\r\n", new UTF8Encoding(false));
            string origLoc = File.ReadAllText(locPath, Encoding.UTF8);

            // 分配 cfg 文件序号（1cfg.xml、2cfg.xml…）与 coIdent（7003…）
            int maxFileIdx = 0;
            var usedCoIds = new List<int>();
            foreach (string f in Directory.GetFiles(cfgDir, "*cfg.xml"))
            {
                var m = Regex.Match(Path.GetFileName(f), @"^(\d+)cfg\.xml$");
                if (m.Success) maxFileIdx = Math.Max(maxFileIdx, int.Parse(m.Groups[1].Value));
                string t = File.ReadAllText(f, Encoding.UTF8);
                var cm = Regex.Match(t, @"<coIdent>(\d+)</coIdent>");
                if (cm.Success) usedCoIds.Add(int.Parse(cm.Groups[1].Value));
            }
            int newIdx = maxFileIdx + 1;
            int coIdent = Math.Max(7000, usedCoIds.Count > 0 ? usedCoIds.Max() : 7000) + 1;
            string cfgPath = Path.Combine(cfgDir, newIdx + "cfg.xml");
            if (File.Exists(cfgPath)) return "ERR: 场景配置文件已存在：" + cfgPath;

            uint remoteIp = GatewayParser.RemoteIPv4Le(host);
            bool isIp = IPAddress.TryParse(host, out _);
            string strHost = isIp ? "" : host;
            string xmlEsc(string s) => System.Security.SecurityElement.Escape(s) ?? "";

            // 复用现有 1cfg.xml 的 tlsCfg 段，保持官方默认证书占位结构
            string tlsBlock =
                "<tlsCfg><certIssuer>AAAAAAAAAAAAAAAAAAAAAA==</certIssuer>" +
                "<certHash>AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA==</certHash>" +
                "<certSubject>AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA==</certSubject>" +
                "<certHighTime>0</certHighTime><certLowTime>0</certLowTime><certNotBeforeHighTime>0</certNotBeforeHighTime><certNotBeforeLowTime>0</certNotBeforeLowTime></tlsCfg>";
            foreach (string f in Directory.GetFiles(cfgDir, "*cfg.xml"))
            {
                string t = File.ReadAllText(f, Encoding.UTF8);
                var tm = Regex.Match(t, @"<tlsCfg>[\s\S]*?</tlsCfg>");
                if (tm.Success) { tlsBlock = tm.Value; break; }
            }

            string ts = DateTime.Now.ToString("yyyy-M-d H:mm:ss");
            string cfgXml = string.Join("\n", new[]
            {
                "<?xml version=\"1.0\" encoding=\"utf-8\" ?>",
                "<msg>",
                "    <content>",
                "        <proto>7000</proto>",
                $"        <coName>{xmlEsc(cleanName)}</coName>",
                "        <coNameEn></coNameEn>",
                $"        <userName>{xmlEsc(cleanUser)}</userName>",
                $"        <userPwd>{encPwd}</userPwd>",
                "        <savePwdLocally>false</savePwdLocally>",
                "        <saveUser>true</saveUser>",
                "        <savePwd>true</savePwd>",
                $"        <coIdent>{coIdent}</coIdent>",
                "        <coType>10</coType>",
                "        <usedTime>0</usedTime>",
                $"        <createTime>{ts}</createTime>",
                "        <popLogWnd>true</popLogWnd>",
                "        <userIdType>0</userIdType>",
                "        <dealArpTable>false</dealArpTable>",
                "        <autoConnByScreniao>0</autoConnByScreniao>",
                "        <ipProType>0</ipProType>",
                "        <autoRun>0</autoRun>",
                "        <reConn>0</reConn>",
                "        <isMachine>0</isMachine>",
                "        <isDynamicPwd>0</isDynamicPwd>",
                "        <msgAuth>0</msgAuth>",
                "        <simAuth>0</simAuth>",
                "        <proItem>",
                "            <version>1</version>",
                "            <reauthTimes>3</reauthTimes>",
                "            <reauthInterval>5</reauthInterval>",
                "            <authType>0</authType>",
                "            <authName>RADIUS</authName>",
                "            <verifyCodeState>0</verifyCodeState>",
                $"            <remoteIP>{remoteIp}</remoteIP>",
                $"            <remotePort>{port}</remotePort>",
                "            <domainId>-1</domainId>",
                "            <domainName></domainName>",
                "            <authMode>0</authMode>",
                $"            <strRemoteHost>{xmlEsc(strHost)}</strRemoteHost>",
                $"            <strRemoteIP>{xmlEsc(host)}</strRemoteIP>",
                $"            <strRemotePort>{port}</strRemotePort>",
                "            " + tlsBlock,
                "        </proItem>",
                "    </content>",
                "</msg>",
                ""
            });

            string locEntry = string.Join("\n", new[]
            {
                "  <location>",
                $"    <name>{xmlEsc(cleanName)}</name>",
                "    <nameEn></nameEn>",
                "    <desciption></desciption>",
                "    <connections>",
                $"        <connection>{coIdent}</connection>",
                "    </connections>",
                "  </location>",
                "</locations>"
            });

            int idx = origLoc.LastIndexOf("</locations>", StringComparison.Ordinal);
            if (idx < 0) return "ERR: locations.xml 格式异常（缺少 </locations>）";
            string newLoc = origLoc.Substring(0, idx) + locEntry;
            newLoc = Regex.Replace(newLoc, @"<currlocation>[\s\S]*?</currlocation>", "<currlocation>" + xmlEsc(cleanName) + "</currlocation>");

            try
            {
                File.WriteAllText(cfgPath, cfgXml, new UTF8Encoding(false));
                File.WriteAllText(locPath, newLoc, new UTF8Encoding(false));
                UpdateConnCfg(dataDir, newIdx + "cfg.xml");
            }
            catch
            {
                try { if (File.Exists(cfgPath)) File.Delete(cfgPath); } catch { }
                try { File.WriteAllText(locPath, origLoc, new UTF8Encoding(false)); } catch { }
                throw;
            }

            // 自校验读取
            string verify = File.ReadAllText(locPath, Encoding.UTF8);
            if (!verify.Contains("<connection>" + coIdent + "</connection>"))
                return "ERR: 写入后未在 locations.xml 中读到新场景";

            // iNode 未连接时重启后台内核服务以立即加载新场景（不影响 UniVPN）
            try
            {
                if (!UniVpnManager.GetINodeStatus().connected && KernelSetup.ServiceExists(KernelSetup.INodeServiceName))
                {
                    KernelSetup.RunTool("sc.exe", new[] { "stop", KernelSetup.INodeServiceName }, 15000, out _);
                    Thread.Sleep(3500);
                    KernelSetup.RunTool("sc.exe", new[] { "start", KernelSetup.INodeServiceName }, 20000, out _);
                    for (int i = 0; i < 15 && System.Diagnostics.Process.GetProcessesByName("iNodeCmn").Length == 0; i++) Thread.Sleep(1000);
                }
            }
            catch { }

            string msg = $"已新增 iNode 场景「{cleanName}」（编号 {coIdent}，网关 {host}:{port}）。可直接在托盘菜单点击该场景无界面连接，无需打开官方 iNode 界面。";
            return "OK:" + msg;
        }
        catch (Exception ex)
        {
            return "ERR:" + ex.Message;
        }
    }
}
