using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace XbotDeployer.Core.EnvShare;

public static class EnvVerifier
{
    private static UTF8Encoding Utf8NoBom => CommonUtil.Utf8NoBom;

    private static readonly string VerifyProbeCode = string.Join("\n", new[]
    {
        "import importlib, json, os, re, sys",
        "payload = json.loads(sys.stdin.read())",
        "local_sp = os.path.normcase(os.path.abspath(payload['local_sp']))",
        "shared_sp = os.path.normcase(os.path.abspath(payload['shared_sp'])) if payload.get('shared_sp') else None",
        "base_subdir = payload['base_subdir']",
        @"expected_base_sp_raw = os.getcwd() + '\\' + base_subdir + '\\lib\\site-packages'",
        "expected_base_sp_norm = os.path.normcase(os.path.abspath(expected_base_sp_raw))",
        "norm_paths = [os.path.normcase(os.path.abspath(p)) if p else '' for p in sys.path]",
        "local_idx = norm_paths.index(local_sp) if local_sp in norm_paths else -1",
        "shared_idx = norm_paths.index(shared_sp) if (shared_sp and shared_sp in norm_paths) else -1",
        "base_idx = norm_paths.index(expected_base_sp_norm) if expected_base_sp_norm in norm_paths else -1",
        "sys_path_order_ok = (local_idx >= 0 and base_idx >= 0 and local_idx < base_idx)",
        "if shared_sp:",
        "    sys_path_order_ok = sys_path_order_ok and (shared_idx >= 0 and local_idx < shared_idx < base_idx)",
        "xbot204_ok = False",
        "xbot204_idx = -1",
        "xbot204_err = ''",
        "try:",
        "    xbot204_idx = sys.path.index(expected_base_sp_raw)",
        "    xbot204_ok = True",
        "except ValueError as e:",
        "    xbot204_err = str(e)",
        "def norm_name(n):",
        "    return re.sub(r'[-_.]+', '-', n.strip()).lower()",
        "installed = {}",
        "for p in sys.path:",
        "    if not p or not os.path.isdir(p):",
        "        continue",
        "    try:",
        "        for item in os.listdir(p):",
        "            if not (item.endswith('.dist-info') or item.endswith('.egg-info')):",
        "                continue",
        "            full_item = os.path.join(p, item)",
        "            meta = os.path.join(full_item, 'METADATA') if item.endswith('.dist-info') else (os.path.join(full_item, 'PKG-INFO') if os.path.isdir(full_item) else full_item)",
        "            name, ver = None, None",
        "            if os.path.isfile(meta):",
        "                with open(meta, 'r', encoding='utf-8', errors='replace') as f:",
        "                    for line in f:",
        "                        if not line.strip(): break",
        "                        low = line.lower()",
        "                        if low.startswith('name:') and name is None:",
        "                            name = line.split(':', 1)[1].strip()",
        "                        elif low.startswith('version:') and ver is None:",
        "                            ver = line.split(':', 1)[1].strip()",
        "            if name:",
        "                nn = norm_name(name)",
        "                if nn not in installed:",
        "                    installed[nn] = {'version': ver or '', 'location': p}",
        "    except OSError:",
        "        continue",
        "missing_deps = []",
        "version_mismatch = []",
        "def _marker_applies(marker_str):",
        "    ms = marker_str.strip().lower()",
        "    if not ms: return True",
        "    if ('sys_platform' in ms and '==' in ms and 'win32' not in ms) or ('os_name' in ms and '==' in ms and 'nt' not in ms):",
        "        return False",
        "    if ('sys_platform' in ms and '!=' in ms and 'win32' in ms) or ('os_name' in ms and '!=' in ms and 'nt' in ms):",
        "        return False",
        "    return True",
        "for req in payload.get('external_dependencies', []):",
        "    req_parts = req.split(';', 1)",
        "    if len(req_parts) > 1 and not _marker_applies(req_parts[1]):",
        "        continue",
        "    req_base = req_parts[0].strip()",
        @"    m = re.match(r'^([A-Za-z0-9_.-]+)(?:\[[^\]]*\])?\s*(?:==\s*([^\s,;]+))?', req_base)",
        "    if not m:",
        "        continue",
        "    rname = norm_name(m.group(1))",
        "    rver = m.group(2)",
        "    if rname not in installed:",
        "        missing_deps.append(req)",
        "    elif rver and installed[rname]['version'] and installed[rname]['version'] != rver:",
        "        version_mismatch.append('%s (got %s)' % (req, installed[rname]['version']))",
        "import_results = []",
        "if payload.get('deep_import'):",
        "    for mod_name, dist_key in payload.get('deep_candidates', []):",
        "        if dist_key not in installed:",
        "            continue",
        "        try:",
        "            mod = importlib.import_module(mod_name)",
        "            mf = getattr(mod, '__file__', '') or ''",
        "            mf_norm = os.path.normcase(os.path.abspath(mf)) if mf else ''",
        "            if shared_sp and mf_norm.startswith(shared_sp):",
        "                src = 'shared'",
        "            elif mf_norm.startswith(local_sp):",
        "                src = 'local'",
        "            elif mf_norm.startswith(expected_base_sp_norm):",
        "                src = 'base'",
        "            else:",
        "                src = 'other'",
        "            import_results.append({'module': mod_name, 'ok': True, 'source': src, 'file': mf})",
        "        except Exception as e:",
        "            import_results.append({'module': mod_name, 'ok': False, 'error': repr(e)})",
        "out = {",
        "    'python_version': sys.version.split()[0],",
        "    'local_idx': local_idx,",
        "    'shared_idx': shared_idx,",
        "    'base_idx': base_idx,",
        "    'sys_path_order_ok': sys_path_order_ok,",
        "    'xbot204_ok': xbot204_ok,",
        "    'xbot204_idx': xbot204_idx,",
        "    'xbot204_err': xbot204_err,",
        "    'installed_count': len(installed),",
        "    'missing_deps': missing_deps,",
        "    'version_mismatch': version_mismatch,",
        "    'import_results': import_results,",
        "}",
        "print(json.dumps(out, ensure_ascii=False))",
    });

