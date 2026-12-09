using System.Diagnostics;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// HTTP Client for PitCrew Server API
/// Handles authentication, sessions, and telemetry upload
/// </summary>
public partial class PitCrewApiClient : IDisposable
{
    private readonly HttpClient _client;
    private readonly JsonSerializerOptions _jsonOptions;
    
    private string? _token;
    private string? _username;
    private int? _userId;
    
    public string BaseUrl { get; set; } = "https://api.pitcrewdrive.nl";
    public bool IsLoggedIn => !string.IsNullOrEmpty(_token);
    public string? Username => _username;
    /// <summary>The display name (what others see and Fred and Ed say); empty when the player chose none. From the login or
    /// the profile.</summary>
    public string DisplayName { get; private set; } = "";
    public int? UserId => _userId;
    public string? AuthToken => _token;

    /// <summary>Event raised when a 401 Unauthorized response is received (token expired/invalid)</summary>
    public event EventHandler? OnTokenExpired;

    /// <summary>Invalidate token and notify listeners when server returns 401</summary>
    private void HandleTokenExpired()
    {
        SyncFileLog("TOKEN EXPIRED: Server returned 401 — clearing token");
        SetCapabilityAuth(null, null, BaseUrl);
        _token = null;
        _username = null;
        DisplayName = "";
        _userId = null;
        _client.DefaultRequestHeaders.Authorization = null;
        OnTokenExpired?.Invoke(this, EventArgs.Empty);
        OnLoginStatusChanged?.Invoke(this, false);
    }

    /// <summary>Signaling revokes only the identity it authenticated, never a later login.</summary>
    public void InvalidateSession(string? authenticatedToken)
    {
        if (authenticatedToken != null && authenticatedToken == _token) HandleTokenExpired();
    }

    public event EventHandler<string>? OnError;
    public event EventHandler<bool>? OnLoginStatusChanged;

