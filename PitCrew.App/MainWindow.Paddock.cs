using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// De tijdlijn: de Paddock, het eerste tabblad van Community (tot 23 oktober 2026 verstopt onder Fred).
///
/// Dezelfde tijdlijn als op de website, en met opzet ook dezelfde vorm: een
/// ronde avatar, naam met rol eronder, de tekst, en daaronder wat het bericht
/// heeft losgemaakt. The hearts and the replies show as on the website: ♥ 2 💬 3 under the post, a Like and a Comments
/// button, and the replies straight under their post. Until 24 October 2026 all of that sat behind a click on the post
/// and a second one on Comments, so the app showed none of the hearts and coach reactions the website showed. Only
/// following the poster still waits for a click on the post (the website has no such button).
///
/// Volgen gaat via het bericht, niet via een aparte lijst met coureurs: je komt
/// iemand tegen omdat hij iets zei, niet omdat hij in een register staat.
///
/// Eigen partial; MainWindow.xaml.cs is al ruim elfduizend regels.
/// </summary>
public partial class MainWindow
{
    /// <summary>Het bericht dat nu openstaat, zodat er maar één tegelijk uitklapt.</summary>
    private int _paddockOpenPost;

    /// <summary>The post whose comments are open (they stay open when the timeline is loaded again).</summary>
    private int _paddockCommentsPost;

    // De website geeft elke coach zijn eigen kleur langs de linkerrand; hier
    // net zo, zodat een bericht op beide plekken hetzelfde aanvoelt.
    private static readonly Dictionary<string, Color> CoachKleur = new(StringComparer.OrdinalIgnoreCase)
    {
        ["jack"] = Color.FromRgb(0x4E, 0xCD, 0xC4),
        ["carlo"] = Color.FromRgb(0xE6, 0x39, 0x46),
        ["fred"] = Color.FromRgb(0xFF, 0xD9, 0x3D),
        ["max"] = Color.FromRgb(0x6C, 0x5C, 0xE7),
    };

    private static readonly Color RijderKleur = Color.FromRgb(0x45, 0x7B, 0x9D);

    private static readonly Brush KaartAchtergrond =
        new SolidColorBrush(Color.FromArgb(0x15, 0xFF, 0xFF, 0xFF));

