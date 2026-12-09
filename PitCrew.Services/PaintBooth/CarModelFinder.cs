using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PitCrewSharp.Services.PaintBooth;

/// <summary>
/// The model of a session's car for Carlo's drawing, from the games installed on this PC through the Paint Booth's readers
/// (Automobilista 2, Assetto Corsa, BeamNG): the same car in its own game first, else the same car in another of these games
/// (ACC's and AC EVO's BMW M4 GT3 is AMS2's). Nothing is shipped: the model is read from the player's own files and kept in the
/// Paint Booth's cache. A car none of these games has gets no model (another car would show the wrong shape).
/// </summary>
public sealed class CarModelFinder
{
    public sealed record Found(string GlbPath, string ModelName, string Source, bool SameGame);

    private sealed record Candidate(string Source, string Id, string Name, HashSet<string> Tokens);

    private readonly Ams2Library _ams2 = new();
    private readonly AcLibrary _ac = new();
    private readonly BngLibrary _bng = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<Candidate>? _catalog;
    private string? _ams2Dir, _acDir, _bngDir;
    private readonly Dictionary<string, Found?> _found = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A match below this share of common words is another car.</summary>
    private const double MinScore = 0.6;

    public async Task<Found?> FindAsync(string game, string car, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(car)) return null;
        string key = game + "|" + car;
        await _gate.WaitAsync(token);
        try
        {
            if (_found.TryGetValue(key, out var known)) return known;
            var catalog = _catalog ??= await Task.Run(BuildCatalog, token);
            Found? result = null;
            // The best match first; when its model cannot be read (Assetto Corsa's BMW M4 GT3 is an older .kn5 the Paint Booth
            // does not read, 15 November 2026), the same car in another game
            foreach (var (c, _) in Ranked(catalog, game, car).Take(3))
            {
                string? glb = await BuildAsync(c, token);
                if (glb == null) continue;
                result = new Found(glb, c.Name, c.Source, SourceOf(game) == c.Source);
                break;
            }
            _found[key] = result;
            return result;
        }
        finally { _gate.Release(); }
    }

    private List<Candidate> BuildCatalog()
    {
        var list = new List<Candidate>();
        void Add(string source, Func<IEnumerable<CarEntry>> entries)
        {
            try
            {
                foreach (var e in entries())
                    if (e.Available) list.Add(new Candidate(source, e.Id, e.Name, Tokens(e.Name + " " + e.Id)));
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[CarModel] {source}: {ex.Message}"); }
        }
        _ams2Dir = Try(_ams2.FindAms2Dir); _acDir = Try(_ac.FindAcDir); _bngDir = Try(_bng.FindBngDir);
        if (_ams2Dir != null) Add("ams2", () => _ams2.ListCars(_ams2Dir));
        if (_acDir != null) Add("ac", () => _ac.ListCars(_acDir));
        if (_bngDir != null) Add("bng", () => _bng.ListCars(_bngDir));
        return list;
    }

    private static string? Try(Func<string?> f) { try { return f(); } catch { return null; } }

    private async Task<string?> BuildAsync(Candidate c, CancellationToken token)
    {
        try
        {
            return c.Source switch
            {
                "ams2" => (await _ams2.BuildCarAsync(_ams2Dir!, c.Id)).GlbPath,
                "ac" => (await _ac.BuildCarAsync(_acDir!, c.Id, null, token)).GlbPath,
                "bng" => (await _bng.BuildCarAsync(_bngDir!, c.Id, null, token)).GlbPath,
                _ => null,
            };
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[CarModel] {c.Source}/{c.Id}: {ex.Message}");
            return null;
        }
    }

    /// <summary>The source of the session's own game, when it is one the Paint Booth reads.</summary>
    public static string? SourceOf(string game)
    {
        var g = game.ToLowerInvariant();
        if (g.Contains("automobilista")) return "ams2";
        if (g.Contains("beamng")) return "bng";
        if (g == "assetto corsa") return "ac";
        return null;
    }

    /// <summary>The catalog cars that are the session's car, best first: at least <see cref="MinScore"/> of its words.</summary>
    private static IEnumerable<(Candidate C, double Score)> Ranked(List<Candidate> catalog, string game, string car)
    {
        string? own = SourceOf(game);
        string id = Regex.Replace(car.ToLowerInvariant(), @"\s*-\s*(low|high|medium) downforce$", "");
        var tokens = Tokens(car);
        var scored = new List<(Candidate C, double Score)>();
        foreach (var c in catalog)
        {
            // The game's own id: Assetto Corsa and BeamNG sessions carry the car's folder name
            if (c.Source == own && c.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) { scored.Add((c, 2)); continue; }
            int common = c.Tokens.Count(tokens.Contains);
            if (common == 0) continue;
            // The share of the session's words the model has, with the model's extra words counting against it
            double score = (double)common / Math.Max(tokens.Count, Math.Min(c.Tokens.Count, tokens.Count + 2));
            if (c.Source == own) score += 0.05;
            if (score >= MinScore) scored.Add((c, score));
        }
        return scored.OrderByDescending(s => s.Score);
    }

    private static readonly HashSet<string> Noise = new() { "ks", "the", "car", "evo2", "rss", "vrc", "low", "high", "downforce", "v1", "v2", "v3", "v4" };

    /// <summary>The words of a car name: lower case, without accents, split at anything not a letter or digit.</summary>
    public static HashSet<string> Tokens(string s)
    {
        var plain = new StringBuilder();
        foreach (var ch in s.Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) plain.Append(char.ToLowerInvariant(ch));
        return Regex.Split(plain.ToString(), "[^a-z0-9]+")
            .Where(t => t.Length > 0 && !Noise.Contains(t))
            .Select(t => t switch { "mercedes" or "benz" or "amg" => t, "vw" => "volkswagen", "merc" => "mercedes", _ => t })
            .ToHashSet();
    }
}