    /// <summary>
    /// Safely deserialize JSON response. Returns null with a clear error when server returns HTML/plaintext instead of JSON.
    /// </summary>
    private T? SafeDeserialize<T>(string responseBody, out string? parseError) where T : class
    {
        parseError = null;
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            parseError = L.Get("ui.api.empty_response");
            return null;
        }
        var trimmed = responseBody.TrimStart();
        if (trimmed.StartsWith('<'))
        {
            parseError = L.Get("ui.api.html_response");
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize<T>(responseBody, _jsonOptions);
        }
        catch (JsonException)
        {
            // Truncate response for logging
            var preview = responseBody.Length > 80 ? responseBody[..80] + "..." : responseBody;
            parseError = L.Get("ui.api.invalid_json", preview);
            return null;
        }
    }

    /// <summary>
    /// De server zegt dat dit account niet meer bestaat of geblokkeerd is
    /// (401 met code "account_gone"). Het token is dan al gewist. Anders dan
    /// OnTokenExpired helpt opnieuw inloggen hier niet.
    /// </summary>
    public event EventHandler? OnAccountGone;

    private readonly object _accountGoneLock = new();

    private void HandleAccountGone()
    {
        lock (_accountGoneLock)
        {
            // Alleen de eerste keer: lopende verzoeken krijgen daarna ook een 401,
            // maar dan is er geen token meer en valt er niets te melden.
            if (_token == null) return;
            SyncFileLog("ACCOUNT GONE: server meldt dat het account niet meer bestaat of geblokkeerd is");
            RemoveCapabilityAccount(CapabilityAuth);
            _token = null;
            _username = null;
            DisplayName = "";
            _userId = null;
            _client.DefaultRequestHeaders.Authorization = null;
        }
        OnAccountGone?.Invoke(this, EventArgs.Empty);
        OnLoginStatusChanged?.Invoke(this, false);
    }

    /// <summary>
    /// Kijkt mee naar elke 401. Er zijn tientallen aanroepen die elk hun eigen
    /// foutafhandeling hebben; op één plek meekijken vangt ze allemaal, ook de
    /// aanroepen die een 401 nu gewoon als "mislukt" behandelen.
    /// </summary>
    private sealed class AccountGoneHandler : DelegatingHandler
    {
        private readonly Action _onGone;
        private readonly Action _onExpired;
        private readonly Func<string?, bool> _isCurrent;

        public AccountGoneHandler(Action onGone, Action onExpired, Func<string?, bool> isCurrent, HttpMessageHandler? inner = null)
            : base(inner ?? new HttpClientHandler()) { _onGone = onGone; _onExpired = onExpired; _isCurrent = isCurrent; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized
                && _isCurrent(request.Headers.Authorization?.Parameter))
            {
                bool gone = false;
                try
                {
                    // Bufferen, zodat de aanroeper de body daarna gewoon nog kan lezen.
                    await response.Content.LoadIntoBufferAsync();
                    var body = await response.Content.ReadAsStringAsync(cancellationToken);
                    gone = body.Contains("\"account_gone\"", StringComparison.Ordinal);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
                {
                    // Body niet leesbaar: dan is het voor ons een gewone 401.
                }
                if (_isCurrent(request.Headers.Authorization?.Parameter))
                {
                    if (gone) _onGone(); else _onExpired();
                }
            }
            return response;
        }
    }

    /// <param name="innerHandler">Alleen voor tests: speelt de server na. De app gebruikt de standaard.</param>
    public PitCrewApiClient(HttpMessageHandler? innerHandler = null)
    {
        _client = new HttpClient(new AccountGoneHandler(HandleAccountGone, HandleTokenExpired, token => token != null && token == _token, innerHandler))
        {
            Timeout = TimeSpan.FromSeconds(120)
        };
        _client.DefaultRequestHeaders.Add("X-Client-Source", "app");

        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
    }

    #region Authentication

    /// <summary>
    /// Test connection to server
    /// </summary>
    public async Task<bool> TestConnectionAsync()
    {
        try
        {
            var response = await _client.GetAsync($"{BaseUrl}/health");
            if (response.IsSuccessStatusCode)
            {
                var content = await response.Content.ReadAsStringAsync();
                return content.Contains("\"status\":\"ok\"");
            }
            return false;
        }
        catch (Exception ex)
        {
            OnError?.Invoke(this, $"Connection failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Register a new user account
    /// </summary>
    public async Task<RegisterResult> RegisterAsync(string username, string email, string password)
    {
        try
        {
            var request = new { username, email, password };
            var json = JsonSerializer.Serialize(request, _jsonOptions);
            var content = new StringContent(json, Encoding.UTF8, "application/json");
            
            var response = await _client.PostAsync($"{BaseUrl}/api/register", content);
            var responseJson = await response.Content.ReadAsStringAsync();
            
            if (response.IsSuccessStatusCode)
            {
                var result = SafeDeserialize<RegisterResponse>(responseJson, out var parseErr);
                return new RegisterResult
                {
                    Success = result != null,
                    UserId = result?.UserId ?? 0,
                    Message = result?.Message ?? parseErr ?? L.Get("ui.api.registered")
                };
            }
            else
            {
                var error = SafeDeserialize<ErrorResponse>(responseJson, out var parseErr);
                return new RegisterResult
                {
                    Success = false,
                    Error = error?.Error ?? parseErr ?? L.Get("ui.account.register_failed")
                };
            }
        }
        catch (Exception ex)
        {
            return new RegisterResult
            {
                Success = false,
                Error = ex.Message
            };
        }
    }

    /// <summary>
    /// Login with username and password
    /// </summary>
    public async Task<LoginResult> LoginAsync(string username, string password, CancellationToken cancellationToken = default)
    {
        try
        {
            var request = new { username, password };
            var json = JsonSerializer.Serialize(request, _jsonOptions);
            var content = new StringContent(json, Encoding.UTF8, "application/json");
            
            var loginBaseUrl = BaseUrl;
            var response = await _client.PostAsync($"{loginBaseUrl}/api/login", content, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var responseJson = await response.Content.ReadAsStringAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (response.IsSuccessStatusCode)
            {
                var result = SafeDeserialize<LoginResponse>(responseJson, out _);
                if (result != null && !string.IsNullOrEmpty(result.Token))
                {
                    _client.CancelPendingRequests();
                    _token = result.Token;
                    _username = result.Username ?? username;
                    _userId = result.UserId;
                    DisplayName = result.DisplayName ?? "";
                    
                    // Set auth header for future requests
                    _client.DefaultRequestHeaders.Authorization = 
                        new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _token);
                    SetCapabilityAuth(result.Token, result.UserId, loginBaseUrl);
                    
                    OnLoginStatusChanged?.Invoke(this, true);
                    
                    return new LoginResult
                    {
                        Success = true,
                        Username = _username,
                        Token = _token
                    };
                }
            }
            
            var error = SafeDeserialize<ErrorResponse>(responseJson, out var parseErr);
            return new LoginResult
            {
                Success = false,
                Error = error?.Error ?? parseErr ?? L.Get("ui.account.login_failed")
            };
        }
        catch (Exception ex)
        {
            return new LoginResult
            {
                Success = false,
                Error = ex.Message
            };
        }
    }

    /// <summary>
    /// Logout and clear credentials
    /// </summary>
    public void Logout()
    {
        SetCapabilityAuth(null, null, BaseUrl);
        _client.CancelPendingRequests();
        _token = null;
        _username = null;
        DisplayName = "";
        _userId = null;
        _client.DefaultRequestHeaders.Authorization = null;
        OnLoginStatusChanged?.Invoke(this, false);
    }

    /// <summary>
    /// Verwijdert het account op de server, met al zijn gegevens. Wist niets
    /// lokaal: dat doet de app pas als dit gelukt is.
    /// </summary>
    public async Task<AccountDeleteResult> DeleteAccountAsync(string password)
    {
        var account = CapabilityAuth;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, $"{BaseUrl}/api/profile")
            {
                Content = JsonContent.Create(new { password })
            };
            using var response = await _client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();

            if (response.IsSuccessStatusCode)
            {
                // 202 + completed=false: account is geblokkeerd, de server maakt
                // het wissen later af. Voor de app is het account in beide gevallen weg.
                var completed = true;
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("completed", out var c) && c.ValueKind == JsonValueKind.False)
                        completed = false;
                }
                catch (JsonException) { }
                SyncFileLog($"DELETE ACCOUNT: HTTP {(int)response.StatusCode} completed={completed}");
                RemoveCapabilityAccount(account);
                return new AccountDeleteResult { Success = true, Completed = completed };
            }

            var error = SafeDeserialize<ErrorResponse>(body, out var parseErr);
            SyncFileLog($"DELETE ACCOUNT FAILED: HTTP {(int)response.StatusCode}");
            return new AccountDeleteResult
            {
                Success = false,
                WrongPassword = response.StatusCode == System.Net.HttpStatusCode.Forbidden,
                Error = error?.Error ?? parseErr ?? $"HTTP {(int)response.StatusCode}"
            };
        }
        catch (Exception ex)
        {
            return new AccountDeleteResult { Success = false, Error = ex.Message };
        }
    }

    /// <summary>
    /// Zet een kopie van alle eigen gegevens in een map: pitcrew-gegevens.json
    /// plus per sessie met telemetrie een CSV. Alles wordt rechtstreeks naar
    /// schijf gestreamd; een telemetrie-export kan honderden MB's zijn.
    /// </summary>
    public async Task<DataExportResult> ExportMyDataAsync(string targetFolder,
        IProgress<(int Done, int Total)>? progress = null, CancellationToken ct = default)
    {
        const string CsvPrefix = "/api/profile/export/sessions/";
        try
        {
            Directory.CreateDirectory(targetFolder);
            var jsonPath = Path.Combine(targetFolder, "pitcrew-gegevens.json");
            using (var response = await _client.GetAsync($"{BaseUrl}/api/profile/export",
                       HttpCompletionOption.ResponseHeadersRead, ct))
            {
                if (!response.IsSuccessStatusCode)
                    return new DataExportResult { Error = $"HTTP {(int)response.StatusCode}" };
                await using var file = File.Create(jsonPath);
                await response.Content.CopyToAsync(file, ct);
            }

            var downloads = new List<(int SessionId, string Path)>();
            await using (var file = File.OpenRead(jsonPath))
            using (var doc = await JsonDocument.ParseAsync(file, cancellationToken: ct))
            {
                if (doc.RootElement.TryGetProperty("rijden", out var driving)
                    && driving.TryGetProperty("sessies", out var sessions)
                    && sessions.ValueKind == JsonValueKind.Array)
                {
                    foreach (var s in sessions.EnumerateArray())
                    {
                        if (s.TryGetProperty("id", out var id) && id.TryGetInt32(out var sessionId)
                            && s.TryGetProperty("telemetrie", out var tel)
                            && tel.TryGetProperty("csv", out var csv) && csv.ValueKind == JsonValueKind.String
                            // Alleen onze eigen exportpaden volgen: het token gaat mee met het verzoek.
                            && csv.GetString() is { } path && path.StartsWith(CsvPrefix, StringComparison.Ordinal))
                        {
                            downloads.Add((sessionId, path));
                        }
                    }
                }
            }

            for (var i = 0; i < downloads.Count; i++)
            {
                progress?.Report((i, downloads.Count));
                var (sessionId, path) = downloads[i];
                using var response = await _client.GetAsync($"{BaseUrl}{path}", HttpCompletionOption.ResponseHeadersRead, ct);
                if (!response.IsSuccessStatusCode)
                    return new DataExportResult { Error = L.Get("ui.api.export_session_http", sessionId, (int)response.StatusCode), Sessions = i };
                await using var file = File.Create(Path.Combine(targetFolder, $"sessie-{sessionId}-telemetrie.csv"));
                await response.Content.CopyToAsync(file, ct);
            }
            progress?.Report((downloads.Count, downloads.Count));
            SyncFileLog($"EXPORT OK: {downloads.Count} telemetriebestanden");
            return new DataExportResult { Success = true, Sessions = downloads.Count };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SyncFileLog($"EXPORT FAILED: {ex.Message}");
            return new DataExportResult { Error = ex.Message };
        }
    }

    #endregion

    #region Sessions

    /// <summary>A stored session time as UTC ISO ("2026-10-15T15:18:49.693Z"), or null when it cannot be read.
    /// The local database writes UTC round-trip times; one without a zone is taken as UTC.</summary>
    public static string? IsoUtc(string? time) =>
        !string.IsNullOrWhiteSpace(time) && DateTime.TryParse(time, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var t)
            ? t.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture)
            : null;

    /// <summary>
    /// Create a new race session on the server
    /// </summary>
    public async Task<SessionResult> CreateSessionAsync(string track, string car, string sessionType,
        string? gameName = null, string? trackVariation = null, string? carClass = null, float trackLength = 0,
        // Setup (basic)
        float setupBrakeBias = 0, float setupTyrePressureFL = 0, float setupTyrePressureFR = 0,
        float setupTyrePressureRL = 0, float setupTyrePressureRR = 0,
        int setupAntiLock = 0, int setupTractionControl = 0,
        // Setup (extended)
        float setupWingFront = 0, float setupWingRear = 0,
        float setupFuelCapacity = 0, float setupFuelStart = 0,
        string? setupTyreCompoundFL = null, string? setupTyreCompoundFR = null,
        string? setupTyreCompoundRL = null, string? setupTyreCompoundRR = null,
        float setupRideHeightFL = 0, float setupRideHeightFR = 0,
        float setupRideHeightRL = 0, float setupRideHeightRR = 0,
        int setupErsMode = 0, float setupMaxRpm = 0, int setupNumGears = 0,
        // Weather
        float weatherAmbientTemp = 0, float weatherTrackTemp = 0,
        float weatherRainDensity = 0, float weatherWindSpeed = 0,
        float weatherAvgRain = 0, float weatherMaxRain = 0,
        float weatherAvgAmbientTemp = 0, float weatherMinAmbientTemp = 0, float weatherMaxAmbientTemp = 0,
        float weatherAvgTrackTemp = 0, float weatherAvgWindSpeed = 0,
        // When it was driven (the local session's times); the server otherwise only knows when it arrived
        string? startedAt = null, string? endedAt = null, string? clientSessionId = null, CancellationToken cancellationToken = default)
    {
        if (!IsLoggedIn)
            return new SessionResult { Success = false, Error = L.Get("ui.api.not_logged_in") };

        try
        {
            var request = new
            {
                track, car, session_type = sessionType,
                game_name = gameName,
                track_variation = trackVariation,
                car_class = carClass,
                track_length = trackLength,
                setup_brake_bias = setupBrakeBias,
                setup_tyre_pressure_fl = setupTyrePressureFL,
                setup_tyre_pressure_fr = setupTyrePressureFR,
                setup_tyre_pressure_rl = setupTyrePressureRL,
                setup_tyre_pressure_rr = setupTyrePressureRR,
                setup_anti_lock = setupAntiLock,
                setup_traction_control = setupTractionControl,
                setup_wing_front = setupWingFront,
                setup_wing_rear = setupWingRear,
                setup_fuel_capacity = setupFuelCapacity,
                setup_fuel_start = setupFuelStart,
                setup_tyre_compound_fl = setupTyreCompoundFL,
                setup_tyre_compound_fr = setupTyreCompoundFR,
                setup_tyre_compound_rl = setupTyreCompoundRL,
                setup_tyre_compound_rr = setupTyreCompoundRR,
                setup_ride_height_fl = setupRideHeightFL,
                setup_ride_height_fr = setupRideHeightFR,
                setup_ride_height_rl = setupRideHeightRL,
                setup_ride_height_rr = setupRideHeightRR,
                setup_ers_mode = setupErsMode,
                setup_max_rpm = setupMaxRpm,
                setup_num_gears = setupNumGears,
                weather_ambient_temp = weatherAmbientTemp,
                weather_track_temp = weatherTrackTemp,
                weather_rain_density = weatherRainDensity,
                weather_wind_speed = weatherWindSpeed,
                weather_avg_rain = weatherAvgRain,
                weather_max_rain = weatherMaxRain,
                weather_avg_ambient_temp = weatherAvgAmbientTemp,
                weather_min_ambient_temp = weatherMinAmbientTemp,
                weather_max_ambient_temp = weatherMaxAmbientTemp,
                weather_avg_track_temp = weatherAvgTrackTemp,
                weather_avg_wind_speed = weatherAvgWindSpeed,
                started_at = IsoUtc(startedAt),
                ended_at = IsoUtc(endedAt),
                client_session_id = clientSessionId
            };
            var json = JsonSerializer.Serialize(request, _jsonOptions);
            var content = new StringContent(json, Encoding.UTF8, "application/json");
            
            var response = await _client.PostAsync($"{BaseUrl}/api/sessions", content, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var responseJson = await response.Content.ReadAsStringAsync();
            
            if (response.IsSuccessStatusCode)
            {
                var result = SafeDeserialize<SessionResponse>(responseJson, out var parseErr);
                if (result != null)
                    return new SessionResult { Success = true, SessionId = result.SessionId };
                return new SessionResult { Success = false, Error = parseErr ?? L.Get("ui.api.parse_session_failed") };
            }

            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                return new SessionResult { Success = false, Error = "TOKEN_EXPIRED" };
            }
            // The driver deleted this session on the server (the website): it is not uploaded again (SessionDeletion)
            if (response.StatusCode == System.Net.HttpStatusCode.Gone)
                return new SessionResult { Success = false, Error = SessionDeleted };

            var error = SafeDeserialize<ErrorResponse>(responseJson, out var errParseErr);
            return new SessionResult
            {
                Success = false,
                Error = error?.Error ?? errParseErr ?? L.Get("ui.api.create_session_failed")
            };
        }
        catch (Exception ex)
        {
            return new SessionResult
            {
                Success = false,
                Error = ex.Message
            };
        }
    }

    #endregion

    #region Telemetry

    /// <summary>
    /// Send a single telemetry data point
    /// </summary>
    public async Task<bool> SendTelemetryAsync(int sessionId, TelemetryPayload telemetry)
    {
        if (!IsLoggedIn) return false;

        try
        {
            telemetry.SessionId = sessionId;
            var json = JsonSerializer.Serialize(telemetry, _jsonOptions);
            var content = new StringContent(json, Encoding.UTF8, "application/json");
            
            var response = await _client.PostAsync($"{BaseUrl}/api/telemetry", content);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Send batch telemetry data
    /// </summary>
    private static void SyncFileLog(string message)
    {
        // Same instance as MainWindow.SyncLog, so both writers share one lock and one rotation.
        // AppLog never throws, so logging can't crash sync.
        AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] {message}" + Environment.NewLine);
    }

    /// <summary>
    /// Hoeveel telemetrieregels er in één verzoek gaan.
    ///
    /// De grens zit niet bij de database maar bij de body: nginx op de Pi staat
    /// 10 MB toe. Ongecomprimeerd is een record ~3,7 kB, dus 5000 records is
    /// ~18 MB en dat gaf een 413 - vandaar dat dit ooit op 500 is teruggezet.
    ///
    /// Met gzip gaat er van 2000 records ongeveer 1,4 MB over de lijn. Dat is
    /// vier keer minder verzoeken dan vijfhonderd, met ruime marge tot de
    /// limiet, ook als de compressie een keer tegenvalt. Wordt dit verhoogd,
    /// reken dan met de verstuurde omvang en niet met de onverpakte.
    /// </summary>
    public const int TelemetryBatchSize = 2000;

    /// <summary>
    /// Verpakt een JSON-body als gzip voor verzending.
    ///
    /// Telemetrie is verreweg het zwaarste dat de client verstuurt en het krimpt
    /// ongeveer vijf keer: ruim twee derde van een batch bestaat uit veldnamen,
    /// die per record opnieuw meegaan. Vijfhonderd records gingen van ~1,8 MB
    /// naar ~350 KB.
    ///
    /// De server pakt het uit aan de hand van Content-Encoding; een oudere
    /// server die dat niet kent zou de body niet begrijpen, dus dit hoort bij
    /// de serverwijziging die het uitpakken toevoegt.
    /// </summary>
    private static ByteArrayContent GzipJson(string json, out int sentKb)
    {
        var raw = Encoding.UTF8.GetBytes(json);
        using var buffer = new MemoryStream();
        using (var zip = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
        {
            zip.Write(raw, 0, raw.Length);
        }

        var packed = buffer.ToArray();
        sentKb = packed.Length / 1024;

        var content = new ByteArrayContent(packed);
        content.Headers.ContentType =
            new System.Net.Http.Headers.MediaTypeHeaderValue("application/json")
            { CharSet = "utf-8" };
        content.Headers.ContentEncoding.Add("gzip");
        return content;
    }

    public async Task<bool> SendTelemetryBatchAsync(int sessionId, List<TelemetryPayload> data, CancellationToken cancellationToken = default)
    {
        if (!IsLoggedIn || data.Count == 0)
        {
            SyncFileLog($"SendTelemetryBatch SKIP: IsLoggedIn={IsLoggedIn}, data.Count={data.Count}");
            return false;
        }
        // Callers without local frame IDs retain a content-derived key. The recording sync uses a persisted ID-bound snapshot.
        var body = JsonSerializer.Serialize(new { session_id = sessionId, data }, _jsonOptions);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body))).ToLowerInvariant();
        var json = JsonSerializer.Serialize(new { session_id = sessionId, data, client_batch_id = key }, _jsonOptions);
        return await SendTelemetryJsonAsync(json, data.Count, cancellationToken, sessionId);
    }

    public TelemetryUploadBatch PrepareTelemetryBatch(int serverId, List<SyncTelemetry> data)
    {
        var rows = data.OrderBy(x => x.LocalId).ToList();
        var ids = rows.Select(x => x.LocalId).ToArray();
        if (ids.Length == 0 || ids.Any(x => x <= 0) || ids.Distinct().Count() != ids.Length)
            throw new ArgumentException("A telemetry batch needs distinct persisted frame IDs");
        string identity = serverId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":"
            + string.Join(",", ids.Select(x => x.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
        var payload = rows.Select(x => MapToPayload(serverId, x)).ToList();
        string json = JsonSerializer.Serialize(new { session_id = serverId, data = payload, client_batch_id = key }, _jsonOptions);
        return new TelemetryUploadBatch(serverId, key, ids, json);
    }

    public Task<bool> SendPreparedTelemetryBatchAsync(TelemetryUploadBatch batch, CancellationToken cancellationToken = default)
        => SendTelemetryJsonAsync(batch.Json, batch.RowIds.Count, cancellationToken, batch.ServerId);

    public Task<bool> SendTelemetryBatchAsync(int sessionId, List<SyncTelemetry> syncData, CancellationToken cancellationToken = default)
        => SendPreparedTelemetryBatchAsync(PrepareTelemetryBatch(sessionId, syncData), cancellationToken);

    public async Task<bool> CompleteSessionUploadAsync(int sessionId, CancellationToken cancellationToken = default)
    {
        if (!IsLoggedIn) return false;
        try
        {
            using var content = new StringContent("{}", Encoding.UTF8, "application/json");
            using var response = await _client.PostAsync($"{BaseUrl}/api/sync/session/{sessionId}/complete", content, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            // Older servers have no completion endpoint; their upload and analysis contract remains supported.
            return response.IsSuccessStatusCode || response.StatusCode == System.Net.HttpStatusCode.NotFound;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { SyncFileLog($"Completion failed: {ex.GetType().Name}"); return false; }
    }

    private async Task<bool> SendTelemetryJsonAsync(string json, int count, CancellationToken cancellationToken, int serverSessionId = 0)
    {
        if (!IsLoggedIn || count == 0) return false;
        try
        {
            using var content = GzipJson(json, out var sentKb);
            SyncFileLog($"POST telemetry/batch: {count} records, {sentKb}KB gzip");
            using var response = await _client.PostAsync($"{BaseUrl}/api/telemetry/batch", content, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                SyncFileLog($"BATCH FAILED: HTTP {(int)response.StatusCode}");
                NoteGone(response.StatusCode, body, serverSessionId);
                return false;
            }
            using var acknowledgement = JsonDocument.Parse(body);
            if (acknowledgement.RootElement.TryGetProperty("count", out var acknowledged) && acknowledged.GetInt32() != count)
            {
                SyncFileLog("BATCH FAILED: server count differs from the submitted batch");
                return false;
            }
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            SyncFileLog($"BATCH EXCEPTION: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Send debug log frames to server for remote diagnostics
    /// </summary>
    public async Task<bool> SendDebugBatchAsync(string sessionKey, List<DebugFrame> frames)
    {
        if (!IsLoggedIn || frames.Count == 0) return false;

        try
        {
            var request = new { session_key = sessionKey, frames };
            var json = JsonSerializer.Serialize(request, _jsonOptions);
            var content = new StringContent(json, Encoding.UTF8, "application/json");

            var response = await _client.PostAsync($"{BaseUrl}/api/debug/upload", content);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Stuurt een bugmelding naar de server. Gooit nooit: elke uitkomst komt als resultaat terug,
    /// zodat het venster kan uitleggen wat er aan de hand is (en het rapport als bestand kan
    /// aanbieden) in plaats van te crashen op een melding over een crash.
    /// </summary>
    public async Task<BugReportSendResult> SubmitBugReportAsync(BugReportPayload payload,
        CancellationToken cancellationToken = default)
    {
        if (!IsLoggedIn) return BugReportSendResult.Failed(BugReportSendError.NotLoggedIn);

        try
        {
            var json = JsonSerializer.Serialize(payload, _jsonOptions);
            var content = GzipJson(json, out var sentKb);
            SyncFileLog($"POST bug-reports: {json.Length / 1024}KB -> {sentKb}KB gzip, "
                        + $"logs={payload.Logs.Count}, screenshot={(payload.ScreenshotJpeg != null)}");

            var response = await _client.PostAsync($"{BaseUrl}/api/bug-reports", content, cancellationToken);
            var status = (int)response.StatusCode;
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                var reply = SafeDeserialize<BugReportReply>(body, out _);
                SyncFileLog($"BUG REPORT OK: HTTP {status} {reply?.Reference}");
                return BugReportSendResult.Ok(reply?.Reference ?? "", status);
            }

            SyncFileLog($"BUG REPORT FAILED: HTTP {status}");
            switch (response.StatusCode)
            {
                case System.Net.HttpStatusCode.Unauthorized:
                        return BugReportSendResult.Failed(BugReportSendError.NotLoggedIn, status);
                case System.Net.HttpStatusCode.NotFound:
                case System.Net.HttpStatusCode.MethodNotAllowed:
                    // Een server die de route nog niet kent (nog niet bijgewerkt).
                    return BugReportSendResult.Failed(BugReportSendError.NotSupported, status);
                case System.Net.HttpStatusCode.TooManyRequests:
                    return BugReportSendResult.Failed(BugReportSendError.RateLimited, status);
                case System.Net.HttpStatusCode.RequestEntityTooLarge:
                    return BugReportSendResult.Failed(BugReportSendError.TooLarge, status);
                default:
                    return BugReportSendResult.Failed(BugReportSendError.Server, status);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return BugReportSendResult.Failed(BugReportSendError.Cancelled);
        }
        // HttpClient reports its own timeout as a TaskCanceledException too: that is a network problem,
        // and must not look like the user pressing Cancel (the window hides the status for that).
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            SyncFileLog($"BUG REPORT EXCEPTION: {ex.GetType().Name}: {ex.Message}");
            return BugReportSendResult.Failed(BugReportSendError.Network);
        }
    }

    private sealed class BugReportReply
    {
        public string? Reference { get; set; }
    }

    private static TelemetryPayload MapToPayload(int sessionId, SyncTelemetry t)
    {
        return new TelemetryPayload
        {
            SessionId = sessionId, Timestamp = t.Timestamp,
            Lap = t.Lap, LapDistance = t.LapDistance, CurrentSector = t.CurrentSector,
            LapInvalidated = t.LapInvalidated, Position = t.Position, TyresOut = t.TyresOut,
            LapTime = t.LapTime, Sector1Time = t.Sector1Time, Sector2Time = t.Sector2Time,
            Sector3Time = t.Sector3Time, SplitAhead = t.SplitAhead, SplitBehind = t.SplitBehind,
            Throttle = t.Throttle, Brake = t.Brake, Steering = t.Steering,
            Clutch = t.Clutch, Handbrake = t.Handbrake,
            Speed = t.Speed, Rpm = t.Rpm, Gear = t.Gear,
            BoostAmount = t.BoostAmount, EngineTorque = t.EngineTorque,
            TurboBoost = t.TurboBoost, BrakeBias = t.BrakeBias,
            FuelLevel = t.FuelLevel,
            LocalAccelX = t.LocalAccelX, LocalAccelY = t.LocalAccelY, LocalAccelZ = t.LocalAccelZ,
            OrientationX = t.OrientationX, OrientationY = t.OrientationY, OrientationZ = t.OrientationZ,
            WorldPosX = t.WorldPosX, WorldPosY = t.WorldPosY, WorldPosZ = t.WorldPosZ,
            AngularVelX = t.AngularVelX, AngularVelY = t.AngularVelY, AngularVelZ = t.AngularVelZ,
            LocalVelX = t.LocalVelX, LocalVelY = t.LocalVelY, LocalVelZ = t.LocalVelZ,
            TyreTempFl = t.TyreTempFl, TyreTempFr = t.TyreTempFr,
            TyreTempRl = t.TyreTempRl, TyreTempRr = t.TyreTempRr,
            TyreTempLeftFl = t.TyreTempLeftFl, TyreTempLeftFr = t.TyreTempLeftFr,
            TyreTempLeftRl = t.TyreTempLeftRl, TyreTempLeftRr = t.TyreTempLeftRr,
            TyreTempCenterFl = t.TyreTempCenterFl, TyreTempCenterFr = t.TyreTempCenterFr,
            TyreTempCenterRl = t.TyreTempCenterRl, TyreTempCenterRr = t.TyreTempCenterRr,
            TyreTempRightFl = t.TyreTempRightFl, TyreTempRightFr = t.TyreTempRightFr,
            TyreTempRightRl = t.TyreTempRightRl, TyreTempRightRr = t.TyreTempRightRr,
            TyreWearFl = t.TyreWearFl, TyreWearFr = t.TyreWearFr,
            TyreWearRl = t.TyreWearRl, TyreWearRr = t.TyreWearRr,
            TyrePressureFl = t.TyrePressureFl, TyrePressureFr = t.TyrePressureFr,
            TyrePressureRl = t.TyrePressureRl, TyrePressureRr = t.TyrePressureRr,
            BrakeTempFl = t.BrakeTempFl, BrakeTempFr = t.BrakeTempFr,
            BrakeTempRl = t.BrakeTempRl, BrakeTempRr = t.BrakeTempRr,
            BrakeDamageFl = t.BrakeDamageFl, BrakeDamageFr = t.BrakeDamageFr,
            BrakeDamageRl = t.BrakeDamageRl, BrakeDamageRr = t.BrakeDamageRr,
            SuspensionDamageFl = t.SuspensionDamageFl, SuspensionDamageFr = t.SuspensionDamageFr,
            SuspensionDamageRl = t.SuspensionDamageRl, SuspensionDamageRr = t.SuspensionDamageRr,
            SuspensionTravelFl = t.SuspensionTravelFl, SuspensionTravelFr = t.SuspensionTravelFr,
            SuspensionTravelRl = t.SuspensionTravelRl, SuspensionTravelRr = t.SuspensionTravelRr,
            RideHeightFl = t.RideHeightFl, RideHeightFr = t.RideHeightFr,
            RideHeightRl = t.RideHeightRl, RideHeightRr = t.RideHeightRr,
            TyreRpsFl = t.TyreRpsFl, TyreRpsFr = t.TyreRpsFr,
            TyreRpsRl = t.TyreRpsRl, TyreRpsRr = t.TyreRpsRr,
            TerrainFl = t.TerrainFl, TerrainFr = t.TerrainFr,
            TerrainRl = t.TerrainRl, TerrainRr = t.TerrainRr,
            TyreTreadTempFl = t.TyreTreadTempFl, TyreTreadTempFr = t.TyreTreadTempFr,
            TyreTreadTempRl = t.TyreTreadTempRl, TyreTreadTempRr = t.TyreTreadTempRr,
            TyreLayerTempFl = t.TyreLayerTempFl, TyreLayerTempFr = t.TyreLayerTempFr,
            TyreLayerTempRl = t.TyreLayerTempRl, TyreLayerTempRr = t.TyreLayerTempRr,
            TyreCarcassTempFl = t.TyreCarcassTempFl, TyreCarcassTempFr = t.TyreCarcassTempFr,
            TyreCarcassTempRl = t.TyreCarcassTempRl, TyreCarcassTempRr = t.TyreCarcassTempRr,
            TyreRimTempFl = t.TyreRimTempFl, TyreRimTempFr = t.TyreRimTempFr,
            TyreRimTempRl = t.TyreRimTempRl, TyreRimTempRr = t.TyreRimTempRr,
            TyreAirTempFl = t.TyreAirTempFl, TyreAirTempFr = t.TyreAirTempFr,
            TyreAirTempRl = t.TyreAirTempRl, TyreAirTempRr = t.TyreAirTempRr,
            TyreHeightFl = t.TyreHeightFl, TyreHeightFr = t.TyreHeightFr,
            TyreHeightRl = t.TyreHeightRl, TyreHeightRr = t.TyreHeightRr,
            WheelPosYFl = t.WheelPosYFl, WheelPosYFr = t.WheelPosYFr,
            WheelPosYRl = t.WheelPosYRl, WheelPosYRr = t.WheelPosYRr,
            OilTemp = t.OilTemp, WaterTemp = t.WaterTemp,
            AmbientTemp = t.AmbientTemp, TrackTemp = t.TrackTemp,
            AeroDamage = t.AeroDamage, EngineDamage = t.EngineDamage, CrashState = t.CrashState,
            ClutchTemp = t.ClutchTemp, ClutchWear = t.ClutchWear,
            PitMode = t.PitMode, PitSchedule = t.PitSchedule,
            FlagColour = t.FlagColour, FlagReason = t.FlagReason,
            YellowFlagState = t.YellowFlagState,
            DrsState = t.DrsState, ErsMode = t.ErsMode,
            RainDensity = t.RainDensity, SnowDensity = t.SnowDensity, WindSpeed = t.WindSpeed,
            WingFront = t.WingFront, WingRear = t.WingRear,
            WorldFastestS1 = t.WorldFastestS1, WorldFastestS2 = t.WorldFastestS2,
            WorldFastestS3 = t.WorldFastestS3, NumSectors = t.NumSectors,
        };
    }

    #endregion

    #region Sync
    
    /// <summary>
    /// Sync a session to the server - creates session and uploads all telemetry
    /// </summary>
    public async Task<SyncResult> SyncSessionAsync(SyncSession session, List<SyncTelemetry> telemetry, List<SyncLapTime> lapTimes, CancellationToken cancellationToken = default)
    {
        if (!IsLoggedIn)
            return new SyncResult { Success = false, Error = L.Get("ui.api.not_logged_in") };

        try
        {
            // 1. Create session on server (with all metadata)
            var sessionResult = await CreateSessionAsync(
                session.Track, session.Car, session.SessionType,
                gameName: session.GameName,
                trackVariation: session.TrackVariation,
                carClass: session.CarClass,
                trackLength: session.TrackLength,
                setupBrakeBias: session.SetupBrakeBias,
                setupTyrePressureFL: session.SetupTyrePressureFL,
                setupTyrePressureFR: session.SetupTyrePressureFR,
                setupTyrePressureRL: session.SetupTyrePressureRL,
                setupTyrePressureRR: session.SetupTyrePressureRR,
                setupAntiLock: session.SetupAntiLock,
                setupTractionControl: session.SetupTractionControl,
                setupWingFront: session.SetupWingFront,
                setupWingRear: session.SetupWingRear,
                setupFuelCapacity: session.SetupFuelCapacity,
                setupFuelStart: session.SetupFuelStart,
                setupTyreCompoundFL: session.SetupTyreCompoundFL,
                setupTyreCompoundFR: session.SetupTyreCompoundFR,
                setupTyreCompoundRL: session.SetupTyreCompoundRL,
                setupTyreCompoundRR: session.SetupTyreCompoundRR,
                setupRideHeightFL: session.SetupRideHeightFL,
                setupRideHeightFR: session.SetupRideHeightFR,
                setupRideHeightRL: session.SetupRideHeightRL,
                setupRideHeightRR: session.SetupRideHeightRR,
                setupErsMode: session.SetupErsMode,
                setupMaxRpm: session.SetupMaxRpm,
                setupNumGears: session.SetupNumGears,
                weatherAmbientTemp: session.WeatherAmbientTemp,
                weatherTrackTemp: session.WeatherTrackTemp,
                weatherRainDensity: session.WeatherRainDensity,
                weatherWindSpeed: session.WeatherWindSpeed,
                weatherAvgRain: session.WeatherAvgRain,
                weatherMaxRain: session.WeatherMaxRain,
                weatherAvgAmbientTemp: session.WeatherAvgAmbientTemp,
                weatherMinAmbientTemp: session.WeatherMinAmbientTemp,
                weatherMaxAmbientTemp: session.WeatherMaxAmbientTemp,
                weatherAvgTrackTemp: session.WeatherAvgTrackTemp,
                weatherAvgWindSpeed: session.WeatherAvgWindSpeed,
                startedAt: session.StartedAt,
                endedAt: session.EndedAt,
                clientSessionId: session.ClientSessionId, cancellationToken: cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!sessionResult.Success)
                return new SyncResult { Success = false, Error = sessionResult.Error };

            int serverSessionId = sessionResult.SessionId;
            int telemetrySynced = 0;
            int lapTimesSynced = 0;

            // 2. Frames before laps: the server can only judge a lap once its samples have arrived.
            const int batchSize = TelemetryBatchSize;
            for (int i = 0; i < telemetry.Count; i += batchSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var batch = telemetry.Skip(i).Take(batchSize).ToList();
                if (!await SendTelemetryBatchAsync(serverSessionId, batch, cancellationToken))
                    return new SyncResult { Success = false, ServerSessionId = serverSessionId, Error = "Telemetry upload interrupted" };
                cancellationToken.ThrowIfCancellationRequested();
                telemetrySynced += batch.Count;
            }

            // 3. Upload lap times
            var syncedLapIds = new List<int>();
            foreach (var lap in lapTimes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool sent = await SendLapTimeAsync(serverSessionId, lap);
                cancellationToken.ThrowIfCancellationRequested();
                if (sent)
                {
                    lapTimesSynced++;
                    syncedLapIds.Add(lap.LocalId);
                }
            }

            return new SyncResult
            {
                Success = true,
                ServerSessionId = serverSessionId,
                TelemetrySynced = telemetrySynced,
                LapTimesSynced = lapTimesSynced,
                SyncedLapIds = syncedLapIds
            };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new SyncResult { Success = false, Error = ex.Message };
        }
    }

    /// <summary>
    /// Send a lap time to the server
    /// </summary>
    public async Task<bool> SendLapTimeAsync(int sessionId, SyncLapTime lap)
    {
        if (!IsLoggedIn) return false;

        try
        {
            var request = new
            {
                session_id = sessionId,
                lap_number = lap.LapNumber,
                lap_time = lap.LapTime,
                sector1 = lap.Sector1,
                sector2 = lap.Sector2,
                sector3 = lap.Sector3,
                valid = lap.Valid
            };
            var json = JsonSerializer.Serialize(request, _jsonOptions);
            var content = new StringContent(json, Encoding.UTF8, "application/json");

            var response = await _client.PostAsync($"{BaseUrl}/api/laptimes", content);
            if (!response.IsSuccessStatusCode) NoteGone(response.StatusCode, await response.Content.ReadAsStringAsync(), sessionId);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    // All sync GETs share a request budget. A large history otherwise exceeds the server's 200/minute
    // per-route limit before its small lap summaries have finished. Keep uploads independent of this budget.
    private readonly SemaphoreSlim _syncReadBudget = new(1, 1);
    private long _lastSyncRead;
    private async Task<HttpResponseMessage> GetSyncPageAsync(string url, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            await _syncReadBudget.WaitAsync(token);
            try
            {
                if (_lastSyncRead != 0)
                {
                    var wait = TimeSpan.FromMilliseconds(350) - System.Diagnostics.Stopwatch.GetElapsedTime(_lastSyncRead);
                    if (wait > TimeSpan.Zero) await Task.Delay(wait, token);
                }
                _lastSyncRead = System.Diagnostics.Stopwatch.GetTimestamp();
            }
            finally { _syncReadBudget.Release(); }
            var response = await _client.GetAsync(url, token);
            if (response.StatusCode != System.Net.HttpStatusCode.TooManyRequests || attempt >= 2) return response;
            var retry = response.Headers.RetryAfter;
            var delay = retry?.Delta ?? (retry?.Date is { } date ? date - DateTimeOffset.UtcNow : TimeSpan.FromSeconds(65));
            response.Dispose();
            if (delay > TimeSpan.Zero) await Task.Delay(delay, token);
            token.ThrowIfCancellationRequested();
        }
    }

    /// <summary>Pull all sessions from server for this user</summary>
    public async Task<JsonElement?> PullSessionsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var resp = await GetSyncPageAsync($"{BaseUrl}/api/sync/sessions", cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync();
                SyncFileLog($"PullSessions FAILED: HTTP {(int)resp.StatusCode} — {(body.Length > 200 ? body[..200] : body)}");
                return null;
            }
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch (Exception ex) { SyncFileLog($"PullSessions EXCEPTION: {ex.Message}"); return null; }
    }

    /// <summary>Pull paginated telemetry data for a server session</summary>
    public async Task<JsonElement?> PullTelemetryAsync(int serverSessionId, int offset = 0, int limit = 200, CancellationToken cancellationToken = default, long? afterId = null)
    {
        try
        {
            var cursor = afterId.HasValue ? $"&after_id={afterId.Value}" : "";
            using var resp = await GetSyncPageAsync($"{BaseUrl}/api/sync/session/{serverSessionId}/telemetry?offset={offset}&limit={limit}{cursor}", cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!resp.IsSuccessStatusCode)
            {
                SyncFileLog($"PullTelemetry FAILED: HTTP {(int)resp.StatusCode} session={serverSessionId} offset={offset}");
                return null;
            }
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch (Exception ex) { SyncFileLog($"PullTelemetry EXCEPTION: {ex.Message}"); return null; }
    }

    /// <summary>Pull all lap times for a server session</summary>
    public async Task<JsonElement?> PullLapTimesAsync(int serverSessionId, CancellationToken cancellationToken = default)
    {
        try
        {
            using var resp = await GetSyncPageAsync($"{BaseUrl}/api/sync/session/{serverSessionId}/laps", cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!resp.IsSuccessStatusCode)
            {
                SyncFileLog($"PullLaps FAILED: HTTP {(int)resp.StatusCode} session={serverSessionId}");
                return null;
            }
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch (Exception ex) { SyncFileLog($"PullLaps EXCEPTION: {ex.Message}"); return null; }
    }

    #endregion

    #region Credentials Persistence

    /// <summary>
    /// Save credentials to file (token-based, no password stored)
    /// </summary>
    // ─── Generic authenticated calls ──────────────────────────────────────
    // Used by feature modules (betting, championship) so they do not each need
    // their own HttpClient or their own copy of the auth/401 handling.

    /// <summary>Authenticated GET. Returns null on any failure; never throws.</summary>
    public async Task<JsonElement?> GetJsonAsync(string path)
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}{path}");
            if (!resp.IsSuccessStatusCode)
            {
                SyncFileLog($"GET {path} FAILED: HTTP {(int)resp.StatusCode}");
                return null;
            }
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch (Exception ex)
        {
            SyncFileLog($"GET {path} EXCEPTION: {ex.Message}");
            return null;
        }
    }

    /// <summary>Authenticated GET where status 0 means no HTTP answer; callers can distinguish a missing protocol from a temporary failure.</summary>
    public async Task<(int Status, JsonElement? Body)> GetJsonWithStatusAsync(string path)
    {
        try
        {
            using var response = await _client.GetAsync($"{BaseUrl}{path}");
            JsonElement? body = null;
            try { body = await response.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions); }
            catch (JsonException) { }
            if (!response.IsSuccessStatusCode) SyncFileLog($"GET {path} FAILED: HTTP {(int)response.StatusCode}");
            return ((int)response.StatusCode, body);
        }
        catch (Exception ex)
        {
            SyncFileLog($"GET {path} EXCEPTION: {ex.Message}");
            return (0, null);
        }
    }

    /// <summary>Authenticated POST. Returns success plus the parsed body, so the
    /// caller can show the server's own error message. Never throws.</summary>
    /// <summary>For calls where the answer decides what happens to money: status 0 is no answer at all, which is not a refusal.</summary>
    public async Task<(int Status, JsonElement? Body)> PostJsonWithStatusAsync(string path, object payload)
    {
        try
        {
            using var response = await _client.PostAsJsonAsync($"{BaseUrl}{path}", payload);
            JsonElement? body = null;
            try { body = await response.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions); }
            catch (JsonException) { }
            if (!response.IsSuccessStatusCode) SyncFileLog($"POST {path} FAILED: HTTP {(int)response.StatusCode}");
            return ((int)response.StatusCode, body);
        }
        catch (Exception ex)
        {
            SyncFileLog($"POST {path} EXCEPTION: {ex.Message}");
            return (0, null);
        }
    }

    public async Task<(bool Ok, JsonElement? Body)> PostJsonAsync(string path, object payload)
    {
        try
        {
            var resp = await _client.PostAsJsonAsync($"{BaseUrl}{path}", payload);
            JsonElement? body = null;
            try { body = await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions); }
            catch (JsonException) { }
            if (!resp.IsSuccessStatusCode)
            {
                SyncFileLog($"POST {path} FAILED: HTTP {(int)resp.StatusCode}");
                return (false, body);
            }
            return (true, body);
        }
        catch (Exception ex)
        {
            SyncFileLog($"POST {path} EXCEPTION: {ex.Message}");
            return (false, null);
        }
    }

    /// <summary>
    /// Choose a new (public) account name. On success the client carries the new name and the new token the server sends
    /// (the token holds the name); save the credentials afterwards. Code: username_email, username_taken, username_invalid,
    /// or null when the server could not be reached.
    /// </summary>
    public async Task<(bool Ok, string? Code, string? Error)> ChangeUsernameAsync(string newName)
    {
        var account = CapabilityAuth;
        try
        {
            using var response = await _client.PostAsJsonAsync($"{BaseUrl}/api/profile/username", new { username = newName });
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
            string? Str(string name) => body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var v)
                && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            if (!response.IsSuccessStatusCode) return (false, Str("code"), Str("error"));
            var token = Str("token");
            var name = Str("username");
            if (string.IsNullOrEmpty(token) || string.IsNullOrEmpty(name)) return (false, null, null);
            _token = token;
            _username = name;
            _client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _token);
            if (account != null)
                Interlocked.CompareExchange(ref _setupCapabilityAuth, account with { Token = token }, account);
            return (true, null, null);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] ChangeUsername error: {ex.Message}");
            return (false, null, null);
        }
    }

    /// <summary>
    /// Choose the display name (what other players see and Fred and Ed say; anything, also someone else's name). Empty clears
    /// it. Code: display_name_email, display_name_invalid, or null when the server could not be reached.
    /// </summary>
    public async Task<(bool Ok, string? Code, string? Error)> SetDisplayNameAsync(string name)
    {
        try
        {
            using var response = await _client.PostAsJsonAsync($"{BaseUrl}/api/profile/display_name", new { display_name = name });
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
            string? Str(string key) => body.ValueKind == JsonValueKind.Object && body.TryGetProperty(key, out var v)
                && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            if (!response.IsSuccessStatusCode) return (false, Str("code"), Str("error"));
            DisplayName = Str("display_name") ?? "";
            return (true, null, null);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] SetDisplayName error: {ex.Message}");
            return (false, null, null);
        }
    }

    /// <summary>How many of the player's recovery codes are left (routes/recovery_code_routes.py); null when unknown.</summary>
    public async Task<int?> GetRecoveryCodesLeftAsync()
    {
        try
        {
            using var response = await _client.GetAsync($"{BaseUrl}/api/account/recovery-codes");
            if (!response.IsSuccessStatusCode) return null;
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
            return body.TryGetProperty("remaining", out var n) && n.TryGetInt32(out var left) ? left : null;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] recovery status error: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// A new set of recovery codes, after the current password: the codes (shown once, the server keeps only their hash), or
    /// the server's code for why not ("recovery_password_wrong"; null codes and a null reason: no answer).
    /// </summary>
    public async Task<(List<string>? Codes, string? Reason)> MakeRecoveryCodesAsync(string password)
    {
        try
        {
            using var response = await _client.PostAsJsonAsync($"{BaseUrl}/api/account/recovery-codes", new { password });
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
            if (!response.IsSuccessStatusCode)
                return (null, body.ValueKind == JsonValueKind.Object && body.TryGetProperty("code", out var c) ? c.GetString() : null);
            return (body.GetProperty("codes").EnumerateArray().Select(v => v.GetString() ?? "").ToList(), null);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] recovery codes error: {ex.Message}");
            return (null, null);
        }
    }

    /// <summary>The display name from the profile (after a start with saved credentials, where no login answered it).</summary>
    public async Task<string?> RefreshDisplayNameAsync()
    {
        if (await GetProfileAsync() is { } profile && profile.ValueKind == JsonValueKind.Object)
        {
            DisplayName = profile.TryGetProperty("display_name", out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() ?? "" : "";
            return DisplayName;
        }
        return null;
    }

    /// <summary>A one-time address (10 minutes) to open in a browser: Steam's own sign-in links Steam to this account.</summary>
    public async Task<string?> GetSteamLinkUrlAsync(string lang)
    {
        try
        {
            using var response = await _client.PostAsJsonAsync($"{BaseUrl}/api/steam/link-ticket", new { lang });
            if (!response.IsSuccessStatusCode) return null;
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
            return body.TryGetProperty("url", out var url) ? url.GetString() : null;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] Steam link: {ex.Message}");
            return null;
        }
    }

    /// <summary>The Steam name this account is linked to ("" when linked without a public name), or null when not linked.</summary>
    public async Task<string?> GetSteamNameAsync()
    {
        try
        {
            var body = await _client.GetFromJsonAsync<JsonElement>($"{BaseUrl}/api/steam/link", _jsonOptions);
            if (!body.TryGetProperty("linked", out var linked) || !linked.GetBoolean()) return null;
            return body.TryGetProperty("steam_name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() : "";
        }
        catch (Exception)
        {
            return null;
        }
    }

    public async Task<bool> UnlinkSteamAsync()
    {
        try
        {
            using var response = await _client.DeleteAsync($"{BaseUrl}/api/steam/link");
            return response.IsSuccessStatusCode;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public async Task SaveCredentialsAsync(string filepath)
    {
        var creds = new SavedCredentials
        {
            BaseUrl = BaseUrl,
            Username = _username,
            // DPAPI (another Windows account, a copy of the file or a synced AppData folder can't use it), like the AI keys.
            Token = string.IsNullOrEmpty(_token) ? _token : ApiKeyProtector.Protect(_token),
            UserId = _userId
        };
        
        var json = JsonSerializer.Serialize(creds, _jsonOptions);
        await File.WriteAllTextAsync(filepath, json);
    }

    /// <summary>
    /// Load credentials from file
    /// </summary>
    public async Task<bool> LoadCredentialsAsync(string filepath)
    {
        if (!File.Exists(filepath)) return false;
        
        try
        {
            var json = await File.ReadAllTextAsync(filepath);
            var creds = JsonSerializer.Deserialize<SavedCredentials>(json, _jsonOptions);
            
            // A file from before the encryption holds the token in plain text: Unprotect hands that back as it is.
            var token = creds == null ? "" : ApiKeyProtector.Unprotect(creds.Token ?? "");
            if (creds != null && !string.IsNullOrEmpty(token))
            {
                // The token only goes to an https server, or plain http on this PC (a test server).
                if (Uri.TryCreate(creds.BaseUrl, UriKind.Absolute, out var saved)
                    && (saved.Scheme == Uri.UriSchemeHttps || saved.IsLoopback))
                    BaseUrl = creds.BaseUrl!;
                _token = token;
                _username = creds.Username;
                _userId = creds.UserId;
                
                _client.DefaultRequestHeaders.Authorization = 
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _token);
                SetCapabilityAuth(token, creds.UserId, BaseUrl);

                if (token == creds.Token)
                    try { await SaveCredentialsAsync(filepath); } catch (IOException) { }   // the plain one encrypted now

                OnLoginStatusChanged?.Invoke(this, true);
                return true;
            }
        }
        catch { }
        
        return false;
    }

    #endregion

    #region Update Check

    /// <summary>
    /// Check server for available updates
    /// </summary>
    public async Task<UpdateInfo?> CheckForUpdateAsync()
    {
        try
        {
            // Use GetEntryAssembly (PitCrew.App.exe) instead of GetExecutingAssembly (PitCrew.Services.dll)
            // GetExecutingAssembly returns 1.0.0 because Services has no Version tag
            var version = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version
                          ?? System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            var versionStr = version != null ? $"{version.Major}.{version.Minor}.{version.Build}" : "0.0.0";
            
            var request = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/api/update/check?version={versionStr}");
            request.Headers.Add("X-Client-Version", versionStr);
            
            var response = await _client.SendAsync(request);
            if (!response.IsSuccessStatusCode) return null;
            
            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            
            if (!root.GetProperty("success").GetBoolean()) return null;
            
            return new UpdateInfo
            {
                UpdateAvailable = root.GetProperty("update_available").GetBoolean(),
                ClientVersion = root.TryGetProperty("client_version", out var cv) ? cv.GetString() ?? versionStr : versionStr,
                LatestVersion = root.TryGetProperty("latest_version", out var lv) ? lv.GetString() ?? versionStr : versionStr,
                DownloadUrl = root.TryGetProperty("download_url", out var du) && du.ValueKind != JsonValueKind.Null ? du.GetString() : null,
                ReleaseNotes = root.TryGetProperty("release_notes", out var rn) && rn.ValueKind != JsonValueKind.Null ? rn.GetString() : null,
                Mandatory = root.TryGetProperty("mandatory", out var m) && m.GetBoolean(),
                Sha256 = root.TryGetProperty("sha256", out var sha) && sha.ValueKind == JsonValueKind.String ? sha.GetString() : null,
                Filename = root.TryGetProperty("filename", out var fn) && fn.ValueKind != JsonValueKind.Null ? fn.GetString() : null
            };
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] CheckForUpdate error: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Download installer to temp folder and launch it
    /// </summary>
    public async Task<string?> DownloadUpdateAsync(string downloadUrl, string filename, Action<int>? onProgress = null,
        string? expectedSha256 = null)
    {
        // No credentials ever go to a download host; redirects are checked individually by the policy.
        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var download = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        try
        {
            return await UpdateDownloadPolicy.DownloadVerifiedAsync(download, downloadUrl, expectedSha256,
                Path.Combine(Path.GetTempPath(), "PitCrew"), onProgress);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] DownloadUpdate error: {ex.Message}");
            return null;
        }
    }

    #endregion

    #region Ratings & Analysis

    /// <summary>
    /// Get driver ratings from server
    /// </summary>
    public async Task<DriverRatings?> GetRatingsAsync()
    {
        try
        {
            var response = await _client.GetAsync($"{BaseUrl}/api/ratings");
            if (!response.IsSuccessStatusCode) return null;

            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (!root.GetProperty("success").GetBoolean()) return null;

            var r = root.GetProperty("ratings");
            return new DriverRatings
            {
                SafetyRating = r.TryGetProperty("safety_rating", out var sr) ? sr.GetDecimal() : 3.00m,
                SafetyClass = r.TryGetProperty("safety_class", out var sc) ? sc.GetString() ?? "B" : "B",
                TotalXp = r.TryGetProperty("total_xp", out var xp) ? xp.GetInt32() : 0,
                XpLevel = r.TryGetProperty("xp_level", out var xl) ? xl.GetString() ?? "Rookie" : "Rookie",
                SessionsCompleted = r.TryGetProperty("sessions_completed", out var sess) ? sess.GetInt32() : 0,
                TotalLaps = r.TryGetProperty("total_laps", out var laps) ? laps.GetInt32() : 0,
                TotalDistanceKm = r.TryGetProperty("total_distance_km", out var dist) ? dist.GetDecimal() : 0,
                TotalDriveTimeHours = r.TryGetProperty("total_drive_time_hours", out var hrs) ? hrs.GetDecimal() : 0,
                TracksDriven = r.TryGetProperty("tracks_driven", out var tracks) ? tracks.GetInt32() : 0,
                CarsDriven = r.TryGetProperty("cars_driven", out var cars) ? cars.GetInt32() : 0,
            };
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] GetRatings error: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Trigger analysis for all unanalyzed sessions
    /// </summary>
    public async Task<AnalysisRunResult?> RunAnalysisAllAsync()
    {
        try
        {
            var response = await _client.PostAsync($"{BaseUrl}/api/analysis/run-all", null);
            if (!response.IsSuccessStatusCode) return null;

            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            return new AnalysisRunResult
            {
                Analyzed = root.TryGetProperty("analyzed", out var a) ? a.GetInt32() : 0,
                Skipped = root.TryGetProperty("skipped", out var s) ? s.GetInt32() : 0,
                Errors = root.TryGetProperty("errors", out var e) ? e.GetInt32() : 0
            };
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] RunAnalysisAll error: {ex.Message}");
            return null;
        }
    }

    #endregion

    #region Dashboard Data

    /// <summary>Get user stats (total sessions, telemetry records, etc.)</summary>
    public async Task<JsonElement?> GetStatsAsync()
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/stats");
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch { return null; }
    }

    /// <summary>Get user profile (created_at, email, etc.)</summary>
    public async Task<JsonElement?> GetProfileAsync()
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/profile");
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch { return null; }
    }

    /// <summary>Get unique track+car+game combinations for the user</summary>
    public async Task<JsonElement?> GetTrackCarCombosAsync()
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/track-car-combos");
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch { return null; }
    }

    /// <summary>Get list of user sessions from server</summary>
    public async Task<JsonElement?> GetSessionsListAsync()
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/sessions");
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch { return null; }
    }

    /// <summary>Get analysis results for a session</summary>
    public async Task<JsonElement?> GetAnalysisAsync(int sessionId)
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/analysis/{sessionId}");
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch { return null; }
    }

    /// <summary>Trigger analysis for a single session</summary>
    public async Task<bool> RunAnalysisAsync(int sessionId)
    {
        try
        {
            var resp = await _client.PostAsync($"{BaseUrl}/api/analysis/run/{sessionId}", null);
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    /// <summary>Get coach advice for a session</summary>
    public async Task<JsonElement?> GetCoachAdviceAsync(string persona, int sessionId)
    {
        try
        {
            // Fred & Ed's report in the app's language (the server wrote it in Dutch only, and still does without ?lang).
            var lang = Uri.EscapeDataString(Localization.LocalizationService.Instance.CurrentLanguage);
            var resp = await _client.GetAsync($"{BaseUrl}/api/coach/{persona}/{sessionId}?lang={lang}");
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch { return null; }
    }

    /// <summary>Get per-corner analysis with optional screenshots</summary>
    public async Task<JsonElement?> GetCornerAnalysisAsync(int sessionId, bool includeScreenshots = false)
    {
        try
        {
            var url = $"{BaseUrl}/api/analysis/{sessionId}/corners";
            if (includeScreenshots) url += "?screenshots=true";
            var resp = await _client.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch { return null; }
    }

    /// <summary>Get input traces (throttle/brake/steering/speed) for a specific corner</summary>
    public async Task<JsonElement?> GetCornerTracesAsync(int sessionId, int cornerNumber, string laps = "best")
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/analysis/{sessionId}/corner/{cornerNumber}/traces?laps={laps}");
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch { return null; }
    }

    /// <summary>Upload corner passes with screenshots to server.
    /// Screenshots are loaded from disk by UUID and sent as base64 JPEG.</summary>
    public async Task<bool> SyncCornerPassesAsync(int sessionId, List<CornerPassData> passes, ScreenshotService screenshotService)
    {
        try
        {
            var cornerData = new List<object>();
            foreach (var pass in passes)
            {
                cornerData.Add(new
                {
                    lap_number = pass.LapNumber,
                    corner_number = pass.CornerNumber,
                    entry_time = pass.EntryTime,
                    apex_time = pass.ApexTime,
                    exit_time = pass.ExitTime,
                    brake_point_distance = pass.BrakePointDistance,
                    max_brake_pressure = pass.MaxBrakePressure,
                    entry_speed = pass.EntrySpeed,
                    apex_speed = pass.ApexSpeed,
                    exit_speed = pass.ExitSpeed,
                    min_speed = pass.MinSpeed,
                    trail_braking = pass.TrailBraking,
                    throttle_on_apex = pass.ThrottleOnApex,
                    max_steering = pass.MaxSteering,
                    coasting_duration = pass.CoastingDuration,
                    // Load JPEG files from disk and encode as base64 for server
                    screenshot_brake = pass.ScreenshotBrakeId != null
                        ? Convert.ToBase64String(screenshotService.LoadScreenshotBytes(pass.ScreenshotBrakeId) ?? Array.Empty<byte>())
                        : null,
                    screenshot_turnin = pass.ScreenshotTurnInId != null
                        ? Convert.ToBase64String(screenshotService.LoadScreenshotBytes(pass.ScreenshotTurnInId) ?? Array.Empty<byte>())
                        : null,
                    screenshot_throttle = pass.ScreenshotThrottleId != null
                        ? Convert.ToBase64String(screenshotService.LoadScreenshotBytes(pass.ScreenshotThrottleId) ?? Array.Empty<byte>())
                        : null,
                    screenshot_exit = pass.ScreenshotExitId != null
                        ? Convert.ToBase64String(screenshotService.LoadScreenshotBytes(pass.ScreenshotExitId) ?? Array.Empty<byte>())
                        : null
                });
            }

            var payload = new { session_id = sessionId, data = cornerData };
            var resp = await _client.PostAsJsonAsync($"{BaseUrl}/api/telemetry/corner-batch", payload);
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    /// <summary>What became of a batch of corner passes.</summary>
    public enum CornerUpload { Sent, Refused, Failed }

    /// <summary>The app sends at most this many corner passes in one request (the server takes 2000).</summary>
    public const int CornerBatchSize = 500;

    /// <summary>
    /// A batch of corner passes of a session on the server (/api/telemetry/corner-batch). Refused: the server will never
    /// take them (the session is gone from the server, the request is bad), so they need not be sent again; Failed: try
    /// later (no connection, the server busy). Sending a pass twice replaces it on the server. Screenshots are not sent:
    /// they are off since October 2026.
    /// </summary>
    public async Task<CornerUpload> SendCornerPassesAsync(int serverSessionId, IReadOnlyList<CornerPassData> passes)
    {
        try
        {
            var data = passes.Select(p => new
            {
                lap_number = p.LapNumber,
                corner_number = p.CornerNumber,
                entry_time = p.EntryTime,
                apex_time = p.ApexTime,
                exit_time = p.ExitTime,
                brake_point_distance = p.BrakePointDistance,
                max_brake_pressure = p.MaxBrakePressure,
                entry_speed = p.EntrySpeed,
                apex_speed = p.ApexSpeed,
                exit_speed = p.ExitSpeed,
                min_speed = p.MinSpeed,
                trail_braking = p.TrailBraking,
                throttle_on_apex = p.ThrottleOnApex,
                max_steering = p.MaxSteering,
                entry_gear = p.EntryGear,
                apex_gear = p.ApexGear,
                exit_gear = p.ExitGear,
            }).ToList();
            var resp = await _client.PostAsJsonAsync($"{BaseUrl}/api/telemetry/corner-batch",
                new { session_id = serverSessionId, data });
            if (resp.IsSuccessStatusCode) return CornerUpload.Sent;
            int code = (int)resp.StatusCode;
            return code is 400 or 404 or 413 ? CornerUpload.Refused : CornerUpload.Failed;
        }
        catch { return CornerUpload.Failed; }
    }

    // ============ Coach Beheer API Methods ============

    /// <summary>Get system prompt for a coach persona</summary>
    public async Task<JsonElement?> GetCoachPromptAsync(string persona)
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/coach/{persona.ToLower()}/prompt");
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch { return null; }
    }

    /// <summary>Save system prompt for a coach persona</summary>
    public async Task<bool> SaveCoachPromptAsync(string persona, string prompt)
    {
        try
        {
            var payload = new { prompt };
            var resp = await _client.PostAsJsonAsync($"{BaseUrl}/api/coach/{persona.ToLower()}/prompt", payload);
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    /// <summary>Get response templates for a coach persona (all languages)</summary>
    public async Task<JsonElement?> GetCoachResponsesAsync(string persona)
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/coach/{persona.ToLower()}/responses");
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch { return null; }
    }

    /// <summary>Save response templates for a coach persona</summary>
    public async Task<bool> SaveCoachResponsesAsync(string persona, object responses)
    {
        try
        {
            var payload = new { responses };
            var resp = await _client.PostAsJsonAsync($"{BaseUrl}/api/coach/{persona.ToLower()}/responses", payload);
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    /// <summary>Get Carlo's setup advice for a session</summary>
    public async Task<JsonElement?> GetSetupAdviceAsync(int sessionId)
    {
        try
        {
            // In the app's language: the server wrote this advice in Dutch only (review of 0.8.2), and still does without ?lang.
            var lang = Uri.EscapeDataString(Localization.LocalizationService.Instance.CurrentLanguage);
            var resp = await _client.GetAsync($"{BaseUrl}/api/setup-advice/{sessionId}?lang={lang}");
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch { return null; }
    }

    /// <summary>Get lap positions for circuit visualization</summary>
    public async Task<JsonElement?> GetLapPositionsAsync(int sessionId, string lapSpec)
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/telemetry/{sessionId}/lap/{lapSpec}/positions");
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch { return null; }
    }

    /// <summary>Get global fastest lap for a track (optionally filtered by car/game)</summary>
    public async Task<JsonElement?> GetGlobalFastestLapAsync(string trackName, string? car = null, string? game = null, string? variation = null,
        bool othersOnly = false, bool? wet = null)
    {
        try
        {
            var encoded = Uri.EscapeDataString(trackName);
            var url = $"{BaseUrl}/api/track/{encoded}/fastest-lap";
            var queryParams = new List<string>();
            if (!string.IsNullOrEmpty(variation)) queryParams.Add($"variation={Uri.EscapeDataString(variation)}");
            if (!string.IsNullOrEmpty(car)) queryParams.Add($"car={Uri.EscapeDataString(car)}");
            if (!string.IsNullOrEmpty(game)) queryParams.Add($"game={Uri.EscapeDataString(game)}");
            if (othersOnly) queryParams.Add("others=1");   // not your own lap (servers before 8 October 2026 ignore it)
            if (wet is bool w) queryParams.Add(w ? "wet=1" : "wet=0");   // a lap in the same conditions (servers before 9 October 2026 ignore it)
            if (queryParams.Count > 0) url += "?" + string.Join("&", queryParams);
            var resp = await _client.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch { return null; }
    }

    /// <summary>
    /// The night's reference lap for this car and track with the lap the car's limits allow on it (/api/reference/lap,
    /// 12 November 2026), as the server sends it: {entry, lap, ideal}. Null when the server has none for the combination,
    /// does not know the route yet (servers before 12 November 2026), or could not be reached.
    /// </summary>
    public async Task<JsonElement?> GetReferenceLapAsync(string game, string track, string variation, string car)
    {
        if (!IsLoggedIn) return null;
        try
        {
            var url = $"{BaseUrl}/api/reference/lap?game={Uri.EscapeDataString(game ?? "")}&track={Uri.EscapeDataString(track ?? "")}" +
                      $"&variation={Uri.EscapeDataString(variation ?? "")}&car={Uri.EscapeDataString(car ?? "")}";
            using var resp = await _client.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return null;
            var json = await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
            return json.ValueKind == JsonValueKind.Object && json.TryGetProperty("lap", out var lap) && lap.ValueKind == JsonValueKind.Object
                ? json : null;
        }
        catch { return null; }
    }

    /// <summary>What every car holds, as the night measured it (/api/reference/car-limits): the JSON text, or null.</summary>
    public async Task<string?> GetCarLimitsJsonAsync()
    {
        try
        {
            using var resp = await _client.GetAsync($"{BaseUrl}/api/reference/car-limits");
            if (!resp.IsSuccessStatusCode
                || resp.Content.Headers.ContentLength > PitCrewSharp.Core.Coaching.ReferenceFiles.MaxLimitsBytes) return null;
            return await resp.Content.ReadAsStringAsync();
        }
        catch { return null; }
    }

    /// <summary>Where each game takes the lap, per track and layout (/api/reference/track-limits): the JSON text, or null.</summary>
    public async Task<string?> GetTrackLimitsJsonAsync()
    {
        try
        {
            using var resp = await _client.GetAsync($"{BaseUrl}/api/reference/track-limits");
            if (!resp.IsSuccessStatusCode
                || resp.Content.Headers.ContentLength > PitCrewSharp.Core.Coaching.ReferenceFiles.MaxLimitsBytes) return null;
            return await resp.Content.ReadAsStringAsync();
        }
        catch { return null; }
    }

    /// <summary>
    /// What the other PitCrew drivers' corner tables say for these sources (game, track, layout): per source and corner, each
    /// driver's typical time left and brake point spread, the drivers numbered (servers before 28 October 2026: null).
    /// </summary>
    public async Task<JsonElement?> GetTrackInsightsAsync(IEnumerable<(string Game, string Track, string Variation)> sources)
    {
        try
        {
            var query = string.Join("&", sources.Take(12)
                .Select(s => "src=" + Uri.EscapeDataString($"{s.Game}|{s.Track}|{s.Variation}")));
            if (query.Length == 0) return null;
            var resp = await _client.GetAsync($"{BaseUrl}/api/track-insights?{query}");
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch { return null; }
    }

    /// <summary>Get all unique track+variation+game combos from ALL users, for the track selector.</summary>
    public async Task<JsonElement?> GetAllTracksAsync()
    {
        try
        {
            var url = $"{BaseUrl}/api/all-tracks";
            var resp = await _client.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch { return null; }
    }

    /// <summary>Get all laps for a track from ALL users, for the lap selector. Optionally filter by track variation.</summary>
    public async Task<JsonElement?> GetTrackLapsAsync(string track, string? trackVariation = null, string? car = null)
    {
        try
        {
            var url = $"{BaseUrl}/api/track-laps?track={Uri.EscapeDataString(track)}";
            if (!string.IsNullOrEmpty(trackVariation))
                url += $"&variation={Uri.EscapeDataString(trackVariation)}";
            // That car's laps always in the list (a server that does not know the parameter ignores it)
            if (!string.IsNullOrEmpty(car))
                url += $"&car={Uri.EscapeDataString(car)}";
            Debug.WriteLine($"[API] GetTrackLaps: {url}");
            var resp = await _client.GetAsync(url);
            Debug.WriteLine($"[API] GetTrackLaps response: {resp.StatusCode}");
            if (!resp.IsSuccessStatusCode)
            {
                var errBody = await resp.Content.ReadAsStringAsync();
                Debug.WriteLine($"[API] GetTrackLaps error body: {errBody}");
                return null;
            }
            var result = await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
            if (result.TryGetProperty("laps", out var lArr))
                Debug.WriteLine($"[API] GetTrackLaps: got {lArr.GetArrayLength()} laps");
            return result;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] GetTrackLaps exception: {ex.Message}");
            return null;
        }
    }

    public async Task<JsonElement?> GetComboLapsAsync(string track, string car, string game)
    {
        try
        {
            var url = $"{BaseUrl}/api/combo-laps?track={Uri.EscapeDataString(track)}&car={Uri.EscapeDataString(car)}&game={Uri.EscapeDataString(game)}";
            var resp = await _client.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch { return null; }
    }

    /// <summary>Get track corridor data for a session</summary>
    public async Task<JsonElement?> GetTrackCorridorAsync(int sessionId)
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/session/{sessionId}/track-corridor");
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch { return null; }
    }

    /// <summary>Get available laps for a session</summary>
    public async Task<JsonElement?> GetSessionLapsAsync(int sessionId)
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/session/{sessionId}/laps");
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch { return null; }
    }

    /// <summary>Get list of all tracks with sessions</summary>
    public async Task<JsonElement?> GetTracksListAsync()
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/tracks/list");
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch { return null; }
    }

    /// <summary>Get pre-stored track shape (centerline, corners, raceline) for circuit topview</summary>
    public async Task<JsonElement?> GetTrackShapeAsync(string trackName, string? variation = null, string? game = null)
    {
        try
        {
            var encoded = Uri.EscapeDataString(trackName);
            var url = $"{BaseUrl}/api/tracks/{encoded}/shape";
            var queryParts = new List<string>();
            if (!string.IsNullOrEmpty(variation))
                queryParts.Add($"variation={Uri.EscapeDataString(variation)}");
            if (!string.IsNullOrEmpty(game))
                queryParts.Add($"game={Uri.EscapeDataString(game)}");
            if (queryParts.Count > 0)
                url += "?" + string.Join("&", queryParts);

            var resp = await _client.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch { return null; }
    }

    /// <summary>Get fastest laps leaderboard for a specific track (optionally one car, one class; `classes` lists the classes)</summary>
    public async Task<JsonElement?> GetTrackLeaderboardAsync(string trackName, string? variation = null, string? car = null,
        string? carClass = null)
    {
        try
        {
            var encoded = Uri.EscapeDataString(trackName);
            var url = $"{BaseUrl}/api/leaderboard/track/{encoded}";
            var query = new List<string>();
            if (!string.IsNullOrEmpty(variation)) query.Add($"variation={Uri.EscapeDataString(variation)}");
            if (!string.IsNullOrEmpty(car)) query.Add($"car={Uri.EscapeDataString(car)}");
            if (!string.IsNullOrEmpty(carClass)) query.Add($"class={Uri.EscapeDataString(carClass)}");
            if (query.Count > 0) url += "?" + string.Join("&", query);
            var resp = await _client.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch { return null; }
    }

    // ── PaintBooth's community gallery (Server/routes/livery_routes.py) ──

    /// <summary>
    /// A page of the gallery: the public liveries (optionally of one game), or with <paramref name="mine"/> your own, the private
    /// ones too. The JSON of the server ({liveries, page, total, has_more}), or null when it could not be loaded.
    /// </summary>
    public async Task<JsonElement?> GetLiveriesAsync(int page, int limit, string? game, bool mine)
    {
        try
        {
            var url = mine ? $"{BaseUrl}/api/liveries/mine?page={page}&limit={limit}" : $"{BaseUrl}/api/liveries?page={page}&limit={limit}";
            if (!mine && !string.IsNullOrEmpty(game)) url += "&game=" + Uri.EscapeDataString(game);
            var resp = await _client.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch { return null; }
    }

    /// <summary>A livery's picture, through this client: your own private ones need the login. ?w=640 = the server's small
    /// JPEG copy (about 20 KB instead of the 350 KB PNG; the tab shows it 472 px wide); an older server ignores it.</summary>
    public async Task<byte[]?> GetLiveryThumbAsync(int id)
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/liveries/{id}/thumb?w=640");
            return resp.IsSuccessStatusCode ? await resp.Content.ReadAsByteArrayAsync() : null;
        }
        catch { return null; }
    }

    /// <summary>Deletes one of your own liveries from the gallery (the server only lets the owner).</summary>
    public async Task<bool> DeleteLiveryAsync(int id)
    {
        try { return (await _client.DeleteAsync($"{BaseUrl}/api/liveries/{id}")).IsSuccessStatusCode; }
        catch { return false; }
    }

    /// <summary>Get rating history for chart (SR + XP over time)</summary>
    public async Task<JsonElement?> GetRatingHistoryAsync()
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/ratings/history");
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch { return null; }
    }

    /// <summary>Get all public community profiles</summary>
    public async Task<JsonElement?> GetCommunityProfilesAsync()
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/community/profiles");
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch { return null; }
    }

    /// <summary>Get a single community user's profile</summary>
    public async Task<JsonElement?> GetCommunityUserProfileAsync(int userId)
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/community/profile/{userId}");
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch { return null; }
    }

    /// <summary>Get a community user's sessions (max 30)</summary>
    public async Task<JsonElement?> GetCommunityUserSessionsAsync(int userId)
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/community/profile/{userId}/sessions");
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch { return null; }
    }

    /// <summary>Get a community session report (analysis + laps + advice)</summary>
    public async Task<JsonElement?> GetCommunitySessionReportAsync(int userId, int sessionId)
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/community/profile/{userId}/session/{sessionId}/report");
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch { return null; }
    }

    /// <summary>
    /// A lap of another driver's session as distance and lap time ("trace": [[metres, seconds], ...] in the order driven), for
    /// the delta against that driver. <paramref name="lap"/>: a lap_times number or "best". Null when the server does not have
    /// the route yet (before 2 October 2026) or the session is gone.
    /// </summary>
    public async Task<JsonElement?> GetCommunityLapTraceAsync(int userId, int sessionId, string lap = "best")
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/community/profile/{userId}/session/{sessionId}/lap-trace?lap={Uri.EscapeDataString(lap)}");
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch { return null; }
    }

    /// <summary>Get real race list for a series + season</summary>
    public async Task<JsonElement?> GetRealRacesAsync(string series, int season, CancellationToken cancellationToken = default)
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/real-races?series={Uri.EscapeDataString(series)}&season={season}", cancellationToken);
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    /// <summary>Get a real race report with results + Fred & Ed commentary</summary>
    public async Task<JsonElement?> GetRealRaceReportAsync(string raceId, string? language = null, CancellationToken cancellationToken = default)
    {
        try
        {
            var lang = string.IsNullOrEmpty(language) ? "" : $"?lang={Uri.EscapeDataString(language)}";
            var resp = await _client.GetAsync($"{BaseUrl}/api/real-races/{Uri.EscapeDataString(raceId)}{lang}", cancellationToken);
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    #endregion

    #region Benchmarks

    /// <summary>Get community track benchmark for a track+car combo</summary>
    public async Task<JsonElement?> GetTrackBenchmarkAsync(string track, string car, string gameName = "")
    {
        try
        {
            var url = $"{BaseUrl}/api/benchmarks/track/{Uri.EscapeDataString(track)}/{Uri.EscapeDataString(car)}";
            if (!string.IsNullOrEmpty(gameName)) url += $"?game={Uri.EscapeDataString(gameName)}";
            var resp = await _client.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return null;
            var json = await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
            return json.TryGetProperty("benchmark", out var bench) ? bench : null;
        }
        catch { return null; }
    }

    /// <summary>Get community corner benchmarks for a track+car combo</summary>
    public async Task<JsonElement?> GetCornerBenchmarksAsync(string track, string car, string gameName = "")
    {
        try
        {
            var url = $"{BaseUrl}/api/benchmarks/corners/{Uri.EscapeDataString(track)}/{Uri.EscapeDataString(car)}";
            if (!string.IsNullOrEmpty(gameName)) url += $"?game={Uri.EscapeDataString(gameName)}";
            var resp = await _client.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return null;
            var json = await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
            return json.TryGetProperty("corners", out var corners) ? corners : null;
        }
        catch { return null; }
    }

    /// <summary>Get community setup benchmark for a track+car combo</summary>
    public async Task<JsonElement?> GetSetupBenchmarkAsync(string track, string car, string gameName = "", string weather = "dry")
    {
        try
        {
            var url = $"{BaseUrl}/api/benchmarks/setup/{Uri.EscapeDataString(track)}/{Uri.EscapeDataString(car)}";
            url += $"?game={Uri.EscapeDataString(gameName)}&weather={Uri.EscapeDataString(weather)}";
            var resp = await _client.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return null;
            var json = await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
            return json.TryGetProperty("benchmark", out var bench) ? bench : null;
        }
        catch { return null; }
    }

    /// <summary>Get player percentile ranking for a lap time on a track+car combo</summary>
    public async Task<JsonElement?> GetPlayerPercentileAsync(string track, string car, float lapTime, string gameName = "")
    {
        try
        {
            var url = $"{BaseUrl}/api/benchmarks/track/{Uri.EscapeDataString(track)}/{Uri.EscapeDataString(car)}/percentile";
            url += $"?lap_time={lapTime:F3}&game={Uri.EscapeDataString(gameName)}";
            var resp = await _client.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch { return null; }
    }

    #endregion

    #region Voice Chat

    /// <summary>Get ICE server configuration for WebRTC</summary>
    public async Task<List<SIPSorcery.Net.RTCIceServer>?> GetIceConfigAsync()
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/voice/ice-config");
            if (!resp.IsSuccessStatusCode) return null;
            var json = await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
            if (!json.GetProperty("success").GetBoolean()) return null;
            return ParseIceServers(json.GetProperty("ice_servers"));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] GetIceConfig error: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// The ICE servers as the server passes them on from Cloudflare. "urls" may be one URL or a list of them (WebRTC allows both,
    /// Cloudflare sends lists); reading it as a string threw on a list, the whole configuration was lost and the peers had no STUN
    /// or TURN at all. One RTCIceServer per URL, with the credentials of its entry.
    /// </summary>
    public static List<SIPSorcery.Net.RTCIceServer> ParseIceServers(JsonElement iceServers)
    {
        var servers = new List<SIPSorcery.Net.RTCIceServer>();
        if (iceServers.ValueKind != JsonValueKind.Array) return servers;
        foreach (var s in iceServers.EnumerateArray())
        {
            if (s.ValueKind != JsonValueKind.Object || !s.TryGetProperty("urls", out var urls)) continue;
            var list = urls.ValueKind switch
            {
                JsonValueKind.String => new List<string?> { urls.GetString() },
                JsonValueKind.Array => urls.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()).ToList(),
                _ => new List<string?>(),
            };
            string? username = s.TryGetProperty("username", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
            string? credential = s.TryGetProperty("credential", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
            foreach (var url in list)
            {
                // SIPSorcery's parser also accepts text that is no URL at all: the scheme is checked first.
                if (string.IsNullOrWhiteSpace(url)
                    || !System.Text.RegularExpressions.Regex.IsMatch(url.Trim(), "^(stun|stuns|turn|turns):[^\\s,]+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                    || !SIPSorcery.Net.STUNUri.TryParse(url.Trim(), out _)) continue;
                servers.Add(new SIPSorcery.Net.RTCIceServer { urls = url.Trim(), username = username, credential = credential });
            }
        }
        return servers;
    }

    /// <summary>What the server said to a room password: in, wrong password, too many wrong ones, or another problem.</summary>
    public enum RoomAccess { Granted, WrongPassword, TooManyTries, Failed }

    /// <summary>A room to switch to: its id and name, or why not.</summary>
    public sealed record VoiceRoomResult(RoomAccess Access, int? ChannelId = null, string? Name = null, string? Kind = null);

    private static RoomAccess AccessFrom(HttpResponseMessage resp) => resp.StatusCode switch
    {
        System.Net.HttpStatusCode.Forbidden => RoomAccess.WrongPassword,
        System.Net.HttpStatusCode.TooManyRequests => RoomAccess.TooManyTries,
        _ => RoomAccess.Failed,
    };

    /// <summary>The password of a team room, given once before joining it (over HTTPS, in the body: never in the URL and
    /// never over the voice socket).</summary>
    public async Task<RoomAccess> UnlockVoiceChannelAsync(int channelId, string password)
    {
        try
        {
            using var resp = await _client.PostAsJsonAsync($"{BaseUrl}/api/voice/channels/{channelId}/unlock", new { password });
            return resp.IsSuccessStatusCode ? RoomAccess.Granted : AccessFrom(resp);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] UnlockVoiceChannel error: {ex.GetType().Name}");
            return RoomAccess.Failed;
        }
    }

    /// <summary>The team room of this name: the open one when the password fits, else a new one with this password.</summary>
    public async Task<VoiceRoomResult> JoinTeamRoomAsync(string name, string password)
    {
        try
        {
            using var resp = await _client.PostAsJsonAsync($"{BaseUrl}/api/voice/team-room", new { name, password });
            if (!resp.IsSuccessStatusCode) return new VoiceRoomResult(AccessFrom(resp));
            var body = await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
            return new VoiceRoomResult(RoomAccess.Granted, body.GetProperty("channel_id").GetInt32(),
                body.TryGetProperty("name", out var n) ? n.GetString() : name, "team");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] JoinTeamRoom error: {ex.GetType().Name}");
            return new VoiceRoomResult(RoomAccess.Failed);
        }
    }

    /// <summary>The open room to switch back to: the race room of the online race this driver is in, else the PitCrew
    /// Lobby. Kind is "race" or "lobby".</summary>
    public async Task<VoiceRoomResult> GetPublicRoomAsync()
    {
        try
        {
            using var resp = await _client.GetAsync($"{BaseUrl}/api/voice/public-room");
            if (!resp.IsSuccessStatusCode) return new VoiceRoomResult(RoomAccess.Failed);
            var body = await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
            return new VoiceRoomResult(RoomAccess.Granted, body.GetProperty("channel_id").GetInt32(),
                body.TryGetProperty("name", out var n) ? n.GetString() : null,
                body.TryGetProperty("kind", out var k) ? k.GetString() : null);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] GetPublicRoom error: {ex.GetType().Name}");
            return new VoiceRoomResult(RoomAccess.Failed);
        }
    }

    /// <summary>A new voice channel: its id, or null with the server's reason. It closes by itself once nobody is in it.
    /// With a password it is a team room (the server keeps only a hash).</summary>
    public async Task<(int? Id, string? Error)> CreateVoiceChannelAsync(string name, string? password = null)
    {
        try
        {
            var resp = await _client.PostAsJsonAsync($"{BaseUrl}/api/voice/channels",
                string.IsNullOrEmpty(password) ? (object)new { name } : new { name, password });
            var body = await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
            if (resp.IsSuccessStatusCode && body.TryGetProperty("channel_id", out var id) && id.TryGetInt32(out int channelId))
                return (channelId, null);
            return (null, body.TryGetProperty("error", out var err) ? err.GetString() : $"HTTP {(int)resp.StatusCode}");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] CreateVoiceChannel error: {ex.Message}");
            return (null, ex.Message);
        }
    }

    /// <summary>Get voice channel list</summary>
    public async Task<JsonElement?> GetVoiceChannelsAsync()
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/voice/channels");
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] GetVoiceChannels error: {ex.Message}");
            return null;
        }
    }

    /// <summary>Report race presence for detection</summary>
    public async Task<RaceDetectionResult?> UpdateRacePresenceAsync(
        string playerName, string trackName, string sessionType, string[] participantNames, string? lobbyId = null)
    {
        try
        {
            var content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    player_name = playerName,
                    track_name = trackName,
                    session_type = sessionType,
                    participant_names = participantNames,
                    lobby_id = lobbyId,   // Assetto Corsa: the online server (hashed); servers before 8 October 2026 ignore it
                }, _jsonOptions),
                Encoding.UTF8, "application/json");

            var resp = await _client.PostAsync($"{BaseUrl}/api/voice/race-presence", content);
            if (!resp.IsSuccessStatusCode) return null;

            var json = await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
            if (!json.GetProperty("success").GetBoolean()) return null;

            var result = new RaceDetectionResult();

            if (json.TryGetProperty("race_channel_id", out var chId) && chId.ValueKind == JsonValueKind.Number)
                result.RaceChannelId = chId.GetInt32();

            if (json.TryGetProperty("pitcrew_users_in_race", out var users))
            {
                foreach (var u in users.EnumerateArray())
                {
                    result.PitCrewUsers.Add(new RaceUser
                    {
                        UserId = u.GetProperty("user_id").GetInt32(),
                        AmsName = u.GetProperty("ams2_player_name").GetString() ?? "",
                        Username = u.GetProperty("username").GetString() ?? ""
                    });
                }
            }

            return result;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] UpdateRacePresence error: {ex.Message}");
            return null;
        }
    }

    /// <summary>Clear race presence when leaving race</summary>
    public async Task ClearRacePresenceAsync()
    {
        try
        {
            await _client.DeleteAsync($"{BaseUrl}/api/voice/race-presence");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] ClearRacePresence error: {ex.Message}");
        }
    }

    /// <summary>Get saved audio settings</summary>
    public async Task<JsonElement?> GetAudioSettingsAsync()
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/voice/audio-settings");
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] GetAudioSettings error: {ex.Message}");
            return null;
        }
    }

    /// <summary>Save audio settings</summary>
    public async Task<bool> SaveAudioSettingsAsync(object settings)
    {
        try
        {
            var content = new StringContent(
                JsonSerializer.Serialize(settings, _jsonOptions),
                Encoding.UTF8, "application/json");
            var resp = await _client.PutAsync($"{BaseUrl}/api/voice/audio-settings", content);
            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] SaveAudioSettings error: {ex.Message}");
            return false;
        }
    }

    #endregion

    #region Coaching Translations (Multi-language TTS)

    /// <summary>Get available coaching languages with translation/audio status</summary>
    public async Task<JsonElement?> GetAvailableLanguagesAsync()
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/coaching/available-languages");
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync();
                return JsonDocument.Parse(json).RootElement;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] GetAvailableLanguages error: {ex.Message}");
        }
        return null;
    }

    /// <summary>Get language pack info (version, file count, size)</summary>
    public async Task<JsonElement?> GetLanguagePackInfoAsync(string lang)
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/coaching/lang-pack-info?lang={lang}");
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync();
                return JsonDocument.Parse(json).RootElement;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] GetLanguagePackInfo error: {ex.Message}");
        }
        return null;
    }

    /// <summary>Get all coaching translations for a language</summary>
    public async Task<JsonElement?> GetTranslationsAsync(string lang)
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/coaching/translations?lang={lang}");
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync();
                return JsonDocument.Parse(json).RootElement;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] GetTranslations error: {ex.Message}");
        }
        return null;
    }

    /// <summary>
    /// Pull the coach lines of a language from the server. With <paramref name="sinceUnix"/> a server that knows it
    /// sends only the triggers changed after that moment (every variant of them), each row with its updated_unix.
    /// </summary>
    public async Task<JsonElement?> SyncResponsesAsync(string lang, long? sinceUnix = null)
    {
        try
        {
            var since = sinceUnix.HasValue ? $"&since={sinceUnix.Value}" : "";
            var resp = await _client.GetAsync($"{BaseUrl}/api/coaching/responses/sync?lang={Uri.EscapeDataString(lang)}{since}");
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync();
                return JsonDocument.Parse(json).RootElement;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] SyncResponses error: {ex.Message}");
        }
        return null;
    }

    /// <summary>Submit user-created responses to server for review.</summary>
    public async Task<bool> SubmitResponsesAsync(List<(string Coach, string TriggerType, string Lang, string Text)> responses)
    {
        try
        {
            var payload = new
            {
                responses = responses.Select(r => new
                {
                    coach = r.Coach,
                    trigger_type = r.TriggerType,
                    lang = r.Lang,
                    response_text = r.Text
                }).ToArray()
            };
            var content = new StringContent(
                System.Text.Json.JsonSerializer.Serialize(payload),
                System.Text.Encoding.UTF8, "application/json");
            var resp = await _client.PostAsync($"{BaseUrl}/api/coaching/responses/submit", content);
            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] SubmitResponses error: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Download the audio pack ZIP for a language and extract to destination folder.
    /// Returns true if successful, false if no audio pack available or download failed.
    /// </summary>
    public async Task<bool> DownloadAudioPackAsync(string lang, string destFolder, IProgress<int>? progress, CancellationToken ct)
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/coaching/audio-batch/{lang}",
                HttpCompletionOption.ResponseHeadersRead, ct);

            if (!resp.IsSuccessStatusCode)
            {
                Debug.WriteLine($"[API] DownloadAudioPack: no pack for {lang} (HTTP {resp.StatusCode})");
                return false;
            }

            var totalBytes = resp.Content.Headers.ContentLength ?? 0;
            var tempZip = Path.Combine(Path.GetTempPath(), $"pitcrew_audio_{lang}.zip");

            // Download to temp file with progress
            using (var stream = await resp.Content.ReadAsStreamAsync(ct))
            using (var fileStream = File.Create(tempZip))
            {
                var buffer = new byte[81920];
                long downloaded = 0;
                int bytesRead;

                while ((bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
                {
                    await fileStream.WriteAsync(buffer, 0, bytesRead, ct);
                    downloaded += bytesRead;

                    if (totalBytes > 0)
                        progress?.Report((int)(downloaded * 100 / totalBytes));
                }
            }

            // Extract ZIP to destination
            Directory.CreateDirectory(destFolder);
            System.IO.Compression.ZipFile.ExtractToDirectory(tempZip, destFolder, overwriteFiles: true);

            // Clean up temp file
            try { File.Delete(tempZip); } catch { }

            Debug.WriteLine($"[API] DownloadAudioPack: extracted to {destFolder}");
            return true;
        }
        catch (OperationCanceledException)
        {
            Debug.WriteLine($"[API] DownloadAudioPack: cancelled for {lang}");
            return false;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] DownloadAudioPack error: {ex.Message}");
            return false;
        }
    }

    #endregion

    #region Community & Messaging

    /// <summary>Get list of online users</summary>
    public async Task<List<Dictionary<string, object>>?> GetOnlineUsersAsync()
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/users/online");
            Debug.WriteLine($"[API] GetOnlineUsers status: {(int)resp.StatusCode} {resp.StatusCode}");
            if (!resp.IsSuccessStatusCode)
            {
                Debug.WriteLine($"[API] GetOnlineUsers FAILED: {await resp.Content.ReadAsStringAsync()}");
                return null;
            }
            var json = await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
            var users = new List<Dictionary<string, object>>();
            if (json.TryGetProperty("users", out var arr))
            {
                foreach (var u in arr.EnumerateArray())
                {
                    var dict = new Dictionary<string, object>();
                    if (u.TryGetProperty("user_id", out var id)) dict["user_id"] = id.GetInt32();
                    if (u.TryGetProperty("username", out var name)) dict["username"] = name.GetString() ?? "";
                    if (u.TryGetProperty("last_active_source", out var src)) dict["last_active_source"] = src.GetString() ?? "";
                    users.Add(dict);
                }
            }
            Debug.WriteLine($"[API] GetOnlineUsers OK: {users.Count} users");
            return users;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] GetOnlineUsers error: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>Get conversations list</summary>
    public async Task<List<Dictionary<string, object>>?> GetConversationsAsync()
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/conversations");
            Debug.WriteLine($"[API] GetConversations status: {(int)resp.StatusCode} {resp.StatusCode}");
            if (!resp.IsSuccessStatusCode)
            {
                Debug.WriteLine($"[API] GetConversations FAILED: {await resp.Content.ReadAsStringAsync()}");
                return null;
            }
            var json = await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
            var conversations = new List<Dictionary<string, object>>();
            if (json.TryGetProperty("conversations", out var arr))
            {
                foreach (var c in arr.EnumerateArray())
                {
                    var dict = new Dictionary<string, object>();
                    if (c.TryGetProperty("id", out var id)) dict["id"] = id.GetInt32();
                    // For DMs, partner name comes from other_user.username
                    var partnerName = "";
                    if (c.TryGetProperty("other_user", out var ou) && ou.ValueKind == JsonValueKind.Object)
                    {
                        if (ou.TryGetProperty("username", out var un)) partnerName = un.GetString() ?? "";
                        if (ou.TryGetProperty("id", out var oid) && oid.ValueKind == JsonValueKind.Number) dict["other_user_id"] = oid.GetInt32();
                    }
                    else if (c.TryGetProperty("name", out var nm))
                    {
                        partnerName = nm.GetString() ?? "Groep";
                    }
                    dict["partner_name"] = partnerName;
                    if (c.TryGetProperty("last_message", out var lm) && lm.ValueKind == JsonValueKind.String)
                        dict["last_message"] = lm.GetString() ?? "";
                    else
                        dict["last_message"] = "";
                    if (c.TryGetProperty("unread_count", out var ur)) dict["unread_count"] = ur.GetInt32();
                    else dict["unread_count"] = 0;
                    conversations.Add(dict);
                }
            }
            Debug.WriteLine($"[API] GetConversations OK: {conversations.Count} conversations");
            return conversations;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] GetConversations error: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>Create or get conversation with user</summary>
    public async Task<Dictionary<string, object>?> CreateConversationAsync(int userId)
    {
        try
        {
            var content = new StringContent(
                JsonSerializer.Serialize(new { user_id = userId }, _jsonOptions),
                Encoding.UTF8, "application/json");
            var resp = await _client.PostAsync($"{BaseUrl}/api/conversations", content);
            if (!resp.IsSuccessStatusCode) return null;
            var json = await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
            var dict = new Dictionary<string, object>();
            if (json.TryGetProperty("conversation_id", out var cid)) dict["conversation_id"] = cid.GetInt32();
            return dict;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] CreateConversation error: {ex.Message}");
            return null;
        }
    }

    /// <summary>Get messages for a conversation</summary>
    public async Task<List<Dictionary<string, object>>?> GetMessagesAsync(int conversationId)
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/conversations/{conversationId}/messages");
            if (!resp.IsSuccessStatusCode) return null;
            var json = await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
            var messages = new List<Dictionary<string, object>>();
            if (json.TryGetProperty("messages", out var arr))
            {
                foreach (var m in arr.EnumerateArray())
                {
                    var dict = new Dictionary<string, object>();
                    if (m.TryGetProperty("sender_name", out var sn)) dict["sender_name"] = sn.GetString() ?? "";
                    if (m.TryGetProperty("body", out var b)) dict["body"] = b.GetString() ?? "";
                    if (m.TryGetProperty("created_at", out var ca)) dict["created_at"] = ca.GetString() ?? "";
                    // Determine is_mine by comparing sender_id with current user
                    var isMine = false;
                    if (m.TryGetProperty("sender_id", out var sid) && _userId.HasValue)
                        isMine = sid.GetInt32() == _userId.Value;
                    dict["is_mine"] = isMine;
                    messages.Add(dict);
                }
            }
            return messages;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] GetMessages error: {ex.Message}");
            return null;
        }
    }

    /// <summary>Send message to a conversation</summary>
    public async Task<bool> SendMessageAsync(int conversationId, string body)
    {
        try
        {
            var content = new StringContent(
                JsonSerializer.Serialize(new { body }, _jsonOptions),
                Encoding.UTF8, "application/json");
            var resp = await _client.PostAsync($"{BaseUrl}/api/conversations/{conversationId}/messages", content);
            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] SendMessage error: {ex.Message}");
            return false;
        }
    }

    /// <summary>Mark conversation as read</summary>
    public async Task MarkConversationReadAsync(int conversationId)
    {
        try
        {
            await _client.PostAsync($"{BaseUrl}/api/conversations/{conversationId}/read",
                new StringContent("{}", Encoding.UTF8, "application/json"));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] MarkRead error: {ex.Message}");
        }
    }

    #endregion

    #region User Relationships

    /// <summary>Get all relationships (friends, muted, blocked) for current user</summary>
    public async Task<List<Dictionary<string, object>>?> GetRelationshipsAsync()
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/users/relationships");
            if (!resp.IsSuccessStatusCode) return null;
            var json = await resp.Content.ReadFromJsonAsync<JsonElement>(_jsonOptions);
            var list = new List<Dictionary<string, object>>();
            if (json.TryGetProperty("relationships", out var arr))
            {
                foreach (var item in arr.EnumerateArray())
                {
                    var dict = new Dictionary<string, object>();
                    foreach (var prop in item.EnumerateObject())
                        dict[prop.Name] = prop.Value.ValueKind == JsonValueKind.Number
                            ? (object)prop.Value.GetInt32()
                            : prop.Value.ToString() ?? "";
                    list.Add(dict);
                }
            }
            return list;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] GetRelationships error: {ex.Message}");
            return null;
        }
    }

    /// <summary>Add or update a relationship (friend/muted/blocked)</summary>
    public async Task<bool> AddRelationshipAsync(int targetUserId, string type)
    {
        try
        {
            var payload = new { target_user_id = targetUserId, type };
            var json = JsonSerializer.Serialize(payload);
            var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
            var response = await _client.PostAsync($"{BaseUrl}/api/users/relationships", content);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] AddRelationship error: {ex.Message}");
            return false;
        }
    }

    /// <summary>Remove a relationship with a user</summary>
    public async Task<bool> RemoveRelationshipAsync(int targetUserId)
    {
        try
        {
            var response = await _client.DeleteAsync($"{BaseUrl}/api/users/relationships/{targetUserId}");
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[API] RemoveRelationship error: {ex.Message}");
            return false;
        }
    }

    #endregion

    #region Leaderboard

    public async Task<JsonElement?> GetLeaderboardXpAsync()
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/leaderboard/xp");
            if (!resp.IsSuccessStatusCode) return null;
            var json = await resp.Content.ReadAsStringAsync();
            return JsonSerializer.Deserialize<JsonElement>(json, _jsonOptions);
        }
        catch { return null; }
    }

    public async Task<JsonElement?> GetLeaderboardSafetyAsync()
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/leaderboard/safety");
            if (!resp.IsSuccessStatusCode) return null;
            var json = await resp.Content.ReadAsStringAsync();
            return JsonSerializer.Deserialize<JsonElement>(json, _jsonOptions);
        }
        catch { return null; }
    }

    public async Task<float?> GetOtherPlayersBestLapAsync(string track, string car)
    {
        try
        {
            var url = $"{BaseUrl}/api/combo-best-lap?track={Uri.EscapeDataString(track)}&car={Uri.EscapeDataString(car)}";
            var resp = await _client.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return null;
            var json = await resp.Content.ReadAsStringAsync();
            var doc = JsonSerializer.Deserialize<JsonElement>(json, _jsonOptions);
            if (doc.TryGetProperty("best_lap", out var bestLap) && bestLap.ValueKind != JsonValueKind.Null)
            {
                if (bestLap.TryGetProperty("lap_time", out var lapTime))
                    return lapTime.GetSingle();
            }
            return null;
        }
        catch { return null; }
    }

    #endregion

    #region Quiz

    public async Task<JsonElement?> GetQuizCountriesAsync()
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/quiz/countries");
            if (!resp.IsSuccessStatusCode) return null;
            var json = await resp.Content.ReadAsStringAsync();
            return JsonSerializer.Deserialize<JsonElement>(json, _jsonOptions);
        }
        catch { return null; }
    }

    public async Task<JsonElement?> GetQuizCategoriesAsync(string countryCode)
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/quiz/categories/{countryCode}");
            if (!resp.IsSuccessStatusCode) return null;
            var json = await resp.Content.ReadAsStringAsync();
            return JsonSerializer.Deserialize<JsonElement>(json, _jsonOptions);
        }
        catch { return null; }
    }

    /// <summary>
    /// A quiz about the rules of <paramref name="countryCode"/>, with the questions in <paramref name="language"/> (null: the
    /// country's own language), from one <paramref name="category"/> (its name, as /api/quiz/categories lists it; null: all).
    /// Null when that language has no questions for this country (or on an error).
    /// </summary>
    public async Task<JsonElement?> StartQuizAsync(string countryCode, string? category, string? language)
    {
        try
        {
            var body = new Dictionary<string, object?> { ["country_code"] = countryCode };
            // The server filters on the category's name ("category"); the "category_id" sent before was never read.
            if (!string.IsNullOrEmpty(category)) body["category"] = category;
            if (!string.IsNullOrEmpty(language)) body["language"] = language;
            var content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json");
            var resp = await _client.PostAsync($"{BaseUrl}/api/quiz/start", content);
            if (!resp.IsSuccessStatusCode) return null;
            var json = await resp.Content.ReadAsStringAsync();
            return JsonSerializer.Deserialize<JsonElement>(json, _jsonOptions);
        }
        catch { return null; }
    }

    public async Task<JsonElement?> GetQuizQuestionAsync(int questionId, string? language)
    {
        try
        {
            var query = string.IsNullOrEmpty(language) ? "" : "?lang=" + Uri.EscapeDataString(language);
            var resp = await _client.GetAsync($"{BaseUrl}/api/quiz/question/{questionId}{query}");
            if (!resp.IsSuccessStatusCode) return null;
            var json = await resp.Content.ReadAsStringAsync();
            return JsonSerializer.Deserialize<JsonElement>(json, _jsonOptions);
        }
        catch { return null; }
    }

    public async Task<JsonElement?> AnswerQuizAsync(int sessionId, int questionId, string answerKey)
    {
        try
        {
            var body = new Dictionary<string, object> { ["session_id"] = sessionId, ["question_id"] = questionId, ["answer"] = answerKey };
            var content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json");
            var resp = await _client.PostAsync($"{BaseUrl}/api/quiz/answer", content);
            if (!resp.IsSuccessStatusCode)
            {
                System.Diagnostics.Debug.WriteLine($"[Quiz] Answer API error: {resp.StatusCode}");
                return null;
            }
            var json = await resp.Content.ReadAsStringAsync();
            return JsonSerializer.Deserialize<JsonElement>(json, _jsonOptions);
        }
        catch { return null; }
    }

    /// <summary>Ends the quiz <paramref name="sessionId"/> (the "session_id" /api/quiz/start returned): score, stats, leaderboard.</summary>
    public async Task<JsonElement?> CompleteQuizAsync(int sessionId)
    {
        try
        {
            // "session_id", what the server reads: "quiz_id" found no session (404), so no quiz from the app ever completed.
            var body = new Dictionary<string, object> { ["session_id"] = sessionId };
            var content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json");
            var resp = await _client.PostAsync($"{BaseUrl}/api/quiz/complete", content);
            if (!resp.IsSuccessStatusCode) return null;
            var json = await resp.Content.ReadAsStringAsync();
            return JsonSerializer.Deserialize<JsonElement>(json, _jsonOptions);
        }
        catch { return null; }
    }

    public async Task<JsonElement?> GetQuizStatsAsync()
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/quiz/stats");
            if (!resp.IsSuccessStatusCode) return null;
            var json = await resp.Content.ReadAsStringAsync();
            return JsonSerializer.Deserialize<JsonElement>(json, _jsonOptions);
        }
        catch { return null; }
    }

    public async Task<JsonElement?> GetQuizLeaderboardAsync()
    {
        try
        {
            var resp = await _client.GetAsync($"{BaseUrl}/api/quiz/leaderboard/all");
            if (!resp.IsSuccessStatusCode) return null;
            var json = await resp.Content.ReadAsStringAsync();
            return JsonSerializer.Deserialize<JsonElement>(json, _jsonOptions);
        }
        catch { return null; }
    }

    /// <summary>
    /// A problem with question <paramref name="questionId"/>. <paramref name="language"/> is the language the question is in
    /// (one of the app's codes, "nl", "en", ...): the server keeps only those, so a country code ("NL") was stored as none.
    /// </summary>
    public async Task<JsonElement?> ReportQuizQuestionAsync(int questionId, string reportType, string description, string? language = null)
    {
        try
        {
            var body = new Dictionary<string, object?>
            {
                ["question_id"] = questionId,
                ["report_type"] = reportType,
                ["description"] = description,
                ["language"] = language
            };
            var content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json");
            var resp = await _client.PostAsync($"{BaseUrl}/api/quiz/report", content);
            if (!resp.IsSuccessStatusCode)
            {
                System.Diagnostics.Debug.WriteLine($"[Quiz] Report API error: {resp.StatusCode}");
                return null;
            }
            var json = await resp.Content.ReadAsStringAsync();
            return JsonSerializer.Deserialize<JsonElement>(json, _jsonOptions);
        }
        catch { return null; }
    }

    #endregion

    public void Dispose()
    {
        SetCapabilityAuth(null, null, BaseUrl);
        _setupCapabilityService?.Stop();
        _client.Dispose();
        GC.SuppressFinalize(this);
    }
}

