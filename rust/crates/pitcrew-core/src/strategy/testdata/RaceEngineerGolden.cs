// Writes what the C# RaceEngineer (PitCrew.Core) says and logs for scripted sessions: race_engineer_golden.txt here.
// The file is a tape: every line that starts with "> " is a command (a setting, a change to the sample, a number of
// ticks to run), every other line is what Carlo gave out because of the command above it. The Rust test
// (race_engineer/tests.rs) plays the same commands through the Rust RaceEngineer and compares line for line, so the
// scenarios live only here. Not part of any build; to run it again, put it in a console project that references
// PitCrew.Core:
//
//   <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework>
//     <ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
//     <ItemGroup><Compile Include="<repo>/rust/crates/pitcrew-core/src/strategy/testdata/RaceEngineerGolden.cs" />
//     <ProjectReference Include="<repo>/PitCrew.Core/PitCrew.Core.csproj" /></ItemGroup></Project>
//
//   dotnet run -- <repo>
//
// The tape player (class Tape) is the part the Rust test mirrors: a tick is a quarter of a second; per tick the
// rates are added to the sample (lap distance, fuel, clock, rain, tyre wear), the car and the field wrap at the line,
// and the sample goes to RaceEngineer.Update.
using System.Globalization;
using System.Text;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Setup;
using PitCrewSharp.Core.Strategy;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
var repo = args.Length > 0 ? args[0] : Directory.GetCurrentDirectory();
var data = Path.Combine(repo, "rust", "crates", "pitcrew-core", "src", "strategy", "testdata");
var o = new StringBuilder();
var t = new Tape(o);
void C(string command) => t.Command(command);
string F(float v) => v.ToString("R", CultureInfo.InvariantCulture);

// ───────────────────────────────────────────── a lap of driving ─────────────────────────────────────────────

// One lap is 320 ticks (80 s) on a 3000 m track: 9.375 m a tick.
const string Car0 = "len=3000 gears=6 maxrpm=8000 bias=0.56 wf=3 wr=7 tracktemp=28.5";
const string Drive = "rate d=9.375 f=-0.0078125 tw=0.0000095367431640625";
string Rps(float v) { string r = F(v * 0.35f); return $"rps={r},{r},{r},{r}"; }

// A car in order: even tyres, cool brakes, nothing touching the ground.
void CleanLap(float cornerLat = 13f, float topRpm = 7000f, string frontRide = "4.5")
{
    C("phases clear");
    C($"phase 90 v=60 thr=1 brk=0 steer=0 yaw=0 lat=0.5 lon=-1 gear=6 rpm={F(topRpm)} rh=4.5,4.5,6.5,6.5 {Rps(60)}");
    C($"phase 30 rh={frontRide},{frontRide},6.5,6.5");
    C($"phase 30 v=45 thr=0 brk=0.9 lat=0.3 lon=15 gear=4 rpm=6000 rh=4.5,4.5,6.5,6.5 {Rps(45)}");
    C($"phase 70 v=33 thr=0.3 brk=0 steer=0.25 yaw=0.45 lat={F(cornerLat)} lon=0.2 gear=3 rpm=5500 {Rps(33)}");
    C($"phase 40 v=38 thr=0.8 steer=0.15 yaw=0.3 lat=8.5 lon=-3 gear=3 rpm=6500 {Rps(38)}");
    C($"phase 60 v=52 thr=0.5 steer=0 yaw=0 lat=0.2 lon=0 gear=5 rpm=6000 {Rps(52)}");
    C("set tt=86,86,86,86 ttc=86.5,86.5,86.5,86.5 ttl=83,89,83,89 ttr=89,83,89,83 bt=380,380,300,300 water=92");
}

// A car with trouble: the front left locks, the rear steps out on the exit, the front hits the ground on the straight,
// the engine runs hot, the fronts are much hotter inside than outside.
void TroubledLap(float cornerLat = 13f, float brakeLon = 15f)
{
    C("phases clear");
    C($"phase 90 v=60 thr=1 brk=0 steer=0 yaw=0 lat=0.5 lon=-1 gear=6 rpm=7950 rh=4.5,4.5,6.5,6.5 {Rps(60)}");
    C("phase 30 rh=0.1,4.5,6.5,0.2");
    C($"phase 30 v=45 thr=0 brk=0.9 lat=0.3 lon={F(brakeLon)} gear=4 rpm=6000 rh=4.5,4.5,6.5,6.5 rps={F(45 * 0.35f * 0.5f)},{F(45 * 0.35f)},{F(45 * 0.35f)},{F(45 * 0.35f)}");
    C($"phase 50 v=33 thr=0.3 brk=0 steer=0.25 yaw=0.45 lat={F(cornerLat)} lon=0.2 gear=3 rpm=5500 {Rps(33)}");
    C("phase 20 steer=-0.2");
    C($"phase 25 v=38 thr=0.8 steer=0.15 yaw=0.3 lat=8.5 lon=-3 gear=3 rpm=6500 rps={F(38 * 0.35f)},{F(38 * 0.35f)},{F(38 * 0.35f * 1.3f)},{F(38 * 0.35f)}");
    C("phase 15 steer=-0.1");
    C($"phase 60 v=52 thr=0.5 steer=0 yaw=0 lat=0.2 lon=0 gear=5 rpm=6000 {Rps(52)}");
    C("set tt=96,96,84,84 ttc=96.5,96.5,91,91 ttl=88,104,83.75,84.25 ttr=104,88,84.25,83.75 bt=560,560,520,520 water=112");
}

// Into the box, a stop of `ticks`, and out again; `inBox` is what changes while the car stands (fuel, tyres). `lane`
// is the metres a tick in the pit lane.
void Stop(string inBox, int ticks = 40, string phase = "InBox", string extra = "", string lane = "2.5")
{
    C($"set pit=Entering v=15 thr=0.2 brk=0 steer=0 yaw=0 lat=0 lon=0 {Rps(15)} {extra}".TrimEnd());
    C($"rate d={lane} f=0 tw=0");
    C("run 20");
    C($"set pit={phase} v=0 rps=0,0,0,0");
    C("rate d=0");
    C("run 8");
    C($"set {inBox}");
    C($"run {ticks}");
    C($"set pit=Exiting v=15 {Rps(15)}");
    C($"rate d={lane}");
    C("run 20");
    C("set pit=None");
}

