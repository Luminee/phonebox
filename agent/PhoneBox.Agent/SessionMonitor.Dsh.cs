using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// DeepSeek Harness (DSH) sessions, read read-only from its per-session projection cache. The session log itself is
/// a zstd-compressed JSONL stream; this cache is the cheap listing source, so PhoneBox never opens the log. The cache
/// is a DSH-internal checkpoint (not a published contract): a missing or unrecognised field is left out, not guessed.
/// </summary>
public sealed partial class SessionMonitor
{
    private const int DshMaxSessions = 50;
    private static readonly TimeSpan DshWindow = TimeSpan.FromHours(24);

    /// <summary>The DSH home: $DSH_HOME, else ~/.dsh.</summary>
    internal static string DshHome()
    {
        var env = Environment.GetEnvironmentVariable("DSH_HOME");
        if (!string.IsNullOrWhiteSpace(env)) return Path.GetFullPath(env.Trim());
        return Path.Combine(Home, ".dsh");
    }

    internal static string DshProjectionDirectory(string? home = null) =>
        Path.Combine(home ?? DshHome(), "storages", "session_projcache", "sessions");

    /// <summary>
    /// Recent DSH sessions from the projection cache. Only the session list data needed by the phone leaves this method:
    /// the title is selected only while Settings › General › "Show DSH session titles on the phone" is on.
    /// </summary>
    internal IEnumerable<AgentSession> ReadDsh(string? home = null, long? nowMs = null, bool titles = false)
    {
        var now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var cutoff = now - (long)DshWindow.TotalMilliseconds;
        var archived = DshArchived(home);
        var dir = DshProjectionDirectory(home);
        if (!Directory.Exists(dir)) return [];
        List<string> files;
        try { files = Directory.EnumerateFiles(dir, "*.json").ToList(); }
        catch (Exception) { return []; }

        var rows = new List<AgentSession>();
        foreach (var file in files)
        {
            try
            {
                var id = Path.GetFileNameWithoutExtension(file);
                if (archived.Contains(id)) continue;
                var mtime = new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero).ToUnixTimeMilliseconds();
                if (mtime < cutoff) continue;
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("record", out var record)
                    || record.ValueKind != JsonValueKind.Object
                    || !record.TryGetProperty("rows", out var table)
                    || table.ValueKind != JsonValueKind.Object) continue;
                record.TryGetProperty("identity", out var identity);
                if (identity.ValueKind != JsonValueKind.Object) identity = default;
                var meta = DshVal(table, "sessionListMetadata");
                if (meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty("blank", out var blank) && blank.ValueKind == JsonValueKind.True) continue;

                var project = DshProject(DshString(identity, "cwd"));
                var stats = DshVal(table, "sessionStats");
                var busy = false;
                long? turnStartedAt = null;
                if (stats.ValueKind == JsonValueKind.Object)
                {
                    if (stats.TryGetProperty("openStep", out var open) && open.ValueKind == JsonValueKind.Object)
                    {
                        busy = true;
                        turnStartedAt = DshLong(open, "startTime");
                    }
                    else if (stats.TryGetProperty("pendingCalls", out var pending) && pending.ValueKind == JsonValueKind.Object
                        && pending.EnumerateObject().Any()) busy = true;
                }
                var waiting = false;
                var questions = DshVal(table, "userQuestions");
                if (questions.ValueKind == JsonValueKind.Object
                    && questions.TryGetProperty("questions", out var qs) && qs.ValueKind == JsonValueKind.Object
                    && qs.TryGetProperty("active", out var active) && active.ValueKind == JsonValueKind.Array
                    && active.GetArrayLength() > 0) waiting = true;
                var status = waiting ? "waiting" : busy ? "busy" : "idle";

                long? input = null, output = null, cached = null, cacheWrite = null;
                var usage = DshVal(table, "tokenUsage");
                if (usage.ValueKind == JsonValueKind.Object && usage.TryGetProperty("totals", out var totals) && totals.ValueKind == JsonValueKind.Object)
                {
                    input = DshLong(totals, "uncachedInputTokens");
                    output = DshLong(totals, "outputTokens");
                    cached = DshLong(totals, "cacheReadTokens");
                    cacheWrite = DshLong(totals, "cacheWriteTokens");
                }
                long? total = input is null && output is null && cached is null && cacheWrite is null
                    ? null : (input ?? 0) + (output ?? 0) + (cached ?? 0) + (cacheWrite ?? 0);

                var lastUsed = DshNested(DshVal(table, "modelSelection"), "lastUsed");
                var pressure = DshVal(table, "contextPressure");
                string? title = null;
                if (titles)
                {
                    var t = DshVal(table, "title");
                    if (t.ValueKind == JsonValueKind.String) title = t.GetString();
                    if (string.IsNullOrWhiteSpace(title))
                    {
                        var snap = DshVal(table, "titleSnapshot");
                        if (snap.ValueKind == JsonValueKind.Object) title = DshString(snap, "title");
                    }
                    if (!string.IsNullOrWhiteSpace(title)) title = CleanTitle(title);
                    if (string.IsNullOrWhiteSpace(title)) title = null;
                }

                var since = DshLong(meta, "lastPromptAt") is { } prompted && prompted > 0 ? prompted : mtime;
                rows.Add(new AgentSession(
                    Id: "dsh:" + id,
                    Tool: "dsh",
                    Name: project,
                    Project: project,
                    Status: status,
                    WaitingFor: waiting ? "question" : null,
                    Since: since,
                    StartedAt: DshLong(identity, "createdAt") ?? mtime,
                    Model: DshString(lastUsed, "model"),
                    Effort: DshString(lastUsed, "reasoningEffort"),
                    TotalTokens: total,
                    InputTokens: input,
                    OutputTokens: output,
                    CachedInputTokens: cached,
                    LastInputTokens: DshLong(pressure, "pressureTokens"),
                    ContextWindow: DshLong(pressure, "contextWindow"),
                    TurnStartedAt: turnStartedAt,
                    Title: title));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                log.LogDebug("dsh session ({File}): {Msg}", file, ex.Message);
            }
        }
        return rows.OrderByDescending(s => s.Since).Take(DshMaxSessions);
    }

    /// <summary>The registry-wide archived session ids kept in DSH's workspace domain storage.</summary>
    private static HashSet<string> DshArchived(string? home = null)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var path = Path.Combine(home ?? DshHome(), "storages", "workspace.json");
            if (!File.Exists(path)) return set;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("global", out var global)
                && global.ValueKind == JsonValueKind.Object
                && global.TryGetProperty("archivedSessionIds", out var list)
                && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in list.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } id) set.Add(id);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return set;
    }

    /// <summary>A projection row's `val`; default when the row or its value is absent.</summary>
    private static JsonElement DshVal(JsonElement rows, string key) =>
        rows.TryGetProperty(key, out var row) && row.ValueKind == JsonValueKind.Object
        && row.TryGetProperty("val", out var val) ? val : default;

    private static JsonElement DshNested(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var val) ? val : default;

    private static string? DshString(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String
            ? val.GetString() : null;

    private static long? DshLong(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var val)
        && val.ValueKind == JsonValueKind.Number && val.TryGetInt64(out var n) ? n : null;

    private static string DshProject(string? cwd)
    {
        if (string.IsNullOrWhiteSpace(cwd)) return "dsh";
        var trimmed = cwd.Trim();
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(trimmed));
        return string.IsNullOrWhiteSpace(name) ? trimmed : name;
    }
}
