using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using OpenGFN.Core;
using OpenGFN.Steam;

namespace OpenGFN.AI
{
    internal sealed class AgentToolExecutionResult
    {
        public string ToolName { get; set; } = string.Empty;
        public string ArgumentsSummary { get; set; } = string.Empty;
        public string Output { get; set; } = string.Empty;
        public bool Succeeded { get; set; }
        public long DurationMs { get; set; }
    }

    internal sealed class AgentTurnResponse
    {
        public string ChatId { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Reply { get; set; } = string.Empty;
        public List<AgentToolExecutionResult> ToolEvents { get; set; } = new List<AgentToolExecutionResult>();
    }

    /// <summary>
    /// Lightweight zero-NuGet .NET Framework 4.8 HTTP chat & agent bridge (HttpListener) that sits in front of
    /// llama-server's OpenAI API, adding:
    /// - Live internet access (web_search + fetch_url over outbound HTTPS with clean HTML text extraction).
    /// - Optional autonomous Local VM tools (read_file, write_file, run_command via portable pwsh.exe, never powershell.exe).
    /// - Persistent chat sessions stored directly under I:\Apps\GFNUnchained\LocalAI\chats\.
    /// - Built-in dark obsidian/emerald Web Chat UI plus OpenAI-compatible /v1/chat/completions proxy.
    /// </summary>
    internal sealed class LocalAiAgentBridge : IDisposable
    {
        public const int MaxToolIterations = 10;
        public const int DefaultWebMaxChars = 14000;
        public const int MaxWebMaxChars = 32000;
        public const int MaxFileReadChars = 32000;
        public const int MaxCommandOutputChars = 24000;
        public const string BridgeMutexName = @"Local\GFNUnchained_LocalAiBridge";

        private static readonly Regex SafeChatIdRegex = new Regex("^[A-Za-z0-9_-]{1,64}$", RegexOptions.Compiled);
        private static readonly Regex ToolCallTagRegex = new Regex("<tool_call>\\s*(\\{[\\s\\S]*?\\})\\s*</tool_call>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex ScriptStyleRegex = new Regex("<(script|style|noscript|svg|head)[^>]*>[\\s\\S]*?</\\1>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex HtmlCommentRegex = new Regex("<!--[\\s\\S]*?-->", RegexOptions.Compiled);
        private static readonly Regex BlockTagRegex = new Regex("</?(p|div|br|li|tr|h[1-6]|section|article|header|footer|pre|blockquote)[^>]*>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex AnyTagRegex = new Regex("<[^>]+>", RegexOptions.Compiled);
        private static readonly Regex TitleTagRegex = new Regex("<title[^>]*>([\\s\\S]*?)</title>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex DdgLinkRegex = new Regex("<a[^>]*class=\"[^\"]*result__a[^\"]*\"[^>]*href=\"([^\"]+)\"[^>]*>([\\s\\S]*?)</a>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex DdgSnippetRegex = new Regex("<(?:a|div)[^>]*class=\"[^\"]*result__snippet[^\"]*\"[^>]*>([\\s\\S]*?)</(?:a|div)>", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private readonly string _baseDirectory;
        private readonly int _bridgePort;
        private readonly string _llamaBaseUrlOverride;
        private readonly HttpClient _llmHttp;
        private readonly HttpClient _webHttp;
        private readonly bool _ownsHttpClients;
        private readonly string _searchEndpointTemplate;
        private readonly string _pwshExeOverride;

        private HttpListener _listener;
        private CancellationTokenSource _cts;
        private Task _listenTask;

        public int BridgePort => _bridgePort;
        public string BridgeBaseUrl => $"http://{LocalAiManager.DefaultHost}:{_bridgePort}";

        public LocalAiAgentBridge(
            string baseDirectory,
            int bridgePort,
            string llamaBaseUrlOverride = null,
            HttpClient llmHttpClient = null,
            HttpClient webHttpClient = null,
            string searchEndpointTemplate = null,
            string pwshExeOverride = null)
        {
            _baseDirectory = baseDirectory;
            _bridgePort = LocalAiManager.ClampBridgePort(bridgePort);
            _llamaBaseUrlOverride = llamaBaseUrlOverride;
            _searchEndpointTemplate = searchEndpointTemplate;
            _pwshExeOverride = pwshExeOverride;

            if (llmHttpClient != null && webHttpClient != null)
            {
                _llmHttp = llmHttpClient;
                _webHttp = webHttpClient;
                _ownsHttpClients = false;
            }
            else
            {
                _llmHttp = llmHttpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
                _webHttp = webHttpClient ?? CreateDefaultWebHttpClient();
                _ownsHttpClients = (llmHttpClient == null && webHttpClient == null);
            }
        }

        private static HttpClient CreateDefaultWebHttpClient()
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(15)
            };
            client.DefaultRequestHeaders.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
            return client;
        }

        public static string GetChatsDir(string baseDirectory) =>
            Path.Combine(LocalAiManager.GetRootDir(baseDirectory), "chats");

        public static string GetBridgePidPath(string baseDirectory) =>
            Path.Combine(LocalAiManager.GetRootDir(baseDirectory), "bridge.pid");

        public static string FindPwshExecutable(string baseDirectory)
        {
            if (string.IsNullOrWhiteSpace(baseDirectory))
                return null;

            string pwshDir = Path.Combine(baseDirectory, "SilentApps", "Powershell");
            string direct = Path.Combine(pwshDir, "pwsh.exe");
            if (File.Exists(direct))
                return direct;

            if (Directory.Exists(pwshDir))
            {
                try
                {
                    return Directory.GetFiles(pwshDir, "pwsh.exe", SearchOption.AllDirectories).FirstOrDefault();
                }
                catch { }
            }

            return null;
        }

        public void Start()
        {
            Directory.CreateDirectory(LocalAiManager.GetRootDir(_baseDirectory));
            Directory.CreateDirectory(GetChatsDir(_baseDirectory));

            _cts = new CancellationTokenSource();
            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://{LocalAiManager.DefaultHost}:{_bridgePort}/");
            _listener.Start();

            try
            {
                File.WriteAllText(GetBridgePidPath(_baseDirectory), Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture));
            }
            catch { }

            Logger.Success($"Local AI Agent Bridge listening on {BridgeBaseUrl}/");
            _listenTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }

        public async Task RunUntilStoppedAsync(CancellationToken externalToken = default)
        {
            Start();
            using (externalToken.Register(() => Stop()))
            {
                if (_listenTask != null)
                {
                    try { await _listenTask; } catch { }
                }
            }
        }

        public void Stop()
        {
            try { _cts?.Cancel(); } catch { }
            try { _listener?.Stop(); } catch { }
            try { _listener?.Close(); } catch { }
        }

        public void Dispose()
        {
            Stop();
            try { _cts?.Dispose(); } catch { }
            if (_ownsHttpClients)
            {
                try { _llmHttp?.Dispose(); } catch { }
                try { _webHttp?.Dispose(); } catch { }
            }
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _listener != null && _listener.IsListening)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync();
                }
                catch (HttpListenerException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch
                {
                    if (ct.IsCancellationRequested)
                        break;
                    continue;
                }

                _ = Task.Run(() => HandleRequestSafeAsync(ctx, ct));
            }
        }

