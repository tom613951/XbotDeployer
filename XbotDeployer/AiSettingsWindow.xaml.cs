using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using XbotDeployer.Controls;
using XbotDeployer.Core;
using XbotDeployer.Core.Ai;

namespace XbotDeployer;

public partial class AiSettingsWindow : FluentWindow
{
    private static readonly Color SuccessGlowColor = Color.FromArgb(170, 16, 156, 86);
    private static readonly Color CautionGlowColor = Color.FromArgb(170, 217, 155, 38);

    private static readonly IReadOnlyList<ProtocolChoice> ProtocolChoices =
    [
        new(AiApiProtocol.OpenAiChatCompletions, "OpenAI Chat Completions", "Chat Completions",
            "端点 POST <BaseUrl>/chat/completions · 认证 Authorization: Bearer · 系统角色使用 developer · 输出上限字段为 max_completion_tokens。"),
        new(AiApiProtocol.OpenAiResponses, "OpenAI Responses", "Responses API",
            "端点 POST <BaseUrl>/responses · 认证 Authorization: Bearer · 系统指令使用 instructions · 文本与思考内容从 output[] / SSE 事件解析。"),
        new(AiApiProtocol.AnthropicMessages, "Anthropic Messages", "Anthropic Messages",
            "端点 POST <BaseUrl>/v1/messages · 认证 x-api-key · 协议头 anthropic-version: 2026-10-21（留空 max_tokens 默认 4096）。"),
        new(AiApiProtocol.GeminiApi, "Gemini API", "Gemini API",
            "端点 POST <BaseUrl>/v1beta/models/{model}:generateContent（流式自动切至 :streamGenerateContent?alt=sse）· 认证 x-goog-api-key。")
    ];

    private const int MaxBatchProbeCount = 12;

    private readonly AiConfigStore _configStore;
    private readonly AiClient _aiClient;
    private readonly bool _ownsAiClient;
    private readonly ObservableCollection<ProfileListItem> _profileItems = [];
    private readonly ObservableCollection<DiscoveredModelItem> _discoveredModels = [];
    private readonly ICollectionView _discoveredModelsView;
    private readonly Dictionary<string, CachedModelDiscovery> _modelCache = new(StringComparer.Ordinal);
    private readonly ObservableCollection<SkillListItem> _skillItems = [];
    private readonly ICollectionView _skillsView;

    private string? _activeProfileId;
    private AiAgentSettings _agentSettings = new();
    private ProfileListItem? _currentItem;
    private string _modelFilterTag = "ALL";
    private string _skillFilterTag = "ALL";
    private string? _editingSkillPath;
    private string? _editingSkillOriginalText;
    private string? _autoFilledName;
    private bool _isSyncingEditor;
    private bool _isSyncingModelFilter;
    private bool _isModelPanelExpanded;
    private bool _discoveredModelsTruncated;
    private bool _hasUnsavedProfileChanges;
    private bool _isKeyVisible;
    private bool _isClosed;
    private CancellationTokenSource? _testCts;
    private CancellationTokenSource? _fetchCts;
    private CancellationTokenSource? _probeCts;
    private CancellationTokenSource _discoveryScopeCts = new();
    private string? _activeDiscoveryButton;

    public bool SavedChanges { get; private set; }

    public AiSettingsWindow(AiConfigStore? configStore = null, int initialTabIndex = 0, AiClient? aiClient = null)
    {
        InitializeComponent();
        _configStore = configStore ?? new AiConfigStore();
        _ownsAiClient = aiClient is null;
        _aiClient = aiClient ?? new AiClient();
        try
        {
            SystemThemeWatcher.Watch(this);
        }
        catch
        {
            // Theme watching is optional.
        }

        CmbProtocol.ItemsSource = ProtocolChoices;
        LstProfiles.ItemsSource = _profileItems;

        _discoveredModelsView = CollectionViewSource.GetDefaultView(_discoveredModels);
        _discoveredModelsView.Filter = FilterDiscoveredModelItem;
        LstDiscoveredModels.ItemsSource = _discoveredModelsView;

        _skillsView = CollectionViewSource.GetDefaultView(_skillItems);
        _skillsView.Filter = FilterSkillItem;
        LstSkills.ItemsSource = _skillsView;

        SelectTab(initialTabIndex);
        Loaded += AiSettingsWindow_Loaded;
    }

    public void SelectTab(int index)
    {
        if (index >= 0 && index < MainTabs.Items.Count)
        {
            MainTabs.SelectedIndex = index;
        }
    }

    private void BtnSwitchMain_Click(object sender, RoutedEventArgs e) => WindowCoordinator.ShowOrActivateMain();

    private void BtnSwitchEnvShare_Click(object sender, RoutedEventArgs e) => WindowCoordinator.ShowOrActivateEnvShare();

