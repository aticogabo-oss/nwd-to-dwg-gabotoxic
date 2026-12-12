@echo off
setlocal
chcp 65001 >nul

set "BUNDLE=%APPDATA%\Autodesk\ApplicationPlugins\NWDToDWGGabotoxic.bundle"
set "OLD_BUNDLE=%APPDATA%\Autodesk\ApplicationPlugins\NwdToDwgSolid.bundle"

if exist "%BUNDLE%" (
    rmdir /s /q "%BUNDLE%"
    echo [OK] Plugin desinstalado: %BUNDLE%
) else (
    echo El plugin no estaba instalado en %BUNDLE%.
)

if exist "%OLD_BUNDLE%" (
    rmdir /s /q "%OLD_BUNDLE%"
    echo [OK] Bundle anterior eliminado: %OLD_BUNDLE%
)
endlocal
