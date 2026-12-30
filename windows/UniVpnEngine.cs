using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace VPNSwitcher;

public sealed class CoreSession : IDisposable
{
    private TcpClient _c0, _c1, _c2;
    private NetworkStream _ns0, _ns1, _ns2;
    private readonly ConcurrentQueue<(uint[] h, byte[] b)> _q1 = new();
    private readonly object _sendLock = new();
    private readonly ManualResetEventSlim _portMre = new(false);
    private volatile int _csdkPort;
    public volatile bool Closed;

    public string ActiveProfile = "";
    public string ActiveUser = "";
    public string LastError = "";

    public CoreSession(string installPath)
    {
        ConnectCore(installPath);
    }

    private static byte[] MakeHeader(params uint[] vals)
    {
        byte[] b = new byte[24];
        for (int i = 0; i < 6; i++)
        {
            b[i * 4] = (byte)(vals[i] >> 24);
            b[i * 4 + 1] = (byte)(vals[i] >> 16);
            b[i * 4 + 2] = (byte)(vals[i] >> 8);
            b[i * 4 + 3] = (byte)vals[i];
        }
        return b;
    }

    private static byte[] ReadExact(NetworkStream s, int n)
    {
        byte[] buf = new byte[n];
        int off = 0;
        while (off < n)
        {
            int r = s.Read(buf, off, n - off);
            if (r <= 0) throw new IOException("socket closed");
            off += r;
        }
        return buf;
    }

    private static void WritePacket(NetworkStream s, uint h0, uint h1, uint h2, uint h3, uint h4, byte[] body)
    {
        byte[] h = MakeHeader(h0, h1, h2, h3, h4, (uint)(body?.Length ?? 0));
        byte[] all = new byte[h.Length + (body?.Length ?? 0)];
        Buffer.BlockCopy(h, 0, all, 0, h.Length);
        if (body != null && body.Length > 0) Buffer.BlockCopy(body, 0, all, h.Length, body.Length);
        s.Write(all, 0, all.Length);
        s.Flush();
    }

