using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PitCrewSharp.Services.PaintBooth;

namespace PitCrewSharp.App;

/// <summary>
/// The car's own model seen from above and from its right side, shaded (a small software renderer over the Paint Booth's
/// triangles, 15 November 2026), with where its wheels stand. The model has no wheels: they are found from the wheel arches,
/// the gaps in the underside of the body seen from the side.
/// </summary>
public sealed class CarModelViews
{
    /// <summary>Pixels per metre of the pictures.</summary>
    public const double PxPerM = 160;

    /// <summary>From above, the nose at the top. Its pixel (0,0) is (MinX, MinZ).</summary>
    public required BitmapSource Top { get; init; }
    /// <summary>From the right side, the nose to the right. Its pixel (0,0) is (MaxZ, MaxY).</summary>
    public required BitmapSource Side { get; init; }
    public required float MinX { get; init; }
    public required float MaxX { get; init; }
    public required float MinY { get; init; }
    public required float MaxY { get; init; }
    public required float MinZ { get; init; }
    public required float MaxZ { get; init; }
    /// <summary>Where the axles are along the car (z, m; the front one is the smaller) and the wheels' radius (m).</summary>
    public required float FrontAxleZ { get; init; }
    public required float RearAxleZ { get; init; }
    public required float WheelRadius { get; init; }
    /// <summary>The ground under the model (y, m): the bottom of the wheels.</summary>
    public required float GroundY { get; init; }
    /// <summary>Half the distance between the left and right tyres' centres (m).</summary>
    public required float HalfTrack { get; init; }
    public required string ModelName { get; init; }
    public required bool SameGame { get; init; }
    /// <summary>The game the model was read from, by its name.</summary>
    public required string SourceName { get; init; }

    public float Length => MaxZ - MinZ;
    public float Width => MaxX - MinX;

    private static readonly (double X, double Y, double Z) TopLight = Normalize(-0.35, 0.8, -0.5);
    private static readonly (double X, double Y, double Z) SideLight = Normalize(0.75, 0.55, -0.35);

    public static CarModelViews Render(GlbMesh mesh, string modelName, bool sameGame, string sourceName)
    {
        // Above: u = x, v = z (nose, -z, at the top), nearer is higher y
        var (top, _, _) = Rasterize(mesh, (x, y, z) => ((x - mesh.MinX) * PxPerM, (z - mesh.MinZ) * PxPerM, y),
            (int)Math.Ceiling((mesh.MaxX - mesh.MinX) * PxPerM) + 2, (int)Math.Ceiling((mesh.MaxZ - mesh.MinZ) * PxPerM) + 2,
            normalSign: (nx, ny, nz) => ny, TopLight);
        // The right side: u = maxZ - z (nose to the right), v = maxY - y, nearer is higher x
        int sideW = (int)Math.Ceiling((mesh.MaxZ - mesh.MinZ) * PxPerM) + 2, sideH = (int)Math.Ceiling((mesh.MaxY - mesh.MinY) * PxPerM) + 2;
        var (side, sideCover, sideDepth) = Rasterize(mesh, (x, y, z) => ((mesh.MaxZ - z) * PxPerM, (mesh.MaxY - y) * PxPerM, x),
            sideW, sideH, normalSign: (nx, ny, nz) => nx, SideLight);

        var (front, rear, radius, ground) = FindWheels(sideCover, sideDepth, sideW, sideH, mesh);
        float halfTrack = Math.Max(0.5f, (mesh.MaxX - mesh.MinX) / 2 - 0.16f);
        return new CarModelViews
        {
            Top = top, Side = side, MinX = mesh.MinX, MaxX = mesh.MaxX, MinY = mesh.MinY, MaxY = mesh.MaxY, MinZ = mesh.MinZ, MaxZ = mesh.MaxZ,
            FrontAxleZ = front, RearAxleZ = rear, WheelRadius = radius, GroundY = ground, HalfTrack = halfTrack,
            ModelName = modelName, SameGame = sameGame, SourceName = sourceName,
        };
    }