// The lap of a stop: most of it on the track, then into the pit lane before the line, so the line is crossed in it.
void PitLap(string inBox, int ticks = 40, string extra = "")
{
    C("run 300");
    Stop(inBox, ticks, extra: extra, lane: "10");
}

// ───────────────────────────────────────────── practice ─────────────────────────────────────────────

t.Scenario("practice: setup advice over three stints, the next step a stint later, the tank running dry");
C("new");
C("plan kind=laps laps=20 source=handmatig");
C("start Automobilista 2|Spa-Francorchamps|GT3 car|GT3|Practice");
C($"set session=Practice incar=1 {Car0} cap=100 f=60 tc=4 abs=2 compound=Slick_Medium tw=0.01,0.01,0.012,0.01");
C("rate d=9.375 f=-0.0078125 tw=0.00000762939453125");
TroubledLap();
C("laps 7");
C("show");
C("advised RideHeight Front Up");
C("advised BrakeBias Both Down");
Stop("f=22 tw=0,0,0,0");
C("rate d=9.375 f=-0.0078125 tw=0.00000762939453125");
TroubledLap(14.5f);
C("laps 9");
C("show");
Stop("f=40", phase: "Garage");
C("rate d=9.375 f=-0.0078125 tw=0.00000762939453125");
TroubledLap(11.5f);
C("laps 8");
Stop("f=40");
C("history none");
C("show");

t.Scenario("practice: one thing to change and no plan, a timed plan with the forecast, more grip in the next stint");
C("new");
C("start Le Mans Ultimate|Autodromo Nazionale Monza|Porsche 963|Hypercar|Practice");
C($"set session=Practice incar=1 {Car0} cap=90 f=50 compound=Medium tw=0,0,0,0");
C("rate d=9.375 f=-0.0078125 tw=0.00000762939453125");
CleanLap();
C("laps 5");
C("plan kind=minutes minutes=40 extra=1 formation=1 weather=RainExpected wlap=9 reserve=1.5");
C("laps 2");
Stop("f=50");
C("rate d=9.375 f=-0.0078125 tw=0.00000762939453125");
CleanLap(14.5f);
C("laps 9");
C("show");
Stop("f=50");
C("rate d=9.375 f=-0.0078125 tw=0.00000762939453125");
CleanLap(12f);
C("laps 5");
Stop("f=50");

t.Scenario("practice: nothing to change, dry and wet");
C("new");
C("start Automobilista 2|Interlagos|Mercedes AMG GT3|GT3|Practice");
C($"set session=Practice incar=1 {Car0} cap=100 f=60 tc=4 abs=2 compound=Slick_Hard tw=0,0,0,0");
C("rate d=9.375 f=-0.0078125");
CleanLap(topRpm: 7700f);
C("laps 4");
C("show");
C("laps 9");
C("new");
C("plan kind=laps laps=10 weather=Wet");
C("start Automobilista 2|Interlagos|Kart 125cc|Kart125cc|Practice");
C($"set session=Practice incar=1 {Car0} cap=100 f=60 compound=Wet rain=0.5 tw=0,0,0,0");
C("rate d=9.375 f=-0.0078125");
CleanLap(topRpm: 7700f);
C("set tt=60,60,60,60 ttc=60.25,60.25,60.25,60.25 ttl=59.75,60.25,59.75,60.25 ttr=60.25,59.75,60.25,59.75");
C("laps 4");
Stop("f=60");
C("show");

t.Scenario("practice: the ride height that is not in the car yet");
C("new");
C("car Automobilista 2|Mercedes AMG GT3|GT3;limits=Springs:Front:AtMax");
C("start Automobilista 2|Spa-Francorchamps|Mercedes AMG GT3|GT3|Practice");
C($"set session=Practice incar=1 {Car0} cap=100 f=60 tc=4 abs=2 compound=Slick_Hard tw=0,0,0,0");
C("rate d=9.375 f=-0.0078125");
CleanLap(topRpm: 7700f, frontRide: "0.1");
C("laps 4");
Stop("f=60");
C("rate d=9.375 f=-0.0078125");
C("laps 4");
Stop("f=60");
C("show");
C("new");
C("car Automobilista 2|Mercedes AMG GT3|GT3;limits=Springs:Front:AtMax");
C("start Automobilista 2|Spa-Francorchamps|Mercedes AMG GT3|GT3|Practice");
C($"set session=Practice incar=1 {Car0} cap=100 f=60 tc=4 abs=2 compound=Slick_Hard tw=0,0,0,0");
C("rate d=9.375 f=-0.0078125");
CleanLap(topRpm: 7700f, frontRide: "0.1");
C("laps 4");
Stop("f=60");
C("rate d=9.375 f=-0.0078125");
C("phases clear");
C("phase 90 v=60 thr=1 brk=0 steer=0 yaw=0 lat=0.5 lon=-1 gear=6 rpm=7700 rh=5.5,5.5,6.5,6.5 " + Rps(60));
C("phase 30 rh=0.1,0.1,6.5,6.5");
C($"phase 30 v=45 thr=0 brk=0.9 lat=0.3 lon=15 gear=4 rpm=6000 rh=5.5,5.5,6.5,6.5 {Rps(45)}");
C($"phase 70 v=33 thr=0.3 brk=0 steer=0.25 yaw=0.45 lat=13 lon=0.2 gear=3 rpm=5500 {Rps(33)}");
C($"phase 40 v=38 thr=0.8 steer=0.15 yaw=0.3 lat=8.5 lon=-3 gear=3 rpm=6500 {Rps(38)}");
C($"phase 60 v=52 thr=0.5 steer=0 yaw=0 lat=0.2 lon=0 gear=5 rpm=6000 {Rps(52)}");
C("laps 4");
Stop("f=60");
C("show");

