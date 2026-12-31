using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace VPNSwitcher;

public class TrayAppContext : ApplicationContext
{
    private readonly NotifyIcon _tray;
    private readonly ContextMenuStrip _menu;
    private readonly UniVpnManager _mgr = new();
    private readonly System.Windows.Forms.Timer _timer;
    private readonly CancellationTokenSource _cts = new();
    private readonly Form _uiInvoker;
    private Icon _iconOk, _iconIdle;
    private volatile bool _menuOpen = false;
    private volatile bool _busy = false;
    private string _lastNotice = "就绪";

    public TrayAppContext()
    {
        _uiInvoker = new Form { ShowInTaskbar = false, WindowState = FormWindowState.Minimized, FormBorderStyle = FormBorderStyle.FixedToolWindow };
        _ = _uiInvoker.Handle; // 强制在主 UI 线程创建句柄，确保 InvokeRequired/BeginInvoke 正确跨线程封送
        TransitionHud.UiInvoke = UiInvoke;

        _iconOk = MakeDotIcon(Color.FromArgb(46, 204, 113));
        _iconIdle = MakeDotIcon(Color.FromArgb(149, 165, 166));

        _menu = new ContextMenuStrip();
        _menu.Opening += (s, e) => { _menuOpen = true; RefreshMenuInternal(); };
        _menu.Closed += (s, e) => { _menuOpen = false; };

        _tray = new NotifyIcon
        {
            Icon = _iconIdle,
            Text = "VPN 切换器",
            ContextMenuStrip = _menu,
            Visible = true
        };
        _tray.DoubleClick += (s, e) => ShowBalloon("VPN 切换器状态", StatusSummary());

        RefreshMenuInternal();
        _ = Task.Run(() => IpcServerLoop(_cts.Token));

        _timer = new System.Windows.Forms.Timer { Interval = 5000 };
        _timer.Tick += (s, e) => RefreshMenu();
        _timer.Start();
    }

