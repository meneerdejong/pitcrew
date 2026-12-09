using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// Loads and caches knowledge base JSON files for persona-specific domain knowledge.
/// C# port of knowledge_base_loader.py.
///
/// Knowledge files are bundled with the application in:
///   {AppDir}/knowledge_base/analyzed/{persona}_knowledge.json
///   {AppDir}/knowledge_base/analyzed/{persona}_personality.json
///
/// System prompts are in CoachReportFormatter (hardcoded for offline reliability).
/// </summary>
public class KnowledgeBase
{
    private readonly Dictionary<string, JsonElement> _knowledgeCache = new();
    private readonly Dictionary<string, JsonElement> _personalityCache = new();
    private string _knowledgeDir = "";
    private bool _loaded;

    private static readonly HashSet<string> MetaKeys = new()
    {
        "persona_name", "based_on", "source", "persona_role", "description", "videos_analyzed"
    };

    /// <summary>
    /// Initialize the knowledge base with a base directory.
    /// Knowledge files should be at: {baseDir}/knowledge_base/analyzed/
    /// </summary>
    public void Initialize(string baseDir)
    {
        _knowledgeDir = Path.Combine(baseDir, "knowledge_base", "analyzed");
    }

    /// <summary>
    /// Load all knowledge files into cache. Call at application startup.
    /// Returns number of loaded knowledge files.
    /// </summary>
    public int LoadAll()
    {
        if (_loaded) return _knowledgeCache.Count;

        string[] personas = { "jack", "carlo", "fred", "ed" };

        foreach (var persona in personas)
        {
            try
            {
                // A file next to the app (to try an edit) wins; else the copy built into the app (Resources/knowledge)
                string knowledgePath = Path.Combine(_knowledgeDir, $"{persona}_knowledge.json");
                string? json = File.Exists(knowledgePath) ? File.ReadAllText(knowledgePath) : Embedded($"{persona}_knowledge.json");
                if (json != null)
                {
                    var doc = JsonDocument.Parse(json);
                    _knowledgeCache[persona] = doc.RootElement.Clone();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"KnowledgeBase: Error loading {persona}: {ex.Message}");
            }

            try
            {
                string personalityPath = Path.Combine(_knowledgeDir, $"{persona}_personality.json");
                if (File.Exists(personalityPath))
                {
                    string json = File.ReadAllText(personalityPath);
                    var doc = JsonDocument.Parse(json);
                    _personalityCache[persona] = doc.RootElement.Clone();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"KnowledgeBase: Error loading {persona} personality: {ex.Message}");
            }
        }

        _loaded = true;
        return _knowledgeCache.Count;
    }

