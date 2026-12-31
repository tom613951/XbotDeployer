using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace XbotDeployer.Core.EnvShare;

public static class EnvShareConstants
{
    public const string SharedDirName = "shared_venv";
    public const string ManifestName = "state_manifest.json";
    public const string PthFilename = "zzz_shadowbot_shared.pth";
    public const string GlobalHookPyName = "_shadowbot_shared_hook.py";
    public const string GlobalHookPthName = "zzz_shadowbot_shared_hook.pth";
    public const string GlobalHookPthContent = "import _shadowbot_shared_hook\n";
    public const string GlobalHookMarker = "SHADOWBOT_ENV_SHARE_GLOBAL_HOOK_V1_2";
    public const string ScheduledTaskName = "ShadowBotEnvShareSync";
    public const string DefaultLogonDelay = "PT30S";
    public const int NtfsMaxLinksPerInode = 1000;

    public static readonly IReadOnlySet<string> ProtectedPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "pip",
        "setuptools",
        "wheel",
        "pkg-resources",
        "distribute",
        "pip-autoremove",
    };

    public static readonly IReadOnlySet<string> ProtectedSitePackagesFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "site.pth",
        "zzz_shadowbot_shared.pth",
    };

    public static readonly IReadOnlySet<string> HardlinkSkipExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".json", ".ini", ".cfg", ".conf", ".toml", ".yaml", ".yml",
        ".cache", ".dat", ".db", ".db3", ".sqlite", ".sqlite3",
        ".log", ".pyc", ".pyo", ".tmp", ".bak", ".lock", ".state", ".pid",
    };

    public static readonly IReadOnlySet<string> HardlinkSkipVenvExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".pth", ".json", ".ini", ".cfg", ".conf", ".toml", ".yaml", ".yml",
        ".cache", ".dat", ".db", ".db3", ".sqlite", ".sqlite3",
        ".log", ".pyc", ".pyo", ".tmp", ".bak", ".lock", ".state", ".pid",
    };

    public static readonly IReadOnlySet<string> HardlinkSkipVenvNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "pyvenv.cfg",
    };

    public static readonly IReadOnlySet<string> HardlinkSkipExtNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "requirements.txt",
    };

    public static readonly IReadOnlyList<(string ModuleName, string DistKey)> DeepImportCandidates = new (string, string)[]
    {
        ("cv2", "opencv-python"),
        ("scipy", "scipy"),
        ("numpy", "numpy"),
        ("pandas", "pandas"),
        ("win32api", "pywin32"),
        ("win32com.client", "pywin32"),
        ("pythoncom", "pywin32"),
        ("pywintypes", "pywin32"),
        ("zope.interface", "zope.interface"),
        ("cryptography", "cryptography"),
        ("openpyxl", "openpyxl"),
        ("sqlalchemy", "sqlalchemy"),
        ("bs4", "beautifulsoup4"),
        ("pydantic", "pydantic"),
        ("playwright", "playwright"),
        ("fontTools", "fonttools"),
        ("xlwings", "xlwings"),
        ("yaml", "pyyaml"),
        ("psycopg2", "psycopg2"),
        ("PIL", "pillow"),
        ("matplotlib", "matplotlib"),
        ("lxml", "lxml"),
        ("requests", "requests"),
        ("colorama", "colorama"),
        ("click", "click"),
        ("six", "six"),
        ("dateutil", "python-dateutil"),
    };
}

public static class EnvShareExitCodes
{
    public const int Success = 0;
    public const int Error = 1;
    public const int ShadowBotRunning = 2;
    public const int Cancelled = 130;
}

public enum MaintenanceScheduleKind { OnLogon, Daily, Weekly }
public enum EnvShareLogLevel { Info, Success, Warn, Error }

public sealed record EnvShareProgress(string Phase, int Current, int Total, string Message, EnvShareLogLevel Level = EnvShareLogLevel.Info);
public sealed record RunningProcessInfo(int Pid, string ExeName, string ImagePath);
public sealed record VolumeInfo(string VolumeRoot, string FileSystemName, uint VolumeSerial);
public sealed record WinFileInfo(uint VolumeSerial, ulong FileIndex, uint LinkCount, long FileSize, uint Attributes);
public sealed record TreeUsageStats(int FileCount, long LogicalBytes, long UniqueBytes, int HardlinkedFileCount, int ReparseSkippedCount);

