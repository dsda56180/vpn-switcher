using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace VPNSwitcher;

static class CliRunner
{
    [DllImport("kernel32.dll")] private static extern bool AttachConsole(uint dwProcessId);
    private const uint ATTACH_PARENT_PROCESS = 0xFFFFFFFF;

    public static int Run(string[] rawArgs)
    {
        AttachConsole(ATTACH_PARENT_PROCESS);
        try
        {
            var w = new System.IO.StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false)) { AutoFlush = true };
            Console.SetOut(w); Console.SetError(w);
        }
        catch { }

        string[] args = rawArgs.Length > 0 && rawArgs[0] == "--cli" ? rawArgs[1..] : rawArgs;
        string sub = args.Length > 0 ? args[0] : "--status";

        try
        {
            switch (sub)
            {
                case "--list":
                    Console.WriteLine("Session\t配置名\t用户名\t网关地址");
                    var list = UniProfile.LoadProfiles();
                    foreach (var p in list)
                        Console.WriteLine($"{p.SessionIndex}\t{p.ProfileName}\t{p.User}\t{p.LastAddr}");
                    Console.WriteLine($"共 {list.Count} 个可用项目");
                    return 0;

                case "--status":
                    try
                    {
                        string r = IpcClient.Send("STATUS", 8000);
                        Console.WriteLine(r);
                    }
                    catch
                    {
                        var mgr = new UniVpnManager();
                        Console.WriteLine(mgr.GetUniStatus().desc + " | " + UniVpnManager.GetINodeStatus().desc);
                        Console.WriteLine("(切换器托盘未在运行)");
                    }
                    return 0;

                case "--add-uni":
                case "--add-inode":
                    if (args.Length < 5)
                    {
                        Console.WriteLine($"用法: VPNSwitcher.exe {sub} <名称> <网关[:端口]> <用户名> <密码|->");
                        return 2;
                    }
                    string pw = args[4];
                    if (pw == "-") pw = Console.In.ReadToEnd().TrimEnd('\r', '\n');
                    return AddViaTray(new AddConnectionRequest
                    {
                        Kind = sub == "--add-inode" ? "inode" : "uni",
                        Name = args[1], Gateway = args[2], User = args[3], Password = pw
                    });

                case "--connect":
                    string sel = args.Length >= 2 ? args[1] : "";
                    return ConnectViaTray(sel);

                case "--disconnect":
                    try
                    {
                        string r2 = IpcClient.Send("DISCONNECT", 60000);
                        Console.WriteLine(r2);
                        return r2.StartsWith("OK:") ? 0 : 2;
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("断开失败（托盘可能未运行）：" + ex.Message);
                        return 2;
                    }

                default:
                    Console.WriteLine("用法:");
                    Console.WriteLine("  VPNSwitcher.exe --cli --list                  列出项目");
                    Console.WriteLine("  VPNSwitcher.exe --connect <名称或序号>         连接/切换项目（自动拉起托盘）");
                    Console.WriteLine("  VPNSwitcher.exe --disconnect                  断开 UniVPN");
                    Console.WriteLine("  VPNSwitcher.exe --status                      查看 UniVPN 与 iNode 状态");
                    Console.WriteLine("  VPNSwitcher.exe --add-uni <名称> <网关> <账号> <密码|->   直接新增 UniVPN 项目");
                    Console.WriteLine("  VPNSwitcher.exe --add-inode <名称> <网关> <账号> <密码|-> 直接新增 iNode 场景（会弹 UAC 授权）");
                    Console.WriteLine("  VPNSwitcher.exe                              启动菜单栏托盘切换器");
                    return sub == "--help" || sub == "-h" ? 0 : 1;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("错误：" + ex.Message);
            return 2;
        }
    }

    private static bool EnsureTrayRunning()
    {
        bool trayUp = false;
        try { IpcClient.Send("STATUS", 5000); trayUp = true; } catch { }
        if (!trayUp)
        {
            try { Process.Start(new ProcessStartInfo(Environment.ProcessPath) { UseShellExecute = false }); } catch { }
            for (int i = 0; i < 30 && !trayUp; i++)
            {
                Thread.Sleep(400);
                try { IpcClient.Send("STATUS", 5000); trayUp = true; } catch { }
            }
        }
        return trayUp;
    }

    private static int AddViaTray(AddConnectionRequest req)
    {
        if (!EnsureTrayRunning()) { Console.WriteLine("切换器托盘启动失败"); return 2; }
        try
        {
            string json = System.Text.Json.JsonSerializer.Serialize(req);
            string b64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(json));
            string resp = IpcClient.Send("ADD_CONN " + b64, 240000);
            bool ok = resp != null && resp.StartsWith("OK:", StringComparison.Ordinal);
            Console.WriteLine(ok ? resp.Substring(3) : resp);
            return ok ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("新增连接失败：" + ex.Message);
            return 2;
        }
    }

    private static int ConnectViaTray(string selector)
    {
        if (!EnsureTrayRunning()) { Console.WriteLine("切换器托盘启动失败"); return 2; }

        string resp = IpcClient.Send("CONNECT " + selector, 180000);
        Console.WriteLine(resp);
        return resp.StartsWith("OK:") ? 0 : 2;
    }
}
