using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace XbotDeployer.Core.Ai;

public sealed record GitHubFileChange(string Path, string Content);

public sealed class GitHubApiResult
{
    public bool Success { get; init; }
    public int? HttpStatus { get; init; }
    public string Text { get; init; } = "";
    public string? StructuredJson { get; init; }
    public string? ErrorMessage { get; init; }

    public static GitHubApiResult Ok(string text, string? structuredJson = null, int? status = 200)
        => new() { Success = true, HttpStatus = status, Text = text, StructuredJson = structuredJson };

    public static GitHubApiResult Fail(string message, int? status = null)
        => new() { Success = false, HttpStatus = status, ErrorMessage = message, Text = message };
}

/// <summary>
/// 轻量 GitHub REST API 客户端（零 git.exe 依赖）：支持读取仓库信息/目录/文件/搜索/Issue，以及提 Issue 与 PR。
/// </summary>
public sealed class GitHubRepoClient : IDisposable
{
    private const int MaxFileChars = 24000;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public GitHubRepoClient(HttpMessageHandler? handler = null)
    {
        if (handler is null)
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            _ownsHttp = true;
        }
        else
        {
            _http = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(30) };
            _ownsHttp = false;
        }
    }

    public static bool TryParseRepo(string? rawUrl, out string owner, out string repo, out string error)
    {
        owner = "";
        repo = "";
        error = "";
        var raw = (rawUrl ?? "").Trim();
        if (raw.Length == 0)
        {
            error = "未配置 GitHub 仓库地址。";
            return false;
        }
        if (raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
            {
                error = "GitHub 仓库地址不是合法 URL。";
                return false;
            }
            if (!string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(uri.Host, "www.github.com", StringComparison.OrdinalIgnoreCase))
            {
                error = $"当前仅支持 github.com 仓库地址，收到主机: {uri.Host}";
                return false;
            }
            var parts = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                error = "仓库 URL 必须包含 owner/repo。";
                return false;
            }
            owner = parts[0];
            repo = parts[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? parts[1][..^4] : parts[1];
        }
        else
        {
            var parts = raw.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2)
            {
                error = "仓库地址格式应为 https://github.com/owner/repo 或 owner/repo。";
                return false;
            }
            owner = parts[0];
            repo = parts[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? parts[1][..^4] : parts[1];
        }
        if (!IsSafeSegment(owner) || !IsSafeSegment(repo))
        {
            error = "仓库 owner/repo 含有非法字符。";
            return false;
        }
        return true;
    }

    public static bool TryValidateRepoPath(string? rawPath, out string normalized)
    {
        normalized = "";
        var p = (rawPath ?? "").Trim().Replace('\\', '/').Trim('/');
        if (p.Length == 0) return true;
        if (p.Contains('\0') || p.Contains(':', StringComparison.Ordinal) || p.StartsWith('/')) return false;
        var segs = p.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var s in segs)
        {
            if (s is "." or "..") return false;
        }
        normalized = string.Join('/', segs);
        return true;
    }

    public async Task<GitHubApiResult> GetRepoInfoAsync(string repoUrl, string? token, CancellationToken ct = default)
    {
        if (!TryParseRepo(repoUrl, out var owner, out var repo, out var err)) return GitHubApiResult.Fail(err);
        var (ok, status, body, reqErr) = await SendAsync(HttpMethod.Get, $"/repos/{owner}/{repo}", token, null, ct).ConfigureAwait(false);
        if (!ok) return GitHubApiResult.Fail(reqErr, status);
        using var doc = JsonDocument.Parse(body);
        var r = doc.RootElement;
        var info = new
        {
            full_name = GetStr(r, "full_name"),
            description = GetStr(r, "description"),
            default_branch = GetStr(r, "default_branch"),
            html_url = GetStr(r, "html_url"),
            open_issues_count = GetInt(r, "open_issues_count"),
            stargazers_count = GetInt(r, "stargazers_count"),
            pushed_at = GetStr(r, "pushed_at"),
            @private = r.TryGetProperty("private", out var pr) && pr.ValueKind == JsonValueKind.True
        };
        var json = JsonSerializer.Serialize(info, CommonUtil.JsonWriteOptions);
        return GitHubApiResult.Ok(json, json, status);
    }

    public async Task<GitHubApiResult> ListDirectoryAsync(string repoUrl, string? path, string? gitRef, string? token, CancellationToken ct = default)
    {
        if (!TryParseRepo(repoUrl, out var owner, out var repo, out var err)) return GitHubApiResult.Fail(err);
        if (!TryValidateRepoPath(path, out var norm)) return GitHubApiResult.Fail("非法的仓库相对路径。");
        var apiPath = norm.Length == 0 ? $"/repos/{owner}/{repo}/contents" : $"/repos/{owner}/{repo}/contents/{EncodePath(norm)}";
        if (!string.IsNullOrWhiteSpace(gitRef)) apiPath += "?ref=" + Uri.EscapeDataString(gitRef.Trim());
        var (ok, status, body, reqErr) = await SendAsync(HttpMethod.Get, apiPath, token, null, ct).ConfigureAwait(false);
        if (!ok) return GitHubApiResult.Fail(reqErr, status);
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            var items = doc.RootElement.EnumerateArray().Select(e => new
            {
                name = GetStr(e, "name"),
                path = GetStr(e, "path"),
                type = GetStr(e, "type"),
                size = GetInt(e, "size")
            }).ToList();
            var json = JsonSerializer.Serialize(items, CommonUtil.JsonWriteOptions);
            return GitHubApiResult.Ok(json, json, status);
        }
        return GitHubApiResult.Ok(body, body, status);
    }

    public async Task<GitHubApiResult> ReadFileAsync(string repoUrl, string path, string? gitRef, string? token, CancellationToken ct = default)
    {
        if (!TryParseRepo(repoUrl, out var owner, out var repo, out var err)) return GitHubApiResult.Fail(err);
        if (!TryValidateRepoPath(path, out var norm) || norm.Length == 0) return GitHubApiResult.Fail("请提供合法的仓库文件路径。");
        var apiPath = $"/repos/{owner}/{repo}/contents/{EncodePath(norm)}";
        if (!string.IsNullOrWhiteSpace(gitRef)) apiPath += "?ref=" + Uri.EscapeDataString(gitRef.Trim());
        var (ok, status, body, reqErr) = await SendAsync(HttpMethod.Get, apiPath, token, null, ct).ConfigureAwait(false);
        if (!ok) return GitHubApiResult.Fail(reqErr, status);
        using var doc = JsonDocument.Parse(body);
        var r = doc.RootElement;
        if (GetStr(r, "type") != "file") return GitHubApiResult.Fail($"路径 {norm} 不是文件。");
        var b64 = (GetStr(r, "content") ?? "").Replace("\n", "").Replace("\r", "");
        string text;
        try
        {
            text = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
        }
        catch (FormatException)
        {
            return GitHubApiResult.Fail($"无法解码文件 {norm} 的 Base64 内容（可能文件过大）。");
        }
        var truncated = text.Length > MaxFileChars;
        if (truncated) text = text[..MaxFileChars] + "\n...[已截断]";
        var obj = new { path = norm, sha = GetStr(r, "sha"), size = GetInt(r, "size"), truncated, content = text };
        return GitHubApiResult.Ok(text, JsonSerializer.Serialize(obj, CommonUtil.JsonWriteOptions), status);
    }

    public async Task<GitHubApiResult> SearchCodeAsync(string repoUrl, string query, string? token, CancellationToken ct = default)
    {
        if (!TryParseRepo(repoUrl, out var owner, out var repo, out var err)) return GitHubApiResult.Fail(err);
        var q = (query ?? "").Trim();
        if (q.Length == 0) return GitHubApiResult.Fail("搜索关键词不能为空。");
        var fullQ = Uri.EscapeDataString($"{q} repo:{owner}/{repo}");
        var (ok, status, body, reqErr) = await SendAsync(HttpMethod.Get, $"/search/code?q={fullQ}&per_page=15", token, null, ct).ConfigureAwait(false);
        if (!ok)
        {
            var hint = status is 401 or 403 ? "（提示：GitHub 代码搜索通常需要配置 GitHub Token）" : "";
            return GitHubApiResult.Fail(reqErr + hint, status);
        }
        using var doc = JsonDocument.Parse(body);
        var items = doc.RootElement.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array
            ? arr.EnumerateArray().Select(e => new { name = GetStr(e, "name"), path = GetStr(e, "path"), html_url = GetStr(e, "html_url") }).ToList()
            : [];
        var json = JsonSerializer.Serialize(items, CommonUtil.JsonWriteOptions);
        return GitHubApiResult.Ok(json, json, status);
    }

    public async Task<GitHubApiResult> ListIssuesAsync(string repoUrl, string? state, int limit, string? token, CancellationToken ct = default)
    {
        if (!TryParseRepo(repoUrl, out var owner, out var repo, out var err)) return GitHubApiResult.Fail(err);
        var st = (state ?? "open").Trim().ToLowerInvariant();
        if (st is not ("open" or "closed" or "all")) st = "open";
        var per = Math.Clamp(limit <= 0 ? 15 : limit, 1, 50);
        var (ok, status, body, reqErr) = await SendAsync(HttpMethod.Get, $"/repos/{owner}/{repo}/issues?state={st}&per_page={per}", token, null, ct).ConfigureAwait(false);
        if (!ok) return GitHubApiResult.Fail(reqErr, status);
        using var doc = JsonDocument.Parse(body);
        var items = doc.RootElement.EnumerateArray().Select(e => new
        {
            number = GetInt(e, "number"),
            title = GetStr(e, "title"),
            state = GetStr(e, "state"),
            is_pr = e.TryGetProperty("pull_request", out _),
            html_url = GetStr(e, "html_url"),
            updated_at = GetStr(e, "updated_at")
        }).ToList();
        var json = JsonSerializer.Serialize(items, CommonUtil.JsonWriteOptions);
        return GitHubApiResult.Ok(json, json, status);
    }

    public async Task<GitHubApiResult> GetIssueAsync(string repoUrl, int number, string? token, CancellationToken ct = default)
    {
        if (!TryParseRepo(repoUrl, out var owner, out var repo, out var err)) return GitHubApiResult.Fail(err);
        if (number <= 0) return GitHubApiResult.Fail("Issue 编号必须为正整数。");
        var (ok, status, body, reqErr) = await SendAsync(HttpMethod.Get, $"/repos/{owner}/{repo}/issues/{number}", token, null, ct).ConfigureAwait(false);
        if (!ok) return GitHubApiResult.Fail(reqErr, status);
        using var doc = JsonDocument.Parse(body);
        var e = doc.RootElement;
        var info = new
        {
            number = GetInt(e, "number"),
            title = GetStr(e, "title"),
            state = GetStr(e, "state"),
            is_pr = e.TryGetProperty("pull_request", out _),
            html_url = GetStr(e, "html_url"),
            body = Truncate(GetStr(e, "body") ?? "", 12000),
            updated_at = GetStr(e, "updated_at")
        };
        var json = JsonSerializer.Serialize(info, CommonUtil.JsonWriteOptions);
        return GitHubApiResult.Ok(json, json, status);
    }

    public async Task<GitHubApiResult> CreateIssueAsync(string repoUrl, string title, string body, IReadOnlyList<string>? labels, string? token, CancellationToken ct = default)
    {
        if (!TryParseRepo(repoUrl, out var owner, out var repo, out var err)) return GitHubApiResult.Fail(err);
        if (string.IsNullOrWhiteSpace(token)) return GitHubApiResult.Fail("创建 Issue 需要配置 GitHub Personal Access Token（需具备 issues:write 权限）。");
        if (string.IsNullOrWhiteSpace(title)) return GitHubApiResult.Fail("Issue 标题不能为空。");
        var payload = new Dictionary<string, object?>
        {
            ["title"] = title.Trim(),
            ["body"] = body ?? ""
        };
        if (labels is { Count: > 0 }) payload["labels"] = labels.Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Trim()).ToArray();
        var (ok, status, respBody, reqErr) = await SendAsync(HttpMethod.Post, $"/repos/{owner}/{repo}/issues", token, JsonSerializer.Serialize(payload), ct).ConfigureAwait(false);
        if (!ok) return GitHubApiResult.Fail(reqErr, status);
        using var doc = JsonDocument.Parse(respBody);
        var r = doc.RootElement;
        var info = new { number = GetInt(r, "number"), title = GetStr(r, "title"), html_url = GetStr(r, "html_url") };
        var json = JsonSerializer.Serialize(info, CommonUtil.JsonWriteOptions);
        return GitHubApiResult.Ok($"已创建 Issue #{info.number}: {info.html_url}", json, status);
    }

    public async Task<GitHubApiResult> CreatePullRequestAsync(
        string repoUrl,
        string title,
        string body,
        string branchName,
        IReadOnlyList<GitHubFileChange> files,
        string? baseBranch,
        string? commitMessage,
        string? token,
        CancellationToken ct = default)
    {
        if (!TryParseRepo(repoUrl, out var owner, out var repo, out var err)) return GitHubApiResult.Fail(err);
        if (string.IsNullOrWhiteSpace(token)) return GitHubApiResult.Fail("创建 PR 需要配置 GitHub Personal Access Token（需具备 contents:write 与 pull_requests:write 权限）。");
        if (string.IsNullOrWhiteSpace(title)) return GitHubApiResult.Fail("PR 标题不能为空。");
        var branch = (branchName ?? "").Trim();
        if (branch.Length == 0 || branch.Contains("..", StringComparison.Ordinal) || branch.Any(ch => char.IsWhiteSpace(ch) || ch is ':' or '?' or '*' or '[' or '\\'))
        {
            return GitHubApiResult.Fail("非法的分支名。");
        }
        if (files is null || files.Count == 0) return GitHubApiResult.Fail("创建 PR 至少需要一个文件变更。");
        foreach (var f in files)
        {
            if (!TryValidateRepoPath(f.Path, out var norm) || norm.Length == 0)
                return GitHubApiResult.Fail($"非法的文件路径: {f.Path}");
        }

        // 1. Resolve base branch
        var targetBase = (baseBranch ?? "").Trim();
        if (targetBase.Length == 0)
        {
            var (rOk, rSt, rBody, rErr) = await SendAsync(HttpMethod.Get, $"/repos/{owner}/{repo}", token, null, ct).ConfigureAwait(false);
            if (!rOk) return GitHubApiResult.Fail($"获取仓库默认分支失败: {rErr}", rSt);
            using var rDoc = JsonDocument.Parse(rBody);
            targetBase = GetStr(rDoc.RootElement, "default_branch") ?? "main";
        }

        // 2. Get base branch HEAD SHA
        var (refOk, refSt, refBody, refErr) = await SendAsync(HttpMethod.Get, $"/repos/{owner}/{repo}/git/ref/heads/{Uri.EscapeDataString(targetBase)}", token, null, ct).ConfigureAwait(false);
        if (!refOk) return GitHubApiResult.Fail($"读取基准分支 {targetBase} 失败: {refErr}", refSt);
        string baseSha;
        using (var refDoc = JsonDocument.Parse(refBody))
        {
            baseSha = refDoc.RootElement.TryGetProperty("object", out var obj) ? GetStr(obj, "sha") ?? "" : "";
        }
        if (baseSha.Length == 0) return GitHubApiResult.Fail($"无法获取基准分支 {targetBase} 的 SHA。");

        // 3. Create new branch
        var createRefBody = JsonSerializer.Serialize(new { @ref = $"refs/heads/{branch}", sha = baseSha });
        var (cbOk, cbSt, _, cbErr) = await SendAsync(HttpMethod.Post, $"/repos/{owner}/{repo}/git/refs", token, createRefBody, ct).ConfigureAwait(false);
        if (!cbOk) return GitHubApiResult.Fail($"创建分支 {branch} 失败: {cbErr}", cbSt);

        // 4. Commit each file change to the new branch
        var msg = string.IsNullOrWhiteSpace(commitMessage) ? title.Trim() : commitMessage.Trim();
        foreach (var f in files)
        {
            TryValidateRepoPath(f.Path, out var norm);
            string? existingSha = null;
            var (fOk, _, fBody, _) = await SendAsync(HttpMethod.Get, $"/repos/{owner}/{repo}/contents/{EncodePath(norm)}?ref={Uri.EscapeDataString(branch)}", token, null, ct).ConfigureAwait(false);
            if (fOk)
            {
                try
                {
                    using var fd = JsonDocument.Parse(fBody);
                    existingSha = GetStr(fd.RootElement, "sha");
                }
                catch { }
            }
            var putPayload = new Dictionary<string, object?>
            {
                ["message"] = msg,
                ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(f.Content ?? "")),
                ["branch"] = branch
            };
            if (!string.IsNullOrEmpty(existingSha)) putPayload["sha"] = existingSha;
            var (pOk, pSt, _, pErr) = await SendAsync(HttpMethod.Put, $"/repos/{owner}/{repo}/contents/{EncodePath(norm)}", token, JsonSerializer.Serialize(putPayload), ct).ConfigureAwait(false);
            if (!pOk) return GitHubApiResult.Fail($"提交文件 {norm} 失败: {pErr}", pSt);
        }

        // 5. Open Pull Request
        var prPayload = JsonSerializer.Serialize(new { title = title.Trim(), body = body ?? "", head = branch, @base = targetBase });
        var (prOk, prSt, prBody, prErr) = await SendAsync(HttpMethod.Post, $"/repos/{owner}/{repo}/pulls", token, prPayload, ct).ConfigureAwait(false);
        if (!prOk) return GitHubApiResult.Fail($"创建 PR 失败: {prErr}", prSt);
        using var prDoc = JsonDocument.Parse(prBody);
        var pr = prDoc.RootElement;
        var info = new { number = GetInt(pr, "number"), title = GetStr(pr, "title"), html_url = GetStr(pr, "html_url"), branch, @base = targetBase };
        var json = JsonSerializer.Serialize(info, CommonUtil.JsonWriteOptions);
        return GitHubApiResult.Ok($"已创建 PR #{info.number} ({branch} -> {targetBase}): {info.html_url}", json, prSt);
    }

    private async Task<(bool Ok, int Status, string Body, string Error)> SendAsync(HttpMethod method, string apiPath, string? token, string? jsonBody, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, "https://api.github.com" + apiPath);
        req.Headers.UserAgent.Add(new ProductInfoHeaderValue("XbotDeployer", "6.4"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        req.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        if (!string.IsNullOrWhiteSpace(token))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
        }
        if (jsonBody is not null)
        {
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }
        try
        {
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode) return (true, (int)resp.StatusCode, body, "");
            var msg = ExtractErrorMessage(body);
            return (false, (int)resp.StatusCode, body, $"GitHub API HTTP {(int)resp.StatusCode}: {msg}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, 0, "", $"GitHub 请求异常: {ex.Message}");
        }
    }

    private static string ExtractErrorMessage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                return m.GetString() ?? body;
        }
        catch { }
        return Truncate(body, 240);
    }

    private static bool IsSafeSegment(string s)
        => s.Length > 0 && s != "." && s != ".." && s.All(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.');

    private static string EncodePath(string normPath)
        => string.Join('/', normPath.Split('/').Select(Uri.EscapeDataString));

    private static string? GetStr(JsonElement el, string name)
        => el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static int GetInt(JsonElement el, string name)
        => el.TryGetProperty(name, out var p) && p.TryGetInt32(out var v) ? v : 0;

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...[已截断]";

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}