# NWD to DWG Gabotoxic

Plugin nativo y gratuito para **Autodesk Navisworks Manage y Simulate (2025, 2026 y 2027)** + herramienta **CLI independiente (`nwd2dwg.exe`)** que exporta modelos 3D `.nwd` / `.nwf` / `.nwc` a **AutoCAD `.dwg` en formato `3D Solid` (`AcDb3dSolid`) real**, usando el motor sólido nativo ACIS/ASM de **AutoCAD (2025–2027)** en segundo plano (`accoreconsole.exe`).

---

## Descarga directa (para usuarios)

1. Ve a la sección de [**Última versión (Releases)**](https://github.com/aticogabo-oss/nwd-to-dwg-gabotoxic/releases/latest) o descarga directamente el paquete completo:
   - [**Descargar `NWD_to_DWG_Gabotoxic_v1.0.1.zip`**](https://github.com/aticogabo-oss/nwd-to-dwg-gabotoxic/releases/latest/download/NWD_to_DWG_Gabotoxic_v1.0.1.zip)
   - Incluye: plugin precompilado para Navisworks 2025–2027, motor AutoCAD 3D Solid, CLI `nwd2dwg.exe`, instalador/desinstalador 1-clic y **manual instructivo paso a paso en PDF, HTML y TXT**.
2. **Descomprime** todo el `.zip` en una carpeta local (no lo ejecutes desde adentro del ZIP).
3. **Cierra Navisworks** y haz doble clic en **`Instalar_NWD_to_DWG_Gabotoxic.bat`**.
4. **Abre Navisworks 2025, 2026 o 2027**: verás la pestaña **`NWD to DWG Gabotoxic`** → botón **`Exportar a DWG 3D Solid`**.

> **Manual de instalación y uso completo (PDF):** [`docs/Manual_NWD_to_DWG_Gabotoxic.pdf`](docs/Manual_NWD_to_DWG_Gabotoxic.pdf) · Versión web: [`docs/Manual_NWD_to_DWG_Gabotoxic.html`](docs/Manual_NWD_to_DWG_Gabotoxic.html) · Guía rápida: [`docs/LEEME_INSTRUCTIVO.txt`](docs/LEEME_INSTRUCTIVO.txt)

---

## Características principales

- **`3D Solid` (`AcDb3dSolid`) reales en AutoCAD:** genera sólidos con volumen real, compatibles con `UNION`, `SUBTRACT`, cortes, secciones y `FLATSHOT` (guardados en formato DWG nativo 2018–2027 `AC1032`).
- **Detección analítica de cajas y tuberías/cilindros:** reconstruye cajas orientadas y cilindros/conos como sólidos ACIS suaves sin facetado (`CreateBox` / `CreateFrustum`).
- **Reparación automática de mallas:** soldadura espacial, eliminación de caras degeneradas/duplicadas, orientación de normales hacia afuera y cierre automático de huecos por ear-clipping.
- **Precisión exacta en coordenadas UTM:** centra automáticamente cada cuerpo en `(0,0,0)` antes de construir el sólido ACIS y lo devuelve a su coordenada UTM exacta (ideal para proyectos de minería e industria en milímetros o metros).
- **Optimizado para modelos pesados de mina (baja RAM + anti-cuelgues):**
  - **Recorte automático por Caja de Sección activa** con poda rápida de subárboles.
  - **Instanciado nativo de Navisworks (`InstanceGroups`)** + caché de clonado `Solid3d.Clone()`.
  - **Extracción en streaming directo a disco** (`< 15 MB` de RAM dentro de Navisworks) y micro-lotes en AutoCAD con control automático de RAM libre + watchdog anti-bloqueo.
  - **División automática en múltiples DWG** (1 archivo `.dwg` liviano por archivo fuente / disciplina).
- **Conserva organización visual:** capas de Navisworks (o archivo fuente), colores **RGB verdaderos**, transparencia y metadatos en XData (`NWD2DWG`).
- **100 % local y gratuito (Licencia MIT):** no sube modelos a la nube ni requiere licencias adicionales.

---

## Requisitos

- **Windows 10 / 11 (64 bits)**
- **Autodesk Navisworks Manage o Simulate 2025, 2026 o 2027**
- **Autodesk AutoCAD 2021, 2022, 2023, 2024, 2025, 2026 o 2027** (en español, inglés o cualquier idioma; usa `accoreconsole.exe` en segundo plano)

---

## Uso por línea de comandos (CLI sin abrir Navisworks)

Una vez instalado el plugin, también puedes exportar directamente desde PowerShell (recomendado en equipos con 16 GB de RAM para liberar toda la memoria):

```powershell
& "$env:APPDATA\Autodesk\ApplicationPlugins\NWDToDWGGabotoxic.bundle\Contents\nwd2dwg.exe" "C:\ruta\modelo.nwd" "C:\ruta\modelo_3DSolid.dwg"
```

| Opción | Descripción | Por defecto |
|---|---|---|
| `--units <auto\|m\|mm\|cm\|in\|ft>` | Unidades del DWG resultante | `auto` (igual al NWD) |
| `--layers <layer\|file\|zero>` | Capas por capa Navisworks, archivo fuente o capa `0` | `layer` |
| `--fallback <thicken\|strict\|bbox>` | Manejo de mallas abiertas/complejas | `thicken` |
| `--thicken-mm <mm>` | Espesor aplicado a superficies abiertas (en mm) | `2.0` |
| `--scope <visible\|all\|section>` | Exportar visibles, todos o solo dentro de la Caja de Sección activa | `visible` |
| `--workers <0\|1\|2\|4>` | Procesos AutoCAD en paralelo (`0` = automático según RAM libre) | `0` |

---

## Compilar desde código fuente (para desarrolladores)

```powershell
dotnet build NwdToDwgGabotoxic.sln -c Release
dotnet run --project tests\NwdToDwg.Tests\NwdToDwg.Tests.csproj -c Release
powershell -ExecutionPolicy Bypass -File scripts\Empaquetar_Release.ps1 -Version 1.0.0
```

---

## Mantenimiento y Licencia

- **Autor y mantenedor:** [@aticogabo-oss](https://github.com/aticogabo-oss)
- **Licencia:** MIT — ver [LICENSE](LICENSE).
