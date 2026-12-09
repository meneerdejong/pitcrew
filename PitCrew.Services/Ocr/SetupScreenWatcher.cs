using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using PitCrewSharp.Core.Setup;
using PitCrewSharp.Core.Setup.Screen;

namespace PitCrewSharp.Services.Ocr;

/// <summary>
/// Reads the setup screen of AMS2 and RaceRoom while the driver has it open, to learn what each car can adjust. Their setup
/// files are encrypted, so the screen is the one place that says it (22 November 2026, owner's choice over breaking the
/// encryption).
///
/// Only when the game's own window is in front and the car is not driving: every few seconds a picture of the window is read
/// by Windows' OCR on a worker thread (<see cref="WindowsOcr"/>), and when it is the setup screen
/// (<see cref="SetupScreenReader"/>) what it showed goes into <see cref="Memory"/>. The pictures of the first setup screens
/// are kept with what was read off them (<see cref="PictureFolder"/>, at most <see cref="MaxPictures"/>) so the reading can be
/// checked against the real screens; they stay on this computer.
///
/// A game in exclusive full screen may give a black picture (GDI cannot see it); borderless or windowed works.
/// </summary>
public sealed class SetupScreenWatcher
{
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }

    public const int MaxPictures = 40;
    /// <summary>Pictures that looked like a setup screen but were not read as one (<c>SetupScreens\not-recognised</c>).</summary>
    public const int MaxUnrecognised = 30;
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(3);

    private int _busy;
    private DateTime _next = DateTime.MinValue;
    private bool? _ocrAvailable;
    private bool _loggedFirstLook;

    private static void Log(string line) =>
        AppLog.Coaching.Append($"{DateTime.Now:HH:mm:ss} setup-screen: {line}{Environment.NewLine}");
    private DateTime _lastSetupScreen = DateTime.MinValue;
    private SetupCapabilityCar? _lastCar;

    public SetupScreenWatcher(string memoryPath, string pictureFolder)
    {
        Memory = new SetupScreenMemory(memoryPath);
        PictureFolder = pictureFolder;
    }

    public SetupScreenMemory Memory { get; }
    public string PictureFolder { get; }

    /// <summary>Something new was learned about this game's car: (game, car).</summary>
    public event Action<string, string>? Learned;

    /// <summary>The games whose setup screen is read (their files cannot be).</summary>
    /// <summary>RaceRoom marks what can be changed with arrows, AMS2 greys out what cannot (SetupScreenReader).</summary>
    public static SetupScreenStyle StyleOf(string game) =>
        SetupCatalog.IsRaceRoom(game) ? SetupScreenStyle.Arrows : SetupScreenStyle.Panels;

    public static bool Wanted(string game) =>
        SetupCatalog.IsAms2(game) || SetupCatalog.IsRaceRoom(game);

    private static readonly string[] GameProcesses = { "AMS2AVX", "AMS2", "RRRE64", "RRRE" };

    /// <summary>From the telemetry tick: cheap when nothing is to be done; the picture and the OCR run on a worker.</summary>
    public void Tick(SetupCapabilityCar car, bool driving)
    {
        if (driving || !OperatingSystem.IsWindowsVersionAtLeast(10) || !Wanted(car.Game)) return;
        var now = DateTime.UtcNow;
        if (now < _next || Volatile.Read(ref _busy) != 0) return;
        _next = now + Interval;
        if (!GameInFront(out var rect)) return;
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;
        _ = Task.Run(() =>
        {
            try { if (OperatingSystem.IsWindowsVersionAtLeast(10)) Look(car, rect); }
            catch (Exception e) { AppLog.Coaching.Append($"{DateTime.Now:HH:mm:ss} setup-screen: {e.GetType().Name}: {e.Message}{Environment.NewLine}"); }
            finally { Volatile.Write(ref _busy, 0); }
        });
    }

    private static bool GameInFront(out Rectangle rect)
    {
        rect = default;
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var r)) return false;
        GetWindowThreadProcessId(hwnd, out uint pid);
        try
        {
            using var p = Process.GetProcessById((int)pid);
            if (!GameProcesses.Contains(p.ProcessName, StringComparer.OrdinalIgnoreCase)) return false;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        rect = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
        return rect.Width >= 640 && rect.Height >= 360;
    }

    [SupportedOSPlatform("windows")]
    private void Look(SetupCapabilityCar identity, Rectangle rect)
    {
        var (game, car, carClass) = identity;
        if (_ocrAvailable == null)
        {
            _ocrAvailable = WindowsOcr.Available;
            Log(_ocrAvailable == true ? $"watching the {game} window for its setup screen" : "Windows OCR is not available; setup screens are not read");
        }
        if (_ocrAvailable != true) return;
        using var picture = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(picture)) g.CopyFromScreen(rect.Left, rect.Top, 0, 0, rect.Size);

        var text = Read(picture);
        var reading = SetupScreenReader.Read(text, StyleOf(game));
        // A tab with two or three settings (aero: the wings) is the setup screen too when a full one was just seen.
        var now = DateTime.UtcNow;
        bool shortTab = reading.Adjustable >= 2 && now - _lastSetupScreen < TimeSpan.FromMinutes(2) && identity == _lastCar;
        if (!_loggedFirstLook)
        {
            _loggedFirstLook = true;
            Log($"first look: {rect.Width}x{rect.Height}, {text.Lines.Count} lines read, {reading.Items.Count} settings recognised");
        }
        if (!reading.IsSetupScreen && !shortTab)
        {
            // A screen with a setting PitCrew knows, or the word setup, that was not taken as the setup screen: kept apart,
            // so labels the games use and this reader does not know yet can be found.
            if (reading.Items.Count >= 1 || text.Lines.Any(l => SetupScreenReader.Norm(l.Text).Contains("setup")))
                KeepPicture(picture, text, reading, game, car, Path.Combine(PictureFolder, "not-recognised"), MaxUnrecognised);
            return;
        }
        if (reading.IsSetupScreen) { _lastSetupScreen = now; _lastCar = identity; }
        KeepPicture(picture, text, reading, game, car, PictureFolder, MaxPictures);
        if (Memory.Merge(game, car, reading, DateTime.Now, carClass))
        {
            AppLog.Coaching.Append($"{DateTime.Now:HH:mm:ss} setup-screen {game} {car}: {string.Join(", ", reading.Items.Select(i => $"{i.Param}/{i.Axle}={i.Value}{(i.Fixed ? " (fixed)" : "")}"))}{Environment.NewLine}");
            Learned?.Invoke(game, car);
        }
    }

    /// <summary>The text in a picture (any size; a picture larger than the OCR takes is scaled down first).</summary>
    [SupportedOSPlatform("windows")]
    public static ScreenText Read(Bitmap picture)
    {
        int max = WindowsOcr.MaxDimension;
        Bitmap src = picture;
        bool scaled = false;
        if (picture.Width > max || picture.Height > max || picture.PixelFormat != PixelFormat.Format32bppArgb)
        {
            double f = Math.Min(1.0, Math.Min((double)max / picture.Width, (double)max / picture.Height));
            src = new Bitmap(picture, new Size((int)(picture.Width * f), (int)(picture.Height * f)));
            scaled = true;
        }
        try
        {
            var data = src.LockBits(new Rectangle(0, 0, src.Width, src.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            var bytes = new byte[src.Width * src.Height * 4];
            try
            {
                for (int y = 0; y < src.Height; y++)
                    Marshal.Copy(data.Scan0 + y * data.Stride, bytes, y * src.Width * 4, src.Width * 4);
            }
            finally { src.UnlockBits(data); }
            return WithBrightness(WindowsOcr.Read(bytes, src.Width, src.Height), bytes, src.Width, src.Height);
        }
        finally { if (scaled) src.Dispose(); }
    }

    /// <summary>Each word's <see cref="ScreenWord.Brightness"/>: the brightest tenth of the pixels in its box.</summary>
    public static ScreenText WithBrightness(ScreenText text, byte[] bgra, int width, int height)
    {
        var lines = text.Lines.Select(l =>
        {
            var words = l.Words.Select(w => w with { Brightness = Brightness(w, bgra, width, height) }).ToList();
            var line = new ScreenLine(words);
            if (words.Count == 0) return line;
            float lit = Math.Max(150, words.Max(w => w.Brightness) * 0.7f);
            return line with
            {
                LeftMark = Mark(bgra, width, height, (int)(line.X - width * 0.015f), -1, (int)(width * 0.15f), line, lit),
                RightMark = Mark(bgra, width, height, (int)(line.Right + width * 0.015f), +1, (int)(width * 0.15f), line, lit),
            };
        }).ToList();
        return text with { Lines = lines };
    }

    /// <summary>
    /// Is the first light thing beside the line, going outward from <paramref name="from"/> up to <paramref name="reach"/>
    /// pixels, a small mark: an arrow, no wider than the text is high? A value or another panel's text is wider and is not
    /// taken for one. Only the middle half of the line's height counts, so the slider bars RaceRoom draws above a row do not.
    /// RaceRoom's arrows stand up to 12% of the screen's width beside the text (22 November 2026).
    /// </summary>
    private static bool Mark(byte[] bgra, int width, int height, int from, int direction, int reach, ScreenLine line, float lit)
    {
        int y0 = Math.Clamp((int)(line.Y + line.Height * 0.25f), 0, height - 1);
        int y1 = Math.Clamp((int)(line.Y + line.Height * 0.75f), 0, height - 1);
        if (y1 <= y0) return false;
        int gapAllowed = Math.Max(3, (int)(line.Height * 0.15f));
        int first = -1, last = -1, gap = 0;
        for (int k = 0; k <= reach; k++)
        {
            int x = from + direction * k;
            if (x < 0 || x >= width) break;
            bool any = false;
            for (int y = y0; y <= y1 && !any; y++)
            {
                int i = (y * width + x) * 4;
                any = (bgra[i + 2] * 299 + bgra[i + 1] * 587 + bgra[i] * 114) / 1000 >= lit;
            }
            if (any)
            {
                if (first < 0) first = k;
                last = k;
                gap = 0;
            }
            else if (first >= 0 && ++gap > gapAllowed) break;  // the first light thing has ended
        }
        return first >= 0 && last - first >= 1 && last - first <= Math.Max(6, line.Height * 1.0f);
    }

    private static float Brightness(ScreenWord w, byte[] bgra, int width, int height)
    {
        int x0 = Math.Clamp((int)w.X, 0, width - 1), x1 = Math.Clamp((int)w.Right, 0, width - 1);
        int y0 = Math.Clamp((int)w.Y, 0, height - 1), y1 = Math.Clamp((int)w.Bottom, 0, height - 1);
        var histogram = new int[256];
        int n = 0;
        int step = Math.Max(1, (x1 - x0) * (y1 - y0) / 4000);  // about 4000 samples at most
        for (int y = y0; y <= y1; y += 1)
            for (int x = x0; x <= x1; x += step)
            {
                int i = (y * width + x) * 4;
                int lum = (bgra[i + 2] * 299 + bgra[i + 1] * 587 + bgra[i] * 114) / 1000;
                histogram[lum]++;
                n++;
            }
        if (n == 0) return -1;
        int target = n / 10, seen = 0;
        for (int v = 255; v >= 0; v--)
        {
            seen += histogram[v];
            if (seen >= target) return v;
        }
        return 0;
    }

    [SupportedOSPlatform("windows")]
    private void KeepPicture(Bitmap picture, ScreenText text, SetupScreenReading reading, string game, string car, string folder, int max)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var kept = Directory.GetFiles(folder, "*.jpg");
            if (kept.Length >= max) return;
            var safeCar = string.Concat(car.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            var name = $"{DateTime.Now:yyyyMMdd-HHmmss}-{(SetupCatalog.IsAms2(game) ? "AMS2" : "R3E")}-{safeCar}";
            picture.Save(Path.Combine(folder, name + ".jpg"), ImageFormat.Jpeg);
            File.WriteAllText(Path.Combine(folder, name + ".txt"),
                $"{game} | {car}\n\n-- read as --\n"
                + string.Join("\n", reading.Items.Select(i => $"{i.Param}/{i.Axle} = {i.Value}{(i.Fixed ? " (fixed)" : "")}   [{i.Label}]"))
                + "\n\n-- OCR --\n" + text);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.ExternalException) { }
    }
}
