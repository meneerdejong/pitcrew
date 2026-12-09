using System.Runtime.InteropServices;
using PitCrewSharp.Core.SharedMemory;
int failures=0;
void Check(bool ok,string name) { Console.WriteLine((ok?"OK   ":"FAIL ")+name); if(!ok) failures++; }
void Set<T>(byte[] b,int o,T value) where T:struct => MemoryMarshal.Write(b.AsSpan(o),in value);
var rbr=new byte[RbrUdpReader.PacketSize]; Set(rbr,0,uint.MaxValue); Set(rbr,4,41); Set(rbr,12,15.25f); Set(rbr,16,123.5f); Set(rbr,56,6);
Set(rbr,48,17.5f); Set(rbr,52,28.75f); Set(rbr,100,-.25f); Set(rbr,148,370.5f);
for(int w=0;w<4;w++) { int s=152+w*128;
    Set(rbr,s, .01f+w); Set(rbr,s+4,100.5f+w); Set(rbr,s+20,-1); Set(rbr,s+24,.2f+w);
    Set(rbr,s+28,-.5f-w); Set(rbr,s+32,400f+w); Set(rbr,s+52,350f+w); Set(rbr,s+56,360f+w);
    Set(rbr,s+60,uint.MaxValue-(uint)w);
    for(int seg=0;seg<8;seg++){ Set(rbr,s+64+seg*8,300f+10*w+seg);Set(rbr,s+68+seg*8,.01f*(10*w+seg)); }
}
var mapped=RbrUdpReader.Map(rbr,new()); var limits=mapped.TrackLimits!;
Check(limits.SourceSequence==uint.MaxValue && limits.SourceTimeSeconds==15.25 && limits.TrackId=="41" && limits.CarId=="6","RBR native uint sequence, clock and numeric IDs");
Check(limits.Channels["stage_.driveLineLocation_"]==123.5 && limits.Channels["control_.footbrakePressure_"]==17.5
    && limits.Channels["car_.velocities_.roll_"]==-.25,"RBR additional native stage, control and angular channels");
Check(limits.Wheels.Length==4 && limits.Wheels[3].Channels["wheel_.tire_.segment8_.temperature_"]==337
    && limits.Wheels[2].Channels["wheel_.tire_.carcassTemperature_"]==352,"RBR fourth suspension / final segment bounds and wheel order");
Check(limits.Wheels[0].Channels["helperSpringIsActive_"]==-1 && limits.Wheels[0].Channels["wheel_.tire_.currentSegment_"]==uint.MaxValue,
    "RBR integer/unsigned fields keep native values rather than float reinterpretation");
Check(limits.LapValid==null && limits.PathLateralM==null && limits.PenaltyType==null && limits.Wheels.All(w=>w.ContactPoint==null && w.SurfaceValid==null && w.RadiusM==null),
    "RBR absent legality and wheel geometry remain unknown");
Set(rbr,16,float.NaN);Set(rbr,152+4,float.PositiveInfinity);Set(rbr,152+64+7*8,float.NegativeInfinity);
limits=RbrUdpReader.Map(rbr,new()).TrackLimits!;
Check(!limits.Channels.ContainsKey("stage_.driveLineLocation_") && !limits.Wheels[0].Channels.ContainsKey("rollbarForce_")
    && !limits.Wheels[0].Channels.ContainsKey("wheel_.tire_.segment8_.temperature_"),"RBR nonfinite raw values omitted, not converted to zero observations");
var dr2=new byte[DirtRally2UdpReader.PacketSize];for(int i=0;i<66;i++)Set(dr2,i*4,i+.5f);
limits=DirtRally2UdpReader.Map(dr2,123).TrackLimits!;
Check(limits.SourceSequence==null && limits.SourceTimeSeconds==.5 && limits.CarId=="" && limits.TrackId=="","DR2 runtime retained; no invented native sequence or identity");
Check(limits.Channels.Count==66 && limits.Channels["extradata3.float[64]"]==64.5,"DR2 finite native float slots preserved with indexed protocol labels");
Check(limits.Wheels[0].Channels["extradata3.suspension_position"]==19.5 && limits.Wheels[2].Channels["extradata3.wheel_speed"]==25.5,
    "DR2 raw RL/RR/FL/FR channels reordered to FL/FR/RL/RR");
Check(limits.LapValid==null && limits.AllowedTyresOut==null && limits.PenaltyType==null && limits.Wheels.All(w=>w.SurfaceType==null && w.SurfaceValid==null && w.RadiusM==null),
    "DR2 unsupported legality and measured radius remain unknown despite legacy approximations");
