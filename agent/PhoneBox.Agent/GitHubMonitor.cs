using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

internal sealed class GhProcessException(string output, string message) : Exception(message)
{
    public string Output { get; } = output;
}

public sealed record GhPr(string Repo, int Number, string Title, string? Author, bool Draft, string? Review, string? Ci, long Updated);

/// <summary>An unread GitHub notification: what it is about (PullRequest, Issue, Release, ...), why it came and when.</summary>
public sealed record GhNote(string Repo, string Title, string Type, string? Reason, int Number, long Updated);

public sealed record GhToReview(int Me, int Team, bool Available);

public sealed record GhNeedsMe(int? ChangesRequested, int UnansweredThreads);

/// <summary>Review-inbox counters. A null counter means "unavailable" (its data was missing or errored), never 0.</summary>
public sealed record GhCounters
{
    public GhToReview ToReview { get; init; } = new GhToReview(0, 0, true);
    public int? MyPrs { get; init; }
    public GhNeedsMe NeedsMe { get; init; } = new GhNeedsMe(0, 0);
    public int? CiFailed { get; init; }
    public int? Mentions { get; init; }
}

public sealed record GhSnapshot(string? User, int Notifications, IReadOnlyList<GhPr> ReviewRequests, IReadOnlyList<GhPr> MyPrs,
    long? UpdatedAt, string? Error)
{
    /// <summary>
    /// The newest unread notifications themselves (the bell shows how many there are). Empty unless a GitHub widget on an
    /// enabled page has "List the unread notifications" on (off by default): the titles can come from private repositories.
    /// </summary>
    public IReadOnlyList<GhNote> NotificationItems { get; init; } = [];

    /// <summary>Counter values for the GitHub widget. Null when no counter option is enabled — and not serialized at all then, so an all-off payload is exactly today's.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GhCounters? Counters { get; init; }
}

/// <summary>Collects a pull request and notification summary through the GitHub CLI (gh) every 3 minutes.</summary>
public sealed class GitHubMonitor(ILogger<GitHubMonitor> log, ConfigStore? config = null) : BackgroundService
{
    private const string Query = """
        query {
          viewer {
            login
            pullRequests(states: OPEN, first: 8, orderBy: {field: UPDATED_AT, direction: DESC}) {
              nodes {
                number title isDraft reviewDecision updatedAt
                repository { nameWithOwner }
                commits(last: 1) { nodes { commit { statusCheckRollup { state } } } }
              }
            }
          }
          search(query: "is:pr is:open archived:false review-requested:@me", type: ISSUE, first: 8) {
            nodes {
              ... on PullRequest { number title isDraft updatedAt author { login } repository { nameWithOwner } }
            }
          }
        }
        """;

    private volatile GhSnapshot? _snap;
    // Teams of the current gh viewer, discovered by the previous poll and reused to build the next team search
    // (the search qualifiers must be known before the query is sent). Instance-bound: they belong to one agent run.
    private volatile IReadOnlyList<string> _teams = [];
    private string? _lastViewerLogin;
    private bool _teamsKnown;
    /// <summary>Injectable gh runner for tests; defaults to the real gh process.</summary>
    internal Func<string[], CancellationToken, Task<string>>? GhRunner { get; set; }

    /// <summary>The last summary; without the notification titles while no widget asks for them, and without counters when no widget asks for them.</summary>
    public GhSnapshot? Snapshot()
    {
        var s = _snap;
        if (s == null) return null;
        if (s.NotificationItems.Count > 0 && !NotesWanted)
            s = s with { NotificationItems = [] };
        if (s.Counters != null && !CountersWanted)
            s = s with { Counters = null };
        return s;
    }

    /// <summary>Whether a GitHub widget on an enabled page lists the unread notifications (its "notifications" option).</summary>
    internal bool NotesWanted => NotesWantedBy(config?.Get());

    internal static bool NotesWantedBy(AgentConfig? c) =>
        c?.Widgets(enabledPagesOnly: true).Any(w => w.Type == "github" && w.Bool("notifications") == true) == true;

    /// <summary>Whether a GitHub widget on an enabled page wants any counter.</summary>
    public bool CountersWanted => CountersWantedBy(config?.Get());

    internal static bool CountersWantedBy(AgentConfig? c) =>
        c?.Widgets(enabledPagesOnly: true).Any(w => w.Type == "github" &&
            (w.Bool("countToReview") == true || w.Bool("countMyPrs") == true ||
             w.Bool("countNeedsMe") == true || w.Bool("countCiFailed") == true ||
             w.Bool("countMentions") == true)) == true;