    private static string? Embedded(string file)
    {
        using var stream = typeof(KnowledgeBase).Assembly.GetManifestResourceStream("PitCrew.Knowledge." + file);
        if (stream == null) return null;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// Get the topics container for a persona (handles different JSON structures).
    /// Jack: knowledge['topics'], Carlo: knowledge['domain_knowledge'], Fred/Ed: top-level keys.
    /// </summary>
    private JsonElement? GetTopicsContainer(string persona)
    {
        persona = persona.ToLower();
        if (!_knowledgeCache.TryGetValue(persona, out var knowledge))
            return null;

        if (knowledge.TryGetProperty("topics", out var topics) && topics.ValueKind == JsonValueKind.Object)
            return topics;

        if (knowledge.TryGetProperty("domain_knowledge", out var dk) && dk.ValueKind == JsonValueKind.Object)
            return dk;

        // Fred-style: top-level keys are the topics
        return knowledge;
    }

    /// <summary>
    /// Get available topic names for a persona.
    /// </summary>
    public List<string> GetTopicNames(string persona)
    {
        var container = GetTopicsContainer(persona);
        if (container == null) return new List<string>();

        var result = new List<string>();
        foreach (var prop in container.Value.EnumerateObject())
        {
            if (!MetaKeys.Contains(prop.Name) && prop.Value.ValueKind == JsonValueKind.Object)
                result.Add(prop.Name);
        }
        return result;
    }

    /// <summary>
    /// Get a specific topic's data.
    /// </summary>
    public JsonElement? GetTopic(string persona, string topic)
    {
        var container = GetTopicsContainer(persona);
        if (container == null) return null;

        if (container.Value.TryGetProperty(topic.ToLower(), out var topicData))
            return topicData;

        return null;
    }

    /// <summary>
    /// Generate a compact context string for a specific topic.
    /// Suitable for injection into AI prompts as extra context.
    /// </summary>
    public string? GetTopicContext(string persona, string topic)
    {
        var topicData = GetTopic(persona, topic);
        if (topicData == null) return null;

        var sb = new StringBuilder();
        sb.AppendLine(L.Get("kb.additional_knowledge", topic));

        // Key concepts
        if (topicData.Value.TryGetProperty("key_concepts", out var concepts) &&
            concepts.ValueKind == JsonValueKind.Array)
        {
            sb.AppendLine(L.Get("kb.key_concepts"));
            int count = 0;
            foreach (var concept in concepts.EnumerateArray())
            {
                if (++count > 10) break;
                sb.AppendLine($"- {concept.GetString()}");
            }
        }

        // Tips
        if (topicData.Value.TryGetProperty("tips", out var tips) &&
            tips.ValueKind == JsonValueKind.Array)
        {
            sb.AppendLine(L.Get("kb.tips"));
            int count = 0;
            foreach (var tip in tips.EnumerateArray())
            {
                if (++count > 8) break;
                sb.AppendLine($"- {tip.GetString()}");
            }
        }

        // Common mistakes
        if (topicData.Value.TryGetProperty("common_mistakes", out var mistakes) &&
            mistakes.ValueKind == JsonValueKind.Array)
        {
            sb.AppendLine(L.Get("kb.common_mistakes"));
            int count = 0;
            foreach (var mistake in mistakes.EnumerateArray())
            {
                if (++count > 6) break;
                sb.AppendLine($"- {mistake.GetString()}");
            }
        }

        // Sub-topics (scenarios, tools, workflow, game_specific, advanced_concepts)
        foreach (var key in new[] { "scenarios", "tools", "workflow", "game_specific", "advanced_concepts" })
        {
            if (topicData.Value.TryGetProperty(key, out var subData) &&
                subData.ValueKind == JsonValueKind.Array)
            {
                sb.AppendLine($"{key.Replace("_", " ")}:");
                int count = 0;
                foreach (var item in subData.EnumerateArray())
                {
                    if (++count > 5) break;
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        sb.AppendLine($"- {item.GetString()}");
                    }
                    else if (item.ValueKind == JsonValueKind.Object)
                    {
                        string name = "";
                        string desc = "";
                        if (item.TryGetProperty("name", out var n)) name = n.GetString() ?? "";
                        else if (item.TryGetProperty("title", out var t)) name = t.GetString() ?? "";
                        if (item.TryGetProperty("description", out var d)) desc = d.GetString() ?? "";
                        else if (item.TryGetProperty("fix", out var f)) desc = f.GetString() ?? "";

                        if (!string.IsNullOrEmpty(name))
                            sb.AppendLine(string.IsNullOrEmpty(desc) ? $"- {name}" : $"- {name}: {desc}");
                    }
                }
            }
        }

        string result = sb.ToString().Trim();
        return result.Length > 50 ? result : null; // Only return if we have meaningful content
    }

    /// <summary>
    /// Get the personality profile for a persona.
    /// </summary>
    public JsonElement? GetPersonality(string persona)
    {
        persona = persona.ToLower();
        return _personalityCache.TryGetValue(persona, out var personality) ? personality : null;
    }

    /// <summary>
    /// Check if a specific topic exists for a persona.
    /// </summary>
    public bool HasTopic(string persona, string topic)
    {
        return GetTopic(persona, topic) != null;
    }

    /// <summary>
    /// Get context for multiple topics at once. Returns concatenated context string.
    /// </summary>
    public string GetMultiTopicContext(string persona, IEnumerable<string> topics)
    {
        var sb = new StringBuilder();
        foreach (var topic in topics)
        {
            string? context = GetTopicContext(persona, topic);
            if (!string.IsNullOrEmpty(context))
            {
                sb.AppendLine(context);
                sb.AppendLine();
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Check if knowledge base has been loaded.
    /// </summary>
    public bool IsLoaded => _loaded;

    /// <summary>
    /// Get number of loaded knowledge files.
    /// </summary>
    public int LoadedCount => _knowledgeCache.Count;
}
