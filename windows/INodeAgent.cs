using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace VPNSwitcher;

public sealed class AgentRequest
{
    public string Action { get; set; } = "ping"; // ping | run
    public string INodeDir { get; set; } = "";
    public string[] Args { get; set; } = Array.Empty<string>();
    public int TimeoutMs { get; set; } = 90000;
    public bool WatchOnline { get; set; }
    public string MinLogTime { get; set; } = ""; // yyyy-MM-dd HH:mm:ss（本地时间）
}

public sealed class AgentReply
{
    public bool Ok { get; set; }
    public string Error { get; set; } = "";
    public string Stdout { get; set; } = "";
    public string Rini { get; set; } = "";
    public string FailReason { get; set; } = "";
    public int ExitCode { get; set; } = -1;
    public bool TimedOut { get; set; }
    public bool EarlyOnline { get; set; } // 隧道 BUILD SUCCESS 已确认、提前返回（子进程后台收尾）
    public long ElapsedMs { get; set; }
}

/// <summary>
/// 常驻高权限 iNode 内核代理：随登录启动一次（或按需由计划任务拉起一次），
/// 通过本机命名管道直接拉起并管理 iNodeCmd.exe，避免每次连接/断开都冷启动 PowerShell + 读写队列文件。
/// </summary>
public static class INodeAgent
{
    public const string PipeName = "VPNSwitcher_INode_Agent_v1";
    public const string TaskName = "VPNSwitcherINodeAgent";
    private const string MutexName = @"Global\VPNSwitcher_INode_Agent_Mutex_v1";
    private const int MaxMessageBytes = 4 * 1024 * 1024;

    private static readonly SemaphoreSlim _execLock = new(1, 1);
    private static DateTime _lastLoopErrLog = DateTime.MinValue;
    private static readonly string _logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VPNSwitcher");
    private static string LogPath => Path.Combine(_logDir, "inode-agent.log");