    private static void PutLe32(byte[] b, int o, uint v)
    {
        b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); b[o + 2] = (byte)(v >> 16); b[o + 3] = (byte)(v >> 24);
    }

    private static uint GetBe32(byte[] b, int o) =>
        ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];

    private static void PutLe16(byte[] b, int o, ushort v)
    {
        b[o] = (byte)v; b[o + 1] = (byte)(v >> 8);
    }

    private static void PutStr(byte[] b, int o, int maxLen, byte[] data)
    {
        int n = Math.Min(maxLen, data.Length);
        Array.Copy(data, 0, b, o, n);
    }

    private void ConnectCore(string installPath)
    {
        _c0 = new TcpClient("127.0.0.1", 29190) { NoDelay = true };
        _ns0 = _c0.GetStream();

        byte[] b = new byte[1056];
        PutStr(b, 0, 32, Encoding.UTF8.GetBytes(Environment.UserName));
        PutStr(b, 0x20, 512, Encoding.UTF8.GetBytes(installPath));
        WritePacket(_ns0, 2, 1, 2, 1, 0x10006, b);

        var t0 = new Thread(() =>
        {
            try
            {
                while (!Closed)
                {
                    byte[] h = ReadExact(_ns0, 24);
                    int blen = (int)GetBe32(h, 20);
                    byte[] bb = blen > 0 ? ReadExact(_ns0, blen) : Array.Empty<byte>();
                    if (bb.Length >= 4)
                    {
                        uint p = GetBe32(bb, 0);
                        if (p >= 1024 && p <= 65535)
                        {
                            _csdkPort = (int)p;
                            _portMre.Set();
                        }
                    }
                }
            }
            catch { }
        }) { IsBackground = true, Name = "S0-Reader" };
        t0.Start();

        if (!_portMre.Wait(TimeSpan.FromSeconds(18)) || _csdkPort == 0)
            throw new TimeoutException("未能从 PromoteService 获取 CS 端口（内核可能未正常拉起）");

        Thread.Sleep(600);
        _c1 = new TcpClient("127.0.0.1", _csdkPort) { NoDelay = true };
        _ns1 = _c1.GetStream();
        _c2 = new TcpClient("127.0.0.1", _csdkPort) { NoDelay = true };
        _ns2 = _c2.GetStream();
        WritePacket(_ns1, 2, 4, 1, 1, 65542, Array.Empty<byte>());
        WritePacket(_ns2, 2, 4, 2, 1, 65542, Array.Empty<byte>());

        var t1 = new Thread(() =>
        {
            try
            {
                while (!Closed)
                {
                    byte[] h = ReadExact(_ns1, 24);
                    uint[] v = new uint[6];
                    for (int i = 0; i < 6; i++) v[i] = GetBe32(h, i * 4);
                    byte[] bb = v[5] > 0 ? ReadExact(_ns1, (int)v[5]) : Array.Empty<byte>();
                    _q1.Enqueue((v, bb));
                }
            }
            catch { try { _q1.Enqueue((null, null)); } catch { } }
        }) { IsBackground = true, Name = "S1-Reader" };
        t1.Start();

        var t2 = new Thread(() =>
        {
            try
            {
                while (!Closed)
                {
                    byte[] h = ReadExact(_ns2, 24);
                    int blen = (int)GetBe32(h, 20);
                    if (blen > 0) ReadExact(_ns2, blen);
                }
            }
            catch { }
        }) { IsBackground = true, Name = "S2-Reader" };
        t2.Start();

        Thread.Sleep(300);
    }

    public (uint[] h, byte[] b) Rpc(uint h3, uint h4, byte[] body, int timeoutSec = 45)
    {
        if (Closed) throw new ObjectDisposedException("CoreSession");
        lock (_sendLock)
        {
            WritePacket(_ns1, 2, 4, 1, h3, h4, body ?? Array.Empty<byte>());
            DateTime deadline = DateTime.Now.AddSeconds(timeoutSec);
            while (DateTime.Now < deadline)
            {
                if (_q1.TryDequeue(out var item))
                {
                    if (item.h == null) throw new IOException("CS 连接已关闭");
                    if (item.h[3] == h3) return item;
                }
                else
                {
                    Thread.Sleep(30);
                }
            }
        }
        throw new TimeoutException($"RPC ({h3},{h4}) 超时");
    }

    public void ConnectProfile(UniProfile p, Action<string> log)
    {
        string cfgDir = UniProfile.FindUserConfigDir();
        p.GetGateway(cfgDir, out string host, out int port);
        if (string.IsNullOrEmpty(host)) throw new InvalidOperationException($"配置 {p.DisplayName} 未找到网关地址");
        string gw = $"{host}:{port}";
        UniProfile.SetLastAccessSession(p.ProfileName);

        // 1. 全局配置读（首次触发 CFM 初始化）
        var r = Rpc(9, 2, Array.Empty<byte>(), 30);
        log($"[UniVPN] 全局配置读取: 0x{r.h[4]:X}");

        // 2. 读取项目 Profile（文件名必须 GBK 编码）
        byte[] pb = new byte[64];
        PutStr(pb, 0, 64, UniProfile.Gbk.GetBytes(p.ProfileName));
        r = Rpc(9, 6, pb, 20);
        log($"[UniVPN] 加载配置 {p.ProfileName}: 0x{r.h[4]:X}");
        if (r.h[4] != 0xd000b) throw new InvalidOperationException($"读取配置文件 {p.ProfileName} 失败 (0x{r.h[4]:X})");

        // 3. 站点优选 (1,4)
        byte[] spb = new byte[2512];
        PutLe32(spb, 0, 1);
        PutStr(spb, 4, 255, Encoding.UTF8.GetBytes(gw));
        PutLe32(spb, 260, 1);
        PutStr(spb, 264, 127, Encoding.UTF8.GetBytes(host));
        PutLe16(spb, 264 + 128, (ushort)port);
        PutLe32(spb, 2504, 1);
        PutLe32(spb, 2508, 1);
        r = Rpc(1, 4, spb, 50);
        log($"[UniVPN] 站点优选 ({gw}): 0x{r.h[4]:X}");

        // 4. 获取站点列表 (1,19)
        r = Rpc(1, 19, new byte[24], 20);
        log($"[UniVPN] 获取站点列表: 0x{r.h[4]:X}");

        // 5. 线路选择 (1,18)
        byte[] lsb = new byte[160];
        PutLe32(lsb, 0, 1);
        PutStr(lsb, 4, 120, Encoding.UTF8.GetBytes(host));
        PutLe32(lsb, 132, (uint)port);
        r = Rpc(1, 18, lsb, 30);
        log($"[UniVPN] 线路选择: 0x{r.h[4]:X}");
        if (r.h[4] != 0x10004) throw new InvalidOperationException($"线路选择失败 (0x{r.h[4]:X})");

        // 6. 登录 (3,5)
        byte[] lb = new byte[2004];
        PutLe32(lb, 8, 1);
        PutLe32(lb, 12, 1);
        PutStr(lb, 1044, 200, Encoding.UTF8.GetBytes(gw));
        PutStr(lb, 1300, 200, Encoding.UTF8.GetBytes(p.User));
        PutStr(lb, 1844, 160, Encoding.UTF8.GetBytes(p.ProfileName));
        r = Rpc(3, 5, lb, 60);
        log($"[UniVPN] 登录 {p.DisplayName}: 0x{r.h[4]:X}");
        if (r.h[4] != 0x20000) throw new InvalidOperationException($"登录失败，返回码 0x{r.h[4]:X}（请检查密码/账号是否过期）");

        ActiveProfile = p.ProfileName;
        ActiveUser = p.User;

        // 7. CNEM 隧道启动 (5,10)
        r = Rpc(5, 10, new byte[64], 45);
        log($"[UniVPN] 隧道启动 CNEM: 0x{r.h[4]:X}");
        if (r.h[4] != 0x70000) throw new InvalidOperationException($"隧道启动失败 (0x{r.h[4]:X})");

        Thread.Sleep(2000);
    }

    public bool Logout()
    {
        bool ok = false;
        try
        {
            if (!Closed)
            {
                var r = Rpc(3, 8, new byte[64], 20);
                ok = r.h[4] == 0xa0000;
            }
        }
        catch { }
        ActiveProfile = "";
        ActiveUser = "";
        return ok;
    }

    public void Dispose()
    {
        Closed = true;
        try { _ns0?.Close(); _c0?.Close(); } catch { }
        try { _ns1?.Close(); _c1?.Close(); } catch { }
        try { _ns2?.Close(); _c2?.Close(); } catch { }
    }
}

