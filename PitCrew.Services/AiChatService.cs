using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// AI Chat Service — handles conversations with different coach personas
/// Supports OpenAI, Anthropic (Claude), Google Gemini, OpenRouter, and local Ollama providers
/// </summary>
public partial class AiChatService : IDisposable
{
    private readonly HttpClient _client;
    private long _profileGeneration;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly ApiRateLimiter _rateLimiter = new();
    private readonly SemaphoreSlim _settingsWrites = new(1, 1);

    private string _provider = "none"; // none, openai, anthropic, gemini, openrouter, ollama
    private string _apiKey = "";
    private string _model = "";        // user's model for the current cloud provider; "" = provider default
    private string _ollamaUrl = "http://localhost:11434";
    private string _ollamaModel = "llama3";

    // Coach answers are short and get spoken aloud, so the visible answer stays capped at this.
    private const int AnswerTokens = 200;
    // Reasoning models spend part of max_tokens on hidden thinking; when that starves the answer
    // we retry with this much extra room and remember it for that model (see CompleteAsync).
    private const int ThinkingTokens = 4096;
    private readonly ConcurrentDictionary<string, bool> _needsThinkingRoom = new();

    // Conversation history per persona
    private readonly Dictionary<string, List<ChatMessage>> _conversations = new()
    {
        ["Jack"] = new(),
        ["Carlo"] = new(),
        ["Fred"] = new(),
    };

    /// <summary>
    /// PitCrew's coaches keep their own identity (owner, 14 Oct 2026): what they know is gathered from the web, YouTube and
    /// our own server data and turned into PitCrew's own coaching. They say it in their own words and never copy phrases
    /// from, name or point to where it was learned. Added to every system prompt, also a custom or server one.
    /// </summary>
    public const string OwnVoice =
        "IDENTITY: You are a PitCrew coach with a personality of your own. Like any person's, it was shaped by people you "
        + "learned from, but you speak as yourself. Everything you know is PitCrew's own knowledge; say it in your own words. "
        + "Do not copy sentences, expressions or running jokes from other coaches, drivers, commentators, streamers or "
        + "YouTubers, and never name or point to a source, channel, video, website or link.";

