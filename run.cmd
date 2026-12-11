@echo off
rem Builds Kinect Controller if needed and starts it. Add --demo to try it with a simulated person.
cd /d "%~dp0"
set EXE=src\KinectController\bin\Release\net8.0-windows10.0.17763.0\KinectController.exe
if not exist "%EXE%" (
    echo Building Kinect Controller...
    dotnet build src\KinectController -c Release -nologo -v q || (pause & exit /b 1)
)
start "" "%EXE%" %*
