@echo off
chcp 65001 >nul
echo Публикация KompasPdfSigner 1.0.6 (WinUI 3 + .NET 10, один автономный .exe)...
dotnet publish "%~dp0KompasPdfSigner\KompasPdfSigner.csproj" -p:PublishProfile=SingleFile-SelfContained-x64
if %ERRORLEVEL% neq 0 (
    echo.
    echo Ошибка публикации! Проверьте наличие .NET 10 SDK и Interop-DLL в KompasPdfSigner\Libs\.
    pause
    exit /b %ERRORLEVEL%
)
echo.
echo Готово! Одиночный .exe собран в:
echo %~dp0KompasPdfSigner\bin\Publish\SingleFile-SelfContained-x64\KompasPdfSigner.exe
pause
