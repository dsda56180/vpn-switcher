using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace VPNSwitcher;

static class Trace
{
    public static void Write(string msg) { }
}

static class Program
{
    public const string PipeName = "VPNSwitcher_Tray_Ipc_v1";
    public const string MutexName = @"Global\VPNSwitcher_Tray_SingleInstance_v1";

    [STAThread]
    static int Main(string[] args)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        if (args.Length > 0 && args[0] == "--token-holder")
        {
            while (true) { Thread.Sleep(60000); }
        }

        if (args.Length > 0 && args[0] == "--inode-agent")
        {
            return INodeAgent.RunServer();
        }

        if (args.Length > 0 && args[0] == "--inode-agent-ping")
        {
            try
            {
                var r = INodeAgent.SendRequest(new AgentRequest { Action = "ping" }, 1000, 3000);
                Console.WriteLine(r != null && r.Ok ? "OK: agent pipe alive" : "FAIL: " + (r?.Error ?? "no reply"));
                return r != null && r.Ok ? 0 : 2;
            }
            catch (Exception ex)
            {
                Console.WriteLine("FAIL: " + ex.Message);
                return 2;
            }
        }

        if (args.Length >= 3 && args[0] == "--elevated-add-inode")
        {
            string msg = INodeConnectionAdder.PerformElevatedWrite(args[1]);
            bool ok = msg.StartsWith("OK:", StringComparison.Ordinal);
            var res = new AddConnectionResult { Ok = ok, Message = ok ? msg.Substring(3) : msg };
            try { System.IO.File.WriteAllText(args[2], System.Text.Json.JsonSerializer.Serialize(res), new UTF8Encoding(false)); } catch { }
            return ok ? 0 : 1;
        }

        if (args.Length >= 3 && args[0] == "--elevated-setup-kernels")
        {
            var res = KernelSetup.RunElevatedPayload(args[1], args[2]);
            return res.Ok ? 0 : 1;
        }

        string[] cliFlags = { "--cli", "--list", "--status", "--connect", "--disconnect", "--add-uni", "--add-inode", "--inode-list", "--inode-connect", "--inode-disconnect", "--setup-kernels", "--help", "-h" };
        if (args.Length > 0 && Array.IndexOf(cliFlags, args[0]) >= 0)
        {
            return CliRunner.Run(args);
        }

        if (args.Length > 0 && args[0] == "--hud-demo")
        {
            string sub = args.Length > 1 ? args[1] : "cycle";
            try { Console.WriteLine(IpcClient.Send("HUD_DEMO " + sub)); } catch (Exception ex) { Console.WriteLine("ERR: " + ex.Message); return 1; }
            return 0;
        }

        bool createdNew;
        using var mutex = new Mutex(true, MutexName, out createdNew);
        if (!createdNew) return 0;

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayAppContext());
        return 0;
    }
}

static class IpcClient
{
    public static string Send(string cmd, int timeoutMs = 240000)
    {
        using var client = new NamedPipeClientStream(".", Program.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        client.Connect(2000);
        byte[] bytes = new UTF8Encoding(false).GetBytes(cmd + "\n");
        client.Write(bytes, 0, bytes.Length);
        client.Flush();

        using var ms = new MemoryStream();
        byte[] buf = new byte[4096];
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            int remain = timeoutMs - (int)sw.ElapsedMilliseconds;
            if (remain <= 0) break;
            var task = client.ReadAsync(buf, 0, buf.Length);
            int waitMs = ms.Length > 0 ? Math.Min(remain, 2000) : remain;
            if (Task.WhenAny(task, Task.Delay(waitMs)).GetAwaiter().GetResult() == task)
            {
                int n = task.GetAwaiter().GetResult();
                if (n <= 0) break;
                ms.Write(buf, 0, n);
            }
            else break;
        }
        return Encoding.UTF8.GetString(ms.ToArray()).TrimStart('\uFEFF').Trim();
    }
}
