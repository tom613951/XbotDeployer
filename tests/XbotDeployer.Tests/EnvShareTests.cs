using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using XbotDeployer.Core;
using XbotDeployer.Core.EnvShare;

namespace XbotDeployer.Tests;

internal static class EnvShareTests
{
    private const string ExpectedHookPthSha256 = "a2c41ceaddbf164b242c25acbd8a081e297df97241bbe99d79453a896c1f0cd6";
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static int RunLiveReadOnly()
    {
        var liveRoot = EnvSharePaths.ResolveRootDir();
        var sw = Stopwatch.StartNew();
        var scan = SharedPoolEngine.ScanAsync(rootDir: liveRoot).GetAwaiter().GetResult();
        Console.WriteLine($"SCAN root={scan.RootDir} is_ntfs={scan.IsNtfs} fs={scan.Volume.FileSystemName}");
        Console.WriteLine($"SCAN apps={scan.Apps.Count} running={scan.RunningProcesses.Count} manifest_apps={scan.ManifestAppCount} stale_manifest_apps={scan.StaleManifestAppCount}");
        foreach (var rp in scan.RunningProcesses)
        {
            Console.WriteLine($"  RUNNING pid={rp.Pid} exe={rp.ExeName}");
        }
        Console.WriteLine($"SCAN hook installed={scan.HookStatus.InstalledCount}/{scan.HookStatus.TotalTargets} up_to_date={scan.HookStatus.UpToDateCount} tags=[{string.Join(',', scan.HookStatus.ActiveTags)}]");
        foreach (var kv in scan.PoolPackageCounts.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            Console.WriteLine($"  POOL {kv.Key}={kv.Value}");
        }
        Console.WriteLine($"SCAN usage files={scan.Usage.FileCount} logical={EnvShareFormat.FormatBytes(scan.Usage.LogicalBytes)} unique={EnvShareFormat.FormatBytes(scan.Usage.UniqueBytes)} hl_files={scan.Usage.HardlinkedFileCount}");
        Console.WriteLine($"SCAN conflicts={scan.VersionConflicts.Sum(k => k.Value.Count)} est_hl_save={EnvShareFormat.FormatBytes(scan.EstimatedHardlinkSavingsBytes)}");
        Console.WriteLine($"SCAN cache_act count={scan.ActivityCache.ActivityCount} ref={scan.ActivityCache.ReferencedActivities} total={scan.ActivityCache.TotalFiles} keep={scan.ActivityCache.KeepCount} prune={scan.ActivityCache.PruneCount} prune_bytes={EnvShareFormat.FormatBytes(scan.ActivityCache.PruneBytes)}");
        Console.WriteLine($"SCAN cache_pkg files={scan.PackageCache.TotalFiles} bytes={EnvShareFormat.FormatBytes(scan.PackageCache.TotalBytes)}");
        Console.WriteLine($"TASK installed={scan.TaskStatus.Installed} kind={scan.TaskStatus.ScheduleKind} delay={scan.TaskStatus.Delay} current={scan.TaskStatus.PointsToCurrentExe} legacy={scan.TaskStatus.PointsToLegacyPython} err={scan.TaskStatus.Error}");
        Console.WriteLine($"TASK cmd={scan.TaskStatus.Command} args={scan.TaskStatus.Arguments}");

        var verify = EnvVerifier.VerifyAsync(rootDir: liveRoot, deepImport: true).GetAwaiter().GetResult();
        Console.WriteLine($"VERIFY all_passed={verify.AllPassed} elapsed_ms={sw.ElapsedMilliseconds}");
        foreach (var bc in verify.BareChecks)
        {
            Console.WriteLine($"  BARE {bc.PyTag} untouched={bc.Untouched} err={bc.Error}");
        }
        var passedApps = 0;
        foreach (var a in verify.Apps)
        {
            if (a.Passed) passedApps++;
            var importOk = a.ImportResults.Count(x => x.Ok);
            Console.WriteLine($"  APP {a.AppName} ({a.VenvName}) py={a.PyVersion} mode={a.ShareMode} passed={a.Passed} pip={a.PipOk} xbot204={a.Xbot204Ok} syspath={a.SysPathOrderOk} imports={importOk}/{a.ImportResults.Count} missing={a.MissingDependencies.Count} warn={a.Warnings.Count}");
            foreach (var err in a.Errors) Console.WriteLine($"    ERR: {err}");
        }
        Console.WriteLine($"SUMMARY apps_passed={passedApps}/{verify.Apps.Count} hook={verify.HookStatus.InstalledCount}/{verify.HookStatus.TotalTargets} bare_ok={verify.BareChecks.All(b => b.Untouched)}");
        return verify.AllPassed ? 0 : 1;
    }

    public static void RunAll(Action<string, bool> check, Func<string> newTempDir)
    {
        TestEnvShareFormat(check);
        TestWin32FsInterop(check, newTempDir);
        TestGlobalHookManager(check, newTempDir);
        TestSharedPoolEngineSandbox(check, newTempDir);
        TestCorruptManifestBackup(check, newTempDir);
        TestManifestRoundTripPortable(check, newTempDir);
        TestMaintenanceScheduler(check);
        TestScannerIgnoresSharedVenv(check, newTempDir);
        TestEnvShareRegressions(check, newTempDir);
    }

