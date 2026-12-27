using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using XbotDeployer.Core.Ai;

namespace XbotDeployer.Tests;

public static class AiTests
{
    private static readonly string[] ForbiddenVendorTokens =
    [
        "gpt-",
        "claude-",
        "gemini-",
        "deepseek-",
        "api.openai.com",
        "api.anthropic.com",
        "generativelanguage.googleapis.com"
    ];

    public static void RunAll(Action<string, bool> check)
    {
        ArgumentNullException.ThrowIfNull(check);
        TestZeroPresetTemplatesAndBlankDefaults(check);
        TestDpapiConfigStorePersistence(check);
        TestBaseUrlNormalization(check);
        TestOpenAiChatCompletionsCodec(check);
        TestOpenAiResponsesCodec(check);
        TestAnthropicMessagesCodec(check);
        TestGeminiApiCodec(check);
        TestSseStreamParser(check);
        TestAiClientEndToEndAsync(check).GetAwaiter().GetResult();
        TestLogSanitizer(check);
        TestSkillsRouterAndContextCollector(check);
        TestModelsUrlNormalizationAndParsing(check);
        TestModelDiscoveryAndProbingAsync(check).GetAwaiter().GetResult();
        TestBugFixRegressions(check).GetAwaiter().GetResult();
    }

