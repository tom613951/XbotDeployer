using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace XbotDeployer.Core.EnvShare;

public static class SharedPoolEngine
{
    private static UTF8Encoding Utf8NoBom => CommonUtil.Utf8NoBom;
    private static readonly UTF8Encoding Utf8Replace = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
    private static JsonSerializerOptions ManifestJsonOptions => CommonUtil.JsonWriteOptions;
    private static readonly Regex ActivityReqRegex = new(@"^([A-Za-z0-9_.-]+)\s*==\s*([^\s;#]+)", RegexOptions.Compiled);
    private static readonly Regex ReqPkgNameRegex = new(@"^([A-Za-z0-9_.-]+)", RegexOptions.Compiled);

    internal sealed class DistInfo
    {
        public string Name { get; init; } = "";
        public string NormName { get; init; } = "";
        public string Version { get; init; } = "0";
        public string DistInfoDirName { get; init; } = "";
        public bool HasRecord { get; init; }
        public List<string> InSpFiles { get; init; } = new();
        public HashSet<string> InSpKeys { get; init; } = new(StringComparer.Ordinal);
        public List<string> MissingFiles { get; init; } = new();
        public bool TouchesProtected { get; init; }
        public bool HasCollision { get; set; }
        public bool Protected { get; init; }
        public bool Eligible { get; set; }
    }

    public static StateManifest LoadManifest(string rootDir)
    {
        var path = EnvSharePaths.GetManifestPath(rootDir);
        if (Win32FsInterop.FileExistsLong(path))
        {
            try
            {
                var text = File.ReadAllText(Win32FsInterop.ToLongPath(path), Utf8Replace);
                if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
                var manifest = JsonSerializer.Deserialize<StateManifest>(text, ManifestJsonOptions);
                if (manifest is not null)
                {
                    manifest.Pools ??= new Dictionary<string, ManifestPoolEntry>();
                    manifest.Apps ??= new Dictionary<string, ManifestAppEntry>();
                    return manifest;
                }
                BackupCorruptManifest(path);
            }
            catch (FileNotFoundException)
            {
                // Removed concurrently; return fresh manifest without creating a backup.
            }
            catch (DirectoryNotFoundException)
            {
                // Parent removed concurrently; return fresh manifest without creating a backup.
            }
            catch
            {
                // Preserve unreadable/corrupt manifest before returning a fresh one.
                BackupCorruptManifest(path);
            }
        }
        return new StateManifest
        {
            SchemaVersion = 1,
            UpdatedAt = EnvShareFormat.NowIso(),
            Pools = new Dictionary<string, ManifestPoolEntry>(),
            Apps = new Dictionary<string, ManifestAppEntry>(),
        };
    }

    private static void BackupCorruptManifest(string manifestPath)
    {
        try
        {
            var stamp = DateTime.Now.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
            var backupPath = $"{manifestPath}.corrupt.{stamp}.bak";
            File.Copy(Win32FsInterop.ToLongPath(manifestPath), Win32FsInterop.ToLongPath(backupPath), overwrite: true);
        }
        catch
        {
            // Best-effort backup; never throw from manifest recovery.
        }
    }

    public static void SaveManifest(string rootDir, StateManifest manifest)
    {
        manifest.SchemaVersion = 1;
        manifest.UpdatedAt = EnvShareFormat.NowIso();
        manifest.Pools ??= new Dictionary<string, ManifestPoolEntry>();
        manifest.Apps ??= new Dictionary<string, ManifestAppEntry>();
        var json = JsonSerializer.Serialize(manifest, ManifestJsonOptions).Replace("\r\n", "\n").Replace("\r", "\n");
        if (!json.EndsWith('\n')) json += "\n";
        var path = EnvSharePaths.GetManifestPath(rootDir);
        Win32FsInterop.AtomicWriteText(path, json, Utf8NoBom);
    }

