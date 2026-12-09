namespace PitCrewSharp.Services;

public static class SetupValueDisplay
{
    public static string Format(string name, System.Text.Json.JsonElement value)
{
        var label = name.Replace('_', ' ');
        label = label.Length > 0 ? char.ToUpperInvariant(label[0]) + label[1..] : label;
        bool temp = name.Contains("temp", StringComparison.OrdinalIgnoreCase);
        bool share = name.Contains("wear", StringComparison.OrdinalIgnoreCase);
        string Number(System.Text.Json.JsonElement v)
        {
            if (v.ValueKind != System.Text.Json.JsonValueKind.Number) return v.ToString();
            double d = v.GetDouble();
            if (share && Math.Abs(d) <= 1) return $"{d * 100:0.#}%";
            return temp ? $"{d:0} °C" : $"{d:0.##}";
        }
        if (value.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            var parts = value.EnumerateObject().Select(p => $"{p.Name.ToUpperInvariant()} {Number(p.Value)}");
            return $"{label}: {string.Join(" · ", parts)}";
        }
        if (value.ValueKind == System.Text.Json.JsonValueKind.Array)
            return $"{label}: {string.Join(" · ", value.EnumerateArray().Select(Number))}";
        return $"{label}: {Number(value)}";
    }

    /// <summary>Carlo's setup advice made on this PC (LocalSetupAdvisor) in the setup panels of his tab.</summary>
}
