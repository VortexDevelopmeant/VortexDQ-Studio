// VortexDQ account login for VortexDQ Studio (Windows, .NET 6 or later).
//
// Same flow as the Agent09 VS Code extension: OAuth 2.0 authorization code
// with PKCE and a loopback redirect (RFC 8252). The app opens the browser at
// vortexdq.com, the user clicks Allow, the browser is sent back to a tiny
// listener on 127.0.0.1, and the app swaps the one-time code for tokens.
// No client secret is needed or stored, and nothing has to be copied or pasted.
//
// Tokens: access token lives 1 hour, refresh token 60 days. Every refresh
// ROTATES the pair (the old refresh token stops working), so the new pair is
// saved each time. Tokens are stored encrypted for the current Windows user
// (DPAPI) in %APPDATA%\VortexDQ Studio\session.bin.
//
// Needs the NuGet package System.Security.Cryptography.ProtectedData
// (built into .NET Framework; a package on .NET 6+). Everything else is in the
// base library.
//
// Usage:
//   var auth = new VortexDQLogin();
//   if (!auth.IsSignedIn) await auth.SignInAsync();            // opens the browser
//   string token = await auth.GetAccessTokenAsync();           // refreshes when needed
//   VortexDQUser me = await auth.GetUserAsync();               // id, email, displayName
//   await auth.SignOutAsync();

using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using VortexDQStudio.Accounts;
using VortexDQStudio.Services;

