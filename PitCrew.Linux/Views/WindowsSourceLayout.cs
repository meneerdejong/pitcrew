using System.Globalization;
using System.ComponentModel;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Media;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp.Views;

internal sealed class WindowsSourceChoice : INotifyPropertyChanged
{
    private string _content = "";
    public string Content { get => _content; set { _content = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Content))); } }
    public object? Tag { get; set; }
    public event PropertyChangedEventHandler? PropertyChanged;
    public override string ToString() => Content;
}

/// <summary>Read supported native layouts directly from the Windows view. Geometry is authored once, in MainWindow.xaml.</summary>
internal sealed class WindowsSourceLayout(Action<Action> translate)
{
    private static readonly XDocument Source = Load();
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    public Dictionary<string, Control> Named { get; } = new();
    public Dictionary<string, Action> Clicks { get; } = new();
    private static XDocument Load()
    {
        using var stream = typeof(WindowsSourceLayout).Assembly.GetManifestResourceStream("PitCrew.Windows.MainWindow.xaml")
            ?? throw new InvalidOperationException("Windows view resource missing.");
        return XDocument.Load(stream);
    }
    public Control Build(string name, IReadOnlyDictionary<string, Control>? replacements = null)
    {
        var node = Source.Descendants().Single(e => (string?)e.Attribute(X + "Name") == name);
        return Create(node, replacements ?? new Dictionary<string, Control>());
    }
    private Control Create(XElement node, IReadOnlyDictionary<string, Control> replacements)
    {
        string? name = (string?)node.Attribute(X + "Name");
        bool replaced = name != null && replacements.TryGetValue(name, out _);
        Control control = replaced ? replacements[name!] : node.Name.LocalName switch
        {
            "Grid" => new Grid(), "Border" => new Border(), "StackPanel" => new StackPanel(),
            "UniformGrid" => new UniformGrid(), "WrapPanel" => new WrapPanel(), "DockPanel" => new DockPanel(),
            "TextBlock" => new TextBlock(), "Button" => new Button(), "CheckBox" => new CheckBox(),
            "Expander" => new Expander(), "Image" => new Image(), "ScrollViewer" => new ScrollViewer(),
            "ContentControl" => new ContentControl(), "TextBox" => new TextBox(), "Canvas" => new Canvas(),
            "ComboBox" => new ComboBox(), "ComboBoxItem" => new ComboBoxItem(), "Slider" => new Slider(), "ItemsControl" => new ItemsControl(),
            "Rectangle" => new Rectangle(), "Ellipse" => new Ellipse(), "Polyline" => new Polyline(),
            _ => throw new NotSupportedException("Windows layout element requires an explicit native adapter: " + node.Name.LocalName)
        };
        if (name != null) { control.Name = name; Named[name] = control; }
        if (control is Button button) { button.MinHeight = 0; button.MinWidth = 0; button.CornerRadius = new CornerRadius(0); }
        if (control is ComboBox or TextBox or CheckBox) ((TemplatedControl)control).MinHeight = 0;
        if (control is ComboBox comboBox)
        {
            comboBox.ItemTemplate = new FuncDataTemplate<object>((item, _) =>
            { var text = new TextBlock(); if (item is WindowsSourceChoice) text.Bind(TextBlock.TextProperty, new Binding(nameof(WindowsSourceChoice.Content)) { Source = item }); else text.Text = item?.ToString(); return text; });
            var defaults = Source.Descendants().First(e => e.Name.LocalName == "Style" && (string?)e.Attribute("TargetType") == "ComboBox" && e.Attribute(X + "Key") == null);
            foreach (var setter in defaults.Elements().Where(e => e.Name.LocalName == "Setter" && e.Attribute("Value") != null)) Apply(control, (string)setter.Attribute("Property")!, (string)setter.Attribute("Value")!);
        }
        if ((string?)node.Attribute("Style") is { } style && style.StartsWith("{StaticResource "))
        {
            var key = style[16..^1].Trim();
            var resource = Source.Descendants().FirstOrDefault(e => (string?)e.Attribute(X + "Key") == key);
            if (resource != null)
                foreach (var setter in resource.Elements().Where(e => e.Name.LocalName == "Setter" && e.Attribute("Value") != null))
                    Apply(control, (string)setter.Attribute("Property")!, (string)setter.Attribute("Value")!);
        }
        foreach (var a in node.Attributes()) Apply(control, a.Name.LocalName, a.Value);
        if (replaced) return control;
        if (control is Button command && (string?)node.Attribute("Click") is { } handler)
        {
            if (!Clicks.TryGetValue(handler, out var action)) throw new NotSupportedException("Windows command requires an explicit native binding: " + handler);
            command.Click += (_, _) => action();
        }
        foreach (var element in node.Elements())
        {
            if (control is ComboBox combo && element.Name.LocalName == "ComboBoxItem")
            {
                var item = new WindowsSourceChoice { Tag = (string?)element.Attribute("Tag") };
                var content = (string?)element.Attribute("Content") ?? "";
                if (content.StartsWith("{loc:Loc ")) { var key = content[9..^1].Trim(); Action update = () => item.Content = L.Get(key); translate(update); update(); }
                else item.Content = content;
                combo.Items.Add(item); continue;
            }
            if (element.Name.LocalName == "Run" && control is TextBlock inlineText)
            {
                var run = new Avalonia.Controls.Documents.Run();
                if ((string?)element.Attribute("Text") is { } text)
                {
                    if (text.StartsWith("{loc:Loc ")) { var key = text[9..^1].Trim(); Action update = () => run.Text = L.Get(key); translate(update); update(); }
                    else if (text.StartsWith("{Binding ")) run.Bind(Avalonia.Controls.Documents.Run.TextProperty, new Binding(text[9..^1].Split(',')[0].Trim()));
                    else run.Text = text;
                }
                if ((string?)element.Attribute("Foreground") is { } foreground) run.Foreground = Brush.Parse(foreground);
                inlineText.Inlines ??= new Avalonia.Controls.Documents.InlineCollection();
                inlineText.Inlines.Add(run); continue;
            }
            if (element.Name.LocalName == "ItemsControl.ItemTemplate" && control is ItemsControl itemsControl)
            {
                var template = element.Elements().Single().Elements().Single();
                itemsControl.ItemTemplate = new FuncDataTemplate<object>((item, _) => { var content = Create(template, replacements); content.DataContext = item; return content; });
                continue;
            }
            if (element.Name.LocalName == "Grid.RowDefinitions" && control is Grid rows)
            { foreach (var definition in element.Elements()) rows.RowDefinitions.Add(new RowDefinition(GridLength.Parse((string?)definition.Attribute("Height") ?? "*"))); continue; }
            if (element.Name.LocalName == "Grid.ColumnDefinitions" && control is Grid columns)
            { foreach (var definition in element.Elements()) columns.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Parse((string?)definition.Attribute("Width") ?? "*"))); continue; }
            if (element.Name.LocalName == "Border.Background" && control is Border gradientBorder)
            {
                var gradient = element.Elements().Single();
                var brush = new LinearGradientBrush();
                foreach (var stop in gradient.Elements()) brush.GradientStops.Add(new GradientStop(Color.Parse((string)stop.Attribute("Color")!), double.Parse((string)stop.Attribute("Offset")!, CultureInfo.InvariantCulture)));
                brush.StartPoint = new RelativePoint(Point.Parse((string?)gradient.Attribute("StartPoint") ?? "0,0"), RelativeUnit.Relative);
                brush.EndPoint = new RelativePoint(Point.Parse((string?)gradient.Attribute("EndPoint") ?? "0,1"), RelativeUnit.Relative);
                gradientBorder.Background = brush; continue;
            }
            if (element.Name.LocalName.Contains('.')) continue; // Templates/styles are supplied by the native adapter, not silently rendered as content.
            var child = Create(element, replacements);
            switch (control)
            {
                case Panel panel: panel.Children.Add(child); break;
                case Border border: border.Child = child; break;
                case ItemsControl items: items.Items.Add(child); break;
                case ContentControl content: content.Content = child; break;
                default: throw new NotSupportedException("Windows layout child requires an adapter: " + node.Name.LocalName);
            }
        }
        if (control is ComboBox selected && (string?)node.Attribute("SelectedIndex") is { } index) selected.SelectedIndex = int.Parse(index);
        return control;
    }
    private void Apply(Control c, string property, string value)
    {
        if (property is "Name" or "Key" or "xmlns" or "loc" or "x") return;
        void Text(Action<string> set)
        {
            if (value.StartsWith("{loc:Loc ", StringComparison.Ordinal))
            { var key = value[9..^1].Trim(); Action update = () => set(L.Get(key)); translate(update); update(); }
            else if (!value.StartsWith('{')) set(value);
        }
        if (value.StartsWith("{Binding ", StringComparison.Ordinal))
        {
            var binding = new Binding(value[9..^1].Split(',')[0].Trim());
            if (property == "Text" && c is TextBlock text) text.Bind(TextBlock.TextProperty, binding);
            else if (property == "Foreground" && c is TextBlock foreground) foreground.Bind(TextBlock.ForegroundProperty, binding);
            else if (property == "Fill" && c is Shape shape) shape.Bind(Shape.FillProperty, binding);
            else if (property == "BorderBrush" && c is Border border) border.Bind(Border.BorderBrushProperty, binding);
            else if (property == "ItemsSource" && c is ItemsControl items) items.Bind(ItemsControl.ItemsSourceProperty, binding);
            return;
        }
        if (value.StartsWith('{') && !value.StartsWith("{loc:Loc ", StringComparison.Ordinal)) return;
        double Number() => double.Parse(value, CultureInfo.InvariantCulture);
        switch (property)
        {
            case "Grid.Row": Grid.SetRow(c, int.Parse(value)); break;
            case "Grid.Column": Grid.SetColumn(c, int.Parse(value)); break;
            case "Grid.RowSpan": Grid.SetRowSpan(c, int.Parse(value)); break;
            case "Grid.ColumnSpan": Grid.SetColumnSpan(c, int.Parse(value)); break;
            case "Canvas.Left": Canvas.SetLeft(c, Number()); break;
            case "Canvas.Top": Canvas.SetTop(c, Number()); break;
            case "Panel.ZIndex": c.ZIndex = int.Parse(value); break;
            case "ClipToBounds": c.ClipToBounds = bool.Parse(value); break;
            case "IsHitTestVisible": c.IsHitTestVisible = bool.Parse(value); break;
            case "DockPanel.Dock": DockPanel.SetDock(c, Enum.Parse<Dock>(value)); break;
            case "ToolTip": Text(v => ToolTip.SetTip(c, v)); break;
            case "IsEnabled": c.IsEnabled = bool.Parse(value); break;
            case "Tag": c.Tag = value; break;
            case "Width": if (value != "Auto") c.Width = Number(); break;
            case "Height": if (value != "Auto") c.Height = Number(); break;
            case "MinWidth": c.MinWidth = Number(); break;
            case "MinHeight": c.MinHeight = Number(); break;
            case "MaxWidth": c.MaxWidth = Number(); break;
            case "MaxHeight": c.MaxHeight = Number(); break;
            case "Margin": c.Margin = Thickness.Parse(value); break;
            case "Visibility": c.IsVisible = value == "Visible"; break;
            case "Opacity": c.Opacity = Number(); break;
            case "HorizontalAlignment": c.HorizontalAlignment = Enum.Parse<HorizontalAlignment>(value); break;
            case "VerticalAlignment": c.VerticalAlignment = Enum.Parse<VerticalAlignment>(value); break;
            case "Orientation" when c is StackPanel stack: stack.Orientation = Enum.Parse<Orientation>(value); break;
            case "Orientation" when c is WrapPanel wrap: wrap.Orientation = Enum.Parse<Orientation>(value); break;
            case "Columns" when c is UniformGrid uniform: uniform.Columns = int.Parse(value); break;
            case "Rows" when c is UniformGrid uniform: uniform.Rows = int.Parse(value); break;
            case "Text" when c is TextBox box: Text(v => box.Text = v); break;
            case "Stretch" when c is Image image: image.Stretch = Enum.Parse<Stretch>(value); break;
            case "SelectedIndex" when c is ComboBox combo: combo.SelectedIndex = int.Parse(value); break;
            case "Minimum" when c is Slider slider: slider.Minimum = Number(); break;
            case "Maximum" when c is Slider slider: slider.Maximum = Number(); break;
            case "Value" when c is Slider slider: slider.Value = Number(); break;
            case "Text" when c is TextBlock text: Text(v => text.Text = v); break;
            case "TextAlignment" when c is TextBlock aligned: aligned.TextAlignment = Enum.Parse<TextAlignment>(value); break;
            case "TextTrimming" when c is TextBlock trimmed: trimmed.TextTrimming = value == "CharacterEllipsis" ? TextTrimming.CharacterEllipsis : TextTrimming.None; break;
            case "FontFamily" when c is TextBlock font: font.FontFamily = new FontFamily(value == "Consolas" ? "Consolas,DejaVu Sans Mono" : value); break;
            case "TextWrapping" when c is TextBlock text: text.TextWrapping = Enum.Parse<TextWrapping>(value); break;
            case "FontSize": SetFont(c, Number(), null); break;
            case "FontWeight": SetFont(c, null, Enum.Parse<FontWeight>(value)); break;
            case "Foreground": SetForeground(c, Brush.Parse(value)); break;
            case "Background" when c is Border border: border.Background = Brush.Parse(value); break;
            case "Background" when c is Panel panel: panel.Background = Brush.Parse(value); break;
            case "Background" when c is TemplatedControl templated: templated.Background = Brush.Parse(value); break;
            case "Padding" when c is Border border: border.Padding = Thickness.Parse(value); break;
            case "Padding" when c is TemplatedControl templated: templated.Padding = Thickness.Parse(value); break;
            case "CornerRadius" when c is Border border: border.CornerRadius = CornerRadius.Parse(value); break;
            case "CornerRadius" when c is TemplatedControl templated: templated.CornerRadius = CornerRadius.Parse(value); break;
            case "BorderBrush" when c is Border border: border.BorderBrush = Brush.Parse(value); break;
            case "BorderThickness" when c is Border border: border.BorderThickness = Thickness.Parse(value); break;
            case "Fill" when c is Shape shape: shape.Fill = Brush.Parse(value); break;
            case "Stroke" when c is Shape shape: shape.Stroke = Brush.Parse(value); break;
            case "StrokeThickness" when c is Shape shape: shape.StrokeThickness = Number(); break;
            case "RadiusX" when c is Rectangle rectangle: rectangle.RadiusX = Number(); break;
            case "RadiusY" when c is Rectangle rectangle: rectangle.RadiusY = Number(); break;
            case "Points" when c is Polyline line: line.Points = new Points(value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Point.Parse)); break;
            case "BorderThickness" when c is TemplatedControl templated: templated.BorderThickness = Thickness.Parse(value); break;
            case "BorderBrush" when c is TemplatedControl templated: templated.BorderBrush = Brush.Parse(value); break;
            case "VerticalScrollBarVisibility" when c is ScrollViewer scroll: scroll.VerticalScrollBarVisibility = Enum.Parse<ScrollBarVisibility>(value); break;
            case "HorizontalScrollBarVisibility" when c is ScrollViewer scroll: scroll.HorizontalScrollBarVisibility = Enum.Parse<ScrollBarVisibility>(value); break;
            case "Content" when c is ContentControl content: Text(v => content.Content = v); break;
            case "Header" when c is HeaderedContentControl header: Text(v => header.Header = v); break;
            case "IsChecked" when c is CheckBox check: check.IsChecked = bool.Parse(value); break;
        }
    }
    private static void SetFont(Control c, double? size, FontWeight? weight)
    {
        if (c is TextBlock text) { if (size.HasValue) text.FontSize = size.Value; if (weight.HasValue) text.FontWeight = weight.Value; }
        else if (c is TemplatedControl templated) { if (size.HasValue) templated.FontSize = size.Value; if (weight.HasValue) templated.FontWeight = weight.Value; }
    }
    private static void SetForeground(Control c, IBrush brush)
    { if (c is TextBlock text) text.Foreground = brush; else if (c is TemplatedControl templated) templated.Foreground = brush; }
}
