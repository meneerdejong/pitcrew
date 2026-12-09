using System.Text.Json;

namespace PitCrewSharp.Core.Experiments;

/// <summary>
/// A proef as the server sends it (GET /api/experiment/current, Server/routes/experiment_routes.py): what to do, in which
/// corner, and what to measure. The ids are those of Docs/experiments/season-1.json.
/// </summary>
public sealed class ExperimentDefinition
{
    public string Slug { get; init; } = "";
    public string Kind { get; init; } = "";
    public string? Rung { get; init; }
    public string Level { get; init; } = "corner";
    public string Games { get; init; } = "circuit";
    /// <summary>Which corner: "braked" (all braking corners), "one_heavy_braking", "one_slow" or "one_onto_straight".</summary>
    public string Corners { get; init; } = "braked";
    public string Detector { get; init; } = "";
    /// <summary>The two variants, A first; none for a score (the same brake point).</summary>
    public string[] Variants { get; init; } = Array.Empty<string>();
    /// <summary>What is compared, the first one decides.</summary>
    public string[] Measures { get; init; } = Array.Empty<string>();
    public string Order { get; init; } = "alternate";
    /// <summary>Counted passes per variant (or laps, for a score) before the proef is done.</summary>
    public int MinPassesEach { get; init; } = 6;

    public bool HasVariants => Variants.Length == 2;

    /// <summary>The detectors the app can run (Fase 1: the four technique proeven); the others wait for Fase 2.</summary>
    public static readonly string[] Runnable = { "brake_point_spread", "brake_style", "apex_speed", "throttle_timing" };

    public bool CanRun => Array.IndexOf(Runnable, Detector) >= 0 && (HasVariants || Detector == "brake_point_spread");

    public static ExperimentDefinition FromJson(JsonElement e) => new()
    {
        Slug = Str(e, "slug"),
        Kind = Str(e, "kind"),
        Rung = e.TryGetProperty("rung", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null,
        Level = Str(e, "level", "corner"),
        Games = Str(e, "games", "circuit"),
        Corners = Str(e, "corners", "braked"),
        Detector = Str(e, "detector"),
        Variants = Strings(e, "variants"),
        Measures = Strings(e, "measures"),
        Order = Str(e, "order", "alternate"),
        MinPassesEach = e.TryGetProperty("min_passes_each", out var m) && m.TryGetInt32(out int n) ? Math.Max(1, n) : 6,
    };

    private static string Str(JsonElement e, string name, string fallback = "") =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : fallback;

    private static string[] Strings(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray()
            : Array.Empty<string>();
}

/// <summary>The week of a proef: when it runs, its texts in the app's language, and the group result so far.</summary>
public sealed class ExperimentWeek
{
    public DateOnly WeekStart { get; init; }
    public DateTime StartsAtUtc { get; init; }
    public DateTime EndsAtUtc { get; init; }
    public DateTime AcceptUntilUtc { get; init; }
    public bool Closed { get; init; }
    public ExperimentDefinition Experiment { get; init; } = new();
    /// <summary>title, question, steps, why, a_label, b_label.</summary>
    public IReadOnlyDictionary<string, string> Texts { get; init; } = new Dictionary<string, string>();
    /// <summary>The group result as the server sent it ({"drivers", "games": [...]}), raw.</summary>
    public JsonElement? Summary { get; init; }

    public string Text(string field) => Texts.TryGetValue(field, out var t) ? t : "";

    /// <summary>The label of a variant ("Brake straight"), or the id when the texts have none.</summary>
    public string Label(string variant)
    {
        int i = Array.IndexOf(Experiment.Variants, variant);
        string text = i == 0 ? Text("a_label") : i == 1 ? Text("b_label") : "";
        return text.Length > 0 ? text : variant;
    }

    public bool IsOn(DateTime utc) => utc >= StartsAtUtc && utc < EndsAtUtc;

    /// <summary>The "week" object of the server's answer; null when it is missing or not a week.</summary>
    public static ExperimentWeek? FromJson(JsonElement week)
    {
        if (week.ValueKind != JsonValueKind.Object || !week.TryGetProperty("experiment", out var exp)
            || !week.TryGetProperty("week_start", out var ws) || !DateOnly.TryParse(ws.GetString(), out var start))
            return null;
        var texts = new Dictionary<string, string>();
        if (week.TryGetProperty("texts", out var t) && t.ValueKind == JsonValueKind.Object)
            foreach (var p in t.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.String) texts[p.Name] = p.Value.GetString()!;
        return new ExperimentWeek
        {
            WeekStart = start,
            StartsAtUtc = Utc(week, "starts_at") ?? start.ToDateTime(TimeOnly.MinValue),
            EndsAtUtc = Utc(week, "ends_at") ?? start.AddDays(7).ToDateTime(TimeOnly.MinValue),
            AcceptUntilUtc = Utc(week, "accept_until") ?? start.AddDays(8).ToDateTime(new TimeOnly(12, 0)),
            Closed = week.TryGetProperty("closed", out var c) && c.ValueKind == JsonValueKind.True,
            Experiment = ExperimentDefinition.FromJson(exp),
            Texts = texts,
            Summary = week.TryGetProperty("summary", out var s) && s.ValueKind == JsonValueKind.Object ? s.Clone() : null,
        };
    }

    private static DateTime? Utc(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
        && DateTime.TryParse(v.GetString(), System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var d)
            ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : null;
}
