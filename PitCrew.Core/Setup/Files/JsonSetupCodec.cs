using System.Text;
using System.Text.Json;

namespace PitCrewSharp.Core.Setup.Files;

/// <summary>
/// ACC's setups and BeamNG's vehicle configurations are JSON. Every number, text and true/false becomes a value named by
/// its path (<c>advancedSetup.dampers.bumpSlow[2]</c>), with its byte position, so a change replaces just that token and
/// the game's own layout (tabs, key order, number spelling) stays.
/// </summary>
internal static class JsonSetupCodec
{
    internal static List<SetupValue> Read(byte[] data, SetupFormat format)
    {
        var options = new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        // A byte-order mark is not JSON; skip it and keep the offsets in the whole file.
        int bom = data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF ? 3 : 0;
        var reader = new Utf8JsonReader(data.AsSpan(bom), options);
        var values = new List<SetupValue>();
        // One frame per open object or array: its path, and for an array the next index.
        var frames = new Stack<(string Path, bool Array, int Index)>();
        string? property = null;

        string Here()
        {
            if (frames.Count == 0) return "";
            var f = frames.Peek();
            if (f.Array)
            {
                frames.Pop();
                frames.Push((f.Path, true, f.Index + 1));
                return $"{f.Path}[{f.Index}]";
            }
            var p = property ?? "";
            return f.Path.Length == 0 ? p : $"{f.Path}.{p}";
        }

        try
        {
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.PropertyName:
                        property = reader.GetString();
                        break;
                    case JsonTokenType.StartObject:
                    case JsonTokenType.StartArray:
                        frames.Push((Here(), reader.TokenType == JsonTokenType.StartArray, 0));
                        break;
                    case JsonTokenType.EndObject:
                    case JsonTokenType.EndArray:
                        frames.Pop();
                        break;
                    case JsonTokenType.Number:
                    case JsonTokenType.String:
                    case JsonTokenType.True:
                    case JsonTokenType.False:
                    {
                        var path = Here();
                        int start = bom + (int)reader.TokenStartIndex;
                        bool str = reader.TokenType == JsonTokenType.String;
                        int len = reader.ValueSpan.Length + (str ? 2 : 0);
                        string raw = str ? reader.GetString() ?? "" : Encoding.UTF8.GetString(reader.ValueSpan);
                        var (param, axle) = format == SetupFormat.AccJson ? AccParam(path) : (null, Axle.Both);
                        values.Add(new SetupValue
                        {
                            Key = path, Raw = raw,
                            Kind = reader.TokenType switch
                            {
                                JsonTokenType.Number => SetupValueKind.Number,
                                JsonTokenType.String => SetupValueKind.Text,
                                _ => SetupValueKind.Bool,
                            },
                            Param = param, Axle = axle,
                            Start = start, Length = len,
                            Encoding = str ? ValueEncoding.JsonString : ValueEncoding.Text,
                        });
                        break;
                    }
                }
            }
        }
        catch (JsonException e)
        {
            throw new SetupFormatException($"{SetupFiles.GameName(format)}: the file is not valid JSON ({e.Message}).");
        }
        return values;
    }

    /// <summary>
    /// ACC's names to ours. Arrays of four run LF, RF, LR, RR; brakeDuct is [front, rear]. The numbers are clicks of the
    /// garage list, not pressures or degrees: what a click is worth differs per car.
    /// </summary>
    private static (SetupParam?, Axle) AccParam(string path)
    {
        int dot = path.LastIndexOf('.');
        var leaf = path[(dot + 1)..];
        int bracket = leaf.IndexOf('[');
        int index = bracket < 0 ? -1 : int.Parse(leaf[(bracket + 1)..leaf.IndexOf(']')]);
        var name = bracket < 0 ? leaf : leaf[..bracket];
        // The pit stops repeat the tyre block; those are not the car's setup.
        if (path.Contains("pitStrategy", StringComparison.Ordinal)) return (null, Axle.Both);

        Axle FourWheels() => index switch { 0 or 1 => Axle.Front, 2 or 3 => Axle.Rear, _ => Axle.Both };
        return name switch
        {
            "tyrePressure" => (SetupParam.TyrePressure, FourWheels()),
            "camber" => (SetupParam.Camber, FourWheels()),
            "toe" => (SetupParam.Toe, FourWheels()),
            "casterLF" or "casterRF" => (SetupParam.Caster, Axle.Front),
            "tC1" => (SetupParam.TractionControl, Axle.Both),
            "abs" => (SetupParam.Abs, Axle.Both),
            "eCUMap" => (SetupParam.EngineMap, Axle.Both),
            "aRBFront" => (SetupParam.AntiRollBar, Axle.Front),
            "aRBRear" => (SetupParam.AntiRollBar, Axle.Rear),
            "wheelRate" => (SetupParam.Springs, FourWheels()),
            "bumpStopWindow" => (SetupParam.Packers, FourWheels()),
            "brakeTorque" => (SetupParam.BrakePressure, Axle.Both),
            "brakeBias" => (SetupParam.BrakeBias, Axle.Both),
            "bumpSlow" => (SetupParam.SlowBump, FourWheels()),
            "bumpFast" => (SetupParam.FastBump, FourWheels()),
            "reboundSlow" => (SetupParam.SlowRebound, FourWheels()),
            "reboundFast" => (SetupParam.FastRebound, FourWheels()),
            "rideHeight" => (SetupParam.RideHeight, Axle.Both),
            "splitter" => (SetupParam.FrontWing, Axle.Front),
            "rearWing" => (SetupParam.RearWing, Axle.Rear),
            "brakeDuct" => (SetupParam.BrakeDucts, index == 0 ? Axle.Front : index == 1 ? Axle.Rear : Axle.Both),
            "preload" => (SetupParam.DiffPreload, Axle.Both),
            _ => (null, Axle.Both),
        };
    }
}
