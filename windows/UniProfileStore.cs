using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace VPNSwitcher;

public class UniProfile
{
    public int SessionIndex { get; set; }
    public string Section { get; set; } = "";
    public string ProfileName { get; set; } = "";   // 如 广州.ini
    public string User { get; set; } = "";          // ProfileUser
    public string LastAddr { get; set; } = "";      // LastLoginAddr (host:port)

    public string DisplayName
    {
        get
        {
            string baseName = Path.GetFileNameWithoutExtension(ProfileName);
            return $"{baseName} ({User})";
        }
    }

    // 解析出 (domain, port)
    public void GetGateway(string cfgDir, out string host, out int port)
    {
        host = ""; port = 10443;
        string src = LastAddr?.Trim() ?? "";
        if (string.IsNullOrEmpty(src))
        {
            // 从 config/<ProfileName> 读取第一个非空 GatewayAddress 和 GatewayPort
            string pfile = Path.Combine(cfgDir, "config", ProfileName);
            if (File.Exists(pfile))
            {
                string txt = ReadGbk(pfile);
                var addrs = Regex.Matches(txt, @"(?m)^GatewayAddress\s*=\s*(\S+)\s*$")
                                 .Select(m => m.Groups[1].Value.Trim()).Where(s => s.Length > 0).ToList();
                var pm = Regex.Match(txt, @"(?m)^GatewayPort\s*=\s*(\d+)\s*$");
                if (pm.Success) int.TryParse(pm.Groups[1].Value, out port);
                if (addrs.Count > 0) src = addrs[0] + ":" + port;
            }
        }
        if (string.IsNullOrEmpty(src)) return;
        int colon = src.LastIndexOf(':');
        if (colon > 0 && int.TryParse(src.Substring(colon + 1), out int p2))
        {
            host = src.Substring(0, colon); port = p2;
        }
        else
        {
            host = src;
        }
    }

