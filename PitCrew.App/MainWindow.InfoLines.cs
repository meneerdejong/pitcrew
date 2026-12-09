using System.Windows.Input;
using System.Windows.Threading;

namespace PitCrewSharp.App;

/// <summary>
/// The full HUD's text box (column 11) with what PitCrew and the coaches said. Every new line scrolled it to the bottom,
/// so a line scrolled back to was gone again with the next one, every few seconds in a race (26 Oct 2026: "I cannot
/// scroll in it"). Now it follows the newest line only while it is at the bottom; scrolled up it stays where it is and
/// keeps its lines, and 10 seconds after the mouse left it, it goes back to the newest.
/// </summary>
public partial class MainWindow
{
    private const int InfoLinesKept = 50;        // while the box follows the newest line
    private const int InfoLinesKeptReading = 200; // while it is scrolled up: lines taken off the top would move the text read
    private static readonly TimeSpan InfoBackToNewest = TimeSpan.FromSeconds(10);
    private DispatcherTimer? _infoBackTimer;

    /// <summary>At the bottom (or nothing to scroll): a new line scrolls with it.</summary>
    private bool InfoFollowsNewest() =>
        InfoScrollViewer.ScrollableHeight <= 0 || InfoScrollViewer.VerticalOffset >= InfoScrollViewer.ScrollableHeight - 2;

    private void AddInfoLine(string message)
    {
        bool follow = InfoFollowsNewest();
        _infoHistory.Add(message);
        int keep = follow ? InfoLinesKept : InfoLinesKeptReading;
        if (_infoHistory.Count > keep) _infoHistory.RemoveRange(0, _infoHistory.Count - keep);
        InfoScrollText.Text = string.Join("\n", _infoHistory);
        if (follow) InfoScrollViewer.ScrollToEnd();
    }

    private void InfoScroll_MouseEnter(object sender, MouseEventArgs e) => _infoBackTimer?.Stop();

    private void InfoScroll_MouseLeave(object sender, MouseEventArgs e)
    {
        if (InfoFollowsNewest()) return;
        if (_infoBackTimer == null)
        {
            _infoBackTimer = new DispatcherTimer { Interval = InfoBackToNewest };
            _infoBackTimer.Tick += (_, _) =>
            {
                _infoBackTimer.Stop();
                if (_infoHistory.Count > InfoLinesKept)
                {
                    _infoHistory.RemoveRange(0, _infoHistory.Count - InfoLinesKept);
                    InfoScrollText.Text = string.Join("\n", _infoHistory);
                }
                InfoScrollViewer.ScrollToEnd();
            };
        }
        _infoBackTimer.Stop();
        _infoBackTimer.Start();
    }
}