    // desativado no PhoneDeck: o monitor não consulta o GitHub pelo gh
    private static readonly bool MonitorDisabled = true;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (MonitorDisabled) return; // desativado no PhoneDeck
        await Task.Delay(3000, ct);
        while (!ct.IsCancellationRequested)
        {
            try { _snap = await Fetch(NotesWanted, CountersWanted, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                log.LogDebug("github: {Msg}", ex.Message);
                _snap = (_snap ?? new GhSnapshot(null, 0, [], [], null, null)) with { Error = ex.Message };
            }
            await Wake.Delay(TimeSpan.FromMinutes(3), ct);
        }
    }

    internal async Task<GhSnapshot> Fetch(bool withNotes, bool withCounters, CancellationToken ct)
    {
        var allValidTeams = _teams.Where(t => ValidTeamSlugRegex.IsMatch(t)).ToList();
        // GitHub search allows at most 5 OR operators (6 qualifiers): beyond that the team count would silently
        // leave teams out, so it is reported unavailable instead of partial.
        var teamsCapped = allValidTeams.Count > 6;
        var loginKnown = _lastViewerLogin != null; // the query carries userLogins only when the login is known
        var query = withCounters ? BuildQuery(allValidTeams, _lastViewerLogin) : Query;
        string graphqlResponse;
        bool usedFallback = false;

        try
        {
            graphqlResponse = await (GhRunner ?? Gh)(["api", "graphql", "-f", "query=" + query], ct);
        }
        catch (GhProcessException ghex) when (withCounters)
        {
            // gh api graphql exits 1 on partial GraphQL errors but prints the full response (data+errors) on stdout.
            // Try to use it if it has a usable "data" property.
            if (TryParseJsonWithData(ghex.Output, out var errorDoc, out var errorRoot))
            {
                using (errorDoc)
                {
                    var errorData = errorRoot.GetProperty("data");
                    var errorViewer = errorData.GetProperty("viewer");
                    CacheTeams(errorData, Str(errorViewer, "login"), loginKnown);
                    var errorHasTeamsError = HasTeamsError(errorRoot);
                    return await BuildSnapshot(errorData, errorViewer, errorRoot, withNotes, withCounters, errorHasTeamsError, _teamsKnown, teamsCapped, GhRunner ?? Gh, ct);
                }
            }
            // No usable JSON body from the failed GraphQL call, fall back to base query
            log.LogWarning("github counters: extended query failed ({Err}); falling back to the base query for this poll", ghex.Message);
            usedFallback = true;
            graphqlResponse = await (GhRunner ?? Gh)(["api", "graphql", "-f", "query=" + Query], ct);
        }
        catch (GhProcessException) when (!withCounters)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // a stop is not a failure: never fall back on cancellation
        }
        catch (Exception ex) when (withCounters)
        {
            log.LogWarning("github counters: extended query failed ({Err}); falling back to the base query for this poll", ex.Message);
            usedFallback = true;
            graphqlResponse = await (GhRunner ?? Gh)(["api", "graphql", "-f", "query=" + Query], ct);
        }

        using var gqlDoc = JsonDocument.Parse(graphqlResponse);
        var root = gqlDoc.RootElement;
        var data = root.GetProperty("data");
        var viewer = data.GetProperty("viewer");

        if (withCounters && !usedFallback)
            CacheTeams(data, Str(viewer, "login"), loginKnown);

        var hasTeamsError = withCounters && !usedFallback && HasTeamsError(root);