    private void AiSettingsWindow_Loaded(object sender, RoutedEventArgs e)
    {
        LoadConfig();
        LoadAgentSettingsUi();
        LoadSkills();
        UiMotion.FadeIn(MainTabs, 180, 6);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        var skillDirty = IsInlineSkillEditorDirty();
        if ((_hasUnsavedProfileChanges || skillDirty) && !_isClosed)
        {
            var parts = new List<string>();
            if (_hasUnsavedProfileChanges) parts.Add("模型配置");
            if (skillDirty) parts.Add("Skill 源码");
            var msg = $"检测到未保存的{string.Join("与", parts)}修改。确定放弃更改并关闭窗口吗？";
            if (!Dialogs.Confirm(msg, "未保存的修改"))
            {
                e.Cancel = true;
                return;
            }
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        CancelAndDispose(ref _testCts);
        CancelAndDispose(ref _fetchCts);
        CancelAndDispose(ref _probeCts);
        try { _discoveryScopeCts.Cancel(); } catch { }
        try { _discoveryScopeCts.Dispose(); } catch { }
        if (_ownsAiClient) _aiClient.Dispose();
        base.OnClosed(e);
    }

    private static void CancelAndDispose(ref CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try { cts.Cancel(); } catch { }
        try { cts.Dispose(); } catch { }
        cts = null;
    }

    // --------------------------------------------------------- Model Profiles

    private void LoadConfig()
    {
        _profileItems.Clear();
        _hasUnsavedProfileChanges = false;
        var data = _configStore.Load();
        _activeProfileId = data.ActiveProfileId;

        foreach (var profile in data.Profiles)
        {
            var clone = profile.Clone();
            _profileItems.Add(new ProfileListItem(clone, string.Equals(clone.Id, _activeProfileId, StringComparison.Ordinal)));
        }

        if (_profileItems.Count > 0 && !_profileItems.Any(p => p.IsDefault))
        {
            _activeProfileId = _profileItems[0].Profile.Id;
            _profileItems[0].IsDefault = true;
        }

        RefreshProfileListUi();
        if (_profileItems.Count > 0)
        {
            var selected = _profileItems.FirstOrDefault(p => p.IsDefault) ?? _profileItems[0];
            LstProfiles.SelectedItem = selected;
        }
        else
        {
            ShowEditorFor(null);
        }
    }

    private void RefreshProfileListUi()
    {
        LblProfileCount.Text = $"{_profileItems.Count} 个";
        foreach (var item in _profileItems)
        {
            item.IsDefault = string.Equals(item.Profile.Id, _activeProfileId, StringComparison.Ordinal);
        }
        LstProfiles.Items.Refresh();
    }

    private void LstProfiles_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingEditor) return;
        CommitEditorFieldsToCurrent(validateStrict: false, out _);
        ShowEditorFor(LstProfiles.SelectedItem as ProfileListItem);
    }

    private void LstProfiles_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        SelectClickedListBoxItem(LstProfiles, e.OriginalSource as DependencyObject);
    }

    private void LstProfiles_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (LstProfiles.SelectedItem is not ProfileListItem item)
        {
            e.Handled = true;
            return;
        }
        MenuProfSetDefault.IsEnabled = !item.IsDefault;
        MenuProfTest.IsEnabled = _testCts is null;
    }

    private void LstProfiles_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && _currentItem is not null)
        {
            BtnDeleteProfile_Click(sender, e);
            e.Handled = true;
        }
    }

    private void MenuProfDuplicate_Click(object sender, RoutedEventArgs e)
    {
        if (_currentItem is null) return;
        CommitEditorFieldsToCurrent(validateStrict: false, out _);
        var dup = _currentItem.Profile.Clone();
        dup.Id = Guid.NewGuid().ToString("N");
        dup.Name = string.IsNullOrWhiteSpace(dup.Name) ? "未命名配置（副本）" : dup.Name + "（副本）";
        var item = new ProfileListItem(dup, isDefault: false);
        _profileItems.Add(item);
        _hasUnsavedProfileChanges = true;
        RefreshProfileListUi();
        LstProfiles.SelectedItem = item;
        ShowStatusBanner($"已复制为新配置「{item.DisplayName}」（点击「保存配置」后落盘）。", isError: false);
    }

    private void ShowEditorFor(ProfileListItem? item)
    {
        _currentItem = item;
        _autoFilledName = null;
        CancelTestConnectionOperation();
        CancelModelDiscoveryOperations();
        HideStatusBanner();
        var hasItem = item is not null;
        EmptyProfileState.Visibility = hasItem ? Visibility.Collapsed : Visibility.Visible;
        ProfileEditorScroll.Visibility = hasItem ? Visibility.Visible : Visibility.Collapsed;
        BtnDeleteProfile.IsEnabled = hasItem;
        BtnSetDefault.IsEnabled = hasItem && !item!.IsDefault;
        BtnTestConn.IsEnabled = hasItem;

        if (item is null)
        {
            ResetModelDiscoveryPanel();
            return;
        }

        var p = item.Profile;
        _isSyncingEditor = true;
        try
        {
            TxtName.Text = p.Name;
            CmbProtocol.SelectedItem = ProtocolChoices.FirstOrDefault(c => c.Protocol == p.Protocol) ?? ProtocolChoices[0];
            TxtBaseUrl.Text = p.BaseUrl;
            TxtModel.Text = p.Model;
            PwdApiKey.Password = p.ApiKey;
            TxtApiKeyPlain.Text = p.ApiKey;
            TxtMaxOutputTokens.Text = p.MaxOutputTokens?.ToString(CultureInfo.InvariantCulture) ?? "";
            TxtContextWindow.Text = p.ContextWindowTokens?.ToString(CultureInfo.InvariantCulture) ?? "";
            TxtTimeoutSeconds.Text = (p.TimeoutSeconds > 0 ? p.TimeoutSeconds : AiProtocolDefaults.DefaultTimeoutSeconds).ToString(CultureInfo.InvariantCulture);
            ChkEnableStreaming.IsChecked = p.EnableStreaming;
            TxtCustomHeaders.Text = p.CustomHeaders;
            UpdateProtocolSpecificUi(p.Protocol);
            UpdateApiKeyStatusUi(p);
            UpdateResolvedUrlPreview(p);
        }
        finally
        {
            _isSyncingEditor = false;
        }

        RestoreCachedModelsForCurrentProfile(expandPanel: false);
    }

    private void UpdateProtocolSpecificUi(AiApiProtocol protocol)
    {
        var choice = ProtocolChoices.FirstOrDefault(c => c.Protocol == protocol) ?? ProtocolChoices[0];
        LblProtocolHint.Text = choice.Description;

        if (protocol == AiApiProtocol.AnthropicMessages)
        {
            LblMaxTokenHint.Text = $"Anthropic 必填，留空默认发送 {AiProtocolDefaults.DefaultAnthropicMaxTokens}";
        }
        else if (protocol == AiApiProtocol.OpenAiResponses)
        {
            LblMaxTokenHint.Text = $"留空不传；填写时须 ≥ {AiProtocolDefaults.MinResponsesMaxOutputTokens}";
        }
        else
        {
            LblMaxTokenHint.Text = "留空则不发送该参数";
        }
    }

    private void UpdateApiKeyStatusUi(AiModelProfile profile)
    {
        BannerDecryptWarn.Visibility = profile.ApiKeyDecryptFailed ? Visibility.Visible : Visibility.Collapsed;
        if (profile.ApiKeyDecryptFailed)
        {
            LblApiKeyState.Text = "原密文不可解密（保持留空则保留原密文）";
        }
        else if (!string.IsNullOrEmpty(profile.ApiKey))
        {
            LblApiKeyState.Text = $"已填写密钥（{profile.ApiKey.Length} 字符，保存时 DPAPI 加密）";
        }
        else
        {
            LblApiKeyState.Text = "未填写（本地免鉴权代理可留空）";
        }
    }

    private void UpdateResolvedUrlPreview(AiModelProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.BaseUrl))
        {
            LblResolvedUrlPreview.Text = "请输入完整接口地址或基础地址，系统将按所选协议规范自动补齐路径。";
            return;
        }

        try
        {
            var modelForPreview = string.IsNullOrWhiteSpace(profile.Model) ? "{model}" : profile.Model.Trim();
            var preview = AiProtocolCodec.NormalizeEndpointUrl(profile.Protocol, profile.BaseUrl, modelForPreview, profile.EnableStreaming);
            LblResolvedUrlPreview.Text = $"实际请求端点预览：{preview}";
        }
        catch (Exception ex)
        {
            LblResolvedUrlPreview.Text = $"地址待完善：{ex.Message}";
        }
    }

    private bool CommitEditorFieldsToCurrent(bool validateStrict, out string? error)
    {
        error = null;
        if (_currentItem is null) return true;
        var p = _currentItem.Profile;

        p.Name = TxtName.Text.Trim();
        if (CmbProtocol.SelectedItem is ProtocolChoice choice)
        {
            p.Protocol = choice.Protocol;
        }
        p.BaseUrl = TxtBaseUrl.Text.Trim();
        p.Model = TxtModel.Text.Trim();
        p.EnableStreaming = ChkEnableStreaming.IsChecked == true;
        p.CustomHeaders = TxtCustomHeaders.Text;

        var maxTokRaw = TxtMaxOutputTokens.Text.Trim();
        if (string.IsNullOrEmpty(maxTokRaw))
        {
            p.MaxOutputTokens = null;
        }
        else if (int.TryParse(maxTokRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxTok) && maxTok > 0)
        {
            if (validateStrict && p.Protocol == AiApiProtocol.OpenAiResponses && maxTok < AiProtocolDefaults.MinResponsesMaxOutputTokens)
            {
                error = $"OpenAI Responses 协议要求最大输出 Token 至少为 {AiProtocolDefaults.MinResponsesMaxOutputTokens}。";
                return false;
            }
            p.MaxOutputTokens = maxTok;
        }
        else if (validateStrict)
        {
            error = "最大输出 Token 须留空或填写正整数。";
            return false;
        }

        var ctxRaw = TxtContextWindow.Text.Trim();
        if (string.IsNullOrEmpty(ctxRaw))
        {
            p.ContextWindowTokens = null;
        }
        else if (int.TryParse(ctxRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ctxTokens) && ctxTokens > 0)
        {
            p.ContextWindowTokens = ctxTokens;
        }
        else if (validateStrict)
        {
            error = "上下文窗口须为正整数，或留空。";
            return false;
        }

        var timeoutRaw = TxtTimeoutSeconds.Text.Trim();
        if (string.IsNullOrEmpty(timeoutRaw))
        {
            p.TimeoutSeconds = AiProtocolDefaults.DefaultTimeoutSeconds;
        }
        else if (int.TryParse(timeoutRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var timeout) && timeout >= 5 && timeout <= 600)
        {
            p.TimeoutSeconds = timeout;
        }
        else if (validateStrict)
        {
            error = "请求超时秒数须在 5 ~ 600 之间。";
            return false;
        }

        if (validateStrict)
        {
            if (string.IsNullOrWhiteSpace(p.BaseUrl))
            {
                error = "请填写接口地址 / Base URL。";
                return false;
            }
            if (string.IsNullOrWhiteSpace(p.Model))
            {
                error = "请填写模型名称 / ID。";
                return false;
            }
            try
            {
                _ = AiProtocolCodec.NormalizeEndpointUrl(p.Protocol, p.BaseUrl, p.Model, p.EnableStreaming);
            }
            catch (Exception ex)
            {
                error = $"接口地址无效：{ex.Message}";
                return false;
            }
            try
            {
                _ = AiProtocolCodec.ParseCustomHeaders(p.CustomHeaders);
            }
            catch (Exception ex)
            {
                error = $"自定义请求头格式错误：{ex.Message}";
                return false;
            }
        }

        LstProfiles.Items.Refresh();
        return true;
    }

    private void ProfileField_Changed(object sender, RoutedEventArgs e)
    {
        if (_isSyncingEditor || _currentItem is null) return;
        _hasUnsavedProfileChanges = true;
        if (ReferenceEquals(sender, TxtName) && !string.Equals(TxtName.Text, _autoFilledName, StringComparison.Ordinal))
        {
            _autoFilledName = null;
        }
        CommitEditorFieldsToCurrent(validateStrict: false, out _);
        UpdateResolvedUrlPreview(_currentItem.Profile);
        if (ReferenceEquals(sender, TxtModel))
        {
            SyncCurrentModelSelectionHighlight();
        }
    }

    private void CmbProtocol_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingEditor || _currentItem is null) return;
        if (CmbProtocol.SelectedItem is ProtocolChoice choice)
        {
            if (_currentItem.Profile.Protocol == choice.Protocol) return;
            _currentItem.Profile.Protocol = choice.Protocol;
            _hasUnsavedProfileChanges = true;
            CancelModelDiscoveryOperations();
            UpdateProtocolSpecificUi(choice.Protocol);
            UpdateResolvedUrlPreview(_currentItem.Profile);
            LstProfiles.Items.Refresh();
            RestoreCachedModelsForCurrentProfile(expandPanel: false);
        }
    }

    private void PwdApiKey_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_isSyncingEditor || _currentItem is null) return;
        var key = PwdApiKey.Password;
        _isSyncingEditor = true;
        try
        {
            TxtApiKeyPlain.Text = key;
            if (!_currentItem.Profile.ApiKeyDecryptFailed || key.Length > 0)
            {
                _currentItem.Profile.ApiKey = key;
                _hasUnsavedProfileChanges = true;
            }
            UpdateApiKeyStatusUi(_currentItem.Profile);
        }
        finally
        {
            _isSyncingEditor = false;
        }
    }

    private void TxtApiKeyPlain_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isSyncingEditor || _currentItem is null) return;
        var key = TxtApiKeyPlain.Text;
        _isSyncingEditor = true;
        try
        {
            PwdApiKey.Password = key;
            if (!_currentItem.Profile.ApiKeyDecryptFailed || key.Length > 0)
            {
                _currentItem.Profile.ApiKey = key;
                _hasUnsavedProfileChanges = true;
            }
            UpdateApiKeyStatusUi(_currentItem.Profile);
        }
        finally
        {
            _isSyncingEditor = false;
        }
    }

    private void BtnToggleKeyVis_Click(object sender, RoutedEventArgs e)
    {
        _isKeyVisible = !_isKeyVisible;
        PwdApiKey.Visibility = _isKeyVisible ? Visibility.Collapsed : Visibility.Visible;
        TxtApiKeyPlain.Visibility = _isKeyVisible ? Visibility.Visible : Visibility.Collapsed;
        BtnToggleKeyVis.Content = _isKeyVisible ? "隐藏" : "显示";
    }

    private void BtnClearKey_Click(object sender, RoutedEventArgs e)
    {
        if (_currentItem is null) return;
        _currentItem.Profile.ClearApiKey();
        _isSyncingEditor = true;
        try
        {
            PwdApiKey.Password = "";
            TxtApiKeyPlain.Text = "";
            UpdateApiKeyStatusUi(_currentItem.Profile);
        }
        finally
        {
            _isSyncingEditor = false;
        }
        _hasUnsavedProfileChanges = true;
        ShowStatusBanner("已清除当前配置的 API 密钥（点击「保存配置」后落盘）。", isError: false);
    }

    private void BtnAddProfile_Click(object sender, RoutedEventArgs e)
    {
        CommitEditorFieldsToCurrent(validateStrict: false, out _);
        var blank = AiModelProfile.CreateBlank();
        var isFirst = _profileItems.Count == 0;
        if (isFirst) _activeProfileId = blank.Id;
        var item = new ProfileListItem(blank, isFirst);
        _profileItems.Add(item);
        _hasUnsavedProfileChanges = true;
        RefreshProfileListUi();
        LstProfiles.SelectedItem = item;
        TxtBaseUrl.Focus();
    }

    private void BtnSetDefault_Click(object sender, RoutedEventArgs e)
    {
        if (_currentItem is null) return;
        _activeProfileId = _currentItem.Profile.Id;
        _hasUnsavedProfileChanges = true;
        RefreshProfileListUi();
        BtnSetDefault.IsEnabled = false;
        ShowStatusBanner($"已将「{_currentItem.DisplayName}」设为默认诊断模型（点击「保存配置」后生效）。", isError: false);
    }

    private void BtnDeleteProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_currentItem is null) return;
        if (!Dialogs.Confirm($"确定要删除模型配置「{_currentItem.DisplayName}」吗？", "删除模型配置")) return;

        var toDelete = _currentItem;
        var deletedName = toDelete.DisplayName;
        var deletedCacheKey = string.IsNullOrWhiteSpace(toDelete.Profile.BaseUrl) ? null : BuildModelCacheKey(toDelete.Profile);
        var idx = _profileItems.IndexOf(toDelete);
        _isSyncingEditor = true;
        try
        {
            _currentItem = null;
            _profileItems.Remove(toDelete);
            _hasUnsavedProfileChanges = true;
            if (string.Equals(_activeProfileId, toDelete.Profile.Id, StringComparison.Ordinal))
            {
                _activeProfileId = _profileItems.Count > 0 ? _profileItems[0].Profile.Id : null;
            }
            if (deletedCacheKey is not null && !_profileItems.Any(p => !string.IsNullOrWhiteSpace(p.Profile.BaseUrl) && string.Equals(BuildModelCacheKey(p.Profile), deletedCacheKey, StringComparison.Ordinal)))
            {
                _modelCache.Remove(deletedCacheKey);
            }
            RefreshProfileListUi();
            if (_profileItems.Count > 0)
            {
                LstProfiles.SelectedIndex = Math.Clamp(idx, 0, _profileItems.Count - 1);
            }
        }
        finally
        {
            _isSyncingEditor = false;
        }
        ShowEditorFor(LstProfiles.SelectedItem as ProfileListItem);
        ShowStatusBanner($"已移除配置「{deletedName}」（点击「保存配置」后落盘）。", isError: false);
    }

    private void CancelTestConnectionOperation()
    {
        CancelAndDispose(ref _testCts);
        if (!_isClosed)
        {
            BtnTestConn.Content = "测试连接";
            BtnSave.IsEnabled = true;
        }
    }

    private async void BtnTestConn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_testCts is not null)
            {
                _testCts.Cancel();
                return;
            }

            if (_currentItem is null) return;
            if (!CommitEditorFieldsToCurrent(validateStrict: true, out var valErr))
            {
                ShowStatusBanner(valErr ?? "配置项校验未通过。", isError: true);
                return;
            }

            var targetItem = _currentItem;
            var testProfile = targetItem.Profile.Clone();
            var myCts = new CancellationTokenSource();
            _testCts = myCts;
            var ct = myCts.Token;
            BtnTestConn.Content = "取消测试";
            BtnSave.IsEnabled = false;
            ShowStatusBanner("正在测试接口连通性，请稍候...", isError: false);

            var sw = Stopwatch.StartNew();
            try
            {
                var result = await _aiClient.TestConnectionAsync(testProfile, ct);
                sw.Stop();
                if (_isClosed || !ReferenceEquals(_currentItem, targetItem) || !ReferenceEquals(_testCts, myCts)) return;

                var secrets = string.IsNullOrEmpty(testProfile.ApiKey) ? null : new[] { testProfile.ApiKey };
                if (result.Success)
                {
                    var reply = LogSanitizer.Sanitize(CommonUtil.TruncateForDisplay(result.Text.Replace("\r", " ").Replace("\n", " ").Trim(), 120), secrets);
                    ShowStatusBanner($"连接成功（{sw.ElapsedMilliseconds} ms）· 返回摘要：{(string.IsNullOrWhiteSpace(reply) ? "(空文本响应)" : reply)}", isError: false);
                    SyncProbeResultFromTestConnection(testProfile, available: true, sw.ElapsedMilliseconds, result.HttpStatus, reply, null);
                    UiMotion.FlashBorder(CardProfileEditor, SuccessGlowColor);
                }
                else
                {
                    var errText = LogSanitizer.Sanitize(CommonUtil.TruncateForDisplay(result.ErrorMessage ?? "未知错误", 360), secrets);
                    ShowStatusBanner($"连接失败（{sw.ElapsedMilliseconds} ms）：{errText}", isError: true);
                    SyncProbeResultFromTestConnection(testProfile, available: false, sw.ElapsedMilliseconds, result.HttpStatus, null, errText);
                    UiMotion.FlashBorder(CardProfileEditor, CautionGlowColor);
                }
            }
            catch (OperationCanceledException)
            {
                if (!_isClosed && ReferenceEquals(_currentItem, targetItem) && ReferenceEquals(_testCts, myCts))
                {
                    ShowStatusBanner("已取消连通性测试。", isError: false);
                }
            }
            finally
            {
                if (ReferenceEquals(_testCts, myCts))
                {
                    CancelTestConnectionOperation();
                }
                else
                {
                    try { myCts.Dispose(); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                ShowStatusBanner($"测试连接异常：{ex.Message}", isError: true);
            }
        }
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        if (!CommitEditorFieldsToCurrent(validateStrict: true, out var currentErr))
        {
            ShowStatusBanner(currentErr ?? "当前配置校验未通过。", isError: true);
            return;
        }

        foreach (var item in _profileItems)
        {
            var p = item.Profile;
            if (string.IsNullOrWhiteSpace(p.BaseUrl) || string.IsNullOrWhiteSpace(p.Model))
            {
                LstProfiles.SelectedItem = item;
                ShowStatusBanner($"配置「{item.DisplayName}」缺少必填的接口地址或模型 ID。", isError: true);
                return;
            }
            if (p.ContextWindowTokens is int ctxWin && ctxWin <= 0)
            {
                LstProfiles.SelectedItem = item;
                ShowStatusBanner($"配置「{item.DisplayName}」：上下文窗口须为正整数，或留空。", isError: true);
                return;
            }
            if (p.MaxOutputTokens is int maxOut)
            {
                if (maxOut <= 0)
                {
                    LstProfiles.SelectedItem = item;
                    ShowStatusBanner($"配置「{item.DisplayName}」：最大输出 Token 须留空或填写正整数。", isError: true);
                    return;
                }
                if (p.Protocol == AiApiProtocol.OpenAiResponses && maxOut < AiProtocolDefaults.MinResponsesMaxOutputTokens)
                {
                    LstProfiles.SelectedItem = item;
                    ShowStatusBanner($"配置「{item.DisplayName}」：OpenAI Responses 协议要求最大输出 Token 至少为 {AiProtocolDefaults.MinResponsesMaxOutputTokens}。", isError: true);
                    return;
                }
            }
            if (p.TimeoutSeconds < 5 || p.TimeoutSeconds > 600)
            {
                LstProfiles.SelectedItem = item;
                ShowStatusBanner($"配置「{item.DisplayName}」：请求超时秒数须在 5 ~ 600 之间。", isError: true);
                return;
            }
            try
            {
                _ = AiProtocolCodec.NormalizeEndpointUrl(p.Protocol, p.BaseUrl, p.Model, p.EnableStreaming);
                _ = AiProtocolCodec.ParseCustomHeaders(p.CustomHeaders);
            }
            catch (Exception ex)
            {
                LstProfiles.SelectedItem = item;
                ShowStatusBanner($"配置「{item.DisplayName}」校验失败：{ex.Message}", isError: true);
                return;
            }
            if (string.IsNullOrWhiteSpace(p.Name))
            {
                p.Name = $"{GetProtocolShortLabel(p.Protocol)} · {p.Model}";
            }
        }

        if (_profileItems.Count == 0)
        {
            _activeProfileId = null;
        }
        else if (!_profileItems.Any(i => string.Equals(i.Profile.Id, _activeProfileId, StringComparison.Ordinal)))
        {
            _activeProfileId = _profileItems[0].Profile.Id;
        }

        try
        {
            var data = new AiConfigData
            {
                SchemaVersion = 1,
                ActiveProfileId = _activeProfileId,
                Profiles = _profileItems.Select(i => i.Profile.Clone()).ToList(),
                Agent = _agentSettings.Clone()
            };
            _configStore.Save(data);
            SavedChanges = true;
            _hasUnsavedProfileChanges = false;
            WindowCoordinator.NotifyAiConfigChanged();
            RefreshProfileListUi();
            if (_currentItem is not null)
            {
                _isSyncingEditor = true;
                try { TxtName.Text = _currentItem.Profile.Name; }
                finally { _isSyncingEditor = false; }
                ShowStatusBanner($"已加密保存 {data.Profiles.Count} 项配置至 {_configStore.ConfigPath}", isError: false);
            }
            else
            {
                Dialogs.Info("已保存空的模型配置列表。", "保存成功");
            }
            UiMotion.FlashBorder(CardProfileEditor, SuccessGlowColor);
        }
        catch (Exception ex)
        {
            ShowStatusBanner($"保存配置失败：{ex.Message}", isError: true);
        }
    }

    // --------------------------------------------------------- Model Discovery & Probing

    private void CancelModelDiscoveryOperations()
    {
        CancelAndDispose(ref _fetchCts);
        CancelAndDispose(ref _probeCts);
        _activeDiscoveryButton = null;
        foreach (var m in _discoveredModels) m.ResetProbingIfPending();
        try { _discoveryScopeCts.Cancel(); } catch { }
        try { _discoveryScopeCts.Dispose(); } catch { }
        _discoveryScopeCts = new CancellationTokenSource();
        if (!_isClosed)
        {
            PrgModelDiscovery.Visibility = Visibility.Collapsed;
            PrgModelDiscovery.IsIndeterminate = false;
        }
        UpdateModelActionButtonsState();
        SetBatchProbeButtonBusy(false);
    }

    private void ResetModelDiscoveryPanel()
    {
        _discoveredModels.Clear();
        _discoveredModelsTruncated = false;
        _isModelPanelExpanded = false;
        CardModelDiscovery.Visibility = Visibility.Collapsed;
        BtnToggleModelPanel.Visibility = Visibility.Collapsed;
        BannerModelDiscoveryError.Visibility = Visibility.Collapsed;
        PanelModelFilters.Visibility = Visibility.Collapsed;
        LstDiscoveredModels.Visibility = Visibility.Collapsed;
        LblModelFilterEmpty.Visibility = Visibility.Collapsed;
        BtnBatchProbe.Visibility = Visibility.Collapsed;
        PrgModelDiscovery.Visibility = Visibility.Collapsed;
        PrgModelDiscovery.IsIndeterminate = false;
    }

    private static string BuildModelCacheKey(AiModelProfile profile)
    {
        string endpointKey;
        try
        {
            endpointKey = AiProtocolCodec.NormalizeModelsUrl(profile.Protocol, profile.BaseUrl);
        }
        catch
        {
            endpointKey = (profile.BaseUrl ?? "").Trim();
        }
        var authMaterial = $"{profile.ApiKey ?? ""}\0{profile.CustomHeaders ?? ""}";
        var authHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(authMaterial)));
        return $"{profile.Protocol}|{endpointKey.ToLowerInvariant()}|{authHash}";
    }

    private void RestoreCachedModelsForCurrentProfile(bool expandPanel)
    {
        if (_currentItem is null || string.IsNullOrWhiteSpace(_currentItem.Profile.BaseUrl))
        {
            ResetModelDiscoveryPanel();
            return;
        }

        var key = BuildModelCacheKey(_currentItem.Profile);
        if (_modelCache.TryGetValue(key, out var cached) && cached.Items.Count > 0)
        {
            PopulateDiscoveredModels(cached.Items, cached.EndpointUrl, cached.ElapsedMs, cached.Truncated, expandPanel, resetFilter: true);
        }
        else
        {
            ResetModelDiscoveryPanel();
        }
    }

    private void SetModelPanelExpanded(bool expanded)
    {
        _isModelPanelExpanded = expanded;
        CardModelDiscovery.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        if (expanded)
        {
            UiMotion.FadeIn(CardModelDiscovery, 150, 4);
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
            {
                if (!_isClosed && _isModelPanelExpanded && CardModelDiscovery.IsVisible)
                {
                    CardModelDiscovery.BringIntoView();
                }
            });
        }
        UpdateToggleModelPanelButton();
    }

    private void UpdateToggleModelPanelButton()
    {
        if (_discoveredModels.Count == 0 && BannerModelDiscoveryError.Visibility != Visibility.Visible)
        {
            BtnToggleModelPanel.Visibility = Visibility.Collapsed;
            return;
        }
        BtnToggleModelPanel.Visibility = Visibility.Visible;
        var availCount = _discoveredModels.Count(m => m.ProbeState == AiModelProbeState.Available);
        var countPart = _discoveredModels.Count > 0
            ? (availCount > 0 ? $"已获取 {_discoveredModels.Count} 个（{availCount} 可用）" : $"已获取 {_discoveredModels.Count} 个模型")
            : "模型列表状态";
        BtnToggleModelPanel.Content = _isModelPanelExpanded ? $"{countPart} · 收起 ▴" : $"{countPart} · 展开选择 ▾";
    }

    private void UpdateModelActionButtonsState()
    {
        if (_isClosed) return;
        var hasItem = _currentItem is not null;
        var isBusy = hasItem && _fetchCts is not null && _activeDiscoveryButton is not null;
        if (isBusy)
        {
            BtnFetchModels.Content = _activeDiscoveryButton == "fetch" ? "取消获取" : "获取模型";
            BtnFetchModels.IsEnabled = _activeDiscoveryButton == "fetch";
            BtnAutoProbe.Content = _activeDiscoveryButton == "detect" ? "取消探查" : "探查协议";
            BtnAutoProbe.IsEnabled = _activeDiscoveryButton == "detect";
            BtnErrorAutoDetect.IsEnabled = false;
        }
        else
        {
            BtnFetchModels.Content = "获取模型";
            BtnFetchModels.IsEnabled = hasItem;
            BtnAutoProbe.Content = "探查协议";
            BtnAutoProbe.IsEnabled = hasItem;
            BtnErrorAutoDetect.IsEnabled = hasItem;
        }
    }

    private void SetBatchProbeButtonBusy(bool busy)
    {
        if (_isClosed) return;
        if (busy)
        {
            BtnBatchProbe.Content = "停止探查";
            BtnBatchProbe.Icon = new SymbolIcon(SymbolRegular.Stop24);
            BtnBatchProbe.Appearance = ControlAppearance.Danger;
        }
        else
        {
            BtnBatchProbe.Content = "批量探查";
            BtnBatchProbe.Icon = new SymbolIcon(SymbolRegular.PlugConnected24);
            BtnBatchProbe.Appearance = ControlAppearance.Secondary;
        }
    }

    private bool TryPrepareProfileSnapshotForDiscovery(out AiModelProfile? snapshot, out string? error)
    {
        snapshot = null;
        error = null;
        if (_currentItem is null)
        {
            error = "请先新建或选择一个模型配置。";
            return false;
        }
        CommitEditorFieldsToCurrent(validateStrict: false, out _);
        var p = _currentItem.Profile;
        if (string.IsNullOrWhiteSpace(p.BaseUrl))
        {
            error = "请先填写接口地址 / Base URL，再获取或探查模型。";
            TxtBaseUrl.Focus();
            return false;
        }
        try
        {
            _ = AiProtocolCodec.NormalizeModelsUrl(p.Protocol, p.BaseUrl);
        }
        catch (Exception ex)
        {
            error = $"接口地址无效：{ex.Message}";
            TxtBaseUrl.Focus();
            return false;
        }
        try
        {
            _ = AiProtocolCodec.ParseCustomHeaders(p.CustomHeaders);
        }
        catch (Exception ex)
        {
            error = $"自定义请求头格式错误：{ex.Message}";
            TxtCustomHeaders.Focus();
            return false;
        }
        snapshot = p.Clone();
        return true;
    }

    private void BtnToggleModelPanel_Click(object sender, RoutedEventArgs e)
    {
        SetModelPanelExpanded(!_isModelPanelExpanded);
    }

    private void BtnCollapseModelPanel_Click(object sender, RoutedEventArgs e)
    {
        SetModelPanelExpanded(false);
    }

    private async void BtnFetchModels_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_fetchCts is not null)
            {
                _fetchCts.Cancel();
                return;
            }

            if (!TryPrepareProfileSnapshotForDiscovery(out var snapshot, out var valErr) || snapshot is null)
            {
                ShowStatusBanner(valErr ?? "请完善接口地址后再获取模型。", isError: true);
                return;
            }

            CancelAndDispose(ref _probeCts);
            SetBatchProbeButtonBusy(false);

            var targetItem = _currentItem;
            var myCts = new CancellationTokenSource();
            _fetchCts = myCts;
            _activeDiscoveryButton = "fetch";
            var ct = myCts.Token;

            UpdateModelActionButtonsState();
            SetModelPanelExpanded(true);
            BannerModelDiscoveryError.Visibility = Visibility.Collapsed;
            PrgModelDiscovery.Visibility = Visibility.Visible;
            PrgModelDiscovery.IsIndeterminate = true;
            LblModelDiscoverySummary.Text = $"正在从 {GetProtocolShortLabel(snapshot.Protocol)} 拉取可用模型...";

            try
            {
                var result = await _aiClient.FetchModelsAsync(snapshot, ct);
                if (_isClosed || !ReferenceEquals(_currentItem, targetItem) || !ReferenceEquals(_fetchCts, myCts)) return;

                if (result.Success)
                {
                    HandleFetchedModelsSuccess(snapshot, result, switchedProtocol: false);
                }
                else
                {
                    var secrets = string.IsNullOrEmpty(snapshot.ApiKey) ? null : new[] { snapshot.ApiKey };
                    var errText = LogSanitizer.Sanitize(result.ErrorMessage ?? "获取模型失败", secrets);
                    var urlText = string.IsNullOrWhiteSpace(result.EndpointUrl) ? "" : $"\n请求端点：{LogSanitizer.Sanitize(result.EndpointUrl, secrets)}";
                    ShowModelDiscoveryError($"获取失败（{result.ElapsedMs} ms）：{errText}{urlText}", showAutoDetectButton: true);
                    UiMotion.FlashBorder(CardProfileEditor, CautionGlowColor);
                }
            }
            catch (OperationCanceledException)
            {
                if (!_isClosed && ReferenceEquals(_currentItem, targetItem) && ReferenceEquals(_fetchCts, myCts))
                {
                    LblModelDiscoverySummary.Text = _discoveredModels.Count > 0 ? BuildDiscoverySummaryText() : "已取消获取可用模型";
                }
            }
            finally
            {
                if (ReferenceEquals(_fetchCts, myCts))
                {
                    CancelAndDispose(ref _fetchCts);
                    _activeDiscoveryButton = null;
                    if (!_isClosed)
                    {
                        PrgModelDiscovery.Visibility = Visibility.Collapsed;
                        PrgModelDiscovery.IsIndeterminate = false;
                        UpdateModelActionButtonsState();
                        UpdateToggleModelPanelButton();
                    }
                }
                else
                {
                    try { myCts.Dispose(); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed) ShowModelDiscoveryError($"获取模型异常：{ex.Message}", showAutoDetectButton: true);
        }
    }

    private async void BtnAutoProbe_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_fetchCts is not null)
            {
                _fetchCts.Cancel();
                return;
            }

            if (!TryPrepareProfileSnapshotForDiscovery(out var snapshot, out var valErr) || snapshot is null)
            {
                ShowStatusBanner(valErr ?? "请完善接口地址后再探查协议。", isError: true);
                return;
            }

            CancelAndDispose(ref _probeCts);
            SetBatchProbeButtonBusy(false);

            var targetItem = _currentItem;
            var myCts = new CancellationTokenSource();
            _fetchCts = myCts;
            _activeDiscoveryButton = "detect";
            var ct = myCts.Token;

            UpdateModelActionButtonsState();
            SetModelPanelExpanded(true);
            BannerModelDiscoveryError.Visibility = Visibility.Collapsed;
            PrgModelDiscovery.Visibility = Visibility.Visible;
            PrgModelDiscovery.IsIndeterminate = true;
            LblModelDiscoverySummary.Text = "正在自动探查 OpenAI / Anthropic / Gemini 兼容协议与模型...";

            try
            {
                var detect = await _aiClient.DetectProtocolAndFetchModelsAsync(snapshot, ct);
                if (_isClosed || !ReferenceEquals(_currentItem, targetItem) || !ReferenceEquals(_fetchCts, myCts)) return;

                if (detect.Success && detect.DetectedProtocol is { } detected && detect.ListResult is not null)
                {
                    var switched = detected != _currentItem!.Profile.Protocol;
                    if (switched)
                    {
                        _isSyncingEditor = true;
                        try
                        {
                            _currentItem.Profile.Protocol = detected;
                            CmbProtocol.SelectedItem = ProtocolChoices.FirstOrDefault(c => c.Protocol == detected) ?? ProtocolChoices[0];
                            UpdateProtocolSpecificUi(detected);
                            UpdateResolvedUrlPreview(_currentItem.Profile);
                            LstProfiles.Items.Refresh();
                        }
                        finally
                        {
                            _isSyncingEditor = false;
                        }
                        snapshot.Protocol = detected;
                    }

                    HandleFetchedModelsSuccess(snapshot, detect.ListResult, switchedProtocol: switched);
                    if (switched)
                    {
                        ShowStatusBanner($"已自动识别并切换为 {GetProtocolShortLabel(detected)}，拉取到 {detect.ListResult.Models.Count} 个模型。", isError: false);
                    }
                }
                else
                {
                    var secrets = string.IsNullOrEmpty(snapshot.ApiKey) ? null : new[] { snapshot.ApiKey };
                    ShowModelDiscoveryError(LogSanitizer.Sanitize(detect.Summary, secrets), showAutoDetectButton: false);
                    UiMotion.FlashBorder(CardProfileEditor, CautionGlowColor);
                }
            }
            catch (OperationCanceledException)
            {
                if (!_isClosed && ReferenceEquals(_currentItem, targetItem) && ReferenceEquals(_fetchCts, myCts))
                {
                    LblModelDiscoverySummary.Text = _discoveredModels.Count > 0 ? BuildDiscoverySummaryText() : "已取消协议探查";
                }
            }
            finally
            {
                if (ReferenceEquals(_fetchCts, myCts))
                {
                    CancelAndDispose(ref _fetchCts);
                    _activeDiscoveryButton = null;
                    if (!_isClosed)
                    {
                        PrgModelDiscovery.Visibility = Visibility.Collapsed;
                        PrgModelDiscovery.IsIndeterminate = false;
                        UpdateModelActionButtonsState();
                        UpdateToggleModelPanelButton();
                    }
                }
                else
                {
                    try { myCts.Dispose(); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed) ShowModelDiscoveryError($"协议探查异常：{ex.Message}", showAutoDetectButton: false);
        }
    }

    private void HandleFetchedModelsSuccess(AiModelProfile snapshot, AiModelListResult result, bool switchedProtocol)
    {
        if (result.Models.Count == 0)
        {
            _discoveredModels.Clear();
            _discoveredModelsTruncated = false;
            _modelCache.Remove(BuildModelCacheKey(snapshot));
            PanelModelFilters.Visibility = Visibility.Collapsed;
            LstDiscoveredModels.Visibility = Visibility.Collapsed;
            BtnBatchProbe.Visibility = Visibility.Collapsed;
            LblModelFilterEmpty.Visibility = Visibility.Collapsed;
            ShowModelDiscoveryError($"接口连通正常（{result.ElapsedMs} ms），但服务端返回了 0 个模型。若中转站隐藏了模型列表，请在上方直接输入模型 ID 并点击底部「测试连接」。", showAutoDetectButton: !switchedProtocol);
            return;
        }

        // 若同一网关之前已探查过部分模型，平滑继承上次探查结果
        var cacheKey = BuildModelCacheKey(snapshot);
        var prevProbes = new Dictionary<string, AiModelProbeResult>(StringComparer.OrdinalIgnoreCase);
        if (_modelCache.TryGetValue(cacheKey, out var oldCache))
        {
            foreach (var old in oldCache.Items)
            {
                if (old.ProbeResult is not null) prevProbes[old.ModelId] = old.ProbeResult;
            }
        }

        var items = new List<DiscoveredModelItem>(result.Models.Count);
        var currentModelId = _currentItem?.Profile.Model?.Trim() ?? "";
        foreach (var m in result.Models)
        {
            var vm = new DiscoveredModelItem(m)
            {
                IsCurrentModel = !string.IsNullOrEmpty(currentModelId) && string.Equals(m.Id, currentModelId, StringComparison.OrdinalIgnoreCase)
            };
            if (prevProbes.TryGetValue(m.Id, out var prevProbe))
            {
                vm.ApplyProbeResult(prevProbe);
            }
            items.Add(vm);
        }

        _modelCache[cacheKey] = new CachedModelDiscovery(items, result.EndpointUrl, result.ElapsedMs, result.Truncated);
        PopulateDiscoveredModels(items, result.EndpointUrl, result.ElapsedMs, result.Truncated, expandPanel: true, resetFilter: true);
        UiMotion.FlashBorder(CardProfileEditor, SuccessGlowColor);

        // 人性化体验：若当前模型 ID 为空且仅返回 1 个对话模型，自动帮用户填入
        var chatItems = items.Where(i => i.IsChatCapable).ToList();
        if (string.IsNullOrWhiteSpace(TxtModel.Text) && chatItems.Count == 1)
        {
            ApplySelectedDiscoveredModel(chatItems[0], showBanner: false);
            var ctxNote = BuildAppliedContextWindowNote(chatItems[0].Model);
            ShowStatusBanner($"已获取唯一对话模型并自动选用「{chatItems[0].ModelId}」{ctxNote}（点击「保存配置」生效）。", isError: false);
        }
        else
        {
            TxtModelSearch.Focus();
        }
    }

    private void PopulateDiscoveredModels(
        IReadOnlyList<DiscoveredModelItem> items,
        string endpointUrl,
        long elapsedMs,
        bool truncated,
        bool expandPanel,
        bool resetFilter)
    {
        _discoveredModels.Clear();
        _discoveredModelsTruncated = truncated;
        var currentModelId = _currentItem?.Profile.Model?.Trim() ?? "";
        foreach (var item in items)
        {
            item.IsCurrentModel = !string.IsNullOrEmpty(currentModelId) && string.Equals(item.ModelId, currentModelId, StringComparison.OrdinalIgnoreCase);
            _discoveredModels.Add(item);
        }

        BannerModelDiscoveryError.Visibility = Visibility.Collapsed;
        PanelModelFilters.Visibility = Visibility.Visible;
        LstDiscoveredModels.Visibility = Visibility.Visible;
        BtnBatchProbe.Visibility = Visibility.Visible;

        if (resetFilter)
        {
            _isSyncingModelFilter = true;
            try
            {
                TxtModelSearch.Text = "";
                var hasChat = items.Any(i => i.IsChatCapable);
                var hasNonChat = items.Any(i => !i.IsChatCapable);
                if (hasChat && hasNonChat)
                {
                    _modelFilterTag = "CHAT";
                    RadModelChatOnly.IsChecked = true;
                }
                else
                {
                    _modelFilterTag = "ALL";
                    RadModelAll.IsChecked = true;
                }
            }
            finally
            {
                _isSyncingModelFilter = false;
            }
        }

        ApplyModelSortForFilter();
        UpdateModelFilterCounts();
        _discoveredModelsView.Refresh();
        UpdateModelFilterEmptyState();
        LblModelDiscoverySummary.Text = BuildDiscoverySummaryText(elapsedMs, truncated);
        SetModelPanelExpanded(expandPanel);
        if (expandPanel)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
            {
                if (!_isClosed && _isModelPanelExpanded && CardModelDiscovery.IsVisible)
                {
                    CardModelDiscovery.BringIntoView();
                }
            });
        }
    }

    private void ShowModelDiscoveryError(string message, bool showAutoDetectButton)
    {
        LblModelDiscoverySummary.Text = "模型获取未成功";
        LblModelDiscoveryError.Text = message;
        BtnErrorAutoDetect.Visibility = showAutoDetectButton ? Visibility.Visible : Visibility.Collapsed;
        BannerModelDiscoveryError.Visibility = Visibility.Visible;
        if (_discoveredModels.Count == 0)
        {
            PanelModelFilters.Visibility = Visibility.Collapsed;
            LstDiscoveredModels.Visibility = Visibility.Collapsed;
            BtnBatchProbe.Visibility = Visibility.Collapsed;
            LblModelFilterEmpty.Visibility = Visibility.Collapsed;
        }
        SetModelPanelExpanded(true);
    }

    private string BuildDiscoverySummaryText(long? elapsedMs = null, bool truncated = false)
    {
        var isTruncated = truncated || _discoveredModelsTruncated;
        var total = _discoveredModels.Count;
        var chatCount = _discoveredModels.Count(m => m.IsChatCapable);
        var availCount = _discoveredModels.Count(m => m.ProbeState == AiModelProbeState.Available);
        var unavailCount = _discoveredModels.Count(m => m.ProbeState == AiModelProbeState.Unavailable);
        var parts = new List<string> { $"已获取 {total} 个模型" };
        if (chatCount < total) parts.Add($"推荐对话 {chatCount}");
        if (availCount > 0 || unavailCount > 0) parts.Add($"已探查 {availCount} 可用 / {unavailCount} 不可用");
        if (elapsedMs is > 0) parts.Add($"{elapsedMs.Value} ms");
        if (isTruncated) parts.Add("已截断（最多 5 页 / 1000 个）");
        return string.Join(" · ", parts);
    }

    private void UpdateModelFilterCounts()
    {
        var total = _discoveredModels.Count;
        var chatCount = _discoveredModels.Count(m => m.IsChatCapable);
        var availCount = _discoveredModels.Count(m => m.ProbeState == AiModelProbeState.Available);
        RadModelChatOnly.Content = $"推荐对话 ({chatCount})";
        RadModelChatOnly.Visibility = chatCount < total && chatCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        RadModelAll.Content = $"全部 ({total})";
        RadModelAvailable.Content = $"已探查可用 ({availCount})";
    }

    private bool FilterDiscoveredModelItem(object obj)
    {
        if (obj is not DiscoveredModelItem item) return false;
        if (_modelFilterTag == "CHAT" && !item.IsChatCapable) return false;
        if (_modelFilterTag == "AVAILABLE" && item.ProbeState != AiModelProbeState.Available) return false;

        var kw = (TxtModelSearch?.Text ?? "").Trim();
        if (kw.Length == 0) return true;
        return item.ModelId.Contains(kw, StringComparison.OrdinalIgnoreCase)
            || (item.Model.DisplayName?.Contains(kw, StringComparison.OrdinalIgnoreCase) ?? false)
            || (item.Model.OwnedBy?.Contains(kw, StringComparison.OrdinalIgnoreCase) ?? false)
            || (item.Model.Description?.Contains(kw, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private void UpdateModelFilterEmptyState()
    {
        var hasVisible = _discoveredModelsView.Cast<object>().Any();
        LblModelFilterEmpty.Visibility = _discoveredModels.Count > 0 && !hasVisible ? Visibility.Visible : Visibility.Collapsed;
        LstDiscoveredModels.Visibility = hasVisible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void TxtModelSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isSyncingModelFilter || _discoveredModelsView is null) return;
        _discoveredModelsView.Refresh();
        UpdateModelFilterEmptyState();
    }

    private void TxtModelSearch_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (!string.IsNullOrEmpty(TxtModelSearch.Text))
            {
                TxtModelSearch.Text = "";
            }
            else
            {
                SetModelPanelExpanded(false);
            }
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Enter)
        {
            var target = LstDiscoveredModels.SelectedItem as DiscoveredModelItem
                ?? _discoveredModelsView.Cast<DiscoveredModelItem>().FirstOrDefault();
            if (target is not null)
            {
                ApplySelectedDiscoveredModel(target, showBanner: true);
                e.Handled = true;
            }
        }
    }

    private void ModelFilterChip_Checked(object sender, RoutedEventArgs e)
    {
        if (_isSyncingModelFilter || _discoveredModelsView is null) return;
        if (sender is RadioButton rb && rb.Tag is string tag)
        {
            _modelFilterTag = tag;
            ApplyModelSortForFilter();
            _discoveredModelsView.Refresh();
            UpdateModelFilterEmptyState();
        }
    }

    private void ApplyModelSortForFilter()
    {
        if (_discoveredModelsView is null) return;
        _discoveredModelsView.SortDescriptions.Clear();
        if (_modelFilterTag == "AVAILABLE")
        {
            _discoveredModelsView.SortDescriptions.Add(new SortDescription(nameof(DiscoveredModelItem.ProbeElapsedMsSortKey), ListSortDirection.Ascending));
        }
    }

    private void SyncCurrentModelSelectionHighlight()
    {
        if (_discoveredModels.Count == 0) return;
        var current = TxtModel.Text.Trim();
        foreach (var item in _discoveredModels)
        {
            item.IsCurrentModel = current.Length > 0 && string.Equals(item.ModelId, current, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static string BuildAppliedContextWindowNote(AiDiscoveredModel model)
    {
        if (model.InputTokenLimit is not int limit || limit <= 0) return "";
        return $"，已带入上下文窗口 {AiDiscoveredModel.FormatTokenCount(limit) ?? limit.ToString(CultureInfo.InvariantCulture)}";
    }

    private void ApplySelectedDiscoveredModel(DiscoveredModelItem item, bool showBanner)
    {
        if (_currentItem is null) return;
        _isSyncingEditor = true;
        try
        {
            TxtModel.Text = item.ModelId;
            _currentItem.Profile.Model = item.ModelId;
            _hasUnsavedProfileChanges = true;

            if (item.Model.InputTokenLimit is int inputLimit && inputLimit > 0)
            {
                _currentItem.Profile.ContextWindowTokens = inputLimit;
                TxtContextWindow.Text = inputLimit.ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                _currentItem.Profile.ContextWindowTokens = null;
                TxtContextWindow.Text = "";
            }

            // 若配置名称尚未手写（空白或此前由选模型自动填充），人性化自动补全易读名称
            var curName = TxtName.Text.Trim();
            if (curName.Length == 0 || string.Equals(curName, _autoFilledName, StringComparison.Ordinal))
            {
                var friendly = !string.IsNullOrWhiteSpace(item.Model.DisplayName) ? item.Model.DisplayName! : item.ModelId;
                TxtName.Text = friendly;
                _currentItem.Profile.Name = friendly;
                _autoFilledName = friendly;
            }

            UpdateResolvedUrlPreview(_currentItem.Profile);
            LstProfiles.Items.Refresh();
        }
        finally
        {
            _isSyncingEditor = false;
        }

        SyncCurrentModelSelectionHighlight();
        if (showBanner)
        {
            var ctxNote = BuildAppliedContextWindowNote(item.Model);
            ShowStatusBanner($"已选用模型「{item.ModelId}」{ctxNote}（点击「保存配置」生效）。", isError: false);
        }
    }

    private void BtnSelectDiscoveredModel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DiscoveredModelItem item })
        {
            ApplySelectedDiscoveredModel(item, showBanner: true);
        }
    }

    private void LstDiscoveredModels_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var cur = e.OriginalSource as DependencyObject;
        while (cur is not null && cur is not ListBoxItem)
        {
            cur = VisualTreeHelper.GetParent(cur);
        }
        if (cur is ListBoxItem { DataContext: DiscoveredModelItem item })
        {
            ApplySelectedDiscoveredModel(item, showBanner: true);
        }
    }

    private void BtnCreateProfileFromModel_Click(object sender, RoutedEventArgs e)
    {
        if (_currentItem is null || sender is not FrameworkElement { Tag: DiscoveredModelItem item }) return;
        CommitEditorFieldsToCurrent(validateStrict: false, out _);
        var src = _currentItem.Profile;

        var duplicate = _profileItems.FirstOrDefault(existing =>
            existing.Profile.Protocol == src.Protocol
            && string.Equals(existing.Profile.BaseUrl.Trim(), src.BaseUrl.Trim(), StringComparison.OrdinalIgnoreCase)
            && string.Equals(existing.Profile.Model.Trim(), item.ModelId, StringComparison.OrdinalIgnoreCase));
        if (duplicate is not null)
        {
            ShowStatusBanner($"左侧配置列表已存在同地址模型「{duplicate.DisplayName}」，无需重复添加。", isError: false);
            return;
        }

        var clone = src.Clone();
        clone.Id = Guid.NewGuid().ToString("N");
        clone.Model = item.ModelId;
        clone.Name = !string.IsNullOrWhiteSpace(item.Model.DisplayName) ? item.Model.DisplayName! : item.ModelId;
        clone.ContextWindowTokens = item.Model.InputTokenLimit is int inputLimit && inputLimit > 0 ? inputLimit : null;
        var newItem = new ProfileListItem(clone, isDefault: false);
        _profileItems.Add(newItem);
        _hasUnsavedProfileChanges = true;
        RefreshProfileListUi();
        ShowStatusBanner($"已另存为独立配置「{newItem.DisplayName}」（共 {_profileItems.Count} 个，点击「保存配置」后落盘）。", isError: false);
        UiMotion.FlashBorder(CardProfileEditor, SuccessGlowColor);
    }

    private async void BtnProbeSingleModel_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is not FrameworkElement { Tag: DiscoveredModelItem item }) return;
            if (!TryPrepareProfileSnapshotForDiscovery(out var snapshot, out var valErr) || snapshot is null)
            {
                ShowStatusBanner(valErr ?? "请先完善接口地址。", isError: true);
                return;
            }

            var targetProfile = _currentItem;
            item.SetProbing();
            LblModelDiscoverySummary.Text = $"正在探查模型「{item.ModelId}」连通性与延迟...";

            var scopeCts = _discoveryScopeCts;
            var scopeToken = scopeCts.Token;
            using var linked = _probeCts is not null
                ? CancellationTokenSource.CreateLinkedTokenSource(scopeToken, _probeCts.Token)
                : CancellationTokenSource.CreateLinkedTokenSource(scopeToken);
            try
            {
                var res = await _aiClient.ProbeModelAsync(snapshot, item.ModelId, linked.Token);
                if (_isClosed || !ReferenceEquals(_currentItem, targetProfile) || !ReferenceEquals(_discoveryScopeCts, scopeCts) || !_discoveredModels.Contains(item)) return;
                item.ApplyProbeResult(res);
                UpdateModelFilterCounts();
                UpdateToggleModelPanelButton();
                LblModelDiscoverySummary.Text = BuildDiscoverySummaryText();
                if (_modelFilterTag == "AVAILABLE")
                {
                    _discoveredModelsView.Refresh();
                    UpdateModelFilterEmptyState();
                }
                if (res.Available)
                {
                    ShowStatusBanner($"模型「{item.ModelId}」探查可用（{res.ElapsedMs} ms）。", isError: false);
                }
                else
                {
                    var reason = string.IsNullOrWhiteSpace(res.Hint) ? (res.ErrorMessage ?? res.Summary) : $"{res.Summary}：{res.Hint}";
                    ShowStatusBanner($"模型「{item.ModelId}」探查不可用（{reason}）。", isError: true);
                }
            }
            catch (OperationCanceledException)
            {
                if (!_isClosed) item.ResetProbingIfPending();
            }
            finally
            {
                // linked disposed by using
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed) ShowStatusBanner($"探查模型异常：{ex.Message}", isError: true);
        }
    }

    private async void BtnBatchProbe_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_probeCts is not null)
            {
                _probeCts.Cancel();
                return;
            }

            if (!TryPrepareProfileSnapshotForDiscovery(out var snapshot, out var valErr) || snapshot is null)
            {
                ShowStatusBanner(valErr ?? "请先完善接口地址。", isError: true);
                return;
            }

            var visible = _discoveredModelsView.Cast<DiscoveredModelItem>().ToList();
            if (visible.Count == 0)
            {
                ShowStatusBanner("当前筛选条件下没有可探查的模型。", isError: false);
                return;
            }

            var unprobed = visible.Where(m => m.ProbeState == AiModelProbeState.NotProbed).ToList();
            var pool = unprobed.Count > 0 ? unprobed : visible;
            var targets = pool.Take(MaxBatchProbeCount).ToList();
            var wasCapped = pool.Count > MaxBatchProbeCount;

            var targetProfile = _currentItem;
            var myCts = new CancellationTokenSource();
            _probeCts = myCts;
            var ct = myCts.Token;
            var byId = targets.ToDictionary(t => t.ModelId, StringComparer.OrdinalIgnoreCase);
            foreach (var t in targets) t.SetProbing();

            SetBatchProbeButtonBusy(true);
            PrgModelDiscovery.Visibility = Visibility.Visible;
            PrgModelDiscovery.IsIndeterminate = false;
            PrgModelDiscovery.Minimum = 0;
            PrgModelDiscovery.Maximum = targets.Count;
            PrgModelDiscovery.Value = 0;
            LblModelDiscoverySummary.Text = $"正在批量探查 0/{targets.Count}（最多 3 路并发）...";

            var doneCount = 0;
            var okCount = 0;
            var progress = new Progress<AiModelProbeResult>(res =>
            {
                if (_isClosed || !ReferenceEquals(_currentItem, targetProfile) || !ReferenceEquals(_probeCts, myCts)) return;
                doneCount++;
                if (res.Available) okCount++;
                if (byId.TryGetValue(res.ModelId, out var row)) row.ApplyProbeResult(res);
                PrgModelDiscovery.Value = doneCount;
                LblModelDiscoverySummary.Text = $"正在批量探查 {doneCount}/{targets.Count} · 可用 {okCount}...";
                UpdateModelFilterCounts();
                UpdateToggleModelPanelButton();
            });

            try
            {
                await _aiClient.ProbeModelsAsync(snapshot, targets.Select(t => t.ModelId).ToList(), maxConcurrency: 3, progress, ct);
                if (_isClosed || !ReferenceEquals(_currentItem, targetProfile) || !ReferenceEquals(_probeCts, myCts)) return;

                UpdateModelFilterCounts();
                UpdateToggleModelPanelButton();
                if (_modelFilterTag == "AVAILABLE")
                {
                    _discoveredModelsView.Refresh();
                    UpdateModelFilterEmptyState();
                }
                LblModelDiscoverySummary.Text = BuildDiscoverySummaryText();
                var capHint = wasCapped ? $"（已按安全上限先探查前 {MaxBatchProbeCount} 个，可输入关键词缩小范围后继续）" : "";
                ShowStatusBanner($"批量探查完成：{okCount}/{targets.Count} 个模型可用{capHint}。", isError: okCount == 0);
                UiMotion.FlashBorder(CardProfileEditor, okCount > 0 ? SuccessGlowColor : CautionGlowColor);
            }
            catch (OperationCanceledException)
            {
                if (!_isClosed && ReferenceEquals(_currentItem, targetProfile) && ReferenceEquals(_probeCts, myCts))
                {
                    foreach (var t in targets) t.ResetProbingIfPending();
                    UpdateModelFilterCounts();
                    UpdateToggleModelPanelButton();
                    LblModelDiscoverySummary.Text = BuildDiscoverySummaryText();
                    ShowStatusBanner($"已停止批量探查（已完成 {doneCount}/{targets.Count}，可用 {okCount}）。", isError: false);
                }
            }
            finally
            {
                if (ReferenceEquals(_probeCts, myCts))
                {
                    CancelAndDispose(ref _probeCts);
                    if (!_isClosed)
                    {
                        SetBatchProbeButtonBusy(false);
                        PrgModelDiscovery.Visibility = Visibility.Collapsed;
                    }
                }
                else
                {
                    try { myCts.Dispose(); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed) ShowStatusBanner($"批量探查异常：{ex.Message}", isError: true);
        }
    }

    private void SyncProbeResultFromTestConnection(AiModelProfile tested, bool available, long elapsedMs, int? httpStatus, string? replyPreview, string? errorText)
    {
        if (_discoveredModels.Count == 0 || string.IsNullOrWhiteSpace(tested.Model)) return;
        var match = _discoveredModels.FirstOrDefault(m => string.Equals(m.ModelId, tested.Model.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match is null) return;
        match.ApplyProbeResult(new AiModelProbeResult
        {
            ModelId = match.ModelId,
            Protocol = tested.Protocol,
            Available = available,
            ElapsedMs = elapsedMs,
            HttpStatus = httpStatus,
            Summary = available
                ? (string.IsNullOrWhiteSpace(replyPreview) ? $"可用 · {elapsedMs} ms" : $"可用 · {elapsedMs} ms · {replyPreview}")
                : $"{(httpStatus.HasValue ? "HTTP " + httpStatus.Value : "不可用")} · {elapsedMs} ms",
            ErrorMessage = errorText
        });
        UpdateModelFilterCounts();
        UpdateToggleModelPanelButton();
        LblModelDiscoverySummary.Text = BuildDiscoverySummaryText();
        if (_modelFilterTag == "AVAILABLE")
        {
            _discoveredModelsView.Refresh();
            UpdateModelFilterEmptyState();
        }
    }

    private void LstDiscoveredModels_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not DependencyObject dep) return;
        var inner = FindVisualChild<ScrollViewer>(dep);
        if (inner is not null)
        {
            var canScrollUp = e.Delta > 0 && inner.VerticalOffset > 0.5;
            var canScrollDown = e.Delta < 0 && inner.VerticalOffset < inner.ScrollableHeight - 0.5;
            if (canScrollUp || canScrollDown) return;
        }
        e.Handled = true;
        var forwarded = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = UIElement.MouseWheelEvent,
            Source = sender
        };
        ProfileEditorScroll.RaiseEvent(forwarded);
    }

    private static T? FindVisualChild<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed) return typed;
            var nested = FindVisualChild<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void ShowStatusBanner(string message, bool isError)
    {
        LblStatusText.Text = message;
        BannerStatus.SetResourceReference(Border.BackgroundProperty,
            isError ? "SystemFillColorCriticalBackgroundBrush" : "SystemFillColorSuccessBackgroundBrush");
        BannerStatus.SetResourceReference(Border.BorderBrushProperty,
            isError ? "SystemFillColorCriticalBrush" : "SystemFillColorSuccessBrush");
        BannerStatus.Visibility = Visibility.Visible;
    }

    private void HideStatusBanner()
    {
        BannerStatus.Visibility = Visibility.Collapsed;
        LblStatusText.Text = "";
    }

    // --------------------------------------------------------- Troubleshooting Skills

    private void LoadSkills(string? selectSkillId = null, string? selectSourcePath = null)
    {
        ExitInlineSkillEditor();
        var warnings = new List<string>();
        var skills = DiagnosticSkills.LoadAll(warnings: warnings);
        var customDir = DiagnosticSkills.DefaultCustomSkillsDirectory;
        LblSkillsDir.Text = $"自定义目录：{customDir}";
        LblSkillsDir.ToolTip = new TooltipInfo("自定义 Skills 目录", customDir, "同 id 的 .md 文件会自动覆写内置 Skill，右键删除可恢复内置版本。");

        _skillItems.Clear();
        foreach (var s in skills)
        {
            _skillItems.Add(new SkillListItem(s));
        }

        var builtInCount = skills.Count(s => !s.IsCustom);
        var customCount = skills.Count(s => s.IsCustom);
        LblSkillsSummary.Text = $"已加载 {skills.Count} 个排障 Skill（内置 {builtInCount} · 自定义/覆写 {customCount}）";
        SkillFilterCustom.Content = customCount > 0 ? $"自定义 {customCount}" : "自定义";

        if (warnings.Count > 0)
        {
            LblSkillWarnings.Text = "Skills 加载告警：\n" + string.Join("\n", warnings);
            BannerSkillWarnings.Visibility = Visibility.Visible;
        }
        else
        {
            BannerSkillWarnings.Visibility = Visibility.Collapsed;
            LblSkillWarnings.Text = "";
        }

        _skillsView.Refresh();
        SelectPreferredSkill(selectSkillId, selectSourcePath);
    }

    private void SelectPreferredSkill(string? selectSkillId, string? selectSourcePath)
    {
        var visible = _skillsView.Cast<SkillListItem>().ToList();
        if (visible.Count == 0)
        {
            LstSkills.SelectedItem = null;
            RenderSkillPreview(null);
            return;
        }

        SkillListItem? target = null;
        if (!string.IsNullOrWhiteSpace(selectSourcePath))
        {
            target = visible.FirstOrDefault(x => string.Equals(x.Skill.SourcePath, selectSourcePath, StringComparison.OrdinalIgnoreCase));
        }
        if (target is null && !string.IsNullOrWhiteSpace(selectSkillId))
        {
            target = visible.FirstOrDefault(x => string.Equals(x.Skill.Id, selectSkillId, StringComparison.OrdinalIgnoreCase));
        }
        LstSkills.SelectedItem = target ?? visible[0];
    }

    private bool FilterSkillItem(object obj)
    {
        if (obj is not SkillListItem item) return false;
        var s = item.Skill;
        if (_skillFilterTag == "CUSTOM")
        {
            if (!s.IsCustom) return false;
        }
        else if (_skillFilterTag != "ALL")
        {
            var normalizedScope = (s.Scope ?? "").Trim().ToLowerInvariant();
            if (_skillFilterTag == AiSkillScope.General)
            {
                if (normalizedScope is AiSkillScope.Deploy or AiSkillScope.EnvShare) return false;
            }
            else if (!string.Equals(normalizedScope, _skillFilterTag, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        var query = TxtSkillSearch?.Text?.Trim();
        if (string.IsNullOrWhiteSpace(query)) return true;
        return s.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
               || s.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
               || s.Description.Contains(query, StringComparison.OrdinalIgnoreCase)
               || s.Triggers.Any(t => t.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    private void TxtSkillSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        var currentId = (LstSkills.SelectedItem as SkillListItem)?.Skill.Id;
        _skillsView.Refresh();
        if (LstSkills.SelectedItem is null)
        {
            SelectPreferredSkill(currentId, null);
        }
    }

    private void SkillFilter_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        if (sender is RadioButton rb && rb.Tag is string tag)
        {
            var currentId = (LstSkills.SelectedItem as SkillListItem)?.Skill.Id;
            _skillFilterTag = tag;
            _skillsView.Refresh();
            SelectPreferredSkill(currentId, null);
        }
    }

    private void LstSkills_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ExitInlineSkillEditor();
        RenderSkillPreview(LstSkills.SelectedItem as SkillListItem);
    }

    private void LstSkills_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        SelectClickedListBoxItem(LstSkills, e.OriginalSource as DependencyObject);
    }

    private void LstSkills_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (LstSkills.SelectedItem is not SkillListItem item)
        {
            e.Handled = true;
            return;
        }

        var s = item.Skill;
        var hasFile = s.IsCustom && !string.IsNullOrWhiteSpace(s.SourcePath) && File.Exists(s.SourcePath);
        MenuSkillEditInline.Visibility = hasFile ? Visibility.Visible : Visibility.Collapsed;
        MenuSkillOverride.Visibility = !s.IsCustom ? Visibility.Visible : Visibility.Collapsed;
        MenuSkillOpenExternal.Visibility = hasFile ? Visibility.Visible : Visibility.Collapsed;
        MenuSkillRevealFolder.Visibility = hasFile ? Visibility.Visible : Visibility.Collapsed;

        MenuSkillDelete.IsEnabled = hasFile;
        MenuSkillDelete.Header = hasFile
            ? (DiagnosticSkills.IsBuiltInId(s.Id) ? "删除自定义覆写（恢复内置）" : "删除自定义 Skill")
            : "内置 Skill 不可删除（可覆写）";
    }

    private void LstSkills_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && LstSkills.SelectedItem is SkillListItem item
            && item.Skill.IsCustom && !string.IsNullOrWhiteSpace(item.Skill.SourcePath) && File.Exists(item.Skill.SourcePath))
        {
            BtnDeleteSkill_Click(sender, e);
            e.Handled = true;
        }
    }

    private void RenderSkillPreview(SkillListItem? item)
    {
        if (item is null)
        {
            LblSkillTitle.Text = "请选择左侧 Skill";
            PanelSkillMetaPills.Visibility = Visibility.Collapsed;
            LblSkillTriggers.Text = "";
            BtnEditSkillInline.Visibility = Visibility.Collapsed;
            BtnOverrideSkill.Visibility = Visibility.Collapsed;
            BtnDuplicateSkill.Visibility = Visibility.Collapsed;
            BtnOpenSkillFile.Visibility = Visibility.Collapsed;
            BtnDeleteSkill.Visibility = Visibility.Collapsed;
            MarkdownBehavior.SetMarkdown(SkillMarkdownHost, null);
            return;
        }

        var s = item.Skill;
        var hasFile = s.IsCustom && !string.IsNullOrWhiteSpace(s.SourcePath) && File.Exists(s.SourcePath);
        LblSkillTitle.Text = s.Name;
        PanelSkillMetaPills.Visibility = Visibility.Visible;
        LblSkillIdPill.Text = s.Id;
        LblSkillScopePill.Text = $"范围：{item.ScopeLabel}";
        LblSkillPriorityPill.Text = $"优先级：{s.Priority}";
        LblSkillSourcePill.Text = item.SourceLabel;

        var triggerPreview = s.Triggers.Count > 0
            ? string.Join("、", s.Triggers.Take(14)) + (s.Triggers.Count > 14 ? $" 等 {s.Triggers.Count} 个" : "")
            : (s.AlwaysOn ? "常驻自动注入（无需关键词触发）" : "无关键词触发");
        LblSkillTriggers.Text = $"触发词：{triggerPreview}";

        BtnEditSkillInline.Visibility = hasFile ? Visibility.Visible : Visibility.Collapsed;
        BtnOverrideSkill.Visibility = !s.IsCustom ? Visibility.Visible : Visibility.Collapsed;
        BtnDuplicateSkill.Visibility = Visibility.Visible;
        BtnOpenSkillFile.Visibility = hasFile ? Visibility.Visible : Visibility.Collapsed;
        BtnDeleteSkill.Visibility = hasFile ? Visibility.Visible : Visibility.Collapsed;
        BtnDeleteSkill.Content = DiagnosticSkills.IsBuiltInId(s.Id) ? "恢复内置" : "删除";

        MarkdownBehavior.SetMarkdown(SkillMarkdownHost, StripDuplicateLeadingHeading(s.Body, s.Name));
    }

    private static string StripDuplicateLeadingHeading(string body, string title)
    {
        var clean = (body ?? "").Replace("\r\n", "\n").TrimStart();
        if (clean.StartsWith("# ", StringComparison.Ordinal))
        {
            var nl = clean.IndexOf('\n');
            var firstLine = (nl >= 0 ? clean[2..nl] : clean[2..]).Trim();
            if (string.Equals(firstLine, title.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return nl >= 0 ? clean[(nl + 1)..].TrimStart() : "";
            }
        }
        return clean;
    }

    private void EnterInlineSkillEditor(DiagnosticSkill skill)
    {
        if (!skill.IsCustom || string.IsNullOrWhiteSpace(skill.SourcePath) || !File.Exists(skill.SourcePath)) return;
        try
        {
            _editingSkillPath = skill.SourcePath;
            var content = File.ReadAllText(skill.SourcePath, CommonUtil.Utf8NoBom);
            _editingSkillOriginalText = content;
            TxtSkillSourceEditor.Text = content;
            LblSkillEditPath.Text = $"正在编辑：{skill.SourcePath}";
            LblSkillEditStatus.Text = "修改后点击「保存修改」立即校验 Frontmatter 并生效";
            SkillPreviewScroll.Visibility = Visibility.Collapsed;
            SkillEditorPanel.Visibility = Visibility.Visible;
            TxtSkillSourceEditor.Focus();
        }
        catch (Exception ex)
        {
            Dialogs.Error($"读取 Skill 文件失败：\n{ex.Message}", "读取失败");
        }
    }

    private void ExitInlineSkillEditor()
    {
        _editingSkillPath = null;
        _editingSkillOriginalText = null;
        SkillEditorPanel.Visibility = Visibility.Collapsed;
        SkillPreviewScroll.Visibility = Visibility.Visible;
    }

    private bool IsInlineSkillEditorDirty() =>
        !string.IsNullOrWhiteSpace(_editingSkillPath)
        && !string.Equals(TxtSkillSourceEditor.Text, _editingSkillOriginalText, StringComparison.Ordinal);

    private void TxtSkillSourceEditor_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (!IsInlineSkillEditorDirty() || Dialogs.Confirm("放弃当前未保存的 Skill 源码修改吗？", "放弃修改"))
            {
                ExitInlineSkillEditor();
            }
            e.Handled = true;
        }
    }

    private void BtnEditSkillInline_Click(object sender, RoutedEventArgs e)
    {
        if (LstSkills.SelectedItem is SkillListItem item)
        {
            EnterInlineSkillEditor(item.Skill);
        }
    }

    private void BtnSaveSkillInline_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_editingSkillPath)) return;
        try
        {
            var path = _editingSkillPath;
            var saved = DiagnosticSkills.SaveCustomSkill(path, TxtSkillSourceEditor.Text);
            WindowCoordinator.NotifyAiSkillsChanged();
            LoadSkills(saved.Id, saved.SourcePath);
            UiMotion.FlashBorder(CardSkillDetail, SuccessGlowColor);
        }
        catch (Exception ex)
        {
            LblSkillEditStatus.Text = $"保存失败：{ex.Message}";
            UiMotion.FlashBorder(CardSkillDetail, CautionGlowColor);
        }
    }

    private void BtnCancelSkillInline_Click(object sender, RoutedEventArgs e)
    {
        ExitInlineSkillEditor();
    }

    private void BtnOverrideSkill_Click(object sender, RoutedEventArgs e)
    {
        if (LstSkills.SelectedItem is not SkillListItem item) return;
        try
        {
            var path = DiagnosticSkills.ExportSingleBuiltInSkill(item.Skill.Id, overwrite: true);
            WindowCoordinator.NotifyAiSkillsChanged();
            SkillFilterAll.IsChecked = true;
            _skillFilterTag = "ALL";
            TxtSkillSearch.Text = "";
            LoadSkills(item.Skill.Id, path);
            if (LstSkills.SelectedItem is SkillListItem refreshed && refreshed.Skill.IsCustom
                && string.Equals(refreshed.Skill.SourcePath, path, StringComparison.OrdinalIgnoreCase))
            {
                EnterInlineSkillEditor(refreshed.Skill);
            }
        }
        catch (Exception ex)
        {
            Dialogs.Error($"创建自定义覆写失败：\n{ex.Message}", "覆写失败");
        }
    }

    private void BtnDuplicateSkill_Click(object sender, RoutedEventArgs e)
    {
        if (LstSkills.SelectedItem is not SkillListItem item) return;
        try
        {
            var path = DiagnosticSkills.DuplicateSkillToCustom(item.Skill);
            WindowCoordinator.NotifyAiSkillsChanged();
            SkillFilterAll.IsChecked = true;
            _skillFilterTag = "ALL";
            TxtSkillSearch.Text = "";
            LoadSkills(selectSkillId: null, selectSourcePath: path);
            if (LstSkills.SelectedItem is SkillListItem created && created.Skill.IsCustom
                && string.Equals(created.Skill.SourcePath, path, StringComparison.OrdinalIgnoreCase))
            {
                EnterInlineSkillEditor(created.Skill);
            }
        }
        catch (Exception ex)
        {
            Dialogs.Error($"复制 Skill 失败：\n{ex.Message}", "复制失败");
        }
    }

    private void BtnDeleteSkill_Click(object sender, RoutedEventArgs e)
    {
        if (LstSkills.SelectedItem is not SkillListItem item) return;
        var s = item.Skill;
        if (!s.IsCustom || string.IsNullOrWhiteSpace(s.SourcePath))
        {
            Dialogs.Info("内置排障 Skill 不可直接删除。若需修改内容，可右键选择「覆写为自定义 Skill」。", "提示");
            return;
        }

        var isOverride = DiagnosticSkills.IsBuiltInId(s.Id);
        var prompt = isOverride
            ? $"确定删除自定义覆写文件吗？\n{s.SourcePath}\n\n删除后将自动恢复内置 Skill「{s.Name}」。"
            : $"确定要删除自定义 Skill「{s.Name}」吗？\n将同时删除磁盘文件：\n{s.SourcePath}";
        var title = isOverride ? "恢复内置 Skill" : "删除自定义 Skill";
        if (!Dialogs.Confirm(prompt, title)) return;

        try
        {
            var removed = DiagnosticSkills.DeleteCustomSkill(s);
            WindowCoordinator.NotifyAiSkillsChanged();
            LoadSkills(isOverride ? s.Id : null);
            if (removed)
            {
                UiMotion.FlashBorder(CardSkillDetail, SuccessGlowColor);
            }
            else
            {
                Dialogs.Info($"未在磁盘找到该 Skill 文件（可能已被外部删除）：\n{s.SourcePath}", "文件不存在");
                UiMotion.FlashBorder(CardSkillDetail, CautionGlowColor);
            }
        }
        catch (Exception ex)
        {
            Dialogs.Error($"删除 Skill 失败：\n{ex.Message}", "删除失败");
        }
    }

    private void MenuSkillCopyMd_Click(object sender, RoutedEventArgs e)
    {
        if (LstSkills.SelectedItem is not SkillListItem item) return;
        try
        {
            Clipboard.SetText(item.Skill.Markdown);
            UiMotion.FlashBorder(CardSkillDetail, SuccessGlowColor);
        }
        catch (Exception ex)
        {
            Dialogs.Error($"复制 Markdown 失败：\n{ex.Message}", "复制失败");
        }
    }

    private void MenuSkillRevealFolder_Click(object sender, RoutedEventArgs e)
    {
        if (LstSkills.SelectedItem is not SkillListItem item || string.IsNullOrWhiteSpace(item.Skill.SourcePath)) return;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{item.Skill.SourcePath}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Dialogs.Error($"定位文件失败：\n{ex.Message}", "打开失败");
        }
    }

    private void BtnRefreshSkills_Click(object sender, RoutedEventArgs e)
    {
        var selected = LstSkills.SelectedItem as SkillListItem;
        LoadSkills(selected?.Skill.Id, selected?.Skill.SourcePath);
    }

    private void BtnNewSkill_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = DiagnosticSkills.DefaultCustomSkillsDirectory;
            var stem = $"custom-{DateTime.Now:yyyyMMdd-HHmmss}";
            var fileName = stem + ".md";
            var suffix = 2;
            while (File.Exists(Path.Combine(dir, fileName)))
            {
                fileName = $"{stem}-{suffix++}.md";
            }
            var createdPath = DiagnosticSkills.CreateBlankSkillTemplate(dir, fileName);
            WindowCoordinator.NotifyAiSkillsChanged();
            SkillFilterAll.IsChecked = true;
            _skillFilterTag = "ALL";
            TxtSkillSearch.Text = "";
            LoadSkills(selectSkillId: null, selectSourcePath: createdPath);
            if (LstSkills.SelectedItem is SkillListItem created && created.Skill.IsCustom
                && string.Equals(created.Skill.SourcePath, createdPath, StringComparison.OrdinalIgnoreCase))
            {
                EnterInlineSkillEditor(created.Skill);
            }
        }
        catch (Exception ex)
        {
            Dialogs.Error($"创建自定义 Skill 失败：\n{ex.Message}", "创建失败");
        }
    }

    private void BtnExportSkills_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = DiagnosticSkills.DefaultCustomSkillsDirectory;
            DiagnosticSkills.ExportBuiltInSkillsToDirectory(dir);
            WindowCoordinator.NotifyAiSkillsChanged();
            var selectedId = (LstSkills.SelectedItem as SkillListItem)?.Skill.Id;
            LoadSkills(selectedId);
            Dialogs.Info($"已将 {DiagnosticSkills.BuiltIn.Count} 个内置排障 Skills 导出至：\n{dir}\n\n可直接在列表中右键编辑或删除覆写文件。", "导出完成");
        }
        catch (Exception ex)
        {
            Dialogs.Error($"导出内置 Skills 失败：\n{ex.Message}", "导出失败");
        }
    }

    private void BtnOpenSkillsDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = DiagnosticSkills.DefaultCustomSkillsDirectory;
            Directory.CreateDirectory(dir);
            OpenPathWithShell(dir);
        }
        catch (Exception ex)
        {
            Dialogs.Error($"打开 Skills 目录失败：\n{ex.Message}", "打开失败");
        }
    }

    private void BtnOpenSkillFile_Click(object sender, RoutedEventArgs e)
    {
        if (LstSkills.SelectedItem is not SkillListItem item || string.IsNullOrWhiteSpace(item.Skill.SourcePath)) return;
        try
        {
            OpenPathWithShell(item.Skill.SourcePath);
        }
        catch (Exception ex)
        {
            Dialogs.Error($"打开 Skill 文件失败：\n{ex.Message}", "打开失败");
        }
    }

    private static void SelectClickedListBoxItem(ListBox listBox, DependencyObject? source)
    {
        var cur = source;
        while (cur is not null && cur is not ListBoxItem)
        {
            cur = VisualTreeHelper.GetParent(cur);
        }
        if (cur is ListBoxItem lbi)
        {
            lbi.IsSelected = true;
            lbi.Focus();
        }
    }

    private static void OpenPathWithShell(string path)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = path,
            UseShellExecute = true
        });
    }

    internal static string GetProtocolShortLabel(AiApiProtocol protocol) => protocol switch
    {
        AiApiProtocol.OpenAiChatCompletions => "Chat Completions",
        AiApiProtocol.OpenAiResponses => "Responses API",
        AiApiProtocol.AnthropicMessages => "Anthropic Messages",
        AiApiProtocol.GeminiApi => "Gemini API",
        _ => protocol.ToString()
    };

    internal static string GetScopeDisplayName(string? scope) => (scope ?? "").Trim().ToLowerInvariant() switch
    {
        AiSkillScope.Deploy => "迁移部署",
        AiSkillScope.EnvShare => "环境共享",
        _ => "通用"
    };

    private sealed record ProtocolChoice(AiApiProtocol Protocol, string Label, string ShortLabel, string Description);

    private sealed record CachedModelDiscovery(IReadOnlyList<DiscoveredModelItem> Items, string EndpointUrl, long ElapsedMs, bool Truncated);

    private sealed class DiscoveredModelItem : INotifyPropertyChanged
    {
        private bool _isCurrentModel;
        private AiModelProbeState _probeState = AiModelProbeState.NotProbed;
        private AiModelProbeResult? _probeResult;

        public DiscoveredModelItem(AiDiscoveredModel model)
        {
            Model = model;
            var parts = new List<string>();
            var ctx = AiDiscoveredModel.FormatTokenCount(model.InputTokenLimit);
            if (!string.IsNullOrEmpty(ctx)) parts.Add(ctx + " 上下文");
            if (!string.IsNullOrWhiteSpace(model.OwnedBy)) parts.Add(CommonUtil.TruncateForDisplay(model.OwnedBy, 18));
            MetaBadge = string.Join(" · ", parts);
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public AiDiscoveredModel Model { get; }
        public string ModelId => Model.Id;
        public bool IsChatCapable => Model.IsChatCapable;
        public bool IsNonChat => !Model.IsChatCapable;
        public string MetaBadge { get; }
        public bool HasMetaBadge => !string.IsNullOrEmpty(MetaBadge);

        public bool IsCurrentModel
        {
            get => _isCurrentModel;
            set
            {
                if (_isCurrentModel == value) return;
                _isCurrentModel = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SelectButtonText));
                OnPropertyChanged(nameof(CanSelect));
            }
        }

        public AiModelProbeState ProbeState => _probeState;
        public AiModelProbeResult? ProbeResult => _probeResult;
        public long ProbeElapsedMsSortKey => _probeState == AiModelProbeState.Available && _probeResult is not null ? _probeResult.ElapsedMs : long.MaxValue;
        public bool HasProbeBadge => _probeState != AiModelProbeState.NotProbed;
        public bool CanProbe => _probeState != AiModelProbeState.Probing;
        public bool CanSelect => !_isCurrentModel;
        public string SelectButtonText => _isCurrentModel ? "已选" : "选用";

        public string ProbeBadgeText => _probeState switch
        {
            AiModelProbeState.Probing => "探查中...",
            AiModelProbeState.Available => _probeResult is not null ? $"✓ {_probeResult.ElapsedMs}ms" : "✓ 可用",
            AiModelProbeState.Unavailable => _probeResult?.HttpStatus is { } code ? $"✕ {code}" : "✕ 不可用",
            _ => ""
        };

        public string SubInfoText
        {
            get
            {
                if (_probeState == AiModelProbeState.Probing) return "正在发送极简 ping 验证真实可用性与延迟...";
                if (_probeState == AiModelProbeState.Available && _probeResult is not null)
                {
                    return string.IsNullOrWhiteSpace(Model.DisplayName)
                        ? _probeResult.Summary
                        : $"{Model.DisplayName} · {_probeResult.Summary}";
                }
                if (_probeState == AiModelProbeState.Unavailable && _probeResult is not null)
                {
                    if (!string.IsNullOrWhiteSpace(_probeResult.Hint)) return $"{_probeResult.Summary} · {_probeResult.Hint}";
                    if (!string.IsNullOrWhiteSpace(_probeResult.ErrorMessage)) return _probeResult.ErrorMessage;
                    return _probeResult.Summary;
                }
                if (!string.IsNullOrWhiteSpace(Model.DisplayName)) return Model.DisplayName;
                return Model.Description ?? "";
            }
        }

        public bool HasSubInfo => !string.IsNullOrWhiteSpace(SubInfoText);

        public string TooltipText
        {
            get
            {
                var sb = new StringBuilder();
                sb.Append("模型 ID：").Append(Model.Id);
                if (!string.IsNullOrWhiteSpace(Model.DisplayName)) sb.Append("\n显示名称：").Append(Model.DisplayName);
                if (!string.IsNullOrWhiteSpace(Model.OwnedBy)) sb.Append("\n所属方：").Append(Model.OwnedBy);
                var inTok = AiDiscoveredModel.FormatTokenCount(Model.InputTokenLimit);
                var outTok = AiDiscoveredModel.FormatTokenCount(Model.OutputTokenLimit);
                if (inTok is not null || outTok is not null)
                {
                    sb.Append("\nToken 上限：输入 ").Append(inTok ?? "未知").Append(" / 输出 ").Append(outTok ?? "未知");
                }
                if (Model.SupportedMethods.Count > 0)
                {
                    sb.Append("\n支持能力：").Append(string.Join(", ", Model.SupportedMethods));
                }
                if (!Model.IsChatCapable) sb.Append("\n类型提示：疑似非文本对话模型（向量/语音/绘图/审核等）");
                if (_probeResult is not null)
                {
                    sb.Append("\n探查结果：").Append(_probeResult.Available ? _probeResult.Summary : (_probeResult.ErrorMessage ?? _probeResult.Summary));
                    if (!string.IsNullOrWhiteSpace(_probeResult.Hint)) sb.Append("\n建议：").Append(_probeResult.Hint);
                }
                return sb.ToString();
            }
        }

        public void SetProbing()
        {
            _probeState = AiModelProbeState.Probing;
            NotifyProbeProperties();
        }

        public void ResetProbingIfPending()
        {
            if (_probeState != AiModelProbeState.Probing) return;
            _probeState = _probeResult is null
                ? AiModelProbeState.NotProbed
                : (_probeResult.Available ? AiModelProbeState.Available : AiModelProbeState.Unavailable);
            NotifyProbeProperties();
        }

        public void ApplyProbeResult(AiModelProbeResult result)
        {
            _probeResult = result;
            _probeState = result.Available ? AiModelProbeState.Available : AiModelProbeState.Unavailable;
            NotifyProbeProperties();
        }

        private void NotifyProbeProperties()
        {
            OnPropertyChanged(nameof(ProbeState));
            OnPropertyChanged(nameof(ProbeResult));
            OnPropertyChanged(nameof(ProbeElapsedMsSortKey));
            OnPropertyChanged(nameof(HasProbeBadge));
            OnPropertyChanged(nameof(ProbeBadgeText));
            OnPropertyChanged(nameof(CanProbe));
            OnPropertyChanged(nameof(SubInfoText));
            OnPropertyChanged(nameof(HasSubInfo));
            OnPropertyChanged(nameof(TooltipText));
        }

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }

    private void LoadAgentSettingsUi()
    {
        try { _agentSettings = _configStore.Load().Agent.Clone(); }
        catch { _agentSettings = new AiAgentSettings(); }
        TxtRepoUrl.Text = string.IsNullOrWhiteSpace(_agentSettings.RepositoryUrl) ? AiProtocolDefaults.DefaultRepositoryUrl : _agentSettings.RepositoryUrl;
        PwdGitHubToken.Password = _agentSettings.GitHubToken;
        ChkEnableTools.IsChecked = _agentSettings.EnableTools;
        ChkAllowReadLocal.IsChecked = _agentSettings.Permissions.AllowReadLocal;
        ChkAllowReadGitHub.IsChecked = _agentSettings.Permissions.AllowReadGitHub;
        ChkAllowLocalWrite.IsChecked = _agentSettings.Permissions.AllowLocalWrite;
        ChkAllowGitHubWrite.IsChecked = _agentSettings.Permissions.AllowGitHubWrite;
        TxtMaxToolRounds.Text = Math.Clamp(_agentSettings.Permissions.MaxToolRounds, 1, 20).ToString(CultureInfo.InvariantCulture);
        TxtMcpPort.Text = (_agentSettings.Mcp.Port is >= 1 and <= 65535 ? _agentSettings.Mcp.Port : AiProtocolDefaults.DefaultMcpPort).ToString(CultureInfo.InvariantCulture);
        PwdMcpAuthToken.Password = _agentSettings.Mcp.AuthToken;
        RefreshMcpStatusUi();
    }

    private bool ReadAgentSettingsFromUi(out string error)
    {
        error = "";
        var repoUrl = TxtRepoUrl.Text.Trim();
        if (!GitHubRepoClient.TryParseRepo(repoUrl, out _, out _, out var repoErr))
        {
            error = repoErr;
            return false;
        }
        if (!int.TryParse(TxtMaxToolRounds.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var rounds) || rounds is < 1 or > 20)
        {
            error = "最大工具轮次需为 1..20 的整数。";
            return false;
        }
        if (!int.TryParse(TxtMcpPort.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
        {
            error = "MCP HTTP 端口需为 1..65535 的整数。";
            return false;
        }
        _agentSettings.RepositoryUrl = repoUrl;
        if (!string.IsNullOrEmpty(PwdGitHubToken.Password) || !_agentSettings.GitHubTokenDecryptFailed)
        {
            _agentSettings.GitHubToken = PwdGitHubToken.Password;
        }
        _agentSettings.EnableTools = ChkEnableTools.IsChecked == true;
        _agentSettings.Permissions.AllowReadLocal = ChkAllowReadLocal.IsChecked == true;
        _agentSettings.Permissions.AllowReadGitHub = ChkAllowReadGitHub.IsChecked == true;
        _agentSettings.Permissions.AllowLocalWrite = ChkAllowLocalWrite.IsChecked == true;
        _agentSettings.Permissions.AllowGitHubWrite = ChkAllowGitHubWrite.IsChecked == true;
        _agentSettings.Permissions.MaxToolRounds = rounds;
        _agentSettings.Mcp.Port = port;
        if (!string.IsNullOrEmpty(PwdMcpAuthToken.Password) || !_agentSettings.Mcp.AuthTokenDecryptFailed)
        {
            _agentSettings.Mcp.AuthToken = PwdMcpAuthToken.Password;
        }
        return true;
    }

    private void RefreshMcpStatusUi()
    {
        var running = App.SharedMcpHttpHost?.IsRunning == true;
        TxtMcpStatus.Text = running ? $"运行中：{App.SharedMcpHttpHost!.EndpointUrl}" : "未启动";
        BtnToggleMcpHttp.Content = running ? "停止 HTTP MCP" : "启动 HTTP MCP";
    }

    private void BtnSaveAgentSettings_Click(object sender, RoutedEventArgs e)
    {
        if (!ReadAgentSettingsFromUi(out var err))
        {
            LblAgentStatus.Text = err;
            return;
        }
        try
        {
            var data = _configStore.Load();
            data.Agent = _agentSettings.Clone();
            _configStore.Save(data);
            WindowCoordinator.NotifyAiConfigChanged();
            LblAgentStatus.Text = $"已加密保存至 {_configStore.ConfigPath}（工具权限与 MCP 同步生效）。";
        }
        catch (Exception ex)
        {
            LblAgentStatus.Text = $"保存失败：{ex.Message}";
        }
    }

    private void BtnToggleMcpHttp_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (App.SharedMcpHttpHost?.IsRunning == true)
            {
                App.SharedMcpHttpHost.Dispose();
                App.SharedMcpHttpHost = null;
                LblAgentStatus.Text = "已停止本机 HTTP MCP 服务。";
                RefreshMcpStatusUi();
                return;
            }
            if (!ReadAgentSettingsFromUi(out var err))
            {
                LblAgentStatus.Text = err;
                return;
            }
            var data = _configStore.Load();
            _agentSettings.Mcp.Enabled = true;
            data.Agent = _agentSettings.Clone();
            _configStore.Save(data);
            var server = App.CreateConfiguredMcpServer();
            var host = new McpHttpHost(server, _agentSettings.Mcp.Port);
            host.Start();
            App.SharedMcpHttpHost = host;
            LblAgentStatus.Text = $"已启动 MCP {McpServer.LatestProtocolVersion} Streamable HTTP：{host.EndpointUrl}";
            RefreshMcpStatusUi();
        }
        catch (Exception ex)
        {
            LblAgentStatus.Text = $"切换 MCP HTTP 服务失败：{ex.Message}";
            RefreshMcpStatusUi();
        }
    }

    private void BtnCopyMcpStdioConfig_Click(object sender, RoutedEventArgs e)
    {
        var exe = Environment.ProcessPath ?? "XbotDeployer.exe";
        var cfg = JsonSerializer.Serialize(new
        {
            mcpServers = new
            {
                xbotdeployer = new { command = exe, args = new[] { "--mcp-stdio" } }
            }
        }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        Clipboard.SetText(cfg);
        LblAgentStatus.Text = "已复制 MCP stdio 配置 JSON 到剪贴板。";
    }

    private void BtnCopyMcpHttpConfig_Click(object sender, RoutedEventArgs e)
    {
        var port = int.TryParse(TxtMcpPort.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) && p is >= 1 and <= 65535
            ? p : AiProtocolDefaults.DefaultMcpPort;
        var url = $"http://127.0.0.1:{port}/mcp";
        var serverObj = string.IsNullOrEmpty(PwdMcpAuthToken.Password)
            ? (object)new { url }
            : new { url, headers = new Dictionary<string, string> { ["Authorization"] = "Bearer <你的令牌>" } };
        var cfg = JsonSerializer.Serialize(new
        {
            mcpServers = new { xbotdeployer = serverObj }
        }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        Clipboard.SetText(cfg);
        LblAgentStatus.Text = "已复制 MCP Streamable HTTP 配置 JSON 到剪贴板（令牌使用占位符）。";
    }

    private sealed class ProfileListItem(AiModelProfile profile, bool isDefault)
    {
        public AiModelProfile Profile { get; } = profile;
        public bool IsDefault { get; set; } = isDefault;
        public string DisplayName => string.IsNullOrWhiteSpace(Profile.Name) ? "未命名配置" : Profile.Name;
        public string Subtitle => $"{GetProtocolShortLabel(Profile.Protocol)} · {(string.IsNullOrWhiteSpace(Profile.Model) ? "未填模型" : Profile.Model)}";
    }

    private sealed class SkillListItem(DiagnosticSkill skill)
    {
        public DiagnosticSkill Skill { get; } = skill;
        public string Name => Skill.Name;
        public string Description => string.IsNullOrWhiteSpace(Skill.Description) ? "无说明" : Skill.Description;
        public bool AlwaysOn => Skill.AlwaysOn;
        public string ScopeLabel => GetScopeDisplayName(Skill.Scope);
        public string SourceLabel => Skill.IsCustom
            ? (DiagnosticSkills.IsBuiltInId(Skill.Id) ? "覆写内置" : "自定义")
            : "内置";
        public string TriggerCountLabel => Skill.AlwaysOn ? "自动常驻" : $"{Skill.Triggers.Count} 触发词";
    }
}
