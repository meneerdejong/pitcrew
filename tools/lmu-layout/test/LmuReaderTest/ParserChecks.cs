using System.Runtime.InteropServices;
using System.Text;
using PitCrewSharp.Core.SharedMemory.Lmu;
using L = PitCrewSharp.Core.SharedMemory.Lmu.LmuLayout;

internal static class ParserChecks
{
    public static int Run()
    {
        int failures = 0;
        void Check(bool ok, string name) { Console.WriteLine((ok ? "OK   " : "FAIL ") + name); if (!ok) failures++; }
        void Reject(byte[] frame, string name)
        {
            try { new LmuFrameParser().Parse(frame); Check(false, name); }
            catch (InvalidDataException) { Check(true, name); }
        }
        var parser = new LmuFrameParser();
        var bytes = Frame();
        var data = parser.Parse(bytes);
        var limits = data.TrackLimits!;
        Check(limits is { LapValid: false, LimitSteps: 17, StepsPerPenalty: 40, StepsPerPoint: 10,
            PathLateralM: -2.5, TrackEdgeM: -6.75, NumPenalties: 3 }, "LMU nullable raw path/edge/penalty/steps from matching player");
        Check(limits.SourceTimeSeconds == 100 && limits.SourceSequence == null && limits.Wheels.Length == 4,
            "LMU source clock retained without invented native sequence");
        Check(limits.Wheels[3] is { SurfaceType: 4, SurfaceName: "GRVL", RadiusM: 0.34, SurfaceValid: null,
            ContactPoint: null, Position: null, WidthM: null, InContact: null }, "LMU wheel material distinct from unknown legality/contact geometry");
        Check(limits.Wheels[0].Channels["mLateralForce"] == 12.75 && limits.Channels["TelemInfoV01.mRegen"] == 23.5,
            "LMU native double/float widths");
        int si=L.Root.Scoring, tb=L.Root.Telemetry, t=tb+L.TelemetryBlock.TelemInfo+2*L.Telem.Size;
        int v=si+L.ScoringBlock.VehicleScoring+L.Vehicle.Size;
        var invalid = Frame(); Set(invalid,si+L.ScoringInfo.NumVehicles,105); Reject(invalid,"LMU rejects excessive scoring count");
        invalid=Frame(); Set(invalid,si+L.ScoringInfo.NumVehicles,-1); Reject(invalid,"LMU rejects negative scoring count");
        invalid=Frame(); invalid[tb+L.TelemetryBlock.ActiveVehicles]=255; Reject(invalid,"LMU rejects excessive telemetry count");
        invalid=Frame(); invalid[tb+L.TelemetryBlock.PlayerVehicleIdx]=255; Reject(invalid,"LMU rejects active invalid player array index");
        Reject(new byte[L.MapSize-1],"LMU rejects short map before offset reads");
        invalid=Frame(); Set(invalid,v+L.Vehicle.ID,99); Reject(invalid,"LMU rejects scoring/telemetry player mismatch");
        invalid=Frame(); invalid[si+L.ScoringBlock.VehicleScoring+L.Vehicle.IsPlayer]=1;
        Reject(invalid,"LMU rejects ambiguous multiple scoring players");
        bytes=Frame(); bytes[v+L.Vehicle.IsPlayer]=0;
        Check(parser.Parse(bytes).TrackLimits?.NumPenalties==3,"LMU can match native ID without mIsPlayer fallback mix");
        bytes=Frame(); bytes[tb+L.TelemetryBlock.PlayerVehicleIdx]=103; bytes[tb+L.TelemetryBlock.ActiveVehicles]=1;
        int last=tb+L.TelemetryBlock.TelemInfo+103*L.Telem.Size;
        Set(bytes,last+L.Telem.ID,42); Set(bytes,last+L.Telem.ElapsedTime,100d);
        Set(bytes,last+L.Telem.Wheel+3*L.Wheel.Size+L.Wheel.OptimalTemp,81.5f);
        Check(parser.Parse(bytes).TrackLimits?.Wheels[3].Channels["mOptimalTemp"]==81.5,
            "LMU final array slot/final wheel uses native float width within verified map bounds");
        bytes=Frame(); bytes[tb+L.TelemetryBlock.PlayerHasVehicle]=0; bytes[tb+L.TelemetryBlock.PlayerVehicleIdx]=255;
        limits=parser.Parse(bytes).TrackLimits!;
        Check(limits.LapValid==null && limits.LimitSteps==null && limits.Wheels.Length==0 && limits.PathLateralM==-2.5,
            "LMU inactive sentinel index does not read stale telemetry; scoring edge retained");
        bytes=Frame(); Set(bytes,v+L.Vehicle.PathLateral,double.NaN); Set(bytes,v+L.Vehicle.TrackEdge,double.PositiveInfinity);
        Set(bytes,t+L.Telem.Regen,float.NaN); Set(bytes,t+L.Telem.Wheel+L.Wheel.LateralForce,double.NegativeInfinity);
        bytes[si+L.ScoringInfo.TrackLimitsStepsPerPenalty]=0; bytes[si+L.ScoringInfo.TrackLimitsStepsPerPoint]=0;
        bytes[t+L.Telem.Wheel+L.Wheel.StaticUndeflectedRadius]=0;
        limits=parser.Parse(bytes).TrackLimits!;
        Check(limits.PathLateralM==null && limits.TrackEdgeM==null && limits.StepsPerPenalty==null && limits.StepsPerPoint==null,
            "LMU nonfinite edges and zero undefined scales stay unknown");
        Check(!limits.Channels.ContainsKey("TelemInfoV01.mRegen") && !limits.Wheels[0].Channels.ContainsKey("mLateralForce")
            && limits.Wheels[0].RadiusM==null,"LMU nonfinite channels omitted, zero unknown radius not fabricated");
        Check(parser.Parse(Frame()).TrackLimits?.PathLateralM==-2.5,"LMU parser accepts valid frame after malformed input tests");

        // 6 November 2026: the field comes at 5 Hz, the player every frame; a car must be where it is now, not where it was
        var field=Frame(); int car=si+L.ScoringBlock.VehicleScoring;
        Set(field,car+L.Vehicle.Pos,10d); Set(field,car+L.Vehicle.LocalVel,50d);
        for(int r=0;r<3;r++) Set(field,car+L.Vehicle.Ori+(r*3+r)*8,1d);   // the identity: local is world
        Set(field,t+L.Telem.ElapsedTime,100.2d);
        var carried=parser.Parse(field).Participants.First(p=>p.VehicleId=="LMU:7").WorldPosition;
        Check(Math.Abs(carried[0]-20f)<0.01f,"LMU carries a scored car forward to the player's moment");
        Set(field,t+L.Telem.ElapsedTime,102d);
        Check(parser.Parse(field).Participants.First(p=>p.VehicleId=="LMU:7").WorldPosition[0]==10f,"LMU does not carry a stale scoring block far");
        Set(field,t+L.Telem.ElapsedTime,100.2d);
        int slot=tb+L.TelemetryBlock.TelemInfo; Set(field,slot+L.Telem.ID,7); Set(field,slot+L.Telem.ElapsedTime,100.19d); Set(field,slot+L.Telem.Pos,123d);
        Check(parser.Parse(field).Participants.First(p=>p.VehicleId=="LMU:7").WorldPosition[0]==123f,"LMU prefers a car's fresh telemetry slot");
        Set(field,slot+L.Telem.ElapsedTime,90d);
        Check(Math.Abs(parser.Parse(field).Participants.First(p=>p.VehicleId=="LMU:7").WorldPosition[0]-20f)<0.01f,"LMU ignores an old telemetry slot");
        return failures;
    }
    private static byte[] Frame()
    {
        var b=new byte[L.MapSize]; int si=L.Root.Scoring,tb=L.Root.Telemetry;
        Set(b,si+L.ScoringInfo.TrackName,"Test track"); Set(b,si+L.ScoringInfo.NumVehicles,2);
        Set(b,si+L.ScoringInfo.CurrentET,100d); Set(b,si+L.ScoringInfo.Session,1);
        b[si+L.ScoringInfo.TrackLimitsStepsPerPenalty]=40; b[si+L.ScoringInfo.TrackLimitsStepsPerPoint]=10;
        int v=si+L.ScoringBlock.VehicleScoring; Set(b,v+L.Vehicle.ID,7); v+=L.Vehicle.Size;
        Set(b,v+L.Vehicle.ID,42); b[v+L.Vehicle.IsPlayer]=1; Set(b,v+L.Vehicle.PathLateral,-2.5);
        Set(b,v+L.Vehicle.TrackEdge,-6.75); Set(b,v+L.Vehicle.NumPenalties,(short)3);
        b[tb+L.TelemetryBlock.ActiveVehicles]=3; b[tb+L.TelemetryBlock.PlayerHasVehicle]=1; b[tb+L.TelemetryBlock.PlayerVehicleIdx]=2;
        int t=tb+L.TelemetryBlock.TelemInfo+2*L.Telem.Size; Set(b,t+L.Telem.ID,42); Set(b,t+L.Telem.ElapsedTime,100d);
        b[t+L.Telem.LapInvalidated]=1; b[t+L.Telem.TrackLimitsSteps]=17; Set(b,t+L.Telem.Regen,23.5f);
        for(int w=0;w<4;w++) { int o=t+L.Telem.Wheel+w*L.Wheel.Size;
            b[o+L.Wheel.SurfaceType]=4; b[o+L.Wheel.StaticUndeflectedRadius]=34;
            Set(b,o+L.Wheel.TerrainName,"GRVL"); Set(b,o+L.Wheel.LateralForce,12.75); }
        return b;
    }
    private static void Set<T>(byte[] bytes,int offset,T value) where T:struct => MemoryMarshal.Write(bytes.AsSpan(offset),in value);
    private static void Set(byte[] bytes,int offset,string value) => Encoding.ASCII.GetBytes(value).CopyTo(bytes,offset);
}
