@echo off
rem Builds DownloadGuard.exe with the C# compiler that ships with .NET Framework 4.x.
rem No Visual Studio or SDK needed.
setlocal
cd /d "%~dp0"

set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
    echo Could not find csc.exe. Install or enable .NET Framework 4.8.
    exit /b 1
)

set "ICON="
if exist app.ico set "ICON=/win32icon:app.ico"

"%CSC%" /nologo /target:winexe /optimize+ /platform:anycpu %ICON% ^
    /out:DownloadGuard.exe ^
    /reference:System.dll /reference:System.Core.dll ^
    /reference:System.Drawing.dll /reference:System.Windows.Forms.dll ^
    DownloadGuard.cs
if errorlevel 1 (
    echo.
    echo Build FAILED.
    exit /b 1
)

echo Built DownloadGuard.exe
endlocal