#region DTOs

public class AccountDeleteResult
{
    public bool Success { get; set; }
    /// <summary>False als de server het account blokkeerde maar het wissen nog afmaakt.</summary>
    public bool Completed { get; set; }
    public bool WrongPassword { get; set; }
    public string? Error { get; set; }
}

public class DataExportResult
{
    public bool Success { get; set; }
    public int Sessions { get; set; }
    public string? Error { get; set; }
}

public class RegisterResult
{
    public bool Success { get; set; }
    public int UserId { get; set; }
    public string? Message { get; set; }
    public string? Error { get; set; }
}

public class LoginResult
{
    public bool Success { get; set; }
    public string? Username { get; set; }
    public string? Token { get; set; }
    public string? Error { get; set; }
}

public class SessionResult
{
    public bool Success { get; set; }
    public int SessionId { get; set; }
    public string? Error { get; set; }
}

public class SyncResult
{
    public bool Success { get; set; }
    public int ServerSessionId { get; set; }
    public int TelemetrySynced { get; set; }
    public int LapTimesSynced { get; set; }
    /// <summary>The local ids of the laps the server took; only these are marked synced (a failed one is sent again).</summary>
    public List<int> SyncedLapIds { get; set; } = new();
    public string? Error { get; set; }
}

public class TelemetryPayload
{
    public int SessionId { get; set; }
    public string? Timestamp { get; set; }
    
