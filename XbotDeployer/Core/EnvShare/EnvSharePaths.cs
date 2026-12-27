using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace XbotDeployer.Core.EnvShare;

public static class EnvSharePaths
{
    private const string ShadowBotUninstallSubkey =
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{CD0C508E-D6A7-48D3-93D7-269FA68A1440}_is1";

    private static readonly Regex PythonDllRegex = new(@"^python(\d)(\d+)\.dll$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PythonDirRegex = new(@"python(\d)(\d+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex VenvDirRegex = new(@"venv(\d)(\d+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PyVersionLineRegex = new(@"^(\d+)\.(\d+)", RegexOptions.Compiled);

    public static string ResolveRootDir(string? explicitRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitRoot))
        {
            return Win32FsInterop.StripLongPathPrefix(Path.GetFullPath(explicitRoot.Trim()));
        }
        return Win32FsInterop.StripLongPathPrefix(Path.GetFullPath(Scanner.GetDefaultShadowBotDir()));
    }

    public static string GetSharedRoot(string rootDir)
    {
        return Path.Combine(ResolveRootDir(rootDir), EnvShareConstants.SharedDirName);
    }

    public static string GetManifestPath(string rootDir)
    {
        return Path.Combine(GetSharedRoot(rootDir), EnvShareConstants.ManifestName);
    }

    public static List<string> DetectAllVersionedInstallDirs(
        string? explicitInstallDir = null,
        IEnumerable<DiscoveredEnvApp>? discoveredApps = null)
    {
        var found = new List<(string VersionPart, string FullPath)>();
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddCandidate(string? d)
        {
            if (string.IsNullOrWhiteSpace(d)) return;
            string full;
            try
            {
                full = Win32FsInterop.StripLongPathPrefix(Path.GetFullPath(d.Trim().TrimEnd('\\', '/')));
            }
            catch
            {
                return;
            }
            if (!IsValidInstallDir(full)) return;
            if (!seenDirs.Add(full)) return;
            var bn = Path.GetFileName(full);
            var verPart = bn.StartsWith("shadowbot-", StringComparison.OrdinalIgnoreCase) ? bn[10..] : "0";
            found.Add((verPart, full));
        }

        if (!string.IsNullOrWhiteSpace(explicitInstallDir))
        {
            var ap = Win32FsInterop.StripLongPathPrefix(Path.GetFullPath(explicitInstallDir.Trim().TrimEnd('\\', '/')));
            if (IsValidInstallDir(ap))
            {
                return new List<string> { ap };
            }
            if (Win32FsInterop.DirectoryExistsLong(ap))
            {
                try
                {
                    foreach (var sub in Directory.EnumerateDirectories(Win32FsInterop.ToLongPath(ap)))
                    {
                        var subClean = Win32FsInterop.StripLongPathPrefix(sub);
                        var name = Path.GetFileName(subClean);
                        if (name.StartsWith("shadowbot-", StringComparison.OrdinalIgnoreCase))
                        {
                            AddCandidate(subClean);
                        }
                    }
                }
                catch
                {
                    // Ignore unreadable explicit install directory.
                }
            }
            if (found.Count > 0)
            {
                found.Sort((a, b) => EnvShareFormat.CompareVersions(b.VersionPart, a.VersionPart));
                return found.Select(x => x.FullPath).ToList();
            }
            return new List<string>();
        }

        // 1. From discovered apps' pyvenv.cfg home parents
        if (discoveredApps is not null)
        {
            foreach (var app in discoveredApps)
            {
                if (string.IsNullOrWhiteSpace(app.PyvenvHome)) continue;
                try
                {
                    var parent = Path.GetDirectoryName(Path.GetFullPath(app.PyvenvHome.TrimEnd('\\', '/')));
                    AddCandidate(parent);
                }
                catch
                {
                    // Ignore invalid pyvenv home paths.
                }
            }
        }

        // 2. Reuse Scanner.DetectShadowBotInstallDirs + standard env dirs + explicit Uninstall registry keys
        var rawParents = new List<string>();
        try
        {
            rawParents.AddRange(Scanner.DetectShadowBotInstallDirs());
        }
        catch
        {
            // Best-effort scanner discovery.
        }

        foreach (var envKey in new[] { "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "LOCALAPPDATA" })
        {
            var val = Environment.GetEnvironmentVariable(envKey);
            if (!string.IsNullOrWhiteSpace(val))
            {
                rawParents.Add(Path.Combine(val, "ShadowBot"));
            }
        }
        rawParents.Add(@"C:\Program Files\ShadowBot");
        rawParents.Add(@"C:\Program Files (x86)\ShadowBot");
        rawParents.Add(@"D:\ShadowBot");
        rawParents.Add(@"E:\ShadowBot");

        ReadExplicitUninstallLocations(rawParents);

        var seenParents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in rawParents)
        {
            if (string.IsNullOrWhiteSpace(p)) continue;
            string clean;
            try
            {
                clean = Win32FsInterop.StripLongPathPrefix(Path.GetFullPath(p.Trim().TrimEnd('\\', '/')));
            }
            catch
            {
                continue;
            }
            if (!seenParents.Add(clean)) continue;
            if (!Win32FsInterop.DirectoryExistsLong(clean)) continue;
            AddCandidate(clean);
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(Win32FsInterop.ToLongPath(clean)))
                {
                    var subClean = Win32FsInterop.StripLongPathPrefix(sub);
                    var name = Path.GetFileName(subClean);
                    if (name.StartsWith("shadowbot-", StringComparison.OrdinalIgnoreCase))
                    {
                        AddCandidate(subClean);
                    }
                }
            }
            catch
            {
                // Ignore unreadable parent directories.
            }
        }

        found.Sort((a, b) => EnvShareFormat.CompareVersions(b.VersionPart, a.VersionPart));
        return found.Select(x => x.FullPath).ToList();
    }

