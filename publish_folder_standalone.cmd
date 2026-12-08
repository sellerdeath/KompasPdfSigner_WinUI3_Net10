@echo off
chcp 65001 >nul
echo Публикация KompasPdfSigner 1.0.6 (WinUI 3 + .NET 10, автономная папка без прав администратора)...
dotnet publish "%~dp0KompasPdfSigner\KompasPdfSigner.csproj" -p:PublishProfile=Folder-SelfContained-x64
if %ERRORLEVEL% neq 0 (
    echo.
    echo Ошибка публикации! Проверьте наличие .NET 10 SDK и Interop-DLL в KompasPdfSigner\Libs\.
    pause
    exit /b %ERRORLEVEL%
)
echo.
echo Готово! Автономная сборка сохранена в:
echo %~dp0KompasPdfSigner\bin\Publish\Folder-SelfContained-x64\
echo Эту папку можно скопировать в %%LOCALAPPDATA%%\Programs\KompasPdfSigner на любом ПК с Windows 10/11 (x64) без прав администратора и без установки .NET 10.
pause
