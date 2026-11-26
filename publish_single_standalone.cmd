@echo off
chcp 65001 >nul
echo Публикация KompasBatchExtractor 1.5.9 (один автономный .exe, без установки .NET 8)...
dotnet publish "%~dp0KompasBatchExtractor\KompasBatchExtractor.csproj" -p:PublishProfile=SingleFile-SelfContained-x64
if %ERRORLEVEL% neq 0 (
    echo.
    echo Ошибка публикации! Проверьте наличие .NET 8 SDK.
    pause
    exit /b %ERRORLEVEL%
)
echo.
echo Готово! Файл собран в:
echo %~dp0KompasBatchExtractor\bin\Publish\SingleFile-SelfContained-x64\KompasBatchExtractor.exe
pause
