using System;
using System.Net.Http;
using System.Runtime.InteropServices.WindowsRuntime;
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

namespace Unicord.Universal.Services
{
    /// <summary>
    /// Discord's QR code login (the "remote auth" gateway, v2): this client shows a code, Discord's mobile app
    /// scans and confirms it, and Discord hands back a token of this client's own session.
    ///
    /// 1. Connect to wss://remote-auth-gateway.discord.gg/?v=2; the gateway says hello (heartbeat_interval, timeout_ms).
    /// 2. Send init with a new RSA-2048 public key (SPKI, base64). The gateway answers nonce_proof with a nonce
    ///    encrypted to that key (RSA-OAEP, SHA-256); send back the SHA-256 of the plain nonce, base64url, no padding.
    /// 3. pending_remote_init gives the fingerprint: the QR code is https://discord.com/ra/{fingerprint}.
    /// 4. pending_ticket comes once the phone has scanned it: the user, encrypted ("id:discriminator:avatar:name").
    /// 5. pending_login comes once the phone has confirmed: a ticket, which
    ///    POST /api/v9/users/@me/remote-auth/login turns into encrypted_token. cancel means the phone said no.
    /// </summary>
    internal sealed class RemoteAuthClient : IDisposable
    {
        private const string GatewayUri = "wss://remote-auth-gateway.discord.gg/?v=2";
        private const string LoginUri = "https://discord.com/api/v9/users/@me/remote-auth/login";
        private const string ExperimentsUri = "https://discord.com/api/v9/experiments";
        private const string UserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

        private readonly MessageWebSocket _socket = new MessageWebSocket();
        private readonly TaskCompletionSource<string> _token = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private CryptographicKey _key;
        private DataWriter _writer;
        private int _closed;
        private volatile bool _exchanging;

        /// <summary>The QR code's text, once the gateway has given the fingerprint.</summary>
        public event Action<string> CodeReady;

        /// <summary>The phone has scanned the code: the account's name, to confirm on the phone.</summary>
        public event Action<string> Scanned;

        /// <summary>The code ran out or the session ended; a new client gives a new code.</summary>
        public event Action Expired;

        /// <summary>
        /// Discord wants a captcha before it hands over the token: shows it and gives the solution, or null if
        /// the user gave up. Without one, a captcha fails the login.
        /// </summary>
        public Func<DiscordCaptchaRequest, Task<string>> SolveCaptcha { get; set; }

        /// <summary>Connects and runs the exchange; completes with the token, or fails.</summary>
        public async Task<string> RunAsync()
        {
            var rsa = AsymmetricKeyAlgorithmProvider.OpenAlgorithm(AsymmetricAlgorithmNames.RsaOaepSha256);
            _key = rsa.CreateKeyPair(2048);

            _socket.Control.MessageType = SocketMessageType.Utf8;
            _socket.SetRequestHeader("Origin", "https://discord.com");
            _socket.MessageReceived += OnMessage;
            _socket.Closed += (s, e) => OnClosed();

            await _socket.ConnectAsync(new Uri(GatewayUri));
            _writer = new DataWriter(_socket.OutputStream);

            return await _token.Task;
        }

        public void Cancel()
        {
            _token.TrySetCanceled();
            Dispose();
        }

