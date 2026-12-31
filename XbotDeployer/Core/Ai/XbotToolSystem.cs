using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using XbotDeployer.Core.EnvShare;

namespace XbotDeployer.Core.Ai;

public enum XbotToolCategory
{
    ReadLocal,
    ReadGitHub,
    WriteLocal,
    WriteGitHub
}

public sealed class XbotToolDefinition
{
    public required string Name { get; init; }
    public required string Title { get; init; }
    public required string Description { get; init; }
    public required XbotToolCategory Category { get; init; }
    public required string InputSchemaJson { get; init; }
    public bool ReadOnlyHint { get; init; }
    public bool DestructiveHint { get; init; }
    public bool IdempotentHint { get; init; }
    public bool OpenWorldHint { get; init; }
}

public sealed class XbotToolResult
{
    public bool IsError { get; init; }
    public string Text { get; init; } = "";
    public string? StructuredJson { get; init; }

    public static XbotToolResult Ok(string text, string? structuredJson = null)
        => new() { IsError = false, Text = text, StructuredJson = structuredJson };

    public static XbotToolResult Fail(string message)
        => new() { IsError = true, Text = message };
}

public sealed class XbotToolContext
{
    public required AiAgentSettings AgentSettings { get; init; }
    public string? ShadowBotRoot { get; init; }
    public string? InstallDir { get; init; }
    public IReadOnlyList<string> ExplicitSecrets { get; init; } = [];
    public GitHubRepoClient? GitHubClient { get; init; }
    public Func<XbotToolDefinition, string, CancellationToken, Task<bool>>? ConfirmWriteAsync { get; init; }
}

/// <summary>
/// 内置 AI 与 MCP Server 共享的唯一工具注册表、权限策略与执行器。
/// </summary>
public static class XbotToolRegistry
{
    public static readonly IReadOnlyList<XbotToolDefinition> All = BuildAll();

