using System.Runtime.InteropServices;

namespace FfbProof;

/// <summary>
/// vJoy 2.2.2.0 (BrunnerInnovation, signed for Windows 10 and 11). The structs follow SDK/inc/vjoyinterface.h of exactly that
/// version: they differ between vJoy versions, and a wrong layout would read as a wrong force. So the modes that use the
/// game's force refuse any other version (<see cref="ExpectedVersion"/>), and the self test checks the sizes.
/// </summary>
public static unsafe class VJoy
{
    public const int ExpectedVersion = 0x0222;   // GetvJoyVersion: VER_X_, VER_H_, VER_M_ (2.2.2)
    public const uint AxisX = 0x30;
    public const int StatusOwn = 0, StatusFree = 1, StatusBusy = 2, StatusMissing = 3;
    private const string Dll = "vJoyInterface.dll";

    [StructLayout(LayoutKind.Sequential)] public struct FfbConstant { public byte Block; public int Magnitude; }
    [StructLayout(LayoutKind.Sequential)] public struct FfbRamp { public byte Block; public int Start, End; }
    [StructLayout(LayoutKind.Sequential)]
    public struct FfbReport
    {
        public byte Block; public uint EffectType; public ushort Duration, TriggerRepeat, SamplePeriod, StartDelay;
        public byte Gain, TriggerButton, AxesEnabledDirection; public int Polar; public ushort Direction, DirY;
    }
    [StructLayout(LayoutKind.Sequential)] public struct FfbOp { public byte Block; public uint Op; public byte LoopCount; }
    [StructLayout(LayoutKind.Sequential)] public struct FfbPeriod { public byte Block; public uint Magnitude; public int Offset; public uint Phase, Period; }
    [StructLayout(LayoutKind.Sequential)]
    public struct FfbCondition
    {
        public byte Block; public int IsY; public int CentrePointOffset, PositiveCoefficient, NegativeCoefficient;
        public uint PositiveSaturation, NegativeSaturation; public int DeadBand;
    }
    [StructLayout(LayoutKind.Sequential)] public struct FfbEnvelope { public byte Block; public uint AttackLevel, FadeLevel, AttackTime, FadeTime; }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)] public delegate void FfbCallback(IntPtr packet, IntPtr userData);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern short GetvJoyVersion();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int vJoyEnabled();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int DriverMatch(ushort* dll, ushort* driver);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int GetVJDStatus(uint id);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int GetVJDAxisExist(uint id, uint axis);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int GetVJDAxisMax(uint id, uint axis, int* max);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int GetVJDButtonNumber(uint id);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int IsDeviceFfb(uint id);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int AcquireVJD(uint id);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void RelinquishVJD(uint id);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int ResetVJD(uint id);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int SetAxis(int value, uint id, uint axis);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int SetBtn(int value, uint id, byte button);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void FfbRegisterGenCB(FfbCallback callback, IntPtr userData);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern uint Ffb_h_Type(IntPtr packet, int* type);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern uint Ffb_h_EffectBlockIndex(IntPtr packet, uint* index);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern uint Ffb_h_Eff_Report(IntPtr packet, FfbReport* report);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern uint Ffb_h_Eff_Constant(IntPtr packet, FfbConstant* constant);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern uint Ffb_h_Eff_Ramp(IntPtr packet, FfbRamp* ramp);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern uint Ffb_h_Eff_Period(IntPtr packet, FfbPeriod* period);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern uint Ffb_h_Eff_Cond(IntPtr packet, FfbCondition* condition);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern uint Ffb_h_EffOp(IntPtr packet, FfbOp* op);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern uint Ffb_h_DevCtrl(IntPtr packet, uint* control);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern uint Ffb_h_DevGain(IntPtr packet, byte* gain);

    private static readonly string[] Folders = { @"C:\Program Files\vJoy\x64", @"C:\Program Files\vJoy" };

    public static bool Installed => Folders.Any(f => File.Exists(Path.Combine(f, Dll)));

    /// <summary>Only vJoy's own installation folder: this library talks to a driver, so it is not taken from anywhere else.</summary>
    public static void UseInstalledLibrary()
    {
        NativeLibrary.SetDllImportResolver(typeof(VJoy).Assembly, (name, assembly, path) =>
        {
            if (name != Dll) return IntPtr.Zero;
            foreach (var folder in Folders)
                if (NativeLibrary.TryLoad(Path.Combine(folder, Dll), out var handle)) return handle;
            throw new DllNotFoundException(@"vJoy is not installed in C:\Program Files\vJoy");
        });
    }
}

/// <summary>Reads what the game sends to the virtual wheel into the mixer. The packet types are FFBPType of the SDK.</summary>
public sealed unsafe class VJoyFfbReader
{
    private const int PtEffect = 0x01, PtEnvelope = 0x02, PtCondition = 0x03, PtPeriodic = 0x04, PtConstant = 0x05, PtRamp = 0x06,
                      PtEffectOp = 0x0A, PtBlockFree = 0x0B, PtControl = 0x0C, PtGain = 0x0D, PtNewEffect = 0x11;
    private const double Scale = 10000;

    private readonly EffectMixer _mixer;
    private readonly Func<double> _clock;
    private readonly VJoy.FfbCallback _callback;   // kept here: the driver's thread holds it, the garbage collector does not know

