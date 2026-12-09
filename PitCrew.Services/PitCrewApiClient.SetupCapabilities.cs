using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using PitCrewSharp.Core.Setup;

namespace PitCrewSharp.Services;

public partial class PitCrewApiClient
{
    internal sealed record SetupCapabilityAuth(string BaseUrl, int User, string Token);
    private SetupCapabilityAuth? _setupCapabilityAuth;
    private SetupCapabilityService? _setupCapabilityService;

    public SetupCapabilityService SetupCapabilityService => LazyInitializer.EnsureInitialized(
        ref _setupCapabilityService, () => new SetupCapabilityService(this));
    internal SetupCapabilityAuth? CapabilityAuth => Volatile.Read(ref _setupCapabilityAuth);

    private void SetCapabilityAuth(string? token, int? user, string baseUrl) =>
        Volatile.Write(ref _setupCapabilityAuth, token is { Length: > 0 } && user is > 0
            ? new(baseUrl.TrimEnd('/'), user.Value, token) : null);

    private void RemoveCapabilityAccount(SetupCapabilityAuth? auth)
    {
        if (auth == null) return;
        Interlocked.CompareExchange(ref _setupCapabilityAuth, null, auth);
        SetupCapabilityService.Forget(auth.BaseUrl, auth.User);
    }

    internal async Task<SetupCapabilityResponse?> SetupCapabilitiesAsync(string baseUrl, string token,
        SetupCapabilityCar car, SetupCapabilityEdit? edit, CancellationToken cancellationToken)
    {
        var url = $"{baseUrl}/api/setup-capabilities";
        if (edit == null)
            url += $"?game={Uri.EscapeDataString(car.Game)}&car={Uri.EscapeDataString(car.Car)}&car_class={Uri.EscapeDataString(car.CarClass)}";
        using var request = new HttpRequestMessage(edit == null ? HttpMethod.Get : HttpMethod.Put, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (edit != null)
            request.Content = JsonContent.Create(new
            {
                game = car.Game, car = car.Car, car_class = car.CarClass,
                parameter = edit.Parameter.ToString(), axle = edit.Axle.ToString(),
                state = edit.State.ToString().ToLowerInvariant(),
            });
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            using var response = await _client.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode is System.Net.HttpStatusCode.BadRequest
                or System.Net.HttpStatusCode.RequestEntityTooLarge or System.Net.HttpStatusCode.UnprocessableEntity)
                return new(Array.Empty<SetupCapabilityVote>(), Rejected: true);
            return response.IsSuccessStatusCode
                ? await response.Content.ReadFromJsonAsync<SetupCapabilityResponse>(_jsonOptions, timeout.Token).ConfigureAwait(false)
                : null;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException or ObjectDisposedException)
        {
            return null;
        }
    }
}
