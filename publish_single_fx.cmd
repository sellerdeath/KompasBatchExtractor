@echo off
chcp 65001 >nul
echo Публикация KompasBatchExtractor 1.5.9 (один .exe, зависимый от .NET 8 x64)...
dotnet publish "%~dp0KompasBatchExtractor\KompasBatchExtractor.csproj" -p:PublishProfile=SingleFile-FrameworkDependent-x64
if %ERRORLEVEL% neq 0 (
    echo.
    echo Ошибка публикации! Проверьте наличие .NET 8 SDK.
    pause
    exit /b %ERRORLEVEL%
)
echo.
echo Готово! Файл собран в:
echo %~dp0KompasBatchExtractor\bin\Publish\SingleFile-FrameworkDependent-x64\KompasBatchExtractor.exe
pause
