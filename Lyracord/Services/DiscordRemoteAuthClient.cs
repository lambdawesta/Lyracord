using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DSharpPlus.Entities;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Windows.Networking.Sockets;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.Core;
using Windows.Storage.Streams;
using Windows.System.Threading;

namespace Unicord.Universal.Services
{
    internal sealed class RemoteAuthUserInfo
    {
        public string UserId { get; set; }
        public string Username { get; set; }
        public string AvatarUrl { get; set; }
    }

    /// <summary>
    /// Implements Discord Remote Auth v2 (QR Code Login) over WinRT MessageWebSocket + CNG RSA-OAEP-SHA256
    /// for full compatibility with Windows 10 Mobile (15254) and Desktop.
    /// </summary>
    internal sealed class DiscordRemoteAuthClient : IDisposable
    {
        private const string GatewayUrl = "wss://remote-auth-gateway.discord.gg/?v=2";

        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();

        private CryptographicKey _keyPair;
        private string _encodedPublicKey;
        private int _timeoutMs = 120000;
        private MessageWebSocket _ws;
        private DataWriter _writer;
        private ThreadPoolTimer _heartbeatTimer;
        private ThreadPoolTimer _timeoutTimer;
        private volatile bool _disposed;
        private volatile bool _completed;

        public Func<DiscordCaptchaRequest, Task<DiscordCaptchaResponse>> CaptchaHandler { get; set; }

        public event Action<string, int> QrReady;
        public event Action<RemoteAuthUserInfo> UserScanned;
        public event Action Confirming;
        public event Action<string> CaptchaBlocked;
        public event Action<string> TokenReceived;
        public event Action Cancelled;
        public event Action<string> Failed;

        public async Task StartAsync()
        {
            if (_disposed)
                return;

            try
            {
                await Task.Run(() =>
                {
                    var rsaProvider = AsymmetricKeyAlgorithmProvider.OpenAlgorithm(AsymmetricAlgorithmNames.RsaOaepSha256);
                    _keyPair = rsaProvider.CreateKeyPair(2048);
                    var spki = _keyPair.ExportPublicKey(CryptographicPublicKeyBlobType.X509SubjectPublicKeyInfo);
                    _encodedPublicKey = CryptographicBuffer.EncodeToBase64String(spki);
                }, _cts.Token).ConfigureAwait(false);

                await DiscordAuthService.FetchFingerprintAsync(_cts.Token).ConfigureAwait(false);

                if (_disposed || _cts.IsCancellationRequested)
                    return;

                _ws = new MessageWebSocket();
                _ws.Control.MessageType = SocketMessageType.Utf8;
                _ws.SetRequestHeader("Origin", "https://discord.com");
                try { _ws.SetRequestHeader("User-Agent", DSharpPlus.Utilities.GetUserAgent()); } catch { }

                _ws.MessageReceived += OnMessageReceived;
                _ws.Closed += OnSocketClosed;

                await _ws.ConnectAsync(new Uri(GatewayUrl)).AsTask(_cts.Token).ConfigureAwait(false);
                if (_disposed || _cts.IsCancellationRequested)
                    return;

                _writer = new DataWriter(_ws.OutputStream)
                {
                    UnicodeEncoding = Windows.Storage.Streams.UnicodeEncoding.Utf8
                };

                try { VoiceDiagnostics.Log("QR-вход: соединение с remote-auth-gateway открыто"); } catch { }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (!_disposed && !_completed)
                {
                    try { VoiceDiagnostics.Log("QR-вход: ошибка подключения", ex); } catch { }
                    Failed?.Invoke(ex.Message);
                }
            }
        }

