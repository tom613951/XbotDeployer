using System;
using System.Collections.Generic;

namespace XbotDeployer.Core.Ai;

/// <summary>
/// 四种已实现的 HTTP 协议。没有预置厂商地址或模型 ID。
/// </summary>
public enum AiApiProtocol
{
    OpenAiChatCompletions,
    OpenAiResponses,
    AnthropicMessages,
    GeminiApi
}

public static class AiChatRole
{
    public const string System = "system";
    public const string Developer = "developer";
    public const string User = "user";
    public const string Assistant = "assistant";
    public const string Tool = "tool";
}

public static class AiSkillScope
{
    public const string General = "general";
    public const string Deploy = "deploy";
    public const string EnvShare = "envshare";
}

/// <summary>协议常量。配置默认值不在这里填厂商地址或模型。</summary>
public static class AiProtocolDefaults
{
    public const string AnthropicVersion = "2026-10-21";
    public const string AnthropicVersionHeader = "anthropic-version";
    public const int DefaultAnthropicMaxTokens = 4096;
    public const int MinResponsesMaxOutputTokens = 16;
    public const int DefaultTimeoutSeconds = 120;
    public const string DpapiPrefix = "dpapi:";
    public const string DefaultRepositoryUrl = "https://github.com/tom613951/XbotDeployer";
    public const int DefaultMcpPort = 47890;
}

public enum AiDeltaKind
{
    Text,
    Reasoning,
    Refusal,
    Usage,
    Finish,
    Error
}

/// <summary>
/// 一条对话消息。system / developer 由各协议自行映射，调用方不必改角色。
/// </summary>
public sealed class AiChatMessage
{
    public AiChatMessage()
    {
    }

    public AiChatMessage(string role, string content)
    {
        Role = role ?? AiChatRole.User;
        Content = content ?? "";
    }

    public string Role { get; set; } = AiChatRole.User;
    public string Content { get; set; } = "";
    public IReadOnlyList<AiToolCall>? ToolCalls { get; set; }
    public string? ToolCallId { get; set; }
    public string? ToolName { get; set; }
}

public sealed class AiToolCall
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string ArgumentsJson { get; init; } = "{}";
    public string? ThoughtSignature { get; init; }
}

public readonly record struct AiHeader(string Name, string Value);

public sealed class AiUsage
{
    public int? InputTokens { get; init; }
    public int? OutputTokens { get; init; }
    public int? TotalTokens { get; init; }
    public int? ReasoningTokens { get; init; }
}

/// <summary>
/// 流式增量。<see cref="IsSnapshot"/> 为 true 时，这段文本是全文，应替换而不是追加。
/// <see cref="IsTerminal"/> 只在协议结束标记上为 true（Chat 的 [DONE]、Responses 终态、Anthropic message_stop / error）。
/// </summary>
public sealed class AiStreamDelta
{
    public AiDeltaKind Kind { get; init; }
    public string Text { get; init; } = "";
    public AiUsage? Usage { get; init; }
    public string? FinishReason { get; init; }
    public bool IsTerminal { get; init; }
    public bool Incomplete { get; init; }
    public bool IsSnapshot { get; init; }
}

public sealed class AiProtocolError
{
    public int HttpStatus { get; init; }
    public string Message { get; init; } = "";
    public string? Code { get; init; }
    public string? Type { get; init; }
    public string? Param { get; init; }
    public bool Retryable { get; init; }

    public string ToDisplayString()
    {
        var code = string.IsNullOrEmpty(Code) ? "" : " " + Code;
        var type = string.IsNullOrEmpty(Type) ? "" : " " + Type;
        return $"HTTP {HttpStatus}{type}{code}: {Message}";
    }
}

public sealed class AiCompletionResult
{
    public bool Success { get; init; }
    public string Text { get; init; } = "";
    public string Reasoning { get; init; } = "";
    public string Refusal { get; init; } = "";
    public string? FinishReason { get; init; }
    public string? ErrorMessage { get; init; }
    public int? HttpStatus { get; init; }
    public AiUsage? Usage { get; init; }
    public bool Incomplete { get; init; }
    public bool StreamInterrupted { get; init; }
    public string? Status { get; init; }
    public bool Retryable { get; init; }
    public AiProtocolError? Error { get; init; }
    public IReadOnlyList<AiToolCall> ToolCalls { get; init; } = [];