    private static Icon MakeDotIcon(Color color)
    {
        var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var brush = new SolidBrush(color);
            g.FillEllipse(brush, 2, 2, 28, 28);
            using var pen = new Pen(Color.FromArgb(60, 60, 60), 1.5f);
            g.DrawEllipse(pen, 2, 2, 28, 28);
        }
        IntPtr h = bmp.GetHicon();
        Icon ico = (Icon)Icon.FromHandle(h).Clone();
        DestroyIcon(h);
        bmp.Dispose();
        return ico;
    }

    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr handle);

    public void UiInvoke(Action a)
    {
        try
        {
            if (_uiInvoker.IsDisposed) return;
            if (_uiInvoker.InvokeRequired) _uiInvoker.BeginInvoke(a);
            else a();
        }
        catch { }
    }

    public string StatusSummary()
    {
        var u = _mgr.GetUniStatus();
        var i = UniVpnManager.GetINodeStatus();
        string s = _mgr.BusyText.Length > 0 ? $"状态：{_mgr.BusyText}\n" : "";
        return s + u.desc + "\n" + i.desc + $"\n{_lastNotice}";
    }

    public void RefreshMenu()
    {
        if (_menuOpen) return;
        UiInvoke(RefreshMenuInternal);
    }

    private void RefreshMenuInternal()
    {
        if (_menuOpen && _menu.Items.Count > 0) return;

        var u = _mgr.GetUniStatus();
        var i = UniVpnManager.GetINodeStatus();
        _tray.Icon = (u.connected || i.connected) ? _iconOk : _iconIdle;
        string tip = "VPN 切换器 | " + (u.connected ? "UniVPN 已连接" : "UniVPN 未连接") + " | " + (i.connected ? "iNode 在线" : "iNode 离线");
        _tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;

        _menu.SuspendLayout();
        _menu.Items.Clear();

        _menu.Items.Add(new ToolStripLabel(u.desc + (string.IsNullOrEmpty(_mgr.BusyText) ? "" : $"  （{_mgr.BusyText}）")) { Enabled = false });
        _menu.Items.Add(new ToolStripLabel(i.desc) { Enabled = false });
        _menu.Items.Add(new ToolStripSeparator());

        _menu.Items.Add(new ToolStripLabel("UniVPN 项目（无界面内核，同一时间仅一个项目在线）：") { Enabled = false });
        var profiles = UniProfile.LoadProfiles();
        if (profiles.Count == 0)
        {
            _menu.Items.Add(new ToolStripMenuItem("（未找到本地配置，请点击下方“导入配置备份”）") { Enabled = false });
        }
        foreach (var p in profiles)
        {
            bool active = _mgr.Session != null && !_mgr.Session.Closed &&
                          _mgr.Session.ActiveProfile == p.ProfileName && _mgr.Session.ActiveUser == p.User;
            string label = (active ? "✔ " : "   ") + p.DisplayName + (active ? "（点击断开）" : "");
            var item = new ToolStripMenuItem(label) { Enabled = !_busy };
            string sel = p.DisplayName;
            bool isActive = active;
            item.Click += (s, e) =>
            {
                if (isActive) DoDisconnect();
                else DoConnect(sel);
            };
            _menu.Items.Add(item);
        }

        var discItem = new ToolStripMenuItem("断开 UniVPN") { Enabled = !_busy && u.connected };
        discItem.Click += (s, e) => DoDisconnect();
        _menu.Items.Add(discItem);

        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(new ToolStripLabel("iNode（无界面内核直控，可与 UniVPN 同时在线）：") { Enabled = false });
        try
        {
            var inoScenes = INodeKernel.ListScenes();
            string lastIno = INodeKernel.GetLastScene();
            if (inoScenes.Count == 0)
            {
                _menu.Items.Add(new ToolStripMenuItem("（暂无 iNode 场景，点击下方“新增 iNode 场景…”添加）") { Enabled = false });
            }
            foreach (var s in inoScenes)
            {
                bool activeIno = i.connected && (string.Equals(lastIno, s.SceneName, StringComparison.OrdinalIgnoreCase) ||
                    (string.IsNullOrEmpty(lastIno) && inoScenes.Count == 1));
                string label = (activeIno ? "✔ " : "   ") + s.SceneName + (activeIno ? "（点击断开）" : string.IsNullOrEmpty(s.Gateway) ? "" : $"  [{s.Gateway}]");
                var item = new ToolStripMenuItem(label) { Enabled = !_busy };
                string selIno = s.SceneName;
                bool isInoActive = activeIno;
                item.Click += (s, e) =>
                {
                    if (isInoActive) DoINodeDisconnect();
                    else DoINodeConnect(selIno);
                };
                _menu.Items.Add(item);
            }

            var discIno = new ToolStripMenuItem("断开 iNode") { Enabled = !_busy && i.connected };
            discIno.Click += (s, e) => DoINodeDisconnect();
            _menu.Items.Add(discIno);
        }
        catch (Exception ex)
        {
            _menu.Items.Add(new ToolStripMenuItem("读取 iNode 场景异常：" + ex.Message) { Enabled = false });
        }
        string inoExe = UniVpnManager.FindINodeClientExe();
        if (inoExe.Length > 0)
        {
            var openOfficial = new ToolStripMenuItem("打开官方 iNode 界面（可选）") { Enabled = !_busy };
            openOfficial.Click += (s, e) =>
            {
                try { Process.Start(new ProcessStartInfo(inoExe) { UseShellExecute = true }); } catch (Exception ex) { ShowBalloon("打开失败", ex.Message); }
            };
            _menu.Items.Add(openOfficial);
        }

        var setupKernels = new ToolStripMenuItem("安装/修复内核服务与驱动（一次 UAC）…") { Enabled = !_busy };
        setupKernels.Click += (s, e) => DoSetupKernels();
        _menu.Items.Add(setupKernels);

        _menu.Items.Add(new ToolStripSeparator());
        var refreshItem = new ToolStripMenuItem("刷新配置列表") { Enabled = !_busy };
        refreshItem.Click += (s, e) => { RefreshMenu(); ShowBalloon("刷新完成", StatusSummary()); };
        _menu.Items.Add(refreshItem);

        var exportItem = new ToolStripMenuItem("导出 UniVPN 配置备份…") { Enabled = !_busy };
        exportItem.Click += (s, e) => ExportBackup();
        _menu.Items.Add(exportItem);

        var importItem = new ToolStripMenuItem("导入 UniVPN 配置备份…") { Enabled = !_busy };
        importItem.Click += (s, e) => ImportBackup();
        _menu.Items.Add(importItem);

        _menu.Items.Add(new ToolStripSeparator());
        var addUniItem = new ToolStripMenuItem("新增 UniVPN 项目…") { Enabled = !_busy };
        addUniItem.Click += (s, e) => ShowAddConnectionForm("uni");
        _menu.Items.Add(addUniItem);
        var addINodeItem = new ToolStripMenuItem("新增 iNode 场景…") { Enabled = !_busy };
        addINodeItem.Click += (s, e) => ShowAddConnectionForm("inode");
        _menu.Items.Add(addINodeItem);

        var autoItem = new ToolStripMenuItem("开机自动启动") { Checked = IsAutoStartEnabled() };
        autoItem.Click += (s, e) => ToggleAutoStart(autoItem.Checked = !autoItem.Checked);
        _menu.Items.Add(autoItem);

        var exitItem = new ToolStripMenuItem("退出（断开 UniVPN 并清理后台）");
        exitItem.Click += (s, e) => ExitApp();
        _menu.Items.Add(exitItem);

        _menu.ResumeLayout();
    }

    public void DoConnect(string selector)
    {
        if (_busy) return;
        _busy = true;
        _lastNotice = "正在连接…";
        TransitionHud.ShowProgress($"正在连接 UniVPN：{selector}", "正在建立安全隧道，请稍候…", HudAccent.Blue);
        RefreshMenu();
        Task.Run(() =>
        {
            string result;
            try { result = _mgr.Connect(selector, line => { _lastNotice = line; }); }
            catch (Exception ex) { result = "连接失败：" + ex.Message; }
            _lastNotice = result;
            _busy = false;
            UiInvoke(() =>
            {
                RefreshMenuInternal();
                bool ok = result.StartsWith("已");
                TransitionHud.ShowResult(ok ? $"UniVPN 已连接：{selector}" : "UniVPN 连接未完成",
                    ok ? "连接状态已更新" : ShortDetail(result), ok);
                if (!ok) ShowBalloon("UniVPN 提示", result);
            });
        });
    }

    public Task<string> DoConnectAsync(string selector)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_busy) { tcs.SetResult("ERR: 正在执行另一个连接操作，请稍后再试"); return tcs.Task; }
        _busy = true;
        _lastNotice = "正在连接 " + selector + "…";
        TransitionHud.ShowProgress($"正在连接 UniVPN：{selector}", "正在建立安全隧道，请稍候…", HudAccent.Blue);
        RefreshMenu();
        Task.Run(() =>
        {
            try
            {
                string result = _mgr.Connect(selector, line => { _lastNotice = line; });
                _lastNotice = result;
                bool ok = result.StartsWith("已");
                TransitionHud.ShowResult(ok ? $"UniVPN 已连接：{selector}" : "UniVPN 连接未完成",
                    ok ? "连接状态已更新" : ShortDetail(result), ok);
                if (!ok) ShowBalloon("UniVPN 提示", result);
                tcs.SetResult((ok ? "OK: " : "ERR: ") + result);
            }
            catch (Exception ex)
            {
                TransitionHud.ShowResult("UniVPN 连接未完成", ShortDetail(ex.Message), false);
                tcs.SetResult("ERR: " + ex.Message);
            }
            finally
            {
                _busy = false;
                UiInvoke(RefreshMenuInternal);
            }
        });
        return tcs.Task;
    }

    public void ShowAddConnectionForm(string kind)
    {
        try
        {
            using var f = new AddConnectionForm(kind, (k, n, g, u, p) => AddConnectionAsync(k, n, g, u, p));
            f.ShowDialog();
            if (f.DialogResult == DialogResult.OK)
                ShowBalloon("新增连接成功", _lastNotice);
            RefreshMenuInternal();
        }
        catch (Exception ex)
        {
            ShowBalloon("新增连接异常", ex.Message);
        }
    }

    public Task<string> AddConnectionAsync(string kind, string name, string gateway, string user, string password)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_busy)
        {
            tcs.SetResult("ERR: 正在执行另一个连接操作，请稍后再试");
            return tcs.Task;
        }
        _busy = true;
        _lastNotice = kind == "inode" ? "正在新增 iNode 场景…" : "正在新增 UniVPN 项目…";
        UiInvoke(RefreshMenuInternal);
        Task.Run(() =>
        {
            string msg;
            bool ok = false;
            try
            {
                if (kind == "inode")
                {
                    var r = INodeConnectionAdder.Add(name, gateway, user, password);
                    ok = r.ok; msg = r.msg;
                }
                else
                {
                    msg = _mgr.AddSession(name, gateway, user, password, true, line => { _lastNotice = line; });
                    ok = msg.StartsWith("已");
                }
            }
            catch (Exception ex)
            {
                ok = false; msg = ex.Message;
            }
            _lastNotice = msg;
            _busy = false;
            tcs.SetResult((ok ? "OK: " : "ERR: ") + msg);
            UiInvoke(RefreshMenuInternal);
        });
        return tcs.Task;
    }

    public void DoINodeConnect(string sceneName)
    {
        if (_busy) return;
        _busy = true;
        _lastNotice = "正在连接 iNode " + sceneName + "…";
        TransitionHud.ShowProgress($"正在连接 iNode：{sceneName}", "正在建立安全隧道，请稍候…", HudAccent.Blue);
        RefreshMenu();
        Task.Run(() =>
        {
            string result;
            try { result = INodeKernel.Connect(sceneName, line => { _lastNotice = line; }); }
            catch (Exception ex) { result = "iNode 连接异常：" + ex.Message; }
            _lastNotice = result;
            _busy = false;
            UiInvoke(() =>
            {
                RefreshMenuInternal();
                bool ok = result.StartsWith("已连接");
                TransitionHud.ShowResult(ok ? $"iNode 已连接：{sceneName}" : "iNode 连接未完成",
                    ok ? "连接状态已更新" : ShortDetail(result), ok);
                if (!ok) ShowBalloon("iNode 提示", result);
            });
        });
    }

    public void DoINodeDisconnect()
    {
        if (_busy) return;
        _busy = true;
        TransitionHud.ShowProgress("正在断开 iNode", "正在注销会话并清理虚拟网卡…", HudAccent.Orange);
        RefreshMenu();
        Task.Run(() =>
        {
            string res;
            try { res = INodeKernel.Disconnect(line => { _lastNotice = line; }); }
            catch (Exception ex) { res = "iNode 断开异常：" + ex.Message; }
            _lastNotice = res;
            _busy = false;
            UiInvoke(() =>
            {
                RefreshMenuInternal();
                bool ok = res.StartsWith("已断开") || res.StartsWith("已");
                TransitionHud.ShowResult(ok ? "iNode 已断开" : "iNode 断开未完成",
                    ok ? "连接状态已更新" : ShortDetail(res), ok);
                if (!ok) ShowBalloon("iNode", res);
            });
        });
    }

    public void DoSetupKernels()
    {
        if (_busy) return;
        _busy = true;
        _lastNotice = "正在安装/修复内核服务…";
        RefreshMenu();
        Task.Run(() =>
        {
            var r = KernelSetup.EnsureReady("all", line => { _lastNotice = line; });
            _lastNotice = r.msg;
            _busy = false;
            UiInvoke(() => { RefreshMenuInternal(); ShowBalloon("内核初始化", r.ok ? "UniVPN 与 iNode 内核服务/驱动已就绪" : r.msg); });
        });
    }

    public void DoDisconnect()
    {
        if (_busy) return;
        _busy = true;
        TransitionHud.ShowProgress("正在断开 UniVPN", "正在注销会话并清理虚拟网卡…", HudAccent.Orange);
        RefreshMenu();
        Task.Run(() =>
        {
            string res;
            try { res = _mgr.Disconnect(); }
            catch (Exception ex) { res = "断开异常：" + ex.Message; }
            _lastNotice = res;
            _busy = false;
            UiInvoke(() =>
            {
                RefreshMenuInternal();
                bool ok = res.StartsWith("已");
                TransitionHud.ShowResult(ok ? "UniVPN 已断开" : "UniVPN 断开未完成",
                    ok ? "连接状态已更新" : ShortDetail(res), ok);
                if (!ok) ShowBalloon("UniVPN", res);
            });
        });
    }

    public Task<string> DoDisconnectAsync()
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_busy) { tcs.SetResult("ERR: 正在执行另一个操作，请稍后再试"); return tcs.Task; }
        _busy = true;
        TransitionHud.ShowProgress("正在断开 UniVPN", "正在注销会话并清理虚拟网卡…", HudAccent.Orange);
        Task.Run(() =>
        {
            try
            {
                string res = _mgr.Disconnect(); _lastNotice = res;
                bool ok = res.StartsWith("已");
                TransitionHud.ShowResult(ok ? "UniVPN 已断开" : "UniVPN 断开未完成",
                    ok ? "连接状态已更新" : ShortDetail(res), ok);
                tcs.SetResult("OK: " + res);
            }
            catch (Exception ex)
            {
                TransitionHud.ShowResult("UniVPN 断开未完成", ShortDetail(ex.Message), false);
                tcs.SetResult("ERR: " + ex.Message);
            }
            finally { _busy = false; UiInvoke(RefreshMenuInternal); }
        });
        return tcs.Task;
    }

    private static string ShortDetail(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "未完成操作，可查看托盘详情";
        string line = s.Split('\n')[0].Trim();
        return line.Length > 36 ? line.Substring(0, 36) + "…" : line;
    }

    private void ShowBalloon(string title, string text)
    {
        try
        {
            string safe = text.Length > 250 ? text.Substring(0, 250) : text;
            _tray.BalloonTipTitle = title;
            _tray.BalloonTipText = safe;
            _tray.ShowBalloonTip(4000);
        }
        catch { }
    }

    private void ExportBackup()
    {
        using var dlg = new SaveFileDialog { Filter = "UniVPN 配置备份 (*.zip)|*.zip", FileName = $"UniVPN配置备份_{DateTime.Now:yyyyMMdd}.zip" };
        if (dlg.ShowDialog() == DialogResult.OK)
        {
            try { UniProfile.ExportBackupZip(dlg.FileName); ShowBalloon("导出成功", dlg.FileName); }
            catch (Exception ex) { ShowBalloon("导出失败", ex.Message); }
        }
    }

    private void ImportBackup()
    {
        using var dlg = new OpenFileDialog { Filter = "UniVPN 配置备份 (*.zip)|*.zip" };
        if (dlg.ShowDialog() == DialogResult.OK)
        {
            try { UniProfile.ImportBackupZip(dlg.FileName); ShowBalloon("导入成功", "原配置已自动备份，列表已刷新。"); RefreshMenu(); }
            catch (Exception ex) { ShowBalloon("导入失败", ex.Message); }
        }
    }

    private static string RunKeyPath => @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool IsAutoStartEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
        return key?.GetValue("VPNSwitcher") != null;
    }

    private void ToggleAutoStart(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, true);
            if (enable) key.SetValue("VPNSwitcher", $"\"{Environment.ProcessPath}\"");
            else key.DeleteValue("VPNSwitcher", false);
        }
        catch { }
    }

    public void ExitApp()
    {
        _cts.Cancel();
        _timer?.Stop();
        _mgr.CleanupOnExit();
        _tray.Visible = false;
        _tray.Dispose();
        _iconOk?.Dispose(); _iconIdle?.Dispose();
        TransitionHud.Shutdown();
        if (!_uiInvoker.IsDisposed) _uiInvoker.Dispose();
        ExitThread();
    }

    private async Task IpcServerLoop(CancellationToken token)
    {
        Trace.Write("IpcServerLoop started");
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(Program.PipeName, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(token);
                Trace.Write("Server accepted connection");
                using var ms = new MemoryStream();
                byte[] one = new byte[1];
                while (true)
                {
                    int r = await server.ReadAsync(one, 0, 1, token);
                    if (r <= 0) break;
                    if (one[0] == (byte)'\n') break;
                    ms.WriteByte(one[0]);
                }
                string cmd = Encoding.UTF8.GetString(ms.ToArray()).TrimStart('\uFEFF').Trim();
                Trace.Write("Server read cmd: " + cmd);
                string response = await HandleCommandAsync(cmd);
                Trace.Write("Server response: " + response);
                byte[] outB = new UTF8Encoding(false).GetBytes(response);
                await server.WriteAsync(outB, 0, outB.Length, token);
                await server.FlushAsync(token);
                try { server.Close(); } catch { }
                Trace.Write("Server pipe closed");
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { Trace.Write("Pipe loop err: " + ex.Message); await Task.Delay(300); }        }
    }

    public async Task<string> HandleCommandAsync(string cmd)
    {
        try
        {
            if (cmd == "STATUS")
            {
                var u = _mgr.GetUniStatus();
                var i = UniVpnManager.GetINodeStatus();
                return "OK: " + u.desc + " | " + i.desc + (string.IsNullOrEmpty(_mgr.BusyText) ? "" : $" | {_mgr.BusyText}") + " | " + _lastNotice;
            }
            if (cmd.StartsWith("CONNECT ", StringComparison.OrdinalIgnoreCase))
                return await DoConnectAsync(cmd.Substring(8).Trim().Trim('"'));
            if (cmd.StartsWith("DISCONNECT_INODE", StringComparison.OrdinalIgnoreCase))
            {
                if (_busy) return "ERR: 正在执行另一个操作，请稍后再试";
                _busy = true; _lastNotice = "正在断开 iNode…";
                TransitionHud.ShowProgress("正在断开 iNode", "正在注销会话并清理虚拟网卡…", HudAccent.Orange);
                RefreshMenu();
                try
                {
                    string r = await Task.Run(() => INodeKernel.Disconnect());
                    _lastNotice = r;
                    bool ok = r.StartsWith("已");
                    TransitionHud.ShowResult(ok ? "iNode 已断开" : "iNode 断开未完成",
                        ok ? "连接状态已更新" : ShortDetail(r), ok);
                    return (ok ? "OK: " : "ERR: ") + r;
                }
                finally { _busy = false; RefreshMenu(); }
            }
            if (cmd.StartsWith("CONNECT_INODE ", StringComparison.OrdinalIgnoreCase))
            {
                if (_busy) return "ERR: 正在执行另一个操作，请稍后再试";
                string scene = cmd.Substring("CONNECT_INODE".Length).Trim().Trim('"');
                _busy = true; _lastNotice = "正在连接 iNode " + scene + "…";
                TransitionHud.ShowProgress($"正在连接 iNode：{scene}", "正在建立安全隧道，请稍候…", HudAccent.Blue);
                RefreshMenu();
                try
                {
                    string r = await Task.Run(() => INodeKernel.Connect(scene, l => _lastNotice = l));
                    _lastNotice = r;
                    bool ok = r.StartsWith("已连接");
                    TransitionHud.ShowResult(ok ? $"iNode 已连接：{scene}" : "iNode 连接未完成",
                        ok ? "连接状态已更新" : ShortDetail(r), ok);
                    return (ok ? "OK: " : "ERR: ") + r;
                }
                finally { _busy = false; RefreshMenu(); }
            }
            if (cmd.StartsWith("HUD_DEMO", StringComparison.OrdinalIgnoreCase))
            {
                string mode = cmd.Length > 8 ? cmd.Substring(8).Trim() : "cycle";
                UiInvoke(() =>
                {
                    if (mode == "fail")
                    {
                        TransitionHud.ShowResult("UniVPN 连接未完成", "未完成操作，可展开菜单查看详情", false);
                    }
                    else if (mode == "done")
                    {
                        TransitionHud.ShowResult("iNode 已连接：演示场景", "连接状态已更新", true);
                    }
                    else
                    {
                        TransitionHud.ShowProgress("正在连接 iNode：演示场景", "正在建立安全隧道，请稍候…", HudAccent.Blue);
                        _ = Task.Run(async () =>
                        {
                            await Task.Delay(4200);
                            TransitionHud.ShowResult("iNode 已连接：演示场景", "连接状态已更新", true);
                        });
                    }
                });
                return "OK: hud demo";
            }
            if (cmd.StartsWith("DISCONNECT", StringComparison.OrdinalIgnoreCase))
                return await DoDisconnectAsync();
            if (cmd.StartsWith("ADD_CONN ", StringComparison.OrdinalIgnoreCase))
            {
                string b64 = cmd.Substring(9).Trim();
                byte[] raw = Convert.FromBase64String(b64);
                var req = System.Text.Json.JsonSerializer.Deserialize<AddConnectionRequest>(System.Text.Encoding.UTF8.GetString(raw));
                if (req == null) return "ERR: 请求格式错误";
                return await AddConnectionAsync(req.Kind, req.Name, req.Gateway, req.User, req.Password);
            }
            return "ERR: 未知命令";
        }
        catch (Exception ex) { return "ERR: " + ex.Message; }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { try { ExitApp(); } catch { } }
        base.Dispose(disposing);
    }
}