        return await BuildSnapshot(data, viewer, root, withNotes, withCounters && !usedFallback, hasTeamsError, _teamsKnown, teamsCapped, GhRunner ?? Gh, ct);
    }

    /// <summary>
    /// Cache the viewer's teams, bound to the gh identity. Only teams fetched WITH the userLogins filter are cached:
    /// on the first poll the login is not known yet, so that unfiltered result is discarded and the login is learned
    /// from the response for the next poll. An empty team list is a known answer (zero teams), not "unknown".
    /// </summary>
    internal void CacheTeams(JsonElement data, string? viewerLogin, bool loginKnown)
    {
        if (viewerLogin != null && viewerLogin != _lastViewerLogin)
        {
            // the active gh account changed: the cached slugs belong to the previous identity
            _lastViewerLogin = viewerLogin;
            _teams = [];
            _teamsKnown = false;
            return;
        }
        var newTeams = ParseTeams(data);
        if (newTeams != null && loginKnown)
        {
            _teams = newTeams;
            _teamsKnown = true;
        }
    }

    internal static bool TryParseJsonWithData(string json, out JsonDocument doc, out JsonElement root)
    {
        doc = null!;
        root = default;
        try
        {
            doc = JsonDocument.Parse(json);
            root = doc.RootElement;
            // Only a real payload counts: on a total GraphQL failure gh exits 1 with {"data": null, "errors": […]},
            // which must take the fallback path, not crash GetProperty("viewer") below.
            return root.TryGetProperty("data", out var d)
                && d.ValueKind == JsonValueKind.Object
                && d.TryGetProperty("viewer", out var v)
                && v.ValueKind == JsonValueKind.Object;
        }
        catch
        {
            doc?.Dispose();
            return false;
        }
    }

    private static async Task<GhSnapshot> BuildSnapshot(JsonElement data, JsonElement viewer, JsonElement root, bool withNotes, bool withCounters, bool hasTeamsError, bool teamsKnown, bool teamsCapped, Func<string[], CancellationToken, Task<string>> gh, CancellationToken ct)
    {
        var mine = viewer.GetProperty("pullRequests").GetProperty("nodes").EnumerateArray().Select(n =>
        {
            string? ci = null;
            var commits = n.GetProperty("commits").GetProperty("nodes");
            if (commits.GetArrayLength() > 0 && commits[0].GetProperty("commit").GetProperty("statusCheckRollup") is { ValueKind: JsonValueKind.Object } r)
                ci = r.GetProperty("state").GetString();
            return Pr(n, null, ci, Str(n, "reviewDecision"));
        }).ToList();

        var reviews = data.GetProperty("search").GetProperty("nodes").EnumerateArray()
            .Where(n => n.TryGetProperty("number", out _))
            .Select(n => Pr(n, n.TryGetProperty("author", out var a) && a.ValueKind == JsonValueKind.Object ? Str(a, "login") : null, null, null))
            .ToList();

        var notifications = 0;
        IReadOnlyList<GhNote> notes = [];
        int? mentions = null; // null = the notifications read failed: unavailable, never a fake 0
        try
        {
            using var nd = JsonDocument.Parse(await gh(["api", "notifications?per_page=50"], ct));
            var notifs = nd.RootElement;
            notifications = notifs.GetArrayLength();
            if (withNotes) notes = ParseNotifications(notifs, 12);
            if (withCounters) mentions = CountMentions(notifs);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }

        GhCounters? counters = null;
        if (withCounters)
        {
            var parsedCounters = ParseCounters(data, root, hasTeamsError, teamsKnown, teamsCapped);
            if (parsedCounters != null)
                parsedCounters = parsedCounters with { Mentions = mentions };
            counters = parsedCounters;
        }

        return new GhSnapshot(Str(viewer, "login"), notifications, reviews, mine, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), null)
            { NotificationItems = notes, Counters = counters };
    }

    /// <summary>The REST notifications list (newest first) as widget rows; the number comes from the subject's API url.</summary>
    internal static List<GhNote> ParseNotifications(JsonElement list, int max)
    {
        var notes = new List<GhNote>();
        if (list.ValueKind != JsonValueKind.Array) return notes;
        foreach (var n in list.EnumerateArray())
        {
            if (notes.Count >= max) break;
            if (!n.TryGetProperty("subject", out var s) || s.ValueKind != JsonValueKind.Object) continue;
            var repo = n.TryGetProperty("repository", out var r) && r.ValueKind == JsonValueKind.Object ? Str(r, "full_name") ?? "" : "";
            var url = Str(s, "url") ?? "";
            var tail = url[(url.LastIndexOf('/') + 1)..];
            var number = (Str(s, "type") is "PullRequest" or "Issue") && int.TryParse(tail, out var num) ? num : 0;
            notes.Add(new GhNote(repo, Str(s, "title") ?? "", Str(s, "type") ?? "", Str(n, "reason"), number,
                DateTimeOffset.TryParse(Str(n, "updated_at"), out var u) ? u.ToUnixTimeMilliseconds() : 0));
        }
        return notes;
    }

    private static GhPr Pr(JsonElement n, string? author, string? ci, string? review) => new(
        n.GetProperty("repository").GetProperty("nameWithOwner").GetString() ?? "",
        n.GetProperty("number").GetInt32(),
        Str(n, "title") ?? "",
        author,
        n.TryGetProperty("isDraft", out var d) && d.ValueKind == JsonValueKind.True,
        review, ci,
        DateTimeOffset.TryParse(Str(n, "updatedAt"), out var u) ? u.ToUnixTimeMilliseconds() : 0);

    internal static string BuildQuery(IReadOnlyList<string> teams, string? viewerLogin = null)
    {
        var sb = new StringBuilder();
        // Only the viewer's own teams count (teams of the org the viewer is not a member of are irrelevant
        // for team-review-requested). The login is a GitHub login; validate it before putting it in the query.
        var loginFilter = viewerLogin != null && Regex.IsMatch(viewerLogin, @"^[A-Za-z0-9-]+$")
            ? $", userLogins: [\"{viewerLogin}\"]"
            : "";
        sb.Append("""
            query {
              viewer {
                login
                pullRequests(states: OPEN, first: 8, orderBy: {field: UPDATED_AT, direction: DESC}) {
                  nodes {
                    number title isDraft reviewDecision updatedAt
                    repository { nameWithOwner }
                    commits(last: 1) { nodes { commit { statusCheckRollup { state } } } }
                    reviewThreads(first: 10) { nodes { isResolved comments(last: 1) { nodes { viewerDidAuthor } } } }
                  }
                }
                organizations(first: 100) { nodes { login teams(first: 100PLACEHOLDER) { nodes { slug } } } }
              }
            """.Replace("PLACEHOLDER", loginFilter));

        // GitHub search query allows at most 5 OR operators (6 qualifiers max)
        var validTeams = teams.Where(t => ValidTeamSlugRegex.IsMatch(t)).Take(6).ToList();
        if (validTeams.Count > 0)
        {
            var teamQualifiers = "team-review-requested:" + string.Join(" OR team-review-requested:", validTeams);
            sb.Append("  toReviewTeam: search(query: \"is:pr is:open archived:false " + teamQualifiers + "\", type: ISSUE) { issueCount }\n");
        }

        sb.Append("""
              toReviewMe: search(query: "is:pr is:open archived:false user-review-requested:@me", type: ISSUE) { issueCount }
              myPrsCount: search(query: "is:pr is:open author:@me", type: ISSUE) { issueCount }
              needsMeChanges: search(query: "is:pr is:open author:@me review:changes-requested", type: ISSUE) { issueCount }
              ciFailed: search(query: "is:pr is:open author:@me status:failure", type: ISSUE) { issueCount }
              search(query: "is:pr is:open archived:false review-requested:@me", type: ISSUE, first: 8) {
                nodes {
                  ... on PullRequest { number title isDraft updatedAt author { login } repository { nameWithOwner } }
                }
              }
            }
            """);

        return sb.ToString();
    }

    internal static IReadOnlyList<string>? ParseTeams(JsonElement root)
    {
        // Accepts either the GraphQL `data` element (viewer.organizations) or the viewer element itself (organizations).
        if (root.TryGetProperty("viewer", out var viewerEl) && viewerEl.ValueKind == JsonValueKind.Object)
            root = viewerEl;
        if (!root.TryGetProperty("organizations", out var orgs))
            return null;
        if (orgs.ValueKind != JsonValueKind.Object || !orgs.TryGetProperty("nodes", out var orgNodes))
            return [];

        var result = new List<string>();
        foreach (var org in orgNodes.EnumerateArray())
        {
            if (org.ValueKind != JsonValueKind.Object) continue;
            var login = org.GetProperty("login").GetString();
            if (login == null) continue;
            if (!org.TryGetProperty("teams", out var teams) || teams.ValueKind != JsonValueKind.Object)
                continue;
            if (!teams.TryGetProperty("nodes", out var teamNodes) || teamNodes.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var team in teamNodes.EnumerateArray())
            {
                if (team.ValueKind != JsonValueKind.Object) continue;
                var slug = team.GetProperty("slug").GetString();
                if (slug != null && ValidTeamSlugRegex.IsMatch(login + "/" + slug))
                    result.Add(login + "/" + slug);
            }
        }
        return result.Count > 0 ? result : [];
    }

    /// <summary>Top-level aliases whose search failed in this response (first string element of each error path).</summary>
    internal static HashSet<string> ErroredAliases(JsonElement root)
    {
        var set = new HashSet<string>();
        if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
        {
            foreach (var err in errors.EnumerateArray())
            {
                if (err.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in path.EnumerateArray())
                    {
                        if (p.ValueKind == JsonValueKind.String) { set.Add(p.GetString()!); break; }
                    }
                }
            }
        }
        return set;
    }

    internal static GhCounters? ParseCounters(JsonElement data, JsonElement root, bool hasTeamsError, bool teamsKnown = true, bool teamsCapped = false)
    {
        // A missing or errored alias means "unavailable" (null), never 0.
        var errored = ErroredAliases(root);
        int? Count(string alias) =>
            !errored.Contains(alias)
            && data.TryGetProperty(alias, out var el)
            && el.ValueKind == JsonValueKind.Object
            && el.TryGetProperty("issueCount", out var c)
            && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : null;

        var toReviewMe = Count("toReviewMe");
        var toReviewTeam = Count("toReviewTeam");
        var myPrs = Count("myPrsCount");
        var needsMeChanges = Count("needsMeChanges");
        var ciFailed = Count("ciFailed");
        // To review is available only when its "me" count parsed and the team side is known and not capped
        // (a missing read:org scope, an empty team cache on the first poll, or >6 teams all mean unavailable).
        var available = !hasTeamsError && teamsKnown && !teamsCapped && toReviewMe != null;

        var unansweredThreads = 0;
        if (data.TryGetProperty("viewer", out var viewer) && viewer.TryGetProperty("pullRequests", out var prs) && prs.TryGetProperty("nodes", out var prNodes))
        {
            foreach (var pr in prNodes.EnumerateArray())
            {
                if (pr.ValueKind != JsonValueKind.Object) continue;
                var reviewDecision = Str(pr, "reviewDecision");
                if (reviewDecision == "CHANGES_REQUESTED") continue;

                if (pr.TryGetProperty("reviewThreads", out var threads) && threads.TryGetProperty("nodes", out var threadNodes))
                {
                    bool hasUnanswered = false;
                    foreach (var thread in threadNodes.EnumerateArray())
                    {
                        if (thread.ValueKind != JsonValueKind.Object) continue;
                        var isResolved = thread.TryGetProperty("isResolved", out var ir) && ir.ValueKind == JsonValueKind.True;
                        if (isResolved) continue;
                        if (thread.TryGetProperty("comments", out var comments) && comments.TryGetProperty("nodes", out var commentNodes) && commentNodes.GetArrayLength() > 0)
                        {
                            var lastComment = commentNodes[0];
                            var viewerDidAuthor = lastComment.TryGetProperty("viewerDidAuthor", out var vda) && vda.ValueKind == JsonValueKind.True;
                            if (!viewerDidAuthor)
                            {
                                hasUnanswered = true;
                                break;
                            }
                        }
                    }
                    if (hasUnanswered) unansweredThreads++;
                }
            }
        }

        return new GhCounters
        {
            ToReview = new GhToReview(toReviewMe ?? 0, available ? toReviewTeam ?? 0 : 0, available),
            MyPrs = myPrs,
            NeedsMe = new GhNeedsMe(needsMeChanges, unansweredThreads),
            CiFailed = ciFailed,
            Mentions = null // set by BuildSnapshot from the notifications call; null when that read failed
        };
    }

    internal static int CountMentions(JsonElement list)
    {
        if (list.ValueKind != JsonValueKind.Array) return 0;
        var count = 0;
        foreach (var n in list.EnumerateArray())
        {
            var reason = Str(n, "reason");
            if (reason == "mention" || reason == "team_mention")
                count++;
        }
        return count;
    }

    internal static Task<string> Gh(string[] args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("gh");
        foreach (var a in args) psi.ArgumentList.Add(a);
        return RunGh(psi, ct);
    }

    // gh writes UTF-8 whatever the console's code page. Left unset, the Windows agent decodes it with a legacy code page,
    // so "relatório" in a pull request title showed as "relatÃ³rio" (#1203). Only gh is pinned here: other tools run
    // through ToolProcess, such as netstat, can write the system code page.
    private static readonly UTF8Encoding GhEncoding = new(encoderShouldEmitUTF8Identifier: false);

    internal static async Task<string> RunGh(ProcessStartInfo psi, CancellationToken ct)
    {
        psi.StandardOutputEncoding ??= GhEncoding;
        psi.StandardErrorEncoding ??= GhEncoding;
        var result = await ToolProcess.RunAsync(psi, TimeSpan.FromSeconds(20), ct);
        if (result.ExitCode != 0) throw new GhProcessException(result.Output, "gh: " + result.Error.Trim().Split('\n')[0]);
        return result.Output;
    }

    private static string? Str(JsonElement e, string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    internal static bool HasTeamsError(JsonElement root)
    {
        if (!root.TryGetProperty("errors", out var errors)) return false;
        foreach (var err in errors.EnumerateArray())
        {
            if (err.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.Array)
            {
                // A path can hold numeric list indexes (["viewer","organizations","nodes",0,"teams"]): compare only the string elements.
                var pathList = path.EnumerateArray()
                    .Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() : null)
                    .ToList();
                if (pathList.Contains("viewer") && (pathList.Contains("organizations") || pathList.Contains("teams")))
                    return true;
            }
        }
        return false;
    }

    private static readonly Regex ValidTeamSlugRegex = new Regex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$");
}
