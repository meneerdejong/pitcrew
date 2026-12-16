// How .NET writes floats and doubles: System.Text.Json, ToString() with no format, "R", "G", and the custom and
// fixed formats the app uses. The output (numbers.tsv) is the measurement the Rust port is tested against.
//
//   dotnet run -c Release -- numbers.tsv        (net10.0, any folder outside the repository)
//
// One line per measurement, tab separated: kind, type, the bits of the value in hex, the format, the text.
using System.Globalization;
using System.Text;
using System.Text.Json;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var inv = CultureInfo.InvariantCulture;
var sb = new StringBuilder();
sb.Append("# ").Append(System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription).Append('\n');

float[] floats =
{
    0f, -0f, 1f, 1.5f, 0.1f, 0.85f, 200f, 100f, -0.5f, -83.457f, 1e-3f, 1e-4f, 0.00012345f, 1e-5f, 1.2345e-5f, 9.9999e-5f,
    1.2345678e-7f, -2.5e-7f, 123456.7f, 999999f, 1e6f, 1234567f, 9999999f, 1e7f, 1.2345678e7f, 16777216f, 99999999f, 1e8f,
    1.5e8f, 123456790f, 999999990f, 1e9f, 1.5e9f, 1.2345678e10f, 1e14f, 1e15f, 1e16f, 1e20f, float.MaxValue, float.Epsilon,
    0.3f, 2.5f, 1f / 3f, 16777217f, 4.2e-4f,
};
double[] doubles =
{
    0d, -0d, 1d, 1.5d, 0.1d, 0.85d, 200d, 100d, -0.5d, -83.457d, 95.5d, 77.03d, 1e-3, 1e-4, 0.00012345, 1e-5, 1.2345e-5,
    9.9999e-5, 1.5e-7, 123456.7, 1e6, 1e7, 1e8, 1e9, 1e10, 1e14, 123456789012345d, 999999999999999d, 1e15,
    1234567890123456d, 1e16, 1.2345678901234567e16, 99999999999999990d, 1e17, 123456789012345678d,
    1.2345678901234567e18, 1e20, double.MaxValue, double.Epsilon, 0.3, 1d / 3d, 0.1 + 0.2, 4.2e-4,
};

foreach (var v in floats)
{
    var bits = BitConverter.SingleToUInt32Bits(v).ToString("x8");
    sb.Append($"json\tf32\t{bits}\t\t{JsonSerializer.Serialize(v)}\n");
    sb.Append($"string\tf32\t{bits}\t\t{v.ToString(inv)}\n");
    sb.Append($"string\tf32\t{bits}\tR\t{v.ToString("R", inv)}\n");
    sb.Append($"string\tf32\t{bits}\tG\t{v.ToString("G", inv)}\n");
    sb.Append($"string\tf32\t{bits}\tinterpolated\t{string.Create(inv, $"{v}")}\n");
}
foreach (var v in doubles)
{
    var bits = BitConverter.DoubleToUInt64Bits(v).ToString("x16");
    sb.Append($"json\tf64\t{bits}\t\t{JsonSerializer.Serialize(v)}\n");
    sb.Append($"string\tf64\t{bits}\t\t{v.ToString(inv)}\n");
    sb.Append($"string\tf64\t{bits}\tR\t{v.ToString("R", inv)}\n");
    sb.Append($"string\tf64\t{bits}\tG\t{v.ToString("G", inv)}\n");
    sb.Append($"string\tf64\t{bits}\tinterpolated\t{string.Create(inv, $"{v}")}\n");
}

// Custom and fixed formats, with the values that round to zero from below
string[] formats =
{
    "0", "0.0", "0.00", "0.000", "0.0000", "00.0", "00.000", "0.#", "0.##", "+0.0;-0.0", "+0.00;-0.00", "#,0", "#,0.0",
    "F0", "F1", "F2", "F3", "F4", "N0", "N1",
};
float[] formatFloats =
{
    0f, -0f, -0.04f, -0.05f, -0.049f, 0.04f, 0.05f, -0.004f, -0.005f, -0.00004f, -0.00005f, 0.00004f, 0.00005f, -0.4f,
    -0.5f, 0.5f, 1.5f, 2.5f, -2.5f, 0.42345f, 0.03125f, 0.09375f, 0.125f, 0.25f, 0.375f, 1.55f, -1.55f, 0.99996f,
    0.99995f, 12.3456f, 123.45675f, 17.04f, 112.4f, 9.95f, 99.95f, 999.5f, 1234.5f, 1234567.9f, 12345678f, 0.85f,
    83.536685f, -0.00001f, 1e-10f, -1e-10f, 59.9996f, 5.5f, 6.5f, 0.15f, 0.35f,
};
double[] formatDoubles =
{
    0d, -0d, -0.04, -0.05, -0.049, 0.04, 0.05, -0.004, -0.005, -0.00004, -0.00005, 0.00004, 0.00005, -0.4, -0.5, 0.5, 1.5,
    2.5, -2.5, 0.42345, 0.03125, 0.09375, 0.125, 0.25, 0.375, 1.55, -1.55, 0.99996, 0.99995, 12.3456, 123.45675, 17.04,
    112.4, 9.95, 99.95, 999.5, 1234.5, 1234567.9, 12345678d, 0.85, 83.536685, -0.00001, 1e-10, -1e-10, 59.9996, 5.5, 6.5,
    0.15, 0.35, 0.00015, 0.00025, 0.62345, 0.123449, 2.675, 1.005, 0.285, 1.0000000000000002, 123456789012345.6,
};
foreach (var f in formats)
{
    foreach (var v in formatFloats)
        sb.Append($"format\tf32\t{BitConverter.SingleToUInt32Bits(v):x8}\t{f}\t{v.ToString(f, inv)}\n");
    foreach (var v in formatDoubles)
        sb.Append($"format\tf64\t{BitConverter.DoubleToUInt64Bits(v):x16}\t{f}\t{v.ToString(f, inv)}\n");
}

var path = args.Length > 0 ? args[0] : "numbers.tsv";
File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
Console.WriteLine($"{path}: {sb.ToString().Split('\n').Length - 1} lines");
