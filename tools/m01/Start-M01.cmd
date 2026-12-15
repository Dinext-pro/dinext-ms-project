@echo off
setlocal EnableExtensions DisableDelayedExpansion
set "MSP_PROBE=%~dp0Dinext.Project.DesktopProbe.exe"
if not exist "%MSP_PROBE%" goto Missing

echo Save and close Microsoft Project before running the test.
echo Confirm the installed edition in File ^> Account.
"%SystemRoot%\System32\choice.exe" /C 123 /N /M "Choose [1] Project 2019, [2] Project 2021, or [3] Project 2024: "
set "MSP_CHOICE=%errorlevel%"
set "MSP_EDITION="
if "%MSP_CHOICE%"=="1" set "MSP_EDITION=2019"
if "%MSP_CHOICE%"=="2" set "MSP_EDITION=2021"
if "%MSP_CHOICE%"=="3" set "MSP_EDITION=2024"
if not defined MSP_EDITION goto Failed
set "MSP_OUTPUT=%~dp0results\m01-%MSP_EDITION%-%RANDOM%-%RANDOM%"
mkdir "%MSP_OUTPUT%"
if not "%errorlevel%"=="0" goto Failed

echo.
"%MSP_PROBE%" write %MSP_EDITION% "%MSP_OUTPUT%\fixture.mpp" "%MSP_OUTPUT%\writer.json"
if not "%errorlevel%"=="0" goto Failed
echo.
"%MSP_PROBE%" verify %MSP_EDITION% "%MSP_OUTPUT%\fixture.mpp" "%MSP_OUTPUT%\writer.json" "%MSP_OUTPUT%\pair.json"
if not "%errorlevel%"=="0" goto Failed

echo.
echo Test completed. Result at "%MSP_OUTPUT%\pair.json"
pause
exit /b 0

:Missing
echo The probe executable was not found. Extract the entire archive before running this file.
pause
exit /b 1

:Failed
echo.
echo The test did not complete. Keep the error message shown above.
if defined MSP_OUTPUT echo Results directory is "%MSP_OUTPUT%".
pause
exit /b 1