    private static readonly string BareEngineProbeCode = string.Join("\n", new[]
    {
        "import importlib.util, json, os, sys, types",
        "payload = json.loads(sys.stdin.read())",
        "local_sp = os.path.normcase(os.path.abspath(payload['local_sp']))",
        "shared_sp = os.path.normcase(os.path.abspath(payload['shared_sp']))",
        "base_subdir = payload['base_subdir']",
        "expected_base_sp_raw = os.getcwd() + '\\\\' + base_subdir + '\\\\lib\\\\site-packages'",
        "expected_base_sp_norm = os.path.normcase(os.path.abspath(expected_base_sp_raw))",
        "before_norm = [os.path.normcase(os.path.abspath(p)) if p else '' for p in sys.path]",
        "before_clean = (shared_sp not in before_norm)",
        "insert_index = sys.path.index(expected_base_sp_raw)",
        "sys_path_list = [p for p in [payload.get('app_dir'), payload.get('ext_dir'), payload['local_sp']] if p]",
        "for p in reversed(sys_path_list):",
        "    sys.path.insert(insert_index, p)",
        "sys.modules.setdefault('xbot_interpreter', types.ModuleType('xbot_interpreter'))",
        "importlib.util.find_spec('__shadowbot_env_share_probe__')",
        "after_norm = [os.path.normcase(os.path.abspath(p)) if p else '' for p in sys.path]",
        "local_idx = after_norm.index(local_sp) if local_sp in after_norm else -1",
        "shared_idx = after_norm.index(shared_sp) if shared_sp in after_norm else -1",
        "base_idx = after_norm.index(expected_base_sp_norm) if expected_base_sp_norm in after_norm else -1",
        "order_ok = before_clean and (0 <= local_idx < shared_idx < base_idx)",
        "print(json.dumps({'before_clean': before_clean, 'order_ok': order_ok, 'local_idx': local_idx, 'shared_idx': shared_idx, 'base_idx': base_idx}))",
    });