t.Scenario("practice: wet running in the car the driver told him about");
C("new");
C("car Automobilista 2|F-Ultimate Gen2|F-Ultimate_Gen2;compounds=Soft,Wet,Inter;limits=RideHeight:Front:AtMax,BrakeBias:Both:AtMin");
C("plan kind=laps laps=30 refuel=0 wear=2");
C("start Automobilista 2|Interlagos|F-Ultimate Gen2|F-Ultimate_Gen2|Practice");
C($"set session=Practice incar=1 {Car0} cap=110 f=30 compound=Wet rain=0.5 tw=0,0,0,0");
C("rate d=9.375 f=-0.0078125 tw=0.00000762939453125");
TroubledLap();
C("laps 5");
Stop("f=30");
C("rate d=9.375 f=-0.0078125 tw=0.00000762939453125");
C("laps 4");
Stop("f=30");
C("show");

t.Scenario("qualifying: advice waits for the box, the grip of the second run against the first; history gives the fuel for the race");
C("new");
C("plan kind=minutes minutes=25 stops=1 tyrechange=1");
C("history lpl=2.75 fmult=1 avg=82 best=80.5 wear=0.004 tmult=1 source=eerdere_sessies");
C("start Assetto Corsa Competizione|Zandvoort|BMW M4 GT3|GT3|Qualify");
C($"set session=Qualify incar=1 pit=Garage {Car0} cap=120 f=20 compound=- tw=0,0,0,0 v=0");
C("rate clear");
C("run 12");
C("show");
C("set pit=Exiting v=15");
C("rate d=2.5");
C("run 20");
C("set pit=None");
C("rate d=9.375 f=-0.0078125");
TroubledLap();
C("laps 5");
Stop("f=40");
C("show");
C("rate d=9.375 f=-0.0078125");
TroubledLap(14.5f, 12.5f);
C("laps 6");
Stop("f=20");
C("show");

t.Scenario("time trial: the fuel only lasts this lap and the next when Carlo first knows the use, with advice in the call");
C("new");
C("start Assetto Corsa|Imola|Lotus 98T||TimeTrial");
C($"set session=TimeTrial incar=1 {Car0} cap=60 f=27 compound=S tw=0,0,0,0");
C("rate d=9.375 f=-0.0234375");
TroubledLap();
C("run 100");
C("laps 2");
C("show");
C("run 400");

// ───────────────────────────────────────────── race ─────────────────────────────────────────────

t.Scenario("race on laps: the brief in the menus, the car ahead pits, the car behind tries the undercut, the stop, the final push");
C("new");
C("plan kind=laps laps=16");
C("history lpl=2.5 fmult=1 avg=80 best=79.5 wear=0.003 tmult=1 source=-");
C("start RaceRoom Racing Experience|Imola|BMW M4 GT3|GTR 3|Race");
C($"set session=Race started=0 incar=0 {Car0} cap=40 f=40 event=16 compound=Slick_Medium tw=0,0,0,0 pos=3 d=20");
C("rate clear");
C("run 40");
C("set incar=1");
C("run 20");
C("cars Rossi:1:0:60:0:0::9.5;Bianchi:2:0:40:0:0::9.4375;Me:3:0:20:0:1::9.375;Verdi:4:0:10:0:0::9.375;Neri:5:0:0:0:0::9.25");
C("set started=1");
C(Drive);
CleanLap();
C("laps 3");
C("show");
C("mod Bianchi pit=1 step=2");
C("run 40");
C("mod Bianchi pit=0 step=9.4375 pos=5");
C("mod Verdi pos=3");
C("mod Neri pos=4");
C("set pos=2");
C("laps 8");
C("run 180");
C("show");
C("mod Verdi pit=1 step=2");
C("run 60");
C("mod Verdi pit=0 step=9.375 pos=4");
C("mod Neri pos=3");
C("run 40");
PitLap("f=25 tw=0,0,0,0");
C(Drive);
C("laps 2");
C("show");
C("run 400");

t.Scenario("timed race in AMS2: multiclass, a faster leader, a lap longer out for the traffic at the pit exit, the clock running out");
C("new");
C("plan kind=minutes minutes=20");
C("history lpl=3 fmult=1 avg=80 best=80 wear=0 tmult=1 source=-");
C("start Automobilista 2|Spa-Francorchamps|McLaren 720S GT3|GT3|Race");
C($"set session=Race started=0 incar=1 {Car0} cap=30 f=30 str=1200 compound=Slick_Soft tw=0,0,0,0 pos=3 d=2900 skipwrap=1");
C("rate clear");
C("cars Proto:1:0:2990:0:0:LMDh:11;GT3a:2:0:2950:0:0:GT3:9.4375;Me:3:0:2900:0:1:GT3:9.375;GT4a:4:0:2800:0:0:GT4:8.5;GT4b:5:0:2700:0:0:GT4:8.5;GT4c:6:0:2600:0:0:GT4:8.5;GT3b:7:0:2500:0:0:GT3:9.3125");
C("run 44");
C("set started=1");
C("rate d=9.375 f=-0.009375 tw=0.0000095367431640625 str=-0.25");
CleanLap();
C("laps 7");
C("show");
C("run 100");
C("mod GT4a dist=240");
C("mod GT4b dist=184");
C("run 220");
C("show");
C("run 100");
C("mod GT4c dist=224");
C("run 100");
Stop("f=22 tw=0,0,0,0", lane: "10");
C("rate d=9.375 f=-0.009375 tw=0.0000095367431640625 str=-0.25");
C("laps 6");
C("show");
C("laps 3");

