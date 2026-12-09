@echo off
rem Genereert PitCrew.Core\SharedMemory\Lmu\LmuLayout.g.cs uit de geinstalleerde LMU-headers.
rem Nodig: Visual Studio (C++-workload) en Le Mans Ultimate. Draai opnieuw na een LMU-update
rem en controleer daarna de diff: een verschoven offset betekent dat Studio 397 de structs wijzigde.
setlocal
set "LMU_SDK=%LMU_SDK%"
if "%LMU_SDK%"=="" set "LMU_SDK=C:\Program Files (x86)\Steam\steamapps\common\Le Mans Ultimate\Support\SharedMemoryInterface"
if not exist "%LMU_SDK%\SharedMemoryInterface.hpp" (
  echo LMU SDK niet gevonden in "%LMU_SDK%". Zet LMU_SDK naar de map Support\SharedMemoryInterface.
  exit /b 1
)
call "C:\Program Files\Microsoft Visual Studio\18\Community\VC\Auxiliary\Build\vcvars64.bat" >nul
set "OUT=%TEMP%\pitcrew-lmu-layout"
if not exist "%OUT%" mkdir "%OUT%"
cl /nologo /EHsc /std:c++17 /I "%LMU_SDK%" "%~dp0generate_layout.cpp" /Fo"%OUT%\\" /Fe"%OUT%\generate_layout.exe" >"%OUT%\build.log" 2>&1
if errorlevel 1 (type "%OUT%\build.log" & exit /b 1)
"%OUT%\generate_layout.exe" > "%~dp0..\..\PitCrew.Core\SharedMemory\Lmu\LmuLayout.g.cs"
if errorlevel 1 exit /b 1
echo LmuLayout.g.cs bijgewerkt
