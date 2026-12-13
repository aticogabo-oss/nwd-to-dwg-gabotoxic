@echo off
setlocal
chcp 65001 >nul

set "ROOT=%~dp0.."
set "OLD_BUNDLE=%APPDATA%\Autodesk\ApplicationPlugins\NwdToDwgSolid.bundle"
set "BUNDLE=%APPDATA%\Autodesk\ApplicationPlugins\NWDToDWGGabotoxic.bundle"
set "CONTENTS=%BUNDLE%\Contents"
set "WORKER=%CONTENTS%\AcadWorker"

echo ========================================================
echo  Instalando NWD to DWG Gabotoxic (Navisworks 2025-2027)
echo ========================================================

tasklist /FI "IMAGENAME eq Roamer.exe" 2>NUL | find /I "Roamer.exe" >NUL
if not errorlevel 1 (
    echo [AVISO] Navisworks (Roamer.exe^) esta abierto y bloquea las DLL del plugin.
    echo         Cierra Navisworks primero y vuelve a ejecutar este instalador.
    pause
    exit /b 1
)

if not exist "%ROOT%\src\NwdToDwg.NavisworksPlugin\bin\Release\net48\NwdToDwg.NavisworksPlugin.dll" (
    echo Compilando solucion en Release...
    dotnet build "%ROOT%\NwdToDwgGabotoxic.sln" -c Release
    if errorlevel 1 (
        echo [ERROR] Fallo la compilacion.
        exit /b 1
    )
)

if exist "%OLD_BUNDLE%" rmdir /s /q "%OLD_BUNDLE%"
if exist "%BUNDLE%" rmdir /s /q "%BUNDLE%"
if not exist "%CONTENTS%\en-US" mkdir "%CONTENTS%\en-US" || exit /b 1
if not exist "%CONTENTS%\es-ES" mkdir "%CONTENTS%\es-ES" || exit /b 1
if not exist "%CONTENTS%\Resources" mkdir "%CONTENTS%\Resources" || exit /b 1
if not exist "%WORKER%\net48" mkdir "%WORKER%\net48" || exit /b 1
if not exist "%WORKER%\net8" mkdir "%WORKER%\net8" || exit /b 1
if not exist "%WORKER%\net10" mkdir "%WORKER%\net10" || exit /b 1

copy /y "%ROOT%\PackageContents.xml" "%BUNDLE%\PackageContents.xml" >nul || exit /b 1

copy /y "%ROOT%\src\NwdToDwg.NavisworksPlugin\bin\Release\net48\NwdToDwg.NavisworksPlugin.dll" "%CONTENTS%\" >nul || exit /b 1
copy /y "%ROOT%\src\NwdToDwg.NavisworksPlugin\bin\Release\net48\NwdToDwg.Core.dll" "%CONTENTS%\" >nul || exit /b 1
copy /y "%ROOT%\src\NwdToDwg.NavisworksPlugin\en-US\NwdToDwgPlugin.xaml" "%CONTENTS%\en-US\NwdToDwgPlugin.xaml" >nul || exit /b 1
copy /y "%ROOT%\src\NwdToDwg.NavisworksPlugin\en-US\NwdToDwgPlugin.xaml" "%CONTENTS%\es-ES\NwdToDwgPlugin.xaml" >nul || exit /b 1
copy /y "%ROOT%\src\NwdToDwg.NavisworksPlugin\Resources\export_16.png" "%CONTENTS%\Resources\export_16.png" >nul || exit /b 1
copy /y "%ROOT%\src\NwdToDwg.NavisworksPlugin\Resources\export_32.png" "%CONTENTS%\Resources\export_32.png" >nul || exit /b 1

copy /y "%ROOT%\src\NwdToDwg.AcadWorker\bin\Release\net48\NwdToDwg.AcadWorker.dll" "%WORKER%\net48\" >nul || exit /b 1
copy /y "%ROOT%\src\NwdToDwg.AcadWorker\bin\Release\net48\NwdToDwg.Core.dll" "%WORKER%\net48\" >nul || exit /b 1

copy /y "%ROOT%\src\NwdToDwg.AcadWorker\bin\Release\net8.0-windows\NwdToDwg.AcadWorker.dll" "%WORKER%\net8\" >nul || exit /b 1
copy /y "%ROOT%\src\NwdToDwg.AcadWorker\bin\Release\net8.0-windows\NwdToDwg.Core.dll" "%WORKER%\net8\" >nul || exit /b 1
if exist "%ROOT%\src\NwdToDwg.AcadWorker\bin\Release\net8.0-windows\NwdToDwg.AcadWorker.deps.json" (
    copy /y "%ROOT%\src\NwdToDwg.AcadWorker\bin\Release\net8.0-windows\NwdToDwg.AcadWorker.deps.json" "%WORKER%\net8\" >nul || exit /b 1
)

copy /y "%ROOT%\src\NwdToDwg.AcadWorker\bin\Release\net10.0-windows\NwdToDwg.AcadWorker.dll" "%WORKER%\net10\" >nul || exit /b 1
copy /y "%ROOT%\src\NwdToDwg.AcadWorker\bin\Release\net10.0-windows\NwdToDwg.Core.dll" "%WORKER%\net10\" >nul || exit /b 1
if exist "%ROOT%\src\NwdToDwg.AcadWorker\bin\Release\net10.0-windows\NwdToDwg.AcadWorker.deps.json" (
    copy /y "%ROOT%\src\NwdToDwg.AcadWorker\bin\Release\net10.0-windows\NwdToDwg.AcadWorker.deps.json" "%WORKER%\net10\" >nul || exit /b 1
)

copy /y "%ROOT%\src\NwdToDwg.Cli\bin\Release\net48\nwd2dwg.exe" "%CONTENTS%\" >nul || exit /b 1
if exist "%ROOT%\src\NwdToDwg.Cli\bin\Release\net48\nwd2dwg.exe.config" (
    copy /y "%ROOT%\src\NwdToDwg.Cli\bin\Release\net48\nwd2dwg.exe.config" "%CONTENTS%\" >nul
)

echo.
echo [OK] Plugin instalado en:
echo      %BUNDLE%
echo.
echo CLI disponible en:
echo      %CONTENTS%\nwd2dwg.exe
echo.
echo Abre Navisworks para ver la pestana "NWD to DWG Gabotoxic".
endlocal