    // Position & Lap
    public int Lap { get; set; }
    public float LapDistance { get; set; }
    public int CurrentSector { get; set; }
    public int LapInvalidated { get; set; }
    public int Position { get; set; }
    /// <summary>Tyres off the track (AC, ACC); left out where the game does not give it.</summary>
    public int? TyresOut { get; set; }

    // Timing
    public float LapTime { get; set; }
    public float? Sector1Time { get; set; }
    public float? Sector2Time { get; set; }
    public float? Sector3Time { get; set; }
    public float? SplitAhead { get; set; }
    public float? SplitBehind { get; set; }
    
    // Inputs
    public float Throttle { get; set; }
    public float Brake { get; set; }
    public float Steering { get; set; }
    public float? Clutch { get; set; }
    public float? Handbrake { get; set; }
    
    // Car State
    public float Speed { get; set; }
    public float Rpm { get; set; }
    public int Gear { get; set; }
    public float? BoostAmount { get; set; }
    public float? EngineTorque { get; set; }
    public float? TurboBoost { get; set; }
    public float? BrakeBias { get; set; }
    
    // Fuel
    public float FuelLevel { get; set; }
    
    // G-forces / Motion
    public float? LocalAccelX { get; set; }
    public float? LocalAccelY { get; set; }
    public float? LocalAccelZ { get; set; }
    public float? OrientationX { get; set; }
    public float? OrientationY { get; set; }
    public float? OrientationZ { get; set; }
    public float? WorldPosX { get; set; }
    public float? WorldPosY { get; set; }
    public float? WorldPosZ { get; set; }
    public float? AngularVelX { get; set; }
    public float? AngularVelY { get; set; }
    public float? AngularVelZ { get; set; }
    public float? LocalVelX { get; set; }
    public float? LocalVelY { get; set; }
    public float? LocalVelZ { get; set; }
    
