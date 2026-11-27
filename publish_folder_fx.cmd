@echo off
chcp 65001 >nul
echo Публикация KompasBatchExtractor 2.0.1 (WinUI 3 + .NET 10, компактная папка, зависимая от .NET 10 и Windows App Runtime)...
dotnet publish "%~dp0KompasBatchExtractor\KompasBatchExtractor.csproj" -p:PublishProfile=Folder-FrameworkDependent-x64
if %ERRORLEVEL% neq 0 (
    echo.
    echo Ошибка публикации! Проверьте наличие .NET 10 SDK и 4 Interop-DLL в KompasBatchExtractor\Libs\.
    pause
    exit /b %ERRORLEVEL%
)
echo.
echo Готово! Сборка сохранена в:
echo %~dp0KompasBatchExtractor\bin\Publish\Folder-FrameworkDependent-x64\
pause