t.Scenario("rain in a race: wets next lap, stayed out, heavy rain, drying, slicks let pass twice");
C("new");
C("plan kind=laps laps=30 weather=RainExpected wlap=5");
C("history lpl=2.5 fmult=1 avg=80 best=80 wear=0.002 tmult=1 source=-");
C("start Le Mans Ultimate|Silverstone|Ferrari 499P|Hypercar|Race");
C($"set session=Race started=0 incar=0 {Car0} cap=90 f=85 event=30 compound=Medium tw=0,0,0,0 pos=4");
C("rate clear");
C("run 40");
C("set incar=1 started=1");
C(Drive);
CleanLap();
C("laps 3");
C("rate rain=0.00025");
C("laps 2");
C("show");
C("rate rain=0.0005");
C("laps 2");
C("rate rain=0");
C("set rain=0.3");
C("laps 1");
Stop("compound=Wet tw=0,0,0,0");
C(Drive);
C("laps 2");
C("set rain=0.01");
C("laps 5");
C("laps 6");
C("show");
C("laps 3");
C("set compound=Inter rain=0");
C("laps 1");

t.Scenario("rain in AMS2: light rain is no call, the slicks come back after a drying track");
C("new");
C("car Automobilista 2|Mercedes AMG GT3|GT3;compounds=Soft,Hard,Inter");
C("plan kind=laps laps=24");
C("history lpl=2.5 fmult=1 avg=80 best=80 wear=0 tmult=1 source=-");
C("start AMS2|Kyalami|Mercedes AMG GT3|GT3|Race");
C($"set session=Race started=1 incar=1 {Car0} cap=90 f=70 event=24 compound=Hard tw=0,0,0,0 pos=2");
C("rate d=9.375 f=-0.0078125");
CleanLap();
C("laps 2");
C("set rain=0.2");
C("laps 2");
C("set rain=0.3");
C("laps 1");
C("set rain=0.4 d=2400");
C("run 30");
Stop("compound=Intermediate f=70");
C("rate d=9.375 f=-0.0078125");
C("set rain=0");
C("laps 4");
Stop("compound=Hard");
C("rate d=9.375 f=-0.0078125");
C("laps 2");
C("show");

t.Scenario("a mandatory stop with tyres passed twice, the driver changes the plan, full course yellow");
C("new");
C("plan kind=laps laps=18 stops=1 tyrechange=1");
C("history lpl=2 fmult=1 avg=80 best=80 wear=0.004 tmult=1 source=-");
C("start Assetto Corsa Competizione|Spa|Ferrari 296 GT3|GT3|Race");
C($"set session=Race started=1 incar=1 {Car0} cap=100 f=60 event=18 compound=- tw=0,0,0,0 pos=6 d=2850 skipwrap=1");
C("rate d=9.375 f=-0.00625");
CleanLap();
C("run 30");
C("laps 12");
C("show");
C("plan kind=laps laps=18");
C("laps 1");
C("plan kind=laps laps=18 stops=1");
C("laps 1");
C("set fcy=1 pitsopen=0");
C("run 20");
C("set pitsopen=1");
C("run 60");
C("show");
Stop("f=60");
C("set fcy=0");
C("rate d=9.375 f=-0.00625");
C("laps 3");
C("show");

t.Scenario("a long race on a small tank with a low wear limit: several stops, the undercut covered this lap, a stop under yellow next lap");
C("new");
C("limit 0.05");
C("plan kind=laps laps=30");
C("history lpl=2.5 fmult=1 avg=80 best=80 wear=0.003 tmult=1 source=-");
C("start Le Mans Ultimate|Sebring|Oreca 07|LMP2 (WEC)|Race");
C($"set session=Race started=0 incar=0 {Car0} cap=30 f=30 event=30 compound=Medium tw=0,0,0,0 pos=2 d=20");
C("rate clear");
C("run 40");
C("cars Ahead:1:0:60:0:0::9.4375;Me:2:0:20:0:1::9.375;Behind:3:0:10:0:0::9.375");
C("set incar=1 started=1");
C(Drive);
CleanLap();
C("laps 7");
C("show");
C("run 100");
C("mod Behind pit=1 step=2");
C("run 200");
C("mod Behind pit=0 step=9.375");
Stop("f=30 tw=0,0,0,0", lane: "10");
C(Drive);
C("laps 6");
C("show");
C("run 250");
C("set fcy=1");
C("run 70");
PitLap("f=30 tw=0,0,0,0");
C("set fcy=0");
C(Drive);
C("laps 4");
C("show");

t.Scenario("no refuelling with a mandatory stop: the fuel does not make it, saving every five laps");
C("new");
C("plan kind=laps laps=20 refuel=0 formation=1 stops=1");
C("history lpl=2.5 fmult=2 avg=80 best=80 wear=0.01 tmult=2 source=eerdere_sessies");
C("start Automobilista 2|Brands Hatch|Formula Vee|F-Vee|Formation");
C($"set session=Formation started=0 incar=0 {Car0} cap=24 f=24 event=20 compound=- tw=0,0,0,0 pos=8");
C("rate clear");
C("run 44");
C("show");
C("set incar=1");
C("run 8");
C("set session=Race started=1");
C("rate d=9.375 f=-0.00390625 tw=0.0000152587890625");
CleanLap();
C("laps 9");
C("show");
PitLap("v=0");
C("rate d=9.375 f=-0.00390625 tw=0.0000152587890625");
C("laps 10");