    // Tyres (FL/FR/RL/RR)
    public float? TyreTempFl { get; set; }
    public float? TyreTempFr { get; set; }
    public float? TyreTempRl { get; set; }
    public float? TyreTempRr { get; set; }
    public float? TyreTempLeftFl { get; set; }
    public float? TyreTempLeftFr { get; set; }
    public float? TyreTempLeftRl { get; set; }
    public float? TyreTempLeftRr { get; set; }
    public float? TyreTempCenterFl { get; set; }
    public float? TyreTempCenterFr { get; set; }
    public float? TyreTempCenterRl { get; set; }
    public float? TyreTempCenterRr { get; set; }
    public float? TyreTempRightFl { get; set; }
    public float? TyreTempRightFr { get; set; }
    public float? TyreTempRightRl { get; set; }
    public float? TyreTempRightRr { get; set; }
    public float? TyreWearFl { get; set; }
    public float? TyreWearFr { get; set; }
    public float? TyreWearRl { get; set; }
    public float? TyreWearRr { get; set; }
    public float? TyrePressureFl { get; set; }
    public float? TyrePressureFr { get; set; }
    public float? TyrePressureRl { get; set; }
    public float? TyrePressureRr { get; set; }
    public float? BrakeTempFl { get; set; }
    public float? BrakeTempFr { get; set; }
    public float? BrakeTempRl { get; set; }
    public float? BrakeTempRr { get; set; }
    public float? BrakeDamageFl { get; set; }
    public float? BrakeDamageFr { get; set; }
    public float? BrakeDamageRl { get; set; }
    public float? BrakeDamageRr { get; set; }
    public float? SuspensionDamageFl { get; set; }
    public float? SuspensionDamageFr { get; set; }
    public float? SuspensionDamageRl { get; set; }
    public float? SuspensionDamageRr { get; set; }
    public float? SuspensionTravelFl { get; set; }
    public float? SuspensionTravelFr { get; set; }
    public float? SuspensionTravelRl { get; set; }
    public float? SuspensionTravelRr { get; set; }
    public float? RideHeightFl { get; set; }
    public float? RideHeightFr { get; set; }
    public float? RideHeightRl { get; set; }
    public float? RideHeightRr { get; set; }
    public float? TyreRpsFl { get; set; }
    public float? TyreRpsFr { get; set; }
    public float? TyreRpsRl { get; set; }
    public float? TyreRpsRr { get; set; }
    public int? TerrainFl { get; set; }
    public int? TerrainFr { get; set; }
    public int? TerrainRl { get; set; }
    public int? TerrainRr { get; set; }
    public float? TyreTreadTempFl { get; set; }
    public float? TyreTreadTempFr { get; set; }
    public float? TyreTreadTempRl { get; set; }
    public float? TyreTreadTempRr { get; set; }
    public float? TyreLayerTempFl { get; set; }
    public float? TyreLayerTempFr { get; set; }
    public float? TyreLayerTempRl { get; set; }
    public float? TyreLayerTempRr { get; set; }
    public float? TyreCarcassTempFl { get; set; }
    public float? TyreCarcassTempFr { get; set; }
    public float? TyreCarcassTempRl { get; set; }
    public float? TyreCarcassTempRr { get; set; }
    public float? TyreRimTempFl { get; set; }
    public float? TyreRimTempFr { get; set; }
    public float? TyreRimTempRl { get; set; }
    public float? TyreRimTempRr { get; set; }
    public float? TyreAirTempFl { get; set; }
    public float? TyreAirTempFr { get; set; }
    public float? TyreAirTempRl { get; set; }
    public float? TyreAirTempRr { get; set; }
    public float? TyreHeightFl { get; set; }
    public float? TyreHeightFr { get; set; }
    public float? TyreHeightRl { get; set; }
    public float? TyreHeightRr { get; set; }
    public float? WheelPosYFl { get; set; }
    public float? WheelPosYFr { get; set; }
    public float? WheelPosYRl { get; set; }
    public float? WheelPosYRr { get; set; }

