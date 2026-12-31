using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace XbotDeployer.Core.Ai;

/// <summary>
/// 内置排障 Skill，以及 %AppData%\XbotDeployer\skills\*.md 里的用户 Skill。
/// 相同 id 时用户文件覆盖内置 Skill。
/// </summary>
public static class DiagnosticSkills
{
    private static readonly IReadOnlyList<DiagnosticSkill> BuiltInSkills = ParseBuiltIn();

    public static IReadOnlyList<DiagnosticSkill> BuiltIn => BuiltInSkills;

    public static string DefaultCustomSkillsDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "XbotDeployer", "skills");

    public static IReadOnlyList<DiagnosticSkill> LoadAll(string? customSkillsDirOverride = null, ICollection<string>? warnings = null)
    {
        var map = new Dictionary<string, DiagnosticSkill>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        foreach (var skill in BuiltInSkills)
        {
            map[skill.Id] = skill;
            order.Add(skill.Id);
        }

        var dir = string.IsNullOrWhiteSpace(customSkillsDirOverride) ? DefaultCustomSkillsDirectory : customSkillsDirOverride;
        if (!Directory.Exists(dir)) return Materialize(map, order);
        IEnumerable<string> files;
        try
        {
            var list = new List<string>(Directory.EnumerateFiles(dir, "*.md", SearchOption.TopDirectoryOnly));
            list.Sort(StringComparer.OrdinalIgnoreCase);
            files = list;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warnings?.Add("无法读取自定义 Skills 目录: " + ex.Message);
            return Materialize(map, order);
        }

        var customSources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            try
            {
                if (CommonUtil.HasReparsePointBetween(dir, file))
                {
                    warnings?.Add("已跳过包含符号链接或重解析点的 Skill: " + file);
                    continue;
                }

                var text = File.ReadAllText(file, Encoding.UTF8);
                var skill = TryParseSkillMarkdown(text, file, isCustom: true);
                if (skill is null)
                {
                    warnings?.Add("已跳过无法解析的 Skill: " + file);
                    continue;
                }

                if (customSources.TryGetValue(skill.Id, out var prevFile))
                {
                    warnings?.Add($"检测到重复 Skill ID「{skill.Id}」：{Path.GetFileName(prevFile)} 已被 {Path.GetFileName(file)} 覆盖，请修改 Frontmatter 中的 id 或删除多余文件。");
                }
                customSources[skill.Id] = file;
                if (!map.ContainsKey(skill.Id)) order.Add(skill.Id);
                map[skill.Id] = skill;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings?.Add("已跳过无法读取的 Skill: " + file);
            }
        }

        return Materialize(map, order);
    }

    public static DiagnosticSkill? TryParseSkillMarkdown(string? markdown, string? sourcePath = null, bool isCustom = false)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return null;
        var text = markdown.TrimStart((char)0xFEFF).Replace("\r\n", "\n").Replace((char)13, (char)10);
        if (!text.StartsWith("---\n", StringComparison.Ordinal)) return null;
        var end = text.IndexOf("\n---", 3, StringComparison.Ordinal);
        if (end < 0) return null;
        var frontmatter = text[4..end];
        var bodyStart = end + 4;
        if (bodyStart < text.Length && text[bodyStart] == (char)10) bodyStart++;
        var body = text[bodyStart..].Trim();
        string? id = null;
        string? name = null;
        var description = "";
        var scope = AiSkillScope.General;
        var priority = 0;
        var alwaysOn = false;
        var triggers = new List<string>();
        var readingTriggers = false;
        foreach (var rawLine in frontmatter.Split((char)10))
        {
            var line = rawLine.TrimEnd();
            if (line.Length == 0) continue;
            var trimmed = line.TrimStart();
            if (readingTriggers && trimmed.StartsWith("- ", StringComparison.Ordinal))
            {
                AddTrigger(triggers, trimmed[2..]);
                continue;
            }

            readingTriggers = false;
            var colon = line.IndexOf((char)58);
            if (colon <= 0) return null;
            var key = line[..colon].Trim().ToLowerInvariant();
            var value = StripQuotes(line[(colon + 1)..].Trim());
            switch (key)
            {
                case "id":
                    id = value;
                    break;
                case "name":
                    name = value;
                    break;
                case "description":
                    description = value;
                    break;
                case "scope":
                    if (value.Length > 0) scope = value;
                    break;
                case "priority":
                    if (!int.TryParse(value, out priority)) return null;
                    break;
                case "always_on":
                    alwaysOn = value.Equals("true", StringComparison.OrdinalIgnoreCase)
                        || value.Equals("yes", StringComparison.OrdinalIgnoreCase)
                        || value == "1";
                    break;
                case "triggers":
                    if (value.Length == 0)
                    {
                        readingTriggers = true;
                        break;
                    }

                    if (value.Length >= 2 && value[0] == (char)91 && value[^1] == (char)93) value = value[1..^1];
                    foreach (var piece in value.Split([",", "，"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        AddTrigger(triggers, piece);
                    }

                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name)) return null;
        return new DiagnosticSkill
        {
            Id = id.Trim(),
            Name = name.Trim(),
            Description = description,
            Scope = scope.Trim(),
            Priority = priority,
            AlwaysOn = alwaysOn,
            Triggers = triggers,
            Body = body,
            Markdown = text.TrimEnd() + "\n",
            SourcePath = sourcePath,
            IsCustom = isCustom
        };
    }

    public static void ExportBuiltInSkillsToDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException("目录未填写。", nameof(directory));
        var targetDir = Path.GetFullPath(directory);
        Directory.CreateDirectory(targetDir);
        foreach (var skill in BuiltInSkills)
        {
            var path = ValidateCustomSkillPath(Path.Combine(targetDir, skill.Id + ".md"), targetDir);
            var markdown = skill.Markdown.EndsWith((char)10) ? skill.Markdown : skill.Markdown + "\n";
            WriteFileAtomically(path, markdown, overwrite: true);
        }
    }

    public static string CreateBlankSkillTemplate(string directory, string fileName)
    {
        if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException("目录未填写。", nameof(directory));
        if (string.IsNullOrWhiteSpace(fileName)) throw new ArgumentException("文件名未填写。", nameof(fileName));
        var trimmed = fileName.Trim();
        var name = Path.GetFileName(trimmed);
        if (!string.Equals(name, trimmed, StringComparison.Ordinal) || name.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException("文件名不能包含路径。", nameof(fileName));
        }

        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException("文件名包含非法字符。", nameof(fileName));
        }

        if (!name.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) name += ".md";
        var stem = Path.GetFileNameWithoutExtension(name);
        if (IsReservedWindowsFileName(stem))
        {
            throw new ArgumentException("文件名使用了 Windows 保留设备名。", nameof(fileName));
        }

        var targetDir = Path.GetFullPath(directory);
        Directory.CreateDirectory(targetDir);
        var path = ValidateCustomSkillPath(Path.Combine(targetDir, name), targetDir);
        if (File.Exists(path)) throw new IOException("模板文件已存在: " + path);
        var skillId = SanitizeFileId(stem);
        var content = BlankTemplate.Replace("id: custom-skill", "id: " + skillId, StringComparison.Ordinal);
        WriteFileAtomically(path, content, overwrite: false);
        return path;
    }

    public static bool IsBuiltInId(string? skillId)
    {
        if (string.IsNullOrWhiteSpace(skillId)) return false;
        var target = skillId.Trim();
        foreach (var s in BuiltInSkills)
        {
            if (string.Equals(s.Id, target, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public static string ExportSingleBuiltInSkill(string skillId, string? directory = null, bool overwrite = false)
    {
        if (string.IsNullOrWhiteSpace(skillId)) throw new ArgumentException("Skill ID 未填写。", nameof(skillId));
        DiagnosticSkill? found = null;
        foreach (var s in BuiltInSkills)
        {
            if (string.Equals(s.Id, skillId.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                found = s;
                break;
            }
        }
        if (found is null) throw new KeyNotFoundException("未找到内置 Skill: " + skillId);

        var targetDir = string.IsNullOrWhiteSpace(directory) ? DefaultCustomSkillsDirectory : directory;
        Directory.CreateDirectory(targetDir);
        var fullDir = Path.GetFullPath(targetDir);
        var path = ValidateCustomSkillPath(Path.Combine(fullDir, found.Id + ".md"), fullDir);
        if (File.Exists(path) && !overwrite) throw new IOException("自定义 Skill 文件已存在: " + path);
        var markdown = found.Markdown.EndsWith((char)10) ? found.Markdown : found.Markdown + "\n";
        WriteFileAtomically(path, markdown, overwrite);
        return path;
    }

    public static string DuplicateSkillToCustom(DiagnosticSkill source, string? directory = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        var targetDir = string.IsNullOrWhiteSpace(directory) ? DefaultCustomSkillsDirectory : directory;
        Directory.CreateDirectory(targetDir);

        var baseId = SanitizeFileId(source.Id) + "-copy";
        var candidateId = baseId;
        var suffix = 1;
        var fullDir = Path.GetFullPath(targetDir);
        while (File.Exists(Path.Combine(fullDir, candidateId + ".md")))
        {
            candidateId = $"{baseId}-{++suffix}";
        }

        var sb = new StringBuilder();
        sb.AppendLine("---");
        sb.Append("id: ").AppendLine(FormatYamlScalar(candidateId));
        sb.Append("name: ").AppendLine(FormatYamlScalar(source.Name + "（副本）"));
        sb.Append("description: ").AppendLine(FormatYamlScalar(source.Description));
        sb.Append("scope: ").AppendLine(FormatYamlScalar(string.IsNullOrWhiteSpace(source.Scope) ? AiSkillScope.General : source.Scope));
        sb.Append("priority: ").AppendLine(source.Priority.ToString(System.Globalization.CultureInfo.InvariantCulture));
        sb.Append("always_on: ").AppendLine(source.AlwaysOn ? "true" : "false");
        if (source.Triggers.Count == 0)
        {
            sb.AppendLine("triggers:");
        }
        else
        {
            sb.AppendLine("triggers:");
            foreach (var trigger in source.Triggers)
            {
                sb.Append("  - ").AppendLine(FormatYamlScalar(trigger));
            }
        }
        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine(source.Body.Trim());

        var path = ValidateCustomSkillPath(Path.Combine(fullDir, candidateId + ".md"), fullDir);
        WriteFileAtomically(path, sb.ToString(), overwrite: false);
        return path;
    }

    public static DiagnosticSkill SaveCustomSkill(string filePath, string markdown, string? allowedDirectory = null)
    {
        var fullPath = ValidateCustomSkillPath(filePath, allowedDirectory);
        var parsed = TryParseSkillMarkdown(markdown, fullPath, isCustom: true);
        if (parsed is null)
        {
            throw new ArgumentException("Skill Frontmatter 格式无效：须以 --- 包裹且包含有效的 id、name 与整数 priority。", nameof(markdown));
        }

        var normalized = markdown.Replace("\r\n", "\n").Replace('\r', '\n');
        if (!normalized.EndsWith('\n')) normalized += "\n";
        var dir = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(dir);
        WriteFileAtomically(fullPath, normalized, overwrite: true);
        return parsed;
    }

    public static bool DeleteCustomSkill(DiagnosticSkill skill, string? allowedDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(skill);
        if (!skill.IsCustom || string.IsNullOrWhiteSpace(skill.SourcePath))
        {
            throw new InvalidOperationException("内置 Skill 不可删除。");
        }

        var fullPath = ValidateCustomSkillPath(skill.SourcePath, allowedDirectory);
        if (!File.Exists(fullPath)) return false;
        File.Delete(fullPath);
        return true;
    }

    private static string ValidateCustomSkillPath(string filePath, string? allowedDirectory)
    {
        if (string.IsNullOrWhiteSpace(filePath)) throw new ArgumentException("文件路径未填写。", nameof(filePath));
        var rootDir = Path.GetFullPath(string.IsNullOrWhiteSpace(allowedDirectory) ? DefaultCustomSkillsDirectory : allowedDirectory);
        var fullPath = Path.GetFullPath(filePath);
        if (!CommonUtil.IsSubPathOf(rootDir, fullPath))
        {
            throw new UnauthorizedAccessException("仅允许操作自定义 Skills 目录内的 .md 文件。");
        }
        if (!fullPath.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Skill 文件必须使用 .md 扩展名。", nameof(filePath));
        }
        if (Directory.Exists(rootDir) && CommonUtil.HasReparsePointBetween(rootDir, fullPath))
        {
            throw new UnauthorizedAccessException("拒绝访问包含符号链接或重解析点的 Skill 路径。");
        }
        return fullPath;
    }

    private static string SanitizeFileId(string? raw)
    {
        var sb = new StringBuilder();
        foreach (var ch in (raw ?? "").Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_') sb.Append(ch);
        }
        return sb.Length > 0 ? sb.ToString() : "custom-skill";
    }

    private static IReadOnlyList<DiagnosticSkill> ParseBuiltIn()
    {
        var list = new List<DiagnosticSkill>();
        foreach (var markdown in new[] { CoreSkill, AuthSkill, PackagerSkill, ScannerSkill, PoolSkill, HookSkill, CliSkill })
        {
            var skill = TryParseSkillMarkdown(markdown, sourcePath: null, isCustom: false);
            if (skill is null) throw new InvalidOperationException("内置 Skill 无法解析。");
            list.Add(skill);
        }

        return list;
    }

    private static List<DiagnosticSkill> Materialize(Dictionary<string, DiagnosticSkill> map, List<string> order)
    {
        var list = new List<DiagnosticSkill>(order.Count);
        foreach (var id in order) list.Add(map[id]);
        return list;
    }

    private static void AddTrigger(List<string> triggers, string value)
    {
        var text = StripQuotes(value.Trim());
        if (text.Length == 0) return;
        foreach (var existing in triggers)
        {
            if (existing.Equals(text, StringComparison.OrdinalIgnoreCase)) return;
        }

        triggers.Add(text);
    }

    private static string StripQuotes(string value)
    {
        if (value.Length >= 2 && value[0] == (char)34 && value[^1] == (char)34)
        {
            var inner = value[1..^1];
            if (!inner.Contains((char)92)) return inner;
            var sb = new StringBuilder(inner.Length);
            for (var i = 0; i < inner.Length; i++)
            {
                if (inner[i] == (char)92 && i + 1 < inner.Length)
                {
                    var next = inner[++i];
                    sb.Append(next switch
                    {
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        _ => next
                    });
                }
                else
                {
                    sb.Append(inner[i]);
                }
            }
            return sb.ToString();
        }
        return value;
    }

    private static string FormatYamlScalar(string? value)
    {
        var raw = (value ?? "").Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (raw.Length == 0) return "";
        var needsQuote = raw.StartsWith('"') || raw.StartsWith('\'') || raw.StartsWith('-')
            || raw.StartsWith('[') || raw.StartsWith(']') || raw.StartsWith('{') || raw.StartsWith('}')
            || raw.Contains(':') || raw.Contains('#') || raw.Contains('\\') || raw.Contains('"');
        if (!needsQuote) return raw;
        return "\"" + raw.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }

    private static bool IsReservedWindowsFileName(string stem)
    {
        var upper = (stem ?? "").Trim().TrimEnd('.').ToUpperInvariant();
        if (upper is "CON" or "PRN" or "AUX" or "NUL") return true;
        if (upper.Length == 4 && (upper.StartsWith("COM", StringComparison.Ordinal) || upper.StartsWith("LPT", StringComparison.Ordinal)))
        {
            return upper[3] is >= '1' and <= '9';
        }
        return false;
    }

    private static void WriteFileAtomically(string fullPath, string content, bool overwrite)
    {
        var tmp = fullPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllText(tmp, content, CommonUtil.Utf8NoBom);
        try
        {
            File.Move(tmp, fullPath, overwrite);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }
    private const string BlankTemplate = """
---
id: custom-skill
name: 自定义排障技能
description: 说明此 Skill 何时启用
scope: general
priority: 10
always_on: false
triggers: 关键词1, 关键词2
---

## 适用现象

## 关键证据

## 排查步骤

## 修复建议
""";

    private const string CoreSkill = """
---
id: core-diagnostic-protocol
name: 核心排障协议
description: 任何诊断都必须遵守的架构事实、输出格式与反幻觉约束
scope: general
priority: 100
always_on: true
triggers:
---

# 核心排障协议

只根据本次提示里的已脱敏上下文回答。程序集版本以运行环境中的 AppVersion 为准。

## 架构

- UI：MainWindow 负责迁移、导出和发版；EnvShareWindow 负责环境共享；ContactsWindow 负责常用联系人。日志控件是 LogConsole。面板级展开必须保留，不要建议恢复按条展开详情。
- 核心：AuthService（影刀 OAuth）、ShadowBotDeployer（云端迁移）、Scanner（本地用户、应用和网关）、Packager（打包）、ContactsDb（Roaming 联系人库）、Core/EnvShare（共享池、硬链接、全局挂钩、计划任务、验证）。
- 图形入口是 App.xaml 的 StartupUri=MainWindow.xaml。命令行错误写到 stderr，格式为 [ERROR]，并且不会再打开 GUI。
- 联系人与 AI 配置在 %AppData%\XbotDeployer（Roaming，不是 LocalAppData）。影刀用户数据默认 %LocalAppData%\ShadowBot。
- 退出码：0 成功，1 失败，2 影刀进程仍在运行，130 用户取消。

## 输出

只用这五节，标题逐字使用：

### 根因判断

一句话。证据不足就写证据不足，并列出还缺什么。

### 关键证据

只引用上下文里出现过的原文、路径、端口或退出码，并标明来自目标错误、最近日志还是窗口元数据。

### 分层排查步骤

按配置、本机环境、进程与文件锁、网络或网关、数据文件，由外到内。每步写明看什么、怎样算通过。

### 立即修复方案

只给当前程序已经支持的操作：重试、退出影刀、提权、修改 package.json、回滚、重新登录。不要发明新开关。

### 预防建议

一到三条，必须对应现有行为。

## 反幻觉

- 不要编造注册表项、端口、环境变量或隐藏命令。
- 本机网关只可能是 127.0.0.1 的 42500 到 42505。云端主机是 api.yingdao.com。不要把这两处说成对方。
- 不要输出密码、令牌、dpapi 密文、xbot 前缀密文或 Authorization 头。看到这类片段就写成已脱敏。
- 不要声称已经执行过修复。
- 与其他 Skill 冲突时，输出格式和反幻觉以本协议为准，领域细节以对应 Skill 为准。
""";

    private const string AuthSkill = """
---
id: auth-and-cloud-deploy
name: 登录与云端迁移
description: OAuth、云存储上传、创建应用、发版和 SaveDevelopTime
scope: deploy
priority: 60
always_on: false
triggers: 登录失败, 用户名或密码不能为空, 密码 RSA 加密失败, 账号或密码不正确, 登录请求超时, 登录网络异常, 接收方 Token 已过期, 云存储, assignUploadUrl, 上传失败, 创建应用网络异常, 发版, SaveDevelopTime, 接收方账号登录失败, api.yingdao.com, 迁移过程异常, 批量发版
---

# 登录与云端迁移

登录是 POST https://api.yingdao.com/oauth/token，表单 crypt=metal、grant_type=password、scope=all。用户名会 trim，密码不 trim。超时 15 秒。

- 用户名或密码不能为空：还没发 HTTP。
- 密码 RSA 加密失败：加密本地就失败了，把异常原文留下来。
- 没有 access_token 时，消息来自 msg 或 error_description，否则是账号或密码不正确。
- 正文不是 JSON 对象：登录失败 (HTTP 状态) 加最多 200 字预览。
- 非用户取消的 TaskCanceledException：登录请求超时，请检查网络连接。
- 其他传输错误：登录网络异常。

界面包装为接收方账号登录失败，空账号提示请输入接收方影刀账号与密码。自动保存联系人失败不影响本次迁移。

云端基址同样是 https://api.yingdao.com，超时 5 分钟。分配、创建、列表和发版使用小写 bearer 方案。不要把客户端凭据、密码或令牌写进结论。

- 业务失败：操作名失败加服务端 msg。调用方认定成功的文案包括云存储资源分配成功、接收方账号应用同步创建成功、云端应用发版成功。
- HTTP 401：接收方 Token 已过期，请重新登录。
- assignUploadUrl 缺字段：云存储返回数据结构异常 (package.bot 或 package.json)。
- 上传先 PUT 再 POST。两边都失败才会给出 PUT 与 POST 状态。本地文件不存在是上传前的本地问题。
- POST /api/client/app/develop/create 的网络错误是创建应用网络异常。
- POST /api/client/app/developInfo/developTime/save 失败只返回 false，不中断迁移。
- POST /api/client/publish/publish 失败时界面是警告：目标云端应用自动发版未完成，不影响应用工程本身。
- 列表暂时找不到是警告：目标云端列表正在同步索引中，不是硬失败。
- 顶层异常：应用打包或迁移失败。用户取消是已取消或迁移已取消。
- 界面还有迁移过程异常、导出失败、导出过程发生异常、批量发版异常。

先分清是登录、上传、创建还是发版。发版和 SaveDevelopTime 失败时，应用工程本身可能已经成功。
""";

    private const string PackagerSkill = """
---
id: packager-python-flow
name: 打包、Python 与子流程
description: package.json、py_compile、flow 修复、zip 与 internaldependencies
scope: deploy
priority: 55
always_on: false
triggers: package.json, py_compile, encrypt_bot, flow.json, Python 源码编译未完全成功, 应用目录不存在, 未找到匹配版本, 编译超时, internaldependencies, Zip, 子流程
---

# 打包、Python 与子流程

BuildAppPackage 会直接失败的只有三类：应用目录不存在、package.json 解析失败（JSON 格式损坏）、package.json 根节点必须是 JSON 对象。它们会变成导出失败或应用打包或迁移失败。

Python 编译失败不是致命错误。部分失败时保留 .py，并且不会设置 encrypt_bot。日志是：Python 源码编译未完全成功，已保留未编译的 .py 源码且未标记 encrypt_bot。

- 未能识别应用虚拟环境对应的 Python 运行时版本。
- 未找到与 Python 主次版本匹配的影刀解释器，或解释器版本与应用运行时不一致。版本不一致时拒绝编译，避免 magic 不匹配。
- 无法启动 Python 编译进程。
- Python 批量编译超时。超时是文件数乘 5 秒，并夹在 30 到 300 秒。
- py_compile 的 stderr 形如 ERR、路径、repr。
- 删除已编译源码失败：pyc 已在但 py 删不掉，该文件不算编译成功。
- 仅编译成功 n/total（exit=code），或 Python 编译异常。
- __init__.py 会跳过。已经只有 pyc、没有 py 的加密应用必须保留 pyc。

子流程修复是静默的，空 catch 不会写日志。EnsureSubflowIntegrity 会从 robot、.dev 或父目录找 workspace.state.json。若只有 .flow.json.enc，会解密成 .dev 下的明文 flow。仍缺失时会写一个空的可视化 stub：name、memo、kind 为 visual、blocks 为空数组。这是数据丢失陷阱：包能打出来，但子流程是空的。应把写过 stub 当成警告，即使程序没有打日志。

代码流只复制缺失的 py，不写 stub。RepairFlowBlockDisplays 会把 inputs.process 和 inputs.module 的 display 改成 package.json 里的流程名，并优先用较新的明文 flow 而不是 enc。损坏文件忽略。不会改 xbot_extensions 下 activity 的 .dev。

activity_code 为空时会生成 activity_ 加 guid，截到 17 个字符，并复制到 package_code。internaldependencies 会到父级 xbot_extensions、activities 以及默认 cache/activities 里补扩展。

zip 使用正斜杠，并拒绝 Zip Slip：每个条目解压后的路径必须留在临时目录内。重解析点上的文件不会打进包。
""";

    private const string ScannerSkill = """
---
id: scanner-sqlite-gateway-dpapi
name: 本地应用、网关与联系人
description: ShadowBot 用户发现、user.db3、42500 网关、重解析点删除和 DPAPI
scope: deploy
priority: 55
always_on: false
triggers: user.db3, 42500, 42505, 网关, 回收, dpapi, 重解析, 联系人, 文件可能被影刀, developmentsync, development_apps, 未检测到正在运行的影刀
---

# 本地应用、网关与联系人

默认用户根目录是 %LocalAppData%\ShadowBot。扫描时忽略 Assistant、git-repo、CrashDumps、cache、cef、cef_main、log、update、skills、shared_venv。只有存在 user.db3 或 apps 的目录才算一个用户。没有用户时界面是：未在默认路径检测到 ShadowBot 用户数据目录，以及未找到本地影刀账号。扫描异常分别是扫描影刀账号失败、扫描本地应用失败。

SQLite 使用 DefaultTimeout=5 和 busy_timeout=5000。发现阶段只读。缺表或缺列按表吞掉，不要当成库损坏。相关表包括 developmentsync_apps_v2 和 development_apps。不要把整库倒进诊断。

网关健康检查是 GET http://127.0.0.1:42500 到 42505 的 /api/v1/health，窗口大约 2 秒。当前账号是 /api/v1/account/current，需要 LoggedIn 不为 false，且同时有 UserId 和 UserName。进程名只看 ShadowBot.Shell 和 ShadowBot。

- 未检测到正在运行的影刀客户端 API 网关服务 (端口 42500..42505)，请确保影刀已启动。
- 影刀网关发版返回错误：HTTP 成功但业务 code 不是 0/200 且 Success 不为 true。
- 影刀网关发版请求失败 (HTTP 状态)，超时 5 秒。传输错误是影刀网关发版异常。
- 当前账号探针失败：已跳过网关云端删除，仅更新本地记录。
- 运行中的账号和所选本地账号不一致：跳过网关删除，防止误删。
- recycle POST 和 DELETE 都没确认：影刀客户端网关未能确认云端删除，已退回本地回收标记。

删除目录不跟随重解析点。文件被占用时会改名为 _deleted_ 加 guid，并在后台最多再试 5 次、每次 1 秒。两边都失败：删除应用目录失败（文件可能被影刀或其他进程占用），再加移出失败。磁盘删除成功但 user.db3 没更新：未能同步标记影刀数据库回收状态，需要用户关掉影刀。

重命名会拒绝空名称和非法文件名字符。未获取到当前影刀用户目录、无法打开目录、本地目录不存在是界面层问题。

联系人库在 %AppData%\XbotDeployer\contacts.db。若旧的程序目录库搬不动，就继续用旧库，不会新建空库盖住联系人。新密码是 dpapi 前缀加当前用户 DPAPI。解密失败返回空字符串，不是密文；跨用户或复制来的配置会看起来像密码是空的。旧的 xbot 前缀仍能解密，明文行也要当成敏感数据。读取常用联系人失败是界面映射。不要输出 XOR 密钥或密文。
""";
    private const string PoolSkill = """
---
id: envshare-pool-and-hardlink
name: 共享池与硬链接
description: 运行中影刀保护、非 NTFS、CreateHardLinkW、pth 和回滚
scope: envshare
priority: 60
always_on: false
triggers: CreateHardLink, 硬链接, NTFS, shared_venv, .pth, 影刀相关进程, 退出码, 1000, 回滚, 状态清单, SHA-256, 非 NTFS
---

# 共享池与硬链接

退出码：0 成功，1 失败，2 ShadowBotRunning，130 取消。界面阶段名包括 scan、guard、discover、hook、pool/migrate、hardlink、cache、verify、rollback、done。

回滚发现影刀相关进程时拒绝，除非 Force：检测到 n 个影刀相关进程正在运行，请先退出影刀客户端后再回滚，或使用强制模式。应用或缓存结果会带 SkippedBecauseRunning，进程退出码 2。

- 创建共享池目录失败。复制到共享池失败只是警告，流程继续。
- 写入 .pth 失败。无法确认 .pth 写入时，跳过删除本地文件，本地文件保留。
- 保存状态清单失败。本地旧包文件被占用未能删除只是警告。
- 写入 Program Files 下基础 Python 权限不足时，进入全局挂钩部分异常。权限问题转给挂钩 Skill。
- 版本冲突记在 EnvShareScanReport.VersionConflicts，并进入 SkippedConflicts，不是硬停止。界面在冲突区展示。
- 还有未回滚应用时保留 shared_venv：状态清单仍有 n 个未回滚应用。
- 卷不是 NTFS：卷文件系统为某名称（非 NTFS），已跳过硬链接去重。界面会在非 NTFS 上禁用硬链接选项。
- 删除指令集缓存失败、删除包缓存失败。

硬链接：CreateHardLinkW 失败 (Win32=code) 先变成 IOException，再收成硬链接失败加路径。创建后文件索引或大小不一致是硬链接校验不一致。回滚拆开时有拆解硬链接校验失败和拆解硬链接失败。

复制替换：拒绝访问，无法替换文件；替换文件失败 (win32)；复制校验失败 (SHA-256 不一致)；复制后目标文件校验不存在。

单个 inode 最多 1000 个链接（NtfsMaxLinksPerInode）。跳过的扩展名包括 pyc、pyo、pth，以及 db、json、cfg。pip、setuptools、wheel 等受保护包不会进池。重解析点不跟随。

常见 Win32 原因是拒绝访问、跨卷 ERROR_NOT_SAME_DEVICE、链接数过多、文件被影刀锁住。现有处理是跳过并记入错误列表，不重试。应用删除才有垃圾改名。

回滚必须指定应用 UUID 前缀，或 All=true。非法 dist-info 路径会拒绝还原。共享池缺少 RECORD、目标路径含不安全目录或重解析点、共享池缺文件、读取 RECORD 失败、还原文件失败、移除 pth 失败、更新状态清单失败、清理 shared_venv 失败，都是独立错误。成功形态是：回滚完成，并给出还原包、移除 pth、拆解硬链接的数量。窗口在变更过程中关闭会留下待恢复状态。
""";

    private const string HookSkill = """
---
id: envshare-hook-uac-scheduler
name: 全局挂钩、提权与计划任务
description: Program Files 权限、UAC 1223、跨账户 root、schtasks 和验证
scope: envshare
priority: 58
always_on: false
triggers: UAC, 1223, Program Files, _shadowbot_shared_hook, pywin32, schtasks, ShadowBotEnvShareSync, EnvVerifier, PEP, --root, 提权, zzz_shadowbot, dateutil, ModuleNotFoundError, ImportError, xbot_interpreter, BareEngineOk, V1_1, V1_2, 预热, 延迟挂钩
---

# 全局挂钩、提权与计划任务

挂钩文件在基础 Python 的 site-packages：_shadowbot_shared_hook.py 和 zzz_shadowbot_shared_hook.pth。标记是 SHADOWBOT_ENV_SHARE_GLOBAL_HOOK_V1_2。挂钩还要排列 pywin32_system32，本地和 shared_sp 两条路径都要对齐。

- 创建共享池目录权限不足或失败：结果带 PermissionDenied。
- 写入全局挂钩权限不足或失败：Program Files 不可写，应提权。删除挂钩同样。
- Environment.ProcessPath 为空：无法定位当前可执行文件路径，不能拉起 UAC。单文件宿主也会走到这里。
- Win32 1223：用户取消了管理员授权 (UAC)，PermissionDenied 为 true。
- Process.Start 返回空：提权进程启动失败。
- 等待中取消：已取消等待管理员提权进程完成。等待上限 5 分钟。
- 提权进程非 0：提权操作失败，退出码。之后会再检查挂钩是否其实已经写上。
- 其他异常：提权执行异常。

提权始终带上当前用户已经解析好的 --root。管理员令牌不能改去读管理员自己的 LocalAppData。启动使用 runas，UseShellExecute 为 true。

计划任务名是 ShadowBotEnvShareSync。

- 导出计划任务 XML 失败，或 PowerShell stderr。
- 解析任务 XML 失败。
- 注册失败的原因包括无法获取当前可执行文件路径、无效的开机延迟格式、schtasks stderr。另有注册计划任务异常、移除计划任务失败或异常、无法启动进程。

任务状态要区分 PointsToCurrentExe 和 PointsToLegacyPython。界面可以把旧的脚本任务换成当前 exe。不要把整份 RawXml 贴进诊断。

验证：探针无输出会变成探针输出解析失败。sys.path 优先级异常会给出 local、shared、base。xbot_interpreter.py 第 204 行基底路径索引失败要单独看。pip --version 失败含超时。深度导入失败会列出 cv2、numpy、pandas、pywin32、dateutil 等候选。无应用注入时的裸基础 Python 必须保持未改动。摘要是环境健康验证全部通过，或环境健康验证发现异常。

预热裸引擎与 ModuleNotFoundError（如找不到 dateutil）：
- 影刀运行时会预热裸基础 python.exe 运行 xbot_interpreter.py（启动期 sys.prefix == sys.base_prefix），并在 _insert_sys_path() 中仅调用 sys.path.insert() 而不执行 site.addsitedir()，导致应用 venv 下的 zzz_shadowbot_shared.pth 不会被执行。
- 旧版 V1_1 全局挂钩遇到裸基础 Python 会直接 return，造成共享池对预热引擎完全不可见（而 pip 和旧版 EnvVerifier 走 venv\Scripts\python.exe，会产生假通过）。
- V1_2 全局挂钩通过一次性 _DeferredSharedVenvFinder 在 _insert_sys_path() 注入应用 venv site-packages 后，把 shared_venv 严格插入 local venv 与 base site-packages 之间（保证 local > shared > base，不遮蔽本地冲突保留版本），同时保持普通裸 Python 干净。
- 排查此类问题时：先调用 shadowbot_read_runtime_logs 看真实 Traceback，再调用 env_share_status / env_share_verify 检查挂钩版本与 BareEngineOk；若为旧版或缺失，建议/执行 env_share_install_hook 升级至 V1_2，或核对 github_read_file 与提交 Issue/PR（仅在权限允许且用户确认后）。

版本比较按 PEP 440，不是字符串比较。共享池还原会沿着 METADATA 的 Requires-Dist 补传递依赖，并跳过带 extra 条件的可选依赖（PEP 508 标记）。
""";

    private const string CliSkill = """
---
id: cli-and-windows-runtime
name: 命令行与 Windows 运行时
description: CLI 参数、退出码、单文件宿主、ACL、重解析点和文件锁
scope: general
priority: 40
always_on: false
triggers: --env-share-apply, --install-hook, --uninstall-hook, --verify, --root, --dry-run, --force, --quiet, 退出码, 单文件, ProcessPath, 重解析点, 文件锁, 130
---

# 命令行与 Windows 运行时

命令行解析失败写到 stderr，格式 [ERROR]，除非 --quiet。退出码 1，并且不会打开 GUI。已有参数包括 --env-share-apply、--install-hook、--uninstall-hook、--verify、--root、--dry-run、--force、--no-hook、--no-hardlink、--no-clean-cache。错误的 --root 和未知参数会失败。

退出码与环境共享一致：0 成功，1 失败，2 影刀仍在运行，130 取消。

单文件发布时 Environment.ProcessPath 可能为空，提权和计划任务都会因此失败。不要建议改用一个不存在的安装目录环境变量。

未捕获的界面异常标题是未捕获异常，正文是程序发生未预期的界面异常，异常会被标记为已处理。未观察的任务异常只做 SetObserved，界面上看不到。SystemThemeWatcher.Watch 失败被吞掉。

临时目录清理失败是清理临时缓存异常。清理会跳过重解析点，锁住的 xbot_ 临时目录也会跳过。几乎每个会改状态的按钮都有重入保护：当前任务正在进行中，请稍候。

文件锁、ACL 和重解析点不要混为一谈。拒绝访问多半是 ACL 或 Program Files。删除或复制跳过重解析点，是为了不把 junction 当普通目录钻进去。文件被影刀占用时，应用删除会改名再试，硬链接和池复制则是记下错误并跳过。
""";
}

/// <summary>
/// always_on 始终入选。maxMatched 只限制其余 Skill，不限制 always_on。
/// </summary>
public static class SkillRouter
{
    public static IReadOnlyList<SkillMatch> MatchSkills(
        IReadOnlyList<DiagnosticSkill> allSkills,
        string? scope,
        string? errorText,
        string? recentLogs,
        int maxMatched = 3)
    {
        ArgumentNullException.ThrowIfNull(allSkills);
        if (maxMatched < 0) maxMatched = 0;
        var requested = (scope ?? "").Trim().ToLowerInvariant();
        var haystack = ((errorText ?? "") + "\n" + (recentLogs ?? "")).ToLowerInvariant();
        var always = new List<DiagnosticSkill>();
        var scored = new List<SkillMatch>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var skill in allSkills)
        {
            if (skill is null || string.IsNullOrWhiteSpace(skill.Id)) continue;
            if (!seen.Add(skill.Id)) continue;
            if (skill.AlwaysOn)
            {
                always.Add(skill);
                continue;
            }

            var skillScope = string.IsNullOrWhiteSpace(skill.Scope) ? AiSkillScope.General : skill.Scope.Trim().ToLowerInvariant();
            var keywords = new List<string>();
            foreach (var trigger in skill.Triggers)
            {
                if (string.IsNullOrWhiteSpace(trigger)) continue;
                var needle = trigger.Trim();
                if (haystack.Contains(needle.ToLowerInvariant(), StringComparison.Ordinal)) keywords.Add(needle);
            }

            var scopeBonus = 0;
            var include = false;
            if (requested.Length == 0)
            {
                include = keywords.Count > 0;
            }
            else if (skillScope == requested)
            {
                scopeBonus = 10;
                include = true;
            }
            else if (skillScope == AiSkillScope.General)
            {
                scopeBonus = 3;
                include = true;
            }
            else if (keywords.Count > 0)
            {
                include = true;
            }

            if (!include) continue;
            var score = keywords.Count * 4 + scopeBonus;
            var reason = keywords.Count == 0
                ? "范围匹配 " + skillScope
                : skillScope == requested || requested.Length == 0 || skillScope == AiSkillScope.General
                    ? "范围 " + skillScope + "；关键词：" + string.Join("、", keywords)
                    : "跨范围 " + skillScope + "；关键词：" + string.Join("、", keywords);
            scored.Add(new SkillMatch
            {
                Skill = skill,
                Score = score,
                Reason = reason,
                MatchedKeywords = keywords
            });
        }

        scored.Sort(static (left, right) =>
        {
            var byScore = right.Score.CompareTo(left.Score);
            if (byScore != 0) return byScore;
            var byPriority = right.Skill.Priority.CompareTo(left.Skill.Priority);
            if (byPriority != 0) return byPriority;
            return string.Compare(left.Skill.Id, right.Skill.Id, StringComparison.Ordinal);
        });
        if (scored.Count > maxMatched) scored.RemoveRange(maxMatched, scored.Count - maxMatched);
        always.Sort(static (left, right) =>
        {
            var byPriority = right.Priority.CompareTo(left.Priority);
            return byPriority != 0 ? byPriority : string.Compare(left.Id, right.Id, StringComparison.Ordinal);
        });

        var result = new List<SkillMatch>(always.Count + scored.Count);
        foreach (var skill in always)
        {
            result.Add(new SkillMatch
            {
                Skill = skill,
                Score = 0,
                Reason = "始终启用",
                MatchedKeywords = []
            });
        }

        result.AddRange(scored);
        return result;
    }
}
