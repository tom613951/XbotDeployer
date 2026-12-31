using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using System.Text;
using XbotDeployer.Core;
using XbotDeployer.Core.Ai;
using XbotDeployer.Core.EnvShare;

namespace XbotDeployer;

public partial class App : Application
{
    private const int ATTACH_PARENT_PROCESS = -1;
    private const long MaxQuietLogBytes = 256 * 1024;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int dwProcessId);

    protected override void OnStartup(StartupEventArgs e)
    {
        var parseResult = ParseCliCommand(e.Args);
        if (parseResult.IsCli)
        {
            int exitCode;
            if (!string.IsNullOrEmpty(parseResult.Error))
            {
                if (!parseResult.Args.Quiet)
                {
                    try { AttachConsole(ATTACH_PARENT_PROCESS); } catch { }
                    WriteErr($"[ERROR] {parseResult.Error}");
                }
                exitCode = EnvShareExitCodes.Error;
            }
            else
            {
                exitCode = RunCliCommand(parseResult.Args);
            }
            Shutdown(exitCode);
            return; // Skip base.OnStartup(e) so StartupUri (MainWindow.xaml) is never loaded.
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        UiTooltip.ConfigureGlobalDefaults();
        base.OnStartup(e);
    }

    private static int _handlingUnhandledException;

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        if (System.Threading.Interlocked.Exchange(ref _handlingUnhandledException, 1) != 0) return;
        try
        {
            Dialogs.Error($"程序发生未预期的界面异常：{e.Exception.Message}\n\n可尝试重新操作或重启工具。", "未捕获异常");
        }
        catch (Exception dialogEx)
        {
            try
            {
                MessageBox.Show(
                    $"程序发生未预期的界面异常：{e.Exception.Message}\n\n（提示框渲染亦失败：{dialogEx.Message}）",
                    "未捕获异常",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            catch
            {
                // Last-resort guard against recursive UI failure.
            }
        }
        finally
        {
            System.Threading.Interlocked.Exchange(ref _handlingUnhandledException, 0);
        }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        e.SetObserved();
    }

    internal enum CliMode { None, Help, Apply, InstallHook, UninstallHook, Verify, McpStdio, McpHttp }

    internal sealed class CliArgs
    {
        public CliMode Mode { get; set; } = CliMode.None;
        public bool AlsoVerify { get; set; }
        public bool Quiet { get; set; }
        public bool DryRun { get; set; }
        public bool Force { get; set; }
        public bool NoHook { get; set; }
        public bool NoHardlink { get; set; }
        public bool NoCleanCache { get; set; }
        public bool KeepPackages { get; set; }
        public bool DeepImport { get; set; }
        public int KeepLatest { get; set; } = 1;
        public string? RootDir { get; set; }
        public string? InstallDir { get; set; }
        public string? AppPrefix { get; set; }
        public int? McpPort { get; set; }
    }

    internal static McpHttpHost? SharedMcpHttpHost { get; set; }

    protected override void OnExit(ExitEventArgs e)
    {
        try { SharedMcpHttpHost?.Dispose(); } catch { }
        SharedMcpHttpHost = null;
        base.OnExit(e);
    }

    internal readonly record struct CliParseResult(bool IsCli, CliArgs Args, string? Error);

    internal static CliParseResult ParseCliCommand(string[]? args)
    {
        var parsed = new CliArgs();
        if (args is null || args.Length == 0) return new CliParseResult(false, parsed, null);

        string? error = null;
        var sawVerifyFlag = false;
        var sawAnyCliFlag = false;

        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (string.IsNullOrEmpty(a)) continue;
            var lower = a.ToLowerInvariant();
            if (lower is "--help" or "-h" or "/?") { parsed.Mode = CliMode.Help; sawAnyCliFlag = true; }
            else if (lower is "--env-share-apply" or "--env-sync") { parsed.Mode = CliMode.Apply; sawAnyCliFlag = true; }
            else if (lower == "--install-hook") { parsed.Mode = CliMode.InstallHook; sawAnyCliFlag = true; }
            else if (lower == "--uninstall-hook") { parsed.Mode = CliMode.UninstallHook; sawAnyCliFlag = true; }
            else if (lower == "--mcp-stdio") { parsed.Mode = CliMode.McpStdio; sawAnyCliFlag = true; }
            else if (lower == "--mcp-http") { parsed.Mode = CliMode.McpHttp; sawAnyCliFlag = true; }
            else if (lower == "--port")
            {
                sawAnyCliFlag = true;
                if (i + 1 >= args.Length || !int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mp) || mp is < 1 or > 65535)
                    error ??= "参数 --port 需要 1..65535 的整数。";
                else parsed.McpPort = mp;
            }
            else if (lower.StartsWith("--port=", StringComparison.Ordinal))
            {
                sawAnyCliFlag = true;
                if (!int.TryParse(a[7..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mp) || mp is < 1 or > 65535)
                    error ??= "参数 --port= 需要 1..65535 的整数。";
                else parsed.McpPort = mp;
            }
            else if (lower == "--verify") { sawVerifyFlag = true; sawAnyCliFlag = true; }
            else if (lower is "--quiet" or "-q") { parsed.Quiet = true; sawAnyCliFlag = true; }
            else if (lower == "--dry-run") { parsed.DryRun = true; sawAnyCliFlag = true; }
            else if (lower == "--force") { parsed.Force = true; sawAnyCliFlag = true; }
            else if (lower == "--no-hook") { parsed.NoHook = true; sawAnyCliFlag = true; }
            else if (lower == "--no-hardlink") { parsed.NoHardlink = true; sawAnyCliFlag = true; }
            else if (lower == "--no-clean-cache") { parsed.NoCleanCache = true; sawAnyCliFlag = true; }
            else if (lower == "--keep-packages") { parsed.KeepPackages = true; sawAnyCliFlag = true; }
            else if (lower == "--deep-import") { parsed.DeepImport = true; sawAnyCliFlag = true; }
            else if (lower == "--root")
            {
                sawAnyCliFlag = true;
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1])) { error ??= "参数 --root 缺少目录路径。"; }
                else parsed.RootDir = args[++i];
            }
            else if (lower.StartsWith("--root=", StringComparison.Ordinal))
            {
                sawAnyCliFlag = true;
                var v = a[7..];
                if (string.IsNullOrWhiteSpace(v)) error ??= "参数 --root= 缺少目录路径。";
                else parsed.RootDir = v;
            }
            else if (lower == "--install-dir")
            {
                sawAnyCliFlag = true;
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1])) { error ??= "参数 --install-dir 缺少目录路径。"; }
                else parsed.InstallDir = args[++i];
            }
            else if (lower.StartsWith("--install-dir=", StringComparison.Ordinal))
            {
                sawAnyCliFlag = true;
                var v = a[14..];
                if (string.IsNullOrWhiteSpace(v)) error ??= "参数 --install-dir= 缺少目录路径。";
                else parsed.InstallDir = v;
            }
            else if (lower == "--app")
            {
                sawAnyCliFlag = true;
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1])) { error ??= "参数 --app 缺少 UUID 前缀。"; }
                else parsed.AppPrefix = args[++i];
            }
            else if (lower.StartsWith("--app=", StringComparison.Ordinal))
            {
                sawAnyCliFlag = true;
                var v = a[6..];
                if (string.IsNullOrWhiteSpace(v)) error ??= "参数 --app= 缺少 UUID 前缀。";
                else parsed.AppPrefix = v;
            }
            else if (lower == "--keep-latest")
            {
                sawAnyCliFlag = true;
                if (i + 1 >= args.Length || !int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var kl) || kl < 1)
                {
                    error ??= "参数 --keep-latest 需要大于等于 1 的整数。";
                }
                else parsed.KeepLatest = kl;
            }
            else if (lower.StartsWith("--keep-latest=", StringComparison.Ordinal))
            {
                sawAnyCliFlag = true;
                if (!int.TryParse(a[14..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var kl2) || kl2 < 1)
                {
                    error ??= "参数 --keep-latest= 需要大于等于 1 的整数。";
                }
                else parsed.KeepLatest = kl2;
            }
            else if (a.StartsWith("--", StringComparison.Ordinal))
            {
                sawAnyCliFlag = true;
                error ??= $"未知命令行参数: {a}（使用 --help 查看用法）";
            }
        }

        if (sawVerifyFlag)
        {
            if (parsed.Mode == CliMode.None) parsed.Mode = CliMode.Verify;
            else if (parsed.Mode == CliMode.Apply) parsed.AlsoVerify = true;
        }

        if (parsed.Mode == CliMode.None && sawAnyCliFlag && error is null)
        {
            error = "缺少主操作命令（--env-share-apply / --install-hook / --uninstall-hook / --verify / --mcp-stdio / --mcp-http / --help）。";
        }

        var isCli = parsed.Mode != CliMode.None || error is not null;
        return new CliParseResult(isCli, parsed, error);
    }

    private static int RunCliCommand(CliArgs cli)
    {
        if (!cli.Quiet && cli.Mode != CliMode.McpStdio)
        {
            try { AttachConsole(ATTACH_PARENT_PROCESS); } catch { }
        }

        try
        {
            switch (cli.Mode)
            {
                case CliMode.Help:
                {
                    WriteOut("XbotDeployer CLI 用法:");
                    WriteOut("  --env-share-apply [--quiet] [--dry-run] [--force] [--verify] [--deep-import] [--no-hook] [--no-hardlink] [--no-clean-cache] [--keep-packages] [--keep-latest N] [--app UUID] [--root DIR] [--install-dir DIR]");
                    WriteOut("  --install-hook    [--dry-run] [--quiet] [--root DIR] [--install-dir DIR]");
                    WriteOut("  --uninstall-hook  [--dry-run] [--quiet] [--install-dir DIR]");
                    WriteOut("  --verify          [--deep-import] [--quiet] [--app UUID] [--root DIR] [--install-dir DIR]");
                    WriteOut("  --mcp-stdio       [--root DIR] [--install-dir DIR]   (MCP 2026-07-28 stdio 服务)");
                    WriteOut("  --mcp-http        [--port N] [--root DIR] [--install-dir DIR]   (MCP 2026-07-28 Streamable HTTP, 127.0.0.1)");
                    return EnvShareExitCodes.Success;
                }
                case CliMode.McpStdio:
                {
                    var server = CreateConfiguredMcpServer(cli.RootDir, cli.InstallDir);
                    using var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
                    using var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { NewLine = "\n", AutoFlush = true };
                    server.RunStdioAsync(stdin, stdout).GetAwaiter().GetResult();
                    return EnvShareExitCodes.Success;
                }
                case CliMode.McpHttp:
                {
                    var cfg = new AiConfigStore().Load();
                    var port = cli.McpPort ?? cfg.Agent.Mcp.Port;
                    var server = CreateConfiguredMcpServer(cli.RootDir, cli.InstallDir);
                    using var host = new McpHttpHost(server, port);
                    host.Start();
                    if (!cli.Quiet) WriteOut($"[mcp-http] listening on {host.EndpointUrl} (MCP {McpServer.LatestProtocolVersion})");
                    using var exitEvent = new System.Threading.ManualResetEventSlim(false);
                    Console.CancelKeyPress += (_, ev) => { ev.Cancel = true; exitEvent.Set(); };
                    exitEvent.Wait();
                    return EnvShareExitCodes.Success;
                }
                case CliMode.InstallHook:
                {
                    var res = GlobalHookManager.Install(cli.RootDir, cli.InstallDir, dryRun: cli.DryRun);
                    var exit = res.TotalTargets > 0 && res.Success ? EnvShareExitCodes.Success : EnvShareExitCodes.Error;
                    if (!cli.Quiet)
                    {
                        WriteOut($"[install-hook] targets={res.TotalTargets} written={res.WrittenOrRemoved} already_ok={res.AlreadyOk} perm_denied={res.PermissionDenied}");
                        foreach (var err in res.Errors) WriteErr($"[ERROR] {err}");
                        if (res.TotalTargets == 0) WriteErr("[ERROR] 未检测到影刀基础 Python 安装目录。");
                    }
                    return exit;
                }
                case CliMode.UninstallHook:
                {
                    var res = GlobalHookManager.Uninstall(cli.InstallDir, dryRun: cli.DryRun);
                    var exit = res.Success ? EnvShareExitCodes.Success : EnvShareExitCodes.Error;
                    if (!cli.Quiet)
                    {
                        WriteOut($"[uninstall-hook] targets={res.TotalTargets} removed={res.WrittenOrRemoved} already_clean={res.AlreadyOk} perm_denied={res.PermissionDenied}");
                        foreach (var err in res.Errors) WriteErr($"[ERROR] {err}");
                    }
                    return exit;
                }
                case CliMode.Verify:
                {
                    return RunVerifyCli(cli);
                }
                case CliMode.Apply:
                {
                    var options = new EnvShareApplyOptions(
                        RootDir: cli.RootDir,
                        InstallDir: cli.InstallDir,
                        AppUuidPrefix: cli.AppPrefix,
                        DryRun: cli.DryRun,
                        Force: cli.Force,
                        Quiet: cli.Quiet,
                        NoHook: cli.NoHook,
                        NoHardlink: cli.NoHardlink,
                        NoCleanCache: cli.NoCleanCache,
                        KeepLatestActivities: cli.KeepLatest,
                        KeepPackagesCache: cli.KeepPackages);
                    var res = SharedPoolEngine.ApplyAsync(options).GetAwaiter().GetResult();
                    var summary = $"[env-share-apply] exit={res.ExitCode} dry_run={res.DryRun} skipped_running={res.SkippedBecauseRunning} migrated={res.MigratedPackages} pth={res.PthFilesWritten} hl_linked={res.HardlinkLinkedFiles} hl_saved={EnvShareFormat.FormatBytes(res.HardlinkSavedBytes)} freed={EnvShareFormat.FormatBytes(res.NetFreedBytes)} errors={res.Errors.Count} warnings={res.Warnings.Count}";
                    if (!cli.Quiet)
                    {
                        WriteOut(summary);
                        foreach (var w in res.Warnings) WriteOut($"[WARN] {w}");
                        foreach (var err in res.Errors) WriteErr($"[ERROR] {err}");
                    }
                    else if (ShouldAppendQuietSyncLog(cli.Quiet, cli.DryRun, res.SkippedBecauseRunning))
                    {
                        AppendQuietSyncLog(cli.RootDir, summary);
                    }

                    if (res.ExitCode == EnvShareExitCodes.Success && cli.AlsoVerify && !res.SkippedBecauseRunning)
                    {
                        return RunVerifyCli(cli);
                    }
                    return res.ExitCode;
                }
                default:
                    return EnvShareExitCodes.Error;
            }
        }
        catch (Exception ex)
        {
            if (!cli.Quiet) WriteErr($"[FATAL] {ex.Message}");
            else if (ShouldAppendQuietSyncLog(cli.Quiet, cli.DryRun, skippedBecauseRunning: false))
            {
                AppendQuietSyncLog(cli.RootDir, $"[FATAL] {ex.Message}");
            }
            return EnvShareExitCodes.Error;
        }
    }

    private static int RunVerifyCli(CliArgs cli)
    {
        var report = EnvVerifier.VerifyAsync(cli.RootDir, cli.InstallDir, cli.AppPrefix, cli.DeepImport).GetAwaiter().GetResult();
        if (!cli.Quiet)
        {
            WriteOut($"[verify] all_passed={report.AllPassed} hook={report.HookStatus.InstalledCount}/{report.HookStatus.TotalTargets} apps={report.Apps.Count}");
            foreach (var bc in report.BareChecks)
            {
                WriteOut($"  bare [{bc.PyTag}] untouched={bc.Untouched} {(bc.Error ?? "")}".TrimEnd());
            }
            foreach (var a in report.Apps)
            {
                WriteOut($"  app {a.AppName} ({a.VenvName}) [{a.ShareMode}] passed={a.Passed} pip={a.PipOk}");
                foreach (var err in a.Errors) WriteErr($"    [ERROR] {err}");
            }
        }
        return report.AllPassed ? EnvShareExitCodes.Success : EnvShareExitCodes.Error;
    }

    internal static McpServer CreateConfiguredMcpServer(string? rootDir = null, string? installDir = null)
    {
        var store = new AiConfigStore();
        return new McpServer(() =>
        {
            var cfg = store.Load();
            var secrets = new System.Collections.Generic.List<string>();
            foreach (var p in cfg.Profiles) if (!string.IsNullOrEmpty(p.ApiKey)) secrets.Add(p.ApiKey);
            return new XbotToolContext
            {
                AgentSettings = cfg.Agent,
                ShadowBotRoot = rootDir,
                InstallDir = installDir,
                ExplicitSecrets = secrets
            };
        });
    }

    internal static bool ShouldAppendQuietSyncLog(bool quiet, bool dryRun, bool skippedBecauseRunning)
        => quiet && !dryRun && !skippedBecauseRunning;

    internal static void AppendQuietSyncLog(string? rootDir, string line)
    {
        try
        {
            var sharedRoot = EnvSharePaths.GetSharedRoot(EnvSharePaths.ResolveRootDir(rootDir));
            Directory.CreateDirectory(sharedRoot);
            var logPath = Path.Combine(sharedRoot, "sync.log");
            var entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {line}{Environment.NewLine}";
            if (File.Exists(logPath) && new FileInfo(logPath).Length > MaxQuietLogBytes)
            {
                var oldLines = File.ReadAllLines(logPath, CommonUtil.Utf8NoBom);
                var keepFrom = Math.Max(0, oldLines.Length / 2);
                var kept = string.Join(Environment.NewLine, oldLines[keepFrom..]);
                var content = string.IsNullOrEmpty(kept) ? entry : kept + Environment.NewLine + entry;
                Win32FsInterop.AtomicWriteText(logPath, content, CommonUtil.Utf8NoBom);
            }
            else
            {
                File.AppendAllText(logPath, entry, CommonUtil.Utf8NoBom);
            }
        }
        catch
        {
            // Logging must never fail scheduled sync.
        }
    }

    private static void WriteOut(string text)
    {
        try { Console.Out.WriteLine(text); } catch { }
    }

    private static void WriteErr(string text)
    {
        try { Console.Error.WriteLine(text); } catch { }
    }
}
