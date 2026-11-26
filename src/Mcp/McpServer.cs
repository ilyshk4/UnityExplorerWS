using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace UnityExplorer.Mcp;

/// <summary>
/// In-process MCP server (Streamable HTTP, tools only).
///
/// Started from ExplorerCore.LateInit once the game is running. It binds to 127.0.0.1 only,
/// requires the bearer token from mcp.json, and forwards every tool call to the Unity main thread
/// through <see cref="Update"/> (driven by ExplorerCore.Update).
/// </summary>
internal static class McpServer
{
    public const int DefaultPort = 27183;

    internal const string ConfigFileName = "mcp.json";

    private static HttpListener listener;
    private static Thread listenerThread;
    private static volatile bool running;
    private static string token;
    private static bool unsafeTools;
    private static int maxResultChars = 60000;
    private static int mainThreadId;
    private static string endpointUrl;

    private sealed class WorkItem
    {
        public Func<object> Work;
        public object Result;
        public Exception Error;
        public ManualResetEvent Done;
    }

    private static readonly Queue<WorkItem> pending = new();
    private static readonly object pendingLock = new();

    public static bool UnsafeEnabled => unsafeTools;

    public static int MaxResultChars => maxResultChars;

    public static bool IsRunning => running;

    public static string EndpointUrl => endpointUrl;

    public static string ConfigPath => Path.Combine(ExplorerCore.ExplorerFolder, ConfigFileName);

    #region lifecycle

    public static void Init()
    {
        try
        {
            mainThreadId = Thread.CurrentThread.ManagedThreadId;

            McpConfig config = LoadOrCreateConfig();

            if (!config.Enabled)
            {
                ExplorerCore.Log("[MCP] disabled by mcp.json");
                return;
            }

            token = config.Token;
            unsafeTools = config.Unsafe;
            maxResultChars = Math.Max(4000, config.MaxResultChars);

            Application.logMessageReceived += McpTools.OnUnityLog;

            int port = StartListener(config.Port);
            if (port <= 0)
            {
                ExplorerCore.LogError("[MCP] could not bind a port, server not started");
                return;
            }

            endpointUrl = $"http://127.0.0.1:{port}/mcp";
            running = true;

            listenerThread = new Thread(ListenLoop)
            {
                IsBackground = true,
                Name = "UnityExplorer.MCP"
            };
            listenerThread.Start();

            ExplorerCore.Log($"[MCP] listening on {endpointUrl} (unsafe tools: {unsafeTools})");
            ExplorerCore.Log($"[MCP] token and settings: {ConfigPath}");
        }
        catch (Exception ex)
        {
            ExplorerCore.LogError($"[MCP] failed to start: {ex}");
        }
    }

    public static void Shutdown()
    {
        running = false;

        try
        {
            listener?.Stop();
            listener?.Close();
        }
        catch
        {
            // shutting down
        }

        try
        {
            Application.logMessageReceived -= McpTools.OnUnityLog;
        }
        catch
        {
            // shutting down
        }
    }

    private static int StartListener(int preferredPort)
    {
        for (int offset = 0; offset < 10; offset++)
        {
            int port = preferredPort + offset;
            HttpListener candidate = new();

            try
            {
                candidate.Prefixes.Add($"http://127.0.0.1:{port}/");
                candidate.Start();
                listener = candidate;
                return port;
            }
            catch (Exception ex)
            {
                candidate.Close();

                if (offset == 0)
                    ExplorerCore.LogWarning($"[MCP] port {port} unavailable ({ex.Message}), trying next port...");
            }
        }

        return -1;
    }

    /// <summary>
    /// Drains requests coming from the HTTP thread onto the Unity main thread.
    /// Called every frame from ExplorerCore.Update.
    /// </summary>
    internal static void Update()
    {
        while (true)
        {
            WorkItem item;

            lock (pendingLock)
            {
                if (pending.Count == 0)
                    return;

                item = pending.Dequeue();
            }

            try
            {
                item.Result = item.Work();
            }
            catch (Exception ex)
            {
                item.Error = ex;
            }
            finally
            {
                item.Done?.Set();
            }
        }
    }

    /// <summary>
    /// Queues a log line onto the main thread. UnityExplorer's logging drives UGUI, so the HTTP
    /// thread must never call it directly.
    /// </summary>
    public static void PostLog(string message)
    {
        WorkItem item = new()
        {
            Work = () =>
            {
                ExplorerCore.LogWarning(message);
                return null;
            }
        };

        lock (pendingLock)
            pending.Enqueue(item);
    }

    /// <summary>
    /// Runs work on the Unity main thread and waits for it. The callers are HTTP threads; a call
    /// from the main thread runs inline instead of deadlocking on itself.
    /// </summary>
    public static object OnMainThread(Func<object> work, int timeoutMs = 15000)
    {
        if (Thread.CurrentThread.ManagedThreadId == mainThreadId)
            return work();