    private static void AgentLog(string msg)
    {
        try
        {
            Directory.CreateDirectory(_logDir);
            var fi = new FileInfo(LogPath);
            if (fi.Exists && fi.Length > 512 * 1024)
            {
                try { File.Copy(LogPath, LogPath + ".1", true); } catch { }
                File.WriteAllText(LogPath, "");
            }
            File.AppendAllText(LogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {msg}{Environment.NewLine}", new UTF8Encoding(false));
        }
        catch { }
    }

    // ---------------- 服务端 ----------------

    public static int RunServer()
    {
        bool createdNew;
        using var mutex = new Mutex(true, MutexName, out createdNew);
        if (!createdNew) return 0;

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        AgentLog("agent starting pid=" + Environment.ProcessId);

        string ownerSid = WindowsIdentity.GetCurrent().User?.Value ?? "";
        // DACL 仅允许当前用户/管理员/SYSTEM；SACL 完整性标签允许 Medium IL（普通权限托盘）写入，拒绝 Low IL
        string sddl = $"D:(A;;GA;;;{ownerSid})(A;;GA;;;BA)(A;;GA;;;SY)S:(ML;;NW;;;ME)";
        AgentLog($"pipe acl for user={WindowsIdentity.GetCurrent().Name} ownerSid={ownerSid}");
        GuiSuppression.StartLoop(msg => AgentLog(msg));
        var appCts = new CancellationTokenSource();

        // 每来一个连接就并发处理，长命令期间也能响应 ping 健康检查
        while (true)
        {
            NamedPipeServerStream server = null;
            try
            {
                server = CreateServerPipe(sddl);
                Task waitTask = server.WaitForConnectionAsync(appCts.Token);
                waitTask.GetAwaiter().GetResult();

                var s = server;
                server = null;
                _ = Task.Run(async () =>
                {
                    try { await HandleClientAsync(s); }
                    catch (Exception ex) { AgentLog("handle client err: " + ex.Message); }
                    finally { try { s.Dispose(); } catch { } }
                });
            }
            catch (Exception ex)
            {
                try { server?.Dispose(); } catch { }
                if ((DateTime.Now - _lastLoopErrLog).TotalSeconds >= 10)
                {
                    _lastLoopErrLog = DateTime.Now;
                    AgentLog("server loop err: " + ex.GetType().Name + " " + ex.Message);
                }
                Thread.Sleep(1000);
            }
        }
    }

    [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(
        string StringSecurityDescriptor, uint StringSDRevision, out IntPtr SecurityDescriptor, out uint SecurityDescriptorSize);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public uint nLength;
        public IntPtr lpSecurityDescriptor;
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        public bool bInheritHandle;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr CreateNamedPipe(
        string lpName, uint dwOpenMode, uint dwPipeMode,
        uint nMaxInstances, uint nOutBufferSize, uint nInBufferSize,
        uint nDefaultTimeOut, ref SECURITY_ATTRIBUTES lpSecurityAttributes);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool LocalFree(IntPtr hMem);

    private static NamedPipeServerStream CreateServerPipe(string sddl)
    {
        ConvertStringSecurityDescriptorToSecurityDescriptor(sddl, 1, out IntPtr sdPtr, out _);
        IntPtr h = IntPtr.Zero;
        try
        {
            var sa = new SECURITY_ATTRIBUTES
            {
                nLength = (uint)System.Runtime.InteropServices.Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                lpSecurityDescriptor = sdPtr,
                bInheritHandle = false
            };
            // PIPE_ACCESS_DUPLEX(0x3) | FILE_FLAG_OVERLAPPED(0x40000000)
            // pipeMode: PIPE_REJECT_REMOTE_CLIENTS(0x8，仅允许本机连接) | PIPE_TYPE_BYTE | PIPE_WAIT
            h = CreateNamedPipe(@"\\.\pipe\" + PipeName, 0x3 | 0x40000000, 0x8, 32, 65536, 8192, 0, ref sa);
            if (h == IntPtr.Zero || h == new IntPtr(-1))
            {
                int gle = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                throw new System.ComponentModel.Win32Exception(gle, "CreateNamedPipe failed");
            }
        }
        finally
        {
            LocalFree(sdPtr);
        }
        var sh = new Microsoft.Win32.SafeHandles.SafePipeHandle(h, true);
        return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, sh);
    }

    private static async Task HandleClientAsync(NamedPipeServerStream pipe)
    {
        byte[] lenBuf = await ReadExactAsync(pipe, 4, 15000);
        if (lenBuf == null) return;
        int len = BitConverter.ToInt32(lenBuf, 0);
        if (len <= 0 || len > MaxMessageBytes) return;
        byte[] payload = await ReadExactAsync(pipe, len, 15000);
        if (payload == null) return;

        AgentRequest req;
        try { req = JsonSerializer.Deserialize<AgentRequest>(payload); }
        catch { req = null; }
        if (req == null) return;

        AgentReply reply;
        try
        {
            if (req.Action == "ping")
            {
                reply = new AgentReply { Ok = true, ExitCode = 0, Stdout = "pong", ElapsedMs = 0 };
            }
            else if (req.Action == "run")
            {
                reply = await ExecuteCommandAsync(req);
            }
            else
            {
                reply = new AgentReply { Ok = false, Error = "unknown action: " + req.Action };
            }
        }
        catch (Exception ex)
        {
            reply = new AgentReply { Ok = false, Error = ex.Message };
        }

        byte[] respBytes = JsonSerializer.SerializeToUtf8Bytes(reply);
        byte[] respLen = BitConverter.GetBytes(respBytes.Length);
        var cts = new CancellationTokenSource(10000);
        await pipe.WriteAsync(respLen, 0, respLen.Length, cts.Token);
        await pipe.WriteAsync(respBytes, 0, respBytes.Length, cts.Token);
        await pipe.FlushAsync(cts.Token);
        try { pipe.WaitForPipeDrain(); } catch { }
    }

    private static async Task<byte[]> ReadExactAsync(Stream s, int count, int timeoutMs)
    {
        byte[] buf = new byte[count];
        int offset = 0;
        var cts = new CancellationTokenSource(timeoutMs);
        while (offset < count)
        {
            try
            {
                int n = await s.ReadAsync(buf, offset, count - offset, cts.Token);
                if (n <= 0) return null;
                offset += n;
            }
            catch { return null; }
        }
        return buf;
    }

    private static async Task<AgentReply> ExecuteCommandAsync(AgentRequest req)
    {
        var sw = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(req.INodeDir))
            return new AgentReply { Ok = false, Error = "inoDir 为空", ElapsedMs = sw.ElapsedMilliseconds };
        string cmdExe = Path.Combine(req.INodeDir, "iNodeCmd.exe");
        if (!File.Exists(cmdExe))
            return new AgentReply { Ok = false, Error = "未找到 iNodeCmd.exe：" + cmdExe, ElapsedMs = sw.ElapsedMilliseconds };

        // 串行执行：上一个 iNodeCmd 尚未退出时不重叠发起（锁一直持有到子进程真正结束）
        int lockTimeout = Math.Clamp(req.TimeoutMs, 5000, 180000);
        if (!await _execLock.WaitAsync(lockTimeout))
        {
            return new AgentReply { Ok = false, Error = "上一个 iNode 内核命令尚未结束，排队超时", ElapsedMs = sw.ElapsedMilliseconds };
        }

        Process proc = null;
        Task<string> outTask = null;
        Task<string> errTask = null;
        bool keepLockInBackground = false;
        bool childExited = false;
        bool captured = false;
        string capCombined = "", capRini = "", capFr = "";
        int capExitCode = -1;

        try
        {
            // 清理上次超时遗留的 iNodeCmd（非本次启动）
            foreach (var old in Process.GetProcessesByName("iNodeCmd"))
            {
                try { old.Kill(true); } catch { }
            }

            string riniPath = Path.Combine(req.INodeDir, "result.ini");
            try { if (File.Exists(riniPath)) File.Delete(riniPath); } catch { }

            var psi = new ProcessStartInfo(cmdExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = req.INodeDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.GetEncoding(936),
                StandardErrorEncoding = Encoding.GetEncoding(936)
            };
            psi.Environment["PATH"] = req.INodeDir + ";" + (psi.Environment["PATH"] ?? "");
            foreach (string a in req.Args ?? Array.Empty<string>()) psi.ArgumentList.Add(a ?? "");

            proc = Process.Start(psi);
            if (proc == null)
            {
                _execLock.Release();
                return new AgentReply { Ok = false, Error = "无法启动 iNodeCmd.exe", ElapsedMs = sw.ElapsedMilliseconds };
            }

            outTask = proc.StandardOutput.ReadToEndAsync();
            errTask = proc.StandardError.ReadToEndAsync();

            string kind = (req.Args ?? Array.Empty<string>()).FirstOrDefault() == "-o" ? "disconnect" : "connect";
            AgentLog($"run begin kind={kind} pid={proc.Id} timeout={req.TimeoutMs}");

            int timeoutMs = Math.Clamp(req.TimeoutMs, 5000, 180000);
            using var timeoutCts = new CancellationTokenSource(timeoutMs);

            if (req.WatchOnline)
            {
                DateTime minLog = DateTime.Now.AddSeconds(-3);
                if (!string.IsNullOrWhiteSpace(req.MinLogTime) &&
                    DateTime.TryParseExact(req.MinLogTime, "yyyy-MM-dd HH:mm:ss", null, System.Globalization.DateTimeStyles.None, out var parsed))
                    minLog = parsed;

                int watchMaxMs = Math.Min(timeoutMs, 60000);
                var exitTask = proc.WaitForExitAsync(CancellationToken.None);
                while (true)
                {
                    if (HasBuildSuccessSince(req.INodeDir, minLog))
                    {
                        // 确认虚拟网卡已拿到 IPv4，避免 BUILD 刚写日志但 IP 尚未就绪的极短窗口
                        if (WaitNicOnlineQuick(4000))
                        {
                            AgentLog($"run early-online via BUILD SUCCESSFULLY elapsed={sw.ElapsedMilliseconds}ms childExited={childExited} childPid={proc.Id}");
                            if (!childExited)
                            {
                                keepLockInBackground = true;
                                _ = FinishChildInBackgroundAsync(proc, outTask, errTask, riniPath);
                            }
                            return new AgentReply
                            {
                                Ok = true,
                                EarlyOnline = true,
                                ExitCode = 0,
                                Stdout = "Success: tunnel build confirmed (log marker)",
                                ElapsedMs = sw.ElapsedMilliseconds
                            };
                        }
                    }

                    if (!childExited)
                    {
                        var done = await Task.WhenAny(exitTask, Task.Delay(400, CancellationToken.None));
                        if (done == exitTask) childExited = true;
                    }

                    if (childExited && !captured)
                    {
                        string o1 = await AwaitSafe(outTask, 2000);
                        string e1 = await AwaitSafe(errTask, 1000);
                        capCombined = (o1 + (string.IsNullOrWhiteSpace(e1) ? "" : "\n" + e1)).Trim();
                        await Task.Delay(150);
                        capRini = ReadRini(riniPath);
                        capFr = ReadFailReason();
                        capExitCode = proc.ExitCode;
                        captured = true;

                        // 明确硬错误（带 Cxxxx 错误码或 ErrMsg）直接返回，不再多等日志
                        bool hardErr = Regex.IsMatch(capRini, @"(?m)^ErrMsg\s*=\s*\S") ||
                                       Regex.IsMatch(capCombined + " " + capFr, @"C[0-9]{4}") ||
                                       capCombined.StartsWith("ERR:", StringComparison.OrdinalIgnoreCase);
                        if (hardErr) break;
                        // 提前返回的 "Fail: [0][]" 属于厂家内部查询超时，继续盯日志直到 BUILD SUCCESSFULLY 或 watchMaxMs
                    }

                    if (sw.ElapsedMilliseconds >= watchMaxMs) break;
                }

                if (!childExited)
                {
                    try { proc.Kill(true); } catch { }
                    AgentLog($"run timeout killed kind={kind} elapsed={sw.ElapsedMilliseconds}ms");
                    _execLock.Release();
                    return new AgentReply
                    {
                        Ok = true,
                        TimedOut = true,
                        ExitCode = -1,
                        Stdout = SafeResult(outTask),
                        Rini = ReadRini(riniPath),
                        FailReason = ReadFailReason(),
                        ElapsedMs = sw.ElapsedMilliseconds
                    };
                }
            }
            else
            {
                try
                {
                    await proc.WaitForExitAsync(timeoutCts.Token);
                }
                catch (OperationCanceledException)
                {
                    try { proc.Kill(true); } catch { }
                    string outTo = await AwaitSafe(outTask, 2000);
                    string errTo = await AwaitSafe(errTask, 1000);
                    string combinedTo = (outTo + (string.IsNullOrWhiteSpace(errTo) ? "" : "\n" + errTo)).Trim();
                    await Task.Delay(200);
                    AgentLog($"run timeout kind={kind} elapsed={sw.ElapsedMilliseconds}ms");
                    _execLock.Release();
                    return new AgentReply
                    {
                        Ok = true,
                        TimedOut = true,
                        ExitCode = -1,
                        Stdout = combinedTo,
                        Rini = ReadRini(riniPath),
                        FailReason = ReadFailReason(),
                        ElapsedMs = sw.ElapsedMilliseconds
                    };
                }
            }

            string outp = await AwaitSafe(outTask, 3000);
            string errp = await AwaitSafe(errTask, 1500);
            string combined = (outp + (string.IsNullOrWhiteSpace(errp) ? "" : "\n" + errp)).Trim();
            await Task.Delay(200); // 给 result.ini 落盘留极短窗口
            string rini = ReadRini(riniPath);
            string failReason = ReadFailReason();
            if (captured)
            {
                combined = capCombined;
                rini = capRini;
                failReason = capFr;
            }
            AgentLog($"run done kind={kind} exit={(childExited || captured ? capExitCode : proc.ExitCode)} timedOut=false elapsed={sw.ElapsedMilliseconds}ms outLen={combined.Length}");

            return new AgentReply
            {
                Ok = true,
                ExitCode = (childExited || captured) ? capExitCode : proc.ExitCode,
                Stdout = combined,
                Rini = rini,
                FailReason = failReason,
                TimedOut = false,
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }
        catch (Exception ex)
        {
            AgentLog("run exception: " + ex.Message);
            return new AgentReply { Ok = false, Error = ex.Message, ElapsedMs = sw.ElapsedMilliseconds };
        }
        finally
        {
            if (!keepLockInBackground)
            {
                try { _execLock.Release(); } catch { }
            }
        }
    }

    private static async Task FinishChildInBackgroundAsync(Process proc, Task<string> outTask, Task<string> errTask, string riniPath)
    {
        try
        {
            using var cts = new CancellationTokenSource(60000);
            await proc.WaitForExitAsync(cts.Token);
            await Task.WhenAny(Task.WhenAll(outTask, errTask), Task.Delay(3000));
            AgentLog($"early-online child finished pid={proc.Id} exit={proc.ExitCode}");
        }
        catch (Exception ex)
        {
            AgentLog("early-online child cleanup: " + ex.Message);
            try { if (!proc.HasExited) proc.Kill(true); } catch { }
        }
        finally
        {
            try { proc.Dispose(); } catch { }
            try { _execLock.Release(); } catch { }
        }
    }

    private static string SafeResult(Task<string> t)
    {
        try { return t.IsCompletedSuccessfully ? (t.Result ?? "").Trim() : ""; } catch { return ""; }
    }

    private static async Task<string> AwaitSafe(Task<string> t, int ms)
    {
        try
        {
            var done = await Task.WhenAny(t, Task.Delay(ms));
            if (done == t) return await t ?? "";
        }
        catch { }
        return "";
    }

    private static bool WaitNicOnlineQuick(int maxMs)
    {
        int waited = 0;
        while (waited <= maxMs)
        {
            try { if (UniVpnManager.GetINodeStatus().connected) return true; } catch { }
            Thread.Sleep(250);
            waited += 250;
        }
        return false;
    }

    private static string ReadRini(string riniPath)
    {
        try
        {
            if (File.Exists(riniPath)) return File.ReadAllText(riniPath, Encoding.GetEncoding(936)).Trim();
        }
        catch { }
        return "";
    }

    private static string ReadFailReason()
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
            using var rk = baseKey.OpenSubKey("SOFTWARE\\iNode", false);
            return rk?.GetValue("FailReason") as string ?? "";
        }
        catch { return ""; }
    }

