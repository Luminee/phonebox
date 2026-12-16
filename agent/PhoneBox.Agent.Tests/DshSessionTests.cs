using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

public sealed class DshSessionTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "pb-dsh-" + Guid.NewGuid());
    private readonly SessionMonitor _monitor = new(NullLogger<SessionMonitor>.Instance);

    public void Dispose()
    {
        try { Directory.Delete(_home, true); } catch (IOException) { }
    }

    private static Dictionary<string, object?> Row(object? val) => new() { ["ver"] = 1, ["seq"] = 1, ["val"] = val };

    private void Write(string id, Dictionary<string, object?> rows, long mtimeMs, string? cwd = "/tmp/project")
    {
        var dir = SessionMonitor.DshProjectionDirectory(_home);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, id + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            version = 7,
            record = new { identity = new { formatVersion = 4, createdAt = mtimeMs - 60_000, cwd }, rows }
        }));
        File.SetLastWriteTimeUtc(path, DateTimeOffset.FromUnixTimeMilliseconds(mtimeMs).UtcDateTime);
    }

    [Fact]
    public void RecentSessionMapsTokensModelContextAndTitle()
    {
        const long now = 1_800_000_000_000;
        var rows = new Dictionary<string, object?>
        {
            ["title"] = Row("Secret title"),
            ["sessionStats"] = Row(new { openStep = new { startTime = now - 1000 }, pendingCalls = new Dictionary<string, object>() }),
            ["tokenUsage"] = Row(new { totals = new { uncachedInputTokens = 100L, outputTokens = 20L, cacheReadTokens = 5L, cacheWriteTokens = 2L } }),
            ["modelSelection"] = Row(new { lastUsed = new { model = "deepseek-x", reasoningEffort = "high" } }),
            ["contextPressure"] = Row(new { contextWindow = 1_000_000L, pressureTokens = 900L }),
            ["userQuestions"] = Row(new { questions = new { active = Array.Empty<object>() } }),
            ["sessionListMetadata"] = Row(new { blank = false, lastPromptAt = now - 5000 }),
        };
        Write("session-aaa", rows, now - 1000);

        var s = Assert.Single(_monitor.ReadDsh(home: _home, nowMs: now, titles: true));
        Assert.Equal("dsh:session-aaa", s.Id);
        Assert.Equal("dsh", s.Tool);
        Assert.Equal("project", s.Project);
        Assert.Equal("busy", s.Status);
        Assert.Null(s.WaitingFor);
        Assert.Equal("deepseek-x", s.Model);
        Assert.Equal("high", s.Effort);
        Assert.Equal(127L, s.TotalTokens.GetValueOrDefault());
        Assert.Equal(100L, s.InputTokens.GetValueOrDefault());
        Assert.Equal(20L, s.OutputTokens.GetValueOrDefault());
        Assert.Equal(5L, s.CachedInputTokens.GetValueOrDefault());
        Assert.Equal(900L, s.LastInputTokens.GetValueOrDefault());
        Assert.Equal(1_000_000L, s.ContextWindow.GetValueOrDefault());
        Assert.Equal(now - 5000, s.Since);
        Assert.Equal(now - 61_000, s.StartedAt);
        Assert.Equal(now - 1000, s.TurnStartedAt);
        Assert.Equal("Secret title", s.Title);

        var blind = Assert.Single(_monitor.ReadDsh(home: _home, nowMs: now));
        Assert.Null(blind.Title);
    }

    [Fact]
    public void QuestionsAreWaitingAndPendingCallsAreBusy()
    {
        const long now = 1_800_000_000_000;
        Write("session-wait", new Dictionary<string, object?>
        {
            ["sessionStats"] = Row(new { openStep = new { startTime = now }, pendingCalls = new Dictionary<string, object>() }),
            ["userQuestions"] = Row(new { questions = new { active = new[] { new { callId = "c1" } } } }),
            ["sessionListMetadata"] = Row(new { blank = false, lastPromptAt = now - 1000 }),
        }, now - 10);
        Write("session-tool", new Dictionary<string, object?>
        {
            ["sessionStats"] = Row(new { openStep = (object?)null, pendingCalls = new Dictionary<string, object> { ["call_1"] = now } }),
            ["sessionListMetadata"] = Row(new { blank = false, lastPromptAt = now - 1000 }),
        }, now - 10);
        Write("session-idle", new Dictionary<string, object?>
        {
            ["sessionStats"] = Row(new { openStep = (object?)null, pendingCalls = new Dictionary<string, object>() }),
            ["sessionListMetadata"] = Row(new { blank = false, lastPromptAt = now - 1000 }),
        }, now - 10);

        var list = _monitor.ReadDsh(home: _home, nowMs: now).ToDictionary(s => s.Id);
        Assert.Equal("waiting", list["dsh:session-wait"].Status);
        Assert.Equal("question", list["dsh:session-wait"].WaitingFor);
        Assert.Equal("busy", list["dsh:session-tool"].Status);
        Assert.Equal("idle", list["dsh:session-idle"].Status);
    }

    [Fact]
    public void BlankAndOldSessionsAreSkipped()
    {
        const long now = 1_800_000_000_000;
        Write("session-blank", new Dictionary<string, object?>
        {
            ["sessionListMetadata"] = Row(new { blank = true }),
        }, now - 10);
        Write("session-old", new Dictionary<string, object?>
        {
            ["sessionListMetadata"] = Row(new { blank = false }),
        }, now - (long)TimeSpan.FromHours(30).TotalMilliseconds);

        Assert.Empty(_monitor.ReadDsh(home: _home, nowMs: now));
        Assert.Empty(_monitor.ReadDsh(home: Path.Combine(_home, "missing"), nowMs: now));
    }

    [Fact]
    public void ArchivedSessionsAreSkipped()
    {
        const long now = 1_800_000_000_000;
        Write("session-archived", new Dictionary<string, object?>
        {
            ["title"] = Row("Worker"),
            ["sessionListMetadata"] = Row(new { blank = false, lastPromptAt = now - 1000 }),
        }, now - 10);
        Write("session-live", new Dictionary<string, object?>
        {
            ["title"] = Row("Worker"),
            ["sessionListMetadata"] = Row(new { blank = false, lastPromptAt = now - 1000 }),
        }, now - 10);
        Directory.CreateDirectory(Path.Combine(_home, "storages"));
        File.WriteAllText(Path.Combine(_home, "storages", "workspace.json"),
            JsonSerializer.Serialize(new { version = 2, global = new { archivedSessionIds = new[] { "session-archived" } } }));

        var s = Assert.Single(_monitor.ReadDsh(home: _home, nowMs: now));
        Assert.Equal("dsh:session-live", s.Id);
    }
}