        WorkItem item = new()
        {
            Work = work,
            Done = new ManualResetEvent(false)
        };

        lock (pendingLock)
            pending.Enqueue(item);

        if (!item.Done.WaitOne(timeoutMs))
            throw new TimeoutException($"Unity main thread did not respond within {timeoutMs}ms");

        if (item.Error != null)
            throw new Exception(item.Error.Message, item.Error);

        return item.Result;
    }

    #endregion

    #region http

    private static void ListenLoop()
    {
        while (running)
        {
            HttpListenerContext context;

            try
            {
                context = listener.GetContext();
            }
            catch (Exception)
            {
                if (!running)
                    break;

                Thread.Sleep(100);
                continue;
            }

            try
            {
                Handle(context);
            }
            catch (Exception ex)
            {
                try
                {
                    SendJson(context, 500, ErrorResponse(null, -32603, "internal error: " + ex.Message));
                }
                catch
                {
                    // response already sent or connection dead
                }
            }
        }
    }

    private static void Handle(HttpListenerContext context)
    {
        HttpListenerRequest request = context.Request;

        if (request.Url == null ||
            (request.Url.AbsolutePath != "/mcp" && request.Url.AbsolutePath != "/"))
        {
            SendStatus(context, 404);
            return;
        }

        string origin = request.Headers["Origin"];
        if (!string.IsNullOrEmpty(origin) &&
            !origin.StartsWith("http://127.0.0.1", StringComparison.OrdinalIgnoreCase) &&
            !origin.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase) &&
            origin != "null")
        {
            SendJson(context, 403, ErrorResponse(null, -32000, "origin not allowed"));
            return;
        }

        if (!IsAuthorized(request))
        {
            context.Response.AddHeader("WWW-Authenticate", "Bearer");
            SendJson(context, 401, ErrorResponse(null, -32000, "missing or invalid token"));
            return;
        }

        switch (request.HttpMethod)
        {
            case "GET":
            case "DELETE":
                context.Response.AddHeader("Allow", "POST");
                SendStatus(context, 405);
                return;

            case "OPTIONS":
                context.Response.AddHeader("Allow", "POST");
                SendStatus(context, 204);
                return;

            case "POST":
                break;

            default:
                context.Response.AddHeader("Allow", "POST");
                SendStatus(context, 405);
                return;
        }

        string body;
        using (StreamReader reader = new(request.InputStream, Encoding.UTF8))
            body = reader.ReadToEnd();

        if (string.IsNullOrEmpty(body))
        {
            SendStatus(context, 400);
            return;
        }

        JToken parsed;

        try
        {
            parsed = JToken.Parse(body);
        }
        catch (Exception ex)
        {
            SendJson(context, 400, ErrorResponse(null, -32700, "parse error: " + ex.Message));
            return;
        }

        if (parsed is JArray batch)
        {
            JArray responses = new();

            foreach (JToken entry in batch)
            {
                JObject message = entry as JObject;
                if (message == null)
                    continue;

                JObject response = ProcessMessage(message);
                if (response != null)
                    responses.Add(response);
            }

            if (responses.Count == 0)
                SendStatus(context, 202);
            else
                SendJson(context, 200, responses);

            return;
        }

        JObject single = parsed as JObject;

        if (single == null)
        {
            SendJson(context, 400, ErrorResponse(null, -32700, "expected a JSON object or array"));
            return;
        }

        JObject result = ProcessMessage(single);