t.Scenario("a fuel stop the driver passes: what staying out costs, the plan changing, fuel critical");
C("new");
C("plan kind=laps laps=14 reserve=0.5");
C("history lpl=2.5 fmult=1 avg=80 best=80 wear=0 tmult=1 source=-");
C("start Assetto Corsa|Mugello|Ferrari 488 GT3|GT3|Race");
C($"set session=Race started=1 incar=1 {Car0} cap=60 f=31.5 event=14 compound=- tw=0,0,0,0 pos=1");
C("rate d=9.375 f=-0.0078125");
CleanLap();
C("laps 10");
C("show");
C("rate d=9.375 f=-0.0068359375");
C("laps 2");
C("rate d=9.375 f=-0.009765625");
C("laps 2");
C("show");
foreach (var fuel in new[] { "34.5", "35.5" })
{
    C("new");
    C("plan kind=laps laps=14");
    C("history lpl=2.5 fmult=1 avg=80 best=80 wear=0 tmult=1 source=-");
    C("start Assetto Corsa|Mugello|Ferrari 488 GT3|GT3|Race");
    C($"set session=Race started=1 incar=1 {Car0} cap=60 f={fuel} event=14 compound=- tw=0,0,0,0 pos=1");
    C("rate d=9.375 f=-0.0078125");
    CleanLap();
    C("laps 7");
    C("run 40");
    C("set fcy=1");
    C("run 40");
    C("set fcy=0");
    C("run 240");
    C("show");
    C("laps 6");
}

t.Scenario("a small shortage: saving instead of a stop, then the stop after all, a stop with no fuel, and a stop that drops out");
C("new");
C("plan kind=laps laps=20");
C("history lpl=2.5 fmult=1 avg=80 best=80 wear=0 tmult=1 source=-");
C("start Automobilista 2|Laguna Seca|Porsche 992 GT3 R|GT3|Race");
C($"set session=Race started=1 incar=1 {Car0} cap=60 f=51.5 event=20 compound=- tw=0,0,0,0 pos=1");
C("rate d=9.375 f=-0.0078125");
CleanLap();
C("laps 6");
C("rate d=9.375 f=-0.00859375");
C("laps 7");
C("show");
C("laps 4");
PitLap("v=0");
C("rate d=9.375 f=-0.00859375");
C("laps 1");
C("run 100");
C("show");
C("new");
C("plan kind=laps laps=20");
C("history lpl=2.5 fmult=1 avg=80 best=80 wear=0 tmult=1 source=-");
C("start Automobilista 2|Laguna Seca|Porsche 992 GT3 R|GT3|Race");
C($"set session=Race started=1 incar=1 {Car0} cap=60 f=44 event=20 compound=- tw=0,0,0,0 pos=1");
C("rate d=9.375 f=-0.0078125");
CleanLap();
C("laps 4");
C("show");
C("rate d=9.375 f=-0.0046875");
C("laps 10");
C("show");

t.Scenario("no race length at all: how far the fuel goes; fuel use off; no data before the start");
C("new");
C("start Assetto Corsa|Nordschleife|Mazda MX5||Race");
C($"set session=Race started=0 incar=0 {Car0} cap=40 f=30 compound=- tw=0,0,0,0 pos=1");
C("rate clear");
C("run 40");
C("set incar=1 started=1");
C("rate d=9.375 f=-0.0078125");
CleanLap();
C("laps 4");
C("show");
C("new");
C("plan kind=laps laps=10 fuel=0 wear=0");
C("start Assetto Corsa|Nordschleife|Mazda MX5||Race");
C($"set session=Race started=0 incar=0 {Car0} cap=40 f=30 event=10 compound=- tw=0,0,0,0 pos=1");
C("run 40");
C("set incar=1 started=1");
C("laps 2");
C("show");
C("new");
C("plan kind=laps laps=10");
C("start Assetto Corsa EVO|Spa|BMW M2||Race");
C($"set session=Race started=1 incar=1 {Car0} cap=40 f=0 event=10 compound=- tw=0,0,0,0 pos=1 v=0");
C("rate clear");
C("run 44");
C("set f=30 v=60");
C("run 4");
C("rate d=9.375 f=-0.0078125");
C("laps 3");
C("show");

t.Scenario("practice into the race without a new start, a restart of the game, a drive-through, the car's own settings");
C("new");
C("plan kind=laps laps=12");
C("start Le Mans Ultimate|Monza|BMW M4 GT3|LMGT3|Practice");
C($"set session=Practice incar=1 {Car0} cap=100 f=60 tc=3 abs=2 compound=Medium tw=0,0,0,0 pos=5");
C(Drive);
TroubledLap();
C("laps 4");
C("show");
C("set f=0 laps=0 d=0 v=0");
C("rate clear");
C("run 8");
C("run 8");
C("show");
C("set session=Race started=0 f=45 event=12 pit=None");
C("run 44");
C("set started=1 v=60");
C(Drive);
TroubledLap();
C("laps 4");
Stop("v=0", ticks: 4, extra: "penalty=1");
C("set penalty=0");
C(Drive);
C("laps 7");
C("show");
C("set f=0.2 laps=11 v=0");
C("rate clear");
C("run 4");
C("set f=40 v=60");
C("rate d=9.375 f=-0.0078125");
C("laps 1");

t.Scenario("the rain limits per game");
C("rain -");
C("rain Automobilista 2");
C("rain ams2 (Steam)");
C("rain Le Mans Ultimate");

File.WriteAllText(Path.Combine(data, "race_engineer_golden.txt"), o.ToString());
Console.WriteLine($"race_engineer_golden.txt written: {o.Length} characters, {t.Ticks} ticks");

