using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace XbotDeployer.Core.Ai;

/// <summary>
/// 纯函数编解码。不访问网络，也不预填厂商地址或模型 ID。
/// Chat 只写 max_completion_tokens；Responses 只写 max_output_tokens（至少 16）；
/// Anthropic 必填 max_tokens。四个协议的请求体都不包含 temperature / top_p / top_k，也不包含 contextWindowTokens。
/// Gemini 的密钥只放请求头，generationConfig 仅在用户明确配置了输出上限时出现。
/// </summary>
public static class AiProtocolCodec
{
    private static readonly JsonWriterOptions BodyWriterOptions = new()
    {
        Indented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string NormalizeEndpointUrl(AiApiProtocol protocol, string? baseUrl, string? model, bool stream)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)) throw new ArgumentException("接口地址未填写。", nameof(baseUrl));
        var trimmed = baseUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("接口地址必须是 http 或 https 绝对 URL。", nameof(baseUrl));
        }

        var path = uri.AbsolutePath;
        if (path.Length > 1 && path[^1] == (char)47) path = path[..^1];
        path = protocol switch
        {
            AiApiProtocol.OpenAiChatCompletions => EnsureOperation(path, "v1", ["chat", "completions"]),
            AiApiProtocol.OpenAiResponses => EnsureOperation(path, "v1", ["responses"]),
            AiApiProtocol.AnthropicMessages => EnsureOperation(path, "v1", ["messages"]),
            AiApiProtocol.GeminiApi => EnsureGeminiPath(path, model, stream),
            _ => throw new ArgumentOutOfRangeException(nameof(protocol))
        };
        var query = protocol == AiApiProtocol.GeminiApi ? AdjustGeminiQuery(uri.Query, stream) : uri.Query;
        return uri.GetLeftPart(UriPartial.Authority) + path + query;
    }

    public static IReadOnlyList<AiHeader> ParseCustomHeaders(string? raw)
    {
        var list = new List<AiHeader>();
        if (string.IsNullOrWhiteSpace(raw)) return list;
        var normalized = raw.Replace("\r\n", "\n").Replace("\r", "\n");
        foreach (var lineRaw in normalized.Split((char)10))
        {
            var line = lineRaw.Trim();
            if (line.Length == 0 || line[0] == (char)35) continue;
            var colon = line.IndexOf((char)58);
            var eq = line.IndexOf((char)61);
            var sep = colon >= 0 && (eq < 0 || colon < eq) ? colon : eq;
            if (sep <= 0) throw new FormatException("无法解析自定义请求头: " + line);
            var name = line[..sep].Trim();
            var value = line[(sep + 1)..].Trim();
            if (!IsHeaderName(name)) throw new FormatException("自定义请求头名称不合法。");
            if (value.Contains((char)13) || value.Contains((char)10)) throw new FormatException("自定义请求头的值不能换行。");
            for (var i = list.Count - 1; i >= 0; i--)
            {
                if (list[i].Name.Equals(name, StringComparison.OrdinalIgnoreCase)) list.RemoveAt(i);
            }

            list.Add(new AiHeader(name, value));
        }

        return list;
    }

    public static AiBuiltRequest BuildRequest(AiModelProfile profile, IReadOnlyList<AiChatMessage> messages, bool stream)
        => BuildRequest(profile, messages, stream, null);

    public static AiBuiltRequest BuildRequest(AiModelProfile profile, IReadOnlyList<AiChatMessage> messages, bool stream, IReadOnlyList<XbotToolDefinition>? tools)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(messages);
        var model = (profile.Model ?? "").Trim();
        if (model.Length == 0) throw new ArgumentException("模型 ID 未填写。", nameof(profile));
        var turns = ReadTurns(messages);
        var custom = ParseCustomHeaders(profile.CustomHeaders);
        var url = NormalizeEndpointUrl(profile.Protocol, profile.BaseUrl, model, stream);
        var body = BuildBody(profile.Protocol, model, turns, profile, stream, tools);
        var headers = BuildHeaders(profile.Protocol, profile.ApiKey, custom);
        return new AiBuiltRequest
        {
            Url = url,
            Body = body,
            Headers = headers,
            Stream = stream,
            Protocol = profile.Protocol
        };
    }

    public static string NormalizeModelsUrl(AiApiProtocol protocol, string? baseUrl, string? pageCursor = null)
    {
        var uri = ParseAbsoluteHttpUri(baseUrl);
        var path = TrimTrailingSlash(uri.AbsolutePath);
        path = protocol switch
        {
            AiApiProtocol.OpenAiChatCompletions or AiApiProtocol.OpenAiResponses => EnsureOpenAiModelsPath(path),
            AiApiProtocol.AnthropicMessages => EnsureAnthropicModelsPath(path),
            AiApiProtocol.GeminiApi => EnsureGeminiModelsPath(path),
            _ => throw new ArgumentOutOfRangeException(nameof(protocol))
        };
        var query = AdjustModelsQuery(protocol, uri.Query, pageCursor);
        return uri.GetLeftPart(UriPartial.Authority) + path + query;
    }

    public static IReadOnlyList<string> GetModelsFallbackUrls(AiApiProtocol protocol, string? baseUrl)
    {
        var uri = ParseAbsoluteHttpUri(baseUrl);
        var primary = NormalizeModelsUrl(protocol, baseUrl);
        var rawPath = TrimTrailingSlash(uri.AbsolutePath);
        var authority = uri.GetLeftPart(UriPartial.Authority);
        var candidates = new List<string>();

        void AddIfDistinct(string candidatePath)
        {
            var full = authority + candidatePath + AdjustModelsQuery(protocol, uri.Query, null);
            if (!full.Equals(primary, StringComparison.OrdinalIgnoreCase)
                && !candidates.Exists(x => x.Equals(full, StringComparison.OrdinalIgnoreCase)))
            {
                candidates.Add(full);
            }
        }

        if (protocol == AiApiProtocol.GeminiApi)
        {
            var baseModelsPath = EnsureGeminiModelsPath(rawPath);
            if (ContainsSegment(baseModelsPath, "v1beta"))
            {
                AddIfDistinct(ReplaceSegment(baseModelsPath, "v1beta", "v1"));
            }
            else if (ContainsSegment(baseModelsPath, "v1"))
            {
                AddIfDistinct(ReplaceSegment(baseModelsPath, "v1", "v1beta"));
            }
        }
        else
        {
            var stripped = StripKnownInferenceSuffix(rawPath);
            if (!EndsWithSegments(stripped, ["models"]))
            {
                AddIfDistinct(JoinPath(stripped, "models"));
            }
        }

        return candidates;
    }

    public static AiBuiltModelsRequest BuildModelsListRequest(AiModelProfile profile, string? pageCursor = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return BuildModelsListRequest(profile.Protocol, profile.BaseUrl, profile.ApiKey, profile.CustomHeaders, pageCursor);
    }

    public static AiBuiltModelsRequest BuildModelsListRequest(
        AiApiProtocol protocol,
        string? baseUrl,
        string? apiKey,
        string? customHeaders,
        string? pageCursor = null)
    {
        var custom = ParseCustomHeaders(customHeaders);
        var url = NormalizeModelsUrl(protocol, baseUrl, pageCursor);
        var headers = BuildHeadersForGet(protocol, apiKey, custom);
        return new AiBuiltModelsRequest
        {
            Url = url,
            Headers = headers,
            Protocol = protocol
        };
    }

    public static AiModelsPage ParseModelsResponse(AiApiProtocol protocol, int httpStatus, string? body)
    {
        if (httpStatus < 200 || httpStatus >= 300)
        {
            var err = ParseErrorResponse(protocol, httpStatus, body);
            return new AiModelsPage
            {
                Success = false,
                HttpStatus = httpStatus,
                ErrorMessage = err.ToDisplayString(),
                Error = err
            };
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            return new AiModelsPage { Success = false, HttpStatus = httpStatus, ErrorMessage = "模型列表响应为空" };
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            JsonElement arrayEl;
            string? nextCursor = null;

            if (root.ValueKind == JsonValueKind.Array)
            {
                arrayEl = root;
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                if (TryErrorElement(root, out var embeddedErr))
                {
                    var err = ErrorFromElement(httpStatus, root, embeddedErr, protocol);
                    return new AiModelsPage { Success = false, HttpStatus = httpStatus, ErrorMessage = err.ToDisplayString(), Error = err };
                }

                if (!TryFindModelsArray(root, protocol, out arrayEl))
                {
                    return new AiModelsPage
                    {
                        Success = false,
                        HttpStatus = httpStatus,
                        ErrorMessage = "响应中未找到模型列表字段（data / models），请确认接口地址与协议是否匹配。"
                    };
                }

                nextCursor = ReadModelsNextCursor(root, protocol);
            }
            else
            {
                return new AiModelsPage { Success = false, HttpStatus = httpStatus, ErrorMessage = "响应格式不是 JSON 对象或数组" };
            }

            var map = new Dictionary<string, AiDiscoveredModel>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in arrayEl.EnumerateArray())
            {
                var parsed = ParseDiscoveredModel(item, protocol);
                if (parsed is null) continue;
                if (!map.TryGetValue(parsed.Id, out var existing) || IsRicherModel(parsed, existing))
                {
                    map[parsed.Id] = parsed;
                }
            }

            var sorted = new List<AiDiscoveredModel>(map.Values);
            sorted.Sort(CompareDiscoveredModels);
            return new AiModelsPage
            {
                Success = true,
                HttpStatus = httpStatus,
                Models = sorted,
                NextCursor = nextCursor
            };
        }
        catch (JsonException)
        {
            return new AiModelsPage
            {
                Success = false,
                HttpStatus = httpStatus,
                ErrorMessage = "响应不是合法 JSON（接口可能未实现模型列表或协议不匹配）"
            };
        }
    }

    public static bool InferIsChatCapable(string id, IReadOnlyList<string>? supportedMethods = null)
    {
        if (supportedMethods is { Count: > 0 })
        {
            var hasChatMethod = false;
            var hasAnyKnownMethod = false;
            foreach (var m in supportedMethods)
            {
                if (string.IsNullOrWhiteSpace(m)) continue;
                if (m.Equals("generateContent", StringComparison.OrdinalIgnoreCase)
                    || m.Equals("streamGenerateContent", StringComparison.OrdinalIgnoreCase)
                    || m.Contains("chat", StringComparison.OrdinalIgnoreCase)
                    || m.Contains("messages", StringComparison.OrdinalIgnoreCase)
                    || m.Contains("responses", StringComparison.OrdinalIgnoreCase)
                    || m.Equals("openai", StringComparison.OrdinalIgnoreCase)
                    || m.Equals("anthropic", StringComparison.OrdinalIgnoreCase)
                    || m.Equals("gemini", StringComparison.OrdinalIgnoreCase))
                {
                    hasChatMethod = true;
                    hasAnyKnownMethod = true;
                }
                else if (m.Contains("embed", StringComparison.OrdinalIgnoreCase)
                    || m.Contains("predict", StringComparison.OrdinalIgnoreCase)
                    || m.Contains("image", StringComparison.OrdinalIgnoreCase)
                    || m.Contains("audio", StringComparison.OrdinalIgnoreCase)
                    || m.Contains("rerank", StringComparison.OrdinalIgnoreCase)
                    || m.Contains("moderation", StringComparison.OrdinalIgnoreCase))
                {
                    hasAnyKnownMethod = true;
                }
            }
            if (hasAnyKnownMethod) return hasChatMethod;
        }

        var lower = (id ?? "").Trim().ToLowerInvariant();
        if (lower.Length == 0) return false;

        // 纯通用任务类型词（零厂商前缀），用于识别向量/语音/绘图/审核等非文本对话模型
        string[] substringNonChat =
        [
            "embed", "rerank", "moderation", "transcrib", "speech",
            "text-to-image", "text-to-video", "image-gen", "video-gen",
            "audio-gen", "inpaint", "upscale", "audio-preview"
        ];
        foreach (var kw in substringNonChat)
        {
            if (lower.Contains(kw, StringComparison.Ordinal)) return false;
        }

        var tokens = lower.Split([(char)45, (char)95, (char)47, (char)46, (char)58, (char)32], StringSplitOptions.RemoveEmptyEntries);
        foreach (var tok in tokens)
        {
            if (tok is "tts" or "stt" or "asr" or "ocr" or "realtime" or "whisper" or "imagen" or "veo")
            {
                return false;
            }
        }

        return true;
    }

    internal static bool HasExplicitAuthHeader(string? customHeaders)
    {
        try
        {
            var parsed = ParseCustomHeaders(customHeaders);
            return HasHeader(parsed, "Authorization")
                || HasHeader(parsed, "x-api-key")
                || HasHeader(parsed, "x-goog-api-key");
        }
        catch
        {
            return false;
        }
    }

    internal static int CompareDiscoveredModels(AiDiscoveredModel a, AiDiscoveredModel b)
    {
        var chatCmp = b.IsChatCapable.CompareTo(a.IsChatCapable);
        if (chatCmp != 0) return chatCmp;
        return StringComparer.OrdinalIgnoreCase.Compare(a.Id, b.Id);
    }

    internal static bool IsRicherModel(AiDiscoveredModel candidate, AiDiscoveredModel existing)
    {
        var scoreA = (string.IsNullOrEmpty(candidate.DisplayName) ? 0 : 1)
            + (string.IsNullOrEmpty(candidate.OwnedBy) ? 0 : 1)
            + (candidate.InputTokenLimit.HasValue ? 1 : 0)
            + (candidate.OutputTokenLimit.HasValue ? 1 : 0)
            + (candidate.SupportedMethods.Count > 0 ? 1 : 0);
        var scoreB = (string.IsNullOrEmpty(existing.DisplayName) ? 0 : 1)
            + (string.IsNullOrEmpty(existing.OwnedBy) ? 0 : 1)
            + (existing.InputTokenLimit.HasValue ? 1 : 0)
            + (existing.OutputTokenLimit.HasValue ? 1 : 0)
            + (existing.SupportedMethods.Count > 0 ? 1 : 0);
        return scoreA > scoreB;
    }

    public static AiCompletionResult ParseNonStreamingResponse(AiApiProtocol protocol, int httpStatus, string? body)
    {
        if (httpStatus < 200 || httpStatus >= 300)
        {
            return AiCompletionResult.FromError(ParseErrorResponse(protocol, httpStatus, body ?? ""));
        }

        if (string.IsNullOrWhiteSpace(body)) return AiCompletionResult.Fail("空响应", httpStatus);
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return AiCompletionResult.Fail("响应不是 JSON 对象", httpStatus);
            return protocol switch
            {
                AiApiProtocol.OpenAiChatCompletions => ParseChatFull(doc.RootElement, httpStatus),
                AiApiProtocol.OpenAiResponses => ParseResponsesFull(doc.RootElement, httpStatus),
                AiApiProtocol.AnthropicMessages => ParseAnthropicFull(doc.RootElement, httpStatus),
                AiApiProtocol.GeminiApi => ParseGeminiFull(doc.RootElement, httpStatus),
                _ => AiCompletionResult.Fail("未知协议", httpStatus)
            };
        }
        catch (JsonException)
        {
            return AiCompletionResult.Fail("响应不是合法 JSON", httpStatus);
        }
    }

    public static IReadOnlyList<AiStreamDelta> ParseSseLine(SseStreamParser parser, string? line)
    {
        ArgumentNullException.ThrowIfNull(parser);
        return parser.PushLine(line);
    }

    public static IReadOnlyList<AiStreamDelta> ParseSseEvent(AiApiProtocol protocol, string? eventName, string? data)
    {
        if (string.IsNullOrWhiteSpace(data)) return [];
        var trimmed = data.Trim();
        if (trimmed == "[DONE]")
        {
            return protocol == AiApiProtocol.OpenAiChatCompletions
                ? [FinishDelta(null, true, false)]
                : [];
        }

        if (trimmed[0] != (char)123 && trimmed[0] != (char)91) return [];
        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return [ErrorDelta("SSE 数据不是 JSON 对象", true)];
            var root = doc.RootElement;
            var type = eventName;
            if (root.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String) type = typeEl.GetString();
            return protocol switch
            {
                AiApiProtocol.OpenAiChatCompletions => ParseChatChunk(root),
                AiApiProtocol.OpenAiResponses => ParseResponsesEvent(type, root),
                AiApiProtocol.AnthropicMessages => ParseAnthropicEvent(type, root),
                AiApiProtocol.GeminiApi => ParseGeminiChunk(root),
                _ => []
            };
        }
        catch (JsonException)
        {
            return [ErrorDelta("SSE 数据不是合法 JSON", true)];
        }
    }

    public static AiProtocolError ParseErrorResponse(AiApiProtocol protocol, int httpStatus, string? body)
    {
        var message = "";
        string? code = null;
        string? type = null;
        string? param = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    var err = root;
                    if (root.TryGetProperty("error", out var errorEl))
                    {
                        if (errorEl.ValueKind == JsonValueKind.Object) err = errorEl;
                        else if (errorEl.ValueKind == JsonValueKind.String) message = errorEl.GetString() ?? "";
                    }

                    if (err.ValueKind == JsonValueKind.Object)
                    {
                        message = ReadString(err, "message") ?? message;
                        type = protocol == AiApiProtocol.GeminiApi ? ReadString(err, "status") : ReadString(err, "type", "status");
                        param = ReadString(err, "param");
                        if (err.TryGetProperty("code", out var codeEl))
                        {
                            code = codeEl.ValueKind == JsonValueKind.String ? codeEl.GetString()
                                : codeEl.ValueKind == JsonValueKind.Number ? codeEl.GetRawText() : null;
                        }
                    }
                }
            }
            catch (JsonException)
            {
                message = CommonUtil.TruncateForDisplay(body, 300);
            }
        }

        if (string.IsNullOrWhiteSpace(message)) message = "HTTP " + httpStatus.ToString(CultureInfo.InvariantCulture);
        message = CommonUtil.TruncateForDisplay(LogSanitizer.Sanitize(message), 400);
        return new AiProtocolError
        {
            HttpStatus = httpStatus,
            Message = message,
            Code = code,
            Type = type,
            Param = param,
            Retryable = IsRetryable(httpStatus, code, type, message)
        };
    }

    public static IReadOnlyList<AiStreamDelta> DeltasFromResult(AiCompletionResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var list = new List<AiStreamDelta>();
        if (result.Reasoning.Length > 0) list.Add(TextLike(AiDeltaKind.Reasoning, result.Reasoning, true));
        if (result.Text.Length > 0) list.Add(TextLike(AiDeltaKind.Text, result.Text, true));
        if (result.Refusal.Length > 0) list.Add(TextLike(AiDeltaKind.Refusal, result.Refusal, true));
        if (result.Usage is not null) list.Add(new AiStreamDelta { Kind = AiDeltaKind.Usage, Usage = result.Usage });
        if (!result.Success) list.Add(ErrorDelta(result.ErrorMessage ?? "请求失败", true));
        else list.Add(FinishDelta(result.FinishReason, true, result.Incomplete));
        return list;
    }
    private static string EnsureOperation(string path, string version, string[] operation)
    {
        if (EndsWithSegments(path, operation)) return path;
        var suffix = string.Join((char)47, operation);
        if (ContainsSegment(path, version)) return JoinPath(path, suffix);
        return JoinPath(path, version + "/" + suffix);
    }

    private static string EnsureGeminiPath(string path, string? model, bool stream)
    {
        var method = stream ? "streamGenerateContent" : "generateContent";
        if (path.EndsWith(":streamGenerateContent", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(":generateContent", StringComparison.OrdinalIgnoreCase))
        {
            var colon = path.LastIndexOf((char)58);
            return string.Concat(path.AsSpan(0, colon), ":", method);
        }

        if (EndsWithSegments(path, ["models"]))
        {
            return EnsureVersionBeforeModels(JoinPath(path, RequireModelId(model) + ":" + method));
        }

        var parts = path.Split((char)47, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && parts[^2].Equals("models", StringComparison.OrdinalIgnoreCase))
        {
            return EnsureVersionBeforeModels(JoinPath(DropLastSegment(path), RequireModelId(model) + ":" + method));
        }

        var operation = "models/" + RequireModelId(model) + ":" + method;
        if (ContainsSegment(path, "v1beta")) return JoinPath(path, operation);
        return JoinPath(path, "v1beta/" + operation);
    }

    private static string EnsureVersionBeforeModels(string path)
    {
        if (ContainsSegment(path, "v1beta")) return path;
        const string marker = "/models/";
        var idx = path.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return JoinPath("/v1beta", path.TrimStart((char)47));
        return string.Concat(path.AsSpan(0, idx), "/v1beta", path.AsSpan(idx));
    }

    private static string AdjustGeminiQuery(string query, bool stream)
    {
        var raw = query.Length > 0 && query[0] == (char)63 ? query[1..] : query;
        var kept = new List<string>();
        if (raw.Length > 0)
        {
            foreach (var part in raw.Split((char)38, StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.StartsWith("alt=", StringComparison.OrdinalIgnoreCase)) continue;
                kept.Add(part);
            }
        }

        if (stream) kept.Add("alt=sse");
        return kept.Count == 0 ? "" : "?" + string.Join((char)38, kept);
    }

    private static string RequireModelId(string? model)
    {
        var value = (model ?? "").Trim();
        if (value.StartsWith("models/", StringComparison.OrdinalIgnoreCase)) value = value["models/".Length..];
        if (value.Length == 0) throw new ArgumentException("模型 ID 未填写。", nameof(model));
        foreach (var ch in value)
        {
            if (ch == (char)47 || ch == (char)92 || ch == (char)58 || ch == (char)63 || ch == (char)35 || char.IsWhiteSpace(ch))
            {
                throw new ArgumentException("模型 ID 含有非法路径字符。", nameof(model));
            }
        }

        return value;
    }

    private static bool ContainsSegment(string path, string segment)
    {
        foreach (var part in path.Split((char)47, StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.Equals(segment, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    private static bool EndsWithSegments(string path, string[] segments)
    {
        var parts = path.Split((char)47, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < segments.Length) return false;
        var start = parts.Length - segments.Length;
        for (var i = 0; i < segments.Length; i++)
        {
            if (!parts[start + i].Equals(segments[i], StringComparison.OrdinalIgnoreCase)) return false;
        }

        return true;
    }

    private static string JoinPath(string path, string suffix)
    {
        suffix = suffix.TrimStart((char)47);
        if (string.IsNullOrEmpty(path) || path == "/") return "/" + suffix;
        return path.TrimEnd((char)47) + "/" + suffix;
    }

    private static string DropLastSegment(string path)
    {
        var idx = path.LastIndexOf((char)47);
        if (idx <= 0) return "/";
        return path[..idx];
    }

    private readonly struct Turn
    {
        public string Role { get; init; }
        public string Text { get; init; }
        public bool Instruction { get; init; }
        public IReadOnlyList<AiToolCall>? ToolCalls { get; init; }
        public string? ToolCallId { get; init; }
        public string? ToolName { get; init; }
    }

    private static List<Turn> ReadTurns(IReadOnlyList<AiChatMessage> messages)
    {
        var list = new List<Turn>();
        foreach (var message in messages)
        {
            if (message is null) continue;
            var text = message.Content ?? "";
            var hasCalls = message.ToolCalls is { Count: > 0 };
            var role = (message.Role ?? "").Trim();
            var isTool = role.Equals(AiChatRole.Tool, StringComparison.OrdinalIgnoreCase);
            if (!hasCalls && !isTool && string.IsNullOrWhiteSpace(text)) continue;
            var instruction = role.Equals(AiChatRole.System, StringComparison.OrdinalIgnoreCase)
                || role.Equals(AiChatRole.Developer, StringComparison.OrdinalIgnoreCase);
            var normalized = instruction
                ? AiChatRole.Developer
                : isTool
                    ? AiChatRole.Tool
                    : role.Equals(AiChatRole.Assistant, StringComparison.OrdinalIgnoreCase) || role.Equals("model", StringComparison.OrdinalIgnoreCase)
                        ? AiChatRole.Assistant
                        : AiChatRole.User;
            list.Add(new Turn
            {
                Role = normalized,
                Text = text,
                Instruction = instruction,
                ToolCalls = message.ToolCalls,
                ToolCallId = message.ToolCallId,
                ToolName = message.ToolName
            });
        }

        if (list.Count == 0) throw new ArgumentException("至少需要一条非空消息。", nameof(messages));
        return list;
    }

    private static string BuildBody(AiApiProtocol protocol, string model, List<Turn> turns, AiModelProfile profile, bool stream, IReadOnlyList<XbotToolDefinition>? tools)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, BodyWriterOptions))
        {
            writer.WriteStartObject();
            switch (protocol)
            {
                case AiApiProtocol.OpenAiChatCompletions:
                    WriteChat(writer, model, turns, profile, stream, tools);
                    break;
                case AiApiProtocol.OpenAiResponses:
                    WriteResponses(writer, model, turns, profile, stream, tools);
                    break;
                case AiApiProtocol.AnthropicMessages:
                    WriteAnthropic(writer, model, turns, profile, stream, tools);
                    break;
                case AiApiProtocol.GeminiApi:
                    WriteGemini(writer, turns, profile, tools);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(protocol));
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void WriteChat(Utf8JsonWriter writer, string model, List<Turn> turns, AiModelProfile profile, bool stream, IReadOnlyList<XbotToolDefinition>? tools)
    {
        writer.WriteString("model", model);
        writer.WritePropertyName("messages");
        writer.WriteStartArray();
        foreach (var turn in turns)
        {
            writer.WriteStartObject();
            if (turn.Role == AiChatRole.Tool)
            {
                writer.WriteString("role", "tool");
                writer.WriteString("tool_call_id", turn.ToolCallId ?? "");
                writer.WriteString("content", turn.Text);
            }
            else if (turn.ToolCalls is { Count: > 0 })
            {
                writer.WriteString("role", "assistant");
                if (string.IsNullOrEmpty(turn.Text)) writer.WriteNull("content");
                else writer.WriteString("content", turn.Text);
                writer.WritePropertyName("tool_calls");
                writer.WriteStartArray();
                foreach (var tc in turn.ToolCalls)
                {
                    writer.WriteStartObject();
                    writer.WriteString("id", tc.Id);
                    writer.WriteString("type", "function");
                    writer.WritePropertyName("function");
                    writer.WriteStartObject();
                    writer.WriteString("name", tc.Name);
                    writer.WriteString("arguments", string.IsNullOrWhiteSpace(tc.ArgumentsJson) ? "{}" : tc.ArgumentsJson);
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }
            else
            {
                writer.WriteString("role", turn.Instruction ? AiChatRole.Developer : turn.Role);
                writer.WriteString("content", turn.Text);
            }
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        if (tools is { Count: > 0 })
        {
            writer.WritePropertyName("tools");
            writer.WriteStartArray();
            foreach (var t in tools)
            {
                writer.WriteStartObject();
                writer.WriteString("type", "function");
                writer.WritePropertyName("function");
                writer.WriteStartObject();
                writer.WriteString("name", t.Name);
                writer.WriteString("description", t.Description);
                writer.WritePropertyName("parameters");
                WriteRawJson(writer, t.InputSchemaJson);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        if (TryMax(profile, out var maxTokens)) writer.WriteNumber("max_completion_tokens", maxTokens);
        writer.WriteBoolean("stream", stream);
        if (stream)
        {
            writer.WritePropertyName("stream_options");
            writer.WriteStartObject();
            writer.WriteBoolean("include_usage", true);
            writer.WriteEndObject();
        }

        writer.WriteBoolean("store", false);
    }

    private static void WriteResponses(Utf8JsonWriter writer, string model, List<Turn> turns, AiModelProfile profile, bool stream, IReadOnlyList<XbotToolDefinition>? tools)
    {
        writer.WriteString("model", model);
        var instructions = JoinInstructions(turns);
        if (instructions.Length > 0) writer.WriteString("instructions", instructions);
        writer.WritePropertyName("input");
        writer.WriteStartArray();
        var wroteInput = false;
        foreach (var turn in turns)
        {
            if (turn.Instruction) continue;
            wroteInput = true;
            if (turn.Role == AiChatRole.Tool)
            {
                writer.WriteStartObject();
                writer.WriteString("type", "function_call_output");
                writer.WriteString("call_id", turn.ToolCallId ?? "");
                writer.WriteString("output", turn.Text);
                writer.WriteEndObject();
            }
            else if (turn.ToolCalls is { Count: > 0 })
            {
                if (!string.IsNullOrEmpty(turn.Text)) WriteInputItem(writer, AiChatRole.Assistant, "output_text", turn.Text);
                foreach (var tc in turn.ToolCalls)
                {
                    writer.WriteStartObject();
                    writer.WriteString("type", "function_call");
                    writer.WriteString("call_id", tc.Id);
                    writer.WriteString("name", tc.Name);
                    writer.WriteString("arguments", string.IsNullOrWhiteSpace(tc.ArgumentsJson) ? "{}" : tc.ArgumentsJson);
                    writer.WriteEndObject();
                }
            }
            else
            {
                var partType = turn.Role == AiChatRole.Assistant ? "output_text" : "input_text";
                WriteInputItem(writer, turn.Role, partType, turn.Text);
            }
        }

        if (!wroteInput) WriteInputItem(writer, AiChatRole.User, "input_text", instructions);
        writer.WriteEndArray();
        if (tools is { Count: > 0 })
        {
            writer.WritePropertyName("tools");
            writer.WriteStartArray();
            foreach (var t in tools)
            {
                writer.WriteStartObject();
                writer.WriteString("type", "function");
                writer.WriteString("name", t.Name);
                writer.WriteString("description", t.Description);
                writer.WritePropertyName("parameters");
                WriteRawJson(writer, t.InputSchemaJson);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        if (TryMax(profile, out var maxTokens))
        {
            writer.WriteNumber("max_output_tokens", Math.Max(AiProtocolDefaults.MinResponsesMaxOutputTokens, maxTokens));
        }

        writer.WriteBoolean("store", false);
        writer.WriteBoolean("stream", stream);
    }

    private static void WriteInputItem(Utf8JsonWriter writer, string role, string partType, string text)
    {
        writer.WriteStartObject();
        writer.WriteString("role", role);
        writer.WritePropertyName("content");
        writer.WriteStartArray();
        writer.WriteStartObject();
        writer.WriteString("type", partType);
        writer.WriteString("text", text);
        writer.WriteEndObject();
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteAnthropic(Utf8JsonWriter writer, string model, List<Turn> turns, AiModelProfile profile, bool stream, IReadOnlyList<XbotToolDefinition>? tools)
    {
        writer.WriteString("model", model);
        var maxTokens = TryMax(profile, out var configured) ? configured : AiProtocolDefaults.DefaultAnthropicMaxTokens;
        writer.WriteNumber("max_tokens", maxTokens);
        var instructions = JoinInstructions(turns);
        if (instructions.Length > 0)
        {
            writer.WritePropertyName("system");
            writer.WriteStartArray();
            writer.WriteStartObject();
            writer.WriteString("type", "text");
            writer.WriteString("text", instructions);
            writer.WriteEndObject();
            writer.WriteEndArray();
        }

        writer.WritePropertyName("messages");
        writer.WriteStartArray();
        var count = 0;
        for (var i = 0; i < turns.Count; i++)
        {
            var turn = turns[i];
            if (turn.Instruction) continue;
            count++;
            if (turn.Role == AiChatRole.Tool)
            {
                // Group consecutive tool results into one Anthropic user message.
                writer.WriteStartObject();
                writer.WriteString("role", "user");
                writer.WritePropertyName("content");
                writer.WriteStartArray();
                while (true)
                {
                    var cur = turns[i];
                    writer.WriteStartObject();
                    writer.WriteString("type", "tool_result");
                    writer.WriteString("tool_use_id", cur.ToolCallId ?? "");
                    writer.WriteString("content", cur.Text);
                    writer.WriteEndObject();
                    if (i + 1 < turns.Count && turns[i + 1].Role == AiChatRole.Tool) i++;
                    else break;
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            else if (turn.ToolCalls is { Count: > 0 })
            {
                writer.WriteStartObject();
                writer.WriteString("role", "assistant");
                writer.WritePropertyName("content");
                writer.WriteStartArray();
                if (!string.IsNullOrEmpty(turn.Text))
                {
                    writer.WriteStartObject();
                    writer.WriteString("type", "text");
                    writer.WriteString("text", turn.Text);
                    writer.WriteEndObject();
                }
                foreach (var tc in turn.ToolCalls)
                {
                    writer.WriteStartObject();
                    writer.WriteString("type", "tool_use");
                    writer.WriteString("id", tc.Id);
                    writer.WriteString("name", tc.Name);
                    writer.WritePropertyName("input");
                    WriteRawJson(writer, tc.ArgumentsJson);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            else
            {
                writer.WriteStartObject();
                writer.WriteString("role", turn.Role == AiChatRole.Assistant ? "assistant" : "user");
                writer.WriteString("content", turn.Text);
                writer.WriteEndObject();
            }
        }

        writer.WriteEndArray();
        if (count == 0) throw new ArgumentException("Anthropic Messages 至少需要一条 user 或 assistant 消息。");
        if (tools is { Count: > 0 })
        {
            writer.WritePropertyName("tools");
            writer.WriteStartArray();
            foreach (var t in tools)
            {
                writer.WriteStartObject();
                writer.WriteString("name", t.Name);
                writer.WriteString("description", t.Description);
                writer.WritePropertyName("input_schema");
                WriteRawJson(writer, t.InputSchemaJson);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        writer.WriteBoolean("stream", stream);
    }

    private static void WriteGemini(Utf8JsonWriter writer, List<Turn> turns, AiModelProfile profile, IReadOnlyList<XbotToolDefinition>? tools)
    {
        var instructions = JoinInstructions(turns);
        if (instructions.Length > 0)
        {
            writer.WritePropertyName("systemInstruction");
            writer.WriteStartObject();
            writer.WritePropertyName("parts");
            writer.WriteStartArray();
            writer.WriteStartObject();
            writer.WriteString("text", instructions);
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        writer.WritePropertyName("contents");
        writer.WriteStartArray();
        var count = 0;
        for (var i = 0; i < turns.Count; i++)
        {
            var turn = turns[i];
            if (turn.Instruction) continue;
            count++;
            if (turn.Role == AiChatRole.Tool)
            {
                writer.WriteStartObject();
                writer.WriteString("role", "user");
                writer.WritePropertyName("parts");
                writer.WriteStartArray();
                while (true)
                {
                    var cur = turns[i];
                    writer.WriteStartObject();
                    writer.WritePropertyName("functionResponse");
                    writer.WriteStartObject();
                    writer.WriteString("name", cur.ToolName ?? "");
                    writer.WritePropertyName("response");
                    writer.WriteStartObject();
                    writer.WriteString("result", cur.Text);
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                    if (i + 1 < turns.Count && turns[i + 1].Role == AiChatRole.Tool) i++;
                    else break;
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            else if (turn.ToolCalls is { Count: > 0 })
            {
                writer.WriteStartObject();
                writer.WriteString("role", "model");
                writer.WritePropertyName("parts");
                writer.WriteStartArray();
                if (!string.IsNullOrEmpty(turn.Text))
                {
                    writer.WriteStartObject();
                    writer.WriteString("text", turn.Text);
                    writer.WriteEndObject();
                }
                foreach (var tc in turn.ToolCalls)
                {
                    writer.WriteStartObject();
                    writer.WritePropertyName("functionCall");
                    writer.WriteStartObject();
                    writer.WriteString("name", tc.Name);
                    writer.WritePropertyName("args");
                    WriteRawJson(writer, tc.ArgumentsJson);
                    writer.WriteEndObject();
                    if (!string.IsNullOrEmpty(tc.ThoughtSignature)) writer.WriteString("thoughtSignature", tc.ThoughtSignature);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            else
            {
                writer.WriteStartObject();
                writer.WriteString("role", turn.Role == AiChatRole.Assistant ? "model" : "user");
                writer.WritePropertyName("parts");
                writer.WriteStartArray();
                writer.WriteStartObject();
                writer.WriteString("text", turn.Text);
                writer.WriteEndObject();
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
        }

        writer.WriteEndArray();
        if (count == 0) throw new ArgumentException("Gemini 至少需要一条 user 或 assistant 消息。");
        if (tools is { Count: > 0 })
        {
            writer.WritePropertyName("tools");
            writer.WriteStartArray();
            writer.WriteStartObject();
            writer.WritePropertyName("functionDeclarations");
            writer.WriteStartArray();
            foreach (var t in tools)
            {
                writer.WriteStartObject();
                writer.WriteString("name", t.Name);
                writer.WriteString("description", t.Description);
                writer.WritePropertyName("parameters");
                WriteRawJson(writer, t.InputSchemaJson);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndArray();
        }
        if (!TryMax(profile, out var maxTokens)) return;
        writer.WritePropertyName("generationConfig");
        writer.WriteStartObject();
        writer.WriteNumber("maxOutputTokens", maxTokens);
        writer.WriteEndObject();
    }

    private static void WriteRawJson(Utf8JsonWriter writer, string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            writer.WriteStartObject();
            writer.WriteEndObject();
            return;
        }
        try
        {
            using var doc = JsonDocument.Parse(json);
            doc.RootElement.WriteTo(writer);
        }
        catch (JsonException)
        {
            writer.WriteStartObject();
            writer.WriteEndObject();
        }
    }

    private static string JoinInstructions(List<Turn> turns)
    {
        var sb = new StringBuilder();
        foreach (var turn in turns)
        {
            if (!turn.Instruction) continue;
            if (sb.Length > 0) sb.Append((char)10).Append((char)10);
            sb.Append(turn.Text);
        }

        return sb.ToString();
    }

    private static bool TryMax(AiModelProfile profile, out int value)
    {
        if (profile.MaxOutputTokens is int n && n > 0)
        {
            value = n;
            return true;
        }

        value = 0;
        return false;
    }

    private static List<AiHeader> BuildHeaders(AiApiProtocol protocol, string? apiKey, IReadOnlyList<AiHeader> custom)
    {
        var headers = new List<AiHeader> { new("Content-Type", "application/json") };
        var key = (apiKey ?? "").Trim();
        switch (protocol)
        {
            case AiApiProtocol.OpenAiChatCompletions:
            case AiApiProtocol.OpenAiResponses:
                if (!HasHeader(custom, "Authorization") && key.Length > 0) headers.Add(new AiHeader("Authorization", "Bearer " + key));
                break;
            case AiApiProtocol.AnthropicMessages:
                if (!HasHeader(custom, AiProtocolDefaults.AnthropicVersionHeader))
                {
                    headers.Add(new AiHeader(AiProtocolDefaults.AnthropicVersionHeader, AiProtocolDefaults.AnthropicVersion));
                }

                if (!HasHeader(custom, "Authorization") && !HasHeader(custom, "x-api-key") && key.Length > 0)
                {
                    headers.Add(new AiHeader("x-api-key", key));
                }

                break;
            case AiApiProtocol.GeminiApi:
                if (!HasHeader(custom, "x-goog-api-key") && key.Length > 0) headers.Add(new AiHeader("x-goog-api-key", key));
                break;
        }

        foreach (var header in custom)
        {
            if (header.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) continue;
            for (var i = headers.Count - 1; i >= 0; i--)
            {
                if (headers[i].Name.Equals(header.Name, StringComparison.OrdinalIgnoreCase)) headers.RemoveAt(i);
            }

            headers.Add(header);
        }

        return headers;
    }

    private static bool HasHeader(IReadOnlyList<AiHeader> headers, string name)
    {
        foreach (var header in headers)
        {
            if (header.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    private static bool IsHeaderName(string name)
    {
        if (name.Length == 0) return false;
        const string extra = "!#$%&'*+.^_`|~-";
        foreach (var ch in name)
        {
            if (char.IsAsciiLetterOrDigit(ch)) continue;
            if (extra.IndexOf(ch) >= 0) continue;
            return false;
        }

        return true;
    }
    private static AiCompletionResult ParseChatFull(JsonElement root, int httpStatus)
    {
        if (!TryFirstChoice(root, out var choice))
        {
            if (TryErrorElement(root, out var err)) return AiCompletionResult.FromError(ErrorFromElement(httpStatus, root, err, AiApiProtocol.OpenAiChatCompletions));
            return AiCompletionResult.Fail("响应缺少 choices", httpStatus);
        }

        var text = "";
        var refusal = "";
        var reasoning = "";
        var toolCalls = new List<AiToolCall>();
        if (choice.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object)
        {
            if (message.TryGetProperty("content", out var content)) text = ReadFlexibleText(content);
            refusal = ReadString(message, "refusal") ?? "";
            reasoning = ReadString(message, "reasoning_content", "reasoning") ?? "";
            if (message.TryGetProperty("tool_calls", out var tcArr) && tcArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var tc in tcArr.EnumerateArray())
                {
                    if (tc.ValueKind != JsonValueKind.Object) continue;
                    var fn = tc.TryGetProperty("function", out var fEl) && fEl.ValueKind == JsonValueKind.Object ? fEl : default;
                    var name = fn.ValueKind == JsonValueKind.Object ? ReadString(fn, "name") : null;
                    if (string.IsNullOrEmpty(name)) continue;
                    var args = fn.ValueKind == JsonValueKind.Object ? (ReadString(fn, "arguments") ?? "{}") : "{}";
                    var id = ReadString(tc, "id") ?? Guid.NewGuid().ToString("N");
                    toolCalls.Add(new AiToolCall { Id = id, Name = name, ArgumentsJson = args });
                }
            }
        }

        var finish = ReadString(choice, "finish_reason");
        return new AiCompletionResult
        {
            Success = true,
            Text = text,
            Reasoning = reasoning,
            Refusal = refusal,
            FinishReason = finish,
            Status = finish,
            Incomplete = IsLengthFinish(finish),
            Usage = ReadUsage(root, "usage", AiApiProtocol.OpenAiChatCompletions),
            HttpStatus = httpStatus,
            ToolCalls = toolCalls
        };
    }

    private static AiCompletionResult ParseResponsesFull(JsonElement root, int httpStatus)
    {
        var status = ReadString(root, "status") ?? "";
        var extracted = ExtractResponsesOutput(root);
        string? incompleteReason = null;
        if (root.TryGetProperty("incomplete_details", out var details) && details.ValueKind == JsonValueKind.Object)
        {
            incompleteReason = ReadString(details, "reason");
        }

        var hasEmbeddedError = TryErrorElement(root, out var embeddedErr);
        var failed = hasEmbeddedError
            || status.Equals("failed", StringComparison.OrdinalIgnoreCase)
            || status.Equals("cancelled", StringComparison.OrdinalIgnoreCase)
            || status.Equals("queued", StringComparison.OrdinalIgnoreCase)
            || status.Equals("in_progress", StringComparison.OrdinalIgnoreCase);
        string? error = null;
        if (hasEmbeddedError)
        {
            error = LogSanitizer.Sanitize(ErrorFromElement(httpStatus, root, embeddedErr, AiApiProtocol.OpenAiResponses).ToDisplayString());
        }
        else if (failed)
        {
            error = LogSanitizer.Sanitize(ReadNestedErrorMessage(root) ?? ("Responses status=" + status));
        }
        var incomplete = status.Equals("incomplete", StringComparison.OrdinalIgnoreCase) || IsLengthFinish(incompleteReason);
        var respCalls = new List<AiToolCall>();
        if (root.TryGetProperty("output", out var outArr) && outArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in outArr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (!string.Equals(ReadString(item, "type"), "function_call", StringComparison.OrdinalIgnoreCase)) continue;
                var name = ReadString(item, "name");
                if (string.IsNullOrEmpty(name)) continue;
                var id = ReadString(item, "call_id", "id") ?? Guid.NewGuid().ToString("N");
                var args = ReadString(item, "arguments") ?? "{}";
                respCalls.Add(new AiToolCall { Id = id, Name = name, ArgumentsJson = args });
            }
        }
        return new AiCompletionResult
        {
            Success = !failed,
            Text = extracted.Text,
            Reasoning = extracted.Reasoning,
            Refusal = extracted.Refusal,
            FinishReason = incompleteReason ?? (status.Length == 0 ? null : status),
            Status = status.Length == 0 ? null : status,
            ErrorMessage = error,
            Incomplete = incomplete,
            Usage = ReadUsage(root, "usage", AiApiProtocol.OpenAiResponses),
            HttpStatus = httpStatus,
            ToolCalls = respCalls
        };
    }

    private static AiCompletionResult ParseAnthropicFull(JsonElement root, int httpStatus)
    {
        var type = ReadString(root, "type");
        var hasError = TryErrorElement(root, out var errorElement);
        if (string.Equals(type, "error", StringComparison.OrdinalIgnoreCase) || (hasError && !root.TryGetProperty("content", out _)))
        {
            if (!hasError) errorElement = root;
            return AiCompletionResult.FromError(ErrorFromElement(httpStatus, root, errorElement, AiApiProtocol.AnthropicMessages));
        }

        var text = new StringBuilder();
        var reasoning = new StringBuilder();
        var anthCalls = new List<AiToolCall>();
        if (root.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
            {
                var blockType = ReadString(block, "type");
                if (blockType == "text") text.Append(ReadString(block, "text"));
                else if (blockType == "thinking")
                {
                    var thinking = ReadString(block, "thinking");
                    if (!string.IsNullOrEmpty(thinking)) reasoning.Append(thinking);
                }
                else if (blockType == "tool_use")
                {
                    var name = ReadString(block, "name");
                    if (string.IsNullOrEmpty(name)) continue;
                    var id = ReadString(block, "id") ?? Guid.NewGuid().ToString("N");
                    var inputJson = block.TryGetProperty("input", out var inEl) ? inEl.GetRawText() : "{}";
                    anthCalls.Add(new AiToolCall { Id = id, Name = name, ArgumentsJson = inputJson });
                }
            }
        }

        var stop = ReadString(root, "stop_reason");
        return new AiCompletionResult
        {
            Success = true,
            Text = text.ToString(),
            Reasoning = reasoning.ToString(),
            FinishReason = stop,
            Status = stop,
            Incomplete = IsLengthFinish(stop),
            Usage = ReadUsage(root, "usage", AiApiProtocol.AnthropicMessages),
            HttpStatus = httpStatus,
            ToolCalls = anthCalls
        };
    }

    private static AiCompletionResult ParseGeminiFull(JsonElement root, int httpStatus)
    {
        if (TryErrorElement(root, out var err)) return AiCompletionResult.FromError(ErrorFromElement(httpStatus, root, err, AiApiProtocol.GeminiApi));
        var gemCalls = new List<AiToolCall>();
        if (root.TryGetProperty("candidates", out var cands) && cands.ValueKind == JsonValueKind.Array)
        {
            foreach (var cand in cands.EnumerateArray())
            {
                if (!cand.TryGetProperty("content", out var cObj) || !cObj.TryGetProperty("parts", out var parts) || parts.ValueKind != JsonValueKind.Array) continue;
                foreach (var part in parts.EnumerateArray())
                {
                    if (part.ValueKind != JsonValueKind.Object || !part.TryGetProperty("functionCall", out var fc) || fc.ValueKind != JsonValueKind.Object) continue;
                    var name = ReadString(fc, "name");
                    if (string.IsNullOrEmpty(name)) continue;
                    var args = fc.TryGetProperty("args", out var argsEl) ? argsEl.GetRawText() : "{}";
                    var sig = ReadString(part, "thoughtSignature");
                    gemCalls.Add(new AiToolCall { Id = Guid.NewGuid().ToString("N"), Name = name, ArgumentsJson = args, ThoughtSignature = sig });
                }
            }
        }
        var deltas = ParseGeminiChunk(root);
        if (deltas.Count == 0 && gemCalls.Count == 0) return AiCompletionResult.Fail("响应缺少 candidates", httpStatus);
        var acc = AiCompletionResult.Accumulate(httpStatus, deltas, false);
        if (gemCalls.Count == 0) return acc;
        return new AiCompletionResult
        {
            Success = acc.Success,
            Text = acc.Text,
            Reasoning = acc.Reasoning,
            Refusal = acc.Refusal,
            FinishReason = acc.FinishReason,
            Status = acc.Status,
            Incomplete = acc.Incomplete,
            Usage = acc.Usage,
            HttpStatus = acc.HttpStatus,
            ToolCalls = gemCalls
        };
    }

    private static List<AiStreamDelta> ParseChatChunk(JsonElement root)
    {
        var list = new List<AiStreamDelta>();
        var usage = ReadUsage(root, "usage", AiApiProtocol.OpenAiChatCompletions);
        if (usage is not null) list.Add(new AiStreamDelta { Kind = AiDeltaKind.Usage, Usage = usage });
        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array) return list;
        foreach (var choice in choices.EnumerateArray())
        {
            if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
            {
                if (delta.TryGetProperty("content", out var content))
                {
                    var text = ReadFlexibleText(content);
                    if (text.Length > 0) list.Add(TextLike(AiDeltaKind.Text, text, false));
                }

                var reasoning = ReadString(delta, "reasoning_content", "reasoning");
                if (!string.IsNullOrEmpty(reasoning)) list.Add(TextLike(AiDeltaKind.Reasoning, reasoning, false));
                var refusal = ReadString(delta, "refusal");
                if (!string.IsNullOrEmpty(refusal)) list.Add(TextLike(AiDeltaKind.Refusal, refusal, false));
            }

            var finish = ReadString(choice, "finish_reason");
            if (!string.IsNullOrEmpty(finish)) list.Add(FinishDelta(finish, false, IsLengthFinish(finish)));
        }

        return list;
    }

    private static List<AiStreamDelta> ParseResponsesEvent(string? type, JsonElement root)
    {
        var list = new List<AiStreamDelta>();
        switch (type)
        {
            case "response.output_text.delta":
                var text = ReadString(root, "delta");
                if (!string.IsNullOrEmpty(text)) list.Add(TextLike(AiDeltaKind.Text, text, false));
                break;
            case "response.reasoning_summary_text.delta":
            case "response.reasoning_text.delta":
                var reasoning = ReadString(root, "delta");
                if (!string.IsNullOrEmpty(reasoning)) list.Add(TextLike(AiDeltaKind.Reasoning, reasoning, false));
                break;
            case "response.completed":
            case "response.incomplete":
            case "response.failed":
                AppendResponseFinal(list, root, type);
                break;
            case "error":
                list.Add(ErrorDelta(ReadNestedErrorMessage(root) ?? "Responses error", true));
                break;
            default:
                if (string.IsNullOrEmpty(type) && root.TryGetProperty("output", out _) && root.TryGetProperty("status", out _))
                {
                    AppendResponseFinal(list, root, ReadString(root, "status"));
                }

                break;
        }

        return list;
    }

    private static void AppendResponseFinal(List<AiStreamDelta> list, JsonElement root, string? type)
    {
        var resp = root.TryGetProperty("response", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : root;
        var extracted = ExtractResponsesOutput(resp);
        if (extracted.Text.Length > 0) list.Add(TextLike(AiDeltaKind.Text, extracted.Text, true));
        if (extracted.Reasoning.Length > 0) list.Add(TextLike(AiDeltaKind.Reasoning, extracted.Reasoning, true));
        if (extracted.Refusal.Length > 0) list.Add(TextLike(AiDeltaKind.Refusal, extracted.Refusal, true));
        var usage = ReadUsage(resp, "usage", AiApiProtocol.OpenAiResponses);
        if (usage is not null) list.Add(new AiStreamDelta { Kind = AiDeltaKind.Usage, Usage = usage });
        var status = ReadString(resp, "status") ?? type ?? "";
        string? reason = null;
        if (resp.TryGetProperty("incomplete_details", out var details) && details.ValueKind == JsonValueKind.Object) reason = ReadString(details, "reason");
        var failed = status.Equals("failed", StringComparison.OrdinalIgnoreCase) || string.Equals(type, "response.failed", StringComparison.OrdinalIgnoreCase);
        if (failed)
        {
            list.Add(ErrorDelta(ReadNestedErrorMessage(resp) ?? "Responses status=failed", true));
            return;
        }

        var incomplete = status.Equals("incomplete", StringComparison.OrdinalIgnoreCase)
            || string.Equals(type, "response.incomplete", StringComparison.OrdinalIgnoreCase)
            || IsLengthFinish(reason);
        list.Add(FinishDelta(reason ?? status, true, incomplete));
    }

    private static List<AiStreamDelta> ParseAnthropicEvent(string? type, JsonElement root)
    {
        var list = new List<AiStreamDelta>();
        switch (type)
        {
            case "message_start":
                if (root.TryGetProperty("message", out var message))
                {
                    var usage = ReadUsage(message, "usage", AiApiProtocol.AnthropicMessages);
                    if (usage is not null) list.Add(new AiStreamDelta { Kind = AiDeltaKind.Usage, Usage = usage });
                }

                break;
            case "content_block_delta":
                if (root.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
                {
                    var deltaType = ReadString(delta, "type");
                    if (deltaType == "text_delta")
                    {
                        var text = ReadString(delta, "text");
                        if (!string.IsNullOrEmpty(text)) list.Add(TextLike(AiDeltaKind.Text, text, false));
                    }
                    else if (deltaType == "thinking_delta")
                    {
                        var thinking = ReadString(delta, "thinking");
                        if (!string.IsNullOrEmpty(thinking)) list.Add(TextLike(AiDeltaKind.Reasoning, thinking, false));
                    }
                }

                break;
            case "message_delta":
                if (root.TryGetProperty("delta", out var messageDelta) && messageDelta.ValueKind == JsonValueKind.Object)
                {
                    var stop = ReadString(messageDelta, "stop_reason");
                    if (!string.IsNullOrEmpty(stop)) list.Add(FinishDelta(stop, false, IsLengthFinish(stop)));
                }

                var messageUsage = ReadUsage(root, "usage", AiApiProtocol.AnthropicMessages);
                if (messageUsage is not null) list.Add(new AiStreamDelta { Kind = AiDeltaKind.Usage, Usage = messageUsage });
                break;
            case "message_stop":
                list.Add(FinishDelta(null, true, false));
                break;
            case "ping":
            case "content_block_start":
            case "content_block_stop":
                break;
            case "error":
                list.Add(ErrorDelta(ReadNestedErrorMessage(root) ?? "Anthropic error", true));
                break;
        }

        return list;
    }

    private static List<AiStreamDelta> ParseGeminiChunk(JsonElement root)
    {
        var list = new List<AiStreamDelta>();
        if (TryProperty(root, out var candidates, "candidates") && candidates.ValueKind == JsonValueKind.Array)
        {
            foreach (var candidate in candidates.EnumerateArray())
            {
                if (TryProperty(candidate, out var content, "content") && content.ValueKind == JsonValueKind.Object
                    && TryProperty(content, out var parts, "parts") && parts.ValueKind == JsonValueKind.Array)
                {
                    foreach (var part in parts.EnumerateArray())
                    {
                        var text = ReadString(part, "text");
                        if (string.IsNullOrEmpty(text)) continue;
                        var thought = part.TryGetProperty("thought", out var flag)
                            && (flag.ValueKind == JsonValueKind.True
                                || (flag.ValueKind == JsonValueKind.String && string.Equals(flag.GetString(), "true", StringComparison.OrdinalIgnoreCase)));
                        list.Add(TextLike(thought ? AiDeltaKind.Reasoning : AiDeltaKind.Text, text, false));
                    }
                }

                var finish = ReadString(candidate, "finishReason", "finish_reason");
                if (!string.IsNullOrEmpty(finish)) list.Add(FinishDelta(finish, false, IsLengthFinish(finish)));
            }
        }

        if (TryProperty(root, out var usageEl, "usageMetadata", "usage_metadata") && usageEl.ValueKind == JsonValueKind.Object)
        {
            list.Add(new AiStreamDelta
            {
                Kind = AiDeltaKind.Usage,
                Usage = new AiUsage
                {
                    InputTokens = ReadInt(usageEl, "promptTokenCount", "prompt_token_count"),
                    OutputTokens = ReadInt(usageEl, "candidatesTokenCount", "candidates_token_count"),
                    TotalTokens = ReadInt(usageEl, "totalTokenCount", "total_token_count"),
                    ReasoningTokens = ReadInt(usageEl, "thoughtsTokenCount", "thoughts_token_count")
                }
            });
        }

        if (TryProperty(root, out var feedback, "promptFeedback", "prompt_feedback") && feedback.ValueKind == JsonValueKind.Object)
        {
            var block = ReadString(feedback, "blockReason", "block_reason");
            if (!string.IsNullOrEmpty(block)) list.Add(ErrorDelta("Gemini prompt blocked: " + block, true));
        }

        return list;
    }

    private readonly struct ExtractedOutput
    {
        public string Text { get; init; }
        public string Reasoning { get; init; }
        public string Refusal { get; init; }
    }

    private static ExtractedOutput ExtractResponsesOutput(JsonElement root)
    {
        var text = new StringBuilder();
        var reasoning = new StringBuilder();
        var refusal = new StringBuilder();
        if (!root.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array)
        {
            return new ExtractedOutput { Text = "", Reasoning = "", Refusal = "" };
        }

        foreach (var item in output.EnumerateArray())
        {
            var itemType = ReadString(item, "type");
            if (itemType == "message" && item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in content.EnumerateArray())
                {
                    var partType = ReadString(part, "type");
                    if (partType == "output_text") text.Append(ReadString(part, "text"));
                    else if (partType == "refusal") refusal.Append(ReadString(part, "refusal"));
                }
            }
            else if (itemType == "reasoning")
            {
                if (item.TryGetProperty("summary", out var summary) && summary.ValueKind == JsonValueKind.Array)
                {
                    foreach (var part in summary.EnumerateArray())
                    {
                        if (ReadString(part, "type") == "summary_text") reasoning.Append(ReadString(part, "text"));
                    }
                }

                if (item.TryGetProperty("content", out var reasoningContent) && reasoningContent.ValueKind == JsonValueKind.Array)
                {
                    foreach (var part in reasoningContent.EnumerateArray())
                    {
                        if (ReadString(part, "type") == "reasoning_text") reasoning.Append(ReadString(part, "text"));
                    }
                }
            }
        }

        return new ExtractedOutput { Text = text.ToString(), Reasoning = reasoning.ToString(), Refusal = refusal.ToString() };
    }

    private static bool TryFirstChoice(JsonElement root, out JsonElement choice)
    {
        choice = default;
        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array) return false;
        foreach (var item in choices.EnumerateArray())
        {
            choice = item;
            return true;
        }

        return false;
    }

    private static bool TryErrorElement(JsonElement root, out JsonElement error)
    {
        error = default;
        if (!root.TryGetProperty("error", out var err)) return false;
        if (err.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return false;
        error = err;
        return true;
    }

    private static AiProtocolError ErrorFromElement(int httpStatus, JsonElement root, JsonElement err, AiApiProtocol protocol)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            if (err.ValueKind == JsonValueKind.Object)
            {
                writer.WriteStartObject();
                writer.WritePropertyName("error");
                err.WriteTo(writer);
                writer.WriteEndObject();
            }
            else root.WriteTo(writer);
        }

        return ParseErrorResponse(protocol, httpStatus, Encoding.UTF8.GetString(buffer.ToArray()));
    }

    private static string? ReadNestedErrorMessage(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (root.TryGetProperty("error", out var err))
        {
            if (err.ValueKind == JsonValueKind.String) return err.GetString();
            if (err.ValueKind == JsonValueKind.Object) return ReadString(err, "message") ?? ReadString(err, "code");
        }

        return ReadString(root, "message");
    }

    private static AiUsage? ReadUsage(JsonElement root, string property, AiApiProtocol protocol)
    {
        if (!root.TryGetProperty(property, out var usage) || usage.ValueKind != JsonValueKind.Object) return null;
        if (protocol == AiApiProtocol.OpenAiChatCompletions)
        {
            return new AiUsage
            {
                InputTokens = ReadInt(usage, "prompt_tokens"),
                OutputTokens = ReadInt(usage, "completion_tokens"),
                TotalTokens = ReadInt(usage, "total_tokens"),
                ReasoningTokens = ReadNestedInt(usage, "completion_tokens_details", "reasoning_tokens")
            };
        }

        if (protocol == AiApiProtocol.OpenAiResponses)
        {
            return new AiUsage
            {
                InputTokens = ReadInt(usage, "input_tokens"),
                OutputTokens = ReadInt(usage, "output_tokens"),
                TotalTokens = ReadInt(usage, "total_tokens"),
                ReasoningTokens = ReadNestedInt(usage, "output_tokens_details", "reasoning_tokens")
            };
        }

        var input = ReadInt(usage, "input_tokens");
        var output = ReadInt(usage, "output_tokens");
        return new AiUsage
        {
            InputTokens = input,
            OutputTokens = output,
            TotalTokens = input is null && output is null ? null : (input ?? 0) + (output ?? 0)
        };
    }

    private static int? ReadNestedInt(JsonElement obj, string objectName, string property)
    {
        if (!obj.TryGetProperty(objectName, out var nested) || nested.ValueKind != JsonValueKind.Object) return null;
        return ReadInt(nested, property);
    }

    private static string ReadFlexibleText(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String) return value.GetString() ?? "";
        if (value.ValueKind != JsonValueKind.Array) return "";
        var sb = new StringBuilder();
        foreach (var part in value.EnumerateArray())
        {
            if (part.ValueKind == JsonValueKind.String) sb.Append(part.GetString());
            else if (part.ValueKind == JsonValueKind.Object) sb.Append(ReadString(part, "text"));
        }

        return sb.ToString();
    }

    private static bool TryProperty(JsonElement obj, out JsonElement value, params string[] names)
    {
        value = default;
        if (obj.ValueKind != JsonValueKind.Object) return false;
        foreach (var name in names)
        {
            if (obj.TryGetProperty(name, out value)) return true;
        }

        return false;
    }

    private static string? ReadString(JsonElement obj, params string[] names)
    {
        if (!TryProperty(obj, out var value, names)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
            _ => null
        };
    }

    private static int? ReadInt(JsonElement obj, params string[] names)
    {
        if (!TryProperty(obj, out var value, names)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return null;
    }

    private static bool IsLengthFinish(string? reason)
    {
        if (string.IsNullOrEmpty(reason)) return false;
        return reason.Equals("length", StringComparison.OrdinalIgnoreCase)
            || reason.Equals("max_tokens", StringComparison.OrdinalIgnoreCase)
            || reason.Equals("MAX_TOKENS", StringComparison.Ordinal)
            || reason.Equals("max_output_tokens", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRetryable(int status, string? code, string? type, string message)
    {
        var blob = string.Concat(code, " ", type, " ", message).ToLowerInvariant();
        if (blob.Contains("credit_balance", StringComparison.Ordinal)
            || blob.Contains("spend_limit", StringComparison.Ordinal)
            || blob.Contains("insufficient_quota", StringComparison.Ordinal)
            || blob.Contains("resource_exhausted", StringComparison.Ordinal)
            || blob.Contains("billing", StringComparison.Ordinal)
            || blob.Contains("payment", StringComparison.Ordinal))
        {
            return false;
        }

        return status is 408 or 425 or 429 or 500 or 502 or 503 or 504;
    }

    private static AiStreamDelta TextLike(AiDeltaKind kind, string text, bool snapshot)
    {
        return new AiStreamDelta { Kind = kind, Text = text, IsSnapshot = snapshot };
    }

    private static AiStreamDelta FinishDelta(string? reason, bool terminal, bool incomplete)
    {
        return new AiStreamDelta { Kind = AiDeltaKind.Finish, FinishReason = reason, IsTerminal = terminal, Incomplete = incomplete };
    }

    private static AiStreamDelta ErrorDelta(string message, bool terminal)
    {
        return new AiStreamDelta { Kind = AiDeltaKind.Error, Text = LogSanitizer.Sanitize(message), IsTerminal = terminal };
    }

    private static Uri ParseAbsoluteHttpUri(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)) throw new ArgumentException("接口地址未填写。", nameof(baseUrl));
        var trimmed = baseUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("接口地址必须是 http 或 https 绝对 URL。", nameof(baseUrl));
        }
        return uri;
    }

    private static string TrimTrailingSlash(string path)
    {
        return path.Length > 1 && path[^1] == (char)47 ? path[..^1] : path;
    }

    private static string StripKnownInferenceSuffix(string path)
    {
        if (EndsWithSegments(path, ["chat", "completions"])) return DropLastSegments(path, 2);
        if (EndsWithSegments(path, ["responses"])) return DropLastSegments(path, 1);
        if (EndsWithSegments(path, ["messages"])) return DropLastSegments(path, 1);
        return path;
    }

    private static string EnsureOpenAiModelsPath(string path)
    {
        if (EndsWithSegments(path, ["models"])) return path;
        if (EndsWithSegments(path, ["chat", "completions"])) return JoinPath(DropLastSegments(path, 2), "models");
        if (EndsWithSegments(path, ["responses"])) return JoinPath(DropLastSegments(path, 1), "models");
        if (EndsWithVersionSegment(path) || ContainsSegment(path, "v1")) return JoinPath(path, "models");
        return JoinPath(path, "v1/models");
    }

    private static string EnsureAnthropicModelsPath(string path)
    {
        if (EndsWithSegments(path, ["models"])) return path;
        if (EndsWithSegments(path, ["messages"])) return JoinPath(DropLastSegments(path, 1), "models");
        if (EndsWithVersionSegment(path) || ContainsSegment(path, "v1")) return JoinPath(path, "models");
        return JoinPath(path, "v1/models");
    }

    private static string EnsureGeminiModelsPath(string path)
    {
        if (path.EndsWith(":streamGenerateContent", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(":generateContent", StringComparison.OrdinalIgnoreCase))
        {
            path = DropLastSegment(path);
        }

        var parts = path.Split((char)47, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && parts[^2].Equals("models", StringComparison.OrdinalIgnoreCase))
        {
            path = DropLastSegment(path);
        }

        if (EndsWithSegments(path, ["models"]))
        {
            return HasVersionSegment(path) ? path : InsertVersionBeforeTrailingModels(path, "v1beta");
        }

        if (EndsWithVersionSegment(path) || ContainsSegment(path, "v1beta")) return JoinPath(path, "models");
        return JoinPath(path, "v1beta/models");
    }

    private static string InsertVersionBeforeTrailingModels(string path, string version)
    {
        var prefix = DropLastSegment(path);
        return JoinPath(prefix, version + "/models");
    }

    private static string DropLastSegments(string path, int count)
    {
        var current = path;
        for (var i = 0; i < count; i++) current = DropLastSegment(current);
        return current;
    }

    private static bool EndsWithVersionSegment(string path)
    {
        var parts = path.Split((char)47, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 && IsVersionSegment(parts[^1]);
    }

    private static bool HasVersionSegment(string path)
    {
        foreach (var part in path.Split((char)47, StringSplitOptions.RemoveEmptyEntries))
        {
            if (IsVersionSegment(part)) return true;
        }
        return false;
    }

    private static bool IsVersionSegment(string segment)
    {
        if (segment.Length < 2 || (segment[0] != (char)118 && segment[0] != (char)86)) return false;
        if (!char.IsAsciiDigit(segment[1])) return false;
        var idx = 1;
        while (idx < segment.Length && char.IsAsciiDigit(segment[idx])) idx++;
        if (idx == segment.Length) return true;
        var suffix = segment[idx..];
        return suffix.Equals("beta", StringComparison.OrdinalIgnoreCase)
            || suffix.Equals("alpha", StringComparison.OrdinalIgnoreCase);
    }

    private static string ReplaceSegment(string path, string fromSegment, string toSegment)
    {
        var parts = path.Split((char)47, StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].Equals(fromSegment, StringComparison.OrdinalIgnoreCase)) parts[i] = toSegment;
        }
        return "/" + string.Join((char)47, parts);
    }

    private static string AdjustModelsQuery(AiApiProtocol protocol, string query, string? pageCursor)
    {
        var raw = query.Length > 0 && query[0] == (char)63 ? query[1..] : query;
        var kept = new List<string>();
        var hasLimit = false;
        var hasPageSize = false;
        if (raw.Length > 0)
        {
            foreach (var part in raw.Split((char)38, StringSplitOptions.RemoveEmptyEntries))
            {
                if (protocol == AiApiProtocol.GeminiApi)
                {
                    if (part.StartsWith("alt=", StringComparison.OrdinalIgnoreCase)) continue;
                    if (part.StartsWith("pageToken=", StringComparison.OrdinalIgnoreCase)) continue;
                    if (part.StartsWith("pageSize=", StringComparison.OrdinalIgnoreCase)) hasPageSize = true;
                }
                else if (protocol == AiApiProtocol.AnthropicMessages)
                {
                    if (part.StartsWith("after_id=", StringComparison.OrdinalIgnoreCase)) continue;
                    if (part.StartsWith("limit=", StringComparison.OrdinalIgnoreCase)) hasLimit = true;
                }
                else
                {
                    if (part.StartsWith("after=", StringComparison.OrdinalIgnoreCase)) continue;
                }
                kept.Add(part);
            }
        }

        if (protocol == AiApiProtocol.GeminiApi)
        {
            if (!hasPageSize) kept.Add("pageSize=100");
            if (!string.IsNullOrWhiteSpace(pageCursor)) kept.Add("pageToken=" + Uri.EscapeDataString(pageCursor.Trim()));
        }
        else if (protocol == AiApiProtocol.AnthropicMessages)
        {
            if (!hasLimit) kept.Add("limit=100");
            if (!string.IsNullOrWhiteSpace(pageCursor)) kept.Add("after_id=" + Uri.EscapeDataString(pageCursor.Trim()));
        }
        else if (!string.IsNullOrWhiteSpace(pageCursor))
        {
            kept.Add("after=" + Uri.EscapeDataString(pageCursor.Trim()));
        }

        return kept.Count == 0 ? "" : "?" + string.Join((char)38, kept);
    }

    private static List<AiHeader> BuildHeadersForGet(AiApiProtocol protocol, string? apiKey, IReadOnlyList<AiHeader> custom)
    {
        var all = BuildHeaders(protocol, apiKey, custom);
        var list = new List<AiHeader>(all.Count + 1);
        if (!HasHeader(all, "Accept")) list.Add(new AiHeader("Accept", "application/json"));
        foreach (var h in all)
        {
            if (h.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) continue;
            list.Add(h);
        }
        return list;
    }

    private static bool TryFindModelsArray(JsonElement root, AiApiProtocol protocol, out JsonElement arrayEl)
    {
        string[] names = protocol == AiApiProtocol.GeminiApi
            ? ["models", "data", "items", "result"]
            : ["data", "models", "items", "result"];
        foreach (var name in names)
        {
            if (root.TryGetProperty(name, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.Array)
                {
                    arrayEl = prop;
                    return true;
                }
                if (prop.ValueKind == JsonValueKind.Object
                    && TryProperty(prop, out var nested, "models", "data", "items")
                    && nested.ValueKind == JsonValueKind.Array)
                {
                    arrayEl = nested;
                    return true;
                }
            }
        }
        arrayEl = default;
        return false;
    }

    private static string? ReadModelsNextCursor(JsonElement root, AiApiProtocol protocol)
    {
        if (protocol == AiApiProtocol.GeminiApi)
        {
            var token = ReadString(root, "nextPageToken", "next_page_token");
            return string.IsNullOrWhiteSpace(token) ? null : token.Trim();
        }

        if (root.TryGetProperty("has_more", out var hasMoreEl) && hasMoreEl.ValueKind == JsonValueKind.True)
        {
            var lastId = ReadString(root, "last_id", "lastId", "next_cursor", "nextCursor");
            if (!string.IsNullOrWhiteSpace(lastId)) return lastId.Trim();
        }

        var nextPage = ReadString(root, "nextPageToken", "next_page_token");
        return string.IsNullOrWhiteSpace(nextPage) ? null : nextPage.Trim();
    }

    private static AiDiscoveredModel? ParseDiscoveredModel(JsonElement item, AiApiProtocol protocol)
    {
        if (item.ValueKind == JsonValueKind.String)
        {
            var rawStr = NormalizeDiscoveredModelId(item.GetString(), protocol);
            if (string.IsNullOrEmpty(rawStr)) return null;
            return new AiDiscoveredModel
            {
                Id = rawStr,
                IsChatCapable = InferIsChatCapable(rawStr, null)
            };
        }

        if (item.ValueKind != JsonValueKind.Object) return null;

        string? rawId = protocol == AiApiProtocol.GeminiApi
            ? ReadString(item, "name", "baseModelId", "id")
            : ReadString(item, "id", "model", "name");
        var id = NormalizeDiscoveredModelId(rawId, protocol);
        if (string.IsNullOrEmpty(id)) return null;

        var displayName = ReadString(item, "display_name", "displayName");
        if (string.IsNullOrWhiteSpace(displayName) && protocol != AiApiProtocol.GeminiApi)
        {
            var nameFallback = ReadString(item, "name");
            if (!string.IsNullOrWhiteSpace(nameFallback) && !nameFallback.Equals(id, StringComparison.OrdinalIgnoreCase))
            {
                displayName = nameFallback;
            }
        }
        if (displayName is not null)
        {
            displayName = displayName.Trim();
            if (displayName.Length == 0 || displayName.Equals(id, StringComparison.OrdinalIgnoreCase)) displayName = null;
        }

        var ownedBy = ReadString(item, "owned_by", "ownedBy", "provider", "organization")?.Trim();
        if (string.IsNullOrEmpty(ownedBy)) ownedBy = null;

        var description = ReadString(item, "description")?.Trim();
        if (!string.IsNullOrEmpty(description)) description = CommonUtil.TruncateForDisplay(description, 180);
        else description = null;

        var createdAt = ReadTimestamp(item, "created_at", "createdAt", "created");
        var inputLimit = ReadPositiveInt(item, "inputTokenLimit", "input_token_limit", "max_input_tokens", "context_length", "max_context_length", "context_window");
        var outputLimit = ReadPositiveInt(item, "outputTokenLimit", "output_token_limit", "max_output_tokens", "max_completion_tokens");
        var methods = ReadStringList(item, "supportedGenerationMethods", "supported_generation_methods", "supported_endpoint_types", "endpoints");

        return new AiDiscoveredModel
        {
            Id = id,
            DisplayName = displayName,
            OwnedBy = ownedBy,
            Description = description,
            CreatedAt = createdAt,
            InputTokenLimit = inputLimit,
            OutputTokenLimit = outputLimit,
            SupportedMethods = methods,
            IsChatCapable = InferIsChatCapable(id, methods)
        };
    }

    private static string NormalizeDiscoveredModelId(string? raw, AiApiProtocol protocol)
    {
        var value = (raw ?? "").Trim();
        if (value.Length == 0) return "";
        if (protocol == AiApiProtocol.GeminiApi && value.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
        {
            value = value["models/".Length..].Trim();
        }
        return value;
    }

    private static DateTimeOffset? ReadTimestamp(JsonElement obj, params string[] names)
    {
        if (!TryProperty(obj, out var el, names)) return null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var unix))
        {
            try
            {
                if (unix > 1_000_000_000_000L) return DateTimeOffset.FromUnixTimeMilliseconds(unix);
                if (unix > 0) return DateTimeOffset.FromUnixTimeSeconds(unix);
            }
            catch
            {
                return null;
            }
        }
        else if (el.ValueKind == JsonValueKind.String)
        {
            var text = el.GetString();
            if (!string.IsNullOrWhiteSpace(text) && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            {
                return parsed;
            }
        }
        return null;
    }

    private static int? ReadPositiveInt(JsonElement obj, params string[] names)
    {
        var val = ReadInt(obj, names);
        return val is > 0 ? val : null;
    }

    private static IReadOnlyList<string> ReadStringList(JsonElement obj, params string[] names)
    {
        if (!TryProperty(obj, out var el, names) || el.ValueKind != JsonValueKind.Array) return [];
        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var s = item.GetString()?.Trim();
                if (!string.IsNullOrEmpty(s)) list.Add(s);
            }
        }
        return list;
    }
}

/// <summary>按空行切 SSE 事件。调用方在流结束时必须 Flush。</summary>
public sealed class SseStreamParser
{
    private readonly AiApiProtocol _protocol;
    private readonly StringBuilder _data = new();
    private string? _eventName;
    private bool _inData;

    public SseStreamParser(AiApiProtocol protocol) => _protocol = protocol;

    public AiApiProtocol Protocol => _protocol;

    public IReadOnlyList<AiStreamDelta> PushLine(string? line)
    {
        if (line is null) return Flush();
        if (line.Length > 0 && line[^1] == (char)13) line = line[..^1];
        if (line.Length == 0) return Dispatch();
        if (line[0] == (char)58) return [];
        if (line.StartsWith("data:", StringComparison.Ordinal))
        {
            var payload = line.Length > 5 && line[5] == (char)32 ? line[6..] : line[5..];
            if (_inData) _data.Append((char)10);
            _data.Append(payload);
            _inData = true;
            return [];
        }

        if (line.StartsWith("event:", StringComparison.Ordinal))
        {
            var name = line.Length > 6 && line[6] == (char)32 ? line[7..] : line[6..];
            _eventName = name.Trim();
            return [];
        }

        return [];
    }

    public IReadOnlyList<AiStreamDelta> Flush() => Dispatch();

    private IReadOnlyList<AiStreamDelta> Dispatch()
    {
        if (!_inData && string.IsNullOrEmpty(_eventName)) return [];
        var data = _data.ToString();
        var ev = _eventName;
        _data.Clear();
        _inData = false;
        _eventName = null;
        return AiProtocolCodec.ParseSseEvent(_protocol, ev, data);
    }
}
