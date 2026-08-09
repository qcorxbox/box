@echo off
title Q-Box WebUI
cd /d "%~dp0Fantnel\bin\Release\net10.0"

echo ============================================
echo    Q-Box WebUI Launcher
echo    URL: http://localhost:13521
echo    Frontend auto-update skipped
echo ============================================
echo.
echo Opening browser in 6 seconds...
start "" cmd /c "timeout /t 6 >nul & start http://localhost:13521"
echo.
echo Starting backend (do not close this window)...
echo.
dotnet Fantnel.dll --update_ui_false --update_static_false --update_static_system_false

echo.
echo ============================================
echo  Backend stopped. Press any key to close.
echo ============================================
pause >nul