    private static void TestEnvShareFormat(Action<string, bool> check)
    {
        check("EnvShareFormat.NormalizePackageName PEP 503",
            EnvShareFormat.NormalizePackageName("Py_Foo.Bar--baz") == "py-foo-bar-baz"
            && EnvShareFormat.NormalizePackageName(" zope.interface ") == "zope-interface"
            && EnvShareFormat.NormalizePackageName("") == "");

        check("EnvShareFormat.FormatBytes units and negative",
            EnvShareFormat.FormatBytes(0) == "0 B"
            && EnvShareFormat.FormatBytes(512) == "512 B"
            && EnvShareFormat.FormatBytes(1024) == "1.00 KB"
            && EnvShareFormat.FormatBytes(1024L * 1024 * 5 / 2) == "2.50 MB"
            && EnvShareFormat.FormatBytes(1024L * 1024 * 1024 * 3) == "3.00 GB"
            && EnvShareFormat.FormatBytes(-2048) == "-2.00 KB"
            && EnvShareFormat.FormatBytes(1024L * 1024 * 1024 * 1024 * 2) == "2.00 TB");

        check("EnvShareFormat.CompareVersions PEP 440 ordering (dev < a < b < rc < final < post, epoch, large ints)",
            EnvShareFormat.CompareVersions("1.2.3", "1.2.10") < 0
            && EnvShareFormat.CompareVersions("2.0", "1.9.9") > 0
            && EnvShareFormat.CompareVersions("1.0", "1.0.0") == 0
            && EnvShareFormat.CompareVersions("1.0.0.dev1", "1.0.0a1") < 0
            && EnvShareFormat.CompareVersions("1.0a1", "1.0b1") < 0
            && EnvShareFormat.CompareVersions("1.0b1", "1.0rc1") < 0
            && EnvShareFormat.CompareVersions("1.0rc1", "1.0") < 0
            && EnvShareFormat.CompareVersions("1.0a1", "1.0") < 0
            && EnvShareFormat.CompareVersions("1.0", "1.0a1") > 0
            && EnvShareFormat.CompareVersions("1.0a1.dev1", "1.0a1") < 0
            && EnvShareFormat.CompareVersions("1.0a1", "1.0a1.post1") < 0
            && EnvShareFormat.CompareVersions("1.0.0", "1.0.0.post1") < 0
            && EnvShareFormat.CompareVersions("2!0.1", "1!9.9") > 0
            && EnvShareFormat.CompareVersions("999999999999999999999999.1", "999999999999999999999999.2") < 0);

        check("EnvShareFormat.NowIso local ISO format",
            Regex.IsMatch(EnvShareFormat.NowIso(), @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}$"));
    }

    private static void TestWin32FsInterop(Action<string, bool> check, Func<string> newTempDir)
    {
        var dir = newTempDir();
        try
        {
            var vol = Win32FsInterop.GetVolumeInfo(dir);
            check("Win32FsInterop.GetVolumeInfo reports NTFS and non-zero serial",
                string.Equals(vol.FileSystemName, "NTFS", StringComparison.OrdinalIgnoreCase) && vol.VolumeSerial != 0);

            var normalPath = Path.Combine(dir, "short.txt");
            var longLeaf = Path.Combine(dir, new string('a', 90), new string('b', 90), new string('c', 90), "deep.txt");
            var uncLp = Win32FsInterop.ToLongPath(@"\\server\share\folder\file.txt");
            check("Win32FsInterop.ToLongPath prefixes >=248 and UNC paths",
                longLeaf.Length > 260
                && Win32FsInterop.ToLongPath(longLeaf).StartsWith(@"\\?\", StringComparison.Ordinal)
                && !Win32FsInterop.ToLongPath(normalPath).StartsWith(@"\\?\", StringComparison.Ordinal)
                && uncLp == @"\\?\UNC\server\share\folder\file.txt");

            var longParentLp = Win32FsInterop.ToLongPath(Path.GetDirectoryName(longLeaf)!);
            Directory.CreateDirectory(longParentLp);
            Win32FsInterop.AtomicWriteText(longLeaf, "long-path-ok\n", Utf8NoBom);
            check("Win32FsInterop long path (>260 chars) write/read/info",
                File.ReadAllText(Win32FsInterop.ToLongPath(longLeaf), Utf8NoBom) == "long-path-ok\n"
                && Win32FsInterop.GetFileInfo(longLeaf)?.FileSize == 13);

            var src = Path.Combine(dir, "src.bin");
            var lnk = Path.Combine(dir, "lnk.bin");
            var payload = Encoding.UTF8.GetBytes(new string('X', 4096));
            File.WriteAllBytes(src, payload);
            var linked = Win32FsInterop.CreateHardLink(lnk, src);
            var srcInfo = Win32FsInterop.GetFileInfo(src);
            var lnkInfo = Win32FsInterop.GetFileInfo(lnk);
            check("Win32FsInterop.CreateHardLink + GetFileInfo share inode and LinkCount=2",
                linked && srcInfo is not null && lnkInfo is not null
                && srcInfo.VolumeSerial == lnkInfo.VolumeSerial
                && srcInfo.FileIndex == lnkInfo.FileIndex
                && srcInfo.LinkCount == 2 && lnkInfo.LinkCount == 2);

            var usageDir = Path.Combine(dir, "usage");
            Directory.CreateDirectory(usageDir);
            var u1 = Path.Combine(usageDir, "a.bin");
            var u2 = Path.Combine(usageDir, "b.bin");
            var u3 = Path.Combine(usageDir, "c.bin");
            File.WriteAllBytes(u1, payload);
            Win32FsInterop.CreateHardLink(u2, u1);
            File.WriteAllBytes(u3, new byte[1024]);
            var stats = Win32FsInterop.MeasureTreeUsage(new[] { usageDir });
            check("Win32FsInterop.MeasureTreeUsage deduplicates unique physical bytes",
                stats.FileCount == 3
                && stats.LogicalBytes == 4096 * 2 + 1024
                && stats.UniqueBytes == 4096 + 1024
                && stats.HardlinkedFileCount == 2);

            var roFile = Path.Combine(dir, "readonly.txt");
            File.WriteAllText(roFile, "ro", Utf8NoBom);
            File.SetAttributes(roFile, FileAttributes.ReadOnly);
            Win32FsInterop.EnsureWritable(roFile);
            var roAttrsAfter = File.GetAttributes(roFile);
            File.Delete(roFile);
            check("Win32FsInterop.EnsureWritable clears ReadOnly and allows delete",
                (roAttrsAfter & FileAttributes.ReadOnly) == 0 && !File.Exists(roFile));

            var procs = Win32FsInterop.DetectRunningShadowBot(dir);
            check("Win32FsInterop.DetectRunningShadowBot excludes self PID and xbotdeployer*",
                procs.All(p => p.Pid != Environment.ProcessId
                    && !p.ExeName.StartsWith("xbotdeployer", StringComparison.OrdinalIgnoreCase)));
        }
        finally
        {
            DeleteTempDirSafe(dir);
        }
    }

    private static void TestGlobalHookManager(Action<string, bool> check, Func<string> newTempDir)
    {
        var syntheticShared = @"C:\TestUsers\Demo\AppData\Local\ShadowBot\shared_venv";
        var hookSrc = GlobalHookManager.BuildHookPythonSource(syntheticShared);
        var hookBytes = Utf8NoBom.GetBytes(hookSrc);
        check("GlobalHookManager hook LF-only, marker, and unconditional pywin32_system32 alignment",
            hookBytes.Length > 1000 && !hookSrc.Contains('\r')
            && hookSrc.Contains(EnvShareConstants.GlobalHookMarker, StringComparison.Ordinal)
            && hookSrc.Contains("if not any(_norm(p) == norm_shared for p in sys.path):", StringComparison.Ordinal)
            && hookSrc.Contains("    local_pywin32 = os.path.join", StringComparison.Ordinal));

        // Regression: pre-warmed bare base python.exe (xbot_interpreter.py) calls sys.path.insert()
        // without site.addsitedir(); the V1_2 deferred finder must attach shared_venv strictly between
        // local venv and base site-packages while leaving unrelated bare Python invocations clean.
        var realBasePy = EnvSharePaths.FindBasePythonTargets(EnvSharePaths.DetectAllVersionedInstallDirs())
            .Select(t => t.PythonExePath).FirstOrDefault(File.Exists);
        if (realBasePy is not null)
        {
            var simDir = newTempDir();
            try
            {
                var simSharedRoot = Path.Combine(simDir, "shared_venv");
                var pyTagOut = RunProcess(realBasePy, new[] { "-B", "-s", "-c", "import sys; print('py%d%d' % (sys.version_info[0], sys.version_info[1]))" }, "");
                var simTag = pyTagOut.StdOut.Trim();
                var simSharedSp = Path.Combine(simSharedRoot, simTag, "site-packages");
                var simPthExtra = Path.Combine(simSharedSp, "extra_pth_dir");
                var simAppDir = Path.Combine(simDir, "app");
                var simVenv = Path.Combine(simAppDir, "venv");
                var simLocalSp = Path.Combine(simVenv, "Lib", "site-packages");
                var simVenvNoPth = Path.Combine(simDir, "app2", "venv");
                var simLocalNoPthSp = Path.Combine(simVenvNoPth, "Lib", "site-packages");
                Directory.CreateDirectory(Path.Combine(simSharedSp, "_sim_dateutil"));
                Directory.CreateDirectory(Path.Combine(simSharedSp, "_sim_conflict"));
                Directory.CreateDirectory(simPthExtra);
                Directory.CreateDirectory(Path.Combine(simLocalSp, "_sim_conflict"));
                Directory.CreateDirectory(simLocalNoPthSp);
                File.WriteAllText(Path.Combine(simSharedSp, "_sim_dateutil", "__init__.py"), "VAL = 'from_shared'\n", Utf8NoBom);
                File.WriteAllText(Path.Combine(simSharedSp, "_sim_conflict", "__init__.py"), "VER = '1.0-shared'\n", Utf8NoBom);
                File.WriteAllText(Path.Combine(simSharedSp, "_sim_extra.pth"), "extra_pth_dir\n", Utf8NoBom);
                File.WriteAllText(Path.Combine(simLocalSp, "_sim_conflict", "__init__.py"), "VER = '2.0-local'\n", Utf8NoBom);
                File.WriteAllText(Path.Combine(simLocalSp, EnvShareConstants.PthFilename), GlobalHookManager.BuildAppPthContent(simSharedSp), Encoding.ASCII);
                File.WriteAllText(Path.Combine(simVenvNoPth, "pyvenv.cfg"), "home = C:\\fake\n", Utf8NoBom);
                var simHookPath = Path.Combine(simDir, "_test_hook.py");
                File.WriteAllText(simHookPath, GlobalHookManager.BuildHookPythonSource(simSharedRoot), Utf8NoBom);

                // Mode 1: pth-attached app venv injected into bare python.exe
                var simScript1 = string.Join("\n", new[]
                {
                    "import json, os, sys, runpy",
                    "base_sp_raw = os.path.join(sys.base_prefix, 'Lib', 'site-packages')",
                    "base_sp = os.path.normcase(os.path.abspath(base_sp_raw))",
                    "if all(os.path.normcase(os.path.abspath(p)) != base_sp for p in sys.path if p): sys.path.append(base_sp_raw)",
                    $"os.environ['SHADOWBOT_SHARED_ROOT'] = {GlobalHookManager.ToPythonAsciiJsonLiteral(simSharedRoot)}",
                    $"runpy.run_path({GlobalHookManager.ToPythonAsciiJsonLiteral(simHookPath)})",
                    "shared_sp = os.path.normcase(os.path.abspath(os.path.join(os.environ['SHADOWBOT_SHARED_ROOT'], 'py%d%d' % (sys.version_info[0], sys.version_info[1]), 'site-packages')))",
                    "before_clean = all(os.path.normcase(os.path.abspath(p)) != shared_sp for p in sys.path if p)",
                    $"local_sp_raw = {GlobalHookManager.ToPythonAsciiJsonLiteral(simLocalSp)}",
                    "local_sp = os.path.normcase(os.path.abspath(local_sp_raw))",
                    "idx = next(i for i, p in enumerate(sys.path) if p and os.path.normcase(os.path.abspath(p)) == base_sp)",
                    "sys.path.insert(idx, local_sp_raw)",
                    "import _sim_dateutil, _sim_conflict",
                    "norm = [os.path.normcase(os.path.abspath(p)) if p else '' for p in sys.path]",
                    "li, si, bi = norm.index(local_sp), norm.index(shared_sp), norm.index(base_sp)",
                    $"ei = norm.index(os.path.normcase(os.path.abspath({GlobalHookManager.ToPythonAsciiJsonLiteral(simPthExtra)})))",
                    "print(json.dumps({'before_clean': before_clean, 'order_ok': 0 <= li < si < ei < bi, 'dateutil': _sim_dateutil.VAL, 'conflict': _sim_conflict.VER}))",
                });
                var (rc1, out1, err1) = RunProcess(realBasePy, new[] { "-B", "-s", "-S", "-c", "import sys; exec(sys.stdin.read())" }, simScript1);
                var ok1 = false;
                if (rc1 == 0)
                {
                    using var d1 = JsonDocument.Parse(out1.Trim());
                    var r1 = d1.RootElement;
                    ok1 = r1.GetProperty("before_clean").GetBoolean()
                        && r1.GetProperty("order_ok").GetBoolean()
                        && r1.GetProperty("dateutil").GetString() == "from_shared"
                        && r1.GetProperty("conflict").GetString() == "2.0-local";
                }
                check($"GlobalHookManager V1_2 bare-engine deferred hook (pth app: clean before, order, dateutil, local override, .pth extra) [{err1.Trim()}]", ok1);

                // Mode 2: global-hook-only app (no zzz_shadowbot_shared.pth) under xbot_interpreter
                var simScript2 = string.Join("\n", new[]
                {
                    "import json, os, sys, runpy, types",
                    "base_sp_raw = os.path.join(sys.base_prefix, 'Lib', 'site-packages')",
                    "base_sp = os.path.normcase(os.path.abspath(base_sp_raw))",
                    "if all(os.path.normcase(os.path.abspath(p)) != base_sp for p in sys.path if p): sys.path.append(base_sp_raw)",
                    $"os.environ['SHADOWBOT_SHARED_ROOT'] = {GlobalHookManager.ToPythonAsciiJsonLiteral(simSharedRoot)}",
                    $"runpy.run_path({GlobalHookManager.ToPythonAsciiJsonLiteral(simHookPath)})",
                    "sys.modules['xbot_interpreter'] = types.ModuleType('xbot_interpreter')",
                    $"local_sp_raw = {GlobalHookManager.ToPythonAsciiJsonLiteral(simLocalNoPthSp)}",
                    "idx = next(i for i, p in enumerate(sys.path) if p and os.path.normcase(os.path.abspath(p)) == base_sp)",
                    "sys.path.insert(idx, local_sp_raw)",
                    "import _sim_dateutil",
                    "print(json.dumps({'dateutil': _sim_dateutil.VAL}))",
                });
                var (rc2, out2, err2) = RunProcess(realBasePy, new[] { "-B", "-s", "-S", "-c", "import sys; exec(sys.stdin.read())" }, simScript2);
                var ok2 = false;
                if (rc2 == 0)
                {
                    using var d2 = JsonDocument.Parse(out2.Trim());
                    ok2 = d2.RootElement.GetProperty("dateutil").GetString() == "from_shared";
                }
                check($"GlobalHookManager V1_2 bare-engine deferred hook (global-hook-only app under xbot_interpreter) [{err2.Trim()}]", ok2);
            }
            finally
            {
                DeleteTempDirSafe(simDir);
            }
        }

        var pthBytes = Encoding.ASCII.GetBytes(EnvShareConstants.GlobalHookPthContent);
        var pthSha = Convert.ToHexStringLower(SHA256.HashData(pthBytes));
        check("GlobalHookManager .pth exact length 30 B and SHA-256 parity",
            pthBytes.Length == 30 && pthSha == ExpectedHookPthSha256);

        // Dynamically locate any installed ShadowBot Python for optional AST/eval round-trip (portable across machines)
        var anyPyExe = EnvSharePaths.FindBasePythonTargets(EnvSharePaths.DetectAllVersionedInstallDirs())
            .Select(t => t.PythonExePath).FirstOrDefault(File.Exists);

        var specialPool = @"C:\测试 路径\it's ""quoted""\py37\site-packages";
        var appPth = GlobalHookManager.BuildAppPthContent(specialPool);
        var appPthBytes = Utf8NoBom.GetBytes(appPth);
        var pyRoundTripOk = anyPyExe is null;
        if (anyPyExe is not null)
        {
            var script = "import ast, sys; p = sys.stdin.read(); ast.parse(p); "
                + "got = eval(p.strip().split('site.addsitedir(', 1)[1].rstrip(')')); "
                + "sys.stdout.buffer.write(got.encode('utf-8'))";
            var (rc, pyOut, _) = RunProcess(anyPyExe, new[] { "-B", "-c", script }, appPth);
            var (rcHook, _, _) = RunProcess(anyPyExe, new[] { "-B", "-c", "import ast, sys; ast.parse(sys.stdin.read())" }, hookSrc);
            pyRoundTripOk = rc == 0 && pyOut == Path.GetFullPath(specialPool) && rcHook == 0;
        }
        check("GlobalHookManager.BuildAppPthContent pure ASCII + valid Python syntax (CJK/spaces/quotes)",
            appPth.EndsWith('\n') && !appPth.Contains('\r')
            && appPthBytes.All(b => b < 128)
            && pyRoundTripOk);

        var astralPool = @"C:\测试\𠀀_😀\py37\site-packages";
        var astralPth = GlobalHookManager.BuildAppPthContent(astralPool);
        var astralBytes = Utf8NoBom.GetBytes(astralPth);
        var astralRoundTripOk = anyPyExe is null;
        if (anyPyExe is not null)
        {
            var astralScript = "import ast, sys; p = sys.stdin.read(); ast.parse(p); "
                + "got = eval(p.strip().split('site.addsitedir(', 1)[1].rstrip(')')); "
                + "sys.stdout.buffer.write(got.encode('utf-8'))";
            var (rcA, outA, _) = RunProcess(anyPyExe, new[] { "-B", "-c", astralScript }, astralPth);
            astralRoundTripOk = rcA == 0 && outA == Path.GetFullPath(astralPool);
        }
        check("GlobalHookManager.BuildAppPthContent non-BMP (U+20000/U+1F600) emits \\Uxxxxxxxx",
            astralBytes.All(b => b < 128)
            && astralPth.Contains(@"\U00020000", StringComparison.Ordinal)
            && astralPth.Contains(@"\U0001f600", StringComparison.Ordinal)
            && !astralPth.Contains(@"\ud8", StringComparison.OrdinalIgnoreCase)
            && astralRoundTripOk);

        check("App.ShouldAppendQuietSyncLog suppresses log on quiet running-skip and dry-run",
            App.ShouldAppendQuietSyncLog(quiet: true, dryRun: false, skippedBecauseRunning: false)
            && !App.ShouldAppendQuietSyncLog(quiet: true, dryRun: false, skippedBecauseRunning: true)
            && !App.ShouldAppendQuietSyncLog(quiet: true, dryRun: true, skippedBecauseRunning: false)
            && !App.ShouldAppendQuietSyncLog(quiet: false, dryRun: false, skippedBecauseRunning: false));

        var sandbox = newTempDir();
        try
        {
            var rootDir = Path.Combine(sandbox, "sb_root");
            var instParent = Path.Combine(sandbox, "ProgramFilesShadowBot");
            CreateFakeInstallVersion(Path.Combine(instParent, "shadowbot-6.4.14"));

            // DryRun must NOT falsely mark uninstalled tags as ActiveTags
            var dryRes = GlobalHookManager.Install(rootDir, instParent, dryRun: true);
            check("GlobalHookManager.Install(dryRun=true) does not report uninstalled tags as ActiveTags",
                dryRes.Success && dryRes.WrittenOrRemoved == 2 && dryRes.ActiveTags.Count == 0);

            var res1 = GlobalHookManager.Install(rootDir, instParent);
            var st1 = GlobalHookManager.Inspect(rootDir, instParent);
            check("GlobalHookManager sandbox Install -> Inspect (2/2 Installed & UpToDate)",
                res1.Success && res1.TotalTargets == 2 && res1.WrittenOrRemoved == 2
                && st1.TotalTargets == 2 && st1.InstalledCount == 2 && st1.UpToDateCount == 2);

            // Simulate ShadowBot upgrade introducing a newer version dir without hooks.
            CreateFakeInstallVersion(Path.Combine(instParent, "shadowbot-6.5.0"));
            var stUpgrade = GlobalHookManager.Inspect(rootDir, instParent);
            check("GlobalHookManager detects upgraded version dir needing hook reinstall",
                stUpgrade.TotalTargets == 4 && stUpgrade.InstalledCount == 2 && stUpgrade.UpToDateCount == 2);

            var res2 = GlobalHookManager.Install(rootDir, instParent);
            var st2 = GlobalHookManager.Inspect(rootDir, instParent);
            check("GlobalHookManager reinstalls hooks across upgraded version dir (4/4)",
                res2.Success && res2.WrittenOrRemoved == 2 && res2.AlreadyOk == 2
                && st2.InstalledCount == 4 && st2.UpToDateCount == 4);

            var un = GlobalHookManager.Uninstall(instParent);
            var stAfter = GlobalHookManager.Inspect(rootDir, instParent);
            check("GlobalHookManager sandbox Uninstall removes all hooks (0/4)",
                un.Success && un.WrittenOrRemoved == 4
                && stAfter.InstalledCount == 0 && stAfter.UpToDateCount == 0);

            // Verify RunElevatedCore handles UAC cancel (1223), null process, generic error, non-zero exit, and success + quoting.
            ProcessStartInfo? capturedPsi = null;
            var cancelRes = GlobalHookManager.RunElevatedCore(
                uninstall: false,
                rootDir: rootDir + "\\",
                explicitInstallDir: instParent,
                startAndWaitExitCode: psi => { capturedPsi = psi; throw new Win32Exception(1223); });
            check("GlobalHookManager.RunElevatedCore handles UAC Win32Exception(1223) cancellation",
                !cancelRes.Success && cancelRes.PermissionDenied
                && cancelRes.Errors.Any(e => e.Contains("取消", StringComparison.Ordinal) && e.Contains("UAC", StringComparison.Ordinal))
                && capturedPsi is not null && capturedPsi.UseShellExecute && capturedPsi.Verb == "runas"
                && capturedPsi.Arguments.Contains("--install-hook", StringComparison.Ordinal));

            var nullRes = GlobalHookManager.RunElevatedCore(
                uninstall: true, rootDir: rootDir, explicitInstallDir: instParent, startAndWaitExitCode: _ => null);
            check("GlobalHookManager.RunElevatedCore handles null started process",
                !nullRes.Success && nullRes.PermissionDenied && nullRes.Errors.Any(e => e.Contains("启动失败", StringComparison.Ordinal)));

            var errRes = GlobalHookManager.RunElevatedCore(
                uninstall: false, rootDir: rootDir, explicitInstallDir: instParent, startAndWaitExitCode: _ => 2);
            check("GlobalHookManager.RunElevatedCore reports non-zero elevated exit code",
                !errRes.Success && !errRes.PermissionDenied && errRes.Errors.Any(e => e.Contains("退出码: 2", StringComparison.Ordinal)));

            var exRes = GlobalHookManager.RunElevatedCore(
                uninstall: false, rootDir: rootDir, explicitInstallDir: instParent, startAndWaitExitCode: _ => throw new InvalidOperationException("boom"));
            check("GlobalHookManager.RunElevatedCore handles unexpected elevation exception",
                !exRes.Success && !exRes.PermissionDenied && exRes.Errors.Any(e => e.Contains("boom", StringComparison.Ordinal)));

            var spaceRoot = Path.Combine(sandbox, "root with space") + Path.DirectorySeparatorChar;
            ProcessStartInfo? okPsi = null;
            var okRes = GlobalHookManager.RunElevatedCore(
                uninstall: true,
                rootDir: spaceRoot,
                explicitInstallDir: instParent,
                startAndWaitExitCode: psi => { okPsi = psi; return 0; });
            check("GlobalHookManager.RunElevatedCore success path and trailing-backslash space quoting",
                okRes.Success && !okRes.PermissionDenied && okRes.Errors.Count == 0
                && okPsi is not null && okPsi.Arguments.Contains("--uninstall-hook", StringComparison.Ordinal)
                && okPsi.Arguments.Contains($"\"{Path.GetFullPath(spaceRoot)}\\\"", StringComparison.Ordinal));

            // P0: even when rootDir is null, RunElevatedCore MUST pass explicit --root so cross-account UAC writes caller's root
            ProcessStartInfo? nullRootPsi = null;
            _ = GlobalHookManager.RunElevatedCore(uninstall: false, rootDir: null, explicitInstallDir: instParent, startAndWaitExitCode: psi => { nullRootPsi = psi; return 0; });
            var expectedDefaultRoot = EnvSharePaths.ResolveRootDir(null);
            check("GlobalHookManager.RunElevatedCore always passes explicit --root when rootDir is null (cross-account UAC fix)",
                nullRootPsi is not null
                && nullRootPsi.Arguments.Contains("--root ", StringComparison.Ordinal)
                && nullRootPsi.Arguments.Contains(expectedDefaultRoot, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            DeleteTempDirSafe(sandbox);
        }
    }

    private static void TestSharedPoolEngineSandbox(Action<string, bool> check, Func<string> newTempDir)
    {
        var sandbox = newTempDir();
        try
        {
            var rootDir = Path.Combine(sandbox, "ShadowBot");
            var instParent = Path.Combine(sandbox, "ProgramFilesShadowBot");
            var verDir = Path.Combine(instParent, "shadowbot-6.4.14");
            CreateFakeInstallVersion(verDir);
            var py37Home = Path.Combine(verDir, "python");

            var uuid1 = "11111111-1111-4111-8111-111111111111";
            var uuid2 = "22222222-2222-4222-8222-222222222222";
            var uuid3 = "33333333-3333-4333-8333-333333333333";
            var sharedData = Encoding.UTF8.GetBytes(new string('S', 256));
            var midA = new byte[24576];
            var midB = new byte[24576];
            Array.Fill(midA, (byte)0x41);
            Array.Fill(midB, (byte)0x41);
            midB[12288] = 0x42; // Same size + identical first/last 8 KB, different middle byte!

            var sp1 = CreateSandboxApp(rootDir, "10001", uuid1, "AppOne", py37Home, "activity_mv==1.0\n");
            var sp2 = CreateSandboxApp(rootDir, "10001", uuid2, "AppTwo", py37Home, "activity_mv==2.0\n");
            var sp3 = CreateSandboxApp(rootDir, "10001", uuid3, "AppThree", py37Home, "");

            // Protected package (pip) must remain local.
            CreateFakePackage(sp1, "pip", "23.0.1", "pip", "print('pip')\n", null);
            CreateFakePackage(sp2, "pip", "23.0.1", "pip", "print('pip')\n", null);

            // Version conflict: pkgconflict 1.0 in apps 1 & 2 (majority), 2.0 in app 3 (minority).
            CreateFakePackage(sp1, "pkgconflict", "1.0.0", "pkgconflict", "VER = '1.0.0'\n", null);
            CreateFakePackage(sp2, "pkgconflict", "1.0.0", "pkgconflict", "VER = '1.0.0'\n", null);
            CreateFakePackage(sp3, "pkgconflict", "2.0.0", "pkgconflict", "VER = '2.0.0'\n", null);

            // RFC 4180 quoted RECORD entry containing comma, spaces, and CJK.
            CreateFakePackage(sp1, "pkgquote", "1.0.0", "pkgquote", "Q = 1\n", "a,b 中文.txt");
            CreateFakePackage(sp2, "pkgquote", "1.0.0", "pkgquote", "Q = 1\n", "a,b 中文.txt");

            // Extension files for hardlink dedup, skip rules, and SHA-256 middle-byte separation.
            foreach (var (u, midBytes, mvVer) in new[] { (uuid1, midA, "1.0"), (uuid2, midB, "2.0"), (uuid3, midA, "1.0") })
            {
                var extShared = Path.Combine(rootDir, "users", "10001", "apps", u, "xbot_extensions", "activity_shared");
                Directory.CreateDirectory(extShared);
                File.WriteAllBytes(Path.Combine(extShared, "common.bin"), sharedData);
                File.WriteAllBytes(Path.Combine(extShared, "middle_diff.bin"), midBytes);
                File.WriteAllText(Path.Combine(extShared, "requirements.txt"), "foo==1.0\n", Utf8NoBom);
                File.WriteAllText(Path.Combine(extShared, "run.log"), "same-log-content\n", Utf8NoBom);
                File.WriteAllText(Path.Combine(extShared, "state.db"), "same-db-content\n", Utf8NoBom);
                File.WriteAllText(Path.Combine(extShared, "data.sqlite"), "same-sqlite-content\n", Utf8NoBom);
                File.WriteAllText(Path.Combine(extShared, "app.lock"), "same-lock-content\n", Utf8NoBom);
                var mvDir = Path.Combine(rootDir, "users", "10001", "apps", u, "xbot_extensions", "activity_mv", mvVer);
                Directory.CreateDirectory(mvDir);
                File.WriteAllText(Path.Combine(mvDir, "ver.txt"), mvVer, Utf8NoBom);
            }

            // Cache: activity_mv has 0.5 (unref old -> delete), 1.0 (active ref -> keep), 2.0 (active/latest -> keep).
            var actMvDir = Path.Combine(rootDir, "cache", "activities", "activity_mv");
            Directory.CreateDirectory(actMvDir);
            File.WriteAllBytes(Path.Combine(actMvDir, "0.5.zip"), new byte[100]);
            File.WriteAllBytes(Path.Combine(actMvDir, "1.0.zip"), new byte[100]);
            File.WriteAllBytes(Path.Combine(actMvDir, "2.0.zip"), new byte[100]);
            var actUnrefDir = Path.Combine(rootDir, "cache", "activities", "activity_unref");
            Directory.CreateDirectory(actUnrefDir);
            File.WriteAllBytes(Path.Combine(actUnrefDir, "1.0.zip"), new byte[100]);
            File.WriteAllBytes(Path.Combine(actUnrefDir, "2.0.zip"), new byte[100]);
            var pkgCacheDir = Path.Combine(rootDir, "cache", "packages");
            Directory.CreateDirectory(pkgCacheDir);
            File.WriteAllBytes(Path.Combine(pkgCacheDir, "dummy-1.0.whl"), new byte[200]);

            // Seed a stale manifest entry pointing at a nonexistent app directory.
            Directory.CreateDirectory(EnvSharePaths.GetSharedRoot(rootDir));
            var staleManifest = new StateManifest
            {
                SchemaVersion = 1,
                UpdatedAt = EnvShareFormat.NowIso(),
                Apps = new Dictionary<string, ManifestAppEntry>
                {
                    ["10001/deleted-uuid:venv"] = new ManifestAppEntry
                    {
                        UserId = "10001",
                        AppUuid = "deleted-uuid",
                        AppName = "DeletedApp",
                        VenvName = "venv",
                        VenvPath = Path.Combine(rootDir, "users", "10001", "apps", "deleted-uuid", "venv"),
                        SitePackages = Path.Combine(rootDir, "users", "10001", "apps", "deleted-uuid", "venv", "Lib", "site-packages"),
                        PyTag = "py37",
                        PthFile = Path.Combine(rootDir, "users", "10001", "apps", "deleted-uuid", "venv", "Lib", "site-packages", EnvShareConstants.PthFilename),
                        MigratedPackages = new List<ManifestMigratedPackage>(),
                    }
                }
            };
            SharedPoolEngine.SaveManifest(rootDir, staleManifest);

            // 1. Scan
            var scan = SharedPoolEngine.ScanAsync(rootDir, instParent).GetAwaiter().GetResult();
            check("SharedPoolEngine.ScanAsync discovers 3 apps, 1 conflict, 1 stale manifest entry",
                scan.Apps.Count == 3
                && scan.StaleManifestAppCount == 1
                && scan.VersionConflicts.TryGetValue("py37", out var py37C) && py37C.ContainsKey("pkgconflict")
                && scan.ActivityCache.PruneCount == 2
                && scan.PackageCache.TotalFiles == 1);

            // 2. DryRun MUST make zero filesystem mutations.
            var beforeSnap = SnapshotTree(sandbox);
            var dryRes = SharedPoolEngine.ApplyAsync(new EnvShareApplyOptions(
                RootDir: rootDir, InstallDir: instParent, DryRun: true, Force: true)).GetAwaiter().GetResult();
            var afterDrySnap = SnapshotTree(sandbox);
            check("SharedPoolEngine.ApplyAsync DryRun makes zero filesystem mutations",
                dryRes.ExitCode == 0 && dryRes.DryRun
                && SnapshotsEqual(beforeSnap, afterDrySnap));

            // 3. Apply
            var applyRes = SharedPoolEngine.ApplyAsync(new EnvShareApplyOptions(
                RootDir: rootDir, InstallDir: instParent, Force: true)).GetAwaiter().GetResult();
            var poolSp = Path.Combine(EnvSharePaths.GetSharedRoot(rootDir), "py37", "site-packages");
            var pth1 = Path.Combine(sp1, EnvShareConstants.PthFilename);
            var pth1Bytes = File.Exists(pth1) ? File.ReadAllBytes(pth1) : Array.Empty<byte>();
            check("SharedPoolEngine.ApplyAsync pools majority, keeps minority local, keeps pip local, writes ASCII LF .pth",
                applyRes.ExitCode == 0
                && applyRes.Errors.Count == 0
                && Directory.Exists(Path.Combine(poolSp, "pkgconflict"))
                && !Directory.Exists(Path.Combine(sp1, "pkgconflict"))
                && !Directory.Exists(Path.Combine(sp2, "pkgconflict"))
                && Directory.Exists(Path.Combine(sp3, "pkgconflict"))
                && Directory.Exists(Path.Combine(sp1, "pip"))
                && Directory.Exists(Path.Combine(poolSp, "pkgquote"))
                && File.Exists(Path.Combine(poolSp, "pkgquote", "a,b 中文.txt"))
                && !File.Exists(Path.Combine(sp1, "pkgquote", "a,b 中文.txt"))
                && pth1Bytes.Length > 0 && pth1Bytes.All(b => b < 128) && pth1Bytes[^1] == (byte)'\n' && !pth1Bytes.Contains((byte)'\r'));

            // Check hardlinks, skip rules, and SHA-256 middle-byte separation.
            string ExtFile(string u, string name) => Path.Combine(rootDir, "users", "10001", "apps", u, "xbot_extensions", "activity_shared", name);
            var c1 = Win32FsInterop.GetFileInfo(ExtFile(uuid1, "common.bin"))!;
            var c2 = Win32FsInterop.GetFileInfo(ExtFile(uuid2, "common.bin"))!;
            var c3 = Win32FsInterop.GetFileInfo(ExtFile(uuid3, "common.bin"))!;
            var m1 = Win32FsInterop.GetFileInfo(ExtFile(uuid1, "middle_diff.bin"))!;
            var m2 = Win32FsInterop.GetFileInfo(ExtFile(uuid2, "middle_diff.bin"))!;
            var m3 = Win32FsInterop.GetFileInfo(ExtFile(uuid3, "middle_diff.bin"))!;
            var skipFilesAllUnlinked = new[] { "requirements.txt", "run.log", "state.db", "data.sqlite", "app.lock" }
                .All(n => Win32FsInterop.GetFileInfo(ExtFile(uuid1, n))?.LinkCount == 1
                       && Win32FsInterop.GetFileInfo(ExtFile(uuid2, n))?.LinkCount == 1);
            check("SharedPoolEngine hardlinks identical files, honors skip rules, separates same-size diff-middle SHA-256",
                c1.FileIndex == c2.FileIndex && c2.FileIndex == c3.FileIndex && c1.LinkCount == 3
                && m1.FileIndex == m3.FileIndex && m1.LinkCount == 2
                && m2.FileIndex != m1.FileIndex && m2.LinkCount == 1
                && skipFilesAllUnlinked);

            // Check multi-version xbot_extensions coexistence & cache active-ref retention.
            check("SharedPoolEngine keeps multi-version extensions & active-ref zips, prunes unref zips & pkg cache",
                File.Exists(Path.Combine(rootDir, "users", "10001", "apps", uuid1, "xbot_extensions", "activity_mv", "1.0", "ver.txt"))
                && File.Exists(Path.Combine(rootDir, "users", "10001", "apps", uuid2, "xbot_extensions", "activity_mv", "2.0", "ver.txt"))
                && !File.Exists(Path.Combine(actMvDir, "0.5.zip"))
                && File.Exists(Path.Combine(actMvDir, "1.0.zip"))
                && File.Exists(Path.Combine(actMvDir, "2.0.zip"))
                && !File.Exists(Path.Combine(actUnrefDir, "1.0.zip"))
                && File.Exists(Path.Combine(actUnrefDir, "2.0.zip"))
                && !File.Exists(Path.Combine(pkgCacheDir, "dummy-1.0.whl")));

            // 4. CleanCache second run is idempotent.
            var cc2 = SharedPoolEngine.CleanCacheAsync(new CacheCleanOptions(RootDir: rootDir, Force: true)).GetAwaiter().GetResult();
            check("SharedPoolEngine.CleanCacheAsync second run is idempotent (0 deleted)",
                cc2.ExitCode == 0 && cc2.ActivitiesDeleted == 0 && cc2.PackagesDeleted == 0);

            // 5. Rollback single app (uuid1): restores uuid1 packages, leaves uuid2 attached.
            var rb1 = SharedPoolEngine.RollbackAsync(new RollbackOptions(
                RootDir: rootDir, InstallDir: instParent, AppUuidPrefix: uuid1, Force: true)).GetAwaiter().GetResult();
            check("SharedPoolEngine.RollbackAsync single app restores app1 while keeping app2 shared",
                rb1.ExitCode == 0 && rb1.Errors.Count == 0
                && !File.Exists(pth1)
                && Directory.Exists(Path.Combine(sp1, "pkgconflict"))
                && File.Exists(Path.Combine(sp1, "pkgquote", "a,b 中文.txt"))
                && File.Exists(Path.Combine(sp2, EnvShareConstants.PthFilename)));

            // 6. Rollback all + BreakHardlinks + RemoveHook (stale entry must not crash).
            var rbAll = SharedPoolEngine.RollbackAsync(new RollbackOptions(
                RootDir: rootDir, InstallDir: instParent, All: true, BreakHardlinks: true, RemoveHook: true, Force: true)).GetAwaiter().GetResult();
            var hooksAfter = GlobalHookManager.Inspect(rootDir, instParent);
            var c1After = Win32FsInterop.GetFileInfo(ExtFile(uuid1, "common.bin"))!;
            var c2After = Win32FsInterop.GetFileInfo(ExtFile(uuid2, "common.bin"))!;
            var c3After = Win32FsInterop.GetFileInfo(ExtFile(uuid3, "common.bin"))!;
            check("SharedPoolEngine.RollbackAsync All + BreakHardlinks + RemoveHook tolerates stale entry",
                rbAll.ExitCode == 0 && rbAll.Errors.Count == 0
                && !File.Exists(Path.Combine(sp2, EnvShareConstants.PthFilename))
                && Directory.Exists(Path.Combine(sp2, "pkgconflict"))
                && File.Exists(Path.Combine(sp2, "pkgquote", "a,b 中文.txt"))
                && c1After.LinkCount == 1 && c2After.LinkCount == 1 && c3After.LinkCount == 1
                && c1After.FileIndex != c2After.FileIndex
                && hooksAfter.InstalledCount == 0
                && !Directory.Exists(EnvSharePaths.GetSharedRoot(rootDir)));
        }
        finally
        {
            DeleteTempDirSafe(sandbox);
        }
    }

    private static void TestCorruptManifestBackup(Action<string, bool> check, Func<string> newTempDir)
    {
        var sandbox = newTempDir();
        try
        {
            var sharedRoot = EnvSharePaths.GetSharedRoot(sandbox);
            Directory.CreateDirectory(sharedRoot);
            var manifestPath = EnvSharePaths.GetManifestPath(sandbox);
            var corruptBytes = Utf8NoBom.GetBytes("{invalid-json\n中文损坏数据");
            File.WriteAllBytes(manifestPath, corruptBytes);

            var loaded = SharedPoolEngine.LoadManifest(sandbox);
            var bakFiles = Directory.GetFiles(sharedRoot, "state_manifest.json.corrupt.*.bak");
            var bakOk = bakFiles.Length == 1
                && Regex.IsMatch(Path.GetFileName(bakFiles[0]), @"^state_manifest\.json\.corrupt\.\d{14}\.bak$")
                && File.ReadAllBytes(bakFiles[0]).SequenceEqual(corruptBytes);

            check("SharedPoolEngine.LoadManifest backs up corrupt JSON with original bytes intact",
                loaded.SchemaVersion == 1 && loaded.Pools.Count == 0 && loaded.Apps.Count == 0 && bakOk);
        }
        finally
        {
            DeleteTempDirSafe(sandbox);
        }
    }

    private static void TestManifestRoundTripPortable(Action<string, bool> check, Func<string> newTempDir)
    {
        var sandbox = newTempDir();
        try
        {
            var sharedRoot = EnvSharePaths.GetSharedRoot(sandbox);
            Directory.CreateDirectory(sharedRoot);
            var manifestPath = EnvSharePaths.GetManifestPath(sandbox);
            var rawJson = """
                {
                  "schema_version": 1,
                  "updated_at": "2026-12-25T10:00:00",
                  "extra_compat_flag": "keep-me",
                  "pools": {
                    "py37": {
                      "site_packages": "C:\\Fake\\shared_venv\\py37\\site-packages",
                      "packages": {
                        "demo-pkg": { "name": "demo-pkg", "version": "1.2.3", "dist_info": "demo_pkg-1.2.3.dist-info" }
                      }
                    }
                  },
                  "apps": {
                    "u1/app1/venv": {
                      "user_id": "u1",
                      "app_uuid": "app1",
                      "app_name": "测试应用",
                      "venv_name": "venv",
                      "venv_path": "C:\\Fake\\venv",
                      "site_packages": "C:\\Fake\\venv\\Lib\\site-packages",
                      "py_tag": "py37",
                      "pth_file": "C:\\Fake\\venv\\Lib\\site-packages\\zzz_shadowbot_shared.pth",
                      "migrated_packages": [
                        { "norm_name": "demo-pkg", "name": "demo-pkg", "version": "1.2.3", "dist_info": "demo_pkg-1.2.3.dist-info" }
                      ]
                    }
                  }
                }
                """;
            File.WriteAllText(manifestPath, rawJson, Utf8NoBom);
            var loaded = SharedPoolEngine.LoadManifest(sandbox);
            SharedPoolEngine.SaveManifest(sandbox, loaded);
            var reloaded = SharedPoolEngine.LoadManifest(sandbox);
            check("Portable state_manifest.json lossless round-trip preserves schema=1, pools, apps, and ExtensionData",
                reloaded.SchemaVersion == 1
                && reloaded.Pools.TryGetValue("py37", out var pool) && pool.Packages.Count == 1
                && reloaded.Apps.Count == 1 && reloaded.Apps["u1/app1/venv"].AppName == "测试应用"
                && reloaded.ExtensionData is not null && reloaded.ExtensionData.ContainsKey("extra_compat_flag"));
        }
        finally
        {
            DeleteTempDirSafe(sandbox);
        }
    }

    private static void TestMaintenanceScheduler(Action<string, bool> check)
    {
        var exe = @"C:\Tools\Xbot & Test\XbotDeployer.exe";
        var user = @"DOMAIN\User<Test>";
        var logonXml = MaintenanceScheduler.BuildTaskXml(
            new MaintenanceTaskOptions(MaintenanceScheduleKind.OnLogon, "PT30S", "03:00", @"C:\Data\Shadow & Bot"),
            exe,
            user);
        var logonDoc = XDocument.Parse(logonXml);
        var ns = logonDoc.Root!.Name.Namespace;
        var lt = logonDoc.Root.Element(ns + "Triggers")?.Element(ns + "LogonTrigger");
        var exec = logonDoc.Root.Element(ns + "Actions")?.Element(ns + "Exec");
        var settings = logonDoc.Root.Element(ns + "Settings");
        check("MaintenanceScheduler.BuildTaskXml OnLogon PT30S, battery-safe (false/false), InteractiveToken, XML escaping",
            lt is not null
            && lt.Element(ns + "Delay")?.Value == "PT30S"
            && settings?.Element(ns + "DisallowStartIfOnBatteries")?.Value == "false"
            && settings?.Element(ns + "StopIfGoingOnBatteries")?.Value == "false"
            && logonDoc.Root.Element(ns + "Principals")?.Element(ns + "Principal")?.Element(ns + "LogonType")?.Value == "InteractiveToken"
            && settings?.Element(ns + "MultipleInstancesPolicy")?.Value == "IgnoreNew"
            && exec?.Element(ns + "Arguments")?.Value.Contains("--env-share-apply --quiet", StringComparison.Ordinal) == true
            && exec?.Element(ns + "Arguments")?.Value.Contains("Shadow & Bot", StringComparison.Ordinal) == true
            && logonDoc.Root.Element(ns + "Principals")?.Element(ns + "Principal")?.Element(ns + "UserId")?.Value == user);

        var dailyXml = MaintenanceScheduler.BuildTaskXml(
            new MaintenanceTaskOptions(MaintenanceScheduleKind.Daily, "PT30S", "03:00"), exe, @"PC\User");
        var dailyDoc = XDocument.Parse(dailyXml);
        var dns = dailyDoc.Root!.Name.Namespace;
        var cal = dailyDoc.Root.Element(dns + "Triggers")?.Element(dns + "CalendarTrigger");
        var rootDriveXml = MaintenanceScheduler.BuildTaskXml(
            new MaintenanceTaskOptions(MaintenanceScheduleKind.OnLogon, "PT30S", "03:00", @"D:\"), exe, @"PC\User");
        var rootDriveArgs = XDocument.Parse(rootDriveXml).Root!;
        var rns1 = rootDriveArgs.Name.Namespace;
        var args1 = rootDriveArgs.Element(rns1 + "Actions")?.Element(rns1 + "Exec")?.Element(rns1 + "Arguments")?.Value;
        var rootSpXml = MaintenanceScheduler.BuildTaskXml(
            new MaintenanceTaskOptions(MaintenanceScheduleKind.OnLogon, "PT30S", "03:00", @"D:\My Data\"), exe, @"PC\User");
        var rootSpArgs = XDocument.Parse(rootSpXml).Root!;
        var rns2 = rootSpArgs.Name.Namespace;
        var args2 = rootSpArgs.Element(rns2 + "Actions")?.Element(rns2 + "Exec")?.Element(rns2 + "Arguments")?.Value;
        check("MaintenanceScheduler.BuildTaskXml trailing-backslash RootDir quoting (D:\\ and D:\\My Data\\)",
            args1 == "--env-share-apply --quiet --root D:\\"
            && args2 == "--env-share-apply --quiet --root \"D:\\My Data\\\\\"");

        check("MaintenanceScheduler.BuildTaskXml Daily 03:00 CalendarTrigger",
            cal is not null
            && cal.Element(dns + "StartBoundary")?.Value.EndsWith("T03:00:00", StringComparison.Ordinal) == true
            && cal.Element(dns + "ScheduleByDay")?.Element(dns + "DaysInterval")?.Value == "1");

        var customXml = MaintenanceScheduler.BuildTaskXml(
            new MaintenanceTaskOptions(MaintenanceScheduleKind.Weekly, "PT0S", "9:5", WeeklyDay: DayOfWeek.Wednesday), exe, @"PC\User");
        var customDoc = XDocument.Parse(customXml);
        var cns = customDoc.Root!.Name.Namespace;
        var customCal = customDoc.Root.Element(cns + "Triggers")?.Element(cns + "CalendarTrigger");
        var immediateLogonXml = MaintenanceScheduler.BuildTaskXml(
            new MaintenanceTaskOptions(MaintenanceScheduleKind.OnLogon, "PT0S", "03:00"), exe, @"PC\User");
        var immDoc = XDocument.Parse(immediateLogonXml);
        var ins = immDoc.Root!.Name.Namespace;
        var immLt = immDoc.Root.Element(ins + "Triggers")?.Element(ins + "LogonTrigger");
        var invalidDelayXml = MaintenanceScheduler.BuildTaskXml(
            new MaintenanceTaskOptions(MaintenanceScheduleKind.OnLogon, "not-valid-xml-delay", "03:00"), exe, @"PC\User");
        var invLt = XDocument.Parse(invalidDelayXml).Root!.Element(ins + "Triggers")?.Element(ins + "LogonTrigger");
        check("MaintenanceScheduler WeeklyDay=Wednesday, immediate PT0S omits Delay, and invalid Delay sanitized",
            customCal is not null
            && customCal.Element(cns + "StartBoundary")?.Value.EndsWith("T09:05:00", StringComparison.Ordinal) == true
            && customCal.Element(cns + "ScheduleByWeek")?.Element(cns + "DaysOfWeek")?.Element(cns + "Wednesday") is not null
            && immLt is not null && immLt.Element(ins + "Delay") is null
            && invLt?.Element(ins + "Delay")?.Value == EnvShareConstants.DefaultLogonDelay);

        check("MaintenanceScheduler delay/time helpers parse and format accurately",
            MaintenanceScheduler.FormatIsoDelay(0) == "PT0S"
            && MaintenanceScheduler.FormatIsoDelay(30) == "PT30S"
            && MaintenanceScheduler.FormatIsoDelay(60) == "PT1M"
            && MaintenanceScheduler.FormatIsoDelay(90) == "PT1M30S"
            && MaintenanceScheduler.FormatIsoDelay(3600) == "PT1H"
            && MaintenanceScheduler.FormatDelayDisplay("PT0S") == "立即"
            && MaintenanceScheduler.FormatDelayDisplay("PT30S") == "30 秒"
            && MaintenanceScheduler.FormatDelayDisplay("PT2M") == "2 分钟"
            && MaintenanceScheduler.TryParseDelaySeconds("PT1M30S", out var d90) && d90 == 90
            && !MaintenanceScheduler.TryParseDelaySeconds("invalid", out _)
            && !MaintenanceScheduler.TryParseDelaySeconds("-PT5S", out _)
            && MaintenanceScheduler.TryNormalizeTimeOfDay("8:5", out var t85) && t85 == "08:05"
            && MaintenanceScheduler.TryNormalizeTimeOfDay("23:59", out var t23) && t23 == "23:59"
            && !MaintenanceScheduler.TryNormalizeTimeOfDay("24:00", out _)
            && !MaintenanceScheduler.TryNormalizeTimeOfDay("12:60", out _));

        // Mocked scheduler InstallCore -> QueryStatusCore (including PowerShell Export-ScheduledTask fallback) -> UninstallCore (zero host OS mutation!)
        string? storedXml = null;
        var badDelayRes = MaintenanceScheduler.InstallCore(
            new MaintenanceTaskOptions(MaintenanceScheduleKind.OnLogon, "INVALID_DELAY"),
            (_, _, _) => new MaintenanceScheduler.RawProcessResult(0, Array.Empty<byte>(), Array.Empty<byte>()));
        check("MaintenanceScheduler.InstallCore rejects invalid Delay format", !badDelayRes.Success);

        var installRes = MaintenanceScheduler.InstallCore(
            new MaintenanceTaskOptions(MaintenanceScheduleKind.Weekly, "PT30S", "09:15", WeeklyDay: DayOfWeek.Wednesday),
            (file, args, _) =>
            {
                var arr = args.ToArray();
                var xmlIdx = Array.IndexOf(arr, "/XML");
                if (xmlIdx >= 0 && xmlIdx + 1 < arr.Length) storedXml = File.ReadAllText(arr[xmlIdx + 1]);
                return new MaintenanceScheduler.RawProcessResult(0, Utf8NoBom.GetBytes("SUCCESS"), Array.Empty<byte>());
            });
        var queried = MaintenanceScheduler.QueryStatusCore((file, args, _) =>
        {
            var bytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(storedXml ?? "")).ToArray();
            return new MaintenanceScheduler.RawProcessResult(0, bytes, Array.Empty<byte>());
        });
        // Simulate undecodable schtasks output falling back to PowerShell Export-ScheduledTask
        var fallbackUsedPs = false;
        var queriedFallback = MaintenanceScheduler.QueryStatusCore((file, args, _) =>
        {
            if (file.Equals("schtasks.exe", StringComparison.OrdinalIgnoreCase))
            {
                // Invalid UTF-8 & invalid trailing byte so DecodeSchtasksOutput throws and triggers PS fallback
                return new MaintenanceScheduler.RawProcessResult(0, new byte[] { 0xFF, 0x80, 0xFE }, Array.Empty<byte>());
            }
            fallbackUsedPs = file.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase)
                && args.Any(a => a.Contains("Export-ScheduledTask", StringComparison.Ordinal));
            return new MaintenanceScheduler.RawProcessResult(0, Utf8NoBom.GetBytes(storedXml ?? ""), Array.Empty<byte>());
        });
        var uninstRes = MaintenanceScheduler.UninstallCore((_, _, _) =>
            new MaintenanceScheduler.RawProcessResult(0, Utf8NoBom.GetBytes("DELETED"), Array.Empty<byte>()));
        check("MaintenanceScheduler mocked Install -> QueryStatus (UTF-16 & PS Export-ScheduledTask fallback) -> Uninstall",
            installRes.Success && installRes.Message.Contains("每周三", StringComparison.Ordinal)
            && queried.Installed && queried.ScheduleKind == MaintenanceScheduleKind.Weekly && queried.WeeklyDay == DayOfWeek.Wednesday && queried.TimeOfDay == "09:15" && queried.PointsToCurrentExe
            && fallbackUsedPs && queriedFallback.Installed && queriedFallback.WeeklyDay == DayOfWeek.Wednesday
            && uninstRes.Success);

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var gbk = Encoding.GetEncoding(936);
        var cnXml = "<?xml version=\"1.0\" encoding=\"UTF-16\"?><Task><Description>影刀自维护计划任务</Description></Task>";
        var gbkXmlBytes = gbk.GetBytes(cnXml);
        var utf16LeBomBytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(cnXml)).ToArray();
        var utf16BeBomBytes = Encoding.BigEndianUnicode.GetPreamble().Concat(Encoding.BigEndianUnicode.GetBytes(cnXml)).ToArray();
        var utf8BomBytes = Encoding.UTF8.GetPreamble().Concat(Utf8NoBom.GetBytes(cnXml)).ToArray();
        var gbkErrBytes = gbk.GetBytes("错误: 拒绝访问。");
        check("MaintenanceScheduler.DecodeSchtasksOutput/DecodeConsoleText handles GBK(936), UTF-16 LE/BE BOM, and UTF-8 BOM",
            MaintenanceScheduler.DecodeSchtasksOutput(gbkXmlBytes, preferredCodePage: 936) == cnXml
            && MaintenanceScheduler.DecodeSchtasksOutput(utf16LeBomBytes, preferredCodePage: 936) == cnXml
            && MaintenanceScheduler.DecodeSchtasksOutput(utf16BeBomBytes, preferredCodePage: 936) == cnXml
            && MaintenanceScheduler.DecodeSchtasksOutput(utf8BomBytes, preferredCodePage: 936) == cnXml
            && MaintenanceScheduler.DecodeConsoleText(gbkErrBytes, preferredCodePage: 936) == "错误: 拒绝访问。"
            && XDocument.Parse(MaintenanceScheduler.DecodeSchtasksOutput(gbkXmlBytes, preferredCodePage: 936)).Root!.Element("Description")!.Value == "影刀自维护计划任务");

        var truncatedGbk = gbkErrBytes.Take(gbkErrBytes.Length - 1).ToArray();
        var decodedLossy = MaintenanceScheduler.DecodeConsoleText(truncatedGbk, preferredCodePage: 936);
        check("MaintenanceScheduler.DecodeConsoleText decodes truncated multibyte sequence without throwing",
            decodedLossy.StartsWith("错误:", StringComparison.Ordinal));
    }

    private static void TestEnvShareRegressions(Action<string, bool> check, Func<string> newTempDir)
    {
        // 1. Mutable/config/cache/pyc extensions skipped by hardlink dedup
        var mutableSamples = new[] { "config.json", "app.ini", "pyvenv.cfg", "settings.toml", "data.yaml", "mod.pyc", "run.state", "cache.db" };
        check("SharedPoolEngine.ShouldSkipHardlinkFile skips mutable config/state/cache/pyc extensions",
            mutableSamples.All(f => SharedPoolEngine.ShouldSkipHardlinkFile(f, isVenv: true) && SharedPoolEngine.ShouldSkipHardlinkFile(f, isVenv: false))
            && !SharedPoolEngine.ShouldSkipHardlinkFile("pure_code.py", isVenv: true)
            && !SharedPoolEngine.ShouldSkipHardlinkFile("native.pyd", isVenv: true));

        // 2. EnvSharePaths: python312 install dir accepted & non-existent explicit install dir returns empty
        var pathsSandbox = newTempDir();
        try
        {
            var py312Inst = Path.Combine(pathsSandbox, "shadowbot-7.0.0");
            var py312Home = Path.Combine(py312Inst, "python312");
            Directory.CreateDirectory(Path.Combine(py312Home, "Lib", "site-packages"));
            File.WriteAllBytes(Path.Combine(py312Home, "python.exe"), Array.Empty<byte>());
            File.WriteAllBytes(Path.Combine(py312Home, "python312.dll"), Array.Empty<byte>());
            var detected = EnvSharePaths.DetectAllVersionedInstallDirs(py312Inst);
            var missing = EnvSharePaths.DetectAllVersionedInstallDirs(Path.Combine(pathsSandbox, "does_not_exist"));
            check("EnvSharePaths accepts python312 install dir and returns empty for non-existent explicit dir",
                detected.Count == 1 && EnvSharePaths.InferBasePythonTag(py312Home) == "py312" && missing.Count == 0);
        }
        finally
        {
            DeleteTempDirSafe(pathsSandbox);
        }

        // 3. P0: All-rollback protects global-hook-only new app (not in manifest) + transitive Requires-Dist!
        var hookSandbox = newTempDir();
        try
        {
            var rootDir = Path.Combine(hookSandbox, "ShadowBot");
            var instParent = Path.Combine(hookSandbox, "ProgramFiles");
            var instVer = Path.Combine(instParent, "shadowbot-6.5.0");
            CreateFakeInstallVersion(instVer);
            var pyHome = Path.Combine(instVer, "python");

            var sp1 = CreateSandboxApp(rootDir, "u1", "11111111-1111-1111-1111-111111111111", "OldApp", pyHome, "");
            // Create pkgtop depending on pkgdep (transitive Requires-Dist)
            CreateFakePackage(sp1, "pkgdep", "1.0.0", "pkgdep", "DEP=1\n", null);
            CreateFakePackage(sp1, "pkgtop", "2.0.0", "pkgtop", "TOP=2\n", null);
            File.AppendAllText(Path.Combine(sp1, "pkgtop-2.0.0.dist-info", "METADATA"), "Requires-Dist: pkgdep (>=1.0.0)\n", Utf8NoBom);

            var applyRes = SharedPoolEngine.ApplyAsync(new EnvShareApplyOptions(
                RootDir: rootDir, InstallDir: instParent, Force: true, NoHardlink: true, NoCleanCache: true)).GetAwaiter().GetResult();

            // Now create brand-new App2 AFTER apply (not in state_manifest.json, no .pth, relies on global hook!)
            var sp2 = CreateSandboxApp(rootDir, "u1", "22222222-2222-2222-2222-222222222222", "HookOnlyNewApp", pyHome, "");
            var newAppPkgJson = Path.Combine(rootDir, "users", "u1", "apps", "22222222-2222-2222-2222-222222222222", "xbot_robot", "package.json");
            File.WriteAllText(newAppPkgJson, JsonSerializer.Serialize(new { name = "HookOnlyNewApp", robot_type = "app", external_dependencies = new[] { "pkgtop==2.0.0" } }), Utf8NoBom);

            // Also verify TryDeleteSharedRootIfSafe refuses while hook is still installed
            var unsafeDel = SharedPoolEngine.TryDeleteSharedRootIfSafe(rootDir, instParent);

            var rbAll = SharedPoolEngine.RollbackAsync(new RollbackOptions(
                RootDir: rootDir, InstallDir: instParent, All: true, RemoveHook: true, Force: true)).GetAwaiter().GetResult();

            check("P0 All-rollback restores packages + transitive Requires-Dist for unmanifested global-hook-only new app",
                applyRes.ExitCode == 0
                && !unsafeDel.Deleted
                && rbAll.ExitCode == 0 && rbAll.Errors.Count == 0
                && File.Exists(Path.Combine(sp2, "pkgtop", "__init__.py"))
                && File.Exists(Path.Combine(sp2, "pkgdep", "__init__.py"))
                && !Directory.Exists(EnvSharePaths.GetSharedRoot(rootDir)));
        }
        finally
        {
            DeleteTempDirSafe(hookSandbox);
        }

        // 4. P0: Partial-restore retry trap + dist_info path traversal defense
        var retrySandbox = newTempDir();
        try
        {
            var rootDir = Path.Combine(retrySandbox, "ShadowBot");
            var instParent = Path.Combine(retrySandbox, "ProgramFiles");
            var instVer = Path.Combine(instParent, "shadowbot-6.5.0");
            CreateFakeInstallVersion(instVer);
            var pyHome = Path.Combine(instVer, "python");

            var sp1 = CreateSandboxApp(rootDir, "u1", "33333333-3333-3333-3333-333333333333", "RetryApp", pyHome, "");
            CreateFakePackage(sp1, "pkgretry", "1.0.0", "pkgretry", "OK=1\n", null);
            _ = SharedPoolEngine.ApplyAsync(new EnvShareApplyOptions(
                RootDir: rootDir, InstallDir: instParent, Force: true, NoHardlink: true, NoCleanCache: true, NoHook: true)).GetAwaiter().GetResult();

            // Corrupt shared pool by removing pkgretry/__init__.py
            var poolInit = Path.Combine(EnvSharePaths.GetSharedRoot(rootDir), "py37", "site-packages", "pkgretry", "__init__.py");
            var savedInit = File.ReadAllText(poolInit, Utf8NoBom);
            File.Delete(poolInit);

            var rbFail = SharedPoolEngine.RollbackAsync(new RollbackOptions(
                RootDir: rootDir, InstallDir: instParent, All: true, Force: true)).GetAwaiter().GetResult();
            var noPartialDistInfo = !Directory.Exists(Path.Combine(sp1, "pkgretry-1.0.0.dist-info"));
            var poolPreserved = Directory.Exists(EnvSharePaths.GetSharedRoot(rootDir));

            // Repair missing pool file and retry -> must restore cleanly (NOT misclassified as KeptLocalOverrides)
            File.WriteAllText(poolInit, savedInit, Utf8NoBom);
            var rbRetry = SharedPoolEngine.RollbackAsync(new RollbackOptions(
                RootDir: rootDir, InstallDir: instParent, All: true, Force: true)).GetAwaiter().GetResult();

            check("P0 Partial-restore pre-flight leaves zero broken .dist-info so retry succeeds cleanly",
                rbFail.ExitCode != 0 && rbFail.Errors.Count > 0 && noPartialDistInfo && poolPreserved
                && rbRetry.ExitCode == 0 && rbRetry.Errors.Count == 0 && rbRetry.RestoredPackages == 1 && rbRetry.KeptLocalOverrides == 0
                && File.Exists(Path.Combine(sp1, "pkgretry", "__init__.py"))
                && !Directory.Exists(EnvSharePaths.GetSharedRoot(rootDir)));

            // Path traversal in manifest dist_info must be rejected
            var travRoot = Path.Combine(retrySandbox, "TravBot");
            var spTrav = CreateSandboxApp(travRoot, "u1", "44444444-4444-4444-4444-444444444444", "TravApp", pyHome, "");
            var m = SharedPoolEngine.LoadManifest(travRoot);
            m.Apps["u1/44444444-4444-4444-4444-444444444444/venv"] = new ManifestAppEntry
            {
                UserId = "u1", AppUuid = "44444444-4444-4444-4444-444444444444", AppName = "TravApp", VenvName = "venv",
                VenvPath = Path.GetDirectoryName(Path.GetDirectoryName(spTrav)!)!, SitePackages = spTrav, PyTag = "py37",
                PthFile = Path.Combine(spTrav, EnvShareConstants.PthFilename),
                MigratedPackages = [new ManifestMigratedPackage { NormName = "evil", Name = "evil", Version = "1", DistInfo = "..\\..\\evil.dist-info" }]
            };
            SharedPoolEngine.SaveManifest(travRoot, m);
            var rbTrav = SharedPoolEngine.RollbackAsync(new RollbackOptions(RootDir: travRoot, InstallDir: instParent, All: true, Force: true)).GetAwaiter().GetResult();
            check("P1 Rollback rejects path-traversal dist_info safely", rbTrav.ExitCode != 0 && rbTrav.Errors.Any(e => e.Contains("非法", StringComparison.Ordinal)));
        }
        finally
        {
            DeleteTempDirSafe(retrySandbox);
        }
    }

    private static void TestScannerIgnoresSharedVenv(Action<string, bool> check, Func<string> newTempDir)
    {
        var rootDir = newTempDir();
        try
        {
            Directory.CreateDirectory(Path.Combine(rootDir, "shared_venv", "apps"));
            Directory.CreateDirectory(Path.Combine(rootDir, "users", "999999", "apps"));
            var users = Scanner.GetShadowBotUsers(Path.Combine(rootDir, "users"));
            var sharedVenvDir = Path.Combine(rootDir, "shared_venv");
            Directory.CreateDirectory(Path.Combine(rootDir, "999999", "apps"));
            var users2 = Scanner.GetShadowBotUsers(rootDir);
            check("Scanner.GetShadowBotUsers ignores shared_venv directory",
                users.Count == 1 && users2.Count == 1 && !users2.Any(u => u.UserDir.EndsWith("shared_venv", StringComparison.OrdinalIgnoreCase)));
        }
        finally
        {
            DeleteTempDirSafe(rootDir);
        }
    }

    private static void CreateFakeInstallVersion(string versionDir)
    {
        foreach (var (sub, dll) in new[] { ("python", "python37.dll"), ("python310", "python310.dll") })
        {
            var pyHome = Path.Combine(versionDir, sub);
            Directory.CreateDirectory(Path.Combine(pyHome, "Lib", "site-packages"));
            File.WriteAllBytes(Path.Combine(pyHome, "python.exe"), Array.Empty<byte>());
            File.WriteAllBytes(Path.Combine(pyHome, dll), Array.Empty<byte>());
        }
    }

    private static string CreateSandboxApp(string rootDir, string userId, string uuid, string name, string pyHome, string extReq)
    {
        var appDir = Path.Combine(rootDir, "users", userId, "apps", uuid);
        var robotDir = Path.Combine(appDir, "xbot_robot");
        var venvDir = Path.Combine(appDir, "venv");
        var spDir = Path.Combine(venvDir, "Lib", "site-packages");
        Directory.CreateDirectory(robotDir);
        Directory.CreateDirectory(spDir);
        File.WriteAllText(Path.Combine(robotDir, "package.json"),
            JsonSerializer.Serialize(new { name, robot_type = "app", external_dependencies = Array.Empty<string>() }), Utf8NoBom);
        File.WriteAllText(Path.Combine(venvDir, "pyvenv.cfg"),
            $"home = {pyHome}\ninclude-system-site-packages = false\nversion = 3.7.4\n", Utf8NoBom);
        if (!string.IsNullOrEmpty(extReq))
        {
            var extDir = Path.Combine(appDir, "xbot_extensions");
            Directory.CreateDirectory(extDir);
            File.WriteAllText(Path.Combine(extDir, "requirements.txt"), extReq, Utf8NoBom);
        }
        return spDir;
    }

    private static void CreateFakePackage(string spDir, string pkgDirName, string version, string distName, string initPy, string? quotedExtraFile)
    {
        var pkgDir = Path.Combine(spDir, pkgDirName);
        var distDirName = $"{distName}-{version}.dist-info";
        var distDir = Path.Combine(spDir, distDirName);
        Directory.CreateDirectory(pkgDir);
        Directory.CreateDirectory(distDir);
        File.WriteAllText(Path.Combine(pkgDir, "__init__.py"), initPy, Utf8NoBom);
        File.WriteAllText(Path.Combine(distDir, "METADATA"), $"Metadata-Version: 2.1\nName: {distName}\nVersion: {version}\n", Utf8NoBom);
        var recLines = new List<string>
        {
            $"{pkgDirName}/__init__.py,,",
            $"{distDirName}/METADATA,,",
            $"{distDirName}/RECORD,,",
        };
        if (quotedExtraFile is not null)
        {
            File.WriteAllText(Path.Combine(pkgDir, quotedExtraFile), "quoted-entry\n", Utf8NoBom);
            recLines.Add($"\"{pkgDirName}/{quotedExtraFile}\",,");
        }
        File.WriteAllText(Path.Combine(distDir, "RECORD"), string.Join("\n", recLines) + "\n", Utf8NoBom);
    }

    private static Dictionary<string, (long Size, string Sha256, long MtimeTicks)> SnapshotTree(string rootDir)
    {
        var map = new Dictionary<string, (long, string, long)>(StringComparer.OrdinalIgnoreCase);
        foreach (var fp in Directory.EnumerateFiles(rootDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(rootDir, fp);
            var fi = new FileInfo(fp);
            map[rel] = (fi.Length, Win32FsInterop.ComputeSha256(fp), fi.LastWriteTimeUtc.Ticks);
        }
        return map;
    }

    private static bool SnapshotsEqual(
        Dictionary<string, (long Size, string Sha256, long MtimeTicks)> a,
        Dictionary<string, (long Size, string Sha256, long MtimeTicks)> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var (k, v) in a)
        {
            if (!b.TryGetValue(k, out var bv) || v != bv) return false;
        }
        return true;
    }

    private static (int ExitCode, string StdOut, string StdErr) RunProcess(string fileName, IEnumerable<string> args, string? stdinText = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdinText is not null,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.Environment["PYTHONUTF8"] = "1";
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var proc = Process.Start(psi)!;
        if (stdinText is not null)
        {
            using (var sw = new StreamWriter(proc.StandardInput.BaseStream, Utf8NoBom))
            {
                sw.Write(stdinText);
            }
        }
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit();
        System.Threading.Tasks.Task.WaitAll(outTask, errTask);
        return (proc.ExitCode, outTask.Result, errTask.Result);
    }

    private static void DeleteTempDirSafe(string dir)
    {
        try
        {
            if (Directory.Exists(Win32FsInterop.ToLongPath(dir)))
            {
                foreach (var fp in Directory.EnumerateFiles(Win32FsInterop.ToLongPath(dir), "*", SearchOption.AllDirectories))
                {
                    Win32FsInterop.EnsureWritable(fp);
                }
                Directory.Delete(Win32FsInterop.ToLongPath(dir), recursive: true);
            }
        }
        catch { }
    }
}
