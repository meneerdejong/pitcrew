using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Xml;

namespace PitCrewSharp.LinuxApp;

/// <summary>Render a bounded, self-contained traffic-sign SVG without allowing it to read files or URLs.</summary>
internal static class QuizSvg
{
    private const int Width = 520, Height = 300, MaxBytes = 32_768, MaxElements = 256, MaxDepth = 16;
    private const int MaxAttribute = 1024, MaxPathTotal = 8192, MaxAttributesPerElement = 32, MaxPngBytes = 1_000_000;
    private static readonly HashSet<string> AllowedElements = new(StringComparer.Ordinal)
        { "svg", "g", "defs", "rect", "line", "circle", "ellipse", "polygon", "polyline", "path", "text", "linearGradient", "radialGradient", "stop" };
    private const double MaxDimension = 4096;
    private static readonly Regex CssUrl = new("url\\s*\\(\\s*['\"]?(?<ref>#[A-Za-z0-9_.-]+)['\"]?\\s*\\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex CssUrlStart = new(@"\burl\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Dimension = new(@"^\s*(?<n>[0-9]+(?:\.[0-9]+)?)\s*(?:px|%)?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static void Validate(byte[] bytes)
    {
        if (bytes.Length == 0 || bytes.Length > MaxBytes) throw new InvalidDataException("SVG size");
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxBytes };
        using var stream = new MemoryStream(bytes); using var reader = XmlReader.Create(stream, settings);
        int elements = 0, pathTotal = 0; bool root = false;
        while (reader.Read())
        {
            if (reader.Depth > MaxDepth) throw new InvalidDataException("SVG nesting");
            if (reader.NodeType is XmlNodeType.ProcessingInstruction or XmlNodeType.DocumentType) throw new InvalidDataException("SVG instructions");
            if (reader.NodeType == XmlNodeType.Element)
            {
                if (++elements > MaxElements) throw new InvalidDataException("SVG elements");
                if (!root)
                {
                    if (reader.LocalName != "svg" || reader.NamespaceURI != "http://www.w3.org/2000/svg") throw new InvalidDataException("SVG root");
                    root = true;
                }
                if (reader.NamespaceURI != "http://www.w3.org/2000/svg" || !AllowedElements.Contains(reader.LocalName)) throw new InvalidDataException("SVG element");
                if (reader.AttributeCount > MaxAttributesPerElement) throw new InvalidDataException("SVG attributes");
                if (!reader.HasAttributes) continue;
                while (reader.MoveToNextAttribute())
                {
                    if (reader.Prefix == "xmlns" || reader.Name == "xmlns") continue;
                    var value = reader.Value.Trim();
                    if (value.Length > MaxAttribute) throw new InvalidDataException("SVG attribute length");
                    if (reader.LocalName == "d" && (pathTotal += value.Length) > MaxPathTotal) throw new InvalidDataException("SVG path length");
                    if (reader.LocalName is "filter" or "mask" or "clip-path" or "style" or "href") throw new InvalidDataException("SVG complex feature");
                    if (reader.LocalName == "base" && reader.NamespaceURI == "http://www.w3.org/XML/1998/namespace") throw new InvalidDataException("SVG base");
                    if (reader.LocalName == "href" && !value.StartsWith('#')) throw new InvalidDataException("SVG external reference");
                    if (reader.LocalName is "width" or "height" && reader.Depth == 1)
                    {
                        var dimension = Dimension.Match(value);
                        if (!dimension.Success || !double.TryParse(dimension.Groups["n"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var size) || size <= 0 || size > MaxDimension)
                            throw new InvalidDataException("SVG dimensions");
                    }
                    if (reader.LocalName == "viewBox" && reader.Depth == 1)
                    {
                        var parts = value.Split([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length != 4 || !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var w)
                            || !double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var h)
                            || !double.IsFinite(w) || !double.IsFinite(h) || w <= 0 || h <= 0 || w > MaxDimension || h > MaxDimension)
                            throw new InvalidDataException("SVG viewbox");
                    }
                    ValidateCss(value);
                }
                reader.MoveToElement();
            }
            else if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA) ValidateCss(reader.Value);
        }
        if (!root) throw new InvalidDataException("SVG root");
    }
    private static void ValidateCss(string value)
    {
        // CSS escapes/comments can conceal url() or @import; reject them rather than trying to interpret CSS here.
        if (value.Contains('\\') || value.Contains("/*", StringComparison.Ordinal) || value.Contains("@import", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("SVG CSS");
        if (CssUrlStart.IsMatch(value))
        {
            var remaining = CssUrl.Replace(value, m => m.Groups["ref"].Value.StartsWith('#') ? "" : throw new InvalidDataException("SVG URL"));
            if (CssUrlStart.IsMatch(remaining)) throw new InvalidDataException("SVG URL");
        }
    }
    internal static bool PngOutputWithinLimit(long bytes) => bytes >= 0 && bytes <= MaxPngBytes;
    internal static bool TryRasterize(byte[] svg, out byte[] png, Func<byte[], byte[]>? render = null)
    {
        png = [];
        try { Validate(svg); png = (render ?? Rasterize)(svg); return png.Length > 0; }
        catch (Exception error) when (error is InvalidDataException or XmlException or IOException or DllNotFoundException or EntryPointNotFoundException or InvalidOperationException or ArgumentException) { return false; }
    }
    private static byte[] Rasterize(byte[] svg)
    {
        IntPtr error = IntPtr.Zero, handle = IntPtr.Zero, surface = IntPtr.Zero, context = IntPtr.Zero;
        try
        {
            handle = rsvg_handle_new_from_data(svg, (nuint)svg.Length, out error);
            if (handle == IntPtr.Zero) throw new InvalidDataException("SVG parse");
            surface = cairo_image_surface_create(0, Width, Height);
            if (surface == IntPtr.Zero || cairo_surface_status(surface) != 0) throw new InvalidOperationException("Cairo surface");
            context = cairo_create(surface);
            if (context == IntPtr.Zero || cairo_status(context) != 0) throw new InvalidOperationException("Cairo context");
            var viewport = new Rectangle { X = 0, Y = 0, Width = Width, Height = Height };
            if (!rsvg_handle_render_document(handle, context, ref viewport, out error)) throw new InvalidDataException("SVG render");
            using var output = new MemoryStream();
            CairoWrite write = (_, data, length) =>
            {
                if (!PngOutputWithinLimit(output.Length + length)) return 11;
                var chunk = new byte[(int)length]; Marshal.Copy(data, chunk, 0, chunk.Length); output.Write(chunk); return 0;
            };
            var status = cairo_surface_write_to_png_stream(surface, write, IntPtr.Zero); GC.KeepAlive(write);
            if (status != 0) throw new InvalidDataException("PNG render");
            return output.ToArray();
        }
        finally
        {
            if (context != IntPtr.Zero) cairo_destroy(context);
            if (surface != IntPtr.Zero) cairo_surface_destroy(surface);
            if (handle != IntPtr.Zero) g_object_unref(handle);
            if (error != IntPtr.Zero) g_error_free(error);
        }
    }
    [StructLayout(LayoutKind.Sequential)] private struct Rectangle { public double X, Y, Width, Height; }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int CairoWrite(IntPtr closure, IntPtr data, uint length);
    [DllImport("librsvg-2.so.2", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr rsvg_handle_new_from_data(byte[] data, nuint length, out IntPtr error);
    [DllImport("librsvg-2.so.2", CallingConvention = CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool rsvg_handle_render_document(IntPtr handle, IntPtr cairo, ref Rectangle viewport, out IntPtr error);
    [DllImport("libcairo.so.2", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr cairo_image_surface_create(int format, int width, int height);
    [DllImport("libcairo.so.2", CallingConvention = CallingConvention.Cdecl)] private static extern int cairo_surface_status(IntPtr surface);
    [DllImport("libcairo.so.2", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr cairo_create(IntPtr surface);
    [DllImport("libcairo.so.2", CallingConvention = CallingConvention.Cdecl)] private static extern int cairo_status(IntPtr cairo);
    [DllImport("libcairo.so.2", CallingConvention = CallingConvention.Cdecl)] private static extern void cairo_destroy(IntPtr cairo);
    [DllImport("libcairo.so.2", CallingConvention = CallingConvention.Cdecl)] private static extern void cairo_surface_destroy(IntPtr surface);
    [DllImport("libcairo.so.2", CallingConvention = CallingConvention.Cdecl)] private static extern int cairo_surface_write_to_png_stream(IntPtr surface, CairoWrite write, IntPtr closure);
    [DllImport("libgobject-2.0.so.0", CallingConvention = CallingConvention.Cdecl)] private static extern void g_object_unref(IntPtr instance);
    [DllImport("libglib-2.0.so.0", CallingConvention = CallingConvention.Cdecl)] private static extern void g_error_free(IntPtr error);
}
