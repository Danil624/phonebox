using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>Opt-in VM/host quota exchange over a trusted shared folder. No account credentials or session details.</summary>
internal static class RemoteCodex
{
    internal const long MaxAgeMs = 360_000;
    internal const int MaxBytes = 16_384;
    internal sealed record Window(long WindowSec, double Percent, long? ResetsAt);
    internal sealed record Reading(long UpdatedAt, Window[] Windows);

    private static bool ValidPath(string? path) => !string.IsNullOrWhiteSpace(path)
        && Path.IsPathFullyQualified(path) && string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase);

    private static bool Fresh(long at, long now) => at > 0 && at <= now + 60_000 && at >= now - MaxAgeMs;
    private static bool ValidWindow(Window? window) => window is not null
        && window.WindowSec is 18_000 or 604_800
        && double.IsFinite(window.Percent) && window.Percent is >= 0 and <= 100
        && (window.ResetsAt is null || window.ResetsAt is > 0 and <= 253402300799000L);

    internal static bool TryExport(string? path, QuotaProvider? provider, long now)
    {
        if (provider is not { Id: "codex", Source: "codex-app-server", Error: null, UpdatedAt: { } at }
            || !Fresh(at, now)) return false;
        string? temp = null;
        try
        {
            if (!ValidPath(path)) return false;
            var windows = provider.Limits.Where(l => l.WindowSec is 18_000 or 604_800 && double.IsFinite(l.Percent))
                .Select(l => new Window(l.WindowSec!.Value, Math.Clamp(l.Percent, 0, 100), l.ResetsAt))
                .Where(ValidWindow).DistinctBy(l => l.WindowSec).ToArray();
            if (windows.Length == 0) return false;
            temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(new Reading(at, windows), ConfigStore.WriteOpts));
            File.Move(temp, path!, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return false; }
        finally
        {
            if (temp is not null)
                try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static QuotaProvider Unavailable(string message) =>
        new("remote-codex", "Remote Codex", "VM", [], null, null, message, Source: "remote-codex");

    internal static QuotaProvider Status(QuotaProvider? p, long now)
    {
        if (p is null) return Unavailable("Waiting for VM quota file");
        if (p.UpdatedAt is { } at && !Fresh(at, now)) return Unavailable("VM quota is stale");
        var current = p.Limits.Where(l => l.ResetsAt is null || l.ResetsAt > now).ToArray();
        if (current.Length == p.Limits.Count) return p;
        if (current.Length == 0) return Unavailable("Waiting for refreshed VM quota");
        return p with { Limits = current, Error = "Waiting for refreshed VM quota" };
    }

    internal static QuotaProvider Read(string? path, long now)
    {
        try
        {
            if (!ValidPath(path)) return Unavailable("Use an absolute JSON file path");
            using var stream = new FileStream(path!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length is <= 0 or > MaxBytes) return Unavailable("Invalid VM quota file");
            // Bound the read even if another process changes the length while we read.
            var bytes = new byte[MaxBytes + 1];
            var length = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            if (length > MaxBytes) return Unavailable("Invalid VM quota file");
            var reading = JsonSerializer.Deserialize<Reading>(bytes.AsSpan(0, length), ConfigStore.WriteOpts);
            if (reading is null || reading.Windows is null || reading.Windows.Length is < 1 or > 2
                || reading.Windows.Any(w => !ValidWindow(w)) || reading.Windows.Select(w => w.WindowSec).Distinct().Count() != reading.Windows.Length)
                return Unavailable("Invalid VM quota file");
            if (!Fresh(reading.UpdatedAt, now)) return Unavailable("VM quota is stale");
            var limits = reading.Windows.OrderBy(w => w.WindowSec).Select(w => new QuotaLimit(
                w.WindowSec == 18_000 ? "5-hour" : "Weekly", w.Percent, w.ResetsAt, w.WindowSec,
                w.Percent >= 95 ? "critical" : w.Percent >= 80 ? "warning" : "normal")).ToArray();
            return Status(new QuotaProvider("remote-codex", "Remote Codex", "VM", limits,
                null, reading.UpdatedAt, null, Source: "remote-codex"), now);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or JsonException)
        { return Unavailable("VM quota file unavailable"); }
    }
}