    public static XbotToolDefinition? Find(string name)
        => All.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.Ordinal));

    public static bool IsPermitted(XbotToolCategory category, AiToolPermissions? perms)
    {
        var p = perms ?? new AiToolPermissions();
        return category switch
        {
            XbotToolCategory.ReadLocal => p.AllowReadLocal,
            XbotToolCategory.ReadGitHub => p.AllowReadGitHub,
            XbotToolCategory.WriteLocal => p.AllowLocalWrite,
            XbotToolCategory.WriteGitHub => p.AllowGitHubWrite,
            _ => false
        };
    }

    public static string PermissionLabel(XbotToolCategory category) => category switch
    {
        XbotToolCategory.ReadLocal => "AllowReadLocal（读取本机环境与日志）",
        XbotToolCategory.ReadGitHub => "AllowReadGitHub（读取 GitHub 仓库）",
        XbotToolCategory.WriteLocal => "AllowLocalWrite（本地环境写入/修改）",
        XbotToolCategory.WriteGitHub => "AllowGitHubWrite（GitHub 提 Issue/PR）",
        _ => category.ToString()
    };

    public static IReadOnlyList<XbotToolDefinition> GetPermittedTools(AiToolPermissions? perms)
        => All.Where(t => IsPermitted(t.Category, perms)).ToList();

    private static IReadOnlyList<XbotToolDefinition> BuildAll()
    {
        var list = new List<XbotToolDefinition>
        {
            new()
            {
                Name = "env_share_apply",
                Title = "执行环境共享优化",
                Description = "执行 XbotDeployer 环境共享（安装/更新 V1_2 全局挂钩、去重包入共享池、写 .pth、可选 NTFS 硬链接与缓存清理）。支持 dryRun 演练。",
                Category = XbotToolCategory.WriteLocal,
                DestructiveHint = true,
                InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"dryRun\":{\"type\":\"boolean\",\"description\":\"仅模拟不写盘，默认 true 建议先演练\"},\"appUuidPrefix\":{\"type\":\"string\",\"description\":\"可选，仅处理指定 UUID 前缀应用\"},\"noHook\":{\"type\":\"boolean\"},\"noHardlink\":{\"type\":\"boolean\"},\"noCleanCache\":{\"type\":\"boolean\"}}}"
            },
            new()
            {
                Name = "env_share_install_hook",
                Title = "安装或升级全局挂钩",
                Description = "向影刀基础 Python site-packages 安装/升级 V1_2 延迟激活全局挂钩（解决预热裸引擎 xbot_interpreter.py 找不到共享池模块如 dateutil 的问题）。",
                Category = XbotToolCategory.WriteLocal,
                IdempotentHint = true,
                InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"dryRun\":{\"type\":\"boolean\",\"description\":\"仅检测模拟，默认 false\"}}}"
            },
            new()
            {
                Name = "env_share_read_manifest",
                Title = "读取共享池状态清单",
                Description = "只读读取 shared_venv/state_manifest.json 摘要（共享池包数、应用列表，或指定 appUuidPrefix 的迁移包详情）。",
                Category = XbotToolCategory.ReadLocal,
                ReadOnlyHint = true,
                IdempotentHint = true,
                InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"appUuidPrefix\":{\"type\":\"string\",\"description\":\"可选，查看某应用已迁移包明细\"}}}"
            },
            new()
            {
                Name = "env_share_rollback",
                Title = "回滚环境共享",
                Description = "将指定应用或全部应用从共享池还原到本地 site-packages。必须显式传 appUuidPrefix 或 all=true。",
                Category = XbotToolCategory.WriteLocal,
                DestructiveHint = true,
                InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"appUuidPrefix\":{\"type\":\"string\"},\"all\":{\"type\":\"boolean\"},\"removeHook\":{\"type\":\"boolean\"},\"breakHardlinks\":{\"type\":\"boolean\"}}}"
            },
            new()
            {
                Name = "env_share_status",
                Title = "环境共享状态总览",
                Description = "只读扫描 ShadowBot 环境共享状态：磁盘卷/NTFS、应用数、运行中进程、全局挂钩版本状态、共享池包数、版本冲突、空间占用与计划任务。",
                Category = XbotToolCategory.ReadLocal,
                ReadOnlyHint = true,
                IdempotentHint = true,
                InputSchemaJson = "{\"type\":\"object\",\"properties\":{}}"
            },
            new()
            {
                Name = "env_share_verify",
                Title = "运行环境健康验证",
                Description = "执行 EnvVerifier 验证：裸基础 Python 未污染检查、各应用 venv 探针、sys.path 优先级、xbot_interpreter 预热裸引擎模拟 (BareEngineOk)、pip 与可选深度导入。",
                Category = XbotToolCategory.ReadLocal,
                ReadOnlyHint = true,
                IdempotentHint = true,
                InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"appUuidPrefix\":{\"type\":\"string\"},\"deepImport\":{\"type\":\"boolean\",\"description\":\"是否执行关键依赖（含 dateutil/pandas/numpy/pywin32 等）深度导入测试\"}}}"
            },
            new()
            {
                Name = "github_create_issue",
                Title = "创建 GitHub Issue",
                Description = "在已配置的 XbotDeployer GitHub 仓库上创建新 Issue（需要 AllowGitHubWrite 权限与已配置的 GitHub Token）。",
                Category = XbotToolCategory.WriteGitHub,
                OpenWorldHint = true,
                InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"title\":{\"type\":\"string\"},\"body\":{\"type\":\"string\"},\"labels\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}}},\"required\":[\"title\",\"body\"]}"
            },
            new()
            {
                Name = "github_create_pr",
                Title = "创建 GitHub Pull Request",
                Description = "从默认分支创建新分支、提交文件改动并打开 PR（需要 AllowGitHubWrite 权限与已配置的 GitHub Token）。",
                Category = XbotToolCategory.WriteGitHub,
                DestructiveHint = true,
                OpenWorldHint = true,
                InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"title\":{\"type\":\"string\"},\"body\":{\"type\":\"string\"},\"branchName\":{\"type\":\"string\"},\"baseBranch\":{\"type\":\"string\"},\"commitMessage\":{\"type\":\"string\"},\"files\":{\"type\":\"array\",\"items\":{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"},\"content\":{\"type\":\"string\"}},\"required\":[\"path\",\"content\"]}}},\"required\":[\"title\",\"branchName\",\"files\"]}"
            },
            new()
            {
                Name = "github_get_issue",
                Title = "查看 GitHub Issue/PR 详情",
                Description = "读取已配置 GitHub 仓库中指定编号的 Issue 或 PR 详情。",
                Category = XbotToolCategory.ReadGitHub,
                ReadOnlyHint = true,
                IdempotentHint = true,
                OpenWorldHint = true,
                InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"number\":{\"type\":\"integer\"}},\"required\":[\"number\"]}"
            },
            new()
            {
                Name = "github_list_directory",
                Title = "浏览 GitHub 仓库目录",
                Description = "列出已配置 GitHub 仓库指定相对路径下的文件与子目录。",
                Category = XbotToolCategory.ReadGitHub,
                ReadOnlyHint = true,
                IdempotentHint = true,
                OpenWorldHint = true,
                InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\",\"description\":\"仓库相对路径，空表示根目录\"},\"ref\":{\"type\":\"string\",\"description\":\"可选分支/标签/提交 SHA\"}}}"
            },
            new()
            {
                Name = "github_list_issues",
                Title = "列出 GitHub Issues/PRs",
                Description = "列出已配置 GitHub 仓库上的 Issues 与 Pull Requests。",
                Category = XbotToolCategory.ReadGitHub,
                ReadOnlyHint = true,
                IdempotentHint = true,
                OpenWorldHint = true,
                InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"state\":{\"type\":\"string\",\"enum\":[\"open\",\"closed\",\"all\"]},\"limit\":{\"type\":\"integer\"}}}"
            },
            new()
            {
                Name = "github_read_file",
                Title = "读取 GitHub 仓库文件",
                Description = "只读读取已配置 GitHub 仓库中的指定文本文件（超出长度会截断）。",
                Category = XbotToolCategory.ReadGitHub,
                ReadOnlyHint = true,
                IdempotentHint = true,
                OpenWorldHint = true,
                InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"},\"ref\":{\"type\":\"string\"}},\"required\":[\"path\"]}"
            },
            new()
            {
                Name = "github_repo_info",
                Title = "获取 GitHub 仓库信息",
                Description = "读取已配置项目仓库的基本信息（名称、描述、默认分支、Star、未关闭 Issue 数、最近推送时间）。",
                Category = XbotToolCategory.ReadGitHub,
                ReadOnlyHint = true,
                IdempotentHint = true,
                OpenWorldHint = true,
                InputSchemaJson = "{\"type\":\"object\",\"properties\":{}}"
            },
            new()
            {
                Name = "github_search_code",
                Title = "搜索 GitHub 仓库代码",
                Description = "在已配置 GitHub 仓库内按关键词搜索代码文件。",
                Category = XbotToolCategory.ReadGitHub,
                ReadOnlyHint = true,
                IdempotentHint = true,
                OpenWorldHint = true,
                InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"query\":{\"type\":\"string\"}},\"required\":[\"query\"]}"
            },
            new()
            {
                Name = "shadowbot_read_runtime_logs",
                Title = "读取影刀运行日志摘要",
                Description = "只读扫描 %LOCALAPPDATA%\\ShadowBot\\log 提取最近的 Python Traceback / ModuleNotFoundError / ImportError 与引擎启动记录（已脱敏）。",
                Category = XbotToolCategory.ReadLocal,
                ReadOnlyHint = true,
                IdempotentHint = true,
                InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"keyword\":{\"type\":\"string\",\"description\":\"可选过滤关键词，如 dateutil\"},\"includeEngineLog\":{\"type\":\"boolean\"},\"maxChars\":{\"type\":\"integer\"}}}"
            },
            new()
            {
                Name = "skills_list",
                Title = "列出内置排障 Skills",
                Description = "只读列出当前 XbotDeployer 加载的诊断 Skills（id、名称、范围、触发词）。",
                Category = XbotToolCategory.ReadLocal,
                ReadOnlyHint = true,
                IdempotentHint = true,
                InputSchemaJson = "{\"type\":\"object\",\"properties\":{}}"
            }
        };
        return list.OrderBy(t => t.Name, StringComparer.Ordinal).ToList();
    }
}

