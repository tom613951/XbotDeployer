using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace XbotDeployer.Core.Ai;

/// <summary>
/// %AppData%\XbotDeployer\ai_config.json。API Key 以 dpapi: + 当前用户 DPAPI 落盘。
/// 解密失败时内存中的 Key 为空，并保留旧密文，保存不会把密钥抹掉。
/// </summary>
public sealed class AiConfigStore
{
    private readonly object _gate = new();
    private readonly string _configPath;

    public AiConfigStore(string? configPathOverride = null)
    {
        _configPath = string.IsNullOrWhiteSpace(configPathOverride)
            ? DefaultConfigPath()
            : Path.GetFullPath(configPathOverride);
    }

    public string ConfigPath => _configPath;

    public bool HasKeyDecryptWarning { get; private set; }

    public string? KeyDecryptWarning { get; private set; }

    public static string DefaultConfigPath()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "XbotDeployer");
        return Path.Combine(dir, "ai_config.json");
    }

    public AiConfigData Load()
    {
        lock (_gate)
        {
            HasKeyDecryptWarning = false;
            KeyDecryptWarning = null;
            if (!File.Exists(_configPath)) return new AiConfigData();

            string json;
            try
            {
                json = File.ReadAllText(_configPath, Encoding.UTF8);
            }
            catch (IOException)
            {
                throw;
            }

            if (string.IsNullOrWhiteSpace(json)) return new AiConfigData();

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(json);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("ai_config.json 不是合法 JSON，已停止读取以免覆盖原文件。", ex);
            }

            using (doc)
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidDataException("ai_config.json 根节点必须是 JSON 对象。");
                }

                return ReadConfig(doc.RootElement);
            }
        }
    }

    public void Save(AiConfigData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        lock (_gate)
        {
            var dir = Path.GetDirectoryName(_configPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var json = WriteConfig(data);
            var tmp = _configPath + ".tmp";
            File.WriteAllText(tmp, json, CommonUtil.Utf8NoBom);
            try
            {
                File.Move(tmp, _configPath, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(tmp)) File.Delete(tmp);
                }
                catch (IOException)
                {
                }

                throw;
            }
        }
    }

    private AiConfigData ReadConfig(JsonElement root)
    {
        var data = new AiConfigData();
        if (root.TryGetProperty("schemaVersion", out var ver) && ver.TryGetInt32(out var n))
        {
            data.SchemaVersion = n;
        }

        if (root.TryGetProperty("activeProfileId", out var active) && active.ValueKind == JsonValueKind.String)
        {
            data.ActiveProfileId = active.GetString();
        }

        var failed = 0;
        if (root.TryGetProperty("profiles", out var profiles) && profiles.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in profiles.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var profile = ReadProfile(item, ref failed);
                if (profile is not null) data.Profiles.Add(profile);
            }
        }

        if (root.TryGetProperty("agent", out var agentEl) && agentEl.ValueKind == JsonValueKind.Object)
        {
            data.Agent = ReadAgentSettings(agentEl, ref failed);
        }

        if (failed > 0)
        {
            HasKeyDecryptWarning = true;
            KeyDecryptWarning = $"{failed} 个密钥/令牌无法用当前 Windows 用户解密，已留空且不会在下次保存时删除原密文。";
        }

        return data;
    }

    private static AiModelProfile? ReadProfile(JsonElement item, ref int failed)
    {
        var profile = AiModelProfile.CreateBlank();
        profile.Id = ReadString(item, "id") is { Length: > 0 } id ? id : Guid.NewGuid().ToString("N");
        profile.Name = ReadString(item, "name") ?? "";
        profile.Protocol = ReadProtocol(item);
        profile.BaseUrl = ReadString(item, "baseUrl") ?? "";
        profile.Model = ReadString(item, "model") ?? "";
        profile.CustomHeaders = ReadString(item, "customHeaders") ?? "";
        profile.TimeoutSeconds = ReadInt(item, "timeoutSeconds") ?? AiProtocolDefaults.DefaultTimeoutSeconds;
        profile.EnableStreaming = !item.TryGetProperty("enableStreaming", out var stream) || stream.ValueKind != JsonValueKind.False;
        profile.MaxOutputTokens = ReadNullableInt(item, "maxOutputTokens");
        var contextWindow = ReadNullableInt(item, "contextWindowTokens");
        profile.ContextWindowTokens = contextWindow is > 0 ? contextWindow : null;

        var stored = ReadString(item, "apiKey") ?? "";
        if (stored.StartsWith(AiProtocolDefaults.DpapiPrefix, StringComparison.Ordinal))
        {
            var plain = TryUnprotect(stored);
            if (plain is null)
            {
                failed++;
                profile.RestoreStoredKey("", decryptFailed: true, cipher: stored);
            }
            else
            {
                profile.RestoreStoredKey(plain, decryptFailed: false, cipher: null);
            }
        }
        else
        {
            profile.RestoreStoredKey(stored, decryptFailed: false, cipher: null);
        }

        return profile;
    }

    private static string? TryUnprotect(string stored)
    {
        try
        {
            var raw = Convert.FromBase64String(stored[AiProtocolDefaults.DpapiPrefix.Length..]);
            var plain = CommonUtil.UnprotectCurrentUser(raw);
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex) when (ex is FormatException or System.ComponentModel.Win32Exception or ArgumentException or DecoderFallbackException)
        {
            return null;
        }
    }

    private static string WriteConfig(AiConfigData data)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
        {
            Indented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", data.SchemaVersion <= 0 ? 1 : data.SchemaVersion);
            if (string.IsNullOrEmpty(data.ActiveProfileId)) writer.WriteNull("activeProfileId");
            else writer.WriteString("activeProfileId", data.ActiveProfileId);
            writer.WriteStartArray("profiles");
            foreach (var profile in data.Profiles ?? [])
            {
                WriteProfile(writer, profile);
            }

            writer.WriteEndArray();
            WriteAgentSettings(writer, data.Agent ?? new AiAgentSettings());
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteProfile(Utf8JsonWriter writer, AiModelProfile profile)
    {
        writer.WriteStartObject();
        writer.WriteString("id", string.IsNullOrWhiteSpace(profile.Id) ? Guid.NewGuid().ToString("N") : profile.Id);
        writer.WriteString("name", profile.Name ?? "");
        writer.WriteString("protocol", profile.Protocol.ToString());
        writer.WriteString("baseUrl", profile.BaseUrl ?? "");
        writer.WriteString("apiKey", ProtectForDisk(profile));
        writer.WriteString("model", profile.Model ?? "");
        if (profile.MaxOutputTokens is int maxTokens) writer.WriteNumber("maxOutputTokens", maxTokens);
        else writer.WriteNull("maxOutputTokens");
        if (profile.ContextWindowTokens is int window && window > 0) writer.WriteNumber("contextWindowTokens", window);
        else writer.WriteNull("contextWindowTokens");
        writer.WriteString("customHeaders", profile.CustomHeaders ?? "");
        writer.WriteNumber("timeoutSeconds", profile.TimeoutSeconds);
        writer.WriteBoolean("enableStreaming", profile.EnableStreaming);
        writer.WriteEndObject();
    }

    private static AiAgentSettings ReadAgentSettings(JsonElement el, ref int failed)
    {
        var agent = new AiAgentSettings
        {
            RepositoryUrl = ReadString(el, "repositoryUrl") is { Length: > 0 } url ? url : AiProtocolDefaults.DefaultRepositoryUrl,
            EnableTools = !el.TryGetProperty("enableTools", out var et) || et.ValueKind != JsonValueKind.False
        };
        if (el.TryGetProperty("permissions", out var permEl) && permEl.ValueKind == JsonValueKind.Object)
        {
            agent.Permissions.AllowReadLocal = ReadBool(permEl, "allowReadLocal", true);
            agent.Permissions.AllowReadGitHub = ReadBool(permEl, "allowReadGitHub", true);
            agent.Permissions.AllowLocalWrite = ReadBool(permEl, "allowLocalWrite", false);
            agent.Permissions.AllowGitHubWrite = ReadBool(permEl, "allowGitHubWrite", false);
            if (ReadInt(permEl, "maxToolRounds") is int mr) agent.Permissions.MaxToolRounds = Math.Clamp(mr, 1, 20);
        }
        var (ghPlain, ghFail, ghCipher) = ReadProtectedSecret(el, "gitHubToken", ref failed);
        agent.RestoreStoredGitHubToken(ghPlain, ghFail, ghCipher);

        if (el.TryGetProperty("mcp", out var mcpEl) && mcpEl.ValueKind == JsonValueKind.Object)
        {
            agent.Mcp.Enabled = ReadBool(mcpEl, "enabled", false);
            if (ReadInt(mcpEl, "port") is int port && port is >= 1 and <= 65535) agent.Mcp.Port = port;
            var (tokPlain, tokFail, tokCipher) = ReadProtectedSecret(mcpEl, "authToken", ref failed);
            agent.Mcp.RestoreStoredAuthToken(tokPlain, tokFail, tokCipher);
        }
        return agent;
    }

    private static void WriteAgentSettings(Utf8JsonWriter writer, AiAgentSettings agent)
    {
        writer.WritePropertyName("agent");
        writer.WriteStartObject();
        writer.WriteString("repositoryUrl", string.IsNullOrWhiteSpace(agent.RepositoryUrl) ? AiProtocolDefaults.DefaultRepositoryUrl : agent.RepositoryUrl.Trim());
        writer.WriteBoolean("enableTools", agent.EnableTools);
        writer.WriteString("gitHubToken", ProtectSecret(agent.GitHubToken, agent.GitHubTokenDecryptFailed, agent.PersistedGitHubTokenCipher));
        var p = agent.Permissions ?? new AiToolPermissions();
        writer.WritePropertyName("permissions");
        writer.WriteStartObject();
        writer.WriteBoolean("allowReadLocal", p.AllowReadLocal);
        writer.WriteBoolean("allowReadGitHub", p.AllowReadGitHub);
        writer.WriteBoolean("allowLocalWrite", p.AllowLocalWrite);
        writer.WriteBoolean("allowGitHubWrite", p.AllowGitHubWrite);
        writer.WriteNumber("maxToolRounds", Math.Clamp(p.MaxToolRounds, 1, 20));
        writer.WriteEndObject();
        var m = agent.Mcp ?? new McpServerSettings();
        writer.WritePropertyName("mcp");
        writer.WriteStartObject();
        writer.WriteBoolean("enabled", m.Enabled);
        writer.WriteNumber("port", m.Port is >= 1 and <= 65535 ? m.Port : AiProtocolDefaults.DefaultMcpPort);
        writer.WriteString("authToken", ProtectSecret(m.AuthToken, m.AuthTokenDecryptFailed, m.PersistedAuthTokenCipher));
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static (string Plain, bool Failed, string? Cipher) ReadProtectedSecret(JsonElement el, string prop, ref int failed)
    {
        var stored = ReadString(el, prop) ?? "";
        if (stored.StartsWith(AiProtocolDefaults.DpapiPrefix, StringComparison.Ordinal))
        {
            var plain = TryUnprotect(stored);
            if (plain is null)
            {
                failed++;
                return ("", true, stored);
            }
            return (plain, false, null);
        }
        return (stored, false, null);
    }

    private static string ProtectSecret(string? plain, bool decryptFailed, string? oldCipher)
    {
        if (!string.IsNullOrEmpty(plain))
        {
            var cipher = CommonUtil.ProtectCurrentUser(Encoding.UTF8.GetBytes(plain));
            return AiProtocolDefaults.DpapiPrefix + Convert.ToBase64String(cipher);
        }
        if (decryptFailed && !string.IsNullOrEmpty(oldCipher))
        {
            return oldCipher;
        }
        return "";
    }

    private static bool ReadBool(JsonElement el, string prop, bool fallback)
    {
        if (!el.TryGetProperty(prop, out var v)) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => fallback
        };
    }

    private static string ProtectForDisk(AiModelProfile profile)
        => ProtectSecret(profile.ApiKey, profile.ApiKeyDecryptFailed, profile.PersistedApiKeyCipher);

    private static AiApiProtocol ReadProtocol(JsonElement item)
    {
        if (!item.TryGetProperty("protocol", out var value)) return AiApiProtocol.OpenAiChatCompletions;
        if (value.ValueKind == JsonValueKind.String
            && Enum.TryParse<AiApiProtocol>(value.GetString(), ignoreCase: true, out var parsed))
        {
            return parsed;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && Enum.IsDefined(typeof(AiApiProtocol), n))
        {
            return (AiApiProtocol)n;
        }

        return AiApiProtocol.OpenAiChatCompletions;
    }

    private static string? ReadString(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return null;
        return value.GetString();
    }

    private static int? ReadInt(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var n))
        {
            return null;
        }

        return n;
    }

    private static int? ReadNullableInt(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : null;
    }

}