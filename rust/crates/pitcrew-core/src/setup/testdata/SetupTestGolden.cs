// Use a .NET 10 console project referencing the C# PitCrew.Core that contains SetupTest.
// This replays the seeded passes from tools/limit-test, recording the numeric verdict and every corner.
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Setup;
using System.Globalization;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var rng = new Random(7);
var change = new SetupChange(SetupParam.AntiRollBar, Axle.Front, Adjust.Down, Symptom.ExitWheelspin, 1, 2);
CornerRun Pass(int lap, int turn, float shift) => new() {
    TurnNumber = turn, Lap = lap, Valid = true,
    CornerTime = 4 + turn + shift + (float)(rng.NextDouble() - .5) * .1f,
};
foreach (float shift in new[] { -.15f, .15f, 0f, -.01f })
{
    var earlier = from lap in Enumerable.Range(0, 3) from turn in Enumerable.Range(1, 4) select Pass(lap, turn, 0);
    var test = new SetupTest(change, "P5", 0, earlier);
    for (int lap = 3; lap < 6; lap++)
        for (int turn = 1; turn <= 4; turn++) test.AddRun(0, Pass(lap, turn, 0));
    test.NewStint(1, "P4");
    for (int lap = 10; lap < 16; lap++)
        for (int turn = 1; turn <= 4; turn++) test.AddRun(1, Pass(lap, turn, shift));
    test.Judge();
    Console.WriteLine($"{test.Verdict} {test.LapDifference:F6} {test.LapNoise:F6}");
    foreach (var corner in test.Corners)
        Console.WriteLine($"{corner.Turn} {corner.Before:F6} {corner.After:F6} {corner.Noise:F6}");
}
