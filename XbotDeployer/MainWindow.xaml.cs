using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using XbotDeployer.Controls;
using XbotDeployer.Core;
using XbotDeployer.Core.Ai;
using XbotDeployer.Core.EnvShare;

namespace XbotDeployer;

public partial class MainWindow : FluentWindow
{
    private readonly ContactsDb _contactsDb;
    private readonly ShadowBotDeployer _deployer;

    private List<ShadowBotUser> _users = [];
    private List<ShadowBotApp> _allApps = [];
    private List<ShadowBotApp> _filteredApps = [];
    private List<ContactItem> _contacts = [];

    private bool _isMigrating;
    private bool _isScanning;
    private bool _suppressUserChange;
    private bool _isUpdatingSelection;
    private bool _closeRequested;
    private int _scanVersion;
    private string? _currentUserDir;
    private CancellationTokenSource? _opCts;
    private IDisposable? _shadowBotLease;
    private bool _isClosed;

    public MainWindow()
    {
        InitializeComponent();
        try
        {
            SystemThemeWatcher.Watch(this);
        }
        catch
        {
            // Theme watching is optional; a failure here must not block startup.
        }

        _contactsDb = new ContactsDb();
        _deployer = new ShadowBotDeployer();

        // 静态布局容器保持平静浅灰细边，避免鼠标移过区域时出现干扰边框
        WindowCoordinator.RegisterMainWindow(this);
        WindowCoordinator.ContactsChanged += OnExternalContactsChanged;
        WindowCoordinator.EnvShareChanged += OnExternalEnvShareChanged;
        Loaded += MainWindow_Loaded;
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateAppsResponsiveLayout(CardApps.ActualWidth);
        CardLog.Clear();
        UiMotion.StaggerFadeIn([CardToolbar, CardApps, CardTarget, CardOptions, PanelMigrateAction, CardLog], stepMs: 42, durationMs: UiMotion.NormalMs, offsetY: 10);
        _ = LoadUsersAndApps();
        _ = RefreshEnvShareHookIndicatorAsync();
        LoadContacts();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_isMigrating)
        {
            if (!_closeRequested)
            {
                var confirm = Dialogs.Confirm(
                    "当前正在执行迁移、导出或发版任务。\n\n是否请求取消并在当前步骤结束后关闭窗口？",
                    "任务正在执行");
                if (confirm)
                {
                    _closeRequested = true;
                    _opCts?.Cancel();
                    AppendLog("[WARN] 已请求取消当前任务，完成后自动关闭窗口...");
                }
            }
            e.Cancel = true;
            return;
        }
        base.OnClosing(e);
    }

    private void OnExternalContactsChanged(object? sender, EventArgs e)
    {
        if (_isClosed) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (!_isClosed) LoadContacts();
        });
    }

    private void OnExternalEnvShareChanged(object? sender, EnvShareChangeEventArgs e)
    {
        if (_isClosed) return;
        Dispatcher.BeginInvoke(async () =>
        {
            if (_isClosed) return;
            AppendLog($"[SUCCESS] 环境共享: {e.Summary}");
            if (e.HookAffected)
            {
                _ = RefreshEnvShareHookIndicatorAsync();
            }
            if (e.AppsAffected && !_isMigrating && !_isScanning)
            {
                var currentDir = (CmbUsers.SelectedItem as ShadowBotUser)?.UserDir;
                await LoadUsersAndApps(currentDir);
            }
        });
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        WindowCoordinator.ContactsChanged -= OnExternalContactsChanged;
        WindowCoordinator.EnvShareChanged -= OnExternalEnvShareChanged;
        _opCts?.Cancel();
        _opCts?.Dispose();
        _opCts = null;
        _shadowBotLease?.Dispose();
        _shadowBotLease = null;
        UnbindAppEvents(_allApps);
        _deployer.Dispose();
        base.OnClosed(e);
    }

    // ---------------------------------------------------------------- scanning

    private async Task LoadUsersAndApps(string? preferredUserDir = null)
    {
        LblAppSummary.Text = "正在扫描影刀账号...";

        try
        {
            _users = await Task.Run(() => Scanner.GetShadowBotUsers());

            _suppressUserChange = true;
            CmbUsers.ItemsSource = null;
            CmbUsers.ItemsSource = _users;

            if (_users.Count == 0)
            {
                CmbUsers.SelectedIndex = -1;
                UnbindAppEvents(_allApps);
                _allApps = [];
                _currentUserDir = null;
                _suppressUserChange = false;
                FilterApps();
                LblAppSummary.Text = "未找到本地影刀账号";
                AppendLog("[WARN] 未在默认路径检测到 ShadowBot 用户数据目录");
                return;
            }

            // 优先选择指定的目录；若未指定或新用户刚登录，默认选中最新活跃的第一个用户
            var targetUser = !string.IsNullOrEmpty(preferredUserDir)
                ? _users.FirstOrDefault(u => string.Equals(u.UserDir, preferredUserDir, StringComparison.OrdinalIgnoreCase))
                : null;

            targetUser ??= _users[0];
            CmbUsers.SelectedItem = targetUser;
            _suppressUserChange = false;

            await RefreshAppsAsync(targetUser.UserDir);
            AppendLog($"[SUCCESS] 检测到 {_users.Count} 个影刀账号，当前聚焦: {targetUser.DisplayName}");
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] 扫描影刀账号失败: {ex.Message}");
            LblAppSummary.Text = "扫描影刀账号失败";
        }
    }

    private void LoadContacts()
    {
        try
        {
            _contacts = _contactsDb.GetAll();
            CmbContacts.ItemsSource = null;
            CmbContacts.ItemsSource = _contacts;
            CmbContacts.DisplayMemberPath = "DisplayLabel";
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] 读取常用联系人失败: {ex.Message}");
        }
    }

    private void CmbUsers_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUserChange) return;
        if (CmbUsers.SelectedItem is ShadowBotUser user)
        {
            _ = RefreshAppsAsync(user.UserDir);
        }
    }

    private async Task RefreshAppsAsync(string userDir)
    {
        // Ignore duplicate requests for the account already being scanned.
        if (_isScanning && string.Equals(_currentUserDir, userDir, StringComparison.OrdinalIgnoreCase)) return;

        var scanVersion = ++_scanVersion;
        _currentUserDir = userDir;
        _isScanning = true;
        LblAppSummary.Text = "正在扫描本地应用...";

        try
        {
            var apps = await Task.Run(() => Scanner.ScanLocalApps(userDir));
            if (scanVersion != _scanVersion) return;

            UnbindAppEvents(_allApps);
            _allApps = apps;
            BindAppEvents(_allApps);

            FilterApps();
            UpdateSelectedUserLabel(apps.Count);
            UiMotion.FadeIn(GridApps, UiMotion.NormalMs);
            AppendLog($"已扫描到 {apps.Count} 个本地应用");
        }
        catch (Exception ex)
        {
            if (scanVersion == _scanVersion)
            {
                UnbindAppEvents(_allApps);
                _allApps = [];
                FilterApps();
                AppendLog($"[ERROR] 扫描本地应用失败: {ex.Message}");
            }
        }
        finally
        {
            if (scanVersion == _scanVersion)
            {
                _isScanning = false;
            }
        }
    }

    private void UpdateSelectedUserLabel(int appCount)
    {
        if (CmbUsers.SelectedItem is ShadowBotUser current)
        {
            current.AppCount = appCount;
        }
    }

    private void BindAppEvents(IEnumerable<ShadowBotApp> apps)
    {
        foreach (var app in apps)
        {
            app.PropertyChanged += App_PropertyChanged;
        }
    }

    private void UnbindAppEvents(IEnumerable<ShadowBotApp> apps)
    {
        foreach (var app in apps)
        {
            app.PropertyChanged -= App_PropertyChanged;
        }
    }

    private void App_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShadowBotApp.IsSelected))
        {
            if (_isUpdatingSelection) return;
            Dispatcher.BeginInvoke(new Action(UpdateSelectionState));
        }
    }

    private void FilterApps()
    {
        var keyword = TxtSearch.Text?.Trim() ?? "";
        var selected = _allApps.Where(a => a.IsSelected).Select(a => a.Uuid).ToHashSet(StringComparer.OrdinalIgnoreCase);

        _filteredApps = string.IsNullOrEmpty(keyword)
            ? _allApps.ToList()
            : _allApps.Where(a =>
                a.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                a.Uuid.Contains(keyword, StringComparison.OrdinalIgnoreCase)).ToList();

        _isUpdatingSelection = true;
        try
        {
            foreach (var app in _filteredApps)
            {
                app.IsSelected = selected.Contains(app.Uuid);
            }
        }
        finally
        {
            _isUpdatingSelection = false;
        }

        GridApps.ItemsSource = null;
        GridApps.ItemsSource = _filteredApps;
        UpdateEmptyAppsOverlay(keyword);

        UpdateSelectionState();
    }

    private void UpdateEmptyAppsOverlay(string keyword)
    {
        if (_filteredApps.Count > 0 || _isScanning)
        {
            EmptyAppsOverlay.Visibility = Visibility.Collapsed;
            return;
        }
        EmptyAppsOverlay.Visibility = Visibility.Visible;
        if (!string.IsNullOrEmpty(keyword) && _allApps.Count > 0)
        {
            LblEmptyAppsTitle.Text = "没有匹配搜索条件的应用";
            LblEmptyAppsHint.Text = "请尝试清空关键词或调整筛选条件";
        }
        else
        {
            LblEmptyAppsTitle.Text = "当前账号下暂无本地影刀应用";
            LblEmptyAppsHint.Text = "请先在影刀客户端打开或同步应用，或点击上方「刷新列表」重试";
        }
    }

    private void UpdateSelectionState()
    {
        if (_filteredApps.Count == 0)
        {
            ChkSelectAllHeader.IsChecked = false;
        }
        else if (_filteredApps.All(a => a.IsSelected))
        {
            ChkSelectAllHeader.IsChecked = true;
        }
        else if (_filteredApps.Any(a => a.IsSelected))
        {
            ChkSelectAllHeader.IsChecked = null;
        }
        else
        {
            ChkSelectAllHeader.IsChecked = false;
        }

        UpdateSummary();
    }

    private void MainWindow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!IsLoaded || _isScanning) return;
        if (_allApps.Count > 0 || _users.Count > 0)
        {
            UpdateSummary(animate: false);
        }
    }

    private void UpdateSummary(bool animate = true)
    {
        var selected = _allApps.Count(a => a.IsSelected);
        string summary;
        if (ActualWidth > 0 && ActualWidth < 1100)
        {
            summary = _filteredApps.Count == _allApps.Count
                ? $"共 {_allApps.Count} 个 · 已选 {selected}"
                : $"显示 {_filteredApps.Count}/{_allApps.Count} · 已选 {selected}";
        }
        else
        {
            summary = $"共 {_allApps.Count} 个应用（显示 {_filteredApps.Count} 个，已勾选 {selected} 个）";
        }
        if (LblAppSummary.Text == summary) return;
        LblAppSummary.Text = summary;
        if (animate) UiMotion.ScalePop(PillAppSummary, 0.94, 160);
    }

    private void GridApps_LoadingRow(object sender, DataGridRowEventArgs e)
    {
        if (e.Row.Item is ShadowBotApp app)
        {
            e.Row.ToolTip = new TooltipInfo(
                app.Name,
                $"版本：{app.Version} · 流程数：{app.FlowCount} · 大小：{app.SizeStr}\n修改时间：{app.MtimeStr}\nUUID：{app.Uuid}",
                "双击查看完整路径详情，右键可重命名、发版、删除或打开目录。");
        }
    }

    private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        FilterApps();
    }

    private async void BtnRefresh_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_isMigrating)
            {
                Dialogs.Warn("当前任务正在进行中，请稍候。");
                return;
            }

            AppendLog("[INFO] 正在刷新影刀账号与本地应用列表...");
            var currentDir = (CmbUsers.SelectedItem as ShadowBotUser)?.UserDir;
            await LoadUsersAndApps(currentDir);
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] 刷新列表异常: {ex.Message}");
        }
    }

    private void BtnCancelTask_Click(object sender, RoutedEventArgs e)
    {
        if (!_isMigrating || _opCts is null) return;
        BtnCancelTask.IsEnabled = false;
        AppendLog("[WARN] 正在请求取消当前任务...");
        _opCts.Cancel();
    }

    private bool TryBeginTaskSession(bool cancellable, string? shadowBotOpName, out CancellationToken ct)
    {
        ct = CancellationToken.None;
        if (!string.IsNullOrWhiteSpace(shadowBotOpName))
        {
            var lease = WindowCoordinator.ShadowBotGate.TryAcquire($"迁移工具：{shadowBotOpName}", out var activeOp);
            if (lease is null)
            {
                Dialogs.Warn($"「{activeOp}」正在执行中，为避免同时读写影刀应用目录引发冲突，请等待其完成或取消后再执行「{shadowBotOpName}」。", "跨窗口操作冲突保护");
                return false;
            }
            _shadowBotLease = lease;
        }

        _isMigrating = true;
        _opCts?.Dispose();
        _opCts = new CancellationTokenSource();
        SetBusy(true, cancellable);
        ct = _opCts.Token;
        return true;
    }

    private void EndTaskSession()
    {
        _isMigrating = false;
        _opCts?.Dispose();
        _opCts = null;
        _shadowBotLease?.Dispose();
        _shadowBotLease = null;
        SetBusy(false, cancellable: false);
        if (_closeRequested)
        {
            _closeRequested = false;
            Dispatcher.BeginInvoke(Close);
        }
    }

    private void SetBusy(bool busy, bool cancellable = false)
    {
        var enabled = !busy;
        GridApps.IsEnabled = enabled;
        BtnMigrate.IsEnabled = enabled;
        CmbUsers.IsEnabled = enabled;
        BtnRefresh.IsEnabled = enabled;
        BtnCleanCache.IsEnabled = enabled;
        // 环境共享、AI 配置与常用联系人均为独立窗口，任务执行期间仍允许自由切换查看与配置
        BtnSelectAll.IsEnabled = enabled;
        BtnInvertSelection.IsEnabled = enabled;
        BtnPublishSelected.IsEnabled = enabled;
        BtnExportZip.IsEnabled = enabled;
        TxtSearch.IsEnabled = enabled;
        CmbContacts.IsEnabled = enabled;
        TxtTargetUser.IsEnabled = enabled;
        TxtTargetPassword.IsEnabled = enabled;
        ChkRememberContact.IsEnabled = enabled;
        ChkAutoPublish.IsEnabled = enabled;
        ChkAddSuffix.IsEnabled = enabled;
        ChkEncryptPython.IsEnabled = enabled;
        BtnCancelTask.Visibility = busy && cancellable ? Visibility.Visible : Visibility.Collapsed;
        BtnCancelTask.IsEnabled = busy && cancellable;
        if (busy && cancellable) UiMotion.SlideReveal(BtnCancelTask, 0, 150);
    }

    // -------------------------------------------------------------- selection

    private void ChkAppItem_Click(object sender, RoutedEventArgs e)
    {
        UpdateSelectionState();
    }

    private void ChkSelectAllHeader_Click(object sender, RoutedEventArgs e)
    {
        var check = ChkSelectAllHeader.IsChecked == true;
        _isUpdatingSelection = true;
        try
        {
            foreach (var app in _filteredApps)
            {
                app.IsSelected = check;
            }
        }
        finally
        {
            _isUpdatingSelection = false;
        }
        UpdateSelectionState();
    }

    private void BtnSelectAll_Click(object sender, RoutedEventArgs e)
    {
        ChkSelectAllHeader.IsChecked = true;
        ChkSelectAllHeader_Click(sender, e);
    }

    private void BtnInvertSelection_Click(object sender, RoutedEventArgs e)
    {
        _isUpdatingSelection = true;
        try
        {
            foreach (var app in _filteredApps)
            {
                app.IsSelected = !app.IsSelected;
            }
        }
        finally
        {
            _isUpdatingSelection = false;
        }
        UpdateSelectionState();
    }

    private List<ShadowBotApp> GetSelectedApps() => _allApps.Where(a => a.IsSelected).ToList();

    private void GridApps_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (_isMigrating)
        {
            e.Handled = true;
            return;
        }

        // 自动选中鼠标右键所在的行
        var dep = e.OriginalSource as DependencyObject;
        while (dep != null && dep is not DataGridRow)
        {
            dep = VisualTreeHelper.GetParent(dep);
        }

        if (dep is DataGridRow row && row.Item is ShadowBotApp clickedApp)
        {
            GridApps.SelectedItem = clickedApp;
        }

        if (GridApps.SelectedItem is not ShadowBotApp)
        {
            e.Handled = true;
        }
    }

    private void GridApps_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (GridApps.SelectedItem is not ShadowBotApp app) return;
        ShowAppDetail(app);
    }

    private void MenuItem_Detail_Click(object sender, RoutedEventArgs e)
    {
        var app = (sender as FrameworkElement)?.DataContext as ShadowBotApp ?? GridApps.SelectedItem as ShadowBotApp;
        if (app != null) ShowAppDetail(app);
    }

    private void ShowAppDetail(ShadowBotApp app)
    {
        var detail = $"""
            应用名称: {app.Name}
            UUID: {app.Uuid}
            版本: {app.Version}
            流程数量: {app.FlowCount}
            文件大小: {app.SizeStr}
            修改时间: {app.MtimeStr}
            应用根目录: {app.AppDir}
            代码路径: {app.RobotDir}
            """;

        Dialogs.Info(detail, "应用详情");
    }

    private void MenuItem_OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var app = (sender as FrameworkElement)?.DataContext as ShadowBotApp ?? GridApps.SelectedItem as ShadowBotApp;
        if (app == null) return;

        var targetDir = !string.IsNullOrEmpty(app.AppDir) && Directory.Exists(app.AppDir) ? app.AppDir : app.RobotDir;
        if (Directory.Exists(targetDir))
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{targetDir}\"",
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                Dialogs.Error($"无法打开目录: {ex.Message}", "打开目录失败");
            }
        }
        else
        {
            Dialogs.Warn($"本地目录不存在: {targetDir}");
        }
    }

    private async void MenuItem_Rename_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_isMigrating)
            {
                Dialogs.Warn("当前任务正在进行中，请稍候。");
                return;
            }

            var app = (sender as FrameworkElement)?.DataContext as ShadowBotApp ?? GridApps.SelectedItem as ShadowBotApp;
            if (app == null) return;

            var newName = Dialogs.Prompt("请输入新的应用名称:", app.Name, "重命名应用");
            if (string.IsNullOrWhiteSpace(newName) || newName.Trim() == app.Name) return;

            newName = newName.Trim();
            var userDir = (CmbUsers.SelectedItem as ShadowBotUser)?.UserDir ?? _currentUserDir;
            if (string.IsNullOrEmpty(userDir))
            {
                Dialogs.Error("未获取到当前影刀用户目录。", "重命名失败");
                return;
            }

            var oldName = app.Name;
            if (!TryBeginTaskSession(cancellable: false, "重命名应用", out _)) return;
            (bool ok, string msg) res;
            try
            {
                res = await Task.Run(() => Scanner.RenameApp(userDir, app, newName));
            }
            finally
            {
                EndTaskSession();
            }

            if (res.ok)
            {
                FilterApps();
                AppendLog($"[SUCCESS] 应用【{oldName}】已成功重命名为【{newName}】并在影刀中同步生效。");
                Dialogs.Info($"应用已重命名为【{newName}】！\n{res.msg}", "重命名成功");
            }
            else
            {
                AppendLog($"[ERROR] 重命名应用【{oldName}】失败: {res.msg}");
                Dialogs.Error(res.msg, "重命名失败");
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] 重命名应用异常: {ex.Message}");
            Dialogs.Error($"重命名应用异常：{ex.Message}", "重命名失败");
        }
    }

    private async void MenuItem_Publish_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_isMigrating)
            {
                Dialogs.Warn("当前任务正在进行中，请稍候。");
                return;
            }

            var app = (sender as FrameworkElement)?.DataContext as ShadowBotApp ?? GridApps.SelectedItem as ShadowBotApp;
            if (app == null) return;

            var versionLog = Dialogs.Prompt("请输入发版更新说明:", "版本更新", $"应用发版 - {app.Name}");
            if (versionLog == null) return;
            if (string.IsNullOrWhiteSpace(versionLog)) versionLog = "版本更新";

            if (!TryBeginTaskSession(cancellable: false, "单应用发版", out _)) return;
            (bool ok, string msg) res;
            try
            {
                AppendLog($"[INFO] 正在通过影刀客户端网关发版应用【{app.Name}】(UUID: {app.Uuid})...");
                res = await Task.Run(() => Scanner.PublishAppGateway(app.Uuid, versionLog.Trim()));
            }
            finally
            {
                EndTaskSession();
            }

            if (res.ok)
            {
                AppendLog($"[SUCCESS] 应用【{app.Name}】发版成功！{res.msg}");
                Dialogs.Info($"应用【{app.Name}】已成功发版！\n影刀客户端已实时更新并同步状态。", "发版成功");
                var userDir = (CmbUsers.SelectedItem as ShadowBotUser)?.UserDir ?? _currentUserDir;
                if (!string.IsNullOrEmpty(userDir)) _ = RefreshAppsAsync(userDir);
                else FilterApps();
            }
            else
            {
                AppendLog($"[ERROR] 应用【{app.Name}】发版失败: {res.msg}");
                Dialogs.Error(res.msg, "发版失败");
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] 发版应用异常: {ex.Message}");
            Dialogs.Error($"发版异常：{ex.Message}", "发版失败");
        }
    }

    private async void MenuItem_Delete_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_isMigrating)
            {
                Dialogs.Warn("当前任务正在进行中，请稍候。");
                return;
            }

            var app = (sender as FrameworkElement)?.DataContext as ShadowBotApp ?? GridApps.SelectedItem as ShadowBotApp;
            if (app == null) return;

            var mode = Dialogs.ConfirmDeleteWithOptions(app.Name);
            if (mode == DeleteAppMode.Cancel) return;

            var deleteCloud = mode == DeleteAppMode.CloudAndLocal;
            var userDir = (CmbUsers.SelectedItem as ShadowBotUser)?.UserDir ?? _currentUserDir;
            if (string.IsNullOrEmpty(userDir))
            {
                Dialogs.Error("未获取到当前影刀用户目录。", "删除失败");
                return;
            }

            var deletedName = app.Name;
            if (!TryBeginTaskSession(cancellable: false, "删除应用", out _)) return;
            (bool ok, string msg) res;
            try
            {
                AppendLog($"[INFO] 正在删除应用【{deletedName}】...");
                res = await Task.Run(() => Scanner.DeleteApp(userDir, app, deleteCloud));
            }
            finally
            {
                EndTaskSession();
            }

            if (res.ok)
            {
                _allApps.Remove(app);
                UpdateSelectedUserLabel(_allApps.Count);
                FilterApps();

                var actionDesc = deleteCloud ? "彻底删除（本地与云端同步）" : "清除本地缓存（云端已保留）";
                AppendLog($"[SUCCESS] 应用【{deletedName}】{actionDesc}: {res.msg}");
                Dialogs.Info(res.msg, "操作完成");
            }
            else
            {
                AppendLog($"[ERROR] 处理应用【{deletedName}】未完全成功: {res.msg}");
                Dialogs.Error(res.msg, "操作失败");
                // 即使局部失败（如目录已移走但数据库锁定），也刷新列表以与磁盘保持一致
                _ = RefreshAppsAsync(userDir);
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] 删除应用异常: {ex.Message}");
            Dialogs.Error($"删除应用异常：{ex.Message}", "操作失败");
        }
    }

    // ----------------------------------------------------------------- export

    private async void BtnExportZip_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_isMigrating)
            {
                Dialogs.Warn("当前任务正在进行中，请稍候。");
                return;
            }

            var selectedApps = GetSelectedApps();
            if (selectedApps.Count == 0)
            {
                Dialogs.Warn("请先在列表中勾选要导出的应用。");
                return;
            }

            var dialog = new OpenFolderDialog { Title = "选择导出 Zip 保存目录" };
            if (dialog.ShowDialog() != true) return;

            var exportDir = dialog.FolderName;
            var encryptPy = ChkEncryptPython.IsChecked == true;

            if (!TryBeginTaskSession(cancellable: true, "导出 Zip 备份", out var ct)) return;
            ProgressBarMigration.Opacity = 1;
            ProgressBarMigration.Value = 0;
            ProgressBarMigration.Maximum = selectedApps.Count;
            UiMotion.FadeIn(ProgressBarMigration, 150);

            try
            {
                AppendLog($"开始导出 {selectedApps.Count} 个应用至: {exportDir}");

                var success = 0;
                var processed = 0;
                await Task.Run(() =>
                {
                    var invalidChars = Path.GetInvalidFileNameChars();
                    foreach (var app in selectedApps)
                    {
                        ct.ThrowIfCancellationRequested();
                        string? tempDir = null;
                        try
                        {
                            Dispatcher.BeginInvoke(() => AppendLog($"[INFO] 正在打包: {app.Name} ({app.Uuid})..."));

                            var cleanName = new string(app.Name.Where(c => !invalidChars.Contains(c)).ToArray()).Trim();
                            if (string.IsNullOrEmpty(cleanName)) cleanName = "xbot_app";
                            var shortUuid = app.Uuid.Length >= 8 ? app.Uuid[..8] : app.Uuid;
                            var outName = $"{cleanName}_{shortUuid}.zip";
                            var outPath = Path.Combine(exportDir, outName);

                            var (zipPath, md5Val, _, _) = Packager.BuildAppPackage(
                                robotDir: app.RobotDir,
                                encryptPython: encryptPy,
                                logCallback: msg => Dispatcher.BeginInvoke(() => AppendLog(msg)),
                                ct: ct
                            );
                            tempDir = Path.GetDirectoryName(zipPath);

                            File.Move(zipPath, outPath, overwrite: true);
                            success++;
                            Dispatcher.BeginInvoke(() => AppendLog($"[SUCCESS] 成功导出: {outName} (MD5: {md5Val})"));
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            Dispatcher.BeginInvoke(() => AppendLog($"[ERROR] 导出 [{app.Name}] 失败: {ex.Message}"));
                        }
                        finally
                        {
                            if (!string.IsNullOrEmpty(tempDir) && Directory.Exists(tempDir))
                            {
                                try { Directory.Delete(tempDir, true); } catch { }
                            }
                            var done = ++processed;
                            Dispatcher.BeginInvoke(() => UiMotion.AnimateProgress(ProgressBarMigration, done, 200));
                        }
                    }
                }, ct);

                AppendLog($"[SUCCESS] 导出完成: 成功 {success}/{selectedApps.Count} 个。");
                Dialogs.Info($"导出完成！成功导出 {success}/{selectedApps.Count} 个应用包。", "完成");
            }
            catch (OperationCanceledException)
            {
                AppendLog("[WARN] 导出任务已取消。");
            }
            finally
            {
                EndTaskSession();
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] 导出过程发生异常: {ex.Message}");
            Dialogs.Error($"导出失败：{ex.Message}", "导出异常");
        }
    }

    private async void BtnPublishSelected_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_isMigrating)
            {
                Dialogs.Warn("当前任务正在进行中，请稍候。");
                return;
            }

            var selectedApps = GetSelectedApps();
            if (selectedApps.Count == 0)
            {
                Dialogs.Warn("请先在列表中勾选要发版的应用。");
                return;
            }

            var versionLog = Dialogs.Prompt("请输入发版更新说明:", "版本更新", $"批量发版 ({selectedApps.Count} 个应用)");
            if (versionLog == null) return;
            if (string.IsNullOrWhiteSpace(versionLog)) versionLog = "版本更新";

            var logText = versionLog.Trim();
            if (!TryBeginTaskSession(cancellable: true, "批量发版应用", out var ct)) return;
            ProgressBarMigration.Opacity = 1;
            ProgressBarMigration.Value = 0;
            ProgressBarMigration.Maximum = selectedApps.Count;
            UiMotion.FadeIn(ProgressBarMigration, 150);

            var cancelled = false;
            try
            {
                AppendLog($"[INFO] 开始对选中的 {selectedApps.Count} 个应用执行本地影刀网关批量发版...");

                var successCount = 0;
                var failCount = 0;

                await Task.Run(() =>
                {
                    for (var i = 0; i < selectedApps.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var app = selectedApps[i];
                        var displayIndex = i + 1;
                        Dispatcher.BeginInvoke(() => AppendLog($"[{displayIndex}/{selectedApps.Count}] 正在发版: {app.Name} (UUID: {app.Uuid})..."));

                        var (ok, msg) = Scanner.PublishAppGateway(app.Uuid, logText);
                        if (ok)
                        {
                            successCount++;
                            Dispatcher.BeginInvoke(() => AppendLog($"[SUCCESS] 应用【{app.Name}】发版成功！"));
                        }
                        else
                        {
                            failCount++;
                            Dispatcher.BeginInvoke(() => AppendLog($"[ERROR] 应用【{app.Name}】发版失败: {msg}"));
                        }
                        Dispatcher.BeginInvoke(() => UiMotion.AnimateProgress(ProgressBarMigration, displayIndex, 200));
                    }
                }, ct);

                var summary = $"批量发版完成：共 {selectedApps.Count} 个，成功 {successCount} 个，失败 {failCount} 个";
                AppendLog($"[INFO] {summary}");
                Dialogs.Info(summary, "批量发版完成");
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
                AppendLog("[WARN] 批量发版已取消。");
            }
            finally
            {
                EndTaskSession();
            }

            if (!cancelled)
            {
                var userDir = (CmbUsers.SelectedItem as ShadowBotUser)?.UserDir ?? _currentUserDir;
                if (!string.IsNullOrEmpty(userDir)) _ = RefreshAppsAsync(userDir);
                else FilterApps();
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] 批量发版异常: {ex.Message}");
            Dialogs.Error($"批量发版失败：{ex.Message}", "发版异常");
        }
    }

    // ---------------------------------------------------------------- contacts

    private void CmbContacts_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbContacts.SelectedItem is ContactItem contact)
        {
            TxtTargetUser.Text = contact.Username;
            TxtTargetPassword.Password = contact.Password;
        }
    }

    private void BtnManageContacts_Click(object sender, RoutedEventArgs e)
    {
        WindowCoordinator.ShowOrActivateContacts(_contactsDb);
    }

    private void BtnEnvShare_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            WindowCoordinator.ShowOrActivateEnvShare();
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] 打开环境共享窗口异常: {ex.Message}");
        }
    }

    private async Task RefreshEnvShareHookIndicatorAsync()
    {
        try
        {
            var status = await Task.Run(() => GlobalHookManager.Inspect());
            if (status.TotalTargets == 0)
            {
                DotHookStatus.Visibility = Visibility.Collapsed;
                BtnEnvShare.ToolTip = new TooltipInfo(
                    "环境共享与存储优化",
                    "管理 shared_venv 共享池、NTFS 硬链接去重、影刀缓存清理与后台自维护。",
                    "未检测到影刀基础 Python 目录。",
                    "neutral");
                return;
            }

            DotHookStatus.Visibility = Visibility.Visible;
            if (status.UpToDateCount == status.TotalTargets)
            {
                DotHookStatus.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "SystemFillColorSuccessBrush");
                BtnEnvShare.ToolTip = new TooltipInfo(
                    "环境共享与存储优化",
                    "管理 shared_venv 共享池、NTFS 硬链接去重、影刀缓存清理与后台自维护。",
                    $"全局挂钩已启用（{status.UpToDateCount}/{status.TotalTargets}）。",
                    "success");
            }
            else if (status.InstalledCount > 0)
            {
                DotHookStatus.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "SystemFillColorCautionBrush");
                BtnEnvShare.ToolTip = new TooltipInfo(
                    "环境共享与存储优化",
                    "管理 shared_venv 共享池、NTFS 硬链接去重、影刀缓存清理与后台自维护。",
                    $"检测到影刀升级，挂钩待补装（{status.UpToDateCount}/{status.TotalTargets}）。",
                    "warning");
            }
            else
            {
                DotHookStatus.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "SystemFillColorNeutralBrush");
                BtnEnvShare.ToolTip = new TooltipInfo(
                    "环境共享与存储优化",
                    "管理 shared_venv 共享池、NTFS 硬链接去重、影刀缓存清理与后台自维护。",
                    $"全局挂钩未启用（0/{status.TotalTargets}），点击进入可一键启用。",
                    "neutral");
            }
            UiMotion.ScalePop(DotHookStatus, 0.4, 220);
        }
        catch
        {
            DotHookStatus.Visibility = Visibility.Collapsed;
        }
    }

    // --------------------------------------------------------------- migration

    private async void BtnMigrate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_isMigrating) return;

            var selectedApps = GetSelectedApps();
            if (selectedApps.Count == 0)
            {
                Dialogs.Warn("请先在列表中勾选要迁移的应用。");
                return;
            }

            var username = TxtTargetUser.Text.Trim();
            var password = TxtTargetPassword.Password;
            if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
            {
                Dialogs.Warn("请输入接收方影刀账号与密码。");
                return;
            }

            var rememberContact = ChkRememberContact.IsChecked == true;
            var addSuffix = ChkAddSuffix.IsChecked == true;
            var encryptPy = ChkEncryptPython.IsChecked == true;
            var autoPublish = ChkAutoPublish.IsChecked == true;

            if (!TryBeginTaskSession(cancellable: true, "跨账号迁移应用", out var ct)) return;
            ProgressBarMigration.Opacity = 1;
            ProgressBarMigration.Value = 0;
            ProgressBarMigration.Maximum = selectedApps.Count;
            UiMotion.FadeIn(ProgressBarMigration, 150);

            try
            {
                AppendLog($"正在登录接收方账号 [{username}]...");

                var (loginOk, loginMsg, tokenRes) = await AuthService.LoginShadowBotAsync(username, password, ct: ct);
                if (!loginOk || tokenRes is null)
                {
                    AppendLog($"[ERROR] 接收方账号登录失败: {loginMsg}");
                    Dialogs.Error($"接收方登录失败：\n{loginMsg}", "登录失败");
                    return;
                }

                var token = tokenRes.Value.TryGetProperty("access_token", out var tokenProp) && tokenProp.ValueKind == System.Text.Json.JsonValueKind.String
                    ? tokenProp.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(token))
                {
                    const string message = "登录响应中未包含 access_token。";
                    AppendLog($"[ERROR] {message}");
                    Dialogs.Error(message, "登录失败");
                    return;
                }

                // 仅在登录校验通过后才写入联系人，并保留用户已有备注不被"自动保存"覆写
                if (rememberContact)
                {
                    try
                    {
                        _contactsDb.AddOrUpdate(username, password, "自动保存", preserveExistingRemark: true);
                        LoadContacts();
                    }
                    catch (Exception dbEx)
                    {
                        AppendLog($"[WARN] 自动保存联系人失败（不影响本次迁移）: {dbEx.Message}");
                    }
                }

                var userUuid = tokenRes.Value.TryGetProperty("userUuid", out var uuidProp) && uuidProp.ValueKind == System.Text.Json.JsonValueKind.String
                    ? uuidProp.GetString() ?? "未知" : "未知";
                AppendLog($"[SUCCESS] 接收方账号登录成功 (UserUUID: {userUuid})");

                var total = selectedApps.Count;
                var successCount = 0;

                for (var i = 0; i < total; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var app = selectedApps[i];
                    var migratedName = addSuffix
                        ? $"{app.Name}_云迁_接收于{DateTime.Now:yyyy年MM月dd日 HH时mm分ss秒}"
                        : app.Name;

                    AppendLog($"--- 正在处理 [{i + 1}/{total}] {app.Name} ---");

                    var (ok, _) = await Task.Run(() => _deployer.DeploySingleAppAsync(
                        targetToken: token,
                        robotDir: app.RobotDir,
                        newAppName: migratedName,
                        encryptPython: encryptPy,
                        autoPublish: autoPublish,
                        logCallback: message => Dispatcher.BeginInvoke(() => AppendLog(message)),
                        ct: ct
                    ), ct);

                    if (ok) successCount++;
                    UiMotion.AnimateProgress(ProgressBarMigration, i + 1, 240);
                }

                var summary = $"迁移任务结束: 共 {total} 个应用，成功 {successCount} 个，失败 {total - successCount} 个";
                AppendLog($"[SUCCESS] {summary}");
                Dialogs.Info(summary, "任务完成");
            }
            catch (OperationCanceledException)
            {
                AppendLog("[WARN] 迁移任务已取消。");
            }
            finally
            {
                EndTaskSession();
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] 迁移过程异常: {ex.Message}");
            Dialogs.Error($"迁移发生异常：{ex.Message}", "迁移异常");
        }
    }

    // ------------------------------------------------------------------- misc

    private async void BtnCleanCache_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_isMigrating)
            {
                Dialogs.Warn("当前任务正在进行中，请稍候。");
                return;
            }

            if (!TryBeginTaskSession(cancellable: false, shadowBotOpName: null, out _)) return;
            try
            {
                var (count, freed) = await Task.Run(() =>
                {
                    var removedDirs = 0;
                    long freedBytes = 0;
                    foreach (var dir in Directory.GetDirectories(Path.GetTempPath(), "xbot_*"))
                    {
                        try
                        {
                            if (CommonUtil.IsReparsePoint(dir)) continue;
                            foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                            {
                                try { freedBytes += new FileInfo(file).Length; } catch { }
                            }
                            Directory.Delete(dir, true);
                            removedDirs++;
                        }
                        catch
                        {
                            // Skip locked temp directories.
                        }
                    }
                    return (removedDirs, freedBytes);
                });

                var message = $"已清理 {count} 个临时缓存目录，释放约 {CommonUtil.FormatBytes(freed)}";
                AppendLog($"[SUCCESS] {message}");
            }
            finally
            {
                EndTaskSession();
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] 清理临时缓存异常: {ex.Message}");
        }
    }

    private int _appsLayoutMode = -1; // 0 = compact (<490px), 1 = narrow (490..579px), 2 = medium (580..679px), 3 = wide (>=680px)

    private void CardApps_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateAppsResponsiveLayout(e.NewSize.Width);
    }

    private void GridApps_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!IsLoaded) return;
        SyncAppsColumnWidths(e.NewSize.Width);
    }

    private void UpdateAppsResponsiveLayout(double cardWidth)
    {
        var mode = cardWidth < 490 ? 0 : (cardWidth < 580 ? 1 : (cardWidth < 680 ? 2 : 3));
        if (mode != _appsLayoutMode)
        {
            _appsLayoutMode = mode;
            if (mode == 0)
            {
                // 窄栏精简模式（例如展开日志或手动拖窄左侧分栏）
                CardApps.Padding = new Thickness(11);
                Grid.SetRow(AppsTitleRow, 0);
                Grid.SetColumn(AppsTitleRow, 0);
                Grid.SetColumnSpan(AppsTitleRow, 2);
                AppsTitleRow.Margin = new Thickness(0, 0, 0, 7);
                PillCompactApps.Visibility = Visibility.Visible;

                Grid.SetRow(TxtSearch, 1);
                Grid.SetColumn(TxtSearch, 0);
                Grid.SetColumnSpan(TxtSearch, 2);
                TxtSearch.PlaceholderText = "搜索应用名称或 UUID...";

                ColAppMtime.Visibility = Visibility.Collapsed;
                ColAppFlows.Visibility = Visibility.Collapsed;
                ColAppUuid.Visibility = Visibility.Collapsed;
                ColAppSize.Visibility = Visibility.Visible;

                var compactPad = new Thickness(8, 5, 8, 5);
                BtnSelectAll.Padding = compactPad;
                BtnInvertSelection.Padding = compactPad;
                BtnPublishSelected.Padding = compactPad;
                BtnExportZip.Padding = compactPad;
                BtnPublishSelected.Content = "发版";
                BtnExportZip.Content = "导出 Zip";
            }
            else if (mode == 1)
            {
                // 窄窗标准模式（例如 960px 窗口）：保留应用名称 + 修改时间 + 大小
                CardApps.Padding = new Thickness(12);
                Grid.SetRow(AppsTitleRow, 0);
                Grid.SetColumn(AppsTitleRow, 0);
                Grid.SetColumnSpan(AppsTitleRow, 1);
                AppsTitleRow.Margin = new Thickness(0, 0, 10, 0);
                PillCompactApps.Visibility = Visibility.Collapsed;

                Grid.SetRow(TxtSearch, 0);
                Grid.SetColumn(TxtSearch, 1);
                Grid.SetColumnSpan(TxtSearch, 1);
                TxtSearch.PlaceholderText = "搜索应用名称或 UUID...";

                ColAppMtime.Visibility = Visibility.Visible;
                ColAppFlows.Visibility = Visibility.Collapsed;
                ColAppUuid.Visibility = Visibility.Collapsed;
                ColAppSize.Visibility = Visibility.Visible;

                var stdPad = new Thickness(10, 5, 10, 5);
                BtnSelectAll.Padding = stdPad;
                BtnInvertSelection.Padding = stdPad;
                BtnPublishSelected.Padding = stdPad;
                BtnExportZip.Padding = stdPad;
                BtnPublishSelected.Content = "发版选中";
                BtnExportZip.Content = "导出 Zip 备份";
            }
            else if (mode == 2)
            {
                // 中宽模式：隐藏 UUID 列
                CardApps.Padding = new Thickness(13);
                Grid.SetRow(AppsTitleRow, 0);
                Grid.SetColumn(AppsTitleRow, 0);
                Grid.SetColumnSpan(AppsTitleRow, 1);
                AppsTitleRow.Margin = new Thickness(0, 0, 12, 0);
                PillCompactApps.Visibility = Visibility.Collapsed;

                Grid.SetRow(TxtSearch, 0);
                Grid.SetColumn(TxtSearch, 1);
                Grid.SetColumnSpan(TxtSearch, 1);
                TxtSearch.PlaceholderText = "搜索应用名称或 UUID...";

                ColAppMtime.Visibility = Visibility.Visible;
                ColAppFlows.Visibility = Visibility.Visible;
                ColAppUuid.Visibility = Visibility.Collapsed;
                ColAppSize.Visibility = Visibility.Visible;

                var stdPad = new Thickness(11, 5, 11, 5);
                BtnSelectAll.Padding = stdPad;
                BtnInvertSelection.Padding = stdPad;
                BtnPublishSelected.Padding = stdPad;
                BtnExportZip.Padding = stdPad;
                BtnPublishSelected.Content = "发版选中";
                BtnExportZip.Content = "导出 Zip 备份";
            }
            else
            {
                // 宽栏完整模式：展示全部 6 列与完整按钮文案
                CardApps.Padding = new Thickness(13);
                Grid.SetRow(AppsTitleRow, 0);
                Grid.SetColumn(AppsTitleRow, 0);
                Grid.SetColumnSpan(AppsTitleRow, 1);
                AppsTitleRow.Margin = new Thickness(0, 0, 16, 0);
                PillCompactApps.Visibility = Visibility.Collapsed;

                Grid.SetRow(TxtSearch, 0);
                Grid.SetColumn(TxtSearch, 1);
                Grid.SetColumnSpan(TxtSearch, 1);
                TxtSearch.PlaceholderText = "输入应用名称或 UUID 快速过滤...";

                ColAppMtime.Visibility = Visibility.Visible;
                ColAppFlows.Visibility = Visibility.Visible;
                ColAppUuid.Visibility = Visibility.Visible;
                ColAppSize.Visibility = Visibility.Visible;

                var fullPad = new Thickness(11, 5, 11, 5);
                BtnSelectAll.Padding = fullPad;
                BtnInvertSelection.Padding = fullPad;
                BtnPublishSelected.Padding = fullPad;
                BtnExportZip.Padding = fullPad;
                BtnPublishSelected.Content = "发版选中";
                BtnExportZip.Content = "导出选中应用为 Zip 备份";
            }
        }

        SyncAppsColumnWidths(GridApps.ActualWidth);
    }

    private void SyncAppsColumnWidths(double gridWidth)
    {
        if (gridWidth <= 0) return;
        const double checkWidth = 44;
        const double mtimeWidth = 148;
        const double sizeWidth = 88;
        const double flowsWidth = 60;
        const double uuidWidth = 118;
        const double scrollbarAndBorderReserve = 20;

        var fixedWidth = checkWidth;
        if (ColAppMtime.Visibility == Visibility.Visible) { ColAppMtime.Width = new DataGridLength(mtimeWidth); fixedWidth += mtimeWidth; }
        if (ColAppSize.Visibility == Visibility.Visible) { ColAppSize.Width = new DataGridLength(sizeWidth); fixedWidth += sizeWidth; }
        if (ColAppFlows.Visibility == Visibility.Visible) { ColAppFlows.Width = new DataGridLength(flowsWidth); fixedWidth += flowsWidth; }
        if (ColAppUuid.Visibility == Visibility.Visible) { ColAppUuid.Width = new DataGridLength(uuidWidth); fixedWidth += uuidWidth; }

        var nameWidth = Math.Max(130, Math.Floor(gridWidth - scrollbarAndBorderReserve - fixedWidth));
        ColAppName.Width = new DataGridLength(nameWidth, DataGridLengthUnitType.Pixel);
    }

    private void CardLog_PanelExpandToggled(object? sender, bool expanded)
    {
        var vis = expanded ? Visibility.Collapsed : Visibility.Visible;
        CardTarget.Visibility = vis;
        CardOptions.Visibility = vis;
        PanelMigrateAction.Visibility = expanded && !_isMigrating ? Visibility.Collapsed : Visibility.Visible;
        if (expanded)
        {
            ColApps.MinWidth = 350;
            ColApps.Width = new GridLength(1.62, GridUnitType.Star);
            ColRight.Width = new GridLength(3.18, GridUnitType.Star);
        }
        else
        {
            ColApps.MinWidth = 520;
            ColApps.Width = new GridLength(3.15, GridUnitType.Star);
            ColRight.Width = new GridLength(2.0, GridUnitType.Star);
        }
        Dispatcher.BeginInvoke(() => UpdateAppsResponsiveLayout(CardApps.ActualWidth), System.Windows.Threading.DispatcherPriority.Render);
        UiMotion.FadeIn(CardLog, 160);
    }

    private void BtnAiSettings_Click(object sender, RoutedEventArgs e) => OpenAiSettings();

    private void CardLog_AiSettingsRequested(object? sender, EventArgs e) => OpenAiSettings();

    private void OpenAiSettings() => WindowCoordinator.ShowOrActivateAiSettings();

    private void CardLog_AiDiagnoseRequested(object? sender, LogEntry? entry)
    {
        var targetError = entry?.ToPlainLine() ?? CardLog.GetLatestDiagnosableEntry()?.ToPlainLine();
        var recentLogs = CardLog.ExportRecentLogs(80);
        var secrets = new List<string>();
        if (!string.IsNullOrWhiteSpace(TxtTargetPassword.Password))
        {
            secrets.Add(TxtTargetPassword.Password);
        }
        foreach (var contact in _contacts)
        {
            if (!string.IsNullOrWhiteSpace(contact.Password))
            {
                secrets.Add(contact.Password);
            }
        }

        WindowCoordinator.OpenAiDiagnose(
            scope: AiSkillScope.Deploy,
            targetError: targetError,
            recentLogs: recentLogs,
            safeMetadata: BuildDeploySafeMetadata(),
            shadowBotRoot: Scanner.GetDefaultShadowBotDir(),
            explicitSecrets: secrets);
    }

    private string BuildDeploySafeMetadata()
    {
        var userCount = _users.Count;
        var selectedUser = CmbUsers.SelectedItem as ShadowBotUser;
        var userDirName = string.IsNullOrWhiteSpace(selectedUser?.UserDir) ? "(未选择)" : Path.GetFileName(selectedUser.UserDir);
        var selectedCount = GetSelectedApps().Count;
        var hasTargetUser = !string.IsNullOrWhiteSpace(TxtTargetUser.Text);
        return string.Join("\n",
            $"当前窗口: MainWindow（应用迁移/导出/发版）",
            $"检测到影刀账号数: {userCount}",
            $"当前选中用户目录名: {userDirName}",
            $"本地应用总数: {_allApps.Count} | 筛选后可见: {_filteredApps.Count} | 已勾选: {selectedCount}",
            $"是否填写接收方账号: {(hasTargetUser ? "是" : "否")}",
            $"迁移选项: 自动发版={ChkAutoPublish.IsChecked == true}, 时间戳后缀={ChkAddSuffix.IsChecked == true}, Python编译加密={ChkEncryptPython.IsChecked == true}",
            $"任务运行中: {(_isMigrating ? "是" : "否")}");
    }

    private void AppendLog(string message) => CardLog.AppendFormatted(message);
}
