using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// The local port of the settings page and the local API. The installed agent uses the port saved in its settings
/// ("port", 8765 unless changed, #682); <c>--port</c> starts a development agent beside the installed one, with its own
/// instance lock.
/// </summary>
public sealed record AgentEndpoint(int Port = AgentEndpoint.DefaultPort, bool FromArgument = false)
{
    public const int DefaultPort = 8765;

    /// <summary>What <see cref="Valid"/> asks of a port, for the messages that refuse one.</summary>
    public const string Rule = "between 1024 and 65535, and not one browsers refuse to open (such as 6000)";

    /// <summary>
    /// The ports of 1024 and up on the Fetch Standard's bad-port list: browsers open no page there, so the settings page
    /// could not be reached again after a restart on one of them.
    /// </summary>
    internal static readonly IReadOnlySet<int> BlockedByBrowsers = new HashSet<int>
        { 1719, 1720, 1723, 2049, 3659, 4045, 4190, 5060, 5061, 6000, 6566, 6665, 6666, 6667, 6668, 6669, 6679, 6697, 10080 };

    public string SettingsUrl => $"http://127.0.0.1:{Port}/";
    // the installed agent keeps one lock whatever port it saved: a second launch must find it after a port change. A
    // development agent always has a lock of its own, also with --port 8765 beside an installed agent on another port.
    public string MutexName => FromArgument ? $@"Local\PhoneDeck.Agent.{Port}" : @"Local\PhoneDeck.Agent";

    public static bool Valid(int port) => port is >= 1024 and <= 65535 && !BlockedByBrowsers.Contains(port);

    /// <summary><c>--port</c> when given, otherwise the saved port (asked only then: a development agent has no use for it).</summary>
    public static AgentEndpoint FromArgs(string[] args, Func<int>? savedPort = null)
    {
        var positions = args.Select((arg, i) => (arg, i)).Where(x => x.arg == "--port").ToArray();
        if (positions.Length == 0) return new(savedPort?.Invoke() ?? DefaultPort);
        var index = positions[0].i;
        if (positions.Length != 1 || index + 1 >= args.Length || !int.TryParse(args[index + 1], out var port) || !Valid(port))
            throw new ArgumentException("--port requires one integer " + Rule);
        return new(port, FromArgument: true);
    }

    /// <summary>
    /// The port saved in the settings file. 8765 when the file has none, a bad one, or cannot be read; ConfigStore does
    /// the same.
    /// </summary>
    public static int SavedPort(string configPath)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(configPath), ReadOptions);
            return TryReadPort(doc.RootElement, out var port) ? port : DefaultPort;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return DefaultPort; }
    }

    /// <summary>
    /// Why PUT /api/settings refuses the "port" of <paramref name="json"/>, or null. A new port, not one of
    /// <paramref name="ours"/> (the one the agent runs on, the one already saved, and its Wi-Fi and USB listeners': USB
    /// takes another one at the restart, and a Wi-Fi port the save keeps is refused by the caller), must be one the agent
    /// can open at its restart: one another program holds, or the system reserves, is refused while the page can still
    /// say so. Afterwards it could not: the page has no way to tell another program on that port from PhoneBox (other
    /// ports get only page loads from it, see BrowserGuard), and the agent stops with the message of #710.
    /// </summary>
    internal static string? SaveError(string json, IReadOnlyCollection<int> ours, Func<int, string?> problem, Func<int, string?> program)
    {
        int port;
        try
        {
            using var doc = JsonDocument.Parse(json, ReadOptions);
            if (!TryReadPort(doc.RootElement, out port)) return "The local port must be " + Rule;
        }
        catch (JsonException) { return null; } // the save itself reports that
        if (ours.Contains(port)) return null;
        var why = problem(port);
        if (why is not ("in-use" or "reserved")) return null;
        var holder = program(port);
        // access denied with no listener: a range the system keeps for itself (with one: a program holding it exclusively)
        return why == "reserved" && holder is null
            ? $"Port {port} is reserved by the system: choose another local port"
            : $"Port {port} is used by {holder ?? "another program"}: choose another local port";
    }

    /// <summary>
    /// The local port the agent will listen on after the restart that a save of <paramref name="json"/> asks for: the
    /// saved "port" (as <see cref="TryReadPort"/> reads it), or the running one for an agent started with --port, which
    /// keeps it. The Wi-Fi port also opens only at that restart, so it is checked against this one, not the running one.
    /// </summary>
    public int PortAfterRestart(string json)
    {
        if (FromArgument) return Port;
        try
        {
            using var doc = JsonDocument.Parse(json, ReadOptions);
            return TryReadPort(doc.RootElement, out var port) ? port : Port;
        }
        catch (JsonException) { return Port; }
    }

    internal static readonly JsonDocumentOptions ReadOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>
    /// The "port" of a settings object as ConfigStore reads it: a repeated member, in any letter case, last-wins. False
    /// when that last one is not a whole number that is <see cref="Valid"/> (a string, null, 80, 6000); with none, or
    /// for a root that is not an object, the port is 8765.
    /// </summary>
    internal static bool TryReadPort(JsonElement root, out int port)
    {
        port = DefaultPort;
        if (root.ValueKind != JsonValueKind.Object) return true;
        var ok = true;
        foreach (var p in root.EnumerateObject())
        {
            if (!p.Name.Equals("port", StringComparison.OrdinalIgnoreCase)) continue;
            if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out var v) && Valid(v))
            {
                ok = true;
                port = v;
            }
            else
            {
                ok = false;
                port = DefaultPort;
            }
        }
        return ok;
    }
}