sealed class Tape : IEngineerOutput
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly StringBuilder _o;
    private RaceEngineer _e;
    private EngineerSample _s = new();
    private int _tick;
    private float _lapStart;
    private bool _skipWrap;
    private float _rateD, _rateF, _rateStr, _rateRain, _rateTw;
    private readonly List<(string Name, int Pos, int Laps, float Dist, bool Pit, bool Player, string Class, float Step)> _cars = new();
    private readonly List<(int Ticks, string Sets)> _phases = new();
    public int Ticks { get; private set; }

    public Tape(StringBuilder o) { _o = o; _e = Fresh(); }

    private RaceEngineer Fresh()
    {
        var e = new RaceEngineer(this);
        e.MeasurementUpdated += h => Out($"MEASURED lpl {R(h.LitresPerLap)} fmult {R(h.FuelMultiplier)} avg {R(h.AvgLapTime)} best {R(h.BestLapTime)} wear {R(h.TyreWearPerLap)} tmult {R(h.TyreMultiplier)} '{h.Source}'");
        return e;
    }

    private static string R(float v) => v.ToString("R", Inv);
    private static string B(bool b) => b ? "true" : "false";
    private static float Fl(string v) => float.Parse(v, NumberStyles.Float, Inv);
    private static int In(string v) => int.Parse(v, Inv);
    private static bool Bo(string v) => v == "1";
    private void L(string line) => _o.Append(line).Append('\n');
    private void Out(string line) => L($"@{R(_s.Time)} {line}");

    public void Scenario(string name) => L("== " + name);

    // ── what Carlo gives out ──

    private static string Arg(object a) => a switch
    {
        Litres x => $"Litres({R(x.Value)})",
        LitresPerLap x => $"LitresPerLap({R(x.Value)})",
        LapNumber x => $"LapNumber({x.Value})",
        LapCount x => $"LapCount({R(x.Value)})",
        StopWork x => $"StopWork({R(x.Fuel)}, {B(x.Tyres)}, {x.Compound}, {R(x.LitresPerLap)})",
        TyreSet x => $"TyreSet({x.Kind})",
        DriverName x => $"DriverName({x.Value})",
        Minutes x => $"Minutes({R(x.Value)})",
        ChangeCount x => $"ChangeCount({x.Value})",
        StopCount x => $"StopCount({x.Value})",
        RacePosition x => $"RacePosition({x.Value})",
        TrafficRef x => $"TrafficRef({x.Slower}, {x.SlowerClass}, {x.Rival ?? "-"})",
        ChangeRef x => $"ChangeRef({x.Change.Param} {x.Change.Axle} {x.Change.Direction})",
        SymptomRef x => $"SymptomRef({x.Change.Why} {x.Change.Param} {x.Change.Axle} {x.Change.Direction})",
        Percent x => $"Percent({R(x.Value)})",
        int x => x.ToString(Inv),
        _ => throw new InvalidOperationException("a value the golden does not know: " + a.GetType().Name),
    };

    public void Say(CoachMessage m) =>
        Out($"SAY p{m.Priority} {m.Topic} d{R(m.MaxDelay)}: " + string.Join(" | ", m.Phrases.Select(p => p.Key + "(" + string.Join(", ", p.Args.Select(Arg)) + ")")));

    private static string Change(SetupChange c) =>
        $"{c.Param} {c.Axle} {c.Direction} {c.Why} {R(c.Evidence)} s{c.Severity} {c.Current ?? "-"} {B(c.Verified)} [{string.Join(" ", c.Spots.Select(R))}]";

    public void AdviceReady(SetupAdvice a) =>
        Out($"ADVICE wet {B(a.Wet)} laps {a.Laps} enough {B(a.Enough)} car '{a.CarDescription}' changes [{string.Join("; ", a.Changes.Select(Change))}] "
            + $"notadj [{string.Join(",", a.NotAdjustable)}] checks [{string.Join("; ", a.Checks.Select(c => $"{c.Area} {R(c.A)} {R(c.B)} {R(c.C)}"))}]");

    private static string Result(StrategyResult? r) => r == null ? "-"
        : $"pre {B(r.PreRace)} total {R(r.TotalLaps)} togo {R(r.LapsToGo)} lpl {R(r.LitresPerLap)} need {R(r.LitresToFinish)} start {R(r.StartFuel)} "
          + $"save {R(r.FuelSavePerLap)} margin {R(r.MarginAtFlag)} short {R(r.LitresShortWithoutStop)} wearflag {R(r.TyreWearAtFlag)} "
          + $"stops [{string.Join("; ", r.Stops.Select(s => $"{s.Lap} ({s.Reason}) {R(s.FuelOnArrival)} {R(s.FuelToAdd)} {B(s.ChangeTyres)} {s.Compound}"))}]";

    private static string Lines(string text) => text.Replace("\r\n", " / ").Replace("\n", " / ");

    public void StrategyReady(StrategySnapshot s) =>
        Out($"STRAT live {B(s.Live)} lpl {R(s.LitresPerLap)} src '{s.FuelSource}' kind {s.FuelSourceKind} hist '{s.HistorySource}' total {R(s.TotalLaps)} "
            + $"now {s.NowLap} pitloss {R(s.PitLoss)} avg {R(s.AvgLapTime)} wear {R(s.TyreWearPerLap)} fuel {R(s.FuelNow)} lap {s.LapInProgress} "
            + $"plan '{s.Plan.Describe()}' result {Result(s.Result)} | nl: {Lines(s.Summary)} | en: {Lines(s.SummaryEnglish)}");

    public void Log(string text) => Out("LOG " + text);

    // ── the tape ──

    public void Command(string command)
    {
        L("> " + command);
        int space = command.IndexOf(' ');
        string verb = space < 0 ? command : command[..space];
        string rest = space < 0 ? "" : command[(space + 1)..];
        switch (verb)
        {
            case "new":
                _e = Fresh(); _s = new EngineerSample(); _tick = 0; _lapStart = 0; _skipWrap = false;
                _rateD = _rateF = _rateStr = _rateRain = _rateTw = 0; _cars.Clear(); _phases.Clear();
                break;
            case "limit": _e.TyreWearLimit = Fl(rest); break;
            case "plan": _e.SetPlan(Plan(rest)); break;
            case "history": _e.SetHistory(rest == "none" ? null : History(rest)); break;
            case "car": _e.SetCar(Car(rest)); break;
            case "start":
            {
                var p = rest.Split('|');
                _e.StartSession(p[0], p[1], p[2], p[3], Enum.Parse<EngineerSession>(p[4]));
                break;
            }
            case "set": Set(rest); break;
            case "rate": Rate(rest); break;
            case "cars": Cars(rest); break;
            case "mod": Mod(rest); break;
            case "phases": _phases.Clear(); break;
            case "phase":
            {
                int at = rest.IndexOf(' ');
                _phases.Add((In(rest[..at]), rest[(at + 1)..]));
                break;
            }
            case "laps":
                for (int lap = 0; lap < In(rest); lap++)
                    foreach (var (ticks, sets) in _phases) { Set(sets); Run(ticks); }
                break;
            case "run": Run(In(rest)); break;
            case "show": Show(); break;
            case "advised":
            {
                var p = rest.Split(' ');
                Out($"ADVISED {B(_e.HasAdvised(Enum.Parse<SetupParam>(p[0]), Enum.Parse<Axle>(p[1]), Enum.Parse<Adjust>(p[2])))}");
                break;
            }
            case "rain":
            {
                var l = RaceEngineer.RainLimitsFor(rest == "-" ? null : rest);
                L($"RAIN {R(l.Heavy)} {R(l.Front)} {R(l.Damp)} {R(l.Dry)} rising {R(RaceEngineer.RainRising)}");
                break;
            }
            default: throw new InvalidOperationException("unknown command: " + command);
        }
    }

    private static IEnumerable<(string Key, string Value)> Pairs(string text) =>
        text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(p => { int i = p.IndexOf('='); return (p[..i], p[(i + 1)..]); });

    private static string Text(string v) => v == "-" ? "" : v.Replace('_', ' ');

    private static RacePlan Plan(string text)
    {
        var plan = new RacePlan();
        foreach (var (k, v) in Pairs(text))
            switch (k)
            {
                case "kind": plan.LengthKind = v == "minutes" ? RaceLength.Minutes : RaceLength.Laps; break;
                case "laps": plan.Laps = In(v); break;
                case "minutes": plan.Minutes = In(v); break;
                case "extra": plan.ExtraLap = Bo(v); break;
                case "formation": plan.FormationLap = Bo(v); break;
                case "fuel": plan.FuelMultiplier = Fl(v); break;
                case "wear": plan.TyreWearMultiplier = Fl(v); break;
                case "refuel": plan.RefuellingAllowed = Bo(v); break;
                case "stops": plan.MandatoryStops = In(v); break;
                case "tyrechange": plan.MandatoryTyreChange = Bo(v); break;
                case "weather": plan.Weather = Enum.Parse<WeatherForecast>(v); break;
                case "wlap": plan.WeatherChangeLap = In(v); break;
                case "reserve": plan.ReserveLaps = Fl(v); break;
                case "source": plan.Source = Text(v); break;
                default: throw new InvalidOperationException("plan: " + k);
            }
        return plan;
    }

    private static EngineerHistory History(string text)
    {
        var h = new EngineerHistory();
        foreach (var (k, v) in Pairs(text))
            switch (k)
            {
                case "lpl": h.LitresPerLap = Fl(v); break;
                case "fmult": h.FuelMultiplier = Fl(v); break;
                case "avg": h.AvgLapTime = Fl(v); break;
                case "best": h.BestLapTime = Fl(v); break;
                case "wear": h.TyreWearPerLap = Fl(v); break;
                case "tmult": h.TyreMultiplier = Fl(v); break;
                case "source": h.Source = Text(v); break;
                default: throw new InvalidOperationException("history: " + k);
            }
        return h;
    }

    // "game|car|class;compounds=Soft,Wet;limits=RideHeight:Front:AtMax,..."
    private static CarSetupProfile Car(string text)
    {
        var parts = text.Split(';');
        var id = parts[0].Split('|');
        var car = SetupCatalog.For(id[0], id[1], id[2]);
        foreach (var part in parts.Skip(1))
        {
            int i = part.IndexOf('=');
            string k = part[..i], v = part[(i + 1)..];
            if (k == "compounds")
                foreach (var c in v.Split(',')) car.Compounds.Add(Enum.Parse<CompoundKind>(c));
            else if (k == "limits")
                foreach (var l in v.Split(','))
                {
                    var x = l.Split(':');
                    car.Limits[(Enum.Parse<SetupParam>(x[0]), Enum.Parse<Axle>(x[1]))] = Enum.Parse<SetupLimit>(x[2]);
                }
            else throw new InvalidOperationException("car: " + k);
        }
        return car;
    }

    private static void Four(float[] target, string v)
    {
        var p = v.Split(',');
        for (int w = 0; w < 4; w++) target[w] = Fl(p.Length == 1 ? p[0] : p[w]);
    }

    private static float[]? FourOrNone(string v)
    {
        if (v == "-") return null;
        var a = new float[4];
        Four(a, v);
        return a;
    }

    private void Set(string text)
    {
        var s = _s;
        foreach (var (k, v) in Pairs(text))
            switch (k)
            {
                case "session": s.Session = Enum.Parse<EngineerSession>(v); break;
                case "started": s.RaceStarted = Bo(v); break;
                case "incar": s.InCar = Bo(v); break;
                case "laps": s.LapsCompleted = In(v); break;
                case "d": s.LapDistance = Fl(v); break;
                case "len": s.TrackLength = Fl(v); break;
                case "last": s.LastLapTime = Fl(v); break;
                case "invalid": s.LapInvalid = Bo(v); break;
                case "str": s.SessionTimeRemaining = Fl(v); break;
                case "event": s.LapsInEvent = In(v); break;
                case "f": s.FuelLitres = Fl(v); break;
                case "cap": s.FuelCapacity = Fl(v); break;
                case "tw": Four(s.TyreWear, v); break;
                case "compound": s.Compound = Text(v); break;
                case "pit": s.Pit = Enum.Parse<PitPhase>(v); break;
                case "penalty": s.PenaltyPending = Bo(v); break;
                case "rain": s.Rain = Fl(v); break;
                case "v": s.Speed = Fl(v); break;
                case "thr": s.Throttle = Fl(v); break;
                case "brk": s.Brake = Fl(v); break;
                case "steer": s.Steering = Fl(v); break;
                case "yaw": s.YawRate = Fl(v); break;
                case "latv": s.LateralVelocity = Fl(v); break;
                case "lonv": s.LongitudinalVelocity = Fl(v); break;
                case "lat": s.LateralAccel = Fl(v); break;
                case "lon": s.LongitudinalAccel = Fl(v); break;
                case "slip": s.TyreSlipAngle = FourOrNone(v); break;
                case "load": s.TyreLoad = FourOrNone(v); break;
                case "camber": s.TyreCamber = FourOrNone(v); break;
                case "rps": Four(s.TyreRps, v); break;
                case "tt": Four(s.TyreTemp, v); break;
                case "ttl": Four(s.TyreTempLeft, v); break;
                case "ttc": Four(s.TyreTempCentre, v); break;
                case "ttr": Four(s.TyreTempRight, v); break;
                case "bt": Four(s.BrakeTemp, v); break;
                case "rh": Four(s.RideHeight, v); break;
                case "water": s.WaterTemp = Fl(v); break;
                case "tracktemp": s.TrackTemp = Fl(v); break;
                case "rpm": s.Rpm = Fl(v); break;
                case "maxrpm": s.MaxRpm = Fl(v); break;
                case "gear": s.Gear = In(v); break;
                case "gears": s.NumGears = In(v); break;
                case "bias": s.BrakeBias = Fl(v); break;
                case "wf": s.WingFront = Fl(v); break;
                case "wr": s.WingRear = Fl(v); break;
                case "tc": s.Tc = In(v); break;
                case "abs": s.Abs = In(v); break;
                case "fcy": s.FullCourseYellow = Bo(v); break;
                case "pitsopen": s.PitsOpen = Bo(v); break;
                case "pos": s.Position = In(v); break;
                case "skipwrap": _skipWrap = Bo(v); break;
                default: throw new InvalidOperationException("set: " + k);
            }
    }

    private void Rate(string text)
    {
        if (text == "clear") { _rateD = _rateF = _rateStr = _rateRain = _rateTw = 0; return; }
        foreach (var (k, v) in Pairs(text))
            switch (k)
            {
                case "d": _rateD = Fl(v); break;
                case "f": _rateF = Fl(v); break;
                case "str": _rateStr = Fl(v); break;
                case "rain": _rateRain = Fl(v); break;
                case "tw": _rateTw = Fl(v); break;
                default: throw new InvalidOperationException("rate: " + k);
            }
    }

    // "name:position:laps:distance:pit:player:class:step;..."
    private void Cars(string text)
    {
        _cars.Clear();
        if (text == "-") return;
        foreach (var c in text.Split(';'))
        {
            var p = c.Split(':');
            _cars.Add((p[0], In(p[1]), In(p[2]), Fl(p[3]), Bo(p[4]), Bo(p[5]), p[6], Fl(p[7])));
        }
    }

    private void Mod(string text)
    {
        int at = text.IndexOf(' ');
        string name = text[..at];
        int i = _cars.FindIndex(c => c.Name == name);
        var car = _cars[i];
        foreach (var (k, v) in Pairs(text[(at + 1)..]))
            switch (k)
            {
                case "pos": car.Pos = In(v); break;
                case "laps": car.Laps = In(v); break;
                case "dist": car.Dist = Fl(v); break;
                case "pit": car.Pit = Bo(v); break;
                case "step": car.Step = Fl(v); break;
                case "class": car.Class = Text(v); break;
                default: throw new InvalidOperationException("mod: " + k);
            }
        _cars[i] = car;
    }

    private void Run(int ticks)
    {
        var s = _s;
        for (int n = 0; n < ticks; n++)
        {
            _tick++;
            Ticks++;
            s.Time = _tick * 0.25f;
            s.LapDistance += _rateD;
            s.FuelLitres += _rateF;
            s.SessionTimeRemaining += _rateStr;
            s.Rain += _rateRain;
            for (int w = 0; w < 4; w++) s.TyreWear[w] += _rateTw;
            if (s.TrackLength > 0 && s.LapDistance >= s.TrackLength)
            {
                s.LapDistance -= s.TrackLength;
                if (_skipWrap) _skipWrap = false;
                else
                {
                    s.LapsCompleted++;
                    s.LastLapTime = s.Time - _lapStart;
                }
                _lapStart = s.Time;
            }
            s.Cars.Clear();
            for (int i = 0; i < _cars.Count; i++)
            {
                var c = _cars[i];
                if (c.Player)
                {
                    c.Laps = s.LapsCompleted; c.Dist = s.LapDistance; c.Pos = s.Position; c.Pit = s.Pit != PitPhase.None;
                }
                else
                {
                    c.Dist += c.Step;
                    if (s.TrackLength > 0 && c.Dist >= s.TrackLength) { c.Dist -= s.TrackLength; c.Laps++; }
                }
                _cars[i] = c;
                s.Cars.Add(new EngineerCar(c.Name, c.Pos, c.Laps, c.Dist, c.Pit, c.Player, c.Class));
            }
            _e.Update(s);
        }
    }

    private void Show()
    {
        var e = _e;
        var next = e.RacePlanNow?.NextStop;
        var w = e.WorkFor(next);
        Out($"SHOW lpl {R(e.LitresPerLap)} src '{e.FuelSource}' avg {R(e.AvgLapTime)} best {R(e.BestLapTime)} wear {R(e.TyreWearPerLap)} limit {R(e.TyreWearLimit)} "
            + $"plan '{e.Plan.Describe()}' now {Result(e.RacePlanNow)} work StopWork({R(w.Fuel)}, {B(w.Tyres)}, {w.Compound}, {R(w.LitresPerLap)}) "
            + $"last {(e.LastAdvised is { } c ? Change(c) : "-")} advice {(e.LatestAdvice is { } a ? a.Changes.Count.ToString(Inv) : "-")} "
            + $"snapshot {(e.LatestSnapshot is { } snap ? Lines(snap.SummaryEnglish) : "-")} "
            + $"car {(e.Car is { } car ? $"{car.Source} limits {car.Limits.Count} changed {B(car.LimitsChanged)}" : "-")}");
    }
}
