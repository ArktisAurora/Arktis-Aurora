@echo off
rem Ships Thorium for win-x64 into Ship\Thorium\win-x64. Double-click it or run it from a terminal.
setlocal
set "ROOT=%~dp0.."
set "LOG=%TEMP%\aurora-ship-thorium.log"

dotnet build "%ROOT%\_Build\_Build.csproj" -v q -nologo -clp:ErrorsOnly
set "CODE=%ERRORLEVEL%"
if not "%CODE%"=="0" echo BUILD FAILED & pause & exit /b %CODE%

echo Publishing Thorium win-x64, this takes a while...
"%ROOT%\_Build\bin\Debug\net10.0-windows10.0.22621.0\_Build.exe" arx "%ROOT%\Thorium\Thorium.build.axml" win-x64 > "%LOG%" 2>&1
set "CODE=%ERRORLEVEL%"
findstr /v /c:" warning " "%LOG%"

if "%CODE%"=="0" echo Shipped to %ROOT%\Ship\Thorium\win-x64
if not "%CODE%"=="0" echo SHIP FAILED with exit code %CODE%, full log: %LOG%
pause
exit /b %CODE%
