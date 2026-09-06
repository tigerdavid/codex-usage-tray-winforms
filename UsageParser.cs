using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace CodexUsageTray;

internal sealed class UsageWindow
{
    public string Label { get; init; } = "?";
    public double UsedPercent { get; init; }
    public double RemainingPercent => Math.Clamp(100.0 - UsedPercent, 0, 100);
    public DateTimeOffset? ResetAt { get; init; }
}

internal sealed class UsageInfo
{
    public string? PlanType { get; init; }
    public UsageWindow? Primary { get; init; }
    public UsageWindow? Secondary { get; init; }

    public UsageWindow? DisplayPrimary => Primary;
    public UsageWindow? DisplaySecondary => Secondary;

    public string Summary()
    {
        var parts = new List<string>();
        if (DisplayPrimary != null) parts.Add($"{DisplayPrimary.Label} {DisplayPrimary.RemainingPercent:0}%");
        if (DisplaySecondary != null) parts.Add($"{DisplaySecondary.Label} {DisplaySecondary.RemainingPercent:0}%");
        return parts.Count == 0 ? "Codex ?" : string.Join(" | ", parts);
    }

    public string NextResetText()
    {
        var now = DateTimeOffset.Now;
        var items = new List<(string Name, DateTimeOffset Time)>();
        if (DisplayPrimary?.ResetAt is DateTimeOffset p && p > now) items.Add((DisplayPrimary.Label, p));
        if (DisplaySecondary?.ResetAt is DateTimeOffset s && s > now) items.Add((DisplaySecondary.Label, s));
        if (items.Count == 0) return "";
        items.Sort((a, b) => a.Time.CompareTo(b.Time));
        var diff = items[0].Time - now;
        var totalMin = Math.Max(0, (int)Math.Ceiling(diff.TotalMinutes));
        var h = totalMin / 60;
        var m = totalMin % 60;
        var text = h <= 0 ? $"{m}m" : (m == 0 ? $"{h}h" : $"{h}h{m}m");
        return $"Next reset {items[0].Name}: {text}";
    }

    public string Level()
    {
        var vals = new List<double>();
        if (DisplayPrimary != null) vals.Add(DisplayPrimary.RemainingPercent);
        if (DisplaySecondary != null) vals.Add(DisplaySecondary.RemainingPercent);
        if (vals.Count == 0) return "unknown";
        var min = vals.Min();
        return min <= 5 ? "danger" : min <= 20 ? "warn" : "ok";
    }

    /// <summary>
    /// Parses a <c>chatgpt.com/backend-api/wham/usage</c> response body into a
    /// UsageInfo. Intentionally tolerant of the ways OpenAI has changed this
    /// unstable endpoint over time (window rename, percent field rename, missing
    /// or past reset timestamps for the weekly window, ISO vs unix reset values).
    /// </summary>
    public static UsageInfo Parse(string jsonText)
    {
        using var doc = JsonDocument.Parse(jsonText);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new Exception($"Codex usage 响应格式变化：顶层是 {root.ValueKind}，不是 Object");
        if (!root.TryGetProperty("rate_limit", out var rate) || rate.ValueKind != JsonValueKind.Object)
            throw new Exception("Codex usage 响应格式变化：缺少 rate_limit 对象");

        return new UsageInfo
        {
            PlanType = root.TryGetProperty("plan_type", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null,
            Primary = rate.TryGetProperty("primary_window", out var pw) ? ParseWindow(pw, "5H") : null,
            Secondary = rate.TryGetProperty("secondary_window", out var sw) ? ParseWindow(sw, "W") : null,
        };
    }

    private static UsageWindow? ParseWindow(JsonElement e, string fallbackLabel)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;

        // Percent: prefer an explicit remaining value, else derive from used.
        double? remaining = TryGetDouble(e, "remaining_percent")
            ?? TryGetDouble(e, "percent_remaining")
            ?? TryGetDouble(e, "remaining");
        double? used = TryGetDouble(e, "used_percent") ?? TryGetDouble(e, "used");

        // No usable percent value -> not a real, displayable window.
        if (remaining == null && used == null) return null;

        double usedPct = used ?? Math.Clamp(100.0 - (remaining ?? 0), 0, 100);

        DateTimeOffset? reset = TryGetReset(e);
        double? windowSeconds = TryGetDouble(e, "limit_window_seconds") ?? TryGetDouble(e, "window_seconds");

        // A window is meaningful when it has a future reset OR a known window
        // duration. This drops OpenAI's placeholder windows (e.g. a zeroed
        // 5-hour window when the 5-hour quota is not enforced) while keeping the
        // weekly window even when its reset_at is absent or already passed.
        bool hasFutureReset = reset is DateTimeOffset r && r > DateTimeOffset.Now;
        bool hasWindowDuration = windowSeconds is double ws && ws > 0;
        if (!hasFutureReset && !hasWindowDuration) return null;

        var label = WindowLabel(fallbackLabel, windowSeconds, reset);
        return new UsageWindow { Label = label, UsedPercent = usedPct, ResetAt = reset };
    }

    private static double? TryGetDouble(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        return null;
    }

    private static DateTimeOffset? TryGetReset(JsonElement e)
    {
        if (!e.TryGetProperty("reset_at", out var ra)) return null;
        if (ra.ValueKind == JsonValueKind.Number)
        {
            var val = ra.GetDouble();
            if (val <= 0) return null;
            return val < 2_000_000_000 ? DateTimeOffset.FromUnixTimeSeconds((long)val) : DateTimeOffset.FromUnixTimeMilliseconds((long)val);
        }
        if (ra.ValueKind == JsonValueKind.String)
        {
            var s = ra.GetString();
            if (string.IsNullOrWhiteSpace(s)) return null;
            if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)) return dt;
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) && val > 0)
                return val < 2_000_000_000 ? DateTimeOffset.FromUnixTimeSeconds((long)val) : DateTimeOffset.FromUnixTimeMilliseconds((long)val);
            return null;
        }
        return null;
    }

    private static string WindowLabel(string fallbackLabel, double? windowSeconds, DateTimeOffset? reset)
    {
        if (windowSeconds is double seconds && seconds > 0)
        {
            if (seconds >= 24 * 60 * 60) return "W";
            if (seconds <= 6 * 60 * 60) return "5H";
            var hours = (int)Math.Round(seconds / 3600);
            return $"{hours}H";
        }
        if (reset is DateTimeOffset resetAt)
        {
            var hours = (resetAt - DateTimeOffset.Now).TotalHours;
            if (hours >= 24) return "W";
            if (hours > 0 && hours <= 6) return "5H";
            if (hours > 6) return $"{(int)Math.Round(hours)}H";
        }
        return fallbackLabel;
    }
}
