using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenGFN.Core;
using OpenGFN.Steam;

namespace OpenGFN.Cloud
{
    [DataContract]
    internal sealed class GoogleDriveTokenStore
    {
        [DataMember(Name = "client_id")]
        public string ClientId { get; set; } = string.Empty;

        [DataMember(Name = "client_secret")]
        public string ClientSecret { get; set; } = string.Empty;

        [DataMember(Name = "refresh_token")]
        public string RefreshToken { get; set; } = string.Empty;

        [DataMember(Name = "access_token")]
        public string AccessToken { get; set; } = string.Empty;

        [DataMember(Name = "expires_at_utc")]
        public string ExpiresAtUtc { get; set; } = string.Empty;

        [DataMember(Name = "account_email")]
        public string AccountEmail { get; set; } = string.Empty;

        [DataMember(Name = "connected_at_utc")]
        public string ConnectedAtUtc { get; set; } = string.Empty;

        public bool HasRefreshToken => !string.IsNullOrWhiteSpace(RefreshToken);

        public DateTime GetExpiryUtc()
        {
            if (DateTime.TryParse(
                ExpiresAtUtc,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out DateTime parsed))
            {
                return parsed;
            }

            return DateTime.MinValue;
        }
    }

    [DataContract]
    internal sealed class OAuthTokenResponse
    {
        [DataMember(Name = "access_token")]
        public string AccessToken { get; set; }

        [DataMember(Name = "refresh_token")]
        public string RefreshToken { get; set; }

        [DataMember(Name = "expires_in")]
        public int ExpiresIn { get; set; }

        [DataMember(Name = "token_type")]
        public string TokenType { get; set; }

        [DataMember(Name = "error")]
        public string Error { get; set; }

        [DataMember(Name = "error_description")]
        public string ErrorDescription { get; set; }
    }

    [DataContract]
    internal sealed class DriveAboutResponse
    {
        [DataMember(Name = "user")]
        public DriveAboutUser User { get; set; }
    }

    [DataContract]
    internal sealed class DriveAboutUser
    {
        [DataMember(Name = "emailAddress")]
        public string EmailAddress { get; set; }

        [DataMember(Name = "displayName")]
        public string DisplayName { get; set; }
    }

    /// <summary>
    /// Zero-NuGet OAuth2 (PKCE + loopback redirect via Waterfox) authentication for Google Drive.
    /// Stores the refresh_token in plain JSON under I:\Apps\GFNUnchained\gdrive-auth.json (no DPAPI)
    /// so future GeForce NOW VM sessions refresh silently without requiring re-login.
    /// </summary>
    internal static class GoogleDriveAuth
    {
        public const string AuthFileName = "gdrive-auth.json";
        public const string AuthorizationEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
        public const string DefaultTokenEndpoint = "https://oauth2.googleapis.com/token";
        public const string DefaultRevokeEndpoint = "https://oauth2.googleapis.com/revoke";
        public const string DefaultAboutEndpoint = "https://www.googleapis.com/drive/v3/about?fields=user(emailAddress,displayName)";
        public const string DriveScope = "https://www.googleapis.com/auth/drive.file";

        private static readonly HttpClient SharedHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        private static readonly SemaphoreSlim RefreshGate = new SemaphoreSlim(1, 1);

        public static string GetAuthFilePath(string baseDirectory) =>
            Path.Combine(baseDirectory, AuthFileName);

