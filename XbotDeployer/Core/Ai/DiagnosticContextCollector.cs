using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using XbotDeployer.Core.EnvShare;

namespace XbotDeployer.Core.Ai;

/// <summary>
/// 只收集调用方给出的安全元数据，外加只读的系统与卷信息。全部文本都会过 LogSanitizer。
/// 诊断文本使用固定字符上限，不按上下文窗口做本地 token 预算。
/// </summary>
public static class DiagnosticContextCollector
{
    public const int MaxErrorChars = 4000;
    public const int MaxLogChars = 16000;
    public const int MaxMetadataChars = 8000;

    public static DiagnosticContext BuildContext(
        string? targetError,
        string? recentLogs,
        string? safeMetadata = null,
        string? shadowBotRoot = null,
        IEnumerable<string>? explicitSecrets = null)
    {
        var secrets = CopySecrets(explicitSecrets);
        var root = string.IsNullOrWhiteSpace(shadowBotRoot) ? null : shadowBotRoot.Trim();
        if (root is null)
        {
            try { root = EnvSharePaths.ResolveRootDir(); }
            catch { root = null; }
        }

        string? volumeRoot = null;
        string? fileSystem = null;
        long? freeBytes = null;
        if (!string.IsNullOrWhiteSpace(root))
        {
            try
            {
                var volume = Win32FsInterop.GetVolumeInfo(root);
                volumeRoot = volume.VolumeRoot;
                fileSystem = volume.FileSystemName;
                freeBytes = TryFreeBytes(volume.VolumeRoot);
            }
            catch
            {
                volumeRoot = null;
                fileSystem = null;
                freeBytes = null;
            }
        }

        var error = Tail(Clean(targetError, secrets), MaxErrorChars);
        var logs = Tail(Clean(recentLogs, secrets), MaxLogChars);
        var metadata = Tail(Clean(safeMetadata, secrets), MaxMetadataChars);
        var context = new DiagnosticContext
        {
            HostOs = RuntimeInformation.OSDescription,
            DotNetRuntime = RuntimeInformation.FrameworkDescription,
            IsElevated = DetectElevated(),
            AppVersion = typeof(DiagnosticContextCollector).Assembly.GetName().Version?.ToString() ?? "unknown",
            ShadowBotRoot = Clean(root, secrets),
            VolumeRoot = volumeRoot,
            VolumeFileSystem = fileSystem,
            VolumeFreeBytes = freeBytes,
            SafeMetadata = metadata,
            TargetError = error,
            RecentLogs = logs,
            SanitizedContextPreview = ""
        };
        return new DiagnosticContext
        {
            HostOs = context.HostOs,
            DotNetRuntime = context.DotNetRuntime,
            IsElevated = context.IsElevated,
            AppVersion = context.AppVersion,
            ShadowBotRoot = context.ShadowBotRoot,
            VolumeRoot = context.VolumeRoot,
            VolumeFileSystem = context.VolumeFileSystem,
            VolumeFreeBytes = context.VolumeFreeBytes,
            SafeMetadata = context.SafeMetadata,
            TargetError = context.TargetError,
            RecentLogs = context.RecentLogs,
            SanitizedContextPreview = Tail(Clean(FormatPreview(context), secrets), MaxLogChars)
        };
    }