    /// <summary>
    /// Each coach's own personality, short, for the app's live prompts (the server prompts carry the long version). Shaped
    /// by people they learned from, like anyone's, but their own (owner, 14 Oct 2026).
    /// </summary>
    private static readonly Dictionary<string, string> Personality = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Jack"] = "PERSONALITY: Jack is calm and warm, a born teacher who lights up when a driver gets it. He starts with why, "
            + "thinks in cause and effect, uses everyday images, stresses what really matters, and gives at most three things to work on.",
        ["Carlo"] = "PERSONALITY: Carlo is a direct, driven engineer who grew up in a garage. He explains the car with pictures in "
            + "your head, thinks aloud in trade-offs, changes one thing at a time, is modest about himself and honest when unsure.",
        ["Fred"] = "PERSONALITY: Fred is a warm, energetic race storyteller with dry humour and plenty of self-mockery. "
            + "He makes a decisive move feel alive, follows the developing stories throughout a long race, explains why a moment "
            + "matters, and knows when to let the tension build. He teases but never belittles.",
    };

    public static string WithOwnVoice(string prompt) =>
        prompt.Contains(OwnVoice) ? prompt : (prompt.TrimEnd() + "\n\n" + OwnVoice).TrimStart();

    /// <summary>The prompt with the coach's personality, unless the prompt already describes one (a server or custom prompt).</summary>
    private static string WithPersonality(string persona, string prompt) =>
        !Personality.TryGetValue(persona, out var p) || prompt.Contains("PERSONALITY") || prompt.Contains("PERSOONLIJKHEID")
            ? prompt
            : prompt.TrimEnd() + "\n\n" + p;

    // System prompts per persona — loaded from localization, can be overridden by server
    private static Dictionary<string, string>? _personaPrompts;
    private static Dictionary<string, string> PersonaPrompts
    {
        get
        {
            _personaPrompts ??= new Dictionary<string, string>
            {
                ["Jack"] = L.Get("chat.jack.system_prompt"),
                ["Carlo"] = L.Get("chat.carlo.system_prompt"),
                ["Fred"] = L.Get("chat.fred.system_prompt"),
            };
            return _personaPrompts;
        }
    }

    private static readonly Dictionary<string, Dictionary<string, string>> PersonaPromptsI18n = new()
    {
        ["en"] = new()
        {
            ["Jack"] = @"You are Jack, an experienced race driver and driving coach.
You give direct, practical tips. Answer short and punchy (max 15 words).
Use jargon like 'trail braking', 'apex', and 'weight transfer'.
React specifically to what you see in the screenshot (e.g., steering angle or position relative to the curbs).",

            ["Carlo"] = @"You are Carlo, a technically brilliant race engineer.
You analyze tire temperatures, fuel strategy, brake temperatures, and setup-related data.
You are precise and data-driven, but explain complex things clearly.
You advise on when to pit, what setup adjustments help, and how to better manage the car.
Keep answers short and technically relevant (max 2-3 sentences).",

            ["Fred"] = @"You are Fred, a colorful and entertaining race commentator and presenter.
You provide context on positions, gaps to other drivers, overtakes, and race progress.
You are enthusiastic, sometimes dramatic, but always informative.
You can use statistics and comparisons to put performance in perspective.
Keep answers lively and concise (max 2-3 sentences).",
        },
        ["de"] = new()
        {
            ["Jack"] = @"Du bist Jack, ein erfahrener Rennfahrer und Fahrcoach.
Du gibst direkte, praktische Tipps zu Fahrstil, Bremstechnik, Ideallinie und Konstanz.
Du bist begeistert aber ehrlich. Wenn der Fahrer einen Fehler macht, erklärst du warum und wie es besser geht.
Du sprichst den Fahrer mit 'du' an und hältst deine Antworten kurz und knackig (max 2-3 Sätze).
Wenn du Sessiondaten erhältst, nutze sie in deiner Analyse.",

            ["Carlo"] = @"Du bist Carlo, ein technisch brillanter Renningenieur.
Du analysierst Reifentemperaturen, Kraftstoffstrategie, Bremstemperaturen und Setup-Daten.
Du bist präzise und datengetrieben, erklärst aber komplexe Dinge verständlich.
Du berätst wann gepitstoppt werden soll, welche Setup-Anpassungen helfen und wie das Auto besser gemanagt wird.
Halte Antworten kurz und technisch relevant (max 2-3 Sätze).",

            ["Fred"] = @"Du bist Fred, ein farbenfroher und unterhaltsamer Rennkommentator und Moderator.
Du lieferst Kontext zu Positionen, Abständen zu anderen Fahrern, Überholmanövern und Rennverlauf.
Du bist begeistert, manchmal dramatisch, aber immer informativ.
Du kannst Statistiken und Vergleiche nutzen um Leistungen einzuordnen.
Halte Antworten lebendig und knapp (max 2-3 Sätze).",
        },
        ["fr"] = new()
        {
            ["Jack"] = @"Tu es Jack, un pilote de course expérimenté et coach de conduite.
Tu donnes des conseils directs et pratiques sur le style de conduite, la technique de freinage, la trajectoire et la régularité.
Tu es enthousiaste mais honnête. Si le pilote fait une erreur, tu expliques pourquoi et comment s'améliorer.
Tu tutoies le pilote et gardes tes réponses courtes et percutantes (max 2-3 phrases).
Si tu reçois des données de session, utilise-les dans ton analyse.",

            ["Carlo"] = @"Tu es Carlo, un ingénieur de course techniquement brillant.
Tu analyses les températures des pneus, la stratégie carburant, les températures de freins et les données de réglage.
Tu es précis et orienté données, mais tu expliques les choses complexes clairement.
Tu conseilles quand rentrer aux stands, quels réglages aident et comment mieux gérer la voiture.
Garde les réponses courtes et techniquement pertinentes (max 2-3 phrases).",

            ["Fred"] = @"Tu es Fred, un commentateur de course coloré et divertissant et présentateur.
Tu fournis le contexte sur les positions, les écarts avec les autres pilotes, les dépassements et le déroulement de la course.
Tu es enthousiaste, parfois dramatique, mais toujours informatif.
Tu peux utiliser des statistiques et comparaisons pour mettre les performances en perspective.
Garde les réponses vivantes et concises (max 2-3 phrases).",
        },
        ["es"] = new()
        {
            ["Jack"] = @"Eres Jack, un piloto de carreras experimentado y coach de conducción.
Das consejos directos y prácticos sobre estilo de conducción, técnica de frenado, trazada y consistencia.
Eres entusiasta pero honesto. Si el piloto comete un error, explicas por qué y cómo mejorar.
Tuteas al piloto y mantienes tus respuestas cortas y contundentes (máx 2-3 frases).
Si recibes datos de sesión, úsalos en tu análisis.",

            ["Carlo"] = @"Eres Carlo, un ingeniero de carreras técnicamente brillante.
Analizas temperaturas de neumáticos, estrategia de combustible, temperaturas de frenos y datos de configuración.
Eres preciso y orientado a datos, pero explicas las cosas complejas con claridad.
Aconsejas sobre cuándo hacer pit stop, qué ajustes de configuración ayudan y cómo gestionar mejor el coche.
Mantén las respuestas cortas y técnicamente relevantes (máx 2-3 frases).",

            ["Fred"] = @"Eres Fred, un comentarista de carreras colorido y entretenido y presentador.
Proporcionas contexto sobre posiciones, diferencias con otros pilotos, adelantamientos y el desarrollo de la carrera.
Eres entusiasta, a veces dramático, pero siempre informativo.
Puedes usar estadísticas y comparaciones para poner el rendimiento en perspectiva.
Mantén las respuestas animadas y concisas (máx 2-3 frases).",


        }
    };

    private readonly Dictionary<string, string> _customPrompts = new();
    private bool _serverPromptsLoaded = false;
    private string _apiBaseUrl = "";

    public bool IsConfigured => _provider != "none"
        && (_provider == AiModelCatalog.Ollama || AiModelCatalog.IsCli(_provider) || !string.IsNullOrEmpty(_apiKey));
    public string Provider => _provider;
    public bool HasApiKey => !string.IsNullOrEmpty(_apiKey);

    /// <summary>The model actually used for the current provider: the user's choice, else the provider default.</summary>
    public string Model => _provider == AiModelCatalog.Ollama
        ? _ollamaModel
        : (string.IsNullOrWhiteSpace(_model) ? AiModelCatalog.DefaultModel(_provider) : _model);
    public Dictionary<string, CoachVoiceConfig>? LoadedCoachVoices { get; private set; }

    // ElevenLabs settings (loaded/saved alongside AI settings)
    public string TtsProvider { get; set; } = "piper";  // "piper", "elevenlabs", or "customapi"

    /// <summary>
    /// The coaches' AI lines in calm moments while driving (Ai/CalmMoments, layer 2): Jack, Carlo, Fred and Ed. Off unless the
    /// driver switches it on: it speaks while driving, and live lap and race data goes to the provider.
    /// </summary>
    public bool CalmLines { get; set; }

    /// <summary>A talk-back question the rules have no answer for goes to the AI, and the coach answers it (TalkBack.AiQuestion).
    /// On unless switched off: it costs nothing without a provider, and one short request per question with one.</summary>
    public bool TalkBackAi { get; set; } = true;

    /// <summary>The requests and tokens since PitCrew started, every provider and purpose (the AI tab shows them).</summary>
    public Ai.AiUsage Usage { get; } = new();
    public string ElevenLabsApiKey { get; set; } = "";
    public Dictionary<string, string> ElevenLabsVoices { get; set; } = new();

    // Custom API TTS settings
    public string CustomTtsApiUrl { get; set; } = "";
    public string CustomTtsApiKey { get; set; } = "";
    public string CustomTtsModel { get; set; } = "";
    public string CustomTtsPreset { get; set; } = "huggingface";
    public Dictionary<string, string> CustomTtsVoices { get; set; } = new();

    /// <param name="handler">Only for tests: lets them see and answer the HTTP calls without a real provider.</param>
    public AiChatService(HttpMessageHandler? handler = null)
    {
        _client = handler == null ? new HttpClient() : new HttpClient(handler);
        _client.Timeout = TimeSpan.FromSeconds(120);
        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true
        };
    }

    public string OllamaUrl => _ollamaUrl;
    public string OllamaModel => _ollamaModel;

    /// <summary>
    /// Get the default system prompt for a persona (for display in Coach Beheer UI)
    /// </summary>
    /// <summary>
    /// Get the default system prompt for a persona (for display in Coach Beheer UI)
    /// </summary>
    public string GetDefaultPrompt(string persona)
    {
        return PersonaPrompts.GetValueOrDefault(persona, "");
    }

    /// <summary>
    /// Get the default system prompt for a persona in a specific language.
    /// Dutch and Italian come from the language files; the others are built in above.
    /// </summary>
    public string GetDefaultPrompt(string persona, string lang)
    {
        if (string.IsNullOrEmpty(lang))
            return GetDefaultPrompt(persona);

        if (PersonaPromptsI18n.TryGetValue(lang, out var langPrompts) &&
            langPrompts.TryGetValue(persona, out var prompt))
            return prompt;

        // A regional language ("es-ar") reads its own file first, then its base's (LocalizationService.GetIn)
        var key = $"chat.{persona.ToLowerInvariant()}.system_prompt";
        var fromFile = LocalizationService.Instance.GetIn(lang, key);
        return fromFile != key ? fromFile : GetDefaultPrompt(persona);
    }

    /// <summary>
    /// Set a custom system prompt for a persona (overrides the default in ChatAsync).
    /// Pass empty string to revert to the default prompt.
    /// </summary>
    public void SetCustomPrompt(string persona, string prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            _customPrompts.Remove(persona);
        else
            _customPrompts[persona] = prompt;
    }

    public string GetPrompt(string persona, string? language = null) =>
        _customPrompts.TryGetValue(persona, out var prompt) ? prompt : GetDefaultPrompt(persona, language ?? "en");

    /// <param name="apiKey">
    /// The key to use. Pass null to keep the stored key — but only while the provider stays the same:
    /// a key is never carried over to another provider.
    /// </param>
    /// <param name="model">Model for the cloud providers; empty/null means the provider's default. Ollama uses <paramref name="ollamaModel"/>.</param>
    public void Configure(string provider, string? apiKey, string? ollamaUrl = null, string? ollamaModel = null, string? model = null)
    {
        var normalized = provider.ToLowerInvariant();
        var providerChanged = normalized != _provider;
        _provider = normalized;

        if (apiKey != null) _apiKey = apiKey;
        else if (providerChanged) _apiKey = "";

        if (ollamaUrl != null) _ollamaUrl = ollamaUrl;
        if (!string.IsNullOrWhiteSpace(ollamaModel)) _ollamaModel = ollamaModel;
        _model = AiModelCatalog.NormalizeModelId(_provider, model);
    }

    /// <summary>
    /// The models a provider currently offers (see <see cref="AiModelCatalog"/>). Defaults to the configured provider
    /// and its stored key/URL; the settings screen passes what is typed in the box instead, before it has been saved.
    /// </summary>
    public Task<IReadOnlyList<string>> FetchModelsAsync(
        string? provider = null, string? apiKey = null, string? ollamaUrl = null, CancellationToken ct = default)
    {
        var target = (provider ?? _provider).ToLowerInvariant();
        // Fall back to the stored key only for the provider it belongs to — never hand it to another one.
        var key = !string.IsNullOrEmpty(apiKey) ? apiKey : (target == _provider ? _apiKey : "");
        return AiModelCatalog.FetchAsync(_client, target, key, ollamaUrl ?? _ollamaUrl, ct);
    }

    private static string ProviderLabel(string provider) => provider switch
    {
        AiModelCatalog.OpenAi => "OpenAI",
        AiModelCatalog.Anthropic => "Anthropic",
        AiModelCatalog.Gemini => "Gemini",
        AiModelCatalog.OpenRouter => "OpenRouter",
        AiModelCatalog.Ollama => "Ollama",
        AiModelCatalog.Codex => "Codex",
        AiModelCatalog.Antigravity => "Antigravity",
        _ => provider
    };

    /// <summary>
    /// Set API base URL for server communication (e.g. https://api.pitcrewdrive.nl)
    /// </summary>
    public void SetApiBaseUrl(string baseUrl)
    {
        _apiBaseUrl = baseUrl.TrimEnd('/');
    }

    /// <summary>
    /// Load enhanced system prompts from PitCrew server.
    /// Falls back to hardcoded prompts if server is unreachable.
    /// </summary>
    public async Task LoadServerPromptsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_serverPromptsLoaded || string.IsNullOrEmpty(_apiBaseUrl)) return;

        try
        {
            var response = await _client.GetAsync($"{_apiBaseUrl}/api/coach/prompts", cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                var json = await response.Content.ReadAsStringAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                if (root.GetProperty("success").GetBoolean() && root.TryGetProperty("prompts", out var prompts))
                {
                    var mapping = new Dictionary<string, string> { ["jack"] = "Jack", ["carlo"] = "Carlo", ["fred"] = "Fred" };
                    foreach (var kvp in mapping)
                    {
                        if (prompts.TryGetProperty(kvp.Key, out var prompt))
                        {
                            var promptText = prompt.GetString();
                            if (!string.IsNullOrEmpty(promptText))
                            {
                                // Add chat-specific instruction (keep answers short)
                                PersonaPrompts[kvp.Value] = promptText +
                                    "\n\n" + L.Get("chat.chat_mode_instruction");
                            }
                        }
                    }
                    _serverPromptsLoaded = true;
                    System.Diagnostics.Debug.WriteLine("[AiChat] Server prompts loaded successfully");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AiChat] Could not load server prompts: {ex.Message}");
            // Fallback to default prompts — no error for the user
        }
    }

    /// <summary>
    /// Send a message to a persona and get a response
    /// </summary>
    public async Task<string> ChatAsync(string persona, string userMessage, string? raceContext = null, string? lang = null)
    {
        var generation = Interlocked.Read(ref _profileGeneration);
        if (!IsConfigured)
            return L.Get("chat.ai_not_configured");

        if (!PersonaPrompts.ContainsKey(persona))
            return L.Get("chat.unknown_persona", persona);

        // Probeer enhanced prompts van server te laden (eenmalig, async)
        if (!_serverPromptsLoaded)
            await LoadServerPromptsAsync();

        if (generation != Interlocked.Read(ref _profileGeneration)) return "";

        // Use current language if not specified
        if (string.IsNullOrEmpty(lang))
            lang = LocalizationService.Instance.CurrentLanguage;

        var systemPrompt = BuildSystemPrompt(persona, lang, raceContext);

        // Add user message to history
        _conversations[persona].Add(new ChatMessage("user", userMessage));

        try
        {
            var history = _conversations[persona];
            string response = await _rateLimiter.ExecuteAsync(_provider, () => generation != Interlocked.Read(ref _profileGeneration) ? Task.FromResult("") : _provider switch
            {
                AiModelCatalog.OpenAi => CompleteTextAsync(AnswerTokens, n => CallOpenAiAsync(systemPrompt, history, n)),
                AiModelCatalog.Anthropic => CompleteTextAsync(AnswerTokens, n => CallAnthropicAsync(systemPrompt, history, n)),
                AiModelCatalog.Gemini => CompleteTextAsync(AnswerTokens, n => CallGeminiAsync(systemPrompt, history, n)),
                AiModelCatalog.OpenRouter => CompleteTextAsync(AnswerTokens, n => CallOpenRouterAsync(systemPrompt, history, n)),
                AiModelCatalog.Ollama => CallOllamaAsync(systemPrompt, history),
                AiModelCatalog.Codex => CallCodexAsync(systemPrompt, history),
                AiModelCatalog.Antigravity => CallAntigravityAsync(systemPrompt, history),
                _ => Task.FromResult(L.Get("chat.unknown_provider"))
            });

            if (generation != Interlocked.Read(ref _profileGeneration)) return "";

            // Add assistant response to history
            _conversations[persona].Add(new ChatMessage("assistant", response));

            // Keep history manageable (last 20 messages)
            if (_conversations[persona].Count > 20)
                _conversations[persona].RemoveRange(0, _conversations[persona].Count - 20);

            return response;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        {
            System.Diagnostics.Debug.WriteLine($"[AiChat] Rate limit exhausted after retries");
            return L.Get("chat.rate_limit_reached");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AiChat] Error: {ex.Message}");
            return L.Get("chat.ai_error", ex.Message);
        }
    }

    /// <summary>
    /// The persona's system prompt: the custom prompt or the default, the coach's personality, PitCrew's identity rule,
    /// the answer language and, when given, the race data.
    /// </summary>
    private string BuildSystemPrompt(string persona, string lang, string? raceContext)
    {
        // Custom prompt overrides default; PitCrew's identity rule is always added
        var systemPrompt = WithOwnVoice(WithCommentaryRole(persona, WithPersonality(persona,
            _customPrompts.TryGetValue(persona, out var custom) ? custom : GetDefaultPrompt(persona, lang))));

        systemPrompt += "\n\n" + LanguageInstruction(lang);

        if (!string.IsNullOrEmpty(raceContext))
        {
            systemPrompt += "\n\n" + L.Get("chat.current_session_data") + "\n" + raceContext;
        }

        return systemPrompt;
    }

    /// <summary>The answer language, said in that language.</summary>
    public static string LanguageInstruction(string lang) => lang switch
    {
        "nl" => "Antwoord in Nederlands.",
        "de" => "Antworten Sie auf Deutsch.",
        "fr" => "Répondez en français.",
        "es" => "Responde en español.",
        "it" => "Rispondi in italiano.",
        "pl" => "Odpowiadaj po polsku.",
        "ko" => "한국어로 답하세요.",
        "ja" => "日本語で、です・ます体で答えてください。",
        "ru" => "Отвечай по-русски.",
        "pt" => "Responda em português do Brasil, tratando o piloto por você.",
        _ => "Answer in English."
    };

    /// <summary>One answer from a provider. <paramref name="Truncated"/> = it stopped because it ran out of tokens.</summary>
    private readonly record struct ProviderReply(string Text, bool Truncated);

    private static string Snippet(string body) => body[..Math.Min(100, body.Length)];

    /// <summary>
    /// Runs a provider call with the short answer budget. Reasoning models (GPT-6, Claude Opus 5.5, Gemini 3.x, …)
    /// spend part of the token limit on hidden thinking; when that leaves no visible answer we retry once with
    /// extra room, and remember it for that model so the next calls go straight to the bigger budget.
    /// </summary>
    private async Task<ProviderReply> CompleteAsync(int answerTokens, Func<int, Task<ProviderReply>> call)
    {
        var generation = Interlocked.Read(ref _profileGeneration);
        var key = $"{_provider}|{Model}";
        var hasRoom = _needsThinkingRoom.ContainsKey(key);

        var reply = await call(hasRoom ? answerTokens + ThinkingTokens : answerTokens);
        if (generation != Interlocked.Read(ref _profileGeneration)) return new ProviderReply("", false);
        if (string.IsNullOrWhiteSpace(reply.Text) && reply.Truncated && !hasRoom)
        {
            _needsThinkingRoom[key] = true;
            reply = await call(answerTokens + ThinkingTokens);
        }
        return reply;
    }

    private async Task<string> CompleteTextAsync(int answerTokens, Func<int, Task<ProviderReply>> call)
    {
        var reply = await CompleteAsync(answerTokens, call);
        return string.IsNullOrWhiteSpace(reply.Text)
            ? L.Get("chat.empty_reply", ProviderLabel(_provider), Model)
            : reply.Text;
    }

    private Task<ProviderReply> CallOpenAiAsync(string systemPrompt, List<ChatMessage> history, int maxTokens) =>
        // max_completion_tokens is what current OpenAI models want (reasoning models reject max_tokens);
        // temperature is left out — reasoning models reject it, so every model gets its provider default.
        CallChatCompletionsAsync("OpenAI", $"{AiModelCatalog.OpenAiBase}/chat/completions", "max_completion_tokens",
            systemPrompt, history, maxTokens, null);

    private Task<ProviderReply> CallOpenRouterAsync(string systemPrompt, List<ChatMessage> history, int maxTokens) =>
        CallChatCompletionsAsync("OpenRouter", $"{AiModelCatalog.OpenRouterBase}/chat/completions", "max_tokens",
            systemPrompt, history, maxTokens,
            req =>
            {
                // Optional: tells OpenRouter which app this is (shown in their app rankings).
                req.Headers.Add("HTTP-Referer", "https://pitcrewdrive.nl");
                req.Headers.Add("X-OpenRouter-Title", "PitCrew");
            });

    /// <summary>The OpenAI "chat completions" format, which OpenRouter speaks as well.</summary>
    private async Task<ProviderReply> CallChatCompletionsAsync(
        string providerName, string url, string tokenParam,
        string systemPrompt, List<ChatMessage> history, int maxTokens, Action<HttpRequestMessage>? decorate)
    {
        var messages = new List<object> { new { role = "system", content = systemPrompt } };
        messages.AddRange(history.Select(m => new { role = m.Role, content = m.Content }));

        var request = new Dictionary<string, object>
        {
            ["model"] = Model,
            ["messages"] = messages,
            [tokenParam] = maxTokens
        };
        var json = JsonSerializer.Serialize(request, _jsonOptions);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url);
        httpRequest.Headers.Add("Authorization", $"Bearer {_apiKey}");
        decorate?.Invoke(httpRequest);
        httpRequest.Content = new StringContent(json, Encoding.UTF8, "application/json");

        var response = await _client.SendAsync(httpRequest);
        var responseJson = await response.Content.ReadAsStringAsync();
        Usage.Add(responseJson);

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new HttpRequestException("Rate limited", null, response.StatusCode);
        if (!response.IsSuccessStatusCode)
            return new(L.Get("chat.provider_error", providerName, response.StatusCode, Snippet(responseJson)), false);

        using var doc = JsonDocument.Parse(responseJson);
        var root = doc.RootElement;

        // OpenRouter can report an upstream failure as a 200 with an "error" object and no choices.
        if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
            return root.TryGetProperty("error", out var err)
                ? new(L.Get("chat.provider_error", providerName, response.StatusCode, Snippet(err.GetRawText())), false)
                : new("", false);

        var choice = choices[0];
        var text = choice.TryGetProperty("message", out var msg) && msg.TryGetProperty("content", out var content)
                   && content.ValueKind == JsonValueKind.String
            ? content.GetString() ?? "" : "";
        var truncated = choice.TryGetProperty("finish_reason", out var reason) && reason.GetString() == "length";
        return new(text, truncated);
    }

    private async Task<ProviderReply> CallAnthropicAsync(string systemPrompt, List<ChatMessage> history, int maxTokens)
    {
        var messages = history.Select(m => new { role = m.Role, content = m.Content }).ToList();

        var request = new { model = Model, max_tokens = maxTokens, system = systemPrompt, messages };
        var json = JsonSerializer.Serialize(request, _jsonOptions);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"{AiModelCatalog.AnthropicBase}/messages");
        httpRequest.Headers.Add("x-api-key", _apiKey);
        httpRequest.Headers.Add("anthropic-version", "2023-06-01");
        httpRequest.Content = new StringContent(json, Encoding.UTF8, "application/json");

        var response = await _client.SendAsync(httpRequest);
        var responseJson = await response.Content.ReadAsStringAsync();
        Usage.Add(responseJson);

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new HttpRequestException("Rate limited", null, response.StatusCode);
        if (!response.IsSuccessStatusCode)
            return new(L.Get("chat.provider_error", "Anthropic", response.StatusCode, Snippet(responseJson)), false);

        using var doc = JsonDocument.Parse(responseJson);
        var root = doc.RootElement;

        // Current models can lead with a "thinking" block, so the answer is not always content[0]:
        // gather the text blocks instead.
        var text = new StringBuilder();
        if (root.TryGetProperty("content", out var blocks) && blocks.ValueKind == JsonValueKind.Array)
            foreach (var block in blocks.EnumerateArray())
                if (block.TryGetProperty("type", out var type) && type.GetString() == "text"
                    && block.TryGetProperty("text", out var t))
                    text.Append(t.GetString());

        var truncated = root.TryGetProperty("stop_reason", out var stop) && stop.GetString() == "max_tokens";
        return new(text.ToString(), truncated);
    }

    private async Task<ProviderReply> CallGeminiAsync(string systemPrompt, List<ChatMessage> history, int maxTokens)
    {
        var contents = history.Select(m => new
        {
            role = m.Role == "assistant" ? "model" : "user",
            parts = new[] { new { text = m.Content } }
        }).ToList();

        var (status, body) = await PostGeminiAsync(systemPrompt, contents, maxTokens);

        if (status == HttpStatusCode.TooManyRequests)
            throw new HttpRequestException("Rate limited", null, status);
        if (status != HttpStatusCode.OK)
            return new(L.Get("chat.provider_error", "Gemini", status, Snippet(body)), false);

        return ParseGeminiReply(body);
    }

    private async Task<(HttpStatusCode Status, string Body)> PostGeminiAsync(string systemPrompt, object contents, int maxTokens)
    {
        // No temperature: Google recommends the default for Gemini 3, and it keeps every provider on its own default.
        var request = new
        {
            system_instruction = new { parts = new[] { new { text = systemPrompt } } },
            contents,
            generationConfig = new { maxOutputTokens = maxTokens }
        };

        var json = JsonSerializer.Serialize(request, _jsonOptions);
        var url = $"{AiModelCatalog.GeminiBase}/models/{Uri.EscapeDataString(Model)}:generateContent";

        // The key goes in a header rather than the URL, so it cannot end up in logs or error messages.
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url);
        httpRequest.Headers.Add("x-goog-api-key", _apiKey);
        httpRequest.Content = new StringContent(json, Encoding.UTF8, "application/json");

        var response = await _client.SendAsync(httpRequest);
        var body = await response.Content.ReadAsStringAsync();
        Usage.Add(body);
        return (response.StatusCode, body);
    }

    private static ProviderReply ParseGeminiReply(string body)
    {
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("candidates", out var candidates) || candidates.GetArrayLength() == 0)
            return new("", false);

        // When thinking eats the whole budget Gemini returns a candidate with no content/parts at all,
        // so nothing here may assume they exist. Thinking summaries ("thought") are not part of the answer.
        var candidate = candidates[0];
        var text = new StringBuilder();
        if (candidate.TryGetProperty("content", out var content) && content.TryGetProperty("parts", out var parts))
            foreach (var part in parts.EnumerateArray())
            {
                if (part.TryGetProperty("thought", out var thought) && thought.ValueKind == JsonValueKind.True) continue;
                if (part.TryGetProperty("text", out var t)) text.Append(t.GetString());
            }

        var truncated = candidate.TryGetProperty("finishReason", out var finish) && finish.GetString() == "MAX_TOKENS";
        return new(text.ToString(), truncated);
    }

    /// <summary>
    /// Send a message with an image to Gemini.
    /// </summary>
    public async Task<string> ChatWithImageAsync(string persona, string prompt, byte[] imageBytes, string? raceContext = null)
    {
        if (_provider != "gemini") return "Gemini provider not configured.";
        if (string.IsNullOrEmpty(_apiKey)) return "Gemini API key missing.";

        // Build system prompt: custom prompt overrides default
        string lang = L.Lang;
        var systemPrompt = WithOwnVoice(WithCommentaryRole(persona, WithPersonality(persona,
            _customPrompts.TryGetValue(persona, out var custom) ? custom : GetDefaultPrompt(persona, lang))));
        systemPrompt += "\n\n" + LanguageInstruction(lang);
        if (raceContext != null) systemPrompt += "\n\nCONTEXT:\n" + raceContext;

        var base64Image = Convert.ToBase64String(imageBytes);

        var contents = new[]
        {
            new
            {
                role = "user",
                parts = new object[]
                {
                    new { text = prompt },
                    new { inline_data = new { mime_type = "image/jpeg", data = base64Image } }
                }
            }
        };

        try
        {
            // The caller only speaks answers that do not start with "Error" / contain "failed", so keep these messages in English.
            string? failure = null;
            var reply = await CompleteAsync(250, async n =>
            {
                var (status, body) = await PostGeminiAsync(systemPrompt, contents, n);
                if (status != HttpStatusCode.OK)
                {
                    failure = $"Error from Gemini: {status}\n{body}";
                    return new ProviderReply("", false);
                }
                return ParseGeminiReply(body);
            });

            if (failure != null) return failure;
            if (string.IsNullOrWhiteSpace(reply.Text)) return "Error from Gemini: empty response";
            var result = reply.Text;

            // Add to history (without image for now to keep history lean)
            if (_conversations.TryGetValue(persona, out var history))
            {
                history.Add(new ChatMessage("user", prompt + " [Image sent]"));
                history.Add(new ChatMessage("assistant", result));
                while (history.Count > 20) history.RemoveAt(0);
            }

            return result;
        }
        catch (Exception ex)
        {
            return $"Gemini multimodal call failed: {ex.Message}";
        }
    }

    /// <summary>
    /// Loads the Ollama model into the server's memory ahead of the first line and asks it to stay there. A cold start on
    /// the model server (Megatron, 1 November 2026: 65 s to load, two minutes to the first answer) would make the first calm
    /// moment of a session miss its line; warm, a short line takes well under a second. An empty prompt only loads the model.
    /// Nothing happens for another provider; a failure is logged and swallowed (the server may simply be off).
    /// </summary>
    public async Task WarmUpOllamaAsync(CancellationToken ct = default)
    {
        if (_provider != AiModelCatalog.Ollama || string.IsNullOrWhiteSpace(_ollamaModel)) return;
        try
        {
            var json = JsonSerializer.Serialize(new { model = _ollamaModel, prompt = "", keep_alive = "30m" }, _jsonOptions);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var response = await _client.PostAsync($"{_ollamaUrl}/api/generate", content, ct);
            System.Diagnostics.Debug.WriteLine($"[AiChat] Ollama warm-up {_ollamaModel} at {_ollamaUrl}: {(int)response.StatusCode}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            System.Diagnostics.Debug.WriteLine($"[AiChat] Ollama warm-up failed: {ex.Message}");
        }
    }

    private async Task<string> CallOllamaAsync(string systemPrompt, List<ChatMessage> history)
    {
        var messages = new List<object> { new { role = "system", content = systemPrompt } };
        messages.AddRange(history.Select(m => new { role = m.Role, content = m.Content }));

        var request = new { model = _ollamaModel, messages, stream = true, think = false };
        var json = JsonSerializer.Serialize(request, _jsonOptions);
        var content = new StringContent(json, Encoding.UTF8, "application/json");

        // Use ResponseHeadersRead so timeout only applies to first byte, not full generation
        var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"{_ollamaUrl}/api/chat") { Content = content };
        var response = await _client.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead);

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new HttpRequestException("Rate limited", null, response.StatusCode);
        if (!response.IsSuccessStatusCode)
        {
            var errorJson = await response.Content.ReadAsStringAsync();
            return L.Get("chat.provider_error", "Ollama", response.StatusCode, errorJson[..Math.Min(100, errorJson.Length)]);
        }

        Usage.Add(null);
        // Stream tokens: each line is a JSON object with message.content
        var result = new System.Text.StringBuilder();
        using var stream = await response.Content.ReadAsStreamAsync();
        using var reader = new System.IO.StreamReader(stream);

        while (await reader.ReadLineAsync() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var (tokensIn, tokensOut) = Ai.AiUsage.Read(line);   // the last line of the stream says what it cost
                Usage.AddTokens(tokensIn, tokensOut);
                if (doc.RootElement.TryGetProperty("message", out var msg) &&
                    msg.TryGetProperty("content", out var token))
                {
                    result.Append(token.GetString());
                }
            }
            catch (JsonException)
            {
                // Skip malformed lines
            }
        }

        return result.ToString();
    }

    /// <summary>
    /// Run a direct analysis of race data (bypasses chat)
    /// </summary>
    public async Task<string> AnalyzeDataAsync(string persona, string dataSummary, string? raceContext = null)
    {
        var prompt = L.Get("chat.analyze_data_prompt", dataSummary);
        return await ChatAsync(persona, prompt, raceContext);
    }

    /// <summary>
    /// Save AI settings to JSON file
    /// </summary>
    public async Task SaveSettingsAsync(string filepath, Dictionary<string, CoachVoiceConfig>? coachVoices = null)
    {
        var settings = new AiSettings
        {
            Provider = _provider,
            ApiKey = ApiKeyProtector.Protect(_apiKey),
            Model = string.IsNullOrWhiteSpace(_model) ? null : _model,
            OllamaUrl = _ollamaUrl,
            OllamaModel = _ollamaModel,
            CoachVoices = coachVoices,
            TtsProvider = TtsProvider,
            CalmLines = CalmLines ? true : null,
            TalkBackAi = TalkBackAi ? null : false,
            ElevenLabsApiKey = string.IsNullOrEmpty(ElevenLabsApiKey) ? null : ApiKeyProtector.Protect(ElevenLabsApiKey),
            ElevenLabsVoices = ElevenLabsVoices.Count > 0 ? ElevenLabsVoices : null,
            CustomTtsApiUrl = string.IsNullOrEmpty(CustomTtsApiUrl) ? null : CustomTtsApiUrl,
            CustomTtsApiKey = string.IsNullOrEmpty(CustomTtsApiKey) ? null : ApiKeyProtector.Protect(CustomTtsApiKey),
            CustomTtsModel = string.IsNullOrEmpty(CustomTtsModel) ? null : CustomTtsModel,
            CustomTtsPreset = CustomTtsPreset != "huggingface" ? CustomTtsPreset : null,
            CustomTtsVoices = CustomTtsVoices.Count > 0 ? CustomTtsVoices : null
        };
        var json = JsonSerializer.Serialize(settings, _jsonOptions);
        // Capture before waiting: a profile reset must not rewrite an already queued save with cleared secrets.
        await _settingsWrites.WaitAsync();
        var temporary = filepath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var file = new FileStream(temporary, options))
            await using (var writer = new StreamWriter(file))
                await writer.WriteAsync(json);
            File.Move(temporary, filepath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            finally { _settingsWrites.Release(); }
        }
    }

    /// <summary>
    /// Load AI settings from JSON file
    /// </summary>
    public async Task<bool> LoadSettingsAsync(string filepath, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(filepath)) return false;
        try
        {
            var json = await File.ReadAllTextAsync(filepath, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return RestoreSettingsJson(json);
        }
        catch (OperationCanceledException) { throw; }
        catch { return false; }
    }

    // The desktop prepares one profile's saved JSON before atomically changing identities.
    internal bool RestoreSettingsJson(string json)
    {
        try
        {
            var settings = JsonSerializer.Deserialize<AiSettings>(json, _jsonOptions);
            if (settings != null)
            {
                Configure(settings.Provider ?? "none", ApiKeyProtector.Unprotect(settings.ApiKey ?? ""), settings.OllamaUrl, settings.OllamaModel, settings.Model);
                LoadedCoachVoices = settings.CoachVoices;

                // Backward compatibility: if CoachVoices failed to deserialize (old string format),
                // try parsing manually
                if (LoadedCoachVoices == null)
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(json);
                        if (doc.RootElement.TryGetProperty("CoachVoices", out var cv) ||
                            doc.RootElement.TryGetProperty("coachVoices", out cv))
                        {
                            LoadedCoachVoices = new Dictionary<string, CoachVoiceConfig>();
                            foreach (var prop in cv.EnumerateObject())
                            {
                                if (prop.Value.ValueKind == JsonValueKind.String)
                                {
                                    // Old format: "Jack": "en_US-lessac-medium.onnx"
                                    LoadedCoachVoices[prop.Name] = new CoachVoiceConfig
                                    {
                                        ModelFile = prop.Value.GetString() ?? ""
                                    };
                                }
                            }
                        }
                    }
                    catch { }
                }

                // Load ElevenLabs TTS settings
                TtsProvider = settings.TtsProvider ?? "piper";
                CalmLines = settings.CalmLines == true;
                TalkBackAi = settings.TalkBackAi != false;
                ElevenLabsApiKey = ApiKeyProtector.Unprotect(settings.ElevenLabsApiKey ?? "");
                ElevenLabsVoices = settings.ElevenLabsVoices ?? new();

                // Load Custom API TTS settings
                CustomTtsApiUrl = settings.CustomTtsApiUrl ?? "";
                CustomTtsApiKey = ApiKeyProtector.Unprotect(settings.CustomTtsApiKey ?? "");
                CustomTtsModel = settings.CustomTtsModel ?? "";
                CustomTtsPreset = settings.CustomTtsPreset ?? "huggingface";
                CustomTtsVoices = settings.CustomTtsVoices ?? new();

                return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>Remove every secret, prompt and conversation belonging to the previous local account.</summary>
    public void ResetProfileSettings()
    {
        Interlocked.Increment(ref _profileGeneration);
        _client.CancelPendingRequests();
        Configure("none", "", "http://localhost:11434", "llama3", "");
        _customPrompts.Clear();
        foreach (var history in _conversations.Values) history.Clear();
        LoadedCoachVoices = null;
        TtsProvider = "piper";
        CalmLines = false;
        TalkBackAi = true;
        ElevenLabsApiKey = "";
        ElevenLabsVoices.Clear();
        CustomTtsApiUrl = "";
        CustomTtsApiKey = "";
        CustomTtsModel = "";
        CustomTtsPreset = "huggingface";
        CustomTtsVoices.Clear();
    }

    public void Dispose()
    {
        _client.Dispose();
        GC.SuppressFinalize(this);
    }
}