    // Temperatures
    public float? OilTemp { get; set; }
    public float? WaterTemp { get; set; }
    public float? AmbientTemp { get; set; }
    public float? TrackTemp { get; set; }
    
    // Damage
    public float? AeroDamage { get; set; }
    public float? EngineDamage { get; set; }
    public int? CrashState { get; set; }
    
    // Clutch
    public float? ClutchTemp { get; set; }
    public float? ClutchWear { get; set; }
    
    // Pit & Flags
    public int? PitMode { get; set; }
    public int? PitSchedule { get; set; }
    public int? FlagColour { get; set; }
    public int? FlagReason { get; set; }
    public int? YellowFlagState { get; set; }

    // DRS/ERS
    public int? DrsState { get; set; }
    public int? ErsMode { get; set; }

    // Weather
    public float? RainDensity { get; set; }
    public float? SnowDensity { get; set; }
    public float? WindSpeed { get; set; }

    // Wings
    public float? WingFront { get; set; }
    public float? WingRear { get; set; }

    // Sector benchmarks
    public float? WorldFastestS1 { get; set; }
    public float? WorldFastestS2 { get; set; }
    public float? WorldFastestS3 { get; set; }
    public int? NumSectors { get; set; }
}

// Response DTOs
internal class RegisterResponse
{
    public int UserId { get; set; }
    public string? Message { get; set; }
}

