@echo off
rem Offline test van de LMU-lezer: bouwt fake_lmu.exe uit de LMU SDK-headers en draait
rem LmuReaderTest ertegen. Nodig: Visual Studio (C++), .NET SDK en Le Mans Ultimate (headers).
setlocal
set "LMU_SDK=%LMU_SDK%"
if "%LMU_SDK%"=="" set "LMU_SDK=C:\Program Files (x86)\Steam\steamapps\common\Le Mans Ultimate\Support\SharedMemoryInterface"
call "C:\Program Files\Microsoft Visual Studio\18\Community\VC\Auxiliary\Build\vcvars64.bat" >nul
set "OUT=%TEMP%\pitcrew-lmu-test"
if not exist "%OUT%" mkdir "%OUT%"
cl /nologo /EHsc /std:c++17 /I "%LMU_SDK%" "%~dp0fake_lmu.cpp" /Fo"%OUT%\\" /Fe"%OUT%\fake_lmu.exe" >"%OUT%\build.log" 2>&1
if errorlevel 1 (type "%OUT%\build.log" & exit /b 1)
dotnet run --project "%~dp0LmuReaderTest" -c Release -- "%OUT%\fake_lmu.exe"
