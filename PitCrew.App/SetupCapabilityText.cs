using System.Text.Json;
using PitCrewSharp.Core.Setup;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Views;

internal static class SetupCapabilityText
{
    internal static string Parameter(SetupParam parameter) =>
        L.Get("ui.setup.param." + JsonNamingPolicy.SnakeCaseLower.ConvertName(parameter.ToString()));

    internal static string Car(SetupCapabilityCar car, string? displayName)
    {
        var name = string.IsNullOrWhiteSpace(displayName) ? car.Car : displayName.Trim();
        return string.IsNullOrWhiteSpace(car.CarClass)
            ? L.Get("ui.setup.community.identity", name, car.Game)
            : L.Get("ui.setup.community.identity_class", name, car.Game, car.CarClass);
    }

    internal static string RowLabel(SetupCapabilityRow row) => row.Axle switch
    {
        Axle.Front => L.Get("speech.setup_on_axle", Parameter(row.Parameter), L.Get("speech.axle_front")),
        Axle.Rear => L.Get("speech.setup_on_axle", Parameter(row.Parameter), L.Get("speech.axle_rear")),
        _ => Parameter(row.Parameter),
    };

    internal static string State(SetupCapabilityState state) =>
        L.Get("ui.setup.community.state_" + state.ToString().ToLowerInvariant());

    internal static string Choice(SetupCapabilityState state) => state == SetupCapabilityState.Unknown
        ? L.Get("ui.setup.community.no_vote") : State(state);

    internal static string Summary(SetupCapabilityRow row)
    {
        var verdict = L.Get("ui.setup.community.verdict", State(row.State),
            L.Get("ui.setup.community.source_" + row.Source.ToString().ToLowerInvariant()));
        if (row.AdjustableVotes != 0 || row.FixedVotes != 0)
            verdict += " · " + L.Get("ui.setup.community.votes", row.AdjustableVotes, row.FixedVotes);
        return row.Pending ? verdict + " · " + L.Get("ui.setup.community.pending") : verdict;
    }
}