    // 1. Zero Preset Templates & Blank Defaults
    private static void TestZeroPresetTemplatesAndBlankDefaults(Action<string, bool> check)
    {
        var blank = AiModelProfile.CreateBlank();
        check("AiModelProfile.CreateBlank initializes blank fields and safe defaults",
            !string.IsNullOrWhiteSpace(blank.Id)
            && blank.Name == ""
            && blank.Protocol == AiApiProtocol.OpenAiChatCompletions
            && blank.BaseUrl == ""
            && blank.ApiKey == ""
            && blank.Model == ""
            && blank.CustomHeaders == ""
            && blank.MaxOutputTokens is null
            && blank.ContextWindowTokens is null
            && blank.TimeoutSeconds == 120
            && blank.EnableStreaming
            && !blank.ApiKeyDecryptFailed);

        var dir = NewTempDir();
        try
        {
            var configPath = Path.Combine(dir, "ai_config.json");
            var store = new AiConfigStore(configPath);
            var fresh = store.Load();
            check("AiConfigStore.Load on missing file returns empty config",
                fresh.Profiles.Count == 0
                && fresh.ActiveProfileId is null
                && fresh.ActiveProfile is null
                && fresh.SchemaVersion == 1
                && !store.HasKeyDecryptWarning
                && store.KeyDecryptWarning is null);

            fresh.Profiles.Add(blank);
            store.Save(fresh);
            var rawJson = File.ReadAllText(configPath, Encoding.UTF8);
            var blankBlob = string.Join("\n", blank.Name, blank.BaseUrl, blank.ApiKey, blank.Model, blank.CustomHeaders, rawJson);
            check("Blank profile and default config contain zero vendor hostnames or model prefixes",
                ForbiddenVendorTokens.All(token => !blankBlob.Contains(token, StringComparison.OrdinalIgnoreCase)));
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    // 2. DPAPI AiConfigStore Persistence & Edge Cases
    private static void TestDpapiConfigStorePersistence(Action<string, bool> check)
    {
        var dir = NewTempDir();
        try
        {
            var configPath = Path.Combine(dir, "nested", "ai_config.json");
            const string secretKey = "custom-secret-key-9876543210";
            const string secondSecret = "second-secret-key-abcdef1234";

            var p1 = AiModelProfile.CreateBlank();
            p1.Name = "Profile One";
            p1.Protocol = AiApiProtocol.OpenAiResponses;
            p1.BaseUrl = "https://example.invalid/v1";
            p1.ApiKey = secretKey;
            p1.Model = "custom-model-1";
            p1.MaxOutputTokens = 2048;
            p1.ContextWindowTokens = 128000;
            p1.CustomHeaders = "X-Trace: alpha\nX-Tenant = beta";
            p1.TimeoutSeconds = 90;
            p1.EnableStreaming = false;

            var p2 = AiModelProfile.CreateBlank();
            p2.Name = "Profile Two";
            p2.Protocol = AiApiProtocol.GeminiApi;
            p2.BaseUrl = "https://proxy.example/v1beta";
            p2.ApiKey = secondSecret;
            p2.Model = "custom-model-2";
            p2.MaxOutputTokens = null;
            p2.ContextWindowTokens = null;
            p2.CustomHeaders = "";
            p2.TimeoutSeconds = 120;
            p2.EnableStreaming = true;

            var store = new AiConfigStore(configPath);
            var initial = new AiConfigData
            {
                ActiveProfileId = p2.Id,
                Profiles = [p1, p2]
            };
            store.Save(initial);

            var rawBytes = File.ReadAllBytes(configPath);
            var rawText = Encoding.UTF8.GetString(rawBytes);
            using (var doc = ParseJson(rawText))
            {
                var profilesJson = doc.RootElement.GetProperty("profiles");
                var diskKey1 = profilesJson[0].GetProperty("apiKey").GetString() ?? "";
                var diskKey2 = profilesJson[1].GetProperty("apiKey").GetString() ?? "";
                check("AiConfigStore writes UTF-8 no-BOM JSON with dpapi ciphertext, contextWindowTokens, and never plaintext or temperature",
                    rawBytes.Length > 0
                    && rawBytes[0] == (byte)'{'
                    && diskKey1.StartsWith(AiProtocolDefaults.DpapiPrefix, StringComparison.Ordinal)
                    && diskKey2.StartsWith(AiProtocolDefaults.DpapiPrefix, StringComparison.Ordinal)
                    && profilesJson[0].GetProperty("contextWindowTokens").GetInt32() == 128000
                    && profilesJson[1].GetProperty("contextWindowTokens").ValueKind == JsonValueKind.Null
                    && !profilesJson[0].TryGetProperty("temperature", out _)
                    && !profilesJson[1].TryGetProperty("temperature", out _)
                    && !rawText.Contains(secretKey, StringComparison.Ordinal)
                    && !rawText.Contains(secondSecret, StringComparison.Ordinal));
            }

            var readerStore = new AiConfigStore(configPath);
            var loaded = readerStore.Load();
            check("AiConfigStore round-trips multi-profile config, DPAPI keys, nulls, and custom headers",
                !readerStore.HasKeyDecryptWarning
                && loaded.Profiles.Count == 2
                && loaded.ActiveProfileId == p2.Id
                && loaded.ActiveProfile?.Id == p2.Id
                && loaded.Profiles[0].Name == "Profile One"
                && loaded.Profiles[0].Protocol == AiApiProtocol.OpenAiResponses
                && loaded.Profiles[0].ApiKey == secretKey
                && !loaded.Profiles[0].ApiKeyDecryptFailed
                && loaded.Profiles[0].MaxOutputTokens == 2048
                && loaded.Profiles[0].ContextWindowTokens == 128000
                && loaded.Profiles[0].CustomHeaders == "X-Trace: alpha\nX-Tenant = beta"
                && loaded.Profiles[0].TimeoutSeconds == 90
                && !loaded.Profiles[0].EnableStreaming
                && loaded.Profiles[1].Protocol == AiApiProtocol.GeminiApi
                && loaded.Profiles[1].ApiKey == secondSecret
                && loaded.Profiles[1].MaxOutputTokens is null
                && loaded.Profiles[1].ContextWindowTokens is null
                && loaded.Profiles[1].EnableStreaming);

            var clonedP1 = loaded.Profiles[0].Clone();
            var clonedP2 = loaded.Profiles[1].Clone();
            clonedP1.ContextWindowTokens = 8192;
            check("AiModelProfile.Clone copies ContextWindowTokens independently",
                loaded.Profiles[0].ContextWindowTokens == 128000
                && clonedP1.ContextWindowTokens == 8192
                && clonedP2.ContextWindowTokens is null);

            // Corrupt dpapi ciphertext on disk: load warns and preserves original ciphertext across Save
            const string corruptCipher = "dpapi:QUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFB";
            var corruptPath = Path.Combine(dir, "corrupt_key.json");
            var corruptJson = """
            {
              "schemaVersion": 1,
              "activeProfileId": "p-corrupt",
              "profiles": [
                {
                  "id": "p-corrupt",
                  "name": "Migrated Profile",
                  "protocol": "AnthropicMessages",
                  "baseUrl": "https://example.invalid",
                  "apiKey": "dpapi:QUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFB",
                  "model": "custom-model-1",
                  "maxOutputTokens": null,
                  "temperature": 0.7,
                  "customHeaders": "",
                  "timeoutSeconds": 120,
                  "enableStreaming": true
                }
              ]
            }
            """;
            File.WriteAllText(corruptPath, corruptJson, new UTF8Encoding(false));

            var corruptStore = new AiConfigStore(corruptPath);
            var corruptLoaded = corruptStore.Load();
            var corruptProfile = corruptLoaded.Profiles[0];
            check("Corrupt dpapi ciphertext sets warning and leaves runtime ApiKey empty",
                corruptStore.HasKeyDecryptWarning
                && !string.IsNullOrEmpty(corruptStore.KeyDecryptWarning)
                && corruptProfile.ApiKeyDecryptFailed
                && corruptProfile.ApiKey == ""
                && corruptProfile.PersistedApiKeyCipher == corruptCipher);

            // Clone preserves undecryptable cipher metadata
            var clonedCorrupt = corruptProfile.Clone();
            check("AiModelProfile.Clone preserves decrypt-failed flag and persisted cipher",
                clonedCorrupt.ApiKeyDecryptFailed
                && clonedCorrupt.PersistedApiKeyCipher == corruptCipher
                && clonedCorrupt.ApiKey == "");

            // Saving without touching ApiKey must preserve original dpapi ciphertext
            corruptProfile.Name = "Renamed Profile";
            corruptStore.Save(corruptLoaded);
            using (var doc = ParseJson(File.ReadAllText(corruptPath, Encoding.UTF8)))
            {
                var profileJson = doc.RootElement.GetProperty("profiles")[0];
                var preserved = profileJson.GetProperty("apiKey").GetString();
                var renamed = profileJson.GetProperty("name").GetString();
                check("Saving profile with undecryptable key preserves original dpapi ciphertext on disk and drops legacy temperature",
                    preserved == corruptCipher
                    && renamed == "Renamed Profile"
                    && !profileJson.TryGetProperty("temperature", out _)
                    && profileJson.GetProperty("contextWindowTokens").ValueKind == JsonValueKind.Null);
            }

            // ClearApiKey removes retained ciphertext and writes empty apiKey to disk
            corruptProfile.ClearApiKey();
            corruptStore.Save(corruptLoaded);
            using (var doc = ParseJson(File.ReadAllText(corruptPath, Encoding.UTF8)))
            {
                var cleared = doc.RootElement.GetProperty("profiles")[0].GetProperty("apiKey").GetString();
                check("ClearApiKey + Save removes retained encrypted key from disk",
                    cleared == "" && !corruptProfile.ApiKeyDecryptFailed && corruptProfile.PersistedApiKeyCipher is null);
            }

            var afterClear = corruptStore.Load();
            check("Reloading after ClearApiKey clears warning and keeps ApiKey empty",
                !corruptStore.HasKeyDecryptWarning && afterClear.Profiles[0].ApiKey == "");

            // Legacy JSON containing temperature=0.7 loads cleanly and strips temperature on re-save
            var legacyPath = Path.Combine(dir, "legacy_temperature.json");
            const string legacyJson = """
            {
              "schemaVersion": 1,
              "activeProfileId": "p-legacy",
              "profiles": [
                {
                  "id": "p-legacy",
                  "name": "Legacy Profile",
                  "protocol": "OpenAiChatCompletions",
                  "baseUrl": "https://example.invalid/v1",
                  "apiKey": "plain-legacy-key",
                  "model": "custom-model-legacy",
                  "maxOutputTokens": 1024,
                  "temperature": 0.7,
                  "customHeaders": "",
                  "timeoutSeconds": 60,
                  "enableStreaming": true
                }
              ]
            }
            """;
            File.WriteAllText(legacyPath, legacyJson, new UTF8Encoding(false));
            var legacyStore = new AiConfigStore(legacyPath);
            var legacyLoaded = legacyStore.Load();
            legacyStore.Save(legacyLoaded);
            using (var doc = ParseJson(File.ReadAllText(legacyPath, Encoding.UTF8)))
            {
                var pJson = doc.RootElement.GetProperty("profiles")[0];
                check("Legacy JSON with temperature=0.7 loads cleanly and omits temperature when re-saved",
                    legacyLoaded.Profiles.Count == 1
                    && legacyLoaded.Profiles[0].Name == "Legacy Profile"
                    && legacyLoaded.Profiles[0].MaxOutputTokens == 1024
                    && legacyLoaded.Profiles[0].ContextWindowTokens is null
                    && !pJson.TryGetProperty("temperature", out _)
                    && pJson.GetProperty("contextWindowTokens").ValueKind == JsonValueKind.Null);
            }

            // contextWindowTokens accepts any positive integer; zero and negatives normalize to null on load and save
            var badWinPath = Path.Combine(dir, "bad_windows.json");
            const string badWinJson = """
            {
              "schemaVersion": 1,
              "profiles": [
                { "id": "w-neg", "contextWindowTokens": -100 },
                { "id": "w-zero", "contextWindowTokens": 0 },
                { "id": "w-one", "contextWindowTokens": 1 },
                { "id": "w-small", "contextWindowTokens": 128 },
                { "id": "w-std", "contextWindowTokens": 128000 },
                { "id": "w-huge", "contextWindowTokens": 10000001 }
              ]
            }
            """;
            File.WriteAllText(badWinPath, badWinJson, new UTF8Encoding(false));
            var badWinStore = new AiConfigStore(badWinPath);
            var badWinLoaded = badWinStore.Load();
            var nonPositiveNull = badWinLoaded.Profiles[0].ContextWindowTokens is null
                && badWinLoaded.Profiles[1].ContextWindowTokens is null;
            var positivesPreserved = badWinLoaded.Profiles[2].ContextWindowTokens == 1
                && badWinLoaded.Profiles[3].ContextWindowTokens == 128
                && badWinLoaded.Profiles[4].ContextWindowTokens == 128000
                && badWinLoaded.Profiles[5].ContextWindowTokens == 10000001;
            badWinLoaded.Profiles[0].ContextWindowTokens = -5;
            badWinLoaded.Profiles[1].ContextWindowTokens = 0;
            badWinStore.Save(badWinLoaded);
            using (var doc = ParseJson(File.ReadAllText(badWinPath, Encoding.UTF8)))
            {
                var arr = doc.RootElement.GetProperty("profiles");
                check("Positive contextWindowTokens values persist verbatim while zero and negatives become null on load and save",
                    badWinLoaded.Profiles.Count == 6
                    && nonPositiveNull
                    && positivesPreserved
                    && arr[0].GetProperty("contextWindowTokens").ValueKind == JsonValueKind.Null
                    && arr[1].GetProperty("contextWindowTokens").ValueKind == JsonValueKind.Null
                    && arr[2].GetProperty("contextWindowTokens").GetInt32() == 1
                    && arr[3].GetProperty("contextWindowTokens").GetInt32() == 128
                    && arr[4].GetProperty("contextWindowTokens").GetInt32() == 128000
                    && arr[5].GetProperty("contextWindowTokens").GetInt32() == 10000001);
            }

            // Corrupt JSON rejects load instead of silently resetting
            var brokenJsonPath = Path.Combine(dir, "broken.json");
            File.WriteAllText(brokenJsonPath, "{not valid json", new UTF8Encoding(false));
            check("Invalid JSON config throws InvalidDataException",
                Throws<InvalidDataException>(() => new AiConfigStore(brokenJsonPath).Load()));
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    // 3. Base URL Normalization (all 4 protocols)
    private static void TestBaseUrlNormalization(Action<string, bool> check)
    {
        // OpenAI Chat Completions
        check("URL normalize Chat Completions: bare, /v1, subpath, complete, query",
            AiProtocolCodec.NormalizeEndpointUrl(AiApiProtocol.OpenAiChatCompletions, "https://proxy.example", "custom-model-1", false)
                == "https://proxy.example/v1/chat/completions"
            && AiProtocolCodec.NormalizeEndpointUrl(AiApiProtocol.OpenAiChatCompletions, "https://proxy.example/v1/", "custom-model-1", true)
                == "https://proxy.example/v1/chat/completions"
            && AiProtocolCodec.NormalizeEndpointUrl(AiApiProtocol.OpenAiChatCompletions, "https://proxy.example/gateway/ai", "custom-model-1", false)
                == "https://proxy.example/gateway/ai/v1/chat/completions"
            && AiProtocolCodec.NormalizeEndpointUrl(AiApiProtocol.OpenAiChatCompletions, "https://proxy.example/v1/chat/completions", "custom-model-1", true)
                == "https://proxy.example/v1/chat/completions"
            && AiProtocolCodec.NormalizeEndpointUrl(AiApiProtocol.OpenAiChatCompletions, "https://proxy.example/v1?api-version=2026-01", "custom-model-1", false)
                == "https://proxy.example/v1/chat/completions?api-version=2026-01");

        // OpenAI Responses
        check("URL normalize Responses: bare, /v1, subpath, complete, query",
            AiProtocolCodec.NormalizeEndpointUrl(AiApiProtocol.OpenAiResponses, "https://proxy.example", "custom-model-1", false)
                == "https://proxy.example/v1/responses"
            && AiProtocolCodec.NormalizeEndpointUrl(AiApiProtocol.OpenAiResponses, "https://proxy.example/v1", "custom-model-1", true)
                == "https://proxy.example/v1/responses"
            && AiProtocolCodec.NormalizeEndpointUrl(AiApiProtocol.OpenAiResponses, "https://proxy.example/gateway/ai", "custom-model-1", false)
                == "https://proxy.example/gateway/ai/v1/responses"
            && AiProtocolCodec.NormalizeEndpointUrl(AiApiProtocol.OpenAiResponses, "https://proxy.example/v1/responses", "custom-model-1", true)
                == "https://proxy.example/v1/responses"
            && AiProtocolCodec.NormalizeEndpointUrl(AiApiProtocol.OpenAiResponses, "https://proxy.example/v1?api-version=2026-05", "custom-model-1", true)
                == "https://proxy.example/v1/responses?api-version=2026-05");

        // Anthropic Messages
        check("URL normalize Anthropic: bare, /v1, subpath, complete, query",
            AiProtocolCodec.NormalizeEndpointUrl(AiApiProtocol.AnthropicMessages, "https://proxy.example", "custom-model-1", false)
                == "https://proxy.example/v1/messages"
            && AiProtocolCodec.NormalizeEndpointUrl(AiApiProtocol.AnthropicMessages, "https://proxy.example/v1", "custom-model-1", true)
                == "https://proxy.example/v1/messages"
            && AiProtocolCodec.NormalizeEndpointUrl(AiApiProtocol.AnthropicMessages, "https://proxy.example/gateway/ai", "custom-model-1", false)
                == "https://proxy.example/gateway/ai/v1/messages"
            && AiProtocolCodec.NormalizeEndpointUrl(AiApiProtocol.AnthropicMessages, "https://proxy.example/v1/messages", "custom-model-1", true)
                == "https://proxy.example/v1/messages"
            && AiProtocolCodec.NormalizeEndpointUrl(AiApiProtocol.AnthropicMessages, "https://proxy.example/v1?api-version=2026-10-21", "custom-model-1", false)
                == "https://proxy.example/v1/messages?api-version=2026-10-21");

        // Gemini API
        check("URL normalize Gemini: generateContent vs streamGenerateContent?alt=sse, subpath, query, no models/models/",
            AiProtocolCodec.NormalizeEndpointUrl(AiApiProtocol.GeminiApi, "https://proxy.example", "custom-model-1", false)
                == "https://proxy.example/v1beta/models/custom-model-1:generateContent"
            && AiProtocolCodec.NormalizeEndpointUrl(AiApiProtocol.GeminiApi, "https://proxy.example", "custom-model-1", true)
                == "https://proxy.example/v1beta/models/custom-model-1:streamGenerateContent?alt=sse"
            && AiProtocolCodec.NormalizeEndpointUrl(AiApiProtocol.GeminiApi, "https://proxy.example/v1beta", "models/custom-model-1", false)
                == "https://proxy.example/v1beta/models/custom-model-1:generateContent"
            && AiProtocolCodec.NormalizeEndpointUrl(AiApiProtocol.GeminiApi, "https://proxy.example/gateway/ai", "custom-model-1", true)
                == "https://proxy.example/gateway/ai/v1beta/models/custom-model-1:streamGenerateContent?alt=sse"
            && AiProtocolCodec.NormalizeEndpointUrl(AiApiProtocol.GeminiApi, "https://proxy.example/v1beta/models/custom-model-1:generateContent", "custom-model-1", true)
                == "https://proxy.example/v1beta/models/custom-model-1:streamGenerateContent?alt=sse"
            && AiProtocolCodec.NormalizeEndpointUrl(AiApiProtocol.GeminiApi, "https://proxy.example/v1beta/models/custom-model-1:streamGenerateContent?api-version=2&alt=sse", "custom-model-1", false)
                == "https://proxy.example/v1beta/models/custom-model-1:generateContent?api-version=2"
            && AiProtocolCodec.NormalizeEndpointUrl(AiApiProtocol.GeminiApi, "https://proxy.example/v1beta?api-version=2&alt=json", "custom-model-1", true)
                == "https://proxy.example/v1beta/models/custom-model-1:streamGenerateContent?api-version=2&alt=sse");

        // Invalid / non-http URLs and bad Gemini model IDs rejected
        check("URL normalize rejects empty, relative, non-http(s) URLs and bad Gemini model IDs",
            Throws<ArgumentException>(() => AiProtocolCodec.NormalizeEndpointUrl(AiApiProtocol.OpenAiChatCompletions, "", "custom-model-1", false))
            && Throws<ArgumentException>(() => AiProtocolCodec.NormalizeEndpointUrl(AiApiProtocol.OpenAiChatCompletions, "/v1/chat/completions", "custom-model-1", false))
            && Throws<ArgumentException>(() => AiProtocolCodec.NormalizeEndpointUrl(AiApiProtocol.OpenAiResponses, "ftp://proxy.example/v1", "custom-model-1", false))
            && Throws<ArgumentException>(() => AiProtocolCodec.NormalizeEndpointUrl(AiApiProtocol.AnthropicMessages, "file:///C:/secret", "custom-model-1", false))
            && Throws<ArgumentException>(() => AiProtocolCodec.NormalizeEndpointUrl(AiApiProtocol.GeminiApi, "https://proxy.example", "bad/model", false))
            && Throws<ArgumentException>(() => AiProtocolCodec.NormalizeEndpointUrl(AiApiProtocol.GeminiApi, "https://proxy.example", "bad?model", false)));
    }

    // 4. OpenAI Chat Completions (latest spec)
    private static void TestOpenAiChatCompletionsCodec(Action<string, bool> check)
    {
        var profile = new AiModelProfile
        {
            Protocol = AiApiProtocol.OpenAiChatCompletions,
            BaseUrl = "https://example.invalid/v1",
            ApiKey = "test-chat-key",
            Model = "custom-chat-1",
            MaxOutputTokens = 512,
            ContextWindowTokens = 128000
        };
        IReadOnlyList<AiChatMessage> messages =
        [
            new AiChatMessage(AiChatRole.System, "Be precise"),
            new AiChatMessage(AiChatRole.User, "Diagnose error")
        ];

        var streamReq = AiProtocolCodec.BuildRequest(profile, messages, stream: true);
        using (var doc = ParseJson(streamReq.Body))
        {
            var root = doc.RootElement;
            var msgs = root.GetProperty("messages");
            check("Chat Completions request maps system->developer, uses max_completion_tokens, store=false, stream_options.include_usage, and omits temperature/contextWindowTokens",
                streamReq.Url == "https://example.invalid/v1/chat/completions"
                && FindHeader(streamReq.Headers, "Authorization")?.Value == "Bearer test-chat-key"
                && root.GetProperty("model").GetString() == "custom-chat-1"
                && msgs[0].GetProperty("role").GetString() == "developer"
                && msgs[0].GetProperty("content").GetString() == "Be precise"
                && msgs[1].GetProperty("role").GetString() == "user"
                && root.GetProperty("max_completion_tokens").GetInt32() == 512
                && !root.TryGetProperty("max_tokens", out _)
                && !root.TryGetProperty("temperature", out _)
                && !root.TryGetProperty("contextWindowTokens", out _)
                && !root.GetProperty("store").GetBoolean()
                && root.GetProperty("stream").GetBoolean()
                && root.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        }

        // When MaxOutputTokens is null and stream=false, omit them (ContextWindowTokens stays local)
        profile.MaxOutputTokens = null;
        var nonStreamReq = AiProtocolCodec.BuildRequest(profile, messages, stream: false);
        using (var doc = ParseJson(nonStreamReq.Body))
        {
            var root = doc.RootElement;
            check("Chat Completions omits max_completion_tokens, max_tokens, temperature, contextWindowTokens, and stream_options when unset/non-streaming",
                !root.TryGetProperty("max_completion_tokens", out _)
                && !root.TryGetProperty("max_tokens", out _)
                && !root.TryGetProperty("temperature", out _)
                && !root.TryGetProperty("contextWindowTokens", out _)
                && !root.TryGetProperty("stream_options", out _)
                && !root.GetProperty("stream").GetBoolean()
                && !root.GetProperty("store").GetBoolean());
        }

        // Non-streaming response parsing
        const string chatResp = """
        {
          "choices": [
            {
              "index": 0,
              "message": {
                "role": "assistant",
                "content": "Root cause found.",
                "reasoning_content": "Checked port 42500 first.",
                "refusal": null
              },
              "finish_reason": "stop"
            }
          ],
          "usage": {
            "prompt_tokens": 120,
            "completion_tokens": 45,
            "total_tokens": 165,
            "completion_tokens_details": { "reasoning_tokens": 15 }
          }
        }
        """;
        var parsed = AiProtocolCodec.ParseNonStreamingResponse(AiApiProtocol.OpenAiChatCompletions, 200, chatResp);
        check("Chat Completions non-streaming parses text, reasoning_content, usage, and finish_reason",
            parsed.Success
            && parsed.Text == "Root cause found."
            && parsed.Reasoning == "Checked port 42500 first."
            && parsed.FinishReason == "stop"
            && !parsed.Incomplete
            && parsed.Usage is { InputTokens: 120, OutputTokens: 45, TotalTokens: 165, ReasoningTokens: 15 });

        // Streaming SSE parsing including empty choices usage chunk and [DONE]
        var parser = new SseStreamParser(AiApiProtocol.OpenAiChatCompletions);
        var deltas = new List<AiStreamDelta>();
        string[] sseLines =
        [
            "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"Step 1. \"}}]}",
            "",
            "data: {\"choices\":[{\"delta\":{\"content\":\"Fix \"}}]}",
            "",
            "data: {\"choices\":[{\"delta\":{\"content\":\"applied\"},\"finish_reason\":\"stop\"}]}",
            "",
            "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":20,\"completion_tokens\":10,\"total_tokens\":30,\"completion_tokens_details\":{\"reasoning_tokens\":4}}}",
            "",
            "data: [DONE]",
            ""
        ];
        foreach (var line in sseLines) deltas.AddRange(parser.PushLine(line));
        deltas.AddRange(parser.Flush());
        var acc = AiCompletionResult.Accumulate(200, deltas, markInterruptedIfNoTerminal: true);
        check("Chat Completions SSE parses deltas, reasoning_content, empty choices usage chunk, and [DONE] terminal",
            acc.Success
            && !acc.StreamInterrupted
            && acc.Text == "Fix applied"
            && acc.Reasoning == "Step 1. "
            && acc.FinishReason == "stop"
            && acc.Usage is { InputTokens: 20, OutputTokens: 10, TotalTokens: 30, ReasoningTokens: 4 }
            && deltas.Any(d => d.Kind == AiDeltaKind.Finish && d.IsTerminal));

        // Error response parsing (401/400/429 JSON + plain text fallback)
        var err401 = AiProtocolCodec.ParseErrorResponse(AiApiProtocol.OpenAiChatCompletions, 401,
            "{\"error\":{\"message\":\"Invalid API key\",\"type\":\"invalid_request_error\",\"code\":\"invalid_api_key\"}}");
        var err400 = AiProtocolCodec.ParseErrorResponse(AiApiProtocol.OpenAiChatCompletions, 400,
            "{\"error\":{\"message\":\"Unsupported parameter\",\"type\":\"invalid_request_error\",\"param\":\"max_tokens\",\"code\":\"unsupported_parameter\"}}");
        var err429Rate = AiProtocolCodec.ParseErrorResponse(AiApiProtocol.OpenAiChatCompletions, 429,
            "{\"error\":{\"message\":\"Rate limit reached\",\"type\":\"requests\",\"code\":\"rate_limit_exceeded\"}}");
        var err429Quota = AiProtocolCodec.ParseErrorResponse(AiApiProtocol.OpenAiChatCompletions, 429,
            "{\"error\":{\"message\":\"Quota exceeded\",\"type\":\"insufficient_quota\",\"code\":\"insufficient_quota\"}}");
        var errPlain = AiProtocolCodec.ParseErrorResponse(AiApiProtocol.OpenAiChatCompletions, 502,
            "Bad Gateway from upstream proxy");
        check("Chat Completions error parsing handles 401, 400, 429 retryability, and plain-text fallback",
            err401.HttpStatus == 401 && err401.Code == "invalid_api_key" && !err401.Retryable
            && err400.HttpStatus == 400 && err400.Param == "max_tokens" && !err400.Retryable
            && err429Rate.HttpStatus == 429 && err429Rate.Retryable
            && err429Quota.HttpStatus == 429 && !err429Quota.Retryable
            && errPlain.HttpStatus == 502 && errPlain.Retryable && errPlain.Message.Contains("Bad Gateway", StringComparison.Ordinal));
    }

    // 5. OpenAI Responses API (latest spec)
    private static void TestOpenAiResponsesCodec(Action<string, bool> check)
    {
        var profile = new AiModelProfile
        {
            Protocol = AiApiProtocol.OpenAiResponses,
            BaseUrl = "https://example.invalid",
            ApiKey = "test-resp-key",
            Model = "custom-resp-1",
            MaxOutputTokens = 5,
            ContextWindowTokens = 65536
        };
        IReadOnlyList<AiChatMessage> messages =
        [
            new AiChatMessage(AiChatRole.System, "System guidance"),
            new AiChatMessage(AiChatRole.User, "First question"),
            new AiChatMessage(AiChatRole.Assistant, "First answer"),
            new AiChatMessage(AiChatRole.User, "Follow up")
        ];

        var built = AiProtocolCodec.BuildRequest(profile, messages, stream: false);
        using (var doc = ParseJson(built.Body))
        {
            var root = doc.RootElement;
            var input = root.GetProperty("input");
            check("Responses request writes instructions, input_text/output_text items, clamps max_output_tokens>=16, store=false, and omits temperature/contextWindowTokens",
                built.Url == "https://example.invalid/v1/responses"
                && root.GetProperty("model").GetString() == "custom-resp-1"
                && root.GetProperty("instructions").GetString() == "System guidance"
                && input.GetArrayLength() == 3
                && input[0].GetProperty("role").GetString() == "user"
                && input[0].GetProperty("content")[0].GetProperty("type").GetString() == "input_text"
                && input[1].GetProperty("role").GetString() == "assistant"
                && input[1].GetProperty("content")[0].GetProperty("type").GetString() == "output_text"
                && input[2].GetProperty("role").GetString() == "user"
                && root.GetProperty("max_output_tokens").GetInt32() == 16
                && !root.TryGetProperty("max_tokens", out _)
                && !root.TryGetProperty("max_completion_tokens", out _)
                && !root.TryGetProperty("temperature", out _)
                && !root.TryGetProperty("contextWindowTokens", out _)
                && !root.GetProperty("store").GetBoolean());
        }

        // Non-streaming response: extracts from output[] (ignoring SDK-only top-level output_text)
        const string okResp = """
        {
          "status": "completed",
          "output_text": "SDK_ONLY_MUST_BE_IGNORED",
          "output": [
            {
              "type": "reasoning",
              "summary": [ { "type": "summary_text", "text": "Analyzed logs." } ]
            },
            {
              "type": "message",
              "role": "assistant",
              "content": [ { "type": "output_text", "text": "Real wire text" } ]
            }
          ],
          "usage": {
            "input_tokens": 40,
            "output_tokens": 18,
            "total_tokens": 58,
            "output_tokens_details": { "reasoning_tokens": 6 }
          }
        }
        """;
        var okParsed = AiProtocolCodec.ParseNonStreamingResponse(AiApiProtocol.OpenAiResponses, 200, okResp);
        check("Responses non-streaming reads output[] message and reasoning summary without relying on output_text",
            okParsed.Success
            && okParsed.Text == "Real wire text"
            && okParsed.Reasoning == "Analyzed logs."
            && okParsed.Status == "completed"
            && !okParsed.Incomplete
            && okParsed.Usage is { InputTokens: 40, OutputTokens: 18, TotalTokens: 58, ReasoningTokens: 6 });

        const string failedResp = """
        {
          "status": "failed",
          "error": { "code": "server_error", "message": "Model execution failed" },
          "output": []
        }
        """;
        var failParsed = AiProtocolCodec.ParseNonStreamingResponse(AiApiProtocol.OpenAiResponses, 200, failedResp);
        check("Responses HTTP 200 with status=failed is treated as failure",
            !failParsed.Success
            && failParsed.Status == "failed"
            && (failParsed.ErrorMessage ?? "").Contains("Model execution failed", StringComparison.Ordinal));

        const string incompleteResp = """
        {
          "status": "incomplete",
          "incomplete_details": { "reason": "max_output_tokens" },
          "output": [
            { "type": "message", "content": [ { "type": "output_text", "text": "Partial answer" } ] }
          ]
        }
        """;
        var incParsed = AiProtocolCodec.ParseNonStreamingResponse(AiApiProtocol.OpenAiResponses, 200, incompleteResp);
        check("Responses status=incomplete preserves partial text and sets Incomplete=true",
            incParsed.Success
            && incParsed.Incomplete
            && incParsed.Status == "incomplete"
            && incParsed.FinishReason == "max_output_tokens"
            && incParsed.Text == "Partial answer");

        // Streaming SSE: completed (without [DONE]) replaces deltas cleanly via snapshot
        var parser = new SseStreamParser(AiApiProtocol.OpenAiResponses);
        var deltas = new List<AiStreamDelta>();
        string[] completedSse =
        [
            "event: response.created",
            "data: {\"type\":\"response.created\",\"response\":{\"status\":\"in_progress\",\"output\":[]}}",
            "",
            "event: response.reasoning_summary_text.delta",
            "data: {\"type\":\"response.reasoning_summary_text.delta\",\"delta\":\"Check \"}",
            "",
            "event: response.output_text.delta",
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Hello \"}",
            "",
            "event: response.output_text.delta",
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"world\"}",
            "",
            "event: response.completed",
            "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"output\":[{\"type\":\"reasoning\",\"summary\":[{\"type\":\"summary_text\",\"text\":\"Check done\"}]},{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"Hello world\"}]}],\"usage\":{\"input_tokens\":12,\"output_tokens\":8,\"total_tokens\":20,\"output_tokens_details\":{\"reasoning_tokens\":3}}}}",
            ""
        ];
        foreach (var line in completedSse) deltas.AddRange(parser.PushLine(line));
        var completedAcc = AiCompletionResult.Accumulate(200, deltas, markInterruptedIfNoTerminal: true);
        check("Responses SSE completes cleanly on response.completed without [DONE] and deduplicates snapshot text",
            completedAcc.Success
            && !completedAcc.StreamInterrupted
            && completedAcc.Text == "Hello world"
            && completedAcc.Reasoning == "Check done"
            && completedAcc.Usage is { InputTokens: 12, OutputTokens: 8, TotalTokens: 20, ReasoningTokens: 3 });

        // Streaming SSE: incomplete and failed terminal events
        var incDeltas = AiProtocolCodec.ParseSseEvent(AiApiProtocol.OpenAiResponses, "response.incomplete",
            "{\"type\":\"response.incomplete\",\"response\":{\"status\":\"incomplete\",\"incomplete_details\":{\"reason\":\"max_output_tokens\"},\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"Cut off\"}]}]}}");
        var incAcc = AiCompletionResult.Accumulate(200, incDeltas, markInterruptedIfNoTerminal: true);

        var failDeltas = AiProtocolCodec.ParseSseEvent(AiApiProtocol.OpenAiResponses, "response.failed",
            "{\"type\":\"response.failed\",\"response\":{\"status\":\"failed\",\"error\":{\"message\":\"Upstream crashed\"}}}");
        var failAcc = AiCompletionResult.Accumulate(200, failDeltas, markInterruptedIfNoTerminal: true);

        var truncatedDeltas = AiProtocolCodec.ParseSseEvent(AiApiProtocol.OpenAiResponses, "response.output_text.delta",
            "{\"type\":\"response.output_text.delta\",\"delta\":\"Partial\"}");
        var truncatedAcc = AiCompletionResult.Accumulate(200, truncatedDeltas, markInterruptedIfNoTerminal: true);

        check("Responses SSE handles response.incomplete, response.failed, and interrupted stream detection",
            incAcc.Success && incAcc.Incomplete && !incAcc.StreamInterrupted && incAcc.Text == "Cut off"
            && !failAcc.Success && (failAcc.ErrorMessage ?? "").Contains("Upstream crashed", StringComparison.Ordinal)
            && !truncatedAcc.Success && truncatedAcc.StreamInterrupted && truncatedAcc.Text == "Partial");
    }

    // 6. Anthropic Messages API (latest 2026-10-21 spec)
    private static void TestAnthropicMessagesCodec(Action<string, bool> check)
    {
        var profile = new AiModelProfile
        {
            Protocol = AiApiProtocol.AnthropicMessages,
            BaseUrl = "https://example.invalid",
            ApiKey = "test-anth-key",
            Model = "custom-anth-1",
            MaxOutputTokens = null,
            ContextWindowTokens = 200000
        };
        IReadOnlyList<AiChatMessage> messages =
        [
            new AiChatMessage(AiChatRole.System, "Strict rules"),
            new AiChatMessage(AiChatRole.User, "Explain crash")
        ];

        var req = AiProtocolCodec.BuildRequest(profile, messages, stream: false);
        using (var doc = ParseJson(req.Body))
        {
            var root = doc.RootElement;
            var msgs = root.GetProperty("messages");
            check("Anthropic request sends 2026-10-21 header, x-api-key, default max_tokens=4096, top-level system, and NEVER temperature/top_p/top_k/contextWindowTokens",
                req.Url == "https://example.invalid/v1/messages"
                && FindHeader(req.Headers, "anthropic-version")?.Value == "2026-10-21"
                && FindHeader(req.Headers, "x-api-key")?.Value == "test-anth-key"
                && root.GetProperty("max_tokens").GetInt32() == 4096
                && root.GetProperty("system")[0].GetProperty("type").GetString() == "text"
                && root.GetProperty("system")[0].GetProperty("text").GetString() == "Strict rules"
                && msgs.GetArrayLength() == 1
                && msgs[0].GetProperty("role").GetString() == "user"
                && !root.TryGetProperty("temperature", out _)
                && !root.TryGetProperty("top_p", out _)
                && !root.TryGetProperty("top_k", out _)
                && !root.TryGetProperty("contextWindowTokens", out _));
        }

        // CustomHeaders overrides anthropic-version and suppresses x-api-key when Authorization provided
        var customProfile = profile.Clone();
        customProfile.MaxOutputTokens = 1024;
        customProfile.CustomHeaders = "anthropic-version: 2023-06-01\nAuthorization: Bearer custom-bearer";
        var customReq = AiProtocolCodec.BuildRequest(customProfile, messages, stream: true);
        using (var doc = ParseJson(customReq.Body))
        {
            var root = doc.RootElement;
            check("Anthropic CustomHeaders overrides anthropic-version and omits x-api-key when Authorization is set",
                FindHeader(customReq.Headers, "anthropic-version")?.Value == "2023-06-01"
                && CountHeaders(customReq.Headers, "anthropic-version") == 1
                && FindHeader(customReq.Headers, "Authorization")?.Value == "Bearer custom-bearer"
                && FindHeader(customReq.Headers, "x-api-key") is null
                && root.GetProperty("max_tokens").GetInt32() == 1024
                && !root.TryGetProperty("temperature", out _)
                && !root.TryGetProperty("contextWindowTokens", out _));
        }

        // Non-streaming response: thinking + text blocks + usage
        const string anthResp = """
        {
          "type": "message",
          "role": "assistant",
          "content": [
            { "type": "thinking", "thinking": "Verify hardlink inode limit.", "signature": "sig_opaque" },
            { "type": "text", "text": "Found hardlink failure." }
          ],
          "stop_reason": "end_turn",
          "usage": {
            "input_tokens": 35,
            "output_tokens": 22,
            "output_tokens_details": { "thinking_tokens": 9 }
          }
        }
        """;
        var parsed = AiProtocolCodec.ParseNonStreamingResponse(AiApiProtocol.AnthropicMessages, 200, anthResp);
        check("Anthropic non-streaming parses thinking + text blocks, stop_reason, and input/output usage",
            parsed.Success
            && parsed.Reasoning == "Verify hardlink inode limit."
            && parsed.Text == "Found hardlink failure."
            && parsed.FinishReason == "end_turn"
            && !parsed.Incomplete
            && parsed.Usage is { InputTokens: 35, OutputTokens: 22, TotalTokens: 57 });

        // Streaming SSE: message_start, content_block_start, empty+non-empty thinking_delta, text_delta, message_delta, message_stop
        var parser = new SseStreamParser(AiApiProtocol.AnthropicMessages);
        var deltas = new List<AiStreamDelta>();
        string[] anthSse =
        [
            "event: message_start",
            "data: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":25,\"output_tokens\":1}}}",
            "",
            "event: content_block_start",
            "data: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"thinking\",\"thinking\":\"\"}}",
            "",
            "event: content_block_delta",
            "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"thinking_delta\",\"thinking\":\"\"}}",
            "",
            "event: content_block_delta",
            "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"thinking_delta\",\"thinking\":\"Reasoning step\"}}",
            "",
            "event: content_block_delta",
            "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"signature_delta\",\"signature\":\"sig123\"}}",
            "",
            "event: content_block_stop",
            "data: {\"type\":\"content_block_stop\",\"index\":0}",
            "",
            "event: content_block_start",
            "data: {\"type\":\"content_block_start\",\"index\":1,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}",
            "",
            "event: content_block_delta",
            "data: {\"type\":\"content_block_delta\",\"index\":1,\"delta\":{\"type\":\"text_delta\",\"text\":\"Hello \"}}",
            "",
            "event: content_block_delta",
            "data: {\"type\":\"content_block_delta\",\"index\":1,\"delta\":{\"type\":\"text_delta\",\"text\":\"Claude\"}}",
            "",
            "event: message_delta",
            "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":15}}",
            "",
            "event: message_stop",
            "data: {\"type\":\"message_stop\"}",
            ""
        ];
        foreach (var line in anthSse) deltas.AddRange(parser.PushLine(line));
        var emptyThinkingDeltas = AiProtocolCodec.ParseSseEvent(AiApiProtocol.AnthropicMessages, "content_block_delta",
            "{\"type\":\"content_block_delta\",\"delta\":{\"type\":\"thinking_delta\",\"thinking\":\"\"}}");
        var acc = AiCompletionResult.Accumulate(200, deltas, markInterruptedIfNoTerminal: true);
        check("Anthropic SSE handles thinking_delta (ignoring empty), text_delta, message_delta, and message_stop",
            emptyThinkingDeltas.Count == 0
            && acc.Success
            && !acc.StreamInterrupted
            && acc.Reasoning == "Reasoning step"
            && acc.Text == "Hello Claude"
            && acc.FinishReason == "end_turn"
            && acc.Usage?.OutputTokens == 15);

        // Mid-stream error event
        var errDeltas = AiProtocolCodec.ParseSseEvent(AiApiProtocol.AnthropicMessages, "error",
            "{\"type\":\"error\",\"error\":{\"type\":\"overloaded_error\",\"message\":\"Overloaded\"}}");
        var errAcc = AiCompletionResult.Accumulate(200, errDeltas, markInterruptedIfNoTerminal: true);
        check("Anthropic mid-stream error event fails cleanly",
            !errAcc.Success && (errAcc.ErrorMessage ?? "").Contains("Overloaded", StringComparison.Ordinal));
    }

    // 7. Gemini API (generateContent / streamGenerateContent?alt=sse)
    private static void TestGeminiApiCodec(Action<string, bool> check)
    {
        var profile = new AiModelProfile
        {
            Protocol = AiApiProtocol.GeminiApi,
            BaseUrl = "https://example.invalid",
            ApiKey = "test-gemini-key-xyz",
            Model = "models/custom-gem-1",
            MaxOutputTokens = null,
            ContextWindowTokens = 1000000
        };
        IReadOnlyList<AiChatMessage> messages =
        [
            new AiChatMessage(AiChatRole.System, "Check NTFS"),
            new AiChatMessage(AiChatRole.User, "First turn"),
            new AiChatMessage(AiChatRole.Assistant, "Model reply"),
            new AiChatMessage(AiChatRole.User, "Second turn")
        ];

        var req = AiProtocolCodec.BuildRequest(profile, messages, stream: false);
        using (var doc = ParseJson(req.Body))
        {
            var root = doc.RootElement;
            var contents = root.GetProperty("contents");
            check("Gemini request puts key only in x-goog-api-key header, maps roles user/model, omits generationConfig, temperature, and contextWindowTokens when MaxOutputTokens is null",
                req.Url == "https://example.invalid/v1beta/models/custom-gem-1:generateContent"
                && !req.Url.Contains("key=", StringComparison.OrdinalIgnoreCase)
                && !req.Url.Contains("test-gemini-key-xyz", StringComparison.Ordinal)
                && FindHeader(req.Headers, "x-goog-api-key")?.Value == "test-gemini-key-xyz"
                && FindHeader(req.Headers, "Authorization") is null
                && root.GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString() == "Check NTFS"
                && contents.GetArrayLength() == 3
                && contents[0].GetProperty("role").GetString() == "user"
                && contents[1].GetProperty("role").GetString() == "model"
                && contents[2].GetProperty("role").GetString() == "user"
                && !root.TryGetProperty("generationConfig", out _)
                && !root.TryGetProperty("temperature", out _)
                && !root.TryGetProperty("contextWindowTokens", out _));
        }

        // When MaxOutputTokens is set, generationConfig has only maxOutputTokens (no temperature, contextWindowTokens, or thinkingConfig)
        var configured = profile.Clone();
        configured.MaxOutputTokens = 640;
        var streamReq = AiProtocolCodec.BuildRequest(configured, messages, stream: true);
        using (var doc = ParseJson(streamReq.Body))
        {
            var root = doc.RootElement;
            var gen = root.GetProperty("generationConfig");
            check("Gemini streaming uses :streamGenerateContent?alt=sse and emits generationConfig with only maxOutputTokens (no temperature/contextWindowTokens/thinkingConfig)",
                streamReq.Url == "https://example.invalid/v1beta/models/custom-gem-1:streamGenerateContent?alt=sse"
                && !streamReq.Url.Contains("key=", StringComparison.OrdinalIgnoreCase)
                && !root.TryGetProperty("temperature", out _)
                && !root.TryGetProperty("contextWindowTokens", out _)
                && gen.GetProperty("maxOutputTokens").GetInt32() == 640
                && !gen.TryGetProperty("temperature", out _)
                && !gen.TryGetProperty("contextWindowTokens", out _)
                && !gen.TryGetProperty("thinkingConfig", out _)
                && !gen.TryGetProperty("thinkingLevel", out _)
                && !gen.TryGetProperty("thinkingBudget", out _));
        }

        // Non-streaming response: splits thought=true vs normal text + usageMetadata including thoughtsTokenCount
        const string gemResp = """
        {
          "candidates": [
            {
              "content": {
                "role": "model",
                "parts": [
                  { "text": "Inspecting hook file.", "thought": true },
                  { "text": "Hook is missing." }
                ]
              },
              "finishReason": "STOP"
            }
          ],
          "usageMetadata": {
            "promptTokenCount": 30,
            "candidatesTokenCount": 14,
            "thoughtsTokenCount": 8,
            "totalTokenCount": 52
          }
        }
        """;
        var parsed = AiProtocolCodec.ParseNonStreamingResponse(AiApiProtocol.GeminiApi, 200, gemResp);
        check("Gemini non-streaming splits thought parts into Reasoning and parses usageMetadata with thoughtsTokenCount",
            parsed.Success
            && parsed.Reasoning == "Inspecting hook file."
            && parsed.Text == "Hook is missing."
            && parsed.FinishReason == "STOP"
            && !parsed.Incomplete
            && parsed.Usage is { InputTokens: 30, OutputTokens: 14, ReasoningTokens: 8, TotalTokens: 52 });

        // Streaming SSE multi-chunk + clean EOF without [DONE]
        var parser = new SseStreamParser(AiApiProtocol.GeminiApi);
        var deltas = new List<AiStreamDelta>();
        string[] gemSse =
        [
            "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"Plan: \",\"thought\":true}]}}]}",
            "",
            "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"Run \"}]}}]}",
            "",
            "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"verify\"}]},\"finishReason\":\"STOP\"}],\"usageMetadata\":{\"promptTokenCount\":10,\"candidatesTokenCount\":5,\"thoughtsTokenCount\":2,\"totalTokenCount\":17}}",
            ""
        ];
        foreach (var line in gemSse) deltas.AddRange(parser.PushLine(line));
        var acc = AiCompletionResult.Accumulate(200, deltas, markInterruptedIfNoTerminal: false);
        check("Gemini SSE parses multi-chunk data frames and completes cleanly on EOF",
            acc.Success
            && !acc.StreamInterrupted
            && acc.Reasoning == "Plan: "
            && acc.Text == "Run verify"
            && acc.FinishReason == "STOP"
            && acc.Usage is { InputTokens: 10, OutputTokens: 5, ReasoningTokens: 2, TotalTokens: 17 });

        // Gemini HTTP error JSON parsing
        var gemErr = AiProtocolCodec.ParseErrorResponse(AiApiProtocol.GeminiApi, 400,
            "{\"error\":{\"code\":400,\"message\":\"API key not valid\",\"status\":\"INVALID_ARGUMENT\"}}");
        var gemExhausted = AiProtocolCodec.ParseErrorResponse(AiApiProtocol.GeminiApi, 402,
            "{\"error\":{\"code\":402,\"message\":\"Balance depleted\",\"status\":\"RESOURCE_EXHAUSTED\"}}");
        check("Gemini error JSON parses code, gRPC status, message, and retryability",
            gemErr.HttpStatus == 400 && gemErr.Code == "400" && gemErr.Type == "INVALID_ARGUMENT" && !gemErr.Retryable
            && gemErr.Message.Contains("API key not valid", StringComparison.Ordinal)
            && gemExhausted.HttpStatus == 402 && !gemExhausted.Retryable);
    }

    // 8. SseStreamParser framing
    private static void TestSseStreamParser(Action<string, bool> check)
    {
        // CRLF, comments, multi-line data joined with \n, and Flush() without trailing blank line
        var parser = new SseStreamParser(AiApiProtocol.OpenAiChatCompletions);
        var d0 = parser.PushLine(": keepalive ping\r");
        var d1 = parser.PushLine("data: {\"choices\":[{\"delta\":\r");
        var d2 = parser.PushLine(": inline comment");
        var d3 = parser.PushLine("data: {\"content\":\"line-one\"}}]}");
        var d4 = parser.PushLine("\r"); // CRLF empty line dispatches event 1

        // Event 2 with no trailing blank line -> emitted by Flush()
        var d5 = parser.PushLine("data:{\"choices\":[{\"delta\":{\"content\":\"-and-two\"}}]}");
        var flushed = parser.Flush();
        var flushedAgain = parser.Flush();

        check("SseStreamParser handles CRLF, comments, multi-line data join, and Flush() on trailing event",
            d0.Count == 0 && d1.Count == 0 && d2.Count == 0 && d3.Count == 0 && d5.Count == 0
            && d4.Count == 1 && d4[0].Kind == AiDeltaKind.Text && d4[0].Text == "line-one"
            && flushed.Count == 1 && flushed[0].Kind == AiDeltaKind.Text && flushed[0].Text == "-and-two"
            && flushedAgain.Count == 0);

        // Named event: line with LF + Flush via PushLine(null)
        var namedParser = new SseStreamParser(AiApiProtocol.AnthropicMessages);
        namedParser.PushLine("event: content_block_delta");
        namedParser.PushLine("data: {\"delta\":{\"type\":\"text_delta\",\"text\":\"via-event-name\"}}");
        var eofDeltas = namedParser.PushLine(null);
        check("SseStreamParser preserves event: header and dispatches on PushLine(null)",
            eofDeltas.Count == 1 && eofDeltas[0].Kind == AiDeltaKind.Text && eofDeltas[0].Text == "via-event-name");
    }

    // 9. AiClient End-to-End with Mock HttpMessageHandler
    private static async Task TestAiClientEndToEndAsync(Action<string, bool> check)
    {
        IReadOnlyList<AiChatMessage> sampleMessages =
        [
            new AiChatMessage(AiChatRole.System, "Diagnose"),
            new AiChatMessage(AiChatRole.User, "Why failed?")
        ];

        // --- Streaming & non-streaming happy paths for all 4 protocols ---
        await VerifyClientProtocolAsync(check, AiApiProtocol.OpenAiChatCompletions, sampleMessages,
            expectedUrlStream: "https://example.invalid/v1/chat/completions",
            expectedUrlNonStream: "https://example.invalid/v1/chat/completions",
            expectedAuthHeader: ("Authorization", "Bearer key-chat"),
            sseBody: "data: {\"choices\":[{\"delta\":{\"content\":\"Chat \"}}]}\n\n" +
                     "data: {\"choices\":[{\"delta\":{\"content\":\"OK\"},\"finish_reason\":\"stop\"}]}\n\n" +
                     "data: [DONE]\n\n",
            jsonBody: "{\"choices\":[{\"message\":{\"content\":\"Chat OK\"},\"finish_reason\":\"stop\"}]}",
            expectedText: "Chat OK");

        await VerifyClientProtocolAsync(check, AiApiProtocol.OpenAiResponses, sampleMessages,
            expectedUrlStream: "https://example.invalid/v1/responses",
            expectedUrlNonStream: "https://example.invalid/v1/responses",
            expectedAuthHeader: ("Authorization", "Bearer key-resp"),
            sseBody: "event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"delta\":\"Resp \"}\n\n" +
                     "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"Resp OK\"}]}]}}\n\n",
            jsonBody: "{\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"Resp OK\"}]}]}",
            expectedText: "Resp OK");

        await VerifyClientProtocolAsync(check, AiApiProtocol.AnthropicMessages, sampleMessages,
            expectedUrlStream: "https://example.invalid/v1/messages",
            expectedUrlNonStream: "https://example.invalid/v1/messages",
            expectedAuthHeader: ("x-api-key", "key-anth"),
            sseBody: "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"Anth OK\"}}\n\n" +
                     "event: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"}}\n\n" +
                     "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n",
            jsonBody: "{\"type\":\"message\",\"content\":[{\"type\":\"text\",\"text\":\"Anth OK\"}],\"stop_reason\":\"end_turn\"}",
            expectedText: "Anth OK");

        await VerifyClientProtocolAsync(check, AiApiProtocol.GeminiApi, sampleMessages,
            expectedUrlStream: "https://example.invalid/v1beta/models/custom-model-1:streamGenerateContent?alt=sse",
            expectedUrlNonStream: "https://example.invalid/v1beta/models/custom-model-1:generateContent",
            expectedAuthHeader: ("x-goog-api-key", "key-gem"),
            sseBody: "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"Gem \"}]}}]}\n\n" +
                     "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"OK\"}]},\"finishReason\":\"STOP\"}]}\n\n",
            jsonBody: "{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"Gem OK\"}]},\"finishReason\":\"STOP\"}]}",
            expectedText: "Gem OK");

        // --- TestConnectionAsync success & HTTP 401 failure ---
        CapturedRequest? pingCaptured = null;
        using (var okClient = new AiClient(new MockHttpMessageHandler((req, _) =>
        {
            pingCaptured = req;
            return Task.FromResult(JsonResponse(HttpStatusCode.OK,
                "{\"choices\":[{\"message\":{\"content\":\"pong\"},\"finish_reason\":\"stop\"}]}"));
        })))
        {
            var p = new AiModelProfile
            {
                Protocol = AiApiProtocol.OpenAiChatCompletions,
                BaseUrl = "https://example.invalid",
                ApiKey = "ping-key",
                Model = "custom-model-1",
                MaxOutputTokens = 2048,
                EnableStreaming = false
            };
            var pingRes = await okClient.TestConnectionAsync(p);
            using var pingDoc = ParseJson(pingCaptured?.Body ?? "{}");
            check("AiClient.TestConnectionAsync sends ping with capped tokens and succeeds",
                pingRes.Success
                && pingRes.Text == "pong"
                && pingCaptured is not null
                && pingDoc.RootElement.GetProperty("max_completion_tokens").GetInt32() == 16
                && pingDoc.RootElement.GetProperty("messages")[0].GetProperty("content").GetString() == "ping");
        }

        using (var unauthClient = new AiClient(new MockHttpMessageHandler((_, _) =>
            Task.FromResult(JsonResponse(HttpStatusCode.Unauthorized,
                "{\"error\":{\"message\":\"Unauthorized key\",\"type\":\"auth_error\",\"code\":\"invalid_api_key\"}}")))))
        {
            var p = new AiModelProfile
            {
                Protocol = AiApiProtocol.OpenAiChatCompletions,
                BaseUrl = "https://example.invalid",
                ApiKey = "bad-key",
                Model = "custom-model-1",
                EnableStreaming = false
            };
            var failRes = await unauthClient.TestConnectionAsync(p);
            check("AiClient.TestConnectionAsync returns structured HTTP 401 failure",
                !failRes.Success
                && failRes.HttpStatus == 401
                && !failRes.Retryable
                && failRes.Error?.Code == "invalid_api_key"
                && (failRes.ErrorMessage ?? "").Contains("Unauthorized key", StringComparison.Ordinal));
        }

        // --- Missing profile fields fail without sending HTTP ---
        var calledCount = 0;
        using (var validationClient = new AiClient(new MockHttpMessageHandler((_, _) =>
        {
            calledCount++;
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, "{}"));
        })))
        {
            var blankRes = await validationClient.SendAsync(AiModelProfile.CreateBlank(), sampleMessages);
            check("AiClient rejects blank profile before dispatching HTTP",
                !blankRes.Success && calledCount == 0);
        }