    public static AiCompletionResult Fail(string message, int? httpStatus = null, bool retryable = false)
    {
        return new AiCompletionResult
        {
            Success = false,
            ErrorMessage = message,
            HttpStatus = httpStatus,
            Retryable = retryable
        };
    }

    public static AiCompletionResult FromError(AiProtocolError error)
    {
        return new AiCompletionResult
        {
            Success = false,
            ErrorMessage = error.ToDisplayString(),
            HttpStatus = error.HttpStatus,
            Retryable = error.Retryable,
            Error = error
        };
    }

    /// <summary>
    /// 把增量收成一次结果。markInterruptedIfNoTerminal 仅用于必须见到结束标记的协议；
    /// Gemini 的干净 EOF 不是中断。
    /// </summary>
    public static AiCompletionResult Accumulate(
        int? httpStatus,
        IEnumerable<AiStreamDelta> deltas,
        bool markInterruptedIfNoTerminal)
    {
        ArgumentNullException.ThrowIfNull(deltas);
        var text = new System.Text.StringBuilder();
        var reasoning = new System.Text.StringBuilder();
        var refusal = new System.Text.StringBuilder();
        AiUsage? usage = null;
        string? finish = null;
        string? error = null;
        var incomplete = false;
        var terminal = false;

        foreach (var delta in deltas)
        {
            switch (delta.Kind)
            {
                case AiDeltaKind.Text:
                    if (delta.IsSnapshot) text.Clear();
                    text.Append(delta.Text);
                    break;
                case AiDeltaKind.Reasoning:
                    if (delta.IsSnapshot) reasoning.Clear();
                    reasoning.Append(delta.Text);
                    break;
                case AiDeltaKind.Refusal:
                    if (delta.IsSnapshot) refusal.Clear();
                    refusal.Append(delta.Text);
                    break;
                case AiDeltaKind.Usage:
                    if (delta.Usage is not null)
                    {
                        usage = usage is null
                            ? delta.Usage
                            : new AiUsage
                            {
                                InputTokens = delta.Usage.InputTokens ?? usage.InputTokens,
                                OutputTokens = delta.Usage.OutputTokens ?? usage.OutputTokens,
                                TotalTokens = delta.Usage.TotalTokens ?? usage.TotalTokens,
                                ReasoningTokens = delta.Usage.ReasoningTokens ?? usage.ReasoningTokens
                            };
                    }
                    break;
                case AiDeltaKind.Finish:
                    if (!string.IsNullOrEmpty(delta.FinishReason)) finish = delta.FinishReason;
                    if (delta.Incomplete) incomplete = true;
                    if (delta.IsTerminal) terminal = true;
                    break;
                case AiDeltaKind.Error:
                    error = string.IsNullOrEmpty(delta.Text) ? "上游返回错误" : delta.Text;
                    if (delta.IsTerminal) terminal = true;
                    break;
            }
        }

        var interrupted = markInterruptedIfNoTerminal && !terminal && string.IsNullOrEmpty(error);
        if (interrupted) incomplete = true;
        var success = string.IsNullOrEmpty(error) && !interrupted;
        var errorMessage = error;
        if (interrupted)
        {
            errorMessage = "流在结束标记前中断";
        }

        return new AiCompletionResult
        {
            Success = success,
            Text = text.ToString(),
            Reasoning = reasoning.ToString(),
            Refusal = refusal.ToString(),
            FinishReason = finish,
            ErrorMessage = errorMessage,
            HttpStatus = httpStatus,
            Usage = usage,
            Incomplete = incomplete,
            StreamInterrupted = interrupted,
            Status = finish
        };
    }
}

public sealed class AiBuiltRequest
{
    public required string Url { get; init; }
    public required string Body { get; init; }
    public required IReadOnlyList<AiHeader> Headers { get; init; }
    public required bool Stream { get; init; }
    public required AiApiProtocol Protocol { get; init; }
}

/// <summary>
/// 一个用户自填的模型配置。所有字符串默认空白，没有厂商模板。
/// API Key 的磁盘密文不在公共属性上。
/// </summary>
public sealed class AiModelProfile
{
    private string _apiKey = "";

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public AiApiProtocol Protocol { get; set; } = AiApiProtocol.OpenAiChatCompletions;
    public string BaseUrl { get; set; } = "";

