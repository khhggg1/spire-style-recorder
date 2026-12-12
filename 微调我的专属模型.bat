@echo off
setlocal
pushd "%~dp0"
set "PY_EXE=%USERPROFILE%\.spireadvisor\venv\Scripts\python.exe"
if not exist "%PY_EXE%" set "PY_EXE=python"
if "%~1"=="" (
    set /p CHAR_ID="Enter character (SILENT / IRONCLAD / DEFECT / REGENT / NECROBINDER / FOOL): "
) else (
    set "CHAR_ID=%~1"
)
"%PY_EXE%" -X utf8 -B "%~dp0tools\finetune_style.py" --character "%CHAR_ID%" --install-to-advisor
set "EXIT_CODE=%ERRORLEVEL%"
popd
pause
endlocal & exit /b %EXIT_CODE%