        private async void OnMessageReceived(MessageWebSocket sender, MessageWebSocketMessageReceivedEventArgs args)
        {
            if (_disposed || _completed)
                return;

            string text = null;
            try
            {
                using (var reader = args.GetDataReader())
                {
                    reader.UnicodeEncoding = Windows.Storage.Streams.UnicodeEncoding.Utf8;
                    text = reader.ReadString(reader.UnconsumedBufferLength);
                }

                if (string.IsNullOrWhiteSpace(text))
                    return;

                var json = JObject.Parse(text);
                var op = json.Value<string>("op");

                switch (op)
                {
                    case "hello":
                    {
                        var hbMs = Math.Max(5000, json.Value<int?>("heartbeat_interval") ?? 41250);
                        _timeoutMs = Math.Max(30000, json.Value<int?>("timeout_ms") ?? 120000);
                        StartTimers(hbMs, _timeoutMs);
                        await SendJsonAsync(new JObject
                        {
                            ["op"] = "init",
                            ["encoded_public_key"] = _encodedPublicKey
                        }).ConfigureAwait(false);
                        break;
                    }

                    case "nonce_proof":
                    {
                        var encNonce = json.Value<string>("encrypted_nonce");
                        var decrypted = DecryptBase64(encNonce);
                        var sha = HashAlgorithmProvider.OpenAlgorithm(HashAlgorithmNames.Sha256);
                        var hashBuf = sha.HashData(CryptographicBuffer.CreateFromByteArray(decrypted));
                        CryptographicBuffer.CopyToByteArray(hashBuf, out var hashBytes);
                        var proof = ToBase64Url(hashBytes);
                        await SendJsonAsync(new JObject
                        {
                            ["op"] = "nonce_proof",
                            ["proof"] = proof
                        }).ConfigureAwait(false);
                        break;
                    }

                    case "pending_remote_init":
                    {
                        var fingerprint = json.Value<string>("fingerprint");
                        if (!string.IsNullOrWhiteSpace(fingerprint))
                        {
                            try { VoiceDiagnostics.Log("QR-вход: QR-код сформирован"); } catch { }
                            QrReady?.Invoke($"https://discord.com/ra/{fingerprint}", _timeoutMs);
                        }
                        break;
                    }

                    case "pending_ticket":
                    case "pending_finish":
                    {
                        var encUser = json.Value<string>("encrypted_user_payload");
                        if (!string.IsNullOrWhiteSpace(encUser))
                        {
                            var plain = Encoding.UTF8.GetString(DecryptBase64(encUser));
                            var parts = plain.Split(new[] { ':' }, 4);
                            var userId = parts.Length > 0 ? parts[0] : string.Empty;
                            var discrim = parts.Length > 1 ? parts[1] : "0";
                            var avatarHash = parts.Length > 2 ? parts[2] : string.Empty;
                            var username = parts.Length > 3 ? parts[3] : userId;
                            var display = (string.IsNullOrEmpty(discrim) || discrim == "0") ? username : $"{username}#{discrim}";
                            var avatarUrl = (!string.IsNullOrEmpty(avatarHash) && avatarHash != "0" && !string.IsNullOrEmpty(userId))
                                ? $"https://cdn.discordapp.com/avatars/{userId}/{avatarHash}.png?size=128"
                                : null;

                            try { VoiceDiagnostics.Log("QR-вход: QR-код отсканирован на телефоне"); } catch { }
                            UserScanned?.Invoke(new RemoteAuthUserInfo
                            {
                                UserId = userId,
                                Username = display,
                                AvatarUrl = avatarUrl
                            });
                        }
                        break;
                    }

                    case "pending_login":
                    {
                        var ticket = json.Value<string>("ticket");
                        if (string.IsNullOrWhiteSpace(ticket))
                            throw new InvalidOperationException("Discord sent an empty login ticket.");

                        StopTimers();
                        Confirming?.Invoke();

                        string captchaKey = null;
                        string captchaRqToken = null;
                        string captchaSessionId = null;

                        while (!_disposed && !_cts.IsCancellationRequested)
                        {
                            var res = await DiscordAuthService.ExchangeRemoteAuthTicketAsync(
                                ticket,
                                captchaKey,
                                captchaRqToken,
                                captchaSessionId,
                                _cts.Token).ConfigureAwait(false);

                            if (res.Succeeded)
                            {
                                var token = Encoding.UTF8.GetString(DecryptBase64(res.EncryptedToken));
                                CompleteWithToken(token);
                                return;
                            }

                            if (res.CaptchaRequired)
                            {
                                if (CaptchaHandler != null && res.CaptchaRequest != null)
                                {
                                    var captchaResp = await CaptchaHandler(res.CaptchaRequest).ConfigureAwait(false);
                                    if (!string.IsNullOrWhiteSpace(captchaResp.Solution))
                                    {
                                        captchaKey = captchaResp.Solution;
                                        captchaRqToken = res.CaptchaRequest.RequestToken;
                                        captchaSessionId = res.CaptchaRequest.SessionId;
                                        continue;
                                    }

                                    FailAndDispose("CAPTCHA_CANCELLED");
                                    return;
                                }

                                _completed = true;
                                CaptchaBlocked?.Invoke(res.CaptchaRequest?.Service ?? "hcaptcha");
                                Dispose();
                                return;
                            }

                            FailAndDispose(res.ErrorMessage ?? "Ticket exchange failed.");
                            return;
                        }
                        break;
                    }

                    case "finish":
                    {
                        var encToken = json.Value<string>("encrypted_token");
                        if (!string.IsNullOrWhiteSpace(encToken))
                        {
                            var token = Encoding.UTF8.GetString(DecryptBase64(encToken));
                            CompleteWithToken(token);
                        }
                        break;
                    }

                    case "cancel":
                    {
                        _completed = true;
                        StopTimers();
                        try { VoiceDiagnostics.Log("QR-вход: вход отменён на устройстве"); } catch { }
                        Cancelled?.Invoke();
                        Dispose();
                        break;
                    }

                    case "heartbeat_ack":
                        break;
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (!_disposed && !_completed)
                {
                    try { VoiceDiagnostics.Log("QR-вход: ошибка обработки сообщения", ex); } catch { }
                    FailAndDispose(ex.Message);
                }
            }
        }

        private void FailAndDispose(string reason)
        {
            if (_disposed || _completed)
                return;

            _completed = true;
            Failed?.Invoke(reason);
            Dispose();
        }

        private void CompleteWithToken(string token)
        {
            if (_completed || _disposed)
                return;

            _completed = true;
            try { VoiceDiagnostics.Log("QR-вход: токен получен успешно"); } catch { }
            TokenReceived?.Invoke(token);
            Dispose();
        }

        private void OnSocketClosed(IWebSocket sender, WebSocketClosedEventArgs args)
        {
            if (!_disposed && !_completed)
            {
                try { VoiceDiagnostics.Log($"QR-вход: сокет закрыт ({args.Code})"); } catch { }
                Failed?.Invoke($"WS closed ({args.Code})");
            }
        }

        private void StartTimers(int heartbeatMs, int timeoutMs)
        {
            StopTimers();
            _heartbeatTimer = ThreadPoolTimer.CreatePeriodicTimer(async _ =>
            {
                if (_disposed || _completed)
                    return;
                try
                {
                    await SendJsonAsync(new JObject { ["op"] = "heartbeat" }).ConfigureAwait(false);
                }
                catch { }
            }, TimeSpan.FromMilliseconds(heartbeatMs));

            _timeoutTimer = ThreadPoolTimer.CreateTimer(_ =>
            {
                if (_disposed || _completed)
                    return;
                _completed = true;
                try { VoiceDiagnostics.Log("QR-вход: истёк срок действия QR-кода"); } catch { }
                Failed?.Invoke("EXPIRED");
                Dispose();
            }, TimeSpan.FromMilliseconds(timeoutMs));
        }

        private void StopTimers()
        {
            try { _heartbeatTimer?.Cancel(); } catch { }
            _heartbeatTimer = null;
            try { _timeoutTimer?.Cancel(); } catch { }
            _timeoutTimer = null;
        }

        private byte[] DecryptBase64(string base64)
        {
            var cipherBuf = CryptographicBuffer.DecodeFromBase64String(base64);
            var plainBuf = CryptographicEngine.Decrypt(_keyPair, cipherBuf, null);
            CryptographicBuffer.CopyToByteArray(plainBuf, out var bytes);
            return bytes;
        }

        private static string ToBase64Url(byte[] bytes)
            => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private async Task SendJsonAsync(JObject payload)
        {
            await _sendLock.WaitAsync(_cts.Token).ConfigureAwait(false);
            try
            {
                if (_disposed || _writer == null)
                    return;
                _writer.WriteString(payload.ToString(Formatting.None));
                await _writer.StoreAsync().AsTask(_cts.Token).ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;

            StopTimers();
            try { _cts.Cancel(); } catch { }

            if (_ws != null)
            {
                try { _ws.MessageReceived -= OnMessageReceived; } catch { }
                try { _ws.Closed -= OnSocketClosed; } catch { }
                try { _ws.Close(1000, "done"); } catch { }
                try { _ws.Dispose(); } catch { }
                _ws = null;
            }

            try { _writer?.Dispose(); } catch { }
            _writer = null;
            try { _cts.Dispose(); } catch { }
        }
    }
}