    /// <summary>
    /// 内存中的明文密钥。用户改写后会丢掉原先无法解密的磁盘密文；
    /// 解密失败时这里是空字符串，<see cref="ApiKeyDecryptFailed"/> 为 true，保存时仍保留旧密文。
    /// </summary>
    public string ApiKey
    {
        get => _apiKey;
        set
        {
            var next = value ?? "";
            if (string.Equals(next, _apiKey, StringComparison.Ordinal)) return;
            _apiKey = next;
            ApiKeyDecryptFailed = false;
            PersistedApiKeyCipher = null;
        }
    }

    public string Model { get; set; } = "";
    public int? MaxOutputTokens { get; set; }

    /// <summary>选填的上下文窗口（token）。不参与诊断裁剪，也不发给服务端。null 表示留空。</summary>
    public int? ContextWindowTokens { get; set; }

    public string CustomHeaders { get; set; } = "";
    public int TimeoutSeconds { get; set; } = AiProtocolDefaults.DefaultTimeoutSeconds;
    public bool EnableStreaming { get; set; } = true;

    /// <summary>最近一次读取时，dpapi 密文无法用当前用户解开。非致命。</summary>
    public bool ApiKeyDecryptFailed { get; private set; }

    internal string? PersistedApiKeyCipher { get; private set; }

    public static AiModelProfile CreateBlank()
    {
        return new AiModelProfile
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = "",
            Protocol = AiApiProtocol.OpenAiChatCompletions,
            BaseUrl = "",
            Model = "",
            MaxOutputTokens = null,
            ContextWindowTokens = null,
            CustomHeaders = "",
            TimeoutSeconds = AiProtocolDefaults.DefaultTimeoutSeconds,
            EnableStreaming = true
        };
    }

    /// <summary>明确清除密钥，包括解密失败时保留的旧密文。</summary>
    public void ClearApiKey()
    {
        _apiKey = "";
        ApiKeyDecryptFailed = false;
        PersistedApiKeyCipher = null;
    }

    public AiModelProfile Clone()
    {
        var copy = new AiModelProfile
        {
            Id = Id,
            Name = Name,
            Protocol = Protocol,
            BaseUrl = BaseUrl,
            Model = Model,
            MaxOutputTokens = MaxOutputTokens,
            ContextWindowTokens = ContextWindowTokens,
            CustomHeaders = CustomHeaders,
            TimeoutSeconds = TimeoutSeconds,
            EnableStreaming = EnableStreaming
        };
        copy._apiKey = _apiKey;
        copy.ApiKeyDecryptFailed = ApiKeyDecryptFailed;
        copy.PersistedApiKeyCipher = PersistedApiKeyCipher;
        return copy;
    }

    internal void RestoreStoredKey(string plainText, bool decryptFailed, string? cipher)
    {
        _apiKey = plainText ?? "";
        ApiKeyDecryptFailed = decryptFailed;
        PersistedApiKeyCipher = cipher;
    }

    public override string ToString() => string.IsNullOrWhiteSpace(Name) ? Protocol.ToString() : Name;
}

public sealed class AiConfigData
{
    public int SchemaVersion { get; set; } = 1;
    public string? ActiveProfileId { get; set; }
    public List<AiModelProfile> Profiles { get; set; } = new();
    public AiAgentSettings Agent { get; set; } = new();

    public AiModelProfile? ActiveProfile
    {
        get
        {
            if (string.IsNullOrEmpty(ActiveProfileId)) return null;
            foreach (var profile in Profiles)
            {
                if (string.Equals(profile.Id, ActiveProfileId, StringComparison.Ordinal)) return profile;
            }
            return null;
        }
    }
}

public sealed class AiToolPermissions
{
    public bool AllowReadLocal { get; set; } = true;
    public bool AllowReadGitHub { get; set; } = true;
    public bool AllowLocalWrite { get; set; } = false;
    public bool AllowGitHubWrite { get; set; } = false;
    public int MaxToolRounds { get; set; } = 8;