public sealed record DiscoveredEnvApp(
    string AppKey, string UserId, string AppUuid, string AppName, string RobotType,
    string AppDir, string VenvName, string VenvDir, string SitePackagesDir, string? ExtDir,
    string PyvenvCfgPath, string PyvenvHome, string PyFullVersion, string PyVersion, string PyTag,
    string PythonExePath, string PthPath, bool SharedAttached, IReadOnlyList<string> ExternalDependencies);

public sealed record BasePythonTarget(
    string InstallDir, string PySubdir, string PyHome, string PythonExePath, string PyTag,
    string SitePackagesDir, string HookPyPath, string HookPthPath);

public sealed record GlobalHookTargetStatus(
    BasePythonTarget Target, bool HasPy, bool HasPth, bool Installed, bool UpToDate);

public sealed record GlobalHookStatus(
    IReadOnlyList<string> InstallDirs, IReadOnlyList<GlobalHookTargetStatus> Targets,
    int TotalTargets, int InstalledCount, int UpToDateCount, IReadOnlyList<string> ActiveTags);

public sealed record GlobalHookActionResult(
    IReadOnlyList<string> InstallDirs, int TotalTargets, int WrittenOrRemoved, int AlreadyOk,
    bool PermissionDenied, IReadOnlyList<string> ActiveTags, IReadOnlyList<string> Errors)
{
    public bool Success => Errors.Count == 0;
}

public sealed record ActivityCacheScanInfo(
    string ActivitiesRoot, int ActivityCount, int ReferencedActivities, int TotalFiles, long TotalBytes,
    int KeepCount, int PruneCount, long PruneBytes,
    IReadOnlyList<(string ActivityName, string Version, string FullPath, long SizeBytes)> PruneFiles);

public sealed record PackageCacheScanInfo(
    string PackagesRoot, int TotalFiles, long TotalBytes,
    IReadOnlyList<(string FullPath, long SizeBytes)> Files);

public sealed record EnvShareScanReport(
    string RootDir, string SharedRoot, VolumeInfo Volume, bool IsNtfs,
    IReadOnlyList<RunningProcessInfo> RunningProcesses,
    GlobalHookStatus HookStatus, MaintenanceTaskStatus TaskStatus,
    IReadOnlyList<DiscoveredEnvApp> Apps,
    TreeUsageStats Usage,
    IReadOnlyDictionary<string, int> PoolPackageCounts,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>>> VersionConflicts,
    long EstimatedHardlinkSavingsBytes,
    ActivityCacheScanInfo ActivityCache, PackageCacheScanInfo PackageCache,
    int ManifestAppCount, int StaleManifestAppCount);

public sealed record EnvShareApplyOptions(
    string? RootDir = null, string? InstallDir = null, string? AppUuidPrefix = null,
    bool DryRun = false, bool Force = false, bool Quiet = false,
    bool NoHook = false, bool NoHardlink = false, bool NoCleanCache = false,
    int KeepLatestActivities = 1, bool KeepPackagesCache = false);

public sealed record EnvShareApplyResult(
    int ExitCode, bool SkippedBecauseRunning, bool DryRun,
    GlobalHookActionResult? HookResult,
    int MigratedPackages, int CopiedToPoolPackages, int PthFilesWritten, int SkippedConflicts,
    int RemovedLocalFiles, int RemovedOrphanPyc,
    int HardlinkScannedFiles, int HardlinkLinkedFiles, long HardlinkSavedBytes,
    CacheCleanResult? CacheResult,
    long BeforeUniqueBytes, long AfterUniqueBytes, long NetFreedBytes,
    IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings);

public sealed record CacheCleanOptions(
    string? RootDir = null, bool DryRun = false, bool Force = false, bool Quiet = false,
    int KeepLatestActivities = 1, bool KeepPackagesCache = false);

public sealed record CacheCleanResult(
    int ExitCode, bool SkippedBecauseRunning, bool DryRun,
    int ActivitiesDeleted, long ActivitiesFreedBytes, int ActivitiesKept,
    int PackagesDeleted, long PackagesFreedBytes, long TotalFreedBytes,
    IReadOnlyList<string> Errors);

public sealed record RollbackOptions(
    string? RootDir = null, string? InstallDir = null, string? AppUuidPrefix = null,
    bool All = false, bool RemoveHook = false, bool BreakHardlinks = false,
    bool Force = false);