public class UniVpnManager
{
    private readonly object _lock = new();
    private CoreSession _session;
    private Process _holderProc;
    public string BusyText { get; private set; } = "";

    public string InstallPath
    {
        get
        {
            string exeDir = AppContext.BaseDirectory;
            string bundled = Path.Combine(exeDir, "kernel");
            if (File.Exists(Path.Combine(bundled, "serviceclient", "UniVPNCS.exe"))) return bundled;
            string official = @"C:\Program Files (x86)\UniVPN";
            if (File.Exists(Path.Combine(official, "serviceclient", "UniVPNCS.exe"))) return official;
            string official64 = @"C:\Program Files\UniVPN";
            if (File.Exists(Path.Combine(official64, "serviceclient", "UniVPNCS.exe"))) return official64;
            return bundled;
        }
    }

    public CoreSession Session => _session;

    public static bool IsServiceRunning(string name)
    {
        try
        {
            using var sc = Process.Start(new ProcessStartInfo("sc.exe", $"query \"{name}\"")
            {
                RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true
            });
            string outp = sc.StandardOutput.ReadToEnd();
            sc.WaitForExit(4000);
            return sc.ExitCode == 0 && outp.Contains("RUNNING");
        }
        catch { return false; }
    }

    public static bool ServiceExists(string name)
    {
        try
        {
            using var sc = Process.Start(new ProcessStartInfo("sc.exe", $"query \"{name}\"")
            {
                RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true
            });
            sc.StandardOutput.ReadToEnd();
            sc.WaitForExit(4000);
            return sc.ExitCode == 0;
        }
        catch { return false; }
    }

    private void RunElevatedBat(string batPath)
    {
        var psi = new ProcessStartInfo("cmd.exe", $"/c \"{batPath}\"")
        {
            Verb = "runas", UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(batPath)
        };
        using var p = Process.Start(psi);
        p?.WaitForExit(120000);
    }

