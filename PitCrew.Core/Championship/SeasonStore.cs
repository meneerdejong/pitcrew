using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PitCrewSharp.Core.Championship
{
    /// <summary>
    /// Serialiseerbare momentopname van een lopend kampioenschap. Bevat álle Driver-velden
    /// (skills én seizoensstatistieken) plus de ronde en het moeilijkheidsniveau, zodat een
    /// seizoen exact terugkomt zoals het was — anders dan de XML-export, die bewust alleen
    /// het spelformaat schrijft.
    /// </summary>
    public sealed class SeasonState
    {
        public int SchemaVersion { get; set; } = 1;

        /// <summary>Blijft gelijk voor de hele loop van dit kampioenschap. Vormt samen met het
        /// rondenummer de external_ref waarmee PitCrew een race herkent.</summary>
        public string SeasonId { get; set; } = string.Empty;

        /// <summary>
        /// Het id dat de server aan dit seizoen gaf. Nul zolang het nog niet is
        /// aangemeld. Nodig om rondes naar het juiste seizoen te sturen nadat de
        /// app opnieuw is opgestart - SeasonId hierboven is het eigen kenmerk,
        /// dit is dat van de server.
        /// </summary>
        public int ServerSeasonId { get; set; }

        public string VehicleClassName { get; set; } = string.Empty;
        public int CurrentRound { get; set; } = 1;
        public int DifficultyLevel { get; set; } = DifficultyMapper.MinLevel;

        /// <summary>A field at one level all season (a career season, <see cref="ChampionshipEngine.FixedLevel"/>); null when
        /// the field follows the player.</summary>
        public int? FixedLevel { get; set; }
        public List<Driver> Drivers { get; set; } = new();
        public List<SeasonRound> Calendar { get; set; } = new();
        public List<DriverFeedEntry> Feed { get; set; } = new();
        public PlayerProfile Player { get; set; } = new();
        /// <summary>Local round records awaiting a future safe synchronizer; older seasons have none.</summary>
        public List<PendingChampionshipRound> PendingRounds { get; set; } = new();
        public ChampionshipServerLedger Server { get; set; } = new();
    }

    /// <summary>Leest/schrijft een <see cref="SeasonState"/> als JSON (atomair, via .tmp).</summary>
    public static class SeasonStore
    {
        private static readonly JsonSerializerOptions Options = new()
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        public static void Save(string path, SeasonState state)
        {
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(state, Options));
            File.Move(tmp, path, overwrite: true);
        }

        public static SeasonState Load(string path)
        {
            var state = JsonSerializer.Deserialize<SeasonState>(File.ReadAllText(path), Options)
                        ?? throw new InvalidDataException("Het seizoensbestand is leeg of onleesbaar.");

            if (state.SchemaVersion != 1)
                throw new InvalidDataException($"Onbekende seizoens-schemaversie {state.SchemaVersion}.");

            return state;
        }
    }
}
