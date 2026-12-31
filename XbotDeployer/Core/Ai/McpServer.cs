using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace XbotDeployer.Core.Ai;

public sealed class McpHttpResponse
{
    public int StatusCode { get; init; } = 200;
    public string? ContentType { get; init; } = "application/json; charset=utf-8";
    public string? Body { get; init; }
    public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// XbotDeployer MCP Server — 双纪元实现：
/// - Modern (2026-07-28): 无状态、server/discover、_meta[io.modelcontextprotocol/protocolVersion]、MCP-Protocol-Version 头校验、-32022、resultType=complete、缓存提示、移除 GET/Session
/// - Legacy (2025-11-25 / 2025-06-18 / 2025-03-26 / 2024-11-05): initialize 握手、notifications/initialized、Mcp-Session-Id 兼容
/// 直接复用内置 AI 的 XbotToolRegistry / XbotToolExecutor / AiToolPermissions，功能与权限完全一致。
/// </summary>
public sealed class McpServer
{
    public const string LatestProtocolVersion = "2026-07-28";
    public const string ProtocolVersionMetaKey = "io.modelcontextprotocol/protocolVersion";
    public const string ServerInfoMetaKey = "io.modelcontextprotocol/serverInfo";
    public const string ServerName = "XbotDeployer";
    public const string ServerInstructions = "XbotDeployer MCP 服务：与内置 AI 共享完全相同的工具与权限策略。支持诊断 ShadowBot 环境共享（含预热裸引擎 xbot_interpreter 与 V1_2 挂钩）、读取影刀运行日志、读写配置的 GitHub 仓库及在授权后执行本地修复或提交 Issue/PR。";
    public const int ErrorUnsupportedProtocolVersion = -32022;
    public const int ErrorHeaderMismatch = -32023;

    public static readonly IReadOnlyList<string> SupportedVersions =
    [
        "2026-07-28",
        "2025-11-25",
        "2025-06-18",
        "2025-03-26",
        "2024-11-05"
    ];

    private static readonly JsonSerializerOptions CompactJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly Func<XbotToolContext> _contextFactory;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _inFlight = new(StringComparer.Ordinal);

    public McpServer(Func<XbotToolContext> contextFactory)
    {
        _contextFactory = contextFactory ?? throw new ArgumentNullException(nameof(contextFactory));
    }

    public static string ServerVersion
        => typeof(McpServer).Assembly.GetName().Version?.ToString() ?? "6.4.14";

    public static bool IsSupportedVersion(string? version)
        => !string.IsNullOrWhiteSpace(version) && SupportedVersions.Contains(version.Trim(), StringComparer.Ordinal);

