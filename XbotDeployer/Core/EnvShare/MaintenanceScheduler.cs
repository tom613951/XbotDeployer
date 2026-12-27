using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace XbotDeployer.Core.EnvShare;

public static class MaintenanceScheduler
{
    private static readonly XNamespace TaskNs = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    private static readonly UnicodeEncoding Utf16LeBom = new(bigEndian: false, byteOrderMark: true);
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromSeconds(30);
    private static readonly object CodePageLock = new();
    private static bool _codePagesRegistered;

    [DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();

    [DllImport("kernel32.dll")]
    private static extern uint GetACP();

    internal sealed record RawProcessResult(int ExitCode, byte[] StdOutBytes, byte[] StdErrBytes);

    public static string BuildTaskXml(MaintenanceTaskOptions options, string exePath, string userDomainName)
    {
        var cleanExe = (exePath ?? "").Trim().Trim('"');
        var userId = string.IsNullOrWhiteSpace(userDomainName) ? GetCurrentUserDomainName() : userDomainName.Trim();
        var delay = string.IsNullOrWhiteSpace(options.Delay) ? EnvShareConstants.DefaultLogonDelay : options.Delay.Trim();
        var (hour, minute) = ParseTimeOfDay(options.TimeOfDay);
        var startBoundary = string.Create(CultureInfo.InvariantCulture, $"{DateTime.Today:yyyy-MM-dd}T{hour:D2}:{minute:D2}:00");

        XElement triggerElement = options.Schedule switch
        {
            MaintenanceScheduleKind.Daily => new XElement(TaskNs + "CalendarTrigger",
                new XElement(TaskNs + "StartBoundary", startBoundary),
                new XElement(TaskNs + "Enabled", "true"),
                new XElement(TaskNs + "ScheduleByDay",
                    new XElement(TaskNs + "DaysInterval", "1"))),
            MaintenanceScheduleKind.Weekly => new XElement(TaskNs + "CalendarTrigger",
                new XElement(TaskNs + "StartBoundary", startBoundary),
                new XElement(TaskNs + "Enabled", "true"),
                new XElement(TaskNs + "ScheduleByWeek",
                    new XElement(TaskNs + "DaysOfWeek", new XElement(TaskNs + GetXmlDayElementName(options.WeeklyDay))),
                    new XElement(TaskNs + "WeeksInterval", "1"))),
            _ => BuildLogonTrigger(delay, userId),
        };

        var argsParts = new List<string> { "--env-share-apply", "--quiet" };
        if (!string.IsNullOrWhiteSpace(options.RootDir))
        {
            var fullRoot = Win32FsInterop.StripLongPathPrefix(Path.GetFullPath(options.RootDir.Trim()));
            argsParts.Add("--root");
            argsParts.Add(CommonUtil.QuoteArg(fullRoot));
        }

        var doc = new XDocument(
            new XDeclaration("1.0", "UTF-16", null),
            new XElement(TaskNs + "Task",
                new XAttribute("version", "1.2"),
                new XElement(TaskNs + "RegistrationInfo",
                    new XElement(TaskNs + "Date", EnvShareFormat.NowIso()),
                    new XElement(TaskNs + "Author", userId),
                    new XElement(TaskNs + "Description", "ShadowBot multi-app shared environment sync (managed by XbotDeployer)"),
                    new XElement(TaskNs + "URI", $"\\{EnvShareConstants.ScheduledTaskName}")),
                new XElement(TaskNs + "Principals",
                    new XElement(TaskNs + "Principal",
                        new XAttribute("id", "Author"),
                        new XElement(TaskNs + "UserId", userId),
                        new XElement(TaskNs + "LogonType", "InteractiveToken"))),
                new XElement(TaskNs + "Settings",
                    // 笔记本电池供电时允许运行且不中断，避免迁移半途被计划任务强杀
                    new XElement(TaskNs + "DisallowStartIfOnBatteries", "false"),
                    new XElement(TaskNs + "StopIfGoingOnBatteries", "false"),
                    new XElement(TaskNs + "MultipleInstancesPolicy", "IgnoreNew"),
                    new XElement(TaskNs + "IdleSettings",
                        new XElement(TaskNs + "Duration", "PT10M"),
                        new XElement(TaskNs + "WaitTimeout", "PT1H"),
                        new XElement(TaskNs + "StopOnIdleEnd", "true"),
                        new XElement(TaskNs + "RestartOnIdle", "false"))),
                new XElement(TaskNs + "Triggers", triggerElement),
                new XElement(TaskNs + "Actions",
                    new XAttribute("Context", "Author"),
                    new XElement(TaskNs + "Exec",
                        new XElement(TaskNs + "Command", $"\"{cleanExe}\""),
                        new XElement(TaskNs + "Arguments", string.Join(" ", argsParts))))));

        using var sw = new Utf16StringWriter();
        doc.Save(sw);
        return sw.ToString();
    }

    public static MaintenanceTaskStatus QueryStatus(CancellationToken ct = default)
        => QueryStatusCore(null, ct);

    internal static MaintenanceTaskStatus QueryStatusCore(
        Func<string, IEnumerable<string>, CancellationToken, RawProcessResult>? runner,
        CancellationToken ct = default)
    {
        var exec = runner ?? RunProcessRaw;
        var res = exec("schtasks.exe", new[] { "/Query", "/TN", EnvShareConstants.ScheduledTaskName, "/XML" }, ct);
        if (res.ExitCode != 0)
        {
            return new MaintenanceTaskStatus(
                false, EnvShareConstants.ScheduledTaskName, null, null, null, null, null, false, false, null, null);
        }

        string xml;
        try
        {
            xml = DecodeSchtasksOutput(res.StdOutBytes);
        }
        catch
        {
            // 通过 PowerShell 原生 Export-ScheduledTask (COM UTF-16 -> UTF-8) 读取，避免 GBK 控制台编码倒置
            var psRes = exec("powershell.exe", new[]
            {
                "-NoProfile", "-NonInteractive", "-Command",
                $"[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false); Export-ScheduledTask -TaskName '{EnvShareConstants.ScheduledTaskName}'"
            }, ct);
            if (psRes.ExitCode != 0)
            {
                var psErr = DecodeConsoleText(psRes.StdErrBytes).Trim();
                return new MaintenanceTaskStatus(
                    true, EnvShareConstants.ScheduledTaskName, null, null, null, null, null, false, false, null,
                    string.IsNullOrWhiteSpace(psErr) ? $"导出计划任务 XML 失败 (exit={psRes.ExitCode})" : psErr);
            }
            xml = DecodeConsoleText(psRes.StdOutBytes);
        }

        try
        {
            var doc = XDocument.Parse(xml.TrimStart('\uFEFF', ' ', '\t', '\r', '\n'));
            var root = doc.Root;
            if (root is null)
            {
                return new MaintenanceTaskStatus(
                    true, EnvShareConstants.ScheduledTaskName, null, null, null, null, null, false, false, xml, "XML 根节点为空");
            }
            var ns = root.Name.Namespace;
            MaintenanceScheduleKind? kind = null;
            string? delay = null;
            string? timeOfDay = null;
            DayOfWeek? weeklyDay = null;

            var triggers = root.Element(ns + "Triggers");
            var logonTrigger = triggers?.Element(ns + "LogonTrigger");
            var calTrigger = triggers?.Element(ns + "CalendarTrigger");
            if (logonTrigger is not null)
            {
                kind = MaintenanceScheduleKind.OnLogon;
                delay = logonTrigger.Element(ns + "Delay")?.Value.Trim();
            }
            else if (calTrigger is not null)
            {
                var sbVal = calTrigger.Element(ns + "StartBoundary")?.Value.Trim();
                if (!string.IsNullOrEmpty(sbVal) && DateTime.TryParse(sbVal, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dt))
                {
                    timeOfDay = dt.ToString("HH:mm", CultureInfo.InvariantCulture);
                }
                var byWeek = calTrigger.Element(ns + "ScheduleByWeek");
                if (byWeek is not null)
                {
                    kind = MaintenanceScheduleKind.Weekly;
                    var dayEl = byWeek.Element(ns + "DaysOfWeek")?.Elements().FirstOrDefault();
                    if (dayEl is not null && Enum.TryParse<DayOfWeek>(dayEl.Name.LocalName, ignoreCase: true, out var parsedDay))
                    {
                        weeklyDay = parsedDay;
                    }
                }
                else if (calTrigger.Element(ns + "ScheduleByDay") is not null)
                {
                    kind = MaintenanceScheduleKind.Daily;
                }
            }

            var execEl = root.Element(ns + "Actions")?.Element(ns + "Exec");
            var cmd = execEl?.Element(ns + "Command")?.Value.Trim();
            var arguments = execEl?.Element(ns + "Arguments")?.Value.Trim();
            var unquotedCmd = (cmd ?? "").Trim('"');
            var currentExe = Environment.ProcessPath ?? "";

            var pointsToCurrent = !string.IsNullOrEmpty(currentExe)
                && !string.IsNullOrEmpty(unquotedCmd)
                && string.Equals(SafeFullPath(unquotedCmd), SafeFullPath(currentExe), StringComparison.OrdinalIgnoreCase)
                && arguments is not null
                && (arguments.Contains("--env-share-apply", StringComparison.OrdinalIgnoreCase)
                    || arguments.Contains("--env-sync", StringComparison.OrdinalIgnoreCase));

            var pointsToLegacy = unquotedCmd.EndsWith("python.exe", StringComparison.OrdinalIgnoreCase)
                && arguments is not null
                && arguments.Contains("shadowbot_env_share.py", StringComparison.OrdinalIgnoreCase);

            return new MaintenanceTaskStatus(
                true,
                EnvShareConstants.ScheduledTaskName,
                kind,
                delay,
                timeOfDay,
                cmd,
                arguments,
                pointsToCurrent,
                pointsToLegacy,
                xml,
                null,
                weeklyDay);
        }
        catch (Exception ex)
        {
            return new MaintenanceTaskStatus(
                true, EnvShareConstants.ScheduledTaskName, null, null, null, null, null, false, false, xml, $"解析任务 XML 失败: {ex.Message}");
        }
    }

    public static MaintenanceTaskActionResult Install(MaintenanceTaskOptions options, CancellationToken ct = default)
        => InstallCore(options, null, ct);

    internal static MaintenanceTaskActionResult InstallCore(
        MaintenanceTaskOptions options,
        Func<string, IEnumerable<string>, CancellationToken, RawProcessResult>? runner,
        CancellationToken ct = default)
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            return new MaintenanceTaskActionResult(false, EnvShareExitCodes.Error, "注册计划任务失败", "无法获取当前可执行文件路径 (Environment.ProcessPath 为空)。");
        }

