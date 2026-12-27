using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace XbotDeployer.Core;

public sealed class ShadowBotDeployer : IDisposable
{
    private readonly string _apiBaseUrl;
    private readonly HttpClient _httpClient;
    private bool _disposed;

    public ShadowBotDeployer(string apiBaseUrl = "https://api.yingdao.com")
    {
        _apiBaseUrl = apiBaseUrl.TrimEnd('/');
        _httpClient = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        _httpClient.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
        _httpClient.DefaultRequestHeaders.Add("Accept", "application/json, text/plain, */*");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _httpClient.Dispose();
    }

    private static bool TryReadIntCode(JsonElement root, out int code)
    {
        code = 0;
        if (!root.TryGetProperty("code", out var cp)) return false;
        if (cp.ValueKind == JsonValueKind.Number && cp.TryGetInt32(out code)) return true;
        if (cp.ValueKind == JsonValueKind.String && int.TryParse(cp.GetString(), out code)) return true;
        return false;
    }

    private static bool TryReadSuccessFlag(JsonElement root)
    {
        return root.TryGetProperty("success", out var sp) && sp.ValueKind == JsonValueKind.True;
    }

    private static string? TryReadStringProperty(JsonElement obj, string propertyName)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        return obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
    }

    private static async Task<(bool Success, string Message, JsonElement? Data)> ParseApiResponseAsync(
        HttpResponseMessage resp,
        string opName,
        string successMessage,
        string defaultFailMsg,
        bool handleUnauthorized,
        CancellationToken ct)
    {
        var resStr = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (resp.IsSuccessStatusCode)
        {
            try
            {
                using var doc = JsonDocument.Parse(resStr);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return (false, $"{opName}失败: 服务端返回非预期 JSON 格式", null);
                }

                var hasCode = TryReadIntCode(root, out var code);
                var success = TryReadSuccessFlag(root);
                if ((hasCode && code == 200) || success)
                {
                    JsonElement? data = null;
                    if (root.TryGetProperty("data", out var dp) &&
                        dp.ValueKind != JsonValueKind.Null &&
                        dp.ValueKind != JsonValueKind.Undefined)
                    {
                        data = dp.Clone();
                    }
                    return (true, successMessage, data);
                }

                var msg = TryReadStringProperty(root, "msg") ?? defaultFailMsg;
                return (false, $"{opName}失败: {msg}", null);
            }
            catch (JsonException)
            {
                var preview = CommonUtil.TruncateForDisplay(resStr, 200);
                return (false, $"{opName}返回非 JSON 数据: {preview}", null);
            }
        }

        if (handleUnauthorized && (int)resp.StatusCode == 401)
        {
            return (false, $"{opName}失败: 接收方 Token 已过期，请重新登录", null);
        }

        var errPreview = CommonUtil.TruncateForDisplay(resStr, 200);
        return (false, $"{opName}请求异常 (HTTP {(int)resp.StatusCode}): {errPreview}", null);
    }

    public async Task<(bool Success, string Message, JsonElement? Data)> AssignUploadUrlAsync(
        string targetToken,
        string appId,
        int version = 1,
        string appType = "app",
        bool isBot = true,
        CancellationToken ct = default)
    {
        var url = $"{_apiBaseUrl}/api/client/app/file/assignUploadUrl";
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.TryAddWithoutValidation("Authorization", $"bearer {targetToken}");
        request.Headers.TryAddWithoutValidation("Xybot-Client-RequestId", Guid.NewGuid().ToString());

        var payload = new { appId, appType, version, isBot };
        request.Content = new StringContent(JsonSerializer.Serialize(payload, CommonUtil.JsonCompactOptions), Encoding.UTF8, "application/json");

        try
        {
            using var resp = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
            return await ParseApiResponseAsync(resp, "分配云存储资源", "云存储资源分配成功", "未知错误", handleUnauthorized: true, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, $"请求云存储资源异常: {ex.Message}", null);
        }
    }

    public async Task<(bool Success, string Message)> UploadFileToCloudAsync(
        string uploadUrl,
        string filePath,
        string description = "文件",
        Action<string>? progressCallback = null,
        CancellationToken ct = default)
    {
        if (!File.Exists(filePath))
        {
            return (false, $"本地文件不存在: {filePath}");
        }

        var fileSize = new FileInfo(filePath).Length;
        progressCallback?.Invoke($"正在上传 {description} 至云端 ({CommonUtil.FormatBytes(fileSize)})...");

        try
        {
            using var putStream = File.OpenRead(filePath);
            using var putContent = new StreamContent(putStream);
            using var putResponse = await _httpClient.PutAsync(uploadUrl, putContent, ct).ConfigureAwait(false);
            if (putResponse.IsSuccessStatusCode)
            {
                return (true, $"{description}云端上传成功");
            }

            var putError = CommonUtil.TruncateForDisplay(await putResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false), 160);

            // Fallback try POST with a fresh stream because the PUT request consumed the first stream.
            using var postStream = File.OpenRead(filePath);
            using var postContent = new StreamContent(postStream);
            using var postResponse = await _httpClient.PostAsync(uploadUrl, postContent, ct).ConfigureAwait(false);
            if (postResponse.IsSuccessStatusCode)
            {
                return (true, $"{description}云端上传成功");
            }

            var postError = CommonUtil.TruncateForDisplay(await postResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false), 160);
            return (false, $"上传失败 (PUT {(int)putResponse.StatusCode}: {putError} | POST {(int)postResponse.StatusCode}: {postError})");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, $"上传 {description} 网络异常: {ex.Message}");
        }
    }

    public async Task<(bool Success, string Message, JsonElement? Data)> CreateDevelopAppAsync(
        string targetToken,
        string appId,
        string appName,
        JsonObject pkgData,
        string packageMd5,
        CancellationToken ct = default)
    {
        var url = $"{_apiBaseUrl}/api/client/app/develop/create";
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.TryAddWithoutValidation("Authorization", $"bearer {targetToken}");
        request.Headers.TryAddWithoutValidation("Xybot-Client-RequestId", Guid.NewGuid().ToString());

        // 对齐官方应用规范与 Xbot Deployer.exe 原生协议：
        // 1. appPackage 仅包含核心元数据与统计信息，严禁在 appPackage 中序列化 flows / flow_groups 数组。
        // 2. appType 始终为 "app"，与 assignUploadUrl 保持一致。
        // 3. 字符使用 JsonCompactOptions (UnsafeRelaxedJsonEscaping) 原样 UTF-8 传输。
        var appPackage = new JsonObject
        {
            ["activities"] = new JsonArray(),
            ["appFlowParamList"] = new JsonArray(),
            ["appIcon"] = "",
            ["appType"] = "app",
            ["customItems"] = new JsonObject
            {
                ["gifUrl"] = "",
                ["imageName"] = "",
                ["imageUrl"] = "",
                ["uiaType"] = "PC",
                ["videoUrl"] = ""
            },
            ["description"] = "",
            ["elementLibraryCodes"] = new JsonArray(),
            ["enableViewSource"] = "false",
            ["externalDependencies"] = pkgData["external_dependencies"] != null
                ? JsonNode.Parse(pkgData["external_dependencies"]!.ToJsonString(CommonUtil.JsonCompactOptions))
                : new JsonArray(),
            ["instruction"] = "",
            ["internalDependencies"] = pkgData["internaldependencies"] != null
                ? JsonNode.Parse(pkgData["internaldependencies"]!.ToJsonString(CommonUtil.JsonCompactOptions))
                : new JsonArray(),
            ["internalautodependencies"] = pkgData["internalautodependencies"] != null
                ? JsonNode.Parse(pkgData["internalautodependencies"]!.ToJsonString(CommonUtil.JsonCompactOptions))
                : new JsonArray(),
            ["ipaasDependencies"] = new JsonArray(),
            ["name"] = appName,
            ["packageCode"] = "",
            ["statistics"] = new JsonObject
            {
                ["blockCount"] = 1,
                ["flowCount"] = 1,
                ["magicBlockCount"] = 0,
                ["sourceLineCount"] = 0
            },
            ["uiTags"] = "",
            ["uiaType"] = "PC",
            ["videoUrl"] = ""
        };

        var payload = new JsonObject
        {
            ["appId"] = appId,
            ["appPackage"] = appPackage,
            ["elementLibraryStatus"] = 0,
            ["groupId"] = "",
            ["packageMd5"] = packageMd5
        };

        request.Content = new StringContent(payload.ToJsonString(CommonUtil.JsonCompactOptions), Encoding.UTF8, "application/json");

        try
        {
            using var resp = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
            return await ParseApiResponseAsync(resp, "创建应用", "接收方账号应用同步创建成功", "创建应用失败", handleUnauthorized: true, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, $"创建应用网络异常: {ex.Message}", null);
        }
    }

    public async Task<bool> SaveDevelopTimeAsync(string targetToken, string appId, CancellationToken ct = default)
    {
        var url = $"{_apiBaseUrl}/api/client/app/developInfo/developTime/save";
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.TryAddWithoutValidation("Authorization", $"bearer {targetToken}");

        var now = DateTime.Now;
        var payload = new
        {
            appId,
            startTime = (now - TimeSpan.FromMinutes(2)).ToString("yyyy-MM-dd HH:mm:ss"),
            endTime = now.ToString("yyyy-MM-dd HH:mm:ss")
        };
        request.Content = new StringContent(JsonSerializer.Serialize(payload, CommonUtil.JsonCompactOptions), Encoding.UTF8, "application/json");

        try
        {
            using var resp = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return false;
            var resStr = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(resStr)) return true;
            using var doc = JsonDocument.Parse(resStr);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            return (TryReadIntCode(doc.RootElement, out var code) && code == 200) || TryReadSuccessFlag(doc.RootElement);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> VerifyAppInTargetListAsync(string targetToken, string appId, CancellationToken ct = default)
    {
        var url = $"{_apiBaseUrl}/api/client/app/develop/list";
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.TryAddWithoutValidation("Authorization", $"bearer {targetToken}");

        var payload = new
        {
            pageDTO = new { page = "1", size = "1000" },
            groupId = (string?)null,
            name = "",
            pageType = "1",
            sortBy = "4"
        };
        request.Content = new StringContent(JsonSerializer.Serialize(payload, CommonUtil.JsonCompactOptions), Encoding.UTF8, "application/json");

        try
        {
            using var resp = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return false;
            var resStr = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(resStr);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("data", out var dataArr) &&
                dataArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in dataArr.EnumerateArray())
                {
                    if (string.Equals(TryReadStringProperty(item, "appId"), appId, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }
            return false;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    public async Task<(bool Success, string Message)> PublishAppCloudAsync(
        string targetToken,
        string appId,
        string versionLog = "版本更新",
        CancellationToken ct = default)
    {
        var url = $"{_apiBaseUrl}/api/client/publish/publish";
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.TryAddWithoutValidation("Authorization", $"bearer {targetToken}");
        request.Headers.TryAddWithoutValidation("Xybot-Client-RequestId", Guid.NewGuid().ToString());

        var payload = new { appId, versionLog };
        request.Content = new StringContent(JsonSerializer.Serialize(payload, CommonUtil.JsonCompactOptions), Encoding.UTF8, "application/json");

        try
        {
            using var resp = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
            var (ok, msg, _) = await ParseApiResponseAsync(resp, "云端应用发版", "云端应用发版成功", "发版失败", handleUnauthorized: true, ct).ConfigureAwait(false);
            return (ok, msg);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, $"云端应用发版网络异常: {ex.Message}");
        }
    }

    public async Task<(bool Success, string Message)> DeploySingleAppAsync(
        string targetToken,
        string robotDir,
        string? newAppName = null,
        bool encryptPython = false,
        bool autoPublish = true,
        Action<string>? logCallback = null,
        CancellationToken ct = default)
    {
        string? zipPath = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            var freshUuid = Guid.NewGuid().ToString();
            var appDisplayName = newAppName ?? Path.GetFileName(robotDir);

            logCallback?.Invoke($"[INFO] 开始打包应用: {appDisplayName} (UUID: {freshUuid})");
            var (builtZip, pkgMd5, pkgData, pkgJsonPath) = Packager.BuildAppPackage(
                robotDir: robotDir,
                newAppName: newAppName,
                newUuid: freshUuid,
                encryptPython: encryptPython,
                logCallback: logCallback,
                ct: ct
            );
            zipPath = builtZip;

            var zipSize = new FileInfo(zipPath).Length;
            logCallback?.Invoke($"[SUCCESS] 打包完成 | 包大小: {CommonUtil.FormatBytes(zipSize)} | MD5: {pkgMd5}");

            var robotType = pkgData["robot_type"]?.ToString() ?? "app";
            var typeDesc = robotType == "activity" ? "指令集" : "应用包";

            // 1. Assign upload URL for package.bot
            logCallback?.Invoke($"[INFO] 正在申请云存储资源 ({typeDesc} package.bot)...");
            var (okBot, msgBot, resDataBot) = await AssignUploadUrlAsync(
                targetToken: targetToken,
                appId: freshUuid,
                version: 1,
                appType: "app",
                isBot: true,
                ct: ct
            ).ConfigureAwait(false);
            if (!okBot || resDataBot is not { ValueKind: JsonValueKind.Object } botDataObj)
            {
                var err = okBot ? "云存储返回数据结构异常 (package.bot)" : msgBot;
                logCallback?.Invoke($"[ERROR] {err}");
                return (false, err);
            }

            var uploadBotUrl = TryReadStringProperty(botDataObj, "uploadUrl");
            if (string.IsNullOrEmpty(uploadBotUrl))
            {
                var err = "云存储返回信息缺少 uploadUrl (package.bot)";
                logCallback?.Invoke($"[ERROR] {err}");
                return (false, err);
            }

            // 2. Upload package.bot
            var (upOkBot, upMsgBot) = await UploadFileToCloudAsync(uploadBotUrl, zipPath, $"{typeDesc} (package.bot)", logCallback, ct).ConfigureAwait(false);
            if (!upOkBot)
            {
                logCallback?.Invoke($"[ERROR] {upMsgBot}");
                return (false, upMsgBot);
            }

            // 3. Assign upload URL for package.json
            logCallback?.Invoke("[INFO] 正在申请元数据云存储资源 (package.json)...");
            var (okJson, msgJson, resDataJson) = await AssignUploadUrlAsync(
                targetToken: targetToken,
                appId: freshUuid,
                version: 1,
                appType: "app",
                isBot: false,
                ct: ct
            ).ConfigureAwait(false);
            if (!okJson || resDataJson is not { ValueKind: JsonValueKind.Object } jsonDataObj)
            {
                var err = okJson ? "云存储返回数据结构异常 (package.json)" : msgJson;
                logCallback?.Invoke($"[ERROR] {err}");
                return (false, err);
            }

            var uploadJsonUrl = TryReadStringProperty(jsonDataObj, "uploadUrl");
            var jsonFileKeyMd5 = TryReadStringProperty(jsonDataObj, "fileKeyMd5");
            if (string.IsNullOrEmpty(uploadJsonUrl) || string.IsNullOrEmpty(jsonFileKeyMd5))
            {
                var err = "云存储返回信息缺少 uploadUrl 或 fileKeyMd5 (package.json)";
                logCallback?.Invoke($"[ERROR] {err}");
                return (false, err);
            }

            // 4. Upload package.json
            var (upOkJson, upMsgJson) = await UploadFileToCloudAsync(uploadJsonUrl, pkgJsonPath, "元数据 (package.json)", logCallback, ct).ConfigureAwait(false);
            if (!upOkJson)
            {
                logCallback?.Invoke($"[ERROR] {upMsgJson}");
                return (false, upMsgJson);
            }

            // 5. Create app in cloud
            logCallback?.Invoke("[INFO] 正在目标账号下注册创建应用...");
            var (createOk, createMsg, _) = await CreateDevelopAppAsync(
                targetToken: targetToken,
                appId: freshUuid,
                appName: pkgData["name"]?.ToString() ?? appDisplayName,
                pkgData: pkgData,
                packageMd5: jsonFileKeyMd5,
                ct: ct
            ).ConfigureAwait(false);
            if (!createOk)
            {
                logCallback?.Invoke($"[ERROR] {createMsg}");
                return (false, createMsg);
            }

            // 6. Save develop time
            await SaveDevelopTimeAsync(targetToken, freshUuid, ct).ConfigureAwait(false);

            // 7. Auto publish if requested
            if (autoPublish)
            {
                logCallback?.Invoke("[INFO] 正在为目标账号下的新应用执行自动发版...");
                var (pubOk, pubMsg) = await PublishAppCloudAsync(targetToken, freshUuid, "迁移自动发版", ct).ConfigureAwait(false);
                if (pubOk)
                {
                    logCallback?.Invoke("[SUCCESS] 目标云端应用发版成功，接收端已支持实时运行与更新。");
                }
                else
                {
                    logCallback?.Invoke($"[WARN] 目标云端应用自动发版未完成 ({pubMsg})，不影响应用工程本身。");
                }
            }

            // 8. Verify presence in cloud list
            await Task.Delay(500, ct).ConfigureAwait(false);
            var verified = await VerifyAppInTargetListAsync(targetToken, freshUuid, ct).ConfigureAwait(false);
            if (verified)
            {
                logCallback?.Invoke("[SUCCESS] 目标云端应用列表校验通过，应用已就绪。");
            }
            else
            {
                logCallback?.Invoke("[WARN] 目标云端列表正在同步索引中...");
            }

            var finalMsg = $"迁移完成：应用【{pkgData["name"]}】已成功推送至目标账号。";
            logCallback?.Invoke($"[SUCCESS] {finalMsg}");
            return (true, finalMsg);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            logCallback?.Invoke("[WARN] 迁移已取消。");
            return (false, "已取消");
        }
        catch (Exception ex)
        {
            var err = $"应用打包或迁移失败: {ex.Message}";
            logCallback?.Invoke($"[ERROR] {err}");
            return (false, err);
        }
        finally
        {
            if (!string.IsNullOrEmpty(zipPath))
            {
                try
                {
                    var pDir = Path.GetDirectoryName(zipPath);
                    if (!string.IsNullOrEmpty(pDir) && Directory.Exists(pDir))
                    {
                        Directory.Delete(pDir, true);
                    }
                }
                catch
                {
                    // ignore
                }
            }
        }
    }
}
