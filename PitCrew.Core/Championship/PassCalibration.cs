using System;
using System.Collections.Generic;
using System.Linq;

namespace PitCrewSharp.Core.Championship
{
    /// <summary>
    /// How a duel goes in this game, learnt from the AI (the passing counterpart of <see cref="PaceLine"/>): the log-odds of
    /// a pass as B0 + B1 · advantage + B2 · (aggression - defending). A duel is a lap that one car starts within
    /// <see cref="PassCalibration.DuelGap"/> behind another of its class on the same lap, passed when it ends the lap ahead
    /// (AiLapLog's duels). The advantage is the defender's lap as driven minus the attacker's race pace (his median clean
    /// lap): what the laps show. A duel happens on a lap the attacker caught up, so when he was quick; learnt from AI duels
    /// read the same way, that is in the numbers and a player's duels can be read with them (tools/league-sim).
    /// </summary>
    public sealed record PassModel(double B0, double B1, double B2, int Duels, int Passes)
    {
        /// <summary>Until there are duels to learn from: half the time at half a second a lap, three per second a lap, and
        /// attacking against defending worth three per 1.0 (tools/league-sim's world).</summary>
        public static readonly PassModel Default = new(-1.5, 3.0, 3.0, 0, 0);

        public double Chance(double advantage, double attack, double defend) =>
            1 / (1 + Math.Exp(-(B0 + B1 * advantage + B2 * (attack - defend))));
    }

    public static class PassCalibration
    {
        /// <summary>A lap started this close behind (s, at the line) is a duel.</summary>
        public const double DuelGap = 1.0;

        /// <summary>Below this many duels the fit is not tried.</summary>
        public const int MinDuels = 50;

        /// <summary>
        /// The model through these duels (advantage s a lap, aggression minus defending, passed), by Newton's method from
        /// <paramref name="start"/> with a little ridge (a set where every pass had a bigger advantage than every failure
        /// has no finite answer). Null below <see cref="MinDuels"/> or when it does not converge to numbers.
        /// </summary>
        public static PassModel? Fit(IReadOnlyCollection<(double Advantage, double Craft, bool Passed)> duels, PassModel? start = null)
        {
            if (duels.Count < MinDuels) return null;
            var s = start ?? PassModel.Default;
            var b = new[] { s.B0, s.B1, s.B2 };
            for (int iteration = 0; iteration < 25; iteration++)
            {
                var g = new double[3];
                var h = new double[3, 3];
                foreach (var (advantage, craft, passed) in duels)
                {
                    double p = 1 / (1 + Math.Exp(-(b[0] + b[1] * advantage + b[2] * craft)));
                    double w = p * (1 - p), y = (passed ? 1 : 0) - p;
                    g[0] += y; g[1] += y * advantage; g[2] += y * craft;
                    h[0, 0] += w; h[0, 1] += w * advantage; h[0, 2] += w * craft;
                    h[1, 1] += w * advantage * advantage; h[1, 2] += w * advantage * craft; h[2, 2] += w * craft * craft;
                }
                h[1, 0] = h[0, 1]; h[2, 0] = h[0, 2]; h[2, 1] = h[1, 2];
                for (int k = 0; k < 3; k++)
                {
                    h[k, k] += 1e-3;
                    g[k] -= 1e-3 * (b[k] - (k == 0 ? PassModel.Default.B0 : k == 1 ? PassModel.Default.B1 : PassModel.Default.B2));
                }
                var step = Solve(h, g);
                if (step.Any(v => double.IsNaN(v) || double.IsInfinity(v))) return null;
                for (int k = 0; k < 3; k++) b[k] += step[k];
                if (step.Max(Math.Abs) < 1e-7) break;
            }
            return new PassModel(b[0], b[1], b[2], duels.Count, duels.Count(d => d.Passed));
        }

        private static double[] Solve(double[,] a, double[] v)
        {
            var m = (double[,])a.Clone();
            var x = (double[])v.Clone();
            for (int c = 0; c < 3; c++)
            {
                int pivot = c;
                for (int r = c + 1; r < 3; r++) if (Math.Abs(m[r, c]) > Math.Abs(m[pivot, c])) pivot = r;
                if (pivot != c)
                {
                    for (int k = 0; k < 3; k++) (m[c, k], m[pivot, k]) = (m[pivot, k], m[c, k]);
                    (x[c], x[pivot]) = (x[pivot], x[c]);
                }
                for (int r = c + 1; r < 3; r++)
                {
                    double f = m[r, c] / m[c, c];
                    for (int k = c; k < 3; k++) m[r, k] -= f * m[c, k];
                    x[r] -= f * x[c];
                }
            }
            for (int r = 2; r >= 0; r--)
            {
                for (int k = r + 1; k < 3; k++) x[r] -= m[r, k] * x[k];
                x[r] /= m[r, r];
            }
            return x;
        }
    }
}