    public AiToolPermissions Clone() => new()
    {
        AllowReadLocal = AllowReadLocal,
        AllowReadGitHub = AllowReadGitHub,
        AllowLocalWrite = AllowLocalWrite,
        AllowGitHubWrite = AllowGitHubWrite,
        MaxToolRounds = MaxToolRounds
    };
}

public sealed class McpServerSettings
{
    private string _authToken = "";

    public bool Enabled { get; set; } = false;
    public int Port { get; set; } = AiProtocolDefaults.DefaultMcpPort;
    public bool AuthTokenDecryptFailed { get; private set; }
    public string? PersistedAuthTokenCipher { get; private set; }

    public string AuthToken
    {
        get => _authToken;
        set
        {
            _authToken = value ?? "";
            if (_authToken.Length > 0)
            {
                AuthTokenDecryptFailed = false;
                PersistedAuthTokenCipher = null;
            }
        }
    }

    internal void RestoreStoredAuthToken(string plain, bool decryptFailed, string? cipher)
    {
        _authToken = plain ?? "";
        AuthTokenDecryptFailed = decryptFailed;
        PersistedAuthTokenCipher = cipher;
    }

    public McpServerSettings Clone()
    {
        var copy = new McpServerSettings
        {
            Enabled = Enabled,
            Port = Port
        };
        copy.RestoreStoredAuthToken(_authToken, AuthTokenDecryptFailed, PersistedAuthTokenCipher);
        return copy;
    }
}

public sealed class AiAgentSettings
{
    private string _gitHubToken = "";

    public string RepositoryUrl { get; set; } = AiProtocolDefaults.DefaultRepositoryUrl;
    public bool EnableTools { get; set; } = true;
    public AiToolPermissions Permissions { get; set; } = new();
    public McpServerSettings Mcp { get; set; } = new();
    public bool GitHubTokenDecryptFailed { get; private set; }
    public string? PersistedGitHubTokenCipher { get; private set; }

    public string GitHubToken
    {
        get => _gitHubToken;
        set
        {
            _gitHubToken = value ?? "";
            if (_gitHubToken.Length > 0)
            {
                GitHubTokenDecryptFailed = false;
                PersistedGitHubTokenCipher = null;
            }
        }
    }

    internal void RestoreStoredGitHubToken(string plain, bool decryptFailed, string? cipher)
    {
        _gitHubToken = plain ?? "";
        GitHubTokenDecryptFailed = decryptFailed;
        PersistedGitHubTokenCipher = cipher;
    }

    public AiAgentSettings Clone()
    {
        var copy = new AiAgentSettings
        {
            RepositoryUrl = RepositoryUrl,
            EnableTools = EnableTools,
            Permissions = (Permissions ?? new AiToolPermissions()).Clone(),
            Mcp = (Mcp ?? new McpServerSettings()).Clone()
        };
        copy.RestoreStoredGitHubToken(_gitHubToken, GitHubTokenDecryptFailed, PersistedGitHubTokenCipher);
        return copy;
    }
}

public sealed class DiagnosticSkill
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = "";
    public string Scope { get; init; } = AiSkillScope.General;
    public int Priority { get; init; }
    public bool AlwaysOn { get; init; }
    public IReadOnlyList<string> Triggers { get; init; } = [];
    public string Body { get; init; } = "";
    public string Markdown { get; init; } = "";
    public string? SourcePath { get; init; }
    public bool IsCustom { get; init; }
}

public sealed class SkillMatch
{
    public required DiagnosticSkill Skill { get; init; }
    public int Score { get; init; }
    public string Reason { get; init; } = "";
    public IReadOnlyList<string> MatchedKeywords { get; init; } = [];
}

public sealed class DiagnosticContext
{
    public string HostOs { get; init; } = "";
    public string DotNetRuntime { get; init; } = "";
    public bool IsElevated { get; init; }
    public string AppVersion { get; init; } = "";
    public string? ShadowBotRoot { get; init; }
    public string? VolumeRoot { get; init; }
    public string? VolumeFileSystem { get; init; }
    public long? VolumeFreeBytes { get; init; }
    public string SafeMetadata { get; init; } = "";
    public string TargetError { get; init; } = "";
    public string RecentLogs { get; init; } = "";
    public string SanitizedContextPreview { get; init; } = "";
}

