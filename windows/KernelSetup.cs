using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace VPNSwitcher;

public class SetupRequest
{
    public string Mode { get; set; } = "all"; // uni | inode | all
    public string RunnerDir { get; set; } = "";
    public string AgentExePath { get; set; } = "";
}

public static class KernelSetup
{
    public const string INodeServiceName = "INODE_SVR_SERVICE";
    public const string INodeTaskName = "VPNSwitcherINodeRunner";
    public const string INodeAgentTaskName = INodeAgent.TaskName;

    public static string DefaultRunnerDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VPNSwitcher", "inode-runner");

    public static string BundledUniDir => Path.Combine(AppContext.BaseDirectory, "kernel");
    public static string BundledINodeDir => Path.Combine(AppContext.BaseDirectory, "inode-kernel");

    public static bool HasBundledINode =>
        File.Exists(Path.Combine(BundledINodeDir, "iNodeMon.exe")) &&
        File.Exists(Path.Combine(BundledINodeDir, "iNodeCmn.exe")) &&
        File.Exists(Path.Combine(BundledINodeDir, "inode_utility.dll"));

    public static bool IsAdmin()
    {
        try
        {
            using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    public static bool ServiceExists(string name)
    {
        string outp = RunTool("sc.exe", new[] { "query", name }, 5000, out int code);
        return code == 0 && outp.Contains("SERVICE_NAME", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsServiceRunning(string name)
    {
        string outp = RunTool("sc.exe", new[] { "query", name }, 5000, out int code);
        return code == 0 && outp.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
    }

    public static string GetServiceBinPath(string name)
    {
        string outp = RunTool("sc.exe", new[] { "qc", name }, 5000, out int code);
        if (code != 0) return "";
        foreach (string line in outp.Split('\n'))
        {
            int idx = line.IndexOf("BINARY_PATH_NAME", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                int colon = line.IndexOf(':', idx);
                if (colon >= 0) return line.Substring(colon + 1).Trim();
            }
        }
        return "";
    }

    public static string GetExePathFromBinPath(string binPath)
    {
        if (string.IsNullOrWhiteSpace(binPath)) return "";
        string s = binPath.Trim();
        if (s.StartsWith("\""))
        {
            int end = s.IndexOf('"', 1);
            return end > 1 ? s.Substring(1, end - 1) : s.Trim('"');
        }
        int sp = s.IndexOf(' ');
        return sp > 0 ? s.Substring(0, sp) : s;
    }

    public static string RunTool(string fileName, IEnumerable<string> args, int timeoutMs, out int exitCode)
    {
        exitCode = -1;
        try
        {
            var psi = new ProcessStartInfo(fileName) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string a in args) psi.ArgumentList.Add(a);
            psi.StandardOutputEncoding = Encoding.GetEncoding(936);
            psi.StandardErrorEncoding = Encoding.GetEncoding(936);
            using var p = Process.Start(psi);
            if (p == null) return "";
            string outp = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(true); } catch { }
                return outp;
            }
            exitCode = p.ExitCode;
            return outp;
        }
        catch { return ""; }
    }

    private static string RunExeInDir(string exePath, IEnumerable<string> args, string workDir, int timeoutMs, out int exitCode)
    {
        exitCode = -1;
        try
        {
            var psi = new ProcessStartInfo(exePath) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = workDir };
            foreach (string a in args) psi.ArgumentList.Add(a);
            psi.StandardOutputEncoding = Encoding.GetEncoding(936);
            psi.StandardErrorEncoding = Encoding.GetEncoding(936);
            using var p = Process.Start(psi);
            if (p == null) return "";
            string outp = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(true); } catch { }
                return outp;
            }
            exitCode = p.ExitCode;
            return outp;
        }
        catch (Exception ex) { return ex.Message; }
    }

    public static bool HasTapAdapter()
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                string s = (ni.Name ?? "") + " " + (ni.Description ?? "");
                if (s.IndexOf("TAP-Windows", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    s.IndexOf("tap0901", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
        }
        catch { }
        string outp = RunTool("pnputil.exe", new[] { "/enum-devices", "/class", "Net" }, 15000, out _);
        return outp.IndexOf("tap0901", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    public static bool HasPcaFilterDriver()
    {
        return ServiceExists("PCASp60") || File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "PcaSp60.sys"));
    }

    public static string EnsureMainCfgPaths(string inoDir)
    {
        try
        {
            string dataDir = Path.Combine(inoDir, "Data");
            Directory.CreateDirectory(Path.Combine(dataDir, "7000"));
            Directory.CreateDirectory(Path.Combine(inoDir, "Log"));
            Directory.CreateDirectory(Path.Combine(inoDir, "conf", "log"));

            string locPath = Path.Combine(dataDir, "locations.xml");
            if (!File.Exists(locPath))
            {
                File.WriteAllText(locPath, "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\r\n<locations>\r\n  <currlocation></currlocation>\r\n</locations>\r\n", new UTF8Encoding(false));
            }
            string connCfg = Path.Combine(dataDir, "conn_cfg.ini");
            if (!File.Exists(connCfg))
            {
                File.WriteAllText(connCfg, "[7000]\r\nCfgSum=0\r\n[1100]\r\nCfgSum=0\r\n", new UTF8Encoding(false));
            }

            // main_cfg.dat: 3 个日志目录槽位（偏移 4 / 268 / 532，各 260 字节，GBK 编码）
            string mainCfg = Path.Combine(dataDir, "main_cfg.dat");
            if (File.Exists(mainCfg))
            {
                byte[] bytes = File.ReadAllBytes(mainCfg);
                if (bytes.Length >= 828)
                {
                    string logDir = Path.Combine(inoDir, "Log");
                    byte[] logBytes = Encoding.GetEncoding(936).GetBytes(logDir);
                    if (logBytes.Length <= 255)
                    {
                        int[] offs = { 4, 268, 532 };
                        foreach (int off in offs)
                        {
                            Array.Clear(bytes, off, 260);
                            Array.Copy(logBytes, 0, bytes, off, logBytes.Length);
                        }
                        File.WriteAllBytes(mainCfg, bytes);
                    }
                }
            }
        }
        catch { }
        return inoDir;
    }

    /// <summary>非提权入口：检查并补齐所需内核服务/网卡/计划任务；缺失时弹一次系统 UAC 由本程序提权副本直接安装</summary>
    public static (bool ok, string msg) EnsureReady(string mode, Action<string> log = null)
    {
        bool needUni = mode == "uni" || mode == "all";
        bool needINode = mode == "inode" || mode == "all";

        bool uniOk = !needUni || (ServiceExists("UniVPNService") && HasTapAdapter());
        bool inodeOk = true;
        if (needINode)
        {
            string bin = GetExePathFromBinPath(GetServiceBinPath(INodeServiceName));
            inodeOk = ServiceExists(INodeServiceName) && !string.IsNullOrEmpty(bin) && File.Exists(bin)
                      && TaskRunnerValid(INodeTaskName, Path.Combine(DefaultRunnerDir, "job.ps1"))
                      && TaskExists(INodeAgentTaskName);
        }

        if (uniOk && inodeOk) return (true, "OK");

        log?.Invoke("[内核] 首次使用或内核服务未就绪，正在请求一次系统管理员授权完成自动安装（无需运行任何脚本）…");
        string workDir = Path.Combine(Path.GetTempPath(), "vpnsw_setup_" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(workDir);
        string reqPath = Path.Combine(workDir, "req.json");
        string resPath = Path.Combine(workDir, "res.json");
        string selfExeForSetup = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "VPNSwitcher.exe");
        var req = new SetupRequest { Mode = mode, RunnerDir = DefaultRunnerDir, AgentExePath = selfExeForSetup };

        try
        {
            File.WriteAllText(reqPath, JsonSerializer.Serialize(req), new UTF8Encoding(false));

            if (IsAdmin())
            {
                var r = RunElevatedPayload(reqPath, resPath);
                return (r.Ok, r.Message);
            }

            string selfExe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "";
            var psi = new ProcessStartInfo(selfExe, $"--elevated-setup-kernels \"{reqPath}\" \"{resPath}\"")
            {
                Verb = "runas",
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = AppContext.BaseDirectory
            };
            using var p = Process.Start(psi);
            if (p == null) return (false, "无法启动内核安装提权进程");
            if (!p.WaitForExit(240000)) return (false, "内核服务安装超时（超过 4 分钟未完成）");

            if (File.Exists(resPath))
            {
                var res = JsonSerializer.Deserialize<AddConnectionResult>(File.ReadAllText(resPath, Encoding.UTF8));
                if (res != null) return (res.Ok, res.Message);
            }
            return (false, "内核安装未返回结果（UAC 授权可能被取消）");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (false, "已取消管理员授权，内核服务尚未安装");
        }
        catch (Exception ex)
        {
            return (false, "安装内核服务异常：" + ex.Message);
        }
        finally
        {
            try { if (Directory.Exists(workDir)) Directory.Delete(workDir, true); } catch { }
        }
    }

    public static bool TaskExists(string name)
    {
        RunTool("schtasks.exe", new[] { "/Query", "/TN", name }, 5000, out int code);
        return code == 0;
    }

    /// <summary>校验计划任务存在且动作确实指向本程序的 job.ps1（schtasks 列表输出会折行，故忽略全部空白字符比对）</summary>
    public static bool TaskRunnerValid(string name, string scriptPath)
    {
        if (!TaskExists(name)) return false;
        string outp = RunTool("schtasks.exe", new[] { "/Query", "/TN", name, "/V", "/FO", "LIST" }, 10000, out int code);
        if (code != 0 || string.IsNullOrEmpty(outp)) return false;
        string Compact(string s) => Regex.Replace(s.Replace('/', '\\'), @"\s+", "");
        string whole = Compact(outp);
        string target = Compact(scriptPath);
        if (whole.IndexOf(target, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        // 兼容反斜杠被转义或截断的情况：至少匹配核心相对路径片段
        string frag = Compact(@"inode-runner\job.ps1");
        return whole.IndexOf(frag, StringComparison.OrdinalIgnoreCase) >= 0
            && whole.IndexOf(Compact("VPNSwitcher"), StringComparison.OrdinalIgnoreCase) >= 0;
    }

    public static AddConnectionResult RunElevatedPayload(string reqPath, string resPath)
    {
        AddConnectionResult res;
        try
        {
            res = PerformElevatedSetup(reqPath);
        }
        catch (Exception ex)
        {
            res = new AddConnectionResult { Ok = false, Message = ex.Message };
        }
        try { File.WriteAllText(resPath, JsonSerializer.Serialize(res), new UTF8Encoding(false)); } catch { }
        return res;
    }

    private static AddConnectionResult PerformElevatedSetup(string reqPath)
    {
        var req = JsonSerializer.Deserialize<SetupRequest>(File.ReadAllText(reqPath, Encoding.UTF8)) ?? new SetupRequest();
        var logLines = new List<string>();
        string progressPath = Path.Combine(Path.GetDirectoryName(reqPath) ?? "", "progress.log");
        void Log(string s)
        {
            logLines.Add(s);
            try { File.AppendAllText(progressPath, s + Environment.NewLine, Encoding.UTF8); } catch { }
        }

        bool ok = true;
        var errors = new List<string>();

        if (req.Mode == "uni" || req.Mode == "all")
        {
            string uniKernel = BundledUniDir;
            string promoteExe = Path.Combine(uniKernel, "promote", "UniVPNPromoteService.exe");
            if (!ServiceExists("UniVPNService") || string.IsNullOrEmpty(GetExePathFromBinPath(GetServiceBinPath("UniVPNService"))))
            {
                Log("正在安装 UniVPNService 后台服务…");
                if (File.Exists(promoteExe))
                {
                    RunExeInDir(promoteExe, new[] { "-i" }, Path.GetDirectoryName(promoteExe), 30000, out int ic);
                    Log($"UniVPNPromoteService -i exit={ic}");
                }
                if (!ServiceExists("UniVPNService") && File.Exists(promoteExe))
                {
                    RunTool("sc.exe", new[] { "create", "UniVPNService", $"binPath= \"{promoteExe}\"", "start= auto", "DisplayName= UniVPNService" }, 15000, out int cc);
                    Log($"sc create UniVPNService exit={cc}");
                }
            }
            else
            {
                Log("UniVPNService 服务已存在，保留现有配置。");
            }

            if (!HasTapAdapter())
            {
                string tapDir = Path.Combine(uniKernel, "driver", "ev");
                string tapExe = Path.Combine(tapDir, "tapinstall.exe");
                if (File.Exists(tapExe))
                {
                    Log("正在安装 TAP 虚拟网卡驱动（tap0901）…");
                    string o = RunExeInDir(tapExe, new[] { "install", "OemVista.inf", "tap0901" }, tapDir, 90000, out int tc);
                    Log($"tapinstall exit={tc} out={o.Trim()}");
                }
            }
            else Log("TAP 虚拟网卡已存在。");

            if (ServiceExists("UniVPNService") && !IsServiceRunning("UniVPNService"))
            {
                RunTool("sc.exe", new[] { "start", "UniVPNService" }, 20000, out int sc);
                Log($"sc start UniVPNService exit={sc}");
            }
            Thread.Sleep(1000);
            if (!ServiceExists("UniVPNService")) { ok = false; errors.Add("UniVPNService 服务安装失败"); }
        }

        if (req.Mode == "inode" || req.Mode == "all")
        {
            // 若系统已有可用的 iNode 服务则沿用其运行目录，否则注册随包无界面内核
            string existingBin = GetExePathFromBinPath(GetServiceBinPath(INodeServiceName));
            bool serviceUsable = ServiceExists(INodeServiceName) && File.Exists(existingBin);
            string activeDir;

            if (serviceUsable)
            {
                activeDir = Path.GetDirectoryName(existingBin) ?? "";
                Log("检测到已有 iNode 后台服务，沿用其内核目录：" + activeDir);
            }
            else if (HasBundledINode)
            {
                activeDir = BundledINodeDir;
                Log("正在注册内置 iNode 无界面内核服务（INODE_SVR_SERVICE）…");
                if (ServiceExists(INodeServiceName))
                    RunTool("sc.exe", new[] { "delete", INodeServiceName }, 10000, out _);

                EnsureMainCfgPaths(activeDir);
                string monExe = Path.Combine(activeDir, "iNodeMon.exe");
                RunTool("sc.exe", new[] { "create", INodeServiceName, $"binPath= \"{monExe}\" -startService", "type= own", "start= auto", "DisplayName= iNode Service" }, 15000, out int cc);
                Log($"sc create INODE_SVR_SERVICE exit={cc}");

                try
                {
                    using var hkcu = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
                    using var key = hkcu.CreateSubKey("SOFTWARE\\iNode");
                    key.SetValue("Runtimes", 1, RegistryValueKind.DWord);
                    key.SetValue("installVirtualNICSucess", 1, RegistryValueKind.DWord);
                    key.SetValue("Uninstall", 0, RegistryValueKind.DWord);
                    key.SetValue("LangCode", 2052, RegistryValueKind.DWord);
                    key.SetValue("FailReason", "", RegistryValueKind.String);
                }
                catch (Exception ex) { Log("写 iNode 注册表基础项警告：" + ex.Message); }

                // 安装虚拟网卡（若尚未安装）
                string pnput = RunTool("pnputil.exe", new[] { "/enum-drivers" }, 20000, out _);
                if (pnput.IndexOf("netvmini.inf", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    string ivn = Path.Combine(activeDir, "installVirtualNic.exe");
                    if (File.Exists(ivn))
                    {
                        Log("正在安装 iNode 虚拟网卡…");
                        string o = RunExeInDir(ivn, Array.Empty<string>(), activeDir, 60000, out int vc);
                        Log($"installVirtualNic exit={vc} out={o.Trim()}");
                        if (!RunTool("pnputil.exe", new[] { "/enum-drivers" }, 20000, out _).Contains("netvmini.inf", StringComparison.OrdinalIgnoreCase))
                        {
                            RunTool("pnputil.exe", new[] { "/add-driver", Path.Combine(activeDir, "netvmini.inf"), "/install" }, 30000, out _);
                        }
                    }
                }
                else Log("iNode 虚拟网卡驱动已存在。");

                // 可选 NDIS 过滤驱动（非强制启动依赖）
                if (!HasPcaFilterDriver())
                {
                    string pcaDir = Path.Combine(activeDir, "Pcandis6", "driver64");
                    if (!File.Exists(Path.Combine(pcaDir, "ProtInstall.exe")))
                        pcaDir = Path.Combine(activeDir, "Pcandis6", "win10", "driver64");
                    string prot = Path.Combine(pcaDir, "ProtInstall.exe");
                    if (File.Exists(prot))
                    {
                        RunExeInDir(prot, Array.Empty<string>(), pcaDir, 30000, out int pc);
                        Log($"ProtInstall exit={pc}");
                    }
                }

                if (!ServiceExists(INodeServiceName)) { ok = false; errors.Add("INODE_SVR_SERVICE 创建失败"); }
            }
            else
            {
                ok = false; errors.Add("安装包缺少内置 inode-kernel 目录");
                activeDir = "";
            }

            if (!string.IsNullOrEmpty(activeDir) && Directory.Exists(activeDir))
            {
                EnsureMainCfgPaths(activeDir);
                if (ServiceExists(INodeServiceName) && !IsServiceRunning(INodeServiceName))
                {
                    Log("正在启动 iNode 后台服务…");
                    RunTool("sc.exe", new[] { "start", INodeServiceName }, 30000, out int sc);
                    Log($"sc start INODE_SVR_SERVICE exit={sc}");
                    for (int i = 0; i < 25 && Process.GetProcessesByName("iNodeCmn").Length == 0; i++) Thread.Sleep(1000);
                    if (Process.GetProcessesByName("iNodeCmn").Length == 0) Log("警告：等待 iNodeCmn 后台进程出现超时");
                }

                string runnerDir = string.IsNullOrWhiteSpace(req.RunnerDir) ? DefaultRunnerDir : req.RunnerDir;
                try
                {
                    WriteRunnerScript(runnerDir);
                    string jobPs1 = Path.Combine(runnerDir, "job.ps1");
                    string trArg = $"powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{jobPs1}\"";
                    string o = RunTool("schtasks.exe", new[] { "/Create", "/TN", INodeTaskName, "/TR", trArg, "/SC", "ONCE", "/ST", "00:00", "/RL", "HIGHEST", "/F" }, 20000, out int tc);
                    Log($"计划任务注册 exit={tc} {o.Trim()}");
                    if (tc != 0) { ok = false; errors.Add("iNode 免 UAC 执行计划任务创建失败：" + o.Trim()); }

                    // 常驻高权限代理任务：登录自启 + 无执行时长上限 + IgnoreNew 防多开，平时连接/断开走命名管道直达
                    string agentExe = string.IsNullOrWhiteSpace(req.AgentExePath) ? Path.Combine(AppContext.BaseDirectory, "VPNSwitcher.exe") : req.AgentExePath;
                    if (!File.Exists(agentExe)) agentExe = Path.Combine(AppContext.BaseDirectory, "VPNSwitcher.exe");
                    if (File.Exists(agentExe))
                    {
                        string agentMsg = RegisterINodeAgentTask(agentExe, startNow: true);
                        Log("常驻内核代理任务：" + agentMsg);
                    }
                }
                catch (Exception ex) { ok = false; errors.Add("计划任务配置异常：" + ex.Message); }
            }
        }

        return new AddConnectionResult
        {
            Ok = ok,
            Message = ok ? "内核服务与驱动已就绪（日志：" + string.Join(" | ", logLines) + "）" : string.Join("；", errors) + "。详情：" + string.Join(" | ", logLines)
        };
    }

    /// <summary>注册常驻高权限 iNode 代理计划任务（登录自启、无限运行时长、防多开），返回描述信息</summary>
    public static string RegisterINodeAgentTask(string exePath, bool startNow)
    {
        try
        {
            Type schedType = Type.GetTypeFromProgID("Schedule.Service");
            if (schedType == null) return "Task Scheduler COM 不可用";
            dynamic svc = Activator.CreateInstance(schedType);
            svc.Connect();
            dynamic folder = svc.GetFolder("\\");

            dynamic td = svc.NewTask(0);
            td.Principal.UserId = System.Security.Principal.WindowsIdentity.GetCurrent().Name;
            td.Principal.LogonType = 3; // TASK_LOGON_INTERACTIVE_TOKEN（使用当前用户交互令牌，已提权）
            td.Principal.RunLevel = 1;  // TASK_RUNLEVEL_HIGHEST

            td.Settings.Enabled = true;
            td.Settings.ExecutionTimeLimit = "PT0S"; // 不限制常驻时长（默认 72 小时会被系统杀掉）
            td.Settings.MultipleInstances = 2;       // TASK_INSTANCES_IGNORE_NEW
            td.Settings.DisallowStartIfOnBatteries = false;
            td.Settings.StopIfGoingOnBatteries = false;
            td.Settings.AllowDemandStart = true;
            td.Settings.RestartCount = 3;
            td.Settings.RestartInterval = "PT1M";

            td.Triggers.Create(9); // TASK_TRIGGER_LOGON

            dynamic act = td.Actions.Create(0); // TASK_ACTION_EXEC
            act.Path = exePath;
            act.Arguments = "--inode-agent";
            act.WorkingDirectory = Path.GetDirectoryName(exePath) ?? "";

            folder.RegisterTaskDefinition(INodeAgentTaskName, td, 6, null, null, 3); // CREATE_OR_UPDATE
            if (startNow) folder.GetTask(INodeAgentTaskName).Run(null);
            return "已注册 " + INodeAgentTaskName + " -> " + exePath + (startNow ? "（已启动）" : "");
        }
        catch (Exception ex)
        {
            return "注册失败（将回退到临时任务通道）：" + ex.Message;
        }
    }

    public static void WriteRunnerScript(string runnerDir)
    {
        Directory.CreateDirectory(runnerDir);
        Directory.CreateDirectory(Path.Combine(runnerDir, "queue"));
        string ps1 = string.Join("\r\n", new[]
        {
            "$ErrorActionPreference = \"Continue\"",
            "$qdir = Join-Path $PSScriptRoot \"queue\"",
            "if (-not (Test-Path -LiteralPath $qdir)) { exit 0 }",
            "$files = Get-ChildItem -LiteralPath $qdir -Filter *.json -File | Sort-Object LastWriteTime",
            "foreach ($f in $files) {",
            "    try {",
            "        $req = Get-Content -LiteralPath $f.FullName -Raw -Encoding UTF8 | ConvertFrom-Json",
            "        $inoDir = [string]$req.inoDir",
            "        $outPath = [string]$req.outFile",
            "        $argList = @($req.args | ForEach-Object { [string]$_ })",
            "        Set-Location -LiteralPath $inoDir",
            "        $exe = Join-Path $inoDir \"iNodeCmd.exe\"",
            "        $riniPath = Join-Path $inoDir \"result.ini\"",
            "        if (Test-Path -LiteralPath $riniPath) { Remove-Item -LiteralPath $riniPath -Force -ErrorAction SilentlyContinue }",
            "        $outp = & $exe $argList 2>&1 | Out-String",
            "        Start-Sleep -Milliseconds 400",
            "        $rini = \"\"",
            "        if (Test-Path -LiteralPath $riniPath) { try { $rini = [System.IO.File]::ReadAllText($riniPath, [System.Text.Encoding]::Default) } catch {} }",
            "        $fr = \"\"",
            "        try {",
            "            $baseKey = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry32)",
            "            $rk = $baseKey.OpenSubKey(\"SOFTWARE\\iNode\", $false)",
            "            if ($null -ne $rk) { $fr = [string]$rk.GetValue(\"FailReason\"); $rk.Close() }",
            "            $baseKey.Close()",
            "        } catch {}",
            "        $obj = @{ stdout = $outp.Trim(); rini = $rini; failReason = $fr } | ConvertTo-Json -Compress",
            "        [System.IO.File]::WriteAllText($outPath, $obj, (New-Object System.Text.UTF8Encoding($false)))",
            "        Remove-Item -LiteralPath $f.FullName -Force -ErrorAction SilentlyContinue",
            "    } catch {",
            "        Remove-Item -LiteralPath $f.FullName -Force -ErrorAction SilentlyContinue",
            "    }",
            "}"
        });
        // Windows PowerShell 5.1 需 UTF-8 BOM 才能正确解析脚本里的中文路径
        File.WriteAllText(Path.Combine(runnerDir, "job.ps1"), ps1, new UTF8Encoding(true));
    }
}
