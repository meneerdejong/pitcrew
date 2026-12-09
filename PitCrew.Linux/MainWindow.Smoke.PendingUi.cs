using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PitCrewSharp.Core.Championship;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private async Task SmokePendingUiAsync(Action<string, bool> check)
    {
        Navigate("championship"); var season = _host.Championship.Snapshot.Season!;
        var wrongClass = VehicleClasses.All.First(c => c.FileName != season.VehicleClassName).FileName;
        var result = new TelemetryData
        {
            GameState = GameState.IngamePlaying, SessionState = SessionState.Race, RaceState = RaceState.Finished,
            CarClass = wrongClass, TrackName = season.Calendar[0].TrackKey, PlayerName = "Native pending driver", Position = 2,
            Participants = season.Drivers.Select((d, i) => new ParticipantData { Name = d.Name, IsActive = true, RacePosition = i == 0 ? 1 : i + 2, RaceState = RaceState.Finished })
                .Append(new ParticipantData { Name = "Native pending driver", IsActive = true, RacePosition = 2, RaceState = RaceState.Finished }).ToArray()
        };
        _host.UseProfile(_profile, h => { h.Championship.Start(); h.Championship.StartSession(999, "AMS2"); h.Championship.Frame(result, "AMS2"); });
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        var before = _host.Championship.Snapshot.Season!.Calendar.Select(r => r.TrackKey).ToArray();
        check("pending_ui_disables_random_calendar", _host.Championship.HasPendingResult && !_randomCalendar.IsEnabled && !_champRounds.IsEnabled);
        _randomCalendar.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        check("pending_ui_rejects_queued_randomize", _calendarDraft.Select(r => r.TrackKey).SequenceEqual(before));
        var cancel = _pendingResultControls.Children.OfType<Button>().ElementAt(1);
        cancel.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        check("pending_ui_cancel_restores_saved_draft", !_host.Championship.HasPendingResult && _randomCalendar.IsEnabled
            && _calendarDraft.Select(r => r.TrackKey).SequenceEqual(before));
        check("pending_ui_cancel_message_is_accurate", _champStatus.Text == L.Get("ui.linux.result_ignored") && _latestStatus == L.Get("ui.linux.result_ignored"));
    }
}
