using System.Collections.Generic;
using System.Linq;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Core.Championship
{
    /// <summary>
    /// The player is out of a championship race (retired, DNF, disqualified): the round still counts, as a DNF for him and with
    /// the field's result for the AI. Until 22 October 2026 only a race the player finished was taken, so a retirement lost
    /// the AI's results of that round, never counted the player's DNF and left the round open (tools/champ-sim).
    ///
    /// What AMS2 does after a retirement is not in any recording yet: the race may go on with the player watching, or the game
    /// may go to the results. Both are covered. The result is taken as soon as every other car is home (finished or out), and
    /// when the game leaves the race before that, the last order seen counts, the cars still running classified where they ran.
    /// </summary>
    public sealed class RetiredRaceWatch
    {
        private List<(string Name, int Position, bool Dnf)>? _last;

        /// <summary>The player is out and the round waits for the field.</summary>
        public bool Waiting => _last != null;

        public static bool IsOut(RaceState state) => state is RaceState.Retired or RaceState.DNF or RaceState.Disqualified;

        /// <summary>
        /// A frame of the race. <paramref name="playerState"/> is the player's own state from the participant list: the game's
        /// race state belongs to the car on screen, which after a retirement may be another one.
        /// </summary>
        /// <returns>The classification once every other car is home; null while waiting, or when the player is not out.</returns>
        public List<(string Name, int Position, bool Dnf)>? Frame(IReadOnlyList<ParticipantData> participants, string? playerName,
            RaceState playerState)
        {
            if (!IsOut(playerState))
            {
                // On the grid or racing again: a restart, nothing waits any more (a finish is the ordinary way in)
                if (playerState is RaceState.NotStarted or RaceState.Racing) _last = null;
                return null;
            }

            var cars = participants.Where(p => p.IsActive && !string.IsNullOrWhiteSpace(p.Name)).ToList();
            if (cars.Count == 0) return null;   // the list is gone: what was seen last stays
            _last = cars.Select(p => (p.Name, p.RacePosition, IsOut(p.RaceState))).ToList();

            bool home = cars.Where(p => p.Name != playerName).All(p => p.RaceState == RaceState.Finished || IsOut(p.RaceState));
            return home ? Take() : null;
        }

        /// <summary>The game left the race: the last order seen if the player was out and the field not yet home, else null.</summary>
        public List<(string Name, int Position, bool Dnf)>? Left() => Take();

        public void Reset() => _last = null;

        private List<(string Name, int Position, bool Dnf)>? Take()
        {
            var result = _last;
            _last = null;
            return result;
        }
    }
}
