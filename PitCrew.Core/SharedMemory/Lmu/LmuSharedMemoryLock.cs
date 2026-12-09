using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;

namespace PitCrewSharp.Core.SharedMemory.Lmu;

/// <summary>
/// Het lock-protocol van Studio 397 rond LMU_Data, aan de lezerskant.
///
/// LMU schrijft LMU_Data terwijl wij lezen. Zonder lock kan een frame half oud,
/// half nieuw zijn (een rondenummer van de ene update met een rondetijd van de
/// volgende). Het protocol: een gedeelde "busy"-vlag die atomair van 0 naar 1 gaat,
/// eerst even spinnen, daarna wachten op een event dat de houder zet bij loslaten.
///
/// Twee bewuste verschillen met het voorbeeld in de SDK:
///  - Wachten is begrensd. Het voorbeeld wacht oneindig; een HUD die vastloopt
///    omdat het spel even hangt is erger dan één overgeslagen frame.
///  - "waiters" wordt in elk pad weer verlaagd. In het voorbeeld blijft die na een
///    time-out opgehoogd staan, waarna het spel bij elke unlock onnodig het event zet.
///
/// Het spel wacht zelf ook op deze vlag. Houd het lock dus zo kort mogelijk vast:
/// alleen kopiëren, nooit parsen.
/// </summary>
internal sealed unsafe class LmuSharedMemoryLock : IDisposable
{
    private const string LockMapName = "LMU_SharedMemoryLockData";
    private const string LockEventName = "LMU_SharedMemoryLockEvent";
    private const int MaxSpins = 4000;

    private readonly MemoryMappedFile _map;
    private readonly MemoryMappedViewAccessor _view;
    private readonly EventWaitHandle _event;
    private byte* _pointer;

    private LmuSharedMemoryLock(MemoryMappedFile map, MemoryMappedViewAccessor view, EventWaitHandle waitEvent)
    {
        _map = map;
        _view = view;
        _event = waitEvent;
        _view.SafeMemoryMappedViewHandle.AcquirePointer(ref _pointer);
        _pointer += _view.PointerOffset;
    }

    /// <summary>Opent het lock van een draaiend LMU, of null als dat er (nog) niet is.</summary>
    /// <remarks>Only on Windows: under Proton the lock's event lives in the game's Wine prefix, and the bridge to /dev/shm
    /// (see <see cref="SharedMemoryMap"/>) carries memory, not events. The reader then reads without the lock.</remarks>
    public static LmuSharedMemoryLock? TryOpen()
    {
        if (!OperatingSystem.IsWindows()) return null;
        MemoryMappedFile? map = null;
        MemoryMappedViewAccessor? view = null;
        EventWaitHandle? waitEvent = null;
        try
        {
            map = MemoryMappedFile.OpenExisting(LockMapName, MemoryMappedFileRights.ReadWrite);
            view = map.CreateViewAccessor(0, 8, MemoryMappedFileAccess.ReadWrite);
            waitEvent = EventWaitHandle.OpenExisting(LockEventName);
            return new LmuSharedMemoryLock(map, view, waitEvent);
        }
        catch (Exception ex) when (ex is FileNotFoundException or WaitHandleCannotBeOpenedException
                                       or UnauthorizedAccessException or IOException)
        {
            waitEvent?.Dispose();
            view?.Dispose();
            map?.Dispose();
            return null;
        }
    }

    // struct LockData { LONG waiters; LONG busy; }
    private ref int Waiters => ref Unsafe.AsRef<int>(_pointer);
    private ref int Busy => ref Unsafe.AsRef<int>(_pointer + 4);

    public bool TryEnter(int timeoutMs)
    {
        for (var spin = 0; spin < MaxSpins; spin++)
        {
            if (Interlocked.CompareExchange(ref Busy, 1, 0) == 0)
                return true;
            Thread.SpinWait(1);
        }

        Interlocked.Increment(ref Waiters);
        try
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (true)
            {
                if (Interlocked.CompareExchange(ref Busy, 1, 0) == 0)
                    return true;
                var remaining = deadline - Environment.TickCount64;
                if (remaining <= 0)
                    return false;
                _event.WaitOne((int)remaining);
            }
        }
        finally
        {
            Interlocked.Decrement(ref Waiters);
        }
    }

    public void Exit()
    {
        Interlocked.Exchange(ref Busy, 0);
        if (Volatile.Read(ref Waiters) > 0)
            _event.Set();
    }

    public void Dispose()
    {
        if (_pointer != null)
        {
            _view.SafeMemoryMappedViewHandle.ReleasePointer();
            _pointer = null;
        }
        _event.Dispose();
        _view.Dispose();
        _map.Dispose();
    }
}