    // 厂家日志形如 [2026-12-31 10:22:52] [Warn] [1e34] CSslClient::conn2Remote VPN BUILD SUCCESSFULLY.
    private static readonly Regex BuildLineRegex = new(
        @"^\[(?<ts>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\][^\r\n]*VPN BUILD SUCCESSFULLY",
        RegexOptions.Compiled);

    private static bool HasBuildSuccessSince(string inoDir, DateTime minLog)
    {
        try
        {
            string logDir = Path.Combine(inoDir, "Log");
            if (!Directory.Exists(logDir)) return false;
            var f = new DirectoryInfo(logDir).GetFiles("iNodeSslvpn.*.log")
                .OrderByDescending(x => x.LastWriteTime).FirstOrDefault();
            if (f == null) return false;
            using var fs = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long start = Math.Max(0, fs.Length - 131072);
            fs.Seek(start, SeekOrigin.Begin);
            byte[] buf = new byte[fs.Length - start];
            int read = fs.Read(buf, 0, buf.Length);
            string txt = Encoding.UTF8.GetString(buf, 0, read);
            foreach (var line in txt.Split('\n'))
            {
                var m = BuildLineRegex.Match(line);
                if (!m.Success) continue;
                if (DateTime.TryParseExact(m.Groups["ts"].Value, "yyyy-MM-dd HH:mm:ss", null, System.Globalization.DateTimeStyles.None, out var ts)
                    && ts >= minLog.AddSeconds(-2))
                    return true;
            }
        }
        catch { }
        return false;
    }

