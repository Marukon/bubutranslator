@echo off
chcp 65001 >nul
setlocal

echo ========================================================
echo   一键发布布布翻译（包含推理引擎与下载器）
echo ========================================================

set "ROOT_DIR=%~dp0"
dotnet publish "%ROOT_DIR%BubuTranslar\BubuTranslar.csproj" -c Release -r win-x64 --no-self-contained
if errorlevel 1 goto :BUILD_ERROR
xcopy "%ROOT_DIR%BubuTranslar\bin\Release\net10.0-windows\win-x64\publish\*" "%ROOT_DIR%" /E /I /Y >nul
if errorlevel 1 goto :BUILD_ERROR
echo 发布完成：请将 BubuTranslar.exe 和 runtimes 文件夹放在一起。
exit /b 0

:BUILD_ERROR
echo.
echo [错误] 编译未通过，请检查上方代码报错。
pause
exit /b 1
