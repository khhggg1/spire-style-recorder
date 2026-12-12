@echo off
setlocal
pushd "%~dp0"
set "PY_EXE=%USERPROFILE%\.spireadvisor\venv\Scripts\python.exe"
if not exist "%PY_EXE%" set "PY_EXE=python"
set "REPORT=%LOCALAPPDATA%\SpireStyle\style_report.md"
"%PY_EXE%" -X utf8 -B "%~dp0tools\analyze_style.py" %*
set "EXIT_CODE=%ERRORLEVEL%"
if "%EXIT_CODE%"=="0" if exist "%REPORT%" (
    echo.
    echo Report saved to: %REPORT%
    start "" "%REPORT%"
)
popd
pause
endlocal & exit /b %EXIT_CODE%
