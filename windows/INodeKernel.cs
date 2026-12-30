using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace VPNSwitcher;

public class INodeSceneInfo
{
    public string SceneName { get; set; } = "";
    public string CoName { get; set; } = "";
    public string UserName { get; set; } = "";
    public string EncPassword { get; set; } = "";
    public string Gateway { get; set; } = "";
    public string CoIdent { get; set; } = "";
    public string ConfigPath { get; set; } = "";
}

internal class RunnerResponse
{
    public string Stdout { get; set; } = "";
    public string Rini { get; set; } = "";
    public string FailReason { get; set; } = "";
}

public static class INodeKernel
{
    private static readonly object _cmdLock = new();
    private static readonly string _stateDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VPNSwitcher");
    private static string StateFile => Path.Combine(_stateDir, "inode-state.json");

    public static string BundledDir => KernelSetup.BundledINodeDir;

    public static string ResolveINodeDir()
    {
        // 1) 已安装且在运行的 INODE_SVR_SERVICE 对应目录优先（保证 Data 与后台 iNodeCmn 一致）
        string svcExe = KernelSetup.GetExePathFromBinPath(KernelSetup.GetServiceBinPath(KernelSetup.INodeServiceName));
        if (!string.IsNullOrEmpty(svcExe) && File.Exists(svcExe))
        {
            string dir = Path.GetDirectoryName(svcExe) ?? "";
            if (File.Exists(Path.Combine(dir, "inode_utility.dll"))) return dir;
        }
        // 2) 随包内置内核
        if (KernelSetup.HasBundledINode) return BundledDir;

        string[] official =
        {
            @"C:\Program Files (x86)\iNode\iNode Client",
            @"C:\Program Files\iNode\iNode Client"
        };
        foreach (string c in official)
            if (File.Exists(Path.Combine(c, "inode_utility.dll"))) return c;
        return "";
    }

    private static string GetTag(string xml, string tag)
    {
        var m = Regex.Match(xml, "<" + tag + @">\s*([\s\S]*?)\s*</" + tag + ">");
        if (!m.Success) return "";
        string s = m.Groups[1].Value;
        try { return System.Net.WebUtility.HtmlDecode(s) ?? s; } catch { return s; }
    }