    private static bool IsValidInstallDir(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Win32FsInterop.DirectoryExistsLong(dir)) return false;
        try
        {
            foreach (var sub in Directory.EnumerateDirectories(Win32FsInterop.ToLongPath(dir)))
            {
                var cleanSub = Win32FsInterop.StripLongPathPrefix(sub);
                var name = Path.GetFileName(cleanSub);
                if (!name.StartsWith("python", StringComparison.OrdinalIgnoreCase)) continue;
                if (Win32FsInterop.FileExistsLong(Path.Combine(cleanSub, "python.exe"))) return true;
            }
        }
        catch
        {
            // Ignore unreadable directory.
        }
        return false;
    }

    private static void ReadExplicitUninstallLocations(List<string> results)
    {
        var targets = new (RegistryHive Hive, RegistryView View, string SubKey)[]
        {
            (RegistryHive.LocalMachine, RegistryView.Registry64, ShadowBotUninstallSubkey),
            (RegistryHive.LocalMachine, RegistryView.Registry32, ShadowBotUninstallSubkey),
            (RegistryHive.CurrentUser, RegistryView.Registry64, ShadowBotUninstallSubkey),
            (RegistryHive.CurrentUser, RegistryView.Registry32, ShadowBotUninstallSubkey),
        };
        foreach (var (hive, view, subKey) in targets)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var key = baseKey.OpenSubKey(subKey);
                var val = key?.GetValue("InstallLocation") as string;
                if (!string.IsNullOrWhiteSpace(val))
                {
                    results.Add(val.Trim().TrimEnd('\\', '/'));
                }
            }
            catch
            {
                // Registry key may not exist or be inaccessible.
            }
        }
    }

    public static List<BasePythonTarget> FindBasePythonTargets(IEnumerable<string> installDirs)
    {
        var targets = new List<BasePythonTarget>();
        var seenSp = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var inst in installDirs)
        {
            if (string.IsNullOrWhiteSpace(inst)) continue;
            var instClean = Win32FsInterop.StripLongPathPrefix(Path.GetFullPath(inst));
            if (!Win32FsInterop.DirectoryExistsLong(instClean)) continue;
            List<string> subdirs;
            try
            {
                subdirs = Directory.EnumerateDirectories(Win32FsInterop.ToLongPath(instClean))
                    .Select(Win32FsInterop.StripLongPathPrefix)
                    .OrderBy(p => Path.GetFileName(p), StringComparer.Ordinal)
                    .ToList();
            }
            catch
            {
                continue;
            }
            foreach (var pyHome in subdirs)
            {
                var sub = Path.GetFileName(pyHome);
                if (!sub.StartsWith("python", StringComparison.OrdinalIgnoreCase)) continue;
                var pyExe = Path.Combine(pyHome, "python.exe");
                var spDir = Path.Combine(pyHome, "Lib", "site-packages");
                if (!Win32FsInterop.FileExistsLong(pyExe) || !Win32FsInterop.DirectoryExistsLong(spDir)) continue;
                var spFull = Win32FsInterop.StripLongPathPrefix(Path.GetFullPath(spDir));
                if (!seenSp.Add(spFull)) continue;
                targets.Add(new BasePythonTarget(
                    instClean,
                    sub,
                    pyHome,
                    pyExe,
                    InferBasePythonTag(pyHome),
                    spFull,
                    Path.Combine(spFull, EnvShareConstants.GlobalHookPyName),
                    Path.Combine(spFull, EnvShareConstants.GlobalHookPthName)));
            }
        }
        return targets;
    }

    private static bool TryInferFromPythonDlls(string? pyHome, out int major, out int minor)
    {
        major = 0;
        minor = 0;
        if (string.IsNullOrWhiteSpace(pyHome) || !Win32FsInterop.DirectoryExistsLong(pyHome)) return false;
        try
        {
            foreach (var fp in Directory.EnumerateFiles(Win32FsInterop.ToLongPath(pyHome)))
            {
                var fn = Path.GetFileName(fp);
                var dm = PythonDllRegex.Match(fn);
                if (dm.Success
                    && int.TryParse(dm.Groups[1].Value, out major)
                    && int.TryParse(dm.Groups[2].Value, out minor))
                {
                    return true;
                }
            }
        }
        catch
        {
            // Ignore unreadable python home directory.
        }
        return false;
    }

    public static string InferBasePythonTag(string pyHome)
    {
        if (TryInferFromPythonDlls(pyHome, out var maj, out var mn))
        {
            return $"py{maj}{mn}";
        }
        var baseName = Path.GetFileName((pyHome ?? "").TrimEnd('\\', '/'));
        var bm = PythonDirRegex.Match(baseName);
        if (bm.Success
            && int.TryParse(bm.Groups[1].Value, out maj)
            && int.TryParse(bm.Groups[2].Value, out mn))
        {
            return $"py{maj}{mn}";
        }
        return "py37";
    }

    public static List<DiscoveredEnvApp> DiscoverApps(string rootDir, string? appUuidPrefix = null)
    {
        var resolvedRoot = ResolveRootDir(rootDir);
        var usersDir = Path.Combine(resolvedRoot, "users");
        var apps = new List<DiscoveredEnvApp>();
        if (!Win32FsInterop.DirectoryExistsLong(usersDir)) return apps;

        var filter = string.IsNullOrWhiteSpace(appUuidPrefix) ? null : appUuidPrefix.Trim();

        List<string> userDirs;
        try
        {
            userDirs = Directory.EnumerateDirectories(Win32FsInterop.ToLongPath(usersDir))
                .Select(Win32FsInterop.StripLongPathPrefix)
                .OrderBy(p => Path.GetFileName(p), StringComparer.Ordinal)
                .ToList();
        }
        catch
        {
            return apps;
        }

        foreach (var userDir in userDirs)
        {
            var userId = Path.GetFileName(userDir);
            var appsDir = Path.Combine(userDir, "apps");
            if (!Win32FsInterop.DirectoryExistsLong(appsDir)) continue;

            List<string> appDirs;
            try
            {
                appDirs = Directory.EnumerateDirectories(Win32FsInterop.ToLongPath(appsDir))
                    .Select(Win32FsInterop.StripLongPathPrefix)
                    .OrderBy(p => Path.GetFileName(p), StringComparer.Ordinal)
                    .ToList();
            }
            catch
            {
                continue;
            }

            foreach (var appDir in appDirs)
            {
                var appUuid = Path.GetFileName(appDir);
                if (filter is not null && !appUuid.StartsWith(filter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var pj = ReadPackageJsonInfo(appDir);
                var appName = !string.IsNullOrEmpty(pj.Name)
                    ? pj.Name
                    : (appUuid.Length >= 8 ? appUuid[..8] : appUuid);
                var robotType = !string.IsNullOrEmpty(pj.RobotType) ? pj.RobotType : "app";
                var extDir = Path.Combine(appDir, "xbot_extensions");
                string? resolvedExtDir = Win32FsInterop.DirectoryExistsLong(extDir) ? extDir : null;

                List<string> subdirs;
                try
                {
                    subdirs = Directory.EnumerateDirectories(Win32FsInterop.ToLongPath(appDir))
                        .Select(Win32FsInterop.StripLongPathPrefix)
                        .OrderBy(p => Path.GetFileName(p), StringComparer.Ordinal)
                        .ToList();
                }
                catch
                {
                    continue;
                }

                foreach (var venvDir in subdirs)
                {
                    var venvName = Path.GetFileName(venvDir);
                    if (!venvName.StartsWith("venv", StringComparison.OrdinalIgnoreCase)) continue;
                    var cfgPath = Path.Combine(venvDir, "pyvenv.cfg");
                    var spDir = Path.Combine(venvDir, "Lib", "site-packages");
                    if (!Win32FsInterop.FileExistsLong(cfgPath) || !Win32FsInterop.DirectoryExistsLong(spDir)) continue;

                    var cfg = ParsePyvenvCfg(cfgPath);
                    var (pyVer, pyTag) = InferPythonMajorMinor(cfg, venvName);
                    cfg.TryGetValue("home", out var pyvenvHome);
                    cfg.TryGetValue("version", out var pyFullVer);
                    pyvenvHome ??= "";
                    pyFullVer = string.IsNullOrEmpty(pyFullVer) ? pyVer : pyFullVer;
                    var pyExe = Path.Combine(venvDir, "Scripts", "python.exe");
                    var pthPath = Path.Combine(spDir, EnvShareConstants.PthFilename);
                    var appKey = $"{userId}/{appUuid}/{venvName}";

                    apps.Add(new DiscoveredEnvApp(
                        appKey,
                        userId,
                        appUuid,
                        appName,
                        robotType,
                        appDir,
                        venvName,
                        venvDir,
                        spDir,
                        resolvedExtDir,
                        cfgPath,
                        pyvenvHome,
                        pyFullVer,
                        pyVer,
                        pyTag,
                        pyExe,
                        pthPath,
                        Win32FsInterop.FileExistsLong(pthPath),
                        pj.ExternalDependencies));
                }
            }
        }

        return apps;
    }

    internal static Dictionary<string, string> ParsePyvenvCfg(string cfgPath)
    {
        var data = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var sr = new StreamReader(Win32FsInterop.ToLongPath(cfgPath), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string? line;
            while ((line = sr.ReadLine()) is not null)
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
                var idx = trimmed.IndexOf('=');
                if (idx < 0) continue;
                var key = trimmed[..idx].Trim().ToLowerInvariant();
                var val = trimmed[(idx + 1)..].Trim();
                data[key] = val;
            }
        }
        catch
        {
            // Ignore unreadable pyvenv.cfg.
        }
        return data;
    }

    internal static (string PyVersion, string PyTag) InferPythonMajorMinor(Dictionary<string, string> cfg, string venvName)
    {
        if (cfg.TryGetValue("version", out var ver) && !string.IsNullOrEmpty(ver))
        {
            var m = PyVersionLineRegex.Match(ver);
            if (m.Success
                && int.TryParse(m.Groups[1].Value, out var maj)
                && int.TryParse(m.Groups[2].Value, out var mn))
            {
                return ($"{maj}.{mn}", $"py{maj}{mn}");
            }
        }
        if (cfg.TryGetValue("home", out var home) && !string.IsNullOrWhiteSpace(home))
        {
            if (TryInferFromPythonDlls(home, out var maj, out var mn))
            {
                return ($"{maj}.{mn}", $"py{maj}{mn}");
            }
            var homeBase = Path.GetFileName(home.TrimEnd('\\', '/'));
            var hm = PythonDirRegex.Match(homeBase);
            if (hm.Success
                && int.TryParse(hm.Groups[1].Value, out maj)
                && int.TryParse(hm.Groups[2].Value, out mn))
            {
                return ($"{maj}.{mn}", $"py{maj}{mn}");
            }
        }
        var vm = VenvDirRegex.Match(venvName ?? "");
        if (vm.Success
            && int.TryParse(vm.Groups[1].Value, out var vMaj)
            && int.TryParse(vm.Groups[2].Value, out var vMn))
        {
            return ($"{vMaj}.{vMn}", $"py{vMaj}{vMn}");
        }
        return ("3.7", "py37");
    }

    internal static JsonDocument? ReadPackageJsonDocument(string appDir)
    {
        var candidates = new[]
        {
            Path.Combine(appDir, "xbot_robot", "package.json"),
            Path.Combine(appDir, "xbot_activity", "package.json"),
            Path.Combine(appDir, "package.json"),
        };
        foreach (var pj in candidates)
        {
            if (!Win32FsInterop.FileExistsLong(pj)) continue;
            try
            {
                var text = File.ReadAllText(Win32FsInterop.ToLongPath(pj), Encoding.UTF8);
                if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
                var doc = JsonDocument.Parse(text);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    return doc;
                }
                doc.Dispose();
            }
            catch
            {
                // Try next candidate.
            }
        }
        return null;
    }

    private static (string? Name, string? RobotType, List<string> ExternalDependencies) ReadPackageJsonInfo(string appDir)
    {
        using var doc = ReadPackageJsonDocument(appDir);
        if (doc is null) return (null, null, new List<string>());
        var root = doc.RootElement;
        string? name = null;
        string? robotType = null;
        var extDeps = new List<string>();
        if (root.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
        {
            name = nameEl.GetString();
        }
        if (root.TryGetProperty("robot_type", out var rtEl) && rtEl.ValueKind == JsonValueKind.String)
        {
            robotType = rtEl.GetString();
        }
        if (root.TryGetProperty("external_dependencies", out var depsEl) && depsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in depsEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var s = item.GetString();
                    if (s is not null) extDeps.Add(s);
                }
            }
        }
        return (name, robotType, extDeps);
    }
}
