using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PitCrewSharp.Services;

/// <summary>
/// Captures screenshots from the game window, resizes to a max width of 1280px, saves as JPEG.
/// Returns UUID filename references instead of raw byte arrays.
/// Windows only (the window in front, GDI+): elsewhere nothing is captured and the capture calls return null; the folder
/// functions work everywhere.
/// </summary>
public class ScreenshotService : IDisposable
{
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder text, int count);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    private readonly string _screenshotFolder;
    private DateTime _lastCapture = DateTime.MinValue;
    private const double MinCaptureIntervalMs = 500; // Max 2 screenshots per second
    private const int TargetWidth = 1280;
    private const long JpegQuality = 70L;

    public ScreenshotService()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _screenshotFolder = Path.Combine(appData, "PitCrew", "Screenshots");
        Directory.CreateDirectory(_screenshotFolder);
    }

    /// <summary>The text a game's window title contains, from the game name the telemetry reader reports.</summary>
    public static string? WindowTitleFor(string? gameName)
    {
        if (string.IsNullOrWhiteSpace(gameName)) return null;
        return gameName.Contains("Assetto", StringComparison.OrdinalIgnoreCase) ? "Assetto Corsa" : gameName;
    }

    /// <summary>
    /// Capture screenshot of the game window, resize to max width 1280px, save as JPEG 70%.
    /// Returns the UUID identifier (filename without extension) or null if failed.
    /// The file is saved as {uuid}.jpg in the Screenshots folder. Blocks for the whole capture (about 220 ms for a 4K window
    /// on the game PC): for a caller that needs the picture now. The telemetry tick uses <see cref="QueueGameWindowCapture"/>.
    /// </summary>
    public string? CaptureAndSaveGameWindow(string? gameWindowTitle = null)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 1)) return null;
        if (!TryFindGameWindow(gameWindowTitle, out var rect)) return null;
        var uuid = Guid.NewGuid().ToString("N");
        _lastCapture = DateTime.Now;
        return SaveWindowCapture(rect, uuid) ? uuid : null;
    }

    /// <summary>
    /// The game window is checked now (in front, its place on screen); grabbing, scaling and saving it happen on a worker
    /// thread, and the id comes back at once. The corner detector called the blocking capture from the telemetry tick, on the
    /// UI thread: 90 ms to grab a 4K window and 125 ms to scale it, up to four times per corner, froze the HUD and the coaches'
    /// timing during a drive (2 October 2026). While a capture is still being made the next one is skipped, so a slow one never
    /// queues up. The file can be missing when the capture failed after all; readers already allow for that.
    /// </summary>
    public string? QueueGameWindowCapture(string? gameWindowTitle)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 1)) return null;
        if (Volatile.Read(ref _capturing) != 0) return null;
        if (!TryFindGameWindow(gameWindowTitle, out var rect)) return null;
        if (Interlocked.CompareExchange(ref _capturing, 1, 0) != 0) return null;
        var uuid = Guid.NewGuid().ToString("N");
        _lastCapture = DateTime.Now;
        _ = Task.Run(() =>
        {
            // (checked again here: the check above does not reach into the lambda for the analyzer)
            try { if (OperatingSystem.IsWindowsVersionAtLeast(6, 1)) SaveWindowCapture(rect, uuid); }
            finally { Volatile.Write(ref _capturing, 0); }
        });
        return uuid;
    }

    private int _capturing;   // 1 while a queued capture is being made

    /// <summary>The game window, when it is the one in front: screenshots leave this PC (the server sync, Gemini), so only ever
    /// the game. Without a title there is no telling the game from a browser or chat window that happens to be in front.</summary>
    private bool TryFindGameWindow(string? gameWindowTitle, out RECT rect)
    {
        rect = default;
        if (string.IsNullOrWhiteSpace(gameWindowTitle))
            return false;

        // Rate limiting
        if ((DateTime.Now - _lastCapture).TotalMilliseconds < MinCaptureIntervalMs)
            return false;

        IntPtr hwnd = GetForegroundWindow();

        // Verify it's the game window
        var title = new System.Text.StringBuilder(256);
        GetWindowText(hwnd, title, 256);
        if (!title.ToString().Contains(gameWindowTitle, StringComparison.OrdinalIgnoreCase))
            return false;

        return GetWindowRect(hwnd, out rect) && rect.Right > rect.Left && rect.Bottom > rect.Top;
    }

    [SupportedOSPlatform("windows6.1")]
    private bool SaveWindowCapture(RECT rect, string uuid)
    {
        try
        {
            int width = rect.Right - rect.Left;
            int height = rect.Bottom - rect.Top;

            // Capture the game window
            using var captured = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            using (var captureGraphics = Graphics.FromImage(captured))
                captureGraphics.CopyFromScreen(rect.Left, rect.Top, 0, 0, new Size(width, height));

            // Resize to max 1280 width (maintain aspect ratio)
            Bitmap toSave;
            if (width > TargetWidth)
            {
                float scale = (float)TargetWidth / width;
                int targetHeight = (int)(height * scale);
                toSave = new Bitmap(TargetWidth, targetHeight, PixelFormat.Format24bppRgb);
                using var resizeGraphics = Graphics.FromImage(toSave);
                resizeGraphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                resizeGraphics.CompositingQuality = CompositingQuality.HighQuality;
                resizeGraphics.SmoothingMode = SmoothingMode.HighQuality;
                resizeGraphics.DrawImage(captured, 0, 0, TargetWidth, targetHeight);
            }
            else
            {
                // Already small enough, use as-is
                toSave = (Bitmap)captured.Clone();
            }

            var filepath = Path.Combine(_screenshotFolder, $"{uuid}.jpg");
            using (toSave)
            {
                SaveAsJpeg(toSave, filepath, JpegQuality);
            }
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Screenshot capture failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Removes pictures older than <paramref name="age"/> from the Screenshots folder. Only our own files: a GUID name with
    /// .jpg. The corner pictures (four per corner, 5.3 GB on the game PC by October 2026) were never read back; the AI
    /// coach's picture is used at once. Returns (files, bytes) removed.
    /// </summary>
    public (int Files, long Bytes) PurgeOlderThan(TimeSpan age)
    {
        int files = 0;
        long bytes = 0;
        var cutoff = DateTime.UtcNow - age;
        try
        {
            foreach (var path in Directory.EnumerateFiles(_screenshotFolder, "*.jpg"))
            {
                if (!Guid.TryParse(Path.GetFileNameWithoutExtension(path), out _)) continue;
                try
                {
                    var info = new FileInfo(path);
                    if (info.LastWriteTimeUtc >= cutoff) continue;
                    long size = info.Length;
                    info.Delete();
                    files++;
                    bytes += size;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return (files, bytes);
    }

    /// <summary>
    /// Get the full file path for a screenshot UUID.
    /// </summary>
    public string GetScreenshotPath(string uuid)
    {
        return Path.Combine(_screenshotFolder, $"{uuid}.jpg");
    }

    /// <summary>
    /// Load screenshot bytes from disk by UUID. Returns null if file not found.
    /// </summary>
    public byte[]? LoadScreenshotBytes(string uuid)
    {
        try
        {
            var path = GetScreenshotPath(uuid);
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Save a Bitmap as JPEG with specified quality.
    /// </summary>
    [SupportedOSPlatform("windows6.1")]
    private static void SaveAsJpeg(Bitmap bitmap, string filepath, long quality)
    {
        var jpegCodec = GetJpegCodec();
        if (jpegCodec != null)
        {
            using var encoderParams = new EncoderParameters(1);
            encoderParams.Param[0] = new EncoderParameter(Encoder.Quality, quality);
            bitmap.Save(filepath, jpegCodec, encoderParams);
        }
        else
        {
            // Fallback: save as JPEG without explicit quality setting
            bitmap.Save(filepath, ImageFormat.Jpeg);
        }
    }

    [SupportedOSPlatform("windows6.1")]
    private static ImageCodecInfo? GetJpegCodec()
    {
        return ImageCodecInfo.GetImageEncoders()
            .FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
    }
}
