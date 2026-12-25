using SqlCompanion.History;

namespace SqlCompanion.History.Tests;

/// <summary><c>history.json</c>: what is excluded, and that any doubt means nothing is recorded.</summary>
public sealed class HistorySettingsTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"sqlwc-history-{Guid.NewGuid():N}.json");
    private readonly ManualClock _clock = new();
    private readonly List<string> _log = [];
    private int _writes;

    public void Dispose() => File.Delete(_path);

    [Fact]
    public void WithoutAFile_HistoryIsOn_For90Days_And200Megabytes()
    {
        var settings = Settings().Current;

        Assert.Null(settings.OffReason);
        Assert.Equal((90, 200), (settings.KeepDays, settings.MaxMegabytes));
        Assert.True(settings.Allows(null));
    }

    [Theory]
    [InlineData("prod-01", "Shop", false)]
    [InlineData("PROD-01", "Shop", false)]
    [InlineData("my-prod-01", "Shop", true)] // the pattern is the whole name
    [InlineData(@"live\SQL2025", "Shop", false)]
    [InlineData("dev", "Payroll", false)]
    [InlineData("dev", "PayrollTest", true)]
    [InlineData("dev", "Shop", true)]
    [InlineData("a.b", "Shop", false)]
    [InlineData("aXb", "Shop", true)] // only * is special
    public void Exclusions_MatchServerAndDatabase(string server, string database, bool allowed)
    {
        Write("""
            { "exclude": [ { "server": "prod-*" }, { "server": "live\\*" }, { "server": "*", "database": "payroll" }, { "server": "a.b" } ] }
            """);

        Assert.Equal(allowed, Settings().Current.Allows(new HistoryConnection(server, database)));
    }

    [Fact]
    public void WithExclusions_AnUnknownConnectionIsNotRecorded()
    {
        Write("""{ "exclude": [ { "database": "Payroll" } ] }""");
        var settings = Settings().Current;

        Assert.False(settings.Allows(null));
        Assert.False(settings.Allows(new HistoryConnection("dev", "")));
        Assert.False(settings.Allows(new HistoryConnection("", "Shop")));
        Assert.True(settings.Allows(new HistoryConnection("dev", "Shop")));
    }

    [Theory]
    [InlineData("{ broken")]
    [InlineData("""{ "exlcude": [ { "server": "prod" } ] }""")] // a typo must not drop the exclusion unnoticed
    [InlineData("""{ "exclude": [ { "sever": "prod" } ] }""")]
    [InlineData("""{ "exclude": [ { } ] }""")]
    [InlineData("""{ "exclude": [ { "server": "" } ] }""")]
    [InlineData("""{ "exclude": [ null ] }""")]
    [InlineData("""{ "keepDays": 0 }""")]
    [InlineData("""{ "maxMegabytes": -1 }""")]
    [InlineData("null")]
    public void AFileThatCannotBeUnderstood_TurnsRecordingOff(string json)
    {
        Write(json);

        Assert.NotNull(Settings().Current.OffReason);
        Assert.False(Settings().Current.Allows(new HistoryConnection("dev", "Shop")));
    }

    [Fact]
    public void Changes_AreNoticed_AndAFixedFileTurnsRecordingOnAgain()
    {
        Write("{ broken");
        var file = Settings();
        Assert.NotNull(file.Current.OffReason);

        Write("""{ "keepDays": 7, } // comments and trailing commas are fine""");
        Assert.Equal((null, 7), (file.Current.OffReason, file.Current.KeepDays));

        Write("""{ "enabled": false }""");
        Assert.Equal("turned off in history.json", file.Current.OffReason);
        Assert.DoesNotContain(_log, line => line.Contains("prod", StringComparison.Ordinal));
    }

    [Fact]
    public void APathThatExistsButCannotBeRead_IsNotTakenForAMissingFile()
    {
        Directory.CreateDirectory(_path); // File.Exists says no, as it does without access

        Assert.NotNull(Settings().Current.OffReason);

        Directory.Delete(_path);
        _clock.Now += TimeSpan.FromMinutes(1);
        Assert.Null(Settings().Current.OffReason);
    }

    [Fact]
    public void AFileLockedForAMoment_IsReadAgain()
    {
        Write("""{ "keepDays": 7 }""");
        var file = Settings();
        using (new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            if (file.Current.OffReason is null)
            {
                return; // this platform does not enforce the lock
            }
        }

        _clock.Now += TimeSpan.FromMinutes(1);
        Assert.Equal((null, 7), (file.Current.OffReason, file.Current.KeepDays));
    }

    private HistorySettingsFile Settings() => new(_path, _log.Add, _clock);

    private void Write(string json)
    {
        File.WriteAllText(_path, json);
        File.SetLastWriteTimeUtc(_path, new DateTime(2026, 1, 1, 0, ++_writes, 0, DateTimeKind.Utc));
        _clock.Now += TimeSpan.FromMinutes(1);
    }
}

internal sealed class ManualClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;
}