    public static Encoding Gbk
    {
        get { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); return Encoding.GetEncoding("gb18030"); }
    }

    public static string ReadGbk(string path) => File.ReadAllText(path, Gbk);

    public static string FindUserConfigDir()
    {
        string appdata = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string dir1 = Path.Combine(appdata, "UniVPN");
        string dir2 = Path.Combine(Environment.GetEnvironmentVariable("USERPROFILE") ?? "", "AppData", "Roaming", "UniVPN");
        if (Directory.Exists(dir1) && File.Exists(Path.Combine(dir1, "sysconfig.ini"))) return dir1;
        if (Directory.Exists(dir2) && File.Exists(Path.Combine(dir2, "sysconfig.ini"))) return dir2;
        return dir1;
    }

    public static List<UniProfile> LoadProfiles()
    {
        string cfgDir = FindUserConfigDir();
        string sysPath = Path.Combine(cfgDir, "sysconfig.ini");
        var list = new List<UniProfile>();
        if (!File.Exists(sysPath)) return list;

        string txt = ReadGbk(sysPath);
        var matches = Regex.Matches(txt, @"(?ms)^\[Session(\d+)\][^\r\n]*\r?\n(.*?)(?=^\[|\z)");
        foreach (Match m in matches)
        {
            string body = m.Groups[2].Value;
            var kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rawLine in body.Split('\n'))
            {
                string line = rawLine.TrimEnd('\r');
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string k = line.Substring(0, eq).Trim();
                string v = line.Substring(eq + 1).Trim();
                if (!kv.ContainsKey(k)) kv[k] = v;
            }
            kv.TryGetValue("ProfileName", out string pn);
            kv.TryGetValue("ProfileUser", out string pu);
            kv.TryGetValue("LastLoginAddr", out string addr);
            if (!string.IsNullOrWhiteSpace(pn) && !string.IsNullOrWhiteSpace(pu))
            {
                list.Add(new UniProfile
                {
                    SessionIndex = int.Parse(m.Groups[1].Value),
                    Section = "Session" + m.Groups[1].Value,
                    ProfileName = pn.Trim(),
                    User = pu.Trim(),
                    LastAddr = addr ?? ""
                });
            }
        }
        return list;
    }

    public static void SetLastAccessSession(string profileName)
    {
        try
        {
            string sysPath = Path.Combine(FindUserConfigDir(), "sysconfig.ini");
            if (!File.Exists(sysPath)) return;
            string txt = ReadGbk(sysPath);
            string updated = Regex.Replace(txt, @"(?m)^ClientLastAccessSession\s*=\s*.*$", "ClientLastAccessSession = " + profileName);
            if (!ReferenceEquals(updated, txt) && updated != txt)
                File.WriteAllText(sysPath, updated, Gbk);
        }
        catch { }
    }

    public static string ExportBackupZip(string zipPath)
    {
        string cfgDir = FindUserConfigDir();
        if (File.Exists(zipPath)) File.Delete(zipPath);
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        foreach (string fn in new[] { "sysconfig.ini", "key.ini" })
        {
            string p = Path.Combine(cfgDir, fn);
            if (File.Exists(p)) zip.CreateEntryFromFile(p, fn);
        }
        string cdir = Path.Combine(cfgDir, "config");
        if (Directory.Exists(cdir))
        {
            foreach (string f in Directory.GetFiles(cdir, "*.ini"))
                zip.CreateEntryFromFile(f, "config/" + Path.GetFileName(f));
        }
        return cfgDir;
    }

    private static byte[] ConvertIniBytesForWindows(byte[] raw)
    {
        try
        {
            // 含 UTF-8 BOM，或严格 UTF-8 解码成功且与 GB18030 解码结果不同 -> 转为 GB18030
            if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
            {
                string u = Encoding.UTF8.GetString(raw, 3, raw.Length - 3);
                return Gbk.GetBytes(u);
            }
            string asGbk = Gbk.GetString(raw);
            var strictUtf8 = new UTF8Encoding(false, true);
            string asUtf8 = strictUtf8.GetString(raw);
            if (asUtf8 != asGbk && asUtf8.Contains('\uFFFD') == false)
                return Gbk.GetBytes(asUtf8);
        }
        catch { }
        return raw;
    }

    public static void ImportBackupZip(string zipPath)
    {
        string cfgDir = FindUserConfigDir();
        Directory.CreateDirectory(cfgDir);
        Directory.CreateDirectory(Path.Combine(cfgDir, "config"));
        string bakDir = Path.Combine(cfgDir, "backup_before_import_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"));
        Directory.CreateDirectory(bakDir);
        foreach (string fn in new[] { "sysconfig.ini", "key.ini" })
        {
            string p = Path.Combine(cfgDir, fn);
            if (File.Exists(p)) File.Copy(p, Path.Combine(bakDir, fn), true);
        }
        string cdir = Path.Combine(cfgDir, "config");
        foreach (string f in Directory.GetFiles(cdir, "*.ini"))
            File.Copy(f, Path.Combine(bakDir, Path.GetFileName(f)), true);

        using var zip = ZipFile.OpenRead(zipPath);
        foreach (var entry in zip.Entries)
        {
            string name = entry.FullName.Replace('\\', '/');
            if (name.StartsWith("/") || name.Contains("..")) continue;
            if (name == "sysconfig.ini")
            {
                // Windows 内核需要 GB18030 编码的 ini；若来自 macOS（UTF-8），自动转码
                byte[] raw;
                using (var s = entry.Open()) using (var ms = new MemoryStream()) { s.CopyTo(ms); raw = ms.ToArray(); }
                File.WriteAllBytes(Path.Combine(cfgDir, "sysconfig.ini"), ConvertIniBytesForWindows(raw));
            }
            else if (name == "key.ini")
            {
                string dest = Path.Combine(cfgDir, name);
                entry.ExtractToFile(dest, true);
            }
            else if (name.StartsWith("config/", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".ini", StringComparison.OrdinalIgnoreCase))
            {
                byte[] raw;
                using (var s = entry.Open()) using (var ms = new MemoryStream()) { s.CopyTo(ms); raw = ms.ToArray(); }
                string dest = Path.Combine(cfgDir, "config", Path.GetFileName(name));
                File.WriteAllBytes(dest, ConvertIniBytesForWindows(raw));
            }
        }
    }
}
