using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

// 独立 32 位小工具：调用厂家 inode_utility.dll 的 utl_encrpt 加密 iNode 密码。
// 用法：INodeCrypto32.exe <iNode安装目录>  （从标准输入读取 UTF-8 密码，标准输出返回 ENC:<base64>）
internal static class Program
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetDllDirectory(string lpPathName);

    [DllImport("inode_utility.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "utl_encrpt")]
    private static extern int utl_encrpt(byte[] outBuf, int outCap, byte[] inBuf, int inLen, IntPtr key);

    [DllImport("inode_utility.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "utl_decrpt")]
    private static extern int utl_decrpt(byte[] outBuf, ref int inoutLen, byte[] encBuf, int flag);

    private static int Main(string[] args)
    {
        try
        {
            string dir = args.Length > 0 ? args[0] : @"C:\Program Files (x86)\iNode\iNode Client";
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            bool decMode = args.Length > 1 && args[1] == "dec";
            if (!File.Exists(Path.Combine(dir, "inode_utility.dll")))
            {
                Console.WriteLine("ERR: 未找到 inode_utility.dll：" + dir);
                return 2;
            }
            SetDllDirectory(dir);
            Directory.SetCurrentDirectory(dir);

            string input;
            using (var ms = new MemoryStream())
            {
                Stream s = Console.OpenStandardInput();
                byte[] buf = new byte[1024];
                int r;
                while ((r = s.Read(buf, 0, buf.Length)) > 0) ms.Write(buf, 0, r);
                input = Encoding.UTF8.GetString(ms.ToArray());
            }
            while (input.EndsWith("\n") || input.EndsWith("\r")) input = input.Substring(0, input.Length - 1);

            if (decMode)
            {
                if (input.Length == 0) { Console.WriteLine("ERR: 密文为空"); return 3; }
                byte[] encBytes = Encoding.ASCII.GetBytes(input + "\0");
                byte[] decOut = new byte[2048];
                int decLen = 2048;
                int rcD = utl_decrpt(decOut, ref decLen, encBytes, 0);
                if (rcD != 0 || decLen < 0 || decLen > 2048)
                {
                    Console.WriteLine("ERR: utl_decrpt 返回 " + rcD);
                    return 6;
                }
                string plainText = Encoding.GetEncoding(936).GetString(decOut, 0, decLen);
                Console.WriteLine("DEC:" + plainText);
                return 0;
            }
            if (input.Length == 0) { Console.WriteLine("ERR: 密码为空"); return 3; }

            byte[] plain = Encoding.GetEncoding(936).GetBytes(input);
            byte[] outb = new byte[1024];
            int rc = utl_encrpt(outb, 1024, plain, plain.Length, IntPtr.Zero);
            if (rc != 0) { Console.WriteLine("ERR: utl_encrpt 返回 " + rc); return 4; }
            string enc = Encoding.ASCII.GetString(outb).TrimEnd('\0');

            // 自校验：解密回原文一致才返回
            int n = 1024;
            byte[] dec = new byte[1024];
            byte[] encb = Encoding.ASCII.GetBytes(enc + "\0");
            int rc2 = utl_decrpt(dec, ref n, encb, 0);
            if (rc2 != 0 || n != plain.Length || !EqualBytes(dec, 0, plain, 0, plain.Length))
            {
                Console.WriteLine("ERR: 加密结果自校验失败 rc2=" + rc2);
                return 5;
            }
            Console.WriteLine("ENC:" + enc);
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine("ERR: " + ex.Message);
            return 9;
        }
    }

    private static bool EqualBytes(byte[] a, int ao, byte[] b, int bo, int len)
    {
        for (int i = 0; i < len; i++) if (a[ao + i] != b[bo + i]) return false;
        return true;
    }
}