public sealed record RollbackResult(
    int ExitCode, int TargetApps, int RestoredPackages, int RestoredFiles,
    int KeptLocalOverrides, int RemovedPthFiles, int RemovedHookTargets,
    int BrokenHardlinks, bool RemovedSharedPool, IReadOnlyList<string> Errors,
    bool HookPermissionDenied = false);

public sealed record BarePythonCheckResult(string PyTag, string PythonExePath, bool Untouched, string? Error);
public sealed record DeepImportResult(string ModuleName, bool Ok, string? Source, string? FilePath, string? Error);

public sealed record AppVerifyResult(
    string AppUuid, string AppName, string VenvName, string PyVersion, string ShareMode,
    bool SharedAttached, bool GlobalHookActive, bool Passed,
    bool SysPathOrderOk, int LocalIdx, int SharedIdx, int BaseIdx,
    bool Xbot204Ok, bool PipOk, string? PipVersion, int InstalledPackageCount,
    IReadOnlyList<string> MissingDependencies, IReadOnlyList<string> VersionMismatches,
    IReadOnlyList<DeepImportResult> ImportResults,
    IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings,
    bool? BareEngineOk = null);

public sealed record EnvVerifyReport(
    bool AllPassed, GlobalHookStatus HookStatus,
    IReadOnlyList<BarePythonCheckResult> BareChecks,
    IReadOnlyList<AppVerifyResult> Apps);

public sealed record MaintenanceTaskStatus(
    bool Installed, string TaskName, MaintenanceScheduleKind? ScheduleKind,
    string? Delay, string? TimeOfDay, string? Command, string? Arguments,
    bool PointsToCurrentExe, bool PointsToLegacyPython, string? RawXml, string? Error,
    DayOfWeek? WeeklyDay = null);

public sealed record MaintenanceTaskOptions(
    MaintenanceScheduleKind Schedule = MaintenanceScheduleKind.OnLogon,
    string Delay = EnvShareConstants.DefaultLogonDelay,
    string TimeOfDay = "03:00",
    string? RootDir = null,
    DayOfWeek WeeklyDay = DayOfWeek.Monday);

public sealed record MaintenanceTaskActionResult(bool Success, int ExitCode, string Message, string? Error);

