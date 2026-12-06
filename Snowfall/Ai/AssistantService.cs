using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Snowfall.Ai;

/// <summary>
/// Talks to Claude through the locally installed Claude Code CLI (uses the user's existing Claude login,
/// no API key). Each user turn is one `claude -p` run that resumes the same session.
/// </summary>
public sealed class AssistantService : IDisposable
{
    private readonly McpServer _mcp;
    private readonly Func<string> _systemPrompt;
    private Process? _proc;
    private string? _sessionId;

    public string Model { get; set; } = "claude-sonnet-5-5";
    private volatile bool _busy;
    public bool Busy => _busy;
    public string? ResolvedModel { get; private set; }

    public event Action<string>? AssistantText;
    public event Action<string, string>? ToolUse;      // tool name, short argument summary
    public event Action<bool, string?>? TurnFinished;  // isError, message
    public event Action? BusyChanged;

    private static string WorkDir => Path.Combine(Core.AppConfig.Dir, "assistant");

    public AssistantService(McpServer mcp, Func<string> systemPrompt)
    {
        _mcp = mcp;
        _systemPrompt = systemPrompt;
    }

    public static string? FindClaude()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new List<string>
        {
            Path.Combine(home, ".local", "bin", "claude.exe"),
            Path.Combine(home, "AppData", "Roaming", "npm", "claude.cmd"),
        };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            candidates.Add(Path.Combine(dir.Trim(), "claude.exe"));
            candidates.Add(Path.Combine(dir.Trim(), "claude.cmd"));
        }
        return candidates.FirstOrDefault(File.Exists);
    }

    public void NewConversation()
    {
        Cancel();
        _sessionId = null;
    }

    public void Cancel()
    {
        try { _proc?.Kill(entireProcessTree: true); } catch { }
    }

    public async Task SendAsync(string text)
    {
        if (_busy) throw new InvalidOperationException("Claude is still answering.");
        _busy = true;
        BusyChanged?.Invoke();
        try { await RunTurn(text); }
        catch (Exception ex) { TurnFinished?.Invoke(true, ex.Message); }
        finally
        {
            _busy = false;
            BusyChanged?.Invoke();
        }
    }

    private async Task RunTurn(string text)
    {
        var exe = FindClaude();
        if (exe == null)
        {
            TurnFinished?.Invoke(true, "Claude Code CLI not found. Install it from claude.com/claude-code and sign in once by running `claude` in a terminal.");
            return;
        }

        Directory.CreateDirectory(WorkDir);
        var mcpConfig = _mcp.WriteConfig(WorkDir);
        var promptFile = Path.Combine(WorkDir, "system-prompt.md");
        await File.WriteAllTextAsync(promptFile, _systemPrompt());

        var psi = new ProcessStartInfo
        {
            WorkingDirectory = WorkDir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(false),
        };
        var args = new List<string>
        {
            "-p",
            "--model", Model,
            "--output-format", "stream-json",
            "--verbose",
            "--tools", "",                       // no built-in tools: no shell, no file access
            "--mcp-config", mcpConfig,
            "--strict-mcp-config",
            "--allowedTools", "mcp__snowfall",   // pre-approve every Snowfall tool
            "--append-system-prompt-file", promptFile,
            "--setting-sources", "project",      // skip the user's own hooks/plugins; WorkDir has no project settings
        };
        if (_sessionId != null) { args.Add("--resume"); args.Add(_sessionId); }

        if (exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            psi.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(exe);
        }
        else psi.FileName = exe;
        foreach (var a in args) psi.ArgumentList.Add(a);

        // If Snowfall itself was started from a Claude Code terminal, don't let the child think it is nested.
        foreach (var k in new[] { "CLAUDECODE", "CLAUDE_CODE_ENTRYPOINT", "CLAUDE_CODE_SSE_PORT" }) psi.Environment.Remove(k);

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var stderr = new StringBuilder();
        proc.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (stderr) stderr.AppendLine(e.Data); };

        try { proc.Start(); }
        catch (Exception ex)
        {
            TurnFinished?.Invoke(true, "Couldn't start Claude Code: " + ex.Message);
            return;
        }
        _proc = proc;
        proc.BeginErrorReadLine();
        await proc.StandardInput.WriteAsync(text);
        proc.StandardInput.Close();

        bool gotResult = false, isError = false;
        string? errorText = null;
        try
        {
            string? line;
            while ((line = await proc.StandardOutput.ReadLineAsync()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    var type = root.TryGetProperty("type", out var tp) ? tp.GetString() : null;
                    if (root.TryGetProperty("session_id", out var sid) && sid.ValueKind == JsonValueKind.String)
                        _sessionId = sid.GetString();

                    if (type == "system" && root.TryGetProperty("model", out var m))
                        ResolvedModel = m.GetString();
                    else if (type == "assistant" && root.TryGetProperty("message", out var msg) &&
                             msg.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var block in content.EnumerateArray())
                        {
                            var bt = block.GetProperty("type").GetString();
                            if (bt == "text")
                            {
                                var t = block.GetProperty("text").GetString();
                                if (!string.IsNullOrWhiteSpace(t)) AssistantText?.Invoke(t.Trim());
                            }
                            else if (bt == "tool_use")
                            {
                                var name = block.GetProperty("name").GetString() ?? "";
                                var input = block.TryGetProperty("input", out var inp) ? inp.GetRawText() : "";
                                ToolUse?.Invoke(name.Replace("mcp__snowfall__", ""), input.Length > 160 ? input[..160] + "…" : input);
                            }
                        }
                    }
                    else if (type == "result")
                    {
                        gotResult = true;
                        isError = root.TryGetProperty("is_error", out var ie) && ie.GetBoolean();
                        if (isError)
                            errorText = root.TryGetProperty("result", out var r) ? r.GetString() : "Claude reported an error.";
                    }
                }
                catch (Exception) { /* non-JSON noise or an unexpected shape: skip the line, keep draining output */ }
            }
            await proc.WaitForExitAsync();
        }
        finally
        {
            _proc = null;
            try { if (!proc.HasExited) proc.Kill(true); } catch { } // never leave an orphaned claude process
            proc.Dispose();
        }

        if (!gotResult)
        {
            string err;
            lock (stderr) err = stderr.ToString().Trim();
            if (err.Contains("login", StringComparison.OrdinalIgnoreCase) || err.Contains("auth", StringComparison.OrdinalIgnoreCase))
                err += "\nRun `claude` once in a terminal to sign in.";
            TurnFinished?.Invoke(true, string.IsNullOrEmpty(err) ? "Claude stopped without answering." : err);
        }
        else TurnFinished?.Invoke(isError, errorText);
    }

    public void Dispose() => Cancel();
}
