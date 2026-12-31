using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace XbotDeployer.Core.EnvShare;

public static class GlobalHookManager
{
    private static UTF8Encoding Utf8NoBom => CommonUtil.Utf8NoBom;
    private static JsonSerializerOptions RelaxedJsonOptions => CommonUtil.JsonCompactOptions;

    public static string BuildHookPythonSource(string sharedRoot)
    {
        var full = Win32FsInterop.StripLongPathPrefix(Path.GetFullPath(sharedRoot));
        var defaultSharedLit = JsonSerializer.Serialize(full, RelaxedJsonOptions);
        var lines = new[]
        {
            "# -*- coding: utf-8 -*-",
            "\"\"\"ShadowBot Base Python Global Shared-Venv Hook (managed by ShadowBot-Env-Share).\"\"\"",
            $"# {EnvShareConstants.GlobalHookMarker}",
            "import os",
            "import site",
            "import sys",
            "",
            $"DEFAULT_SHARED_ROOT = {defaultSharedLit}",
            "",
            "",
            "def _norm(p):",
            "    try:",
            "        return os.path.normcase(os.path.abspath(p))",
            "    except Exception:",
            "        return p",
            "",
            "",
            "def _activate():",
            "    if os.environ.get('SHADOWBOT_DISABLE_SHARED_HOOK') == '1':",
            "        return",
            "    base_prefix = getattr(sys, 'base_prefix', sys.prefix)",
            "    if _norm(sys.prefix) == _norm(base_prefix):",
            "        # Bare base python.exe: stay untouched unless a ShadowBot app venv is later",
            "        # injected into sys.path via sys.path.insert (e.g. xbot_interpreter.py).",
            "        if not any(isinstance(f, _DeferredSharedVenvFinder) for f in sys.meta_path):",
            "            sys.meta_path.insert(0, _DeferredSharedVenvFinder(base_prefix))",
            "        return",
            "    _attach_shared(_resolve_shared_sp(), base_prefix)",
            "",
            "",
            "def _resolve_shared_sp():",
            "    py_tag = 'py%d%d' % (sys.version_info[0], sys.version_info[1])",
            "    shared_root = os.environ.get('SHADOWBOT_SHARED_ROOT') or DEFAULT_SHARED_ROOT",
            "    if not shared_root:",
            "        local_app = os.environ.get('LOCALAPPDATA', '')",
            "        if not local_app:",
            "            local_app = os.path.join(os.path.expanduser('~'), 'AppData', 'Local')",
            "        shared_root = os.path.join(local_app, 'ShadowBot', 'shared_venv')",
            "    return os.path.join(shared_root, py_tag, 'site-packages')",
            "",
            "",
            "def _attach_shared(shared_sp, base_prefix, local_sp=None):",
            "    if not os.path.isdir(shared_sp):",
            "        return",
            "    norm_shared = _norm(shared_sp)",
            "    if not any(_norm(p) == norm_shared for p in sys.path):",
            "        # 1. Insert shared_sp right before base Python site-packages so priority is:",
            "        #    local venv site-packages > shared_venv site-packages > base Python site-packages",
            "        base_sp = _norm(os.path.join(base_prefix, 'Lib', 'site-packages'))",
            "        insert_idx = len(sys.path)",
            "        for i, p in enumerate(sys.path):",
            "            if _norm(p) == base_sp:",
            "                insert_idx = i",
            "                break",
            "        # Insert shared_sp BEFORE running its .pth files (crucial for pywin32_bootstrap!)",
            "        sys.path.insert(insert_idx, shared_sp)",
            "        # 2. Process .pth files inside shared_sp (e.g. pywin32.pth, *-nspkg.pth)",
            "        known = set(_norm(p) for p in sys.path)",
            "        before_len = len(sys.path)",
            "        try:",
            "            names = sorted(n for n in os.listdir(shared_sp) if n.lower().endswith('.pth'))",
            "        except OSError:",
            "            names = []",
            "        for name in names:",
            "            try:",
            "                site.addpackage(shared_sp, name, known)",
            "            except Exception:",
            "                pass",
            "        extra = sys.path[before_len:]",
            "        if extra:",
            "            del sys.path[before_len:]",
            "            pos = insert_idx + 1",
            "            sys.path[pos:pos] = extra",
            "    # 3. Always align pywin32_system32 DLL search priority (even when shared_sp was already on sys.path)",
            "    venv_sp = local_sp or os.path.join(sys.prefix, 'Lib', 'site-packages')",
            "    local_pywin32 = os.path.join(venv_sp, 'pywin32_system32')",
            "    shared_pywin32 = os.path.join(shared_sp, 'pywin32_system32')",
            "    if not os.path.isdir(local_pywin32) and os.path.isdir(shared_pywin32):",
            "        if hasattr(os, 'add_dll_directory'):",
            "            try:",
            "                os.add_dll_directory(shared_pywin32)",
            "            except OSError:",
            "                pass",
            "        cur_path = os.environ.get('PATH', '')",
            "        parts = [x for x in cur_path.split(os.pathsep) if x and _norm(x) != _norm(shared_pywin32)]",
            "        os.environ['PATH'] = shared_pywin32 + os.pathsep + os.pathsep.join(parts)",
            "",
            "",
            "def _is_xbot_engine():",
            "    if 'xbot_interpreter' in sys.modules:",
            "        return True",
            "    main = sys.modules.get('__main__')",
            "    mf = getattr(main, '__file__', '') or ''",
            "    return os.path.basename(mf).lower() in ('xbot_interpreter.py', 'xbot_interpreter.pyc')",
            "",
            "",
            "def _find_attached_venv_sp(base_sp_norm):",
            "    xbot_engine = _is_xbot_engine()",
            "    for p in sys.path:",
            "        if not p:",
            "            continue",
            "        stripped = p.rstrip('\\\\/')",
            "        if os.path.basename(stripped).lower() != 'site-packages':",
            "            continue",
            "        if _norm(p) == base_sp_norm:",
            "            continue",
            "        try:",
            "            if not os.path.isdir(p):",
            "                continue",
            "            if os.path.isfile(os.path.join(p, 'zzz_shadowbot_shared.pth')):",
            "                return p",
            "            if xbot_engine:",
            "                venv_root = os.path.dirname(os.path.dirname(os.path.abspath(stripped)))",
            "                if os.path.isfile(os.path.join(venv_root, 'pyvenv.cfg')):",
            "                    return p",
            "        except OSError:",
            "            continue",
            "    return None",
            "",
            "",
            "class _DeferredSharedVenvFinder(object):",
            "    # Wait until xbot_interpreter._insert_sys_path injects app venv site-packages,",
            "    # then attach shared_venv strictly between local venv and base site-packages.",
            "    def __init__(self, base_prefix):",
            "        self._base_prefix = base_prefix",
            "        self._base_sp_norm = _norm(os.path.join(base_prefix, 'Lib', 'site-packages'))",
            "        self._last_len = -1",
            "        self._done = False",
            "",
            "    def find_spec(self, fullname, path, target=None):",
            "        if self._done:",
            "            return None",
            "        cur_len = len(sys.path)",
            "        if cur_len == self._last_len:",
            "            return None",
            "        self._last_len = cur_len",
            "        local_sp = _find_attached_venv_sp(self._base_sp_norm)",
            "        if not local_sp:",
            "            return None",
            "        self._done = True",
            "        try:",
            "            _attach_shared(_resolve_shared_sp(), self._base_prefix, local_sp=local_sp)",
            "        except Exception:",
            "            pass",
            "        return None",
            "",
            "",
            "try:",
            "    _activate()",
            "except Exception:",
            "    pass",
            "",
        };
        return string.Join("\n", lines).Replace("\r\n", "\n");
    }

