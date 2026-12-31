using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using XbotDeployer.Controls;
using XbotDeployer.Core.Ai;

namespace XbotDeployer;

public partial class AiDiagnoseWindow : FluentWindow
{
    private static readonly Color SuccessGlowColor = Color.FromArgb(170, 16, 156, 86);
    private static readonly Color CautionGlowColor = Color.FromArgb(170, 217, 155, 38);

    private readonly string _scope;
    private readonly string _initialTargetError;
    private readonly string _recentLogs;
    private readonly string? _safeMetadata;
    private readonly string? _shadowBotRoot;
    private readonly IReadOnlyList<string> _explicitSecrets;
    private readonly AiConfigStore _configStore;
    private readonly bool _autoStart;
    private readonly AiClient _aiClient = new();
    private readonly DispatcherTimer _renderTimer;

    private readonly ObservableCollection<ModelChoiceItem> _modelChoices = [];
    private readonly ObservableCollection<SelectableSkillItem> _skillItems = [];

    private DiagnosticContext _currentContext;
    private CancellationTokenSource? _analyzeCts;
    private AiUsage? _currentUsage;
    private readonly StringBuilder _streamText = new();
    private readonly StringBuilder _streamReasoning = new();
    private readonly StringBuilder _streamRefusal = new();
    private bool _renderDirty;
    private bool _isAnalyzing;
    private bool _isClosed;
    private int _copyFeedbackVersion;
    private string _latestReportMarkdown = "";

    public AiDiagnoseWindow(
        string scope,
        string? targetError,
        string recentLogs,
        string? safeMetadata = null,
        string? shadowBotRoot = null,
        IReadOnlyList<string>? explicitSecrets = null,
        AiConfigStore? configStore = null,
        bool autoStart = true)
    {
        InitializeComponent();
        _scope = string.IsNullOrWhiteSpace(scope) ? AiSkillScope.General : scope.Trim();
        _initialTargetError = targetError ?? "";
        _recentLogs = recentLogs ?? "";
        _safeMetadata = safeMetadata;
        _shadowBotRoot = shadowBotRoot;
        _explicitSecrets = explicitSecrets is null ? [] : explicitSecrets.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
        _configStore = configStore ?? new AiConfigStore();
        _autoStart = autoStart;

        try
        {
            SystemThemeWatcher.Watch(this);
        }
        catch
        {
            // Theme watching is optional.
        }

        _renderTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(85)
        };
        _renderTimer.Tick += RenderTimer_Tick;

        CmbProfiles.ItemsSource = _modelChoices;
        ItemsSkills.ItemsSource = _skillItems;

        _currentContext = BuildSanitizedContext(_initialTargetError);
        TxtTargetError.Text = _currentContext.TargetError;
        TxtSanitizedPreview.Text = _currentContext.SanitizedContextPreview;

