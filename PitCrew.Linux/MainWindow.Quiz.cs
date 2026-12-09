using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private Action? _quizOpen;
    private Func<string, object?[], Task<JsonElement?>>? _quizFixture;
    private static readonly HttpClient QuizImages = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10) };
    private sealed record QuizCountry(string Code, string Fallback)
    {
        public override string ToString()
        {
            var key = "ui.quiz.country_" + Code.ToLowerInvariant(); var label = L.Get(key);
            return label == key ? Fallback : label;
        }
    }
    private sealed record QuizStartResult(JsonElement? Data, string? Language);
    private static async Task<QuizStartResult> QuizStartWithFallback(string language, Func<bool> current, Func<string?, Task<JsonElement?>> start)
    {
        var tried = new HashSet<string>();
        foreach (var candidate in new string?[] { language, "en", null })
        {
            if (!current()) return new(null, candidate);
            if (!tried.Add(candidate ?? "")) continue;
            var result = await start(candidate);
            if (!current()) return new(null, candidate);
            if (result is { ValueKind: JsonValueKind.Object }) return new(result, candidate);
        }
        return new(null, null);
    }
    private static string QuizNativeLanguage(string country) => country.ToUpperInvariant() switch
    { "NL" => "nl", "DE" => "de", "FR" => "fr", "ES" => "es", _ => "en" };
    private static string QuizText(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var p)
        ? p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : p.ValueKind == JsonValueKind.Number ? p.ToString() : "" : "";
    private static int QuizInt(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var p)
        && (p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var number) || p.ValueKind == JsonValueKind.String && int.TryParse(p.GetString(), out number)) ? number : 0;
    private static JsonElement[] QuizArray(JsonElement? value, string name) => value is { ValueKind: JsonValueKind.Object } root
        && root.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array ? array.EnumerateArray().ToArray() : [];
    private static Uri? QuizImageUri(JsonElement question)
    {
        var raw = QuizText(question, "image_full_url"); if (raw.Length == 0) raw = QuizText(question, "image_url");
        if (raw.Length == 0) return null;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
            Uri.TryCreate(new Uri("https://pit.pitcrewdrive.nl/images/quiz/"), raw.TrimStart('/'), out uri);
        return uri != null && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0
            && uri.Host is "pit.pitcrewdrive.nl" or "pitcrewdrive.nl" or "api.pitcrewdrive.nl" ? uri : null;
    }
    private static bool QuizRasterSafe(byte[] data)
    {
        try
        {
            using var encoded = SkiaSharp.SKData.CreateCopy(data);
            using var codec = SkiaSharp.SKCodec.Create(encoded);
            if (codec == null || codec.EncodedFormat is not (SkiaSharp.SKEncodedImageFormat.Png or SkiaSharp.SKEncodedImageFormat.Jpeg or SkiaSharp.SKEncodedImageFormat.Webp)) return false;
            var info = codec.Info;
            return info.Width > 0 && info.Height > 0 && info.Width <= 2048 && info.Height <= 2048 && (long)info.Width * info.Height <= 4_000_000;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException) { return false; }
    }

    private static CancellationTokenSource QuizImageDeadline(CancellationToken profile, int milliseconds = 10_000)
    {
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(profile);
        cancellation.CancelAfter(milliseconds); return cancellation;
    }
    private static Task<Bitmap?> QuizDecodeImageAsync(byte[] source, bool svg, CancellationToken token, Func<byte[], byte[]>? svgRenderer = null) => Task.Run(() =>
    {
        var bytes = source;
        if (svg && !QuizSvg.TryRasterize(bytes, out bytes, svgRenderer)) return null;
        if (!QuizRasterSafe(bytes)) return null;
        using var stream = new MemoryStream(bytes);
        return new Bitmap(stream);
    }, token);

    private Control QuizPage()
    {
        var source = new Views.WindowsSourceLayout(action => _translations.Add(action));
        Action? startAction = null, toggleAction = null, submitAction = null, cancelAction = null, restartAction = null;
        source.Clicks["QuizStart_Click"] = () => startAction?.Invoke();
        source.Clicks["QuizReportToggle_Click"] = () => toggleAction?.Invoke();
        source.Clicks["QuizReportSubmit_Click"] = () => submitAction?.Invoke();
        source.Clicks["QuizReportCancel_Click"] = () => cancelAction?.Invoke();
        source.Clicks["QuizRestart_Click"] = () => restartAction?.Invoke();
        var page = source.Build("DashContent8");
        T Get<T>(string name) where T : Control => (T)source.Named[name];
        var startPanel = Get<Control>("QuizStartPanel"); var questionPanel = Get<Control>("QuizQuestionPanel"); var resultPanel = Get<Control>("QuizResultPanel");
        var country = Get<ComboBox>("QuizCountryCombo"); var questionNumber = Get<TextBlock>("QuizQuestionNumber");
        var languageNote = Get<TextBlock>("QuizLanguageNote"); var questionText = Get<TextBlock>("QuizQuestionText");
        var signFrame = Get<Control>("QuizQuestionImageFrame"); var sign = Get<Image>("QuizQuestionImage");
        var imageError = new TextBlock { Name = "quiz_image_error", IsVisible = false, TextWrapping = TextWrapping.Wrap, FontSize = 10, Foreground = Brush.Parse("#ff6b6b") };
        var questionStack = Get<StackPanel>("QuizQuestionPanel"); questionStack.Children.Insert(questionStack.Children.IndexOf(signFrame) + 1, imageError);
        var answers = Get<StackPanel>("QuizAnswersPanel"); var reportSection = Get<Control>("QuizReportSection");
        var reportForm = Get<Control>("QuizReportForm"); var reportToggle = Get<Button>("QuizReportToggleBtn");
        var reportType = Get<ComboBox>("QuizReportTypeCombo"); var description = Get<TextBox>("QuizReportDescription");
        var confirmation = Get<TextBlock>("QuizReportConfirmation"); var resultText = Get<TextBlock>("QuizResultText");
        var resultDetails = Get<TextBlock>("QuizResultDetails"); var stats = Get<StackPanel>("QuizStatsPanel"); var board = Get<StackPanel>("QuizLeaderboardPanel");
        long generation = 0; int session = 0, index = 0; int[] questions = []; string? questionLanguage = null;
        string reportLanguage = "en"; bool busy = false, reportOpen = false, reportBusy = false, loaded = false;
        IReadOnlyList<QuizCountry> countries = [];
        JsonElement? statsData = null, boardData = null;
        CancellationTokenSource? imageRequest = null;
        bool Valid(CancellationToken token, long request) => Current(token) && request == generation;
        async Task<JsonElement?> Fetch(CancellationToken token, string action, object?[] args, Func<PitCrewApiClient, Task<JsonElement?>> call)
        {
            if (_quizFixture != null && _host.OfflineMode) return Current(token) ? await _quizFixture(action, args) : null;
            Task<JsonElement?>? pending = null;
            return _host.UseProfile(token, h => pending = call(h.Api)) ? await pending! : null;
        }
        void Panels(bool start, bool question, bool result)
        { startPanel.IsVisible = start; questionPanel.IsVisible = question; resultPanel.IsVisible = result; }
        void ClearImage()
        {
            imageRequest?.Cancel(); imageRequest?.Dispose(); imageRequest = null;
            var previous = sign.Source as IDisposable; sign.Source = null; previous?.Dispose(); signFrame.IsVisible = false; imageError.IsVisible = false;
        }
        void Info(StackPanel panel, string text) => panel.Children.Add(new TextBlock { Text = text, Foreground = Brush.Parse("#c0ffffff"), FontSize = 11, Margin = new Thickness(0, 2) });
        void RenderSidebars()
        {
            var oldCode = (country.SelectedItem as QuizCountry)?.Code;
            var oldRefresh = _refreshing; _refreshing = true;
            try { country.ItemsSource = countries.ToArray(); country.SelectedItem = countries.FirstOrDefault(c => c.Code == oldCode); }
            finally { _refreshing = oldRefresh; }
            stats.Children.Clear(); board.Children.Clear();
            if (statsData is { } summary)
            {
                var perCountry = QuizArray(summary, "country_stats");
                var total = perCountry.Length > 0 ? perCountry.Sum(c => QuizInt(c, "total_sessions")) : QuizInt(summary, "total_quizzes");
                var correct = perCountry.Length > 0 ? perCountry.Sum(c => QuizInt(c, "total_correct")) : QuizInt(summary, "total_correct");
                var answered = perCountry.Sum(c => QuizInt(c, "total_questions_answered"));
                var avg = answered > 0 ? correct * 100d / answered : 0;
                Info(stats, L.Get("ui.quiz.stats_quizzes", total)); Info(stats, L.Get("ui.quiz.stats_correct", correct)); Info(stats, L.Get("ui.quiz.stats_avg", avg.ToString("F1", L.Culture)));
            }
            else Info(stats, L.Get("ui.leaderboard.no_data"));
            var rows = QuizArray(boardData, "leaderboard"); var rank = 0;
            foreach (var row in rows.Take(10)) { rank++; Info(board, L.Get("ui.leaderboard.points_line", rank, QuizText(row, "username"), QuizInt(row, "best_score").ToString("N0", L.Culture))); }
            if (rank == 0) Info(board, L.Get("ui.leaderboard.no_quiz_scores"));
        }
        async Task LoadOverview(CancellationToken token)
        {
            var request = generation;
            if ((_host.OfflineMode || !_host.Api.IsLoggedIn) && _quizFixture == null)
            {
                Panels(false, false, true); resultText.Text = L.Get("ui.quiz.login_prompt"); resultDetails.Text = ""; return;
            }
            var countryTask = Fetch(token, "countries", [], a => a.GetQuizCountriesAsync());
            var statsTask = Fetch(token, "stats", [], a => a.GetQuizStatsAsync());
            var boardTask = Fetch(token, "leaderboard", [], a => a.GetQuizLeaderboardAsync());
            await Task.WhenAll(countryTask, statsTask, boardTask);
            if (!Valid(token, request)) return;
            var response = await countryTask;
            var rows = response is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray().ToArray() : QuizArray(response, "countries");
            countries = rows.Select(c => new QuizCountry(QuizText(c, "code"), QuizText(c, "name_en"))).Where(c => c.Code.Length > 0).ToArray();
            statsData = await statsTask; boardData = await boardTask; loaded = true; RenderSidebars();
            if (session == 0) Panels(true, false, false);
        }
        async Task ShowImage(CancellationToken token, long request, int questionIndex, JsonElement data)
        {
            ClearImage(); var uri = QuizImageUri(data);
            void Failed() { if (Valid(token, request) && questionIndex == index) { imageError.Text = L.Get("ui.quiz.error", L.Get("x.wrong_picture")); imageError.IsVisible = true; } }
            if (uri == null) { if (QuizText(data, "image_full_url").Length > 0 || QuizText(data, "image_url").Length > 0) Failed(); return; }
            if (_host.OfflineMode) return;
            imageRequest = QuizImageDeadline(token); var imageToken = imageRequest.Token;
            try
            {
                using var response = await QuizImages.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, imageToken);
                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is > 4_000_000) { Failed(); return; }
                await using var stream = await response.Content.ReadAsStreamAsync(imageToken);
                using var bytes = new MemoryStream(); var buffer = new byte[16384]; int count;
                while ((count = await stream.ReadAsync(buffer, imageToken)) > 0)
                { if (bytes.Length + count > 4_000_000) { Failed(); return; } bytes.Write(buffer, 0, count); }
                if (!Valid(token, request) || questionIndex != index) return;
                var dataBytes = bytes.ToArray();
                var prefix = Encoding.UTF8.GetString(dataBytes, 0, Math.Min(256, dataBytes.Length)).TrimStart('\uFEFF', ' ', '\n', '\r', '\t');
                var svg = uri.AbsolutePath.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) || prefix.StartsWith("<", StringComparison.Ordinal);
                var bitmap = await QuizDecodeImageAsync(dataBytes, svg, imageToken);
                if (!Valid(token, request) || imageToken.IsCancellationRequested || questionIndex != index) { bitmap?.Dispose(); return; }
                if (bitmap == null) { Failed(); return; }
                ClearImage(); sign.Source = bitmap; signFrame.IsVisible = true;
            }
            catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException or DllNotFoundException or EntryPointNotFoundException or InvalidOperationException or ArgumentException) { Failed(); }
        }
        async Task Complete(CancellationToken token, long request)
        {
            var response = await Fetch(token, "complete", [session], a => a.CompleteQuizAsync(session));
            if (!Valid(token, request)) return;
            if (response is not { ValueKind: JsonValueKind.Object } result)
            {
                answers.Children.Clear(); answers.Children.Add(Button("x.refresh", () => _ = Guarded(t => Complete(t, request))));
                SetStatus(L.Get("ui.quiz.error", L.Get("ui.error.unknown"))); return;
            }
            var correct = QuizInt(result, "correct_answers"); var total = QuizInt(result, "total_questions");
            double percentage = result.TryGetProperty("score_percentage", out var score) && score.ValueKind == JsonValueKind.Number && score.TryGetDouble(out var n) ? n : total > 0 ? correct * 100d / total : 0;
            bool passed = result.TryGetProperty("passed", out var p) && p.ValueKind is JsonValueKind.True or JsonValueKind.False ? p.GetBoolean() : percentage >= 70;
            Panels(false, false, true); ClearImage(); resultText.Text = L.Get("ui.quiz.score", correct, total);
            resultDetails.Text = L.Get(passed ? "ui.quiz.result_passed" : "ui.quiz.result_failed", percentage.ToString("F0", L.Culture));
        }
        async Task ShowQuestion(CancellationToken token, long request)
        {
            if (!Valid(token, request)) return;
            if (index >= questions.Length) { await Complete(token, request); return; }
            ClearImage();
            var selected = index;
            var data = await Fetch(token, "question", [questions[selected], questionLanguage], a => a.GetQuizQuestionAsync(questions[selected], questionLanguage));
            if (!Valid(token, request) || selected != index) return;
            Panels(false, true, false); reportOpen = reportBusy = false; reportSection.IsVisible = reportForm.IsVisible = confirmation.IsVisible = false;
            ClearImage(); answers.Children.Clear();
            questionNumber.Text = L.Get("ui.quiz.question_number", index + 1, questions.Length);
            if (data is not { ValueKind: JsonValueKind.Object } question)
            {
                questionText.Text = L.Get("ui.error.unknown"); answers.Children.Add(Button("x.refresh", () => _ = Guarded(t => ShowQuestion(t, request)))); return;
            }
            questionText.Text = QuizText(question, "question");
            _ = ShowImage(token, request, selected, question);
            var options = QuizArray(question, "options"); if (options.Length == 0) options = QuizArray(question, "answers");
            foreach (var option in options)
            {
                var key = QuizText(option, "key"); if (key.Length == 0) key = QuizText(option, "id");
                if (key.Length == 0) continue;
                var answerKey = key;
                var button = new Button { Content = new TextBlock { Text = key + ". " + QuizText(option, "text"), TextWrapping = TextWrapping.Wrap }, Tag = key,
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                    Background = Brush.Parse("#15ffffff"), BorderBrush = Brush.Parse("#30ffffff"), BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 8), Margin = new Thickness(0, 3) };
                button.Click += (_, _) => _ = Guarded(t => Answer(t, request, selected, answerKey, button)); answers.Children.Add(button);
            }
        }
        async Task Advance(CancellationToken token, long request, int selected)
        {
            try
            {
                await Task.Delay(4000, token);
                while (Valid(token, request) && selected == index && (reportOpen || reportBusy)) await Task.Delay(200, token);
                if (!Valid(token, request) || selected != index) return;
                index++; await ShowQuestion(token, request);
            }
            catch (OperationCanceledException) { }
        }
        async Task Answer(CancellationToken token, long request, int selected, string key, Button picked)
        {
            if (busy || !Valid(token, request) || selected != index) return;
            busy = true; foreach (var button in answers.Children.OfType<Button>()) button.IsEnabled = false;
            picked.BorderBrush = Brush.Parse("#6c5ce7"); picked.Background = Brush.Parse("#2a2a4a");
            try
            {
                var result = await Fetch(token, "answer", [session, questions[selected], key], a => a.AnswerQuizAsync(session, questions[selected], key));
                if (!Valid(token, request) || selected != index) return;
                if (result is not { ValueKind: JsonValueKind.Object } answer)
                {
                    foreach (var button in answers.Children.OfType<Button>()) button.IsEnabled = true;
                    SetStatus(L.Get("ui.quiz.error", L.Get("ui.error.unknown"))); return;
                }
                var correctKey = QuizText(answer, "correct_answer");
                bool correct = answer.TryGetProperty("correct", out var c) && c.ValueKind == JsonValueKind.True;
                foreach (var button in answers.Children.OfType<Button>())
                {
                    if ((string?)button.Tag == correctKey || ReferenceEquals(button, picked) && correct)
                    { button.BorderBrush = Brush.Parse("#4ecdc4"); button.Background = Brush.Parse("#1a3a3a"); }
                    else if (ReferenceEquals(button, picked)) { button.BorderBrush = Brush.Parse("#e63946"); button.Background = Brush.Parse("#3a1a1a"); }
                }
                var explanation = QuizText(answer, "explanation"); if (explanation.Length > 0) Info(answers, "💡 " + explanation);
                reportSection.IsVisible = true; reportForm.IsVisible = confirmation.IsVisible = false; reportToggle.IsVisible = true;
                _ = Advance(token, request, selected);
            }
            finally { if (Valid(token, request)) busy = false; }
        }
        async Task Start(CancellationToken token)
        {
            if (busy || ((_host.OfflineMode || !_host.Api.IsLoggedIn) && _quizFixture == null) || country.SelectedItem is not QuizCountry chosen) return;
            busy = true; var request = ++generation;
            try
            {
                var answer = await QuizStartWithFallback(L.Lang, () => Valid(token, request), lang => Fetch(token, "start", [chosen.Code, lang], a => a.StartQuizAsync(chosen.Code, null, lang)));
                if (!Valid(token, request)) return;
                if (answer.Data is not { } data) { SetStatus(L.Get("ui.quiz.error", L.Get("ui.error.unknown"))); return; }
                session = QuizInt(data, "session_id"); if (session <= 0) session = QuizInt(data, "quiz_id");
                questions = QuizArray(data, "question_ids").Where(q => q.ValueKind == JsonValueKind.Number && q.TryGetInt32(out _)).Select(q => q.GetInt32()).ToArray();
                if (session <= 0 || questions.Length == 0) { session = 0; SetStatus(L.Get("ui.quiz.error", L.Get("ui.error.unknown"))); return; }
                questionLanguage = answer.Language; reportLanguage = questionLanguage ?? QuizNativeLanguage(chosen.Code);
                languageNote.IsVisible = questionLanguage != L.Lang;
                languageNote.Text = L.Get(questionLanguage == "en" ? "ui.quiz.language_fallback_en" : "ui.quiz.language_fallback_native");
                index = 0; await ShowQuestion(token, request);
            }
            finally { if (Valid(token, request)) busy = false; }
        }
        async Task Report(CancellationToken token)
        {
            if (!reportOpen || reportBusy || index >= questions.Length) return;
            reportBusy = true; var request = generation; var selected = index;
            var kind = (reportType.SelectedItem as Views.WindowsSourceChoice)?.Tag?.ToString() ?? "other";
            try
            {
                var response = await Fetch(token, "report", [questions[selected], kind, description.Text?.Trim() ?? "", reportLanguage], a => a.ReportQuizQuestionAsync(questions[selected], kind, description.Text?.Trim() ?? "", reportLanguage));
                if (!Valid(token, request) || selected != index) return;
                reportForm.IsVisible = false; confirmation.IsVisible = true;
                confirmation.Text = L.Get(response is { ValueKind: JsonValueKind.Object } result && result.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.True ? "ui.quiz.report_thanks" : "ui.quiz.report_failed");
                await Task.Delay(1500, token);
            }
            finally { if (Valid(token, request) && selected == index) { reportBusy = false; reportOpen = false; } }
        }
        startAction = () => _ = Guarded(Start);
        toggleAction = () => { reportOpen = true; reportForm.IsVisible = true; reportToggle.IsVisible = false; confirmation.IsVisible = false; description.Text = ""; reportType.SelectedIndex = 0; };
        submitAction = () => _ = Guarded(Report);
        cancelAction = () => { if (reportBusy) return; reportOpen = false; reportForm.IsVisible = false; reportToggle.IsVisible = true; };
        restartAction = () => { generation++; session = 0; questions = []; index = 0; busy = reportOpen = reportBusy = false; ClearImage(); Panels(true, false, false); };
        reportType.SelectedIndex = 0;
        _quizOpen = () => { if (!loaded && !_closing) _ = Guarded(LoadOverview); };
        _translations.Add(() => { RenderSidebars(); if (session > 0 && index < questions.Length) questionNumber.Text = L.Get("ui.quiz.question_number", index + 1, questions.Length); });
        _profileRefresh.Add(() =>
        {
            generation++; session = 0; questions = []; index = 0; busy = reportOpen = reportBusy = loaded = false;
            questionLanguage = null; countries = []; statsData = boardData = null; ClearImage(); answers.Children.Clear(); description.Text = "";
            reportSection.IsVisible = reportForm.IsVisible = confirmation.IsVisible = false;
            resultText.Text = resultDetails.Text = ""; country.ItemsSource = null; stats.Children.Clear(); board.Children.Clear();
            Panels(true, false, false);
            if (_dashboardExpanded && _dashboardRoute == "quiz") _ = Guarded(LoadOverview);
        });
        Closed += (_, _) => { generation++; ClearImage(); };
        return new ScrollViewer { Content = page };
    }
    private async Task SmokeQuizAsync(Action<string, bool> check)
    {
        var attempted = new List<string>(); bool current = true;
        using var fakeStart = JsonDocument.Parse("{\"session_id\":3,\"question_ids\":[5]}");
        var fallback = await QuizStartWithFallback("nl", () => current, language =>
        {
            attempted.Add(language ?? "native");
            return Task.FromResult<JsonElement?>(language == "en" ? fakeStart.RootElement : null);
        });
        check("quiz_language_fallback", fallback.Language == "en" && attempted.SequenceEqual(["nl", "en"]));
        attempted.Clear();
        var cancelled = await QuizStartWithFallback("nl", () => current, language =>
        { attempted.Add(language ?? "native"); current = false; return Task.FromResult<JsonElement?>(null); });
        check("quiz_old_profile_stops_fallback", cancelled.Data == null && attempted.Count == 1);
        using var goodImage = JsonDocument.Parse("{\"image_url\":\"nl/zone_30.svg\"}");
        using var badImage = JsonDocument.Parse("{\"image_full_url\":\"http://127.0.0.1:5000/a.svg\"}");
        using var badHost = JsonDocument.Parse("{\"image_full_url\":\"https://pit.pitcrewdrive.nl.evil.example/x.svg\"}");
        check("quiz_image_hosts_restricted", QuizImageUri(goodImage.RootElement)?.Host == "pit.pitcrewdrive.nl" && QuizImageUri(badImage.RootElement) == null && QuizImageUri(badHost.RootElement) == null);
        var safeSvg = Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 10 10'><rect width='10' height='10'/></svg>");
        var remoteSvg = Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg'><image href='file:///etc/passwd'/></svg>");
        var cssSvg = Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg'><rect fill='url(https://example.com/x)'/></svg>");
        var hugeSvg = Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 999999 1'/>");
        check("quiz_svg_rejects_external_and_large", !QuizSvg.TryRasterize(remoteSvg, out _) && !QuizSvg.TryRasterize(cssSvg, out _) && !QuizSvg.TryRasterize(hugeSvg, out _));
        var ordinaryText = Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg'><text>Burlington</text></svg>");
        check("quiz_svg_accepts_ordinary_text", QuizSvg.TryRasterize(ordinaryText, out _, _ => [1]));
        var gradient = Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg'><defs><linearGradient id='g'><stop offset='0'/></linearGradient></defs><rect fill=\"url('#g')\"/></svg>");
        check("quiz_svg_accepts_quoted_local_gradient", QuizSvg.TryRasterize(gradient, out _, _ => [1]));
        var longPath = Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg'><path d='" + new string('L', 2000) + "'/></svg>");
        var filter = Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg'><filter id='f'/></svg>");
        check("quiz_svg_bounds_path_and_filter_complexity", !QuizSvg.TryRasterize(longPath, out _) && !QuizSvg.TryRasterize(filter, out _));
        using (var timeout = QuizImageDeadline(CancellationToken.None, 30))
        { await Task.Delay(100); check("quiz_image_body_has_deadline", timeout.IsCancellationRequested); }
        using (var previousImage = QuizImageDeadline(CancellationToken.None))
        { previousImage.Cancel(); check("quiz_old_image_cancelled", previousImage.IsCancellationRequested); }
        check("quiz_svg_png_limit_is_separate", QuizSvg.PngOutputWithinLimit(32_769) && QuizSvg.PngOutputWithinLimit(1_000_000) && !QuizSvg.PngOutputWithinLimit(1_000_001));
        check("quiz_svg_missing_native_is_reported", !QuizSvg.TryRasterize(safeSvg, out _, _ => throw new DllNotFoundException()));
        var svgRendered = QuizSvg.TryRasterize(safeSvg, out var png);
        check("quiz_svg_native_render", svgRendered && QuizRasterSafe(png));
        var uiThread = Environment.CurrentManagedThreadId; var workerThread = 0;
        using var decoded = await QuizDecodeImageAsync(safeSvg, true, CancellationToken.None, _ => { workerThread = Environment.CurrentManagedThreadId; return png; });
        check("quiz_svg_decodes_off_ui_thread", decoded != null && workerThread != 0 && workerThread != uiThread);
        check("quiz_raster_rejects_invalid", !QuizRasterSafe([1, 2, 3]));
        var oversizedPng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/a+kAAAAASUVORK5CYII=");
        oversizedPng[16] = 0; oversizedPng[17] = 1; oversizedPng[18] = 0; oversizedPng[19] = 0;
        check("quiz_raster_rejects_excessive_dimensions", !QuizRasterSafe(oversizedPng));
        var calls = new List<string>();
        JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
        _quizFixture = (action, args) =>
        {
            calls.Add(action);
            JsonElement? result = action switch
            {
                "countries" => Json("[{\"code\":\"NL\",\"name_en\":\"Netherlands\"}]"),
                "stats" => Json("{\"country_stats\":[]}"),
                "leaderboard" => Json("{\"leaderboard\":[]}"),
                "start" => Json("{\"session_id\":8,\"question_ids\":[9]}"),
                "question" => Json("{\"question\":\"Fixture?\",\"options\":[{\"key\":\"A\",\"text\":\"Yes\"}]}"),
                "answer" => Json("{\"correct\":true,\"correct_answer\":\"A\",\"explanation\":\"OK\"}"),
                "report" => Json("{\"success\":true}"),
                "complete" => Json("{\"correct_answers\":1,\"total_questions\":1,\"score_percentage\":100,\"passed\":true}"),
                _ => null,
            };
            return Task.FromResult(result);
        };
        try
        {
            Navigate("quiz"); await Task.Delay(100);
            var page = _pages["quiz"]; var country = (ComboBox)FindNamed(page, "QuizCountryCombo")!;
            country.SelectedIndex = 0;
            var start = (StackPanel)FindNamed(page, "QuizStartPanel")!;
            start.Children.OfType<Button>().Single().RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            await Task.Delay(100);
            var answers = (StackPanel)FindNamed(page, "QuizAnswersPanel")!;
            check("quiz_fixture_loads_question", ((TextBlock)FindNamed(page, "QuizQuestionText")!).Text == "Fixture?" && answers.Children.OfType<Button>().Any());
            answers.Children.OfType<Button>().First().RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            await Task.Delay(100);
            check("quiz_fixture_submits_answer", calls.Contains("answer") && ((Control)FindNamed(page, "QuizReportSection")!).IsVisible);
            ((Button)FindNamed(page, "QuizReportToggleBtn")!).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            var form = (Border)FindNamed(page, "QuizReportForm")!;
            var reportButtons = ((StackPanel)form.Child!).Children.OfType<StackPanel>().Last().Children.OfType<Button>().ToArray();
            reportButtons[0].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            await Task.Delay(1700);
            check("quiz_fixture_sends_report", calls.Contains("report") && ((TextBlock)FindNamed(page, "QuizReportConfirmation")!).IsVisible);
            await Task.Delay(2700);
            check("quiz_fixture_completes_session", calls.Contains("complete") && ((Control)FindNamed(page, "QuizResultPanel")!).IsVisible);
            RefreshProfile();
            check("quiz_profile_clears_session", !((Control)FindNamed(page, "QuizQuestionPanel")!).IsVisible && ((TextBlock)FindNamed(page, "QuizResultText")!).Text == "");
            Navigate("dashboard");
        }
        finally { _quizFixture = null; }
    }

}
