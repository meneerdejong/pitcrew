using System.Globalization;
using System.Text;
using PitCrewSharp.Core.Setup;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// The text of the setup test card on Carlo's tab, for the Windows and the Linux app alike (9 December 2026): the change,
/// whether PitCrew saw it in the car, how far the measuring is, and the verdict with what it rests on (corners compared,
/// passes on each side, the difference and its noise, and per corner the medians before and after).
/// </summary>
public static class SetupTestCard
{
    /// <summary>The card's main text and its per-corner lines ("" until there is a verdict).</summary>
    public static (string Main, string Corners) Text(SetupTest test, CarloPhrases? phrases)
    {
        var sb = new StringBuilder();
        sb.AppendLine(L.Get("ui.setup_test.change", phrases?.Describe(test.Change) ?? test.Change.Param.ToString()));

        if (test.State == SetupTestState.NotInCar)
            sb.AppendLine(L.Get("ui.setup_test.not_in", test.ValueBefore ?? ""));
        else if (test.State != SetupTestState.Waiting)
            sb.AppendLine(test.SeenChanged == true
                ? L.Get("ui.setup_test.seen", test.ValueBefore ?? "", test.ValueAfter ?? "")
                : L.Get("ui.setup_test.unseen"));

        var corners = new StringBuilder();
        switch (test.State)
        {
            case SetupTestState.Waiting:
            case SetupTestState.NotInCar:
                sb.Append(L.Get("ui.setup_test.waiting", test.PassesBefore));
                break;
            case SetupTestState.Measuring:
                sb.Append(L.Get("ui.setup_test.measuring", test.LapsAfter, SetupTest.LapsToJudge, test.PassesAfter));
                break;
            case SetupTestState.Done:
                sb.AppendLine(test.Verdict switch
                {
                    SetupTestVerdict.Better => L.Get("ui.setup_test.better"),
                    SetupTestVerdict.Worse => L.Get("ui.setup_test.worse"),
                    SetupTestVerdict.Unclear => L.Get("ui.setup_test.unclear"),
                    _ => L.Get("ui.setup_test.too_few"),
                });
                sb.Append(L.Get("ui.setup_test.compared", test.Corners.Count, test.PassesBefore, test.PassesAfter));
                if (float.IsFinite(test.LapDifference))
                    sb.AppendLine().Append(L.Get("ui.setup_test.difference",
                        test.LapDifference.ToString("+0.00;-0.00", CultureInfo.CurrentCulture),
                        test.LapNoise.ToString("0.00", CultureInfo.CurrentCulture)));
                foreach (var c in test.Corners)
                    corners.AppendLine(L.Get("ui.setup_test.corner", c.Turn,
                        c.Before.ToString("0.00", CultureInfo.CurrentCulture), c.After.ToString("0.00", CultureInfo.CurrentCulture),
                        c.PassesBefore, c.PassesAfter));
                break;
        }
        return (sb.ToString().TrimEnd(), corners.ToString().TrimEnd());
    }
}
