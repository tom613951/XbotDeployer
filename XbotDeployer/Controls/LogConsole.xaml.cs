using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using Wpf.Ui.Controls;
using XbotDeployer.Core.EnvShare;

namespace XbotDeployer.Controls;

public partial class LogConsole : UserControl
{
    private const int MaxLogEntries = 500;

    private readonly ObservableCollection<LogEntry> _entries = [];
    private readonly ICollectionView _view;
    private string _activeFilter = "ALL";
    private int _sequence;
    private int _copyFeedbackVersion;
    private bool _isPanelExpanded;

    public event EventHandler<bool>? PanelExpandToggled;
    public event EventHandler<LogEntry?>? AiDiagnoseRequested;
    public event EventHandler? AiSettingsRequested;

    public bool IsPanelExpanded => _isPanelExpanded;

    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(LogConsole),
        new PropertyMetadata("执行日志", (d, e) =>
        {
            var ctl = (LogConsole)d;
            var val = e.NewValue as string ?? "执行日志";
            ctl.LblTitle.Text = val;
            AutomationProperties.SetName(ctl.LogScroll, val);
        }));

    public static readonly DependencyProperty ClearHintProperty = DependencyProperty.Register(
        nameof(ClearHint), typeof(string), typeof(LogConsole),
        new PropertyMetadata("仅清除界面显示的日志记录，不会影响任何磁盘文件。", (d, e) =>
        {
            ((LogConsole)d).TipClear.Description = e.NewValue as string ?? "";
        }));

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string ClearHint
    {
        get => (string)GetValue(ClearHintProperty);
        set => SetValue(ClearHintProperty, value);
    }

    public LogConsole()
    {
        InitializeComponent();
        _view = CollectionViewSource.GetDefaultView(_entries);
        _view.Filter = FilterEntry;
        LogItems.ItemsSource = _view;
        AutomationProperties.SetName(LogScroll, Title);
        RefreshCounters();
    }

    private bool FilterEntry(object obj)
    {
        if (obj is not LogEntry entry) return false;
        return _activeFilter == "ALL" || string.Equals(entry.Level, _activeFilter, StringComparison.OrdinalIgnoreCase);
    }

    public void SetPanelExpanded(bool expanded, bool raiseEvent = false)
    {
        if (_isPanelExpanded == expanded) return;
        _isPanelExpanded = expanded;
        BtnExpandPanel.Content = expanded ? "收起" : "展开";
        BtnExpandPanel.Icon = new SymbolIcon(expanded ? SymbolRegular.FullScreenMinimize20 : SymbolRegular.FullScreenMaximize20);
        BtnAiSettings.Content = expanded ? "AI 配置" : null;
        BtnCopyLog.Content = expanded ? "复制" : null;
        BtnClearLog.Content = expanded ? "清空" : null;
        TipExpandPanel.Title = expanded ? "收起日志视图" : "展开日志视图";
        LblLogHint.Text = expanded ? "支持按级别筛选、复制及单条错误 AI 排障" : "支持筛选与 AI 分析";
        TipExpandPanel.Description = expanded
            ? "恢复窗口正常布局。"
            : "将日志面板在当前窗口内放大至全高查看，再次点击恢复原布局。";
        if (raiseEvent) PanelExpandToggled?.Invoke(this, expanded);
    }

    public void Clear()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(Clear);
            return;
        }
        _entries.Clear();
        _sequence = 0;
        RefreshCounters();
    }

    public void AppendFormatted(string message)
    {
        var level = "INFO";
        var body = message ?? "";
        if (body.StartsWith('['))
        {
            var split = body.IndexOf(']');
            if (split > 1 && split < 12)
            {
                var candidate = body[1..split];
                if (candidate is "ERROR" or "SUCCESS" or "WARN" or "INFO")
                {
                    level = candidate;
                    body = body[(split + 1)..].TrimStart();
                }
            }
        }
        Append(level, body);
    }

    public void AppendLevel(EnvShareLogLevel level, string message)
    {
        var tag = level switch
        {
            EnvShareLogLevel.Success => "SUCCESS",
            EnvShareLogLevel.Warn => "WARN",
            EnvShareLogLevel.Error => "ERROR",
            _ => "INFO"
        };
        Append(tag, message ?? "");
    }

    public void Append(string level, string body)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => Append(level, body));
            return;
        }

        var normalizedLevel = (level ?? "INFO").ToUpperInvariant() switch
        {
            "SUCCESS" => "SUCCESS",
            "WARN" => "WARN",
            "ERROR" => "ERROR",
            _ => "INFO"
        };

        var rawText = body ?? "";
        var entry = new LogEntry
        {
            Sequence = ++_sequence,
            Timestamp = DateTime.Now,
            Level = normalizedLevel,
            SummaryMarkdown = MarkdownRenderer.FormatInlineLog(rawText),
            RawText = rawText
        };

        var nearBottom = LogScroll.ScrollableHeight <= 1 || LogScroll.VerticalOffset >= LogScroll.ScrollableHeight - 36;
        _entries.Add(entry);
        while (_entries.Count > MaxLogEntries)
        {
            _entries.RemoveAt(0);
        }
        RefreshCounters();
        if (nearBottom)
        {
            LogScroll.ScrollToEnd();
        }
    }

    public LogEntry? GetLatestDiagnosableEntry()
    {
        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            if (_entries[i].Level == "ERROR") return _entries[i];
        }
        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            if (_entries[i].Level == "WARN") return _entries[i];
        }
        return _entries.Count > 0 ? _entries[^1] : null;
    }

    public string ExportRecentLogs(int maxEntries = 80)
    {
        if (maxEntries <= 0 || _entries.Count == 0) return "";
        var start = Math.Max(0, _entries.Count - maxEntries);
        var sb = new StringBuilder();
        for (var i = start; i < _entries.Count; i++)
        {
            if (sb.Length > 0) sb.AppendLine();
            sb.Append(_entries[i].ToPlainLine());
        }
        return sb.ToString();
    }

    private void RefreshCounters()
    {
        var total = _entries.Count;
        var ok = _entries.Count(e => e.Level == "SUCCESS");
        var warn = _entries.Count(e => e.Level == "WARN");
        var err = _entries.Count(e => e.Level == "ERROR");

        LblLogCount.Text = $"{total} 条";
        FilterAll.Content = total > 0 ? $"全部 {total}" : "全部";
        FilterSuccess.Content = ok > 0 ? $"成功 {ok}" : "成功";
        FilterWarn.Content = warn > 0 ? $"警告 {warn}" : "警告";
        FilterError.Content = err > 0 ? $"错误 {err}" : "错误";

        var visibleCount = _view.Cast<LogEntry>().Count();
        EmptyLogOverlay.Visibility = visibleCount == 0 ? Visibility.Visible : Visibility.Collapsed;
        LblEmptyLog.Text = total == 0 ? "暂无日志记录" : "当前筛选条件下无匹配日志";
    }

    private void FilterChip_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string tag)
        {
            _activeFilter = tag;
            _view?.Refresh();
            RefreshCounters();
        }
    }

    private void BtnAiDiagnose_Click(object sender, RoutedEventArgs e)
    {
        AiDiagnoseRequested?.Invoke(this, GetLatestDiagnosableEntry());
    }

    private void BtnDiagnoseEntry_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { Tag: LogEntry entry })
        {
            AiDiagnoseRequested?.Invoke(this, entry);
        }
    }

    private void BtnAiSettings_Click(object sender, RoutedEventArgs e)
    {
        AiSettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    private void BtnExpandPanel_Click(object sender, RoutedEventArgs e)
    {
        SetPanelExpanded(!_isPanelExpanded, raiseEvent: true);
    }

    private void BtnClearLog_Click(object sender, RoutedEventArgs e)
    {
        Clear();
        UiMotion.ScalePop(LblLogCount, 0.88, 150);
    }

    private void BtnCopyEntry_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement { Tag: LogEntry entry }) return;
        try
        {
            Clipboard.SetText(entry.ToMarkdownExport());
            _ = ShowCopyFeedbackAsync("已复制本条");
        }
        catch (Exception ex)
        {
            Append("WARN", $"复制日志失败: {ex.Message}");
        }
    }

    private void BtnCopyLog_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var visible = _view.Cast<LogEntry>().ToList();
            if (visible.Count == 0) return;
            var sb = new StringBuilder();
            sb.AppendLine($"### {Title} ({visible.Count} 条)");
            sb.AppendLine();
            foreach (var entry in visible)
            {
                sb.AppendLine(entry.ToMarkdownExport());
            }
            Clipboard.SetText(sb.ToString().TrimEnd());
            _ = ShowCopyFeedbackAsync("已复制");
        }
        catch (Exception ex)
        {
            Append("WARN", $"复制日志失败: {ex.Message}");
        }
    }

    private async Task ShowCopyFeedbackAsync(string label)
    {
        try
        {
            var version = ++_copyFeedbackVersion;
            BtnCopyLog.Content = label;
            UiMotion.ScalePop(BtnCopyLog, 0.93, 160);
            await Task.Delay(1500);
            if (version == _copyFeedbackVersion && IsLoaded)
            {
                BtnCopyLog.Content = _isPanelExpanded ? "复制" : null;
            }
        }
        catch
        {
            // Ignore feedback interruption on unload.
        }
    }
}
