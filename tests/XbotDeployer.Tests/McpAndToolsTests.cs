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

internal static class McpAndToolsTests
{
    public static void RunAll(Action<string, bool> check, Func<string> newTempDir)
    {
        TestAgentConfigPersistence(check, newTempDir);
        TestShadowBotLogReader(check, newTempDir);
        TestGitHubRepoClient(check);
        TestToolRegistryAndPermissions(check, newTempDir);
        TestProtocolCodecToolCalling(check);
        TestAiClientToolLoop(check, newTempDir);
        TestMcpServerSpec2026(check, newTempDir);
        TestMcpCliParsing(check);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    private static HttpResponseMessage JsonResp(HttpStatusCode code, string json)
        => new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static void TestAgentConfigPersistence(Action<string, bool> check, Func<string> newTempDir)
    {
        var dir = newTempDir();
        try
        {
            var cfgPath = Path.Combine(dir, "ai_config.json");
            var store = new AiConfigStore(cfgPath);
            var legacy = new AiConfigData { SchemaVersion = 1 };
            File.WriteAllText(cfgPath, "{\"schemaVersion\":1,\"activeProfileId\":null,\"profiles\":[]}", Encoding.UTF8);
            var loadedLegacy = store.Load();
            check("AiConfigStore loads legacy JSON without agent block safely",
                loadedLegacy.Agent.RepositoryUrl == AiProtocolDefaults.DefaultRepositoryUrl
                && loadedLegacy.Agent.EnableTools
                && loadedLegacy.Agent.Permissions.AllowReadLocal
                && loadedLegacy.Agent.Permissions.AllowReadGitHub
                && !loadedLegacy.Agent.Permissions.AllowLocalWrite
                && !loadedLegacy.Agent.Permissions.AllowGitHubWrite);

            legacy.Agent.RepositoryUrl = "https://github.com/tom613951/XbotDeployer";
            legacy.Agent.GitHubToken = "ghp_super_secret_token_1234";
            legacy.Agent.Permissions.AllowLocalWrite = true;
            legacy.Agent.Permissions.AllowGitHubWrite = true;
            legacy.Agent.Permissions.MaxToolRounds = 12;
            legacy.Agent.Mcp.Enabled = true;
            legacy.Agent.Mcp.Port = 48001;
            legacy.Agent.Mcp.AuthToken = "mcp_bearer_secret_5678";
            store.Save(legacy);

            var raw = File.ReadAllText(cfgPath, Encoding.UTF8);
            var reloaded = store.Load();
            check("AiConfigStore encrypts GitHubToken and Mcp.AuthToken with DPAPI and round-trips",
                raw.Contains("dpapi:", StringComparison.Ordinal)
                && !raw.Contains("ghp_super_secret_token_1234", StringComparison.Ordinal)
                && !raw.Contains("mcp_bearer_secret_5678", StringComparison.Ordinal)
                && reloaded.Agent.GitHubToken == "ghp_super_secret_token_1234"
                && reloaded.Agent.Mcp.AuthToken == "mcp_bearer_secret_5678"
                && reloaded.Agent.Permissions.AllowLocalWrite
                && reloaded.Agent.Permissions.AllowGitHubWrite
                && reloaded.Agent.Permissions.MaxToolRounds == 12
                && reloaded.Agent.Mcp.Enabled
                && reloaded.Agent.Mcp.Port == 48001);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    private static void TestShadowBotLogReader(Action<string, bool> check, Func<string> newTempDir)
    {
        var root = newTempDir();
        try
        {
            var logDir = Path.Combine(root, "log");
            Directory.CreateDirectory(logDir);
            File.WriteAllText(Path.Combine(logDir, "20261230.log"), string.Join("\n", new[]
            {
                "2026-12-30 17:28:28,170 [1] [INFO] : Create engine",
                "2026-12-30 17:28:33,094 [94] [ERROR] : [AppRuntime] python process exit with stderr:",
                "Traceback (most recent call last):",
                "  File \"add_one_month.py\", line 13, in <module>",
                "    from dateutil.relativedelta import relativedelta",
                "ModuleNotFoundError: No module named 'dateutil'",
                "token=SECRET_SHOULD_MASK",
                "2026-12-30 17:28:33,107 [94] [INFO] : python engine started, pid:36156"
            }), Encoding.UTF8);
            File.WriteAllText(Path.Combine(logDir, "20261230.engine.log"), string.Join("\n", new[]
            {
                "2026-12-30 09:51:13,322 [Main] [INFO] : engine start pid:33580",
                "2026-12-30 17:28:29,587 [Main] [INFO] : [APP_INFO] raw={'appId': 'd008c89f'}"
            }), Encoding.UTF8);
            var summary = ShadowBotLogReader.ReadRecentErrorsSummary(root, includeEngineLog: true, explicitSecrets: ["SECRET_SHOULD_MASK"]);
            check("ShadowBotLogReader extracts traceback, engine appId, and redacts secrets",
                summary.Contains("ModuleNotFoundError: No module named 'dateutil'", StringComparison.Ordinal)
                && summary.Contains("engine start pid:33580", StringComparison.Ordinal)
                && summary.Contains("d008c89f", StringComparison.Ordinal)
                && !summary.Contains("SECRET_SHOULD_MASK", StringComparison.Ordinal));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    private static void TestGitHubRepoClient(Action<string, bool> check)
    {
        check("GitHubRepoClient.TryParseRepo accepts URL/.git/shorthand and rejects non-GitHub",
            GitHubRepoClient.TryParseRepo("https://github.com/tom613951/XbotDeployer", out var o1, out var r1, out _) && o1 == "tom613951" && r1 == "XbotDeployer"
            && GitHubRepoClient.TryParseRepo("https://github.com/tom613951/XbotDeployer.git", out var o2, out var r2, out _) && o2 == "tom613951" && r2 == "XbotDeployer"
            && GitHubRepoClient.TryParseRepo("tom613951/XbotDeployer", out var o3, out var r3, out _) && o3 == "tom613951" && r3 == "XbotDeployer"
            && !GitHubRepoClient.TryParseRepo("https://evil.example/a/b", out _, out _, out _));

        check("GitHubRepoClient.TryValidateRepoPath rejects traversal and rooted paths",
            GitHubRepoClient.TryValidateRepoPath("src/Core/File.cs", out var pOk) && pOk == "src/Core/File.cs"
            && !GitHubRepoClient.TryValidateRepoPath("../secret", out _)
            && !GitHubRepoClient.TryValidateRepoPath("C:\\Windows\\win.ini", out _));

        var calls = new List<string>();
        using var handler = new StubHandler((req, _) =>
        {
            calls.Add($"{req.Method} {req.RequestUri!.AbsolutePath}");
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Get && path == "/repos/tom613951/XbotDeployer")
                return Task.FromResult(JsonResp(HttpStatusCode.OK, "{\"full_name\":\"tom613951/XbotDeployer\",\"default_branch\":\"main\",\"html_url\":\"https://github.com/tom613951/XbotDeployer\"}"));
            if (req.Method == HttpMethod.Get && path.StartsWith("/repos/tom613951/XbotDeployer/contents/README.md"))
            {
                var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("# XbotDeployer\nhello"));
                return Task.FromResult(JsonResp(HttpStatusCode.OK, "{\"type\":\"file\",\"sha\":\"abc\",\"size\":19,\"content\":\"" + b64 + "\"}"));
            }
            if (req.Method == HttpMethod.Post && path == "/repos/tom613951/XbotDeployer/issues")
                return Task.FromResult(JsonResp(HttpStatusCode.Created, "{\"number\":42,\"title\":\"Bug\",\"html_url\":\"https://github.com/tom613951/XbotDeployer/issues/42\"}"));
            if (req.Method == HttpMethod.Get && path == "/repos/tom613951/XbotDeployer/git/ref/heads/main")
                return Task.FromResult(JsonResp(HttpStatusCode.OK, "{\"object\":{\"sha\":\"deadbeef\"}}"));
            if (req.Method == HttpMethod.Post && path == "/repos/tom613951/XbotDeployer/git/refs")
                return Task.FromResult(JsonResp(HttpStatusCode.Created, "{\"ref\":\"refs/heads/fix-1\"}"));
            if (req.Method == HttpMethod.Put && path == "/repos/tom613951/XbotDeployer/contents/README.md")
                return Task.FromResult(JsonResp(HttpStatusCode.OK, "{\"content\":{\"path\":\"README.md\"}}"));
            if (req.Method == HttpMethod.Post && path == "/repos/tom613951/XbotDeployer/pulls")
                return Task.FromResult(JsonResp(HttpStatusCode.Created, "{\"number\":99,\"title\":\"Fix\",\"html_url\":\"https://github.com/tom613951/XbotDeployer/pull/99\"}"));
            return Task.FromResult(JsonResp(HttpStatusCode.NotFound, "{\"message\":\"not found\"}"));
        });
        using var gh = new GitHubRepoClient(handler);
        var repoUrl = "https://github.com/tom613951/XbotDeployer";
        var info = gh.GetRepoInfoAsync(repoUrl, null).GetAwaiter().GetResult();
        var file = gh.ReadFileAsync(repoUrl, "README.md", null, null).GetAwaiter().GetResult();
        var issueNoTok = gh.CreateIssueAsync(repoUrl, "Bug", "Body", null, "").GetAwaiter().GetResult();
        var issue = gh.CreateIssueAsync(repoUrl, "Bug", "Body", ["bug"], "tok").GetAwaiter().GetResult();
        var pr = gh.CreatePullRequestAsync(repoUrl, "Fix", "Desc", "fix-1", [new GitHubFileChange("README.md", "updated")], null, null, "tok").GetAwaiter().GetResult();
        check("GitHubRepoClient read, issue, and 4-step PR creation work end-to-end",
            info.Success && file.Success && file.Text.Contains("# XbotDeployer", StringComparison.Ordinal)
            && !issueNoTok.Success
            && issue.Success && issue.Text.Contains("#42", StringComparison.Ordinal)
            && pr.Success && pr.Text.Contains("#99", StringComparison.Ordinal)
            && calls.Contains("POST /repos/tom613951/XbotDeployer/git/refs")
            && calls.Contains("PUT /repos/tom613951/XbotDeployer/contents/README.md")
            && calls.Contains("POST /repos/tom613951/XbotDeployer/pulls"));
    }

    private static void TestToolRegistryAndPermissions(Action<string, bool> check, Func<string> newTempDir)
    {
        var names = XbotToolRegistry.All.Select(t => t.Name).ToList();
        var sorted = names.OrderBy(n => n, StringComparer.Ordinal).ToList();
        check("XbotToolRegistry returns 16 tools in deterministic alphabetical order",
            names.Count == 16 && names.SequenceEqual(sorted));

        var root = newTempDir();
        try
        {
            var ctxDenied = new XbotToolContext
            {
                AgentSettings = new AiAgentSettings { Permissions = new AiToolPermissions { AllowLocalWrite = false, AllowGitHubWrite = false } },
                ShadowBotRoot = root
            };
            var deniedLocal = XbotToolExecutor.ExecuteAsync("env_share_install_hook", "{}", ctxDenied).GetAwaiter().GetResult();
            var deniedGh = XbotToolExecutor.ExecuteAsync("github_create_issue", "{\"title\":\"x\",\"body\":\"y\"}", ctxDenied).GetAwaiter().GetResult();
            var okSkills = XbotToolExecutor.ExecuteAsync("skills_list", "{}", ctxDenied).GetAwaiter().GetResult();
            check("XbotToolExecutor enforces fail-closed permissions identically",
                deniedLocal.IsError && deniedLocal.Text.Contains("权限拒绝", StringComparison.Ordinal)
                && deniedGh.IsError && deniedGh.Text.Contains("权限拒绝", StringComparison.Ordinal)
                && !okSkills.IsError && okSkills.Text.Contains("envshare-hook-uac", StringComparison.Ordinal));

            var confirmed = false;
            var ctxConfirmReject = new XbotToolContext
            {
                AgentSettings = new AiAgentSettings { Permissions = new AiToolPermissions { AllowLocalWrite = true } },
                ShadowBotRoot = root,
                ConfirmWriteAsync = (_, _, _) => { confirmed = true; return Task.FromResult(false); }
            };
            var rejected = XbotToolExecutor.ExecuteAsync("env_share_install_hook", "{\"dryRun\":true}", ctxConfirmReject).GetAwaiter().GetResult();
            check("XbotToolExecutor rejects write tool when interactive confirmation declines",
                confirmed && rejected.IsError && rejected.Text.Contains("用户拒绝", StringComparison.Ordinal));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    private static void TestProtocolCodecToolCalling(Action<string, bool> check)
    {
        var tools = XbotToolRegistry.GetPermittedTools(new AiToolPermissions { AllowReadLocal = true, AllowReadGitHub = false });
        var msgs = new List<AiChatMessage>
        {
            new(AiChatRole.Developer, "sys"),
            new(AiChatRole.User, "hi"),
            new() { Role = AiChatRole.Assistant, Content = "", ToolCalls = [new AiToolCall { Id = "c1", Name = "skills_list", ArgumentsJson = "{}", ThoughtSignature = "sig1" }] },
            new() { Role = AiChatRole.Tool, ToolCallId = "c1", ToolName = "skills_list", Content = "[]" }
        };
        foreach (var proto in Enum.GetValues<AiApiProtocol>())
        {
            var p = new AiModelProfile { Protocol = proto, BaseUrl = "https://example.test/v1", Model = "m1", ApiKey = "k" };
            var req = AiProtocolCodec.BuildRequest(p, msgs, stream: false, tools: tools);
            using var doc = JsonDocument.Parse(req.Body);
            check($"AiProtocolCodec serializes tools & tool turns for {proto}",
                doc.RootElement.TryGetProperty("tools", out var tEl) && tEl.GetArrayLength() > 0
                && (proto != AiApiProtocol.GeminiApi || req.Body.Contains("thoughtSignature", StringComparison.Ordinal)));
        }

        var chatParsed = AiProtocolCodec.ParseNonStreamingResponse(AiApiProtocol.OpenAiChatCompletions, 200,
            "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":null,\"tool_calls\":[{\"id\":\"id1\",\"type\":\"function\",\"function\":{\"name\":\"skills_list\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}]}");
        var respParsed = AiProtocolCodec.ParseNonStreamingResponse(AiApiProtocol.OpenAiResponses, 200,
            "{\"status\":\"completed\",\"output\":[{\"type\":\"function_call\",\"call_id\":\"id2\",\"name\":\"skills_list\",\"arguments\":\"{}\"}]}");
        var anthParsed = AiProtocolCodec.ParseNonStreamingResponse(AiApiProtocol.AnthropicMessages, 200,
            "{\"content\":[{\"type\":\"tool_use\",\"id\":\"id3\",\"name\":\"skills_list\",\"input\":{}}],\"stop_reason\":\"tool_use\"}");
        var gemParsed = AiProtocolCodec.ParseNonStreamingResponse(AiApiProtocol.GeminiApi, 200,
            "{\"candidates\":[{\"content\":{\"parts\":[{\"functionCall\":{\"name\":\"skills_list\",\"args\":{}},\"thoughtSignature\":\"s9\"}]}}]}");
        check("AiProtocolCodec parses tool calls across all 4 protocols",
            chatParsed.ToolCalls.Count == 1 && chatParsed.ToolCalls[0].Id == "id1"
            && respParsed.ToolCalls.Count == 1 && respParsed.ToolCalls[0].Id == "id2"
            && anthParsed.ToolCalls.Count == 1 && anthParsed.ToolCalls[0].Id == "id3"
            && gemParsed.ToolCalls.Count == 1 && gemParsed.ToolCalls[0].ThoughtSignature == "s9");
    }

    private static void TestAiClientToolLoop(Action<string, bool> check, Func<string> newTempDir)
    {
        var root = newTempDir();
        try
        {
            var round = 0;
            string? secondBody = null;
            using var handler = new StubHandler(async (req, _) =>
            {
                round++;
                var body = await req.Content!.ReadAsStringAsync();
                if (round == 1)
                {
                    return JsonResp(HttpStatusCode.OK,
                        "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":null,\"tool_calls\":[{\"id\":\"t1\",\"type\":\"function\",\"function\":{\"name\":\"skills_list\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5,\"total_tokens\":15}}");
                }
                secondBody = body;
                return JsonResp(HttpStatusCode.OK,
                    "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"诊断完成\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":20,\"completion_tokens\":4,\"total_tokens\":24}}");
            });
            using var client = new AiClient(handler);
            var profile = new AiModelProfile { Protocol = AiApiProtocol.OpenAiChatCompletions, BaseUrl = "https://mock.test/v1", Model = "m1", ApiKey = "k" };
            var ctx = new XbotToolContext { AgentSettings = new AiAgentSettings(), ShadowBotRoot = root };
            var res = client.SendWithToolsAsync(profile, [new AiChatMessage(AiChatRole.User, "check")], ctx).GetAwaiter().GetResult();
            check("AiClient.SendWithToolsAsync executes tool call loop and accumulates usage",
                res.Success && round == 2 && res.Text == "诊断完成"
                && secondBody is not null && secondBody.Contains("envshare-hook-uac", StringComparison.Ordinal)
                && res.Usage?.TotalTokens == 39);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    private static void TestMcpServerSpec2026(Action<string, bool> check, Func<string> newTempDir)
    {
        var root = newTempDir();
        try
        {
            var agent = new AiAgentSettings
            {
                Permissions = new AiToolPermissions { AllowReadLocal = true, AllowReadGitHub = true, AllowLocalWrite = false, AllowGitHubWrite = false },
                Mcp = new McpServerSettings { AuthToken = "tok-123" }
            };
            var server = new McpServer(() => new XbotToolContext { AgentSettings = agent, ShadowBotRoot = root });

            // 1. server/discover (MCP 2026-07-28)
            var discResp = server.HandleHttpPostAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"server/discover\",\"params\":{\"_meta\":{\"io.modelcontextprotocol/protocolVersion\":\"2026-07-28\"}}}",
                "2026-07-28", "http://127.0.0.1:5173", "Bearer tok-123").GetAwaiter().GetResult();
            using var discDoc = JsonDocument.Parse(discResp.Body!);
            var dr = discDoc.RootElement.GetProperty("result");
            check("MCP 2026-07-28 server/discover returns resultType, supportedVersions, serverInfo _meta, and cache hints",
                discResp.StatusCode == 200
                && dr.GetProperty("resultType").GetString() == "complete"
                && dr.GetProperty("supportedVersions").EnumerateArray().Any(v => v.GetString() == "2026-07-28")
                && dr.GetProperty("_meta").TryGetProperty("io.modelcontextprotocol/serverInfo", out _)
                && dr.TryGetProperty("ttlMs", out _));

            // 2. Security & protocol guards: 403 origin, 401 auth, 400 -32022 unsupported version, 400 mismatch, 404 unknown method, 202 notification
            var badOrigin = server.HandleHttpPostAsync("{}", "2026-07-28", "https://evil.example", "Bearer tok-123").GetAwaiter().GetResult();
            var badAuth = server.HandleHttpPostAsync("{}", "2026-07-28", null, "Bearer wrong").GetAwaiter().GetResult();
            var badVer = server.HandleHttpPostAsync("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"ping\",\"params\":{\"_meta\":{\"io.modelcontextprotocol/protocolVersion\":\"1999-01-01\"}}}", "1999-01-01", null, "Bearer tok-123").GetAwaiter().GetResult();
            var mismatch = server.HandleHttpPostAsync("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"ping\",\"params\":{\"_meta\":{\"io.modelcontextprotocol/protocolVersion\":\"2026-07-28\"}}}", "2025-11-25", null, "Bearer tok-123").GetAwaiter().GetResult();
            var notFound = server.HandleHttpPostAsync("{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"no/such\"}", "2026-07-28", null, "Bearer tok-123").GetAwaiter().GetResult();
            var notif = server.HandleHttpPostAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}", "2026-07-28", null, "Bearer tok-123").GetAwaiter().GetResult();
            check("MCP Streamable HTTP enforces 403 Origin, 401 Bearer, 400 -32022, 400 header mismatch, 404 -32601, and 202 notification",
                badOrigin.StatusCode == 403 && badAuth.StatusCode == 401
                && badVer.StatusCode == 400 && badVer.Body!.Contains("-32022", StringComparison.Ordinal)
                && mismatch.StatusCode == 400 && mismatch.Body!.Contains("-32023", StringComparison.Ordinal)
                && notFound.StatusCode == 404 && notFound.Body!.Contains("-32601", StringComparison.Ordinal)
                && notif.StatusCode == 202 && notif.Body is null);

            // 3. Legacy initialize + Mcp-Session-Id compat
            var initResp = server.HandleHttpPostAsync("{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-11-25\"}}", null, null, "Bearer tok-123").GetAwaiter().GetResult();
            check("MCP legacy initialize negotiates 2025-11-25 and emits Mcp-Session-Id",
                initResp.StatusCode == 200 && initResp.Headers.ContainsKey("Mcp-Session-Id") && initResp.Body!.Contains("\"2025-11-25\"", StringComparison.Ordinal));

            // 4. Shared tool & permission parity + resources + prompts + stdio
            var listTools = server.HandleJsonRpcAsync("{\"jsonrpc\":\"2.0\",\"id\":6,\"method\":\"tools/list\"}").GetAwaiter().GetResult()!;
            var callDenied = server.HandleJsonRpcAsync("{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"tools/call\",\"params\":{\"name\":\"github_create_issue\",\"arguments\":{\"title\":\"a\",\"body\":\"b\"}}}").GetAwaiter().GetResult()!;
            var callOk = server.HandleJsonRpcAsync("{\"jsonrpc\":\"2.0\",\"id\":8,\"method\":\"tools/call\",\"params\":{\"name\":\"skills_list\",\"arguments\":{}}}").GetAwaiter().GetResult()!;
            var resList = server.HandleJsonRpcAsync("{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":\"resources/list\"}").GetAwaiter().GetResult()!;
            var resRead = server.HandleJsonRpcAsync("{\"jsonrpc\":\"2.0\",\"id\":10,\"method\":\"resources/read\",\"params\":{\"uri\":\"xbot://skills/index\"}}").GetAwaiter().GetResult()!;
            var promptGet = server.HandleJsonRpcAsync("{\"jsonrpc\":\"2.0\",\"id\":11,\"method\":\"prompts/get\",\"params\":{\"name\":\"diagnose_env_share\",\"arguments\":{\"error\":\"dateutil\"}}}").GetAwaiter().GetResult()!;
            check("MCP tools/resources/prompts match built-in AI tools and enforce identical permissions",
                listTools.Contains("github_create_pr", StringComparison.Ordinal) && listTools.Contains("annotations", StringComparison.Ordinal)
                && callDenied.Contains("\"isError\":true", StringComparison.Ordinal)
                && callOk.Contains("\"isError\":false", StringComparison.Ordinal) && callOk.Contains("structuredContent", StringComparison.Ordinal)
                && resList.Contains("xbot://logs/shadowbot-runtime", StringComparison.Ordinal)
                && resRead.Contains("envshare-hook-uac", StringComparison.Ordinal)
                && promptGet.Contains("dateutil", StringComparison.Ordinal));

            using var input = new StringReader("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}\n{\"jsonrpc\":\"2.0\",\"id\":99,\"method\":\"ping\"}\n");
            using var output = new StringWriter();
            server.RunStdioAsync(input, output).GetAwaiter().GetResult();
            var outLines = output.ToString().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            check("MCP RunStdioAsync handles notifications silently, answers ping, and exits on EOF",
                outLines.Length == 1 && outLines[0].Contains("\"id\":99", StringComparison.Ordinal) && outLines[0].Contains("complete", StringComparison.Ordinal));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    private static void TestMcpCliParsing(Action<string, bool> check)
    {
        var stdio = App.ParseCliCommand(["--mcp-stdio", "--root", "C:\\SB"]);
        var http = App.ParseCliCommand(["--mcp-http", "--port=48123"]);
        var badPort = App.ParseCliCommand(["--mcp-http", "--port", "99999"]);
        check("App.ParseCliCommand parses --mcp-stdio, --mcp-http, --port and rejects invalid port",
            stdio.IsCli && stdio.Error is null && stdio.Args.Mode == App.CliMode.McpStdio && stdio.Args.RootDir == "C:\\SB"
            && http.IsCli && http.Error is null && http.Args.Mode == App.CliMode.McpHttp && http.Args.McpPort == 48123
            && badPort.Error is not null);
    }
}