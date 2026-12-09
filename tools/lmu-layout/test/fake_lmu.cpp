// Nep-LMU voor de offline test van LMUSharedMemoryReader.
//
// Vult LMU_Data via de ECHTE SDK-structs (niet via offsets), zodat de test controleert
// of de gegenereerde C#-layout overeenkomt met wat de compiler van de headers maakt.
// Gebruikt het lock precies zoals het spel: SharedMemoryLock uit de SDK.
//
//   fake_lmu.exe <seconden>       schrijft elke 10 ms een nieuw frame
// Houdt na 1 seconde het lock 300 ms vast, om de begrensde wachttijd van de lezer te testen.
#include <windows.h>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <cmath>
#include <optional>
#include <utility>
#include <cstdio>
#include <cstdlib>
#include "SharedMemoryInterface.hpp"

static void SetName(char* dst, size_t size, const char* src) { strncpy_s(dst, size, src, _TRUNCATE); }

int main(int argc, char* argv[])
{
    if (HANDLE existing = OpenFileMappingW(FILE_MAP_READ, FALSE, L"LMU_Data"))
    {
        CloseHandle(existing); std::puts("Refusing to replace existing LMU_Data"); return 3;
    }
    int seconds = argc > 1 ? std::atoi(argv[1]) : 5;
    auto lock = SharedMemoryLock::MakeSharedMemoryLock();
    if (!lock) { std::puts("lock failed"); return 1; }

    HANDLE mapping = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0,
                                        (DWORD)sizeof(SharedMemoryLayout), L"LMU_Data");
    if (!mapping) { std::puts("mapping failed"); return 1; }
    auto* layout = (SharedMemoryLayout*)MapViewOfFile(mapping, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(SharedMemoryLayout));
    auto& d = layout->data;
    std::memset(&d, 0, sizeof(d));

    d.generic.gameVersion = 4150;
    d.generic.appInfo.mOptionsLocation = 3;

    auto& si = d.scoring.scoringInfo;
    SetName(si.mTrackName, sizeof si.mTrackName, "Circuit de la Sarthe");
    si.mSession = 10;
    si.mCurrentET = 100.0;
    si.mEndET = 3600.0;
    si.mMaxLaps = 2147483647;
    si.mLapDist = 13626.0;
    si.mNumVehicles = 3;
    si.mGamePhase = 5;
    si.mYellowFlagState = 0;
    // As LMU gives them (logged 23 October 2026): 11 is green, 1 a local yellow; index 0..2 is sector 1..3.
    si.mSectorFlag[0] = 11; si.mSectorFlag[1] = 11; si.mSectorFlag[2] = 11;
    si.mInRealtime = true;
    SetName(si.mPlayerName, sizeof si.mPlayerName, "Andre");
    si.mAmbientTemp = 21.5;
    si.mTrackTemp = 30.25;
    si.mRaining = 0.2;
    si.mDarkCloud = 0.25;
    si.mWind.Set(3.0, 0.0, 4.0);
    si.mSessionTimeRemaining = 1234.5f;
    si.mTrackLimitsStepsPerPenalty = 50;
    si.mTrackLimitsStepsPerPoint = 10;

    auto& veh = d.scoring.vehScoringInfo;
    // 0: een AI-coureur met een Windows-1252-naam
    veh[0].mID = 7;
    SetName(veh[0].mDriverName, sizeof veh[0].mDriverName, "S\xE9" "bastien Buemi");
    SetName(veh[0].mVehicleName, sizeof veh[0].mVehicleName, "Toyota Gazoo Racing #8");
    SetName(veh[0].mVehicleClass, sizeof veh[0].mVehicleClass, "Hypercar");
    veh[0].mPlace = 1;
    veh[0].mTotalLaps = 5;
    veh[0].mBestLapTime = 208.75;
    veh[0].mCountLapFlag = 2;
    // 1: de speler
    veh[1].mID = 42;
    SetName(veh[1].mDriverName, sizeof veh[1].mDriverName, "Andre");
    SetName(veh[1].mVehicleName, sizeof veh[1].mVehicleName, "Toyota Gazoo Racing #7");
    SetName(veh[1].mVehicleClass, sizeof veh[1].mVehicleClass, "Hypercar");
    veh[1].mIsPlayer = true;
    veh[1].mControl = 0;
    veh[1].mPlace = 2;
    veh[1].mTotalLaps = 5;
    veh[1].mSector = 2;              // rF2: sector 2
    veh[1].mLapDist = 4321.5;
    veh[1].mPathLateral = -3.25;
    veh[1].mTrackEdge = -5.5;
    veh[1].mNumPenalties = 2;
    veh[1].mBestLapTime = 210.5;
    veh[1].mBestSector1 = 34.0;
    veh[1].mBestSector2 = 98.0;
    veh[1].mLastLapTime = 212.25;
    veh[1].mLastSector1 = 35.5;
    veh[1].mLastSector2 = 140.0;
    veh[1].mCurSector1 = 35.0;
    veh[1].mCurSector2 = 100.0;
    veh[1].mPitState = 0;
    veh[1].mFlag = 6;                // blauw
    veh[1].mCountLapFlag = 2;
    // 2: UTF-8-naam, in de pits
    veh[2].mID = 9;
    SetName(veh[2].mDriverName, sizeof veh[2].mDriverName, "J\xC3\xBCrgen M\xC3\xBCller");
    SetName(veh[2].mVehicleClass, sizeof veh[2].mVehicleClass, "LMGT3");
    veh[2].mPlace = 3;
    veh[2].mPitState = 3;
    veh[2].mCountLapFlag = 1;

    auto& tel = d.telemetry;
    tel.activeVehicles = 3;
    tel.playerHasVehicle = true;
    tel.playerVehicleIdx = 2;        // bewust een andere index dan in de scoring
    auto& t = tel.telemInfo[2];
    t.mID = 42;
    t.mElapsedTime = 100.0;
    t.mLapStartET = 60.0;
    SetName(t.mVehicleName, sizeof t.mVehicleName, "Toyota Gazoo Racing #7");
    SetName(t.mVehicleModel, sizeof t.mVehicleModel, "Toyota GR010");
    t.mPos.Set(100.0, 5.0, -250.0);
    t.mLocalVel.Set(1.5, 0.0, -40.0);
    t.mLocalAccel.Set(-3.0, 0.0, 12.0);
    t.mOri[0].Set(1, 0, 0); t.mOri[1].Set(0, 1, 0); t.mOri[2].Set(0, 0, 1);
    t.mLocalRot.Set(0.0, 0.5, 0.0);
    t.mGear = 4;
    t.mEngineRPM = 8000.0;
    t.mEngineMaxRPM = 9500.0;
    t.mMaxGears = 7;
    t.mUnfilteredThrottle = 0.75;
    t.mUnfilteredBrake = 0.0;
    t.mUnfilteredSteering = -0.25;
    t.mFuel = 30.0;
    t.mFuelCapacity = 100.0;
    t.mRearBrakeBias = 0.44;
    t.mBatteryChargeFraction = 0.62;
    t.mElectricBoostMotorState = 3; // regenerating
    t.mMotorMap = 3;
    t.mMotorMapMax = 8;
    t.mMigration = 2;               // of 5 steps: 1.5 forward
    t.mMigrationMax = 5;
    t.mCurrentSector = (long)0x80000001; // sector 2 met pitlane-bit
    t.mLapInvalidated = true;
    t.mTrackLimitsSteps = 23;
    t.mRegen = 45.5f;
    t.mABSActive = true;
    t.mTC = 3;
    t.mABS = 2;
    SetName(t.mFrontTireCompoundName, sizeof t.mFrontTireCompoundName, "Medium");
    SetName(t.mRearTireCompoundName, sizeof t.mRearTireCompoundName, "Hard");
    for (int w = 0; w < 4; ++w)
    {
        auto& wh = t.mWheel[w];
        // Oppervlak en kern uit elkaar houden: PitCrew toont de kern (zoals LMU zelf).
        wh.mTemperature[0] = 353.15; wh.mTemperature[1] = 363.15 + w; wh.mTemperature[2] = 358.15;
        wh.mTireInnerLayerTemperature[0] = 373.15;
        wh.mTireInnerLayerTemperature[1] = 383.15 + w;
        wh.mTireInnerLayerTemperature[2] = 378.15;
        wh.mTireCarcassTemperature = 388.15 + w;
        wh.mWear = 0.9 - w * 0.1;
        wh.mPressure = 180.0 + w;
        wh.mBrakeTemp = 673.15 + w;   // Kelvin, ondanks "Celsius" in de header
        wh.mRideHeight = 0.05;
        wh.mRotation = -120.0;
        wh.mTireLoad = 4000.0;
        wh.mSuspensionDeflection = 0.02;
        SetName(wh.mTerrainName, sizeof wh.mTerrainName, "GRAS");
        wh.mSurfaceType = 2;
        wh.mStaticUndeflectedRadius = 33;
        wh.mLateralForce = 1234.5;
    }
    t.mWheel[3].mFlat = true;

    std::puts("ready");
    std::fflush(stdout);

    DWORD start = GetTickCount();
    bool held = false;
    bool finished = false;
    bool yellowElsewhere = false, yellowHere = false;
    bool mismatched = false, restored = false;
    while (GetTickCount() - start < (DWORD)seconds * 1000)
    {
        if (!mismatched && GetTickCount() - start > 400)
        {
            lock->Lock(); veh[1].mID = 99; lock->Unlock();
            mismatched = true; std::puts("identity mismatch"); std::fflush(stdout);
        }
        if (!restored && GetTickCount() - start > 750)
        {
            lock->Lock(); veh[1].mID = 42; lock->Unlock();
            restored = true; std::puts("identity restored"); std::fflush(stdout);
        }
        if (!held && GetTickCount() - start > 1000)
        {
            lock->Lock();
            std::puts("holding");
            std::fflush(stdout);
            Sleep(300);
            lock->Unlock();
            held = true;
            std::puts("released");
            std::fflush(stdout);
        }
        // A local yellow in sector 3 (not the player's), then in sector 2, where the player is (mSector 2)
        if (!yellowElsewhere && GetTickCount() - start > 1800)
        {
            lock->Lock(); si.mSectorFlag[2] = 1; lock->Unlock();
            yellowElsewhere = true; std::puts("yellow elsewhere"); std::fflush(stdout);
        }
        if (!yellowHere && GetTickCount() - start > 2400)
        {
            lock->Lock(); si.mSectorFlag[1] = 1; lock->Unlock();
            yellowHere = true; std::puts("yellow here"); std::fflush(stdout);
        }
        if (!finished && GetTickCount() - start > 3000)
        {
            // Race uitgereden: geblokte vlag, terug naar het uitslagenscherm.
            lock->Lock();
            veh[1].mFinishStatus = 1;
            si.mInRealtime = false;
            si.mGamePhase = 8;
            lock->Unlock();
            finished = true;
            std::puts("finished");
            std::fflush(stdout);
        }
        if (!lock->Lock(2000)) { std::puts("DEADLOCK: lezer liet het lock niet los"); return 2; }
        t.mElapsedTime += 0.01;
        si.mCurrentET += 0.01;
        lock->Unlock();
        Sleep(10);
    }
    std::puts("done");
    UnmapViewOfFile(layout);
    CloseHandle(mapping);
    return 0;
}
