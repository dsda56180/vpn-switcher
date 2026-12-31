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
    public bool EarlyOnline { get; set; }
}

public static class INodeKernel
{
    private static readonly object _cmdLock = new();
    private static readonly string _stateDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VPNSwitcher");
    private static string StateFile => Path.Combine(_stateDir, "inode-state.json");

    public static string BundledDir => KernelSetup.BundledINodeDir;

    private static string _cachedINodeDir = "";

    public static string ResolveINodeDir()
    {
        if (!string.IsNullOrEmpty(_cachedINodeDir) && Directory.Exists(_cachedINodeDir))
            return _cachedINodeDir;

        string resolved = ResolveINodeDirUncached();
        if (!string.IsNullOrEmpty(resolved)) _cachedINodeDir = resolved;
        return resolved;
    }

    private static string ResolveINodeDirUncached()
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

    private static DateTime _readyCacheTime = DateTime.MinValue;
    private static string _readyCacheDir = "";

    public static (bool ok, string msg) EnsureINodeReady(Action<string> log = null)
    {
        if (!string.IsNullOrEmpty(_readyCacheDir) &&
            (DateTime.Now - _readyCacheTime).TotalMinutes < 5 &&
            File.Exists(Path.Combine(_readyCacheDir, "iNodeCmd.exe")))
        {
            return (true, _readyCacheDir);
        }

        var r = KernelSetup.EnsureReady("inode", log);
        if (!r.ok) return r;
        string dir = ResolveINodeDir();
        if (string.IsNullOrEmpty(dir) || !File.Exists(Path.Combine(dir, "iNodeCmd.exe")))
            return (false, "未找到 iNode 内核运行目录（iNodeCmd.exe 不存在）");
        _readyCacheDir = dir;
        _readyCacheTime = DateTime.Now;
        return (true, dir);
    }

    private static DateTime _lastDisconnectDone = DateTime.MinValue;

    private static RunnerResponse InvokeINodeCmd(string inoDir, List<string> args, int timeoutMs, bool watchOnline = false)
    {
        lock (_cmdLock)
        {
            // 优先走常驻高权限命名管道代理（毫秒级派发，无需每次冷启动 PowerShell）
            var viaAgent = TryInvokeViaAgent(inoDir, args, timeoutMs, watchOnline);
            if (viaAgent != null) return viaAgent;

            // 回退：旧版 PowerShell 队列计划任务通道（兼容尚未升级任务环境）
            return InvokeINodeCmdLegacy(inoDir, args, timeoutMs, watchOnline);
        }
    }

    private static RunnerResponse TryInvokeViaAgent(string inoDir, List<string> args, int timeoutMs, bool watchOnline)
    {
        int cmdTimeout = watchOnline ? Math.Min(timeoutMs, 90000) : timeoutMs;
        var req = new AgentRequest
        {
            Action = "run",
            INodeDir = inoDir,
            Args = args.ToArray(),
            TimeoutMs = cmdTimeout,
            WatchOnline = watchOnline,
            MinLogTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
        };

        // 1) 代理已在运行：直连命名管道（800ms 内连不上说明未启动）
        try
        {
            var r = INodeAgent.SendRequest(req, 800, cmdTimeout + 20000);
            if (r != null)
                return new RunnerResponse { Stdout = r.Stdout ?? "", Rini = r.Rini ?? "", FailReason = r.FailReason ?? "", EarlyOnline = r.EarlyOnline };
        }
        catch (TimeoutException) { }
        catch (Exception) { }

        // 2) 代理未启动：尝试拉起一次计划任务并等待管道上线（最多 12 秒）
        if (INodeAgent.TryEnsureAgentRunning(12000))
        {
            try
            {
                var r = INodeAgent.SendRequest(req, 2000, cmdTimeout + 20000);
                if (r != null)
                    return new RunnerResponse { Stdout = r.Stdout ?? "", Rini = r.Rini ?? "", FailReason = r.FailReason ?? "", EarlyOnline = r.EarlyOnline };
            }
            catch { }
        }
        return null;
    }

