// Compile beside the original AcKn5, AcLibrary, Ams2Library, Ams2Meb, Ams2Pak and SteamLibrary.
// Pass the testdata directory. All game data in this fixture is synthetic.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Services.PaintBooth;
var output = Path.GetFullPath(args[0]);
string Dig(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
var root = Directory.CreateTempSubdirectory("pitcrew-paint-golden-").FullName;
try {
    Environment.SetEnvironmentVariable("PITCREW_PAINTBOOTH_DIR", Path.Combine(root,"cache"));
    var car = Path.Combine(root,"content","cars","Demo");
    Directory.CreateDirectory(Path.Combine(car,"skins","01"));
    Directory.CreateDirectory(Path.Combine(car,"ui"));
    File.WriteAllText(Path.Combine(car,"ui","ui_car.json"), """{"name":"Demo Racer"}""");
    var dds = new byte[128];
    Encoding.ASCII.GetBytes("DDS ").CopyTo(dds,0);
    BitConverter.GetBytes(256).CopyTo(dds,12);
    BitConverter.GetBytes(512).CopyTo(dds,16);
    Encoding.ASCII.GetBytes("DXT5").CopyTo(dds,84);
    var model = Path.Combine(car,"body.kn5");
    using (var w = new BinaryWriter(File.Create(model))) {
        void Str(string s) { var b=Encoding.UTF8.GetBytes(s); w.Write(b.Length); w.Write(b); }
        w.Write(Encoding.ASCII.GetBytes("sc6969")); w.Write(6); w.Write(0);
        w.Write(1); w.Write(1); Str("body.dds"); w.Write(dds.Length); w.Write(dds);
        w.Write(1); Str("CarPaint"); Str("ksPerPixel"); w.Write(new byte[6]);
        w.Write(0); w.Write(1); Str("txDiffuse"); w.Write(0); Str("body.dds");
        w.Write(2); Str("body"); w.Write(0); w.Write(new byte[]{1,1,1,0}); w.Write(3);
        foreach (var v in new[]{new float[]{1,0,-1, 0,1,0, 0,-1},new float[]{2,0,-1, 0,1,0, 1,-1},new float[]{1,1,-1, 0,1,0, 0,0}}) {
            foreach(var value in v) w.Write(value); w.Write(new byte[12]);
        }
        w.Write(3); w.Write((ushort)0); w.Write((ushort)1); w.Write((ushort)2); w.Write(0); w.Write(new byte[29]);
    }
    File.Copy(model, Path.Combine(output,"triangle.kn5"), true);
    var ac = new AcLibrary();
    var (glb, info) = await ac.BuildCarAsync(root,"demo",null);
    info.Remove("sig"); // Contains the source file's modification time.
    var models = Path.Combine(root, "Pakfiles", "Vehicles");
    Directory.CreateDirectory(models);
    File.WriteAllBytes(Path.Combine(models,"Bmw_M1.bff"), []);
    var overrides = Path.Combine(root, "Vehicles","Textures","CustomLiveries","Overrides","BMW_M1_PROCAR");
    Directory.CreateDirectory(overrides);
    const string xml = """<USER_OVERRIDES><!-- <LIVERY_OVERRIDE LIVERY="1"> --><LIVERY_OVERRIDE LIVERY="12" NAME="Team Blue" BASELIVERY="Matte"></LIVERY_OVERRIDE></USER_OVERRIDES>""";
    File.WriteAllText(Path.Combine(overrides,"BMW_M1_PROCAR.xml"),xml);
    var ams = new Ams2Library();
    var mebPath = Path.Combine(output,"triangle.meb");
    using (var w = new BinaryWriter(File.Create(mebPath))) {
        void CString(string name) { w.Write(Encoding.Latin1.GetBytes(name)); w.Write((byte)0); }
        w.Write(2<<22); w.Write((byte)0); CString("triangle");
        w.Write(3); w.Write(2); w.Write(1); w.Write(new byte[40]);
        w.Write(2); w.Write(0); w.Write(0); foreach(float n in new float[]{1,0,0, 2,0,0, 1,1,0}) w.Write(n);
        w.Write(1); w.Write(3); w.Write(2); foreach(float n in new float[]{0,0,1,0,0,1}) w.Write(n);
        CString(@"vehicles\car\PAINT_body"); w.Write(0); w.Write(1);
        w.Write((ushort)0); w.Write((ushort)1); w.Write((ushort)2);
    }
    var meb = Ams2Meb.Parse(File.ReadAllBytes(mebPath),"triangle.meb");
    string jsonInput = """{"b":1.0,"a":[1e5,-0.25,true,null,"xé\n"],"c":{}}""";
    var jsonOutput = System.Text.Json.Nodes.JsonNode.Parse(jsonInput)!.ToJsonString();
    var encoded = new System.Text.Json.Nodes.JsonObject{
        ["name"]="it's <a> \"b\" + 😀", ["n"]=3, ["f"]=0.85f, ["d"]=0.2, ["big"]=float.MaxValue,
        ["none"]=null, ["list"]=new System.Text.Json.Nodes.JsonArray(1,true), ["empty"]=new System.Text.Json.Nodes.JsonArray()
    }.ToJsonString();
    var result = new {
        jsonInput,jsonOutput,encoded,
        acCars = ac.ListCars(root), acInfo = info, acGlb = Dig(File.ReadAllBytes(glb)),
        amsCars = ams.ListCars(root), xml, overrides=ams.GetOverrides(root,"bmw_m1_procar"),
        ranks=Ams2Meb.RankLiveryUVs(meb), amsGlb=Dig(Ams2Meb.BuildGlb([("body",meb)],[2]))
    };
    File.WriteAllText(Path.Combine(output,"reference.json"),JsonSerializer.Serialize(result,new JsonSerializerOptions{WriteIndented=true}) + "\n");
    using var fold = new StreamWriter(Path.Combine(output,"unicode_fold.txt"),false,new UTF8Encoding(false));
    int start = -1;
    for (int i=0; i<=0xFFFF; i++) {
        char c=(char)i;
        bool mark = CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark;
        if (mark && start < 0) start=i;
        if (!mark && start >= 0) { fold.WriteLine($"M {start:X} {i-1:X}"); start=-1; }
        if (char.IsSurrogate(c) || i==0xFFFE || i==0xFFFF || i<128) continue;
        var normalized=c.ToString().Normalize(NormalizationForm.FormD);
        var plain = new string(normalized.Where(d=>CharUnicodeInfo.GetUnicodeCategory(d)!=UnicodeCategory.NonSpacingMark).Select(char.ToLowerInvariant).ToArray());
        if (plain.Length>0 && plain.All(char.IsAsciiLetterOrDigit)) fold.WriteLine($"D {i:X} {plain}");
    }
} finally { Directory.Delete(root,true); }
