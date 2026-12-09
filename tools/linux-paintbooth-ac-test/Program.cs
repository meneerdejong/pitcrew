using PitCrewSharp.Services.PaintBooth;
using System.Text;

var root = Path.Combine(Path.GetTempPath(), "pitcrew-ac-test-" + Guid.NewGuid().ToString("N"));
var skins = Path.Combine(root, "content", "cars", "test_car", "skins");
var library = new AcLibrary();
var hook = typeof(AcLibrary).GetField("InstallTestHook", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
    ?? throw new Exception("Run this test with a Debug build");
AcLibrary.InstallFile FileEntry(string name, string value) => new() { Name = name, B64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(value)) };
AcLibrary.InstallRequest Request(string skin, params AcLibrary.InstallFile[] files) => new() { Skin = skin, Files = files.ToList() };
void Check(bool value, string name) { if (!value) throw new Exception("FAIL " + name); Console.WriteLine("PASS " + name); }
void Reject(AcLibrary.InstallRequest request) { try { library.InstallSkin(root, "test_car", request); throw new Exception("Request unexpectedly succeeded"); } catch (PaintBoothException) { } }
try
{
    Directory.CreateDirectory(skins);
    Reject(Request("new_skin", FileEntry("body.dds", "new"), new() { Name = "bad.dds", B64 = "!" }));
    Check(!Directory.Exists(Path.Combine(skins, "new_skin")), "invalid data does not create a skin");
    hook.SetValue(null, (Action<string>)(at => { if (at == "before-switch") throw new IOException("injected new skin failure"); }));
    try
    {
        library.InstallSkin(root, "test_car", Request("new_skin", FileEntry("body.dds", "new")));
        throw new Exception("Injected failure unexpectedly succeeded");
    }
    catch (IOException) { }
    finally { hook.SetValue(null, null); }
    Check(!Directory.Exists(Path.Combine(skins, "new_skin")) && !Directory.EnumerateDirectories(skins, ".pitcrew-*").Any(), "failed new skin leaves no partial target");
    library.InstallSkin(root, "test_car", Request("owned", FileEntry("body.dds", "original")));
    var owned = Path.Combine(skins, "owned");
    System.IO.File.WriteAllText(Path.Combine(owned, "unrelated.txt"), "keep");
    Directory.CreateDirectory(Path.Combine(owned, "extra"));
    System.IO.File.WriteAllText(Path.Combine(owned, "extra", "other.txt"), "nested");
    var oldMetadata = System.IO.File.ReadAllText(Path.Combine(owned, "ui_skin.json"));
    Reject(Request("owned", FileEntry("body.dds", "damaged"), new() { Name = "bad.dds", B64 = "!" }));
    Check(System.IO.File.ReadAllText(Path.Combine(owned, "body.dds")) == "original" && System.IO.File.ReadAllText(Path.Combine(owned, "ui_skin.json")) == oldMetadata, "invalid data preserves existing skin");
    Reject(Request("owned", FileEntry("body.dds", "bad"), FileEntry("../bad.dds", "bad")));
    Reject(Request("owned", FileEntry("body.dds", "bad"), FileEntry("BODY.dds", "bad")));
    Check(System.IO.File.ReadAllText(Path.Combine(owned, "body.dds")) == "original", "invalid and duplicate names preserve existing skin");
    library.InstallSkin(root, "test_car", Request("owned", FileEntry("body.dds", "updated")));
    Check(System.IO.File.ReadAllText(Path.Combine(owned, "body.dds")) == "updated" && System.IO.File.ReadAllText(Path.Combine(owned, "unrelated.txt")) == "keep" && System.IO.File.ReadAllText(Path.Combine(owned, "extra", "other.txt")) == "nested", "valid replacement preserves unrelated files and folders");
    foreach (var point in new[] { "stage-write", "before-switch", "after-backup" })
    {
        var hits = 0;
        hook.SetValue(null, (Action<string>)(at => { if (at == point && (point != "stage-write" || ++hits == 2)) throw new IOException("injected " + point); }));
        try
        {
            library.InstallSkin(root, "test_car", Request("owned", FileEntry("body.dds", "damaged"), FileEntry("other.dds", "new")));
            throw new Exception("Injected failure unexpectedly succeeded");
        }
        catch (IOException) { }
        finally { hook.SetValue(null, null); }
        Check(System.IO.File.ReadAllText(Path.Combine(owned, "body.dds")) == "updated" && System.IO.File.ReadAllText(Path.Combine(owned, "extra", "other.txt")) == "nested" && !System.IO.File.Exists(Path.Combine(owned, "other.dds")) && !Directory.EnumerateDirectories(skins, ".pitcrew-*").Any(), "injected " + point + " restores original without leftovers");
    }
    hook.SetValue(null, (Action<string>)(at => { if (at == "after-backup") { Directory.CreateDirectory(owned); throw new IOException("injected rollback conflict"); } }));
    try
    {
        library.InstallSkin(root, "test_car", Request("owned", FileEntry("body.dds", "damaged")));
        throw new Exception("Injected rollback conflict unexpectedly succeeded");
    }
    catch (IOException) { }
    finally { hook.SetValue(null, null); }
    var retainedBackup = Directory.GetDirectories(skins, ".pitcrew-backup-*").Single();
    Check(System.IO.File.ReadAllText(Path.Combine(retainedBackup, "body.dds")) == "updated" && System.IO.File.ReadAllText(Path.Combine(retainedBackup, "extra", "other.txt")) == "nested", "failed rollback retains original backup");
    Directory.Delete(owned);
    Directory.Move(retainedBackup, owned);
    Directory.CreateDirectory(Path.Combine(skins, "foreign"));
    Reject(Request("foreign", FileEntry("body.dds", "bad")));
    Check(!System.IO.File.Exists(Path.Combine(skins, "foreign", "body.dds")), "foreign skin is not overwritten");
    var outside = Path.Combine(root, "outside");
    Directory.CreateDirectory(outside);
    System.IO.File.WriteAllText(Path.Combine(outside, "body.dds"), "outside");
    System.IO.File.CreateSymbolicLink(Path.Combine(owned, "extra", "untouched-link"), Path.Combine(outside, "body.dds"));
    library.InstallSkin(root, "test_car", Request("owned", FileEntry("body.dds", "updated again")));
    Check(new FileInfo(Path.Combine(owned, "extra", "untouched-link")).LinkTarget == Path.Combine(outside, "body.dds") && System.IO.File.ReadAllText(Path.Combine(outside, "body.dds")) == "outside", "unrelated link is preserved without following it");
    Directory.CreateSymbolicLink(Path.Combine(skins, "linked"), outside);
    Reject(Request("linked", FileEntry("body.dds", "bad")));
    Check(System.IO.File.ReadAllText(Path.Combine(outside, "body.dds")) == "outside", "linked target is refused");
    System.IO.File.Delete(Path.Combine(owned, "body.dds"));
    System.IO.File.CreateSymbolicLink(Path.Combine(owned, "body.dds"), Path.Combine(outside, "body.dds"));
    Reject(Request("owned", FileEntry("body.dds", "bad")));
    Check(System.IO.File.ReadAllText(Path.Combine(outside, "body.dds")) == "outside", "linked output is refused");
    System.IO.File.Delete(Path.Combine(owned, "body.dds"));
    System.IO.File.Delete(Path.Combine(owned, "ui_skin.json"));
    System.IO.File.CreateSymbolicLink(Path.Combine(owned, "ui_skin.json"), Path.Combine(outside, "body.dds"));
    Reject(Request("owned", FileEntry("body.dds", "bad")));
    Check(System.IO.File.ReadAllText(Path.Combine(outside, "body.dds")) == "outside", "linked metadata is refused");
    System.IO.File.Delete(Path.Combine(owned, "ui_skin.json"));
    System.IO.File.Delete(Path.Combine(owned, ".paintbooth"));
    System.IO.File.CreateSymbolicLink(Path.Combine(owned, ".paintbooth"), Path.Combine(outside, "body.dds"));
    Reject(Request("owned", FileEntry("body.dds", "bad")));
    Check(System.IO.File.ReadAllText(Path.Combine(outside, "body.dds")) == "outside", "linked ownership marker is refused");
}
finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
