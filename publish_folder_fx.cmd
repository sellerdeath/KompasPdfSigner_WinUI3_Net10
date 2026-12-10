@echo off
chcp 65001 >nul
echo Публикация KompasPdfSigner 1.0.7 (WinUI 3 + .NET 10, компактная папка)...
dotnet publish "%~dp0KompasPdfSigner\KompasPdfSigner.csproj" -p:PublishProfile=Folder-FrameworkDependent-x64
if %ERRORLEVEL% neq 0 (
    echo.
    echo Ошибка публикации! Проверьте наличие .NET 10 SDK и Interop-DLL в KompasPdfSigner\Libs\.
    pause
    exit /b %ERRORLEVEL%
)
echo.
echo Готово! Сборка сохранена в:
echo %~dp0KompasPdfSigner\bin\Publish\Folder-FrameworkDependent-x64\
pause