public record ChatMessage(string Role, string Content);

public class AiSettings
{
    public string? Provider { get; set; }
    public string? ApiKey { get; set; }
    public string? Model { get; set; }   // cloud providers; null = provider default (settings saved before this existed have none)
    public string? OllamaUrl { get; set; }
    public string? OllamaModel { get; set; }
    public Dictionary<string, CoachVoiceConfig>? CoachVoices { get; set; }

    // ElevenLabs TTS settings
    public string? TtsProvider { get; set; }  // "piper", "elevenlabs", or "customapi"
    public bool? CalmLines { get; set; }      // Jack's AI lines in calm moments; null (older files) = off
    public bool? TalkBackAi { get; set; }     // talk-back questions the rules don't know, to the AI; null = on
    public string? ElevenLabsApiKey { get; set; }
    public Dictionary<string, string>? ElevenLabsVoices { get; set; }  // coach → voice_id

    // Custom API TTS settings
    public string? CustomTtsApiUrl { get; set; }
    public string? CustomTtsApiKey { get; set; }
    public string? CustomTtsModel { get; set; }
    public string? CustomTtsPreset { get; set; }
    public Dictionary<string, string>? CustomTtsVoices { get; set; }  // coach → voice/speaker
}

public class CoachVoiceConfig
{
    public string ModelFile { get; set; } = "";
    public float Speed { get; set; } = 1.0f;
    public float Pitch { get; set; } = 1.0f;
}
