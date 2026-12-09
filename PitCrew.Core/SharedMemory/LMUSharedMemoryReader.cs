using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory.Lmu;

namespace PitCrewSharp.Core.SharedMemory;

/// <summary>
/// Leest Le Mans Ultimate via de officiële shared memory van Studio 397 (LMU_Data).
/// Geen plugin van derden nodig: het spel maakt de map zelf aan.
///
/// Opbouw: dit bestand regelt verbinden, het lock en kopiëren; Lmu/LmuFrameParser
/// zet de kopie om naar TelemetryData in AMS2-vorm; Lmu/LmuLayout.g.cs bevat de
/// offsets, gegenereerd uit de SDK-headers (tools/lmu-layout).
///
/// Er wordt alleen gekopieerd wat nodig is (algemeen deel, scoring van de auto's in
/// de sessie, telemetrie van de speler): ruim 60 kB in plaats van de volle 325 kB,
/// zodat het lock - waar het spel ook op wacht - zo kort mogelijk vastzit.
/// </summary>
public sealed class LMUSharedMemoryReader : ITelemetryReader
{
    public string GameName => "Le Mans Ultimate";

    private const string DataMapName = "LMU_Data";
    public static readonly string[] ProcessNames = { "Le Mans Ultimate" };

    private const int LockTimeoutMs = 20;
    private const int StaleFrameThreshold = 40;

    private readonly object _sync = new();
    private readonly Func<bool> _isGameRunning;
    private readonly LmuFrameParser _parser = new();
    private readonly byte[] _buffer = new byte[LmuLayout.MapSize];

    private MemoryMappedFile? _map;
    private MemoryMappedViewAccessor? _view;
    private LmuSharedMemoryLock? _lock;
    private bool _isConnected;
    private int _staleFrames;
    private TelemetryData? _lastFrame;

    public LMUSharedMemoryReader() : this(null) { }

    /// <param name="isGameRunning">Alleen voor tests: vervangt de proces-controle.</param>
    public LMUSharedMemoryReader(Func<bool>? isGameRunning)
    {
        _isGameRunning = isGameRunning ?? IsGameProcessRunning;
    }

    public bool IsConnected => _isConnected;
    public event EventHandler<bool>? ConnectionChanged;

    /// <summary>Waarom de laatste verbindingspoging mislukte, voor een hint in de app.</summary>
    public string? LastConnectError { get; private set; }

    public bool TryConnect()
    {
        lock (_sync)
        {
            if (_isConnected) return true;
            try
            {
                _map = SharedMemoryMap.OpenRead(DataMapName);
                _view = _map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
                if (_view.Capacity < LmuLayout.MapSize)
                {
                    // Kleiner dan de headers zeggen: een andere LMU-versie dan waarvoor
                    // de layout gegenereerd is. Liever niets dan onzin lezen.
                    LastConnectError = $"LMU_Data is {_view.Capacity} bytes, verwacht {LmuLayout.MapSize}";
                    Debug.WriteLine($"[LMU] {LastConnectError}");
                    CloseHandles();
                    return false;
                }

                _lock = LmuSharedMemoryLock.TryOpen();
                if (_lock == null)
                    Debug.WriteLine("[LMU] Geen lock gevonden; er wordt zonder lock gelezen");

                _parser.Reset();
                _staleFrames = 0;
                _lastFrame = null;
                _isConnected = true;
                LastConnectError = null;
            }
            catch (FileNotFoundException)
            {
                LastConnectError = "LMU_Data bestaat niet (nog)";
                CloseHandles();
                return false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LastConnectError = ex.Message;
                CloseHandles();
                return false;
            }
        }
        ConnectionChanged?.Invoke(this, true);
        return true;
    }

    public void Disconnect()
    {
        bool wasConnected;
        lock (_sync)
        {
            wasConnected = _isConnected;
            _isConnected = false;
            CloseHandles();
            _lastFrame = null;
        }
        if (wasConnected)
            ConnectionChanged?.Invoke(this, false);
    }