        WindowCoordinator.AiConfigChanged += OnExternalAiConfigChanged;
        WindowCoordinator.AiSkillsChanged += OnExternalAiSkillsChanged;
        Loaded += AiDiagnoseWindow_Loaded;
    }

    private async void AiDiagnoseWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            ReloadProfiles(preserveSelectionId: null);
            // 模型配置加载完成后重建一次上下文预览，确保已保存 API 密钥参与初始脱敏
            _currentContext = BuildSanitizedContext(_initialTargetError);
            TxtTargetError.Text = _currentContext.TargetError;
            TxtSanitizedPreview.Text = _currentContext.SanitizedContextPreview;
            ReloadSkills(preserveManualSelection: false);
            UiMotion.FadeIn(RootContent, 180, 6);

            if (_autoStart && _modelChoices.Count > 0 && !string.IsNullOrWhiteSpace(TxtTargetError.Text))
            {
                await StartAnalysisAsync();
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed) ShowErrorBanner($"初始化 AI 诊断窗口异常：{ex.Message}");
        }
    }

    private void OnExternalAiConfigChanged(object? sender, EventArgs e)
    {
        if (_isClosed) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_isClosed) return;
            var currentId = (CmbProfiles.SelectedItem as ModelChoiceItem)?.Profile.Id;
            ReloadProfiles(currentId);
        });
    }

    private void OnExternalAiSkillsChanged(object? sender, EventArgs e)
    {
        if (_isClosed) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_isClosed) return;
            ReloadSkills(preserveManualSelection: true);
        });
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        WindowCoordinator.AiConfigChanged -= OnExternalAiConfigChanged;
        WindowCoordinator.AiSkillsChanged -= OnExternalAiSkillsChanged;
        _renderTimer.Stop();
        try { _analyzeCts?.Cancel(); } catch { }
        _analyzeCts?.Dispose();
        _analyzeCts = null;
        _aiClient.Dispose();
        base.OnClosed(e);
    }

    private DiagnosticContext BuildSanitizedContext(string? targetErrorOverride)
    {
        var allSecrets = CollectEffectiveSecrets();
        return DiagnosticContextCollector.BuildContext(
            targetError: targetErrorOverride,
            recentLogs: _recentLogs,
            safeMetadata: _safeMetadata,
            shadowBotRoot: _shadowBotRoot,
            explicitSecrets: allSecrets);
    }

    private List<string> CollectEffectiveSecrets()
    {
        var secrets = new List<string>(_explicitSecrets);
        foreach (var item in _modelChoices)
        {
            if (!string.IsNullOrWhiteSpace(item.Profile.ApiKey))
            {
                secrets.Add(item.Profile.ApiKey);
            }
        }
        try
        {
            var ag = _configStore.Load().Agent;
            if (!string.IsNullOrWhiteSpace(ag.GitHubToken)) secrets.Add(ag.GitHubToken);
            if (!string.IsNullOrWhiteSpace(ag.Mcp.AuthToken)) secrets.Add(ag.Mcp.AuthToken);
        }
        catch { }
        return secrets;
    }

    private void ReloadProfiles(string? preserveSelectionId)
    {
        AiConfigData data;
        try
        {
            data = _configStore.Load();
        }
        catch (Exception ex)
        {
            ShowErrorBanner($"读取模型配置失败：{ex.Message}");
            return;
        }
        _modelChoices.Clear();
        foreach (var profile in data.Profiles)
        {
            _modelChoices.Add(new ModelChoiceItem(profile.Clone()));
        }

        if (_modelChoices.Count == 0)
        {
            CmbProfiles.IsEnabled = false;
            LblProtocolBadge.Text = "未配置";
            BtnAnalyze.IsEnabled = false;
            if (!_isAnalyzing && string.IsNullOrWhiteSpace(_latestReportMarkdown))
            {
                ShowEmptyState(noModel: true);
                LblRunStatus.Text = "请先配置至少一个自定义 AI 模型";
            }
            return;
        }

        CmbProfiles.IsEnabled = !_isAnalyzing;
        BtnAnalyze.IsEnabled = !_isAnalyzing;

        var targetId = preserveSelectionId ?? data.ActiveProfileId;
        var chosen = _modelChoices.FirstOrDefault(m => string.Equals(m.Profile.Id, targetId, StringComparison.Ordinal))
                     ?? _modelChoices[0];
        CmbProfiles.SelectedItem = chosen;
        UpdateProtocolBadge(chosen.Profile);

        if (!_isAnalyzing && string.IsNullOrWhiteSpace(_latestReportMarkdown) && BannerDiagnoseError.Visibility != Visibility.Visible)
        {
            ShowEmptyState(noModel: false);
            LblRunStatus.Text = "就绪 · 点击「开始分析」发起排障诊断";
        }
    }

    private void ReloadSkills(bool preserveManualSelection)
    {
        var prevSelected = preserveManualSelection
            ? _skillItems.Where(s => s.IsSelected).Select(s => s.Skill.Id).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
        var prevKnown = preserveManualSelection
            ? _skillItems.Select(s => s.Skill.Id).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

        var allSkills = DiagnosticSkills.LoadAll();
        var matches = SkillRouter.MatchSkills(allSkills, _scope, TxtTargetError.Text, _currentContext.RecentLogs, maxMatched: 3);
        var matchMap = matches.ToDictionary(m => m.Skill.Id, StringComparer.OrdinalIgnoreCase);

        _skillItems.Clear();
        foreach (var skill in allSkills)
        {
            matchMap.TryGetValue(skill.Id, out var match);
            var isSelected = prevSelected is not null
                ? prevSelected.Contains(skill.Id) || (skill.AlwaysOn && !prevKnown!.Contains(skill.Id))
                : match is not null || skill.AlwaysOn;
            _skillItems.Add(new SelectableSkillItem(skill, match, isSelected));
        }

        UpdateContextSummaryHeader();
    }

    private void UpdateContextSummaryHeader()
    {
        var selectedCount = _skillItems.Count(s => s.IsSelected);
        var alwaysCount = _skillItems.Count(s => s.IsSelected && s.Skill.AlwaysOn);
        LblContextSummary.Text = $"已选中 {selectedCount} 个排障 Skill（含 {alwaysCount} 个常驻）· 上下文已自动脱敏（点击预览或微调）";
    }

    private void ShowEmptyState(bool noModel)
    {
        EmptyNoModelState.Visibility = noModel ? Visibility.Visible : Visibility.Collapsed;
        IdlePromptState.Visibility = noModel ? Visibility.Collapsed : Visibility.Visible;
        ResultScroll.Visibility = Visibility.Collapsed;
    }

    private void ShowResultArea()
    {
        EmptyNoModelState.Visibility = Visibility.Collapsed;
        IdlePromptState.Visibility = Visibility.Collapsed;
        ResultScroll.Visibility = Visibility.Visible;
    }

    private void UpdateProtocolBadge(AiModelProfile profile)
    {
        var mode = profile.EnableStreaming ? "流式" : "非流式";
        LblProtocolBadge.Text = $"{AiSettingsWindow.GetProtocolShortLabel(profile.Protocol)} · {mode}";
    }

    private void CmbProfiles_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbProfiles.SelectedItem is ModelChoiceItem chosen)
        {
            UpdateProtocolBadge(chosen.Profile);
        }
    }

    private void SkillCheck_Click(object sender, RoutedEventArgs e)
    {
        UpdateContextSummaryHeader();
    }

    private async void BtnAnalyze_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await StartAnalysisAsync();
        }
        catch (Exception ex)
        {
            if (!_isClosed) ShowErrorBanner($"发起分析异常：{ex.Message}");
        }
    }

    private void BtnStop_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _analyzeCts?.Cancel();
            LblRunStatus.Text = "正在停止流式生成...";
        }
        catch
        {
            // Ignore cancellation races.
        }
    }

    private void BtnOpenSettings_Click(object sender, RoutedEventArgs e)
    {
        WindowCoordinator.ShowOrActivateAiSettings(tabIndex: 0, configStore: _configStore);
    }

    private async Task StartAnalysisAsync()
    {
        if (_isAnalyzing) return;
        if (CmbProfiles.SelectedItem is not ModelChoiceItem chosen)
        {
            ShowEmptyState(noModel: true);
            return;
        }

        var profile = chosen.Profile.Clone();
        var secrets = CollectEffectiveSecrets();

        // 重新根据用户最新编辑的目标报错做脱敏与上下文刷新
        _currentContext = BuildSanitizedContext(TxtTargetError.Text);

        var selectedSkills = _skillItems.Where(s => s.IsSelected).Select(s => s.Skill).ToList();
        var prompts = DiagnosticContextCollector.BuildPrompts(
            _currentContext,
            selectedSkills,
            TxtExtraQuestion.Text,
            secrets);
        TxtSanitizedPreview.Text = prompts.SanitizedContextPreview;

        var messages = new List<AiChatMessage>
        {
            new(AiChatRole.Developer, prompts.SystemPrompt),
            new(AiChatRole.User, prompts.UserPrompt)
        };

        _streamText.Clear();
        _streamReasoning.Clear();
        _streamRefusal.Clear();
        _latestReportMarkdown = "";
        _currentUsage = null;
        _renderDirty = false;

        HideErrorBanner();
        ExpReasoning.Visibility = Visibility.Collapsed;
        ExpReasoning.IsExpanded = false;
        TxtReasoning.Text = "";
        PillUsage.Visibility = Visibility.Collapsed;
        LblUsage.Text = "";
        MarkdownBehavior.SetMarkdown(MarkdownResultHost, null);
        ShowResultArea();

        _analyzeCts?.Dispose();
        var myCts = new CancellationTokenSource();
        _analyzeCts = myCts;
        var ct = myCts.Token;

        SetAnalyzingUi(true);
        LblRunStatus.Text = profile.EnableStreaming ? "正在流式接收诊断结果..." : "正在等待模型返回诊断结果...";
        var sw = Stopwatch.StartNew();
        _renderTimer.Start();

        var progress = new Progress<AiStreamDelta>(delta =>
        {
            if (_isClosed || !ReferenceEquals(_analyzeCts, myCts)) return;
            ApplyDelta(delta);
        });

        var toolStatus = new Progress<string>(msg =>
        {
            if (_isClosed || !ReferenceEquals(_analyzeCts, myCts)) return;
            LblRunStatus.Text = msg;
        });

        AiAgentSettings agentCfg;
        try { agentCfg = _configStore.Load().Agent ?? new AiAgentSettings(); }
        catch { agentCfg = new AiAgentSettings(); }
        var toolCtx = new XbotToolContext
        {
            AgentSettings = agentCfg,
            ShadowBotRoot = _shadowBotRoot,
            ExplicitSecrets = secrets,
            ConfirmWriteAsync = (def, argsJson, token) =>
            {
                token.ThrowIfCancellationRequested();
                return Dispatcher.InvokeAsync(() =>
                {
                    if (_isClosed) return false;
                    var preview = argsJson.Length > 600 ? argsJson[..600] + "..." : argsJson;
                    return Dialogs.Confirm(
                        $"内置 AI 请求执行写操作工具：{def.Title} ({def.Name})\n\n参数预览：\n{preview}\n\n是否允许执行？",
                        "确认 AI 写操作");
                }, DispatcherPriority.Normal, token).Task;
            }
        };

        try
        {
            var result = agentCfg.EnableTools && XbotToolRegistry.GetPermittedTools(agentCfg.Permissions).Count > 0
                ? await _aiClient.SendWithToolsAsync(profile, messages, toolCtx, toolStatus, progress, ct)
                : await _aiClient.SendAsync(profile, messages, progress, ct);
            sw.Stop();
            _renderTimer.Stop();
            if (_isClosed) return;

            // 以最终结果兜底同步（覆盖非流式或尾部未刷新的内容）
            if (!string.IsNullOrEmpty(result.Text))
            {
                _streamText.Clear();
                _streamText.Append(result.Text);
            }
            if (!string.IsNullOrEmpty(result.Reasoning))
            {
                _streamReasoning.Clear();
                _streamReasoning.Append(result.Reasoning);
            }
            if (!string.IsNullOrEmpty(result.Refusal))
            {
                _streamRefusal.Clear();
                _streamRefusal.Append(result.Refusal);
            }

            FlushRenderedOutput(forceScroll: false, secrets: secrets);
            ApplyUsageBadge(result.Usage);

            if (result.Success)
            {
                var sec = sw.Elapsed.TotalSeconds;
                var suffix = result.Incomplete ? "（响应可能因长度上限截断）" : "";
                LblRunStatus.Text = $"分析完成 · 耗时 {sec:0.0}s{suffix}";
                if (!string.IsNullOrWhiteSpace(_streamRefusal.ToString()))
                {
                    ShowErrorBanner("模型返回拒答说明：" + LogSanitizer.Sanitize(_streamRefusal.ToString(), secrets));
                }
                UiMotion.FlashBorder(CardResult, SuccessGlowColor);
            }
            else
            {
                var statusTag = result.HttpStatus is int code ? $"HTTP {code} · " : "";
                var errMsg = LogSanitizer.Sanitize(result.ErrorMessage ?? "请求失败", secrets);
                ShowErrorBanner($"{statusTag}{errMsg}");
                LblRunStatus.Text = result.StreamInterrupted
                    ? $"流式输出在结束前中断（已保留已生成内容 · {sw.Elapsed.TotalSeconds:0.0}s）"
                    : $"分析失败 · 耗时 {sw.Elapsed.TotalSeconds:0.0}s";
                UiMotion.FlashBorder(CardResult, CautionGlowColor);
            }
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            _renderTimer.Stop();
            if (_isClosed) return;
            FlushRenderedOutput(forceScroll: false, secrets: secrets);
            LblRunStatus.Text = $"已手动停止（耗时 {sw.Elapsed.TotalSeconds:0.0}s）";
        }
        catch (Exception ex)
        {
            sw.Stop();
            _renderTimer.Stop();
            if (_isClosed) return;
            FlushRenderedOutput(forceScroll: false, secrets: secrets);
            ShowErrorBanner("诊断调用异常：" + LogSanitizer.Sanitize(ex.Message, secrets));
            LblRunStatus.Text = "分析发生异常";
        }
        finally
        {
            _renderTimer.Stop();
            if (ReferenceEquals(_analyzeCts, myCts))
            {
                _analyzeCts = null;
            }
            myCts.Dispose();
            if (!_isClosed)
            {
                SetAnalyzingUi(false);
            }
        }
    }

    private void ApplyDelta(AiStreamDelta delta)
    {
        switch (delta.Kind)
        {
            case AiDeltaKind.Text:
                if (delta.IsSnapshot) _streamText.Clear();
                _streamText.Append(delta.Text);
                _renderDirty = true;
                break;
            case AiDeltaKind.Reasoning:
                if (delta.IsSnapshot) _streamReasoning.Clear();
                _streamReasoning.Append(delta.Text);
                _renderDirty = true;
                break;
            case AiDeltaKind.Refusal:
                if (delta.IsSnapshot) _streamRefusal.Clear();
                _streamRefusal.Append(delta.Text);
                _renderDirty = true;
                break;
            case AiDeltaKind.Usage:
                if (delta.Usage is not null) ApplyUsageBadge(delta.Usage);
                break;
            case AiDeltaKind.Error:
                if (!string.IsNullOrWhiteSpace(delta.Text))
                {
                    ShowErrorBanner(LogSanitizer.Sanitize(delta.Text, CollectEffectiveSecrets()));
                }
                break;
        }
    }

    private void RenderTimer_Tick(object? sender, EventArgs e)
    {
        if (!_renderDirty || _isClosed) return;
        _renderDirty = false;
        FlushRenderedOutput(forceScroll: true, secrets: CollectEffectiveSecrets());
    }

    private void FlushRenderedOutput(bool forceScroll, IReadOnlyList<string> secrets)
    {
        var nearBottom = ResultScroll.ScrollableHeight <= 1 || ResultScroll.VerticalOffset >= ResultScroll.ScrollableHeight - 48;

        var reasoning = _streamReasoning.ToString();
        if (!string.IsNullOrWhiteSpace(reasoning))
        {
            ExpReasoning.Visibility = Visibility.Visible;
            TxtReasoning.Text = LogSanitizer.Sanitize(reasoning, secrets);
            LblReasoningHeader.Text = $"模型思考过程（{reasoning.Length} 字）";
        }

        var text = _streamText.ToString();
        if (!string.IsNullOrEmpty(text))
        {
            var sanitized = LogSanitizer.Sanitize(text, secrets);
            _latestReportMarkdown = sanitized;
            MarkdownBehavior.SetMarkdown(MarkdownResultHost, sanitized);
            BtnCopyReport.IsEnabled = !string.IsNullOrWhiteSpace(sanitized);
        }

        if (forceScroll && nearBottom)
        {
            ResultScroll.ScrollToEnd();
        }
    }

    private void ApplyUsageBadge(AiUsage? usage)
    {
        if (usage is null) return;
        _currentUsage = _currentUsage is null
            ? usage
            : new AiUsage
            {
                InputTokens = usage.InputTokens ?? _currentUsage.InputTokens,
                OutputTokens = usage.OutputTokens ?? _currentUsage.OutputTokens,
                TotalTokens = usage.TotalTokens ?? _currentUsage.TotalTokens,
                ReasoningTokens = usage.ReasoningTokens ?? _currentUsage.ReasoningTokens
            };
        var parts = new List<string>();
        if (_currentUsage.InputTokens is int inp) parts.Add($"输入 {inp}");
        if (_currentUsage.OutputTokens is int outp) parts.Add($"输出 {outp}");
        if (_currentUsage.ReasoningTokens is int reas && reas > 0) parts.Add($"思考 {reas}");
        if (parts.Count == 0 && _currentUsage.TotalTokens is int tot) parts.Add($"总计 {tot}");
        if (parts.Count > 0)
        {
            LblUsage.Text = string.Join(" / ", parts) + " Token";
            PillUsage.Visibility = Visibility.Visible;
        }
    }

    private void SetAnalyzingUi(bool analyzing)
    {
        _isAnalyzing = analyzing;
        ProgressAnalyze.Visibility = analyzing ? Visibility.Visible : Visibility.Collapsed;
        BtnAnalyze.IsEnabled = !analyzing && _modelChoices.Count > 0;
        BtnAnalyze.Content = !string.IsNullOrEmpty(_latestReportMarkdown) ? "重新分析" : "开始分析";
        BtnStop.Visibility = analyzing ? Visibility.Visible : Visibility.Collapsed;
        CmbProfiles.IsEnabled = !analyzing && _modelChoices.Count > 0;
        BtnOpenSettings.IsEnabled = !analyzing;
        TxtTargetError.IsEnabled = !analyzing;
        TxtExtraQuestion.IsEnabled = !analyzing;
        BtnCopyReport.IsEnabled = !string.IsNullOrWhiteSpace(_latestReportMarkdown);
    }

    private void ShowErrorBanner(string message)
    {
        LblDiagnoseError.Text = message;
        BannerDiagnoseError.Visibility = Visibility.Visible;
        ShowResultArea();
    }

    private void HideErrorBanner()
    {
        BannerDiagnoseError.Visibility = Visibility.Collapsed;
        LblDiagnoseError.Text = "";
    }

    private async void BtnCopyReport_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_latestReportMarkdown)) return;
            Clipboard.SetText(_latestReportMarkdown);
            var ver = ++_copyFeedbackVersion;
            BtnCopyReport.Content = "已复制";
            UiMotion.ScalePop(BtnCopyReport, 0.94, 150);
            await Task.Delay(1500);
            if (!_isClosed && ver == _copyFeedbackVersion)
            {
                BtnCopyReport.Content = "复制诊断报告";
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed) ShowErrorBanner($"复制诊断报告失败：{ex.Message}");
        }
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private sealed class ModelChoiceItem(AiModelProfile profile)
    {
        public AiModelProfile Profile { get; } = profile;
        public string DisplayLabel => string.IsNullOrWhiteSpace(Profile.Name)
            ? $"{AiSettingsWindow.GetProtocolShortLabel(Profile.Protocol)} · {Profile.Model}"
            : Profile.Name;
    }

    private sealed class SelectableSkillItem(DiagnosticSkill skill, SkillMatch? match, bool isSelected) : System.ComponentModel.INotifyPropertyChanged
    {
        private bool _isSelected = isSelected;
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        public DiagnosticSkill Skill { get; } = skill;
        public SkillMatch? Match { get; } = match;
        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }
        public string TagLabel => Skill.AlwaysOn
            ? "常驻"
            : (Match is not null ? $"命中 {Match.Score}分" : AiSettingsWindow.GetScopeDisplayName(Skill.Scope));
        public TooltipInfo Tooltip { get; } = new(
            skill.Name,
            string.IsNullOrWhiteSpace(skill.Description) ? skill.Id : skill.Description,
            match is not null
                ? $"匹配依据：{match.Reason}"
                : (skill.AlwaysOn ? "常驻基础排障协议，默认注入。" : "未自动命中，可按需手动勾选。"),
            match is not null || skill.AlwaysOn ? "success" : "neutral");
    }
}