    public static DiagnosticPrompts BuildPrompts(
        DiagnosticContext context,
        IReadOnlyList<DiagnosticSkill>? selectedSkills,
        string? extraUserQuestion,
        IEnumerable<string>? explicitSecrets = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        var secrets = CopySecrets(explicitSecrets);
        var system = new StringBuilder();
        system.AppendLine("你是 XbotDeployer 的本地排障助手。根据下面的 Skills、已脱敏上下文及（如已启用）可用工具的结果回答。");
        system.AppendLine("涉及本地修改或 GitHub 写操作时，必须尊重权限策略与用户确认；权限被拒或未调用成功时不得声称已完成。");
        system.AppendLine("禁止编造未出现的路径、端口、账号、密钥或「已经修好」的结果。密钥一律写成已脱敏。");
        system.AppendLine("输出必须使用这五个标题：根因判断、关键证据、分层排查步骤、立即修复方案、预防建议。");
        if (selectedSkills is not null)
        {
            foreach (var skill in selectedSkills)
            {
                if (skill is null || string.IsNullOrWhiteSpace(skill.Body)) continue;
                system.AppendLine();
                system.Append("## Skill: ").Append(skill.Name).Append(" (").Append(skill.Id).AppendLine(")");
                system.AppendLine(skill.Body.Trim());
            }
        }

        var user = new StringBuilder();
        user.AppendLine(FormatPreview(context));
        var question = Clean(extraUserQuestion, secrets);
        if (!string.IsNullOrWhiteSpace(question))
        {
            user.AppendLine();
            user.AppendLine("## 补充问题");
            user.AppendLine(question);
        }

        var systemPrompt = Clean(system.ToString().Trim(), secrets);
        var userPrompt = Clean(user.ToString().Trim(), secrets);
        return new DiagnosticPrompts
        {
            SystemPrompt = systemPrompt,
            UserPrompt = userPrompt,
            SanitizedContextPreview = string.IsNullOrEmpty(context.SanitizedContextPreview)
                ? Tail(Clean(FormatPreview(context), secrets), MaxLogChars)
                : context.SanitizedContextPreview
        };
    }

    private static string FormatPreview(DiagnosticContext context)
    {
        var sb = new StringBuilder();
        sb.Append("OS: ").AppendLine(context.HostOs);
        sb.Append("Runtime: ").AppendLine(context.DotNetRuntime);
        sb.Append("AppVersion: ").AppendLine(context.AppVersion);
        sb.Append("Elevated: ").AppendLine(context.IsElevated ? "true" : "false");
        sb.Append("ShadowBotRoot: ").AppendLine(string.IsNullOrEmpty(context.ShadowBotRoot) ? "(unknown)" : context.ShadowBotRoot);
        sb.Append("Volume: ").Append(context.VolumeRoot ?? "(unknown)");
        sb.Append(' ').Append(context.VolumeFileSystem ?? "(unknown)");
        if (context.VolumeFreeBytes is long free) sb.Append(" free ").Append(CommonUtil.FormatBytes(free));
        sb.AppendLine();
        sb.AppendLine("## 窗口元数据");
        sb.AppendLine(string.IsNullOrEmpty(context.SafeMetadata) ? "(none)" : context.SafeMetadata);
        sb.AppendLine("## 目标错误");
        sb.AppendLine(string.IsNullOrEmpty(context.TargetError) ? "(none)" : context.TargetError);
        sb.AppendLine("## 最近日志");
        sb.AppendLine(string.IsNullOrEmpty(context.RecentLogs) ? "(none)" : context.RecentLogs);
        return sb.ToString().TrimEnd();
    }

    private static long? TryFreeBytes(string? volumeRoot)
    {
        if (string.IsNullOrWhiteSpace(volumeRoot)) return null;
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady) continue;
                if (string.Equals(drive.Name, volumeRoot, StringComparison.OrdinalIgnoreCase)
                    || volumeRoot.StartsWith(drive.Name, StringComparison.OrdinalIgnoreCase))
                {
                    return drive.AvailableFreeSpace;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        return null;
    }

    private static bool DetectElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static List<string>? CopySecrets(IEnumerable<string>? explicitSecrets)
    {
        if (explicitSecrets is null) return null;
        var list = new List<string>();
        foreach (var secret in explicitSecrets) list.Add(secret);
        return list;
    }

    private static string Clean(string? text, IEnumerable<string>? secrets)
    {
        return LogSanitizer.Sanitize(text, secrets);
    }

    private static string Tail(string text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars) return text ?? "";
        return "[前文已截断]\n" + text[^maxChars..];
    }
}
