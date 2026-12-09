using System.Reflection;
using System.Text.Json;
using PitCrewSharp.Services;
using Valve.VR;

internal static class OwnedOverlayTests
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    private static object? Field(VrOverlayService value, string name) => typeof(VrOverlayService).GetField(name, Private)!.GetValue(value);
    private static void Set(VrOverlayService value, string name, object field) => typeof(VrOverlayService).GetField(name, Private)!.SetValue(value, field);
    private static bool Invoke(VrOverlayService value, string name) => (bool)typeof(VrOverlayService).GetMethod(name, Private)!.Invoke(value, null)!;
    internal static int Run(string directory)
    {
        directory = Path.GetFullPath(directory); Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable(AppLog.FolderVariable, Path.Combine(directory, "logs"));
        var checks = new Dictionary<string, bool>();
        void Check(string name, bool passed) { checks[name] = passed; Console.WriteLine($"{(passed ? "PASS" : "FAIL")} {name}"); }
        VrOverlayService Fixture(List<ulong> destroyed)
        {
            var instance = new VrOverlayService(directory);
            Set(instance, "_destroyOverlay", new Action<ulong>(destroyed.Add));
            return instance;
        }
        var destroyed = new List<ulong>();
        using var first = Fixture(destroyed);
        using var second = Fixture(new());
        var prefix = (string)Field(first, "_overlayKeyPrefix")!;
        Check("existing_parameterless_constructor_is_preserved", typeof(VrOverlayService).GetConstructor(Type.EmptyTypes) != null);
        Check("keys_include_process_and_distinct_nonce", prefix.StartsWith("pitcrew." + Environment.ProcessId + ".") && prefix != (string)Field(second, "_overlayKeyPrefix")!);
        string? createdKey = null;
        Set(first, "_createOverlay", new Func<string, string, (EVROverlayError, ulong)>((key, _) => { createdKey = key; return (EVROverlayError.KeyInUse, 999); }));
        Check("key_collision_is_rejected", !Invoke(first, "CreateHudHandle"));
        first.Shutdown();
        Check("collision_foreign_handle_is_never_destroyed", destroyed.Count == 0 && (ulong)Field(first, "_ownedHudHandle")! == 0 && createdKey == prefix + ".hud.1");
        var collisionKey = createdKey;
        Set(first, "_createOverlay", new Func<string, string, (EVROverlayError, ulong)>((key, _) => { createdKey = key; return (EVROverlayError.None, 123); }));
        Check("a_failed_destroy_cannot_poison_the_next_create_key", Invoke(first, "CreateHudHandle") && createdKey != collisionKey);
        first.Shutdown(); destroyed.Clear();
        Set(first, "_createOverlay", new Func<string, string, (EVROverlayError, ulong)>((_, _) => (EVROverlayError.None, 123)));
        Check("successful_hud_is_owned_before_configuration", Invoke(first, "CreateHudHandle") && (ulong)Field(first, "_ownedHudHandle")! == 123);
        Set(first, "_createDashboard", new Func<string, string, (EVROverlayError, ulong, ulong)>((_, _) => (EVROverlayError.KeyInUse, 998, 997)));
        Check("dashboard_collision_does_not_adopt_handles", !Invoke(first, "CreateDashboardHandles") && (ulong)Field(first, "_ownedDashboardHandle")! == 0 && (ulong)Field(first, "_ownedThumbnailHandle")! == 0);
        first.Shutdown(); first.Shutdown();
        Check("partial_initialization_cleans_only_owned_hud_once", destroyed.SequenceEqual(new ulong[] { 123 }));
        destroyed.Clear();
        Set(first, "_createDashboard", new Func<string, string, (EVROverlayError, ulong, ulong)>((_, _) => (EVROverlayError.None, 456, 457)));
        Check("dashboard_and_thumbnail_both_become_owned", Invoke(first, "CreateDashboardHandles"));
        first.Shutdown(); first.Shutdown();
        Check("thumbnail_destroyed_before_dashboard_exactly_once", destroyed.SequenceEqual(new ulong[] { 457, 456 }));
        destroyed.Clear();
        Set(first, "_createDashboard", new Func<string, string, (EVROverlayError, ulong, ulong)>((_, _) => (EVROverlayError.None, 0, 789)));
        Check("incomplete_success_releases_created_thumbnail", !Invoke(first, "CreateDashboardHandles") && destroyed.SequenceEqual(new ulong[] { 789 }));
        destroyed.Clear();
        Set(first, "_destroyOverlay", new Action<ulong>(handle => { destroyed.Add(handle); throw new IOException("synthetic destroy failure"); }));
        Invoke(first, "CreateHudHandle"); first.Shutdown(); first.Shutdown();
        Check("destroy_error_cannot_retry_a_reused_handle", destroyed.SequenceEqual(new ulong[] { 123 }) && (ulong)Field(first, "_ownedHudHandle")! == 0);
        var ownFolder = (string)Field(first, "_temporaryDirectory")!;
        var foreignFolder = (string)Field(second, "_temporaryDirectory")!;
        Directory.CreateDirectory(ownFolder); Directory.CreateDirectory(foreignFolder);
        var image = Path.Combine(ownFolder, "hud_frame.png"); var alternate = Path.ChangeExtension(image, ".b.png");
        var foreignImage = Path.Combine(foreignFolder, "hud_frame.png");
        File.WriteAllText(image, "synthetic"); File.WriteAllText(alternate, "synthetic"); File.WriteAllText(foreignImage, "foreign synthetic");
        Set(first, "_vrTempFile", image); first.Shutdown();
        Check("png_cleanup_removes_both_owned_frames_only", !Directory.Exists(ownFolder) && File.Exists(foreignImage));
        first.Dispose();
        Check("disposed_service_cannot_initialize_openvr", !first.InitializeOverlays());
        var result = new { success = checks.Values.All(v => v), checks, openvr_session_initialized = false, hardware_required = false };
        File.WriteAllText(Path.Combine(directory, "ownership-regressions.json"), JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        return result.success ? 0 : 1;
    }
}