    public void EnsureKernelReady(Action<string> log)
    {
        string ip = InstallPath;
        if (!File.Exists(Path.Combine(ip, "serviceclient", "UniVPNCS.exe")))
            throw new DirectoryNotFoundException($"找不到 UniVPN 内核文件，请将 kernel 目录放在程序同级目录：{ip}");

        if (!ServiceExists("UniVPNService"))
        {
            log("[UniVPN] 检测到尚未安装 UniVPN 内核服务，正在通过系统授权安装随包内核服务与驱动...");
            string bat = Path.Combine(AppContext.BaseDirectory, "安装内核服务.bat");
            if (File.Exists(bat)) RunElevatedBat(bat);
            if (!ServiceExists("UniVPNService"))
                throw new InvalidOperationException("内核服务安装未完成（需要管理员权限）");
        }
        else if (!IsServiceRunning("UniVPNService"))
        {
            log("[UniVPN] 正在启动 UniVPNService 服务...");
            using (var p = Process.Start(new ProcessStartInfo("sc.exe", "start UniVPNService") { UseShellExecute = false, CreateNoWindow = true }))
            { p?.WaitForExit(8000); }
            if (!IsServiceRunning("UniVPNService"))
            {
                string bat = Path.Combine(AppContext.BaseDirectory, "安装内核服务.bat");
                if (File.Exists(bat)) RunElevatedBat(bat);
            }
            Thread.Sleep(1500);
        }

        // 确保存在一个名为 UniVPN.exe 的用户进程供 PromoteService 复制 token（优先借用已有进程，否则拉起我们自己的隐藏 holder）
        bool anyUniUi = Process.GetProcessesByName("UniVPN").Length > 0;
        if (!anyUniUi && (_holderProc == null || _holderProc.HasExited))
        {
            string holderDir = Path.Combine(AppContext.BaseDirectory, ".token-holder");
            Directory.CreateDirectory(holderDir);
            string holderExe = Path.Combine(holderDir, "UniVPN.exe");
            string selfExe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(selfExe) || !File.Exists(selfExe)) selfExe = Application.ExecutablePath;
            if (!File.Exists(holderExe) || new FileInfo(holderExe).Length != new FileInfo(selfExe).Length)
                File.Copy(selfExe, holderExe, true);
            _holderProc = Process.Start(new ProcessStartInfo(holderExe, "--token-holder")
            {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
            });
            log("[UniVPN] 已启动轻量身份占位进程（无窗口，退出连接时自动回收）");
            Thread.Sleep(500);
        }
    }

    private void StopHolderIfOurs()
    {
        try
        {
            if (_holderProc != null && !_holderProc.HasExited)
            {
                string p = _holderProc.MainModule?.FileName ?? "";
                if (p.IndexOf(".token-holder", StringComparison.OrdinalIgnoreCase) >= 0)
                    _holderProc.Kill();
            }
        }
        catch { }
        _holderProc = null;
    }

    public string Connect(string selector, Action<string> log)
    {
        lock (_lock)
        {
            Trace.Write("Mgr.Connect enter: " + selector);
            var profiles = UniProfile.LoadProfiles();
            Trace.Write("Profiles loaded: " + profiles.Count);
            if (profiles.Count == 0)
                throw new InvalidOperationException("本地没有找到任何 UniVPN 项目配置。请先导入配置备份，或用官方客户端添加一次配置。");

            UniProfile target = MatchProfile(profiles, selector);
            if (target == null)
                throw new InvalidOperationException($"未匹配到项目 '{selector}'。可用项目：\n" + string.Join("\n", profiles.Select(p => "  " + p.DisplayName)));

            try
            {
                BusyText = $"正在连接 {target.DisplayName}…";
                // 若当前已有可用内核会话，优先在同一进程内原地切换（不重启内核、不换驱动）
                if (_session != null && !(_session.Closed))
                {
                    if (_session.ActiveProfile == target.ProfileName && _session.ActiveUser == target.User)
                        return $"已是当前在线项目：{target.DisplayName}";

                    try
                    {
                        log("[UniVPN] 断开当前项目并原地切换…");
                        _session.Logout();
                        Thread.Sleep(2500);
                        EnsureKernelReady(log);
                        _session.ConnectProfile(target, log);
                        return $"已切换到：{target.DisplayName}";
                    }
                    catch (Exception ex)
                    {
                        log($"[UniVPN] 原地切换未完成 ({ex.Message})，改为重启内核连接…");
                        try { _session.Dispose(); } catch { }
                        _session = null;
                        StopHolderIfOurs();
                        Thread.Sleep(3500);
                    }
                }

                // 全新拉起内核
                for (int attempt = 1; attempt <= 2; attempt++)
                {
                    try
                    {
                        Trace.Write("EnsureKernelReady start");
                        EnsureKernelReady(log);
                        Trace.Write("EnsureKernelReady done");
                        _session?.Dispose();
                        Trace.Write("CoreSession ctor start InstallPath=" + InstallPath);
                        _session = new CoreSession(InstallPath);
                        Trace.Write("CoreSession ctor done, ConnectProfile start");
                        _session.ConnectProfile(target, l => { log(l); Trace.Write(l); });
                        Trace.Write("ConnectProfile done");
                        return $"已连接：{target.DisplayName}";
                    }
                    catch
                    {
                        _session?.Dispose();
                        _session = null;
                        if (attempt == 2) throw;
                        log("[UniVPN] 首次连接失败，清理后重试一次…");
                        Thread.Sleep(3500);
                    }
                }
                return "";
            }
            finally
            {
                BusyText = "";
            }
        }
    }

    public string Disconnect()
    {
        lock (_lock)
        {
            BusyText = "正在断开 UniVPN…";
            try
            {
                if (_session != null)
                {
                    bool ok = _session.Logout();
                    _session.Dispose();
                    _session = null;
                    // 关闭 socket 后 CS 自行退出；回收 token-holder
                    Task.Run(async () => { await Task.Delay(4000); StopHolderIfOurs(); });
                    return ok ? "已断开 UniVPN" : "已关闭连接（内核进程自动退出）";
                }
                return "UniVPN 当前未连接";
            }
            finally
            {
                BusyText = "";
            }
        }
    }

    public void CleanupOnExit()
    {
        lock (_lock)
        {
            try { if (_session != null) { _session.Logout(); _session.Dispose(); } } catch { }
            _session = null;
            StopHolderIfOurs();
        }
    }

    private static UniProfile MatchProfile(List<UniProfile> profiles, string selector)
    {
        if (string.IsNullOrWhiteSpace(selector)) return null;
        selector = selector.Trim();
        if (int.TryParse(selector, out int idx))
        {
            var byIdx = profiles.FirstOrDefault(p => p.SessionIndex == idx);
            if (byIdx != null) return byIdx;
            if (idx >= 1 && idx <= profiles.Count) return profiles[idx - 1];
        }
        return profiles.FirstOrDefault(p => string.Equals(p.DisplayName, selector, StringComparison.OrdinalIgnoreCase))
            ?? profiles.FirstOrDefault(p => string.Equals(p.ProfileName, selector, StringComparison.OrdinalIgnoreCase))
            ?? profiles.FirstOrDefault(p => string.Equals(Path.GetFileNameWithoutExtension(p.ProfileName), selector, StringComparison.OrdinalIgnoreCase))
            ?? profiles.FirstOrDefault(p => string.Equals(p.User, selector, StringComparison.OrdinalIgnoreCase));
    }

    public (bool connected, string desc, string tapIp) GetUniStatus()
    {
        lock (_lock)
        {
            string tap = FindTapIp();
            if (_session != null && !_session.Closed && !string.IsNullOrEmpty(_session.ActiveProfile))
                return (true, $"UniVPN：已连接 {_session.ActiveProfile} ({_session.ActiveUser})" + (string.IsNullOrEmpty(tap) ? "" : $" [{tap}]"), tap);
            return (false, "UniVPN：未连接（无界面内核）", tap);
        }
    }

    public static string FindTapIp()
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                string desc = (ni.Description ?? "") + " " + (ni.Name ?? "");
                if (desc.IndexOf("TAP", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    desc.IndexOf("UniVPN", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                            return ua.Address.ToString();
                    }
                }
            }
        }
        catch { }
        return "";
    }

    public static (bool connected, string desc) GetINodeStatus()
    {
        string ip = "";
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                string name = ni.Name ?? "";
                string desc = ni.Description ?? "";
                if ((name.IndexOf("iNode", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     desc.IndexOf("iNode", StringComparison.OrdinalIgnoreCase) >= 0) &&
                    ni.OperationalStatus == OperationalStatus.Up)
                {
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                            ip = ua.Address.ToString();
                    }
                }
            }
        }
        catch { }
        return string.IsNullOrEmpty(ip) ? (false, "iNode：未连接") : (true, $"iNode：已连接 [{ip}]（与 UniVPN 共存）");
    }

    public static string FindINodeClientExe()
    {
        string[] candidates =
        {
            @"C:\Program Files (x86)\iNode\iNode Client\iNode Client.exe",
            @"C:\Program Files\iNode\iNode Client\iNode Client.exe"
        };
        foreach (string c in candidates) if (File.Exists(c)) return c;
        return "";
    }
}