        private async void OnMessage(MessageWebSocket sender, MessageWebSocketMessageReceivedEventArgs args)
        {
            try
            {
                string text;
                using (var reader = args.GetDataReader())
                {
                    reader.UnicodeEncoding = Windows.Storage.Streams.UnicodeEncoding.Utf8;
                    text = reader.ReadString(reader.UnconsumedBufferLength);
                }

                var msg = JObject.Parse(text);
                if ((string)msg["op"] != "heartbeat_ack")
                    Log("gateway: " + (string)msg["op"]);
                switch ((string)msg["op"])
                {
                    case "hello":
                        StartHeartbeat((int)msg["heartbeat_interval"]);
                        var spki = _key.ExportPublicKey(CryptographicPublicKeyBlobType.X509SubjectPublicKeyInfo);
                        await SendAsync(new JObject { ["op"] = "init", ["encoded_public_key"] = CryptographicBuffer.EncodeToBase64String(spki) });
                        break;

                    case "nonce_proof":
                        var nonce = Decrypt((string)msg["encrypted_nonce"]);
                        var hash = HashAlgorithmProvider.OpenAlgorithm(HashAlgorithmNames.Sha256).HashData(nonce);
                        await SendAsync(new JObject { ["op"] = "nonce_proof", ["proof"] = Base64Url(hash) });
                        break;

                    case "pending_remote_init":
                        CodeReady?.Invoke("https://discord.com/ra/" + (string)msg["fingerprint"]);
                        break;

                    case "pending_ticket":
                        var user = Encoding.UTF8.GetString(Decrypt((string)msg["encrypted_user_payload"]).ToArray()).Split(':');
                        Scanned?.Invoke(user.Length >= 4 ? string.Join(":", user, 3, user.Length - 3) : "");
                        break;

                    case "pending_login":
                        // The exchange can wait minutes on a captcha. The gateway session has to stay open and
                        // heartbeating meanwhile: a session that misses its beats is closed and its ticket stops
                        // working (Discord's 20042 "Invalid remote authentication ticket").
                        _exchanging = true;
                        _token.TrySetResult(await ExchangeTicketAsync((string)msg["ticket"]));
                        Dispose();
                        break;

                    case "cancel":
                        _token.TrySetException(new OperationCanceledException("The login was cancelled on the phone."));
                        Dispose();
                        break;
                }
            }
            catch (Exception ex)
            {
                Log("failed: " + ex.Message);
                _token.TrySetException(ex);
                Dispose();
            }
        }

        /// <summary>
        /// Trades the ticket for the encrypted token, the way Discord's web client does: one cookie jar for every
        /// attempt (a solved captcha is bound to the session that was asked; frstycodes/waffle#126), the fingerprint
        /// a signed-out web client gets from /experiments, X-Super-Properties, locale, time zone and Referer
        /// (yapfast's client.rs). A captcha answer goes back in X-Captcha-Key, with the captcha's X-Captcha-Rqtoken
        /// and X-Captcha-Session-Id (yapfast's captcha.rs), and the request is made again.
        /// </summary>
        private async Task<string> ExchangeTicketAsync(string ticket)
        {
            using (var handler = new HttpClientHandler { UseCookies = true, CookieContainer = new System.Net.CookieContainer() })
            using (var http = new HttpClient(handler))
            {
                http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
                var fingerprint = await GetFingerprintAsync(http);
                var buildNumber = await GetBuildNumberAsync(http);
                var locale = Windows.Globalization.ApplicationLanguages.Languages.Count > 0
                    ? Windows.Globalization.ApplicationLanguages.Languages[0] : "en-US";
                var timezone = new Windows.Globalization.Calendar().GetTimeZone();
                var superProperties = SuperProperties(locale, buildNumber);
                Log($"exchange: fingerprint {(fingerprint != null ? "yes" : "no")}, build {buildNumber}, locale {locale}, zone {timezone}");

                JObject captcha = null;
                string solution = null;
                for (var attempt = 0; attempt < 4; attempt++)
                {
                    var body = new JObject { ["ticket"] = ticket }.ToString(Formatting.None);
                    var request = new HttpRequestMessage(HttpMethod.Post, LoginUri)
                    {
                        Content = new StringContent(body, Encoding.UTF8, "application/json")
                    };
                    request.Headers.TryAddWithoutValidation("Origin", "https://discord.com");
                    request.Headers.TryAddWithoutValidation("Referer", "https://discord.com/login");
                    request.Headers.TryAddWithoutValidation("X-Super-Properties", superProperties);
                    request.Headers.TryAddWithoutValidation("X-Discord-Locale", locale);
                    if (!string.IsNullOrEmpty(timezone))
                        request.Headers.TryAddWithoutValidation("X-Discord-Timezone", timezone);
                    if (!string.IsNullOrEmpty(fingerprint))
                        request.Headers.TryAddWithoutValidation("X-Fingerprint", fingerprint);
                    if (solution != null)
                    {
                        request.Headers.TryAddWithoutValidation("X-Captcha-Key", solution);
                        if (!string.IsNullOrEmpty((string)captcha["captcha_rqtoken"]))
                            request.Headers.TryAddWithoutValidation("X-Captcha-Rqtoken", (string)captcha["captcha_rqtoken"]);
                        if (!string.IsNullOrEmpty((string)captcha["captcha_session_id"]))
                            request.Headers.TryAddWithoutValidation("X-Captcha-Session-Id", (string)captcha["captcha_session_id"]);
                    }

                    var res = await http.SendAsync(request);
                    var text = await res.Content.ReadAsStringAsync();
                    var json = JObject.Parse(text);

                    if (json["encrypted_token"] != null)
                    {
                        Log($"exchange attempt {attempt}: {(int)res.StatusCode}, got the token");
                        return Encoding.UTF8.GetString(Decrypt((string)json["encrypted_token"]).ToArray());
                    }

                    Log($"exchange attempt {attempt} (captcha answered: {solution != null}): {(int)res.StatusCode} {Scrub(json)}");

                    if (json["captcha_key"] == null)
                        throw new InvalidOperationException("Discord refused the login: " + ((string)json["message"] ?? text));

                    if (SolveCaptcha == null)
                        throw new InvalidOperationException("Discord wants a captcha for this login. Log in with a token instead.");

                    captcha = json;

                    // Ask once more without an answer and log what Discord says, to tell a ticket the answer spends
                    // from one the first try already spent (error 20042). The first working QR + captcha login on
                    // Windows 10 Mobile ran with this in place, so it stays until a login without it is tested.
                    if (attempt == 0)
                    {
                        var probe = new HttpRequestMessage(HttpMethod.Post, LoginUri)
                        {
                            Content = new StringContent(body, Encoding.UTF8, "application/json")
                        };
                        foreach (var h in request.Headers)
                            probe.Headers.TryAddWithoutValidation(h.Key, h.Value);
                        var probeRes = await http.SendAsync(probe);
                        var probeJson = JObject.Parse(await probeRes.Content.ReadAsStringAsync());
                        Log($"probe, same ticket again without an answer: {(int)probeRes.StatusCode} {Scrub(probeJson)}");
                    }

                    var started = DateTime.UtcNow;
                    solution = await SolveCaptcha(JsonConvert.DeserializeObject<DiscordCaptchaRequest>(text));
                    Log($"captcha: {(string.IsNullOrWhiteSpace(solution) ? "cancelled" : "solved")} after {(DateTime.UtcNow - started).TotalSeconds:0} s"
                        + (string.IsNullOrWhiteSpace(solution) ? "" : $", answer {solution.Length} chars starting {solution.Substring(0, Math.Min(4, solution.Length))}"));
                    if (string.IsNullOrWhiteSpace(solution))
                        throw new OperationCanceledException("The captcha was cancelled.");
                }

                throw new InvalidOperationException("Discord kept asking for a captcha. Try again, or log in with a token.");
            }
        }