public sealed class DiagnosticPrompts
{
    public required string SystemPrompt { get; init; }
    public required string UserPrompt { get; init; }
    public required string SanitizedContextPreview { get; init; }
}

public sealed class AiBuiltModelsRequest
{
    public required string Url { get; init; }
    public required IReadOnlyList<AiHeader> Headers { get; init; }
    public required AiApiProtocol Protocol { get; init; }
}

public sealed class AiDiscoveredModel
{
    public required string Id { get; init; }
    public string? DisplayName { get; init; }
    public string? OwnedBy { get; init; }
    public string? Description { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public int? InputTokenLimit { get; init; }
    public int? OutputTokenLimit { get; init; }
    public IReadOnlyList<string> SupportedMethods { get; init; } = [];
    public bool IsChatCapable { get; init; } = true;

    public static string? FormatTokenCount(int? tokens)
    {
        if (tokens is null || tokens <= 0) return null;
        var value = tokens.Value;
        if (value >= 1_000_000)
        {
            if (value % 1_000_000 == 0) return (value / 1_000_000).ToString(System.Globalization.CultureInfo.InvariantCulture) + "M";
            if (value % 1_048_576 == 0) return (value / 1_048_576).ToString(System.Globalization.CultureInfo.InvariantCulture) + "M";
            var m = Math.Round(value / 1_000_000.0, 1);
            return m.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "M";
        }
        if (value >= 1_000)
        {
            if (value % 1_000 == 0) return (value / 1_000).ToString(System.Globalization.CultureInfo.InvariantCulture) + "K";
            if (value % 1024 == 0) return (value / 1024).ToString(System.Globalization.CultureInfo.InvariantCulture) + "K";
            var k = Math.Round(value / 1_000.0, 0);
            return k.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + "K";
        }
        return value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
}

public sealed class AiModelsPage
{
    public bool Success { get; init; }
    public IReadOnlyList<AiDiscoveredModel> Models { get; init; } = [];
    public string? NextCursor { get; init; }
    public string? ErrorMessage { get; init; }
    public int? HttpStatus { get; init; }
    public AiProtocolError? Error { get; init; }
}

public sealed class AiModelListResult
{
    public bool Success { get; init; }
    public AiApiProtocol Protocol { get; init; }
    public string EndpointUrl { get; init; } = "";
    public IReadOnlyList<AiDiscoveredModel> Models { get; init; } = [];
    public bool Truncated { get; init; }
    public int? HttpStatus { get; init; }
    public long ElapsedMs { get; init; }
    public string? ErrorMessage { get; init; }
    public AiProtocolError? Error { get; init; }

    public static AiModelListResult Fail(AiApiProtocol protocol, string endpointUrl, string message, int? httpStatus = null, long elapsedMs = 0, AiProtocolError? error = null)
    {
        return new AiModelListResult
        {
            Success = false,
            Protocol = protocol,
            EndpointUrl = endpointUrl,
            ErrorMessage = message,
            HttpStatus = httpStatus,
            ElapsedMs = elapsedMs,
            Error = error
        };
    }
}

public enum AiModelProbeState
{
    NotProbed,
    Probing,
    Available,
    Unavailable
}

public sealed class AiModelProbeResult
{
    public required string ModelId { get; init; }
    public AiApiProtocol Protocol { get; init; }
    public bool Available { get; init; }
    public long ElapsedMs { get; init; }
    public int? HttpStatus { get; init; }
    public string Summary { get; init; } = "";
    public string? ErrorMessage { get; init; }
    public string? Hint { get; init; }
}

public sealed class AiProtocolDetectAttempt
{
    public required AiApiProtocol Protocol { get; init; }
    public required string EndpointUrl { get; init; }
    public bool Success { get; init; }
    public int? HttpStatus { get; init; }
    public int ModelCount { get; init; }
    public long ElapsedMs { get; init; }
    public string? ErrorMessage { get; init; }
}

public sealed class AiProtocolDetectResult
{
    public bool Success { get; init; }
    public AiApiProtocol? DetectedProtocol { get; init; }
    public AiModelListResult? ListResult { get; init; }
    public IReadOnlyList<AiProtocolDetectAttempt> Attempts { get; init; } = [];
    public string Summary { get; init; } = "";
}