public static class XbotToolExecutor
{
    public static async Task<XbotToolResult> ExecuteAsync(
        string toolName,
        string? argumentsJson,
        XbotToolContext ctx,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var def = XbotToolRegistry.Find(toolName);
        if (def is null)
        {
            return XbotToolResult.Fail($"未知工具: {toolName}");
        }

        var agent = ctx.AgentSettings ?? new AiAgentSettings();
        if (!agent.EnableTools)
        {
            return XbotToolResult.Fail($"工具调用已被禁用（请在 AI 设置中开启 EnableTools）。");
        }
        if (!XbotToolRegistry.IsPermitted(def.Category, agent.Permissions))
        {
            return XbotToolResult.Fail($"权限拒绝：工具 {def.Name} 需要开启 {XbotToolRegistry.PermissionLabel(def.Category)}。");
        }

        var argsJson = string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson;
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(argsJson);
        }
        catch (JsonException ex)
        {
            return XbotToolResult.Fail($"参数 JSON 非法: {ex.Message}");
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return XbotToolResult.Fail("工具参数必须是 JSON 对象。");
            }

            if (def.Category is XbotToolCategory.WriteLocal or XbotToolCategory.WriteGitHub && ctx.ConfirmWriteAsync is not null)
            {
                var approved = await ctx.ConfirmWriteAsync(def, argsJson, ct).ConfigureAwait(false);
                if (!approved)
                {
                    return XbotToolResult.Fail($"用户拒绝执行写操作工具: {def.Name}");
                }
            }

