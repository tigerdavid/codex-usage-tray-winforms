using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace CodexUsageTray;

internal record GeminiQuota(double? Short, double? Week, DateTimeOffset? ShortReset, DateTimeOffset? WeekReset)
{
    static string Percent(double? n) => n is null ? "—" : n is > 0 and < 1 ? "<1%" : $"{n:0}%";
    public string Summary => $"Gemini   5h {Percent(Short)}   周 {Percent(Week)}";
    static string Reset(DateTimeOffset? t) => t?.ToOffset(TimeSpan.FromHours(8)).ToString("MM/dd HH:mm") ?? "—";
    public string Detail => $"重置（北京时间） 5h {Reset(ShortReset)} · 周 {Reset(WeekReset)}";
    public bool Low(int threshold) => Short <= threshold || Week <= threshold;
    public static GeminiQuota Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.GetProperty("status").GetString() != "SUCCESS") throw new InvalidDataException();
        double? h = null, w = null;
        DateTimeOffset? hr = null, wr = null;
        foreach (var group in root.GetProperty("command").GetProperty("data").GetProperty("groups").EnumerateArray())
        foreach (var b in group.GetProperty("buckets").EnumerateArray())
        {
            var id = b.GetProperty("id").GetString();
            if (id is not ("gemini-5h" or "gemini-weekly")) continue;
            if (!b.TryGetProperty("remaining_fraction", out var f) || f.ValueKind == JsonValueKind.Null) continue;
            if (!f.TryGetDouble(out double n) || !double.IsFinite(n) || n < 0 || n > 1) throw new InvalidDataException();
            DateTimeOffset? reset = b.TryGetProperty("reset_time", out var rt) && DateTimeOffset.TryParse(rt.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;
            if (id == "gemini-5h") { h = n * 100; hr = reset; }
            else { w = n * 100; wr = reset; }
        }
        if (w == null && h == null) throw new InvalidDataException();
        return new(h,w,hr,wr);
    }
}
