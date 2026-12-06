using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Snowfall.Ai;

public sealed record ToolDef(string Name, string Description, JsonObject InputSchema);

public interface IToolHost
{
    IReadOnlyList<ToolDef> Tools { get; }
    Task<string> CallAsync(string name, JsonElement args);
}

/// <summary>
/// A minimal MCP server (Streamable HTTP transport, JSON responses only) bound to 127.0.0.1 with a random
/// bearer token. Claude Code connects to it via --mcp-config and drives the app through these tools.
/// </summary>
public sealed class McpServer : IDisposable
{
    private readonly IToolHost _host;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();

    public int Port { get; }
    public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    public string Url => $"http://127.0.0.1:{Port}/mcp";

    public event Action<string>? ToolCalled;

    public McpServer(IToolHost host)
    {
        _host = host;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptLoop();
    }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch (SocketException) { continue; } // one client reset mid-accept; keep serving the rest
            catch { break; }                      // cancelled or disposed: shutting down
            _ = Task.Run(() => Handle(client));
        }
    }

    private async Task Handle(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                while (true)
                {
                    var req = await ReadRequest(stream);
                    if (req == null) return;
                    var (method, path, headers, body) = req.Value;
                    bool keepAlive = !headers.TryGetValue("connection", out var conn) || !conn.Equals("close", StringComparison.OrdinalIgnoreCase);

                    if (!headers.TryGetValue("authorization", out var auth) || auth != "Bearer " + Token)
                    {
                        await Write(stream, 401, null, keepAlive);
                    }
                    else if (!path.StartsWith("/mcp"))
                    {
                        await Write(stream, 404, null, keepAlive);
                    }
                    else if (method == "GET")
                    {
                        await Write(stream, 405, null, keepAlive); // no server-initiated stream
                    }
                    else if (method == "DELETE")
                    {
                        await Write(stream, 200, null, keepAlive);
                    }
                    else if (method == "POST")
                    {
                        var response = await Dispatch(body);
                        if (response == null) await Write(stream, 202, null, keepAlive);
                        else await Write(stream, 200, response, keepAlive);
                    }
                    else await Write(stream, 405, null, keepAlive);

                    if (!keepAlive) return;
                }
            }
            catch { /* client went away */ }
        }
    }

    private static async Task<(string method, string path, Dictionary<string, string> headers, string body)?> ReadRequest(NetworkStream s)
    {
        var buf = new List<byte>(4096);
        var one = new byte[1];
        // Read headers byte-wise up to CRLFCRLF (requests are tiny).
        while (true)
        {
            int r = await s.ReadAsync(one);
            if (r == 0) return null;
            buf.Add(one[0]);
            int n = buf.Count;
            if (n >= 4 && buf[n - 4] == '\r' && buf[n - 3] == '\n' && buf[n - 2] == '\r' && buf[n - 1] == '\n') break;
            if (n > 64 * 1024) return null;
        }
        var head = Encoding.ASCII.GetString(buf.ToArray());
        var lines = head.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var first = lines[0].Split(' ');
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in lines.Skip(1))
        {
            var i = l.IndexOf(':');
            if (i > 0) headers[l[..i].Trim()] = l[(i + 1)..].Trim();
        }
        var len = headers.TryGetValue("content-length", out var cl) && int.TryParse(cl, out var v) ? v : 0;
        // Read before the auth check, so any local process could otherwise make this elevated app allocate gigabytes.
        if (len is < 0 or > 4 * 1024 * 1024) return null;
        var body = new byte[len];
        int read = 0;
        while (read < len)
        {
            int r = await s.ReadAsync(body.AsMemory(read));
            if (r == 0) return null;
            read += r;
        }
        return (first[0], first.Length > 1 ? first[1] : "/", headers, Encoding.UTF8.GetString(body));
    }

    private static async Task Write(NetworkStream s, int code, string? json, bool keepAlive)
    {
        var bodyBytes = json == null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(json);
        var reason = code switch { 200 => "OK", 202 => "Accepted", 401 => "Unauthorized", 404 => "Not Found", _ => "Method Not Allowed" };
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {code} {reason}\r\n");
        if (json != null) sb.Append("Content-Type: application/json\r\n");
        sb.Append($"Content-Length: {bodyBytes.Length}\r\n");
        sb.Append(keepAlive ? "Connection: keep-alive\r\n" : "Connection: close\r\n");
        sb.Append("\r\n");
        await s.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()));
        if (bodyBytes.Length > 0) await s.WriteAsync(bodyBytes);
        await s.FlushAsync();
    }

    private async Task<string?> Dispatch(string body)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(body); }
        catch { return Error(null, -32700, "Parse error"); }

        if (node is JsonArray batch)
        {
            var results = new JsonArray();
            foreach (var item in batch)
            {
                var r = await DispatchOne(item as JsonObject);
                if (r != null) results.Add(JsonNode.Parse(r));
            }
            return results.Count == 0 ? null : results.ToJsonString();
        }
        return await DispatchOne(node as JsonObject);
    }

    private async Task<string?> DispatchOne(JsonObject? msg)
    {
        if (msg == null) return Error(null, -32600, "Invalid request");
        var id = msg["id"]?.DeepClone();
        var method = msg["method"]?.GetValue<string>();
        if (id == null) return null; // notification (e.g. notifications/initialized)

        switch (method)
        {
            case "initialize":
            {
                var requested = msg["params"]?["protocolVersion"]?.GetValue<string>() ?? "2025-06-18";
                return Result(id, new JsonObject
                {
                    ["protocolVersion"] = requested,
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                    ["serverInfo"] = new JsonObject { ["name"] = "snowfall", ["version"] = "1.0.0" },
                    ["instructions"] = "Tools that read and control the Snowfall fan, lighting and lab features on this PC.",
                });
            }
            case "ping":
                return Result(id, new JsonObject());
            case "tools/list":
            {
                var arr = new JsonArray();
                foreach (var t in _host.Tools)
                    arr.Add(new JsonObject
                    {
                        ["name"] = t.Name,
                        ["description"] = t.Description,
                        ["inputSchema"] = t.InputSchema.DeepClone(),
                    });
                return Result(id, new JsonObject { ["tools"] = arr });
            }
            case "tools/call":
            {
                var name = msg["params"]?["name"]?.GetValue<string>() ?? "";
                var argsNode = msg["params"]?["arguments"] ?? new JsonObject();
                using var doc = JsonDocument.Parse(argsNode.ToJsonString());
                string text;
                bool isError = false;
                try
                {
                    ToolCalled?.Invoke(name);
                    text = await _host.CallAsync(name, doc.RootElement.Clone());
                }
                catch (Exception ex)
                {
                    text = "Error: " + ex.Message;
                    isError = true;
                }
                return Result(id, new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
                    ["isError"] = isError,
                });
            }
            default:
                return Error(id, -32601, "Method not found: " + method);
        }
    }

    private static string Result(JsonNode id, JsonObject result) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result }.ToJsonString();

    private static string Error(JsonNode? id, int code, string message) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } }.ToJsonString();

    /// <summary>Writes the --mcp-config file for Claude Code.</summary>
    public string WriteConfig(string dir)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "mcp.json");
        var cfg = new JsonObject
        {
            ["mcpServers"] = new JsonObject
            {
                ["snowfall"] = new JsonObject
                {
                    ["type"] = "http",
                    ["url"] = Url,
                    ["headers"] = new JsonObject { ["Authorization"] = "Bearer " + Token },
                },
            },
        };
        File.WriteAllText(path, cfg.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return path;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
    }
}