    public VJoyFfbReader(EffectMixer mixer, Func<double> clock)
    {
        _mixer = mixer;
        _clock = clock;
        _callback = OnPacket;
    }

    public long Errors { get; private set; }

    public void Start() => VJoy.FfbRegisterGenCB(_callback, IntPtr.Zero);

    private void OnPacket(IntPtr p, IntPtr user)
    {
        try { Read(p, _clock()); }
        catch (Exception) { Errors++; }   // never throw into the driver's thread
    }

    private void Read(IntPtr p, double now)
    {
        int type;
        if (VJoy.Ffb_h_Type(p, &type) != 0) { Errors++; return; }
        uint index = 0;
        VJoy.Ffb_h_EffectBlockIndex(p, &index);
        int block = (int)index;
        switch (type)
        {
            case PtEffect:
                VJoy.FfbReport r;
                if (VJoy.Ffb_h_Eff_Report(p, &r) != 0) break;
                _mixer.SetReport(block, (EffectKind)r.EffectType, r.Duration, r.Gain / 255.0, DirectionX(r));
                // Each distinct direction once in the log: this is how a game's convention is read from a real run.
                _mixer.Packet(now, $"report:{(EffectKind)r.EffectType}:polar={r.Polar}:dir=0x{r.Direction:X4}:axes=0x{r.AxesEnabledDirection:X2}");
                return;
            case PtConstant:
                VJoy.FfbConstant c;
                if (VJoy.Ffb_h_Eff_Constant(p, &c) != 0) break;
                _mixer.SetConstant(block, Signed(c.Magnitude));
                _mixer.Packet(now, "constant");
                return;
            case PtRamp:
                VJoy.FfbRamp a;
                if (VJoy.Ffb_h_Eff_Ramp(p, &a) != 0) break;
                _mixer.SetRamp(block, Signed(a.Start), Signed(a.End));
                _mixer.Packet(now, "ramp");
                return;
            case PtPeriodic:
                VJoy.FfbPeriod e;
                if (VJoy.Ffb_h_Eff_Period(p, &e) != 0) break;
                _mixer.SetPeriodic(block, Signed((int)e.Magnitude), Signed(e.Offset), e.Phase / 36000.0, e.Period / 1000.0);
                _mixer.Packet(now, "periodic");
                return;
            case PtCondition:
                VJoy.FfbCondition k;
                if (VJoy.Ffb_h_Eff_Cond(p, &k) != 0) break;
                if (k.IsY != 0) { _mixer.Packet(now, "condition:y"); return; }   // a wheel has one axis
                _mixer.SetCondition(block, Signed(k.CentrePointOffset), Signed(k.PositiveCoefficient), Signed(k.NegativeCoefficient),
                    k.PositiveSaturation / Scale, k.NegativeSaturation / Scale, k.DeadBand / Scale);
                _mixer.Packet(now, "condition");
                return;
            case PtEnvelope:
                _mixer.NotMixed("Envelope");
                _mixer.Packet(now, "envelope");
                return;
            case PtEffectOp:
                VJoy.FfbOp o;
                if (VJoy.Ffb_h_EffOp(p, &o) != 0) break;
                if (o.Op == 3) _mixer.StopEffect(block); else _mixer.Start(block, now, solo: o.Op == 2);
                _mixer.Packet(now, o.Op == 3 ? "stop" : "start");
                return;
            case PtBlockFree:
                _mixer.Free(block);
                _mixer.Packet(now, "free");
                return;
            case PtControl:
                uint control;
                if (VJoy.Ffb_h_DevCtrl(p, &control) != 0) break;
                switch (control)
                {
                    case 1: _mixer.Actuators(true); break;
                    case 2: _mixer.Actuators(false); break;
                    case 3: _mixer.StopAll(); break;
                    case 4: _mixer.Reset(); break;
                    case 5: _mixer.Pause(true); break;
                    case 6: _mixer.Pause(false); break;
                }
                _mixer.Packet(now, "control:" + control);
                return;
            case PtGain:
                byte gain;
                if (VJoy.Ffb_h_DevGain(p, &gain) != 0) break;
                _mixer.SetDeviceGain(gain / 255.0);
                _mixer.Packet(now, "gain");
                return;
            case PtNewEffect:
                _mixer.Packet(now, "new");
                return;
            default:
                _mixer.Packet(now, "type:0x" + type.ToString("X2"));
                return;
        }
        Errors++;
    }

    /// <summary>A signed force, -1..1. The library hands the driver's 16-bit value over without its sign: -2000 arrives as 63536,
    /// which would be a full force the wrong way. Both spellings of a value in -10000..10000 survive this.</summary>
    public static double Signed(int value) => unchecked((short)value) / Scale;

    /// <summary>The share of the force along the wheel's axis. Polar: 0..0x7FFF is 0..360 degrees with 0 at north, so X is the
    /// sine. Otherwise the sign of X; a one-axis effect may leave its direction empty, and then all of it is on that axis.</summary>
    public static double DirectionX(in VJoy.FfbReport r)
    {
        if (r.Polar != 0) return Math.Sin(2 * Math.PI * r.Direction / 0x8000);
        short x = unchecked((short)r.Direction);
        return x < 0 ? -1 : 1;
    }
}
