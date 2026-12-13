param(
    [string]$Version = "1.0.1"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$distDir = Join-Path $root "dist"
$pkgName = "NWD_to_DWG_Gabotoxic_v$Version"
$stageDir = Join-Path $distDir $pkgName
$bundleDir = Join-Path $stageDir "NWDToDWGGabotoxic.bundle"
$contentsDir = Join-Path $bundleDir "Contents"
$workerDir = Join-Path $contentsDir "AcadWorker"
$zipPath = Join-Path $distDir "$pkgName.zip"

Write-Host "=== Empaquetando $pkgName ===" -ForegroundColor Cyan

# Ensure fresh Release build
dotnet build (Join-Path $root "NwdToDwgGabotoxic.sln") -c Release | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Error compilando NwdToDwgGabotoxic.sln" }

if (Test-Path $stageDir) { Remove-Item $stageDir -Recurse -Force }
if (Test-Path $zipPath)  { Remove-Item $zipPath -Force }

New-Item -ItemType Directory -Force -Path `
    (Join-Path $contentsDir "en-US"), `
    (Join-Path $contentsDir "es-ES"), `
    (Join-Path $contentsDir "Resources"), `
    (Join-Path $workerDir "net48"), `
    (Join-Path $workerDir "net8"), `
    (Join-Path $workerDir "net10") | Out-Null

# Bundle manifest & binaries
Copy-Item (Join-Path $root "PackageContents.xml") (Join-Path $bundleDir "PackageContents.xml") -Force

$nwOut = Join-Path $root "src\NwdToDwg.NavisworksPlugin\bin\Release\net48"
Copy-Item (Join-Path $nwOut "NwdToDwg.NavisworksPlugin.dll") $contentsDir -Force
Copy-Item (Join-Path $nwOut "NwdToDwg.Core.dll") $contentsDir -Force
Copy-Item (Join-Path $root "src\NwdToDwg.NavisworksPlugin\en-US\NwdToDwgPlugin.xaml") (Join-Path $contentsDir "en-US\NwdToDwgPlugin.xaml") -Force
Copy-Item (Join-Path $root "src\NwdToDwg.NavisworksPlugin\en-US\NwdToDwgPlugin.xaml") (Join-Path $contentsDir "es-ES\NwdToDwgPlugin.xaml") -Force
Copy-Item (Join-Path $root "src\NwdToDwg.NavisworksPlugin\Resources\export_16.png") (Join-Path $contentsDir "Resources\export_16.png") -Force
Copy-Item (Join-Path $root "src\NwdToDwg.NavisworksPlugin\Resources\export_32.png") (Join-Path $contentsDir "Resources\export_32.png") -Force

# Multi-version AutoCAD workers: 2021-2024 (net48), 2025-2026 (net8), 2027 (net10)
$ac48 = Join-Path $root "src\NwdToDwg.AcadWorker\bin\Release\net48"
Copy-Item (Join-Path $ac48 "NwdToDwg.AcadWorker.dll") (Join-Path $workerDir "net48") -Force
Copy-Item (Join-Path $ac48 "NwdToDwg.Core.dll") (Join-Path $workerDir "net48") -Force

$ac8 = Join-Path $root "src\NwdToDwg.AcadWorker\bin\Release\net8.0-windows"
Copy-Item (Join-Path $ac8 "NwdToDwg.AcadWorker.dll") (Join-Path $workerDir "net8") -Force
Copy-Item (Join-Path $ac8 "NwdToDwg.Core.dll") (Join-Path $workerDir "net8") -Force
if (Test-Path (Join-Path $ac8 "NwdToDwg.AcadWorker.deps.json")) {
    Copy-Item (Join-Path $ac8 "NwdToDwg.AcadWorker.deps.json") (Join-Path $workerDir "net8") -Force
}

$ac10 = Join-Path $root "src\NwdToDwg.AcadWorker\bin\Release\net10.0-windows"
Copy-Item (Join-Path $ac10 "NwdToDwg.AcadWorker.dll") (Join-Path $workerDir "net10") -Force
Copy-Item (Join-Path $ac10 "NwdToDwg.Core.dll") (Join-Path $workerDir "net10") -Force
if (Test-Path (Join-Path $ac10 "NwdToDwg.AcadWorker.deps.json")) {
    Copy-Item (Join-Path $ac10 "NwdToDwg.AcadWorker.deps.json") (Join-Path $workerDir "net10") -Force
}

$cliOut = Join-Path $root "src\NwdToDwg.Cli\bin\Release\net48"
Copy-Item (Join-Path $cliOut "nwd2dwg.exe") $contentsDir -Force
if (Test-Path (Join-Path $cliOut "nwd2dwg.exe.config")) {
    Copy-Item (Join-Path $cliOut "nwd2dwg.exe.config") $contentsDir -Force
}

# Docs & License inside the release ZIP
Copy-Item (Join-Path $root "docs\Manual_NWD_to_DWG_Gabotoxic.pdf") $stageDir -Force
Copy-Item (Join-Path $root "docs\Manual_NWD_to_DWG_Gabotoxic.html") $stageDir -Force
Copy-Item (Join-Path $root "docs\LEEME_INSTRUCTIVO.txt") $stageDir -Force
Copy-Item (Join-Path $root "LICENSE") $stageDir -Force

# Standalone 1-click installer for end users (NO .NET SDK required + auto Unblock-File!)
$installBat = @'
@echo off
setlocal
chcp 65001 >nul

set "SRC_BUNDLE=%~dp0NWDToDWGGabotoxic.bundle"
set "OLD_BUNDLE=%APPDATA%\Autodesk\ApplicationPlugins\NwdToDwgSolid.bundle"
set "DST_BUNDLE=%APPDATA%\Autodesk\ApplicationPlugins\NWDToDWGGabotoxic.bundle"

echo ============================================================
echo   Instalador: NWD to DWG Gabotoxic (Navisworks 2025-2027)
echo ============================================================
echo.

if not exist "%SRC_BUNDLE%\PackageContents.xml" (
    echo [ERROR] No se encontro la carpeta NWDToDWGGabotoxic.bundle junto a este instalador.
    echo         Asegurate de DESCOMPRIMIR todo el archivo .zip antes de ejecutarlo.
    echo.
    pause
    exit /b 1
)

tasklist /FI "IMAGENAME eq Roamer.exe" 2>NUL | find /I "Roamer.exe" >NUL
if not errorlevel 1 (
    echo [AVISO] Autodesk Navisworks (Roamer.exe^) esta abierto.
    echo         Cierra Navisworks primero y vuelve a ejecutar este instalador.
    echo.
    pause
    exit /b 1
)

if exist "%OLD_BUNDLE%" rmdir /s /q "%OLD_BUNDLE%"
if exist "%DST_BUNDLE%" rmdir /s /q "%DST_BUNDLE%"

xcopy "%SRC_BUNDLE%" "%DST_BUNDLE%\" /E /I /Y /Q >nul
if errorlevel 1 (
    echo [ERROR] No se pudieron copiar los archivos a %DST_BUNDLE%.
    pause
    exit /b 1
)

echo Desbloqueando librerias descargadas de internet...
powershell -NoProfile -ExecutionPolicy Bypass -Command "Get-ChildItem -LiteralPath '%DST_BUNDLE%' -Recurse -File | Unblock-File -ErrorAction SilentlyContinue" >nul 2>&1

echo.
echo [OK] NWD to DWG Gabotoxic instalado correctamente en:
echo      %DST_BUNDLE%
echo.
echo Ahora abre Autodesk Navisworks 2025, 2026 o 2027 y busca la pestana:
echo      "NWD to DWG Gabotoxic" -^> "Exportar a DWG 3D Solid"
echo.
echo Tambien tienes el instructivo completo en Manual_NWD_to_DWG_Gabotoxic.pdf
echo.
pause
endlocal
'@

$uninstallBat = @'
@echo off
setlocal
chcp 65001 >nul

set "DST_BUNDLE=%APPDATA%\Autodesk\ApplicationPlugins\NWDToDWGGabotoxic.bundle"
set "OLD_BUNDLE=%APPDATA%\Autodesk\ApplicationPlugins\NwdToDwgSolid.bundle"

echo ============================================================
echo   Desinstalador: NWD to DWG Gabotoxic
echo ============================================================
echo.

tasklist /FI "IMAGENAME eq Roamer.exe" 2>NUL | find /I "Roamer.exe" >NUL
if not errorlevel 1 (
    echo [AVISO] Cierra Autodesk Navisworks antes de desinstalar.
    pause
    exit /b 1
)

if exist "%DST_BUNDLE%" (
    rmdir /s /q "%DST_BUNDLE%"
    echo [OK] Plugin desinstalado: %DST_BUNDLE%
) else (
    echo El plugin no estaba instalado.
)

if exist "%OLD_BUNDLE%" rmdir /s /q "%OLD_BUNDLE%"
echo.
pause
endlocal
'@

[System.IO.File]::WriteAllText((Join-Path $stageDir "Instalar_NWD_to_DWG_Gabotoxic.bat"), $installBat, (New-Object System.Text.UTF8Encoding($false)))
[System.IO.File]::WriteAllText((Join-Path $stageDir "Desinstalar_NWD_to_DWG_Gabotoxic.bat"), $uninstallBat, (New-Object System.Text.UTF8Encoding($false)))

Compress-Archive -Path $stageDir -DestinationPath $zipPath -CompressionLevel Optimal
$fi = Get-Item $zipPath
Write-Host "[OK] Paquete generado: $($fi.FullName) ($([math]::Round($fi.Length / 1KB, 1)) KB)" -ForegroundColor Green