    /// <summary>
    /// The axles from the arches: per column of the side picture the lowest point of the body; an arch is a stretch, in the
    /// front or the rear third, where that point stands well above the body's lowest line. Without arches (an open-wheel car,
    /// a model with its own wheel covers) the axles stand at a sixth of the length from either end.
    /// </summary>
    private static (float Front, float Rear, float Radius, float Ground) FindWheels(bool[] cover, float[] depth, int w, int h, GlbMesh mesh)
    {
        // The outer skin only: the liners inside the arches stand well inside the body's side and hide the opening in a
        // plain silhouette (the BMW M6 GT3 of AMS2, 15 November 2026)
        float outer = mesh.MaxX - 0.22f;
        var bottom = new int[w];
        for (int u = 0; u < w; u++)
        {
            bottom[u] = -1;
            for (int v = h - 1; v >= 0; v--) if (cover[v * w + u] && depth[v * w + u] >= outer) { bottom[u] = v; break; }
        }
        int lowest = bottom.Where(b => b >= 0).DefaultIfEmpty(h - 1).Max();
        float length = mesh.MaxZ - mesh.MinZ;
        int archPx = (int)(0.10 * PxPerM);

        // An arch: the highest point of the skin's underside in this third (not at the very end of the car, where a bumper
        // overhangs the diffuser), and the stretch around it that stays well above the lowest line, 0.4 to 1.0 m wide
        // No arch in the last eighth of either end: there a wing's end plates or a bumper over the diffuser stand high
        int margin = w / 8;
        (double Centre, double Width, int Top)? Arch(int from, int to)
        {
            int peak = -1;
            for (int u = from; u <= to; u++)
                if (bottom[u] >= 0 && (peak < 0 || bottom[u] < bottom[peak])) peak = u;
            if (peak < 0 || bottom[peak] >= lowest - archPx) return null;
            int l = peak, r = peak;
            while (l - 1 >= 0 && bottom[l - 1] >= 0 && bottom[l - 1] < lowest - archPx) l--;
            while (r + 1 < w && bottom[r + 1] >= 0 && bottom[r + 1] < lowest - archPx) r++;
            double width = r - l + 1;
            if (width < 0.4 * PxPerM) return null;
            // Wider than an arch: it runs into a sill or a diffuser that also stands high; the arch is around its highest point
            if (width > 1.0 * PxPerM || l < margin || r > w - 1 - margin) return (peak, 0.7 * PxPerM, bottom[peak]);
            return ((l + r) / 2.0, width, bottom[peak]);
        }

        // u runs from the tail (u = 0) to the nose
        var rearArch = Arch(margin, w * 2 / 5);
        var frontArch = Arch(w * 3 / 5, w - 1 - margin);
        float frontZ = frontArch is { } fa ? mesh.MaxZ - (float)(fa.Centre / PxPerM) : mesh.MinZ + length / 6;
        float rearZ = rearArch is { } ra ? mesh.MaxZ - (float)(ra.Centre / PxPerM) : mesh.MaxZ - length / 6;
        // The ground a few centimetres under the body; a wheel fills its arch up to a few centimetres under the arch's top
        float ground = mesh.MinY - 0.03f;
        var tops = new[] { frontArch, rearArch }.Where(a => a != null).Select(a => mesh.MaxY - (float)(a!.Value.Top / PxPerM)).ToList();
        float radius = tops.Count > 0 ? Math.Clamp((tops.Average() - 0.03f - ground) / 2, 0.27f, 0.40f) : 0.33f;
        return (frontZ, rearZ, radius, ground);
    }