        // --- Caller CancellationToken throws OperationCanceledException ---
        using (var cancelClient = new AiClient(new MockHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return JsonResponse(HttpStatusCode.OK, "{}");
        })))
        {
            var p = new AiModelProfile
            {
                Protocol = AiApiProtocol.OpenAiChatCompletions,
                BaseUrl = "https://example.invalid",
                ApiKey = "cancel-key",
                Model = "custom-model-1",
                EnableStreaming = false
            };
            using var cts = new CancellationTokenSource();
            cts.CancelAfter(30);
            var threwCancel = await ThrowsAsync<OperationCanceledException>(() => cancelClient.SendAsync(p, sampleMessages, cts.Token));
            check("AiClient rethrows OperationCanceledException when caller cancels", threwCancel);
        }

        // --- Request timeout returns failed AiCompletionResult cleanly ---
        var timeoutTokenCancelable = false;
        using (var timeoutClient = new AiClient(new MockHttpMessageHandler((req, _) =>
        {
            timeoutTokenCancelable = req.TokenCanBeCanceled;
            throw new TaskCanceledException("Simulated request timeout");
        })))
        {
            var p = new AiModelProfile
            {
                Protocol = AiApiProtocol.OpenAiChatCompletions,
                BaseUrl = "https://example.invalid",
                ApiKey = "timeout-key",
                Model = "custom-model-1",
                TimeoutSeconds = 5,
                EnableStreaming = false
            };
            var timeoutRes = await timeoutClient.SendAsync(p, sampleMessages, CancellationToken.None);
            check("AiClient returns failed result on internal timeout without throwing",
                timeoutTokenCancelable
                && !timeoutRes.Success
                && (timeoutRes.ErrorMessage ?? "").Contains("超时", StringComparison.Ordinal));
        }
    }

    private static async Task VerifyClientProtocolAsync(
        Action<string, bool> check,
        AiApiProtocol protocol,
        IReadOnlyList<AiChatMessage> messages,
        string expectedUrlStream,
        string expectedUrlNonStream,
        (string Name, string Value) expectedAuthHeader,
        string sseBody,
        string jsonBody,
        string expectedText)
    {
        var apiKey = expectedAuthHeader.Value.StartsWith("Bearer ", StringComparison.Ordinal)
            ? expectedAuthHeader.Value["Bearer ".Length..]
            : expectedAuthHeader.Value;

        // Streaming happy path + IProgress<AiStreamDelta>
        CapturedRequest? streamCap = null;
        var reported = new List<AiStreamDelta>();
        using (var client = new AiClient(new MockHttpMessageHandler((req, _) =>
        {
            streamCap = req;
            return Task.FromResult(SseResponse(sseBody));
        })))
        {
            var profile = new AiModelProfile
            {
                Protocol = protocol,
                BaseUrl = "https://example.invalid",
                ApiKey = apiKey,
                Model = "custom-model-1",
                EnableStreaming = true
            };
            var progress = new DirectProgress<AiStreamDelta>(d => reported.Add(d));
            var res = await client.SendAsync(profile, messages, progress);
            check($"AiClient streaming end-to-end ({protocol})",
                res.Success
                && res.HttpStatus == 200
                && res.Text == expectedText
                && streamCap is not null
                && streamCap.Method == HttpMethod.Post
                && streamCap.Url == expectedUrlStream
                && streamCap.GetHeader(expectedAuthHeader.Name) == expectedAuthHeader.Value
                && (protocol != AiApiProtocol.AnthropicMessages || streamCap.GetHeader("anthropic-version") == "2026-10-21")
                && reported.Any(d => d.Kind == AiDeltaKind.Text));
        }

        // Non-streaming happy path + Func<AiStreamDelta, Task> callback
        CapturedRequest? nonStreamCap = null;
        var callbackDeltas = new List<AiStreamDelta>();
        using (var client = new AiClient(new MockHttpMessageHandler((req, _) =>
        {
            nonStreamCap = req;
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, jsonBody));
        })))
        {
            var profile = new AiModelProfile
            {
                Protocol = protocol,
                BaseUrl = "https://example.invalid",
                ApiKey = apiKey,
                Model = "custom-model-1",
                EnableStreaming = false
            };
            var res = await client.SendAsync(profile, messages, delta =>
            {
                callbackDeltas.Add(delta);
                return Task.CompletedTask;
            });
            check($"AiClient non-streaming end-to-end ({protocol})",
                res.Success
                && res.HttpStatus == 200
                && res.Text == expectedText
                && nonStreamCap is not null
                && nonStreamCap.Method == HttpMethod.Post
                && nonStreamCap.Url == expectedUrlNonStream
                && nonStreamCap.GetHeader(expectedAuthHeader.Name) == expectedAuthHeader.Value
                && callbackDeltas.Any(d => d.Kind == AiDeltaKind.Text && d.IsSnapshot && d.Text == expectedText));
        }
    }

    // 10. LogSanitizer
    private static void TestLogSanitizer(Action<string, bool> check)
    {
        var raw =
            "Authorization: Bearer sk-dummy-bearer-99999\n" +
            "Authorization: Basic dXNlcjpzZWNyZXQ=\n" +
            "x-api-key: sk-dummy-anth-88888\n" +
            "x-goog-api-key: AIzaSyDummyGoogleKey12345\n" +
            "cipher=dpapi:QUJDREVGR0hJSktMTU5P==\n" +
            "legacy=xbot:QUJDREVGR0hJSktMTU5P==\n" +
            "{\"password\":\"MyPass!99\",\"access_token\":\"atk_secret_777\",\"apiKey\":\"sk-json-key-666\"}\n" +
            "url=https://example.invalid/ep?key=AIzaSyQueryKey123456&alt=sse\n" +
            "bare_sk=sk-explicit-secret-55555 bare_g=AIzaSyExplicitSecret44444 short=abc\n" +
            "path=C:\\Users\\Demo\\AppData\\Local\\ShadowBot\\apps\\demo Win32=1223 port=42500 token expired";

        var sanitized = LogSanitizer.Sanitize(raw, ["sk-explicit-secret-55555", "AIzaSyExplicitSecret44444", "abc", "  "]);

        check("LogSanitizer masks headers, Basic/Bearer, dpapi/xbot blobs, JSON secrets, query keys, and explicit secrets",
            !sanitized.Contains("sk-dummy-bearer-99999", StringComparison.Ordinal)
            && !sanitized.Contains("dXNlcjpzZWNyZXQ=", StringComparison.Ordinal)
            && !sanitized.Contains("sk-dummy-anth-88888", StringComparison.Ordinal)
            && !sanitized.Contains("AIzaSyDummyGoogleKey12345", StringComparison.Ordinal)
            && !sanitized.Contains("QUJDREVGR0hJSktMTU5P", StringComparison.Ordinal)
            && !sanitized.Contains("MyPass!99", StringComparison.Ordinal)
            && !sanitized.Contains("atk_secret_777", StringComparison.Ordinal)
            && !sanitized.Contains("sk-json-key-666", StringComparison.Ordinal)
            && !sanitized.Contains("AIzaSyQueryKey123456", StringComparison.Ordinal)
            && !sanitized.Contains("sk-explicit-secret-55555", StringComparison.Ordinal)
            && !sanitized.Contains("AIzaSyExplicitSecret44444", StringComparison.Ordinal)
            && sanitized.Contains("Authorization: Bearer [REDACTED]", StringComparison.Ordinal)
            && sanitized.Contains("Authorization: Basic [REDACTED]", StringComparison.Ordinal)
            && sanitized.Contains("x-api-key: [REDACTED]", StringComparison.Ordinal)
            && sanitized.Contains("x-goog-api-key: [REDACTED]", StringComparison.Ordinal)
            && sanitized.Contains("dpapi:[REDACTED]", StringComparison.Ordinal)
            && sanitized.Contains("\"password\":\"[REDACTED]\"", StringComparison.Ordinal)
            && sanitized.Contains("\"access_token\":\"[REDACTED]\"", StringComparison.Ordinal)
            && sanitized.Contains("\"apiKey\":\"[REDACTED]\"", StringComparison.Ordinal)
            && sanitized.Contains("?key=[REDACTED]&alt=sse", StringComparison.Ordinal));

        check("LogSanitizer ignores <4-char explicit secrets and preserves paths, error codes, and plain words",
            sanitized.Contains("short=abc", StringComparison.Ordinal)
            && sanitized.Contains("C:\\Users\\Demo\\AppData\\Local\\ShadowBot\\apps\\demo", StringComparison.Ordinal)
            && sanitized.Contains("Win32=1223", StringComparison.Ordinal)
            && sanitized.Contains("port=42500", StringComparison.Ordinal)
            && sanitized.Contains("token expired", StringComparison.Ordinal));
    }

    // 11. DiagnosticSkills, SkillRouter, & DiagnosticContextCollector
    private static void TestSkillsRouterAndContextCollector(Action<string, bool> check)
    {
        var dir = NewTempDir();
        try
        {
            var missingSkillsDir = Path.Combine(dir, "no-custom-skills");
            var builtIn = DiagnosticSkills.LoadAll(missingSkillsDir);
            var ids = builtIn.Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            check("DiagnosticSkills.LoadAll returns built-in skills covering core domains and always_on",
                builtIn.Count >= 7
                && builtIn.Any(s => s.AlwaysOn && s.Id == "core-diagnostic-protocol")
                && ids.Contains("auth-and-cloud-deploy")
                && ids.Contains("packager-python-flow")
                && ids.Contains("scanner-sqlite-gateway-dpapi")
                && ids.Contains("envshare-pool-and-hardlink")
                && ids.Contains("envshare-hook-uac-scheduler")
                && ids.Contains("cli-and-windows-runtime"));

            // SkillRouter matching by domain triggers
            var gatewayMatch = SkillRouter.MatchSkills(builtIn, null, "未检测到网关端口 42500", null, maxMatched: 3);
            var hardlinkMatch = SkillRouter.MatchSkills(builtIn, AiSkillScope.EnvShare, "CreateHardLinkW 失败 Win32=1142", null, maxMatched: 3);
            var uacMatch = SkillRouter.MatchSkills(builtIn, AiSkillScope.EnvShare, "用户取消了 UAC 提权 Win32=1223", null, maxMatched: 3);
            var authMatch = SkillRouter.MatchSkills(builtIn, AiSkillScope.Deploy, "登录失败 api.yingdao.com 接收方 Token 已过期", null, maxMatched: 3);
            var packMatch = SkillRouter.MatchSkills(builtIn, AiSkillScope.Deploy, "package.json 损坏 py_compile 失败", null, maxMatched: 3);

            check("SkillRouter matches gateway, hardlink, hook-uac, auth, and packager skills while always including always_on",
                gatewayMatch.Any(m => m.Skill.AlwaysOn) && gatewayMatch.Any(m => m.Skill.Id == "scanner-sqlite-gateway-dpapi")
                && hardlinkMatch.Any(m => m.Skill.AlwaysOn) && hardlinkMatch.Any(m => m.Skill.Id == "envshare-pool-and-hardlink")
                && uacMatch.Any(m => m.Skill.AlwaysOn) && uacMatch.Any(m => m.Skill.Id == "envshare-hook-uac-scheduler")
                && authMatch.Any(m => m.Skill.AlwaysOn) && authMatch.Any(m => m.Skill.Id == "auth-and-cloud-deploy")
                && packMatch.Any(m => m.Skill.AlwaysOn) && packMatch.Any(m => m.Skill.Id == "packager-python-flow"));

            // maxMatched caps non-always-on skills only
            var multiError = "42500 CreateHardLinkW UAC 1223 登录失败 package.json --env-share-apply";
            var capped2 = SkillRouter.MatchSkills(builtIn, null, multiError, null, maxMatched: 2);
            var capped0 = SkillRouter.MatchSkills(builtIn, null, multiError, null, maxMatched: 0);
            var alwaysCount = builtIn.Count(s => s.AlwaysOn);
            check("SkillRouter respects maxMatched for non-always-on skills without excluding always_on",
                capped2.Count == alwaysCount + 2
                && capped2.Count(m => m.Skill.AlwaysOn) == alwaysCount
                && capped2.Count(m => !m.Skill.AlwaysOn) == 2
                && capped0.Count == alwaysCount
                && capped0.All(m => m.Skill.AlwaysOn));

            // Custom .md frontmatter loading, override, and invalid frontmatter warnings
            var customDir = Path.Combine(dir, "custom-skills");
            Directory.CreateDirectory(customDir);
            File.WriteAllText(Path.Combine(customDir, "extra.md"), """
            ---
            id: custom-network-proxy
            name: 自定义代理排障
            description: 代理证书与隧道
            scope: general
            priority: 70
            always_on: false
            triggers:
              - ERR_PROXY_CONNECTION_FAILED
              - corporate-proxy
            ---
            检查本机代理设置。
            """.TrimStart(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(customDir, "override-auth.md"), """
            ---
            id: auth-and-cloud-deploy
            name: 覆盖版登录排障
            scope: deploy
            priority: 99
            always_on: false
            triggers: [登录失败, custom-auth-trigger]
            ---
            自定义覆盖正文。
            """.TrimStart(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(customDir, "broken-no-fm.md"), "# Missing frontmatter", new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(customDir, "broken-priority.md"), "---\nid: bad-prio\nname: Bad\npriority: nope\n---\nBody", new UTF8Encoding(false));

            var warnings = new List<string>();
            var merged = DiagnosticSkills.LoadAll(customDir, warnings);
            var added = merged.FirstOrDefault(s => s.Id == "custom-network-proxy");
            var overridden = merged.FirstOrDefault(s => s.Id == "auth-and-cloud-deploy");
            check("DiagnosticSkills loads custom frontmatter, overrides matching id, and warns on invalid files",
                merged.Count == builtIn.Count + 1
                && warnings.Count == 2
                && added is { IsCustom: true, Priority: 70 }
                && added.Triggers.Contains("ERR_PROXY_CONNECTION_FAILED")
                && added.Triggers.Contains("corporate-proxy")
                && overridden is { IsCustom: true, Name: "覆盖版登录排障", Body: "自定义覆盖正文。" });

            // ExportBuiltInSkillsToDirectory & CreateBlankSkillTemplate round-trip
            var exportDir = Path.Combine(dir, "exported");
            DiagnosticSkills.ExportBuiltInSkillsToDirectory(exportDir);
            var exportedFiles = Directory.GetFiles(exportDir, "*.md");
            var allExportedValid = exportedFiles.Length == DiagnosticSkills.BuiltIn.Count
                && exportedFiles.All(f =>
                {
                    var bytes = File.ReadAllBytes(f);
                    var text = Encoding.UTF8.GetString(bytes);
                    var reparsed = DiagnosticSkills.TryParseSkillMarkdown(text, f, isCustom: true);
                    return bytes.Length > 0 && bytes[0] == (byte)'-' && reparsed is not null && !string.IsNullOrWhiteSpace(reparsed.Body);
                });
            check("ExportBuiltInSkillsToDirectory writes UTF-8 no-BOM skills parseable back via TryParseSkillMarkdown", allExportedValid);

            var templateDir = Path.Combine(dir, "templates");
            var templatePath = DiagnosticSkills.CreateBlankSkillTemplate(templateDir, "my-playbook");
            var templateParsed = DiagnosticSkills.TryParseSkillMarkdown(File.ReadAllText(templatePath, Encoding.UTF8), templatePath, isCustom: true);
            check("CreateBlankSkillTemplate writes parseable template and rejects duplicates or path traversal",
                File.Exists(templatePath)
                && templatePath.EndsWith("my-playbook.md", StringComparison.OrdinalIgnoreCase)
                && templateParsed is { Id: "my-playbook", AlwaysOn: false }
                && templateParsed.Triggers.Count == 2
                && Throws<IOException>(() => DiagnosticSkills.CreateBlankSkillTemplate(templateDir, "my-playbook"))
                && Throws<ArgumentException>(() => DiagnosticSkills.CreateBlankSkillTemplate(templateDir, "..\\evil.md")));

            // Skill CRUD: IsBuiltInId, ExportSingleBuiltInSkill, DuplicateSkillToCustom, SaveCustomSkill, DeleteCustomSkill
            var crudDir = Path.Combine(dir, "crud-skills");
            var outsideFile = Path.Combine(dir, "outside.md");
            File.WriteAllText(outsideFile, "---\nid: outside\nname: Outside\npriority: 1\n---\nBody\n", new UTF8Encoding(false));
            var exportedSingle = DiagnosticSkills.ExportSingleBuiltInSkill("core-diagnostic-protocol", crudDir);
            var afterExport = DiagnosticSkills.LoadAll(crudDir);
            var coreOverridden = afterExport.Single(s => s.Id == "core-diagnostic-protocol");
            var updatedMd = File.ReadAllText(exportedSingle, Encoding.UTF8).Replace("核心排障协议", "核心排障协议（定制版）");
            var savedSkill = DiagnosticSkills.SaveCustomSkill(exportedSingle, updatedMd, crudDir);
            var dupPath = DiagnosticSkills.DuplicateSkillToCustom(savedSkill, crudDir);
            var afterDup = DiagnosticSkills.LoadAll(crudDir);
            var dupSkill = afterDup.Single(s => string.Equals(s.SourcePath, dupPath, StringComparison.OrdinalIgnoreCase));
            var deletedOverride = DiagnosticSkills.DeleteCustomSkill(coreOverridden, crudDir);
            var afterDeleteOverride = DiagnosticSkills.LoadAll(crudDir);
            var restoredCore = afterDeleteOverride.Single(s => s.Id == "core-diagnostic-protocol");
            var dupExistedBeforeDelete = File.Exists(dupPath);
            var deletedDup = DiagnosticSkills.DeleteCustomSkill(dupSkill, crudDir);
            var builtInSample = DiagnosticSkills.BuiltIn[0];
            var outsideSkill = DiagnosticSkills.TryParseSkillMarkdown(File.ReadAllText(outsideFile), outsideFile, isCustom: true)!;

            check("DiagnosticSkills supports safe single-export, duplicate, inline save, delete-to-revert, and rejects built-in or outside-dir mutations",
                DiagnosticSkills.IsBuiltInId("core-diagnostic-protocol")
                && !DiagnosticSkills.IsBuiltInId("non-existent-skill-id")
                && coreOverridden.IsCustom
                && savedSkill.Name.Contains("定制版", StringComparison.Ordinal)
                && dupExistedBeforeDelete && dupSkill.IsCustom && dupSkill.Id.StartsWith("core-diagnostic-protocol-copy", StringComparison.Ordinal)
                && deletedOverride && !File.Exists(exportedSingle) && !restoredCore.IsCustom
                && deletedDup && !File.Exists(dupPath)
                && Throws<InvalidOperationException>(() => DiagnosticSkills.DeleteCustomSkill(builtInSample, crudDir))
                && Throws<UnauthorizedAccessException>(() => DiagnosticSkills.DeleteCustomSkill(outsideSkill, crudDir))
                && Throws<UnauthorizedAccessException>(() => DiagnosticSkills.SaveCustomSkill(outsideFile, updatedMd, crudDir))
                && Throws<ArgumentException>(() => DiagnosticSkills.SaveCustomSkill(Path.Combine(crudDir, "bad.md"), "no frontmatter", crudDir))
                && File.Exists(outsideFile));

            // DiagnosticContextCollector: sanitization, size bounding, and prompt assembly
            var bigError = "START_ERR_" + new string('E', DiagnosticContextCollector.MaxErrorChars + 500) + "_TAIL_ERR_SECRET_1234";
            var bigLogs = "START_LOG_" + new string('L', DiagnosticContextCollector.MaxLogChars + 800) + " Authorization: Bearer top-secret-tok _TAIL_LOG";
            var bigMeta = "START_META_" + new string('M', DiagnosticContextCollector.MaxMetadataChars + 400) + " {\"password\":\"MetaPass!88\"} _TAIL_META";

            var ctx = DiagnosticContextCollector.BuildContext(
                targetError: bigError,
                recentLogs: bigLogs,
                safeMetadata: bigMeta,
                shadowBotRoot: dir,
                explicitSecrets: ["SECRET_1234"]);

            check("DiagnosticContextCollector bounds field sizes, preserves tails, and redacts secrets",
                !string.IsNullOrWhiteSpace(ctx.HostOs)
                && !string.IsNullOrWhiteSpace(ctx.DotNetRuntime)
                && !string.IsNullOrWhiteSpace(ctx.VolumeFileSystem)
                && ctx.TargetError.StartsWith("[前文已截断]\n", StringComparison.Ordinal)
                && ctx.TargetError.Length <= DiagnosticContextCollector.MaxErrorChars + 20
                && ctx.TargetError.Contains("_TAIL_ERR_", StringComparison.Ordinal)
                && !ctx.TargetError.Contains("START_ERR_", StringComparison.Ordinal)
                && !ctx.TargetError.Contains("SECRET_1234", StringComparison.Ordinal)
                && ctx.RecentLogs.StartsWith("[前文已截断]\n", StringComparison.Ordinal)
                && ctx.RecentLogs.Length <= DiagnosticContextCollector.MaxLogChars + 20
                && ctx.RecentLogs.Contains("_TAIL_LOG", StringComparison.Ordinal)
                && !ctx.RecentLogs.Contains("top-secret-tok", StringComparison.Ordinal)
                && ctx.SafeMetadata.StartsWith("[前文已截断]\n", StringComparison.Ordinal)
                && ctx.SafeMetadata.Length <= DiagnosticContextCollector.MaxMetadataChars + 20
                && !ctx.SafeMetadata.Contains("MetaPass!88", StringComparison.Ordinal)
                && ctx.SanitizedContextPreview.Length <= DiagnosticContextCollector.MaxLogChars + 20
                && !ctx.SanitizedContextPreview.Contains("SECRET_1234", StringComparison.Ordinal)
                && !ctx.SanitizedContextPreview.Contains("top-secret-tok", StringComparison.Ordinal));

            var selectedSkills = gatewayMatch.Select(m => m.Skill).ToList();
            var prompts = DiagnosticContextCollector.BuildPrompts(
                ctx,
                selectedSkills,
                extraUserQuestion: "请帮我排查 x-api-key: extra-secret-9999 的问题",
                explicitSecrets: ["extra-secret-9999"]);
            check("DiagnosticContextCollector.BuildPrompts injects selected skills, required headings, and sanitizes user question",
                prompts.SystemPrompt.Contains("根因判断", StringComparison.Ordinal)
                && prompts.SystemPrompt.Contains("关键证据", StringComparison.Ordinal)
                && prompts.SystemPrompt.Contains("分层排查步骤", StringComparison.Ordinal)
                && prompts.SystemPrompt.Contains("立即修复方案", StringComparison.Ordinal)
                && prompts.SystemPrompt.Contains("预防建议", StringComparison.Ordinal)
                && prompts.SystemPrompt.Contains("## Skill: 核心排障协议 (core-diagnostic-protocol)", StringComparison.Ordinal)
                && prompts.SystemPrompt.Contains("## Skill: 本地应用、网关与联系人 (scanner-sqlite-gateway-dpapi)", StringComparison.Ordinal)
                && prompts.UserPrompt.Contains("## 补充问题", StringComparison.Ordinal)
                && prompts.UserPrompt.Contains("[REDACTED]", StringComparison.Ordinal)
                && !prompts.UserPrompt.Contains("extra-secret-9999", StringComparison.Ordinal)
                && !prompts.SystemPrompt.Contains("extra-secret-9999", StringComparison.Ordinal));
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }


    // 12. Models List URL Normalization, Parsing & Chat Capability Classification
    private static void TestModelsUrlNormalizationAndParsing(Action<string, bool> check)
    {
        check("Models URL normalize OpenAI: bare, /v1, strip chat/responses, custom version v4, query, cursor",
            AiProtocolCodec.NormalizeModelsUrl(AiApiProtocol.OpenAiChatCompletions, "https://proxy.example") == "https://proxy.example/v1/models"
            && AiProtocolCodec.NormalizeModelsUrl(AiApiProtocol.OpenAiChatCompletions, "https://proxy.example/v1/") == "https://proxy.example/v1/models"
            && AiProtocolCodec.NormalizeModelsUrl(AiApiProtocol.OpenAiChatCompletions, "https://proxy.example/v1/chat/completions") == "https://proxy.example/v1/models"
            && AiProtocolCodec.NormalizeModelsUrl(AiApiProtocol.OpenAiResponses, "https://proxy.example/v1/responses") == "https://proxy.example/v1/models"
            && AiProtocolCodec.NormalizeModelsUrl(AiApiProtocol.OpenAiChatCompletions, "https://proxy.example/gateway/ai") == "https://proxy.example/gateway/ai/v1/models"
            && AiProtocolCodec.NormalizeModelsUrl(AiApiProtocol.OpenAiChatCompletions, "https://proxy.example/api/paas/v4") == "https://proxy.example/api/paas/v4/models"
            && AiProtocolCodec.NormalizeModelsUrl(AiApiProtocol.OpenAiChatCompletions, "https://proxy.example/v1/models?api-version=2026-01") == "https://proxy.example/v1/models?api-version=2026-01"
            && AiProtocolCodec.NormalizeModelsUrl(AiApiProtocol.OpenAiChatCompletions, "https://proxy.example/v1/models", "m-99") == "https://proxy.example/v1/models?after=m-99");

        check("Models URL normalize Anthropic: bare, strip /messages, limit=100, cursor after_id",
            AiProtocolCodec.NormalizeModelsUrl(AiApiProtocol.AnthropicMessages, "https://proxy.example") == "https://proxy.example/v1/models?limit=100"
            && AiProtocolCodec.NormalizeModelsUrl(AiApiProtocol.AnthropicMessages, "https://proxy.example/v1/messages") == "https://proxy.example/v1/models?limit=100"
            && AiProtocolCodec.NormalizeModelsUrl(AiApiProtocol.AnthropicMessages, "https://proxy.example/v1/models?limit=50", "id-2") == "https://proxy.example/v1/models?limit=50&after_id=id-2");

        check("Models URL normalize Gemini: bare, strip model:streamGenerateContent & alt=sse, preserve v1, pageToken",
            AiProtocolCodec.NormalizeModelsUrl(AiApiProtocol.GeminiApi, "https://proxy.example") == "https://proxy.example/v1beta/models?pageSize=100"
            && AiProtocolCodec.NormalizeModelsUrl(AiApiProtocol.GeminiApi, "https://proxy.example/v1beta/models/custom-m:streamGenerateContent?alt=sse") == "https://proxy.example/v1beta/models?pageSize=100"
            && AiProtocolCodec.NormalizeModelsUrl(AiApiProtocol.GeminiApi, "https://proxy.example/v1beta/models/custom-m") == "https://proxy.example/v1beta/models?pageSize=100"
            && AiProtocolCodec.NormalizeModelsUrl(AiApiProtocol.GeminiApi, "https://proxy.example/v1") == "https://proxy.example/v1/models?pageSize=100"
            && AiProtocolCodec.NormalizeModelsUrl(AiApiProtocol.GeminiApi, "https://proxy.example/models") == "https://proxy.example/v1beta/models?pageSize=100"
            && AiProtocolCodec.NormalizeModelsUrl(AiApiProtocol.GeminiApi, "https://proxy.example/v1beta", "tok+2") == "https://proxy.example/v1beta/models?pageSize=100&pageToken=tok%2B2");

        var openAiFallbacks = AiProtocolCodec.GetModelsFallbackUrls(AiApiProtocol.OpenAiChatCompletions, "https://proxy.example/api");
        var geminiFallbacks = AiProtocolCodec.GetModelsFallbackUrls(AiApiProtocol.GeminiApi, "https://proxy.example");
        check("GetModelsFallbackUrls yields sensible distinct fallbacks for OpenAI and Gemini",
            openAiFallbacks.Count == 1 && openAiFallbacks[0] == "https://proxy.example/api/models"
            && geminiFallbacks.Count == 1 && geminiFallbacks[0] == "https://proxy.example/v1/models?pageSize=100");

        // Parse OpenAI standard response with metadata, dedup, and chat-first sort
        const string openAiJson = """
        {
          "object": "list",
          "data": [
            { "id": "text-embed-v3", "owned_by": "lab", "context_length": 8192 },
            { "id": "zeta-reasoner", "display_name": "Zeta Reasoner", "owned_by": "org-a", "created": 1760000000, "context_length": 131072, "max_output_tokens": 16384 },
            { "id": "alpha-chat", "owned_by": "org-b" },
            { "id": "alpha-chat", "display_name": "Alpha Chat Rich", "owned_by": "org-b", "context_length": 65536 }
          ]
        }
        """;
        var parsedOpenAi = AiProtocolCodec.ParseModelsResponse(AiApiProtocol.OpenAiChatCompletions, 200, openAiJson);
        check("ParseModelsResponse OpenAI parses metadata, deduplicates richer record, and sorts chat models first",
            parsedOpenAi.Success
            && parsedOpenAi.Models.Count == 3
            && parsedOpenAi.Models[0].Id == "alpha-chat"
            && parsedOpenAi.Models[0].DisplayName == "Alpha Chat Rich"
            && parsedOpenAi.Models[0].InputTokenLimit == 65536
            && parsedOpenAi.Models[1].Id == "zeta-reasoner"
            && parsedOpenAi.Models[1].OutputTokenLimit == 16384
            && parsedOpenAi.Models[1].CreatedAt.HasValue
            && parsedOpenAi.Models[2].Id == "text-embed-v3"
            && !parsedOpenAi.Models[2].IsChatCapable);

        // Parse non-standard relay string array & Anthropic pagination & Gemini supportedGenerationMethods
        var parsedArr = AiProtocolCodec.ParseModelsResponse(AiApiProtocol.OpenAiChatCompletions, 200, """["m-chat-1", "m-rerank-1"]""");
        const string anthJson = """
        { "data": [ { "id": "anth-m1", "display_name": "Anth M1", "created_at": "2026-10-01T00:00:00Z" } ], "has_more": true, "last_id": "anth-m1" }
        """;
        var parsedAnth = AiProtocolCodec.ParseModelsResponse(AiApiProtocol.AnthropicMessages, 200, anthJson);
        const string gemJson = """
        {
          "models": [
            { "name": "models/gem-embed", "displayName": "Vec", "supportedGenerationMethods": ["embedContent"] },
            { "name": "models/gem-pro", "displayName": "Gem Pro", "inputTokenLimit": 1048576, "outputTokenLimit": 65536, "supportedGenerationMethods": ["generateContent", "countTokens"] }
          ],
          "nextPageToken": "page-2-token"
        }
        """;
        var parsedGem = AiProtocolCodec.ParseModelsResponse(AiApiProtocol.GeminiApi, 200, gemJson);
        var parsedHtmlErr = AiProtocolCodec.ParseModelsResponse(AiApiProtocol.OpenAiChatCompletions, 200, "<html>404</html>");
        check("ParseModelsResponse handles string array, Anthropic cursor, Gemini models/ prefix & methods, and rejects HTML",
            parsedArr.Success && parsedArr.Models.Count == 2 && parsedArr.Models[0].IsChatCapable && !parsedArr.Models[1].IsChatCapable
            && parsedAnth.Success && parsedAnth.Models.Count == 1 && parsedAnth.NextCursor == "anth-m1" && parsedAnth.Models[0].CreatedAt.HasValue
            && parsedGem.Success && parsedGem.Models.Count == 2 && parsedGem.NextCursor == "page-2-token"
            && parsedGem.Models[0].Id == "gem-pro" && parsedGem.Models[0].IsChatCapable && parsedGem.Models[0].InputTokenLimit == 1048576
            && parsedGem.Models[1].Id == "gem-embed" && !parsedGem.Models[1].IsChatCapable
            && !parsedHtmlErr.Success && (parsedHtmlErr.ErrorMessage ?? "").Contains("JSON", StringComparison.Ordinal));

        const string limitAliasesJson = """
        {
          "data": [
            { "id": "m-ctx-len", "context_length": 32768 },
            { "id": "m-ctx-win", "context_window": 128000 },
            { "id": "m-max-ctx", "max_context_length": 65536 },
            { "id": "m-max-in", "max_input_tokens": 16384 },
            { "id": "m-in-snake", "input_token_limit": 8192 },
            { "id": "m-in-camel", "inputTokenLimit": 4096 }
          ]
        }
        """;
        var parsedLimits = AiProtocolCodec.ParseModelsResponse(AiApiProtocol.OpenAiChatCompletions, 200, limitAliasesJson);
        check("ParseModelsResponse maps context_length, context_window, max_context_length, max_input_tokens, input_token_limit, and inputTokenLimit to InputTokenLimit",
            parsedLimits.Success
            && parsedLimits.Models.Count == 6
            && parsedLimits.Models.First(m => m.Id == "m-ctx-len").InputTokenLimit == 32768
            && parsedLimits.Models.First(m => m.Id == "m-ctx-win").InputTokenLimit == 128000
            && parsedLimits.Models.First(m => m.Id == "m-max-ctx").InputTokenLimit == 65536
            && parsedLimits.Models.First(m => m.Id == "m-max-in").InputTokenLimit == 16384
            && parsedLimits.Models.First(m => m.Id == "m-in-snake").InputTokenLimit == 8192
            && parsedLimits.Models.First(m => m.Id == "m-in-camel").InputTokenLimit == 4096);

        check("InferIsChatCapable avoids false positives on words containing tts/stt and FormatTokenCount formats cleanly",
            AiProtocolCodec.InferIsChatCapable("settings-chat-v1")
            && AiProtocolCodec.InferIsChatCapable("http-helper-v2")
            && !AiProtocolCodec.InferIsChatCapable("voice-tts-v1")
            && !AiProtocolCodec.InferIsChatCapable("audio-stt-2")
            && !AiProtocolCodec.InferIsChatCapable("content-moderation-1")
            && AiDiscoveredModel.FormatTokenCount(1048576) == "1M"
            && AiDiscoveredModel.FormatTokenCount(131072) == "128K"
            && AiDiscoveredModel.FormatTokenCount(128000) == "128K"
            && AiDiscoveredModel.FormatTokenCount(4096) == "4K"
            && AiDiscoveredModel.FormatTokenCount(512) == "512");
    }

    // 13. End-to-End Model Fetching, Pagination, Fallback, Probing & Protocol Auto-Detection
    private static async Task TestModelDiscoveryAndProbingAsync(Action<string, bool> check)
    {
        // (a) Multi-page Anthropic pagination + auth headers
        var anthUrls = new List<string>();
        CapturedRequest? anthFirstReq = null;
        using (var client = new AiClient(new MockHttpMessageHandler((req, _) =>
        {
            anthUrls.Add(req.Url);
            anthFirstReq ??= req;
            if (req.Url.Contains("after_id=m-1", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{ "data": [ { "id": "m-2", "display_name": "Model 2" }, { "id": "m-1" } ], "has_more": false }"""));
            }
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{ "data": [ { "id": "m-1", "display_name": "Model 1" } ], "has_more": true, "last_id": "m-1" }"""));
        })))
        {
            var p = new AiModelProfile { Protocol = AiApiProtocol.AnthropicMessages, BaseUrl = "https://example.invalid/v1/messages", ApiKey = "anth-secret-1" };
            var res = await client.FetchModelsAsync(p);
            check("FetchModelsAsync follows Anthropic cursor pagination, deduplicates, and sends x-api-key + anthropic-version",
                res.Success
                && res.Models.Count == 2
                && !res.Truncated
                && anthUrls.Count == 2
                && anthUrls[0] == "https://example.invalid/v1/models?limit=100"
                && anthUrls[1] == "https://example.invalid/v1/models?limit=100&after_id=m-1"
                && anthFirstReq?.Method == HttpMethod.Get
                && anthFirstReq?.GetHeader("x-api-key") == "anth-secret-1"
                && anthFirstReq?.GetHeader("anthropic-version") == AiProtocolDefaults.AnthropicVersion);
        }

        // (b) Fallback URL retry when /v1/models returns 404 and /models returns 200, plus keyless local endpoint
        var fallbackCalls = new List<string>();
        using (var client = new AiClient(new MockHttpMessageHandler((req, _) =>
        {
            fallbackCalls.Add(req.Url);
            if (req.Url.EndsWith("/api/v1/models", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.NotFound, """{ "error": { "message": "not found" } }"""));
            }
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{ "data": [ { "id": "local-model-1" } ] }"""));
        })))
        {
            var localProfile = new AiModelProfile { Protocol = AiApiProtocol.OpenAiChatCompletions, BaseUrl = "http://127.0.0.1:8080/api", ApiKey = "" };
            var res = await client.FetchModelsAsync(localProfile);
            check("FetchModelsAsync falls back from /api/v1/models to /api/models on 404 and allows keyless local endpoint",
                res.Success
                && res.Models.Count == 1
                && res.Models[0].Id == "local-model-1"
                && res.EndpointUrl == "http://127.0.0.1:8080/api/models"
                && fallbackCalls.Count == 2);
        }

        // (c) Empty API key on 401 appends helpful Chinese key hint
        using (var client = new AiClient(new MockHttpMessageHandler((_, _) =>
            Task.FromResult(JsonResponse(HttpStatusCode.Unauthorized, """{ "error": { "message": "missing key" } }""")))))
        {
            var noKeyProfile = new AiModelProfile { Protocol = AiApiProtocol.OpenAiChatCompletions, BaseUrl = "https://example.invalid/v1", ApiKey = "", Model = "m1" };
            var fetch401 = await client.FetchModelsAsync(noKeyProfile);
            var probe401 = await client.ProbeModelAsync(noKeyProfile, "m1");
            check("Empty API key on HTTP 401 provides actionable missing-key hint for both fetch and probe",
                !fetch401.Success && fetch401.HttpStatus == 401 && (fetch401.ErrorMessage ?? "").Contains("未填写 API 密钥", StringComparison.Ordinal)
                && !probe401.Available && probe401.HttpStatus == 401 && (probe401.Hint ?? "").Contains("未填写 API 密钥", StringComparison.Ordinal));
        }

        // (d) Single & Batch Model Probing: bounded concurrency, live progress, protocol mismatch hint, cancellation
        var activeCalls = 0;
        var maxObservedConcurrency = 0;
        using (var client = new AiClient(new MockHttpMessageHandler(async (req, ct) =>
        {
            var cur = Interlocked.Increment(ref activeCalls);
            while (true)
            {
                var snap = Volatile.Read(ref maxObservedConcurrency);
                if (cur <= snap || Interlocked.CompareExchange(ref maxObservedConcurrency, cur, snap) == snap) break;
            }
            try
            {
                await Task.Delay(35, ct);
                if ((req.Body ?? "").Contains("bad-model", StringComparison.Ordinal))
                {
                    return JsonResponse(HttpStatusCode.NotFound, """{ "error": { "message": "endpoint not found" } }""");
                }
                return JsonResponse(HttpStatusCode.OK, """{ "id": "resp_1", "status": "completed", "output": [ { "type": "message", "content": [ { "type": "output_text", "text": "pong" } ] } ] }""");
            }
            finally
            {
                Interlocked.Decrement(ref activeCalls);
            }
        })))
        {
            var profile = new AiModelProfile { Protocol = AiApiProtocol.OpenAiResponses, BaseUrl = "https://example.invalid/v1", ApiKey = "k-1", EnableStreaming = false };
            var reported = new List<AiModelProbeResult>();
            var lockObj = new object();
            var progress = new DirectProgress<AiModelProbeResult>(r => { lock (lockObj) reported.Add(r); });
            var results = await client.ProbeModelsAsync(profile, ["ok-1", "bad-model", "ok-2", "ok-3", "ok-1", "ok-4"], maxConcurrency: 2, progress);
            var badRes = results.FirstOrDefault(r => r.ModelId == "bad-model");
            check("ProbeModelsAsync enforces bounded concurrency, deduplicates IDs, reports progress, and emits Responses 404 hint",
                results.Count == 5
                && reported.Count == 5
                && maxObservedConcurrency <= 2
                && results.Count(r => r.Available) == 4
                && badRes is { Available: false, HttpStatus: 404 }
                && (badRes.Hint ?? "").Contains("Chat Completions", StringComparison.Ordinal));

            using var cancelCts = new CancellationTokenSource();
            cancelCts.Cancel();
            var cancelled = false;
            try { await client.ProbeModelsAsync(profile, ["ok-1", "ok-2"], 2, null, cancelCts.Token); }
            catch (OperationCanceledException) { cancelled = true; }
            check("ProbeModelsAsync propagates OperationCanceledException cleanly when cancelled", cancelled);
        }

        // (e) Cross-protocol auto-detection: OpenAI fails 404, Gemini succeeds with x-goog-api-key
        var detectHitProtocols = new List<string>();
        using (var client = new AiClient(new MockHttpMessageHandler((req, _) =>
        {
            lock (detectHitProtocols) detectHitProtocols.Add(req.Url);
            if (req.Url.Contains("/v1beta/models", StringComparison.Ordinal) && req.GetHeader("x-goog-api-key") == "gem-auto-key")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{ "models": [ { "name": "models/auto-m1", "supportedGenerationMethods": ["generateContent"] } ] }"""));
            }
            return Task.FromResult(JsonResponse(HttpStatusCode.NotFound, """{ "error": { "message": "not found" } }"""));
        })))
        {
            var wrongProto = new AiModelProfile { Protocol = AiApiProtocol.OpenAiChatCompletions, BaseUrl = "https://example.invalid", ApiKey = "gem-auto-key" };
            var detected = await client.DetectProtocolAndFetchModelsAsync(wrongProto);
            check("DetectProtocolAndFetchModelsAsync automatically identifies Gemini when OpenAI fails",
                detected.Success
                && detected.DetectedProtocol == AiApiProtocol.GeminiApi
                && detected.ListResult is { Success: true, Models.Count: 1 }
                && detected.ListResult.Models[0].Id == "auto-m1"
                && detected.Attempts.Count == 3);
        }

        // (f) Short-circuit when current protocol already succeeds (no redundant protocol requests)
        var shortCircuitCount = 0;
        using (var client = new AiClient(new MockHttpMessageHandler((_, _) =>
        {
            Interlocked.Increment(ref shortCircuitCount);
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{ "data": [ { "id": "fast-m1" } ] }"""));
        })))
        {
            var okProto = new AiModelProfile { Protocol = AiApiProtocol.OpenAiChatCompletions, BaseUrl = "https://example.invalid/v1", ApiKey = "k-ok" };
            var detected = await client.DetectProtocolAndFetchModelsAsync(okProto);
            check("DetectProtocolAndFetchModelsAsync short-circuits on primary protocol hit without redundant requests",
                detected.Success && detected.DetectedProtocol == AiApiProtocol.OpenAiChatCompletions && shortCircuitCount == 1 && detected.Attempts.Count == 1);
        }
    }

    // --- Helpers ------------------------------------------------------------
    private static string NewTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), $"xbot_ai_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch
        {
        }
    }

    private static JsonDocument ParseJson(string json) => JsonDocument.Parse(json);

    private static AiHeader? FindHeader(IReadOnlyList<AiHeader> headers, string name)
    {
        foreach (var h in headers)
        {
            if (h.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return h;
        }
        return null;
    }

    private static int CountHeaders(IReadOnlyList<AiHeader> headers, string name)
    {
        var count = 0;
        foreach (var h in headers)
        {
            if (h.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) count++;
        }
        return count;
    }

    private static bool Throws<TException>(Action action) where TException : Exception
    {
        try
        {
            action();
            return false;
        }
        catch (TException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> ThrowsAsync<TException>(Func<Task> action) where TException : Exception
    {
        try
        {
            await action().ConfigureAwait(false);
            return false;
        }
        catch (TException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json)
    {
        return new HttpResponseMessage(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private static HttpResponseMessage SseResponse(string sse)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
        };
    }

    private sealed class DirectProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private sealed class CapturedRequest
    {
        public required HttpMethod Method { get; init; }
        public required string Url { get; init; }
        public required string Body { get; init; }
        public required Dictionary<string, string> Headers { get; init; }
        public required bool TokenCanBeCanceled { get; init; }

        public string? GetHeader(string name) => Headers.TryGetValue(name, out var value) ? value : null;
    }

    private sealed class MockHttpMessageHandler(Func<CapturedRequest, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in request.Headers)
            {
                headers[h.Key] = string.Join(", ", h.Value);
            }
            if (request.Content is not null)
            {
                foreach (var h in request.Content.Headers)
                {
                    headers[h.Key] = string.Join(", ", h.Value);
                }
            }

            var body = request.Content is null
                ? ""
                : await request.Content.ReadAsStringAsync(CancellationToken.None).ConfigureAwait(false);

            var captured = new CapturedRequest
            {
                Method = request.Method,
                Url = request.RequestUri?.AbsoluteUri ?? "",
                Body = body,
                Headers = headers,
                TokenCanBeCanceled = cancellationToken.CanBeCanceled
            };

            return await responder(captured, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task TestBugFixRegressions(Action<string, bool> check)
    {
        // 1) CreateBlankSkillTemplate derives unique IDs from filenames and rejects reserved device names
        var dir = NewTempDir();
        try
        {
            var p1 = DiagnosticSkills.CreateBlankSkillTemplate(dir, "custom-20261226-100001.md");
            var p2 = DiagnosticSkills.CreateBlankSkillTemplate(dir, "custom-20261226-100002.md");
            var warnings = new List<string>();
            var all = DiagnosticSkills.LoadAll(dir, warnings);
            var custom1 = all.FirstOrDefault(s => string.Equals(s.SourcePath, p1, StringComparison.OrdinalIgnoreCase));
            var custom2 = all.FirstOrDefault(s => string.Equals(s.SourcePath, p2, StringComparison.OrdinalIgnoreCase));
            check("CreateBlankSkillTemplate assigns distinct IDs matching filenames",
                custom1 is not null && custom2 is not null
                && custom1.Id == "custom-20261226-100001"
                && custom2.Id == "custom-20261226-100002"
                && warnings.Count == 0);

            var deleted1 = DiagnosticSkills.DeleteCustomSkill(custom1!, dir);
            var afterDel = DiagnosticSkills.LoadAll(dir);
            check("DeleteCustomSkill deletes only target skill file",
                deleted1 && !File.Exists(p1) && File.Exists(p2)
                && afterDel.Any(s => s.Id == "custom-20261226-100002")
                && !afterDel.Any(s => s.Id == "custom-20261226-100001"));

            var reservedRejected = false;
            try { DiagnosticSkills.CreateBlankSkillTemplate(dir, "CON.md"); }
            catch (ArgumentException) { reservedRejected = true; }
            check("CreateBlankSkillTemplate rejects Windows reserved device name", reservedRejected);

            // 2) LoadAll emits warning when two custom files share the same skill id
            var dupA = Path.Combine(dir, "dup-a.md");
            var dupB = Path.Combine(dir, "dup-b.md");
            const string dupMd = "---\nid: shared-id\nname: 重复测试\nscope: general\npriority: 5\n---\n\n正文";
            File.WriteAllText(dupA, dupMd, new UTF8Encoding(false));
            File.WriteAllText(dupB, dupMd, new UTF8Encoding(false));
            var dupWarnings = new List<string>();
            _ = DiagnosticSkills.LoadAll(dir, dupWarnings);
            check("DiagnosticSkills.LoadAll warns on duplicate custom skill IDs",
                dupWarnings.Any(w => w.Contains("shared-id", StringComparison.OrdinalIgnoreCase)));

            // 3) DuplicateSkillToCustom escapes special YAML characters cleanly
            var tricky = new DiagnosticSkill
            {
                Id = "tricky-src",
                Name = "标题: 含\"引号\" #标记",
                Description = "描述: [数组] 与 \\反斜杠\\",
                Scope = AiSkillScope.General,
                Priority = 20,
                AlwaysOn = false,
                Triggers = ["foo: bar", "[baz]", "has \"quote\""],
                Body = "内容",
                Markdown = "---\nid: tricky-src\nname: tricky\n---\n\n内容",
                IsCustom = false
            };
            var dupPath = DiagnosticSkills.DuplicateSkillToCustom(tricky, dir);
            var parsedDup = DiagnosticSkills.TryParseSkillMarkdown(File.ReadAllText(dupPath, Encoding.UTF8), dupPath, isCustom: true);
            check("DuplicateSkillToCustom preserves YAML special chars on round-trip",
                parsedDup is not null
                && parsedDup.Name.Contains("标题: 含\"引号\" #标记", StringComparison.Ordinal)
                && parsedDup.Description == tricky.Description
                && parsedDup.Triggers.Count == 3
                && parsedDup.Triggers[0] == "foo: bar"
                && parsedDup.Triggers[1] == "[baz]"
                && parsedDup.Triggers[2] == "has \"quote\"");
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }

        // 4) AiCompletionResult.Accumulate merges partial usage deltas (e.g. Anthropic message_start + message_delta)
        var mergedRes = AiCompletionResult.Accumulate(200, [
            new AiStreamDelta { Kind = AiDeltaKind.Usage, Usage = new AiUsage { InputTokens = 123, OutputTokens = 1 } },
            new AiStreamDelta { Kind = AiDeltaKind.Text, Text = "ok" },
            new AiStreamDelta { Kind = AiDeltaKind.Usage, Usage = new AiUsage { OutputTokens = 45 } },
            new AiStreamDelta { Kind = AiDeltaKind.Finish, FinishReason = "end_turn", IsTerminal = true }
        ], markInterruptedIfNoTerminal: true);
        check("AiCompletionResult.Accumulate preserves InputTokens across partial Usage deltas",
            mergedRes.Success
            && mergedRes.Usage is { InputTokens: 123, OutputTokens: 45 });

        // 5) ParseResponsesFull flags embedded error object even without failed status
        var respWithErr = AiProtocolCodec.ParseNonStreamingResponse(AiApiProtocol.OpenAiResponses, 200, "{\"output\":[],\"error\":{\"message\":\"quota exceeded\",\"code\":\"rate_limit\"}}");
        check("ParseResponsesFull fails when embedded error object is present",
            !respWithErr.Success && (respWithErr.ErrorMessage ?? "").Contains("quota exceeded", StringComparison.OrdinalIgnoreCase));

        // 6) AiClient.SendAsync sanitizes explicit ApiKey in transport exceptions
        const string secretKey = "sec-xyz-987654321";
        using (var secretClient = new AiClient(new MockHttpMessageHandler((_, _) =>
            throw new HttpRequestException($"Upstream rejected {secretKey} on socket"))))
        {
            var prof = new AiModelProfile
            {
                Protocol = AiApiProtocol.OpenAiChatCompletions,
                BaseUrl = "https://example.invalid/v1",
                Model = "test-model-a",
                ApiKey = secretKey,
                EnableStreaming = false
            };
            var errRes = await secretClient.SendAsync(prof, [new AiChatMessage(AiChatRole.User, "hi")]);
            check("AiClient.SendAsync redacts ApiKey from caught transport exception",
                !errRes.Success && !(errRes.ErrorMessage ?? "").Contains(secretKey, StringComparison.Ordinal));
        }

        // 7) TestConnectionAsync enforces Responses minimum max_output_tokens=16 when user configured 1..15
        string? capturedBody = null;
        using (var probeClient = new AiClient(new MockHttpMessageHandler((req, _) =>
        {
            capturedBody = req.Body;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"pong\"}]}]}", Encoding.UTF8, "application/json")
            });
        })))
        {
            var prof = new AiModelProfile
            {
                Protocol = AiApiProtocol.OpenAiResponses,
                BaseUrl = "https://example.invalid/v1",
                Model = "test-model-a",
                MaxOutputTokens = 5,
                EnableStreaming = false
            };
            var pingRes = await probeClient.TestConnectionAsync(prof);
            check("TestConnectionAsync clamps OpenAI Responses MaxOutputTokens below 16 up to 16",
                pingRes.Success && capturedBody is not null && capturedBody.Contains("\"max_output_tokens\":16", StringComparison.Ordinal));
        }
    }
}
