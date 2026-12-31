using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using XbotDeployer.Core.EnvShare;

namespace XbotDeployer.Core.Ai;

/// <summary>
/// 只读扫描影刀客户端运行日志（%LOCALAPPDATA%\ShadowBot\log），提取最近的 Python 导入/运行异常与引擎记录。
/// 全部输出经过大小截断与 LogSanitizer 脱敏，不加载超大完整日志文件。
/// </summary>
public static class ShadowBotLogReader
{
    private const long MaxTailBytes = 2 * 1024 * 1024;
    public const int DefaultMaxChars = 6000;

    public static string ReadRecentErrorsSummary(
        string? shadowBotRoot = null,
        string? keyword = null,
        bool includeEngineLog = true,
        int maxChars = DefaultMaxChars,
        IEnumerable<string>? explicitSecrets = null)
    {
        var root = string.IsNullOrWhiteSpace(shadowBotRoot)
            ? SafeResolveRoot()
            : shadowBotRoot.Trim();
        if (string.IsNullOrEmpty(root)) return "";

        var logDir = Path.Combine(root, "log");
        if (!Directory.Exists(logDir)) return "";

        var sb = new StringBuilder();
        var kw = string.IsNullOrWhiteSpace(keyword) ? null : keyword.Trim();
        var cap = Math.Clamp(maxChars, 500, 16000);

        try
        {
            var mainLogs = Directory.EnumerateFiles(logDir, "*.log")
                .Select(p => new FileInfo(p))
                .Where(f => IsMainClientLog(f.Name))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Take(2)
                .ToList();

            foreach (var f in mainLogs)
            {
                var lines = ReadTailLines(f.FullName, MaxTailBytes);
                var blocks = ExtractErrorBlocks(lines, kw, maxBlocks: 6);
                if (blocks.Count == 0) continue;
                sb.AppendLine($"=== 影刀主日志: {f.Name} ===");
                foreach (var b in blocks)
                {
                    sb.AppendLine(b);
                    sb.AppendLine("---");
                }
            }

            if (includeEngineLog)
            {
                var engineLog = Directory.EnumerateFiles(logDir, "*.engine.log")
                    .Select(p => new FileInfo(p))
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .FirstOrDefault();
                if (engineLog is not null)
                {
                    var lines = ReadTailLines(engineLog.FullName, 128 * 1024);
                    var interesting = lines
                        .Where(l => l.Contains("engine start pid", StringComparison.OrdinalIgnoreCase)
                            || l.Contains("engine end pid", StringComparison.OrdinalIgnoreCase)
                            || l.Contains("appId", StringComparison.OrdinalIgnoreCase)
                            || (kw is not null && l.Contains(kw, StringComparison.OrdinalIgnoreCase)))
                        .TakeLast(20)
                        .ToList();
                    if (interesting.Count > 0)
                    {
                        sb.AppendLine($"=== 影刀引擎日志: {engineLog.Name} ===");
                        foreach (var l in interesting) sb.AppendLine(l);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"读取影刀日志失败: {ex.Message}");
        }

        var raw = LogSanitizer.Sanitize(sb.ToString().Trim(), explicitSecrets);
        if (raw.Length <= cap) return raw;
        return "[前文已截断]\n" + raw[^cap..];
    }

    private static bool IsMainClientLog(string name)
    {
        if (name.Length != 12 || !name.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) return false;
        for (var i = 0; i < 8; i++) if (!char.IsDigit(name[i])) return false;
        return true;
    }

    private static List<string> ExtractErrorBlocks(IReadOnlyList<string> lines, string? keyword, int maxBlocks)
    {
        var blocks = new List<string>();
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var hit = keyword is not null
                ? line.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                : (line.Contains("ModuleNotFoundError", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("ImportError", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("python process exit with stderr", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("Traceback (most recent call last)", StringComparison.OrdinalIgnoreCase));
            if (!hit) continue;

            var start = Math.Max(0, i - 3);
            var end = Math.Min(lines.Count - 1, i + 18);
            if (line.Contains("python process exit with stderr", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Traceback (most recent call last)", StringComparison.OrdinalIgnoreCase))
            {
                end = Math.Min(lines.Count - 1, i + 40);
                for (var j = i + 1; j <= end; j++)
                {
                    if (lines[j].StartsWith("20", StringComparison.Ordinal) && lines[j].Contains(" [INFO]", StringComparison.Ordinal))
                    {
                        end = j - 1;
                        break;
                    }
                }
            }

            blocks.Add(string.Join("\n", lines.Skip(start).Take(Math.Max(1, end - start + 1))));
            i = Math.Max(i, end);
        }
        return blocks.TakeLast(maxBlocks).ToList();
    }

    private static List<string> ReadTailLines(string path, long maxBytes)
    {
        var lines = new List<string>();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length > maxBytes)
        {
            fs.Seek(fs.Length - maxBytes, SeekOrigin.Begin);
        }
        using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        if (fs.Position > 0) _ = sr.ReadLine(); // skip partial line
        string? line;
        while ((line = sr.ReadLine()) is not null)
        {
            lines.Add(line);
        }
        return lines;
    }

    private static string? SafeResolveRoot()
    {
        try { return EnvSharePaths.ResolveRootDir(); }
        catch { return null; }
    }
}