    private static readonly Brush KaartRand =
        new SolidColorBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));

    /// <summary>The red of the website's hearts (its --primary): the count of hearts and a heart you gave.</summary>
    private static readonly Brush HeartRed = new SolidColorBrush(Color.FromRgb(0xE6, 0x39, 0x46));

    /// <summary>The bubble a reply sits in, as on the website.</summary>
    private static readonly Brush ReplyBubble = new SolidColorBrush(Color.FromArgb(0x0A, 0xFF, 0xFF, 0xFF));

    /// <summary>
    /// The hearts and replies of one post. A heart or a reply changes the card in place with what the server answers;
    /// loading the whole timeline again for it took every card's replies down and up again.
    /// </summary>
    private sealed class PostCounts
    {
        public int PostId;
        public int Likes;
        public int Comments;
        public bool Liked;
        public bool Busy;
        public readonly TextBlock Line = new() { FontSize = 11, Margin = new Thickness(0, 0, 0, 2) };
        public Button LikeButton = null!;
    }

    /// <summary>Haalt de tijdlijn op. Beste inspanning: stil bij storing.</summary>
    private async Task LoadPaddockAsync()
    {
        try
        {
            if (!_apiClient.IsLoggedIn)
            {
                Fill(FredFeedList, new[] { Line(L.Get("ui.paddock.login_first"), Muted) });
                return;
            }

            await LoadPaddockFeedAsync();
        }
        catch (Exception ex)
        {
            LogAction("PaddockError", ex.Message);
        }
    }

    /// <summary>
    /// The timeline of everyone, or only of the people and championship drivers you follow (with your own posts and the
    /// coaches'). Every AI driver of a season posts his race news here under his own account; until 17 October 2026
    /// following him changed nothing you saw.
    /// </summary>
    private bool PaddockFollowingOnly => PaddockShowFollowing.IsChecked == true;

    private async void PaddockFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (_apiClient == null || !IsLoaded || _isRestoringSettings) return;   // during InitializeComponent, or restoring the setting
        SaveUiSetting("paddock_following", PaddockFollowingOnly.ToString());
        _paddockOpenPost = 0;
        await LoadPaddockAsync();
    }

    private async Task LoadPaddockFeedAsync()
    {
        var body = await _apiClient.GetJsonAsync(PaddockFollowingOnly ? "/api/feed?limit=30&following=1" : "/api/feed?limit=30");
        if (body is not { } root || !root.TryGetProperty("posts", out var posts)
            || posts.ValueKind != JsonValueKind.Array)
        {
            Fill(FredFeedList, new[] { Line(L.Get("ui.paddock.load_failed"), Muted) });
            return;
        }

        // Wie volg ik al? Dat bepaalt wat de knop onder een bericht zegt.
        var gevolgd = await FollowedAuthorsAsync();

        var items = posts.EnumerateArray().Select(post => PostCard(post, gevolgd))
                         .Cast<UIElement>().ToList();

        if (items.Count == 0)
            items.Add(Line(L.Get(PaddockFollowingOnly ? "ui.paddock.empty_following" : "ui.paddock.empty"), Muted));

        Fill(FredFeedList, items);
    }

    /// <summary>De gebruikers die ik volg; leeg als het ophalen niet lukt.</summary>
    private async Task<HashSet<int>> FollowedAuthorsAsync()
    {
        var gevolgd = new HashSet<int>();
        try
        {
            var body = await _apiClient.GetJsonAsync("/api/users/relationships");
            if (body is not { } root || !root.TryGetProperty("relationships", out var lijst)
                || lijst.ValueKind != JsonValueKind.Array)
                return gevolgd;

            foreach (var r in lijst.EnumerateArray())
                if (Str(r, "type") == "following")
                    gevolgd.Add(Int(r, "target_user_id"));
        }
        catch (Exception ex)
        {
            LogAction("PaddockFollowListError", ex.Message);
        }
        return gevolgd;
    }

    // ─── één bericht ──────────────────────────────────────────────────────

    private Border PostCard(JsonElement post, HashSet<int> gevolgd)
    {
        var postId = Int(post, "id");
        var userId = Int(post, "user_id");
        var coach = Str(post, "coach_name");
        var isCoach = Str(post, "author_type") == "coach";

        var naam = isCoach
            ? CoachNaam(coach)
            : Str(post, "author_name", L.Get("ui.bet.col_driver"));
        var rol = isCoach ? CoachRol(coach) : L.Get("ui.bet.col_driver");
        var kleur = isCoach && CoachKleur.TryGetValue(coach, out var c) ? c : RijderKleur;

        var inhoud = new StackPanel();
        // A post planned ahead says when it went out, not when it was written (as on the website)
        inhoud.Children.Add(PostHeader(naam, rol, Str(post, "scheduled_at", Str(post, "created_at")), kleur));
        inhoud.Children.Add(new TextBlock
        {
            Text = Str(post, "body"),
            FontSize = 13,
            LineHeight = 20,
            Foreground = Normal,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 8),
        });

        var counts = new PostCounts
        {
            PostId = postId,
            Likes = Int(post, "like_count"),
            Comments = Int(post, "comment_count"),
            Liked = Str(post, "user_liked") is "ja" or "1" or "True",
        };
        counts.LikeButton = ActionButton(string.Empty, postId, (_, _) => _ = ToggleLikeAsync(counts), Muted);
        inhoud.Children.Add(counts.Line);

        // The replies under the post, and the box to reply in under them (they used to go to the coach chat, where a
        // reply typed after them went to the AI coach instead of the post: "I tried to reply on a post and it did not
        // show up").
        var reacties = new StackPanel { Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
        var antwoord = new StackPanel { Visibility = Visibility.Collapsed };

        var (knoppen, volgKnop) = PostActions(counts, userId, naam, gevolgd.Contains(userId), isCoach,
                                              () => ToggleReplyBox(counts, reacties, antwoord, focus: true));
        ShowCounts(counts);
        // Volgen komt pas als je het bericht aanklikt.
        if (volgKnop != null)
            volgKnop.Visibility = postId == _paddockOpenPost ? Visibility.Visible : Visibility.Collapsed;
        inhoud.Children.Add(knoppen);
        inhoud.Children.Add(reacties);
        inhoud.Children.Add(antwoord);

        // The replies straight under their post, as on the website; the reply box stays open over a reload
        if (counts.Comments > 0) _ = LoadCommentsAsync(counts, reacties);
        if (postId == _paddockCommentsPost) ToggleReplyBox(counts, reacties, antwoord, focus: false);

        var kaart = new Border
        {
            Background = KaartAchtergrond,
            BorderBrush = KaartRand,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 0, 0, 10),
            Cursor = volgKnop != null ? System.Windows.Input.Cursors.Hand : null,
            Tag = postId,
            // Child wordt hieronder gezet, als de gekleurde rand en de inhoud
            // samen in één raster staan. Hem hier alvast vullen maakt inhoud
            // kind van deze Border, en dan weigert WPF hem daarna in het raster
            // te hangen: "already the logical child of another element".
        };

        // De gekleurde rand langs links, net als op de website.
        var rand = new Border
        {
            Background = new SolidColorBrush(kleur),
            CornerRadius = new CornerRadius(2),
            Width = 3,
            Margin = new Thickness(0, 0, 10, 0),
        };

        var rij = new Grid();
        rij.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rij.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(rand, 0);
        Grid.SetColumn(inhoud, 1);
        rij.Children.Add(rand);
        rij.Children.Add(inhoud);
        kaart.Child = rij;

        kaart.MouseLeftButtonUp += (_, e) =>
        {
            // Een klik op een knop (of in het antwoordvak) mag het bericht niet ook dichtklappen.
            if (e.OriginalSource is DependencyObject bron && InsideButton(bron)) return;

            if (volgKnop == null) return;   // a coach's post: there is no one to follow
            _paddockOpenPost = _paddockOpenPost == postId ? 0 : postId;
            volgKnop.Visibility = _paddockOpenPost == postId
                ? Visibility.Visible
                : Visibility.Collapsed;
        };

        return kaart;
    }

    private static bool InsideButton(DependencyObject bron)
    {
        for (var k = bron; k != null; k = k is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(k) : LogicalTreeHelper.GetParent(k))
            if (k is Button or TextBox) return true;
        return false;
    }

    private StackPanel PostHeader(string naam, string rol, string wanneer, Color kleur)
    {
        // De ronde avatar met initialen; de website zet er een gekleurde schijf
        // neer en dit is hetzelfde idee zonder plaatjes te hoeven laden.
        var schijf = Avatar(naam, kleur, 36);
        schijf.Margin = new Thickness(0, 0, 10, 0);

        var tekst = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        tekst.Children.Add(new TextBlock
        {
            Text = naam,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
        });
        tekst.Children.Add(new TextBlock
        {
            Text = $"{rol} · {Moment(wanneer)}",
            FontSize = 10,
            Foreground = Muted,
        });

        var rij = new StackPanel { Orientation = Orientation.Horizontal };
        rij.Children.Add(schijf);
        rij.Children.Add(tekst);
        return rij;
    }

    /// <summary>A round disc with the writer's initials in their colour: the poster's next to a post, smaller next to a reply.</summary>
    private static Border Avatar(string naam, Color kleur, double maat)
    {
        var initialen = string.Concat(
            naam.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(w => char.IsLetter(w[0]))
                .Take(2)
                .Select(w => char.ToUpperInvariant(w[0])));

        return new Border
        {
            Width = maat,
            Height = maat,
            CornerRadius = new CornerRadius(maat / 2),
            Background = new SolidColorBrush(kleur),
            Child = new TextBlock
            {
                Text = initialen.Length > 0 ? initialen : "?",
                Foreground = Brushes.White,
                FontSize = Math.Round(maat * 0.36),
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
    }

    /// <summary>
    /// Like and Comments, as on the website, and following the poster. The follow button comes back hidden: it shows
    /// when the post is clicked.
    /// </summary>
    private (StackPanel Row, Button? Follow) PostActions(PostCounts counts, int userId, string naam,
                                                         bool alGevolgd, bool isCoach, Action openReply)
    {
        var rij = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 6, 0, 0),
        };

        rij.Children.Add(counts.LikeButton);
        rij.Children.Add(ActionButton(L.Get("ui.paddock.comments"), counts.PostId, (_, _) => openReply(), Muted));

        // Een coach volg je niet; die staat er toch wel.
        Button? volg = null;
        if (!isCoach && userId > 0)
        {
            volg = ActionButton(alGevolgd ? L.Get("ui.paddock.following") : L.Get("ui.paddock.follow", KorteNaam(naam)),
                                userId, PaddockFollow_Click,
                                alGevolgd ? Teal : Yellow);
            rij.Children.Add(volg);
        }

        return (rij, volg);
    }

    /// <summary>♥ 2  💬 3 under the post, as the website shows it: only what is there, nothing when both are zero.</summary>
    private static void ShowCounts(PostCounts n)
    {
        n.Line.Inlines.Clear();
        if (n.Likes > 0)
            n.Line.Inlines.Add(new System.Windows.Documents.Run("♥ " + n.Likes) { Foreground = HeartRed });
        if (n.Comments > 0)
            n.Line.Inlines.Add(new System.Windows.Documents.Run((n.Likes > 0 ? "     " : "") + "💬 " + n.Comments) { Foreground = Muted });
        n.Line.Visibility = n.Likes > 0 || n.Comments > 0 ? Visibility.Visible : Visibility.Collapsed;
        n.Line.ToolTip = L.Get("ui.paddock.likes_comments", n.Likes, n.Comments);

        n.LikeButton.Content = (n.Liked ? "♥ " : "♡ ") + L.Get("ui.paddock.like");
        n.LikeButton.Foreground = n.Liked ? HeartRed : Muted;
        n.LikeButton.FontWeight = n.Liked ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private static string KorteNaam(string naam)
    {
        var delen = naam.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return delen.Length > 0 ? delen[0] : naam;
    }

    /// <summary>
    /// A button that is only its text. The standard look puts a light blue box behind it under the mouse, and with Like
    /// and Comments under every post that flashed all over the timeline.
    /// </summary>
    private static readonly ControlTemplate FlatButtonTemplate = MakeFlatButtonTemplate();

    private static ControlTemplate MakeFlatButtonTemplate()
    {
        var rand = new FrameworkElementFactory(typeof(Border));
        rand.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        rand.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        var inhoud = new FrameworkElementFactory(typeof(ContentPresenter));
        inhoud.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        rand.AppendChild(inhoud);
        var sjabloon = new ControlTemplate(typeof(Button)) { VisualTree = rand };
        sjabloon.Seal();
        return sjabloon;
    }

    private Button ActionButton(string tekst, int tag, RoutedEventHandler klik, Brush kleur)
    {
        var knop = new Button
        {
            Content = tekst,
            Tag = tag,
            Template = FlatButtonTemplate,
            Background = Brushes.Transparent,
            Foreground = kleur,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0, 4, 18, 4),
            FontSize = 11,
            Cursor = System.Windows.Input.Cursors.Hand,
        };
        knop.Click += klik;
        return knop;
    }

    // ─── wat de knoppen doen ──────────────────────────────────────────────

    /// <summary>A heart on or off, as on the website: the card takes the server's answer, nothing is loaded again.</summary>
    private async Task ToggleLikeAsync(PostCounts n)
    {
        // from a click: everything caught, or the process falls over
        if (n.Busy) return;   // a double click sends one toggle, not two
        n.Busy = true;
        try
        {
            var (ok, body) = await _apiClient.PostJsonAsync($"/api/feed/{n.PostId}/like", new { });
            if (!ok || body is not { } antwoord)
            {
                LogAction("PaddockLikeError", n.PostId.ToString());
                return;
            }
            n.Liked = Str(antwoord, "liked") == "ja";
            n.Likes = Int(antwoord, "like_count", n.Likes);
            ShowCounts(n);
        }
        catch (Exception ex) { LogAction("PaddockLikeError", ex.Message); }
        finally { n.Busy = false; }
    }

    /// <summary>
    /// The Comments button: the reply box (and "no comments yet" when there are none) opens under the replies, or
    /// closes again. The replies themselves stay, as on the website.
    /// </summary>
    private void ToggleReplyBox(PostCounts n, StackPanel reacties, StackPanel antwoord, bool focus)
    {
        if (antwoord.Visibility == Visibility.Visible)
        {
            antwoord.Visibility = Visibility.Collapsed;
            if (n.Comments == 0) reacties.Visibility = Visibility.Collapsed;
            _paddockCommentsPost = 0;
            return;
        }

        _paddockCommentsPost = n.PostId;
        reacties.Visibility = Visibility.Visible;
        if (reacties.Tag == null) _ = LoadCommentsAsync(n, reacties);
        if (antwoord.Children.Count == 0) BuildReplyBox(n, reacties, antwoord);
        antwoord.Visibility = Visibility.Visible;
        if (focus && antwoord.Children.OfType<TextBox>().FirstOrDefault() is { } vak)
            Dispatcher.BeginInvoke(new Action(() => vak.Focus()), System.Windows.Threading.DispatcherPriority.Input);
    }

    /// <summary>The replies of a post in the card, oldest first; the count under the post follows what came back.</summary>
    private async Task LoadCommentsAsync(PostCounts n, StackPanel reacties)
    {
        // started from a click or a card: everything caught, or the process falls over
        reacties.Tag = true;   // asked for; the Comments button does not ask a second time
        try
        {
            var body = await _apiClient.GetJsonAsync($"/api/feed/{n.PostId}/comments");
            reacties.Visibility = Visibility.Visible;
            if (body is not { } root || !root.TryGetProperty("comments", out var lijst)
                || lijst.ValueKind != JsonValueKind.Array)
            {
                reacties.Tag = null;
                Fill(reacties, new[] { Line(L.Get("ui.paddock.comments_failed"), Muted) });
                return;
            }

            var items = lijst.EnumerateArray().Select(CommentItem).ToList();
            if (items.Count == 0)
                items.Add(new TextBlock { Text = L.Get("ui.paddock.no_comments"), FontSize = 11, Foreground = Muted, Margin = new Thickness(0, 0, 0, 6) });
            n.Comments = lijst.GetArrayLength();
            ShowCounts(n);
            Fill(reacties, items);
        }
        catch (Exception ex) { reacties.Tag = null; LogAction("PaddockCommentsError", ex.Message); }
    }

    /// <summary>One reply as the website draws it: a small disc in the writer's colour, then name, when and the text.</summary>
    private UIElement CommentItem(JsonElement c)
    {
        // A coach's reaction has a coach_name and no author (the server listed none of them before 10 Oct 2026)
        var coach = Str(c, "coach_name");
        var wie = coach.Length > 0 ? CoachDisplayName(coach) : Str(c, "author_name", "?");
        var kleur = coach.Length > 0 && CoachKleur.TryGetValue(coach, out var k) ? k : RijderKleur;

        var schijf = Avatar(wie, kleur, 28);
        schijf.Margin = new Thickness(0, 0, 8, 0);
        schijf.VerticalAlignment = VerticalAlignment.Top;

        var regel = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        regel.Inlines.Add(new System.Windows.Documents.Run(wie) { FontWeight = FontWeights.SemiBold, Foreground = Teal });
        regel.Inlines.Add(new System.Windows.Documents.Run("  " + Moment(Str(c, "created_at"))) { FontSize = 10, Foreground = Muted });
        regel.Inlines.Add(new System.Windows.Documents.LineBreak());
        regel.Inlines.Add(new System.Windows.Documents.Run(Str(c, "body")) { Foreground = Normal });
        var bel = new Border
        {
            Background = ReplyBubble,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 8, 12, 8),
            Child = regel,
        };

        var rij = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        rij.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rij.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(schijf, 0);
        Grid.SetColumn(bel, 1);
        rij.Children.Add(schijf);
        rij.Children.Add(bel);
        return rij;
    }

    /// <summary>The box to reply in, under the replies; a reply sent shows up among them straight away.</summary>
    private void BuildReplyBox(PostCounts n, StackPanel reacties, StackPanel antwoord)
    {
        var postId = n.PostId;
        var vak = new TextBox
        {
            MaxLength = 1000,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 34,
            FontSize = 12,
            Padding = new Thickness(8, 6, 8, 6),
            Background = new SolidColorBrush(Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF)),
            Foreground = Brushes.White,
            CaretBrush = Brushes.White,
            BorderBrush = KaartRand,
            ToolTip = L.Get("ui.paddock.reply_hint"),
        };
        var fout = new TextBlock { FontSize = 10, Foreground = Yellow, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 4, 0, 0) };
        var stuur = ActionButton(L.Get("ui.paddock.reply_send"), postId, async (_, _) =>
        {
            // async void from a click: everything caught, or the process falls over
            try
            {
                var tekst = vak.Text.Trim();
                if (tekst.Length == 0) return;
                vak.IsEnabled = false;
                var (ok, _) = await _apiClient.PostJsonAsync($"/api/feed/{postId}/comments", new { body = tekst });
                vak.IsEnabled = true;
                if (!ok)
                {
                    fout.Text = L.Get("ui.paddock.reply_failed");
                    fout.Visibility = Visibility.Visible;
                    LogAction("PaddockReplyError", postId.ToString());
                    return;
                }
                LogAction("PaddockReply", postId.ToString());
                vak.Clear();
                fout.Visibility = Visibility.Collapsed;
                await LoadCommentsAsync(n, reacties);
            }
            catch (Exception ex) { vak.IsEnabled = true; LogAction("PaddockReplyError", ex.Message); }
        }, Teal);
        stuur.Margin = new Thickness(0, 4, 0, 0);
        Fill(antwoord, new UIElement[]
        {
            new TextBlock { Text = L.Get("ui.paddock.reply_hint"), FontSize = 10, Foreground = Muted, Margin = new Thickness(0, 4, 0, 4) },
            vak,
            stuur,
            fout,
        });
    }

    private static string CoachDisplayName(string coach) => coach switch
    {
        "fred" => "Fred & Ed",
        _ => char.ToUpperInvariant(coach[0]) + coach[1..],
    };

    private async void PaddockFollow_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is not Button { Tag: int userId } knop) return;

            var volgtNu = (knop.Content as string)?.StartsWith("✓") == true;
            knop.IsEnabled = false;

            var ok = volgtNu
                ? await _apiClient.RemoveRelationshipAsync(userId)
                : await _apiClient.AddRelationshipAsync(userId, "following");

            knop.IsEnabled = true;
            if (!ok)
            {
                LogAction("PaddockFollowError", $"gebruiker {userId}");
                return;
            }

            LogAction(volgtNu ? "PaddockUnfollow" : "PaddockFollow", userId.ToString());
            await LoadPaddockFeedAsync();
        }
        catch (Exception ex) { LogAction("PaddockFollowError", ex.Message); }
    }

    // ─── kleine dingen ────────────────────────────────────────────────────

    private static string CoachNaam(string coach) => coach.ToLowerInvariant() switch
    {
        "jack" => "Jack",
        "carlo" => "Carlo",
        "fred" => "Fred & Ed",
        "max" => "Max",
        _ => "PitCrew",
    };

    private static string CoachRol(string coach) => coach.ToLowerInvariant() switch
    {
        "jack" => L.Get("ui.paddock.role_jack"),
        "carlo" => L.Get("ui.paddock.role_carlo"),
        "fred" => L.Get("ui.paddock.role_fred"),
        "max" => L.Get("ui.paddock.role_max"),
        _ => "PitCrew",
    };

    /// <summary>Een tijdstip in woorden; exacte tijden zeggen hier weinig.</summary>
    private static string Moment(string iso)
    {
        if (!DateTime.TryParse(iso, out var toen)) return string.Empty;

        var verschil = DateTime.UtcNow - toen.ToUniversalTime();
        if (verschil.TotalMinutes < 1) return L.Get("ui.paddock.now");
        if (verschil.TotalMinutes < 60) return L.Get("ui.paddock.minutes_ago", (int)verschil.TotalMinutes);
        if (verschil.TotalHours < 24) return L.Get("ui.paddock.hours_ago", (int)verschil.TotalHours);
        if (verschil.TotalDays < 7) return L.Get("ui.paddock.days_ago", (int)verschil.TotalDays);
        return toen.ToLocalTime().ToString("d MMM", L.Culture);
    }
}