    private static RunnerResponse InvokeINodeCmdLegacy(string inoDir, List<string> args, int timeoutMs, bool watchOnline = false)
    {
            string runnerDir = KernelSetup.DefaultRunnerDir;
            string qDir = Path.Combine(runnerDir, "queue");
            string outDir = Path.Combine(runnerDir, "out");
            Directory.CreateDirectory(qDir);
            Directory.CreateDirectory(outDir);

            // 清理超过 5 分钟未被消费的孤儿结果文件，避免残留堆积
            try
            {
                foreach (var stale in Directory.GetFiles(outDir, "*.json"))
                {
                    if ((DateTime.Now - File.GetLastWriteTime(stale)).TotalMinutes > 5)
                        try { File.Delete(stale); } catch { }
                }
            }
            catch { }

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
                long onlineSinceMs = -1;
                while (sw.ElapsedMilliseconds < timeoutMs)
                {
                    // 虚拟网卡拿到 IP 后，不要立刻返回丢下还在运行的 iNodeCmd（会产生孤儿结果文件并与下次调用重叠）；
                    // 继续等待命令行收尾，但最多额外等 25 秒即可判定上线。
                    if (watchOnline && UniVpnManager.GetINodeStatus().connected)
                    {
                        if (onlineSinceMs < 0) onlineSinceMs = sw.ElapsedMilliseconds;
                        if (sw.ElapsedMilliseconds - onlineSinceMs >= 25000)
                        {
                            return new RunnerResponse { Stdout = "Success: iNode virtual NIC online" };
                        }
                    }
                    else
                    {
                        onlineSinceMs = -1;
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
            // 若刚执行过断开，按后台状态驱动等待清理完成（最短 4 秒，替代原先固定 12 秒干等）
            double sinceDisc = (DateTime.Now - _lastDisconnectDone).TotalSeconds;
            if (sinceDisc < 12)
                WaitDaemonReadyForConnect(maxWaitMs: 8000, minSettleMs: 4000, log: log);

            log($"[iNode] 正在准备连接场景「{target.SceneName}」…");
            // 若已有 iNode 在线会话，先下线
            if (UniVpnManager.GetINodeStatus().connected)
            {
                log("[iNode] 当前已有 iNode 连接，先断开旧连接…");
                DisconnectInternal(inoDir, scenes, null, log);
                WaitDaemonReadyForConnect(maxWaitMs: 6000, minSettleMs: 2500, log: log);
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
                log("[iNode] 厂家后台连接查询忙（C1008），4 秒后自动重试一次…");
                Thread.Sleep(4000);
                resp = InvokeINodeCmd(inoDir, args, 150000, watchOnline: true);
            }

            string authResult = IniGet(resp.Rini, "AuthResult");
            string errMsg = IniGet(resp.Rini, "ErrMsg");
            string resultMsg = IniGet(resp.Rini, "resultMsg");
            bool explicitOk = resp.Stdout.Contains("Success:", StringComparison.OrdinalIgnoreCase) ||
                              authResult.Equals("success", StringComparison.OrdinalIgnoreCase);

            // 明确的硬错误（网关不可达、找不到场景、参数错误、认证拒绝等）才允许直接判失败；
            // 厂家 iNodeCmd 在隧道尚未完全建完时会提前输出无错误码的 "Fail: [0][]"，不能当作真实失败。
            string combinedErr = errMsg + " " + resp.FailReason + " " + resultMsg + " " + resp.Stdout;
            bool hardFail = !UniVpnManager.GetINodeStatus().connected &&
                            (!string.IsNullOrWhiteSpace(errMsg) ||
                             Regex.IsMatch(combinedErr, @"C[0-9]{4}", RegexOptions.IgnoreCase) ||
                             (authResult.Equals("failure", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(resultMsg)));

            bool onlineNow;
            if (resp.EarlyOnline)
            {
                // 代理已按厂家日志 BUILD SUCCESSFULLY 且确认网卡 IPv4 在线才提前放行
                onlineNow = UniVpnManager.GetINodeStatus().connected || WaitINodeStableOnline(5000, 1500);
            }
            else if (explicitOk)
            {
                onlineNow = WaitINodeStableOnline(5000, 2500);
            }
            else if (hardFail)
            {
                onlineNow = UniVpnManager.GetINodeStatus().connected && WaitINodeStableOnline(4000, 2500);
            }
            else
            {
                // 对无明确错误码的提前返回（如 Fail: [0][]、IPC 暂时繁忙、命令行超时），继续轮询等待隧道上线并确认稳定
                onlineNow = UniVpnManager.GetINodeStatus().connected
                    ? WaitINodeStableOnline(6000, 5000)
                    : WaitINodeStableOnline(25000, 5000);
            }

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
            if (string.IsNullOrEmpty(reason))
            {
                if (resp.Stdout.Contains("Fail:", StringComparison.OrdinalIgnoreCase))
                    reason = "后台连接命令提前返回，隧道尚未建立成功（可稍后重试）";
                else
                    reason = string.IsNullOrWhiteSpace(resp.Stdout) ? "内核未返回成功状态" : resp.Stdout;
            }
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

    // 持续观察网卡 IP：在 maxMs 内拿到 IP 后还需连续保持 stableMs 不消失，才确认为真实上线（每 500ms 采样）
    private static bool WaitINodeStableOnline(int maxMs, int stableMs)
    {
        int waited = 0;
        int onlineMs = 0;
        while (waited < maxMs)
        {
            if (UniVpnManager.GetINodeStatus().connected)
            {
                onlineMs += 500;
                if (onlineMs >= stableMs) return true;
            }
            else
            {
                onlineMs = 0;
            }
            Thread.Sleep(500);
            waited += 500;
        }
        return false;
    }

    // 状态驱动等待后台就绪：网卡 IP 已清理且无残留 iNodeCmd 运行，满足最短缓冲后立即放行
    private static void WaitDaemonReadyForConnect(int maxWaitMs, int minSettleMs, Action<string> log = null)
    {
        var sw = Stopwatch.StartNew();
        bool announced = false;
        while (sw.ElapsedMilliseconds < maxWaitMs)
        {
            bool nicClean = !UniVpnManager.GetINodeStatus().connected;
            bool noCmd = Process.GetProcessesByName("iNodeCmd").Length == 0;
            if (nicClean && noCmd && sw.ElapsedMilliseconds >= minSettleMs) return;
            if (sw.ElapsedMilliseconds >= 1500 && !announced)
            {
                announced = true;
                log?.Invoke("[iNode] 正在等待厂家后台完成上次路由清理…");
            }
            Thread.Sleep(400);
        }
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

        // 每 400ms 探测虚拟网卡 IP 是否消失（一消失立刻继续，不再干等满 15 秒）
        bool gone = !UniVpnManager.GetINodeStatus().connected;
        int waited = 0;
        while (!gone && waited < 10000)
        {
            Thread.Sleep(400);
            waited += 400;
            gone = !UniVpnManager.GetINodeStatus().connected;
        }
        // 断开命令收尾确认后仅留 1 秒最小缓冲给后台清路由（原固定 3 秒）
        for (int i = 0; i < 8 && Process.GetProcessesByName("iNodeCmd").Length > 0; i++) Thread.Sleep(300);
        Thread.Sleep(1000);
        _lastDisconnectDone = DateTime.Now;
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