    public static List<INodeSceneInfo> ListScenes(string inoDir = "")
    {
        if (string.IsNullOrEmpty(inoDir)) inoDir = ResolveINodeDir();
        var result = new List<INodeSceneInfo>();
        if (string.IsNullOrEmpty(inoDir)) return result;

        string dataDir = Path.Combine(inoDir, "Data");
        string cfgDir = Path.Combine(dataDir, "7000");
        if (!Directory.Exists(cfgDir)) return result;

        // coIdent -> scene info
        var byId = new Dictionary<string, INodeSceneInfo>(StringComparer.Ordinal);
        foreach (string f in Directory.GetFiles(cfgDir, "*cfg.xml"))
        {
            try
            {
                string t = File.ReadAllText(f, Encoding.UTF8);
                string id = GetTag(t, "coIdent");
                if (string.IsNullOrEmpty(id)) continue;
                string port = GetTag(t, "remotePort");
                string host = GetTag(t, "strRemoteIP");
                if (string.IsNullOrEmpty(host)) host = GetTag(t, "strRemoteHost");
                var info = new INodeSceneInfo
                {
                    CoIdent = id,
                    CoName = GetTag(t, "coName"),
                    UserName = GetTag(t, "userName"),
                    EncPassword = GetTag(t, "userPwd"),
                    Gateway = string.IsNullOrEmpty(host) ? "" : (string.IsNullOrEmpty(port) ? host : host + ":" + port),
                    ConfigPath = f
                };
                byId[id] = info;
            }
            catch { }
        }

        string locPath = Path.Combine(dataDir, "locations.xml");
        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        if (File.Exists(locPath))
        {
            try
            {
                var doc = XDocument.Parse(File.ReadAllText(locPath, Encoding.UTF8));
                foreach (var loc in doc.Root.Elements("location"))
                {
                    string name = loc.Element("name")?.Value?.Trim() ?? "";
                    if (string.IsNullOrEmpty(name)) continue;
                    var ids = loc.Descendants("connection").Select(x => (x.Value ?? "").Trim()).Where(x => x.Length > 0).ToList();
                    INodeSceneInfo match = null;
                    foreach (string id in ids)
                    {
                        if (byId.TryGetValue(id, out var info)) { match = info; break; }
                    }
                    if (match == null) match = byId.Values.FirstOrDefault(v => string.Equals(v.CoName, name, StringComparison.OrdinalIgnoreCase));
                    if (match != null)
                    {
                        usedIds.Add(match.CoIdent);
                        result.Add(new INodeSceneInfo
                        {
                            SceneName = name,
                            CoName = string.IsNullOrEmpty(match.CoName) ? name : match.CoName,
                            UserName = match.UserName,
                            EncPassword = match.EncPassword,
                            Gateway = match.Gateway,
                            CoIdent = match.CoIdent,
                            ConfigPath = match.ConfigPath
                        });
                    }
                }
            }
            catch { }
        }

        foreach (var kv in byId)
        {
            if (usedIds.Contains(kv.Key)) continue;
            var v = kv.Value;
            result.Add(new INodeSceneInfo
            {
                SceneName = string.IsNullOrEmpty(v.CoName) ? v.CoIdent : v.CoName,
                CoName = v.CoName,
                UserName = v.UserName,
                EncPassword = v.EncPassword,
                Gateway = v.Gateway,
                CoIdent = v.CoIdent,
                ConfigPath = v.ConfigPath
            });
        }
        return result;
    }