        /// <summary>The fingerprint Discord gives a signed-out web client; its cookies stay in <paramref name="http"/>.</summary>
        private static async Task<string> GetFingerprintAsync(HttpClient http)
        {
            try
            {
                var request = new HttpRequestMessage(HttpMethod.Get, ExperimentsUri);
                request.Headers.TryAddWithoutValidation("Origin", "https://discord.com");
                var res = await http.SendAsync(request);
                return (string)JObject.Parse(await res.Content.ReadAsStringAsync())["fingerprint"];
            }
            catch (Exception ex)
            {
                Log("fingerprint failed: " + ex.Message);
                return null;
            }
        }

        // Yapfast's fallback, from late 2026; the login page's GLOBAL_ENV gives the current one.
        private const long FallbackBuildNumber = 637268;

        /// <summary>The web client's build number, from the login page as yapfast reads it, or the fallback.</summary>
        private static async Task<long> GetBuildNumberAsync(HttpClient http)
        {
            try
            {
                var page = await http.GetStringAsync("https://discord.com/login");
                var match = System.Text.RegularExpressions.Regex.Match(page, "\"BUILD_NUMBER\":\"(\\d+)\"");
                if (match.Success && long.TryParse(match.Groups[1].Value, out var number) && number > 0)
                    return number;
            }
            catch (Exception ex)
            {
                Log("build number failed: " + ex.Message);
            }
            return FallbackBuildNumber;
        }