        public static GoogleDriveTokenStore LoadStore(string baseDirectory)
        {
            string path = GetAuthFilePath(baseDirectory);
            if (!File.Exists(path))
                return new GoogleDriveTokenStore();

            try
            {
                string json = File.ReadAllText(path, Encoding.UTF8);
                using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json)))
                {
                    var serializer = new DataContractJsonSerializer(typeof(GoogleDriveTokenStore));
                    return (GoogleDriveTokenStore)serializer.ReadObject(ms) ?? new GoogleDriveTokenStore();
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Could not parse {AuthFileName}: {ex.Message}");
                return new GoogleDriveTokenStore();
            }
        }

        public static void SaveStore(string baseDirectory, GoogleDriveTokenStore store)
        {
            if (store == null)
                return;

            Directory.CreateDirectory(baseDirectory);
            string path = GetAuthFilePath(baseDirectory);
            string temp = path + ".tmp";

            using (var ms = new MemoryStream())
            {
                var serializer = new DataContractJsonSerializer(typeof(GoogleDriveTokenStore));
                serializer.WriteObject(ms, store);
                File.WriteAllBytes(temp, ms.ToArray());
            }

            if (File.Exists(path))
                File.Delete(path);
            File.Move(temp, path);
        }

        public static bool IsConnected(string baseDirectory)
        {
            GoogleDriveTokenStore store = LoadStore(baseDirectory);
            return store.HasRefreshToken && !string.IsNullOrWhiteSpace(store.ClientId);
        }

        public static string CreateCodeVerifier()
        {
            byte[] bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(bytes);
            }
            return Base64UrlEncode(bytes);
        }

        public static string CreateCodeChallenge(string codeVerifier)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.ASCII.GetBytes(codeVerifier));
                return Base64UrlEncode(hash);
            }
        }

        public static string Base64UrlEncode(byte[] bytes)
        {
            return Convert.ToBase64String(bytes)
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');
        }

        public static string BuildAuthorizationUrl(
            string clientId,
            string redirectUri,
            string codeChallenge,
            string state)
        {
            var sb = new StringBuilder(AuthorizationEndpoint);
            sb.Append("?client_id=").Append(Uri.EscapeDataString(clientId));
            sb.Append("&redirect_uri=").Append(Uri.EscapeDataString(redirectUri));
            sb.Append("&response_type=code");
            sb.Append("&scope=").Append(Uri.EscapeDataString(DriveScope));
            sb.Append("&access_type=offline");
            sb.Append("&prompt=consent");
            sb.Append("&code_challenge=").Append(Uri.EscapeDataString(codeChallenge));
            sb.Append("&code_challenge_method=S256");
            sb.Append("&state=").Append(Uri.EscapeDataString(state));
            return sb.ToString();
        }

        public static string FindWaterfoxExecutable(string baseDirectory)
        {
            if (string.IsNullOrWhiteSpace(baseDirectory))
                return null;

            string waterfoxDir = Path.Combine(baseDirectory, "PortableApps", "Waterfox");
            string direct = Path.Combine(waterfoxDir, "waterfox.exe");
            if (File.Exists(direct))
                return direct;

            if (Directory.Exists(waterfoxDir))
            {
                foreach (string file in Directory.GetFiles(waterfoxDir, "waterfox.exe", SearchOption.AllDirectories))
                    return file;
            }

            return null;
        }

        public static void OpenAuthUrlInWaterfox(string baseDirectory, string authUrl)
        {
            string waterfox = FindWaterfoxExecutable(baseDirectory);
            if (!string.IsNullOrEmpty(waterfox))
            {
                SteamDetach.StartClean(new ProcessStartInfo
                {
                    FileName = waterfox,
                    Arguments = $"\"{authUrl}\"",
                    WorkingDirectory = Path.GetDirectoryName(waterfox)
                });
                Logger.Info("Opened Google Drive OAuth login in Waterfox.");
                return;
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = authUrl,
                UseShellExecute = true
            });
            Logger.Info("Waterfox not found; opened Google Drive OAuth login in default browser.");
        }

        /// <summary>
        /// Runs the interactive OAuth2 loopback flow via Waterfox and persists refresh_token
        /// in I:\Apps\GFNUnchained\gdrive-auth.json (without DPAPI).
        /// </summary>
        public static async Task<GoogleDriveTokenStore> ConnectAsync(
            string baseDirectory,
            string clientId,
            string clientSecret,
            CancellationToken cancellationToken,
            string tokenEndpoint = DefaultTokenEndpoint,
            string aboutEndpoint = DefaultAboutEndpoint,
            HttpClient httpClient = null)
        {
            if (string.IsNullOrWhiteSpace(clientId))
                throw new InvalidOperationException("Enter your Google OAuth Client ID first.");

            string trimmedClientId = clientId.Trim();
            string trimmedSecret = (clientSecret ?? string.Empty).Trim();

            int port = GetFreeLoopbackPort();
            string redirectUri = $"http://127.0.0.1:{port}/callback/";
            string codeVerifier = CreateCodeVerifier();
            string codeChallenge = CreateCodeChallenge(codeVerifier);
            string state = CreateCodeVerifier();

            using (var listener = new HttpListener())
            {
                listener.Prefixes.Add(redirectUri);
                listener.Start();

                string authUrl = BuildAuthorizationUrl(trimmedClientId, redirectUri, codeChallenge, state);
                OpenAuthUrlInWaterfox(baseDirectory, authUrl);

                HttpListenerContext context = await WaitForCallbackAsync(listener, cancellationToken);
                string returnedError = context.Request.QueryString["error"];
                string returnedState = context.Request.QueryString["state"];
                string authCode = context.Request.QueryString["code"];

                if (!string.IsNullOrEmpty(returnedError))
                {
                    await WriteCallbackHtmlAsync(context.Response, false, $"Google sign-in cancelled or failed ({returnedError}).");
                    throw new InvalidOperationException($"Google OAuth failed: {returnedError}");
                }

                if (!string.Equals(state, returnedState, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(authCode))
                {
                    await WriteCallbackHtmlAsync(context.Response, false, "Invalid OAuth state or missing authorization code.");
                    throw new InvalidOperationException("OAuth state verification failed.");
                }

                await WriteCallbackHtmlAsync(context.Response, true, "Google Drive connected to GFN Unchained. You can close this tab.");

                HttpClient client = httpClient ?? SharedHttp;
                var form = new Dictionary<string, string>
                {
                    ["code"] = authCode,
                    ["client_id"] = trimmedClientId,
                    ["redirect_uri"] = redirectUri,
                    ["grant_type"] = "authorization_code",
                    ["code_verifier"] = codeVerifier
                };
                if (!string.IsNullOrEmpty(trimmedSecret))
                    form["client_secret"] = trimmedSecret;

                OAuthTokenResponse tokenResp = await PostTokenRequestAsync(client, tokenEndpoint, form, cancellationToken);
                if (string.IsNullOrWhiteSpace(tokenResp.AccessToken))
                    throw new InvalidOperationException("Google OAuth did not return an access_token.");

                GoogleDriveTokenStore existing = LoadStore(baseDirectory);
                string refreshToken = !string.IsNullOrWhiteSpace(tokenResp.RefreshToken)
                    ? tokenResp.RefreshToken
                    : existing.RefreshToken;

                if (string.IsNullOrWhiteSpace(refreshToken))
                    throw new InvalidOperationException("Google did not return a refresh_token. Remove app access in your Google Account and reconnect.");

                string email = await FetchAccountEmailAsync(client, aboutEndpoint, tokenResp.AccessToken, cancellationToken);

                var store = new GoogleDriveTokenStore
                {
                    ClientId = trimmedClientId,
                    ClientSecret = trimmedSecret,
                    RefreshToken = refreshToken,
                    AccessToken = tokenResp.AccessToken,
                    ExpiresAtUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, tokenResp.ExpiresIn)).ToString("O", CultureInfo.InvariantCulture),
                    AccountEmail = email ?? string.Empty,
                    ConnectedAtUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
                };

                SaveStore(baseDirectory, store);
                Logger.Success($"Connected Google Drive ({(string.IsNullOrEmpty(store.AccountEmail) ? "authenticated" : store.AccountEmail)}).");
                return store;
            }
        }

        /// <summary>
        /// Returns a valid access token, silently refreshing via the persisted refresh_token when needed.
        /// </summary>
        public static async Task<string> GetValidAccessTokenAsync(
            string baseDirectory,
            CancellationToken cancellationToken,
            string tokenEndpoint = DefaultTokenEndpoint,
            HttpClient httpClient = null)
        {
            await RefreshGate.WaitAsync(cancellationToken);
            try
            {
                GoogleDriveTokenStore store = LoadStore(baseDirectory);
                if (!store.HasRefreshToken || string.IsNullOrWhiteSpace(store.ClientId))
                    throw new InvalidOperationException("Google Drive is not connected.");

                if (!string.IsNullOrWhiteSpace(store.AccessToken) &&
                    store.GetExpiryUtc() > DateTime.UtcNow.AddMinutes(2))
                {
                    return store.AccessToken;
                }

                HttpClient client = httpClient ?? SharedHttp;
                var form = new Dictionary<string, string>
                {
                    ["client_id"] = store.ClientId,
                    ["refresh_token"] = store.RefreshToken,
                    ["grant_type"] = "refresh_token"
                };
                if (!string.IsNullOrWhiteSpace(store.ClientSecret))
                    form["client_secret"] = store.ClientSecret;

                OAuthTokenResponse refreshed = await PostTokenRequestAsync(client, tokenEndpoint, form, cancellationToken);
                if (string.IsNullOrWhiteSpace(refreshed.AccessToken))
                    throw new InvalidOperationException("Google OAuth token refresh failed.");

                store.AccessToken = refreshed.AccessToken;
                if (!string.IsNullOrWhiteSpace(refreshed.RefreshToken))
                    store.RefreshToken = refreshed.RefreshToken;
                store.ExpiresAtUtc = DateTime.UtcNow
                    .AddSeconds(Math.Max(60, refreshed.ExpiresIn))
                    .ToString("O", CultureInfo.InvariantCulture);

                SaveStore(baseDirectory, store);
                return store.AccessToken;
            }
            finally
            {
                RefreshGate.Release();
            }
        }

        public static async Task DisconnectAsync(
            string baseDirectory,
            string revokeEndpoint = DefaultRevokeEndpoint,
            HttpClient httpClient = null)
        {
            GoogleDriveTokenStore store = LoadStore(baseDirectory);
            string tokenToRevoke = !string.IsNullOrWhiteSpace(store.RefreshToken)
                ? store.RefreshToken
                : store.AccessToken;

            if (!string.IsNullOrWhiteSpace(tokenToRevoke))
            {
                try
                {
                    HttpClient client = httpClient ?? SharedHttp;
                    using (var content = new FormUrlEncodedContent(new[]
                    {
                        new KeyValuePair<string, string>("token", tokenToRevoke)
                    }))
                    {
                        await client.PostAsync(revokeEndpoint, content);
                    }
                }
                catch
                {
                    // Best-effort revoke; always clear local tokens below.
                }
            }

            store.RefreshToken = string.Empty;
            store.AccessToken = string.Empty;
            store.ExpiresAtUtc = string.Empty;
            store.AccountEmail = string.Empty;
            store.ConnectedAtUtc = string.Empty;
            SaveStore(baseDirectory, store);
            Logger.Info("Disconnected Google Drive account.");
        }

        private static int GetFreeLoopbackPort()
        {
            var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            try
            {
                return ((IPEndPoint)tcp.LocalEndpoint).Port;
            }
            finally
            {
                tcp.Stop();
            }
        }

        private static async Task<HttpListenerContext> WaitForCallbackAsync(HttpListener listener, CancellationToken token)
        {
            Task<HttpListenerContext> getContextTask = listener.GetContextAsync();
            var tcs = new TaskCompletionSource<bool>();
            using (token.Register(() => tcs.TrySetResult(true)))
            {
                Task completed = await Task.WhenAny(getContextTask, tcs.Task, Task.Delay(TimeSpan.FromMinutes(3)));
                if (completed != getContextTask)
                {
                    try { listener.Stop(); } catch { }
                    if (token.IsCancellationRequested)
                        throw new OperationCanceledException(token);
                    throw new TimeoutException("Timed out waiting for Google sign-in in Waterfox (3 minutes).");
                }

                return await getContextTask;
            }
        }

        private static async Task WriteCallbackHtmlAsync(HttpListenerResponse response, bool ok, string message)
        {
            string color = ok ? "#10b981" : "#ef4444";
            string title = ok ? "GFN Unchained — Connected" : "GFN Unchained — Auth Failed";
            string html =
                "<!DOCTYPE html><html><head><meta charset='utf-8'><title>" + title + "</title>" +
                "<style>body{background:#0d1117;color:#f1f5f9;font-family:Segoe UI,sans-serif;display:flex;align-items:center;justify-content:center;height:100vh;margin:0}" +
                ".card{background:#18202c;border:1px solid " + color + ";border-radius:12px;padding:32px;max-width:440px;text-align:center}" +
                "h2{color:" + color + ";margin-top:0}</style></head>" +
                "<body><div class='card'><h2>" + title + "</h2><p>" + WebUtility.HtmlEncode(message) + "</p></div></body></html>";

            byte[] buffer = Encoding.UTF8.GetBytes(html);
            response.StatusCode = ok ? 200 : 400;
            response.ContentType = "text/html; charset=utf-8";
            response.ContentLength64 = buffer.Length;
            await response.OutputStream.WriteAsync(buffer, 0, buffer.Length);
            response.OutputStream.Close();
        }

        private static async Task<OAuthTokenResponse> PostTokenRequestAsync(
            HttpClient client,
            string tokenEndpoint,
            Dictionary<string, string> formFields,
            CancellationToken cancellationToken)
        {
            using (var content = new FormUrlEncodedContent(formFields))
            using (HttpResponseMessage resp = await client.PostAsync(tokenEndpoint, content, cancellationToken))
            {
                string body = await resp.Content.ReadAsStringAsync();
                OAuthTokenResponse parsed = DeserializeJson<OAuthTokenResponse>(body);

                if (!resp.IsSuccessStatusCode)
                {
                    string detail = !string.IsNullOrWhiteSpace(parsed?.ErrorDescription)
                        ? $"{parsed.Error}: {parsed.ErrorDescription}"
                        : (!string.IsNullOrWhiteSpace(parsed?.Error) ? parsed.Error : body);
                    throw new InvalidOperationException($"OAuth token request failed ({(int)resp.StatusCode}): {detail}");
                }

                return parsed ?? new OAuthTokenResponse();
            }
        }

        private static async Task<string> FetchAccountEmailAsync(
            HttpClient client,
            string aboutEndpoint,
            string accessToken,
            CancellationToken cancellationToken)
        {
            try
            {
                using (var req = new HttpRequestMessage(HttpMethod.Get, aboutEndpoint))
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                    using (HttpResponseMessage resp = await client.SendAsync(req, cancellationToken))
                    {
                        if (!resp.IsSuccessStatusCode)
                            return string.Empty;

                        string body = await resp.Content.ReadAsStringAsync();
                        DriveAboutResponse about = DeserializeJson<DriveAboutResponse>(body);
                        return about?.User?.EmailAddress ?? about?.User?.DisplayName ?? string.Empty;
                    }
                }
            }
            catch
            {
                return string.Empty;
            }
        }

        private static T DeserializeJson<T>(string json) where T : class
        {
            if (string.IsNullOrWhiteSpace(json))
                return null;

            try
            {
                using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json)))
                {
                    var serializer = new DataContractJsonSerializer(typeof(T));
                    return serializer.ReadObject(ms) as T;
                }
            }
            catch
            {
                return null;
            }
        }
    }
}
