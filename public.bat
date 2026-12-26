@echo off
setlocal

echo ========================================================
echo   BubuTranslar Release Publish (win-x64 + runtimes)
echo ========================================================

set "ROOT_DIR=%~dp0"
if "%ROOT_DIR:~-1%"=="\" set "ROOT_DIR=%ROOT_DIR:~0,-1%"

dotnet publish "%ROOT_DIR%\BubuTranslar\BubuTranslar.csproj" -c Release -r win-x64 --no-self-contained
if errorlevel 1 goto :BUILD_ERROR

xcopy "%ROOT_DIR%\BubuTranslar\bin\Release\net10.0-windows\win-x64\publish\*" "%ROOT_DIR%" /E /I /Y >nul
if errorlevel 1 goto :BUILD_ERROR

echo.
echo [OK] Publish completed! Keep BubuTranslar.exe and the runtimes folder together.
exit /b 0

:BUILD_ERROR
echo.
echo [ERROR] Build or copy failed. Please check the messages above.
pause
exit /b 1
