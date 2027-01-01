@echo off
rem Usage: publish.cmd <path to your settings.json> [version, e.g. 1.2.3 or 1.2.3-rc.1]
rem Publishes the self-contained launcher, copies the given settings.json next to the exe, then packs it with Velopack (the dotnet tool vpk, the version Velopack in the csproj has: dotnet tool install -g vpk --version <it>)
rem into %OUT%\releases: Setup.exe, the full package, a delta package when releases of an older version are already in that folder, and releases.win.json.
rem A settings.json with "profile": "staging" is only published, never packed, and one that cannot be read is refused (.github\scripts\profile-check.ps1; docs/launcher.md, The staging profile).
rem With the environment variable SIGN_PARAMS (signtool's sign parameters, e.g. /sha1 <thumbprint> /fd sha256 /tr <timestamp server> /td sha256) vpk signs the exes, its Update and stub and the Setup.
if "%~1"=="" (echo usage: publish.cmd ^<path to settings.json^> [version] & exit /b 1)
if not exist "%~1" (echo not found: %~1 & exit /b 1)
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0..\..\.github\scripts\profile-check.ps1" "%~1"
set PROFILE_CHECK=%errorlevel%
if not %PROFILE_CHECK%==0 if not %PROFILE_CHECK%==1 echo settings.json cannot be read as a JSON object (or the check did not run), so its profile is unknown: nothing built & exit /b 1
set OUT=%~dp0bin\Release\net10.0-windows10.0.17763.0\win-x64
set VER=
set PACKVER=0.0.1-dev
if not "%~2"=="" set VER=-p:Version=%~2
if not "%~2"=="" set PACKVER=%~2
set SIGN=
rem The closed file is signed first, as a copy: the launcher is built knowing the SHA-256 of the file it packs, which a signature changes (sign-file.ps1 leaves the signed one as it is when vpk comes to it).
set CLOSED=
if not defined SIGN_PARAMS goto closed_done
if not defined HR_CLOSED_DLL goto closed_done
if not exist "%OUT%\closed" mkdir "%OUT%\closed"
copy /y "%HR_CLOSED_DLL%" "%OUT%\closed\hr_closed.dll" >nul || exit /b
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0..\..\.github\scripts\sign-file.ps1" "%OUT%\closed\hr_closed.dll" || exit /b
set CLOSED=-p:HR_CLOSED_DLL="%OUT%\closed\hr_closed.dll"
:closed_done
rem vpk signs every file through the script (it leaves out DXVK's d3d9.dll, which is checked by its SHA-256: the launcher compares the file with the official release, a signature would change it)
if defined SIGN_PARAMS set SIGN=--signTemplate "powershell -NoProfile -ExecutionPolicy Bypass -File \"%~dp0..\..\.github\scripts\sign-file.ps1\" {{file}}"
dotnet publish "%~dp0Resurgence.Launcher.csproj" -p:PublishProfile=win-x64 %VER% %CLOSED% || exit /b
copy /y "%~1" "%OUT%\publish\settings.json" >nul || exit /b
rem a staging build (profile=staging) is run unpacked: packing it under the real package id could install it over the real launcher
if %PROFILE_CHECK%==1 echo staging profile: not packed, exe in %OUT%\publish & exit /b 0
vpk pack --packId HunterResurgence --packTitle "Hunter Resurgence" --packVersion %PACKVER% --runtime win-x64 --packDir "%OUT%\publish" --mainExe resurgence-launcher.exe --icon "%~dp0wwwroot\favicon.ico" --outputDir "%OUT%\releases" %SIGN% || exit /b
echo exe, settings.json and wwwroot in %OUT%\publish, Velopack release in %OUT%\releases