    private static string DecryptPassword(string inoDir, string encPwd)
    {
        string helper = Path.Combine(AppContext.BaseDirectory, "INodeCrypto32.exe");
        if (!File.Exists(helper)) throw new FileNotFoundException("缺少 INodeCrypto32.exe（请使用完整 zip 包解压运行）");
        var psi = new ProcessStartInfo(helper, $"\"{inoDir}\" dec")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8
        };
        psi.Environment["PATH"] = inoDir + ";" + psi.Environment["PATH"];
        using var p = Process.Start(psi);
        if (p == null) throw new InvalidOperationException("无法启动密码解密组件");
        p.StandardInput.Write(encPwd);
        p.StandardInput.Close();
        string outp = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit(15000);
        if (p.ExitCode != 0 || !outp.StartsWith("DEC:", StringComparison.Ordinal))
            throw new InvalidOperationException("iNode 厂家库解密密码失败：" + outp);
        return outp.Substring(4);
    }

    public static (bool ok, string msg) EnsureINodeReady(Action<string> log = null)
    {
        var r = KernelSetup.EnsureReady("inode", log);
        if (!r.ok) return r;
        string dir = ResolveINodeDir();
        if (string.IsNullOrEmpty(dir) || !File.Exists(Path.Combine(dir, "iNodeCmd.exe")))
            return (false, "未找到 iNode 内核运行目录（iNodeCmd.exe 不存在）");
        return (true, dir);
    }

    private static DateTime _lastDisconnectDone = DateTime.MinValue;

    private static RunnerResponse InvokeINodeCmd(string inoDir, List<string> args, int timeoutMs, bool watchOnline = false)
    {
        lock (_cmdLock)
        {
            string runnerDir = KernelSetup.DefaultRunnerDir;
            string qDir = Path.Combine(runnerDir, "queue");
            string outDir = Path.Combine(runnerDir, "out");
            Directory.CreateDirectory(qDir);
            Directory.CreateDirectory(outDir);

            string jobPs1 = Path.Combine(runnerDir, "job.ps1");
            if (!File.Exists(jobPs1)) KernelSetup.WriteRunnerScript(runnerDir);

            string guid = Guid.NewGuid().ToString("N");
            string outFile = Path.Combine(outDir, guid + ".json");
            string reqFile = Path.Combine(qDir, guid + ".json");
            string payload = JsonSerializer.Serialize(new { inoDir, outFile, args });

            try
            {
                if (!KernelSetup.TaskRunnerValid(KernelSetup.INodeTaskName, Path.Combine(runnerDir, "job.ps1")))
                    return new RunnerResponse { Stdout = "ERR: iNode 后台执行计划任务未就绪，请先在托盘菜单执行一次「安装/修复内核服务与驱动」" };

                File.WriteAllText(reqFile, payload, new UTF8Encoding(false));

                // 触发一次计划任务
                KernelSetup.RunTool("schtasks.exe", new[] { "/Run", "/TN", KernelSetup.INodeTaskName }, 10000, out int rc);
                if (rc != 0)
                {
                    return new RunnerResponse { Stdout = "ERR: 计划任务未运行（schtasks 退出码 " + rc + "，请先在托盘菜单执行一次“安装/修复内核服务”）" };
                }

                var sw = Stopwatch.StartNew();
                long lastKick = sw.ElapsedMilliseconds;
                while (sw.ElapsedMilliseconds < timeoutMs)
                {
                    // 若检测到虚拟网卡已拿到隧道 IP，立即视为上线成功（厂家命令返回可能滞后几十秒）
                    if (watchOnline && UniVpnManager.GetINodeStatus().connected)
                    {
                        Thread.Sleep(2000);
                        return new RunnerResponse { Stdout = "Success: iNode virtual NIC online" };
                    }
                    if (File.Exists(outFile))
                    {
                        Thread.Sleep(150);
                        string json = File.ReadAllText(outFile, Encoding.UTF8).TrimStart('\uFEFF');
                        try
                        {
                            using var doc = JsonDocument.Parse(json);
                            string Get(string k) => doc.RootElement.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                            return new RunnerResponse { Stdout = Get("stdout"), Rini = Get("rini"), FailReason = Get("failReason") };
                        }
                        catch (JsonException)
                        {
                            Thread.Sleep(300);
                        }
                    }
                    // 若请求仍未被消费且距上次触发超过 4 秒，补触发一次
                    if (sw.ElapsedMilliseconds - lastKick > 4000 && File.Exists(reqFile))
                    {
                        KernelSetup.RunTool("schtasks.exe", new[] { "/Run", "/TN", KernelSetup.INodeTaskName }, 10000, out _);
                        lastKick = sw.ElapsedMilliseconds;
                    }
                    Thread.Sleep(250);
                }
                return new RunnerResponse { Stdout = "ERR: 等待 iNode 后台响应超时" };
            }
            finally
            {
                try { if (File.Exists(outFile)) File.Delete(outFile); } catch { }
                try { if (File.Exists(reqFile)) File.Delete(reqFile); } catch { }
            }
        }
    }

    private static string IniGet(string ini, string key)
    {
        var m = Regex.Match(ini, "(?m)^" + Regex.Escape(key) + @"\s*=\s*(.*)\r?$");
        return m.Success ? m.Groups[1].Value.Trim() : "";
    }

    public static string GetLastScene()
    {
        try
        {
            if (File.Exists(StateFile))
            {
                using var d = JsonDocument.Parse(File.ReadAllText(StateFile, Encoding.UTF8));
                return d.RootElement.GetProperty("LastScene").GetString() ?? "";
            }
        }
        catch { }
        return "";
    }

    private static void SaveLastScene(string scene)
    {
        try
        {
            Directory.CreateDirectory(_stateDir);
            File.WriteAllText(StateFile, JsonSerializer.Serialize(new { LastScene = scene }), new UTF8Encoding(false));
        }
        catch { }
    }

    public static string Connect(string selector, Action<string> log)
    {
        selector = (selector ?? "").Trim();
        log = log ?? (_ => { });

        var ready = EnsureINodeReady(log);
        if (!ready.ok) return ready.msg;
        string inoDir = ready.msg;

        var scenes = ListScenes(inoDir);
        if (scenes.Count == 0)
            return "iNode 本地还没有可用场景。请点击菜单「新增 iNode 场景…」添加后再连接。";

        INodeSceneInfo target = scenes.FirstOrDefault(s => string.Equals(s.SceneName, selector, StringComparison.OrdinalIgnoreCase))
            ?? scenes.FirstOrDefault(s => string.Equals(s.CoName, selector, StringComparison.OrdinalIgnoreCase))
            ?? scenes.FirstOrDefault(s => s.CoIdent == selector);
        if (target == null)
            return $"未找到 iNode 场景「{selector}」。当前可用场景：" + string.Join("、", scenes.Select(s => s.SceneName));

        try
        {
            // 若刚执行过断开，给厂家守护进程清理路由的时间，避免查询连接信息 IPC 超时误报 C1008
            double sinceDisc = (DateTime.Now - _lastDisconnectDone).TotalSeconds;
            if (sinceDisc < 12)
            {
                log($"[iNode] 上次断开的路由清理收尾中，等待 {Math.Ceiling(12 - sinceDisc)} 秒后再发起连接…");
                Thread.Sleep(TimeSpan.FromSeconds(Math.Ceiling(12 - sinceDisc)));
            }

            log($"[iNode] 正在准备连接场景「{target.SceneName}」…");
            // 若已有 iNode 在线会话，先下线
            if (UniVpnManager.GetINodeStatus().connected)
            {
                log("[iNode] 当前已有 iNode 连接，先断开旧连接…");
                DisconnectInternal(inoDir, scenes, null, log);
                Thread.Sleep(8000);
            }

            string pwdPlain = DecryptPassword(inoDir, target.EncPassword);
            string b64 = Convert.ToBase64String(Encoding.GetEncoding(936).GetBytes(pwdPlain));
            if (string.IsNullOrWhiteSpace(target.UserName))
                return $"场景「{target.SceneName}」配置里用户名为空，请删除后重新新增。";

            var args = new List<string> { "-s", target.SceneName, "-u", target.UserName, "-p", b64 };
            if (!string.IsNullOrWhiteSpace(target.CoName)) { args.Add("-c"); args.Add(target.CoName); }

            log($"[iNode] 无界面内核请求认证（网关 {target.Gateway}，无需打开官方界面）…");
            var resp = InvokeINodeCmd(inoDir, args, 150000, watchOnline: true);

            // 本地已确认场景与连接配置存在，若后台仍回 C1008（多为刚断开后守护进程忙/IPC 超时），自动重试一次
            if (!UniVpnManager.GetINodeStatus().connected &&
                (resp.Stdout.Contains("C1008", StringComparison.OrdinalIgnoreCase) || IniGet(resp.Rini, "ErrMsg").Contains("C1008")))
            {
                log("[iNode] 厂家后台连接查询忙（C1008），8 秒后自动重试一次…");
                Thread.Sleep(8000);
                resp = InvokeINodeCmd(inoDir, args, 150000, watchOnline: true);
            }

            string authResult = IniGet(resp.Rini, "AuthResult");
            string errMsg = IniGet(resp.Rini, "ErrMsg");
            string resultMsg = IniGet(resp.Rini, "resultMsg");
            bool explicitOk = resp.Stdout.Contains("Success:", StringComparison.OrdinalIgnoreCase) ||
                              authResult.Equals("success", StringComparison.OrdinalIgnoreCase);

            bool explicitFail = resp.Stdout.Contains("Fail:", StringComparison.OrdinalIgnoreCase) ||
                                authResult.Equals("failure", StringComparison.OrdinalIgnoreCase);
            bool onlineNow = explicitOk || (!explicitFail && UniVpnManager.GetINodeStatus().connected) || (!explicitFail && string.IsNullOrEmpty(resp.Stdout) && WaitINodeOnline(8000));
            if (onlineNow)
            {
                SaveLastScene(target.SceneName);
                string ipDesc = UniVpnManager.GetINodeStatus().desc;
                return $"已连接 iNode 场景「{target.SceneName}」（{ipDesc}）";
            }

            string reason = !string.IsNullOrEmpty(errMsg) ? errMsg
                : !string.IsNullOrEmpty(resp.FailReason) ? resp.FailReason
                : !string.IsNullOrEmpty(resultMsg) ? resultMsg
                : ExtractBracketMsg(resp.Stdout);
            if (string.IsNullOrEmpty(reason)) reason = string.IsNullOrWhiteSpace(resp.Stdout) ? "内核未返回成功状态" : resp.Stdout;
            return $"iNode 场景「{target.SceneName}」未上线：{reason}";
        }
        catch (Exception ex)
        {
            return "iNode 连接异常：" + ex.Message;
        }
    }

    private static string ExtractBracketMsg(string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout)) return "";
        var m = Regex.Match(stdout, @"Fail:\s*\[0\]\[(.*)\]");
        if (m.Success) return m.Groups[1].Value.Trim();
        return stdout.Length > 200 ? stdout.Substring(0, 200) : stdout;
    }

    private static bool WaitINodeOnline(int maxMs)
    {
        int waited = 0;
        while (waited < maxMs)
        {
            if (UniVpnManager.GetINodeStatus().connected) return true;
            Thread.Sleep(1000);
            waited += 1000;
        }
        return false;
    }

    private static bool DisconnectInternal(string inoDir, List<INodeSceneInfo> scenes, string preferredScene, Action<string> log)
    {
        string targetName = preferredScene ?? GetLastScene();
        INodeSceneInfo s = null;
        if (!string.IsNullOrEmpty(targetName))
            s = scenes.FirstOrDefault(x => string.Equals(x.SceneName, targetName, StringComparison.OrdinalIgnoreCase));
        s ??= scenes.FirstOrDefault();

        var args = new List<string> { "-o", "1" };
        if (s != null)
        {
            args.Add("-s"); args.Add(s.SceneName);
            if (!string.IsNullOrEmpty(s.CoName)) { args.Add("-c"); args.Add(s.CoName); }
        }

        log("[iNode] 正在下发无界面断开指令…");
        var resp = InvokeINodeCmd(inoDir, args, 45000);
        string authResult = IniGet(resp.Rini, "AuthResult");
        bool ok = resp.Stdout.Contains("Success:", StringComparison.OrdinalIgnoreCase) ||
                  authResult.Equals("success", StringComparison.OrdinalIgnoreCase);

        // 等待虚拟网卡 IP 消失，再留 3 秒缓冲给后台清理路由
        bool gone = !UniVpnManager.GetINodeStatus().connected;
        for (int i = 0; i < 15 && !gone; i++)
        {
            Thread.Sleep(1000);
            gone = !UniVpnManager.GetINodeStatus().connected;
        }
        _lastDisconnectDone = DateTime.Now;
        Thread.Sleep(3000);
        return gone || ok;
    }

    public static string Disconnect(Action<string> log = null)
    {
        log = log ?? (_ => { });
        try
        {
            if (!UniVpnManager.GetINodeStatus().connected)
            {
                // 即使网卡当前无 IP，也尝试发送一次下线以清理可能的半连接状态（若有场景）
            }
            var scenes = ListScenes();
            if (scenes.Count == 0) return "iNode 当前未连接。";

            string dir = ResolveINodeDir();
            bool ok = DisconnectInternal(dir, scenes, null, log);
            string desc = UniVpnManager.GetINodeStatus().desc;
            return ok || !UniVpnManager.GetINodeStatus().connected
                ? "已断开 iNode（" + desc + "）"
                : "已发送 iNode 断开请求，请稍后查看状态（当前：" + desc + "）";
        }
        catch (Exception ex)
        {
            return "iNode 断开异常：" + ex.Message;
        }
    }
}