// Manifest DTOs (strictly matching state_manifest.json snake_case schema)
public sealed class StateManifest
{
    [JsonPropertyName("schema_version")] public int SchemaVersion { get; set; } = 1;
    [JsonPropertyName("updated_at")] public string UpdatedAt { get; set; } = "";
    [JsonPropertyName("pools")] public Dictionary<string, ManifestPoolEntry> Pools { get; set; } = new();
    [JsonPropertyName("apps")] public Dictionary<string, ManifestAppEntry> Apps { get; set; } = new();
    [JsonExtensionData] public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public sealed class ManifestPoolEntry
{
    [JsonPropertyName("site_packages")] public string SitePackages { get; set; } = "";
    [JsonPropertyName("packages")] public Dictionary<string, ManifestPackageRef> Packages { get; set; } = new();
    [JsonExtensionData] public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public sealed class ManifestPackageRef
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("dist_info")] public string DistInfo { get; set; } = "";
    [JsonExtensionData] public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public sealed class ManifestAppEntry
{
    [JsonPropertyName("user_id")] public string UserId { get; set; } = "";
    [JsonPropertyName("app_uuid")] public string AppUuid { get; set; } = "";
    [JsonPropertyName("app_name")] public string AppName { get; set; } = "";
    [JsonPropertyName("venv_name")] public string VenvName { get; set; } = "";
    [JsonPropertyName("venv_path")] public string VenvPath { get; set; } = "";
    [JsonPropertyName("site_packages")] public string SitePackages { get; set; } = "";
    [JsonPropertyName("py_tag")] public string PyTag { get; set; } = "py37";
    [JsonPropertyName("pth_file")] public string PthFile { get; set; } = "";
    [JsonPropertyName("migrated_packages")] public List<ManifestMigratedPackage> MigratedPackages { get; set; } = new();
    [JsonExtensionData] public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public sealed class ManifestMigratedPackage
{
    [JsonPropertyName("norm_name")] public string NormName { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("dist_info")] public string DistInfo { get; set; } = "";
    [JsonExtensionData] public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public static class EnvShareFormat
{
    private static readonly Regex Pep503NormRegex = new("[-_.]+", RegexOptions.Compiled);
    private static readonly Regex Pep440Regex = new(
        @"^v?(?:(?<epoch>\d+)!)?(?<release>\d+(?:\.\d+)*)(?:[-_.]?(?<preL>alpha|beta|preview|pre|rc|a|b|c)[-_.]?(?<preN>\d*))?(?:(?:-(?<postN1>\d+))|(?:[-_.]?(?<postL>post|rev|r)[-_.]?(?<postN2>\d*)))?(?:[-_.]?dev[-_.]?(?<devN>\d*))?(?:\+(?<local>[a-zA-Z0-9._-]+))?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex VersionTokenRegex = new(@"\d+|[a-zA-Z]+", RegexOptions.Compiled);

    public static string FormatBytes(long numBytes) => CommonUtil.FormatBytes(numBytes);

    public static string NormalizePackageName(string name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        return Pep503NormRegex.Replace(name.Trim(), "-").ToLowerInvariant();
    }

    /// <summary>
    /// 按 PEP 440 语义比较版本号（支持大整数、epoch、dev &lt; a &lt; b &lt; rc &lt; final &lt; post、local）。
    /// 对非标准版本字符串回退为词元比较。
    /// </summary>
    public static int CompareVersions(string? a, string? b)
    {
        var sa = (a ?? "").Trim();
        var sb = (b ?? "").Trim();
        if (string.Equals(sa, sb, StringComparison.OrdinalIgnoreCase)) return 0;

        if (TryParsePep440(sa, out var pa) && TryParsePep440(sb, out var pb))
        {
            return pa.CompareTo(pb);
        }

        var ta = ParseFallbackTokens(sa);
        var tb = ParseFallbackTokens(sb);
        var len = Math.Min(ta.Count, tb.Count);
        for (var i = 0; i < len; i++)
        {
            var cmp = ta[i].Kind.CompareTo(tb[i].Kind);
            if (cmp != 0) return cmp;
            cmp = ta[i].Kind == 1
                ? ta[i].Number.CompareTo(tb[i].Number)
                : string.CompareOrdinal(ta[i].Text, tb[i].Text);
            if (cmp != 0) return cmp;
        }
        return ta.Count.CompareTo(tb.Count);
    }

    public static string NowIso()
    {
        return DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
    }

    private readonly record struct Pep440Version(
        BigInteger Epoch,
        List<BigInteger> Release,
        bool HasPre,
        int PreStage,
        BigInteger PreNum,
        bool HasPost,
        BigInteger PostNum,
        bool HasDev,
        BigInteger DevNum,
        string Local) : IComparable<Pep440Version>
    {
        public int CompareTo(Pep440Version other)
        {
            var c = Epoch.CompareTo(other.Epoch);
            if (c != 0) return c;

            var relLen = Math.Max(Release.Count, other.Release.Count);
            for (var i = 0; i < relLen; i++)
            {
                var ra = i < Release.Count ? Release[i] : BigInteger.Zero;
                var rb = i < other.Release.Count ? other.Release[i] : BigInteger.Zero;
                c = ra.CompareTo(rb);
                if (c != 0) return c;
            }

            // PEP 440 顺序（同一 release 段）：
            // .devN (tier 0) < aN/bN/rcN (tier 1) < final (tier 2) < .postN (tier 3)
            c = GetPhaseTier().CompareTo(other.GetPhaseTier());
            if (c != 0) return c;

            if (HasPre && other.HasPre)
            {
                c = PreStage.CompareTo(other.PreStage);
                if (c != 0) return c;
                c = PreNum.CompareTo(other.PreNum);
                if (c != 0) return c;
            }

            // 同级内：.devN < 无 post/dev < .postN（如 1.0a1.dev1 < 1.0a1 < 1.0a1.post1）
            c = GetSubTier().CompareTo(other.GetSubTier());
            if (c != 0) return c;

            if (HasPost && other.HasPost)
            {
                c = PostNum.CompareTo(other.PostNum);
                if (c != 0) return c;
            }

            if (HasDev && other.HasDev)
            {
                c = DevNum.CompareTo(other.DevNum);
                if (c != 0) return c;
            }

            // 本地版本段：无 local < 有 local
            var aHasLocal = !string.IsNullOrEmpty(Local);
            var bHasLocal = !string.IsNullOrEmpty(other.Local);
            if (aHasLocal != bHasLocal) return aHasLocal ? 1 : -1;
            if (aHasLocal)
            {
                var la = ParseFallbackTokens(Local);
                var lb = ParseFallbackTokens(other.Local);
                var ll = Math.Min(la.Count, lb.Count);
                for (var i = 0; i < ll; i++)
                {
                    c = la[i].Kind.CompareTo(lb[i].Kind);
                    if (c != 0) return c;
                    c = la[i].Kind == 1 ? la[i].Number.CompareTo(lb[i].Number) : string.CompareOrdinal(la[i].Text, lb[i].Text);
                    if (c != 0) return c;
                }
                return la.Count.CompareTo(lb.Count);
            }
            return 0;
        }

        private int GetPhaseTier()
        {
            // 纯 .dev（无 pre 且无 post）排在所有 pre 之前
            if (!HasPre && !HasPost && HasDev) return 0;
            if (HasPre) return 1;
            if (HasPost) return 3;
            return 2;
        }

        private int GetSubTier()
        {
            // 在 pre 或 post 内部比较 dev/plain/post 次序
            if (HasPre)
            {
                if (HasDev && !HasPost) return 0;
                if (!HasPost) return 1;
                // post 内若带 dev 排在无 dev 的 post 之前
                return HasDev ? 2 : 3;
            }
            if (HasPost)
            {
                return HasDev ? 0 : 1;
            }
            return 0;
        }
    }

    private static bool TryParsePep440(string s, out Pep440Version ver)
    {
        ver = default;
        if (string.IsNullOrEmpty(s)) return false;
        var m = Pep440Regex.Match(s);
        if (!m.Success) return false;

        var epoch = m.Groups["epoch"].Success && BigInteger.TryParse(m.Groups["epoch"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var ep)
            ? ep : BigInteger.Zero;

        var relParts = m.Groups["release"].Value.Split('.');
        var release = new List<BigInteger>(relParts.Length);
        foreach (var rp in relParts)
        {
            if (!BigInteger.TryParse(rp, NumberStyles.None, CultureInfo.InvariantCulture, out var num)) return false;
            release.Add(num);
        }

        var hasPre = m.Groups["preL"].Success;
        var preStage = 0;
        var preNum = BigInteger.Zero;
        if (hasPre)
        {
            preStage = m.Groups["preL"].Value.ToLowerInvariant() switch
            {
                "a" or "alpha" => 0,
                "b" or "beta" => 1,
                _ => 2, // c, rc, pre, preview
            };
            if (m.Groups["preN"].Length > 0 && BigInteger.TryParse(m.Groups["preN"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var pn))
            {
                preNum = pn;
            }
        }

        var hasPost = m.Groups["postN1"].Success || m.Groups["postL"].Success;
        var postNum = BigInteger.Zero;
        if (m.Groups["postN1"].Success && BigInteger.TryParse(m.Groups["postN1"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var p1))
        {
            postNum = p1;
        }
        else if (m.Groups["postL"].Success && m.Groups["postN2"].Length > 0 && BigInteger.TryParse(m.Groups["postN2"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var p2))
        {
            postNum = p2;
        }

        var hasDev = m.Groups["devN"].Success;
        var devNum = BigInteger.Zero;
        if (hasDev && m.Groups["devN"].Length > 0 && BigInteger.TryParse(m.Groups["devN"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var dn))
        {
            devNum = dn;
        }

        var local = m.Groups["local"].Success ? m.Groups["local"].Value.ToLowerInvariant() : "";
        ver = new Pep440Version(epoch, release, hasPre, preStage, preNum, hasPost, postNum, hasDev, devNum, local);
        return true;
    }

    private readonly record struct VersionToken(int Kind, BigInteger Number, string Text);

    private static List<VersionToken> ParseFallbackTokens(string s)
    {
        var list = new List<VersionToken>();
        foreach (Match m in VersionTokenRegex.Matches(s))
        {
            if (char.IsDigit(m.Value[0]) && BigInteger.TryParse(m.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var num))
            {
                list.Add(new VersionToken(1, num, ""));
            }
            else
            {
                list.Add(new VersionToken(0, BigInteger.Zero, m.Value.ToLowerInvariant()));
            }
        }
        return list;
    }
}
