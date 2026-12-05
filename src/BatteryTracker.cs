namespace JuiceBar;

// Keeps a short in-memory history of battery readings per device so hover tooltips can show a
// rough time remaining or charge ETA once steady change has been observed. Never touches disk.
internal sealed class BatteryTracker
{
    private const int MaxSamples = 32;
    private const long MaxGapMs = 10 * 60_000;
    private const long MinWindowMs = 5 * 60_000;

    private sealed class Track
    {
        public bool Charging;
        public bool Plugged;
        public long LastSeenMs;
        public readonly List<(long TickMs, int Level)> Samples = new();
    }

    private readonly Dictionary<string, Track> _tracks = new(StringComparer.OrdinalIgnoreCase);

    public void Record(IEnumerable<BtDevice> devices, long? nowMs = null)
    {
        long now = nowMs ?? Environment.TickCount64;
        foreach (var d in devices)
        {
            if (d.Battery is not int lvl || (!d.Connected && !d.LiveUsb)) continue;

            if (!_tracks.TryGetValue(d.Address, out var t))
                _tracks[d.Address] = t = new Track { Charging = d.Charging, Plugged = d.Plugged, LastSeenMs = now };

            bool reset = t.Charging != d.Charging || t.Plugged != d.Plugged || (now - t.LastSeenMs > MaxGapMs);
            if (!reset && t.Samples.Count > 0)
            {
                int prev = t.Samples[^1].Level;
                if ((!d.Charging && lvl > prev) || (d.Charging && lvl < prev)) reset = true;
            }

            if (reset)
            {
                t.Samples.Clear();
                t.Charging = d.Charging;
                t.Plugged = d.Plugged;
            }

            if (t.Samples.Count == 0 || t.Samples[^1].Level != lvl)
            {
                t.Samples.Add((now, lvl));
                if (t.Samples.Count > MaxSamples) t.Samples.RemoveAt(0);
            }
            t.LastSeenMs = now;
        }
    }

    public void ResetGaps() => _tracks.Clear();

    public string? TryFormatEstimate(BtDevice d)
    {
        if (!_tracks.TryGetValue(d.Address, out var t) || t.Samples.Count < 2) return null;
        if (t.Charging != d.Charging || t.Plugged != d.Plugged) return null;

        var first = t.Samples[0];
        var last = t.Samples[^1];
        long elapsedMs = last.TickMs - first.TickMs;
        if (elapsedMs < MinWindowMs) return null;

        int absDelta = Math.Abs(last.Level - first.Level);
        if (absDelta < 2 && !(absDelta >= 1 && elapsedMs >= 10 * 60_000)) return null;

        if (!d.Charging && !d.Plugged)
        {
            int delta = first.Level - last.Level;
            if (delta <= 0 || last.Level <= 0) return null;
            double remMin = last.Level * (elapsedMs / 60_000.0) / delta;
            if (remMin is < 9 or > 200 * 60) return null;
            return $"{FormatDuration(remMin)} left";
        }

        if (d.Charging && last.Level < 100)
        {
            int delta = last.Level - first.Level;
            if (delta <= 0) return null;
            double remMin = (100 - last.Level) * (elapsedMs / 60_000.0) / delta;
            if (remMin is < 2 or > 12 * 60) return null;
            return $"{FormatDuration(remMin)} to full";
        }

        return null;
    }

    private static string FormatDuration(double minutes)
    {
        if (minutes < 60) return $"~{Math.Max(1, (int)Math.Round(minutes))}m";
        if (minutes < 600)
        {
            int rounded = (int)(Math.Round(minutes / 5.0) * 5);
            int h = rounded / 60, m = rounded % 60;
            return m == 0 ? $"~{h}h" : $"~{h}h {m}m";
        }
        return $"~{(int)Math.Round(minutes / 60.0)}h";
    }
}