    public static string BuildAppPthContent(string poolSitePackagesDir)
    {
        var full = Win32FsInterop.StripLongPathPrefix(Path.GetFullPath(poolSitePackagesDir));
        return $"import site; site.addsitedir({ToPythonAsciiJsonLiteral(full)})\n";
    }

    // Exact match to Python json.dumps(value, ensure_ascii=True) so pure-ASCII .pth
    // works under any GBK/local codepage in Python 3.7/3.10 site.py.
    // Non-BMP characters (U+10000+) emit \Uxxxxxxxx so Python string literals remain valid.
    internal static string ToPythonAsciiJsonLiteral(string value)
    {
        var sb = new StringBuilder(value.Length + 16);
        sb.Append('"');
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (char.IsHighSurrogate(ch) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                    {
                        var codePoint = char.ConvertToUtf32(ch, value[i + 1]);
                        sb.Append("\\U");
                        sb.Append(codePoint.ToString("x8", CultureInfo.InvariantCulture));
                        i++;
                    }
                    else if (ch < 0x20 || ch > 0x7F)
                    {
                        sb.Append("\\u");
                        sb.Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(ch);
                    }
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    public static GlobalHookStatus Inspect(
        string? rootDir = null,
        string? explicitInstallDir = null,
        IEnumerable<DiscoveredEnvApp>? discoveredApps = null)
    {
        var resolvedRoot = EnvSharePaths.ResolveRootDir(rootDir);
        var sharedRoot = EnvSharePaths.GetSharedRoot(resolvedRoot);
        var expectedPy = BuildHookPythonSource(sharedRoot);
        var expectedPthTrim = EnvShareConstants.GlobalHookPthContent.Trim();
        var installDirs = EnvSharePaths.DetectAllVersionedInstallDirs(explicitInstallDir, discoveredApps);
        var targets = EnvSharePaths.FindBasePythonTargets(installDirs);

        var statuses = new List<GlobalHookTargetStatus>(targets.Count);
        var installedCount = 0;
        var upToDateCount = 0;
        var activeTags = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var t in targets)
        {
            var hasPy = Win32FsInterop.FileExistsLong(t.HookPyPath);
            var hasPth = Win32FsInterop.FileExistsLong(t.HookPthPath);
            var installed = hasPy && hasPth;
            var upToDate = false;
            if (installed)
            {
                installedCount++;
                activeTags.Add(t.PyTag);
                try
                {
                    var curPy = NormalizeLf(File.ReadAllText(Win32FsInterop.ToLongPath(t.HookPyPath), Utf8NoBom));
                    var curPth = NormalizeLf(File.ReadAllText(Win32FsInterop.ToLongPath(t.HookPthPath), Utf8NoBom));
                    upToDate = string.Equals(curPy, expectedPy, StringComparison.Ordinal)
                        && string.Equals(curPth.Trim(), expectedPthTrim, StringComparison.Ordinal);
                }
                catch
                {
                    upToDate = false;
                }
                if (upToDate) upToDateCount++;
            }
            statuses.Add(new GlobalHookTargetStatus(t, hasPy, hasPth, installed, upToDate));
        }

        return new GlobalHookStatus(
            installDirs,
            statuses,
            statuses.Count,
            installedCount,
            upToDateCount,
            activeTags.ToList());
    }

    public static GlobalHookActionResult Install(
        string? rootDir = null,
        string? explicitInstallDir = null,
        IEnumerable<DiscoveredEnvApp>? discoveredApps = null,
        bool dryRun = false)
    {
        var resolvedRoot = EnvSharePaths.ResolveRootDir(rootDir);
        var sharedRoot = EnvSharePaths.GetSharedRoot(resolvedRoot);
        var status = Inspect(resolvedRoot, explicitInstallDir, discoveredApps);
        var hookSrc = BuildHookPythonSource(sharedRoot);

        var written = 0;
        var alreadyOk = 0;
        var permDenied = false;
        var errors = new List<string>();

        foreach (var ts in status.Targets)
        {
            var t = ts.Target;
            var poolSp = Path.Combine(sharedRoot, t.PyTag, "site-packages");
            if (!dryRun)
            {
                try
                {
                    Directory.CreateDirectory(Win32FsInterop.ToLongPath(poolSp));
                }
                catch (UnauthorizedAccessException ex)
                {
                    permDenied = true;
                    errors.Add($"创建共享池目录权限不足 ({poolSp}): {ex.Message}");
                }
                catch (Exception ex)
                {
                    errors.Add($"创建共享池目录失败 ({poolSp}): {ex.Message}");
                }
            }

            if (ts.UpToDate)
            {
                alreadyOk++;
                continue;
            }
            if (dryRun)
            {
                written++;
                continue;
            }

            try
            {
                Win32FsInterop.AtomicWriteText(t.HookPyPath, hookSrc, Utf8NoBom);
                Win32FsInterop.AtomicWriteText(t.HookPthPath, EnvShareConstants.GlobalHookPthContent, Utf8NoBom);
                written++;
            }
            catch (UnauthorizedAccessException ex)
            {
                permDenied = true;
                errors.Add($"写入全局挂钩权限不足 ({t.SitePackagesDir}): {ex.Message}");
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 5)
            {
                permDenied = true;
                errors.Add($"写入全局挂钩权限不足 ({t.SitePackagesDir}): {ex.Message}");
            }
            catch (Exception ex)
            {
                errors.Add($"写入全局挂钩失败 ({t.SitePackagesDir}): {ex.Message}");
            }
        }

        IReadOnlyList<string> activeTags = (!dryRun && errors.Count == 0)
            ? status.Targets.Select(s => s.Target.PyTag).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList()
            : status.ActiveTags;

        return new GlobalHookActionResult(
            status.InstallDirs,
            status.TotalTargets,
            written,
            alreadyOk,
            permDenied,
            activeTags,
            errors);
    }

    public static GlobalHookActionResult Uninstall(
        string? explicitInstallDir = null,
        IEnumerable<DiscoveredEnvApp>? discoveredApps = null,
        bool dryRun = false)
    {
        var installDirs = EnvSharePaths.DetectAllVersionedInstallDirs(explicitInstallDir, discoveredApps);
        var targets = EnvSharePaths.FindBasePythonTargets(installDirs);

        var removed = 0;
        var alreadyOk = 0;
        var permDenied = false;
        var errors = new List<string>();
        var remainingTags = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var t in targets)
        {
            var anyPresent = false;
            var targetOk = true;
            foreach (var fp in new[] { t.HookPthPath, t.HookPyPath })
            {
                if (!Win32FsInterop.FileExistsLong(fp)) continue;
                anyPresent = true;
                if (dryRun) continue;
                try
                {
                    Win32FsInterop.EnsureWritable(fp);
                    File.Delete(Win32FsInterop.ToLongPath(fp));
                }
                catch (UnauthorizedAccessException ex)
                {
                    permDenied = true;
                    targetOk = false;
                    errors.Add($"删除全局挂钩权限不足 ({fp}): {ex.Message}");
                }
                catch (Win32Exception ex) when (ex.NativeErrorCode == 5)
                {
                    permDenied = true;
                    targetOk = false;
                    errors.Add($"删除全局挂钩权限不足 ({fp}): {ex.Message}");
                }
                catch (Exception ex)
                {
                    targetOk = false;
                    errors.Add($"删除全局挂钩失败 ({fp}): {ex.Message}");
                }
            }

            if (!dryRun)
            {
                var pycache = Path.Combine(t.SitePackagesDir, "__pycache__");
                if (Win32FsInterop.DirectoryExistsLong(pycache))
                {
                    try
                    {
                        foreach (var fn in Directory.EnumerateFiles(Win32FsInterop.ToLongPath(pycache)))
                        {
                            var clean = Win32FsInterop.StripLongPathPrefix(fn);
                            var name = Path.GetFileName(clean);
                            if (name.StartsWith("_shadowbot_shared_hook.", StringComparison.OrdinalIgnoreCase))
                            {
                                Win32FsInterop.TryDeleteFile(clean);
                            }
                        }
                    }
                    catch
                    {
                        // Best-effort pycache cleanup.
                    }
                }
            }

            if (!anyPresent)
            {
                alreadyOk++;
            }
            else if (targetOk)
            {
                removed++;
            }
            else
            {
                if (Win32FsInterop.FileExistsLong(t.HookPyPath) && Win32FsInterop.FileExistsLong(t.HookPthPath))
                {
                    remainingTags.Add(t.PyTag);
                }
            }
        }

        return new GlobalHookActionResult(
            installDirs,
            targets.Count,
            removed,
            alreadyOk,
            permDenied,
            remainingTags.ToList(),
            errors);
    }

