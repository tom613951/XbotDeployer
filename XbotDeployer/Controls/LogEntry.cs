using System;
using System.Globalization;

namespace XbotDeployer.Controls;

public sealed class LogEntry
{
    public int Sequence { get; init; }
    public DateTime Timestamp { get; init; }
    public required string Level { get; init; }
    public required string SummaryMarkdown { get; init; }
    public required string RawText { get; init; }

    public string TimeShort => Timestamp.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
    public string TimeFull => Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
    public string SequenceLabel => $"#{Sequence}";
    public bool IsDiagnosable => Level is "ERROR" or "WARN";

    public string LevelLabel => Level switch
    {
        "SUCCESS" => "成功",
        "WARN" => "警告",
        "ERROR" => "错误",
        _ => "信息"
    };

    public string ToMarkdownExport()
    {
        var text = string.IsNullOrWhiteSpace(SummaryMarkdown) ? RawText : SummaryMarkdown;
        text = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (!text.Contains('\n'))
        {
            return $"- `[{TimeShort}]` **[{Level}]** {text}";
        }
        var indented = text.Replace("\n", "\n  ");
        return $"- `[{TimeShort}]` **[{Level}]** {indented}";
    }

    public string ToPlainLine()
    {
        var raw = (RawText ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        return $"[{TimeShort}] [{Level}] {raw}";
    }
}
