using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace XbotDeployer.Core;

public sealed class ShadowBotUser : INotifyPropertyChanged
{
    private int _appCount;

    public ShadowBotUser(string userId, string displayName, string userDir, int appCount)
    {
        UserId = userId;
        DisplayName = displayName;
        UserDir = userDir;
        _appCount = appCount;
    }

    public string UserId { get; }
    public string DisplayName { get; }
    public string UserDir { get; }

    public int AppCount
    {
        get => _appCount;
        set
        {
            if (_appCount == value) return;
            _appCount = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AppCount)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayLabel)));
        }
    }

    /// <summary>
    /// Account label matching original client format: "{display_name} ({app_count}个应用)"
    /// </summary>
    public string DisplayLabel => $"{DisplayName} ({_appCount}个应用)";

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class ShadowBotApp : INotifyPropertyChanged
{
    private bool _isSelected;
    private string _name = "";

    public required string Uuid { get; init; }
    public required string Name
    {
        get => _name;
        set
        {
            if (_name == value) return;
            _name = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
        }
    }
    public required string Version { get; init; }
    public required string RobotDir { get; init; }
    public required string AppDir { get; init; }
    public required DateTime Mtime { get; init; }
    public required string MtimeStr { get; init; }
    public required long SizeBytes { get; init; }
    public required string SizeStr { get; init; }
    public required int FlowCount { get; init; }
    public required string RobotType { get; init; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public static class Scanner
{
    private const int GatewayPortStart = 42500;
    private const int GatewayPortEnd = 42505;
    private static readonly Dictionary<string, string?> PyVerCache = new(StringComparer.OrdinalIgnoreCase);

    public static string GetDefaultShadowBotDir()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "ShadowBot");
    }

    private static SqliteConnection OpenSqliteConnection(string dbPath, bool readOnly)
    {
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
            DefaultTimeout = 5
        };
        var conn = new SqliteConnection(csb.ToString());
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout = 5000;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    /// <summary>
    /// 全自动探测本地磁盘可能的影刀程序安装根目录 (覆盖注册表 InstallPath、进程与固定盘常见安装路径)
    /// </summary>
    public static List<string> DetectShadowBotInstallDirs()
    {
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 0. 注册表权威来源
        foreach (var installPath in ReadRegistryInstallPaths())
        {
            if (!string.IsNullOrEmpty(installPath) && Directory.Exists(installPath))
            {
                dirs.Add(installPath);
            }
        }

        // 1. 正在运行的 ShadowBot 进程
        try
        {
            foreach (var p in Process.GetProcessesByName("ShadowBot"))
            {
                using (p)
                {
                    try
                    {
                        var exePath = p.MainModule?.FileName;
                        if (!string.IsNullOrEmpty(exePath))
                        {
                            var dir = Path.GetDirectoryName(exePath);
                            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                            {
                                dirs.Add(dir);
                            }
                        }
                    }
                    catch { }
                }
            }
        }
        catch { }

        // 2. 仅遍历就绪的本地固定磁盘（跳过网络映射盘/光驱以避免 I/O 阻塞）
        try
        {
            foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
            {
                var candidates = new[]
                {
                    Path.Combine(drive.Name, "Program Files", "ShadowBot"),
                    Path.Combine(drive.Name, "Program Files (x86)", "ShadowBot"),
                    Path.Combine(drive.Name, "ShadowBot"),
                    Path.Combine(drive.Name, "影刀", "ShadowBot"),
                    Path.Combine(drive.Name, "影刀"),
                    Path.Combine(drive.Name, "RPA", "ShadowBot"),
                    Path.Combine(drive.Name, "Softwares", "ShadowBot")
                };

                foreach (var c in candidates)
                {
                    if (Directory.Exists(c)) dirs.Add(c);
                }
            }
        }
        catch { }

        return dirs.ToList();
    }

    /// <summary>
    /// 读取注册表中影刀记录的安装位置（分别通过 Registry64 / Registry32 视图访问，避免重复扫描 WOW6432Node）。
    /// </summary>
    private static List<string> ReadRegistryInstallPaths()
    {
        var results = new List<string>();
        var subKeys = new[] { @"SOFTWARE\ShadowBot x64", @"SOFTWARE\ShadowBot" };
        var valueNames = new[] { "InstallPath", "InstallLocation", "Path", "InstallDir" };
        const string uninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                RegistryKey? baseKey = null;
                try
                {
                    baseKey = RegistryKey.OpenBaseKey(hive, view);
                }
                catch
                {
                    continue;
                }

                using (baseKey)
                {
                    foreach (var sub in subKeys)
                    {
                        try
                        {
                            using var key = baseKey.OpenSubKey(sub);
                            if (key == null) continue;
                            foreach (var vn in valueNames)
                            {
                                if (key.GetValue(vn) is string s && !string.IsNullOrWhiteSpace(s))
                                {
                                    results.Add(s.Trim().TrimEnd('\\', '/'));
                                }
                            }
                        }
                        catch { }
                    }

                    try
                    {
                        using var root = baseKey.OpenSubKey(uninstallKey);
                        if (root == null) continue;
                        foreach (var name in root.GetSubKeyNames())
                        {
                            try
                            {
                                using var app = root.OpenSubKey(name);
                                if (app == null) continue;
                                var display = app.GetValue("DisplayName") as string ?? "";
                                if (display.IndexOf("影刀", StringComparison.OrdinalIgnoreCase) < 0 &&
                                    display.IndexOf("ShadowBot", StringComparison.OrdinalIgnoreCase) < 0)
                                {
                                    continue;
                                }
                                if (app.GetValue("InstallLocation") is string loc && !string.IsNullOrWhiteSpace(loc))
                                {
                                    results.Add(loc.Trim().TrimEnd('\\', '/'));
                                }
                            }
                            catch { }
                        }
                    }
                    catch { }
                }
            }
        }

        return results;
    }

    /// <summary>
    /// 搜集所有可能的 ShadowBot users 数据根目录
    /// </summary>
    public static List<string> GetCandidateUsersRoots()
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var defUsers = Path.Combine(GetDefaultShadowBotDir(), "users");
        if (Directory.Exists(defUsers)) roots.Add(defUsers);

        foreach (var installDir in DetectShadowBotInstallDirs())
        {
            var uDir = Path.Combine(installDir, "users");
            if (Directory.Exists(uDir)) roots.Add(uDir);
        }

        return roots.ToList();
    }

    /// <summary>
    /// 读取指定应用虚拟环境声明的 Python 版本号（支持 venv 与 venv* 目录，如 venv310/pyvenv.cfg）。
    /// 返回如 "3.7.4" 或 "3.10.11"；读取失败返回 null。
    /// </summary>
    public static string? ReadAppPythonVersion(string robotDir)
    {
        try
        {
            var searchBases = new List<string>();
            var parent = Directory.GetParent(robotDir)?.FullName;
            if (!string.IsNullOrEmpty(parent)) searchBases.Add(parent);
            searchBases.Add(robotDir);

            var candidates = new List<string>();
            foreach (var baseDir in searchBases)
            {
                if (!Directory.Exists(baseDir)) continue;
                var defaultCfg = Path.Combine(baseDir, "venv", "pyvenv.cfg");
                if (File.Exists(defaultCfg)) candidates.Add(defaultCfg);
                try
                {
                    foreach (var vdir in Directory.GetDirectories(baseDir, "venv*").OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                    {
                        if (Path.GetFileName(vdir).Equals("venv", StringComparison.OrdinalIgnoreCase)) continue;
                        var altCfg = Path.Combine(vdir, "pyvenv.cfg");
                        if (File.Exists(altCfg)) candidates.Add(altCfg);
                    }
                }
                catch { }
            }

            foreach (var cfg in candidates)
            {
                foreach (var line in File.ReadAllLines(cfg))
                {
                    var t = line.Trim();
                    if (!t.StartsWith("version", StringComparison.OrdinalIgnoreCase)) continue;
                    var idx = t.IndexOf('=');
                    if (idx < 0) continue;
                    var v = t[(idx + 1)..].Trim();
                    if (!string.IsNullOrEmpty(v)) return v;
                }
            }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// 询问解释器自身的 major.minor 版本（如 "3.7"）。结果按路径缓存；失败返回 null。
    /// </summary>
    public static string? GetPythonMajorMinor(string? pythonExe)
    {
        if (string.IsNullOrEmpty(pythonExe) || !File.Exists(pythonExe)) return null;
        lock (PyVerCache)
        {
            if (PyVerCache.TryGetValue(pythonExe, out var cached) && cached != null) return cached;
        }

        string? result = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = pythonExe,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("import sys;print('%d.%d'%sys.version_info[:2])");
            using var proc = Process.Start(psi);
            if (proc != null)
            {
                var outTask = proc.StandardOutput.ReadToEndAsync();
                var errTask = proc.StandardError.ReadToEndAsync();
                if (proc.WaitForExit(10000))
                {
                    var outp = outTask.GetAwaiter().GetResult().Trim();
                    _ = errTask.GetAwaiter().GetResult();
                    if (proc.ExitCode == 0 && outp.Length is > 0 and < 16) result = outp;
                }
                else
                {
                    try { proc.Kill(true); } catch { }
                }
            }
        }
        catch { }

        if (result != null)
        {
            lock (PyVerCache) { PyVerCache[pythonExe] = result; }
        }
        return result;
    }

    /// <summary>
    /// 在影刀安装目录中查找与指定 major.minor（如 "3.7"）一致的解释器；找不到返回 null。
    /// </summary>
    public static string? FindPythonExeMatching(string? majorMinor)
    {
        if (string.IsNullOrEmpty(majorMinor)) return null;

        foreach (var dir in DetectShadowBotInstallDirs())
        {
            try
            {
                foreach (var sub in Directory.GetDirectories(dir, "shadowbot-*"))
                {
                    foreach (var alt in Directory.GetDirectories(sub, "python*"))
                    {
                        var exe = Path.Combine(alt, "python.exe");
                        if (!File.Exists(exe)) continue;
                        if (string.Equals(GetPythonMajorMinor(exe), majorMinor, StringComparison.Ordinal))
                        {
                            return exe;
                        }
                    }
                }
            }
            catch { }
        }
        return null;
    }

    public static List<ShadowBotUser> GetShadowBotUsers(string? usersRootOverride = null, string? logDirOverride = null)
    {
        var usersRoots = string.IsNullOrEmpty(usersRootOverride)
            ? GetCandidateUsersRoots()
            : new List<string> { usersRootOverride };
        if (usersRoots.Count == 0) return [];

        var ignoredFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Assistant", "git-repo", "CrashDumps", "cache", "cef", "cef_main", "log", "update", "skills", "shared_venv"
        };

        var users = new List<ShadowBotUser>();
        var seenUserDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // 当调用方显式隔离 usersRootOverride 且未传 logDirOverride 时，绝不读取宿主真实 ShadowBot 日志
        var loginHistory = (string.IsNullOrEmpty(usersRootOverride) || !string.IsNullOrEmpty(logDirOverride))
            ? ReadLoginHistory(logDirOverride)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var currentAccount = string.IsNullOrEmpty(usersRootOverride) ? GetCurrentShadowBotAccount() : null;

        foreach (var usersRoot in usersRoots)
        {
            if (!Directory.Exists(usersRoot)) continue;

            var accounts = ReadAccountInfos(usersRoot);
            var profiles = new List<(string UserDir, string FolderName, HashSet<string> OwnerNames)>();

            foreach (var userDir in Directory.GetDirectories(usersRoot))
            {
                var folderName = Path.GetFileName(userDir);
                if (ignoredFolders.Contains(folderName)) continue;
                if (!seenUserDirs.Add(userDir)) continue;

                var hasDb = File.Exists(Path.Combine(userDir, "user.db3"));
                var hasApps = Directory.Exists(Path.Combine(userDir, "apps"));
                if (!hasDb && !hasApps) continue;

                profiles.Add((userDir, folderName, ReadOwnerNames(userDir)));
            }

            var assignedAccounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var profile in profiles)
            {
                var match = -1;
                if (loginHistory.TryGetValue(profile.FolderName, out var loginName))
                {
                    match = accounts.FindIndex(a =>
                        string.Equals(a.Name, loginName, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(a.UserName, loginName, StringComparison.OrdinalIgnoreCase));
                }
                if (match < 0 && currentAccount is { } current &&
                    string.Equals(current.UserId, profile.FolderName, StringComparison.OrdinalIgnoreCase))
                {
                    match = accounts.FindIndex(a =>
                        string.Equals(a.Name, current.UserName, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(a.UserName, current.UserName, StringComparison.OrdinalIgnoreCase));
                }

                if (match < 0)
                {
                    // 完整遍历所有账号以检测多账号冲突（match = -2），避免短路误绑定第一个匹配项
                    for (var i = 0; i < accounts.Count; i++)
                    {
                        if (!profile.OwnerNames.Contains(accounts[i].Name) &&
                            !profile.OwnerNames.Contains(accounts[i].UserName)) continue;
                        if (match >= 0)
                        {
                            match = -2;
                            break;
                        }
                        match = i;
                    }
                }
                if (match >= 0) assignedAccounts[profile.UserDir] = match;
            }

            var unusedAccounts = Enumerable.Range(0, accounts.Count)
                .Where(i => !assignedAccounts.ContainsValue(i))
                .ToList();
            foreach (var profile in profiles
                         .Where(p => !assignedAccounts.ContainsKey(p.UserDir))
                         .OrderBy(p => Directory.GetCreationTimeUtc(p.UserDir)))
            {
                if (unusedAccounts.Count == 0) break;
                assignedAccounts[profile.UserDir] = unusedAccounts[0];
                unusedAccounts.RemoveAt(0);
            }

            foreach (var profile in profiles)
            {
                var displayName = assignedAccounts.TryGetValue(profile.UserDir, out var accountIndex)
                    ? FormatAccountLabel(accounts[accountIndex])
                    : profile.OwnerNames.FirstOrDefault() ?? profile.FolderName;
                if (string.IsNullOrEmpty(displayName)) displayName = profile.FolderName;

                var appCount = CountLocalApps(profile.UserDir);
                users.Add(new ShadowBotUser(profile.FolderName, displayName, profile.UserDir, appCount));
            }
        }

        return users.OrderByDescending(u =>
        {
            var db = Path.Combine(u.UserDir, "user.db3");
            return File.Exists(db) ? File.GetLastWriteTime(db) : Directory.GetLastWriteTime(u.UserDir);
        }).ToList();
    }

    private static List<(string Name, string UserName, string DisplayName, string EnterpriseName)> ReadAccountInfos(string usersRoot)
    {
        var accounts = new List<(string Name, string UserName, string DisplayName, string EnterpriseName)>();
        var accXml = Path.Combine(usersRoot, "Account.xml");
        if (!File.Exists(accXml)) return accounts;

        try
        {
            var doc = XDocument.Load(accXml);
            foreach (var acc in doc.Descendants("AccountInfo"))
            {
                accounts.Add((
                    acc.Element("Name")?.Value?.Trim() ?? "",
                    acc.Element("UserName")?.Value?.Trim() ?? "",
                    acc.Element("UserInfoDisplayName")?.Value?.Trim() ?? "",
                    acc.Element("EnterpriseName")?.Value?.Trim() ?? ""));
            }
        }
        catch { }
        return accounts;
    }

    private static HashSet<string> ReadOwnerNames(string userDir)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dbPath = Path.Combine(userDir, "user.db3");
        if (!File.Exists(dbPath)) return names;

        try
        {
            using var conn = OpenSqliteConnection(dbPath, readOnly: true);
            foreach (var table in new[] { "developmentsync_apps_v2", "development_apps" })
            {
                try
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = $"SELECT DISTINCT ownerName FROM {table} WHERE ownerName IS NOT NULL AND ownerName != ''";
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        if (!reader.IsDBNull(0))
                        {
                            var name = reader.GetString(0).Trim();
                            if (!string.IsNullOrEmpty(name)) names.Add(name);
                        }
                    }
                }
                catch
                {
                    // 单表缺失或列结构差异不影响另一张表读取
                }
            }
        }
        catch { }
        return names;
    }

    private static bool IsAnyShadowBotProcessRunning()
    {
        foreach (var procName in new[] { "ShadowBot.Shell", "ShadowBot" })
        {
            try
            {
                var procs = Process.GetProcessesByName(procName);
                var any = procs.Length > 0;
                foreach (var p in procs) p.Dispose();
                if (any) return true;
            }
            catch { }
        }
        return false;
    }

    private static int? FindHealthyGatewayPort(TimeSpan? timeout = null)
    {
        var effectiveTimeout = timeout ?? TimeSpan.FromMilliseconds(500);
        for (var port = GatewayPortStart; port <= GatewayPortEnd; port++)
        {
            try
            {
                using var client = new HttpClient { Timeout = effectiveTimeout };
                using var resp = client.GetAsync($"http://127.0.0.1:{port}/api/v1/health").GetAwaiter().GetResult();
                if (resp.IsSuccessStatusCode) return port;
            }
            catch { }
        }
        return null;
    }

    private static (string UserId, string UserName)? TryGetGatewayCurrentAccount(int port, TimeSpan? timeout = null)
    {
        try
        {
            using var client = new HttpClient { Timeout = timeout ?? TimeSpan.FromMilliseconds(500) };
            using var resp = client.GetAsync($"http://127.0.0.1:{port}/api/v1/account/current").GetAwaiter().GetResult();
            if (!resp.IsSuccessStatusCode) return null;
            var json = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("Data", out var data) || data.ValueKind != JsonValueKind.Object) return null;
            if (data.TryGetProperty("LoggedIn", out var loggedIn) && loggedIn.ValueKind == JsonValueKind.False) return null;

            var userId = data.TryGetProperty("UserId", out var uid) && uid.ValueKind == JsonValueKind.String ? uid.GetString() : null;
            var userName = data.TryGetProperty("UserName", out var un) && un.ValueKind == JsonValueKind.String ? un.GetString() : null;
            if (!string.IsNullOrEmpty(userId) && !string.IsNullOrEmpty(userName))
            {
                return (userId, userName);
            }
        }
        catch { }
        return null;
    }

    private static (string UserId, string UserName)? GetCurrentShadowBotAccount()
    {
        if (!IsAnyShadowBotProcessRunning()) return null;
        for (var port = GatewayPortStart; port <= GatewayPortEnd; port++)
        {
            var acct = TryGetGatewayCurrentAccount(port, TimeSpan.FromMilliseconds(400));
            if (acct != null) return acct;
        }
        return null;
    }

    private static Dictionary<string, string> ReadLoginHistory(string? logDirOverride = null)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var logDir = logDirOverride ?? Path.Combine(GetDefaultShadowBotDir(), "log");
        if (!Directory.Exists(logDir)) return map;

        string[] files;
        try
        {
            files = Directory.GetFiles(logDir, "*.log");
        }
        catch
        {
            return map;
        }

        foreach (var file in files.OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            string? username = null;
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream);
                while (reader.ReadLine() is { } line)
                {
                    const string loginMarker = "login success. username: ";
                    var loginIndex = line.IndexOf(loginMarker, StringComparison.Ordinal);
                    if (loginIndex >= 0)
                    {
                        var value = line[(loginIndex + loginMarker.Length)..];
                        var comma = value.IndexOf(',');
                        username = (comma >= 0 ? value[..comma] : value).Trim();
                        continue;
                    }

                    if (string.IsNullOrEmpty(username)) continue;
                    const string usersMarker = "\\users\\";
                    var usersIndex = line.IndexOf(usersMarker, StringComparison.OrdinalIgnoreCase);
                    if (usersIndex < 0) continue;
                    var idStart = usersIndex + usersMarker.Length;
                    var idEnd = line.IndexOf('\\', idStart);
                    if (idEnd <= idStart) continue;
                    var id = line[idStart..idEnd];
                    if (id.Length >= 8 && (id.All(char.IsDigit) || Guid.TryParse(id, out _))) map[id] = username;
                }
            }
            catch { }
        }
        return map;
    }

    private static string FormatAccountLabel((string Name, string UserName, string DisplayName, string EnterpriseName) account)
    {
        var bestName = !string.IsNullOrEmpty(account.DisplayName) ? account.DisplayName
            : (!string.IsNullOrEmpty(account.UserName) ? account.UserName : account.Name);
        if (!string.IsNullOrEmpty(account.EnterpriseName))
        {
            return $"{bestName} ({account.EnterpriseName})";
        }
        if (!string.IsNullOrEmpty(account.Name) && account.Name != bestName)
        {
            return $"{bestName} ({account.Name})";
        }
        return bestName;
    }

    private static HashSet<string> ReadRecycledUuids(string userDir)
    {
        var recycledUuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dbPath = Path.Combine(userDir, "user.db3");
        if (!File.Exists(dbPath)) return recycledUuids;

        try
        {
            using var conn = OpenSqliteConnection(dbPath, readOnly: true);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT uuid FROM developmentsync_apps_v2 WHERE isRecycleBin != 0";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (!reader.IsDBNull(0)) recycledUuids.Add(reader.GetString(0));
            }
        }
        catch { }
        return recycledUuids;
    }

    /// <summary>
    /// 轻量统计某用户下的应用数量（不递归计算各应用目录体积，大幅加速账号列表加载）。
    /// </summary>
    private static int CountLocalApps(string userDir)
    {
        var appsDir = Path.Combine(userDir, "apps");
        if (!Directory.Exists(appsDir)) return 0;

        var recycledUuids = ReadRecycledUuids(userDir);
        var count = 0;
        try
        {
            foreach (var appFolder in Directory.GetDirectories(appsDir))
            {
                var folderUuid = Path.GetFileName(appFolder);
                if (folderUuid.EndsWith("_temp", StringComparison.OrdinalIgnoreCase) ||
                    folderUuid.StartsWith("_deleted", StringComparison.OrdinalIgnoreCase)) continue;
                if (recycledUuids.Contains(folderUuid)) continue;

                var subRobot = Path.Combine(appFolder, "xbot_robot");
                var robotDir = Directory.Exists(subRobot) ? subRobot : appFolder;
                if (File.Exists(Path.Combine(robotDir, "package.json"))) count++;
            }
        }
        catch { }
        return count;
    }

    public static List<ShadowBotApp> ScanLocalApps(string? userDir = null)
    {
        if (string.IsNullOrEmpty(userDir))
        {
            var users = GetShadowBotUsers();
            if (users.Count == 0) return [];
            userDir = users[0].UserDir;
        }

        var appsDir = Path.Combine(userDir, "apps");
        if (!Directory.Exists(appsDir)) return [];

        var recycledUuids = ReadRecycledUuids(userDir);
        var apps = new List<ShadowBotApp>();

        foreach (var appFolder in Directory.GetDirectories(appsDir))
        {
            var folderUuid = Path.GetFileName(appFolder);
            if (folderUuid.EndsWith("_temp", StringComparison.OrdinalIgnoreCase) ||
                folderUuid.StartsWith("_deleted", StringComparison.OrdinalIgnoreCase)) continue;
            if (recycledUuids.Contains(folderUuid)) continue;

            var subRobot = Path.Combine(appFolder, "xbot_robot");
            var robotDir = Directory.Exists(subRobot) ? subRobot : appFolder;
            var pkgFile = Path.Combine(robotDir, "package.json");
            if (!File.Exists(pkgFile)) continue;

            try
            {
                using var jsonDoc = JsonDocument.Parse(File.ReadAllText(pkgFile));
                var root = jsonDoc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;

                var name = root.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
                    ? nameProp.GetString() ?? folderUuid : folderUuid;
                var version = root.TryGetProperty("version", out var verProp) ? verProp.ToString() : "1";
                var robotType = root.TryGetProperty("robot_type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String
                    ? typeProp.GetString() ?? "app" : "app";

                var flowCount = 0;
                if (root.TryGetProperty("flows", out var flowsProp) && flowsProp.ValueKind == JsonValueKind.Array)
                {
                    flowCount = flowsProp.GetArrayLength();
                }

                var mtime = File.GetLastWriteTime(pkgFile);
                var totalSize = GetDirectorySize(new DirectoryInfo(robotDir));

                apps.Add(new ShadowBotApp
                {
                    Uuid = folderUuid,
                    Name = name,
                    Version = version,
                    RobotDir = robotDir,
                    AppDir = appFolder,
                    Mtime = mtime,
                    MtimeStr = mtime.ToString("yyyy-MM-dd HH:mm:ss"),
                    SizeBytes = totalSize,
                    SizeStr = CommonUtil.FormatBytes(totalSize),
                    FlowCount = flowCount,
                    RobotType = robotType
                });
            }
            catch { }
        }

        return apps.OrderByDescending(a => a.Mtime).ToList();
    }

    /// <summary>
    /// 重命名应用并实时同步至本地 package.json 与影刀本地数据库 (user.db3)
    /// </summary>
    public static (bool Success, string Message) RenameApp(string userDir, ShadowBotApp app, string newName)
    {
        newName = newName.Trim();
        if (string.IsNullOrWhiteSpace(newName))
        {
            return (false, "应用名称不能为空。");
        }

        var invalidChars = Path.GetInvalidFileNameChars();
        if (newName.Any(c => invalidChars.Contains(c)))
        {
            return (false, "应用名称不能包含非法文件名字符 (\\ / : * ? \" < > |)。");
        }

        try
        {
            var pkgPaths = new List<string>();
            var p1 = Path.Combine(app.RobotDir, "package.json");
            if (File.Exists(p1)) pkgPaths.Add(p1);

            if (!string.IsNullOrEmpty(app.AppDir) && !string.Equals(app.AppDir, app.RobotDir, StringComparison.OrdinalIgnoreCase))
            {
                var p2 = Path.Combine(app.AppDir, "package.json");
                if (File.Exists(p2) && !pkgPaths.Contains(p2, StringComparer.OrdinalIgnoreCase)) pkgPaths.Add(p2);
            }

            foreach (var pkgPath in pkgPaths)
            {
                try
                {
                    var content = File.ReadAllText(pkgPath);
                    var node = JsonNode.Parse(content);
                    if (node is JsonObject jo)
                    {
                        jo["name"] = newName;
                        File.WriteAllText(pkgPath, jo.ToJsonString(CommonUtil.JsonWriteOptions), CommonUtil.Utf8NoBom);
                    }
                }
                catch (Exception ex)
                {
                    return (false, $"修改 package.json 失败: {ex.Message}");
                }
            }

            // 2. 同步更新影刀 SQLite 数据库（分表独立 try/catch，避免一张表缺席导致另一张表未更新）
            var dbPath = Path.Combine(userDir, "user.db3");
            if (File.Exists(dbPath))
            {
                var dbErrors = new List<string>();
                var updatedAnyTable = false;
                try
                {
                    using var conn = OpenSqliteConnection(dbPath, readOnly: false);
                    var nowStr = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                    var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                    try
                    {
                        using var cmd1 = conn.CreateCommand();
                        cmd1.CommandText = "UPDATE developmentsync_apps_v2 SET name = @name, modifyTime = @now, isSynchronized = 0 WHERE uuid = @uuid";
                        cmd1.Parameters.AddWithValue("@name", newName);
                        cmd1.Parameters.AddWithValue("@now", nowStr);
                        cmd1.Parameters.AddWithValue("@uuid", app.Uuid);
                        cmd1.ExecuteNonQuery();
                        updatedAnyTable = true;
                    }
                    catch (Exception ex)
                    {
                        dbErrors.Add($"developmentsync_apps_v2: {ex.Message}");
                    }

                    try
                    {
                        using var cmd2 = conn.CreateCommand();
                        cmd2.CommandText = "UPDATE development_apps SET name = @name, modifyTime = @now, updateTime = @nowMs, isSynchronized = 0 WHERE uuid = @uuid";
                        cmd2.Parameters.AddWithValue("@name", newName);
                        cmd2.Parameters.AddWithValue("@now", nowStr);
                        cmd2.Parameters.AddWithValue("@nowMs", nowMs);
                        cmd2.Parameters.AddWithValue("@uuid", app.Uuid);
                        cmd2.ExecuteNonQuery();
                        updatedAnyTable = true;
                    }
                    catch (Exception ex)
                    {
                        dbErrors.Add($"development_apps: {ex.Message}");
                    }
                }
                catch (Exception ex)
                {
                    dbErrors.Add(ex.Message);
                }

                if (!updatedAnyTable && dbErrors.Count > 0)
                {
                    app.Name = newName;
                    return (true, $"文件重命名成功，但影刀本地数据库同步提示: {string.Join("; ", dbErrors)}");
                }
            }

            app.Name = newName;
            return (true, "应用重命名成功，已同步至影刀！");
        }
        catch (Exception ex)
        {
            return (false, $"重命名应用异常: {ex.Message}");
        }
    }

    /// <summary>
    /// 删除应用并实时同步：支持彻底删除（校验网关归属后本地与云端同步销毁）或仅清除本地缓存
    /// </summary>
    public static (bool Success, string Message) DeleteApp(string userDir, ShadowBotApp app, bool deleteCloud = true)
    {
        try
        {
            var gatewayOk = false;
            string? gatewayNote = null;
            var dbUpdated = false;
            string? dbWarning = null;

            if (deleteCloud)
            {
                // 1. 仅在影刀本地网关当前登录账号与 userDir 归属一致时调用网关删除，防止误删其他账号数据
                (gatewayOk, gatewayNote) = TryShadowBotGatewayDelete(userDir, app.Uuid, app.RobotType);

                // 2. 分表更新影刀本地 SQLite 数据库 (user.db3) 标记回收状态
                var dbPath = Path.Combine(userDir, "user.db3");
                if (File.Exists(dbPath))
                {
                    var dbErrors = new List<string>();
                    try
                    {
                        using var conn = OpenSqliteConnection(dbPath, readOnly: false);
                        var nowStr = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

                        try
                        {
                            using var cmd1 = conn.CreateCommand();
                            cmd1.CommandText = "UPDATE developmentsync_apps_v2 SET isRecycleBin = 1, recycleTime = @now, modifyTime = @now, isSynchronized = 0 WHERE uuid = @uuid";
                            cmd1.Parameters.AddWithValue("@now", nowStr);
                            cmd1.Parameters.AddWithValue("@uuid", app.Uuid);
                            cmd1.ExecuteNonQuery();
                            dbUpdated = true;
                        }
                        catch (Exception ex)
                        {
                            dbErrors.Add($"developmentsync_apps_v2: {ex.Message}");
                        }

                        try
                        {
                            using var cmd2 = conn.CreateCommand();
                            cmd2.CommandText = "DELETE FROM development_apps WHERE uuid = @uuid";
                            cmd2.Parameters.AddWithValue("@uuid", app.Uuid);
                            cmd2.ExecuteNonQuery();
                            dbUpdated = true;
                        }
                        catch (Exception ex)
                        {
                            dbErrors.Add($"development_apps: {ex.Message}");
                        }
                    }
                    catch (Exception ex)
                    {
                        dbErrors.Add(ex.Message);
                    }

                    if (!dbUpdated && dbErrors.Count > 0)
                    {
                        dbWarning = string.Join("; ", dbErrors);
                    }
                }
            }

            // 3. 物理安全删除应用目录（不跟随重解析点；删除/移出均失败时诚实返回失败）
            var targetDir = !string.IsNullOrEmpty(app.AppDir) && Directory.Exists(app.AppDir) ? app.AppDir : app.RobotDir;
            var dirDeleted = true;
            var movedToTrash = false;
            string? fsError = null;
            if (Directory.Exists(targetDir))
            {
                (dirDeleted, movedToTrash, fsError) = SafeDeleteDirectory(targetDir);
            }

            if (!dirDeleted && !movedToTrash)
            {
                return (false, $"删除应用目录失败（文件可能被影刀或其他进程占用）: {fsError ?? targetDir}");
            }

            if (deleteCloud && !gatewayOk && !string.IsNullOrEmpty(dbWarning))
            {
                var diskNote = movedToTrash ? "本地目录已移出扫描路径等待释放" : "本地目录已移除";
                return (false, $"{diskNote}，但未能同步标记影刀数据库回收状态（{dbWarning}）；请关闭影刀后重试或在影刀内确认删除。");
            }

            var notes = new List<string>();
            if (deleteCloud)
            {
                notes.Add(gatewayOk
                    ? "应用已通过影刀客户端网关与本地数据库成功删除，云端与本地已同步清除！"
                    : "应用已在影刀本地数据库与文件中移除，已标记回收状态。");
                if (!string.IsNullOrEmpty(gatewayNote)) notes.Add(gatewayNote);
            }
            else
            {
                notes.Add("应用本地缓存已清除，磁盘空间已释放；影刀云端空间已保留，后续可重新下载同步。");
            }

            if (movedToTrash)
            {
                notes.Add("原目录因短暂占用已移出列表并在后台等待彻底清理。");
            }

            return (true, string.Join(" ", notes));
        }
        catch (Exception ex)
        {
            return (false, $"删除应用失败: {ex.Message}");
        }
    }

    private static bool TryParseGatewayResponse(string resStr, out int code, out string? msg)
    {
        code = -1;
        msg = null;
        if (string.IsNullOrWhiteSpace(resStr))
        {
            code = 200;
            return true;
        }
        try
        {
            using var doc = JsonDocument.Parse(resStr);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            if (root.TryGetProperty("Code", out var cp) && cp.ValueKind == JsonValueKind.Number && cp.TryGetInt32(out var c1)) code = c1;
            else if (root.TryGetProperty("code", out var c2p) && c2p.ValueKind == JsonValueKind.Number && c2p.TryGetInt32(out var c2)) code = c2;

            if (root.TryGetProperty("Message", out var mp) && mp.ValueKind == JsonValueKind.String) msg = mp.GetString();
            else if (root.TryGetProperty("msg", out var m2p) && m2p.ValueKind == JsonValueKind.String) msg = m2p.GetString();

            var okBool = (root.TryGetProperty("Success", out var s1) && s1.ValueKind == JsonValueKind.True) ||
                         (root.TryGetProperty("success", out var s2) && s2.ValueKind == JsonValueKind.True);
            return code == 0 || code == 200 || okBool;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 调用影刀客户端内建官方 API 网关 (端口 42500..42505) 进行应用发版
    /// </summary>
    public static (bool Success, string Message) PublishAppGateway(string appUuid, string updateLog = "版本更新")
    {
        var port = FindHealthyGatewayPort(TimeSpan.FromSeconds(2));
        if (port == null)
        {
            return (false, "未检测到正在运行的影刀客户端 API 网关服务 (端口 42500..42505)，请确保影刀已启动");
        }

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var publishUrl = $"http://127.0.0.1:{port}/api/v1/operator/app/publish";
            using var req = new HttpRequestMessage(HttpMethod.Post, publishUrl);
            var payload = new { AppId = appUuid, UpdateLog = updateLog };
            req.Content = new StringContent(
                JsonSerializer.Serialize(payload, CommonUtil.JsonCompactOptions),
                Encoding.UTF8,
                "application/json");

            using var resp = client.SendAsync(req).GetAwaiter().GetResult();
            var resStr = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();

            if (resp.IsSuccessStatusCode)
            {
                if (TryParseGatewayResponse(resStr, out var code, out var msg))
                {
                    return (true, "应用已通过影刀客户端网关成功发版，影刀已实时同步！");
                }
                return (false, $"影刀网关发版返回错误 ({code}): {msg ?? CommonUtil.TruncateForDisplay(resStr, 160)}");
            }

            return (false, $"影刀网关发版请求失败 (HTTP {(int)resp.StatusCode}): {CommonUtil.TruncateForDisplay(resStr, 160)}");
        }
        catch (Exception ex)
        {
            return (false, $"影刀网关发版异常: {ex.Message}");
        }
    }

    /// <summary>
    /// 调用影刀客户端内建官方 API 网关彻底删除应用（校验当前登录账号与目标 userDir 一致后才执行）。
    /// </summary>
    private static (bool GatewayOk, string? Note) TryShadowBotGatewayDelete(string userDir, string appUuid, string robotType)
    {
        var port = FindHealthyGatewayPort(TimeSpan.FromMilliseconds(800));
        if (port == null) return (false, null);

        var targetUserId = Path.GetFileName(userDir.TrimEnd('\\', '/'));
        var gwAccount = TryGetGatewayCurrentAccount(port.Value, TimeSpan.FromMilliseconds(800));
        if (gwAccount == null)
        {
            return (false, "影刀客户端网关未确认当前登录账号，已跳过网关云端删除，仅更新本地记录。");
        }
        if (!string.Equals(gwAccount.Value.UserId, targetUserId, StringComparison.OrdinalIgnoreCase))
        {
            return (false, $"当前运行中的影刀客户端登录账号 ({gwAccount.Value.UserName}) 与所选本地账号 ({targetUserId}) 不一致，已跳过网关云端删除以防误删。");
        }

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            var appType = string.Equals(robotType, "activity", StringComparison.OrdinalIgnoreCase) ? "activity" : "developed";

            var recycleUrl = $"http://127.0.0.1:{port}/api/v1/apps/{appUuid}/recycle";
            using var recycleReq = new HttpRequestMessage(HttpMethod.Post, recycleUrl);
            recycleReq.Content = new StringContent(
                JsonSerializer.Serialize(new { AppType = appType }, CommonUtil.JsonCompactOptions),
                Encoding.UTF8,
                "application/json");
            using var recResp = client.SendAsync(recycleReq).GetAwaiter().GetResult();
            var recBody = recResp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            var recOk = recResp.IsSuccessStatusCode && TryParseGatewayResponse(recBody, out _, out _);

            var deleteUrl = $"http://127.0.0.1:{port}/api/v1/apps/recycle/{appUuid}";
            using var delReq = new HttpRequestMessage(HttpMethod.Delete, deleteUrl);
            using var delResp = client.SendAsync(delReq).GetAwaiter().GetResult();
            var delBody = delResp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            var delOk = delResp.IsSuccessStatusCode && TryParseGatewayResponse(delBody, out _, out _);

            if (delOk || recOk) return (true, null);
            return (false, "影刀客户端网关未能确认云端删除，已退回本地回收标记。");
        }
        catch
        {
            return (false, null);
        }
    }

    private static void DeleteDirectoryNoFollow(string dirPath)
    {
        if (!Directory.Exists(dirPath)) return;
        if (CommonUtil.IsReparsePoint(dirPath))
        {
            // 仅解除联接/符号链接本身，绝不进入链接目标修改属性或删文件
            Directory.Delete(dirPath, recursive: false);
            return;
        }

        foreach (var file in Directory.GetFiles(dirPath))
        {
            if (!CommonUtil.IsReparsePoint(file))
            {
                try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
            }
            File.Delete(file);
        }

        foreach (var subDir in Directory.GetDirectories(dirPath))
        {
            DeleteDirectoryNoFollow(subDir);
        }

        try { File.SetAttributes(dirPath, FileAttributes.Normal); } catch { }
        Directory.Delete(dirPath, recursive: false);
    }

    internal static (bool Deleted, bool MovedToTrash, string? Error) SafeDeleteDirectory(string targetDir)
    {
        if (!Directory.Exists(targetDir)) return (true, false, null);

        string? firstErr;
        try
        {
            DeleteDirectoryNoFollow(targetDir);
            return (true, false, null);
        }
        catch (Exception ex)
        {
            firstErr = ex.Message;
        }

        // 若遇进程占用，尝试重命名为 _deleted_ 移出扫描路径并在后台重试清理
        try
        {
            var parent = Path.GetDirectoryName(targetDir);
            if (!string.IsNullOrEmpty(parent))
            {
                var trashDir = Path.Combine(parent, $"_deleted_{Guid.NewGuid():N}");
                Directory.Move(targetDir, trashDir);
                _ = Task.Run(() =>
                {
                    for (var i = 0; i < 5; i++)
                    {
                        Thread.Sleep(1000);
                        try
                        {
                            if (Directory.Exists(trashDir))
                            {
                                DeleteDirectoryNoFollow(trashDir);
                                break;
                            }
                        }
                        catch { }
                    }
                });
                return (false, true, null);
            }
        }
        catch (Exception moveEx)
        {
            return (false, false, $"{firstErr}；移出失败: {moveEx.Message}");
        }

        return (false, false, firstErr);
    }

    private static long GetDirectorySize(DirectoryInfo root)
    {
        long size = 0;
        var stack = new Stack<DirectoryInfo>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (CommonUtil.IsReparsePoint(current.FullName)) continue;

            try
            {
                foreach (var fi in current.EnumerateFiles())
                {
                    try { size += fi.Length; } catch { }
                }
            }
            catch { }

            try
            {
                foreach (var sub in current.EnumerateDirectories())
                {
                    stack.Push(sub);
                }
            }
            catch { }
        }
        return size;
    }
}
