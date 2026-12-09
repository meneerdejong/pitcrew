using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Text;
using PitCrewSharp.Services.Integrations.BeamNG;
using PitCrewSharp.Services.Localization;
using PitCrewSharp.Services.PaintBooth;

var root = Path.Combine(Path.GetTempPath(), "pitcrew-bng-test-" + Guid.NewGuid().ToString("N"));
var game = Path.Combine(root, "game");
var user = Path.Combine(root, "user");
var vehicles = Path.Combine(game, "content", "vehicles");
var mods = Path.Combine(user, "mods");
var target = Path.Combine(mods, "paintbooth_test_car_owned.zip");
var hook = typeof(BngLibrary).GetField("InstallTestHook", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
    ?? throw new Exception("Run this test with a Debug build");
var oldUserDir = Environment.GetEnvironmentVariable("BNG_USER_DIR");
var oldGameDir = Environment.GetEnvironmentVariable("BNG_DIR");
var oldSelected = BeamNGIntegration.SelectedUserFolder;
var oldLanguage = L.Lang;
var library = new BngLibrary();
int passed = 0;
void Check(bool okay, string name) { if (!okay) throw new Exception("FAIL " + name); Console.WriteLine("PASS " + name); passed++; }
BngLibrary.InstallRequest Request(string skin, string value) => new() { Skin = skin, Files = [new() { Name = "skin.dds", B64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(value)) }] };
void Reject(BngLibrary.InstallRequest req)
{
    try { library.InstallSkin(game, "test_car", req); throw new Exception("Unexpected success"); }
    catch (PaintBoothException) { }
}
string Texture(string path)
{
    using var zip = ZipFile.OpenRead(path);
    using var reader = new StreamReader(zip.Entries.Single(e => e.FullName.EndsWith(".dds", StringComparison.Ordinal)).Open());
    return reader.ReadToEnd();
}
try
{
    Directory.CreateDirectory(vehicles); Directory.CreateDirectory(user);
    BeamNGIntegration.SelectedUserFolder = null;
    Environment.SetEnvironmentVariable("BNG_USER_DIR", user);
    Environment.SetEnvironmentVariable("BNG_DIR", game);
    using (var zip = ZipFile.Open(Path.Combine(vehicles, "test_car.zip"), ZipArchiveMode.Create))
    using (var writer = new StreamWriter(zip.CreateEntry("vehicles/test_car/skin.materials.json").Open()))
        writer.Write("""{"car.skin.factory":{"Stages":[{"baseColorMap":"vehicles/test_car/skin_factory.color.dds"}]}}""");

    Reject(new() { Skin = "owned", Files = [new() { Name = "skin.dds", B64 = "!" }] });
    Check(!Directory.Exists(mods), "invalid base64 does not create an output folder");
    Reject(Request("owned\n", "new"));
    Reject(new() { Skin = "owned", Files = [new() { Name = "skin.dds\n", B64 = "QQ==" }] });
    Check(!Directory.Exists(mods), "trailing newlines in names are refused");
    Directory.CreateDirectory(mods);
    var legacyTemp = target + ".tmp";
    File.WriteAllText(legacyTemp, "not ours");
    library.InstallSkin(game, "test_car", Request("owned", "first"));
    Check(Texture(target) == "first" && File.ReadAllText(legacyTemp) == "not ours", "new export leaves an unrelated old temp file alone");
    LocalizationService.Instance.SetLanguage("nl");
    var replacement = library.InstallSkin(game, "test_car", Request("owned", "replacement"));
    Check(Texture(target) == "replacement", "a prior PaintBooth archive can be replaced");
    var backup = Directory.GetFiles(mods, ".paintbooth-backup-*.zip.bak").Single();
    Check(Texture(backup) == "first", "replacement retains the complete previous archive outside BeamNG's .zip mod extension");
    Check(replacement["message"]!.GetValue<string>().Contains("bewaard als", StringComparison.Ordinal) && replacement["message"]!.GetValue<string>().Contains(Path.GetFileName(backup), StringComparison.Ordinal), "backup message follows the selected app language and identifies the backup");
    var keys = new[] { "ui.paintbooth.bng_collision", "ui.paintbooth.bng_link", "ui.paintbooth.bng_invalid_data", "ui.paintbooth.bng_created", "ui.paintbooth.bng_replaced_backup" };
    foreach (var language in new[] { "de", "en", "es", "fr", "it", "ko", "nl", "pl", "pt", "ru" })
    {
        LocalizationService.Instance.SetLanguage(language);
        if (keys.Any(key => !LocalizationService.Instance.HasOwn(key))) throw new Exception("Missing translation: " + language);
        var text = L.Get("ui.paintbooth.bng_replaced_backup", "s", "backup.zip.bak", "template", "car");
        if (!text.Contains("backup.zip.bak", StringComparison.Ordinal) || text.Contains("{0}", StringComparison.Ordinal)) throw new Exception("Invalid placeholders: " + language);
    }
    LocalizationService.Instance.SetLanguage(oldLanguage);
    Check(true, "all ten languages contain and format the new messages");
    var before = File.ReadAllBytes(target);
    var backupBefore = File.ReadAllBytes(backup);
    hook.SetValue(null, (Action<string>)(point => { if (point == "before-publish") throw new IOException("injected failure"); }));
    try { library.InstallSkin(game, "test_car", Request("owned", "unfinished")); throw new Exception("Injected failure did not occur"); }
    catch (IOException) { }
    finally { hook.SetValue(null, null); }
    Check(File.ReadAllBytes(target).SequenceEqual(before) && File.ReadAllBytes(backup).SequenceEqual(backupBefore) && !Directory.EnumerateFiles(mods, ".paintbooth-*.tmp").Any(), "failed publish preserves the existing archive and backup and cleans its own temp");
    hook.SetValue(null, (Action<string>)(point => { if (point == "after-backup") throw new IOException("injected failure after backup"); }));
    try { library.InstallSkin(game, "test_car", Request("owned", "unfinished")); throw new Exception("Injected failure did not occur"); }
    catch (IOException) { }
    finally { hook.SetValue(null, null); }
    var backups = Directory.GetFiles(mods, ".paintbooth-backup-*.zip.bak");
    Check(File.ReadAllBytes(target).SequenceEqual(before) && File.ReadAllBytes(backup).SequenceEqual(backupBefore) && backups.Length == 2 && backups.Any(p => p != backup && File.ReadAllBytes(p).SequenceEqual(before)) && !Directory.EnumerateFiles(mods, ".paintbooth-*.tmp").Any(), "failure after backup preserves all originals and the new recovery copy");
    var other = Path.Combine(mods, "paintbooth_test_car_other.zip");
    File.WriteAllText(other, "foreign data");
    Reject(Request("other", "new"));
    Check(File.ReadAllText(other) == "foreign data", "a foreign or malformed archive is never overwritten by name alone");
    using (var zip = ZipFile.Open(target, ZipArchiveMode.Update))
    using (var writer = new StreamWriter(zip.CreateEntry("my-own-file.txt").Open())) writer.Write("user data");
    var modified = File.ReadAllBytes(target);
    Reject(Request("owned", "new"));
    Check(File.ReadAllBytes(target).SequenceEqual(modified), "an archive with additional user files is not replaced");
    var directoryCollision = Path.Combine(mods, "paintbooth_test_car_directory.zip");
    Directory.CreateDirectory(directoryCollision);
    Reject(Request("directory", "new"));
    Check(Directory.Exists(directoryCollision), "a directory at the destination is preserved");
    var outside = Path.Combine(root, "outside.zip"); File.WriteAllText(outside, "outside");
    var link = Path.Combine(mods, "paintbooth_test_car_linked.zip"); File.CreateSymbolicLink(link, outside);
    Reject(Request("linked", "new"));
    Check(File.ReadAllText(outside) == "outside", "a linked destination is refused without changing its target");
    var dangling = Path.Combine(mods, "paintbooth_test_car_dangling.zip"); File.CreateSymbolicLink(dangling, Path.Combine(root, "missing"));
    Reject(Request("dangling", "new"));
    Check(!File.Exists(Path.Combine(root, "missing")), "a dangling destination link is refused");
    var concurrent = Enumerable.Range(0, 8).Select(i => Task.Run(() => library.InstallSkin(game, "test_car", Request("concurrent", "value" + i)))).ToArray();
    Task.WaitAll(concurrent);
    var result = Texture(Path.Combine(mods, "paintbooth_test_car_concurrent.zip"));
    Check(Enumerable.Range(0, 8).Any(i => result == "value" + i) && !Directory.EnumerateFiles(mods, ".paintbooth-*.tmp").Any(), "concurrent exports finish with one complete archive");
    using (var server = new PaintBoothServer { Site = _ => null })
    {
        Check(server.Start(0), "real helper listens on a private ephemeral loopback port");
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}/"), Timeout = TimeSpan.FromSeconds(10) };
        HttpResponseMessage Post(BngLibrary.InstallRequest body, string origin)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/bng/car/test_car/install") { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
            request.Headers.Add("Origin", origin);
            return client.Send(request);
        }
        using var accepted = Post(Request("http_skin", "web payload"), client.BaseAddress!.GetLeftPart(UriPartial.Authority));
        Check(accepted.StatusCode == HttpStatusCode.OK && Texture(Path.Combine(mods, "paintbooth_test_car_http_skin.zip")) == "web payload", "same-origin HTTP export reaches the production helper and preserves the texture bytes");
        using var denied = Post(Request("http_denied", "foreign"), "https://unrelated.invalid");
        Check(denied.StatusCode == HttpStatusCode.Forbidden && !File.Exists(Path.Combine(mods, "paintbooth_test_car_http_denied.zip")), "foreign-origin HTTP export cannot write a skin");
        var httpTarget = Path.Combine(mods, "paintbooth_test_car_http_skin.zip");
        var httpBefore = File.ReadAllBytes(httpTarget);
        using var invalid = Post(new() { Skin = "http_skin", Files = [new() { Name = "skin.dds", B64 = "!" }] }, client.BaseAddress!.GetLeftPart(UriPartial.Authority));
        Check(!invalid.IsSuccessStatusCode && File.ReadAllBytes(httpTarget).SequenceEqual(httpBefore), "bad data through the helper leaves the prior archive unchanged");
    }
    Console.WriteLine($"{passed} tests passed; synthetic game and user folders only.");
}
finally
{
    hook.SetValue(null, null);
    LocalizationService.Instance.SetLanguage(oldLanguage);
    BeamNGIntegration.SelectedUserFolder = oldSelected;
    Environment.SetEnvironmentVariable("BNG_USER_DIR", oldUserDir);
    Environment.SetEnvironmentVariable("BNG_DIR", oldGameDir);
    if (Directory.Exists(root)) Directory.Delete(root, true);
}
