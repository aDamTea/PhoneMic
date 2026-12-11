@echo off
rem PhoneMic for Windows - build, test, package and install in one step (double-click it).
rem   1. checks the .NET SDK and gathers the bundled files (adb from the Android SDK on this PC, the driver
rem      that must already be in drivers\cable);
rem   2. runs the tests in ..\PhoneMicTests - nothing is built if one fails;
rem   3. publishes dist\PhoneMic.exe (one file, needs the .NET Desktop Runtime 8+), copies it as the
rem      installer dist\PhoneMicSetup.exe and zips that;
rem   4. installs it for this user: an update without questions if PhoneMic is installed, else the installer.
rem Everything is logged to build.log.
cd /d "%~dp0"
echo [1/3] Building PhoneMic.exe ...
taskkill /im PhoneMic.exe /f >nul 2>&1
echo === SDKs === > build.log
dotnet --list-sdks >> build.log 2>&1
if errorlevel 1 (
  echo .NET SDK was not found. Install it from https://dotnet.microsoft.com/download and run this again.
  pause
  exit /b 1
)
echo === BUNDLED FILES === >> build.log
rem adb for USB mode: taken once from the Android SDK on this PC and kept in drivers\adb
if not exist "drivers\adb" mkdir "drivers\adb"
set "PT=%LOCALAPPDATA%\Android\Sdk\platform-tools"
if defined ANDROID_HOME if exist "%ANDROID_HOME%\platform-tools\adb.exe" set "PT=%ANDROID_HOME%\platform-tools"
for %%f in (adb.exe AdbWinApi.dll AdbWinUsbApi.dll NOTICE.txt) do if not exist "drivers\adb\%%f" if exist "%PT%\%%f" copy /y "%PT%\%%f" "drivers\adb\" >> build.log 2>&1
dir /b "drivers\adb" "drivers\cable" >> build.log 2>&1
if not exist "drivers\adb\adb.exe" echo WARNING: adb.exe was not found in the Android SDK - USB mode will need Android tools on the user's PC.
if not exist "drivers\cable\VirtualAudioDriver.sys" echo WARNING: drivers\cable is missing - this build cannot install the virtual microphone and will point to VB-CABLE.
rem The tests first: a build that fails them is not published
if exist "..\PhoneMicTests\PhoneMicTests.csproj" (
  echo === TESTS === >> build.log
  dotnet test "..\PhoneMicTests\PhoneMicTests.csproj" >> build.log 2>&1
  if errorlevel 1 (
    echo The tests FAILED - nothing was built. Details are in build.log
    pause
    exit /b 1
  )
)
echo === APP === >> build.log
dotnet publish PhoneMic.csproj -c Release -o dist >> build.log 2>&1
if errorlevel 1 goto fail
echo [2/3] Making the installer ...
copy /y "dist\PhoneMic.exe" "dist\PhoneMicSetup.exe" >nul
if not exist "dist\PhoneMicSetup.exe" goto fail
if exist "dist\PhoneMicSetup.msi" del "dist\PhoneMicSetup.msi" >nul 2>&1
rem A zip of the installer for sharing (about a third of the size)
tar -a -c -f "dist\PhoneMicSetup.zip" -C dist PhoneMicSetup.exe >> build.log 2>&1
echo [3/3] Installing PhoneMic for this user ...
echo === INSTALL === >> build.log
rem Already installed by this installer: update without questions. Otherwise show the installer.
reg query "HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\PhoneMic" >nul 2>&1
if errorlevel 1 (start "" /wait "dist\PhoneMicSetup.exe") else (start "" /wait "dist\PhoneMicSetup.exe" --silent)
echo setup exit code %errorlevel% >> build.log
echo Done. Installer: dist\PhoneMicSetup.exe  (zipped: dist\PhoneMicSetup.zip)
pause
exit /b 0
:fail
echo FAILED - details are in build.log
pause
exit /b 1
