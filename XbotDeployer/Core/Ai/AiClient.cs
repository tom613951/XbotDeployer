using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace XbotDeployer.Core.Ai;

/// <summary>
/// 四个协议共用的 HTTP 客户端。失败返回 <see cref="AiCompletionResult"/>，用户取消继续抛出。
/// 传入的 <see cref="HttpMessageHandler"/> 由本对象释放。
/// </summary>
public sealed class AiClient : IDisposable
{
    private readonly HttpClient _http;
    private bool _disposed;

    public AiClient(HttpMessageHandler? handler = null)
    {
        handler ??= new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        _http = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public Task<AiCompletionResult> SendAsync(
        AiModelProfile profile,
        IReadOnlyList<AiChatMessage> messages,
        CancellationToken cancellationToken = default)
    {
        return SendCoreAsync(profile, messages, null, null, cancellationToken);
    }

    public Task<AiCompletionResult> SendAsync(
        AiModelProfile profile,
        IReadOnlyList<AiChatMessage> messages,
        IProgress<AiStreamDelta>? progress,
        CancellationToken cancellationToken = default)
    {
        return SendCoreAsync(profile, messages, progress, null, cancellationToken);
    }

    public Task<AiCompletionResult> SendAsync(
        AiModelProfile profile,
        IReadOnlyList<AiChatMessage> messages,
        Func<AiStreamDelta, Task> onDelta,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onDelta);
        return SendCoreAsync(profile, messages, null, onDelta, cancellationToken);
    }

    public Task<AiCompletionResult> TestConnectionAsync(AiModelProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var copy = profile.Clone();
        NormalizeProbeMaxOutputTokens(copy);
        IReadOnlyList<AiChatMessage> messages = [new AiChatMessage(AiChatRole.User, "ping")];
        return SendCoreAsync(copy, messages, null, null, cancellationToken);
    }

    public async Task<AiCompletionResult> SendWithToolsAsync(
        AiModelProfile profile,
        IReadOnlyList<AiChatMessage> initialMessages,
        XbotToolContext toolContext,
        IProgress<string>? onToolStatus = null,
        IProgress<AiStreamDelta>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(initialMessages);
        ArgumentNullException.ThrowIfNull(toolContext);

        var agent = toolContext.AgentSettings ?? new AiAgentSettings();
        if (!agent.EnableTools)
        {
            return await SendAsync(profile, initialMessages, progress, cancellationToken).ConfigureAwait(false);
        }

        var permittedTools = XbotToolRegistry.GetPermittedTools(agent.Permissions);
        if (permittedTools.Count == 0)
        {
            return await SendAsync(profile, initialMessages, progress, cancellationToken).ConfigureAwait(false);
        }

        var conversation = new List<AiChatMessage>(initialMessages);
        var maxRounds = Math.Clamp(agent.Permissions?.MaxToolRounds ?? 8, 1, 20);
        var totalIn = 0;
        var totalOut = 0;
        var totalAll = 0;
        var totalReason = 0;
        var anyUsage = false;
        var allReasoning = new StringBuilder();

        for (var round = 1; round <= maxRounds; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await SendToolTurnAsync(profile, conversation, permittedTools, cancellationToken).ConfigureAwait(false);
            if (result.Usage is not null)
            {
                anyUsage = true;
                totalIn += result.Usage.InputTokens ?? 0;
                totalOut += result.Usage.OutputTokens ?? 0;
                totalAll += result.Usage.TotalTokens ?? 0;
                totalReason += result.Usage.ReasoningTokens ?? 0;
            }
            if (!string.IsNullOrEmpty(result.Reasoning))
            {
                if (allReasoning.Length > 0) allReasoning.Append("\n\n");
                allReasoning.Append(result.Reasoning);
            }

            if (!result.Success)
            {
                return result;
            }

            if (result.ToolCalls.Count == 0)
            {
                var finalUsage = anyUsage ? new AiUsage
                {
                    InputTokens = totalIn > 0 ? totalIn : null,
                    OutputTokens = totalOut > 0 ? totalOut : null,
                    TotalTokens = totalAll > 0 ? totalAll : (totalIn + totalOut > 0 ? totalIn + totalOut : null),
                    ReasoningTokens = totalReason > 0 ? totalReason : null
                } : result.Usage;
                var finalRes = new AiCompletionResult
                {
                    Success = true,
                    Text = result.Text,
                    Reasoning = allReasoning.ToString(),
                    Refusal = result.Refusal,
                    FinishReason = result.FinishReason,
                    Status = result.Status,
                    Incomplete = result.Incomplete,
                    Usage = finalUsage,
                    HttpStatus = result.HttpStatus
                };
                await ReportAsync(AiProtocolCodec.DeltasFromResult(finalRes), progress, null).ConfigureAwait(false);
                return finalRes;
            }

            conversation.Add(new AiChatMessage
            {
                Role = AiChatRole.Assistant,
                Content = result.Text,
                ToolCalls = result.ToolCalls
            });

            foreach (var call in result.ToolCalls)
            {
                cancellationToken.ThrowIfCancellationRequested();
                onToolStatus?.Report($"[工具 {round}/{maxRounds}] 正在调用 {call.Name}...");
                var execRes = await XbotToolExecutor.ExecuteAsync(call.Name, call.ArgumentsJson, toolContext, cancellationToken).ConfigureAwait(false);
                onToolStatus?.Report($"[工具 {round}/{maxRounds}] {call.Name} -> {(execRes.IsError ? "拒绝/失败" : "完成")}");
                conversation.Add(new AiChatMessage
                {
                    Role = AiChatRole.Tool,
                    ToolCallId = call.Id,
                    ToolName = call.Name,
                    Content = execRes.IsError ? "[ERROR] " + execRes.Text : execRes.Text
                });
            }
        }

        return AiCompletionResult.Fail($"工具调用达到最大轮次上限 ({maxRounds})，未能完成最终回复。");
    }