    public static bool ShouldSkipHardlinkFile(string path, bool isVenv)
    {
        var name = Path.GetFileName(path).ToLowerInvariant();
        var ext = Path.GetExtension(name).ToLowerInvariant();
        if (isVenv)
        {
            if (EnvShareConstants.HardlinkSkipVenvNames.Contains(name)
                || name.StartsWith("requirements-tmp", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (EnvShareConstants.HardlinkSkipVenvExts.Contains(ext))
            {
                return true;
            }
        }
        else
        {
            if (EnvShareConstants.HardlinkSkipExtNames.Contains(name))
            {
                return true;
            }
            if (EnvShareConstants.HardlinkSkipExts.Contains(ext))
            {
                return true;
            }
        }
        return false;
    }

    public static ActivityCacheScanInfo ScanActivityCache(string rootDir, int keepLatest = 1)
    {
        var resolvedRoot = EnvSharePaths.ResolveRootDir(rootDir);
        var referenced = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var usersDir = Path.Combine(resolvedRoot, "users");

        if (Win32FsInterop.DirectoryExistsLong(usersDir))
        {
            foreach (var userDir in SafeEnumerateDirs(usersDir))
            {
                var appsDir = Path.Combine(userDir, "apps");
                if (!Win32FsInterop.DirectoryExistsLong(appsDir)) continue;
                foreach (var appDir in SafeEnumerateDirs(appsDir))
                {
                    // 1. xbot_extensions/requirements.txt
                    var reqFile = Path.Combine(appDir, "xbot_extensions", "requirements.txt");
                    if (Win32FsInterop.FileExistsLong(reqFile))
                    {
                        try
                        {
                            using var sr = new StreamReader(Win32FsInterop.ToLongPath(reqFile), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                            string? line;
                            while ((line = sr.ReadLine()) is not null)
                            {
                                AddActivityReference(referenced, line);
                            }
                        }
                        catch
                        {
                            // Skip unreadable requirements.txt.
                        }
                    }
                    // 2. package.json internaldependencies / internalautodependencies
                    using var pjDoc = EnvSharePaths.ReadPackageJsonDocument(appDir);
                    if (pjDoc is not null)
                    {
                        var rootEl = pjDoc.RootElement;
                        foreach (var prop in new[] { "internaldependencies", "internalautodependencies" })
                        {
                            if (!rootEl.TryGetProperty(prop, out var arr) || arr.ValueKind != JsonValueKind.Array) continue;
                            foreach (var el in arr.EnumerateArray())
                            {
                                if (el.ValueKind == JsonValueKind.String)
                                {
                                    var s = el.GetString();
                                    if (s is not null) AddActivityReference(referenced, s);
                                }
                            }
                        }
                    }
                }
            }
        }

        var actRoot = Path.Combine(resolvedRoot, "cache", "activities");
        var keepCount = 0;
        var pruneFiles = new List<(string ActivityName, string Version, string FullPath, long SizeBytes)>();
        long totalBytes = 0;
        long pruneBytes = 0;
        var activityCount = 0;
        var keepMin = Math.Max(1, keepLatest);

        if (Win32FsInterop.DirectoryExistsLong(actRoot))
        {
            foreach (var actDir in SafeEnumerateDirs(actRoot).OrderBy(p => Path.GetFileName(p), StringComparer.Ordinal))
            {
                if (Win32FsInterop.IsReparsePoint(actDir)) continue;
                var actName = Path.GetFileName(actDir);
                activityCount++;
                var zips = new List<(string Version, string FullPath, long SizeBytes)>();
                foreach (var fp in SafeEnumerateFiles(actDir))
                {
                    if (Win32FsInterop.IsReparsePoint(fp)) continue;
                    var fn = Path.GetFileName(fp);
                    if (!fn.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
                    var ver = fn[..^4];
                    long sz = SafeFileSize(fp);
                    totalBytes += sz;
                    zips.Add((ver, fp, sz));
                }
                zips.Sort((a, b) => EnvShareFormat.CompareVersions(b.Version, a.Version));
                referenced.TryGetValue(actName.ToLowerInvariant(), out var refVers);
                for (var i = 0; i < zips.Count; i++)
                {
                    var z = zips[i];
                    if (i < keepMin || (refVers is not null && refVers.Contains(z.Version)))
                    {
                        keepCount++;
                    }
                    else
                    {
                        pruneFiles.Add((actName, z.Version, z.FullPath, z.SizeBytes));
                        pruneBytes += z.SizeBytes;
                    }
                }
            }
        }

        return new ActivityCacheScanInfo(
            actRoot,
            activityCount,
            referenced.Count,
            keepCount + pruneFiles.Count,
            totalBytes,
            keepCount,
            pruneFiles.Count,
            pruneBytes,
            pruneFiles);
    }

    private static void AddActivityReference(Dictionary<string, HashSet<string>> referenced, string raw)
    {
        var m = ActivityReqRegex.Match(raw.Trim());
        if (!m.Success) return;
        var key = m.Groups[1].Value.ToLowerInvariant();
        var ver = m.Groups[2].Value.Trim();
        if (!referenced.TryGetValue(key, out var set))
        {
            set = new HashSet<string>(StringComparer.Ordinal);
            referenced[key] = set;
        }
        set.Add(ver);
    }

    public static PackageCacheScanInfo ScanPackageCache(string rootDir)
    {
        var resolvedRoot = EnvSharePaths.ResolveRootDir(rootDir);
        var pkgRoot = Path.Combine(resolvedRoot, "cache", "packages");
        var files = new List<(string FullPath, long SizeBytes)>();
        long totalBytes = 0;

        if (Win32FsInterop.DirectoryExistsLong(pkgRoot) && !Win32FsInterop.IsReparsePoint(pkgRoot))
        {
            var stack = new Stack<string>();
            stack.Push(pkgRoot);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                IEnumerable<FileSystemInfo> entries;
                try
                {
                    entries = new DirectoryInfo(Win32FsInterop.ToLongPath(cur)).EnumerateFileSystemInfos();
                }
                catch
                {
                    continue;
                }
                foreach (var entry in entries)
                {
                    try
                    {
                        var attrs = entry.Attributes;
                        if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                        var entryPath = Win32FsInterop.StripLongPathPrefix(entry.FullName);
                        if ((attrs & FileAttributes.Directory) != 0)
                        {
                            stack.Push(entryPath);
                        }
                        else
                        {
                            var sz = entry is FileInfo fi ? fi.Length : SafeFileSize(entryPath);
                            files.Add((entryPath, sz));
                            totalBytes += sz;
                        }
                    }
                    catch
                    {
                        // Skip unreadable entry.
                    }
                }
            }
        }

        return new PackageCacheScanInfo(pkgRoot, files.Count, totalBytes, files);
    }

    public static Task<EnvShareScanReport> ScanAsync(
        string? rootDir = null,
        string? installDir = null,
        string? appUuidPrefix = null,
        int keepLatestActivities = 1,
        IProgress<EnvShareProgress>? progress = null,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var resolvedRoot = EnvSharePaths.ResolveRootDir(rootDir);
            var sharedRoot = EnvSharePaths.GetSharedRoot(resolvedRoot);

            progress?.Report(new EnvShareProgress("scan", 1, 7, "检测卷信息与运行中进程..."));
            var volume = Win32FsInterop.GetVolumeInfo(resolvedRoot);
            var isNtfs = string.Equals(volume.FileSystemName, "NTFS", StringComparison.OrdinalIgnoreCase);
            var running = Win32FsInterop.DetectRunningShadowBot(resolvedRoot);

            ct.ThrowIfCancellationRequested();
            progress?.Report(new EnvShareProgress("scan", 2, 7, "发现影刀应用虚拟环境..."));
            var allApps = EnvSharePaths.DiscoverApps(resolvedRoot, null);
            var apps = string.IsNullOrWhiteSpace(appUuidPrefix)
                ? allApps
                : allApps.Where(a => a.AppUuid.StartsWith(appUuidPrefix.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
            var allAppKeys = new HashSet<string>(allApps.Select(a => a.AppKey), StringComparer.OrdinalIgnoreCase);

            ct.ThrowIfCancellationRequested();
            progress?.Report(new EnvShareProgress("scan", 3, 7, "检查基础 Python 全局挂钩与计划任务..."));
            var hookStatus = GlobalHookManager.Inspect(resolvedRoot, installDir, allApps);
            var taskStatus = MaintenanceScheduler.QueryStatus();

            ct.ThrowIfCancellationRequested();
            progress?.Report(new EnvShareProgress("scan", 4, 7, "统计真实磁盘占用 (inode 去重)..."));
            var usagePaths = new List<string>();
            foreach (var a in apps)
            {
                usagePaths.Add(a.VenvDir);
                if (a.ExtDir is not null) usagePaths.Add(a.ExtDir);
            }
            var cacheActDir = Path.Combine(resolvedRoot, "cache", "activities");
            var cachePkgDir = Path.Combine(resolvedRoot, "cache", "packages");
            if (Win32FsInterop.DirectoryExistsLong(sharedRoot)) usagePaths.Add(sharedRoot);
            if (Win32FsInterop.DirectoryExistsLong(cacheActDir)) usagePaths.Add(cacheActDir);
            if (Win32FsInterop.DirectoryExistsLong(cachePkgDir)) usagePaths.Add(cachePkgDir);
            var usage = Win32FsInterop.MeasureTreeUsage(usagePaths);

            ct.ThrowIfCancellationRequested();
            progress?.Report(new EnvShareProgress("scan", 5, 7, "分析站点包版本分布与状态清单..."));
            var appsWithDists = new List<(DiscoveredEnvApp App, Dictionary<string, DistInfo> Dists)>(apps.Count);
            foreach (var a in apps)
            {
                ct.ThrowIfCancellationRequested();
                appsWithDists.Add((a, ScanSitePackagesDists(a.SitePackagesDir)));
            }
            var (_, conflicts) = ChooseCanonicalVersions(resolvedRoot, appsWithDists);

            var manifest = LoadManifest(resolvedRoot);
            var manifestAppCount = manifest.Apps.Count;
            var staleManifestAppCount = manifest.Apps.Count(kv =>
                !allAppKeys.Contains(kv.Key)
                && (string.IsNullOrEmpty(kv.Value.SitePackages) || !Win32FsInterop.DirectoryExistsLong(kv.Value.SitePackages)));

            var poolTags = new SortedSet<string>(manifest.Pools.Keys, StringComparer.Ordinal);
            if (Win32FsInterop.DirectoryExistsLong(sharedRoot))
            {
                foreach (var dir in SafeEnumerateDirs(sharedRoot))
                {
                    var tag = Path.GetFileName(dir);
                    if (Win32FsInterop.DirectoryExistsLong(Path.Combine(dir, "site-packages")))
                    {
                        poolTags.Add(tag);
                    }
                }
            }
            var poolPkgCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var tag in poolTags)
            {
                var poolSp = Path.Combine(sharedRoot, tag, "site-packages");
                if (Win32FsInterop.DirectoryExistsLong(poolSp))
                {
                    poolPkgCounts[tag] = ScanSitePackagesDists(poolSp).Count;
                }
                else if (manifest.Pools.TryGetValue(tag, out var pe))
                {
                    poolPkgCounts[tag] = pe.Packages.Count;
                }
                else
                {
                    poolPkgCounts[tag] = 0;
                }
            }

            ct.ThrowIfCancellationRequested();
            progress?.Report(new EnvShareProgress("scan", 6, 7, "估算 xbot_extensions 硬链接收益..."));
            long estHardlinkSavings = 0;
            var extPaths = apps.Where(a => a.ExtDir is not null).Select(a => a.ExtDir!).ToList();
            if (isNtfs && extPaths.Count > 0)
            {
                estHardlinkSavings = EstimateHardlinkSavings(extPaths, isVenv: false, ct);
            }

            ct.ThrowIfCancellationRequested();
            progress?.Report(new EnvShareProgress("scan", 7, 7, "扫描缓存目录..."));
            var actCache = ScanActivityCache(resolvedRoot, keepLatestActivities);
            var pkgCache = ScanPackageCache(resolvedRoot);

            progress?.Report(new EnvShareProgress("scan", 7, 7, "扫描完成", EnvShareLogLevel.Success));
            return new EnvShareScanReport(
                resolvedRoot,
                sharedRoot,
                volume,
                isNtfs,
                running,
                hookStatus,
                taskStatus,
                apps,
                usage,
                poolPkgCounts,
                ConvertConflicts(conflicts),
                estHardlinkSavings,
                actCache,
                pkgCache,
                manifestAppCount,
                staleManifestAppCount);
        }, ct);
    }

    public static Task<EnvShareApplyResult> ApplyAsync(
        EnvShareApplyOptions options,
        IProgress<EnvShareProgress>? progress = null,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var errors = new List<string>();
            var warnings = new List<string>();
            var resolvedRoot = EnvSharePaths.ResolveRootDir(options.RootDir);

            if (!Win32FsInterop.DirectoryExistsLong(resolvedRoot))
            {
                errors.Add($"未找到 ShadowBot 数据目录: {resolvedRoot}");
                return new EnvShareApplyResult(
                    EnvShareExitCodes.Error, false, options.DryRun, null,
                    0, 0, 0, 0, 0, 0, 0, 0, 0, null, 0, 0, 0, errors, warnings);
            }

            var running = Win32FsInterop.DetectRunningShadowBot(resolvedRoot);
            if (running.Count > 0 && !options.Force)
            {
                if (options.DryRun)
                {
                    warnings.Add($"检测到 {running.Count} 个影刀相关进程正在运行（dry-run 仅只读演练，继续执行）。");
                    progress?.Report(new EnvShareProgress("guard", 0, 0, warnings[^1], EnvShareLogLevel.Warn));
                }
                else if (options.Quiet)
                {
                    return new EnvShareApplyResult(
                        EnvShareExitCodes.Success, true, false, null,
                        0, 0, 0, 0, 0, 0, 0, 0, 0, null, 0, 0, 0, errors, warnings);
                }
                else
                {
                    errors.Add($"检测到 {running.Count} 个影刀或内置 Python 进程正在运行，请先退出影刀客户端后重试，或使用强制模式。");
                    return new EnvShareApplyResult(
                        EnvShareExitCodes.ShadowBotRunning, true, false, null,
                        0, 0, 0, 0, 0, 0, 0, 0, 0, null, 0, 0, 0, errors, warnings);
                }
            }

            var allApps = EnvSharePaths.DiscoverApps(resolvedRoot, null);
            List<DiscoveredEnvApp> targetApps;
            if (!string.IsNullOrWhiteSpace(options.AppUuidPrefix))
            {
                var pref = options.AppUuidPrefix.Trim();
                targetApps = allApps.Where(a => a.AppUuid.StartsWith(pref, StringComparison.OrdinalIgnoreCase)).ToList();
                if (targetApps.Count == 0)
                {
                    progress?.Report(new EnvShareProgress("discover", 0, 0, $"未找到匹配前缀 {pref} 的影刀应用虚拟环境。", EnvShareLogLevel.Info));
                    return new EnvShareApplyResult(
                        EnvShareExitCodes.Success, false, options.DryRun, null,
                        0, 0, 0, 0, 0, 0, 0, 0, 0, null, 0, 0, 0, errors, warnings);
                }
            }
            else
            {
                targetApps = allApps;
            }

            var volume = Win32FsInterop.GetVolumeInfo(resolvedRoot);
            var isNtfs = string.Equals(volume.FileSystemName, "NTFS", StringComparison.OrdinalIgnoreCase);
            var sharedRoot = EnvSharePaths.GetSharedRoot(resolvedRoot);
            var cacheActDir = Path.Combine(resolvedRoot, "cache", "activities");
            var cachePkgDir = Path.Combine(resolvedRoot, "cache", "packages");
            var doCleanCache = !options.NoCleanCache;

            var beforePaths = BuildScopePaths(targetApps, sharedRoot, cacheActDir, cachePkgDir, doCleanCache);
            var beforeStats = Win32FsInterop.MeasureTreeUsage(beforePaths);

            // Phase 0: Global Python Hook
            ct.ThrowIfCancellationRequested();
            GlobalHookActionResult? hookResult = null;
            if (!options.NoHook)
            {
                progress?.Report(new EnvShareProgress("hook", 0, 1, options.DryRun ? "[Phase 0] 模拟检测全局挂钩..." : "[Phase 0] 安装/刷新基础 Python 全局挂钩..."));
                hookResult = GlobalHookManager.Install(resolvedRoot, options.InstallDir, allApps, options.DryRun);
                if (hookResult.TotalTargets == 0)
                {
                    warnings.Add("未检测到影刀基础 Python 安装目录，暂未部署全局挂钩。");
                    progress?.Report(new EnvShareProgress("hook", 1, 1, warnings[^1], EnvShareLogLevel.Warn));
                }
                else if (hookResult.Errors.Count > 0)
                {
                    foreach (var he in hookResult.Errors) warnings.Add(he);
                    if (hookResult.PermissionDenied)
                    {
                        warnings.Add("写入 Program Files 下基础 Python 权限不足，请提权安装全局挂钩。");
                    }
                    progress?.Report(new EnvShareProgress("hook", 1, 1, $"[Phase 0] 全局挂钩部分异常: {hookResult.Errors.Count} 项", EnvShareLogLevel.Warn));
                }
                else
                {
                    progress?.Report(new EnvShareProgress("hook", 1, 1, $"[Phase 0] 全局挂钩就绪 (写入/更新 {hookResult.WrittenOrRemoved}, 已最新 {hookResult.AlreadyOk})", EnvShareLogLevel.Success));
                }
            }

            // Phase 1: Versioned shared pool (.pth)
            ct.ThrowIfCancellationRequested();
            progress?.Report(new EnvShareProgress("pool", 0, Math.Max(1, targetApps.Count), "[Phase 1] 扫描所有应用发行版与规范版本..."));
            var allAppsWithDists = allApps.Select(a => (App: a, Dists: ScanSitePackagesDists(a.SitePackagesDir))).ToList();
            var targetKeySet = new HashSet<string>(targetApps.Select(a => a.AppKey), StringComparer.OrdinalIgnoreCase);
            var (canonical, _) = ChooseCanonicalVersions(resolvedRoot, allAppsWithDists);
            var manifest = LoadManifest(resolvedRoot);

            var poolExistingVers = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
            var poolFileOwners = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
            foreach (var tag in targetApps.Select(a => a.PyTag).Distinct(StringComparer.Ordinal))
            {
                var (ev, eo) = GetExistingSharedPackages(resolvedRoot, tag);
                poolExistingVers[tag] = ev;
                poolFileOwners[tag] = eo;
            }

            int migratedPkgs = 0, copiedToPoolPkgs = 0, pthWritten = 0, skippedConflicts = 0;
            int removedLocalFiles = 0, removedOrphanPyc = 0;
            int appIdx = 0;

            foreach (var (app, dists) in allAppsWithDists)
            {
                ct.ThrowIfCancellationRequested();
                if (!targetKeySet.Contains(app.AppKey)) continue;
                appIdx++;
                progress?.Report(new EnvShareProgress("pool", appIdx, targetApps.Count, $"[Phase 1] 处理应用 {app.AppName} ({app.VenvName})"));

                var tag = app.PyTag;
                var poolSp = Win32FsInterop.StripLongPathPrefix(Path.GetFullPath(Path.Combine(sharedRoot, tag, "site-packages")));
                canonical.TryGetValue(tag, out var tagCanon);
                tagCanon ??= new Dictionary<string, string>(StringComparer.Ordinal);
                var existingVers = poolExistingVers[tag];
                var fileOwners = poolFileOwners[tag];

                var toMigrate = new List<DistInfo>();
                foreach (var kv in dists.OrderBy(x => x.Key, StringComparer.Ordinal))
                {
                    var normName = kv.Key;
                    var d = kv.Value;
                    if (!d.Eligible) continue;
                    if (!tagCanon.TryGetValue(normName, out var canonVer) || !string.Equals(canonVer, d.Version, StringComparison.Ordinal))
                    {
                        skippedConflicts++;
                        continue;
                    }
                    var collidesInPool = false;
                    foreach (var k in d.InSpKeys)
                    {
                        if (fileOwners.TryGetValue(k, out var prevOwner) && !string.Equals(prevOwner, normName, StringComparison.Ordinal))
                        {
                            collidesInPool = true;
                            break;
                        }
                    }
                    if (collidesInPool)
                    {
                        skippedConflicts++;
                        continue;
                    }
                    toMigrate.Add(d);
                }

                var shouldAttachPth = toMigrate.Count > 0 || Win32FsInterop.DirectoryExistsLong(poolSp) || existingVers.Count > 0;
                if (toMigrate.Count == 0 && !shouldAttachPth) continue;

                if (options.DryRun)
                {
                    migratedPkgs += toMigrate.Count;
                    foreach (var d in toMigrate)
                    {
                        if (!existingVers.ContainsKey(d.NormName))
                        {
                            existingVers[d.NormName] = d.Version;
                            foreach (var k in d.InSpKeys) fileOwners[k] = d.NormName;
                            copiedToPoolPkgs++;
                        }
                        removedLocalFiles += d.InSpFiles.Count;
                    }
                    if (shouldAttachPth && !app.SharedAttached) pthWritten++;
                    continue;
                }

                try
                {
                    Directory.CreateDirectory(Win32FsInterop.ToLongPath(poolSp));
                }
                catch (Exception ex)
                {
                    errors.Add($"创建共享池目录失败 ({poolSp}): {ex.Message}");
                    continue;
                }

                if (!manifest.Pools.TryGetValue(tag, out var poolEntry))
                {
                    poolEntry = new ManifestPoolEntry { SitePackages = poolSp, Packages = new Dictionary<string, ManifestPackageRef>() };
                    manifest.Pools[tag] = poolEntry;
                }
                poolEntry.SitePackages = poolSp;
                poolEntry.Packages ??= new Dictionary<string, ManifestPackageRef>();

                // Step 1: Atomic copy + SHA-256 verify to pool
                var verifiedForRemoval = new List<DistInfo>();
                foreach (var d in toMigrate)
                {
                    ct.ThrowIfCancellationRequested();
                    var normName = d.NormName;
                    var spSrc = app.SitePackagesDir;
                    var alreadyInPool = existingVers.TryGetValue(normName, out var evVer) && string.Equals(evVer, d.Version, StringComparison.Ordinal);
                    var pkgOk = true;
                    var copiedAny = false;
                    var newlyCopiedPoolFiles = new List<string>();
                    foreach (var relP in d.InSpFiles)
                    {
                        var srcF = Path.Combine(spSrc, relP);
                        var dstF = Path.Combine(poolSp, relP);
                        if (!Win32FsInterop.FileExistsLong(srcF))
                        {
                            pkgOk = false;
                            break;
                        }
                        var dstExisted = Win32FsInterop.FileExistsLong(dstF);
                        var needCopy = !alreadyInPool || !dstExisted;
                        if (needCopy)
                        {
                            try
                            {
                                Win32FsInterop.AtomicCopyFile(srcF, dstF, verifySha256: true);
                                copiedAny = true;
                                if (!dstExisted) newlyCopiedPoolFiles.Add(dstF);
                            }
                            catch (Exception ex)
                            {
                                warnings.Add($"复制到共享池失败 ({d.Name} {relP}): {ex.Message}");
                                pkgOk = false;
                                break;
                            }
                        }
                    }
                    if (!pkgOk && newlyCopiedPoolFiles.Count > 0)
                    {
                        // 复制中途失败时回滚本次新写入的残缺池文件，避免污染共享池
                        var poolCleanupDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var pf in newlyCopiedPoolFiles)
                        {
                            Win32FsInterop.TryDeleteFile(pf);
                            var pd = Path.GetDirectoryName(pf);
                            if (!string.IsNullOrEmpty(pd)) poolCleanupDirs.Add(pd);
                        }
                        PruneEmptyDirs(poolSp, poolCleanupDirs);
                    }
                    if (pkgOk)
                    {
                        if (copiedAny || !alreadyInPool) copiedToPoolPkgs++;
                        existingVers[normName] = d.Version;
                        foreach (var k in d.InSpKeys) fileOwners[k] = normName;
                        poolEntry.Packages[normName] = new ManifestPackageRef
                        {
                            Name = d.Name,
                            Version = d.Version,
                            DistInfo = d.DistInfoDirName,
                        };
                        verifiedForRemoval.Add(d);
                    }
                }

                // Step 2: Write pure-ASCII zzz_shadowbot_shared.pth BEFORE deleting any local files
                var pthContent = GlobalHookManager.BuildAppPthContent(poolSp);
                var needWritePth = true;
                if (Win32FsInterop.FileExistsLong(app.PthPath))
                {
                    try
                    {
                        var cur = File.ReadAllText(Win32FsInterop.ToLongPath(app.PthPath), Encoding.ASCII).Replace("\r\n", "\n");
                        if (string.Equals(cur, pthContent, StringComparison.Ordinal)) needWritePth = false;
                    }
                    catch
                    {
                        // Rewrite.
                    }
                }
                if (needWritePth)
                {
                    try
                    {
                        Win32FsInterop.AtomicWriteText(app.PthPath, pthContent, Encoding.ASCII);
                        pthWritten++;
                    }
                    catch (Exception ex)
                    {
                        errors.Add($"写入 .pth 失败 ({app.PthPath}): {ex.Message}");
                        continue;
                    }
                }
                if (!Win32FsInterop.FileExistsLong(app.PthPath))
                {
                    errors.Add($"无法确认 .pth 写入，跳过删除本地文件: {app.AppUuid}");
                    continue;
                }

                // Step 3: Atomically save state_manifest.json BEFORE deleting local files
                var manifestDirty = false;
                if (!manifest.Apps.TryGetValue(app.AppKey, out var appManifest))
                {
                    appManifest = new ManifestAppEntry
                    {
                        UserId = app.UserId,
                        AppUuid = app.AppUuid,
                        AppName = app.AppName,
                        VenvName = app.VenvName,
                        VenvPath = app.VenvDir,
                        SitePackages = app.SitePackagesDir,
                        PyTag = tag,
                        PthFile = app.PthPath,
                        MigratedPackages = new List<ManifestMigratedPackage>(),
                    };
                    manifest.Apps[app.AppKey] = appManifest;
                    manifestDirty = true;
                }
                var existingMig = new Dictionary<string, ManifestMigratedPackage>(StringComparer.Ordinal);
                foreach (var m in appManifest.MigratedPackages ?? new List<ManifestMigratedPackage>())
                {
                    existingMig[m.NormName] = m;
                }
                foreach (var d in verifiedForRemoval)
                {
                    existingMig[d.NormName] = new ManifestMigratedPackage
                    {
                        NormName = d.NormName,
                        Name = d.Name,
                        Version = d.Version,
                        DistInfo = d.DistInfoDirName,
                    };
                    manifestDirty = true;
                }
                appManifest.MigratedPackages = existingMig.Values.OrderBy(m => m.NormName, StringComparer.Ordinal).ToList();
                if (manifestDirty || needWritePth)
                {
                    try
                    {
                        SaveManifest(resolvedRoot, manifest);
                    }
                    catch (Exception ex)
                    {
                        errors.Add($"保存状态清单失败: {ex.Message}");
                        continue;
                    }
                }

                // Step 4: Remove verified local files + orphan .pyc + extra dist-info metadata + empty dirs
                var candidateDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var d in verifiedForRemoval)
                {
                    migratedPkgs++;
                    foreach (var relP in d.InSpFiles)
                    {
                        var key = relP.Replace('\\', '/').ToLowerInvariant();
                        if (EnvShareConstants.ProtectedSitePackagesFiles.Contains(key)) continue;
                        var absF = Path.Combine(app.SitePackagesDir, relP);
                        if (Win32FsInterop.FileExistsLong(absF))
                        {
                            try
                            {
                                Win32FsInterop.EnsureWritable(absF);
                                File.Delete(Win32FsInterop.ToLongPath(absF));
                                removedLocalFiles++;
                                var dir = Path.GetDirectoryName(absF);
                                if (!string.IsNullOrEmpty(dir)) candidateDirs.Add(dir);
                                if (absF.EndsWith(".py", StringComparison.OrdinalIgnoreCase))
                                {
                                    removedOrphanPyc += RemovePycForPy(absF);
                                    if (!string.IsNullOrEmpty(dir)) candidateDirs.Add(Path.Combine(dir, "__pycache__"));
                                }
                            }
                            catch (Exception ex)
                            {
                                warnings.Add($"本地旧包文件被占用未能删除 ({d.Name} {relP}): {ex.Message}");
                            }
                        }
                    }
                    var distAbs = Path.Combine(app.SitePackagesDir, d.DistInfoDirName);
                    if (Win32FsInterop.DirectoryExistsLong(distAbs)
                        && !Win32FsInterop.FileExistsLong(Path.Combine(distAbs, "METADATA")))
                    {
                        foreach (var extraFn in new[] { "REQUESTED", "INSTALLER", "direct_url.json" })
                        {
                            var extraP = Path.Combine(distAbs, extraFn);
                            if (Win32FsInterop.FileExistsLong(extraP))
                            {
                                Win32FsInterop.TryDeleteFile(extraP);
                            }
                        }
                        candidateDirs.Add(distAbs);
                    }
                }
                PruneEmptyDirs(app.SitePackagesDir, candidateDirs);
            }

            // Phase 2: NTFS Hardlink Dedup
            ct.ThrowIfCancellationRequested();
            int hlScanned = 0, hlLinked = 0;
            long hlSaved = 0;
            if (targetApps.Count > 0 && !options.NoHardlink && isNtfs)
            {
                var hlTargets = new List<(string DirPath, bool IsVenv)>();
                foreach (var a in targetApps)
                {
                    hlTargets.Add((a.VenvDir, true));
                    if (a.ExtDir is not null) hlTargets.Add((a.ExtDir, false));
                }
                progress?.Report(new EnvShareProgress("hardlink", 0, 1, "[Phase 2] 执行 NTFS 硬链接去重..."));
                var hlRes = RunPhase2Hardlinks(hlTargets, options.DryRun, progress, ct);
                hlScanned = hlRes.ScannedFiles;
                hlLinked = hlRes.LinkedFiles;
                hlSaved = hlRes.SavedBytes;
                foreach (var he in hlRes.Errors) warnings.Add(he);
            }
            else if (!options.NoHardlink && !isNtfs)
            {
                progress?.Report(new EnvShareProgress("hardlink", 0, 0, $"[Phase 2] 卷文件系统为 {volume.FileSystemName}（非 NTFS），已跳过硬链接去重。", EnvShareLogLevel.Info));
            }

            // Phase 3: Cache cleanup
            ct.ThrowIfCancellationRequested();
            CacheCleanResult? cacheResult = null;
            if (doCleanCache)
            {
                progress?.Report(new EnvShareProgress("cache", 0, 1, "[Phase 3] 执行引用安全缓存清理..."));
                cacheResult = CleanCacheCore(new CacheCleanOptions(
                    resolvedRoot,
                    options.DryRun,
                    Force: true, // guard already checked above
                    options.Quiet,
                    options.KeepLatestActivities,
                    options.KeepPackagesCache), progress, ct);
                if (cacheResult.Errors.Count > 0)
                {
                    errors.AddRange(cacheResult.Errors);
                }
            }

            long afterUnique = beforeStats.UniqueBytes;
            long netFreed = 0;
            if (!options.DryRun)
            {
                var afterPaths = BuildScopePaths(targetApps, sharedRoot, cacheActDir, cachePkgDir, doCleanCache);
                var afterStats = Win32FsInterop.MeasureTreeUsage(afterPaths);
                afterUnique = afterStats.UniqueBytes;
                netFreed = beforeStats.UniqueBytes - afterUnique;
            }

            progress?.Report(new EnvShareProgress("done", 1, 1,
                options.DryRun ? "模拟演练完成（未修改磁盘）" : (netFreed >= 0 ? $"优化完成，净释放 {EnvShareFormat.FormatBytes(netFreed)}" : $"优化完成，净变化 {EnvShareFormat.FormatBytes(netFreed)}（新增占用）"),
                errors.Count == 0 ? EnvShareLogLevel.Success : EnvShareLogLevel.Warn));

            return new EnvShareApplyResult(
                errors.Count == 0 ? EnvShareExitCodes.Success : EnvShareExitCodes.Error,
                false,
                options.DryRun,
                hookResult,
                migratedPkgs,
                copiedToPoolPkgs,
                pthWritten,
                skippedConflicts,
                removedLocalFiles,
                removedOrphanPyc,
                hlScanned,
                hlLinked,
                hlSaved,
                cacheResult,
                beforeStats.UniqueBytes,
                afterUnique,
                netFreed,
                errors,
                warnings);
        }, ct);
    }

    public static Task<CacheCleanResult> CleanCacheAsync(
        CacheCleanOptions options,
        IProgress<EnvShareProgress>? progress = null,
        CancellationToken ct = default)
    {
        return Task.Run(() => CleanCacheCore(options, progress, ct), ct);
    }

    private static CacheCleanResult CleanCacheCore(
        CacheCleanOptions options,
        IProgress<EnvShareProgress>? progress,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var errors = new List<string>();
        var resolvedRoot = EnvSharePaths.ResolveRootDir(options.RootDir);

        if (!Win32FsInterop.DirectoryExistsLong(resolvedRoot))
        {
            errors.Add($"未找到 ShadowBot 数据目录: {resolvedRoot}");
            return new CacheCleanResult(EnvShareExitCodes.Error, false, options.DryRun, 0, 0, 0, 0, 0, 0, errors);
        }

        if (!options.Force && !options.DryRun)
        {
            var running = Win32FsInterop.DetectRunningShadowBot(resolvedRoot);
            if (running.Count > 0)
            {
                if (options.Quiet)
                {
                    return new CacheCleanResult(EnvShareExitCodes.Success, true, false, 0, 0, 0, 0, 0, 0, errors);
                }
                errors.Add($"检测到 {running.Count} 个影刀相关进程正在运行，请先退出影刀客户端后重试，或使用强制模式。");
                return new CacheCleanResult(EnvShareExitCodes.ShadowBotRunning, true, false, 0, 0, 0, 0, 0, 0, errors);
            }
        }

        var actInfo = ScanActivityCache(resolvedRoot, options.KeepLatestActivities);
        int actDeleted = 0;
        long actFreed = 0;
        foreach (var item in actInfo.PruneFiles)
        {
            ct.ThrowIfCancellationRequested();
            if (options.DryRun)
            {
                actDeleted++;
                actFreed += item.SizeBytes;
                continue;
            }
            try
            {
                Win32FsInterop.EnsureWritable(item.FullPath);
                File.Delete(Win32FsInterop.ToLongPath(item.FullPath));
                actDeleted++;
                actFreed += item.SizeBytes;
            }
            catch (Exception ex)
            {
                errors.Add($"删除指令集缓存失败 {item.FullPath}: {ex.Message}");
            }
        }

        int pkgDeleted = 0;
        long pkgFreed = 0;
        if (!options.KeepPackagesCache)
        {
            var pkgInfo = ScanPackageCache(resolvedRoot);
            foreach (var (fullPath, sizeBytes) in pkgInfo.Files)
            {
                ct.ThrowIfCancellationRequested();
                if (options.DryRun)
                {
                    pkgDeleted++;
                    pkgFreed += sizeBytes;
                    continue;
                }
                try
                {
                    Win32FsInterop.EnsureWritable(fullPath);
                    File.Delete(Win32FsInterop.ToLongPath(fullPath));
                    pkgDeleted++;
                    pkgFreed += sizeBytes;
                }
                catch (Exception ex)
                {
                    errors.Add($"删除包缓存失败 {fullPath}: {ex.Message}");
                }
            }
            if (!options.DryRun && Win32FsInterop.DirectoryExistsLong(pkgInfo.PackagesRoot))
            {
                PruneAllEmptySubdirs(pkgInfo.PackagesRoot);
            }
        }

        var totalFreed = actFreed + pkgFreed;
        progress?.Report(new EnvShareProgress("cache", 1, 1,
            $"缓存清理{(options.DryRun ? "（模拟）" : "")}: 指令集 {actDeleted} 个 ({EnvShareFormat.FormatBytes(actFreed)}), 包缓存 {pkgDeleted} 个 ({EnvShareFormat.FormatBytes(pkgFreed)})",
            errors.Count == 0 ? EnvShareLogLevel.Success : EnvShareLogLevel.Warn));

        return new CacheCleanResult(
            errors.Count == 0 ? EnvShareExitCodes.Success : EnvShareExitCodes.Error,
            false,
            options.DryRun,
            actDeleted,
            actFreed,
            actInfo.KeepCount,
            pkgDeleted,
            pkgFreed,
            totalFreed,
            errors);
    }

    /// <summary>
    /// 当全局挂钩通过 UAC 提权卸载成功后，若已无挂载应用与残留挂钩，则安全清理 shared_venv。
    /// </summary>
    public static (bool Deleted, string? Error) TryDeleteSharedRootIfSafe(string? rootDir = null, string? installDir = null)
    {
        try
        {
            var resolvedRoot = EnvSharePaths.ResolveRootDir(rootDir);
            var sharedRoot = EnvSharePaths.GetSharedRoot(resolvedRoot);
            if (!Win32FsInterop.DirectoryExistsLong(sharedRoot)) return (true, null);

            var manifest = LoadManifest(resolvedRoot);
            if (manifest.Apps.Count > 0)
            {
                return (false, $"状态清单仍有 {manifest.Apps.Count} 个未回滚应用，保留 shared_venv。");
            }
            var allApps = EnvSharePaths.DiscoverApps(resolvedRoot, null);
            if (allApps.Any(a => a.SharedAttached))
            {
                return (false, "仍有应用挂载了 zzz_shadowbot_shared.pth，保留 shared_venv。");
            }
            var hookStatus = GlobalHookManager.Inspect(resolvedRoot, installDir, allApps);
            if (hookStatus.InstalledCount > 0)
            {
                return (false, $"仍有 {hookStatus.InstalledCount} 个基础 Python 全局挂钩未卸载，保留 shared_venv。");
            }

            Win32FsInterop.DeleteDirectoryRecursiveClearingReadOnly(sharedRoot);
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public static Task<RollbackResult> RollbackAsync(
        RollbackOptions options,
        IProgress<EnvShareProgress>? progress = null,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var errors = new List<string>();
            if (!options.All && string.IsNullOrWhiteSpace(options.AppUuidPrefix))
            {
                errors.Add("回滚必须指定应用 UUID 前缀或选择全部回滚 (All=true)。");
                return new RollbackResult(EnvShareExitCodes.Error, 0, 0, 0, 0, 0, 0, 0, false, errors);
            }

            var resolvedRoot = EnvSharePaths.ResolveRootDir(options.RootDir);
            if (!Win32FsInterop.DirectoryExistsLong(resolvedRoot))
            {
                errors.Add($"未找到 ShadowBot 数据目录: {resolvedRoot}");
                return new RollbackResult(EnvShareExitCodes.Error, 0, 0, 0, 0, 0, 0, 0, false, errors);
            }

            if (!options.Force)
            {
                var running = Win32FsInterop.DetectRunningShadowBot(resolvedRoot);
                if (running.Count > 0)
                {
                    errors.Add($"检测到 {running.Count} 个影刀相关进程正在运行，请先退出影刀客户端后再回滚，或使用强制模式。");
                    return new RollbackResult(EnvShareExitCodes.ShadowBotRunning, 0, 0, 0, 0, 0, 0, 0, false, errors);
                }
            }

            var manifest = LoadManifest(resolvedRoot);
            var manifestKeyMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var k in manifest.Apps.Keys)
            {
                manifestKeyMap[k] = k;
            }

            var allApps = EnvSharePaths.DiscoverApps(resolvedRoot, null);
            var appsByKey = allApps.ToDictionary(a => a.AppKey, StringComparer.OrdinalIgnoreCase);

            var targetKeySet = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            if (options.All)
            {
                foreach (var k in manifest.Apps.Keys) targetKeySet.Add(k);
                foreach (var a in allApps) targetKeySet.Add(a.AppKey);
            }
            else
            {
                var fl = options.AppUuidPrefix!.Trim();
                foreach (var kv in manifest.Apps)
                {
                    if (kv.Value.AppUuid.StartsWith(fl, StringComparison.OrdinalIgnoreCase)) targetKeySet.Add(kv.Key);
                }
                foreach (var a in allApps)
                {
                    if (a.AppUuid.StartsWith(fl, StringComparison.OrdinalIgnoreCase)) targetKeySet.Add(a.AppKey);
                }
            }

            var sharedRoot = EnvSharePaths.GetSharedRoot(resolvedRoot);
            var hookStatus = GlobalHookManager.Inspect(resolvedRoot, options.InstallDir, allApps);
            var removeHook = options.All || options.RemoveHook;

            if (targetKeySet.Count == 0
                && !(removeHook && hookStatus.InstalledCount > 0)
                && !(options.All && Win32FsInterop.DirectoryExistsLong(sharedRoot)))
            {
                progress?.Report(new EnvShareProgress("rollback", 1, 1, "未找到匹配的应用记录、全局挂钩或共享池。"));
                return new RollbackResult(EnvShareExitCodes.Success, 0, 0, 0, 0, 0, 0, 0, false, errors);
            }

            // 按 pyTag 缓存共享池包索引，供全量回滚保护仅靠全局挂钩运行的新应用使用
            var poolDistsCache = new Dictionary<string, Dictionary<string, DistInfo>>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, DistInfo> GetPoolDists(string tag, string poolSp)
            {
                if (!poolDistsCache.TryGetValue(tag, out var map))
                {
                    map = Win32FsInterop.DirectoryExistsLong(poolSp)
                        ? ScanSitePackagesDists(poolSp)
                        : new Dictionary<string, DistInfo>(StringComparer.Ordinal);
                    poolDistsCache[tag] = map;
                }
                return map;
            }

            int restoredPkgs = 0, restoredFiles = 0, keptLocalOverrides = 0, removedPths = 0, removedHooks = 0, brokenHardlinks = 0;
            var appIdx = 0;

            foreach (var appKey in targetKeySet)
            {
                ct.ThrowIfCancellationRequested();
                appIdx++;
                progress?.Report(new EnvShareProgress("rollback", appIdx, Math.Max(1, targetKeySet.Count), $"回滚应用 {appKey}..."));

                ManifestAppEntry? mApp = null;
                string? actualManifestKey = null;
                if (manifestKeyMap.TryGetValue(appKey, out var mk) && manifest.Apps.TryGetValue(mk, out var foundManifestApp))
                {
                    mApp = foundManifestApp;
                    actualManifestKey = mk;
                }
                appsByKey.TryGetValue(appKey, out var liveApp);

                var spDir = liveApp?.SitePackagesDir ?? mApp?.SitePackages;
                var pthPath = liveApp?.PthPath ?? mApp?.PthFile;
                var pyTag = liveApp?.PyTag ?? (string.IsNullOrEmpty(mApp?.PyTag) ? "py37" : mApp!.PyTag);
                var poolSp = Path.Combine(sharedRoot, pyTag, "site-packages");

                var appRestoreOk = true;
                if (!string.IsNullOrEmpty(spDir) && Win32FsInterop.DirectoryExistsLong(spDir))
                {
                    var localDists = ScanSitePackagesDists(spDir);
                    var alreadyHandledNormNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    // 1. 还原 state_manifest.json 中记录的已迁移包
                    if (mApp is not null)
                    {
                        foreach (var pkg in mApp.MigratedPackages ?? new List<ManifestMigratedPackage>())
                        {
                            ct.ThrowIfCancellationRequested();
                            alreadyHandledNormNames.Add(pkg.NormName);
                            if (localDists.ContainsKey(pkg.NormName))
                            {
                                keptLocalOverrides++;
                                continue;
                            }
                            if (TryRestorePackageFromPool(poolSp, spDir, pkg.DistInfo, appKey, errors, out var copiedCount, ct))
                            {
                                restoredPkgs++;
                                restoredFiles += copiedCount;
                            }
                            else
                            {
                                appRestoreOk = false;
                            }
                        }
                    }

                    // 2. 全量回滚或卸载全局挂钩前，保护依赖共享池运行的未登记新应用（以及后续新增依赖）：
                    //    从 package.json / requirements.txt 及共享池 Requires-Dist 传递依赖中补齐缺失的本地包，
                    //    防止删除 shared_venv 后让仅靠全局挂钩的新应用直接崩溃。
                    if (liveApp is not null && (options.All || removeHook) && Win32FsInterop.DirectoryExistsLong(poolSp))
                    {
                        var poolDists = GetPoolDists(pyTag, poolSp);
                        var extraPoolPkgs = CollectUnmanifestedPoolPackages(liveApp, localDists, alreadyHandledNormNames, poolDists, poolSp);
                        foreach (var poolDist in extraPoolPkgs)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (TryRestorePackageFromPool(poolSp, spDir, poolDist.DistInfoDirName, appKey, errors, out var copiedCount, ct))
                            {
                                restoredPkgs++;
                                restoredFiles += copiedCount;
                            }
                            else
                            {
                                appRestoreOk = false;
                            }
                        }
                    }
                }

                if (appRestoreOk)
                {
                    if (!string.IsNullOrEmpty(pthPath) && Win32FsInterop.FileExistsLong(pthPath))
                    {
                        try
                        {
                            Win32FsInterop.EnsureWritable(pthPath);
                            File.Delete(Win32FsInterop.ToLongPath(pthPath));
                            removedPths++;
                        }
                        catch (Exception ex)
                        {
                            errors.Add($"移除 .pth 失败 {pthPath}: {ex.Message}");
                        }
                    }
                    if (actualManifestKey is not null && manifest.Apps.Remove(actualManifestKey))
                    {
                        try
                        {
                            SaveManifest(resolvedRoot, manifest);
                        }
                        catch (Exception ex)
                        {
                            errors.Add($"更新状态清单失败: {ex.Message}");
                        }
                    }
                }
            }

            if (options.BreakHardlinks)
            {
                var brkDirs = new List<string>();
                foreach (var appKey in targetKeySet)
                {
                    if (appsByKey.TryGetValue(appKey, out var liveApp))
                    {
                        brkDirs.Add(liveApp.VenvDir);
                        if (liveApp.ExtDir is not null) brkDirs.Add(liveApp.ExtDir);
                    }
                }
                progress?.Report(new EnvShareProgress("rollback", 0, 1, "拆解硬链接..."));
                var brk = BreakHardlinksInDirs(brkDirs, ct);
                brokenHardlinks = brk.Broken;
                errors.AddRange(brk.Errors);
            }

            var hookPermDenied = false;
            if (removeHook)
            {
                var uh = GlobalHookManager.Uninstall(options.InstallDir, allApps);
                removedHooks = uh.WrittenOrRemoved;
                hookPermDenied = uh.PermissionDenied;
                errors.AddRange(uh.Errors);
            }

            var removedSharedPool = false;
            if (options.All && errors.Count == 0)
            {
                var remainingAttached = EnvSharePaths.DiscoverApps(resolvedRoot, null).Any(a => a.SharedAttached);
                if (manifest.Apps.Count == 0 && !remainingAttached && Win32FsInterop.DirectoryExistsLong(sharedRoot))
                {
                    try
                    {
                        Win32FsInterop.DeleteDirectoryRecursiveClearingReadOnly(sharedRoot);
                        removedSharedPool = true;
                    }
                    catch (Exception ex)
                    {
                        errors.Add($"清理 shared_venv 目录失败: {ex.Message}");
                    }
                }
            }

            progress?.Report(new EnvShareProgress("rollback", 1, 1,
                $"回滚完成: 还原包 {restoredPkgs}, 移除 .pth {removedPths}, 拆解硬链接 {brokenHardlinks}",
                errors.Count == 0 ? EnvShareLogLevel.Success : EnvShareLogLevel.Warn));

            return new RollbackResult(
                errors.Count == 0 ? EnvShareExitCodes.Success : EnvShareExitCodes.Error,
                targetKeySet.Count,
                restoredPkgs,
                restoredFiles,
                keptLocalOverrides,
                removedPths,
                removedHooks,
                brokenHardlinks,
                removedSharedPool,
                errors,
                HookPermissionDenied: hookPermDenied);
        }, ct);
    }

    /// <summary>
    /// 原子校验并从共享池还原单个包到本地 site-packages：
    /// 1) 校验 distInfo 路径与 RECORD 中每个条目的路径边界及重解析点安全；
    /// 2) 预检所有非 .pyc/.pyo 文件均存在于共享池，缺失则直接拒绝，绝不写出残包；
    /// 3) 先复制正文文件、最后复制 .dist-info/METADATA 与 RECORD；任一写入失败时回滚本次新建文件，
    ///    确保重试时不会把残缺 .dist-info 误判为本地覆盖包。
    /// </summary>
    private static bool TryRestorePackageFromPool(
        string poolSp,
        string spDir,
        string distInfoDirName,
        string appKey,
        List<string> errors,
        out int filesRestored,
        CancellationToken ct)
    {
        filesRestored = 0;
        if (string.IsNullOrWhiteSpace(distInfoDirName)
            || !TryResolveInsideBase(poolSp, distInfoDirName, out var poolDistAbs, out _)
            || !TryResolveInsideBase(spDir, distInfoDirName, out _, out _))
        {
            errors.Add($"非法的 dist-info 路径，已拒绝还原: {distInfoDirName} ({appKey})");
            return false;
        }

        var recPath = Path.Combine(poolDistAbs, "RECORD");
        if (!Win32FsInterop.FileExistsLong(recPath) || CommonUtil.IsReparsePoint(recPath))
        {
            errors.Add($"共享池缺少 RECORD，无法还原 {distInfoDirName} ({appKey})");
            return false;
        }

        var regularFiles = new List<string>();
        var distMetaFiles = new List<string>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var missingRequired = false;

        try
        {
            foreach (var row in ReadCsvRows(recPath))
            {
                ct.ThrowIfCancellationRequested();
                if (row.Count == 0) continue;
                var rel = row[0].Trim();
                if (rel.Length == 0) continue;
                if (!TryResolveInsideBase(poolSp, rel, out var absP, out var relNorm))
                {
                    continue;
                }
                if (!TryResolveInsideBase(spDir, relNorm, out _, out _))
                {
                    errors.Add($"目标路径包含不安全目录或重解析点，无法还原 {distInfoDirName}: {relNorm}");
                    missingRequired = true;
                    continue;
                }
                var k = relNorm.Replace('\\', '/').ToLowerInvariant();
                if (EnvShareConstants.ProtectedSitePackagesFiles.Contains(k) || !seenKeys.Add(k)) continue;
                if (Win32FsInterop.FileExistsLong(absP))
                {
                    if (k.EndsWith("/metadata", StringComparison.Ordinal) || k.EndsWith("/record", StringComparison.Ordinal))
                    {
                        distMetaFiles.Add(relNorm);
                    }
                    else
                    {
                        regularFiles.Add(relNorm);
                    }
                }
                else if (!k.EndsWith(".pyc", StringComparison.Ordinal) && !k.EndsWith(".pyo", StringComparison.Ordinal))
                {
                    errors.Add($"共享池缺少文件，无法完整还原 {distInfoDirName}: {relNorm}");
                    missingRequired = true;
                }
            }
        }
        catch (Exception ex)
        {
            errors.Add($"读取共享池 RECORD 失败 {recPath}: {ex.Message}");
            return false;
        }

        if (missingRequired)
        {
            // 严格预检失败：立即中止，绝不向本地复制残缺包或 .dist-info
            return false;
        }

        var recRel = Path.Combine(distInfoDirName, "RECORD");
        if (seenKeys.Add(recRel.Replace('\\', '/').ToLowerInvariant()))
        {
            distMetaFiles.Add(recRel);
        }

        var orderedFiles = new List<string>(regularFiles.Count + distMetaFiles.Count);
        orderedFiles.AddRange(regularFiles);
        orderedFiles.AddRange(distMetaFiles);

        var newlyCreated = new List<string>();
        foreach (var relP in orderedFiles)
        {
            ct.ThrowIfCancellationRequested();
            var srcF = Path.Combine(poolSp, relP);
            var dstF = Path.Combine(spDir, relP);
            var existedBefore = Win32FsInterop.FileExistsLong(dstF);
            try
            {
                Win32FsInterop.AtomicCopyFile(srcF, dstF, verifySha256: false);
                if (!Win32FsInterop.FileExistsLong(dstF))
                {
                    throw new IOException("复制后目标文件校验不存在");
                }
                if (!existedBefore) newlyCreated.Add(dstF);
                filesRestored++;
            }
            catch (Exception ex)
            {
                errors.Add($"还原文件失败 {srcF} -> {dstF}: {ex.Message}");
                // 回滚本次已复制的新文件（含 .dist-info），确保后续重试不受残包干扰
                var cleanupDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var cf in newlyCreated)
                {
                    Win32FsInterop.TryDeleteFile(cf);
                    var d = Path.GetDirectoryName(cf);
                    if (!string.IsNullOrEmpty(d)) cleanupDirs.Add(d);
                }
                PruneEmptyDirs(spDir, cleanupDirs);
                filesRestored = 0;
                return false;
            }
        }
        return true;
    }

    private static List<DistInfo> CollectUnmanifestedPoolPackages(
        DiscoveredEnvApp liveApp,
        Dictionary<string, DistInfo> localDists,
        HashSet<string> alreadyHandled,
        Dictionary<string, DistInfo> poolDists,
        string poolSp)
    {
        if (poolDists.Count == 0) return new List<DistInfo>();

        var seeds = new Queue<string>();
        var queued = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void EnqueueReq(string? rawReq)
        {
            if (string.IsNullOrWhiteSpace(rawReq)) return;
            var trimmed = rawReq.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith('-')) return;
            var basePart = trimmed.Split(';', 2)[0].Trim();
            var m = ReqPkgNameRegex.Match(basePart);
            if (!m.Success) return;
            var norm = EnvShareFormat.NormalizePackageName(m.Groups[1].Value);
            if (string.IsNullOrEmpty(norm)) return;
            if (queued.Add(norm)) seeds.Enqueue(norm);
        }

        foreach (var dep in liveApp.ExternalDependencies)
        {
            EnqueueReq(dep);
        }

        foreach (var reqFile in new[]
        {
            Path.Combine(liveApp.AppDir, "requirements.txt"),
            Path.Combine(liveApp.AppDir, "xbot_robot", "requirements.txt"),
        })
        {
            if (!Win32FsInterop.FileExistsLong(reqFile)) continue;
            try
            {
                foreach (var line in File.ReadAllLines(Win32FsInterop.ToLongPath(reqFile), Utf8Replace))
                {
                    EnqueueReq(line);
                }
            }
            catch { }
        }

        var needed = new List<DistInfo>();
        while (seeds.Count > 0)
        {
            var norm = seeds.Dequeue();
            if (localDists.ContainsKey(norm) || alreadyHandled.Contains(norm)) continue;
            if (!poolDists.TryGetValue(norm, out var dist)) continue;
            if (dist.Protected) continue;

            alreadyHandled.Add(norm);
            needed.Add(dist);

            // 沿共享池 METADATA 的 Requires-Dist 展开传递依赖（跳过带 extra == 条件的纯可选依赖）
            var metaPath = Path.Combine(poolSp, dist.DistInfoDirName, "METADATA");
            if (!Win32FsInterop.FileExistsLong(metaPath)) continue;
            try
            {
                using var sr = new StreamReader(Win32FsInterop.ToLongPath(metaPath), Utf8Replace);
                string? line;
                while ((line = sr.ReadLine()) is not null)
                {
                    if (string.IsNullOrWhiteSpace(line)) break;
                    if (!line.StartsWith("Requires-Dist:", StringComparison.OrdinalIgnoreCase)) continue;
                    var val = line[14..].Trim();
                    if (val.Contains("extra ==", StringComparison.OrdinalIgnoreCase) || val.Contains("extra==", StringComparison.OrdinalIgnoreCase)) continue;
                    EnqueueReq(val);
                }
            }
            catch { }
        }

        return needed;
    }

    internal static Dictionary<string, DistInfo> ScanSitePackagesDists(string spDir)
    {
        var dists = new Dictionary<string, DistInfo>(StringComparer.Ordinal);
        var ownerMap = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var spAbs = Win32FsInterop.StripLongPathPrefix(Path.GetFullPath(spDir));
        if (!Win32FsInterop.DirectoryExistsLong(spAbs)) return dists;

        var entries = SafeEnumerateDirs(spAbs)
            .Select(p => Path.GetFileName(p))
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        foreach (var item in entries)
        {
            if (!item.EndsWith(".dist-info", StringComparison.OrdinalIgnoreCase)) continue;
            var distDir = Path.Combine(spAbs, item);
            var (name, version) = ParseDistMetadata(distDir);
            var normName = EnvShareFormat.NormalizePackageName(name);
            var recPath = Path.Combine(distDir, "RECORD");
            var hasRecord = Win32FsInterop.FileExistsLong(recPath);
            var inSpFiles = new List<string>();
            var inSpKeys = new HashSet<string>(StringComparer.Ordinal);
            var missingFiles = new List<string>();
            var touchesProtected = false;

            if (hasRecord)
            {
                try
                {
                    foreach (var row in ReadCsvRows(recPath))
                    {
                        if (row.Count == 0) continue;
                        var rel = row[0].Trim();
                        if (rel.Length == 0) continue;
                        if (!TryResolveInsideBase(spAbs, rel, out var absP, out var relNorm))
                        {
                            continue;
                        }
                        var key = relNorm.Replace('\\', '/').ToLowerInvariant();
                        if (EnvShareConstants.ProtectedSitePackagesFiles.Contains(key))
                        {
                            touchesProtected = true;
                        }
                        if (!inSpKeys.Add(key)) continue;
                        if (Win32FsInterop.FileExistsLong(absP))
                        {
                            inSpFiles.Add(relNorm);
                        }
                        else if (!key.EndsWith(".pyc", StringComparison.Ordinal) && !key.EndsWith(".pyo", StringComparison.Ordinal))
                        {
                            missingFiles.Add(relNorm);
                        }
                    }
                }
                catch
                {
                    hasRecord = false;
                }
            }

            if (hasRecord)
            {
                var recRel = Path.Combine(item, "RECORD");
                var recKey = recRel.Replace('\\', '/').ToLowerInvariant();
                if (inSpKeys.Add(recKey))
                {
                    inSpFiles.Add(recRel);
                }
            }

            foreach (var key in inSpKeys)
            {
                if (!ownerMap.TryGetValue(key, out var list))
                {
                    list = new List<string>();
                    ownerMap[key] = list;
                }
                list.Add(normName);
            }

            if (dists.TryGetValue(normName, out var existing))
            {
                existing.HasCollision = true;
            }
            else
            {
                dists[normName] = new DistInfo
                {
                    Name = name,
                    NormName = normName,
                    Version = version,
                    DistInfoDirName = item,
                    HasRecord = hasRecord,
                    InSpFiles = inSpFiles,
                    InSpKeys = inSpKeys,
                    MissingFiles = missingFiles,
                    TouchesProtected = touchesProtected,
                    HasCollision = false,
                    Protected = EnvShareConstants.ProtectedPackages.Contains(normName),
                };
            }
        }

        // Also index .egg-info/installed-files.txt for cross-package collision detection
        foreach (var item in entries)
        {
            if (!item.EndsWith(".egg-info", StringComparison.OrdinalIgnoreCase)) continue;
            var eggDir = Path.Combine(spAbs, item);
            var instTxt = Path.Combine(eggDir, "installed-files.txt");
            if (!Win32FsInterop.FileExistsLong(instTxt)) continue;
            var eggOwner = $"__egg__:{item.ToLowerInvariant()}";
            try
            {
                using var sr = new StreamReader(Win32FsInterop.ToLongPath(instTxt), Utf8Replace);
                string? rawLn;
                while ((rawLn = sr.ReadLine()) is not null)
                {
                    var rel = rawLn.Trim();
                    if (rel.Length == 0) continue;
                    string absP;
                    string relNorm;
                    try
                    {
                        absP = Path.GetFullPath(Path.Combine(eggDir, rel));
                        relNorm = Path.GetRelativePath(spAbs, absP);
                    }
                    catch
                    {
                        continue;
                    }
                    if (IsOutsideRelativePath(relNorm)) continue;
                    var k = relNorm.Replace('\\', '/').ToLowerInvariant();
                    if (!ownerMap.TryGetValue(k, out var list))
                    {
                        list = new List<string>();
                        ownerMap[k] = list;
                    }
                    list.Add(eggOwner);
                }
            }
            catch
            {
                // Skip unreadable installed-files.txt.
            }
        }

        foreach (var owners in ownerMap.Values)
        {
            var unique = new HashSet<string>(owners, StringComparer.Ordinal);
            if (unique.Count > 1)
            {
                foreach (var o in unique)
                {
                    if (dists.TryGetValue(o, out var d)) d.HasCollision = true;
                }
            }
        }

        foreach (var d in dists.Values)
        {
            d.Eligible = !d.Protected
                && d.HasRecord
                && d.MissingFiles.Count == 0
                && !d.HasCollision
                && !d.TouchesProtected
                && d.InSpFiles.Count > 0;
        }

        return dists;
    }

    internal static (string Name, string Version) ParseDistMetadata(string distInfoDir)
    {
        var metaPath = Path.Combine(distInfoDir, "METADATA");
        string? name = null;
        string? version = null;
        if (Win32FsInterop.FileExistsLong(metaPath))
        {
            try
            {
                using var sr = new StreamReader(Win32FsInterop.ToLongPath(metaPath), Utf8Replace);
                string? line;
                while ((line = sr.ReadLine()) is not null)
                {
                    if (line.Trim().Length == 0) break;
                    if (name is null && line.StartsWith("Name:", StringComparison.OrdinalIgnoreCase))
                    {
                        name = line[5..].Trim();
                    }
                    else if (version is null && line.StartsWith("Version:", StringComparison.OrdinalIgnoreCase))
                    {
                        version = line[8..].Trim();
                    }
                    if (name is not null && version is not null) break;
                }
            }
            catch
            {
                // Fall back to directory name.
            }
        }
        var baseName = Path.GetFileName(distInfoDir.TrimEnd('\\', '/'));
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(version))
        {
            if (baseName.EndsWith(".dist-info", StringComparison.OrdinalIgnoreCase))
            {
                var stem = baseName[..^10];
                var dash = stem.LastIndexOf('-');
                if (dash > 0)
                {
                    if (string.IsNullOrEmpty(name)) name = stem[..dash];
                    if (string.IsNullOrEmpty(version)) version = stem[(dash + 1)..];
                }
            }
        }
        return (string.IsNullOrEmpty(name) ? baseName : name, string.IsNullOrEmpty(version) ? "0" : version);
    }

    private static (Dictionary<string, string> Versions, Dictionary<string, string> Owners) GetExistingSharedPackages(string rootDir, string pyTag)
    {
        var poolSp = Path.Combine(EnvSharePaths.GetSharedRoot(rootDir), pyTag, "site-packages");
        var versions = new Dictionary<string, string>(StringComparer.Ordinal);
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!Win32FsInterop.DirectoryExistsLong(poolSp)) return (versions, owners);
        var dists = ScanSitePackagesDists(poolSp);
        foreach (var (normName, d) in dists)
        {
            versions[normName] = d.Version;
            foreach (var k in d.InSpKeys) owners[k] = normName;
        }
        return (versions, owners);
    }

    private static Dictionary<string, Dictionary<string, string>> GetBaseSitePackagesVersions(
        List<(DiscoveredEnvApp App, Dictionary<string, DistInfo> Dists)> appsWithDists)
    {
        var homeByTag = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (app, _) in appsWithDists)
        {
            if (!homeByTag.ContainsKey(app.PyTag)
                && !string.IsNullOrWhiteSpace(app.PyvenvHome)
                && Win32FsInterop.DirectoryExistsLong(app.PyvenvHome))
            {
                homeByTag[app.PyTag] = app.PyvenvHome;
            }
        }
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var (tag, pyHome) in homeByTag)
        {
            var baseSp = Path.Combine(pyHome, "Lib", "site-packages");
            var vers = new Dictionary<string, string>(StringComparer.Ordinal);
            if (Win32FsInterop.DirectoryExistsLong(baseSp))
            {
                foreach (var dd in SafeEnumerateDirs(baseSp))
                {
                    if (!Path.GetFileName(dd).EndsWith(".dist-info", StringComparison.OrdinalIgnoreCase)) continue;
                    var (name, ver) = ParseDistMetadata(dd);
                    if (!string.IsNullOrEmpty(name)) vers[EnvShareFormat.NormalizePackageName(name)] = ver;
                }
            }
            result[tag] = vers;
        }
        return result;
    }

    private static (Dictionary<string, Dictionary<string, string>> Canonical, Dictionary<string, Dictionary<string, Dictionary<string, int>>> Conflicts) ChooseCanonicalVersions(
        string rootDir,
        List<(DiscoveredEnvApp App, Dictionary<string, DistInfo> Dists)> appsWithDists)
    {
        var byTag = new Dictionary<string, Dictionary<string, Dictionary<string, int>>>(StringComparer.Ordinal);
        var allByTag = new Dictionary<string, Dictionary<string, Dictionary<string, int>>>(StringComparer.Ordinal);
        var tagAppCounts = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var (app, dists) in appsWithDists)
        {
            var tag = app.PyTag;
            tagAppCounts[tag] = tagAppCounts.GetValueOrDefault(tag) + 1;
            if (!byTag.TryGetValue(tag, out var eligPkgs)) { eligPkgs = new(StringComparer.Ordinal); byTag[tag] = eligPkgs; }
            if (!allByTag.TryGetValue(tag, out var allPkgs)) { allPkgs = new(StringComparer.Ordinal); allByTag[tag] = allPkgs; }
            foreach (var (normName, d) in dists)
            {
                if (d.Protected) continue;
                IncrementCounter(allPkgs, normName, d.Version);
                if (d.Eligible) IncrementCounter(eligPkgs, normName, d.Version);
            }
        }

        var baseVersByTag = GetBaseSitePackagesVersions(appsWithDists);
        var canonical = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        var conflicts = new Dictionary<string, Dictionary<string, Dictionary<string, int>>>(StringComparer.Ordinal);

        foreach (var (tag, pkgCounts) in byTag)
        {
            var (existingVers, _) = GetExistingSharedPackages(rootDir, tag);
            baseVersByTag.TryGetValue(tag, out var baseVers);
            var tagCanon = new Dictionary<string, string>(StringComparer.Ordinal);
            var tagAppCount = tagAppCounts.GetValueOrDefault(tag);
            allByTag.TryGetValue(tag, out var tagAllPkgs);

            foreach (var (normName, verCounts) in pkgCounts)
            {
                if (existingVers.TryGetValue(normName, out var exVer))
                {
                    tagCanon[normName] = exVer;
                    continue;
                }
                var best = verCounts
                    .OrderByDescending(kv => kv.Value)
                    .ThenByDescending(kv => kv.Key, Comparer<string>.Create(EnvShareFormat.CompareVersions))
                    .First();
                if (baseVers is not null && baseVers.TryGetValue(normName, out var baseVer) && !string.Equals(best.Key, baseVer, StringComparison.Ordinal))
                {
                    var seenAll = tagAllPkgs is not null && tagAllPkgs.TryGetValue(normName, out var vcAll) ? vcAll.Values.Sum() : 0;
                    var implicitBaseCnt = Math.Max(0, tagAppCount - seenAll);
                    if (EnvShareFormat.CompareVersions(best.Key, baseVer) < 0 || implicitBaseCnt > best.Value)
                    {
                        continue;
                    }
                }
                tagCanon[normName] = best.Key;
            }
            canonical[tag] = tagCanon;
        }

        foreach (var (tag, pkgCounts) in allByTag)
        {
            var tagConf = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
            foreach (var (normName, verCounts) in pkgCounts)
            {
                if (verCounts.Count > 1)
                {
                    tagConf[normName] = new Dictionary<string, int>(verCounts, StringComparer.Ordinal);
                }
            }
            if (tagConf.Count > 0) conflicts[tag] = tagConf;
        }

        return (canonical, conflicts);
    }

    private static void IncrementCounter(Dictionary<string, Dictionary<string, int>> pkgMap, string normName, string version)
    {
        if (!pkgMap.TryGetValue(normName, out var vers))
        {
            vers = new Dictionary<string, int>(StringComparer.Ordinal);
            pkgMap[normName] = vers;
        }
        vers[version] = vers.GetValueOrDefault(version) + 1;
    }

    private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>>> ConvertConflicts(
        Dictionary<string, Dictionary<string, Dictionary<string, int>>> src)
    {
        var outer = new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>>>(StringComparer.Ordinal);
        foreach (var (tag, pkgs) in src)
        {
            var mid = new Dictionary<string, IReadOnlyDictionary<string, int>>(StringComparer.Ordinal);
            foreach (var (pkg, vers) in pkgs)
            {
                mid[pkg] = vers;
            }
            outer[tag] = mid;
        }
        return outer;
    }

    private sealed class InodeBucketEntry
    {
        public string RepPath { get; init; } = "";
        public uint LinkCount { get; init; }
        public List<string> Paths { get; } = new();
    }

    private static long EstimateHardlinkSavings(List<string> dirPaths, bool isVenv, CancellationToken ct)
    {
        var bySize = new Dictionary<long, List<string>>();
        CollectHardlinkCandidates(dirPaths.Select(p => (p, isVenv)), bySize, ct);
        var candidateSizes = bySize.Where(kv => kv.Value.Count >= 2).ToList();
        if (candidateSizes.Count == 0) return 0;

        long estSaved = 0;
        var statOptions = new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct };
        var bucketInodes = new Dictionary<(uint VolSerial, long Size), Dictionary<ulong, InodeBucketEntry>>();
        var statResults = new ConcurrentBag<(uint VolSerial, long Size, ulong Inode, uint Links, string Path)>();

        Parallel.ForEach(candidateSizes.SelectMany(kv => kv.Value.Select(p => (kv.Key, p))), statOptions, item =>
        {
            var info = Win32FsInterop.GetFileInfo(item.p);
            if (info is null || info.FileSize != item.Key) return;
            statResults.Add((info.VolumeSerial, info.FileSize, info.FileIndex, info.LinkCount, item.p));
        });

        foreach (var sr in statResults)
        {
            var bkey = (sr.VolSerial, sr.Size);
            if (!bucketInodes.TryGetValue(bkey, out var inodes))
            {
                inodes = new Dictionary<ulong, InodeBucketEntry>();
                bucketInodes[bkey] = inodes;
            }
            if (!inodes.TryGetValue(sr.Inode, out var entry))
            {
                entry = new InodeBucketEntry { RepPath = sr.Path, LinkCount = sr.Links };
                inodes[sr.Inode] = entry;
            }
            entry.Paths.Add(sr.Path);
        }

        var partialJobs = new List<((uint VolSerial, long Size) BKey, ulong Inode, string RepPath)>();
        foreach (var (bkey, inodes) in bucketInodes)
        {
            if (inodes.Count < 2) continue;
            foreach (var (ino, entry) in inodes)
            {
                partialJobs.Add((bkey, ino, entry.RepPath));
            }
        }
        if (partialJobs.Count == 0) return 0;

        var partialOut = new ConcurrentBag<((uint VolSerial, long Size) BKey, string Hash, ulong Inode)>();
        Parallel.ForEach(partialJobs, statOptions, job =>
        {
            try
            {
                var h = Win32FsInterop.ComputePartialSha256(job.RepPath, job.BKey.Size);
                partialOut.Add((job.BKey, h, job.Inode));
            }
            catch
            {
                // Skip unreadable file.
            }
        });

        var groups = new Dictionary<((uint, long), string), int>();
        foreach (var p in partialOut)
        {
            var gk = (p.BKey, p.Hash);
            groups[gk] = groups.GetValueOrDefault(gk) + 1;
        }
        foreach (var (gk, cnt) in groups)
        {
            if (cnt >= 2) estSaved += gk.Item1.Item2 * (cnt - 1);
        }
        return estSaved;
    }

    private sealed record HardlinkPhaseResult(int ScannedFiles, int LinkedFiles, long SavedBytes, List<string> Errors);

    private static HardlinkPhaseResult RunPhase2Hardlinks(
        List<(string DirPath, bool IsVenv)> targets,
        bool dryRun,
        IProgress<EnvShareProgress>? progress,
        CancellationToken ct)
    {
        var errors = new List<string>();
        var bySize = new Dictionary<long, List<string>>();
        var scanned = CollectHardlinkCandidates(targets, bySize, ct);
        var candidateFiles = bySize.Where(kv => kv.Value.Count >= 2).SelectMany(kv => kv.Value.Select(p => (Size: kv.Key, Path: p))).ToList();
        if (candidateFiles.Count == 0)
        {
            return new HardlinkPhaseResult(scanned, 0, 0, errors);
        }

        var parallelOpts = new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct };
        var statBag = new ConcurrentBag<(uint VolSerial, long Size, ulong Inode, uint Links, string Path)>();
        Parallel.ForEach(candidateFiles, parallelOpts, item =>
        {
            var info = Win32FsInterop.GetFileInfo(item.Path);
            if (info is null || info.FileSize != item.Size) return;
            statBag.Add((info.VolumeSerial, info.FileSize, info.FileIndex, info.LinkCount, item.Path));
        });

        var bucketInodes = new Dictionary<(uint VolSerial, long Size), Dictionary<ulong, InodeBucketEntry>>();
        foreach (var sr in statBag)
        {
            var bkey = (sr.VolSerial, sr.Size);
            if (!bucketInodes.TryGetValue(bkey, out var inodes))
            {
                inodes = new Dictionary<ulong, InodeBucketEntry>();
                bucketInodes[bkey] = inodes;
            }
            if (!inodes.TryGetValue(sr.Inode, out var entry))
            {
                entry = new InodeBucketEntry { RepPath = sr.Path, LinkCount = sr.Links };
                inodes[sr.Inode] = entry;
            }
            entry.Paths.Add(sr.Path);
        }

        var partialJobs = new List<((uint VolSerial, long Size) BKey, ulong Inode, string RepPath)>();
        foreach (var (bkey, inodes) in bucketInodes)
        {
            if (inodes.Count < 2) continue;
            foreach (var (ino, entry) in inodes)
            {
                partialJobs.Add((bkey, ino, entry.RepPath));
            }
        }
        if (partialJobs.Count == 0)
        {
            return new HardlinkPhaseResult(scanned, 0, 0, errors);
        }

        var partialBag = new ConcurrentBag<((uint VolSerial, long Size) BKey, string Hash, ulong Inode)>();
        Parallel.ForEach(partialJobs, parallelOpts, job =>
        {
            try
            {
                var fp = Win32FsInterop.ComputePartialSha256(job.RepPath, job.BKey.Size);
                partialBag.Add((job.BKey, fp, job.Inode));
            }
            catch
            {
                // Skip unreadable file.
            }
        });

        var partialGroups = new Dictionary<(uint VolSerial, long Size), Dictionary<string, List<ulong>>>();
        foreach (var p in partialBag)
        {
            if (!partialGroups.TryGetValue(p.BKey, out var byFp))
            {
                byFp = new Dictionary<string, List<ulong>>(StringComparer.Ordinal);
                partialGroups[p.BKey] = byFp;
            }
            if (!byFp.TryGetValue(p.Hash, out var list))
            {
                list = new List<ulong>();
                byFp[p.Hash] = list;
            }
            list.Add(p.Inode);
        }

        var readyGroups = new List<((uint VolSerial, long Size) BKey, List<ulong> Inodes)>();
        var fullJobs = new List<((uint VolSerial, long Size) BKey, ulong Inode, string RepPath)>();
        foreach (var (bkey, byFp) in partialGroups)
        {
            var inodes = bucketInodes[bkey];
            foreach (var inoList in byFp.Values)
            {
                if (inoList.Count < 2) continue;
                if (bkey.Size <= 16384)
                {
                    readyGroups.Add((bkey, inoList));
                }
                else
                {
                    foreach (var ino in inoList)
                    {
                        fullJobs.Add((bkey, ino, inodes[ino].RepPath));
                    }
                }
            }
        }

        if (fullJobs.Count > 0)
        {
            var fullBag = new ConcurrentBag<((uint VolSerial, long Size) BKey, string Hash, ulong Inode)>();
            Parallel.ForEach(fullJobs, parallelOpts, job =>
            {
                try
                {
                    var fh = Win32FsInterop.ComputeSha256(job.RepPath);
                    fullBag.Add((job.BKey, fh, job.Inode));
                }
                catch
                {
                    // Skip unreadable file.
                }
            });
            var fullGroups = new Dictionary<((uint, long), string), List<ulong>>();
            foreach (var f in fullBag)
            {
                var fk = (f.BKey, f.Hash);
                if (!fullGroups.TryGetValue(fk, out var list))
                {
                    list = new List<ulong>();
                    fullGroups[fk] = list;
                }
                list.Add(f.Inode);
            }
            foreach (var (fk, list) in fullGroups)
            {
                if (list.Count >= 2) readyGroups.Add((fk.Item1, list));
            }
        }

        int linkedCount = 0;
        long savedBytes = 0;
        int gIdx = 0;
        foreach (var (bkey, matchingInos) in readyGroups)
        {
            ct.ThrowIfCancellationRequested();
            gIdx++;
            if (gIdx % 50 == 0 || gIdx == readyGroups.Count)
            {
                progress?.Report(new EnvShareProgress("hardlink", gIdx, readyGroups.Count, $"[Phase 2] 硬链接合并组 {gIdx}/{readyGroups.Count}..."));
            }
            var inodes = bucketInodes[bkey];
            if (matchingInos.Count < 2) continue;
            var sortedInos = matchingInos
                .OrderByDescending(i => inodes[i].LinkCount < EnvShareConstants.NtfsMaxLinksPerInode)
                .ThenByDescending(i => inodes[i].LinkCount)
                .ToList();

            var canonIno = sortedInos[0];
            var canonPath = inodes[canonIno].RepPath;
            long canonLinks = inodes[canonIno].LinkCount;
            if (!dryRun) Win32FsInterop.EnsureWritable(canonPath);

            for (var i = 1; i < sortedInos.Count; i++)
            {
                var otherIno = sortedInos[i];
                var otherPaths = inodes[otherIno].Paths;
                if (canonLinks + otherPaths.Count >= EnvShareConstants.NtfsMaxLinksPerInode)
                {
                    canonIno = otherIno;
                    canonPath = inodes[canonIno].RepPath;
                    canonLinks = inodes[canonIno].LinkCount;
                    if (!dryRun) Win32FsInterop.EnsureWritable(canonPath);
                    continue;
                }
                if (dryRun)
                {
                    linkedCount += otherPaths.Count;
                    if (otherPaths.Count >= inodes[otherIno].LinkCount) savedBytes += bkey.Size;
                    canonLinks += otherPaths.Count;
                    continue;
                }
                var allOk = true;
                foreach (var targetP in otherPaths)
                {
                    var tmpLink = $"{targetP}.sb_hl.{Environment.ProcessId}";
                    try
                    {
                        Win32FsInterop.EnsureWritable(targetP);
                        if (Win32FsInterop.PathExistsLong(tmpLink))
                        {
                            Win32FsInterop.TryDeleteFile(tmpLink);
                        }
                        if (!Win32FsInterop.CreateHardLink(tmpLink, canonPath))
                        {
                            throw new IOException($"CreateHardLinkW 失败 (Win32={System.Runtime.InteropServices.Marshal.GetLastWin32Error()})");
                        }
                        Win32FsInterop.AtomicReplaceFile(tmpLink, targetP);
                        Win32FsInterop.EnsureWritable(targetP);
                        var afterInfo = Win32FsInterop.GetFileInfo(targetP);
                        if (afterInfo is null || afterInfo.FileIndex != canonIno)
                        {
                            allOk = false;
                            errors.Add($"硬链接校验不一致: {targetP}");
                        }
                        else
                        {
                            linkedCount++;
                            canonLinks++;
                        }
                    }
                    catch (Exception ex)
                    {
                        allOk = false;
                        errors.Add($"硬链接失败 {targetP}: {ex.Message}");
                        Win32FsInterop.TryDeleteFile(tmpLink);
                    }
                }
                if (allOk && otherPaths.Count >= inodes[otherIno].LinkCount) savedBytes += bkey.Size;
            }
        }

        return new HardlinkPhaseResult(scanned, linkedCount, savedBytes, errors);
    }

    private static int CollectHardlinkCandidates(
        IEnumerable<(string DirPath, bool IsVenv)> targets,
        Dictionary<long, List<string>> bySize,
        CancellationToken ct)
    {
        var visitedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var scanned = 0;
        foreach (var (rawDir, isVenv) in targets)
        {
            if (string.IsNullOrEmpty(rawDir)) continue;
            var root = Win32FsInterop.StripLongPathPrefix(Path.GetFullPath(rawDir));
            if (!Win32FsInterop.DirectoryExistsLong(root) || Win32FsInterop.IsReparsePoint(root)) continue;
            var stack = new Stack<string>();
            if (visitedDirs.Add(root)) stack.Push(root);
            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var cur = stack.Pop();
                IEnumerable<FileSystemInfo> entries;
                try
                {
                    entries = new DirectoryInfo(Win32FsInterop.ToLongPath(cur)).EnumerateFileSystemInfos();
                }
                catch
                {
                    continue;
                }
                foreach (var entry in entries)
                {
                    try
                    {
                        var attrs = entry.Attributes;
                        if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                        var entryPath = Win32FsInterop.StripLongPathPrefix(entry.FullName);
                        if ((attrs & FileAttributes.Directory) != 0)
                        {
                            if (visitedDirs.Add(entryPath)) stack.Push(entryPath);
                            continue;
                        }
                        if (!seenFiles.Add(entryPath)) continue;
                        if (ShouldSkipHardlinkFile(entryPath, isVenv)) continue;
                        var size = entry is FileInfo fi ? fi.Length : SafeFileSize(entryPath);
                        if (size <= 0) continue;
                        scanned++;
                        if (!bySize.TryGetValue(size, out var list))
                        {
                            list = new List<string>();
                            bySize[size] = list;
                        }
                        list.Add(entryPath);
                    }
                    catch
                    {
                        // Skip unreadable entry.
                    }
                }
            }
        }
        return scanned;
    }

    private static (int Broken, List<string> Errors) BreakHardlinksInDirs(List<string> dirPaths, CancellationToken ct)
    {
        var broken = 0;
        var errors = new List<string>();
        var visitedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawDir in dirPaths)
        {
            if (string.IsNullOrEmpty(rawDir)) continue;
            var root = Win32FsInterop.StripLongPathPrefix(Path.GetFullPath(rawDir));
            if (!Win32FsInterop.DirectoryExistsLong(root) || Win32FsInterop.IsReparsePoint(root)) continue;
            var stack = new Stack<string>();
            if (visitedDirs.Add(root)) stack.Push(root);
            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var cur = stack.Pop();
                IEnumerable<FileSystemInfo> entries;
                try
                {
                    entries = new DirectoryInfo(Win32FsInterop.ToLongPath(cur)).EnumerateFileSystemInfos();
                }
                catch
                {
                    continue;
                }
                foreach (var entry in entries)
                {
                    try
                    {
                        var attrs = entry.Attributes;
                        if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                        var entryPath = Win32FsInterop.StripLongPathPrefix(entry.FullName);
                        if ((attrs & FileAttributes.Directory) != 0)
                        {
                            if (visitedDirs.Add(entryPath)) stack.Push(entryPath);
                            continue;
                        }
                        if (!seenFiles.Add(entryPath)) continue;
                        var info = Win32FsInterop.GetFileInfo(entryPath);
                        if (info is null || info.LinkCount <= 1) continue;
                        var tmpF = $"{entryPath}.sb_brk.{Environment.ProcessId}";
                        try
                        {
                            // 单次复制到同目录独立 inode 临时文件再原子替换，避免双次落盘
                            File.Copy(Win32FsInterop.ToLongPath(entryPath), Win32FsInterop.ToLongPath(tmpF), overwrite: true);
                            Win32FsInterop.EnsureWritable(tmpF);
                            Win32FsInterop.AtomicReplaceFile(tmpF, entryPath);
                            var after = Win32FsInterop.GetFileInfo(entryPath);
                            if (after is null || after.LinkCount != 1)
                            {
                                errors.Add($"拆解硬链接校验失败: {entryPath}");
                            }
                            else
                            {
                                broken++;
                            }
                        }
                        catch (Exception ex)
                        {
                            errors.Add($"拆解硬链接失败 {entryPath}: {ex.Message}");
                            Win32FsInterop.TryDeleteFile(tmpF);
                        }
                    }
                    catch
                    {
                        // Skip unreadable entry.
                    }
                }
            }
        }
        return (broken, errors);
    }

    private static int RemovePycForPy(string pyAbsPath)
    {
        var parent = Path.GetDirectoryName(pyAbsPath);
        if (string.IsNullOrEmpty(parent)) return 0;
        var stem = Path.GetFileNameWithoutExtension(pyAbsPath).ToLowerInvariant();
        var pycache = Path.Combine(parent, "__pycache__");
        if (!Win32FsInterop.DirectoryExistsLong(pycache)) return 0;
        var prefix = stem + ".";
        var removed = 0;
        foreach (var fp in SafeEnumerateFiles(pycache))
        {
            var fn = Path.GetFileName(fp).ToLowerInvariant();
            if (fn.StartsWith(prefix, StringComparison.Ordinal)
                && (fn.EndsWith(".pyc", StringComparison.Ordinal) || fn.EndsWith(".pyo", StringComparison.Ordinal)))
            {
                if (Win32FsInterop.TryDeleteFile(fp)) removed++;
            }
        }
        return removed;
    }

    private static void PruneEmptyDirs(string rootSp, HashSet<string> candidateDirs)
    {
        var rootFull = Win32FsInterop.StripLongPathPrefix(Path.GetFullPath(rootSp));
        var rootPrefix = rootFull.EndsWith(Path.DirectorySeparatorChar) ? rootFull : rootFull + Path.DirectorySeparatorChar;
        var toCheck = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in candidateDirs)
        {
            var cur = Win32FsInterop.StripLongPathPrefix(Path.GetFullPath(d));
            while (!string.IsNullOrEmpty(cur) && !string.Equals(cur, rootFull, StringComparison.OrdinalIgnoreCase))
            {
                if (!cur.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) break;
                toCheck.Add(cur);
                var parent = Path.GetDirectoryName(cur);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, cur, StringComparison.OrdinalIgnoreCase)) break;
                cur = parent;
            }
        }
        foreach (var dir in toCheck.OrderByDescending(x => x.Length))
        {
            try
            {
                var lp = Win32FsInterop.ToLongPath(dir);
                if (Win32FsInterop.DirectoryExistsLong(dir) && !Directory.EnumerateFileSystemEntries(lp).Any())
                {
                    Directory.Delete(lp, recursive: false);
                }
            }
            catch
            {
                // Ignore non-empty or locked dir.
            }
        }
    }

    private static void PruneAllEmptySubdirs(string rootDir)
    {
        var rootFull = Win32FsInterop.StripLongPathPrefix(Path.GetFullPath(rootDir));
        var allDirs = new List<string>();
        var stack = new Stack<string>();
        stack.Push(rootFull);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            foreach (var sub in SafeEnumerateDirs(cur))
            {
                if (Win32FsInterop.IsReparsePoint(sub)) continue;
                allDirs.Add(sub);
                stack.Push(sub);
            }
        }
        foreach (var dir in allDirs.OrderByDescending(x => x.Length))
        {
            try
            {
                var lp = Win32FsInterop.ToLongPath(dir);
                if (!Directory.EnumerateFileSystemEntries(lp).Any())
                {
                    Directory.Delete(lp, recursive: false);
                }
            }
            catch
            {
                // Ignore non-empty or locked dir.
            }
        }
    }

    private static List<string> BuildScopePaths(
        List<DiscoveredEnvApp> targetApps,
        string sharedRoot,
        string cacheActDir,
        string cachePkgDir,
        bool includeCache)
    {
        var list = new List<string>();
        foreach (var a in targetApps)
        {
            list.Add(a.VenvDir);
            if (a.ExtDir is not null) list.Add(a.ExtDir);
        }
        if (Win32FsInterop.DirectoryExistsLong(sharedRoot)) list.Add(sharedRoot);
        if (includeCache)
        {
            if (Win32FsInterop.DirectoryExistsLong(cacheActDir)) list.Add(cacheActDir);
            if (Win32FsInterop.DirectoryExistsLong(cachePkgDir)) list.Add(cachePkgDir);
        }
        return list;
    }

    private static bool TryResolveInsideBase(string baseDir, string rel, out string absPath, out string relNorm)
    {
        absPath = "";
        relNorm = "";
        if (string.IsNullOrWhiteSpace(baseDir) || string.IsNullOrWhiteSpace(rel)) return false;
        try
        {
            var cleanBase = Win32FsInterop.StripLongPathPrefix(Path.GetFullPath(baseDir));
            absPath = Win32FsInterop.StripLongPathPrefix(Path.GetFullPath(Path.Combine(cleanBase, rel)));
            relNorm = Path.GetRelativePath(cleanBase, absPath);
            if (IsOutsideRelativePath(relNorm)) return false;
            if (!CommonUtil.IsSubPathOf(cleanBase, absPath, allowEqual: false)) return false;
            if (CommonUtil.HasReparsePointBetween(cleanBase, absPath)) return false;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsOutsideRelativePath(string relNorm)
    {
        return string.IsNullOrEmpty(relNorm)
            || Path.IsPathRooted(relNorm)
            || relNorm == ".."
            || relNorm.StartsWith("..\\", StringComparison.Ordinal)
            || relNorm.StartsWith("../", StringComparison.Ordinal);
    }

    // RFC 4180 CSV reader matching Python csv.reader for .dist-info/RECORD.
    internal static List<List<string>> ReadCsvRows(string filePath)
    {
        var rows = new List<List<string>>();
        var text = File.ReadAllText(Win32FsInterop.ToLongPath(filePath), Utf8Replace);
        if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
        var row = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    field.Append(c);
                }
            }
            else
            {
                if (c == '"')
                {
                    inQuotes = true;
                }
                else if (c == ',')
                {
                    row.Add(field.ToString());
                    field.Clear();
                }
                else if (c == '\r' || c == '\n')
                {
                    if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                    row.Add(field.ToString());
                    field.Clear();
                    rows.Add(row);
                    row = new List<string>();
                }
                else
                {
                    field.Append(c);
                }
            }
        }
        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            rows.Add(row);
        }
        return rows;
    }

    private static IEnumerable<string> SafeEnumerateDirs(string dir)
    {
        try
        {
            return Directory.EnumerateDirectories(Win32FsInterop.ToLongPath(dir))
                .Select(Win32FsInterop.StripLongPathPrefix)
                .ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static IEnumerable<string> SafeEnumerateFiles(string dir)
    {
        try
        {
            return Directory.EnumerateFiles(Win32FsInterop.ToLongPath(dir))
                .Select(Win32FsInterop.StripLongPathPrefix)
                .ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static long SafeFileSize(string path)
    {
        try
        {
            return new FileInfo(Win32FsInterop.ToLongPath(path)).Length;
        }
        catch
        {
            return 0;
        }
    }
}
