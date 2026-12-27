using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace XbotDeployer.Core;

public static class AuthService
{
    private const string DefaultBasicAuth = "Basic c25zOlQ3c3ZGY0lMNGZvUGoxajk=";

    public static async Task<(bool Success, string Message, JsonElement? Data)> LoginShadowBotAsync(
        string username,
        string password,
        string authHeader = DefaultBasicAuth,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
        {
            return (false, "用户名或密码不能为空", null);
        }

        string encryptedPwd;
        try
        {
            encryptedPwd = CryptoHelper.EncryptPassword(password);
        }
        catch (Exception ex)
        {
            return (false, $"密码 RSA 加密失败: {ex.Message}", null);
        }

        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", authHeader);

        using var formContent = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("crypt", "metal"),
            new KeyValuePair<string, string>("grant_type", "password"),
            new KeyValuePair<string, string>("scope", "all"),
            new KeyValuePair<string, string>("username", username.Trim()),
            new KeyValuePair<string, string>("password", encryptedPwd)
        });

        try
        {
            using var response = await client.PostAsync("https://api.yingdao.com/oauth/token", formContent, ct).ConfigureAwait(false);
            var resStr = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            JsonDocument? doc = null;
            try
            {
                doc = JsonDocument.Parse(resStr);
            }
            catch
            {
                // Non-JSON payload falls through to truncated HTTP status message below.
            }

            using (doc)
            {
                if (doc is not null && doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var root = doc.RootElement;
                    if (root.TryGetProperty("access_token", out var tokenProp) &&
                        tokenProp.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(tokenProp.GetString()))
                    {
                        return (true, "登录成功", root.Clone());
                    }

                    string? msg = null;
                    if (root.TryGetProperty("msg", out var m) && m.ValueKind == JsonValueKind.String)
                    {
                        msg = m.GetString();
                    }
                    else if (root.TryGetProperty("error_description", out var ed) && ed.ValueKind == JsonValueKind.String)
                    {
                        msg = ed.GetString();
                    }

                    if (string.IsNullOrWhiteSpace(msg))
                    {
                        msg = "账号或密码不正确";
                    }
                    return (false, $"登录失败: {msg}", null);
                }
            }

            var preview = CommonUtil.TruncateForDisplay(resStr, 200);
            return (false, $"登录失败 (HTTP {(int)response.StatusCode}): {preview}", null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException)
        {
            return (false, "登录请求超时，请检查网络连接", null);
        }
        catch (Exception ex)
        {
            return (false, $"登录网络异常: {ex.Message}", null);
        }
    }
}
