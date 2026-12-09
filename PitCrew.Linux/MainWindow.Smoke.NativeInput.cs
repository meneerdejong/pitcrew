using System.Text.Json;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private async Task SmokeNativePlatformInputAsync(string readyFile, Action<string, bool> check)
    {
        if (!_host.OfflineMode) throw new InvalidOperationException("The platform input probe requires isolated smoke mode.");
        Navigate("account"); await Task.Delay(150);
        _username.Text = ""; _username.Focus();
        var downs = 0; var ups = 0;
        void Down(object? sender, KeyEventArgs args) => downs++;
        void Up(object? sender, KeyEventArgs args) => ups++;
        AddHandler(KeyDownEvent, Down, RoutingStrategies.Tunnel, true);
        AddHandler(KeyUpEvent, Up, RoutingStrategies.Tunnel, true);
        try
        {
            await SmokeIsolation.WriteNewTextAsync(readyFile, JsonSerializer.Serialize(new { Ready = true, Field = "account_username" }));
            var until = DateTime.UtcNow.AddSeconds(8);
            while (DateTime.UtcNow < until && (_username.Text != "wayland-fixture" || ups == 0)) await Task.Delay(20);
            check("native_platform_keyboard_text", _username.Text == "wayland-fixture");
            check("native_platform_key_down_up", downs > 0 && ups > 0);
            await SmokeIsolation.WriteNewTextAsync(readyFile + ".result.json", JsonSerializer.Serialize(new
            { ExpectedFixtureReceived = _username.Text == "wayland-fixture", KeyDown = downs, KeyUp = ups,
                ActualPlatformHandleDescriptor = TryGetPlatformHandle()?.HandleDescriptor,
                ActualWindowingImplementation = ((Avalonia.Controls.TopLevel)this).PlatformImpl?.GetType().FullName }));
        }
        finally { RemoveHandler(KeyDownEvent, Down); RemoveHandler(KeyUpEvent, Up); _username.Text = ""; }
    }
}
