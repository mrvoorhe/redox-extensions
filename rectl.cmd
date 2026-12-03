@echo off
setlocal
rem Runs the agent bridge CLI, building it (Release) only when its sources changed since the last build.
rem   rectl.cmd --ensure-built   builds if needed and runs nothing (meta-tools/rectl.py calls this once, then runs
rem                              rectl.exe itself).
rem The build is quiet so stdout stays pure JSON.  Its sources: the CLI project, the Nav library (vendored files
rem included), the two files it shares with the plugin, and Directory.Build.props.  obj\rectl-stamp holds a copy
rem of them as of the last build; robocopy /L finds any file that differs from that copy (new, edited, or older
rem after a checkout) without copying anything.
set "CLI=%~dp0RedoxExtensions.AgentCli"
set "EXE=%CLI%\bin\Release\net10.0\rectl.exe"
set "STAMP=%CLI%\obj\rectl-stamp"
set "RC=/S /NJH /NJS /NDL /NFL /NP /R:0 /W:0"

if not exist "%EXE%" goto build
robocopy "%CLI%" "%STAMP%\cli" *.cs *.csproj /XD bin obj %RC% /L >nul
if errorlevel 1 goto build
robocopy "%~dp0RedoxExtensions.Nav" "%STAMP%\nav" *.cs *.csproj /XD bin obj %RC% /L >nul
if errorlevel 1 goto build
robocopy "%~dp0RedoxExtensions" "%STAMP%\shared" ScheduledCommand.cs MetaChainWatchConfig.cs %RC% /L >nul
if errorlevel 1 goto build
robocopy "%~dp0." "%STAMP%\root" Directory.Build.props /NJH /NJS /NDL /NFL /NP /R:0 /W:0 /L >nul
if errorlevel 1 goto build
goto run

:build
rem Copy the sources first, so an edit made during the build still counts as a change next time.
robocopy "%CLI%" "%STAMP%\cli" *.cs *.csproj /XD bin obj /MIR %RC% >nul
robocopy "%~dp0RedoxExtensions.Nav" "%STAMP%\nav" *.cs *.csproj /XD bin obj /MIR %RC% >nul
robocopy "%~dp0RedoxExtensions" "%STAMP%\shared" ScheduledCommand.cs MetaChainWatchConfig.cs %RC% >nul
robocopy "%~dp0." "%STAMP%\root" Directory.Build.props /NJH /NJS /NDL /NFL /NP /R:0 /W:0 >nul
dotnet build "%CLI%" -c Release -v q -nologo >nul 2>&1
if not errorlevel 1 goto run
rd /s /q "%STAMP%" 2>nul
if not exist "%EXE%" (
    echo rectl build failed.  Run: dotnet build RedoxExtensions.AgentCli -c Release 1>&2
    exit /b 2
)
rem Usually a running rectl holding the files.  The stamp is gone, so the next run tries again.
echo rectl build failed, running the previous build.  Run: dotnet build RedoxExtensions.AgentCli -c Release 1>&2

:run
if "%~1"=="--ensure-built" exit /b 0
"%EXE%" %*
