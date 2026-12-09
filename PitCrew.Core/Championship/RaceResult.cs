namespace PitCrewSharp.Core.Championship
{
    /// <summary>Uitslag van één coureur in één race, invoer voor ChampionshipEngine.ProcessRaceResults.</summary>
    public class RaceResult
    {
        public int DriverId { get; set; }

        /// <summary>1 t/m aantal deelnemers. Wordt genegeerd als Dnf true is.</summary>
        public int FinishingPosition { get; set; }

        public bool Dnf { get; set; }
    }
}
