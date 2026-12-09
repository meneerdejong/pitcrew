using System.Reflection;

namespace PitCrewSharp.Services.PaintBooth;

/// <summary>
/// De schilder zelf (de webbuild van PaintBooth) als embedded resources onder "web/" in een assembly. De losse PaintBooth Helper
/// en, vanaf 0.8.3, PitCrew serveren hem zo op http://127.0.0.1:4590/ (zie <see cref="PaintBoothServer.Site"/>); PitCrew toont
/// hem in het dashboard. De bestanden komen uit tools/PaintBoothHelper/web (ververst door publish-web.mjs in LiveriePaint/app).
/// </summary>
public sealed class EmbeddedSite
{
    private readonly Assembly _asm;
    // Resource names keep the Windows separator from the build ("web/assets"+backslash+"x.js"): index them with a slash.
    private readonly Dictionary<string, string> _names;

    public EmbeddedSite(Assembly asm)
    {
        _asm = asm;
        _names = asm.GetManifestResourceNames()
            .Where(n => n.StartsWith("web/", StringComparison.Ordinal))
            .ToDictionary(n => n.Replace('\\', '/'), n => n, StringComparer.Ordinal);
    }

    /// <summary>Is de schilder er (een build zonder de web-map heeft hem niet)?</summary>
    public bool Available => _names.ContainsKey("web/index.html");

    public (byte[] Data, string ContentType)? Get(string path)
    {
        if (!_names.TryGetValue("web/" + path, out var name)) return null;
        using var s = _asm.GetManifestResourceStream(name)!;
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        var type = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".html" => "text/html; charset=utf-8",
            ".js" => "text/javascript; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".json" => "application/json",
            ".glb" => "model/gltf-binary",
            ".png" => "image/png",
            ".svg" => "image/svg+xml",
            ".woff2" => "font/woff2",
            ".ico" => "image/x-icon",
            _ => "application/octet-stream",
        };
        return (ms.ToArray(), type);
    }
}
