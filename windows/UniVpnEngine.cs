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
using System.Text.RegularExpressions;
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

    /// <summary>
    /// 新增 UniVPN 连接：写网关 ini + 占空 Session 槽位，调用厂家 CS 的 rpc(9,3) 加密明文密码生成 ProfileInfo。
    /// 失败自动回滚 ini 与网关文件；若借用已有内核会话保存则不影响当前隧道。
    /// </summary>
    public string AddSession(string name, string gateway, string user, string password, bool autoLogin = true, Action<string> log = null)
        {
            log = log ?? (_ => { });
            name = (name ?? "").Trim();
            gateway = (gateway ?? "").Trim();
            user = (user ?? "").Trim();
            if (name.Length == 0 || gateway.Length == 0 || user.Length == 0 || string.IsNullOrEmpty(password))
                throw new ArgumentException("名称、网关、用户名、密码均不能为空");
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains(".."))
                throw new ArgumentException("项目名称包含非法字符");

            string cfgDir = UniProfile.FindUserConfigDir();
            string csDir = ResolveCsUserDir(cfgDir);
            log($"本地配置目录：{cfgDir}；CS 内核配置目录：{csDir}");

            var existNames = UniProfile.LoadProfiles().Select(p => p.ProfileName).ToList();
            string csSys = Path.Combine(csDir, "sysconfig.ini");
            string localSys = Path.Combine(cfgDir, "sysconfig.ini");
            byte[] csOrigBytes = File.Exists(csSys) ? File.ReadAllBytes(csSys) : null;
            string csOrig = csOrigBytes != null ? UniProfile.Gbk.GetString(csOrigBytes) : "";

            // 同时检查 CS 内核 ini 内是否已有同名项目
            foreach (Match m in Regex.Matches(csOrig, @"(?m)^\s*ProfileName\s*=\s*([^\r\n]+)"))
            {
                string pn = m.Groups[1].Value.Trim();
                if (pn.Length > 0 && string.Equals(pn, name + ".ini", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException($"已存在同名 UniVPN 项目「{name}」");
            }
            if (existNames.Any(n => string.Equals(Path.GetFileNameWithoutExtension(n), name, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException($"已存在同名 UniVPN 项目「{name}」");

            // 选一个空闲 Session 槽位（CS 内核与本地共用同一槽位号，便于按名/按槽位一致加载）
            int slot = FindFreeSessionSlot(csOrig, csDir);

            string connName = name + ".ini";
            string profileBody = BuildSessionBlock(slot, connName, user, password, gateway, autoLogin);
            string updatedCs = UpsertSessionBlock(csOrig, slot, profileBody);

            // 先写厂家网关 ini 到 CS 配置目录与临时 config
            string csCfgIni = Path.Combine(csDir, "config", connName);
            Directory.CreateDirectory(Path.Combine(csDir, "config"));
            byte[] gwBytes = BuildGatewayIniFromTemplate(cfgDir, gateway);
            File.WriteAllBytes(csCfgIni, gwBytes);
            File.WriteAllBytes(csSys, UniProfile.Gbk.GetBytes(updatedCs));

            CoreSession tempSession = null;
            try
            {
                
                if (_session == null || _session.Closed)
                {
                    log("内核未运行，按标准链路临时拉起内核（含用户令牌占位）…");
                    EnsureKernelReady(log);
                    System.Threading.Thread.Sleep(1500);
                    tempSession = new CoreSession(InstallPath);
                    System.Threading.Thread.Sleep(1000);
                }
                CoreSession s = tempSession ?? _session;

                // 模块 9 全局初始化（部分版本需先调用；已初始化返回错误码不影响后续）
                try { var r2 = s.Rpc(9, 2, Array.Empty<byte>(), 8); log($"内核全局初始化(9,2)返回：{(r2.h != null && r2.h.Length > 4 ? "0x" + r2.h[4].ToString("x") : "?")}"); }
                catch (Exception ex) { log("内核全局初始化(9,2)跳过：" + ex.Message); }

                // Windows CS(10781.19) Rpc(9,3) 会话凭据写入包结构（逆向自 0x42eaa0 + 0x49f9a0 字节序翻转）：
                // [0],[4],[8] 三个 int32 由内核入口做 bswap，故按大端写入：RemPwd 在偏移 4、AutoLogin 在偏移 8；
                // LastLoginAddr 偏移 0x0c(12)、ProfileName 偏移 0x9c(156)、ProfileUser 偏移 0x121(289)、明文密码 偏移 0x221(545)。
                byte[] b = new byte[808];
                putBE32(b, 0, 1);                     // ConnectType / SSL = 1
                putBE32(b, 4, 1);                     // RemPwd = 1（为 1 内核才加密保存密码）
                putBE32(b, 8, autoLogin ? 1 : 0);     // AutoLogin
                WriteStrGbk(b, 0x0c, 140, GatewayHostOnly(gateway));
                WriteStrGbk(b, 0x9c, 128, connName);
                WriteStrGbk(b, 0x121, 128, user);
                WriteStrGbk(b, 0x221, 120, password);

                log($"发送会话凭据加密请求 (9,3)（槽位 Session{slot}）…");

                var r = s.Rpc(9, 3, b, 25);
                log($"完整返回头：{string.Join(",", r.h ?? Array.Empty<uint>())} bodyLen={(r.b != null ? r.b.Length : -1)}");
                log($"内核返回码：{(r.h != null && r.h.Length > 4 ? "0x" + r.h[4].ToString("x") : "?")}");
                if (r.h == null || r.h.Length < 5 || r.h[4] != 0xd0004)
                    throw new InvalidOperationException($"写入会话配置(9,3)返回非预期值 0x{(r.h != null && r.h.Length > 4 ? r.h[4].ToString("x") : "0")}");

                // 等待并校验 CS 内核落盘的 sysconfig.ini 中目标槽位 ProfileInfo 非空
                string csNow = "";
                string encProfileInfo = "";
                for (int i = 0; i < 20; i++)
                {
                    System.Threading.Thread.Sleep(250);
                    csNow = UniProfile.Gbk.GetString(File.ReadAllBytes(csSys));
                    Match m = Regex.Match(csNow, @"(?ms)^\[Session" + slot + @"\]\s*\r?\n.*?(?=^\[|\z)");
                    if (m.Success)
                    {
                        Match pi = Regex.Match(m.Value, @"ProfileInfo\s*=\s*([0-9A-Fa-f]+)");
                        if (pi.Success && pi.Groups[1].Value.Length >= 16)
                        {
                            encProfileInfo = pi.Groups[1].Value;
                            break;
                        }
                    }
                }
                if (encProfileInfo.Length == 0)
                    throw new InvalidOperationException("内核未在 sysconfig.ini 生成 ProfileInfo（请检查槽位或内核版本）");
                log($"密码已由厂家内核加密写入 ProfileInfo（{encProfileInfo.Length} 位十六进制）。");

                // 将内核更新后的 Session 槽位原样镜像到切换器列表读取的本地 sysconfig.ini
                if (!string.Equals(Path.GetFullPath(csSys), Path.GetFullPath(localSys), StringComparison.OrdinalIgnoreCase))
                {
                    Match cm = Regex.Match(csNow, @"(?ms)^\[Session" + slot + @"\]\s*\r?\n.*?(?=^\[|\z)");
                    string localTxt = File.Exists(localSys) ? UniProfile.Gbk.GetString(File.ReadAllBytes(localSys)) : "";
                    localTxt = UpsertSessionBlock(localTxt, slot, cm.Value.TrimEnd('\r', '\n'));
                    File.WriteAllBytes(localSys, UniProfile.Gbk.GetBytes(localTxt));
                    string localCfgIni = Path.Combine(cfgDir, "config", connName);
                    Directory.CreateDirectory(Path.Combine(cfgDir, "config"));
                    File.WriteAllBytes(localCfgIni, gwBytes);
                }
                log($"新增成功：{name}（已保存加密密码，随时可一键连接）");
                return "已新增 UniVPN 项目「" + name + "」";
            }
            catch
            {
                // 回滚 CS 内核 ini 与新建的配置文件
                try { if (csOrigBytes != null) File.WriteAllBytes(csSys, csOrigBytes); } catch { }
                try { if (File.Exists(csCfgIni)) File.Delete(csCfgIni); } catch { }
                throw;
            }
            finally
            {
                if (tempSession != null)
                {
                    // 仅关闭控制 socket 让内核自行优雅退出；4 秒后回收我们启动的占位进程
                    try { tempSession.Dispose(); } catch { }
                    System.Threading.Tasks.Task.Run(async () => { await System.Threading.Tasks.Task.Delay(4000); StopHolderIfOurs(); });
                }
            }
        }

        private static string GatewayHostOnly(string gw)
        {
            var m = Regex.Match(gw ?? "", @"^[^:/\s]+");
            return m.Success ? m.Value : (gw ?? "").Trim();
        }

        private static void putBE32(byte[] b, int off, int val)
        {
            uint v = unchecked((uint)val);
            b[off] = (byte)(v >> 24); b[off + 1] = (byte)(v >> 16); b[off + 2] = (byte)(v >> 8); b[off + 3] = (byte)v;
        }

        private static byte[] BuildGatewayIniFromTemplate(string cfgDir, string gateway)
        {
            string host = GatewayHostOnly(gateway);
            int port = 443;
            Match pm = Regex.Match(gateway ?? "", @"[:/](\d{2,5})$");
            if (pm.Success) port = int.Parse(pm.Groups[1].Value);
            foreach (var dir in new[] { Path.Combine(cfgDir, "config"), Path.Combine(ResolveCsUserDir(cfgDir), "config") })
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var f in Directory.GetFiles(dir, "*.ini"))
                {
                    try
                    {
                        string t = UniProfile.Gbk.GetString(File.ReadAllBytes(f));
                        if (!Regex.IsMatch(t, @"(?m)^GatewayAddress\s*=\s*\S+")) continue;
                        t = Regex.Replace(t, @"(?m)^(GatewayAddress\s*=\s*).*?$", "${1}" + host);
                        t = Regex.Replace(t, @"(?m)^(GatewayPort\s*=\s*).*?$", "${1}" + port.ToString());
                        if (Regex.IsMatch(t, @"(?m)^Description\s*="))
                            t = Regex.Replace(t, @"(?m)^(Description\s*=\s*).*?$", "${1}" + host);
                        return UniProfile.Gbk.GetBytes(t);
                    }
                    catch { }
                }
            }
            string min = $"[GLOBAL]\r\nGatewayAddress={host}\r\nGatewayPort={port}\r\nTunnelMode=1\r\n";
            return UniProfile.Gbk.GetBytes(min);
        }

        private static int FindFreeSessionSlot(string sysTxt, string csDir)
        {
            var used = new HashSet<int>();
            foreach (Match m in Regex.Matches(sysTxt, @"(?m)^\[Session(\d+)\]"))
                used.Add(int.Parse(m.Groups[1].Value));
            // 有槽位但 ProfileName 为空的优先
            foreach (Match m in Regex.Matches(sysTxt, @"(?ms)^\[Session(\d+)\]\s*\r?\n.*?(?=^\[|\z)"))
            {
                int id = int.Parse(m.Groups[1].Value);
                Match pm = Regex.Match(m.Value, @"(?m)^\s*ProfileName\s*=\s*([^\r\n]*)");
                string pv = pm.Success ? pm.Groups[1].Value.Trim() : "";
                if (pv.Length == 0)
                {
                    // 排除多行续写造成的误判：ProfileName 同行右侧为空即视为空槽位
                    if (Regex.IsMatch(m.Value, @"(?m)^ProfileName\s*=\s*(\r?$|$)")) return id;
                }
            }
            for (int i = 0; i < 128; i++) if (!used.Contains(i)) return i;
            throw new InvalidOperationException("Session 槽位已满");
        }

        private static string BuildSessionBlock(int slot, string connName, string user, string password, string gateway, bool autoLogin)
        {
            // 初始占位块（RemPwd/ProfileInfo 由随后 Rpc(9,3) 让厂家内核覆写）
            return "[Session" + slot + "]\r\n" +
                   "ConnectType = 1\r\n" +
                   "ProfileName = " + connName + "\r\n" +
                   "ProfileUser = " + user + "\r\n" +
                   "ProfileInfo = \r\n" +
                   "LastLoginAddr = " + GatewayHostOnly(gateway) + "\r\n" +
                   "RemPwd = 1\r\n" +
                   "AutoLogin = " + (autoLogin ? "1" : "0") + "\r\n";
        }

        private static string UpsertSessionBlock(string sysTxt, int slot, string newBlock)
        {
            string header = $"[Session{slot}]";
            var lines = sysTxt.Replace("\r\n", "\n").Split('\n');
            int start = -1, end = -1;
            for (int i = 0; i < lines.Length; i++)
            {
                string t = lines[i].Trim();
                if (t.StartsWith("[") && t.EndsWith("]"))
                {
                    if (string.Equals(t, header, StringComparison.OrdinalIgnoreCase)) { start = i; continue; }
                    if (start >= 0 && i > start) { end = i; break; }
                }
            }
            if (start >= 0 && end < 0) end = lines.Length;
            var newLines = newBlock.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
            if (start >= 0)
            {
                var result = new List<string>();
                for (int i = 0; i < start; i++) result.Add(lines[i]);
                result.AddRange(newLines);
                for (int i = end; i < lines.Length; i++) result.Add(lines[i]);
                return string.Join("\r\n", result).TrimEnd('\r', '\n') + "\r\n";
            }
            else
            {
                return sysTxt.TrimEnd('\r', '\n') + "\r\n" + string.Join("\r\n", newLines) + "\r\n";
            }
        }

        private static string ResolveCsUserDir(string fallbackCfgDir)
        {
            try
            {
                string up = Environment.GetEnvironmentVariable("USERPROFILE") ?? "";
                string upDir = Path.Combine(up, "AppData", "Roaming", "UniVPN");
                string defDir = Path.Combine("C:\\Users", Environment.UserName, "AppData", "Roaming", "UniVPN");
                string bestDir = fallbackCfgDir;
                DateTime bestTime = DateTime.MinValue;
                foreach (var c in new[] { upDir, defDir, fallbackCfgDir })
                {
                    if (string.IsNullOrEmpty(c) || !Directory.Exists(Path.Combine(c, "log"))) continue;
                    foreach (var f in Directory.GetFiles(Path.Combine(c, "log"), "UniVPN_UniVPNCS_*.log"))
                    {
                        DateTime wt = File.GetLastWriteTime(f);
                        string txt;
                        try { txt = File.ReadAllText(f, Encoding.Default); } catch { continue; }
                        var ms = Regex.Matches(txt, @"UserPath:\s*([^\r\n]+)");
                        if (ms.Count > 0)
                        {
                            string dir = ms[ms.Count - 1].Groups[1].Value.Trim();
                            if (Directory.Exists(dir) && File.Exists(Path.Combine(dir, "sysconfig.ini")) && wt >= bestTime)
                            { bestTime = wt; bestDir = dir; }
                        }
                    }
                }
                if (bestTime == DateTime.MinValue && Directory.Exists(upDir) && File.Exists(Path.Combine(upDir, "sysconfig.ini")))
                    bestDir = upDir;
                return bestDir;
            }
            catch { return fallbackCfgDir; }
        }

private static void WriteStrGbk(byte[] b, int off, int maxLen, string s)
    {
        byte[] data = UniProfile.Gbk.GetBytes(s ?? "");
        int n = Math.Min(maxLen - 1, data.Length);
        Array.Clear(b, off, maxLen);
        Array.Copy(data, 0, b, off, n);
    }

    private void RefreshProfilesAfterAdd()
    {
        // 预留：通知列表刷新（界面每次打开菜单都会重新读取 UniProfile.LoadProfiles）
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

