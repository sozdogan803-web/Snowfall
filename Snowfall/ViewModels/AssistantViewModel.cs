using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using Snowfall.Ai;
using Snowfall.Core;

namespace Snowfall.ViewModels;

public sealed class ChatMessage
{
    public string Role { get; init; } = "assistant"; // user | assistant | tool | note | error
    public string Text { get; init; } = "";
    public DateTime Time { get; init; } = DateTime.Now;
    public bool IsUser => Role == "user";
    public bool IsAssistant => Role == "assistant";
    public bool IsTool => Role == "tool";
    public bool IsNote => Role is "note" or "error";
    public bool IsError => Role == "error";
}

public sealed class AssistantViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly Queue<string> _followUps = new();

    public McpServer Mcp { get; }
    public AiTools Tools { get; }
    public AssistantService Service { get; }

    public ObservableCollection<ChatMessage> Messages { get; } = new();

    public static string[] Suggestions { get; } =
    {
        "Optimize my fan curves",
        "Run the Thermal Lab",
        "Calibrate how loud my fans are",
        "Make my PC as quiet as possible for browsing",
        "Set my RGB to show CPU temperature",
    };

    public ICommand SendCommand { get; }
    public ICommand SuggestionCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand NewChatCommand { get; }

    public AssistantViewModel(MainViewModel main)
    {
        _main = main;
        Tools = new AiTools(main);
        Mcp = new McpServer(Tools);
        // Published at startup (not just per chat) so other local Claude Code sessions can drive Snowfall too.
        if (!main.IsDemo) try { Mcp.WriteConfig(System.IO.Path.Combine(AppConfig.Dir, "assistant")); } catch { }
        Service = new AssistantService(Mcp, () => AiTools.SystemPrompt(_main)) { Model = main.Config.AssistantModel };

        var ui = Application.Current.Dispatcher;
        Service.AssistantText += t => ui.BeginInvoke(() => Add("assistant", t));
        Service.ToolUse += (name, args) => ui.BeginInvoke(() => Add("tool", AiTools.Describe(name, args)));
        Service.TurnFinished += (err, msg) => ui.BeginInvoke(() =>
        {
            if (err) Add("error", msg ?? "Something went wrong.");
            else _main.Lighting.ClaudeSignal("done");
            OnPropertyChanged(nameof(ModelLabel));
        });
        Service.BusyChanged += () => ui.BeginInvoke(() =>
        {
            OnPropertyChanged(nameof(Busy));
            CommandManager.InvalidateRequerySuggested();
            if (!Busy) DrainFollowUps();
        });

        main.Labs.Finished += (kind, byAi) =>
        {
            if (!byAi) return;
            var store = main.Labs.Runner.Store;
            var completed = kind == "thermal" ? store.Thermal?.Completed == true : store.Noise?.Completed == true;
            QueueFollowUp(completed
                ? $"[Automatic message from Snowfall] The {kind} lab you started has finished. Fetch the data with get_lab_results and continue with what we planned."
                : $"[Automatic message from Snowfall] The {kind} lab you started stopped before finishing ({main.Labs.Status}). Check get_lab_results for partial data and tell me what happened.");
        };

        SendCommand = new RelayCommand(() => Send(Input), () => !string.IsNullOrWhiteSpace(Input) && !Busy);
        SuggestionCommand = new RelayCommand(p => { if (p is string s && !Busy) Send(s); });
        StopCommand = new RelayCommand(() => Service.Cancel(), () => Busy);
        NewChatCommand = new RelayCommand(() =>
        {
            Service.NewConversation();
            Messages.Clear();
            _followUps.Clear();
            OnPropertyChanged(nameof(IsEmpty));
        });
    }

    private string _input = "";
    public string Input { get => _input; set => Set(ref _input, value); }
    public bool Busy => Service.Busy;
    public bool IsEmpty => Messages.Count == 0;
    public bool ClaudeAvailable => AssistantService.FindClaude() != null;

    public string ModelLabel
    {
        get
        {
            var id = Service.ResolvedModel ?? Service.Model;
            return $"{PrettyModel(id)} · via Claude Code (your Claude login)";
        }
    }

    public static string PrettyModel(string id)
    {
        // claude-sonnet-5-5 → Claude Sonnet 5.5
        var parts = id.Split('-');
        if (parts.Length >= 3 && parts[0] == "claude")
        {
            var family = char.ToUpperInvariant(parts[1][0]) + parts[1][1..];
            var version = string.Join(".", parts.Skip(2).TakeWhile(p => p.All(char.IsDigit) && p.Length <= 2));
            return $"Claude {family} {version}".Trim();
        }
        return id;
    }

    public void SetModel(string model)
    {
        Service.Model = model;
        OnPropertyChanged(nameof(ModelLabel));
    }

    private void Add(string role, string text)
    {
        Messages.Add(new ChatMessage { Role = role, Text = text });
        OnPropertyChanged(nameof(IsEmpty));
    }

    public void Send(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return;
        if (Busy)
        {
            QueueFollowUp(text);
            return;
        }
        Input = "";
        Add("user", text);
        _ = Service.SendAsync(text);
    }

    private void QueueFollowUp(string text)
    {
        _followUps.Enqueue(text);
        DrainFollowUps();
    }

    private void DrainFollowUps()
    {
        if (Busy || _followUps.Count == 0) return;
        var next = _followUps.Dequeue();
        if (next.StartsWith("[Automatic")) Add("note", "Lab finished — Claude is reading the results…");
        else Add("user", next);
        _ = Service.SendAsync(next);
    }

    /// <summary>For --snapshot renders: a short canned conversation.</summary>
    public void SeedDemo()
    {
        Add("user", "My PC is loud when I'm just browsing. Can you make it quieter but keep it safe when gaming?");
        Add("tool", AiTools.Describe("get_status", "{}"));
        Add("tool", AiTools.Describe("get_lab_results", "{}"));
        Add("assistant", "Your Noise Lab ratings say the case fans become audible above about 45% (~780 RPM), while the Thermal Lab shows 60% keeps the 7800X3D at 79 °C under full load.\n\nI'll build two presets: Desk Silent holds every case fan at 30% until 60 °C, and Gaming ramps to 60% by 75 °C and to 100% only near the 89 °C limit.");
        Add("tool", AiTools.Describe("set_fan_curve", "{\"fan_ids\":[\"all-case\"],\"points\":[{\"t\":40,\"p\":25},{\"t\":60,\"p\":30},{\"t\":75,\"p\":55},{\"t\":85,\"p\":100}]}"));
        Add("tool", AiTools.Describe("save_preset", "{\"name\":\"Desk Silent\"}"));
        Add("assistant", "Done — Desk Silent is active and saved. Want me to run a 10-minute Thermal Lab to double-check it under load?");
    }
}
