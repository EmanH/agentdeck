using System.Text.Json;

namespace AgentDeck.Core;

/// <summary>
/// Which agents get launch buttons (window and Stream Deck) and in what order, kept in %APPDATA%\AgentDeck\agents.json.
/// Visibility is stored as the disabled list, and any agent missing from the saved order is appended, so an agent added
/// in a later version starts enabled at the end. A disabled agent can still be started by typing its command in a shell,
/// through the control API, or by a workflow already set to it.
/// </summary>
sealed class AgentSettings
{
    public static readonly AgentKind[] DefaultOrder =
        [AgentKind.Claude, AgentKind.Codex, AgentKind.Grok, AgentKind.OpenCode, AgentKind.Antigravity];

    static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AgentDeck", "agents.json");

    readonly object _gate = new();
    AgentKind[] _order = [.. DefaultOrder];
    HashSet<AgentKind> _disabled = [];

    public event Action? Changed;

    public AgentSettings()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                // Older format: just the disabled list.
                _disabled = ParseDisabled(ReadStrings(root));
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("order", out var orderEl) && orderEl.ValueKind == JsonValueKind.Array)
                    _order = ParseOrder(ReadStrings(orderEl));
                if (root.TryGetProperty("disabled", out var disabledEl) && disabledEl.ValueKind == JsonValueKind.Array)
                    _disabled = ParseDisabled(ReadStrings(disabledEl));
            }
        }
        catch (Exception ex) { Log.Error("load agent settings", ex); _order = [.. DefaultOrder]; _disabled = []; }
    }

    public bool Enabled(AgentKind agent) { lock (_gate) return !_disabled.Contains(agent); }

    /// <summary>All launchable agents in the user's preferred order.</summary>
    public AgentKind[] Ordered() { lock (_gate) return [.. _order]; }

    /// <summary>Enabled agents in the user's preferred order (for the Stream Deck launchers).</summary>
    public AgentKind[] EnabledOrdered() { lock (_gate) return [.. _order.Where(a => !_disabled.Contains(a))]; }

    /// <summary>Lower-case names, as the UI uses them.</summary>
    public string[] Order() { lock (_gate) return [.. _order.Select(Name)]; }

    /// <summary>Lower-case names, as the UI uses them.</summary>
    public string[] Disabled() { lock (_gate) return [.. _disabled.Order().Select(Name)]; }

    public void Save(IEnumerable<string> disabled, IEnumerable<string>? order = null)
    {
        var set = ParseDisabled(disabled);
        var nextOrder = order != null ? ParseOrder(order) : null;
        string json;
        lock (_gate)
        {
            _disabled = set;
            if (nextOrder != null) _order = nextOrder;
            json = JsonSerializer.Serialize(new
            {
                order = _order.Select(Name).ToArray(),
                disabled = _disabled.Order().Select(Name).ToArray(),
            });
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, json);
        }
        catch (Exception ex) { Log.Error("save agent settings", ex); }
        Changed?.Invoke();
    }

    static string Name(AgentKind agent) => agent.ToString().ToLowerInvariant();

    static IEnumerable<string> ReadStrings(JsonElement array) =>
        array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString() ?? "");

    static HashSet<AgentKind> ParseDisabled(IEnumerable<string> names)
    {
        var set = new HashSet<AgentKind>();
        foreach (var name in names)
            if (TryParseAgent(name, out var agent)) set.Add(agent);
        return set;
    }

    static AgentKind[] ParseOrder(IEnumerable<string> names)
    {
        var list = new List<AgentKind>(DefaultOrder.Length);
        var seen = new HashSet<AgentKind>();
        foreach (var name in names)
            if (TryParseAgent(name, out var agent) && seen.Add(agent)) list.Add(agent);
        foreach (var agent in DefaultOrder)
            if (seen.Add(agent)) list.Add(agent);
        return [.. list];
    }

    static bool TryParseAgent(string name, out AgentKind agent) =>
        Enum.TryParse(name, ignoreCase: true, out agent) && Enum.IsDefined(agent) && agent != AgentKind.Shell;
}
