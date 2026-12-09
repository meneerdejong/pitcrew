using System;
using System.Collections.Generic;
using System.Linq;

namespace PitCrewSharp.Core.Championship
{
    /// <summary>
    /// How lap time follows the AI's skill in one session: each AI driver's median clean lap against the skill AMS2 was given,
    /// as a straight line in percent of the session's median AI lap. Within one session the track, the car, the weather and
    /// AMS2's own opponent slider are the same for everyone, so only the skills differ. <see cref="SkillFor"/> turns a lap time
    /// back into a skill: what a player's pace is worth as an AI (the offline league's profile, tools/league-sim), or what the
    /// log says a race skill gives (tools/champ-sim --ai-laps).
    /// </summary>
    /// <param name="Reference">The session's median AI lap (s): the zero of the line.</param>
    /// <param name="Intercept">Percent slower than the reference at skill 0.</param>
    /// <param name="Slope">Percent of lap time per 1.0 of skill (negative: more skill, faster).</param>
    public sealed record PaceLine(double Reference, double Intercept, double Slope, double R2, int Drivers)
    {
        /// <summary>Below this many percent per 1.0 of skill the line says nothing about skill (0.05 % per 0.1).</summary>
        public const double MinSlope = 0.5;

        /// <summary>Percent slower than the reference for this skill.</summary>
        public double PercentAt(double skill) => Intercept + Slope * skill;

        /// <summary>The skill whose lap time this is; null when the line is too flat to tell.</summary>
        public double? SkillFor(double lapTime) =>
            Math.Abs(Slope) < MinSlope ? null : ((lapTime / Reference - 1) * 100 - Intercept) / Slope;
    }

    public static class PaceCalibration
    {
        /// <summary>The line through the AI drivers of one session (each its skill and median clean lap); null below three
        /// drivers or when they all have the same skill.</summary>
        public static PaceLine? Fit(IEnumerable<(double Skill, double MedianLap)> drivers)
        {
            var d = drivers.Where(x => x.MedianLap > 0 && !double.IsNaN(x.Skill)).ToList();
            if (d.Count < 3) return null;
            double reference = Median(d.Select(x => x.MedianLap));
            var xs = d.Select(x => x.Skill).ToList();
            var ys = d.Select(x => (x.MedianLap / reference - 1) * 100).ToList();
            double mx = xs.Average(), my = ys.Average();
            double sxx = xs.Sum(x => (x - mx) * (x - mx));
            double sxy = xs.Zip(ys).Sum(p => (p.First - mx) * (p.Second - my));
            double syy = ys.Sum(y => (y - my) * (y - my));
            if (sxx <= 0) return null;
            double slope = sxy / sxx;
            double r2 = syy > 0 ? sxy * sxy / (sxx * syy) : 0;
            return new PaceLine(reference, my - slope * mx, slope, r2, d.Count);
        }

        public static double Median(IEnumerable<double> values)
        {
            var v = values.OrderBy(x => x).ToList();
            return v.Count == 0 ? double.NaN : v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2;
        }

        /// <summary>Lap-to-lap scatter that one slow lap does not blow up: the median distance from the median, scaled to
        /// a standard deviation (1.4826).</summary>
        public static double RobustSpread(IEnumerable<double> values)
        {
            var v = values.ToList();
            if (v.Count < 2) return 0;
            double m = Median(v);
            return 1.4826 * Median(v.Select(x => Math.Abs(x - m)));
        }

        /// <summary>A driver's clean laps for pace: not marked (invalid, pit, incident) and within this share of his median.</summary>
        public static List<double> Clean(IEnumerable<(double Time, bool Marked)> laps, double within = 0.02)
        {
            var unmarked = laps.Where(l => !l.Marked && l.Time > 0).Select(l => l.Time).ToList();
            if (unmarked.Count == 0) return unmarked;
            double m = Median(unmarked);
            return unmarked.Where(t => t <= m * (1 + within)).ToList();
        }
    }
}