    // ---------------- 客户端（托盘 / CLI，普通权限） ----------------

    public static bool IsPipeAlive(int connectTimeoutMs = 800)
    {
        try
        {
            var r = SendRequest(new AgentRequest { Action = "ping", TimeoutMs = 2000 }, connectTimeoutMs, 3000);
            return r != null && r.Ok;
        }
        catch { return false; }
    }

    public static AgentReply SendRequest(AgentRequest req, int connectTimeoutMs, int responseTimeoutMs)
    {
        using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        client.Connect(connectTimeoutMs);

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(req);
        byte[] lenBuf = BitConverter.GetBytes(payload.Length);
        var cts = new CancellationTokenSource(responseTimeoutMs);
        client.WriteAsync(lenBuf, 0, lenBuf.Length, cts.Token).GetAwaiter().GetResult();
        client.WriteAsync(payload, 0, payload.Length, cts.Token).GetAwaiter().GetResult();
        client.FlushAsync(cts.Token).GetAwaiter().GetResult();

        byte[] respLenBuf = ReadExactSync(client, 4, cts.Token);
        if (respLenBuf == null) throw new IOException("代理未返回数据");
        int len = BitConverter.ToInt32(respLenBuf, 0);
        if (len <= 0 || len > MaxMessageBytes) throw new IOException("代理响应长度非法");
        byte[] resp = ReadExactSync(client, len, cts.Token);
        if (resp == null) throw new IOException("代理响应读取不完整");
        return JsonSerializer.Deserialize<AgentReply>(resp);
    }

