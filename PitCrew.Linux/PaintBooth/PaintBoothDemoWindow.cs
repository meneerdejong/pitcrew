using System.Reflection;
using Avalonia.Controls;

namespace PitCrewSharp.LinuxApp.PaintBooth;

/// <summary>An optional separate window for the same offline demo view used in the dashboard.</summary>
internal sealed class PaintBoothDemoWindow : Window
{
    internal PaintBoothDemoView Demo { get; }
    internal Uri Origin => Demo.Origin;
    internal NativeWebView Browser => Demo.Browser;

    internal PaintBoothDemoWindow(Assembly assets)
    {
        Demo = new PaintBoothDemoView(assets);
        Title = "PaintBooth"; Width = 1000; Height = 700; Content = Demo;
        Closed += (_, _) => Demo.Dispose();
    }
}
