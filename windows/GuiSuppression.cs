using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace VPNSwitcher;

/// <summary>
/// 隐藏由 iNodeCmn/iNodeMon 后台内核自动拉起的官方 iNode Client.exe 的所有可见窗口。
/// 保留界面进程存活（后台需要它的 token 做用户态同步，杀掉会导致后台反复重拉或握手卡住），
/// 只把窗口隐藏掉，让用户完全看不到官方界面和报错弹窗。
/// 用户手动从菜单打开的官方界面（父进程不是后台服务）不受影响。
/// </summary>
public static class GuiSuppression
{
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc enumProc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32First(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32Next(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private const int SW_HIDE = 0;
    private static readonly Dictionary<uint, DateTime> _lastLogged = new();

    public static void StartLoop(Action<string> log)
    {
        Task.Run(async () =>
        {
            while (true)
            {
                try { Sweep(log); }
                catch (Exception ex) { log?.Invoke("GUI suppression err: " + ex.Message); }
                await Task.Delay(500);
            }
        });
    }

    public static int Sweep(Action<string> log = null)
    {
        const uint TH32CS_SNAPPROCESS = 0x00000002;
        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return 0;

        var names = new Dictionary<uint, string>();
        var parents = new Dictionary<uint, uint>();
        var guiPids = new HashSet<uint>();
        try
        {
            var pe = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };
            if (Process32First(snap, ref pe))
            {
                do
                {
                    names[pe.th32ProcessID] = pe.szExeFile ?? "";
                    parents[pe.th32ProcessID] = pe.th32ParentProcessID;
                    if (string.Equals(pe.szExeFile, "iNode Client.exe", StringComparison.OrdinalIgnoreCase))
                        guiPids.Add(pe.th32ProcessID);
                    pe = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };
                } while (Process32Next(snap, ref pe));
            }
        }
        finally
        {
            CloseHandle(snap);
        }

        var targets = new HashSet<uint>();
        foreach (uint pid in guiPids)
        {
            if (!parents.TryGetValue(pid, out uint ppid) || !names.TryGetValue(ppid, out string pname))
                continue;
            bool spawnedByBackend = string.Equals(pname, "iNodeCmn.exe", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(pname, "iNodeMon.exe", StringComparison.OrdinalIgnoreCase);
            if (spawnedByBackend) targets.Add(pid);
        }

        if (targets.Count == 0) return 0;

        int hidden = 0;
        EnumWindows((hWnd, lParam) =>
        {
            GetWindowThreadProcessId(hWnd, out uint wpid);
            if (targets.Contains(wpid) && IsWindowVisible(hWnd))
            {
                ShowWindow(hWnd, SW_HIDE);
                hidden++;
            }
            return true;
        }, IntPtr.Zero);

        if (hidden > 0 && log != null)
        {
            uint anyPid = 0;
            foreach (uint t in targets) { anyPid = t; break; }
            bool shouldLog;
            lock (_lastLogged)
            {
                shouldLog = !_lastLogged.TryGetValue(anyPid, out DateTime last) || (DateTime.Now - last).TotalSeconds > 60;
                _lastLogged[anyPid] = DateTime.Now;
            }
            if (shouldLog)
                log($"hid {hidden} visible windows of backend-spawned iNode GUI (pid={anyPid})");
        }
        return hidden;
    }
}