    public static bool IsAllowedOrigin(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin)) return true;
        if (!Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme is not ("http" or "https")) return false;
        return uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase);
    }

    public static bool CheckBearerAuth(string? authorizationHeader, string? configuredToken)
    {
        if (string.IsNullOrEmpty(configuredToken)) return true;
        if (string.IsNullOrWhiteSpace(authorizationHeader)) return false;
        const string prefix = "Bearer ";
        if (!authorizationHeader.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var provided = authorizationHeader[prefix.Length..].Trim();
        var expectedBytes = Encoding.UTF8.GetBytes(configuredToken);
        var providedBytes = Encoding.UTF8.GetBytes(provided);
        return CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
    }

    public async Task<McpHttpResponse> HandleHttpPostAsync(
        string body,
        string? protocolVersionHeader,
        string? originHeader,
        string? authorizationHeader,
        CancellationToken ct = default)
    {
        if (!IsAllowedOrigin(originHeader))
        {
            return new McpHttpResponse
            {
                StatusCode = 403,
                Body = SerializeError(null, -32000, "Forbidden origin: only loopback origins are allowed.")
            };
        }

        var ctx = _contextFactory();
        if (!CheckBearerAuth(authorizationHeader, ctx.AgentSettings.Mcp.AuthToken))
        {
            return new McpHttpResponse
            {
                StatusCode = 401,
                Body = SerializeError(null, -32001, "Unauthorized: valid Bearer token required.")
            };
        }

        var (httpStatus, responseJson, isInit) = await HandleMessageCoreAsync(body, protocolVersionHeader, ctx, ct).ConfigureAwait(false);
        if (httpStatus == 202)
        {
            return new McpHttpResponse { StatusCode = 202, ContentType = null, Body = null };
        }
        var resp = new McpHttpResponse { StatusCode = httpStatus, Body = responseJson };
        if (isInit)
        {
            resp.Headers["Mcp-Session-Id"] = Guid.NewGuid().ToString("N");
        }
        return resp;
    }

    public async Task<string?> HandleJsonRpcAsync(string body, CancellationToken ct = default)
    {
        var ctx = _contextFactory();
        var (status, responseJson, _) = await HandleMessageCoreAsync(body, null, ctx, ct).ConfigureAwait(false);
        return status == 202 ? null : responseJson;
    }

    private async Task<(int HttpStatus, string? ResponseJson, bool IsLegacyInitialize)> HandleMessageCoreAsync(
        string body,
        string? protocolVersionHeader,
        XbotToolContext ctx,
        CancellationToken ct)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            return (400, SerializeError(null, -32700, "Parse error: " + ex.Message), false);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (400, SerializeError(null, -32600, "Invalid Request: root must be a JSON object."), false);
            }

            var hasId = root.TryGetProperty("id", out var idEl) && idEl.ValueKind != JsonValueKind.Undefined;
            string? idRaw = hasId ? idEl.GetRawText() : null;
            var method = root.TryGetProperty("method", out var mEl) && mEl.ValueKind == JsonValueKind.String ? mEl.GetString() : null;
            if (string.IsNullOrEmpty(method))
            {
                return (400, SerializeError(idRaw, -32600, "Invalid Request: missing method."), false);
            }

            var hasParams = root.TryGetProperty("params", out var paramsEl) && paramsEl.ValueKind == JsonValueKind.Object;

            if (!hasId)
            {
                if (method == "notifications/cancelled" && hasParams && paramsEl.TryGetProperty("requestId", out var reqIdEl))
                {
                    if (_inFlight.TryRemove(reqIdEl.GetRawText(), out var cts))
                    {
                        try { cts.Cancel(); } catch { }
                    }
                }
                return (202, null, false);
            }

            string? metaVersion = null;
            if (hasParams && paramsEl.TryGetProperty("_meta", out var metaEl) && metaEl.ValueKind == JsonValueKind.Object)
            {
                if (metaEl.TryGetProperty(ProtocolVersionMetaKey, out var pvEl) && pvEl.ValueKind == JsonValueKind.String)
                {
                    metaVersion = pvEl.GetString();
                }
            }

            if (!string.IsNullOrWhiteSpace(protocolVersionHeader) && !string.IsNullOrWhiteSpace(metaVersion)
                && !string.Equals(protocolVersionHeader.Trim(), metaVersion.Trim(), StringComparison.Ordinal))
            {
                var data = new { header = protocolVersionHeader.Trim(), meta = metaVersion.Trim() };
                return (400, SerializeError(idRaw, ErrorHeaderMismatch, "MCP-Protocol-Version header does not match _meta protocolVersion", data), false);
            }

            var requestedVersion = !string.IsNullOrWhiteSpace(metaVersion) ? metaVersion.Trim()
                : (!string.IsNullOrWhiteSpace(protocolVersionHeader) ? protocolVersionHeader.Trim() : null);

            if (method != "initialize" && requestedVersion is not null && !IsSupportedVersion(requestedVersion))
            {
                var data = new { supported = SupportedVersions, requested = requestedVersion };
                return (400, SerializeError(idRaw, ErrorUnsupportedProtocolVersion, "Unsupported protocol version", data), false);
            }

            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _inFlight[idRaw!] = reqCts;
            try
            {
                return method switch
                {
                    "server/discover" => (200, SerializeResult(idRaw, BuildDiscoverResult()), false),
                    "initialize" => HandleLegacyInitialize(idRaw, hasParams ? paramsEl : default),
                    "ping" => (200, SerializeResult(idRaw, new { resultType = "complete" }), false),
                    "tools/list" => (200, SerializeResult(idRaw, BuildToolsListResult(ctx.AgentSettings)), false),
                    "tools/call" => (200, await HandleToolsCallAsync(idRaw, hasParams ? paramsEl : default, ctx, reqCts.Token).ConfigureAwait(false), false),
                    "resources/list" => (200, SerializeResult(idRaw, BuildResourcesListResult()), false),
                    "resources/read" => (200, await HandleResourcesReadAsync(idRaw, hasParams ? paramsEl : default, ctx, reqCts.Token).ConfigureAwait(false), false),
                    "prompts/list" => (200, SerializeResult(idRaw, BuildPromptsListResult()), false),
                    "prompts/get" => (200, HandlePromptsGet(idRaw, hasParams ? paramsEl : default, ctx), false),
                    _ => (404, SerializeError(idRaw, -32601, $"Method not found: {method}"), false)
                };
            }
            catch (OperationCanceledException) when (reqCts.IsCancellationRequested)
            {
                return (499, SerializeError(idRaw, -32800, "Request cancelled"), false);
            }
            catch (Exception ex)
            {
                return (500, SerializeError(idRaw, -32603, "Internal error: " + ex.Message), false);
            }
            finally
            {
                _inFlight.TryRemove(idRaw!, out _);
            }
        }
    }

    private static object BuildDiscoverResult() => new Dictionary<string, object?>
    {
        ["resultType"] = "complete",
        ["supportedVersions"] = SupportedVersions,
        ["capabilities"] = BuildCapabilities(),
        ["_meta"] = new Dictionary<string, object?>
        {
            [ServerInfoMetaKey] = new { name = ServerName, version = ServerVersion }
        },
        ["instructions"] = ServerInstructions,
        ["ttlMs"] = 60000,
        ["cacheScope"] = "public"
    };

    private static (int, string?, bool) HandleLegacyInitialize(string? idRaw, JsonElement paramsEl)
    {
        var clientVer = paramsEl.ValueKind == JsonValueKind.Object && paramsEl.TryGetProperty("protocolVersion", out var pv) && pv.ValueKind == JsonValueKind.String
            ? pv.GetString()
            : null;
        var negotiated = IsSupportedVersion(clientVer) ? clientVer! : "2025-11-25";
        var result = new
        {
            resultType = "complete",
            protocolVersion = negotiated,
            capabilities = BuildCapabilities(),
            serverInfo = new { name = ServerName, version = ServerVersion },
            instructions = ServerInstructions
        };
        return (200, SerializeResult(idRaw, result), true);
    }

    private static object BuildCapabilities() => new
    {
        tools = new { listChanged = false },
        resources = new { subscribe = false, listChanged = false },
        prompts = new { listChanged = false }
    };

    private static object BuildToolsListResult(AiAgentSettings agent)
    {
        var tools = new List<object>();
        foreach (var t in XbotToolRegistry.All)
        {
            var allowed = agent.EnableTools && XbotToolRegistry.IsPermitted(t.Category, agent.Permissions);
            var suffix = allowed ? "" : $" [当前权限已禁用：{XbotToolRegistry.PermissionLabel(t.Category)}]";
            using var schemaDoc = JsonDocument.Parse(t.InputSchemaJson);
            tools.Add(new
            {
                name = t.Name,
                title = t.Title,
                description = t.Description + suffix,
                inputSchema = schemaDoc.RootElement.Clone(),
                annotations = new
                {
                    readOnlyHint = t.ReadOnlyHint,
                    destructiveHint = t.DestructiveHint,
                    idempotentHint = t.IdempotentHint,
                    openWorldHint = t.OpenWorldHint
                }
            });
        }
        return new { resultType = "complete", tools, ttlMs = 30000, cacheScope = "private" };
    }

    private static async Task<string> HandleToolsCallAsync(string? idRaw, JsonElement paramsEl, XbotToolContext ctx, CancellationToken ct)
    {
        if (paramsEl.ValueKind != JsonValueKind.Object || !paramsEl.TryGetProperty("name", out var nEl) || nEl.ValueKind != JsonValueKind.String)
        {
            return SerializeError(idRaw, -32602, "Invalid params: missing tool name.");
        }
        var toolName = nEl.GetString() ?? "";
        var argsRaw = paramsEl.TryGetProperty("arguments", out var aEl) ? aEl.GetRawText() : "{}";
        if (XbotToolRegistry.Find(toolName) is null)
        {
            return SerializeError(idRaw, -32602, $"Unknown tool: {toolName}");
        }
        var res = await XbotToolExecutor.ExecuteAsync(toolName, argsRaw, ctx, ct).ConfigureAwait(false);
        JsonElement? structured = null;
        if (!string.IsNullOrWhiteSpace(res.StructuredJson))
        {
            try
            {
                using var sd = JsonDocument.Parse(res.StructuredJson);
                if (sd.RootElement.ValueKind == JsonValueKind.Object) structured = sd.RootElement.Clone();
                else structured = JsonSerializer.SerializeToElement(new { value = sd.RootElement.Clone() });
            }
            catch { }
        }
        var payload = new Dictionary<string, object?>
        {
            ["resultType"] = "complete",
            ["content"] = new[] { new { type = "text", text = res.Text } },
            ["isError"] = res.IsError
        };
        if (structured is not null) payload["structuredContent"] = structured.Value;
        return SerializeResult(idRaw, payload);
    }

    private static object BuildResourcesListResult() => new
    {
        resultType = "complete",
        ttlMs = 30000,
        cacheScope = "private",
        resources = new object[]
        {
            new { uri = "xbot://status/overview", name = "环境共享状态总览", mimeType = "application/json" },
            new { uri = "xbot://logs/shadowbot-runtime", name = "影刀运行日志异常摘要", mimeType = "text/plain" },
            new { uri = "xbot://manifest/shared-venv", name = "共享池状态清单摘要", mimeType = "application/json" },
            new { uri = "xbot://skills/index", name = "内置排障 Skills 索引", mimeType = "application/json" },
            new { uri = "xbot://repo/info", name = "项目 GitHub 仓库信息", mimeType = "application/json" }
        }
    };

    private static async Task<string> HandleResourcesReadAsync(string? idRaw, JsonElement paramsEl, XbotToolContext ctx, CancellationToken ct)
    {
        if (paramsEl.ValueKind != JsonValueKind.Object || !paramsEl.TryGetProperty("uri", out var uEl) || uEl.ValueKind != JsonValueKind.String)
        {
            return SerializeError(idRaw, -32602, "Invalid params: missing resource uri.");
        }
        var uri = uEl.GetString() ?? "";
        var (toolName, mime) = uri switch
        {
            "xbot://status/overview" => ("env_share_status", "application/json"),
            "xbot://logs/shadowbot-runtime" => ("shadowbot_read_runtime_logs", "text/plain"),
            "xbot://manifest/shared-venv" => ("env_share_read_manifest", "application/json"),
            "xbot://skills/index" => ("skills_list", "application/json"),
            "xbot://repo/info" => ("github_repo_info", "application/json"),
            _ => ("", "")
        };
        if (toolName.Length == 0)
        {
            return SerializeError(idRaw, -32002, $"Resource not found: {uri}");
        }
        var res = await XbotToolExecutor.ExecuteAsync(toolName, "{}", ctx, ct).ConfigureAwait(false);
        if (res.IsError)
        {
            return SerializeError(idRaw, -32000, res.Text);
        }
        return SerializeResult(idRaw, new
        {
            resultType = "complete",
            contents = new[] { new { uri, mimeType = mime, text = res.Text } }
        });
    }

    private static object BuildPromptsListResult() => new
    {
        resultType = "complete",
        ttlMs = 60000,
        cacheScope = "public",
        prompts = new object[]
        {
            new
            {
                name = "diagnose_env_share",
                title = "排查影刀环境共享故障",
                description = "自动引导 AI 调用运行日志、状态总览与健康验证工具定位问题（如找不到 dateutil、挂钩过旧等）。",
                arguments = new[] { new { name = "error", description = "可选：用户看到的报错关键词", required = false } }
            },
            new
            {
                name = "report_bug_issue",
                title = "整理并提交 GitHub Issue",
                description = "先收集脱敏日志、环境状态与仓库相关文件，生成结构化 Issue 草稿，经权限与确认后提交。",
                arguments = new[] { new { name = "summary", description = "问题简述", required = true } }
            }
        }
    };

    private static string HandlePromptsGet(string? idRaw, JsonElement paramsEl, XbotToolContext ctx)
    {
        if (paramsEl.ValueKind != JsonValueKind.Object || !paramsEl.TryGetProperty("name", out var nEl) || nEl.ValueKind != JsonValueKind.String)
        {
            return SerializeError(idRaw, -32602, "Invalid params: missing prompt name.");
        }
        var name = nEl.GetString() ?? "";
        var args = paramsEl.TryGetProperty("arguments", out var aEl) && aEl.ValueKind == JsonValueKind.Object ? aEl : default;
        string userText;
        if (name == "diagnose_env_share")
        {
            var err = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("error", out var e) ? e.GetString() : "";
            var errPart = string.IsNullOrWhiteSpace(err) ? "" : "（报错：" + err + "）";
            userText = "请排查 XbotDeployer 环境共享问题" + errPart + "：先调用 shadowbot_read_runtime_logs、env_share_status 和 env_share_verify，确认全局挂钩版本与 BareEngineOk，必要时核对 GitHub 仓库 " + ctx.AgentSettings.RepositoryUrl + "。";
        }
        else if (name == "report_bug_issue")
        {
            var sum = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("summary", out var s) ? s.GetString() : "";
            userText = "请针对问题“" + sum + "”收集已脱敏的环境状态与运行日志摘要，检查仓库 " + ctx.AgentSettings.RepositoryUrl + " 是否已有相关 Issue，再起草或（获授权后）调用 github_create_issue 提交。";
        }
        else
        {
            return SerializeError(idRaw, -32602, $"Unknown prompt: {name}");
        }
        return SerializeResult(idRaw, new
        {
            resultType = "complete",
            messages = new[] { new { role = "user", content = new { type = "text", text = userText } } }
        });
    }

    public async Task RunStdioAsync(TextReader input, TextWriter output, CancellationToken ct = default)
    {
        var writeGate = new SemaphoreSlim(1, 1);
        while (!ct.IsCancellationRequested)
        {
            var line = await input.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;
            var resp = await HandleJsonRpcAsync(line, ct).ConfigureAwait(false);
            if (resp is null) continue;
            await writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await output.WriteLineAsync(resp).ConfigureAwait(false);
                await output.FlushAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                writeGate.Release();
            }
        }
    }

    private static string SerializeResult(string? idRaw, object result)
    {
        var idPart = idRaw ?? "null";
        var resultJson = JsonSerializer.Serialize(result, CompactJson);
        return "{\"jsonrpc\":\"2.0\",\"id\":" + idPart + ",\"result\":" + resultJson + "}";
    }

    private static string SerializeError(string? idRaw, int code, string message, object? data = null)
    {
        var idPart = idRaw ?? "null";
        object errObj = data is null ? new { code, message } : new { code, message, data };
        var errJson = JsonSerializer.Serialize(errObj, CompactJson);
        return "{\"jsonrpc\":\"2.0\",\"id\":" + idPart + ",\"error\":" + errJson + "}";
    }
}

