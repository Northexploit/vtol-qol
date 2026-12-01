@echo off
setlocal
cd /d "%~dp0."

rem ==========================================================================
rem Canonical build of VTOL QoL.
rem Was a single csc.exe call. WPF XAML needs the markup compiler
rem (PresentationBuildTasks), so the project is built by MSBuild now.
rem Contract kept: prints BUILD_OK / BUILD_FAILED, puts the exe into the repo
rem root and copies it to the working copy (..\VTOL QoL).
rem Keep this file ASCII only and CRLF: cmd.exe reads batch files in the OEM
rem code page, so UTF-8 Cyrillic comments break parsing (already happened).
rem ==========================================================================

set PROJ=src\VTOL_QoL\VTOL_QoL.csproj
rem NOTE: do not name this variable OUTDIR: MSBuild maps environment variables
rem onto properties case-insensitively, so OUTDIR would override OutDir and the
rem relative path would be resolved twice (src\VTOL_QoL\src\VTOL_QoL\bin\...).
set BINOUT=src\VTOL_QoL\bin\Release\net48
set DOTNET=dotnet
where dotnet >nul 2>nul
if errorlevel 1 set DOTNET="C:\Program Files\dotnet\dotnet.exe"

if not exist "%PROJ%" (
  echo PROJECT_NOT_FOUND: %PROJ%
  exit /b 1
)

rem icon.ico must sit next to the exe (the program looks for BaseDirectory\icon.ico)
copy /Y "src\VTOL_QoL\icon.ico" . >nul

%DOTNET% build "%PROJ%" -c Release -v:m -nologo

if errorlevel 1 (
  echo BUILD_FAILED
  exit /b 1
)

if not exist "%BINOUT%\VTOL_QoL.exe" (
  echo BUILD_FAILED: exe not found in %BINOUT%
  exit /b 1
)

copy /Y "%BINOUT%\VTOL_QoL.exe" . >nul
echo BUILD_OK

rem The ready program must not be run from the agent/sandbox folder: Windows
rem gives such a process a restricted token there and Steam started from it
rem fails with "Path to Steam registry section is not writable". The working
rem copy lives next to the Desktop, where everything is fine.
set RUN=..\VTOL QoL
if not exist "%RUN%" mkdir "%RUN%"
copy /Y "VTOL_QoL.exe" "%RUN%\VTOL_QoL.exe" >nul
copy /Y "icon.ico" "%RUN%\icon.ico" >nul 2>nul
echo RUN_COPY=%RUN%\VTOL_QoL.exe

if /I not "%~1"=="nopause" pause
endlocal