    private static (BitmapSource Image, bool[] Cover, float[] Depth) Rasterize(GlbMesh mesh, Func<float, float, float, (double U, double V, double Depth)> project,
        int w, int h, Func<double, double, double, double> normalSign, (double X, double Y, double Z) light)
    {
        var depth = new float[w * h];
        Array.Fill(depth, float.MinValue);
        var shade = new float[w * h];
        var cover = new bool[w * h];
        var t = mesh.Triangles;
        for (int i = 0; i < t.Length; i += 9)
        {
            var a = project(t[i], t[i + 1], t[i + 2]);
            var b = project(t[i + 3], t[i + 4], t[i + 5]);
            var c = project(t[i + 6], t[i + 7], t[i + 8]);

            // The face's normal, turned towards the camera, lit from the front left and above
            double e1x = t[i + 3] - t[i], e1y = t[i + 4] - t[i + 1], e1z = t[i + 5] - t[i + 2];
            double e2x = t[i + 6] - t[i], e2y = t[i + 7] - t[i + 1], e2z = t[i + 8] - t[i + 2];
            double nx = e1y * e2z - e1z * e2y, ny = e1z * e2x - e1x * e2z, nz = e1x * e2y - e1y * e2x;
            double len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
            if (len < 1e-12) continue;
            nx /= len; ny /= len; nz /= len;
            if (normalSign(nx, ny, nz) < 0) { nx = -nx; ny = -ny; nz = -nz; }
            float lit = (float)(0.22 + 0.78 * Math.Max(0, nx * light.X + ny * light.Y + nz * light.Z));

            int minU = Math.Max(0, (int)Math.Floor(Math.Min(a.U, Math.Min(b.U, c.U))));
            int maxU = Math.Min(w - 1, (int)Math.Ceiling(Math.Max(a.U, Math.Max(b.U, c.U))));
            int minV = Math.Max(0, (int)Math.Floor(Math.Min(a.V, Math.Min(b.V, c.V))));
            int maxV = Math.Min(h - 1, (int)Math.Ceiling(Math.Max(a.V, Math.Max(b.V, c.V))));
            double area = (b.U - a.U) * (c.V - a.V) - (b.V - a.V) * (c.U - a.U);
            if (Math.Abs(area) < 1e-9)
            {
                // Edge-on: it still covers its pixels (thin wings, splitters seen flat)
                for (int v = minV; v <= maxV; v++)
                    for (int u = minU; u <= maxU; u++)
                    {
                        int k = v * w + u;
                        float d = (float)Math.Max(a.Depth, Math.Max(b.Depth, c.Depth));
                        if (d > depth[k]) { depth[k] = d; shade[k] = 0.3f; cover[k] = true; }
                    }
                continue;
            }
            for (int v = minV; v <= maxV; v++)
                for (int u = minU; u <= maxU; u++)
                {
                    double pu = u + 0.5, pv = v + 0.5;
                    double w0 = ((b.U - pu) * (c.V - pv) - (b.V - pv) * (c.U - pu)) / area;
                    double w1 = ((c.U - pu) * (a.V - pv) - (c.V - pv) * (a.U - pu)) / area;
                    double w2 = 1 - w0 - w1;
                    if (w0 < -0.01 || w1 < -0.01 || w2 < -0.01) continue;
                    float d = (float)(w0 * a.Depth + w1 * b.Depth + w2 * c.Depth);
                    int k = v * w + u;
                    if (d > depth[k]) { depth[k] = d; shade[k] = lit; cover[k] = true; }
                }
        }

        // The body in PitCrew's navy, lit; an outline where the body ends
        var pixels = new byte[w * h * 4];
        for (int v = 0; v < h; v++)
            for (int u = 0; u < w; u++)
            {
                int k = v * w + u;
                if (!cover[k]) continue;
                bool edge = u == 0 || v == 0 || u == w - 1 || v == h - 1 || !cover[k - 1] || !cover[k + 1] || !cover[k - w] || !cover[k + w];
                double s = shade[k];
                byte r = (byte)Math.Clamp(16 + 62 * s * s + 14 * s, 0, 255), g = (byte)Math.Clamp(20 + 70 * s * s + 16 * s, 0, 255), bl = (byte)Math.Clamp(34 + 96 * s * s + 24 * s, 0, 255);
                if (edge) { r = 0x46; g = 0x52; bl = 0x6E; }
                int p = k * 4;
                pixels[p] = bl; pixels[p + 1] = g; pixels[p + 2] = r; pixels[p + 3] = 255;
            }
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, pixels, w * 4);
        bmp.Freeze();
        return (bmp, cover, depth);
    }

    private static (double X, double Y, double Z) Normalize(double x, double y, double z)
    {
        double l = Math.Sqrt(x * x + y * y + z * z);
        return (x / l, y / l, z / l);
    }
}
