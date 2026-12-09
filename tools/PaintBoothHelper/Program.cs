using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using Microsoft.Win32;
using PitCrewSharp.Services.PaintBooth;

namespace PaintBoothHelper;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        // One helper at a time. (PitCrew itself also runs this helper: if it holds the port, this program has nothing to do.)
        using var mutex = new Mutex(true, @"Local\PaintBoothHelper", out var first);
        if (!first) return 0;

        using var server = new PaintBoothServer { Site = new EmbeddedSite(typeof(Program).Assembly).Get };
        if (!server.Start())
        {
            MessageBox.Show(
                "PaintBooth Helper could not start: port 4590 is already in use.\n\n" +
                "PitCrew or another PaintBooth Helper is probably already running. In that case PaintBooth already works and you can just open it.",
                "PaintBooth Helper", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 1;
        }

        using var tray = new TrayApp(server.Port);
        // First run (no "--background" from the autostart entry): tell the user it is running and open PaintBooth.
        if (!args.Contains("--background")) tray.Announce();
        Application.Run();
        return 0;
    }
}

internal sealed class TrayApp : IDisposable
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "PaintBoothHelper";

    private readonly NotifyIcon _icon;
    private readonly ToolStripMenuItem _autostart;

    public TrayApp(int port)
    {
        _autostart = new ToolStripMenuItem("Start with Windows") { CheckOnClick = true, Checked = IsAutostart() };
        _autostart.CheckedChanged += (_, _) => SetAutostart(_autostart.Checked);

        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem("Open PaintBooth", null, (_, _) => OpenPaintBooth()) { Font = new Font(SystemFonts.MenuFont!, FontStyle.Bold) });
        menu.Items.Add(_autostart);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Quit PaintBooth Helper", null, (_, _) => Quit()));

        _icon = new NotifyIcon
        {
            Icon = MakeIcon(),
            Text = $"PaintBooth Helper (listening on 127.0.0.1:{port})",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.DoubleClick += (_, _) => OpenPaintBooth();
    }

    public void Announce()
    {
        _icon.ShowBalloonTip(6000, "PaintBooth Helper is running",
            "Keep it running while you use PaintBooth. Right-click the icon for options.", ToolTipIcon.Info);
        OpenPaintBooth();
    }

    private static void OpenPaintBooth()
    {
        try { Process.Start(new ProcessStartInfo("http://127.0.0.1:4590/") { UseShellExecute = true }); }
        catch { /* no default browser: nothing sensible to do */ }
    }

    private static void Quit() => Application.Exit();

    private static bool IsAutostart()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue(RunName) is string;
    }

    private static void SetAutostart(bool on)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (on) k.SetValue(RunName, $"\"{Environment.ProcessPath}\" --background");
            else k.DeleteValue(RunName, false);
        }
        catch { /* blocked by policy: leave as is */ }
    }

    // A simple icon drawn in code: a paint-can-ish rounded square with a brush stroke.
    private static Icon MakeIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var bg = new SolidBrush(Color.FromArgb(232, 72, 52));
            using var path = new GraphicsPath();
            path.AddArc(1, 1, 12, 12, 180, 90); path.AddArc(19, 1, 12, 12, 270, 90);
            path.AddArc(19, 19, 12, 12, 0, 90); path.AddArc(1, 19, 12, 12, 90, 90);
            path.CloseFigure();
            g.FillPath(bg, path);
            using var pen = new Pen(Color.White, 5) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawBezier(pen, 7, 22, 12, 8, 20, 24, 25, 10);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}
