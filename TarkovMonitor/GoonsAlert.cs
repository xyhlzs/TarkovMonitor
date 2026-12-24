using System.Collections.Frozen;
using System.Globalization;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace TarkovMonitor;

internal sealed class GoonsAlert(Action<Exception>? reportMatchFailure = null)
{
    private static readonly TimeSpan ReportLifetime = TimeSpan.FromMinutes(60);
    private static readonly TimeSpan ConflictWindow = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan MaxLoadAge = TimeSpan.FromSeconds(30);
    private int generation;

    // Shared by the initial scan and live application events, never by manual log input.
    internal sealed class RaidHistory
    {
        private const int Capacity = 128;
        private readonly record struct Key(string Account, string Profile, ProfileType Mode, string Id);
        private readonly HashSet<Key> seen = new();
        private readonly Queue<Key> order = new();

        internal bool Observe(Profile profile, ReadOnlySpan<char> line)
        {
            if (!Field(line, "RaidMode:").SequenceEqual("Online")) return false;
            var id = Field(line, "shortId:");
            if (id.Length != 6) return false;
            foreach (var c in id)
            {
                if (!char.IsAsciiLetterUpper(c) && !char.IsAsciiDigit(c)) return false;
            }

            var key = new Key(profile.AccountId, profile.Id, profile.Type, id.ToString());
            lock (seen)
            {
                if (!seen.Add(key)) return false;
                if (order.Count == Capacity) seen.Remove(order.Dequeue());
                order.Enqueue(key);
                return true;
            }
        }

        private static ReadOnlySpan<char> Field(ReadOnlySpan<char> line, string key)
        {
            foreach (var range in line.Split(','))
            {
                var field = line[range].TrimStart();
                if (field.StartsWith(key, StringComparison.Ordinal))
                    return field[key.Length..].Trim();
            }
            return default;
        }
    }

    internal static DateTimeOffset ReadLoadTime(Match message)
    {
        var line = message.ValueSpan;
        var format = message.Groups["tzoffset"].Success ? "yyyy-MM-dd HH:mm:ss.fff zzz" : "yyyy-MM-dd HH:mm:ss.fff";
        DateTimeOffset.TryParseExact(line[..line.IndexOf('|')], format, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeLocal, out var timestamp);
        return timestamp;
    }

    internal void Cancel(object? sender, EventArgs e) => Interlocked.Increment(ref generation);

    internal async Task PlayAfterMatchAsync(Task matchSound, Func<bool> eligible, Func<string, Func<bool>, Task> play)
    {
        int current = Interlocked.Increment(ref generation);
        bool CanStart() => current == Volatile.Read(ref generation) && eligible();
        if (!CanStart()) return;

        try
        {
            await matchSound.WaitAsync(TimeSpan.FromSeconds(4));
        }
        catch (Exception ex) when (matchSound.IsFaulted)
        {
            // A broken custom match clip has already stopped. The Goons clip can still play.
            reportMatchFailure?.Invoke(ex);
        }
        catch (TimeoutException)
        {
            // Do not overlap a long custom match sound or queue a late warning.
            return;
        }

        // Recheck after waiting and on the audio thread after opening the device.
        if (CanStart())
        {
            await play("goons_alert", CanStart);
        }
    }

    // Exclude Icebreaker and event maps from both alerts and competing sightings.
    private static bool IsSupported(TarkovDev.Map map) =>
        map.normalizedName is "customs" or "woods" or "shoreline" or "lighthouse";

    internal static FrozenDictionary<string, DateTimeOffset> ReadReports(
        TarkovDev.MapsResponse response, DateTimeOffset now)
    {
        if (response.goonReports is not JArray { Count: > 0 } reports)
        {
            return FrozenDictionary<string, DateTimeOffset>.Empty;
        }

        var latest = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        long newest = now.ToUnixTimeMilliseconds();
        long cutoff = newest - (long)ReportLifetime.TotalMilliseconds;
        foreach (var token in reports)
        {
            if (token is not JObject report || report["map"] is not JValue { Value: string id }
                || !response.maps.TryGetValue(id, out var map) || map == null || !IsSupported(map)
                || report["timestamp"] is not JValue { Type: JTokenType.Integer or JTokenType.String } timestamp
                || !long.TryParse(timestamp.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var ms)
                || ms > newest || ms <= cutoff)
            {
                continue;
            }

            var time = DateTimeOffset.FromUnixTimeMilliseconds(ms);
            if (time > latest.GetValueOrDefault(id) && map.HasGoons())
            {
                latest[id] = time;
            }
        }
        return latest.ToFrozenDictionary(StringComparer.Ordinal);
    }

    internal static bool ShouldPlay(RaidInfoEventArgs e, TarkovDev.ApiDataSnapshot data, DateTimeOffset now)
    {
        var raid = e.LoadedRaid;
        if (!e.IsFirstLiveLoad || e.LoadTime > now || now - e.LoadTime > MaxLoadAge
            || !raid.Online || string.IsNullOrEmpty(raid.RaidId)
            || raid.StartingTime != null || raid.StartedTime != null || raid.EndedTime != null
            || !e.Profile.HasTarkovDevPlayerRoute || e.Profile.Type != data.ProfileType
            || raid.Map is not { } map || string.IsNullOrEmpty(map.id) || !IsSupported(map)
            || !data.GoonsReports.TryGetValue(map.id, out var here)
            || here > now || now - here >= ReportLifetime)
        {
            return false;
        }

        foreach (var (id, other) in data.GoonsReports)
        {
            // A newer report elsewhere always wins. Close calls stay silent.
            if (id != map.id && now - other < ReportLifetime && here - other < ConflictWindow)
            {
                return false;
            }
        }
        return true;
    }
}