    private static byte[] ReadExactSync(Stream s, int count, CancellationToken ct)
    {
        byte[] buf = new byte[count];
        int off = 0;
        while (off < count)
        {
            var t = s.ReadAsync(buf, off, count - off, ct);
            int n = t.GetAwaiter().GetResult();
            if (n <= 0) return null;
            off += n;
        }
        return buf;
    }

    private static DateTime _lastLaunchAttempt = DateTime.MinValue;

    /// <summary>尝试通过高权限计划任务拉起常驻代理，并等待管道就绪（每次会话最多拉起一次常驻）</summary>
    public static bool TryEnsureAgentRunning(int waitMs = 12000)
    {
        if (IsPipeAlive(700)) return true;
        if (!KernelSetup.TaskExists(TaskName)) return false;

        lock (_cmdLaunchLock)
        {
            if (IsPipeAlive(500)) return true;
            if ((DateTime.Now - _lastLaunchAttempt).TotalSeconds > 20)
            {
                _lastLaunchAttempt = DateTime.Now;
                KernelSetup.RunTool("schtasks.exe", new[] { "/Run", "/TN", TaskName }, 10000, out _);
            }
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < waitMs)
            {
                Thread.Sleep(500);
                if (IsPipeAlive(600)) return true;
            }
            return false;
        }
    }

    private static readonly object _cmdLaunchLock = new();
}