        /// <summary>X-Super-Properties: the web client's description of itself, base64 JSON (yapfast's properties()).</summary>
        private static string SuperProperties(string locale, long buildNumber)
        {
            var props = new JObject
            {
                ["os"] = "Windows",
                ["browser"] = "Chrome",
                ["device"] = "",
                ["system_locale"] = locale,
                ["has_client_mods"] = false,
                ["browser_user_agent"] = UserAgent,
                ["browser_version"] = "131.0.0.0",
                ["os_version"] = "10",
                ["referrer"] = "",
                ["referring_domain"] = "",
                ["referrer_current"] = "",
                ["referring_domain_current"] = "",
                ["release_channel"] = "stable",
                ["client_build_number"] = buildNumber,
                ["client_event_source"] = null,
                ["client_launch_id"] = Guid.NewGuid().ToString(),
                ["launch_signature"] = LaunchSignature(),
                ["client_heartbeat_session_id"] = Guid.NewGuid().ToString(),
            };
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(props.ToString(Formatting.None)));
        }

        /// <summary>A random v4 UUID with the bits Discord reads as "client modified" cleared (yapfast's launch_signature).</summary>
        private static string LaunchSignature()
        {
            var hex = Guid.NewGuid().ToString("N");
            var bits = System.Numerics.BigInteger.Parse("0" + hex, System.Globalization.NumberStyles.HexNumber);
            var cleared = System.Numerics.BigInteger.Parse("0" + "00801010081008002081004001000800", System.Globalization.NumberStyles.HexNumber);
            var all = System.Numerics.BigInteger.Parse("0" + new string('f', 32), System.Globalization.NumberStyles.HexNumber);
            bits &= all ^ cleared;
            var s = bits.ToString("x32");
            s = s.Substring(s.Length - 32);
            return $"{s.Substring(0, 8)}-{s.Substring(8, 4)}-{s.Substring(12, 4)}-{s.Substring(16, 4)}-{s.Substring(20)}";
        }

        /// <summary>A Discord answer for the log, without anything that would log someone in.</summary>
        private static string Scrub(JObject json)
        {
            var copy = (JObject)json.DeepClone();
            foreach (var key in new[] { "encrypted_token", "token", "captcha_rqdata", "captcha_rqtoken" })
                if (copy[key] != null)
                    copy[key] = "<" + key + ">";
            var text = copy.ToString(Formatting.None);
            return text.Length > 600 ? text.Substring(0, 600) : text;
        }

        private static readonly object LogLock = new object();

        /// <summary>LocalState\qrlogin.log: each step of a QR login, for when Discord refuses one.</summary>
        internal static void Log(string line)
        {
            try
            {
                var path = System.IO.Path.Combine(Windows.Storage.ApplicationData.Current.LocalFolder.Path, "qrlogin.log");
                lock (LogLock)
                    System.IO.File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss.fff") + " " + line + "\r\n");
            }
            catch { }
        }

        private IBuffer Decrypt(string base64) =>
            CryptographicEngine.Decrypt(_key, CryptographicBuffer.DecodeFromBase64String(base64), null);

        private static string Base64Url(IBuffer data) =>
            CryptographicBuffer.EncodeToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private void StartHeartbeat(int interval)
        {
            var stop = _stop.Token;
            Task.Run(async () =>
            {
                try
                {
                    while (!stop.IsCancellationRequested)
                    {
                        await Task.Delay(interval, stop);
                        try
                        {
                            await SendAsync(new JObject { ["op"] = "heartbeat" });
                            if (_exchanging)
                                Log("heartbeat sent during the exchange");
                        }
                        catch (Exception ex) when (!stop.IsCancellationRequested)
                        {
                            Log("heartbeat failed: " + ex.Message);
                            // One send that fails must not end the beats: a missed beat costs the ticket.
                        }
                    }
                }
                catch { }
            });
        }

        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);

        private async Task SendAsync(JObject msg)
        {
            await _sendLock.WaitAsync();
            try
            {
                _writer.WriteString(msg.ToString(Formatting.None));
                await _writer.StoreAsync();
            }
            finally
            {
                _sendLock.Release();
            }
        }

        private void OnClosed()
        {
            Log("gateway closed" + (_exchanging ? " during the exchange" : ""));
            // Once the phone has confirmed, the exchange decides how this ends, not the socket.
            if (_exchanging)
                return;
            if (!_token.Task.IsCompleted)
                Expired?.Invoke();
            _token.TrySetCanceled();
            Dispose();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) == 1)
                return;
            _stop.Cancel();
            try { _socket.Dispose(); } catch { }
        }
    }
}