        private async Task HandleRequestSafeAsync(HttpListenerContext ctx, CancellationToken ct)
        {
            try
            {
                AddCorsHeaders(ctx.Response);
                if (string.Equals(ctx.Request.HttpMethod, "OPTIONS", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.Response.StatusCode = 204;
                    ctx.Response.Close();
                    return;
                }

                string method = ctx.Request.HttpMethod.ToUpperInvariant();
                string path = (ctx.Request.Url?.AbsolutePath ?? "/").TrimEnd('/');
                if (string.IsNullOrEmpty(path))
                    path = "/";

                if (method == "GET" && (path == "/" || path == "/index.html"))
                {
                    await WriteTextAsync(ctx.Response, 200, "text/html; charset=utf-8", BuildChatUiHtml());
                    return;
                }

                if (method == "GET" && (path == "/health" || path == "/api/health"))
                {
                    await WriteJsonAsync(ctx.Response, 200, new Dictionary<string, object>
                    {
                        ["status"] = "ok",
                        ["bridgePort"] = _bridgePort
                    });
                    return;
                }

                if (method == "GET" && path == "/api/status")
                {
                    await HandleGetStatusAsync(ctx.Response, ct);
                    return;
                }

                if (method == "POST" && path == "/api/shutdown")
                {
                    await WriteJsonAsync(ctx.Response, 200, new Dictionary<string, object> { ["stopping"] = true });
                    _ = Task.Run(async () => { await Task.Delay(120); Stop(); });
                    return;
                }

                if (method == "GET" && path == "/api/chats")
                {
                    await WriteJsonAsync(ctx.Response, 200, new Dictionary<string, object>
                    {
                        ["chats"] = ListPersistedChats(_baseDirectory)
                    });
                    return;
                }

                if (path.StartsWith("/api/chats/", StringComparison.OrdinalIgnoreCase))
                {
                    string chatId = Uri.UnescapeDataString(path.Substring("/api/chats/".Length));
                    if (!IsValidChatId(chatId))
                    {
                        await WriteJsonAsync(ctx.Response, 400, new Dictionary<string, object> { ["error"] = "Invalid chat ID." });
                        return;
                    }

                    if (method == "GET")
                    {
                        Dictionary<string, object> chat = LoadChat(_baseDirectory, chatId);
                        if (chat == null)
                        {
                            await WriteJsonAsync(ctx.Response, 404, new Dictionary<string, object> { ["error"] = "Chat not found." });
                            return;
                        }
                        await WriteJsonAsync(ctx.Response, 200, chat);
                        return;
                    }

                    if (method == "DELETE")
                    {
                        DeleteChat(_baseDirectory, chatId);
                        await WriteJsonAsync(ctx.Response, 200, new Dictionary<string, object> { ["deleted"] = true });
                        return;
                    }
                }

                if (method == "POST" && path == "/api/chat")
                {
                    string body = await ReadBodyStringAsync(ctx.Request);
                    Dictionary<string, object> payload = MiniJson.ParseObject(body) ?? new Dictionary<string, object>();
                    await HandleChatPostAsync(ctx.Response, payload, ct);
                    return;
                }

                if (method == "GET" && path == "/v1/models")
                {
                    await ForwardRawToLlamaAsync(ctx.Request, ctx.Response, "/v1/models", null, ct);
                    return;
                }

                if (method == "POST" && path == "/v1/chat/completions")
                {
                    string body = await ReadBodyStringAsync(ctx.Request);
                    await HandleOpenAiProxyAsync(ctx.Request, ctx.Response, body, ct);
                    return;
                }

                await WriteJsonAsync(ctx.Response, 404, new Dictionary<string, object> { ["error"] = "Not found" });
            }
            catch (Exception ex)
            {
                Logger.Warn($"Local AI bridge request error: {ex.Message}");
                try
                {
                    await WriteJsonAsync(ctx.Response, 500, new Dictionary<string, object>
                    {
                        ["error"] = ex.Message
                    });
                }
                catch { }
            }
        }

        private LocalAiConfig ReadLiveConfig()
        {
            LocalAiConfig cfg = LocalAiManager.LoadConfig(_baseDirectory);
            if (cfg != null)
                return cfg;

            Settings s = Settings.Current ?? new Settings();
            return new LocalAiConfig
            {
                AutoStart = s.LocalAiAutoStart,
                Port = LocalAiManager.ClampPort(s.LocalAiPort),
                BridgePort = LocalAiManager.ClampBridgePort(s.LocalAiBridgePort),
                ContextSize = LocalAiManager.ClampContextSize(s.LocalAiContextSize),
                GpuLayers = LocalAiManager.ClampGpuLayers(s.LocalAiGpuLayers),
                WebToolsEnabled = s.LocalAiWebToolsEnabled,
                AutonomousTools = s.LocalAiAutonomousTools,
                ModelUrl = s.LocalAiModelUrl ?? LocalAiManager.DefaultModelUrl,
                ModelPath = s.LocalAiModelPath ?? string.Empty,
                SystemPrompt = s.LocalAiSystemPrompt ?? LocalAiManager.DefaultSystemPrompt
            };
        }

        private string GetLlamaBaseUrl(LocalAiConfig cfg)
        {
            if (!string.IsNullOrWhiteSpace(_llamaBaseUrlOverride))
                return _llamaBaseUrlOverride.TrimEnd('/');
            return LocalAiManager.BuildBaseUrl(cfg?.Port ?? LocalAiManager.DefaultPort);
        }

        private async Task HandleGetStatusAsync(HttpListenerResponse response, CancellationToken ct)
        {
            LocalAiConfig cfg = ReadLiveConfig();
            string llamaBase = GetLlamaBaseUrl(cfg);
            LocalAiServerState? probed = await LocalAiManager.ProbeHealthEndpointAsync(llamaBase, ct, _webHttp);
            string llamaState = probed.HasValue
                ? probed.Value.ToString()
                : (LocalAiManager.IsServerProcessRunning() ? LocalAiServerState.LoadingModel.ToString() : LocalAiServerState.Stopped.ToString());

            string modelPath = LocalAiManager.ResolveModelPath(_baseDirectory, cfg.ModelPath, cfg.ModelUrl);

            await WriteJsonAsync(response, 200, new Dictionary<string, object>
            {
                ["bridgeReady"] = true,
                ["bridgePort"] = _bridgePort,
                ["llamaPort"] = LocalAiManager.ClampPort(cfg.Port),
                ["llamaUrl"] = llamaBase,
                ["llamaState"] = llamaState,
                ["modelName"] = Path.GetFileName(modelPath),
                ["contextSize"] = LocalAiManager.ClampContextSize(cfg.ContextSize),
                ["webToolsEnabled"] = cfg.WebToolsEnabled,
                ["vmToolsEnabled"] = cfg.AutonomousTools,
                ["pwshAvailable"] = !string.IsNullOrEmpty(_pwshExeOverride ?? FindPwshExecutable(_baseDirectory))
            });
        }

        private async Task HandleChatPostAsync(HttpListenerResponse response, Dictionary<string, object> payload, CancellationToken ct)
        {
            string userMessage = MiniJson.GetString(payload, "message", string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(userMessage))
            {
                await WriteJsonAsync(response, 400, new Dictionary<string, object> { ["error"] = "Message is required." });
                return;
            }

            LocalAiConfig cfg = ReadLiveConfig();
            bool webEnabled = cfg.WebToolsEnabled && MiniJson.GetBool(payload, "enableWebTools", true);
            // VM autonomous execution can ONLY run when enabled in Control Hub config AND not disabled in request.
            bool vmEnabled = cfg.AutonomousTools && MiniJson.GetBool(payload, "enableVmTools", true);

            string chatId = MiniJson.GetString(payload, "chatId", string.Empty).Trim();
            if (string.IsNullOrEmpty(chatId) || !IsValidChatId(chatId))
                chatId = "chat-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);

            Dictionary<string, object> chat = LoadChat(_baseDirectory, chatId) ?? CreateNewChatObject(chatId, userMessage);
            var storedMessages = chat["messages"] as List<object> ?? new List<object>();
            chat["messages"] = storedMessages;

            storedMessages.Add(new Dictionary<string, object>
            {
                ["role"] = "user",
                ["content"] = userMessage,
                ["timestampUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
            });
            chat["updatedUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            SaveChat(_baseDirectory, chatId, chat);

            var conversationMessages = new List<Dictionary<string, object>>
            {
                new Dictionary<string, object>
                {
                    ["role"] = "system",
                    ["content"] = BuildEffectiveSystemPrompt(cfg.SystemPrompt, webEnabled, vmEnabled)
                }
            };

            foreach (object rawMsg in storedMessages)
            {
                if (rawMsg is Dictionary<string, object> msg)
                {
                    string role = MiniJson.GetString(msg, "role", "user");
                    string content = MiniJson.GetString(msg, "content", string.Empty);
                    if ((role == "user" || role == "assistant") && !string.IsNullOrEmpty(content))
                    {
                        conversationMessages.Add(new Dictionary<string, object>
                        {
                            ["role"] = role,
                            ["content"] = content
                        });
                    }
                }
            }

            AgentTurnResponse turn = await RunAgentLoopAsync(conversationMessages, cfg, webEnabled, vmEnabled, ct);

            var serializedTools = new List<object>();
            foreach (AgentToolExecutionResult ev in turn.ToolEvents)
            {
                serializedTools.Add(new Dictionary<string, object>
                {
                    ["tool"] = ev.ToolName,
                    ["arguments"] = ev.ArgumentsSummary,
                    ["output"] = ev.Output,
                    ["ok"] = ev.Succeeded,
                    ["durationMs"] = ev.DurationMs
                });
            }

            storedMessages.Add(new Dictionary<string, object>
            {
                ["role"] = "assistant",
                ["content"] = turn.Reply,
                ["toolEvents"] = serializedTools,
                ["timestampUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
            });
            chat["updatedUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            SaveChat(_baseDirectory, chatId, chat);

            await WriteJsonAsync(response, 200, new Dictionary<string, object>
            {
                ["chatId"] = chatId,
                ["title"] = MiniJson.GetString(chat, "title", "New Chat"),
                ["reply"] = turn.Reply,
                ["toolEvents"] = serializedTools,
                ["messages"] = storedMessages
            });
        }

        private async Task HandleOpenAiProxyAsync(HttpListenerRequest request, HttpListenerResponse response, string rawBody, CancellationToken ct)
        {
            Dictionary<string, object> payload = MiniJson.ParseObject(rawBody);
            LocalAiConfig cfg = ReadLiveConfig();

            bool stream = MiniJson.GetBool(payload, "stream", false);
            bool clientProvidedTools = payload != null && payload.ContainsKey("tools");
            bool anyBridgeTools = cfg.WebToolsEnabled || cfg.AutonomousTools;

            // Transparent pass-through when streaming or client manages its own tools or bridge tools are off.
            if (payload == null || stream || clientProvidedTools || !anyBridgeTools)
            {
                await ForwardRawToLlamaAsync(request, response, "/v1/chat/completions", rawBody, ct);
                return;
            }

            var inputMessages = new List<Dictionary<string, object>>();
            bool hasSystem = false;
            if (payload.TryGetValue("messages", out object rawMsgs) && rawMsgs is List<object> list)
            {
                foreach (object item in list)
                {
                    if (item is Dictionary<string, object> m)
                    {
                        string role = MiniJson.GetString(m, "role", string.Empty);
                        if (string.Equals(role, "system", StringComparison.OrdinalIgnoreCase))
                        {
                            hasSystem = true;
                            m["content"] = BuildEffectiveSystemPrompt(MiniJson.GetString(m, "content", string.Empty), cfg.WebToolsEnabled, cfg.AutonomousTools);
                        }
                        inputMessages.Add(m);
                    }
                }
            }

            if (!hasSystem)
            {
                inputMessages.Insert(0, new Dictionary<string, object>
                {
                    ["role"] = "system",
                    ["content"] = BuildEffectiveSystemPrompt(cfg.SystemPrompt, cfg.WebToolsEnabled, cfg.AutonomousTools)
                });
            }

            AgentTurnResponse turn = await RunAgentLoopAsync(inputMessages, cfg, cfg.WebToolsEnabled, cfg.AutonomousTools, ct);
            string modelAlias = MiniJson.GetString(payload, "model", LocalAiManager.DefaultModelAlias);

            var openAiResp = new Dictionary<string, object>
            {
                ["id"] = "chatcmpl-" + Guid.NewGuid().ToString("N").Substring(0, 12),
                ["object"] = "chat.completion",
                ["created"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                ["model"] = modelAlias,
                ["choices"] = new List<object>
                {
                    new Dictionary<string, object>
                    {
                        ["index"] = 0,
                        ["finish_reason"] = "stop",
                        ["message"] = new Dictionary<string, object>
                        {
                            ["role"] = "assistant",
                            ["content"] = turn.Reply
                        }
                    }
                }
            };

            await WriteJsonAsync(response, 200, openAiResp);
        }

        private async Task ForwardRawToLlamaAsync(
            HttpListenerRequest request,
            HttpListenerResponse response,
            string endpointPath,
            string body,
            CancellationToken ct)
        {
            LocalAiConfig cfg = ReadLiveConfig();
            string targetUrl = GetLlamaBaseUrl(cfg) + endpointPath;

            using (var req = new HttpRequestMessage(new HttpMethod(request.HttpMethod), targetUrl))
            {
                if (body != null)
                    req.Content = new StringContent(body, Encoding.UTF8, "application/json");

                using (HttpResponseMessage upstream = await _llmHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct))
                {
                    response.StatusCode = (int)upstream.StatusCode;
                    response.ContentType = upstream.Content.Headers.ContentType?.ToString() ?? "application/json; charset=utf-8";
                    using (Stream upStream = await upstream.Content.ReadAsStreamAsync())
                    {
                        await upStream.CopyToAsync(response.OutputStream);
                    }
                    response.OutputStream.Close();
                }
            }
        }

        /// <summary>
        /// Executes the OpenAI function-calling loop against llama-server, resolving web_search, fetch_url,
        /// and (when autonomous VM tools are enabled) read_file, write_file, and run_command.
        /// </summary>
        public async Task<AgentTurnResponse> RunAgentLoopAsync(
            List<Dictionary<string, object>> messages,
            LocalAiConfig cfg,
            bool webToolsEnabled,
            bool vmToolsEnabled,
            CancellationToken ct)
        {
            var result = new AgentTurnResponse();
            string completionsUrl = GetLlamaBaseUrl(cfg) + "/v1/chat/completions";
            List<object> toolSchemas = BuildToolSchemas(webToolsEnabled, vmToolsEnabled);
            string modelAlias = LocalAiManager.DeriveModelAlias(
                LocalAiManager.ResolveModelPath(_baseDirectory, cfg.ModelPath, cfg.ModelUrl));

            for (int iter = 0; iter < MaxToolIterations; iter++)
            {
                var reqObj = new Dictionary<string, object>
                {
                    ["model"] = modelAlias,
                    ["messages"] = messages,
                    ["stream"] = false
                };

                if (toolSchemas.Count > 0)
                {
                    reqObj["tools"] = toolSchemas;
                    reqObj["tool_choice"] = "auto";
                }

                string reqJson = MiniJson.Serialize(reqObj);
                string respJson;
                using (var content = new StringContent(reqJson, Encoding.UTF8, "application/json"))
                using (HttpResponseMessage resp = await _llmHttp.PostAsync(completionsUrl, content, ct))
                {
                    respJson = await resp.Content.ReadAsStringAsync();
                    if (!resp.IsSuccessStatusCode)
                        throw new InvalidOperationException($"llama-server error ({(int)resp.StatusCode}): {Truncate(respJson, 500)}");
                }

                Dictionary<string, object> parsed = MiniJson.ParseObject(respJson);
                var choices = parsed != null && parsed.TryGetValue("choices", out object cObj) ? cObj as List<object> : null;
                var firstChoice = choices != null && choices.Count > 0 ? choices[0] as Dictionary<string, object> : null;
                var assistantMsg = firstChoice != null && firstChoice.TryGetValue("message", out object mObj) ? mObj as Dictionary<string, object> : null;

                if (assistantMsg == null)
                    throw new InvalidOperationException("llama-server returned an empty response without a message.");

                string assistantText = MiniJson.GetString(assistantMsg, "content", string.Empty);
                List<ParsedToolCall> toolCalls = ExtractToolCalls(assistantMsg, assistantText);

                if (toolCalls.Count == 0)
                {
                    result.Reply = assistantText;
                    return result;
                }

                // Append assistant message with tool_calls for OpenAI conversation continuity
                var openAiToolCalls = new List<object>();
                foreach (ParsedToolCall tc in toolCalls)
                {
                    openAiToolCalls.Add(new Dictionary<string, object>
                    {
                        ["id"] = tc.Id,
                        ["type"] = "function",
                        ["function"] = new Dictionary<string, object>
                        {
                            ["name"] = tc.Name,
                            ["arguments"] = tc.ArgumentsJson
                        }
                    });
                }

                messages.Add(new Dictionary<string, object>
                {
                    ["role"] = "assistant",
                    ["content"] = string.IsNullOrWhiteSpace(assistantText) ? null : (object)assistantText,
                    ["tool_calls"] = openAiToolCalls
                });

                foreach (ParsedToolCall tc in toolCalls)
                {
                    AgentToolExecutionResult exec = await ExecuteToolCallAsync(tc.Name, tc.ArgumentsJson, webToolsEnabled, vmToolsEnabled, ct);
                    result.ToolEvents.Add(exec);

                    messages.Add(new Dictionary<string, object>
                    {
                        ["role"] = "tool",
                        ["tool_call_id"] = tc.Id,
                        ["name"] = tc.Name,
                        ["content"] = exec.Output
                    });
                }
            }

            result.Reply = "Reached maximum tool-call iterations for this turn. Please continue or refine your request.";
            return result;
        }

        private sealed class ParsedToolCall
        {
            public string Id { get; set; }
            public string Name { get; set; }
            public string ArgumentsJson { get; set; }
        }

        private static List<ParsedToolCall> ExtractToolCalls(Dictionary<string, object> assistantMsg, string assistantText)
        {
            var calls = new List<ParsedToolCall>();

            if (assistantMsg != null &&
                assistantMsg.TryGetValue("tool_calls", out object tcObj) &&
                tcObj is List<object> tcList)
            {
                int idx = 0;
                foreach (object item in tcList)
                {
                    if (!(item is Dictionary<string, object> tcDict))
                        continue;

                    string id = MiniJson.GetString(tcDict, "id", $"call_{idx++}");
                    if (tcDict.TryGetValue("function", out object fnObj) && fnObj is Dictionary<string, object> fnDict)
                    {
                        string name = MiniJson.GetString(fnDict, "name", string.Empty).Trim();
                        string argsJson = fnDict.TryGetValue("arguments", out object aObj)
                            ? (aObj as string ?? MiniJson.Serialize(aObj))
                            : "{}";
                        if (!string.IsNullOrEmpty(name))
                            calls.Add(new ParsedToolCall { Id = id, Name = name, ArgumentsJson = argsJson });
                    }
                }
            }

            // Fallback: parse Qwen3 inline <tool_call>{"name":"...","arguments":{...}}</tool_call> blocks
            if (calls.Count == 0 && !string.IsNullOrWhiteSpace(assistantText))
            {
                MatchCollection matches = ToolCallTagRegex.Matches(assistantText);
                int idx = 0;
                foreach (Match m in matches)
                {
                    try
                    {
                        Dictionary<string, object> tagObj = MiniJson.ParseObject(m.Groups[1].Value);
                        string name = MiniJson.GetString(tagObj, "name", string.Empty).Trim();
                        if (string.IsNullOrEmpty(name))
                            continue;

                        string argsJson = "{}";
                        if (tagObj.TryGetValue("arguments", out object argsObj) && argsObj != null)
                            argsJson = argsObj as string ?? MiniJson.Serialize(argsObj);

                        calls.Add(new ParsedToolCall
                        {
                            Id = $"call_tag_{idx++}",
                            Name = name,
                            ArgumentsJson = argsJson
                        });
                    }
                    catch { }
                }
            }

            return calls;
        }

        public static string BuildEffectiveSystemPrompt(string userSystemPrompt, bool webToolsEnabled, bool vmToolsEnabled)
        {
            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(userSystemPrompt))
            {
                sb.AppendLine(userSystemPrompt.Trim());
                sb.AppendLine();
            }

            if (webToolsEnabled || vmToolsEnabled)
            {
                sb.AppendLine("Live tools available in this session:");
                if (webToolsEnabled)
                {
                    sb.AppendLine("- web_search(query, max_results): Search the live internet for up-to-date information, docs, news, and links.");
                    sb.AppendLine("- fetch_url(url, max_chars): Download and extract readable text from any http/https URL.");
                }
                if (vmToolsEnabled)
                {
                    sb.AppendLine("- read_file(path, start_line, end_line): Read a local file on the Windows VM.");
                    sb.AppendLine("- write_file(path, content, append): Create, overwrite, or append to a local file on the Windows VM.");
                    sb.AppendLine("- run_command(command, working_directory, timeout_seconds): Run a shell command via portable PowerShell 7 (pwsh.exe).");
                }
                sb.Append("Use tools proactively whenever real-time web data or local VM inspection/execution helps answer accurately.");
            }

            return sb.ToString().Trim();
        }

        public static List<object> BuildToolSchemas(bool webToolsEnabled, bool vmToolsEnabled)
        {
            var tools = new List<object>();

            if (webToolsEnabled)
            {
                tools.Add(CreateToolSchema(
                    "web_search",
                    "Search the live web and return titles, URLs, and snippets.",
                    new Dictionary<string, object>
                    {
                        ["query"] = new Dictionary<string, object> { ["type"] = "string", ["description"] = "Search query." },
                        ["max_results"] = new Dictionary<string, object> { ["type"] = "integer", ["description"] = "Number of results (1-10, default 6)." }
                    },
                    new[] { "query" }));

                tools.Add(CreateToolSchema(
                    "fetch_url",
                    "Fetch a web page over HTTP/HTTPS and extract clean readable text.",
                    new Dictionary<string, object>
                    {
                        ["url"] = new Dictionary<string, object> { ["type"] = "string", ["description"] = "Full http:// or https:// URL." },
                        ["max_chars"] = new Dictionary<string, object> { ["type"] = "integer", ["description"] = "Maximum characters to return (default 14000, max 32000)." }
                    },
                    new[] { "url" }));
            }

            if (vmToolsEnabled)
            {
                tools.Add(CreateToolSchema(
                    "read_file",
                    "Read a local text file on the VM.",
                    new Dictionary<string, object>
                    {
                        ["path"] = new Dictionary<string, object> { ["type"] = "string", ["description"] = "File path to read." },
                        ["start_line"] = new Dictionary<string, object> { ["type"] = "integer", ["description"] = "Optional 1-based start line." },
                        ["end_line"] = new Dictionary<string, object> { ["type"] = "integer", ["description"] = "Optional 1-based end line (inclusive)." }
                    },
                    new[] { "path" }));

                tools.Add(CreateToolSchema(
                    "write_file",
                    "Write or append UTF-8 text to a local file on the VM.",
                    new Dictionary<string, object>
                    {
                        ["path"] = new Dictionary<string, object> { ["type"] = "string", ["description"] = "Destination file path." },
                        ["content"] = new Dictionary<string, object> { ["type"] = "string", ["description"] = "Text content to write." },
                        ["append"] = new Dictionary<string, object> { ["type"] = "boolean", ["description"] = "If true, append instead of overwriting." }
                    },
                    new[] { "path", "content" }));

                tools.Add(CreateToolSchema(
                    "run_command",
                    "Execute a command on the VM using portable PowerShell 7 (pwsh.exe).",
                    new Dictionary<string, object>
                    {
                        ["command"] = new Dictionary<string, object> { ["type"] = "string", ["description"] = "PowerShell 7 command to execute." },
                        ["working_directory"] = new Dictionary<string, object> { ["type"] = "string", ["description"] = "Optional working directory." },
                        ["timeout_seconds"] = new Dictionary<string, object> { ["type"] = "integer", ["description"] = "Timeout in seconds (default 30, max 120)." }
                    },
                    new[] { "command" }));
            }

            return tools;
        }

        private static Dictionary<string, object> CreateToolSchema(
            string name,
            string description,
            Dictionary<string, object> properties,
            string[] required)
        {
            return new Dictionary<string, object>
            {
                ["type"] = "function",
                ["function"] = new Dictionary<string, object>
                {
                    ["name"] = name,
                    ["description"] = description,
                    ["parameters"] = new Dictionary<string, object>
                    {
                        ["type"] = "object",
                        ["properties"] = properties,
                        ["required"] = new List<object>(required)
                    }
                }
            };
        }

        public async Task<AgentToolExecutionResult> ExecuteToolCallAsync(
            string toolName,
            string argumentsJson,
            bool webToolsEnabled,
            bool vmToolsEnabled,
            CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            Dictionary<string, object> args = null;
            try
            {
                args = MiniJson.ParseObject(argumentsJson) ?? new Dictionary<string, object>();
            }
            catch
            {
                args = new Dictionary<string, object>();
            }

            string normalized = (toolName ?? string.Empty).Trim().ToLowerInvariant();
            string summary = Truncate(argumentsJson ?? "{}", 160);

            try
            {
                string output;
                switch (normalized)
                {
                    case "web_search":
                        if (!webToolsEnabled)
                            return MakeToolResult(toolName, summary, "Web tools are disabled in GFN Unchained Control Hub.", false, sw.ElapsedMilliseconds);
                        string query = MiniJson.GetString(args, "query", string.Empty).Trim();
                        int maxResults = Math.Max(1, Math.Min(10, MiniJson.GetInt(args, "max_results", 6)));
                        summary = query;
                        output = await ExecuteWebSearchAsync(query, maxResults, ct);
                        return MakeToolResult(toolName, summary, output, true, sw.ElapsedMilliseconds);

                    case "fetch_url":
                        if (!webToolsEnabled)
                            return MakeToolResult(toolName, summary, "Web tools are disabled in GFN Unchained Control Hub.", false, sw.ElapsedMilliseconds);
                        string url = MiniJson.GetString(args, "url", string.Empty).Trim();
                        int maxChars = Math.Max(500, Math.Min(MaxWebMaxChars, MiniJson.GetInt(args, "max_chars", DefaultWebMaxChars)));
                        summary = url;
                        output = await ExecuteFetchUrlAsync(url, maxChars, ct);
                        return MakeToolResult(toolName, summary, output, true, sw.ElapsedMilliseconds);

                    case "read_file":
                        if (!vmToolsEnabled)
                            return MakeToolResult(toolName, summary, "Autonomous VM tools are disabled in GFN Unchained Control Hub.", false, sw.ElapsedMilliseconds);
                        string readPath = MiniJson.GetString(args, "path", string.Empty).Trim();
                        int startLine = MiniJson.GetInt(args, "start_line", 0);
                        int endLine = MiniJson.GetInt(args, "end_line", 0);
                        summary = readPath;
                        output = ExecuteReadFile(readPath, startLine, endLine);
                        return MakeToolResult(toolName, summary, output, true, sw.ElapsedMilliseconds);

                    case "write_file":
                        if (!vmToolsEnabled)
                            return MakeToolResult(toolName, summary, "Autonomous VM tools are disabled in GFN Unchained Control Hub.", false, sw.ElapsedMilliseconds);
                        string writePath = MiniJson.GetString(args, "path", string.Empty).Trim();
                        string fileContent = MiniJson.GetString(args, "content", string.Empty);
                        bool append = MiniJson.GetBool(args, "append", false);
                        summary = writePath;
                        output = ExecuteWriteFile(writePath, fileContent, append);
                        return MakeToolResult(toolName, summary, output, true, sw.ElapsedMilliseconds);

                    case "run_command":
                        if (!vmToolsEnabled)
                            return MakeToolResult(toolName, summary, "Autonomous VM tools are disabled in GFN Unchained Control Hub.", false, sw.ElapsedMilliseconds);
                        string cmd = MiniJson.GetString(args, "command", string.Empty);
                        string workDir = MiniJson.GetString(args, "working_directory", string.Empty).Trim();
                        int timeoutSec = Math.Max(1, Math.Min(120, MiniJson.GetInt(args, "timeout_seconds", 30)));
                        summary = Truncate(cmd, 140);
                        output = await ExecuteRunCommandAsync(cmd, workDir, timeoutSec, ct);
                        return MakeToolResult(toolName, summary, output, true, sw.ElapsedMilliseconds);

                    default:
                        return MakeToolResult(toolName, summary, $"Unknown tool '{toolName}'.", false, sw.ElapsedMilliseconds);
                }
            }
            catch (Exception ex)
            {
                return MakeToolResult(toolName, summary, $"Tool error: {ex.Message}", false, sw.ElapsedMilliseconds);
            }
        }

        private static AgentToolExecutionResult MakeToolResult(string name, string summary, string output, bool ok, long ms) =>
            new AgentToolExecutionResult
            {
                ToolName = name,
                ArgumentsSummary = summary,
                Output = output ?? string.Empty,
                Succeeded = ok,
                DurationMs = ms
            };

        public async Task<string> ExecuteWebSearchAsync(string query, int maxResults, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(query))
                throw new ArgumentException("Search query cannot be empty.");

            string encoded = Uri.EscapeDataString(query);
            string searchUrl = !string.IsNullOrWhiteSpace(_searchEndpointTemplate)
                ? string.Format(CultureInfo.InvariantCulture, _searchEndpointTemplate, encoded)
                : $"https://html.duckduckgo.com/html/?q={encoded}";

            var sb = new StringBuilder();
            try
            {
                using (HttpResponseMessage resp = await _webHttp.GetAsync(searchUrl, ct))
                {
                    if (resp.IsSuccessStatusCode)
                    {
                        string html = await resp.Content.ReadAsStringAsync();
                        List<(string Title, string Url, string Snippet)> results = ParseDuckDuckGoHtmlResults(html, maxResults);
                        if (results.Count > 0)
                        {
                            sb.AppendLine($"Web search results for: {query}");
                            for (int i = 0; i < results.Count; i++)
                            {
                                sb.AppendLine($"{i + 1}. {results[i].Title}");
                                sb.AppendLine($"   URL: {results[i].Url}");
                                if (!string.IsNullOrWhiteSpace(results[i].Snippet))
                                    sb.AppendLine($"   Snippet: {results[i].Snippet}");
                            }
                            return sb.ToString().Trim();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Primary DDG HTML search fallback triggered: {ex.Message}");
            }

            // Fallback: DuckDuckGo Instant Answer JSON API (skipped when custom test endpoint was supplied)
            if (string.IsNullOrWhiteSpace(_searchEndpointTemplate))
            {
                try
                {
                    string apiUrl = $"https://api.duckduckgo.com/?q={encoded}&format=json&no_html=1&skip_disambig=1";
                    string json = await _webHttp.GetStringAsync(apiUrl);
                    Dictionary<string, object> obj = MiniJson.ParseObject(json);
                    if (obj != null)
                    {
                        string abs = MiniJson.GetString(obj, "AbstractText", string.Empty);
                        string absUrl = MiniJson.GetString(obj, "AbstractURL", string.Empty);
                        if (!string.IsNullOrWhiteSpace(abs))
                        {
                            sb.AppendLine($"Summary: {abs}");
                            if (!string.IsNullOrWhiteSpace(absUrl))
                                sb.AppendLine($"URL: {absUrl}");
                        }

                        if (obj.TryGetValue("RelatedTopics", out object topicsObj) && topicsObj is List<object> topics)
                        {
                            int added = 0;
                            foreach (object item in topics)
                            {
                                if (added >= maxResults) break;
                                if (item is Dictionary<string, object> t)
                                {
                                    string text = MiniJson.GetString(t, "Text", string.Empty);
                                    string firstUrl = MiniJson.GetString(t, "FirstURL", string.Empty);
                                    if (!string.IsNullOrWhiteSpace(text))
                                    {
                                        added++;
                                        sb.AppendLine($"{added}. {text}");
                                        if (!string.IsNullOrWhiteSpace(firstUrl))
                                            sb.AppendLine($"   URL: {firstUrl}");
                                    }
                                }
                            }
                        }
                    }
                }
                catch { }
            }

            return sb.Length > 0
                ? sb.ToString().Trim()
                : $"No web search results found for '{query}'. Try a more specific query or use fetch_url directly.";
        }

        public static List<(string Title, string Url, string Snippet)> ParseDuckDuckGoHtmlResults(string html, int maxResults)
        {
            var list = new List<(string Title, string Url, string Snippet)>();
            if (string.IsNullOrWhiteSpace(html))
                return list;

            MatchCollection links = DdgLinkRegex.Matches(html);
            MatchCollection snippets = DdgSnippetRegex.Matches(html);

            int count = Math.Min(links.Count, Math.Max(1, maxResults));
            for (int i = 0; i < count; i++)
            {
                string rawHref = WebUtility.HtmlDecode(links[i].Groups[1].Value).Trim();
                string url = UnwrapDuckDuckGoRedirect(rawHref);
                string title = CleanInlineHtml(links[i].Groups[2].Value);
                string snippet = i < snippets.Count ? CleanInlineHtml(snippets[i].Groups[1].Value) : string.Empty;

                if (!string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(url))
                    list.Add((title, url, snippet));
            }

            return list;
        }

        public static string UnwrapDuckDuckGoRedirect(string href)
        {
            if (string.IsNullOrWhiteSpace(href))
                return string.Empty;

            if (href.StartsWith("//", StringComparison.Ordinal))
                href = "https:" + href;

            int uddgIdx = href.IndexOf("uddg=", StringComparison.OrdinalIgnoreCase);
            if (uddgIdx >= 0)
            {
                string rest = href.Substring(uddgIdx + 5);
                int amp = rest.IndexOf('&');
                if (amp >= 0)
                    rest = rest.Substring(0, amp);
                try
                {
                    return Uri.UnescapeDataString(rest);
                }
                catch { }
            }

            return href;
        }

        public async Task<string> ExecuteFetchUrlAsync(string url, int maxChars, CancellationToken ct)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri) ||
                (!uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
                 !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
            {
                throw new ArgumentException("Only http:// and https:// URLs are supported.");
            }

            using (HttpResponseMessage resp = await _webHttp.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                string mediaType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;

                const int maxDownloadBytes = 2 * 1024 * 1024;
                using (Stream stream = await resp.Content.ReadAsStreamAsync())
                using (var ms = new MemoryStream())
                {
                    byte[] buf = new byte[16384];
                    int total = 0;
                    int read;
                    while (total < maxDownloadBytes && (read = await stream.ReadAsync(buf, 0, Math.Min(buf.Length, maxDownloadBytes - total), ct)) > 0)
                    {
                        ms.Write(buf, 0, read);
                        total += read;
                    }

                    string rawText = Encoding.UTF8.GetString(ms.ToArray());
                    bool isHtml = mediaType.IndexOf("html", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  rawText.IndexOf("<html", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  rawText.IndexOf("<body", StringComparison.OrdinalIgnoreCase) >= 0;

                    string extracted = isHtml ? ExtractReadableTextFromHtml(rawText) : rawText.Trim();
                    if (extracted.Length > maxChars)
                        extracted = extracted.Substring(0, maxChars) + "\n...[truncated]";

                    return $"URL: {uri}\n\n{extracted}";
                }
            }
        }

        public static string ExtractReadableTextFromHtml(string html)
        {
            if (string.IsNullOrWhiteSpace(html))
                return string.Empty;

            string title = string.Empty;
            Match titleMatch = TitleTagRegex.Match(html);
            if (titleMatch.Success)
                title = CleanInlineHtml(titleMatch.Groups[1].Value);

            string cleaned = HtmlCommentRegex.Replace(html, " ");
            cleaned = ScriptStyleRegex.Replace(cleaned, " ");
            cleaned = BlockTagRegex.Replace(cleaned, "\n");
            cleaned = AnyTagRegex.Replace(cleaned, " ");
            cleaned = WebUtility.HtmlDecode(cleaned);

            var lines = new List<string>();
            if (!string.IsNullOrWhiteSpace(title))
            {
                lines.Add("Title: " + title);
                lines.Add(string.Empty);
            }

            using (var sr = new StringReader(cleaned))
            {
                string line;
                int consecutiveEmpty = 0;
                while ((line = sr.ReadLine()) != null)
                {
                    string compact = Regex.Replace(line, "[ \\t\\r]+", " ").Trim();
                    if (string.IsNullOrEmpty(compact))
                    {
                        consecutiveEmpty++;
                        if (consecutiveEmpty <= 1 && lines.Count > 0)
                            lines.Add(string.Empty);
                        continue;
                    }
                    consecutiveEmpty = 0;
                    lines.Add(compact);
                }
            }

            return string.Join("\n", lines).Trim();
        }

        private static string CleanInlineHtml(string fragment)
        {
            if (string.IsNullOrWhiteSpace(fragment))
                return string.Empty;
            string noTags = AnyTagRegex.Replace(fragment, " ");
            string decoded = WebUtility.HtmlDecode(noTags);
            return Regex.Replace(decoded, "\\s+", " ").Trim();
        }

        public static string ExecuteReadFile(string rawPath, int startLine, int endLine)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
                throw new ArgumentException("File path is required.");

            string path = Environment.ExpandEnvironmentVariables(rawPath.Trim().Trim('"'));
            if (!File.Exists(path))
                throw new FileNotFoundException($"File not found: {path}");

            string fullText;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
            {
                fullText = sr.ReadToEnd();
            }

            if (startLine > 0 || endLine > 0)
            {
                string[] allLines = fullText.Replace("\r\n", "\n").Split('\n');
                int s = Math.Max(1, startLine > 0 ? startLine : 1);
                int e = endLine > 0 ? Math.Min(allLines.Length, endLine) : allLines.Length;
                var sb = new StringBuilder();
                for (int i = s; i <= e; i++)
                {
                    sb.Append(i).Append(": ").AppendLine(allLines[i - 1]);
                    if (sb.Length >= MaxFileReadChars)
                    {
                        sb.AppendLine("...[truncated]");
                        break;
                    }
                }
                return sb.ToString();
            }

            return Truncate(fullText, MaxFileReadChars);
        }

        public static string ExecuteWriteFile(string rawPath, string content, bool append)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
                throw new ArgumentException("File path is required.");

            string path = Environment.ExpandEnvironmentVariables(rawPath.Trim().Trim('"'));
            string parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            string text = content ?? string.Empty;
            if (append)
                File.AppendAllText(path, text, new UTF8Encoding(false));
            else
                File.WriteAllText(path, text, new UTF8Encoding(false));

            long size = new FileInfo(path).Length;
            return $"{(append ? "Appended to" : "Wrote")} {path} ({size} bytes total).";
        }

        /// <summary>
        /// Executes a command using portable PowerShell 7 (pwsh.exe) via SteamDetach.StartClean
        /// (never Windows inbox powershell.exe, which is blocked by GFN AppLocker).
        /// </summary>
        public async Task<string> ExecuteRunCommandAsync(string command, string workingDirectory, int timeoutSeconds, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(command))
                throw new ArgumentException("Command is required.");

            ProcessStartInfo psi = BuildShellCommandStartInfo(_baseDirectory, command, workingDirectory, _pwshExeOverride);
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.CreateNoWindow = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;

            using (Process proc = SteamDetach.StartClean(psi))
            {
                if (proc == null)
                    throw new InvalidOperationException("Failed to start shell process.");

                Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync();
                Task<string> stderrTask = proc.StandardError.ReadToEndAsync();

                var exitTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                proc.EnableRaisingEvents = true;
                proc.Exited += (s, e) => exitTcs.TrySetResult(true);
                if (proc.HasExited)
                    exitTcs.TrySetResult(true);

                Task completed = await Task.WhenAny(exitTcs.Task, Task.Delay(TimeSpan.FromSeconds(timeoutSeconds), ct));
                bool timedOut = completed != exitTcs.Task;
                if (timedOut)
                {
                    try { if (!proc.HasExited) proc.Kill(); } catch { }
                }

                string stdout = string.Empty;
                string stderr = string.Empty;
                try { stdout = await Task.WhenAny(stdoutTask, Task.Delay(1500)) == stdoutTask ? await stdoutTask : string.Empty; } catch { }
                try { stderr = await Task.WhenAny(stderrTask, Task.Delay(1500)) == stderrTask ? await stderrTask : string.Empty; } catch { }

                var sb = new StringBuilder();
                sb.AppendLine($"Shell: {Path.GetFileName(psi.FileName)}");
                sb.AppendLine(timedOut
                    ? $"Status: TIMED OUT after {timeoutSeconds}s"
                    : $"ExitCode: {proc.ExitCode}");

                if (!string.IsNullOrEmpty(stdout))
                {
                    sb.AppendLine("--- STDOUT ---");
                    sb.AppendLine(Truncate(stdout, MaxCommandOutputChars));
                }

                if (!string.IsNullOrEmpty(stderr))
                {
                    sb.AppendLine("--- STDERR ---");
                    sb.AppendLine(Truncate(stderr, MaxCommandOutputChars / 2));
                }

                return sb.ToString().Trim();
            }
        }

        public static ProcessStartInfo BuildShellCommandStartInfo(
            string baseDirectory,
            string command,
            string workingDirectory = null,
            string pwshExeOverride = null)
        {
            string resolvedWorkDir = !string.IsNullOrWhiteSpace(workingDirectory)
                ? Environment.ExpandEnvironmentVariables(workingDirectory.Trim().Trim('"'))
                : baseDirectory;

            if (string.IsNullOrWhiteSpace(resolvedWorkDir) || !Directory.Exists(resolvedWorkDir))
                resolvedWorkDir = Directory.Exists(baseDirectory) ? baseDirectory : Environment.CurrentDirectory;

            string pwsh = !string.IsNullOrWhiteSpace(pwshExeOverride)
                ? pwshExeOverride
                : FindPwshExecutable(baseDirectory);

            if (!string.IsNullOrEmpty(pwsh))
            {
                // Use -EncodedCommand (UTF-16LE Base64) so arbitrary quotes/newlines/pipes pass safely to pwsh.exe.
                string encodedCmd = Convert.ToBase64String(Encoding.Unicode.GetBytes(command ?? string.Empty));
                return new ProcessStartInfo
                {
                    FileName = pwsh,
                    Arguments = $"-NoLogo -NoProfile -NonInteractive -EncodedCommand {encodedCmd}",
                    WorkingDirectory = resolvedWorkDir
                };
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/d /s /c \"{command}\"",
                    WorkingDirectory = resolvedWorkDir
                };
            }

            return new ProcessStartInfo
            {
                FileName = "/bin/sh",
                Arguments = "-c \"" + (command ?? string.Empty).Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"",
                WorkingDirectory = resolvedWorkDir
            };
        }

        // --- Persistent Chat Storage under I:\Apps\GFNUnchained\LocalAI\chats\ ---

        public static bool IsValidChatId(string chatId) =>
            !string.IsNullOrWhiteSpace(chatId) && SafeChatIdRegex.IsMatch(chatId);

        public static string GetChatFilePath(string baseDirectory, string chatId) =>
            Path.Combine(GetChatsDir(baseDirectory), chatId + ".json");

        public static List<object> ListPersistedChats(string baseDirectory)
        {
            string dir = GetChatsDir(baseDirectory);
            if (!Directory.Exists(dir))
                return new List<object>();

            var items = new List<(DateTime Updated, Dictionary<string, object> Summary)>();
            foreach (string file in Directory.GetFiles(dir, "*.json"))
            {
                try
                {
                    Dictionary<string, object> chat = MiniJson.ParseObject(File.ReadAllText(file, Encoding.UTF8));
                    if (chat == null)
                        continue;

                    string id = MiniJson.GetString(chat, "id", Path.GetFileNameWithoutExtension(file));
                    string title = MiniJson.GetString(chat, "title", "Chat");
                    string updatedStr = MiniJson.GetString(chat, "updatedUtc", string.Empty);
                    var msgs = chat.TryGetValue("messages", out object mObj) ? mObj as List<object> : null;
                    DateTime updated = DateTime.TryParse(updatedStr, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime dt)
                        ? dt
                        : File.GetLastWriteTimeUtc(file);

                    items.Add((updated, new Dictionary<string, object>
                    {
                        ["id"] = id,
                        ["title"] = title,
                        ["updatedUtc"] = updated.ToString("O", CultureInfo.InvariantCulture),
                        ["messageCount"] = msgs?.Count ?? 0
                    }));
                }
                catch { }
            }

            return items
                .OrderByDescending(x => x.Updated)
                .Select(x => (object)x.Summary)
                .ToList();
        }

        public static Dictionary<string, object> LoadChat(string baseDirectory, string chatId)
        {
            if (!IsValidChatId(chatId))
                return null;

            string path = GetChatFilePath(baseDirectory, chatId);
            if (!File.Exists(path))
                return null;

            try
            {
                return MiniJson.ParseObject(File.ReadAllText(path, Encoding.UTF8));
            }
            catch
            {
                return null;
            }
        }

        public static void SaveChat(string baseDirectory, string chatId, Dictionary<string, object> chat)
        {
            if (!IsValidChatId(chatId) || chat == null)
                return;

            Directory.CreateDirectory(GetChatsDir(baseDirectory));
            string path = GetChatFilePath(baseDirectory, chatId);
            string temp = path + ".tmp";
            File.WriteAllText(temp, MiniJson.Serialize(chat), new UTF8Encoding(false));
            if (File.Exists(path))
                File.Delete(path);
            File.Move(temp, path);
        }

        public static void DeleteChat(string baseDirectory, string chatId)
        {
            if (!IsValidChatId(chatId))
                return;

            string path = GetChatFilePath(baseDirectory, chatId);
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        private static Dictionary<string, object> CreateNewChatObject(string chatId, string firstMessage)
        {
            string now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            string title = firstMessage.Replace("\r", " ").Replace("\n", " ").Trim();
            if (title.Length > 54)
                title = title.Substring(0, 54).Trim() + "...";

            return new Dictionary<string, object>
            {
                ["id"] = chatId,
                ["title"] = string.IsNullOrEmpty(title) ? "New Chat" : title,
                ["createdUtc"] = now,
                ["updatedUtc"] = now,
                ["messages"] = new List<object>()
            };
        }

        private static void AddCorsHeaders(HttpListenerResponse response)
        {
            response.Headers["Access-Control-Allow-Origin"] = "*";
            response.Headers["Access-Control-Allow-Methods"] = "GET, POST, DELETE, OPTIONS";
            response.Headers["Access-Control-Allow-Headers"] = "Content-Type, Authorization";
        }

        private static async Task<string> ReadBodyStringAsync(HttpListenerRequest request)
        {
            using (var sr = new StreamReader(request.InputStream, request.ContentEncoding ?? Encoding.UTF8))
            {
                return await sr.ReadToEndAsync();
            }
        }

        private static async Task WriteJsonAsync(HttpListenerResponse response, int statusCode, object payload)
        {
            await WriteTextAsync(response, statusCode, "application/json; charset=utf-8", MiniJson.Serialize(payload));
        }

        private static async Task WriteTextAsync(HttpListenerResponse response, int statusCode, string contentType, string text)
        {
            byte[] data = Encoding.UTF8.GetBytes(text ?? string.Empty);
            response.StatusCode = statusCode;
            response.ContentType = contentType;
            response.ContentLength64 = data.Length;
            await response.OutputStream.WriteAsync(data, 0, data.Length);
            response.OutputStream.Close();
        }

        private static string Truncate(string s, int maxLen)
        {
            if (string.IsNullOrEmpty(s) || s.Length <= maxLen)
                return s ?? string.Empty;
            return s.Substring(0, maxLen) + "\n...[truncated]";
        }

        private static string BuildChatUiHtml() => @"<!DOCTYPE html>
<html lang=""en"">
<head>
<meta charset=""utf-8"">
<meta name=""viewport"" content=""width=device-width,initial-scale=1"">
<title>GFN Unchained — Local AI Agent</title>
<style>
:root{--bg:#0d1117;--side:#121821;--card:#18202c;--input:#10161e;--border:#2d3a4c;--em:#10b981;--em2:#34d399;--txt:#f1f5f9;--muted:#94a3b8;--warn:#fbbf24;--err:#f87171}
*{box-sizing:border-box}
body{margin:0;background:var(--bg);color:var(--txt);font:14px/1.55 'Segoe UI',system-ui,sans-serif;display:flex;height:100vh;overflow:hidden}
.sidebar{width:270px;background:var(--side);border-right:1px solid var(--border);display:flex;flex-direction:column}
.brand{padding:16px;border-bottom:1px solid var(--border)}
.brand h1{margin:0;font-size:15px;color:#fff;letter-spacing:.4px}
.brand small{color:var(--em);font-size:11px;display:block;margin-top:2px}
.new-btn{margin:12px 12px 6px;padding:9px 12px;background:var(--em);color:#08120e;font-weight:700;border:0;border-radius:7px;cursor:pointer}
.new-btn:hover{background:var(--em2)}
.chat-list{flex:1;overflow-y:auto;padding:6px 10px}
.chat-item{display:flex;align-items:center;justify-content:space-between;padding:8px 10px;margin:3px 0;border-radius:6px;cursor:pointer;color:var(--muted);font-size:13px}
.chat-item:hover,.chat-item.active{background:var(--card);color:#fff}
.chat-title{overflow:hidden;text-overflow:ellipsis;white-space:nowrap;flex:1}
.del-btn{background:transparent;border:0;color:var(--muted);cursor:pointer;padding:2px 6px;font-size:13px}
.del-btn:hover{color:var(--err)}
.status-box{padding:12px;border-top:1px solid var(--border);font-size:11.5px;color:var(--muted);background:#0f151d}
.pill{display:inline-block;padding:2px 7px;border-radius:999px;font-size:11px;font-weight:600;margin:2px 4px 2px 0;background:var(--card);border:1px solid var(--border)}
.pill.ok{color:var(--em);border-color:#155e49}
.pill.warn{color:var(--warn);border-color:#785312}
.pill.off{color:var(--muted)}
.main{flex:1;display:flex;flex-direction:column;min-width:0}
.topbar{padding:10px 18px;background:var(--side);border-bottom:1px solid var(--border);display:flex;align-items:center;justify-content:space-between;gap:12px}
.topbar .title{font-weight:700;font-size:14px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
.toggles{display:flex;align-items:center;gap:12px;font-size:12px;color:var(--muted)}
.toggles label{display:flex;align-items:center;gap:5px;cursor:pointer}
.toggles a{color:var(--em);text-decoration:none;font-size:12px}
.messages{flex:1;overflow-y:auto;padding:18px 24px;display:flex;flex-direction:column;gap:14px}
.msg{max-width:880px;width:100%;margin:0 auto;padding:12px 16px;border-radius:10px;border:1px solid var(--border);background:var(--card)}
.msg.user{background:#122229;border-color:#1e4a42}
.msg .role{font-size:11px;font-weight:700;text-transform:uppercase;color:var(--em);margin-bottom:6px;letter-spacing:.6px}
.msg.user .role{color:#6ee7b7}
.msg .body{white-space:pre-wrap;word-break:break-word}
.msg pre{background:var(--input);border:1px solid var(--border);padding:10px 12px;border-radius:7px;overflow-x:auto;font:12.5px/1.45 Consolas,monospace;color:#d1fae5;margin:8px 0}
.msg code{font-family:Consolas,monospace;background:var(--input);padding:1px 4px;border-radius:4px}
.msg pre code{background:transparent;padding:0}
.tools{margin-bottom:10px;display:flex;flex-direction:column;gap:6px}
.tool-card{background:var(--input);border:1px solid var(--border);border-left:3px solid var(--em);border-radius:6px;padding:6px 10px;font-size:12px}
.tool-card.fail{border-left-color:var(--err)}
.tool-card summary{cursor:pointer;color:var(--em2);font-family:Consolas,monospace;outline:none}
.tool-card pre{margin:6px 0 0;max-height:240px;overflow:auto;font-size:11.5px;color:#cbd5e1}
.composer{padding:12px 24px 16px;background:var(--side);border-top:1px solid var(--border)}
.composer-inner{max-width:880px;margin:0 auto;display:flex;gap:10px;align-items:flex-end}
textarea{flex:1;min-height:46px;max-height:180px;resize:vertical;padding:10px 12px;border-radius:8px;border:1px solid var(--border);background:var(--input);color:#fff;font:14px/1.45 'Segoe UI',sans-serif;outline:none}
textarea:focus{border-color:var(--em)}
.send-btn{height:46px;padding:0 20px;border:0;border-radius:8px;background:var(--em);color:#08120e;font-weight:700;cursor:pointer}
.send-btn:disabled{opacity:.5;cursor:not-allowed}
.empty{margin:auto;text-align:center;color:var(--muted);max-width:520px}
.empty h2{color:#fff;margin-bottom:8px}
</style>
</head>
<body>
<aside class=""sidebar"">
  <div class=""brand"">
    <h1>GFN UNCHAINED • LOCAL AI</h1>
    <small id=""modelLabel"">Qwen3-Coder-30B-A3B Abliterated</small>
  </div>
  <button class=""new-btn"" id=""btnNew"">+ New Chat</button>
  <div class=""chat-list"" id=""chatList""></div>
  <div class=""status-box"">
    <div id=""statusPills""></div>
    <div style=""margin-top:6px;font-size:11px"">Persisted in <code>LocalAI\chats\</code></div>
  </div>
</aside>
<main class=""main"">
  <div class=""topbar"">
    <div class=""title"" id=""chatTitle"">New Conversation</div>
    <div class=""toggles"">
      <label><input type=""checkbox"" id=""chkWeb"" checked> Live Web</label>
      <label><input type=""checkbox"" id=""chkVm"" checked> VM Tools (pwsh)</label>
      <a id=""rawLlamaLink"" href=""#"" target=""_blank"">Raw llama UI ↗</a>
    </div>
  </div>
  <div class=""messages"" id=""messages"">
    <div class=""empty"">
      <h2>Local Uncensored AI + Live Web &amp; VM Tools</h2>
      <p>Powered by llama.cpp CUDA with live internet search, URL fetching, local file access, and PowerShell 7 execution. Chats persist on <code>I:\</code>.</p>
    </div>
  </div>
  <div class=""composer"">
    <div class=""composer-inner"">
      <textarea id=""input"" placeholder=""Ask anything — search the web, inspect URLs, edit files, or run pwsh commands... (Enter to send, Shift+Enter for newline)""></textarea>
      <button class=""send-btn"" id=""btnSend"">Send</button>
    </div>
  </div>
</main>
<script>
let currentChatId = null;
let busy = false;
let serverCfg = { webToolsEnabled: true, vmToolsEnabled: true };

function esc(s){ return String(s||'').replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;'); }
function renderMarkdown(text){
  const parts = String(text||'').split(/```([\s\S]*?)```/g);
  let html = '';
  for(let i=0;i<parts.length;i++){
    if(i%2===1){
      const lines = parts[i].replace(/^\r?\n/,'').split('\n');
      let code = parts[i];
      if(lines.length>1 && /^[a-zA-Z0-9_+#.-]{1,20}$/.test(lines[0].trim())){ code = lines.slice(1).join('\n'); }
      html += '<pre><code>' + esc(code) + '</code></pre>';
    } else {
      html += esc(parts[i]).replace(/`([^`\n]+)`/g,'<code>$1</code>');
    }
  }
  return html;
}
function renderMessages(msgs){
  const el = document.getElementById('messages');
  if(!msgs || !msgs.length){
    el.innerHTML = '<div class=""empty""><h2>Local Uncensored AI + Live Web &amp; VM Tools</h2><p>Ask anything — live web search, URL fetching, local files, and PowerShell 7 tools are ready.</p></div>';
    return;
  }
  el.innerHTML = msgs.map(m => {
    let toolsHtml = '';
    if(m.toolEvents && m.toolEvents.length){
      toolsHtml = '<div class=""tools"">' + m.toolEvents.map(t =>
        '<details class=""tool-card' + (t.ok ? '' : ' fail') + '""><summary>' +
        esc(t.tool) + '(' + esc(t.arguments) + ') • ' + (t.durationMs||0) + 'ms</summary><pre>' +
        esc(t.output) + '</pre></details>'
      ).join('') + '</div>';
    }
    return '<div class=""msg ' + esc(m.role) + '""><div class=""role"">' + esc(m.role) + '</div>' + toolsHtml + '<div class=""body"">' + renderMarkdown(m.content) + '</div></div>';
  }).join('');
  el.scrollTop = el.scrollHeight;
}
async function refreshStatus(){
  try{
    const r = await fetch('/api/status');
    const s = await r.json();
    serverCfg = s;
    document.getElementById('modelLabel').textContent = s.modelName || 'Local AI';
    document.getElementById('rawLlamaLink').href = s.llamaUrl || '#';
    const chkWeb = document.getElementById('chkWeb');
    const chkVm = document.getElementById('chkVm');
    chkWeb.disabled = !s.webToolsEnabled;
    if(!s.webToolsEnabled) chkWeb.checked = false;
    chkVm.disabled = !s.vmToolsEnabled;
    if(!s.vmToolsEnabled) chkVm.checked = false;
    const cls = s.llamaState === 'Ready' ? 'ok' : 'warn';
    document.getElementById('statusPills').innerHTML =
      '<span class=""pill ' + cls + '"">llama :' + s.llamaPort + ' ' + esc(s.llamaState) + '</span>' +
      '<span class=""pill ' + (s.webToolsEnabled ? 'ok' : 'off') + '"">Web ' + (s.webToolsEnabled ? 'ON' : 'OFF') + '</span>' +
      '<span class=""pill ' + (s.vmToolsEnabled ? 'ok' : 'off') + '"">VM ' + (s.vmToolsEnabled ? 'ON' : 'OFF') + '</span>';
  }catch{}
}
async function refreshChats(){
  try{
    const r = await fetch('/api/chats');
    const d = await r.json();
    const list = document.getElementById('chatList');
    list.innerHTML = (d.chats||[]).map(c =>
      '<div class=""chat-item' + (c.id===currentChatId ? ' active' : '') + '"" onclick=""loadChat(\'' + esc(c.id) + '\')"">' +
      '<span class=""chat-title"">' + esc(c.title) + '</span>' +
      '<button class=""del-btn"" onclick=""event.stopPropagation();deleteChat(\'' + esc(c.id) + '\')"">×</button></div>'
    ).join('');
  }catch{}
}
async function loadChat(id){
  currentChatId = id;
  const r = await fetch('/api/chats/' + encodeURIComponent(id));
  if(!r.ok) return;
  const c = await r.json();
  document.getElementById('chatTitle').textContent = c.title || 'Chat';
  renderMessages(c.messages || []);
  refreshChats();
}
async function deleteChat(id){
  await fetch('/api/chats/' + encodeURIComponent(id), { method: 'DELETE' });
  if(currentChatId === id){ currentChatId = null; document.getElementById('chatTitle').textContent = 'New Conversation'; renderMessages([]); }
  refreshChats();
}
async function sendMessage(){
  if(busy) return;
  const inp = document.getElementById('input');
  const text = inp.value.trim();
  if(!text) return;
  busy = true;
  inp.value = '';
  document.getElementById('btnSend').disabled = true;
  const box = document.getElementById('messages');
  const pending = document.createElement('div');
  pending.className = 'msg user';
  pending.innerHTML = '<div class=""role"">user</div><div class=""body"">' + esc(text) + '</div>';
  const empty = box.querySelector('.empty'); if(empty) empty.remove();
  box.appendChild(pending);
  const thinking = document.createElement('div');
  thinking.className = 'msg assistant';
  thinking.innerHTML = '<div class=""role"">assistant</div><div class=""body"" style=""color:var(--muted)"">Thinking &amp; running tools...</div>';
  box.appendChild(thinking);
  box.scrollTop = box.scrollHeight;
  try{
    const r = await fetch('/api/chat', {
      method: 'POST',
      headers: {'Content-Type':'application/json'},
      body: JSON.stringify({
        chatId: currentChatId || '',
        message: text,
        enableWebTools: document.getElementById('chkWeb').checked,
        enableVmTools: document.getElementById('chkVm').checked
      })
    });
    const d = await r.json();
    if(!r.ok) throw new Error(d.error || ('HTTP ' + r.status));
    currentChatId = d.chatId;
    document.getElementById('chatTitle').textContent = d.title || 'Chat';
    renderMessages(d.messages || []);
    refreshChats();
  }catch(e){
    thinking.innerHTML = '<div class=""role"" style=""color:var(--err)"">error</div><div class=""body"">' + esc(e.message) + '</div>';
  }finally{
    busy = false;
    document.getElementById('btnSend').disabled = false;
    inp.focus();
  }
}
document.getElementById('btnNew').onclick = () => { currentChatId = null; document.getElementById('chatTitle').textContent = 'New Conversation'; renderMessages([]); refreshChats(); };
document.getElementById('btnSend').onclick = sendMessage;
document.getElementById('input').addEventListener('keydown', e => { if(e.key==='Enter' && !e.shiftKey){ e.preventDefault(); sendMessage(); } });
refreshStatus(); refreshChats(); setInterval(refreshStatus, 4000);
</script>
</body>
</html>";
    }
}