        if (result == null)
            SendStatus(context, 202);
        else
            SendJson(context, 200, result);
    }

    private static bool IsAuthorized(HttpListenerRequest request)
    {
        if (string.IsNullOrEmpty(token))
            return false;

        string provided = null;
        string header = request.Headers["Authorization"];

        if (!string.IsNullOrEmpty(header) && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            provided = header.Substring(7).Trim();

        if (string.IsNullOrEmpty(provided))
            provided = request.Headers["X-Mcp-Token"];

        return !string.IsNullOrEmpty(provided) && string.Equals(provided, token, StringComparison.Ordinal);
    }

    private static void SendJson(HttpListenerContext context, int status, JToken payload)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(McpJson.Compose(payload));

        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.ContentLength64 = bytes.Length;
        context.Response.OutputStream.Write(bytes, 0, bytes.Length);
        context.Response.Close();
    }

    private static void SendStatus(HttpListenerContext context, int status)
    {
        context.Response.StatusCode = status;
        context.Response.ContentLength64 = 0;
        context.Response.Close();
    }

    #endregion

    #region json-rpc

    private static JObject ProcessMessage(JObject message)
    {
        string method = McpJson.Str(message, "method");

        // Client responses and notifications are not answered.
        if (string.IsNullOrEmpty(method))
            return null;

        JToken id = McpJson.Get(message, "id");
        if (id == null)
            return null;

        JObject parameters = McpJson.Object(McpJson.Get(message, "params"));

        try
        {
            JToken result = Dispatch(method, parameters);

            return new JObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["result"] = result
            };
        }
        catch (McpException ex)
        {
            return ErrorResponse(id, ex.Code, ex.Message);
        }
        catch (Exception ex)
        {
            return ErrorResponse(id, -32603, ex.Message);
        }
    }

    private static JToken Dispatch(string method, JObject parameters)
    {
        switch (method)
        {
            case "initialize":
                return Initialize(parameters);

            case "ping":
                return new JObject();

            case "tools/list":
                return new JObject { ["tools"] = McpTools.Describe() };

            case "tools/call":
                return McpTools.Call(parameters);

            case "logging/setLevel":
                return new JObject();

            default:
                throw new McpException(-32601, "Method not found: " + method);
        }
    }

    private static readonly string[] KnownProtocolVersions =
    {
        "2025-11-25",
        "2025-06-18",
        "2025-03-26",
        "2024-11-05"
    };

    private static JObject Initialize(JObject parameters)
    {
        string requested = McpJson.Str(parameters, "protocolVersion");

        string negotiated = KnownProtocolVersions[1];

        foreach (string known in KnownProtocolVersions)
        {
            if (string.Equals(known, requested, StringComparison.Ordinal))
            {
                negotiated = known;
                break;
            }
        }

        return new JObject
        {
            ["protocolVersion"] = negotiated,
            ["capabilities"] = new JObject
            {
                ["tools"] = new JObject { ["listChanged"] = false }
            },
            ["serverInfo"] = new JObject
            {
                ["name"] = "unityexplorer",
                ["title"] = "UnityExplorer",
                ["version"] = ExplorerCore.VERSION
            }
        };
    }

    private static JObject ErrorResponse(JToken id, int code, string message)
        => new()
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id ?? McpJson.Null,
            ["error"] = new JObject
            {
                ["code"] = code,
                ["message"] = message
            }
        };

    #endregion

    #region config

    private sealed class McpConfig
    {
        public bool Enabled = true;
        public int Port = DefaultPort;
        public string Token = "";
        public bool Unsafe = true;
        public int MaxResultChars = 60000;
    }

    private static McpConfig LoadOrCreateConfig()
    {
        McpConfig config = new();
        string path = ConfigPath;

        if (!File.Exists(path))
        {
            config.Token = NewToken();
            SaveConfig(path, config);
            ExplorerCore.Log($"[MCP] created default config at {path}");
            return config;
        }

        JObject root = JObject.Parse(File.ReadAllText(path));

        if (root != null)
        {
            config.Enabled = McpJson.Bool(root, "enabled", true);
            config.Port = McpJson.Int(root, "port", DefaultPort);
            config.Unsafe = McpJson.Bool(root, "unsafe", true);
            config.MaxResultChars = McpJson.Int(root, "maxResultChars", 60000);
            config.Token = McpJson.Str(root, "token", "");
        }

        if (string.IsNullOrEmpty(config.Token))
        {
            config.Token = NewToken();
            SaveConfig(path, config);
        }

        return config;
    }

    private static void SaveConfig(string path, McpConfig config)
    {
        JObject root = new()
        {
            ["enabled"] = config.Enabled,
            ["port"] = config.Port,
            ["token"] = config.Token,
            ["unsafe"] = config.Unsafe,
            ["maxResultChars"] = config.MaxResultChars,
            ["notes"] = "UnityExplorer MCP server. endpoint: http://127.0.0.1:<port>/mcp, auth: Authorization: Bearer <token>. " +
                        "Set unsafe=false to disable eval_csharp and the state-changing tools (set_member, call_method, set_active). " +
                        "Restart the game after editing."
        };

        File.WriteAllText(path, root.ToString(Formatting.Indented));
    }

    private static string NewToken()
    {
        byte[] bytes = new byte[32];
        RandomNumberGenerator rng = RandomNumberGenerator.Create();

        try
        {
            rng.GetBytes(bytes);
        }
        finally
        {
            // net35's RandomNumberGenerator is not IDisposable (it is from .NET 4.0 on)
            IDisposable disposable = rng as IDisposable;
            if (disposable != null)
                disposable.Dispose();
        }

        StringBuilder sb = new(64);
        foreach (byte b in bytes)
            sb.Append(b.ToString("x2"));

        return sb.ToString();
    }

    #endregion
}

internal sealed class McpException : Exception
{
    public int Code { get; }

    public McpException(int code, string message) : base(message)
    {
        Code = code;
    }
}
