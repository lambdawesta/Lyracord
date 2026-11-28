using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DSharpPlus;
using DSharpPlus.Entities;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Unicord.Universal.Services
{
    internal sealed class AuthLoginResult
    {
        public string Token { get; set; }
        public bool MfaRequired { get; set; }
        public string MfaTicket { get; set; }
        public bool TotpAvailable { get; set; }
        public bool SmsAvailable { get; set; }
        public bool BackupAvailable { get; set; }
        /// <summary>A security key / passkey is set up (WebAuthn): not available on Windows 10 Mobile.</summary>
        public bool WebAuthnAvailable { get; set; }
        /// <summary>Returned with the 2FA ticket; the official client sends it back with the code.</summary>
        public string LoginInstanceId { get; set; }
        public bool CaptchaRequired { get; set; }
        public DiscordCaptchaRequest CaptchaRequest { get; set; }
        public string ErrorMessage { get; set; }

        public bool Succeeded => !string.IsNullOrWhiteSpace(Token);
    }

    internal sealed class RemoteAuthExchangeResult
    {
        public string EncryptedToken { get; set; }
        public bool CaptchaRequired { get; set; }
        public DiscordCaptchaRequest CaptchaRequest { get; set; }
        public string ErrorMessage { get; set; }

        public bool Succeeded => !string.IsNullOrWhiteSpace(EncryptedToken);
    }

    /// <summary>
    /// Handles Discord v9 REST authentication endpoints (experiments fingerprint, email/password login,
    /// TOTP/SMS/backup 2FA, and Remote Auth v2 ticket exchange) using shared DSharpPlus cookies and identity headers.
    /// </summary>
    internal static class DiscordAuthService
    {
        private const string BaseApiUrl = "https://discord.com/api/v9";
        private static readonly HttpClient Http = CreateHttpClient();
        private static string _fingerprint;

        private static HttpClient CreateHttpClient()
        {
            var handler = new HttpClientHandler
            {
                UseCookies = true,
                CookieContainer = DSharpPlus.Utilities.SharedCookies,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };

            var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(25)
            };

            DSharpPlus.Utilities.ApplyBrowserHeaders(client.DefaultRequestHeaders, "https://discord.com/login");
            return client;
        }

        public static void ResetSession()
        {
            _fingerprint = null;
            DSharpPlus.Utilities.ClearSharedCookies();
        }

        public static async Task<string> FetchFingerprintAsync(CancellationToken ct = default)
        {
            if (!string.IsNullOrWhiteSpace(_fingerprint))
                return _fingerprint;

            try
            {
                using (var req = new HttpRequestMessage(HttpMethod.Get, $"{BaseApiUrl}/experiments"))
                using (var resp = await Http.SendAsync(req, ct).ConfigureAwait(false))
                {
                    if (resp.IsSuccessStatusCode)
                    {
                        var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        var json = JObject.Parse(body);
                        var fp = json.Value<string>("fingerprint");
                        if (!string.IsNullOrWhiteSpace(fp))
                        {
                            _fingerprint = fp;
                            try { VoiceDiagnostics.Log("Авторизация: получен fingerprint сессии"); } catch { }
                            return _fingerprint;
                        }
                    }
                }
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                try { VoiceDiagnostics.Log("Авторизация: experiments недоступен", ex); } catch { }
            }

            return _fingerprint;
        }

        public static async Task<AuthLoginResult> LoginWithPasswordAsync(
            string login,
            string password,
            string captchaKey = null,
            string captchaRqToken = null,
            string captchaSessionId = null,
            CancellationToken ct = default)
        {
            var fp = await FetchFingerprintAsync(ct).ConfigureAwait(false);
            var payload = new JObject
            {
                ["login"] = login,
                ["password"] = password,
                ["undelete"] = false,
                ["login_source"] = null,
                ["gift_code_sku_id"] = null
            };

            if (!string.IsNullOrWhiteSpace(captchaKey))
                payload["captcha_key"] = captchaKey;
            if (!string.IsNullOrWhiteSpace(captchaRqToken))
                payload["captcha_rqtoken"] = captchaRqToken;

            return await PostAuthJsonAsync(
                $"{BaseApiUrl}/auth/login",
                payload,
                fp,
                captchaKey,
                captchaRqToken,
                captchaSessionId,
                ct).ConfigureAwait(false);
        }

        public static async Task<AuthLoginResult> VerifyMfaAsync(
            string ticket,
            string code,
            bool isSms,
            bool backupAvailable,
            string loginInstanceId = null,
            string captchaKey = null,
            string captchaRqToken = null,
            string captchaSessionId = null,
            CancellationToken ct = default)
        {
            var fp = await FetchFingerprintAsync(ct).ConfigureAwait(false);
            var cleanCode = (code ?? string.Empty).Trim();
            string endpoint;

            if (isSms)
            {
                endpoint = $"{BaseApiUrl}/auth/mfa/sms";
            }
            else if (backupAvailable && cleanCode.Replace("-", "").Length == 8)
            {
                endpoint = $"{BaseApiUrl}/auth/mfa/backup";
                cleanCode = cleanCode.Replace("-", "");
            }
            else
            {
                endpoint = $"{BaseApiUrl}/auth/mfa/totp";
                cleanCode = cleanCode.Replace(" ", "");
            }

            var payload = new JObject
            {
                ["code"] = cleanCode,
                ["ticket"] = ticket,
                ["login_source"] = null,
                ["gift_code_sku_id"] = null
            };
            if (!string.IsNullOrWhiteSpace(loginInstanceId))
                payload["login_instance_id"] = loginInstanceId;
            if (!string.IsNullOrWhiteSpace(captchaKey))
                payload["captcha_key"] = captchaKey;
            if (!string.IsNullOrWhiteSpace(captchaRqToken))
                payload["captcha_rqtoken"] = captchaRqToken;

            return await PostAuthJsonAsync(endpoint, payload, fp, captchaKey, captchaRqToken, captchaSessionId, ct).ConfigureAwait(false);
        }

        public static async Task<(bool Ok, string PhoneHint, string ErrorMessage)> SendMfaSmsAsync(
            string ticket,
            CancellationToken ct = default)
        {
            var fp = await FetchFingerprintAsync(ct).ConfigureAwait(false);
            var payload = new JObject { ["ticket"] = ticket };
            var (status, body) = await SendJsonAsync($"{BaseApiUrl}/auth/mfa/sms/send", payload, fp, null, null, null, ct).ConfigureAwait(false);
            if (status >= 200 && status < 300)
            {
                try
                {
                    var obj = JObject.Parse(body);
                    return (true, obj.Value<string>("phone"), null);
                }
                catch
                {
                    return (true, null, null);
                }
            }

            return (false, null, ExtractErrorMessage(body, status));
        }

        public static async Task<RemoteAuthExchangeResult> ExchangeRemoteAuthTicketAsync(
            string ticket,
            string captchaKey = null,
            string captchaRqToken = null,
            string captchaSessionId = null,
            CancellationToken ct = default)
        {
            var fp = await FetchFingerprintAsync(ct).ConfigureAwait(false);
            var payload = new JObject { ["ticket"] = ticket };
            var (status, body) = await SendJsonAsync(
                $"{BaseApiUrl}/users/@me/remote-auth/login",
                payload,
                fp,
                captchaKey,
                captchaRqToken,
                captchaSessionId,
                ct).ConfigureAwait(false);

            var json = TryParseJson(body);
            if (json != null && json["captcha_key"] != null)
            {
                var req = DiscordCaptchaRequest.FromJson(body);
                var service = string.IsNullOrWhiteSpace(req?.Service) ? "hcaptcha" : req.Service;
                try { VoiceDiagnostics.Log($"QR-вход: Discord запросил капчу ({service})"); } catch { }
                return new RemoteAuthExchangeResult
                {
                    CaptchaRequired = true,
                    CaptchaRequest = req
                };
            }

            if (status < 200 || status >= 300)
            {
                var err = ExtractErrorMessage(body, status);
                try { VoiceDiagnostics.Log($"QR-вход: ошибка обмена тикета ({err})"); } catch { }
                return new RemoteAuthExchangeResult { ErrorMessage = err };
            }

            var encryptedToken = json?.Value<string>("encrypted_token");
            if (string.IsNullOrWhiteSpace(encryptedToken))
                return new RemoteAuthExchangeResult { ErrorMessage = "Discord did not return an encrypted token." };

            return new RemoteAuthExchangeResult { EncryptedToken = encryptedToken };
        }

        private static async Task<AuthLoginResult> PostAuthJsonAsync(
            string url,
            JObject payload,
            string fingerprint,
            string captchaKey,
            string captchaRqToken,
            string captchaSessionId,
            CancellationToken ct)
        {
            var (status, body) = await SendJsonAsync(
                url,
                payload,
                fingerprint,
                captchaKey,
                captchaRqToken,
                captchaSessionId,
                ct).ConfigureAwait(false);

            var json = TryParseJson(body);
            if (json != null)
            {
                var token = json.Value<string>("token");
                if (!string.IsNullOrWhiteSpace(token))
                    return new AuthLoginResult { Token = token };

                if (json.Value<bool?>("mfa") == true && !string.IsNullOrWhiteSpace(json.Value<string>("ticket")))
                {
                    try { VoiceDiagnostics.Log("Авторизация: требуется подтверждение 2FA"); } catch { }
                    return new AuthLoginResult
                    {
                        MfaRequired = true,
                        MfaTicket = json.Value<string>("ticket"),
                        TotpAvailable = json.Value<bool?>("totp") ?? true,
                        SmsAvailable = json.Value<bool?>("sms") ?? false,
                        BackupAvailable = json.Value<bool?>("backup") ?? false,
                        WebAuthnAvailable = json["webauthn"] != null && json["webauthn"].Type != JTokenType.Null,
                        LoginInstanceId = json.Value<string>("login_instance_id")
                    };
                }

                if (json["captcha_key"] != null)
                {
                    var req = DiscordCaptchaRequest.FromJson(body);
                    var service = string.IsNullOrWhiteSpace(req?.Service) ? "hcaptcha" : req.Service;
                    try { VoiceDiagnostics.Log($"Авторизация: Discord запросил капчу ({service})"); } catch { }
                    return new AuthLoginResult
                    {
                        CaptchaRequired = true,
                        CaptchaRequest = req
                    };
                }
            }

            var err = ExtractErrorMessage(body, status);
            try { VoiceDiagnostics.Log($"Авторизация: {err}"); } catch { }
            return new AuthLoginResult { ErrorMessage = err };
        }

        private static async Task<(int StatusCode, string Body)> SendJsonAsync(
            string url,
            JObject payload,
            string fingerprint,
            string captchaKey,
            string captchaRqToken,
            string captchaSessionId,
            CancellationToken ct)
        {
            using (var req = new HttpRequestMessage(HttpMethod.Post, url))
            {
                if (!string.IsNullOrWhiteSpace(fingerprint))
                    req.Headers.TryAddWithoutValidation("X-Fingerprint", fingerprint);
                if (!string.IsNullOrWhiteSpace(captchaKey))
                    req.Headers.TryAddWithoutValidation("X-Captcha-Key", captchaKey);
                if (!string.IsNullOrWhiteSpace(captchaRqToken))
                    req.Headers.TryAddWithoutValidation("X-Captcha-Rqtoken", captchaRqToken);
                if (!string.IsNullOrWhiteSpace(captchaSessionId))
                    req.Headers.TryAddWithoutValidation("X-Captcha-Session-Id", captchaSessionId);

                req.Content = new StringContent(payload.ToString(Formatting.None), Encoding.UTF8, "application/json");
                using (var resp = await Http.SendAsync(req, ct).ConfigureAwait(false))
                {
                    var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    return ((int)resp.StatusCode, body);
                }
            }
        }

        private static JObject TryParseJson(string body)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(body))
                    return JObject.Parse(body);
            }
            catch { }
            return null;
        }

        private static string ExtractErrorMessage(string body, int statusCode)
        {
            var obj = TryParseJson(body);
            if (obj != null)
            {
                var nested = FindFirstNestedError(obj["errors"]);
                var msg = obj.Value<string>("message");
                var codeTok = obj["code"];
                var codeStr = (codeTok != null && codeTok.Type != JTokenType.Null) ? codeTok.ToString() : null;

                if (!string.IsNullOrWhiteSpace(nested))
                    return string.IsNullOrWhiteSpace(codeStr) ? nested : $"{nested} (#{codeStr})";

                if (!string.IsNullOrWhiteSpace(msg))
                    return string.IsNullOrWhiteSpace(codeStr) ? msg : $"{msg} (#{codeStr})";

                var keys = string.Join(",", obj.Properties().Select(p => p.Name).Take(6));
                return string.IsNullOrWhiteSpace(codeStr)
                    ? $"HTTP {statusCode} (keys={keys})"
                    : $"HTTP {statusCode} (code={codeStr}, keys={keys})";
            }

            return $"HTTP {statusCode}";
        }

        private static string FindFirstNestedError(JToken token)
        {
            if (token == null)
                return null;

            if (token is JObject obj)
            {
                if (obj["_errors"] is JArray arr && arr.Count > 0)
                {
                    var msg = arr[0]?["message"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(msg))
                        return msg;
                }

                foreach (var prop in obj.Properties())
                {
                    var found = FindFirstNestedError(prop.Value);
                    if (!string.IsNullOrWhiteSpace(found))
                        return found;
                }
            }
            else if (token is JArray array)
            {
                foreach (var item in array)
                {
                    var found = FindFirstNestedError(item);
                    if (!string.IsNullOrWhiteSpace(found))
                        return found;
                }
            }

            return null;
        }
    }
}