        if (options.Schedule == MaintenanceScheduleKind.OnLogon
            && !string.IsNullOrWhiteSpace(options.Delay)
            && !TryParseDelaySeconds(options.Delay, out _))
        {
            return new MaintenanceTaskActionResult(false, EnvShareExitCodes.Error, "注册计划任务失败", $"无效的开机延迟格式: {options.Delay}");
        }

        var tmpXml = Path.Combine(Path.GetTempPath(), $"sb_env_task_{Environment.ProcessId}_{Guid.NewGuid():N}.xml");
        try
        {
            var xml = BuildTaskXml(options, exePath, GetCurrentUserDomainName());
            File.WriteAllText(tmpXml, xml, Utf16LeBom);
            var exec = runner ?? RunProcessRaw;
            var res = exec("schtasks.exe", new[] { "/Create", "/TN", EnvShareConstants.ScheduledTaskName, "/XML", tmpXml, "/F" }, ct);
            var stdout = DecodeConsoleText(res.StdOutBytes).Trim();
            var stderr = DecodeConsoleText(res.StdErrBytes).Trim();
            if (res.ExitCode == 0)
            {
                var normTime = TryNormalizeTimeOfDay(options.TimeOfDay, out var t) ? t : "03:00";
                var delayDesc = FormatDelayDisplay(options.Delay);
                var desc = options.Schedule switch
                {
                    MaintenanceScheduleKind.OnLogon => delayDesc == "立即" ? "开机登录后立即执行" : $"开机登录后延迟 {delayDesc}",
                    MaintenanceScheduleKind.Daily => $"每天 {normTime}",
                    MaintenanceScheduleKind.Weekly => $"{FormatWeeklyDayDisplay(options.WeeklyDay)} {normTime}",
                    _ => options.Schedule.ToString(),
                };
                return new MaintenanceTaskActionResult(true, 0, $"已注册计划任务 {EnvShareConstants.ScheduledTaskName}（{desc}）。", null);
            }
            return new MaintenanceTaskActionResult(false, res.ExitCode, "注册计划任务失败", string.IsNullOrWhiteSpace(stderr) ? stdout : stderr);
        }
        catch (OperationCanceledException)
        {
            return new MaintenanceTaskActionResult(false, EnvShareExitCodes.Cancelled, "已取消注册计划任务", null);
        }
        catch (Exception ex)
        {
            return new MaintenanceTaskActionResult(false, EnvShareExitCodes.Error, "注册计划任务异常", ex.Message);
        }
        finally
        {
            Win32FsInterop.TryDeleteFile(tmpXml);
        }
    }

    public static MaintenanceTaskActionResult Uninstall(CancellationToken ct = default)
        => UninstallCore(null, ct);

    internal static MaintenanceTaskActionResult UninstallCore(
        Func<string, IEnumerable<string>, CancellationToken, RawProcessResult>? runner,
        CancellationToken ct = default)
    {
        try
        {
            var exec = runner ?? RunProcessRaw;
            var res = exec("schtasks.exe", new[] { "/Delete", "/TN", EnvShareConstants.ScheduledTaskName, "/F" }, ct);
            var stdout = DecodeConsoleText(res.StdOutBytes).Trim();
            var stderr = DecodeConsoleText(res.StdErrBytes).Trim();
            if (res.ExitCode == 0)
            {
                return new MaintenanceTaskActionResult(true, 0, $"已移除计划任务 {EnvShareConstants.ScheduledTaskName}。", null);
            }
            return new MaintenanceTaskActionResult(false, res.ExitCode, "移除计划任务失败", string.IsNullOrWhiteSpace(stderr) ? stdout : stderr);
        }
        catch (OperationCanceledException)
        {
            return new MaintenanceTaskActionResult(false, EnvShareExitCodes.Cancelled, "已取消移除计划任务", null);
        }
        catch (Exception ex)
        {
            return new MaintenanceTaskActionResult(false, EnvShareExitCodes.Error, "移除计划任务异常", ex.Message);
        }
    }

    private sealed class Utf16StringWriter : StringWriter
    {
        public override Encoding Encoding => Encoding.Unicode;
    }

    private static string GetXmlDayElementName(DayOfWeek day) => day switch
    {
        DayOfWeek.Sunday => "Sunday",
        DayOfWeek.Monday => "Monday",
        DayOfWeek.Tuesday => "Tuesday",
        DayOfWeek.Wednesday => "Wednesday",
        DayOfWeek.Thursday => "Thursday",
        DayOfWeek.Friday => "Friday",
        DayOfWeek.Saturday => "Saturday",
        _ => "Monday",
    };

    public static string FormatWeeklyDayDisplay(DayOfWeek day) => day switch
    {
        DayOfWeek.Monday => "每周一",
        DayOfWeek.Tuesday => "每周二",
        DayOfWeek.Wednesday => "每周三",
        DayOfWeek.Thursday => "每周四",
        DayOfWeek.Friday => "每周五",
        DayOfWeek.Saturday => "每周六",
        DayOfWeek.Sunday => "每周日",
        _ => "每周一",
    };

    private static string GetCurrentUserDomainName()
    {
        try
        {
            var name = WindowsIdentity.GetCurrent().Name;
            if (!string.IsNullOrWhiteSpace(name)) return name;
        }
        catch { }
        return string.IsNullOrWhiteSpace(Environment.UserDomainName)
            ? Environment.UserName
            : $"{Environment.UserDomainName}\\{Environment.UserName}";
    }

    public static bool TryNormalizeTimeOfDay(string? timeOfDay, out string normalized)
    {
        normalized = "03:00";
        if (string.IsNullOrWhiteSpace(timeOfDay)) return false;
        var parts = timeOfDay.Trim().Split(':');
        if (parts.Length is < 2 or > 3) return false;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var h)
            || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var m)
            || h is < 0 or > 23
            || m is < 0 or > 59)
        {
            return false;
        }
        if (parts.Length == 3 && (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) || s is < 0 or > 59))
        {
            return false;
        }
        normalized = string.Create(CultureInfo.InvariantCulture, $"{h:D2}:{m:D2}");
        return true;
    }

    public static bool TryParseDelaySeconds(string? isoDelay, out int totalSeconds)
    {
        totalSeconds = 0;
        if (string.IsNullOrWhiteSpace(isoDelay)) return false;
        var trimmed = isoDelay.Trim();
        if (!trimmed.StartsWith("PT", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            var ts = XmlConvert.ToTimeSpan(trimmed.ToUpperInvariant());
            if (ts < TimeSpan.Zero || ts.TotalHours > 24) return false;
            totalSeconds = (int)Math.Round(ts.TotalSeconds);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string FormatIsoDelay(int totalSeconds)
    {
        if (totalSeconds <= 0) return "PT0S";
        var hours = totalSeconds / 3600;
        var minutes = (totalSeconds % 3600) / 60;
        var seconds = totalSeconds % 60;
        var sb = new StringBuilder("PT");
        if (hours > 0) sb.Append(hours).Append('H');
        if (minutes > 0) sb.Append(minutes).Append('M');
        if (seconds > 0) sb.Append(seconds).Append('S');
        return sb.ToString();
    }

    public static string FormatDelayDisplay(string? isoDelay)
    {
        if (!TryParseDelaySeconds(isoDelay, out var totalSeconds))
        {
            return string.IsNullOrWhiteSpace(isoDelay) ? "立即" : isoDelay.Trim();
        }
        if (totalSeconds <= 0) return "立即";
        var hours = totalSeconds / 3600;
        var minutes = (totalSeconds % 3600) / 60;
        var seconds = totalSeconds % 60;
        var parts = new List<string>(3);
        if (hours > 0) parts.Add($"{hours} 小时");
        if (minutes > 0) parts.Add($"{minutes} 分钟");
        if (seconds > 0) parts.Add($"{seconds} 秒");
        return string.Join(" ", parts);
    }

    private static XElement BuildLogonTrigger(string delay, string userId)
    {
        var el = new XElement(TaskNs + "LogonTrigger");
        if (TryParseDelaySeconds(delay, out var secs))
        {
            if (secs > 0)
            {
                el.Add(new XElement(TaskNs + "Delay", FormatIsoDelay(secs)));
            }
        }
        else if (!string.IsNullOrWhiteSpace(delay))
        {
            // 拒绝非法延迟字符串直接落入 XML，安全回退为默认延迟
            el.Add(new XElement(TaskNs + "Delay", EnvShareConstants.DefaultLogonDelay));
        }
        el.Add(new XElement(TaskNs + "UserId", userId));
        return el;
    }

    private static (int Hour, int Minute) ParseTimeOfDay(string? timeOfDay)
    {
        if (TryNormalizeTimeOfDay(timeOfDay, out var normalized))
        {
            return (int.Parse(normalized[..2], CultureInfo.InvariantCulture), int.Parse(normalized[3..5], CultureInfo.InvariantCulture));
        }
        return (3, 0);
    }

    private static string SafeFullPath(string path)
    {
        try { return Win32FsInterop.StripLongPathPrefix(Path.GetFullPath(path)); }
        catch { return path; }
    }

    internal static string DecodeSchtasksOutput(byte[] bytes, int? preferredCodePage = null)
    {
        if (bytes.Length == 0) return "";
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return StrictUtf8.GetString(bytes, 3, bytes.Length - 3);
        }
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            EnsureCodePagesRegistered();
            foreach (var cp in GetFallbackCodePages(preferredCodePage))
            {
                try
                {
                    return Encoding.GetEncoding(cp, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetString(bytes);
                }
                catch (ArgumentException) { }
                catch (NotSupportedException) { }
            }
            throw;
        }
    }

    internal static string DecodeConsoleText(byte[] bytes, int? preferredCodePage = null)
    {
        if (bytes.Length == 0) return "";
        try
        {
            return DecodeSchtasksOutput(bytes, preferredCodePage);
        }
        catch
        {
            EnsureCodePagesRegistered();
            foreach (var cp in GetFallbackCodePages(preferredCodePage))
            {
                try { return Encoding.GetEncoding(cp).GetString(bytes); }
                catch (ArgumentException) { }
                catch (NotSupportedException) { }
            }
            return Encoding.UTF8.GetString(bytes);
        }
    }

    private static void EnsureCodePagesRegistered()
    {
        if (_codePagesRegistered) return;
        lock (CodePageLock)
        {
            if (_codePagesRegistered) return;
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            _codePagesRegistered = true;
        }
    }

    private static IEnumerable<int> GetFallbackCodePages(int? preferredCodePage)
    {
        var seen = new HashSet<int>();
        if (preferredCodePage is > 0 && seen.Add(preferredCodePage.Value)) yield return preferredCodePage.Value;
        int oem = 0, acp = 0;
        try { oem = unchecked((int)GetOEMCP()); } catch { }
        try { acp = unchecked((int)GetACP()); } catch { }
        if (oem <= 0) oem = CultureInfo.CurrentCulture.TextInfo.OEMCodePage;
        if (acp <= 0) acp = CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
        if (oem > 0 && seen.Add(oem)) yield return oem;
        if (acp > 0 && seen.Add(acp)) yield return acp;
    }

    private static RawProcessResult RunProcessRaw(string fileName, IEnumerable<string> args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var proc = Process.Start(psi);
        if (proc is null) return new RawProcessResult(-1, Array.Empty<byte>(), Encoding.UTF8.GetBytes("无法启动进程"));
        using var outMs = new MemoryStream();
        using var errMs = new MemoryStream();
        var outCopy = proc.StandardOutput.BaseStream.CopyToAsync(outMs, ct);
        var errCopy = proc.StandardError.BaseStream.CopyToAsync(errMs, ct);

        var sw = Stopwatch.StartNew();
        while (!proc.WaitForExit(100))
        {
            if (ct.IsCancellationRequested)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                ct.ThrowIfCancellationRequested();
            }
            if (sw.Elapsed >= DefaultCommandTimeout)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return new RawProcessResult(-1, outMs.ToArray(), Encoding.UTF8.GetBytes($"执行 {fileName} 超时 ({DefaultCommandTimeout.TotalSeconds:0}s)"));
            }
        }

        try { Task.WhenAll(outCopy, errCopy).GetAwaiter().GetResult(); } catch { }
        return new RawProcessResult(proc.ExitCode, outMs.ToArray(), errMs.ToArray());
    }
}
