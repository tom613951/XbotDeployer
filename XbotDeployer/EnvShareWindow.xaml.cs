using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using XbotDeployer.Controls;
using XbotDeployer.Core.Ai;
using XbotDeployer.Core.EnvShare;

namespace XbotDeployer;

public partial class EnvShareWindow : FluentWindow
{
    private static readonly Color SuccessGlowColor = Color.FromArgb(170, 16, 156, 86);
    private static readonly Color CautionGlowColor = Color.FromArgb(170, 217, 155, 38);

    private readonly List<string> _changeSummaries = [];
    private readonly string _rootDir;

    private EnvShareScanReport? _lastReport;
    private MaintenanceTaskStatus? _lastTaskStatus;
    private CancellationTokenSource? _cts;
    private IDisposable? _shadowBotLease;
    private bool _isRunning;
    private bool _isMutating;
    private bool _suppressTaskEvents;
    private bool _customScheduleDirty;
    private bool _closeRequested;
    private bool _isClosed;

    public bool HasChanges => _changeSummaries.Count > 0;
    public IReadOnlyList<string> ChangeSummaries => _changeSummaries;

    public EnvShareWindow()
    {
        InitializeComponent();
        InitTimeSelectors();
        UiMotion.AttachCardHover(CardHook);
        UiMotion.AttachCardHover(CardProcess);
        UiMotion.AttachCardHover(CardTask);
        try
        {
            SystemThemeWatcher.Watch(this);
        }
        catch
        {
            // Theme watching is optional.
        }

        _rootDir = EnvSharePaths.ResolveRootDir();
        Loaded += EnvShareWindow_Loaded;
        Closing += EnvShareWindow_Closing;
        Closed += (_, _) =>
        {
            _isClosed = true;
            _shadowBotLease?.Dispose();
            _shadowBotLease = null;
        };
    }

    private void InitTimeSelectors()
    {
        _suppressTaskEvents = true;
        try
        {
            CmbCustomHour.Items.Clear();
            for (var h = 0; h < 24; h++)
            {
                CmbCustomHour.Items.Add(h.ToString("D2", CultureInfo.InvariantCulture));
            }
            CmbCustomMinute.Items.Clear();
            for (var m = 0; m < 60; m++)
            {
                CmbCustomMinute.Items.Add(m.ToString("D2", CultureInfo.InvariantCulture));
            }
            CmbCustomHour.SelectedIndex = 3;
            CmbCustomMinute.SelectedIndex = 0;
            UpdateScheduleOptionPanels(animate: false);
        }
        finally
        {
            _suppressTaskEvents = false;
        }
    }

    private async void EnvShareWindow_Loaded(object sender, RoutedEventArgs e)
    {
        await SafeRunAsync(async () =>
        {
            CardLog.Clear();
            UiMotion.StaggerFadeIn([TopCardsRow, CardStorage, ControlSection, CardLog], stepMs: 48, durationMs: UiMotion.NormalMs, offsetY: 10);
            AppendLog(EnvShareLogLevel.Info, $"数据根目录: {_rootDir}");
            await RunScanAsync();
        }, "初始化环境共享窗口");
    }