    public static async Task<EnvVerifyReport> VerifyAsync(
        string? rootDir = null,
        string? installDir = null,
        string? appUuidPrefix = null,
        bool deepImport = false,
        IProgress<EnvShareProgress>? progress = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        // 将同步磁盘与注册表探测移出调用方（UI）线程，避免 VerifyAsync 启动期卡顿界面
        var (resolvedRoot, sharedRoot, apps, hookStatus) = await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var rr = EnvSharePaths.ResolveRootDir(rootDir);
            var sr = EnvSharePaths.GetSharedRoot(rr);
            var discovered = EnvSharePaths.DiscoverApps(rr, appUuidPrefix);
            var hs = GlobalHookManager.Inspect(rr, installDir, discovered);
            return (rr, sr, discovered, hs);
        }, ct).ConfigureAwait(false);
        var firstInstallDir = hookStatus.InstallDirs.Count > 0 ? hookStatus.InstallDirs[0] : null;
        var activeHookTags = new HashSet<string>(hookStatus.ActiveTags, StringComparer.Ordinal);
        var activeHookHomes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var activeHookByInstallDir = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var ts in hookStatus.Targets)
        {
            if (!ts.Installed) continue;
            var normHome = Win32FsInterop.StripLongPathPrefix(Path.GetFullPath(ts.Target.PyHome)).TrimEnd('\\', '/');
            activeHookHomes.Add(normHome);
            var normInst = Win32FsInterop.StripLongPathPrefix(Path.GetFullPath(ts.Target.InstallDir)).TrimEnd('\\', '/');
            if (!activeHookByInstallDir.TryGetValue(normInst, out var tagSet))
            {
                tagSet = new HashSet<string>(StringComparer.Ordinal);
                activeHookByInstallDir[normInst] = tagSet;
            }
            tagSet.Add(ts.Target.PyTag);
        }

        var allPassed = true;
        var bareChecks = new List<BarePythonCheckResult>();
        var installedTargets = hookStatus.Targets.Where(t => t.Installed).ToList();
        var totalSteps = installedTargets.Count + apps.Count;
        var step = 0;

        // 1. Verify bare base Python interpreters remain unpolluted
        foreach (var ts in installedTargets)
        {
            ct.ThrowIfCancellationRequested();
            step++;
            var t = ts.Target;
            progress?.Report(new EnvShareProgress("verify", step, Math.Max(1, totalSteps), $"检查裸基础 Python [{t.PyTag}]..."));
            var srLit = GlobalHookManager.ToPythonAsciiJsonLiteral(sharedRoot);
            var code = $"import os,sys; sr=os.path.normcase(os.path.abspath({srLit})); print(int(any(os.path.normcase(os.path.abspath(p)).startswith(sr) for p in sys.path if p)))";
            var res = await RunPythonAsync(
                t.PythonExePath,
                new[] { "-B", "-s", "-c", code },
                cwd: t.InstallDir,
                stdinUtf8: null,
                timeout: TimeSpan.FromSeconds(15),
                ct: ct).ConfigureAwait(false);
            var untouched = res.ExitCode == 0 && !res.TimedOut && res.StdOut.Trim() == "0";
            string? err = untouched ? null : (res.TimedOut ? "检查超时 (15s)" : (string.IsNullOrWhiteSpace(res.StdErr) ? $"stdout={res.StdOut.Trim()}" : res.StdErr.Trim()));
            bareChecks.Add(new BarePythonCheckResult(t.PyTag, t.PythonExePath, untouched, err));
            if (!untouched) allPassed = false;
        }

        // 2. Verify each discovered app venv
        var appResults = new List<AppVerifyResult>(apps.Count);
        foreach (var a in apps)
        {
            ct.ThrowIfCancellationRequested();
            step++;
            progress?.Report(new EnvShareProgress("verify", step, Math.Max(1, totalSteps), $"验证应用 {a.AppName} ({a.VenvName})..."));

            var poolSpCand = Path.Combine(sharedRoot, a.PyTag, "site-packages");
            // 按应用自身 pyvenv.cfg 指向的基础 Python/安装目录精确判定全局挂钩状态，避免多版本影刀并存时误判
            bool appHookInstalled;
            if (!string.IsNullOrWhiteSpace(a.PyvenvHome))
            {
                string normAppHome;
                try { normAppHome = Win32FsInterop.StripLongPathPrefix(Path.GetFullPath(a.PyvenvHome)).TrimEnd('\\', '/'); }
                catch { normAppHome = a.PyvenvHome.TrimEnd('\\', '/'); }
                var appInstDir = Path.GetDirectoryName(normAppHome)?.TrimEnd('\\', '/');
                appHookInstalled = activeHookHomes.Contains(normAppHome)
                    || (!string.IsNullOrEmpty(appInstDir)
                        && activeHookByInstallDir.TryGetValue(appInstDir, out var instTags)
                        && instTags.Contains(a.PyTag));
            }
            else
            {
                appHookInstalled = activeHookTags.Contains(a.PyTag);
            }
            var hookActive = appHookInstalled && Win32FsInterop.DirectoryExistsLong(poolSpCand);
            var shareMode = (hookActive && a.SharedAttached) ? "全局+pth"
                : hookActive ? "全局"
                : a.SharedAttached ? "pth"
                : "独立";

            var errors = new List<string>();
            var warnings = new List<string>();
            if (!Win32FsInterop.FileExistsLong(a.PythonExePath))
            {
                errors.Add($"缺少 python.exe: {a.PythonExePath}");
                allPassed = false;
                appResults.Add(new AppVerifyResult(
                    a.AppUuid, a.AppName, a.VenvName, a.PyVersion, shareMode,
                    a.SharedAttached, hookActive, false,
                    false, -1, -1, -1, false, false, null, 0,
                    Array.Empty<string>(), Array.Empty<string>(), Array.Empty<DeepImportResult>(),
                    errors, warnings));
                continue;
            }

            string runCwd;
            string baseSubdir;
            if (!string.IsNullOrWhiteSpace(a.PyvenvHome) && Win32FsInterop.DirectoryExistsLong(a.PyvenvHome))
            {
                var homeFull = Win32FsInterop.StripLongPathPrefix(Path.GetFullPath(a.PyvenvHome.TrimEnd('\\', '/')));
                runCwd = Path.GetDirectoryName(homeFull) ?? a.AppDir;
                baseSubdir = Path.GetFileName(homeFull);
            }
            else if (!string.IsNullOrWhiteSpace(firstInstallDir))
            {
                runCwd = firstInstallDir;
                baseSubdir = a.PyTag == "py310" ? "python310" : "python";
            }
            else
            {
                runCwd = a.AppDir;
                baseSubdir = a.PyTag == "py310" ? "python310" : "python";
            }

            var sharedSp = (a.SharedAttached || hookActive) ? poolSpCand : null;
            var payload = new
            {
                local_sp = a.SitePackagesDir,
                shared_sp = sharedSp,
                base_subdir = baseSubdir,
                external_dependencies = a.ExternalDependencies,
                deep_import = deepImport,
                deep_candidates = EnvShareConstants.DeepImportCandidates.Select(c => new[] { c.ModuleName, c.DistKey }).ToArray(),
            };
            var payloadJson = JsonSerializer.Serialize(payload);

            var probeTimeout = TimeSpan.FromSeconds(deepImport ? 90 : 30);
            var probeProc = await RunPythonAsync(
                a.PythonExePath,
                new[] { "-B", "-s", "-c", VerifyProbeCode },
                cwd: runCwd,
                stdinUtf8: payloadJson,
                timeout: probeTimeout,
                ct: ct).ConfigureAwait(false);

            if (probeProc.ExitCode != 0 || probeProc.TimedOut)
            {
                var detail = probeProc.TimedOut ? $"探针执行超时 ({probeTimeout.TotalSeconds:0}s)"
                    : Truncate(string.IsNullOrWhiteSpace(probeProc.StdErr) ? probeProc.StdOut : probeProc.StdErr, 200);
                errors.Add($"探针退出码={probeProc.ExitCode}: {detail}");
                allPassed = false;
                appResults.Add(new AppVerifyResult(
                    a.AppUuid, a.AppName, a.VenvName, a.PyVersion, shareMode,
                    a.SharedAttached, hookActive, false,
                    false, -1, -1, -1, false, false, null, 0,
                    Array.Empty<string>(), Array.Empty<string>(), Array.Empty<DeepImportResult>(),
                    errors, warnings));
                continue;
            }

            string pyVerOut = a.PyVersion;
            bool sysPathOk = false, xbot204Ok = false;
            int localIdx = -1, sharedIdx = -1, baseIdx = -1, installedCount = 0;
            string xbot204Err = "";
            var missingDeps = new List<string>();
            var verMismatches = new List<string>();
            var importResults = new List<DeepImportResult>();

            try
            {
                var lines = probeProc.StdOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0) throw new InvalidDataException("探针无输出");
                using var doc = JsonDocument.Parse(lines[^1]);
                var root = doc.RootElement;
                if (root.TryGetProperty("python_version", out var pv) && pv.ValueKind == JsonValueKind.String)
                {
                    pyVerOut = pv.GetString() ?? a.PyVersion;
                }
                sysPathOk = GetBool(root, "sys_path_order_ok");
                xbot204Ok = GetBool(root, "xbot204_ok");
                localIdx = GetInt(root, "local_idx", -1);
                sharedIdx = GetInt(root, "shared_idx", -1);
                baseIdx = GetInt(root, "base_idx", -1);
                installedCount = GetInt(root, "installed_count", 0);
                xbot204Err = GetString(root, "xbot204_err") ?? "";
                if (root.TryGetProperty("missing_deps", out var md) && md.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in md.EnumerateArray()) if (el.ValueKind == JsonValueKind.String && el.GetString() is string s) missingDeps.Add(s);
                }
                if (root.TryGetProperty("version_mismatch", out var vm) && vm.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in vm.EnumerateArray()) if (el.ValueKind == JsonValueKind.String && el.GetString() is string s) verMismatches.Add(s);
                }
                if (root.TryGetProperty("import_results", out var ir) && ir.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in ir.EnumerateArray())
                    {
                        importResults.Add(new DeepImportResult(
                            GetString(el, "module") ?? "",
                            GetBool(el, "ok"),
                            GetString(el, "source"),
                            GetString(el, "file"),
                            GetString(el, "error")));
                    }
                }
            }
            catch (Exception ex)
            {
                errors.Add($"探针输出解析失败: {ex.Message}");
                allPassed = false;
                appResults.Add(new AppVerifyResult(
                    a.AppUuid, a.AppName, a.VenvName, a.PyVersion, shareMode,
                    a.SharedAttached, hookActive, false,
                    false, -1, -1, -1, false, false, null, 0,
                    Array.Empty<string>(), Array.Empty<string>(), Array.Empty<DeepImportResult>(),
                    errors, warnings));
                continue;
            }

            var pipProc = await RunPythonAsync(
                a.PythonExePath,
                new[] { "-B", "-s", "-m", "pip", "--version" },
                cwd: runCwd,
                stdinUtf8: null,
                timeout: TimeSpan.FromSeconds(30),
                ct: ct).ConfigureAwait(false);
            var pipOk = pipProc.ExitCode == 0 && !pipProc.TimedOut;
            var pipRaw = (string.IsNullOrWhiteSpace(pipProc.StdOut) ? pipProc.StdErr : pipProc.StdOut).Trim();
            var pipVer = pipRaw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();

            if (!sysPathOk) errors.Add($"sys.path 优先级异常 (local={localIdx}, shared={sharedIdx}, base={baseIdx})");
            if (!xbot204Ok) errors.Add($"xbot_interpreter.py:204 基底路径索引失败: {xbot204Err}");
            if (!pipOk) errors.Add($"pip --version 失败: {Truncate(pipVer ?? (pipProc.TimedOut ? "timeout" : ""), 120)}");
            if (missingDeps.Count > 0) errors.Add($"缺失 package.json 声明依赖: {string.Join(", ", missingDeps.Take(5))}");
            if (verMismatches.Count > 0) warnings.Add($"依赖版本与 package.json 略有差异: {verMismatches.Count} 项");
            var failedImports = importResults.Where(r => !r.Ok).Select(r => r.ModuleName).ToList();
            if (failedImports.Count > 0) errors.Add($"深度导入失败: {string.Join(", ", failedImports)}");

            bool? bareEngineOk = null;
            var basePyExe = !string.IsNullOrWhiteSpace(a.PyvenvHome)
                ? Path.Combine(a.PyvenvHome.TrimEnd('\\', '/'), "python.exe")
                : null;
            if ((a.SharedAttached || hookActive) && !string.IsNullOrEmpty(basePyExe) && Win32FsInterop.FileExistsLong(basePyExe))
            {
                var barePayload = JsonSerializer.Serialize(new
                {
                    app_dir = a.AppDir,
                    ext_dir = a.ExtDir,
                    local_sp = a.SitePackagesDir,
                    shared_sp = poolSpCand,
                    base_subdir = baseSubdir,
                });
                var bareProc = await RunPythonAsync(
                    basePyExe,
                    new[] { "-B", "-s", "-c", BareEngineProbeCode },
                    cwd: runCwd,
                    stdinUtf8: barePayload,
                    timeout: TimeSpan.FromSeconds(15),
                    ct: ct).ConfigureAwait(false);
                if (bareProc.ExitCode != 0 || bareProc.TimedOut)
                {
                    bareEngineOk = false;
                    var bDetail = bareProc.TimedOut ? "超时 (15s)"
                        : Truncate(string.IsNullOrWhiteSpace(bareProc.StdErr) ? bareProc.StdOut : bareProc.StdErr, 160);
                    errors.Add($"预热裸引擎 (xbot_interpreter) 探针失败: {bDetail}");
                }
                else
                {
                    try
                    {
                        var bLines = bareProc.StdOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                        using var bDoc = JsonDocument.Parse(bLines[^1]);
                        var bRoot = bDoc.RootElement;
                        var bClean = GetBool(bRoot, "before_clean");
                        var bOrderOk = GetBool(bRoot, "order_ok");
                        var bLocal = GetInt(bRoot, "local_idx", -1);
                        var bShared = GetInt(bRoot, "shared_idx", -1);
                        var bBase = GetInt(bRoot, "base_idx", -1);
                        bareEngineOk = bClean && bOrderOk;
                        if (!bClean)
                        {
                            errors.Add("预热裸引擎启动时 sys.path 已被共享池污染");
                        }
                        else if (!bOrderOk)
                        {
                            errors.Add($"预热裸引擎 (xbot_interpreter) 未能按优先级挂载共享池 (local={bLocal}, shared={bShared}, base={bBase})，请升级全局挂钩至 {EnvShareConstants.GlobalHookMarker}");
                        }
                    }
                    catch (Exception ex)
                    {
                        bareEngineOk = false;
                        errors.Add($"预热裸引擎探针输出解析失败: {ex.Message}");
                    }
                }
            }

            var passed = errors.Count == 0;
            if (!passed) allPassed = false;

            appResults.Add(new AppVerifyResult(
                a.AppUuid, a.AppName, a.VenvName, pyVerOut, shareMode,
                a.SharedAttached, hookActive, passed,
                sysPathOk, localIdx, sharedIdx, baseIdx,
                xbot204Ok, pipOk, pipVer, installedCount,
                missingDeps, verMismatches, importResults,
                errors, warnings, bareEngineOk));
        }

        progress?.Report(new EnvShareProgress("verify", Math.Max(1, totalSteps), Math.Max(1, totalSteps),
            allPassed ? "环境健康验证全部通过" : "环境健康验证发现异常",
            allPassed ? EnvShareLogLevel.Success : EnvShareLogLevel.Warn));

        return new EnvVerifyReport(allPassed, hookStatus, bareChecks, appResults);
    }

    private sealed record SubprocessResult(int ExitCode, string StdOut, string StdErr, bool TimedOut);

    private static async Task<SubprocessResult> RunPythonAsync(
        string pythonExe,
        IEnumerable<string> args,
        string cwd,
        string? stdinUtf8,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = pythonExe,
            WorkingDirectory = Win32FsInterop.DirectoryExistsLong(cwd) ? cwd : AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = stdinUtf8 is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        psi.Environment["PYTHONUTF8"] = "1";
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        psi.Environment["PYTHONDONTWRITEBYTECODE"] = "1";

        Process? proc = null;
        try
        {
            proc = Process.Start(psi);
            if (proc is null) return new SubprocessResult(-1, "", "无法启动进程", false);

            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(timeout);
            try
            {
                if (stdinUtf8 is not null)
                {
                    var bytes = Utf8NoBom.GetBytes(stdinUtf8);
                    try
                    {
                        await proc.StandardInput.BaseStream.WriteAsync(bytes, linked.Token).ConfigureAwait(false);
                        await proc.StandardInput.BaseStream.FlushAsync(linked.Token).ConfigureAwait(false);
                    }
                    catch (IOException)
                    {
                        // 子进程提前退出时会关闭管道，继续等待退出并回收真实 stderr
                    }
                    finally
                    {
                        try { proc.StandardInput.Close(); } catch { }
                    }
                }
                await proc.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                TryKillTree(proc);
                if (ct.IsCancellationRequested) throw;
                return new SubprocessResult(-1, "", "timeout", true);
            }

            await Task.WhenAll(outTask, errTask).ConfigureAwait(false);
            return new SubprocessResult(proc.ExitCode, outTask.Result, errTask.Result, false);
        }
        catch (OperationCanceledException)
        {
            if (proc is not null) TryKillTree(proc);
            throw;
        }
        catch (Exception ex)
        {
            return new SubprocessResult(-1, "", ex.Message, false);
        }
        finally
        {
            proc?.Dispose();
        }
    }

    private static void TryKillTree(Process proc)
    {
        try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
    }

    private static bool GetBool(JsonElement el, string name)
        => el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;

    private static int GetInt(JsonElement el, string name, int fallback)
        => el.TryGetProperty(name, out var p) && p.TryGetInt32(out var v) ? v : fallback;

    private static string? GetString(JsonElement el, string name)
        => el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static string Truncate(string s, int maxLen)
        => s.Length <= maxLen ? s : s[..maxLen];
}
