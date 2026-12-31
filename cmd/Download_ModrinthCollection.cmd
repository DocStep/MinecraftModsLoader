@echo off
setlocal
set "ROOT=%~dp0.."
set "EXE=%ROOT%\ModsLoader.Cli\bin\Release\net11.0\ModsLoader.Cli.exe"
if not exist "%EXE%" dotnet build "%ROOT%\ModsLoader.Cli\ModsLoader.Cli.csproj" -c Release --nologo -v q >nul
"%EXE%" collection %*
exit /b %ERRORLEVEL%