namespace VortexDQ.Studio.Auth
{
    public sealed class VortexDQUser
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("email")] public string Email { get; set; } = "";
        [JsonPropertyName("displayName")] public string DisplayName { get; set; } = "";
        [JsonPropertyName("photoUrl")] public string PhotoUrl { get; set; } = "";
    }

    public sealed class VortexDQAuthException : Exception
    {
        public string Code { get; }
        public VortexDQAuthException(string code, string message) : base(message) { Code = code; }
    }

    public sealed class VortexDQLogin : IDisposable
    {
        public const string ApiBase = "https://vortexdq.com/agent09-api/api/v1";
        public const string ClientId = "vortexdq-studio";
        static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes(5);

        readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        readonly SemaphoreSlim _refreshLock = new SemaphoreSlim(1, 1);
        readonly string _storePath;
        StoredSession? _session;

        public VortexDQLogin(string? storePath = null)
        {
            _storePath = storePath ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VortexDQ Studio", "session.bin");
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("VortexDQ-Studio/1.0");
            _session = Load();
        }

        /// <summary>True when a saved session exists (it may still need a refresh).</summary>
        public bool IsSignedIn => _session != null;

        /// <summary>Name and email from the last sign-in, for showing in the UI without a network call.</summary>
        public string? SignedInName => _session?.Name;
        public string? SignedInEmail => _session?.Email;

        /// <summary>
        /// Opens the system browser on vortexdq.com and waits until the user clicks Allow
        /// (or Cancel, or 5 minutes pass). Throws VortexDQAuthException on cancel/failure.
        /// </summary>
        public async Task SignInAsync(CancellationToken cancel = default)
        {
            string verifier = Base64Url(RandomNumberGenerator.GetBytes(32));           // 43 chars
            string challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            string state = Base64Url(RandomNumberGenerator.GetBytes(16));

            // Port 0 = let Windows pick a free port. Loopback only, never reachable from the network.
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                string redirectUri = $"http://127.0.0.1:{port}/callback";
                string authorizeUrl = $"{ApiBase}/auth/authorize?" +
                    $"client_id={Uri.EscapeDataString(ClientId)}" +
                    $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
                    $"&state={Uri.EscapeDataString(state)}" +
                    $"&code_challenge={Uri.EscapeDataString(challenge)}" +
                    "&code_challenge_method=S256";

                Process.Start(new ProcessStartInfo(authorizeUrl) { UseShellExecute = true });

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                timeout.CancelAfter(SignInTimeout);
                System.Collections.Specialized.NameValueCollection query;
                try { query = await WaitForCallbackAsync(listener, timeout.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
                {
                    throw new VortexDQAuthException("timeout", "Sign-in timed out. Click Sign in to try again.");
                }

                if (!FixedTimeEquals(query["state"] ?? "", state))
                    throw new VortexDQAuthException("state_mismatch", "Sign-in response did not match this request. Try again.");
                if (!string.IsNullOrEmpty(query["error"]))
                    throw new VortexDQAuthException(query["error"]!, query["error"] == "access_denied"
                        ? "Sign-in was cancelled." : $"Sign-in failed: {query["error"]}");
                string code = query["code"] ?? throw new VortexDQAuthException("no_code", "Sign-in returned no code.");

                var data = await PostAsync("/auth/token", new
                {
                    grant_type = "authorization_code",
                    code,
                    code_verifier = verifier,
                    redirect_uri = redirectUri,
                }, cancel).ConfigureAwait(false);
                SaveTokens(data);
            }
            finally
            {
                listener.Stop();
            }
        }

        /// <summary>A valid access token, refreshed automatically when it is about to expire.</summary>
        public async Task<string> GetAccessTokenAsync(CancellationToken cancel = default)
        {
            var s = _session ?? throw new VortexDQAuthException("not_signed_in", "Not signed in.");
            if (s.ExpiresAt > DateTimeOffset.UtcNow.AddSeconds(60)) return s.AccessToken;

            await _refreshLock.WaitAsync(cancel).ConfigureAwait(false);
            try
            {
                s = _session ?? throw new VortexDQAuthException("not_signed_in", "Not signed in.");
                if (s.ExpiresAt > DateTimeOffset.UtcNow.AddSeconds(60)) return s.AccessToken;  // another caller refreshed
                try
                {
                    var data = await PostAsync("/auth/refresh", new { refreshToken = s.RefreshToken }, cancel).ConfigureAwait(false);
                    SaveTokens(data);
                }
                catch (VortexDQAuthException e) when (e.Code == "invalid_grant")
                {
                    Clear();   // refresh token expired or revoked: the user must sign in again
                    throw new VortexDQAuthException("not_signed_in", "Your session ended. Please sign in again.");
                }
                return _session!.AccessToken;
            }
            finally
            {
                _refreshLock.Release();
            }
        }

        /// <summary>The signed-in VortexDQ account.</summary>
        public async Task<VortexDQUser> GetUserAsync(CancellationToken cancel = default)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, ApiBase + "/users/me");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GetAccessTokenAsync(cancel).ConfigureAwait(false));
            using var resp = await _http.SendAsync(req, cancel).ConfigureAwait(false);
            var data = await ReadEnvelopeAsync(resp, cancel).ConfigureAwait(false);
            return data.Deserialize<VortexDQUser>() ?? new VortexDQUser();
        }

        /// <summary>Gets a relay token for this studio from the signed-in VortexDQ account.</summary>
        public async Task<RelayCredential> GetRelayTokenAsync(string clientId, CancellationToken cancel = default)
        {
            var data = await PostAuthenticatedAsync("/relay/token", new { clientId }, cancel).ConfigureAwait(false);
            return ReadRelayCredential(data);
        }

        /// <summary>Registers an invite with the relay; only the invite-code digest is sent.</summary>
        public async Task RegisterRelayInviteAsync(
            string clientId,
            string codeDigest,
            DateTimeOffset expiresAt,
            CancellationToken cancel = default)
        {
            await PostAuthenticatedAsync("/relay/passes", new { clientId, codeDigest, expiresAt }, cancel).ConfigureAwait(false);
        }

        public async Task RevokeRelayInviteAsync(string codeDigest, CancellationToken cancel = default)
        {
            await PostAuthenticatedAsync("/relay/passes/revoke", new { codeDigest }, cancel).ConfigureAwait(false);
        }

        /// <summary>A guest relay token obtained from an invite; no account is required.</summary>
        public async Task<RelayCredential> GetGuestRelayTokenAsync(
            string code,
            string clientId,
            CancellationToken cancel = default)
        {
            var data = await PostServiceAsync("/relay/guest-token", new { code, clientId }, null, cancel).ConfigureAwait(false);
            return ReadRelayCredential(data);
        }

        public async Task<MediaCredentials> GetMediaCredentialsAsync(
            IReadOnlyList<(string Name, string Action)> streams,
            CancellationToken cancel = default)
        {
            var data = await PostAuthenticatedAsync(
                "/media/credentials",
                new { streams = streams.Select(stream => new { name = stream.Name, action = stream.Action }).ToArray() },
                cancel).ConfigureAwait(false);
            return data.Deserialize<MediaCredentials>(new JsonSerializerOptions(JsonSerializerDefaults.Web))
                ?? throw new VortexDQAuthException("bad_response", "The VortexDQ service returned no media credentials.");
        }

        /// <summary>Revokes the access token on the server and forgets the saved session.</summary>
        public async Task SignOutAsync(CancellationToken cancel = default)
        {
            var s = _session;
            Clear();
            if (s == null) return;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, ApiBase + "/auth/logout");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", s.AccessToken);
                using var _ = await _http.SendAsync(req, cancel).ConfigureAwait(false);
            }
            catch { /* signing out locally is what matters; the token also expires within the hour */ }
        }

        public void Dispose() { _http.Dispose(); _refreshLock.Dispose(); }

        // ── loopback callback ────────────────────────────────────────────────
        static async Task<System.Collections.Specialized.NameValueCollection> WaitForCallbackAsync(TcpListener listener, CancellationToken cancel)
        {
            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync(cancel).ConfigureAwait(false);
                using var stream = client.GetStream();
                var buffer = new byte[8192];
                int read;
                // Chrome/Edge open speculative connections that never send a request. Give each
                // connection 3 seconds, then drop it and keep waiting for the real one.
                using (var perConn = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                {
                    perConn.CancelAfter(TimeSpan.FromSeconds(3));
                    try { read = await stream.ReadAsync(buffer, perConn.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { continue; }
                }
                if (read <= 0) continue;
                string requestLine = Encoding.ASCII.GetString(buffer, 0, read).Split("\r\n")[0];  // GET /callback?... HTTP/1.1
                string[] parts = requestLine.Split(' ');
                string target = parts.Length >= 2 ? parts[1] : "";

                if (!target.StartsWith("/callback"))
                {   // favicon and friends
                    await WriteAsync(stream, "404 Not Found", "", cancel).ConfigureAwait(false);
                    continue;
                }
                var query = HttpUtility.ParseQueryString(target.Contains('?') ? target[(target.IndexOf('?') + 1)..] : "");
                bool ok = string.IsNullOrEmpty(query["error"]) && !string.IsNullOrEmpty(query["code"]);
                await WriteAsync(stream, "200 OK", Page(ok), cancel).ConfigureAwait(false);
                return query;
            }
        }

        static async Task WriteAsync(NetworkStream stream, string status, string html, CancellationToken cancel)
        {
            byte[] body = Encoding.UTF8.GetBytes(html);
            string head = $"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\n" +
                          "Cache-Control: no-store\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cancel).ConfigureAwait(false);
            await stream.WriteAsync(body, cancel).ConfigureAwait(false);
        }

        static string Page(bool ok) =>
            "<!doctype html><meta charset=utf-8><title>VortexDQ Studio</title>" +
            "<body style=\"font:16px system-ui;background:#0c0d11;color:#e6e4de;display:grid;place-items:center;height:100vh;margin:0\">" +
            (ok ? "<div><h2 style=\"font-weight:600\">You're signed in to VortexDQ Studio</h2><p>You can close this tab and go back to the app.</p></div>"
                : "<div><h2 style=\"font-weight:600\">Sign-in didn't finish</h2><p>Go back to VortexDQ Studio and try again.</p></div>") +
            "</body>";

        // ── HTTP helpers ──────────────────────────────────────────────────────
        async Task<JsonElement> PostAsync(string path, object body, CancellationToken cancel)
        {
            using var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync(ApiBase + path, content, cancel).ConfigureAwait(false);
            return await ReadEnvelopeAsync(resp, cancel).ConfigureAwait(false);
        }

        async Task<JsonElement> PostAuthenticatedAsync(string path, object body, CancellationToken cancel)
        {
            var accessToken = await GetAccessTokenAsync(cancel).ConfigureAwait(false);
            return await PostServiceAsync(path, body, accessToken, cancel).ConfigureAwait(false);
        }

        async Task<JsonElement> PostServiceAsync(string path, object body, string? accessToken, CancellationToken cancel)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, ApiBase + path)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
            };
            if (!string.IsNullOrEmpty(accessToken))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            }

            using var resp = await _http.SendAsync(req, cancel).ConfigureAwait(false);
            return await ReadServiceResponseAsync(resp, cancel).ConfigureAwait(false);
        }

        static async Task<JsonElement> ReadServiceResponseAsync(HttpResponseMessage resp, CancellationToken cancel)
        {
            string text = await resp.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text) && resp.IsSuccessStatusCode)
            {
                using var empty = JsonDocument.Parse("{}");
                return empty.RootElement.Clone();
            }

            JsonElement root;
            try
            {
                root = JsonDocument.Parse(text).RootElement.Clone();
            }
            catch (JsonException)
            {
                throw new VortexDQAuthException("bad_response", $"Unexpected VortexDQ service reply ({(int)resp.StatusCode}).");
            }

            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("success", out var success)
                && success.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                if (success.ValueKind == JsonValueKind.True && root.TryGetProperty("data", out var data))
                {
                    return data;
                }

                var code = root.TryGetProperty("error", out var error) ? error.GetString() ?? "error" : "error";
                var message = root.TryGetProperty("message", out var errorMessage) ? errorMessage.GetString() ?? code : code;
                throw new VortexDQAuthException(code, message);
            }

            if (!resp.IsSuccessStatusCode)
            {
                var code = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("code", out var errorCode)
                    ? errorCode.GetString() ?? $"http_{(int)resp.StatusCode}"
                    : $"http_{(int)resp.StatusCode}";
                var message = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("message", out var errorMessage)
                    ? errorMessage.GetString() ?? $"VortexDQ service answered {(int)resp.StatusCode}."
                    : $"VortexDQ service answered {(int)resp.StatusCode}.";
                throw new VortexDQAuthException(code, message);
            }

            return root;
        }

        static RelayCredential ReadRelayCredential(JsonElement data)
        {
            var credential = data.Deserialize<RelayCredential>(new JsonSerializerOptions(JsonSerializerDefaults.Web));
            return credential is { Token.Length: > 0, Room.Length: > 0, ClientId.Length: > 0 }
                ? credential
                : throw new VortexDQAuthException("bad_response", "The VortexDQ service returned an invalid relay token.");
        }

        // Server replies {"success":true,"data":{...}} or {"success":false,"error":"invalid_grant","message":"..."}
        static async Task<JsonElement> ReadEnvelopeAsync(HttpResponseMessage resp, CancellationToken cancel)
        {
            string text = await resp.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
            JsonElement root;
            try { root = JsonDocument.Parse(text).RootElement.Clone(); }
            catch (JsonException) { throw new VortexDQAuthException("bad_response", $"Unexpected server reply ({(int)resp.StatusCode})."); }
            if (root.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.True && root.TryGetProperty("data", out var data))
                return data;
            string code = root.TryGetProperty("error", out var e) ? e.GetString() ?? "error" : "error";
            string msg = root.TryGetProperty("message", out var m) ? m.GetString() ?? code : code;
            throw new VortexDQAuthException(code, msg);
        }

        // ── token storage (DPAPI, current Windows user) ───────────────────────
        sealed class StoredSession
        {
            public string AccessToken { get; set; } = "";
            public string RefreshToken { get; set; } = "";
            public DateTimeOffset ExpiresAt { get; set; }
            public string? Name { get; set; }
            public string? Email { get; set; }
        }

        void SaveTokens(JsonElement data)
        {
            var s = new StoredSession
            {
                AccessToken = data.GetProperty("accessToken").GetString() ?? "",
                RefreshToken = data.GetProperty("refreshToken").GetString() ?? "",
                ExpiresAt = DateTimeOffset.Parse(data.GetProperty("expiresAt").GetString() ?? DateTimeOffset.UtcNow.ToString("o")),
            };
            if (data.TryGetProperty("userInfo", out var u) && u.ValueKind == JsonValueKind.Object)
            {
                s.Name = u.TryGetProperty("name", out var n) ? n.GetString() : null;
                s.Email = u.TryGetProperty("email", out var em) ? em.GetString() : null;
            }
            _session = s;
            Directory.CreateDirectory(Path.GetDirectoryName(_storePath)!);
            byte[] plain = JsonSerializer.SerializeToUtf8Bytes(s);
            File.WriteAllBytes(_storePath, Dpapi.Protect(plain, Entropy));
        }

        StoredSession? Load()
        {
            try
            {
                if (!File.Exists(_storePath)) return null;
                byte[] plain = Dpapi.Unprotect(File.ReadAllBytes(_storePath), Entropy);
                return JsonSerializer.Deserialize<StoredSession>(plain);
            }
            catch { return null; }   // unreadable (other user / corrupted): treat as signed out
        }

        // Windows DPAPI (current-user scope) called directly via crypt32, so no NuGet package is
        // needed. The System.Security.Cryptography.ProtectedData package breaks the self-contained
        // Windows App SDK publish (Microsoft.UI.Xaml fails to initialize), so this is used instead.
        // Same encryption, same scope, same entropy, same file format as ProtectedData would write.
        static class Dpapi
        {
            const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;

            public static byte[] Protect(byte[] data, byte[] entropy) => Run(data, entropy, protect: true);
            public static byte[] Unprotect(byte[] data, byte[] entropy) => Run(data, entropy, protect: false);

            static byte[] Run(byte[] data, byte[] entropy, bool protect)
            {
                var inBlob = new DATA_BLOB();
                var entropyBlob = new DATA_BLOB();
                var outBlob = new DATA_BLOB();
                try
                {
                    inBlob = Alloc(data);
                    entropyBlob = Alloc(entropy);
                    bool ok = protect
                        ? CryptProtectData(ref inBlob, null, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, ref outBlob)
                        : CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, ref outBlob);
                    if (!ok)
                    {
                        throw new CryptographicException(Marshal.GetLastWin32Error());
                    }

                    var result = new byte[outBlob.cbData];
                    Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                    return result;
                }
                finally
                {
                    if (inBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(inBlob.pbData);
                    if (entropyBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(entropyBlob.pbData);
                    if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
                }
            }

            static DATA_BLOB Alloc(byte[] data)
            {
                var blob = new DATA_BLOB { cbData = data.Length, pbData = Marshal.AllocHGlobal(Math.Max(1, data.Length)) };
                if (data.Length > 0) Marshal.Copy(data, 0, blob.pbData, data.Length);
                return blob;
            }

            [StructLayout(LayoutKind.Sequential)]
            struct DATA_BLOB { public int cbData; public IntPtr pbData; }

            [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
            static extern bool CryptProtectData(ref DATA_BLOB pDataIn, string? szDataDescr, ref DATA_BLOB pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, ref DATA_BLOB pDataOut);

            [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
            static extern bool CryptUnprotectData(ref DATA_BLOB pDataIn, IntPtr ppszDataDescr, ref DATA_BLOB pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, ref DATA_BLOB pDataOut);

            [DllImport("kernel32.dll")]
            static extern IntPtr LocalFree(IntPtr hMem);
        }

        void Clear()
        {
            _session = null;
            try { File.Delete(_storePath); } catch { }
        }

        static readonly byte[] Entropy = Encoding.UTF8.GetBytes("VortexDQ Studio session v1");

        static string Base64Url(byte[] bytes) =>
            Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        static bool FixedTimeEquals(string a, string b) =>
            CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
    }
}
