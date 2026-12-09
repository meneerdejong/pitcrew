// Stand-in for PitCrewSharp.Services.AppLog, so the PaintBooth sources compile without PitCrew.Services.
namespace PitCrewSharp.Services;

public static class AppLog
{
    public static readonly LogSink Sync = new();

    public sealed class LogSink
    {
        private readonly object _lock = new();

        public void Append(string text)
        {
            try
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew", "PaintBooth");
                Directory.CreateDirectory(dir);
                var file = Path.Combine(dir, "helper.log");
                lock (_lock)
                {
                    // keep the log small: start over above 256 KB
                    if (File.Exists(file) && new FileInfo(file).Length > 256 * 1024) File.Delete(file);
                    File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}");
                }
            }
            catch { /* logging must never break the helper */ }
        }
    }
}
