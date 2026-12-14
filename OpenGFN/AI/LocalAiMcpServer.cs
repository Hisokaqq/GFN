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
    internal sealed class McpToolCallResult
    {
        public bool IsError { get; set; }
        public string Text { get; set; } = string.Empty;
    }

    /// <summary>
    /// Lightweight pure-.NET 4.8 (zero NuGet) MCP Streamable HTTP server (JSON-RPC 2.0 on http://127.0.0.1:8095/mcp).
    /// Exposes Local PC tools (files, portable pwsh.exe), Web Search/Fetch, and full Windows Desktop GUI Control
    /// (UI Automation, mouse/keyboard input, Tier 1 Screen OCR, and Tier 2 portable Vision GGUF fallback)
    /// to portable Cherry Studio with Confirmation Mode and global Ctrl+Alt+Esc Emergency Stop.
    /// </summary>
    internal sealed class LocalAiMcpServer : IDisposable
    {
        public const string McpMutexName = @"Local\GFNUnchained_LocalAiMcp";
        public const string ProtocolVersion = "2024-11-05";

        private static readonly HttpClient DefaultWebHttp = CreateWebHttpClient();

        private readonly string _baseDirectory;
        private readonly int _port;
        private readonly HttpClient _webHttp;
        private readonly string _searchEndpointTemplate;
        private readonly HttpListener _listener = new HttpListener();
        private readonly CancellationTokenSource _stopCts = new CancellationTokenSource();
        private readonly TaskCompletionSource<bool> _stoppedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly string _sessionId = Guid.NewGuid().ToString("N");
        private readonly HashSet<string> _activeSessions = new HashSet<string>(StringComparer.Ordinal);
        private readonly object _sessionGate = new object();

        private Task _acceptLoop;
        private Task _emergencyWatcher;
        private int _disposed;

        public string BaseUrl => $"http://{LocalAiManager.DefaultHost}:{_port}";
        public string EndpointUrl => $"{BaseUrl}/mcp";

        public LocalAiMcpServer(
            string baseDirectory,
            int port = LocalAiManager.DefaultMcpPort,
            HttpClient webHttpClient = null,
            string searchEndpointTemplate = null)
        {
            _baseDirectory = baseDirectory ?? throw new ArgumentNullException(nameof(baseDirectory));
            _port = LocalAiManager.ClampPort(port);
            _webHttp = webHttpClient ?? DefaultWebHttp;
            _searchEndpointTemplate = string.IsNullOrWhiteSpace(searchEndpointTemplate)
                ? "https://html.duckduckgo.com/html/?q={0}"
                : searchEndpointTemplate;

            _activeSessions.Add(_sessionId);
        }

        public static string GetMcpPidPath(string baseDirectory) =>
            Path.Combine(LocalAiManager.GetRootDir(baseDirectory), "mcp.pid");

        private static HttpClient CreateWebHttpClient()
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(20)
            };
            client.DefaultRequestHeaders.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:132.0) Gecko/20100101 Firefox/132.0");
            return client;
        }

        public void Start()
        {
            Directory.CreateDirectory(LocalAiManager.GetRootDir(_baseDirectory));

            _listener.Prefixes.Add($"http://{LocalAiManager.DefaultHost}:{_port}/");
            _listener.Start();

            try
            {
                File.WriteAllText(GetMcpPidPath(_baseDirectory), Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture));
            }
            catch { }

            _acceptLoop = Task.Run(() => AcceptLoopAsync(_stopCts.Token));
            StartCrossProcessEmergencyWatcher();
            Logger.Success($"Local AI MCP server listening on {EndpointUrl}");
        }

        public async Task RunUntilStoppedAsync()
        {
            Start();
            await _stoppedTcs.Task.ConfigureAwait(false);
        }

        public void RequestStop()
        {
            if (!_stopCts.IsCancellationRequested)
                _stopCts.Cancel();

            try
            {
                if (_listener.IsListening)
                    _listener.Stop();
            }
            catch { }

            try
            {
                string pidPath = GetMcpPidPath(_baseDirectory);
                if (File.Exists(pidPath))
                    File.Delete(pidPath);
            }
            catch { }

            _stoppedTcs.TrySetResult(true);
        }

        private void StartCrossProcessEmergencyWatcher()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            _emergencyWatcher = Task.Run(() =>
            {
                try
                {
                    using (var ev = new EventWaitHandle(false, EventResetMode.ManualReset, DesktopAutomationEngine.EmergencyStopEventName))
                    {
                        var handles = new WaitHandle[] { ev, _stopCts.Token.WaitHandle };
                        while (!_stopCts.IsCancellationRequested)
                        {
                            int idx = WaitHandle.WaitAny(handles);
                            if (idx == 0)
                            {
                                if (!DesktopAutomationEngine.IsEmergencyStopActive)
                                {
                                    DesktopAutomationEngine.TriggerEmergencyStop(_baseDirectory);
                                }
                                Thread.Sleep(250);
                            }
                            else
                            {
                                break;
                            }
                        }
                    }
                }
                catch { }
            });
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _listener.IsListening)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync().ConfigureAwait(false);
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
                    continue;
                }

                _ = Task.Run(() => HandleRequestSafeAsync(ctx, ct), ct);
            }

            _stoppedTcs.TrySetResult(true);
        }

        private async Task HandleRequestSafeAsync(HttpListenerContext ctx, CancellationToken ct)
        {
            try
            {
                await HandleRequestAsync(ctx, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Warn($"MCP request error: {ex.Message}");
                try
                {
                    await WriteJsonAsync(ctx.Response, 500, new Dictionary<string, object>
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = null,
                        ["error"] = new Dictionary<string, object>
                        {
                            ["code"] = -32603,
                            ["message"] = ex.Message
                        }
                    }).ConfigureAwait(false);
                }
                catch { }
            }
        }

        private async Task HandleRequestAsync(HttpListenerContext ctx, CancellationToken ct)
        {
            HttpListenerRequest req = ctx.Request;
            HttpListenerResponse res = ctx.Response;

            res.Headers["Access-Control-Allow-Origin"] = "*";
            res.Headers["Access-Control-Allow-Methods"] = "GET, POST, DELETE, OPTIONS";
            res.Headers["Access-Control-Allow-Headers"] = "Content-Type, Accept, Mcp-Session-Id, Authorization";
            res.Headers["Access-Control-Expose-Headers"] = "Mcp-Session-Id";

            if (string.Equals(req.HttpMethod, "OPTIONS", StringComparison.OrdinalIgnoreCase))
            {
                res.StatusCode = 204;
                res.Close();
                return;
            }

            string path = (req.Url?.AbsolutePath ?? "/").TrimEnd('/');
            if (string.IsNullOrEmpty(path))
                path = "/";

            if (path.Equals("/health", StringComparison.OrdinalIgnoreCase) &&
                req.HttpMethod.Equals("GET", StringComparison.OrdinalIgnoreCase))
            {
                LocalAiConfig cfg = LoadLiveConfig();
                await WriteJsonAsync(res, 200, new Dictionary<string, object>
                {
                    ["mcpReady"] = true,
                    ["endpoint"] = EndpointUrl,
                    ["pcToolsEnabled"] = cfg.PcToolsEnabled,
                    ["desktopControlEnabled"] = cfg.DesktopControlEnabled,
                    ["fullAuto"] = cfg.DesktopControlFullAuto,
                    ["emergencyStopActive"] = DesktopAutomationEngine.IsEmergencyStopActive,
                    ["visionReady"] = LocalAiManager.IsVisionProjectorPresent(_baseDirectory)
                }).ConfigureAwait(false);
                return;
            }

            if (path.Equals("/emergency-stop/reset", StringComparison.OrdinalIgnoreCase) &&
                req.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase))
            {
                DesktopAutomationEngine.ResetEmergencyStop();
                await WriteJsonAsync(res, 200, new Dictionary<string, object>
                {
                    ["emergencyStopActive"] = false
                }).ConfigureAwait(false);
                return;
            }

            if (path.Equals("/shutdown", StringComparison.OrdinalIgnoreCase) &&
                req.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase))
            {
                await WriteJsonAsync(res, 200, new Dictionary<string, object> { ["stopping"] = true }).ConfigureAwait(false);
                _ = Task.Run(() => { Thread.Sleep(100); RequestStop(); });
                return;
            }

            // MCP Streamable HTTP endpoint (/mcp or /)
            if (path.Equals("/mcp", StringComparison.OrdinalIgnoreCase) || path.Equals("/", StringComparison.Ordinal))
            {
                if (req.HttpMethod.Equals("GET", StringComparison.OrdinalIgnoreCase))
                {
                    // Per MCP Streamable HTTP spec: 405 tells clients this server handles JSON-RPC via POST without unsolicited SSE streams.
                    res.StatusCode = 405;
                    res.Headers["Allow"] = "POST, DELETE, OPTIONS";
                    res.Close();
                    return;
                }

                if (req.HttpMethod.Equals("DELETE", StringComparison.OrdinalIgnoreCase))
                {
                    string sid = req.Headers["Mcp-Session-Id"];
                    if (!string.IsNullOrEmpty(sid))
                    {
                        lock (_sessionGate) { _activeSessions.Remove(sid); }
                    }
                    res.StatusCode = 200;
                    res.Close();
                    return;
                }

                if (req.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase))
                {
                    string body = await ReadBodyAsync(req).ConfigureAwait(false);
                    await HandleMcpJsonRpcAsync(req, res, body, ct).ConfigureAwait(false);
                    return;
                }
            }

            await WriteJsonAsync(res, 404, new Dictionary<string, object> { ["error"] = "Not found" }).ConfigureAwait(false);
        }

        private async Task HandleMcpJsonRpcAsync(
            HttpListenerRequest req,
            HttpListenerResponse res,
            string rawJson,
            CancellationToken ct)
        {
            Dictionary<string, object> rpc = MiniJson.ParseObject(rawJson);
            if (rpc == null)
            {
                await WriteJsonAsync(res, 400, new Dictionary<string, object>
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = null,
                    ["error"] = new Dictionary<string, object> { ["code"] = -32700, ["message"] = "Invalid JSON-RPC payload." }
                }).ConfigureAwait(false);
                return;
            }

            bool hasId = rpc.TryGetValue("id", out object idObj);
            string method = MiniJson.GetString(rpc, "method");
            Dictionary<string, object> @params = rpc.TryGetValue("params", out object pObj) && pObj is Dictionary<string, object> pd
                ? pd
                : new Dictionary<string, object>();

            string sessionId = req.Headers["Mcp-Session-Id"];
            if (string.IsNullOrWhiteSpace(sessionId))
                sessionId = _sessionId;
            res.Headers["Mcp-Session-Id"] = sessionId;

            // Notifications (no id) -> 202 Accepted
            if (!hasId || string.Equals(method, "notifications/initialized", StringComparison.Ordinal))
            {
                res.StatusCode = 202;
                res.Close();
                return;
            }

            switch (method)
            {
                case "initialize":
                {
                    string clientProto = MiniJson.GetString(@params, "protocolVersion", ProtocolVersion);
                    string negotiated = string.IsNullOrWhiteSpace(clientProto) ? ProtocolVersion : clientProto;
                    string newSession = Guid.NewGuid().ToString("N");
                    lock (_sessionGate) { _activeSessions.Add(newSession); }
                    res.Headers["Mcp-Session-Id"] = newSession;

                    await WriteJsonAsync(res, 200, new Dictionary<string, object>
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = idObj,
                        ["result"] = new Dictionary<string, object>
                        {
                            ["protocolVersion"] = negotiated,
                            ["capabilities"] = new Dictionary<string, object>
                            {
                                ["tools"] = new Dictionary<string, object> { ["listChanged"] = false }
                            },
                            ["serverInfo"] = new Dictionary<string, object>
                            {
                                ["name"] = "gfn-unchained-desktop-mcp",
                                ["version"] = "1.0.0"
                            },
                            ["instructions"] = VmContextManager.BuildLocalAiContextBlock(_baseDirectory)
                        }
                    }).ConfigureAwait(false);
                    return;
                }

                case "ping":
                {
                    await WriteJsonAsync(res, 200, new Dictionary<string, object>
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = idObj,
                        ["result"] = new Dictionary<string, object>()
                    }).ConfigureAwait(false);
                    return;
                }

                case "tools/list":
                {
                    LocalAiConfig cfg = LoadLiveConfig();
                    List<object> tools = BuildToolDefinitions(cfg.PcToolsEnabled, cfg.DesktopControlEnabled);
                    await WriteJsonAsync(res, 200, new Dictionary<string, object>
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = idObj,
                        ["result"] = new Dictionary<string, object>
                        {
                            ["tools"] = tools
                        }
                    }).ConfigureAwait(false);
                    return;
                }

                case "tools/call":
                {
                    string toolName = MiniJson.GetString(@params, "name");
                    Dictionary<string, object> args = @params.TryGetValue("arguments", out object aObj) && aObj is Dictionary<string, object> ad
                        ? ad
                        : new Dictionary<string, object>();

                    LocalAiConfig cfg = LoadLiveConfig();
                    McpToolCallResult toolResult = await ExecuteToolAsync(
                        toolName,
                        args,
                        cfg.PcToolsEnabled,
                        cfg.DesktopControlEnabled,
                        cfg.DesktopControlFullAuto,
                        ct).ConfigureAwait(false);

                    await WriteJsonAsync(res, 200, new Dictionary<string, object>
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = idObj,
                        ["result"] = new Dictionary<string, object>
                        {
                            ["content"] = new List<object>
                            {
                                new Dictionary<string, object>
                                {
                                    ["type"] = "text",
                                    ["text"] = toolResult.Text ?? string.Empty
                                }
                            },
                            ["isError"] = toolResult.IsError
                        }
                    }).ConfigureAwait(false);
                    return;
                }

                default:
                {
                    await WriteJsonAsync(res, 200, new Dictionary<string, object>
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = idObj,
                        ["error"] = new Dictionary<string, object>
                        {
                            ["code"] = -32601,
                            ["message"] = $"Method not found: {method}"
                        }
                    }).ConfigureAwait(false);
                    return;
                }
            }
        }

        public static List<object> BuildToolDefinitions(bool pcToolsEnabled, bool desktopControlEnabled)
        {
            var tools = new List<object>
            {
                // Web tools (always available for live internet access alongside Cherry Studio's native DuckDuckGo search)
                ToolSchema(
                    "web_search",
                    "Search the live internet using DuckDuckGo (no API key required) and return top titles, URLs, and snippets.",
                    new Dictionary<string, object>
                    {
                        ["query"] = Prop("string", "Search query."),
                        ["max_results"] = Prop("integer", "Maximum results (1-10, default 5).")
                    },
                    "query"),
                ToolSchema(
                    "fetch_url",
                    "Fetch a live HTTP/HTTPS web page and extract clean readable text.",
                    new Dictionary<string, object>
                    {
                        ["url"] = Prop("string", "Absolute http:// or https:// URL to fetch.")
                    },
                    "url")
            };

            if (pcToolsEnabled)
            {
                tools.Add(ToolSchema(
                    "read_file",
                    "Read a UTF-8 text file from the local Windows VM filesystem.",
                    new Dictionary<string, object>
                    {
                        ["path"] = Prop("string", "File path to read.")
                    },
                    "path"));

                tools.Add(ToolSchema(
                    "write_file",
                    "Write or overwrite a UTF-8 text file on the local Windows VM filesystem (creating parent folders as needed).",
                    new Dictionary<string, object>
                    {
                        ["path"] = Prop("string", "Target file path."),
                        ["content"] = Prop("string", "Text content to write.")
                    },
                    "path", "content"));

                tools.Add(ToolSchema(
                    "list_directory",
                    "List files and subdirectories inside a local directory.",
                    new Dictionary<string, object>
                    {
                        ["path"] = Prop("string", "Directory path to list.")
                    },
                    "path"));

                tools.Add(ToolSchema(
                    "list_installed_apps",
                    "List portable and system apps installed on this GeForce NOW VM (Waterfox, Explorer++, Notepad++, Steam, pwsh.exe, Cherry Studio, agy.exe, etc.) with exact paths.",
                    new Dictionary<string, object>()));

                tools.Add(ToolSchema(
                    "launch_app",
                    "Instantly launch an installed portable or system app detached (e.g. app='waterfox' with url='https://www.nexusmods.com/liesofp', or 'steam', 'explorer++', 'notepad++', 'agy'). Prefer this over run_command for opening browsers or GUI apps.",
                    new Dictionary<string, object>
                    {
                        ["app"] = Prop("string", "App name or alias (e.g. 'waterfox', 'browser', 'steam', 'explorer++', 'notepad++') or full .exe path."),
                        ["url"] = Prop("string", "Optional URL to open (e.g. when launching Waterfox)."),
                        ["arguments"] = Prop("string", "Optional extra CLI arguments.")
                    },
                    "app"));

                tools.Add(ToolSchema(
                    "download_file",
                    "Download a binary or archive file (zip, mod, exe, etc.) from a direct http:// or https:// URL to a local path on disk and return the verified byte size.",
                    new Dictionary<string, object>
                    {
                        ["url"] = Prop("string", "Direct http:// or https:// URL to download."),
                        ["destination_path"] = Prop("string", "Target file path on disk (e.g. I:\\Apps\\GFNUnchained\\Downloads\\mod.zip).")
                    },
                    "url", "destination_path"));

                tools.Add(ToolSchema(
                    "run_command",
                    "Execute a command using portable PowerShell 7 (pwsh.exe) on the local VM and return stdout/stderr/exit code.",
                    new Dictionary<string, object>
                    {
                        ["command"] = Prop("string", "PowerShell command or script to run."),
                        ["working_dir"] = Prop("string", "Optional working directory.")
                    },
                    "command"));
            }

            if (desktopControlEnabled)
            {
                tools.Add(ToolSchema(
                    "list_windows",
                    "List all visible open Windows desktop windows with hwnd, title, processName, pid, bounds, and foreground state.",
                    new Dictionary<string, object>()));

                tools.Add(ToolSchema(
                    "focus_window",
                    "Restore and focus a window by hwnd, title substring, or processName.",
                    new Dictionary<string, object>
                    {
                        ["hwnd"] = Prop("string", "Window handle in hex (e.g. '0x1A02BC') from list_windows."),
                        ["title"] = Prop("string", "Window title substring (e.g. 'Waterfox', 'Steam')."),
                        ["process_name"] = Prop("string", "Process name (e.g. 'waterfox', 'steam').")
                    }));

                tools.Add(ToolSchema(
                    "get_ui_tree",
                    "Inspect the Windows UI Automation element tree (names, control types, values, bounding rects, click centers) of a window. Automatically triggers Tier 1 Screen OCR and Tier 2 Vision fallback when a window is empty or custom-rendered.",
                    new Dictionary<string, object>
                    {
                        ["hwnd"] = Prop("string", "Optional window handle (hex)."),
                        ["title"] = Prop("string", "Optional window title substring."),
                        ["process_name"] = Prop("string", "Optional process name."),
                        ["max_depth"] = Prop("integer", "Max UI tree depth (1-10, default 5)."),
                        ["max_elements"] = Prop("integer", "Max elements to return (10-500, default 200)."),
                        ["force_vision"] = Prop("boolean", "Force Tier 2 Vision GGUF inspection in addition to UIA/OCR.")
                    }));

                tools.Add(ToolSchema(
                    "click",
                    "Move the mouse to screen coordinates (x, y) and left-click (or specified button/clicks).",
                    new Dictionary<string, object>
                    {
                        ["x"] = Prop("integer", "Absolute screen X coordinate."),
                        ["y"] = Prop("integer", "Absolute screen Y coordinate."),
                        ["button"] = Prop("string", "Mouse button: 'left' (default), 'right', or 'middle'."),
                        ["clicks"] = Prop("integer", "Number of clicks (1-3, default 1).")
                    },
                    "x", "y"));

                tools.Add(ToolSchema(
                    "double_click",
                    "Double-click left mouse button at screen coordinates (x, y).",
                    new Dictionary<string, object>
                    {
                        ["x"] = Prop("integer", "Absolute screen X coordinate."),
                        ["y"] = Prop("integer", "Absolute screen Y coordinate.")
                    },
                    "x", "y"));

                tools.Add(ToolSchema(
                    "right_click",
                    "Right-click at screen coordinates (x, y) to open context menus.",
                    new Dictionary<string, object>
                    {
                        ["x"] = Prop("integer", "Absolute screen X coordinate."),
                        ["y"] = Prop("integer", "Absolute screen Y coordinate.")
                    },
                    "x", "y"));

                tools.Add(ToolSchema(
                    "scroll",
                    "Scroll mouse wheel at screen coordinates (x, y). Positive delta scrolls up, negative scrolls down.",
                    new Dictionary<string, object>
                    {
                        ["x"] = Prop("integer", "Absolute screen X coordinate."),
                        ["y"] = Prop("integer", "Absolute screen Y coordinate."),
                        ["delta"] = Prop("integer", "Wheel notches (positive=up/right, negative=down/left)."),
                        ["horizontal"] = Prop("boolean", "Set true for horizontal scroll.")
                    },
                    "x", "y", "delta"));

                tools.Add(ToolSchema(
                    "type_text",
                    "Type Unicode text into the currently focused control (optionally clicking (x, y) first and/or pressing Enter).",
                    new Dictionary<string, object>
                    {
                        ["text"] = Prop("string", "Text to type."),
                        ["press_enter"] = Prop("boolean", "Press Enter after typing."),
                        ["x"] = Prop("integer", "Optional screen X to click before typing."),
                        ["y"] = Prop("integer", "Optional screen Y to click before typing.")
                    },
                    "text"));

                tools.Add(ToolSchema(
                    "press_keys",
                    "Press a key or key combination (e.g. 'Ctrl+L', 'Alt+F4', 'Ctrl+Shift+T', 'Enter', 'Tab', 'Escape', 'F5').",
                    new Dictionary<string, object>
                    {
                        ["keys"] = Prop("string", "Key combination string joined with '+'.")
                    },
                    "keys"));

                tools.Add(ToolSchema(
                    "screen_ocr",
                    "Tier 1 Visual Fallback (Instant, 0 VRAM): capture a window or the full screen and run Windows OCR to return detected text + clickable (x, y) bounding boxes.",
                    new Dictionary<string, object>
                    {
                        ["hwnd"] = Prop("string", "Optional window handle (hex)."),
                        ["title"] = Prop("string", "Optional window title substring."),
                        ["process_name"] = Prop("string", "Optional process name.")
                    }));

                tools.Add(ToolSchema(
                    "vision_inspect",
                    "Tier 2 Visual Fallback (Icons/Graphics): capture a window or full screen and inspect it using the live multimodal Qwen4 / Qwen3.8 model on llama-server to locate icons, graphics, and clickable (x, y) coordinates.",
                    new Dictionary<string, object>
                    {
                        ["prompt"] = Prop("string", "What to look for or locate on screen."),
                        ["hwnd"] = Prop("string", "Optional window handle (hex)."),
                        ["title"] = Prop("string", "Optional window title substring."),
                        ["process_name"] = Prop("string", "Optional process name.")
                    }));
            }

            return tools;
        }

        public async Task<McpToolCallResult> ExecuteToolAsync(
            string toolName,
            Dictionary<string, object> args,
            bool pcToolsEnabled,
            bool desktopControlEnabled,
            bool fullAutoEnabled,
            CancellationToken ct)
        {
            string name = (toolName ?? string.Empty).Trim().ToLowerInvariant();
            args = args ?? new Dictionary<string, object>();

            try
            {
                // Web tools
                if (name == "web_search")
                    return new McpToolCallResult { Text = await RunWebSearchAsync(MiniJson.GetString(args, "query"), MiniJson.GetInt(args, "max_results", 5), ct).ConfigureAwait(false) };
                if (name == "fetch_url")
                    return new McpToolCallResult { Text = await RunFetchUrlAsync(MiniJson.GetString(args, "url"), ct).ConfigureAwait(false) };

                // PC tools
                if (name == "read_file" || name == "write_file" || name == "list_directory" ||
                    name == "list_installed_apps" || name == "launch_app" || name == "download_file" || name == "run_command")
                {
                    if (!pcToolsEnabled)
                        return ErrorResult("Local PC tools are disabled in GFN Unchained Control Hub -> Local AI.");

                    if (name == "read_file")
                        return new McpToolCallResult { Text = RunReadFile(MiniJson.GetString(args, "path")) };

                    if (name == "list_directory")
                        return new McpToolCallResult { Text = RunListDirectory(MiniJson.GetString(args, "path")) };

                    if (name == "list_installed_apps")
                    {
                        Dictionary<string, string> apps = VmContextManager.DiscoverInstalledApps(_baseDirectory);
                        var list = apps.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                            .Select(kv => (object)new Dictionary<string, object> { ["name"] = kv.Key, ["path"] = kv.Value })
                            .ToList();
                        return new McpToolCallResult
                        {
                            Text = MiniJson.Serialize(new Dictionary<string, object>
                            {
                                ["workspace"] = _baseDirectory,
                                ["count"] = list.Count,
                                ["apps"] = list
                            })
                        };
                    }

                    if (name == "launch_app")
                    {
                        string appQuery = MiniJson.GetString(args, "app");
                        string url = MiniJson.GetString(args, "url");
                        string extraArgs = MiniJson.GetString(args, "arguments");
                        string exePath = VmContextManager.ResolveAppExecutable(_baseDirectory, appQuery);
                        if (string.IsNullOrEmpty(exePath))
                            return ErrorResult($"App '{appQuery}' not found. Call list_installed_apps to see available portable apps on this VM.");

                        McpToolCallResult gate = CheckConfirmation(
                            name,
                            $"Launch {Path.GetFileNameWithoutExtension(exePath)}",
                            $"Executable: {exePath}" + (string.IsNullOrWhiteSpace(url) ? string.Empty : $"\nURL: {url}"),
                            fullAutoEnabled);
                        if (gate != null) return gate;

                        ProcessStartInfo launchPsi = VmContextManager.BuildLaunchAppStartInfo(exePath, url, extraArgs);
                        int pid = 0;
                        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                        {
                            using (Process p = SteamDetach.StartClean(launchPsi))
                            {
                                if (p == null)
                                    return ErrorResult($"Failed to launch '{exePath}'.");
                                pid = p.Id;
                            }
                        }

                        return new McpToolCallResult
                        {
                            Text = MiniJson.Serialize(new Dictionary<string, object>
                            {
                                ["ok"] = true,
                                ["launched"] = exePath,
                                ["arguments"] = launchPsi.Arguments,
                                ["pid"] = pid
                            })
                        };
                    }

                    if (name == "download_file")
                    {
                        string dlUrl = MiniJson.GetString(args, "url");
                        string destPath = MiniJson.GetString(args, "destination_path");
                        McpToolCallResult gate = CheckConfirmation(name, $"Download file to {destPath}", $"URL: {dlUrl}\nDestination: {destPath}", fullAutoEnabled);
                        if (gate != null) return gate;
                        return new McpToolCallResult { Text = await RunDownloadFileAsync(dlUrl, destPath, ct).ConfigureAwait(false) };
                    }

                    if (name == "write_file")
                    {
                        string path = MiniJson.GetString(args, "path");
                        string content = MiniJson.GetString(args, "content");
                        McpToolCallResult gate = CheckConfirmation(name, $"Write file: {path}", $"Path: {path}\nBytes: {(content ?? string.Empty).Length}", fullAutoEnabled);
                        if (gate != null) return gate;
                        return new McpToolCallResult { Text = RunWriteFile(path, content) };
                    }

                    if (name == "run_command")
                    {
                        string cmd = MiniJson.GetString(args, "command");
                        string workDir = MiniJson.GetString(args, "working_dir");
                        McpToolCallResult gate = CheckConfirmation(name, "Run PowerShell command", $"Command: {cmd}\nWorkingDir: {workDir}", fullAutoEnabled);
                        if (gate != null) return gate;
                        return new McpToolCallResult { Text = await RunCommandAsync(cmd, workDir, ct).ConfigureAwait(false) };
                    }
                }

                // Desktop GUI Control tools
                if (IsDesktopControlTool(name))
                {
                    if (!desktopControlEnabled)
                        return ErrorResult("Desktop GUI Control is disabled in GFN Unchained Control Hub -> Local AI.");

                    if (DesktopAutomationEngine.IsEmergencyStopActive)
                        return ErrorResult("Emergency Stop active (Ctrl+Alt+Esc). GUI automation halted and Full Auto disabled.");

                    return await ExecuteDesktopToolAsync(name, args, fullAutoEnabled, ct).ConfigureAwait(false);
                }

                return ErrorResult($"Unknown MCP tool: {toolName}");
            }
            catch (OperationCanceledException ex)
            {
                return ErrorResult(ex.Message);
            }
            catch (Exception ex)
            {
                return ErrorResult($"{name} failed: {ex.Message}");
            }
        }

        private async Task<McpToolCallResult> ExecuteDesktopToolAsync(
            string name,
            Dictionary<string, object> args,
            bool fullAutoEnabled,
            CancellationToken ct)
        {
            switch (name)
            {
                case "list_windows":
                {
                    List<DesktopWindowInfo> wins = DesktopAutomationEngine.ListWindows();
                    return new McpToolCallResult
                    {
                        Text = MiniJson.Serialize(new Dictionary<string, object>
                        {
                            ["count"] = wins.Count,
                            ["windows"] = wins.Select(w => (object)w.ToDictionary()).ToList()
                        })
                    };
                }

                case "focus_window":
                {
                    string hwnd = MiniJson.GetString(args, "hwnd");
                    string title = MiniJson.GetString(args, "title");
                    string proc = MiniJson.GetString(args, "process_name");
                    McpToolCallResult gate = CheckConfirmation(name, $"Focus window ({title}{proc}{hwnd})", $"hwnd={hwnd}, title={title}, process={proc}", fullAutoEnabled);
                    if (gate != null) return gate;

                    DesktopWindowInfo focused = DesktopAutomationEngine.FocusWindow(hwnd, title, proc);
                    return new McpToolCallResult { Text = MiniJson.Serialize(focused.ToDictionary()) };
                }

                case "get_ui_tree":
                {
                    string hwnd = MiniJson.GetString(args, "hwnd");
                    string title = MiniJson.GetString(args, "title");
                    string proc = MiniJson.GetString(args, "process_name");
                    int maxDepth = MiniJson.GetInt(args, "max_depth", 5);
                    int maxElements = MiniJson.GetInt(args, "max_elements", 200);
                    bool forceVision = MiniJson.GetBool(args, "force_vision", false);

                    Dictionary<string, object> tree = await DesktopAutomationEngine.InspectUiTreeWithFallbackAsync(
                        _baseDirectory,
                        hwnd,
                        title,
                        proc,
                        maxDepth,
                        maxElements,
                        enableAutoVisualFallback: true,
                        forceVisionFallback: forceVision,
                        ct).ConfigureAwait(false);

                    return new McpToolCallResult { Text = MiniJson.Serialize(tree) };
                }

                case "click":
                case "double_click":
                case "right_click":
                {
                    int x = MiniJson.GetInt(args, "x", -1);
                    int y = MiniJson.GetInt(args, "y", -1);
                    if (x < -10000 || y < -10000 || !args.ContainsKey("x") || !args.ContainsKey("y"))
                        return ErrorResult("Both integer x and y coordinates are required.");

                    string button = name == "right_click" ? "right" : MiniJson.GetString(args, "button", "left");
                    int clicks = name == "double_click" ? 2 : MiniJson.GetInt(args, "clicks", 1);

                    McpToolCallResult gate = CheckConfirmation(name, $"{name} at ({x}, {y})", $"Coordinates: ({x}, {y})\nButton: {button}\nClicks: {clicks}", fullAutoEnabled);
                    if (gate != null) return gate;

                    DesktopAutomationEngine.Click(x, y, button, clicks);
                    return new McpToolCallResult
                    {
                        Text = MiniJson.Serialize(new Dictionary<string, object>
                        {
                            ["ok"] = true,
                            ["action"] = name,
                            ["x"] = x,
                            ["y"] = y,
                            ["button"] = button,
                            ["clicks"] = clicks
                        })
                    };
                }

                case "scroll":
                {
                    int x = MiniJson.GetInt(args, "x", 0);
                    int y = MiniJson.GetInt(args, "y", 0);
                    int delta = MiniJson.GetInt(args, "delta", -3);
                    bool horizontal = MiniJson.GetBool(args, "horizontal", false);

                    McpToolCallResult gate = CheckConfirmation(name, $"Scroll ({delta}) at ({x}, {y})", $"Coordinates: ({x}, {y})\nDelta: {delta}\nHorizontal: {horizontal}", fullAutoEnabled);
                    if (gate != null) return gate;

                    DesktopAutomationEngine.Scroll(x, y, delta, horizontal);
                    return new McpToolCallResult
                    {
                        Text = MiniJson.Serialize(new Dictionary<string, object>
                        {
                            ["ok"] = true,
                            ["x"] = x,
                            ["y"] = y,
                            ["delta"] = delta,
                            ["horizontal"] = horizontal
                        })
                    };
                }

                case "type_text":
                {
                    string text = MiniJson.GetString(args, "text");
                    bool pressEnter = MiniJson.GetBool(args, "press_enter", false);
                    bool hasCoords = args.ContainsKey("x") && args.ContainsKey("y");
                    int x = MiniJson.GetInt(args, "x", 0);
                    int y = MiniJson.GetInt(args, "y", 0);

                    McpToolCallResult gate = CheckConfirmation(
                        name,
                        "Type text into active window",
                        $"Text: {text}\nPressEnter: {pressEnter}" + (hasCoords ? $"\nClickFirst: ({x}, {y})" : string.Empty),
                        fullAutoEnabled);
                    if (gate != null) return gate;

                    if (hasCoords)
                        DesktopAutomationEngine.Click(x, y, "left", 1);
                    DesktopAutomationEngine.TypeText(text, pressEnter);

                    return new McpToolCallResult
                    {
                        Text = MiniJson.Serialize(new Dictionary<string, object>
                        {
                            ["ok"] = true,
                            ["typedLength"] = (text ?? string.Empty).Length,
                            ["pressEnter"] = pressEnter
                        })
                    };
                }

                case "press_keys":
                {
                    string keys = MiniJson.GetString(args, "keys");
                    McpToolCallResult gate = CheckConfirmation(name, $"Press keys: {keys}", $"Keys: {keys}", fullAutoEnabled);
                    if (gate != null) return gate;

                    DesktopAutomationEngine.PressKeys(keys);
                    return new McpToolCallResult
                    {
                        Text = MiniJson.Serialize(new Dictionary<string, object>
                        {
                            ["ok"] = true,
                            ["keys"] = keys
                        })
                    };
                }

                case "screen_ocr":
                {
                    ScreenBounds region = ResolveOptionalWindowBounds(args);
                    OcrCaptureResult ocr = await DesktopAutomationEngine.RunScreenOcrAsync(_baseDirectory, region, ct).ConfigureAwait(false);
                    return new McpToolCallResult
                    {
                        IsError = !ocr.Available && !string.IsNullOrEmpty(ocr.Error),
                        Text = MiniJson.Serialize(ocr.ToDictionary())
                    };
                }

                case "vision_inspect":
                {
                    ScreenBounds region = ResolveOptionalWindowBounds(args);
                    string prompt = MiniJson.GetString(args, "prompt");
                    VisionInspectResult vision = await DesktopAutomationEngine.RunVisionInspectAsync(_baseDirectory, region, prompt, ct).ConfigureAwait(false);
                    return new McpToolCallResult
                    {
                        IsError = !vision.Available && !string.IsNullOrEmpty(vision.Error),
                        Text = MiniJson.Serialize(vision.ToDictionary())
                    };
                }

                default:
                    return ErrorResult($"Unsupported desktop tool: {name}");
            }
        }

        private static ScreenBounds ResolveOptionalWindowBounds(Dictionary<string, object> args)
        {
            string hwnd = MiniJson.GetString(args, "hwnd");
            string title = MiniJson.GetString(args, "title");
            string proc = MiniJson.GetString(args, "process_name");
            if (!string.IsNullOrWhiteSpace(hwnd) || !string.IsNullOrWhiteSpace(title) || !string.IsNullOrWhiteSpace(proc))
            {
                DesktopWindowInfo win = DesktopAutomationEngine.FindTargetWindow(hwnd, title, proc);
                if (win != null && win.Bounds.Width > 0 && win.Bounds.Height > 0)
                    return win.Bounds;
            }
            return DesktopAutomationEngine.GetVirtualScreenBounds();
        }

        private McpToolCallResult CheckConfirmation(string toolName, string summary, string details, bool fullAutoEnabled)
        {
            ActionConfirmationOutcome outcome = DesktopAutomationEngine.AuthorizeAction(
                _baseDirectory,
                toolName,
                summary,
                details,
                fullAutoEnabled);

            if (outcome == ActionConfirmationOutcome.EmergencyStopped)
                return ErrorResult("Emergency Stop active (Ctrl+Alt+Esc). GUI automation halted and Full Auto disabled.");

            if (outcome == ActionConfirmationOutcome.Denied)
                return ErrorResult($"User denied sensitive action '{toolName}'.");

            return null;
        }

        private static bool IsDesktopControlTool(string name)
        {
            switch (name)
            {
                case "list_windows":
                case "focus_window":
                case "get_ui_tree":
                case "click":
                case "double_click":
                case "right_click":
                case "scroll":
                case "type_text":
                case "press_keys":
                case "screen_ocr":
                case "vision_inspect":
                    return true;
                default:
                    return false;
            }
        }

        // ---------------------------------------------------------------------
        // Web Search & URL Fetch helpers (DuckDuckGo no-API-key + readable HTML)
        // ---------------------------------------------------------------------
        public async Task<string> RunWebSearchAsync(string query, int maxResults, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(query))
                return "Search query is empty.";

            int limit = Math.Max(1, Math.Min(10, maxResults));
            string url = string.Format(CultureInfo.InvariantCulture, _searchEndpointTemplate, Uri.EscapeDataString(query.Trim()));

            string html = string.Empty;
            try
            {
                using (HttpResponseMessage resp = await _webHttp.GetAsync(url, ct).ConfigureAwait(false))
                {
                    if (resp.IsSuccessStatusCode)
                        html = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"MCP web_search request failed: {ex.Message}");
            }

            List<(string Title, string Url, string Snippet)> results = ParseDuckDuckGoHtmlResults(html, limit);
            if (results.Count == 0 && _searchEndpointTemplate.IndexOf("duckduckgo.com", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                try
                {
                    string iaUrl = $"https://api.duckduckgo.com/?q={Uri.EscapeDataString(query.Trim())}&format=json&no_html=1&skip_disambig=1";
                    using (HttpResponseMessage iaResp = await _webHttp.GetAsync(iaUrl, ct).ConfigureAwait(false))
                    {
                        if (iaResp.IsSuccessStatusCode)
                        {
                            string iaJson = await iaResp.Content.ReadAsStringAsync().ConfigureAwait(false);
                            Dictionary<string, object> iaObj = MiniJson.ParseObject(iaJson);
                            string abs = MiniJson.GetString(iaObj, "AbstractText");
                            string absUrl = MiniJson.GetString(iaObj, "AbstractURL");
                            string heading = MiniJson.GetString(iaObj, "Heading");
                            if (!string.IsNullOrWhiteSpace(abs))
                                results.Add((string.IsNullOrWhiteSpace(heading) ? query : heading, absUrl, abs));
                        }
                    }
                }
                catch { }
            }

            if (results.Count == 0)
                return $"No web search results found for \"{query}\".";

            var sb = new StringBuilder();
            sb.AppendLine($"Web search results for \"{query}\":");
            for (int i = 0; i < results.Count; i++)
            {
                sb.AppendLine($"{i + 1}. {results[i].Title}");
                if (!string.IsNullOrWhiteSpace(results[i].Url))
                    sb.AppendLine($"   URL: {results[i].Url}");
                if (!string.IsNullOrWhiteSpace(results[i].Snippet))
                    sb.AppendLine($"   {results[i].Snippet}");
            }
            return sb.ToString().TrimEnd();
        }

        public static List<(string Title, string Url, string Snippet)> ParseDuckDuckGoHtmlResults(string html, int maxResults)
        {
            var results = new List<(string Title, string Url, string Snippet)>();
            if (string.IsNullOrWhiteSpace(html))
                return results;

            MatchCollection linkMatches = Regex.Matches(
                html,
                @"<a[^>]*class=""[^""]*result__a[^""]*""[^>]*href=""([^""]+)""[^>]*>(.*?)</a>",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);

            MatchCollection snippetMatches = Regex.Matches(
                html,
                @"class=""[^""]*result__snippet[^""]*""[^>]*>(.*?)</(?:a|div|span)>",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);

            int count = Math.Min(maxResults, linkMatches.Count);
            for (int i = 0; i < count; i++)
            {
                string rawHref = WebUtility.HtmlDecode(linkMatches[i].Groups[1].Value);
                string resolvedUrl = UnwrapDuckDuckGoUrl(rawHref);
                string title = StripHtmlTags(linkMatches[i].Groups[2].Value);
                string snippet = i < snippetMatches.Count ? StripHtmlTags(snippetMatches[i].Groups[1].Value) : string.Empty;

                if (!string.IsNullOrWhiteSpace(title))
                    results.Add((title, resolvedUrl, snippet));
            }

            return results;
        }

        public static string UnwrapDuckDuckGoUrl(string href)
        {
            if (string.IsNullOrWhiteSpace(href))
                return string.Empty;

            string trimmed = href.Trim();
            if (trimmed.StartsWith("//", StringComparison.Ordinal))
                trimmed = "https:" + trimmed;

            int uddgIdx = trimmed.IndexOf("uddg=", StringComparison.OrdinalIgnoreCase);
            if (uddgIdx >= 0)
            {
                string after = trimmed.Substring(uddgIdx + 5);
                int amp = after.IndexOf('&');
                if (amp >= 0)
                    after = after.Substring(0, amp);
                try { return Uri.UnescapeDataString(after); }
                catch { return after; }
            }

            return trimmed;
        }

        public async Task<string> RunFetchUrlAsync(string url, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new ArgumentException("Valid http:// or https:// URL is required.");
            }

            using (HttpResponseMessage resp = await _webHttp.GetAsync(uri, ct).ConfigureAwait(false))
            {
                string raw = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    throw new HttpRequestException($"HTTP {(int)resp.StatusCode} fetching {uri}");

                string mediaType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
                string extracted = mediaType.IndexOf("html", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   raw.IndexOf("<html", StringComparison.OrdinalIgnoreCase) >= 0
                    ? ExtractReadableTextFromHtml(raw)
                    : raw.Trim();

                if (extracted.Length > 12000)
                    extracted = extracted.Substring(0, 12000) + "\n...[truncated]";

                return $"URL: {uri}\n\n{extracted}";
            }
        }

        public static string ExtractReadableTextFromHtml(string html)
        {
            if (string.IsNullOrWhiteSpace(html))
                return string.Empty;

            string title = string.Empty;
            Match tm = Regex.Match(html, @"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (tm.Success)
                title = StripHtmlTags(tm.Groups[1].Value);

            string cleaned = Regex.Replace(html, @"<(script|style|noscript|svg)[^>]*>.*?</\1>", " ", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            cleaned = Regex.Replace(cleaned, @"</?(p|div|br|li|tr|h[1-6]|article|section|header|footer|pre)[^>]*>", "\n", RegexOptions.IgnoreCase);
            cleaned = StripHtmlTags(cleaned);
            cleaned = Regex.Replace(cleaned, @"[ \t]+", " ");
            cleaned = Regex.Replace(cleaned, @"\n{3,}", "\n\n").Trim();

            return string.IsNullOrWhiteSpace(title) ? cleaned : $"Title: {title}\n\n{cleaned}";
        }

        private static string StripHtmlTags(string html)
        {
            if (string.IsNullOrWhiteSpace(html))
                return string.Empty;
            string noTags = Regex.Replace(html, @"<[^>]+>", " ");
            return Regex.Replace(WebUtility.HtmlDecode(noTags), @"\s+", " ").Trim();
        }

        // ---------------------------------------------------------------------
        // Local PC Tools (files + portable pwsh.exe, never Windows powershell.exe)
        // ---------------------------------------------------------------------
        private async Task<string> RunDownloadFileAsync(string url, string destinationPath, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new ArgumentException("Valid http:// or https:// URL is required.");
            }
            if (string.IsNullOrWhiteSpace(destinationPath))
                throw new ArgumentException("destination_path is required.");

            string expanded = Environment.ExpandEnvironmentVariables(destinationPath.Trim().Trim('"'));
            string parent = Path.GetDirectoryName(expanded);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            await LocalAiManager.DownloadFileWithResumeAsync(
                _webHttp,
                uri.ToString(),
                expanded,
                Path.GetFileName(expanded),
                stageIndex: 1,
                totalStages: 1,
                progress: null,
                ct).ConfigureAwait(false);

            long len = new FileInfo(expanded).Length;
            return MiniJson.Serialize(new Dictionary<string, object>
            {
                ["ok"] = true,
                ["path"] = expanded,
                ["bytes"] = len,
                ["size"] = LocalAiManager.FormatBytes(len)
            });
        }

        private static string RunReadFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("File path is required.");
            string expanded = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
            if (!File.Exists(expanded))
                throw new FileNotFoundException($"File not found: {expanded}");

            string text = File.ReadAllText(expanded, Encoding.UTF8);
            if (text.Length > 16000)
                text = text.Substring(0, 16000) + "\n...[truncated]";
            return text;
        }

        private static string RunWriteFile(string path, string content)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("File path is required.");
            string expanded = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
            string parent = Path.GetDirectoryName(expanded);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            File.WriteAllText(expanded, content ?? string.Empty, new UTF8Encoding(false));
            return $"Wrote {(content ?? string.Empty).Length} characters to {expanded}.";
        }

        private static string RunListDirectory(string path)
        {
            string expanded = string.IsNullOrWhiteSpace(path)
                ? Environment.CurrentDirectory
                : Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));

            if (!Directory.Exists(expanded))
                throw new DirectoryNotFoundException($"Directory not found: {expanded}");

            var dirs = Directory.GetDirectories(expanded).OrderBy(d => d, StringComparer.OrdinalIgnoreCase).Take(100)
                .Select(d => "[DIR] " + Path.GetFileName(d));
            var files = Directory.GetFiles(expanded).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).Take(150)
                .Select(f =>
                {
                    long len = 0;
                    try { len = new FileInfo(f).Length; } catch { }
                    return $"[FILE] {Path.GetFileName(f)} ({LocalAiManager.FormatBytes(len)})";
                });

            return string.Join("\n", dirs.Concat(files));
        }

        public static string FindPortablePwshExe(string baseDirectory)
        {
            if (string.IsNullOrWhiteSpace(baseDirectory))
                return null;

            string[] candidates =
            {
                Path.Combine(baseDirectory, "SilentApps", "Powershell", "pwsh.exe"),
                Path.Combine(baseDirectory, "PortableApps", "Powershell", "pwsh.exe")
            };

            foreach (string c in candidates)
            {
                if (File.Exists(c))
                    return c;
            }

            try
            {
                string silentRoot = Path.Combine(baseDirectory, "SilentApps", "Powershell");
                if (Directory.Exists(silentRoot))
                    return Directory.GetFiles(silentRoot, "pwsh.exe", SearchOption.AllDirectories).FirstOrDefault();
            }
            catch { }

            return null;
        }

        /// <summary>
        /// Builds a ProcessStartInfo using portable PowerShell 7 (pwsh.exe) on GFN — NEVER blocked Windows powershell.exe.
        /// </summary>
        public static ProcessStartInfo BuildShellCommandStartInfo(string baseDirectory, string command, string workingDir = null)
        {
            string workDir = !string.IsNullOrWhiteSpace(workingDir) && Directory.Exists(workingDir)
                ? workingDir
                : (Directory.Exists(baseDirectory) ? baseDirectory : Environment.CurrentDirectory);

            string pwsh = FindPortablePwshExe(baseDirectory);
            if (!string.IsNullOrEmpty(pwsh))
            {
                string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(command ?? string.Empty));
                return new ProcessStartInfo
                {
                    FileName = pwsh,
                    Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}",
                    WorkingDirectory = workDir,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/d /s /c \"" + (command ?? string.Empty).Replace("\"", "\\\"") + "\"",
                    WorkingDirectory = workDir,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
            }

            return new ProcessStartInfo
            {
                FileName = "/bin/sh",
                Arguments = "-c \"" + (command ?? string.Empty).Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"",
                WorkingDirectory = workDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
        }

        private async Task<string> RunCommandAsync(string command, string workingDir, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(command))
                throw new ArgumentException("Command is required.");

            ProcessStartInfo psi = BuildShellCommandStartInfo(_baseDirectory, command, workingDir);
            CancellationToken actionToken = DesktopAutomationEngine.CreateActionToken(ct);

            using (Process proc = SteamDetach.StartClean(psi))
            {
                if (proc == null)
                    throw new InvalidOperationException("Failed to start shell process.");

                Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync();
                Task<string> stderrTask = proc.StandardError.ReadToEndAsync();

                using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(actionToken))
                {
                    timeoutCts.CancelAfter(TimeSpan.FromSeconds(45));
                    while (!proc.HasExited)
                    {
                        if (timeoutCts.IsCancellationRequested || DesktopAutomationEngine.IsEmergencyStopActive)
                        {
                            try { proc.Kill(); } catch { }
                            break;
                        }
                        await Task.Delay(100).ConfigureAwait(false);
                    }
                }

                // Drain stdout/stderr with a short cap after exit so detached GUI children inheriting handles never stall for 45s.
                string stdout = await Task.WhenAny(stdoutTask, Task.Delay(1000)).ConfigureAwait(false) == stdoutTask
                    ? await stdoutTask.ConfigureAwait(false)
                    : string.Empty;
                string stderr = await Task.WhenAny(stderrTask, Task.Delay(1000)).ConfigureAwait(false) == stderrTask
                    ? await stderrTask.ConfigureAwait(false)
                    : string.Empty;
                int exitCode = proc.HasExited ? proc.ExitCode : -1;

                var sb = new StringBuilder();
                sb.AppendLine($"ExitCode: {exitCode}");
                if (!string.IsNullOrWhiteSpace(stdout))
                {
                    sb.AppendLine("STDOUT:");
                    sb.AppendLine(stdout.Length > 10000 ? stdout.Substring(0, 10000) + "\n...[truncated]" : stdout.TrimEnd());
                }
                if (!string.IsNullOrWhiteSpace(stderr))
                {
                    sb.AppendLine("STDERR:");
                    sb.AppendLine(stderr.Length > 4000 ? stderr.Substring(0, 4000) + "\n...[truncated]" : stderr.TrimEnd());
                }
                return sb.ToString().TrimEnd();
            }
        }

        private LocalAiConfig LoadLiveConfig()
        {
            LocalAiConfig cfg = LocalAiManager.LoadConfig(_baseDirectory);
            if (cfg != null)
                return cfg;

            Settings s = Settings.Current ?? new Settings();
            return new LocalAiConfig
            {
                Port = LocalAiManager.ClampPort(s.LocalAiPort),
                McpPort = LocalAiManager.ClampMcpPort(s.LocalAiMcpPort, s.LocalAiPort),
                PcToolsEnabled = s.LocalAiPcToolsEnabled,
                DesktopControlEnabled = s.LocalAiDesktopControlEnabled,
                DesktopControlFullAuto = s.LocalAiDesktopControlFullAuto,
                GpuLayers = LocalAiManager.ClampGpuLayers(s.LocalAiGpuLayers)
            };
        }

        private static Dictionary<string, object> ToolSchema(
            string name,
            string description,
            Dictionary<string, object> properties,
            params string[] required)
        {
            var schema = new Dictionary<string, object>
            {
                ["type"] = "object",
                ["properties"] = properties ?? new Dictionary<string, object>()
            };
            if (required != null && required.Length > 0)
                schema["required"] = required.Cast<object>().ToList();

            return new Dictionary<string, object>
            {
                ["name"] = name,
                ["description"] = description,
                ["inputSchema"] = schema
            };
        }

        private static Dictionary<string, object> Prop(string type, string description) =>
            new Dictionary<string, object>
            {
                ["type"] = type,
                ["description"] = description
            };

        private static McpToolCallResult ErrorResult(string message) =>
            new McpToolCallResult { IsError = true, Text = message ?? "Error" };

        private static async Task<string> ReadBodyAsync(HttpListenerRequest req)
        {
            using (var reader = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8))
            {
                return await reader.ReadToEndAsync().ConfigureAwait(false);
            }
        }

        private static async Task WriteJsonAsync(HttpListenerResponse res, int statusCode, object payload)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(MiniJson.Serialize(payload));
            res.StatusCode = statusCode;
            res.ContentType = "application/json; charset=utf-8";
            res.ContentLength64 = bytes.Length;
            await res.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            res.Close();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            RequestStop();
            try { _listener.Close(); } catch { }
            try { _stopCts.Dispose(); } catch { }
        }
    }
}
