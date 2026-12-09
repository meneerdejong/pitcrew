using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using PitCrewSharp.Services.Localization;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Parse the original view without its code-behind. Never construct MainWindow's game/network/profile services.
        string source = Path.GetFullPath(args[0]), destination = Path.GetFullPath(args[1]);
        Directory.CreateDirectory(destination);
        RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("nl-NL");
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("nl-NL");
        LocalizationService.Instance.SetLanguage("nl");
        var doc = XDocument.Load(source);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        doc.Root!.Attribute(x + "Class")?.Remove();
        foreach (var element in doc.Descendants().Where(e => e.Name.NamespaceName == "clr-namespace:PitCrewSharp.App"))
            element.Name = XNamespace.Get("clr-namespace:PitCrewSharp.App;assembly=PitCrew") + element.Name.LocalName;
        doc.Root.SetAttributeValue(XNamespace.Xmlns + "loc", "clr-namespace:PitCrewSharp.App;assembly=PitCrew");
        string[] events = ["MouseLeftButtonDown", "Click", "SelectionChanged", "MouseLeftButtonUp", "MouseWheel", "MouseRightButtonDown", "MouseRightButtonUp", "MouseMove", "ValueChanged", "MouseLeave", "TextChanged", "Checked", "Unchecked", "KeyDown", "SelectedItemChanged", "MouseEnter", "RequestNavigate", "PasswordChanged", "LostFocus", "DropDownOpened"];
        foreach (var a in doc.Descendants().Attributes().Where(a => events.Contains(a.Name.LocalName)).ToArray()) a.Remove();
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var window = (Window)XamlReader.Parse(doc.ToString());
        var root = (FrameworkElement)window.Content;
        var dashboard = (Border)window.FindName("DashboardPanel");
        var settings = (Border)window.FindName("SettingsPanel");
        var grid = (Grid)root;
        var controls = new List<object>();
        void Capture(string name, double height)
        {
            root.Measure(new Size(1060, height)); root.Arrange(new Rect(0, 0, 1060, height)); root.UpdateLayout();
            var frame = new System.Windows.Threading.DispatcherFrame();
            System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, new Action(() => frame.Continue = false));
            System.Windows.Threading.Dispatcher.PushFrame(frame);
            root.Measure(new Size(1060, height)); root.Arrange(new Rect(0, 0, 1060, height)); root.UpdateLayout();
            var bitmap = new RenderTargetBitmap(1060, (int)height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(root);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var file = File.Create(Path.Combine(destination, name + ".png"))) encoder.Save(file);
            var elements = new List<object>();
            void Walk(DependencyObject element)
            {
                if (element is FrameworkElement hidden && hidden.Visibility != Visibility.Visible) return;
                if (element is FrameworkElement e && e.ActualWidth > 0 && e.ActualHeight > 0)
                {
                    var p = e.TransformToAncestor(root).Transform(new Point());
                    if (!string.IsNullOrEmpty(e.Name)) elements.Add(new { e.Name, Type = e.GetType().Name, X = p.X, Y = p.Y, Width = e.ActualWidth, Height = e.ActualHeight });
                }
                for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++) Walk(VisualTreeHelper.GetChild(element, i));
            }
            Walk(root); controls.Add(new { Screen = name, Width = 1060, Height = height, Elements = elements });
            Console.WriteLine("CAPTURED " + name);
        }
        dashboard.Visibility = Visibility.Collapsed; settings.Visibility = Visibility.Collapsed;
        Capture("windows-hud", 140);
        var dashboardNames = new[] { "DashScroll0", "DashScroll1", "DashScroll2", "DashScroll3", "DashContent4", "DashScroll5", "DashScroll6", "DashContentPaintBooth", "DashContentGallery", "DashScroll7", "DashScroll8" };
        dashboard.Visibility = Visibility.Visible; grid.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
        foreach (var (id, index) in dashboardNames.Select((id, index) => (id, index)))
        {
            foreach (var name in dashboardNames) if (window.FindName(name) is FrameworkElement e) e.Visibility = name == id ? Visibility.Visible : Visibility.Collapsed;
            if (window.FindName("DashSelectionBar") is FrameworkElement bar) bar.Visibility = index <= 3 ? Visibility.Visible : Visibility.Collapsed;
            Capture("windows-dashboard-" + index, 840);
        }
        File.WriteAllText(Path.Combine(destination, "geometry.json"), JsonSerializer.Serialize(controls, new JsonSerializerOptions { WriteIndented = true }));
        window.Close(); app.Shutdown();
        return 0;
    }
}