            var secrets = CollectSecrets(ctx);
            try
            {
                var result = await DispatchAsync(def.Name, doc.RootElement, ctx, secrets, ct).ConfigureAwait(false);
                return new XbotToolResult
                {
                    IsError = result.IsError,
                    Text = LogSanitizer.Sanitize(result.Text, secrets),
                    StructuredJson = result.StructuredJson is null ? null : LogSanitizer.Sanitize(result.StructuredJson, secrets)
                };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return XbotToolResult.Fail(LogSanitizer.Sanitize($"执行 {def.Name} 异常: {ex.Message}", secrets));
            }
        }
    }

    private static async Task<XbotToolResult> DispatchAsync(string name, JsonElement args, XbotToolContext ctx, List<string> secrets, CancellationToken ct)
    {
        var root = string.IsNullOrWhiteSpace(ctx.ShadowBotRoot) ? null : ctx.ShadowBotRoot;
        var inst = string.IsNullOrWhiteSpace(ctx.InstallDir) ? null : ctx.InstallDir;
        var repoUrl = ctx.AgentSettings.RepositoryUrl;
        var ghToken = ctx.AgentSettings.GitHubToken;

        switch (name)
        {
            case "env_share_status":
            {
                var scan = await SharedPoolEngine.ScanAsync(root, inst, ct: ct).ConfigureAwait(false);
                var obj = new
                {
                    root_dir = scan.RootDir,
                    volume_fs = scan.Volume.FileSystemName,
                    is_ntfs = scan.IsNtfs,
                    apps_count = scan.Apps.Count,
                    running_processes = scan.RunningProcesses.Select(p => new { p.Pid, p.ExeName }).ToList(),
                    hook = new
                    {
                        expected_marker = EnvShareConstants.GlobalHookMarker,
                        installed = scan.HookStatus.InstalledCount,
                        up_to_date = scan.HookStatus.UpToDateCount,
                        total_targets = scan.HookStatus.TotalTargets,
                        active_tags = scan.HookStatus.ActiveTags
                    },
                    pools = scan.PoolPackageCounts,
                    version_conflicts = scan.VersionConflicts.Sum(k => k.Value.Count),
                    usage_logical_bytes = scan.Usage.LogicalBytes,
                    usage_unique_bytes = scan.Usage.UniqueBytes,
                    hardlinked_files = scan.Usage.HardlinkedFileCount,
                    manifest_apps = scan.ManifestAppCount,
                    stale_manifest_apps = scan.StaleManifestAppCount,
                    scheduled_task = new { scan.TaskStatus.Installed, scan.TaskStatus.Command, scan.TaskStatus.Arguments, scan.TaskStatus.PointsToCurrentExe }
                };
                var json = JsonSerializer.Serialize(obj, CommonUtil.JsonWriteOptions);
                return XbotToolResult.Ok(json, json);
            }
            case "env_share_verify":
            {
                var prefix = GetString(args, "appUuidPrefix");
                var deep = GetBool(args, "deepImport", false);
                var report = await EnvVerifier.VerifyAsync(root, inst, prefix, deep, ct: ct).ConfigureAwait(false);
                var obj = new
                {
                    all_passed = report.AllPassed,
                    expected_hook_marker = EnvShareConstants.GlobalHookMarker,
                    hook_installed = report.HookStatus.InstalledCount,
                    hook_up_to_date = report.HookStatus.UpToDateCount,
                    hook_total = report.HookStatus.TotalTargets,
                    bare_checks = report.BareChecks.Select(b => new { b.PyTag, b.Untouched, b.Error }).ToList(),
                    apps = report.Apps.Select(a => new
                    {
                        a.AppUuid, a.AppName, a.VenvName, a.PyVersion, a.ShareMode, a.Passed,
                        a.BareEngineOk, a.SysPathOrderOk, a.Xbot204Ok, a.PipOk,
                        a.MissingDependencies, a.Errors, a.Warnings
                    }).ToList()
                };
                var json = JsonSerializer.Serialize(obj, CommonUtil.JsonWriteOptions);
                return XbotToolResult.Ok(json, json);
            }
            case "env_share_read_manifest":
            {
                var resolved = EnvSharePaths.ResolveRootDir(root);
                var manifest = SharedPoolEngine.LoadManifest(resolved);
                var prefix = GetString(args, "appUuidPrefix");
                if (!string.IsNullOrWhiteSpace(prefix))
                {
                    var matches = manifest.Apps.Values
                        .Where(a => a.AppUuid.StartsWith(prefix.Trim(), StringComparison.OrdinalIgnoreCase))
                        .Select(a => new
                        {
                            a.AppUuid, a.AppName, a.VenvName, a.PyTag,
                            migrated_count = a.MigratedPackages?.Count ?? 0,
                            migrated = (a.MigratedPackages ?? []).Select(p => $"{p.Name}@{p.Version}").ToList()
                        }).ToList();
                    var j = JsonSerializer.Serialize(matches, CommonUtil.JsonWriteOptions);
                    return XbotToolResult.Ok(j, j);
                }
                var summary = new
                {
                    schema_version = manifest.SchemaVersion,
                    updated_at = manifest.UpdatedAt,
                    pools = manifest.Pools.ToDictionary(k => k.Key, v => v.Value.Packages?.Count ?? 0),
                    apps_count = manifest.Apps.Count,
                    apps = manifest.Apps.Values.Select(a => new { a.AppUuid, a.AppName, a.PyTag, migrated_count = a.MigratedPackages?.Count ?? 0 }).ToList()
                };
                var json = JsonSerializer.Serialize(summary, CommonUtil.JsonWriteOptions);
                return XbotToolResult.Ok(json, json);
            }
            case "shadowbot_read_runtime_logs":
            {
                var kw = GetString(args, "keyword");
                var includeEngine = GetBool(args, "includeEngineLog", true);
                var maxChars = GetInt(args, "maxChars", ShadowBotLogReader.DefaultMaxChars);
                var summary = ShadowBotLogReader.ReadRecentErrorsSummary(root, kw, includeEngine, maxChars, secrets);
                var text = string.IsNullOrWhiteSpace(summary) ? "未在影刀日志目录中发现匹配的异常或引擎记录。" : summary;
                var json = JsonSerializer.Serialize(new { has_matches = !string.IsNullOrWhiteSpace(summary), summary = text });
                return XbotToolResult.Ok(text, json);
            }
            case "skills_list":
            {
                var loaded = DiagnosticSkills.LoadAll();
                var list = loaded.Select(s => new { s.Id, s.Name, s.Scope, s.AlwaysOn, s.Triggers, s.IsCustom }).ToList();
                var json = JsonSerializer.Serialize(list, CommonUtil.JsonWriteOptions);
                return XbotToolResult.Ok(json, json);
            }
            case "env_share_install_hook":
            {
                var dryRun = GetBool(args, "dryRun", false);
                var res = GlobalHookManager.Install(root, inst, dryRun: dryRun);
                var obj = new { res.Success, res.TotalTargets, res.WrittenOrRemoved, res.AlreadyOk, res.PermissionDenied, res.ActiveTags, res.Errors, marker = EnvShareConstants.GlobalHookMarker };
                var json = JsonSerializer.Serialize(obj, CommonUtil.JsonWriteOptions);
                return res.Success ? XbotToolResult.Ok(json, json) : new XbotToolResult { IsError = true, Text = json, StructuredJson = json };
            }
            case "env_share_apply":
            {
                var opts = new EnvShareApplyOptions(
                    RootDir: root,
                    InstallDir: inst,
                    AppUuidPrefix: GetString(args, "appUuidPrefix"),
                    DryRun: GetBool(args, "dryRun", true),
                    NoHook: GetBool(args, "noHook", false),
                    NoHardlink: GetBool(args, "noHardlink", false),
                    NoCleanCache: GetBool(args, "noCleanCache", false));
                var res = await SharedPoolEngine.ApplyAsync(opts, ct: ct).ConfigureAwait(false);
                var json = JsonSerializer.Serialize(new
                {
                    res.ExitCode, res.DryRun, res.SkippedBecauseRunning,
                    res.MigratedPackages, res.PthFilesWritten, res.HardlinkLinkedFiles,
                    res.NetFreedBytes, res.Errors, res.Warnings
                }, CommonUtil.JsonWriteOptions);
                return res.ExitCode == EnvShareExitCodes.Success ? XbotToolResult.Ok(json, json) : new XbotToolResult { IsError = true, Text = json, StructuredJson = json };
            }
            case "env_share_rollback":
            {
                var opts = new RollbackOptions(
                    RootDir: root,
                    InstallDir: inst,
                    AppUuidPrefix: GetString(args, "appUuidPrefix"),
                    All: GetBool(args, "all", false),
                    RemoveHook: GetBool(args, "removeHook", false),
                    BreakHardlinks: GetBool(args, "breakHardlinks", false));
                var res = await SharedPoolEngine.RollbackAsync(opts, ct: ct).ConfigureAwait(false);
                var json = JsonSerializer.Serialize(res, CommonUtil.JsonWriteOptions);
                return res.ExitCode == EnvShareExitCodes.Success ? XbotToolResult.Ok(json, json) : new XbotToolResult { IsError = true, Text = json, StructuredJson = json };
            }
            case "github_repo_info":
                return await WithGitHub(ctx, g => g.GetRepoInfoAsync(repoUrl, ghToken, ct)).ConfigureAwait(false);
            case "github_list_directory":
                return await WithGitHub(ctx, g => g.ListDirectoryAsync(repoUrl, GetString(args, "path"), GetString(args, "ref"), ghToken, ct)).ConfigureAwait(false);
            case "github_read_file":
                return await WithGitHub(ctx, g => g.ReadFileAsync(repoUrl, GetString(args, "path") ?? "", GetString(args, "ref"), ghToken, ct)).ConfigureAwait(false);
            case "github_search_code":
                return await WithGitHub(ctx, g => g.SearchCodeAsync(repoUrl, GetString(args, "query") ?? "", ghToken, ct)).ConfigureAwait(false);
            case "github_list_issues":
                return await WithGitHub(ctx, g => g.ListIssuesAsync(repoUrl, GetString(args, "state"), GetInt(args, "limit", 15), ghToken, ct)).ConfigureAwait(false);
            case "github_get_issue":
                return await WithGitHub(ctx, g => g.GetIssueAsync(repoUrl, GetInt(args, "number", 0), ghToken, ct)).ConfigureAwait(false);
            case "github_create_issue":
            {
                var labels = GetStringArray(args, "labels");
                return await WithGitHub(ctx, g => g.CreateIssueAsync(repoUrl, GetString(args, "title") ?? "", GetString(args, "body") ?? "", labels, ghToken, ct)).ConfigureAwait(false);
            }
            case "github_create_pr":
            {
                var files = new List<GitHubFileChange>();
                if (args.TryGetProperty("files", out var fa) && fa.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in fa.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        files.Add(new GitHubFileChange(GetString(item, "path") ?? "", GetString(item, "content") ?? ""));
                    }
                }
                return await WithGitHub(ctx, g => g.CreatePullRequestAsync(
                    repoUrl,
                    GetString(args, "title") ?? "",
                    GetString(args, "body") ?? "",
                    GetString(args, "branchName") ?? "",
                    files,
                    GetString(args, "baseBranch"),
                    GetString(args, "commitMessage"),
                    ghToken,
                    ct)).ConfigureAwait(false);
            }
            default:
                return XbotToolResult.Fail($"未实现的工具: {name}");
        }
    }

    private static async Task<XbotToolResult> WithGitHub(XbotToolContext ctx, Func<GitHubRepoClient, Task<GitHubApiResult>> action)
    {
        GitHubApiResult res;
        if (ctx.GitHubClient is not null)
        {
            res = await action(ctx.GitHubClient).ConfigureAwait(false);
        }
        else
        {
            using var client = new GitHubRepoClient();
            res = await action(client).ConfigureAwait(false);
        }
        return res.Success
            ? XbotToolResult.Ok(res.Text, res.StructuredJson)
            : new XbotToolResult { IsError = true, Text = res.ErrorMessage ?? res.Text, StructuredJson = res.StructuredJson };
    }

    private static List<string> CollectSecrets(XbotToolContext ctx)
    {
        var list = new List<string>();
        foreach (var s in ctx.ExplicitSecrets) if (!string.IsNullOrEmpty(s)) list.Add(s);
        if (!string.IsNullOrEmpty(ctx.AgentSettings.GitHubToken)) list.Add(ctx.AgentSettings.GitHubToken);
        if (!string.IsNullOrEmpty(ctx.AgentSettings.Mcp.AuthToken)) list.Add(ctx.AgentSettings.Mcp.AuthToken);
        return list;
    }

    private static string? GetString(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool GetBool(JsonElement el, string prop, bool fallback)
    {
        if (!el.TryGetProperty(prop, out var v)) return fallback;
        return v.ValueKind == JsonValueKind.True || (v.ValueKind != JsonValueKind.False && fallback);
    }

    private static int GetInt(JsonElement el, string prop, int fallback)
        => el.TryGetProperty(prop, out var v) && v.TryGetInt32(out var n) ? n : fallback;

    private static List<string> GetStringArray(JsonElement el, string prop)
    {
        var list = new List<string>();
        if (el.TryGetProperty(prop, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s) list.Add(s);
            }
        }
        return list;
    }
}