/// <summary>
/// Streamable HTTP 宿主（仅绑定 127.0.0.1 回环地址），遵循 MCP 2026-07-28：
/// POST /mcp（支持 200 JSON、202 Notification、400 版本/头校验、401 Auth、403 Origin、404 未知方法）、DELETE /mcp（204）、GET /mcp（405）。
/// </summary>
public sealed class McpHttpHost : IDisposable
{
    private readonly McpServer _server;
    private readonly int _port;
    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public McpHttpHost(McpServer server, int port = AiProtocolDefaults.DefaultMcpPort)
    {
        _server = server ?? throw new ArgumentNullException(nameof(server));
        _port = port is >= 1 and <= 65535 ? port : AiProtocolDefaults.DefaultMcpPort;
    }

    public bool IsRunning => _listener?.IsListening == true;
    public int Port => _port;
    public string EndpointUrl => $"http://127.0.0.1:{_port}/mcp";

    public void Start()
    {
        if (IsRunning) return;
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
        listener.Start();
        _listener = listener;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _loopTask = Task.Run(() => AcceptLoopAsync(listener, token), token);
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        try { _listener?.Close(); } catch { }
        _listener = null;
        try { _cts?.Dispose(); } catch { }
        _cts = null;
        _loopTask = null;
    }

    private async Task AcceptLoopAsync(HttpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                break;
            }
            _ = Task.Run(() => HandleContextAsync(ctx, ct), ct);
        }
    }

    private async Task HandleContextAsync(HttpListenerContext httpCtx, CancellationToken ct)
    {
        var req = httpCtx.Request;
        var resp = httpCtx.Response;
        try
        {
            var path = req.Url?.AbsolutePath.TrimEnd('/') ?? "";
            if (!string.Equals(path, "/mcp", StringComparison.OrdinalIgnoreCase))
            {
                resp.StatusCode = 404;
                return;
            }

            if (!McpServer.IsAllowedOrigin(req.Headers["Origin"]))
            {
                resp.StatusCode = 403;
                await WriteBodyAsync(resp, "application/json; charset=utf-8", "{\"jsonrpc\":\"2.0\",\"id\":null,\"error\":{\"code\":-32000,\"message\":\"Forbidden origin\"}}").ConfigureAwait(false);
                return;
            }

            if (string.Equals(req.HttpMethod, "DELETE", StringComparison.OrdinalIgnoreCase))
            {
                resp.StatusCode = 204;
                return;
            }
            if (!string.Equals(req.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
            {
                resp.StatusCode = 405;
                resp.Headers["Allow"] = "POST, DELETE";
                return;
            }

            string body;
            using (var sr = new StreamReader(req.InputStream, Encoding.UTF8))
            {
                body = await sr.ReadToEndAsync(ct).ConfigureAwait(false);
            }
            var result = await _server.HandleHttpPostAsync(
                body,
                req.Headers["MCP-Protocol-Version"],
                req.Headers["Origin"],
                req.Headers["Authorization"],
                ct).ConfigureAwait(false);
            resp.StatusCode = result.StatusCode;
            foreach (var kv in result.Headers) resp.Headers[kv.Key] = kv.Value;
            if (result.Body is not null)
            {
                await WriteBodyAsync(resp, result.ContentType ?? "application/json; charset=utf-8", result.Body).ConfigureAwait(false);
            }
        }
        catch
        {
            try { resp.StatusCode = 500; } catch { }
        }
        finally
        {
            try { resp.OutputStream.Close(); } catch { }
        }
    }

    private static async Task WriteBodyAsync(HttpListenerResponse resp, string contentType, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        resp.ContentType = contentType;
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
    }

    public void Dispose() => Stop();
}