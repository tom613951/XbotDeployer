using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace XbotDeployer.Core.Ai;

/// <summary>
/// 送进模型前的脱敏。只改写带值的密钥形态，不删普通单词「token」。
/// 显式密钥短于 4 个字符时忽略，避免把单个字母从诊断文本里抹掉。
/// </summary>
public static partial class LogSanitizer
{
    public const string Redacted = "[REDACTED]";

    public static string Sanitize(string? text, IEnumerable<string>? explicitSecrets = null)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";

        var working = text;
        if (explicitSecrets is not null)
        {
            var secrets = new List<string>();
            foreach (var secret in explicitSecrets)
            {
                if (string.IsNullOrWhiteSpace(secret)) continue;
                var trimmed = secret.Trim();
                if (trimmed.Length < 4) continue;
                secrets.Add(trimmed);
            }

            secrets.Sort(static (a, b) => b.Length.CompareTo(a.Length));
            foreach (var secret in secrets)
            {
                working = working.Replace(secret, Redacted, StringComparison.Ordinal);
            }
        }

        try
        {
            working = BearerOrBasic().Replace(working, "$1 " + Redacted);
            working = NamedHeader().Replace(working, "$1: " + Redacted);
            working = JsonSecret().Replace(working, "\"$1\":\"" + Redacted + "\"");
            working = FormOrQuerySecret().Replace(working, "$1$2=" + Redacted);
            working = AssignmentSecret().Replace(working, "$1=" + Redacted);
            working = CipherBlob().Replace(working, "$1:" + Redacted);
        }
        catch (RegexMatchTimeoutException)
        {
            return "[日志过长或过于复杂，已整段隐藏以避免泄露密钥]";
        }

        return working;
    }

    [GeneratedRegex(@"(?i)\b((?:authorization\s*[:=]\s*)?(?:bearer|basic))\s+\S+", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex BearerOrBasic();

    [GeneratedRegex(@"(?i)\b(x-goog-api-key|x-api-key|api-key|cookie|set-cookie)\s*[:=]\s*\S+", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex NamedHeader();

    [GeneratedRegex(@"(?i)""(access_token|refresh_token|id_token|password|passwd|secret|api_key|apikey|api-key|token)""\s*:\s*""(?:\\.|[^""\\])*""", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex JsonSecret();

    [GeneratedRegex(@"(?i)(^|[?&\s])((?:access_token|refresh_token|password|passwd|secret|api_key|apikey|token|key))\s*=\s*[^&#\s]+", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex FormOrQuerySecret();

    [GeneratedRegex(@"(?i)\b(access_token|refresh_token|password|passwd|secret|api_key|apikey|token)\b\s*[:=]\s*\S+", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex AssignmentSecret();

    [GeneratedRegex(@"(?i)\b(dpapi|xbot):[A-Za-z0-9+/=]{8,}", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex CipherBlob();
}