Set(dr2,0,float.NaN);Set(dr2,19*4,float.PositiveInfinity);limits=DirtRally2UdpReader.Map(dr2,124).TrackLimits!;
Check(limits.SourceTimeSeconds==null && !limits.Channels.ContainsKey("extradata3.float[0]") && !limits.Wheels[0].Channels.ContainsKey("extradata3.suspension_position"),
    "DR2 nonfinite clock/slot/wheel values remain unavailable");
try{RbrUdpReader.Map(new byte[663],new());Check(false,"RBR short packet rejected");}catch(ArgumentException){Check(true,"RBR short packet rejected");}
try{DirtRally2UdpReader.Map(new byte[263],1);Check(false,"DR2 short packet rejected");}catch(ArgumentException){Check(true,"DR2 short packet rejected");}
Check(mapped.Replay is { Active: null, PositionSeconds: 15.25, VehicleTelemetryAvailable: true,
    InputsAvailable: true, WheelTelemetryAvailable: false, FieldAvailable: false, FocusId: "rbr-car:6", TimelineId: "rbr-stage:41" },
    "RBR exposes same-packet car/stage observations without inventing replay mode or wheel rotation");
Set(rbr,12,float.NaN); Set(rbr,28,float.NaN); Set(rbr,64,float.PositiveInfinity);
var rbrUnknown=RbrUdpReader.Map(rbr,new());
Check(rbrUnknown.Replay is {Active:null,PositionSeconds:null,InputsAvailable:false,VehicleTelemetryAvailable:false},
    "RBR unavailable stage clock, controls and position retain their individual availability");
var physics=new byte[AcrSharedMemoryReader.PhysicsBytes]; var graphics=new byte[AcrSharedMemoryReader.GraphicsBytes]; var statics=new byte[AcrSharedMemoryReader.StaticBytes];
Set(physics,588,7000); Set(physics,28,90f); Set(statics,520,6500f);
void ACRClock(string text) { graphics.AsSpan(12,30).Clear(); System.Text.Encoding.Unicode.GetBytes(text).CopyTo(graphics,12); }
ACRClock("00:15.250");
var acr=AcrSharedMemoryReader.Map(physics,graphics,statics,new())!;
Check(acr.Replay is {Active:null,PositionSeconds:15.25,VehicleTelemetryAvailable:false,InputsAvailable:false,WheelTelemetryAvailable:false,FieldAvailable:false},
    "ACR's measured empty status remains unknown; graphics clock cannot prove matching replay physics");
Set(graphics,4,1); acr=AcrSharedMemoryReader.Map(physics,graphics,statics,new())!;
Check(acr.GameState==GameState.IngameReplay && acr.Replay?.Active==true,"explicit native ACR replay status reaches game state when supplied");
Set(graphics,4,2); acr=AcrSharedMemoryReader.Map(physics,graphics,statics,new())!;
Check(acr.GameState==GameState.IngamePlaying && acr.Replay?.Active==false,"explicit native ACR live status is distinct from unknown zero");
Set(graphics,4,3); acr=AcrSharedMemoryReader.Map(physics,graphics,statics,new())!;
Check(acr.GameState==GameState.IngamePaused && acr.Replay?.Active==null,"native ACR pause preserves unknown replay identity");
for (int w = 0; w < 4; w++) { Set(physics, 656 + w * 4, 4f + w); Set(physics, 72 + w * 4, 3000f + w); Set(physics, 168 + w * 4, -0.03f); Set(physics, 592 + w * 4, 15f + w); }
acr=AcrSharedMemoryReader.Map(physics,graphics,statics,new())!;
Check(acr.TyreSlipAngle is [4, 5, 6, 7] && acr.TyreLoad is [3000, 3001, 3002, 3003] && acr.TyreAligningTorque is [15, 16, 17, 18]
    && acr.TyreCamber is { } acrCamber && MathF.Abs(acrCamber[0] - (-0.03f * 180f / MathF.PI)) < 1e-3f,
    "ACR grip per wheel and aligning torque at the ACC offsets (656, 72, 168, 592)");
ACRClock("garbage"); acr=AcrSharedMemoryReader.Map(physics,graphics,statics,new())!;
Check(acr.Replay?.PositionSeconds==null,"invalid ACR clock is unavailable instead of a fabricated replay start");
Console.WriteLine($"Rally reader checks: {failures} failures");return failures==0?0:1;