    private async Task SafeRunAsync(Func<Task> action, string actionName)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                AppendLog(EnvShareLogLevel.Error, $"{actionName}发生未预期异常: {ex.Message}");
                Dialogs.Error($"{actionName}失败：{ex.Message}", "操作异常");
            }
        }
    }

    private void EnvShareWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (_isMutating)
        {
            if (!_closeRequested)
            {
                var confirm = Dialogs.Confirm(
                    "当前正在执行环境优化、清理或回滚操作，强行中断可能遗留待恢复状态。\n\n是否请求安全取消并在当前步骤结束后自动关闭窗口？",
                    "任务正在执行");
                if (confirm)
                {
                    _closeRequested = true;
                    _cts?.Cancel();
                    LblStage.Text = "正在安全取消，完成后自动关闭...";
                    AppendLog(EnvShareLogLevel.Warn, "已请求安全取消，待当前步骤收敛后自动关闭窗口");
                }
            }

            e.Cancel = true;
            return;
        }

        if (_isRunning)
        {
            _cts?.Cancel();
        }
    }

    // ------------------------------------------------------------------ scan

    private async Task RunScanAsync()
    {
        if (_isRunning) return;

        if (!TryBeginOperation(mutating: false, "正在扫描影刀环境与存储分布...", requireShadowBotGate: false)) return;
        var progress = CreateProgressReporter();
        try
        {
            var token = _cts!.Token;
            var (report, storageRows, conflictRows) = await Task.Run(async () =>
            {
                var scan = await SharedPoolEngine.ScanAsync(
                    rootDir: _rootDir,
                    keepLatestActivities: 1,
                    progress: progress,
                    ct: token).ConfigureAwait(false);

                token.ThrowIfCancellationRequested();
                var rows = BuildStorageRows(scan);
                var conflicts = BuildConflictRows(scan);
                return (scan, rows, conflicts);
            }, token);

            if (_isClosed) return;

            _lastReport = report;
            ApplyHookStatus(report.HookStatus);
            ApplyProcessStatus(report);
            ApplyTaskStatus(report.TaskStatus);
            ApplyStorageOverview(report, storageRows);
            ApplyConflicts(conflictRows);

            ChkUseHardlink.IsEnabled = report.IsNtfs;
            if (!report.IsNtfs)
            {
                ChkUseHardlink.IsChecked = false;
                ChkUseHardlink.ToolTip = new TooltipInfo(
                    "NTFS 硬链接去重不可用",
                    $"当前数据目录所在卷的文件系统为 {report.Volume.FileSystemName}，仅 NTFS 卷支持文件级硬链接去重。",
                    "仍可正常使用 shared_venv 共享池与缓存清理功能。",
                    "warning");
            }
            else
            {
                ChkUseHardlink.ToolTip = new TooltipInfo(
                    "启用 NTFS 硬链接去重",
                    "对不同应用的 venv* 与 xbot_extensions 目录中内容完全一致的文件创建硬链接，共享同一份磁盘块。",
                    "单个 inode 严格限制最多 1000 条链接，保障文件系统稳定。",
                    "info");
            }

            var estTotal = report.EstimatedHardlinkSavingsBytes + report.ActivityCache.PruneBytes + report.PackageCache.TotalBytes;
            LblStage.Text = "扫描完成";
            UiMotion.Pulse(LblStage);
            UiMotion.FlashBorder(CardStorage, SuccessGlowColor);
            AppendLog(
                EnvShareLogLevel.Success,
                $"扫描完成：{report.Apps.Count} 个应用，冲突包 {conflictRows.Count} 个，预计可释放 {EnvShareFormat.FormatBytes(estTotal)}");
            if (report.StaleManifestAppCount > 0)
            {
                AppendLog(EnvShareLogLevel.Info, $"检测到 {report.StaleManifestAppCount} 条历史清单记录（对应应用目录已删除），可安全忽略");
            }
        }
        catch (OperationCanceledException)
        {
            if (!_isClosed)
            {
                LblStage.Text = "扫描已取消";
                AppendLog(EnvShareLogLevel.Warn, "扫描已取消");
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                LblStage.Text = "扫描失败";
                AppendLog(EnvShareLogLevel.Error, $"扫描失败: {ex.Message}");
            }
        }
        finally
        {
            EndOperation();
        }
    }

    private static List<StorageRow> BuildStorageRows(EnvShareScanReport report)
    {
        var venvDirs = report.Apps
            .Select(a => a.VenvDir)
            .Where(Directory.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var extDirs = report.Apps
            .Select(a => a.ExtDir)
            .Where(p => !string.IsNullOrEmpty(p) && Directory.Exists(p))
            .Select(p => p!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var sharedDirs = Directory.Exists(report.SharedRoot)
            ? new List<string> { report.SharedRoot }
            : new List<string>();

        var venvStats = venvDirs.Count > 0 ? Win32FsInterop.MeasureTreeUsage(venvDirs) : EmptyStats();
        var extStats = extDirs.Count > 0 ? Win32FsInterop.MeasureTreeUsage(extDirs) : EmptyStats();
        var sharedStats = sharedDirs.Count > 0 ? Win32FsInterop.MeasureTreeUsage(sharedDirs) : EmptyStats();

        var poolPkgCount = report.PoolPackageCounts.Values.Sum();
        var sharedNote = sharedDirs.Count == 0
            ? "尚未创建共享池"
            : $"共 {poolPkgCount} 个共享包 · 含 {sharedStats.HardlinkedFileCount:N0} 个硬链接文件";

        var hlText = report.EstimatedHardlinkSavingsBytes > 0
            ? $"~{EnvShareFormat.FormatBytes(report.EstimatedHardlinkSavingsBytes)}"
            : "0 B";

        return
        [
            new StorageRow(
                "venv*（应用虚拟环境）",
                venvStats.FileCount.ToString("N0"),
                EnvShareFormat.FormatBytes(venvStats.LogicalBytes),
                EnvShareFormat.FormatBytes(venvStats.UniqueBytes),
                "见合计*",
                $"{venvDirs.Count} 个环境 · 含 {venvStats.HardlinkedFileCount:N0} 个硬链接（含扩展包合并估算 {hlText}）",
                false,
                new TooltipInfo(
                    "venv*（各应用 Python 虚拟环境）",
                    "每个影刀应用独立的第三方库目录。优化后，多数派公共包会迁入 shared_venv，剩余重复文件通过 NTFS 硬链接共享磁盘块。",
                    $"当前共 {venvDirs.Count} 个环境，硬链接与扩展包合并估算可再释放 {hlText}。",
                    "info")),
            new StorageRow(
                "xbot_extensions（扩展包）",
                extStats.FileCount.ToString("N0"),
                EnvShareFormat.FormatBytes(extStats.LogicalBytes),
                EnvShareFormat.FormatBytes(extStats.UniqueBytes),
                "见合计*",
                $"{extDirs.Count} 个目录 · 含 {extStats.HardlinkedFileCount:N0} 个硬链接",
                false,
                new TooltipInfo(
                    "xbot_extensions（指令与扩展包目录）",
                    "存储应用引用的扩展指令包源码与资源文件。相同内容的文件会参与 NTFS 硬链接去重，不会改变任何文件路径。",
                    $"当前共 {extDirs.Count} 个目录，已去重 {extStats.HardlinkedFileCount:N0} 个文件。",
                    "info")),
            new StorageRow(
                "shared_venv（共享池）",
                sharedStats.FileCount.ToString("N0"),
                EnvShareFormat.FormatBytes(sharedStats.LogicalBytes),
                EnvShareFormat.FormatBytes(sharedStats.UniqueBytes),
                "0 B",
                sharedNote,
                false,
                new TooltipInfo(
                    "shared_venv（多应用共享依赖池）",
                    "按 Python 版本存放多数派公共第三方包与 state_manifest.json 还原清单。执行「无损回滚」时可据此将包完整复制回各个应用。",
                    sharedDirs.Count == 0 ? "执行「一键全套优化」后将自动创建。" : $"当前包含 {poolPkgCount} 个共享包。",
                    "neutral")),
            new StorageRow(
                "cache\\activities（活动缓存）",
                report.ActivityCache.TotalFiles.ToString("N0"),
                EnvShareFormat.FormatBytes(report.ActivityCache.TotalBytes),
                EnvShareFormat.FormatBytes(report.ActivityCache.TotalBytes),
                EnvShareFormat.FormatBytes(report.ActivityCache.PruneBytes),
                $"{report.ActivityCache.ActivityCount} 个活动 · 保留 {report.ActivityCache.KeepCount} / 可清 {report.ActivityCache.PruneCount} 个",
                report.ActivityCache.PruneBytes > 0,
                new TooltipInfo(
                    "cache\\activities（历史活动包缓存）",
                    "影刀下载的历史版本指令包缓存。清理时每个活动自动保留最新 1 个版本，仅删除过期旧版本以安全释放磁盘空间。",
                    report.ActivityCache.PruneBytes > 0
                        ? $"可安全清理 {report.ActivityCache.PruneCount} 个旧版本，释放 {EnvShareFormat.FormatBytes(report.ActivityCache.PruneBytes)}。"
                        : "当前无需清理。",
                    report.ActivityCache.PruneBytes > 0 ? "success" : "neutral")),
            new StorageRow(
                "cache\\packages（下载缓存）",
                report.PackageCache.TotalFiles.ToString("N0"),
                EnvShareFormat.FormatBytes(report.PackageCache.TotalBytes),
                EnvShareFormat.FormatBytes(report.PackageCache.TotalBytes),
                EnvShareFormat.FormatBytes(report.PackageCache.TotalBytes),
                report.PackageCache.TotalFiles > 0 ? "可全量清理，影刀需要时自动重下" : "当前无残留包缓存",
                report.PackageCache.TotalBytes > 0,
                new TooltipInfo(
                    "cache\\packages（安装包下载缓存）",
                    "pip / 影刀临时下载的安装压缩包（whl / zip 等）。安装完成后已不再需要，清理后如再次安装影刀会自动重新下载。",
                    report.PackageCache.TotalBytes > 0
                        ? $"可全量释放 {EnvShareFormat.FormatBytes(report.PackageCache.TotalBytes)}。"
                        : "当前目录已非常干净。",
                    report.PackageCache.TotalBytes > 0 ? "success" : "neutral"))
        ];
    }

    private static TreeUsageStats EmptyStats() => new(0, 0, 0, 0, 0);

    private static List<ConflictRow> BuildConflictRows(EnvShareScanReport report)
    {
        var rows = new List<ConflictRow>();
        foreach (var (pyTag, pkgMap) in report.VersionConflicts.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            foreach (var (pkgName, versionCounts) in pkgMap.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (versionCounts.Count <= 1) continue;
                var ordered = versionCounts
                    .OrderByDescending(kv => kv.Value)
                    .ThenByDescending(kv => kv.Key, Comparer<string>.Create((a, b) => EnvShareFormat.CompareVersions(a, b)))
                    .ToList();

                var winner = ordered[0];
                var versionsText = string.Join(", ", ordered.Select(kv => $"{kv.Key} ({kv.Value} 应用)"));
                var strategy = $"多数派 {winner.Key} 入共享池，少数派本地保留";
                rows.Add(new ConflictRow(
                    pyTag,
                    pkgName,
                    versionsText,
                    strategy,
                    new TooltipInfo(
                        $"版本冲突：{pkgName}（{pyTag}）",
                        $"分布详情：{versionsText}",
                        $"处理策略：{strategy}，不会破坏少数派应用兼容性。",
                        "warning")));
            }
        }
        return rows;
    }

    // --------------------------------------------------------- UI projectors

    private static void SetPillState(Border pill, System.Windows.Controls.TextBlock label, string text, string tone)
    {
        var (bgKey, fgKey) = tone switch
        {
            "success" => ("SystemFillColorSuccessBackgroundBrush", "SystemFillColorSuccessBrush"),
            "warning" => ("SystemFillColorCautionBackgroundBrush", "SystemFillColorCautionBrush"),
            "danger" => ("SystemFillColorCriticalBackgroundBrush", "SystemFillColorCriticalBrush"),
            "accent" => ("SubtleFillColorTertiaryBrush", "AccentTextFillColorPrimaryBrush"),
            _ => ("SubtleFillColorSecondaryBrush", "TextFillColorSecondaryBrush")
        };
        pill.SetResourceReference(Border.BackgroundProperty, bgKey);
        label.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, fgKey);
        if (label.Text != text)
        {
            label.Text = text;
            UiMotion.ScalePop(pill, 0.9, 170);
        }
    }

    private void ApplyHookStatus(GlobalHookStatus hook)
    {
        if (hook.TotalTargets == 0)
        {
            IconHookStatus.Symbol = SymbolRegular.PlugDisconnected24;
            IconHookStatus.SetResourceReference(ForegroundProperty, "SystemFillColorNeutralBrush");
            SetPillState(PillHookStatus, LblHookBadge, "未安装", "neutral");
            LblHookStatus.Text = "未检测到安装";
            LblHookDetail.Text = "未找到影刀基础 Python 目录";
            CardHook.ToolTip = new TooltipInfo(
                "全局挂钩状态：未检测到安装",
                "未在默认路径发现影刀基础 Python 目录，请确认影刀已安装。",
                "仍可查看本地数据目录与缓存占用。");
            BtnHookAction.Visibility = Visibility.Collapsed;
            return;
        }

        var tags = hook.ActiveTags.Count > 0 ? string.Join(", ", hook.ActiveTags) : "无";
        var dirList = string.Join("\n", hook.InstallDirs);
        if (hook.UpToDateCount == hook.TotalTargets)
        {
            IconHookStatus.Symbol = SymbolRegular.CheckmarkCircle24;
            IconHookStatus.SetResourceReference(ForegroundProperty, "SystemFillColorSuccessBrush");
            SetPillState(PillHookStatus, LblHookBadge, "已启用", "success");
            LblHookStatus.Text = $"已启用 ({hook.UpToDateCount}/{hook.TotalTargets})";
            LblHookDetail.Text = $"覆盖标签: {tags} · 裸 python.exe 保持隔离";
            CardHook.ToolTip = new TooltipInfo(
                "全局挂钩已全部启用",
                $"已覆盖 Python 标签：{tags}。所有影刀应用启动时自动挂载 shared_venv 共享池，裸 python.exe 保持隔离。\n扫描目录：\n{dirList}",
                $"状态正常（{hook.UpToDateCount}/{hook.TotalTargets}）。",
                "success");
            BtnHookAction.Visibility = Visibility.Collapsed;
        }
        else if (hook.InstalledCount > 0)
        {
            IconHookStatus.Symbol = SymbolRegular.Warning24;
            IconHookStatus.SetResourceReference(ForegroundProperty, "SystemFillColorCautionBrush");
            SetPillState(PillHookStatus, LblHookBadge, "待补装", "warning");
            LblHookStatus.Text = $"需补装 ({hook.UpToDateCount}/{hook.TotalTargets})";
            LblHookDetail.Text = $"已安装 {hook.InstalledCount}/{hook.TotalTargets} · 影刀升级后请补装";
            CardHook.ToolTip = new TooltipInfo(
                "影刀已升级，挂钩待补装",
                $"部分基础 Python 目录缺少最新启动钩子，建议点击「一键补装」以恢复全部应用的共享池支持。\n扫描目录：\n{dirList}",
                $"当前最新：{hook.UpToDateCount}/{hook.TotalTargets}。",
                "warning");
            BtnHookAction.Content = "一键补装";
            BtnHookAction.Appearance = ControlAppearance.Caution;
            if (BtnHookAction.Visibility != Visibility.Visible)
            {
                BtnHookAction.Visibility = Visibility.Visible;
                UiMotion.SlideReveal(BtnHookAction, 0, 170);
            }
        }
        else
        {
            IconHookStatus.Symbol = SymbolRegular.PlugDisconnected24;
            IconHookStatus.SetResourceReference(ForegroundProperty, "SystemFillColorCriticalBrush");
            SetPillState(PillHookStatus, LblHookBadge, "未启用", "danger");
            LblHookStatus.Text = $"未启用 (0/{hook.TotalTargets})";
            LblHookDetail.Text = "写入 Program Files 可能需要管理员权限";
            CardHook.ToolTip = new TooltipInfo(
                "全局挂钩尚未启用",
                $"需要在影刀基础 Python 目录中写入轻量启动钩子后，应用才能自动复用共享池。\n扫描目录：\n{dirList}",
                "点击「立即启用」安装，若无写权限会弹出 UAC 提权提示。",
                "danger");
            BtnHookAction.Content = "立即启用";
            BtnHookAction.Appearance = ControlAppearance.Primary;
            if (BtnHookAction.Visibility != Visibility.Visible)
            {
                BtnHookAction.Visibility = Visibility.Visible;
                UiMotion.SlideReveal(BtnHookAction, 0, 170);
            }
        }
    }

    private void ApplyProcessStatus(EnvShareScanReport report)
    {
        var procs = report.RunningProcesses;
        if (procs.Count == 0)
        {
            IconProcessStatus.Symbol = SymbolRegular.CheckmarkCircle24;
            IconProcessStatus.SetResourceReference(ForegroundProperty, "SystemFillColorSuccessBrush");
            SetPillState(PillProcessStatus, LblProcessBadge, "可优化", "success");
            LblProcessStatus.Text = "影刀未运行";
            LblProcessDetail.Text = $"{report.Volume.FileSystemName} · {report.Volume.VolumeRoot}（已排除本工具进程）";
            CardProcess.ToolTip = new TooltipInfo(
                "影刀运行状态：空闲安全",
                $"未检测到影刀或相关 Python 进程。数据目录位于 {report.Volume.VolumeRoot}（{report.Volume.FileSystemName}）。",
                report.IsNtfs ? "可安全执行优化、清缓存或回滚操作。" : "当前卷非 NTFS，硬链接去重将自动禁用。",
                report.IsNtfs ? "success" : "warning");
        }
        else
        {
            IconProcessStatus.Symbol = SymbolRegular.Warning24;
            IconProcessStatus.SetResourceReference(ForegroundProperty, "SystemFillColorCautionBrush");
            SetPillState(PillProcessStatus, LblProcessBadge, "运行中", "warning");
            LblProcessStatus.Text = $"运行中（{procs.Count} 个进程）";
            LblProcessDetail.Text = string.Join(", ", procs.Select(p => p.ExeName).Distinct(StringComparer.OrdinalIgnoreCase).Take(3));
            var procLines = string.Join("\n", procs.Take(8).Select(p => $"[{p.Pid}] {p.ExeName}"));
            CardProcess.ToolTip = new TooltipInfo(
                $"检测到 {procs.Count} 个影刀相关进程",
                $"正在运行的进程：\n{procLines}",
                "为防止文件锁定或数据损坏，优化、清缓存与回滚会自动中止，请退出影刀后重试。",
                "warning");
        }
    }

    private void ApplyTaskStatus(MaintenanceTaskStatus status)
    {
        _lastTaskStatus = status;
        _suppressTaskEvents = true;
        try
        {
            TglMaintenance.IsChecked = status.Installed;
            var isCustom = status.ScheduleKind is MaintenanceScheduleKind.Daily or MaintenanceScheduleKind.Weekly;
            if (status.Installed)
            {
                CmbScheduleKind.SelectedIndex = isCustom ? 1 : 0;
                if (isCustom)
                {
                    CmbCustomFreq.SelectedIndex = status.ScheduleKind == MaintenanceScheduleKind.Weekly ? 1 : 0;
                    if (MaintenanceScheduler.TryNormalizeTimeOfDay(status.TimeOfDay, out var norm))
                    {
                        SelectComboByText(CmbCustomHour, norm[..2]);
                        SelectComboByText(CmbCustomMinute, norm[3..5]);
                    }
                }
                else
                {
                    SelectOrAddLogonDelay(status.Delay);
                }
            }

            _customScheduleDirty = false;
            UpdateScheduleOptionPanels(animate: false);
            RefreshApplyCustomButtonState();

            if (!status.Installed)
            {
                SetPillState(PillTaskStatus, LblTaskBadge, "未启用", "neutral");
                LblTaskDetail.Text = string.IsNullOrEmpty(status.Error)
                    ? "未注册计划任务（切换右上角开关即可启用）"
                    : $"查询失败: {status.Error}";
                CardTask.ToolTip = new TooltipInfo(
                    "后台静默自维护（未启用）",
                    "开启开关后会创建当前用户级 Windows 计划任务，在「开机登录时」或「自定义时间」静默执行共享去重与缓存清理。",
                    string.IsNullOrEmpty(status.Error) ? "支持随时关闭并彻底移除。" : $"上次查询错误：{status.Error}",
                    string.IsNullOrEmpty(status.Error) ? "info" : "warning");
                BtnMigrateTask.Visibility = Visibility.Collapsed;
            }
            else if (status.PointsToCurrentExe)
            {
                var schedText = FormatScheduleKind(status);
                SetPillState(PillTaskStatus, LblTaskBadge, "已启用", "success");
                LblTaskDetail.Text = $"已启用 · 指向当前程序 · {schedText}";
                CardTask.ToolTip = new TooltipInfo(
                    "后台静默自维护（已启用）",
                    $"任务名：{status.TaskName}\n触发规则：{schedText}\n命令：{status.Command}\n参数：{status.Arguments}",
                    "若执行时检测到影刀正在运行会自动跳过。",
                    "success");
                BtnMigrateTask.Visibility = Visibility.Collapsed;
            }
            else if (status.PointsToLegacyPython)
            {
                var schedText = FormatScheduleKind(status);
                SetPillState(PillTaskStatus, LblTaskBadge, "旧脚本", "warning");
                LblTaskDetail.Text = $"指向外部旧脚本 · {schedText}";
                CardTask.ToolTip = new TooltipInfo(
                    "检测到外部旧脚本计划任务",
                    $"当前命令：{status.Command}\n参数：{status.Arguments}",
                    "建议点击「切换」改由当前 XbotDeployer.exe 接管。",
                    "warning");
                if (BtnMigrateTask.Visibility != Visibility.Visible)
                {
                    BtnMigrateTask.Visibility = Visibility.Visible;
                    UiMotion.SlideReveal(BtnMigrateTask, 0, 160);
                }
            }
            else
            {
                var schedText = FormatScheduleKind(status);
                SetPillState(PillTaskStatus, LblTaskBadge, "其他路径", "warning");
                LblTaskDetail.Text = $"已安装（其他路径） · {schedText}";
                CardTask.ToolTip = new TooltipInfo(
                    "计划任务指向其他路径",
                    $"当前命令：{status.Command}\n参数：{status.Arguments}",
                    "点击「切换」可将任务更新为当前 XbotDeployer.exe。",
                    "warning");
                if (BtnMigrateTask.Visibility != Visibility.Visible)
                {
                    BtnMigrateTask.Visibility = Visibility.Visible;
                    UiMotion.SlideReveal(BtnMigrateTask, 0, 160);
                }
            }
        }
        finally
        {
            _suppressTaskEvents = false;
        }
    }

    private void UpdateScheduleOptionPanels(bool animate)
    {
        var isCustom = IsCustomScheduleSelected();
        var targetShow = isCustom ? (UIElement)PanelCustomOptions : PanelOnLogonOptions;
        var targetHide = isCustom ? (UIElement)PanelOnLogonOptions : PanelCustomOptions;
        var wasHidden = targetShow.Visibility != Visibility.Visible;

        targetHide.Visibility = Visibility.Collapsed;
        targetShow.Visibility = Visibility.Visible;
        if (animate && wasHidden)
        {
            UiMotion.SlideReveal(targetShow, offsetY: -5, durationMs: 180);
        }
    }

    private void RefreshApplyCustomButtonState()
    {
        if (_customScheduleDirty)
        {
            BtnApplyCustomSchedule.Appearance = ControlAppearance.Primary;
            BtnApplyCustomSchedule.Content = TglMaintenance.IsChecked == true ? "应用" : "启用并应用";
            BtnApplyCustomSchedule.IsEnabled = !_isRunning;
        }
        else
        {
            BtnApplyCustomSchedule.Appearance = ControlAppearance.Secondary;
            BtnApplyCustomSchedule.Content = TglMaintenance.IsChecked == true ? "已应用" : "启用并应用";
            BtnApplyCustomSchedule.IsEnabled = !_isRunning && TglMaintenance.IsChecked != true;
        }
    }

    private void SelectOrAddLogonDelay(string? isoDelay)
    {
        var normalized = MaintenanceScheduler.TryParseDelaySeconds(isoDelay, out var secs)
            ? MaintenanceScheduler.FormatIsoDelay(secs)
            : EnvShareConstants.DefaultLogonDelay;

        for (var i = 0; i < CmbLogonDelay.Items.Count; i++)
        {
            if (CmbLogonDelay.Items[i] is ComboBoxItem item && string.Equals(item.Tag as string, normalized, StringComparison.OrdinalIgnoreCase))
            {
                CmbLogonDelay.SelectedIndex = i;
                return;
            }
        }

        var customItem = new ComboBoxItem
        {
            Tag = normalized,
            Content = $"{MaintenanceScheduler.FormatDelayDisplay(normalized)}（自定义）"
        };
        CmbLogonDelay.Items.Add(customItem);
        CmbLogonDelay.SelectedItem = customItem;
    }

    private static void SelectComboByText(ComboBox combo, string text)
    {
        for (var i = 0; i < combo.Items.Count; i++)
        {
            if (string.Equals(combo.Items[i]?.ToString(), text, StringComparison.Ordinal))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
    }

    private static string FormatScheduleKind(MaintenanceTaskStatus status) => status.ScheduleKind switch
    {
        MaintenanceScheduleKind.OnLogon => FormatDelaySummary(status.Delay),
        MaintenanceScheduleKind.Daily => string.IsNullOrEmpty(status.TimeOfDay) ? "每日定时" : $"每日 {status.TimeOfDay}",
        MaintenanceScheduleKind.Weekly => string.IsNullOrEmpty(status.TimeOfDay) ? "每周一定时" : $"每周一 {status.TimeOfDay}",
        _ => "自定义触发"
    };

    private static string FormatDelaySummary(string? delay)
    {
        if (string.IsNullOrWhiteSpace(delay)) return "开机登录时（立即）";
        var display = MaintenanceScheduler.FormatDelayDisplay(delay);
        return display == "立即" ? "开机登录时（立即）" : $"开机登录时（延迟 {display}）";
    }

    private void ApplyStorageOverview(EnvShareScanReport report, List<StorageRow> rows)
    {
        GridStorage.ItemsSource = null;
        GridStorage.ItemsSource = rows;

        var sharedCount = report.Apps.Count(a => a.SharedAttached);
        var poolPkgs = report.PoolPackageCounts.Values.Sum();
        LblOverviewMeta.Text = $"应用 {report.Apps.Count}（已接入 {sharedCount}）· 共享包 {poolPkgs} · 清单 {report.ManifestAppCount}";
        LblRootInfo.Text = $"{report.RootDir} ({report.Volume.FileSystemName})";
        LblRootInfo.ToolTip = new TooltipInfo(
            "影刀数据根目录",
            $"数据目录：{report.RootDir}\n共享池：{report.SharedRoot}\n所属卷：{report.Volume.VolumeRoot}（{report.Volume.FileSystemName}）");

        var cacheTotal = report.ActivityCache.TotalBytes + report.PackageCache.TotalBytes;
        var estTotal = report.EstimatedHardlinkSavingsBytes + report.ActivityCache.PruneBytes + report.PackageCache.TotalBytes;

        LblCoreUsage.Text = $"{EnvShareFormat.FormatBytes(report.Usage.LogicalBytes)} → {EnvShareFormat.FormatBytes(report.Usage.UniqueBytes)}";
        LblCoreUsage.ToolTip = new TooltipInfo(
            "核心环境磁盘占用（去重前后）",
            $"逻辑总大小：{EnvShareFormat.FormatBytes(report.Usage.LogicalBytes)}\n真实 NTFS 占用：{EnvShareFormat.FormatBytes(report.Usage.UniqueBytes)}\n硬链接文件数：{report.Usage.HardlinkedFileCount:N0}\n跳过重解析点：{report.Usage.ReparseSkippedCount:N0}");
        LblCacheTotal.Text = EnvShareFormat.FormatBytes(cacheTotal);
        LblCacheTotal.ToolTip = new TooltipInfo(
            "缓存占用明细",
            $"活动缓存：{EnvShareFormat.FormatBytes(report.ActivityCache.TotalBytes)}（可清 {EnvShareFormat.FormatBytes(report.ActivityCache.PruneBytes)}）\n包下载缓存：{EnvShareFormat.FormatBytes(report.PackageCache.TotalBytes)}");
        LblEstimatedSavings.Text = EnvShareFormat.FormatBytes(estTotal);
        PillSavings.SetResourceReference(Border.BackgroundProperty,
            estTotal > 0 ? "SystemFillColorSuccessBackgroundBrush" : "SubtleFillColorSecondaryBrush");
        LblEstimatedSavings.SetResourceReference(ForegroundProperty,
            estTotal > 0 ? "SystemFillColorSuccessBrush" : "TextFillColorSecondaryBrush");
        UiMotion.ScalePop(PillSavings, 0.92, 190);
        PillSavings.ToolTip = new TooltipInfo(
            "预计可释放空间明细",
            $"硬链接预估释放：{EnvShareFormat.FormatBytes(report.EstimatedHardlinkSavingsBytes)}\n旧活动缓存可清：{EnvShareFormat.FormatBytes(report.ActivityCache.PruneBytes)}\n下载包缓存可清：{EnvShareFormat.FormatBytes(report.PackageCache.TotalBytes)}",
            "不含后续新增共享包去重带来的额外节省。",
            estTotal > 0 ? "success" : "neutral");
    }

    private void ApplyConflicts(List<ConflictRow> rows)
    {
        if (rows.Count == 0)
        {
            IconConflicts.Symbol = SymbolRegular.CheckmarkCircle24;
            IconConflicts.SetResourceReference(ForegroundProperty, "SystemFillColorSuccessBrush");
            LblConflictsHeader.Text = "跨应用版本冲突与本地保留策略（0 项）";
            LblNoConflicts.Visibility = Visibility.Visible;
            GridConflicts.Visibility = Visibility.Collapsed;
            GridConflicts.ItemsSource = null;
        }
        else
        {
            IconConflicts.Symbol = SymbolRegular.Warning24;
            IconConflicts.SetResourceReference(ForegroundProperty, "SystemFillColorCautionBrush");
            LblConflictsHeader.Text = $"跨应用版本冲突与本地保留策略（{rows.Count} 个冲突包 — 多数派入池，少数派本地保留）";
            LblNoConflicts.Visibility = Visibility.Collapsed;
            GridConflicts.Visibility = Visibility.Visible;
            GridConflicts.ItemsSource = null;
            GridConflicts.ItemsSource = rows;
        }
    }

    // --------------------------------------------------------- button clicks

    private async void BtnRescan_Click(object sender, RoutedEventArgs e)
        => await SafeRunAsync(RunScanAsync, "重新扫描");

    private async void BtnApply_Click(object sender, RoutedEventArgs e)
        => await SafeRunAsync(RunApplyAsync, "一键全套优化");

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        if (!_isRunning) return;
        BtnCancel.IsEnabled = false;
        LblStage.Text = "正在取消...";
        AppendLog(EnvShareLogLevel.Warn, "正在请求取消当前操作...");
        _cts?.Cancel();
    }

    private async void BtnHookAction_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        await SafeRunAsync(InstallHookInteractiveAsync, "安装全局挂钩");
    }

    private async void TglMaintenance_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressTaskEvents || _isRunning) return;
        await SafeRunAsync(async () =>
        {
            var enable = TglMaintenance.IsChecked == true;
            if (enable)
            {
                await InstallMaintenanceTaskAsync(BuildCurrentTaskOptions(), confirmLegacyOverwrite: true);
            }
            else
            {
                if (_lastTaskStatus is { Installed: true, PointsToLegacyPython: true })
                {
                    var ok = Dialogs.Confirm(
                        $"当前计划任务 {EnvShareConstants.ScheduledTaskName} 指向外部旧脚本：\n{_lastTaskStatus.Command}\n{_lastTaskStatus.Arguments}\n\n确定将其关闭并删除吗？",
                        "确认移除旧脚本计划任务");
                    if (!ok)
                    {
                        ApplyTaskStatus(_lastTaskStatus);
                        return;
                    }
                }
                await UninstallMaintenanceTaskAsync();
            }
        }, "切换后台自维护计划任务");
    }

    private async void CmbScheduleKind_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressTaskEvents || !IsLoaded) return;
        UpdateScheduleOptionPanels(animate: true);
        _customScheduleDirty = IsCustomScheduleSelected();
        RefreshApplyCustomButtonState();

        if (_isRunning || TglMaintenance.IsChecked != true) return;
        await SafeRunAsync(() => InstallMaintenanceTaskAsync(BuildCurrentTaskOptions(), confirmLegacyOverwrite: true), "更新计划任务策略");
    }

    private async void CmbLogonDelay_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressTaskEvents || !IsLoaded || _isRunning) return;
        if (IsCustomScheduleSelected() || TglMaintenance.IsChecked != true) return;
        await SafeRunAsync(() => InstallMaintenanceTaskAsync(BuildCurrentTaskOptions(), confirmLegacyOverwrite: true), "更新开机延迟");
    }

    private void CustomScheduleInput_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressTaskEvents || !IsLoaded) return;
        if (!IsCustomScheduleSelected()) return;

        _customScheduleDirty = true;
        RefreshApplyCustomButtonState();
        UiMotion.ScalePop(BtnApplyCustomSchedule, 0.92, 160);
        if (TglMaintenance.IsChecked == true)
        {
            LblTaskDetail.Text = $"待应用：{GetCustomFrequencyLabel()} {GetSelectedCustomTime()}（点击「应用」生效）";
        }
    }

    private async void BtnApplyCustomSchedule_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        await SafeRunAsync(() => InstallMaintenanceTaskAsync(BuildCurrentTaskOptions(), confirmLegacyOverwrite: true), "应用自定义计划时间");
    }

    private async void BtnMigrateTask_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        await SafeRunAsync(() => InstallMaintenanceTaskAsync(BuildCurrentTaskOptions(), confirmLegacyOverwrite: true), "切换计划任务");
    }

    private async void BtnVerify_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        await SafeRunAsync(RunVerifyAsync, "深度健康验证");
    }

    private async void BtnCleanCacheOnly_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        await SafeRunAsync(RunCleanCacheAsync, "清理影刀缓存");
    }

    private async void BtnRollback_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        await SafeRunAsync(RunRollbackInteractiveAsync, "无损回滚");
    }

    // ------------------------------------------------------------- workflows

    private async Task InstallHookInteractiveAsync()
    {
        if (!TryBeginOperation(mutating: true, "正在安装/补装全局挂钩...", requireShadowBotGate: true)) return;
        var promptElevate = false;
        var shouldRescan = false;
        try
        {
            var apps = _lastReport?.Apps;
            var result = await Task.Run(() => GlobalHookManager.Install(rootDir: _rootDir, discoveredApps: apps));
            if (_isClosed) return;

            if (result.PermissionDenied)
            {
                promptElevate = true;
                return;
            }

            if (result.Success)
            {
                var msg = $"全局挂钩已就绪（写入 {result.WrittenOrRemoved}，已最新 {result.AlreadyOk}）";
                RecordChange(msg, appsAffected: false, hookAffected: true);
                AppendLog(EnvShareLogLevel.Success, msg);
                UiMotion.FlashBorder(CardHook, SuccessGlowColor);
                shouldRescan = true;
            }
            else
            {
                foreach (var err in result.Errors)
                {
                    AppendLog(EnvShareLogLevel.Error, $"挂钩安装错误: {err}");
                }
                shouldRescan = true;
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed) AppendLog(EnvShareLogLevel.Error, $"挂钩安装异常: {ex.Message}");
        }
        finally
        {
            EndOperation();
        }

        if (_isClosed || _closeRequested) return;

        if (promptElevate)
        {
            var elevate = Dialogs.Confirm(
                "写入影刀安装目录（Program Files）需要管理员权限。\n\n是否立即通过系统 UAC 提权执行全局挂钩补装？",
                "需要管理员权限");
            if (elevate)
            {
                await RunElevatedHookAsync(uninstall: false);
            }
            else
            {
                AppendLog(EnvShareLogLevel.Warn, "已取消 UAC 提权，全局挂钩未更新");
            }
            return;
        }

        if (shouldRescan)
        {
            await RunScanAsync();
        }
    }

    private async Task RunElevatedHookAsync(bool uninstall, bool cleanupSharedRootAfterUninstall = false)
    {
        if (!TryBeginOperation(mutating: true, uninstall ? "正在请求提权卸载全局挂钩..." : "正在请求提权安装全局挂钩...", requireShadowBotGate: true)) return;
        try
        {
            var token = _cts!.Token;
            var actionLabel = uninstall ? "卸载" : "安装";
            var result = await GlobalHookManager.RunElevatedAsync(uninstall: uninstall, rootDir: _rootDir, ct: token);
            if (_isClosed) return;

            if (result.Success)
            {
                var msg = $"已通过管理员权限完成全局挂钩{actionLabel}";
                RecordChange(msg, appsAffected: false, hookAffected: true);
                AppendLog(EnvShareLogLevel.Success, msg);
                UiMotion.FlashBorder(CardHook, SuccessGlowColor);

                if (uninstall && cleanupSharedRootAfterUninstall)
                {
                    var (deleted, delErr) = await Task.Run(() => SharedPoolEngine.TryDeleteSharedRootIfSafe(_rootDir), token);
                    if (deleted)
                    {
                        AppendLog(EnvShareLogLevel.Success, "已同步清理残留共享池 shared_venv 目录，全部回滚彻底完成。");
                        RecordChange("已清理 shared_venv 共享池", appsAffected: true, hookAffected: false);
                    }
                    else if (!string.IsNullOrEmpty(delErr))
                    {
                        AppendLog(EnvShareLogLevel.Warn, $"共享池清理提示: {delErr}");
                    }
                }
            }
            else if (result.PermissionDenied)
            {
                AppendLog(EnvShareLogLevel.Warn, $"用户取消了 UAC 提权，全局挂钩未{actionLabel}");
            }
            else
            {
                foreach (var err in result.Errors)
                {
                    AppendLog(EnvShareLogLevel.Error, $"提权{actionLabel}失败: {err}");
                }
            }
        }
        catch (Win32Exception wex) when (wex.NativeErrorCode == 1223)
        {
            if (!_isClosed) AppendLog(EnvShareLogLevel.Warn, "用户取消了 UAC 提权请求");
        }
        catch (Exception ex)
        {
            if (!_isClosed) AppendLog(EnvShareLogLevel.Error, $"提权执行异常: {ex.Message}");
        }
        finally
        {
            EndOperation();
        }

        if (!_isClosed && !_closeRequested)
        {
            await RunScanAsync();
        }
    }

    private async Task InstallMaintenanceTaskAsync(MaintenanceTaskOptions options, bool confirmLegacyOverwrite)
    {
        if (confirmLegacyOverwrite && _lastTaskStatus is { Installed: true, PointsToLegacyPython: true })
        {
            var ok = Dialogs.Confirm(
                $"当前计划任务 {EnvShareConstants.ScheduledTaskName} 仍指向外部旧脚本：\n{_lastTaskStatus.Command}\n{_lastTaskStatus.Arguments}\n\n确定将其切换为当前 XbotDeployer.exe 静默执行吗？",
                "切换计划任务");
            if (!ok)
            {
                ApplyTaskStatus(_lastTaskStatus);
                return;
            }
        }

        if (!TryBeginOperation(mutating: true, "正在更新后台静默自维护计划任务...", requireShadowBotGate: false)) return;
        try
        {
            var token = _cts!.Token;
            var (result, status) = await Task.Run(() =>
            {
                var res = MaintenanceScheduler.Install(options, token);
                var st = MaintenanceScheduler.QueryStatus(token);
                return (res, st);
            }, token);
            if (_isClosed) return;

            ApplyTaskStatus(status);
            if (result.Success)
            {
                var msg = $"后台自维护计划任务已更新：{FormatScheduleKind(status)}";
                RecordChange(msg, appsAffected: false, hookAffected: false);
                AppendLog(EnvShareLogLevel.Success, string.IsNullOrWhiteSpace(result.Message) ? msg : result.Message);
                LblStage.Text = "计划任务已更新";
                UiMotion.FlashBorder(CardTask, SuccessGlowColor);
            }
            else
            {
                AppendLog(EnvShareLogLevel.Error, $"更新计划任务失败: {result.Error ?? result.Message}");
                UiMotion.FlashBorder(CardTask, CautionGlowColor);
                Dialogs.Error(result.Error ?? result.Message, "计划任务更新失败");
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                AppendLog(EnvShareLogLevel.Error, $"更新计划任务异常: {ex.Message}");
                if (_lastTaskStatus is not null) ApplyTaskStatus(_lastTaskStatus);
            }
        }
        finally
        {
            EndOperation();
        }
    }

    private async Task UninstallMaintenanceTaskAsync()
    {
        if (!TryBeginOperation(mutating: true, "正在移除后台静默自维护计划任务...", requireShadowBotGate: false)) return;
        try
        {
            var token = _cts!.Token;
            var (result, status) = await Task.Run(() =>
            {
                var res = MaintenanceScheduler.Uninstall(token);
                var st = MaintenanceScheduler.QueryStatus(token);
                return (res, st);
            }, token);
            if (_isClosed) return;

            ApplyTaskStatus(status);
            if (result.Success)
            {
                var msg = $"已关闭并移除计划任务 {EnvShareConstants.ScheduledTaskName}";
                RecordChange(msg, appsAffected: false, hookAffected: false);
                AppendLog(EnvShareLogLevel.Success, msg);
                LblStage.Text = "计划任务已移除";
            }
            else
            {
                AppendLog(EnvShareLogLevel.Error, $"移除计划任务失败: {result.Error ?? result.Message}");
                Dialogs.Error(result.Error ?? result.Message, "移除计划任务失败");
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                AppendLog(EnvShareLogLevel.Error, $"移除计划任务异常: {ex.Message}");
                if (_lastTaskStatus is not null) ApplyTaskStatus(_lastTaskStatus);
            }
        }
        finally
        {
            EndOperation();
        }
    }

    private async Task RunApplyAsync()
    {
        if (_isRunning) return;

        var options = new EnvShareApplyOptions(
            RootDir: _rootDir,
            DryRun: false,
            NoHook: ChkIncludeHook.IsChecked != true,
            NoHardlink: ChkUseHardlink.IsChecked != true,
            NoCleanCache: ChkCleanCache.IsChecked != true,
            KeepLatestActivities: 1,
            KeepPackagesCache: false);

        if (!TryBeginOperation(mutating: true, "正在执行一键全套优化...", requireShadowBotGate: true)) return;
        var progress = CreateProgressReporter();
        var shouldRescan = false;
        var promptElevateHook = false;

        try
        {
            var token = _cts!.Token;
            var result = await SharedPoolEngine.ApplyAsync(options, progress, token);
            if (_isClosed) return;

            if (result.SkippedBecauseRunning || result.ExitCode == EnvShareExitCodes.ShadowBotRunning)
            {
                LblStage.Text = "影刀正在运行，已安全中止";
                AppendLog(EnvShareLogLevel.Warn, "检测到影刀或其 Python 进程正在运行，已跳过改动。请先退出影刀后重试。");
                UiMotion.FlashBorder(CardProcess, CautionGlowColor);
                Dialogs.Warn("检测到影刀或其 Python 进程正在运行，为保证环境安全已中止执行。\n请退出影刀客户端后重试。", "影刀正在运行");
                return;
            }

            if (result.ExitCode == EnvShareExitCodes.Cancelled)
            {
                LblStage.Text = "操作已取消";
                AppendLog(EnvShareLogLevel.Warn, "优化操作已取消");
                shouldRescan = true;
                return;
            }

            var netText = result.NetFreedBytes >= 0
                ? $"净释放 {EnvShareFormat.FormatBytes(result.NetFreedBytes)}"
                : $"净变化 {EnvShareFormat.FormatBytes(result.NetFreedBytes)}（新增占用）";
            var summary = $"迁移包 {result.MigratedPackages}（新入池 {result.CopiedToPoolPackages}），冲突本地保留 {result.SkippedConflicts}，" +
                          $"硬链接 {result.HardlinkLinkedFiles}（省 {EnvShareFormat.FormatBytes(result.HardlinkSavedBytes)}），" +
                          $"缓存清理 {EnvShareFormat.FormatBytes(result.CacheResult?.TotalFreedBytes ?? 0)}，{netText}";

            foreach (var warn in result.Warnings)
            {
                AppendLog(EnvShareLogLevel.Warn, warn);
            }
            foreach (var err in result.Errors)
            {
                AppendLog(EnvShareLogLevel.Error, err);
            }

            if (result.ExitCode == EnvShareExitCodes.Success && result.Errors.Count == 0)
            {
                AppendLog(EnvShareLogLevel.Success, summary);
                LblStage.Text = "全套优化完成";
                UiMotion.FlashBorder(CardStorage, SuccessGlowColor);
                RecordChange(summary, appsAffected: true, hookAffected: true);
            }
            else
            {
                AppendLog(EnvShareLogLevel.Warn, summary + $"（ExitCode={result.ExitCode}，错误 {result.Errors.Count} 项）");
                LblStage.Text = "执行完成（存在告警/错误）";
                if (result.MigratedPackages > 0 || result.HardlinkLinkedFiles > 0 || (result.CacheResult?.TotalFreedBytes ?? 0) > 0)
                {
                    RecordChange(summary, appsAffected: true, hookAffected: true);
                }
            }

            if (result.HookResult is { PermissionDenied: true })
            {
                promptElevateHook = true;
            }

            shouldRescan = true;
        }
        catch (OperationCanceledException)
        {
            if (!_isClosed)
            {
                LblStage.Text = "操作已取消";
                AppendLog(EnvShareLogLevel.Warn, "优化操作已取消");
                shouldRescan = true;
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                LblStage.Text = "执行失败";
                AppendLog(EnvShareLogLevel.Error, $"执行优化失败: {ex.Message}");
            }
        }
        finally
        {
            EndOperation();
        }

        if (_isClosed || _closeRequested) return;

        if (promptElevateHook)
        {
            var elevate = Dialogs.Confirm(
                "主体优化已执行完毕，但写入影刀安装目录（Program Files）的全局挂钩需要管理员权限。\n\n是否立即通过系统 UAC 提权补装全局挂钩？",
                "需要管理员权限");
            if (elevate)
            {
                await RunElevatedHookAsync(uninstall: false);
                return;
            }
        }

        if (shouldRescan)
        {
            await RunScanAsync();
        }
    }

    private async Task RunVerifyAsync()
    {
        if (!TryBeginOperation(mutating: false, "正在执行深度健康验证...", requireShadowBotGate: false)) return;
        var progress = CreateProgressReporter();
        try
        {
            var token = _cts!.Token;
            var report = await EnvVerifier.VerifyAsync(rootDir: _rootDir, deepImport: true, progress: progress, ct: token);
            if (_isClosed) return;

            AppendLog(
                report.HookStatus.UpToDateCount == report.HookStatus.TotalTargets && report.HookStatus.TotalTargets > 0
                    ? EnvShareLogLevel.Success
                    : EnvShareLogLevel.Warn,
                $"全局挂钩：{report.HookStatus.UpToDateCount}/{report.HookStatus.TotalTargets} 最新");

            foreach (var bare in report.BareChecks)
            {
                var detail = bare.Untouched ? "未被污染" : (bare.Error ?? "异常");
                AppendLog(bare.Untouched ? EnvShareLogLevel.Success : EnvShareLogLevel.Error, $"裸 Python [{bare.PyTag}]: {detail}");
            }

            var passedApps = 0;
            foreach (var app in report.Apps)
            {
                if (app.Passed) passedApps++;
                var importsOk = app.ImportResults.Count(i => i.Ok);
                var level = app.Passed ? EnvShareLogLevel.Success : EnvShareLogLevel.Error;
                AppendLog(
                    level,
                    $"应用 [{app.AppName}] ({app.VenvName}, {app.ShareMode}): {(app.Passed ? "通过" : "失败")} | sys.path={app.SysPathOrderOk} | pip={(app.PipOk ? app.PipVersion ?? "OK" : "FAIL")} | 深度导入 {importsOk}/{app.ImportResults.Count}");
                foreach (var err in app.Errors)
                {
                    AppendLog(EnvShareLogLevel.Error, $"  错误: {err}");
                }
                foreach (var warn in app.Warnings)
                {
                    AppendLog(EnvShareLogLevel.Warn, $"  告警: {warn}");
                }
            }

            LblStage.Text = report.AllPassed ? "深度健康验证全部通过" : "深度健康验证发现问题";
            UiMotion.FlashBorder(CardStorage, report.AllPassed ? SuccessGlowColor : CautionGlowColor);
            AppendLog(
                report.AllPassed ? EnvShareLogLevel.Success : EnvShareLogLevel.Warn,
                $"验证汇总：{passedApps}/{report.Apps.Count} 个应用通过，整体状态: {(report.AllPassed ? "全部通过" : "存在异常")}");
        }
        catch (OperationCanceledException)
        {
            if (!_isClosed)
            {
                LblStage.Text = "验证已取消";
                AppendLog(EnvShareLogLevel.Warn, "深度健康验证已取消");
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                LblStage.Text = "验证失败";
                AppendLog(EnvShareLogLevel.Error, $"深度健康验证异常: {ex.Message}");
            }
        }
        finally
        {
            EndOperation();
        }
    }

    private async Task RunCleanCacheAsync()
    {
        if (!TryBeginOperation(mutating: true, "正在清理影刀活动与包下载缓存...", requireShadowBotGate: true)) return;
        var progress = CreateProgressReporter();
        var shouldRescan = false;
        try
        {
            var token = _cts!.Token;
            var result = await SharedPoolEngine.CleanCacheAsync(
                new CacheCleanOptions(RootDir: _rootDir, KeepLatestActivities: 1, KeepPackagesCache: false),
                progress,
                token);
            if (_isClosed) return;

            if (result.SkippedBecauseRunning || result.ExitCode == EnvShareExitCodes.ShadowBotRunning)
            {
                LblStage.Text = "影刀正在运行，已跳过清理";
                AppendLog(EnvShareLogLevel.Warn, "检测到影刀正在运行，已跳过缓存清理");
                UiMotion.FlashBorder(CardProcess, CautionGlowColor);
                Dialogs.Warn("检测到影刀正在运行，请退出影刀后再执行缓存清理。", "影刀正在运行");
                return;
            }

            foreach (var err in result.Errors)
            {
                AppendLog(EnvShareLogLevel.Error, err);
            }

            var msg = $"缓存清理完成：活动包删除 {result.ActivitiesDeleted} 个（保留 {result.ActivitiesKept}），包缓存删除 {result.PackagesDeleted} 个，共释放 {EnvShareFormat.FormatBytes(result.TotalFreedBytes)}";
            AppendLog(result.Errors.Count == 0 ? EnvShareLogLevel.Success : EnvShareLogLevel.Warn, msg);
            LblStage.Text = "缓存清理完成";
            UiMotion.FlashBorder(CardStorage, SuccessGlowColor);
            RecordChange(msg, appsAffected: false, hookAffected: false);
            shouldRescan = true;
        }
        catch (OperationCanceledException)
        {
            if (!_isClosed)
            {
                LblStage.Text = "缓存清理已取消";
                AppendLog(EnvShareLogLevel.Warn, "缓存清理已取消");
                shouldRescan = true;
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                LblStage.Text = "缓存清理失败";
                AppendLog(EnvShareLogLevel.Error, $"缓存清理异常: {ex.Message}");
            }
        }
        finally
        {
            EndOperation();
        }

        if (!_isClosed && !_closeRequested && shouldRescan)
        {
            await RunScanAsync();
        }
    }

    private async Task RunRollbackInteractiveAsync()
    {
        var dlgResult = ShowRollbackDialog();
        if (dlgResult is null) return;

        var options = new RollbackOptions(
            RootDir: _rootDir,
            AppUuidPrefix: dlgResult.All ? null : dlgResult.AppUuidPrefix,
            All: dlgResult.All,
            RemoveHook: dlgResult.All || dlgResult.RemoveHook,
            BreakHardlinks: dlgResult.BreakHardlinks);

        if (!TryBeginOperation(mutating: true, "正在执行无损回滚...", requireShadowBotGate: true)) return;
        var progress = CreateProgressReporter();
        var shouldRescan = false;
        var promptElevateUninstall = false;
        var canCleanupSharedPoolAfterElevate = false;

        try
        {
            var token = _cts!.Token;
            var result = await SharedPoolEngine.RollbackAsync(options, progress, token);
            if (_isClosed) return;

            if (result.ExitCode == EnvShareExitCodes.ShadowBotRunning)
            {
                LblStage.Text = "影刀正在运行，已中止回滚";
                AppendLog(EnvShareLogLevel.Warn, "检测到影刀正在运行，已中止回滚。请先退出影刀后重试。");
                UiMotion.FlashBorder(CardProcess, CautionGlowColor);
                Dialogs.Warn("检测到影刀正在运行，请退出影刀后再执行回滚。", "影刀正在运行");
                return;
            }

            foreach (var err in result.Errors)
            {
                AppendLog(EnvShareLogLevel.Error, err);
            }

            var msg = $"目标应用 {result.TargetApps}，恢复包 {result.RestoredPackages}（{result.RestoredFiles} 文件），" +
                      $"保留本地覆盖 {result.KeptLocalOverrides}，移除 .pth {result.RemovedPthFiles}，" +
                      $"断开硬链接 {result.BrokenHardlinks}，移除共享池={(result.RemovedSharedPool ? "是" : "否")}";

            AppendLog(result.Errors.Count == 0 ? EnvShareLogLevel.Success : EnvShareLogLevel.Warn, msg);
            LblStage.Text = "回滚完成";
            UiMotion.FlashBorder(CardStorage, result.Errors.Count == 0 ? SuccessGlowColor : CautionGlowColor);

            if (result.TargetApps > 0 || result.RemovedHookTargets > 0 || result.BrokenHardlinks > 0)
            {
                RecordChange(msg, appsAffected: true, hookAffected: dlgResult.All || dlgResult.RemoveHook);
            }

            if (dlgResult.All || dlgResult.RemoveHook)
            {
                var hookCheck = await Task.Run(() => GlobalHookManager.Inspect(rootDir: _rootDir), token);
                if (result.HookPermissionDenied || hookCheck.InstalledCount > 0)
                {
                    promptElevateUninstall = true;
                    var hasNonHookErrors = result.Errors.Any(e => !e.Contains("删除全局挂钩", StringComparison.Ordinal));
                    canCleanupSharedPoolAfterElevate = dlgResult.All && !result.RemovedSharedPool && !hasNonHookErrors;
                }
            }

            shouldRescan = true;
        }
        catch (OperationCanceledException)
        {
            if (!_isClosed)
            {
                LblStage.Text = "回滚已取消";
                AppendLog(EnvShareLogLevel.Warn, "无损回滚已取消");
                shouldRescan = true;
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                LblStage.Text = "回滚失败";
                AppendLog(EnvShareLogLevel.Error, $"无损回滚异常: {ex.Message}");
            }
        }
        finally
        {
            EndOperation();
        }

        if (_isClosed || _closeRequested) return;

        if (promptElevateUninstall)
        {
            var elevateMsg = canCleanupSharedPoolAfterElevate
                ? "应用环境已回滚，但卸载影刀安装目录下的全局挂钩需要管理员权限。\n\n是否立即通过系统 UAC 提权卸载全局挂钩并同步清理残留共享池 shared_venv？"
                : "应用环境已回滚，但卸载影刀安装目录下的全局挂钩需要管理员权限。\n\n是否立即通过系统 UAC 提权卸载全局挂钩？";
            var elevate = Dialogs.Confirm(elevateMsg, "卸载全局挂钩需要管理员权限");
            if (elevate)
            {
                await RunElevatedHookAsync(uninstall: true, cleanupSharedRootAfterUninstall: canCleanupSharedPoolAfterElevate);
                return;
            }
        }

        if (shouldRescan)
        {
            await RunScanAsync();
        }
    }

    private RollbackDialogResult? ShowRollbackDialog()
    {
        var apps = _lastReport?.Apps ?? [];
        var win = new FluentWindow
        {
            Title = "无损回滚选项",
            Width = 540,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            WindowBackdropType = WindowBackdropType.Mica,
            ExtendsContentIntoTitleBar = true,
            Owner = this
        };
        try { SystemThemeWatcher.Watch(win); } catch { }

        var outer = new Grid();
        outer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        outer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var titleBar = new TitleBar { Title = "无损回滚选项", ShowMaximize = false, ShowMinimize = false };
        Grid.SetRow(titleBar, 0);
        outer.Children.Add(titleBar);

        var body = new StackPanel { Margin = new Thickness(20, 12, 20, 20) };
        Grid.SetRow(body, 1);
        outer.Children.Add(body);

        var intro = new System.Windows.Controls.TextBlock
        {
            Text = "回滚会将共享池中的依赖包完整复制回应用本地 venv，保留应用原有的本地覆盖版本。",
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        };
        intro.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        body.Children.Add(intro);

        var scopeCard = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 0, 10)
        };
        scopeCard.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
        scopeCard.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        var scopePanel = new StackPanel();
        scopeCard.Child = scopePanel;

        var rbSingle = new RadioButton
        {
            Content = "回滚单个应用",
            IsChecked = apps.Count > 0,
            IsEnabled = apps.Count > 0,
            Margin = new Thickness(0, 0, 0, 6),
            ToolTip = new TooltipInfo("仅回滚选中的应用", "将该应用的共享依赖还原到本地 venv 并移除其 .pth 引用，不影响其他已共享的应用。")
        };

        var cmbApp = new ComboBox
        {
            Margin = new Thickness(24, 0, 0, 10),
            IsEnabled = apps.Count > 0,
            ToolTip = new TooltipInfo("选择目标应用", "列表中标注「已接入」的应用当前正在引用 shared_venv 共享池。")
        };
        var appItems = apps.Select(a => new RollbackAppChoice(
            a.AppUuid,
            $"{a.AppName}（{(a.SharedAttached ? "已接入" : "未接入")} · {a.PyTag}）")).ToList();
        cmbApp.ItemsSource = appItems;
        cmbApp.DisplayMemberPath = nameof(RollbackAppChoice.Label);
        var firstSharedIdx = apps.ToList().FindIndex(a => a.SharedAttached);
        cmbApp.SelectedIndex = appItems.Count > 0 ? (firstSharedIdx >= 0 ? firstSharedIdx : 0) : -1;

        var rbAll = new RadioButton
        {
            Content = new System.Windows.Controls.TextBlock { Text = "回滚全部应用（自动卸载全局挂钩并在无残留后删除 shared_venv）", TextWrapping = TextWrapping.Wrap },
            IsChecked = apps.Count == 0,
            ToolTip = new TooltipInfo("全部回滚并恢复原始状态", "将所有应用恢复为独立本地 venv，卸载影刀基础 Python 全局挂钩并在确认无残留引用后清理 shared_venv。", "适合卸载或排查兼容性问题时使用。", "warning")
        };

        scopePanel.Children.Add(rbSingle);
        scopePanel.Children.Add(cmbApp);
        scopePanel.Children.Add(rbAll);
        body.Children.Add(scopeCard);

        var optsCard = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 0, 14)
        };
        optsCard.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
        optsCard.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        var optsPanel = new StackPanel();
        optsCard.Child = optsPanel;

        var chkBreakLinks = new CheckBox
        {
            Content = "同时断开硬链接（还原为独立副本，会增加磁盘占用）",
            IsChecked = false,
            Margin = new Thickness(0, 0, 0, 8),
            ToolTip = new TooltipInfo("断开 NTFS 硬链接", "将硬链接文件拆分为互相独立的物理副本，仅在需要彻底分离文件 inode 时勾选。", "会明显增加磁盘实际占用空间。", "warning")
        };
        var chkRemoveHook = new CheckBox
        {
            Content = "同时卸载全局挂钩（写入 Program Files 可能需要提权）",
            IsChecked = rbAll.IsChecked == true,
            IsEnabled = rbAll.IsChecked != true,
            ToolTip = new TooltipInfo("卸载全局挂钩", "移除影刀基础 Python 目录中的 _shadowbot_shared_hook.py 与 .pth 文件。", "全部回滚时默认强制执行。")
        };
        ToolTipService.SetShowOnDisabled(chkRemoveHook, true);

        rbSingle.Checked += (_, _) =>
        {
            cmbApp.IsEnabled = apps.Count > 0;
            chkRemoveHook.IsEnabled = true;
            chkRemoveHook.IsChecked = false;
        };
        rbAll.Checked += (_, _) =>
        {
            cmbApp.IsEnabled = false;
            chkRemoveHook.IsChecked = true;
            chkRemoveHook.IsEnabled = false;
        };

        optsPanel.Children.Add(chkBreakLinks);
        optsPanel.Children.Add(chkRemoveHook);
        body.Children.Add(optsCard);

        var btnPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var btnCancel = new Wpf.Ui.Controls.Button { Content = "取消", Width = 88, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        var btnConfirm = new Wpf.Ui.Controls.Button
        {
            Content = "开始回滚",
            Appearance = ControlAppearance.Danger,
            Icon = new SymbolIcon(SymbolRegular.ArrowUndo24),
            Padding = new Thickness(16, 6, 16, 6),
            IsDefault = true,
            ToolTip = new TooltipInfo("立即执行回滚", "按上方所选范围与选项执行真实回滚操作。", "操作前请确保影刀已完全退出。", "danger")
        };

        RollbackDialogResult? result = null;
        btnCancel.Click += (_, _) => win.DialogResult = false;
        btnConfirm.Click += (_, _) =>
        {
            var all = rbAll.IsChecked == true;
            string? uuid = null;
            if (!all)
            {
                if (cmbApp.SelectedItem is not RollbackAppChoice selected)
                {
                    Dialogs.Warn("请先选择要回滚的应用。", "提示");
                    return;
                }
                uuid = selected.AppUuid;
            }
            result = new RollbackDialogResult(
                All: all,
                AppUuidPrefix: uuid,
                BreakHardlinks: chkBreakLinks.IsChecked == true,
                RemoveHook: all || chkRemoveHook.IsChecked == true);
            win.DialogResult = true;
        };

        btnPanel.Children.Add(btnCancel);
        btnPanel.Children.Add(btnConfirm);
        body.Children.Add(btnPanel);

        win.Content = outer;
        win.Loaded += (_, _) => UiMotion.FadeIn(body, 180, 6);
        return win.ShowDialog() == true ? result : null;
    }

    // --------------------------------------------------------- state & logs

    private bool IsCustomScheduleSelected()
        => CmbScheduleKind.SelectedItem is ComboBoxItem item && string.Equals(item.Tag as string, "Custom", StringComparison.OrdinalIgnoreCase);

    private string GetCustomFrequencyLabel()
        => CmbCustomFreq.SelectedItem is ComboBoxItem item && string.Equals(item.Tag as string, "Weekly", StringComparison.OrdinalIgnoreCase)
            ? "每周一"
            : "每天";

    private string GetSelectedCustomTime()
    {
        var hour = CmbCustomHour.SelectedItem?.ToString() ?? "03";
        var minute = CmbCustomMinute.SelectedItem?.ToString() ?? "00";
        return $"{hour}:{minute}";
    }

    private MaintenanceTaskOptions BuildCurrentTaskOptions()
    {
        if (IsCustomScheduleSelected())
        {
            var freq = CmbCustomFreq.SelectedItem is ComboBoxItem f && string.Equals(f.Tag as string, "Weekly", StringComparison.OrdinalIgnoreCase)
                ? MaintenanceScheduleKind.Weekly
                : MaintenanceScheduleKind.Daily;
            return new MaintenanceTaskOptions(
                Schedule: freq,
                Delay: EnvShareConstants.DefaultLogonDelay,
                TimeOfDay: GetSelectedCustomTime(),
                RootDir: null);
        }

        var delay = CmbLogonDelay.SelectedItem is ComboBoxItem d && d.Tag is string tag && !string.IsNullOrWhiteSpace(tag)
            ? tag
            : EnvShareConstants.DefaultLogonDelay;
        return new MaintenanceTaskOptions(
            Schedule: MaintenanceScheduleKind.OnLogon,
            Delay: delay,
            TimeOfDay: GetSelectedCustomTime(),
            RootDir: null);
    }

    private void RecordChange(string summary, bool appsAffected, bool hookAffected)
    {
        _changeSummaries.Add(summary);
        WindowCoordinator.NotifyEnvShareChanged(summary, appsAffected, hookAffected);
    }

    private bool TryBeginOperation(bool mutating, string stageText, bool requireShadowBotGate)
    {
        if (requireShadowBotGate)
        {
            var lease = WindowCoordinator.ShadowBotGate.TryAcquire($"环境共享：{stageText.TrimEnd('.', '…')}", out var activeOp);
            if (lease is null)
            {
                Dialogs.Warn($"「{activeOp}」正在执行中，为避免同时修改影刀应用目录引发冲突，请等待其完成或取消后再操作。", "跨窗口操作冲突保护");
                return false;
            }
            _shadowBotLease = lease;
        }

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        _isRunning = true;
        _isMutating = mutating;
        LblStage.Text = stageText;
        ProgressOp.Opacity = 1;
        ProgressOp.IsIndeterminate = true;
        ProgressOp.Value = 0;
        SetControlsEnabled(false);
        BtnCancel.Visibility = Visibility.Visible;
        BtnCancel.IsEnabled = true;
        UiMotion.SlideReveal(BtnCancel, 0, 160);
        return true;
    }

    private void EndOperation()
    {
        _isRunning = false;
        _isMutating = false;
        _cts?.Dispose();
        _cts = null;
        _shadowBotLease?.Dispose();
        _shadowBotLease = null;

        if (!_isClosed)
        {
            ProgressOp.IsIndeterminate = false;
            UiMotion.AnimateProgress(ProgressOp, 0, 200);
            ProgressOp.Opacity = 0.75;
            BtnCancel.Visibility = Visibility.Collapsed;
            SetControlsEnabled(true);
        }

        if (_closeRequested && !_isClosed)
        {
            _closeRequested = false;
            Dispatcher.BeginInvoke(Close);
        }
    }

    private void SetControlsEnabled(bool enabled)
    {
        BtnApply.IsEnabled = enabled;
        BtnRescan.IsEnabled = enabled;
        BtnVerify.IsEnabled = enabled;
        BtnCleanCacheOnly.IsEnabled = enabled;
        BtnRollback.IsEnabled = enabled;
        BtnHookAction.IsEnabled = enabled;
        BtnMigrateTask.IsEnabled = enabled;
        TglMaintenance.IsEnabled = enabled;
        CmbScheduleKind.IsEnabled = enabled;
        CmbLogonDelay.IsEnabled = enabled;
        CmbCustomFreq.IsEnabled = enabled;
        CmbCustomHour.IsEnabled = enabled;
        CmbCustomMinute.IsEnabled = enabled;
        BtnApplyCustomSchedule.IsEnabled = enabled && (_customScheduleDirty || TglMaintenance.IsChecked != true);
        ChkIncludeHook.IsEnabled = enabled;
        ChkCleanCache.IsEnabled = enabled;
        ChkUseHardlink.IsEnabled = enabled && (_lastReport?.IsNtfs ?? true);
    }

    private IProgress<EnvShareProgress> CreateProgressReporter() => new Progress<EnvShareProgress>(p =>
    {
        if (_isClosed) return;
        if (p.Total > 0)
        {
            ProgressOp.IsIndeterminate = false;
            UiMotion.AnimateProgress(ProgressOp, p.Current * 100.0 / p.Total, 220);
        }
        else
        {
            ProgressOp.IsIndeterminate = true;
        }

        if (!string.IsNullOrWhiteSpace(p.Phase))
        {
            var phaseLabel = LocalizePhase(p.Phase);
            LblStage.Text = p.Total > 0 ? $"{phaseLabel} ({p.Current}/{p.Total})" : phaseLabel;
        }
        if (!string.IsNullOrWhiteSpace(p.Message))
        {
            AppendLog(p.Level, p.Message);
        }
    });

    private static string LocalizePhase(string phase) => phase.ToLowerInvariant() switch
    {
        "scan" => "扫描中",
        "guard" => "安全检测",
        "discover" => "发现应用",
        "hook" => "全局挂钩",
        "pool" or "migrate" => "共享池迁移",
        "hardlink" => "硬链接去重",
        "cache" => "缓存清理",
        "verify" => "健康验证",
        "rollback" => "无损回滚",
        "done" => "已完成",
        _ => phase,
    };

    private void CardLog_PanelExpandToggled(object? sender, bool expanded)
    {
        var vis = expanded ? Visibility.Collapsed : Visibility.Visible;
        TopCardsRow.Visibility = vis;
        CardStorage.Visibility = vis;
        ControlSection.Visibility = vis;
        if (expanded)
        {
            RowStorage.MinHeight = 0;
            RowStorage.MaxHeight = double.PositiveInfinity;
            RowStorage.Height = GridLength.Auto;
        }
        else
        {
            RowStorage.MinHeight = 210;
            RowStorage.MaxHeight = 296;
            RowStorage.Height = new GridLength(1.4, GridUnitType.Star);
        }
        UiMotion.FadeIn(CardLog, 160);
    }

    private void BtnSwitchMain_Click(object sender, RoutedEventArgs e) => WindowCoordinator.ShowOrActivateMain();

    private void BtnAiSettings_Click(object sender, RoutedEventArgs e) => OpenAiSettings();

    private void CardLog_AiSettingsRequested(object? sender, EventArgs e) => OpenAiSettings();

    private void OpenAiSettings() => WindowCoordinator.ShowOrActivateAiSettings();

    private void CardLog_AiDiagnoseRequested(object? sender, LogEntry? entry)
    {
        var targetError = entry?.ToPlainLine() ?? CardLog.GetLatestDiagnosableEntry()?.ToPlainLine();
        var recentLogs = CardLog.ExportRecentLogs(80);
        var runtimeExcerpt = ShadowBotLogReader.ReadRecentErrorsSummary(_rootDir, includeEngineLog: true, maxChars: 4000);
        if (!string.IsNullOrWhiteSpace(runtimeExcerpt))
        {
            recentLogs = string.IsNullOrWhiteSpace(recentLogs)
                ? runtimeExcerpt
                : recentLogs + "\n\n" + runtimeExcerpt;
        }
        WindowCoordinator.OpenAiDiagnose(
            scope: AiSkillScope.EnvShare,
            targetError: targetError,
            recentLogs: recentLogs,
            safeMetadata: BuildEnvShareSafeMetadata(),
            shadowBotRoot: _rootDir,
            explicitSecrets: null);
    }

    private string BuildEnvShareSafeMetadata()
    {
        var lines = new List<string>
        {
            "当前窗口: EnvShareWindow（环境共享与存储优化）",
            $"ShadowBot 根目录: {_rootDir}",
            $"当前操作运行中: {(_isRunning ? "是" : "否")}",
            $"选项: 全局挂钩={ChkIncludeHook.IsChecked == true}, 硬链接去重={ChkUseHardlink.IsChecked == true}, 清理缓存={ChkCleanCache.IsChecked == true}"
        };
        if (_lastReport is not null)
        {
            var r = _lastReport;
            var conflictCount = r.VersionConflicts.Values.Sum(v => v.Count);
            lines.Add($"文件系统: {r.Volume.FileSystemName} (NTFS={r.IsNtfs})");
            lines.Add($"影刀运行中进程数: {r.RunningProcesses.Count}");
            lines.Add($"全局挂钩: 已最新 {r.HookStatus.UpToDateCount} / 已安装 {r.HookStatus.InstalledCount} / 目标数 {r.HookStatus.TotalTargets}");
            lines.Add($"扫描应用数: {r.Apps.Count} | 共享池包数: {r.PoolPackageCounts.Values.Sum()} | 版本冲突数: {conflictCount}");
            lines.Add($"清单记录应用: {r.ManifestAppCount} (失效 {r.StaleManifestAppCount}) | 预计硬链接可省: {EnvShareFormat.FormatBytes(r.EstimatedHardlinkSavingsBytes)}");
        }
        if (_lastTaskStatus is not null)
        {
            lines.Add($"自维护计划任务: 已安装={_lastTaskStatus.Installed}, 指向当前程序={_lastTaskStatus.PointsToCurrentExe}, 计划={FormatScheduleKind(_lastTaskStatus)}, 指向旧脚本={_lastTaskStatus.PointsToLegacyPython}");
        }
        return string.Join("\n", lines);
    }

    private void AppendLog(EnvShareLogLevel level, string message)
    {
        if (_isClosed) return;
        CardLog.AppendLevel(level, message);
    }

    private sealed record StorageRow(
        string CategoryName,
        string FileCountText,
        string LogicalSizeText,
        string UniqueSizeText,
        string SavingsText,
        string Note,
        bool HasSavings,
        TooltipInfo Tooltip);

    private sealed record ConflictRow(
        string PyTag,
        string PackageName,
        string VersionsText,
        string Strategy,
        TooltipInfo Tooltip);

    private sealed record RollbackAppChoice(string AppUuid, string Label);

    private sealed record RollbackDialogResult(
        bool All,
        string? AppUuidPrefix,
        bool BreakHardlinks,
        bool RemoveHook);
}