    public TelemetryData? ReadTelemetry()
    {
        if (!_isConnected && (!_isGameRunning() || !TryConnect()))
            return null;

        bool gone = false;

        lock (_sync)
        {
            if (_view == null) return null;
            try
            {
                if (!CopySnapshot(_view))
                    return _lastFrame; // lock niet op tijd vrij: vorig frame, niet "geen verbinding"

                var frame = _parser.Parse(_buffer);
                if (_parser.Advanced)
                {
                    _staleFrames = 0;
                }
                else if (++_staleFrames >= StaleFrameThreshold)
                {
                    // Stilstaande data is normaal bij pauze of in de garage; alleen
                    // loskoppelen als het spel echt weg is.
                    if (!_isGameRunning()) gone = true;
                    else _staleFrames = StaleFrameThreshold / 2;
                }

                if (!gone) _lastFrame = frame;
            }
            catch (InvalidDataException ex)
            {
                // Counts/IDs can briefly disagree while the game loads a vehicle/session.
                // Keep the connection for the next bounded snapshot, but do not publish mixed/stale player data.
                Debug.WriteLine($"[LMU] Tijdelijk ongeldig frame: {ex.Message}");
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                           or ArgumentException or ObjectDisposedException)
            {
                Debug.WriteLine($"[LMU] Leesfout: {ex.Message}");
                gone = true;
            }
        }

        if (gone)
        {
            Debug.WriteLine("[LMU] Spel weg of map onleesbaar → verbinding verbroken");
            Disconnect();
            return null;
        }
        return _lastFrame;
    }

    /// <summary>Kopieert onder het lock alleen de delen die de parser leest.</summary>
    private bool CopySnapshot(MemoryMappedViewAccessor view)
    {
        if (_lock != null && !_lock.TryEnter(LockTimeoutMs))
            return false;
        try
        {
            SharedMemoryMap.Refresh(_map);
            int generic = LmuLayout.Root.Generic;
            view.ReadArray(generic, _buffer, generic, LmuLayout.Root.GenericSize);

            int scoringInfo = LmuLayout.Root.Scoring + LmuLayout.ScoringBlock.ScoringInfo;
            view.ReadArray(scoringInfo, _buffer, scoringInfo, LmuLayout.ScoringInfo.Size);

            int vehicles = BitConverter.ToInt32(_buffer, scoringInfo + LmuLayout.ScoringInfo.NumVehicles);
            if (vehicles is < 0 or > LmuLayout.MaxVehicles)
                throw new InvalidDataException("LMU scoring vehicle count outside the verified array");
            int vehicleStart = LmuLayout.Root.Scoring + LmuLayout.ScoringBlock.VehicleScoring;
            if (vehicles > 0)
                view.ReadArray(vehicleStart, _buffer, vehicleStart, vehicles * LmuLayout.Vehicle.Size);

            int telemetry = LmuLayout.Root.Telemetry;
            view.ReadArray(telemetry, _buffer, telemetry, LmuLayout.TelemetryBlock.TelemInfo);
            int playerIdx = _buffer[telemetry + LmuLayout.TelemetryBlock.PlayerVehicleIdx];
            if (_buffer[telemetry + LmuLayout.TelemetryBlock.ActiveVehicles] > LmuLayout.MaxVehicles)
                throw new InvalidDataException("LMU telemetry vehicle count outside the verified array");
            if (_buffer[telemetry + LmuLayout.TelemetryBlock.PlayerHasVehicle] != 0 && playerIdx >= LmuLayout.MaxVehicles)
                throw new InvalidDataException("LMU player telemetry index outside the verified array");
            if (_buffer[telemetry + LmuLayout.TelemetryBlock.PlayerHasVehicle] != 0 && playerIdx < LmuLayout.MaxVehicles)
            {
                int player = telemetry + LmuLayout.TelemetryBlock.TelemInfo + playerIdx * LmuLayout.Telem.Size;
                view.ReadArray(player, _buffer, player, LmuLayout.Telem.Size);
            }
            return true;
        }
        finally
        {
            _lock?.Exit();
        }
    }

    private void CloseHandles()
    {
        _lock?.Dispose();
        _view?.Dispose();
        _map?.Dispose();
        _lock = null;
        _view = null;
        _map = null;
    }

    public static bool IsGameProcessRunning() => ProcessCheck.AnyRunning(ProcessNames);

    public void Dispose() => Disconnect();
}
