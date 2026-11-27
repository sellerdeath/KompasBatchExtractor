@echo off
chcp 65001 >nul
echo Публикация KompasBatchExtractor 2.0.0 (WinUI 3 + .NET 10, один автономный .exe)...
dotnet publish "%~dp0KompasBatchExtractor\KompasBatchExtractor.csproj" -p:PublishProfile=SingleFile-SelfContained-x64
if %ERRORLEVEL% neq 0 (
    echo.
    echo Ошибка публикации! Проверьте наличие .NET 10 SDK и 4 Interop-DLL в KompasBatchExtractor\Libs\.
    pause
    exit /b %ERRORLEVEL%
)
echo.
echo Готово! Одиночный .exe собран в:
echo %~dp0KompasBatchExtractor\bin\Publish\SingleFile-SelfContained-x64\KompasBatchExtractor.exe
pause
