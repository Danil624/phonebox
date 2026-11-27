using PhoneBox.Agent;
using Xunit;

public sealed class RemoteCodexTests
{
    [Fact]
    public void SharesOnlyFreshQuotaWindowsAndNeverSessionDetails()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var reading = new QuotaProvider("codex", "Codex", "Plus",
                [new("5-hour", 22, now + 60_000, 18_000, "normal"), new("Weekly", 7, now + 600_000, 604_800, "normal")],
                "private details", now, null, Source: "codex-app-server");
            Assert.True(RemoteCodex.TryExport(file, reading, now));
            Assert.DoesNotContain("private details", File.ReadAllText(file));
            var remote = RemoteCodex.Read(file, now);
            Assert.Equal("remote-codex", remote.Id);
            Assert.Null(remote.Error);
            Assert.Equal(2, remote.Limits.Count);
            Assert.Equal(22d, remote.Limits[0].Percent);
            Assert.Empty(RemoteCodex.Read(file, now + 361_000).Limits);
            var afterReset = RemoteCodex.Read(file, now + 60_000);
            Assert.Single(afterReset.Limits);
            Assert.Equal("Weekly", afterReset.Limits[0].Label);
            Assert.Equal(7d, afterReset.Limits[0].Percent);
            Assert.NotNull(afterReset.Error);
            Assert.False(RemoteCodex.TryExport(file, reading with { Source = "local" }, now));
        }
        finally { File.Delete(file); }
    }
}