    public static GlobalHookActionResult RunElevated(
        bool uninstall,
        string? rootDir = null,
        string? explicitInstallDir = null,
        CancellationToken ct = default)
        => RunElevatedCore(uninstall, rootDir, explicitInstallDir, startAndWaitExitCode: null, ct: ct);

    public static Task<GlobalHookActionResult> RunElevatedAsync(
        bool uninstall,
        string? rootDir = null,
        string? explicitInstallDir = null,
        CancellationToken ct = default)
        => Task.Run(() => RunElevatedCore(uninstall, rootDir, explicitInstallDir, startAndWaitExitCode: null, ct: ct), ct);

    internal static GlobalHookActionResult RunElevatedCore(
        bool uninstall,
        string? rootDir,
        string? explicitInstallDir,
        Func<ProcessStartInfo, int?>? startAndWaitExitCode,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            return new GlobalHookActionResult(
                Array.Empty<string>(), 0, 0, 0, false, Array.Empty<string>(),
                new[] { "无法定位当前可执行文件路径 (Environment.ProcessPath 为空)。" });
        }

        // 无论调用方是否显式传入 rootDir，始终解析并传递当前用户的完整 --root 路径，
        // 避免跨账号 UAC 提权时在管理员账号下解析到错误的 %LOCALAPPDATA%\ShadowBot\shared_venv。
        var resolvedRoot = EnvSharePaths.ResolveRootDir(rootDir);
        var args = new List<string>
        {
            uninstall ? "--uninstall-hook" : "--install-hook",
            "--root",
            CommonUtil.QuoteArg(resolvedRoot),
        };
        if (!string.IsNullOrWhiteSpace(explicitInstallDir))
        {
            args.Add("--install-dir");
            args.Add(CommonUtil.QuoteArg(Path.GetFullPath(explicitInstallDir)));
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = string.Join(" ", args),
                UseShellExecute = true,
                Verb = "runas",
            };
            int? exitCode;
            if (startAndWaitExitCode is not null)
            {
                exitCode = startAndWaitExitCode(psi);
            }
            else
            {
                using var proc = Process.Start(psi);
                if (proc is null)
                {
                    exitCode = null;
                }
                else
                {
                    var sw = Stopwatch.StartNew();
                    while (!proc.WaitForExit(200))
                    {
                        if (ct.IsCancellationRequested)
                        {
                            return new GlobalHookActionResult(
                                Array.Empty<string>(), 0, 0, 0, false, Array.Empty<string>(),
                                new[] { "已取消等待管理员提权进程完成。" });
                        }
                        if (sw.Elapsed > TimeSpan.FromMinutes(5))
                        {
                            return new GlobalHookActionResult(
                                Array.Empty<string>(), 0, 0, 0, false, Array.Empty<string>(),
                                new[] { "等待管理员提权进程超时 (5 分钟)。" });
                        }
                    }
                    exitCode = proc.ExitCode;
                }
            }
            if (exitCode is null)
            {
                return new GlobalHookActionResult(
                    Array.Empty<string>(), 0, 0, 0, true, Array.Empty<string>(),
                    new[] { "提权进程启动失败。" });
            }
            var after = Inspect(resolvedRoot, explicitInstallDir);
            if (exitCode.Value == EnvShareExitCodes.Success)
            {
                return new GlobalHookActionResult(
                    after.InstallDirs,
                    after.TotalTargets,
                    uninstall ? after.TotalTargets - after.InstalledCount : after.InstalledCount,
                    0,
                    false,
                    after.ActiveTags,
                    Array.Empty<string>());
            }
            return new GlobalHookActionResult(
                after.InstallDirs,
                after.TotalTargets,
                0,
                0,
                false,
                after.ActiveTags,
                new[] { $"提权操作失败，退出码: {exitCode.Value}" });
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new GlobalHookActionResult(
                Array.Empty<string>(), 0, 0, 0, true, Array.Empty<string>(),
                new[] { "用户取消了管理员授权 (UAC)。" });
        }
        catch (Exception ex)
        {
            return new GlobalHookActionResult(
                Array.Empty<string>(), 0, 0, 0, false, Array.Empty<string>(),
                new[] { $"提权执行异常: {ex.Message}" });
        }
    }

    private static string NormalizeLf(string text) => text.Replace("\r\n", "\n").Replace("\r", "\n");
}