    private async Task<AiCompletionResult> SendToolTurnAsync(
        AiModelProfile profile,
        IReadOnlyList<AiChatMessage> messages,
        IReadOnlyList<XbotToolDefinition> tools,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var seconds = profile.TimeoutSeconds <= 0 ? AiProtocolDefaults.DefaultTimeoutSeconds : Math.Clamp(profile.TimeoutSeconds, 5, 600);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        var token = timeout.Token;
        try
        {
            var built = AiProtocolCodec.BuildRequest(profile, messages, stream: false, tools: tools);
            using var request = CreateRequest(built);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var err = AiProtocolCodec.ParseErrorResponse(profile.Protocol, status, body);
                return AiCompletionResult.FromError(err);
            }
            return AiProtocolCodec.ParseNonStreamingResponse(profile.Protocol, status, body);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return AiCompletionResult.Fail("请求超时。");
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or HttpRequestException or IOException)
        {
            var secrets = string.IsNullOrEmpty(profile.ApiKey) ? null : new[] { profile.ApiKey };
            return AiCompletionResult.Fail(LogSanitizer.Sanitize(ex.Message, secrets));
        }
    }

    public async Task<AiModelListResult> FetchModelsAsync(AiModelProfile profile, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(profile);
        if (string.IsNullOrWhiteSpace(profile.BaseUrl))
        {
            return AiModelListResult.Fail(profile.Protocol, "", "请先填写接口地址 / Base URL。");
        }

        var sw = Stopwatch.StartNew();
        var seconds = profile.TimeoutSeconds <= 0 ? 30 : Math.Clamp(profile.TimeoutSeconds, 10, 60);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        var token = timeout.Token;

        string currentUrl = "";
        try
        {
            var firstReq = AiProtocolCodec.BuildModelsListRequest(profile);
            currentUrl = firstReq.Url;
            var firstPage = await SendModelsPageAsync(firstReq, token).ConfigureAwait(false);

            // 当标准路径返回 404/405 时，尝试合理的路径回退（如无 /v1 前缀或 Gemini v1/v1beta 切换）
            if (!firstPage.Success && firstPage.HttpStatus is 404 or 405)
            {
                var fallbacks = AiProtocolCodec.GetModelsFallbackUrls(profile.Protocol, profile.BaseUrl);
                foreach (var fallbackUrl in fallbacks)
                {
                    var altReq = new AiBuiltModelsRequest
                    {
                        Url = fallbackUrl,
                        Headers = firstReq.Headers,
                        Protocol = profile.Protocol
                    };
                    var altPage = await SendModelsPageAsync(altReq, token).ConfigureAwait(false);
                    if (altPage.Success)
                    {
                        currentUrl = fallbackUrl;
                        firstPage = altPage;
                        break;
                    }
                }
            }

            if (!firstPage.Success)
            {
                sw.Stop();
                var errMsg = AppendMissingKeyHintIfNeeded(firstPage.ErrorMessage ?? "获取可用模型失败。", firstPage.HttpStatus, profile);
                return AiModelListResult.Fail(profile.Protocol, currentUrl, errMsg, firstPage.HttpStatus, sw.ElapsedMilliseconds, firstPage.Error);
            }

            var merged = new Dictionary<string, AiDiscoveredModel>(StringComparer.OrdinalIgnoreCase);
            void MergePage(IReadOnlyList<AiDiscoveredModel> items)
            {
                foreach (var item in items)
                {
                    if (!merged.TryGetValue(item.Id, out var existing) || AiProtocolCodec.IsRicherModel(item, existing))
                    {
                        merged[item.Id] = item;
                    }
                }
            }

            MergePage(firstPage.Models);
            var cursor = firstPage.NextCursor;
            var seenCursors = new HashSet<string>(StringComparer.Ordinal);
            const int maxPages = 5;
            const int maxModels = 1000;
            var pageCount = 1;
            var truncated = false;

            while (!string.IsNullOrWhiteSpace(cursor))
            {
                if (!seenCursors.Add(cursor)) break;
                if (pageCount >= maxPages || merged.Count >= maxModels)
                {
                    truncated = true;
                    break;
                }

                var nextUrl = AiProtocolCodec.NormalizeModelsUrl(profile.Protocol, currentUrl, cursor);
                var nextReq = new AiBuiltModelsRequest
                {
                    Url = nextUrl,
                    Headers = firstReq.Headers,
                    Protocol = profile.Protocol
                };
                var nextPage = await SendModelsPageAsync(nextReq, token).ConfigureAwait(false);
                if (!nextPage.Success) break;
                MergePage(nextPage.Models);
                cursor = nextPage.NextCursor;
                pageCount++;
            }

            var sorted = new List<AiDiscoveredModel>(merged.Values);
            sorted.Sort(AiProtocolCodec.CompareDiscoveredModels);
            sw.Stop();
            return new AiModelListResult
            {
                Success = true,
                Protocol = profile.Protocol,
                EndpointUrl = currentUrl,
                Models = sorted,
                Truncated = truncated,
                HttpStatus = firstPage.HttpStatus ?? 200,
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            return AiModelListResult.Fail(profile.Protocol, currentUrl, "获取可用模型超时。", null, sw.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or HttpRequestException or IOException)
        {
            sw.Stop();
            var secrets = string.IsNullOrEmpty(profile.ApiKey) ? null : new[] { profile.ApiKey };
            return AiModelListResult.Fail(profile.Protocol, currentUrl, LogSanitizer.Sanitize(ex.Message, secrets), null, sw.ElapsedMilliseconds);
        }
    }

    public async Task<AiModelProbeResult> ProbeModelAsync(AiModelProfile profile, string modelId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(profile);
        var cleanModel = (modelId ?? "").Trim();
        if (cleanModel.Length == 0)
        {
            return new AiModelProbeResult
            {
                ModelId = "",
                Protocol = profile.Protocol,
                Available = false,
                Summary = "模型 ID 为空",
                ErrorMessage = "模型 ID 未填写。"
            };
        }

        var copy = profile.Clone();
        copy.Model = cleanModel;
        NormalizeProbeMaxOutputTokens(copy);
        var baseTimeout = copy.TimeoutSeconds <= 0 ? AiProtocolDefaults.DefaultTimeoutSeconds : copy.TimeoutSeconds;
        copy.TimeoutSeconds = Math.Clamp(baseTimeout, 5, 30);

        var sw = Stopwatch.StartNew();
        IReadOnlyList<AiChatMessage> messages = [new AiChatMessage(AiChatRole.User, "ping")];
        var res = await SendCoreAsync(copy, messages, null, null, cancellationToken).ConfigureAwait(false);
        sw.Stop();

        var secrets = string.IsNullOrEmpty(copy.ApiKey) ? null : new[] { copy.ApiKey };
        if (res.Success)
        {
            var reply = LogSanitizer.Sanitize(CommonUtil.TruncateForDisplay(res.Text.Replace("\r", " ").Replace("\n", " ").Trim(), 48), secrets);
            var summary = string.IsNullOrWhiteSpace(reply)
                ? $"可用 · {sw.ElapsedMilliseconds} ms"
                : $"可用 · {sw.ElapsedMilliseconds} ms · {reply}";
            return new AiModelProbeResult
            {
                ModelId = cleanModel,
                Protocol = copy.Protocol,
                Available = true,
                ElapsedMs = sw.ElapsedMilliseconds,
                HttpStatus = res.HttpStatus ?? 200,
                Summary = summary
            };
        }

        var errMsg = LogSanitizer.Sanitize(CommonUtil.TruncateForDisplay(res.ErrorMessage ?? "探查失败", 200), secrets);
        var hint = BuildProbeFailureHint(copy, res.HttpStatus, errMsg);
        var shortCode = res.HttpStatus.HasValue ? $"HTTP {res.HttpStatus.Value}" : "不可用";
        return new AiModelProbeResult
        {
            ModelId = cleanModel,
            Protocol = copy.Protocol,
            Available = false,
            ElapsedMs = sw.ElapsedMilliseconds,
            HttpStatus = res.HttpStatus,
            Summary = $"{shortCode} · {sw.ElapsedMilliseconds} ms",
            ErrorMessage = errMsg,
            Hint = hint
        };
    }

    public async Task<IReadOnlyList<AiModelProbeResult>> ProbeModelsAsync(
        AiModelProfile profile,
        IReadOnlyList<string> modelIds,
        int maxConcurrency = 3,
        IProgress<AiModelProbeResult>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(modelIds);
        if (modelIds.Count == 0) return [];

        var unique = modelIds
            .Select(m => (m ?? "").Trim())
            .Where(m => m.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (unique.Count == 0) return [];

        var results = new AiModelProbeResult[unique.Count];
        using var gate = new SemaphoreSlim(Math.Clamp(maxConcurrency, 1, 6));
        var tasks = new List<Task>(unique.Count);
        for (var i = 0; i < unique.Count; i++)
        {
            var idx = i;
            var modelId = unique[idx];
            tasks.Add(Task.Run(async () =>
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var r = await ProbeModelAsync(profile, modelId, cancellationToken).ConfigureAwait(false);
                    results[idx] = r;
                    progress?.Report(r);
                }
                finally
                {
                    gate.Release();
                }
            }, cancellationToken));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return results;
    }

    public async Task<AiProtocolDetectResult> DetectProtocolAndFetchModelsAsync(
        AiModelProfile profile,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(profile);
        if (string.IsNullOrWhiteSpace(profile.BaseUrl))
        {
            return new AiProtocolDetectResult
            {
                Success = false,
                Summary = "请先填写接口地址 / Base URL。"
            };
        }

        var attempts = new List<AiProtocolDetectAttempt>();
        static AiProtocolDetectAttempt ToAttempt(AiModelListResult r) => new()
        {
            Protocol = r.Protocol,
            EndpointUrl = r.EndpointUrl,
            Success = r.Success,
            HttpStatus = r.HttpStatus,
            ModelCount = r.Models.Count,
            ElapsedMs = r.ElapsedMs,
            ErrorMessage = r.ErrorMessage
        };

        // 先尝试当前选中协议，若已成功且拿到模型则直接返回，避免多余探测请求
        var primaryCopy = profile.Clone();
        primaryCopy.TimeoutSeconds = Math.Clamp(primaryCopy.TimeoutSeconds <= 0 ? 15 : primaryCopy.TimeoutSeconds, 8, 20);
        var primaryResult = await FetchModelsAsync(primaryCopy, cancellationToken).ConfigureAwait(false);
        attempts.Add(ToAttempt(primaryResult));
        if (primaryResult.Success && primaryResult.Models.Count > 0)
        {
            return new AiProtocolDetectResult
            {
                Success = true,
                DetectedProtocol = primaryResult.Protocol,
                ListResult = primaryResult,
                Attempts = attempts,
                Summary = $"当前协议已匹配，获取到 {primaryResult.Models.Count} 个模型（{primaryResult.ElapsedMs} ms）。"
            };
        }

        // 并行探测其余不同家族的协议（OpenAI Chat/Responses 共用 /v1/models，不重复请求）
        var remaining = new List<AiApiProtocol>();
        var isOpenAiPrimary = profile.Protocol is AiApiProtocol.OpenAiChatCompletions or AiApiProtocol.OpenAiResponses;
        if (!isOpenAiPrimary) remaining.Add(AiApiProtocol.OpenAiChatCompletions);
        if (profile.Protocol != AiApiProtocol.AnthropicMessages) remaining.Add(AiApiProtocol.AnthropicMessages);
        if (profile.Protocol != AiApiProtocol.GeminiApi) remaining.Add(AiApiProtocol.GeminiApi);

        var otherTasks = remaining.Select(proto =>
        {
            var clone = primaryCopy.Clone();
            clone.Protocol = proto;
            return FetchModelsAsync(clone, cancellationToken);
        }).ToArray();

        var otherResults = await Task.WhenAll(otherTasks).ConfigureAwait(false);
        foreach (var r in otherResults) attempts.Add(ToAttempt(r));

        // 优先选择成功且返回模型数最多的协议；若仅返回空列表但 200 也作为次优匹配
        var allResults = new List<AiModelListResult>(1 + otherResults.Length) { primaryResult };
        allResults.AddRange(otherResults);
        var best = allResults
            .Where(r => r.Success)
            .OrderByDescending(r => r.Models.Count > 0)
            .ThenByDescending(r => r.Models.Count)
            .FirstOrDefault();

        if (best is not null)
        {
            var switched = best.Protocol != profile.Protocol;
            var msg = switched
                ? $"探查到兼容协议 {GetProtocolDisplayName(best.Protocol)}，获取到 {best.Models.Count} 个模型（{best.ElapsedMs} ms）。"
                : $"当前协议连通正常，但服务端返回 0 个模型。";
            return new AiProtocolDetectResult
            {
                Success = true,
                DetectedProtocol = best.Protocol,
                ListResult = best,
                Attempts = attempts,
                Summary = msg
            };
        }

        var detailParts = attempts.Select(a => $"{GetProtocolDisplayName(a.Protocol)}: {(a.HttpStatus.HasValue ? "HTTP " + a.HttpStatus.Value : CommonUtil.TruncateForDisplay(a.ErrorMessage ?? "失败", 40))}");
        return new AiProtocolDetectResult
        {
            Success = false,
            Attempts = attempts,
            Summary = "已依次探查 OpenAI / Anthropic / Gemini 模型列表端点均未成功（" + string.Join("；", detailParts) + "）。"
        };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _http.Dispose();
    }

    private async Task<AiModelsPage> SendModelsPageAsync(AiBuiltModelsRequest built, CancellationToken cancellationToken)
    {
        using var request = CreateGetRequest(built);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var status = (int)response.StatusCode;
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return AiProtocolCodec.ParseModelsResponse(built.Protocol, status, body);
    }

    private static HttpRequestMessage CreateGetRequest(AiBuiltModelsRequest built)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, built.Url);
        foreach (var header in built.Headers)
        {
            request.Headers.TryAddWithoutValidation(header.Name, header.Value);
        }
        return request;
    }

    private static string AppendMissingKeyHintIfNeeded(string message, int? httpStatus, AiModelProfile profile)
    {
        if (httpStatus is 401 or 403
            && string.IsNullOrWhiteSpace(profile.ApiKey)
            && !AiProtocolCodec.HasExplicitAuthHeader(profile.CustomHeaders))
        {
            return message + "（当前未填写 API 密钥，若该服务需要鉴权请先填写密钥）";
        }
        return message;
    }

    private static string? BuildProbeFailureHint(AiModelProfile profile, int? httpStatus, string errorMessage)
    {
        if (httpStatus is 401 or 403)
        {
            return string.IsNullOrWhiteSpace(profile.ApiKey) && !AiProtocolCodec.HasExplicitAuthHeader(profile.CustomHeaders)
                ? "未填写 API 密钥，请先填写密钥后再探查"
                : "当前密钥可能无权调用该模型或配额不足";
        }
        if (httpStatus is 404 or 405)
        {
            if (profile.Protocol == AiApiProtocol.OpenAiResponses) return "服务端可能未开放 Responses 接口，可尝试切换为 OpenAI Chat Completions";
            if (profile.Protocol == AiApiProtocol.OpenAiChatCompletions) return "该模型可能仅支持 Responses 接口或名称不匹配";
            return "请检查协议类型或接口路径是否匹配";
        }
        if (httpStatus == 429) return "触发限流或余额不足，请稍后重试";
        if (errorMessage.Contains("超时", StringComparison.Ordinal)) return "探查超时，该模型响应较慢或不可达";
        return null;
    }

    private static string GetProtocolDisplayName(AiApiProtocol protocol) => protocol switch
    {
        AiApiProtocol.OpenAiChatCompletions => "OpenAI Chat Completions",
        AiApiProtocol.OpenAiResponses => "OpenAI Responses",
        AiApiProtocol.AnthropicMessages => "Anthropic Messages",
        AiApiProtocol.GeminiApi => "Gemini API",
        _ => protocol.ToString()
    };

    private async Task<AiCompletionResult> SendCoreAsync(
        AiModelProfile profile,
        IReadOnlyList<AiChatMessage> messages,
        IProgress<AiStreamDelta>? progress,
        Func<AiStreamDelta, Task>? onDelta,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(messages);
        if (string.IsNullOrWhiteSpace(profile.BaseUrl)) return AiCompletionResult.Fail("接口地址未填写。");
        if (string.IsNullOrWhiteSpace(profile.Model)) return AiCompletionResult.Fail("模型 ID 未填写。");

        var seconds = profile.TimeoutSeconds <= 0 ? AiProtocolDefaults.DefaultTimeoutSeconds : Math.Clamp(profile.TimeoutSeconds, 5, 600);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        var token = timeout.Token;
        try
        {
            var built = AiProtocolCodec.BuildRequest(profile, messages, profile.EnableStreaming);
            using var request = CreateRequest(built);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                var err = AiProtocolCodec.ParseErrorResponse(profile.Protocol, status, errorBody);
                var res = AiCompletionResult.FromError(err);
                var enriched = AppendMissingKeyHintIfNeeded(res.ErrorMessage ?? err.ToDisplayString(), status, profile);
                return ReferenceEquals(enriched, res.ErrorMessage) ? res : new AiCompletionResult
                {
                    Success = false,
                    ErrorMessage = enriched,
                    HttpStatus = res.HttpStatus,
                    Retryable = res.Retryable,
                    Error = res.Error
                };
            }

            if (!built.Stream || IsJson(response))
            {
                var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                var parsed = AiProtocolCodec.ParseNonStreamingResponse(profile.Protocol, status, body);
                await ReportAsync(AiProtocolCodec.DeltasFromResult(parsed), progress, onDelta).ConfigureAwait(false);
                return parsed;
            }

            if (IsEventStream(response))
            {
                return await ReadSseAsync(response, profile.Protocol, status, progress, onDelta, token).ConfigureAwait(false);
            }

            var buffered = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            if (LooksLikeSse(buffered))
            {
                return await ParseBufferedSseAsync(buffered, profile.Protocol, status, progress, onDelta).ConfigureAwait(false);
            }

            var fallback = AiProtocolCodec.ParseNonStreamingResponse(profile.Protocol, status, buffered);
            await ReportAsync(AiProtocolCodec.DeltasFromResult(fallback), progress, onDelta).ConfigureAwait(false);
            return fallback;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return AiCompletionResult.Fail("请求超时。");
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or HttpRequestException or IOException)
        {
            var secrets = string.IsNullOrEmpty(profile.ApiKey) ? null : new[] { profile.ApiKey };
            return AiCompletionResult.Fail(LogSanitizer.Sanitize(ex.Message, secrets));
        }
    }

    private static void NormalizeProbeMaxOutputTokens(AiModelProfile copy)
    {
        if (copy.MaxOutputTokens is null or <= 0 or > 32)
        {
            copy.MaxOutputTokens = AiProtocolDefaults.MinResponsesMaxOutputTokens;
        }
        else if (copy.Protocol == AiApiProtocol.OpenAiResponses && copy.MaxOutputTokens < AiProtocolDefaults.MinResponsesMaxOutputTokens)
        {
            copy.MaxOutputTokens = AiProtocolDefaults.MinResponsesMaxOutputTokens;
        }
    }

    private static HttpRequestMessage CreateRequest(AiBuiltRequest built)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, built.Url);
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(built.Body));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Content = content;
        foreach (var header in built.Headers)
        {
            if (header.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) continue;
            if (!request.Headers.TryAddWithoutValidation(header.Name, header.Value))
            {
                content.Headers.TryAddWithoutValidation(header.Name, header.Value);
            }
        }

        return request;
    }

    private static async Task<AiCompletionResult> ReadSseAsync(
        HttpResponseMessage response,
        AiApiProtocol protocol,
        int status,
        IProgress<AiStreamDelta>? progress,
        Func<AiStreamDelta, Task>? onDelta,
        CancellationToken cancellationToken)
    {
        var parser = new SseStreamParser(protocol);
        var deltas = new List<AiStreamDelta>();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: false);
        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null) break;
            var parsed = parser.PushLine(line);
            if (parsed.Count == 0) continue;
            deltas.AddRange(parsed);
            await ReportAsync(parsed, progress, onDelta).ConfigureAwait(false);
        }

        var tail = parser.Flush();
        if (tail.Count > 0)
        {
            deltas.AddRange(tail);
            await ReportAsync(tail, progress, onDelta).ConfigureAwait(false);
        }

        return AiCompletionResult.Accumulate(status, deltas, protocol != AiApiProtocol.GeminiApi);
    }

    private static async Task<AiCompletionResult> ParseBufferedSseAsync(
        string body,
        AiApiProtocol protocol,
        int status,
        IProgress<AiStreamDelta>? progress,
        Func<AiStreamDelta, Task>? onDelta)
    {
        var parser = new SseStreamParser(protocol);
        var deltas = new List<AiStreamDelta>();
        using var reader = new StringReader(body);
        while (true)
        {
            var line = reader.ReadLine();
            if (line is null) break;
            var parsed = parser.PushLine(line);
            if (parsed.Count == 0) continue;
            deltas.AddRange(parsed);
            await ReportAsync(parsed, progress, onDelta).ConfigureAwait(false);
        }

        var tail = parser.Flush();
        if (tail.Count > 0)
        {
            deltas.AddRange(tail);
            await ReportAsync(tail, progress, onDelta).ConfigureAwait(false);
        }

        return AiCompletionResult.Accumulate(status, deltas, protocol != AiApiProtocol.GeminiApi);
    }

    private static async Task ReportAsync(IReadOnlyList<AiStreamDelta> deltas, IProgress<AiStreamDelta>? progress, Func<AiStreamDelta, Task>? onDelta)
    {
        foreach (var delta in deltas)
        {
            progress?.Report(delta);
            if (onDelta is not null) await onDelta(delta).ConfigureAwait(false);
        }
    }

    private static bool IsEventStream(HttpResponseMessage response)
    {
        var media = response.Content.Headers.ContentType?.MediaType;
        return media is not null && media.Contains("event-stream", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsJson(HttpResponseMessage response)
    {
        var media = response.Content.Headers.ContentType?.MediaType;
        return media is not null && media.Contains("json", StringComparison.OrdinalIgnoreCase) && !IsEventStream(response);
    }

    private static bool LooksLikeSse(string body)
    {
        using var reader = new StringReader(body);
        while (true)
        {
            var line = reader.ReadLine();
            if (line is null) return false;
            if (line.Length == 0) continue;
            var trimmed = line.TrimStart();
            return trimmed.StartsWith("data:", StringComparison.Ordinal)
                || trimmed.StartsWith("event:", StringComparison.Ordinal)
                || trimmed.StartsWith(":", StringComparison.Ordinal);
        }
    }
}