internal class LoginResponse
{
    public string? Token { get; set; }
    public string? Username { get; set; }
    public int? UserId { get; set; }
    public string? DisplayName { get; set; }
}

internal class SessionResponse
{
    public int SessionId { get; set; }
}

internal class ErrorResponse
{
    public string? Error { get; set; }
}

internal class SavedCredentials
{
    public string? BaseUrl { get; set; }
    public string? Username { get; set; }
    public string? Token { get; set; }
    public int? UserId { get; set; }
}

public class DriverRatings
{
    public decimal SafetyRating { get; set; } = 3.00m;
    public string SafetyClass { get; set; } = "B";
    public int TotalXp { get; set; }
    public string XpLevel { get; set; } = "Rookie";
    public int SessionsCompleted { get; set; }
    public int TotalLaps { get; set; }
    public decimal TotalDistanceKm { get; set; }
    public decimal TotalDriveTimeHours { get; set; }
    public int TracksDriven { get; set; }
    public int CarsDriven { get; set; }
}

public class AnalysisRunResult
{
    public int Analyzed { get; set; }
    public int Skipped { get; set; }
    public int Errors { get; set; }
}

public class UpdateInfo
{
    public bool UpdateAvailable { get; set; }
    public string ClientVersion { get; set; } = "";
    public string LatestVersion { get; set; } = "";
    public string? DownloadUrl { get; set; }
    public string? ReleaseNotes { get; set; }
    public bool Mandatory { get; set; }
    public string? Filename { get; set; }
    public string? Sha256 { get; set; }
}

#endregion
