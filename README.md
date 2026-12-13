# NWD to DWG Gabotoxic

Plugin nativo para **Autodesk Navisworks Manage/Simulate (2025–2027)** + herramienta **CLI independiente (`nwd2dwg.exe`)** que convierte modelos 3D `.nwd` / `.nwf` / `.nwc` en archivos **AutoCAD `.dwg` con entidades `3D Solid` (`AcDb3dSolid`) reales**, usando el motor sólido ACIS/ASM nativo de **AutoCAD (2025–2027)** en segundo plano (`accoreconsole.exe`).

---

## Arquitectura del motor de sólidos 3D

Los archivos `.nwd` de Navisworks almacenan geometría facetada (mallas trianguladas). Para reconstruir sólidos 3D reales (`AcDb3dSolid`) con volumen, operaciones booleanas (`UNION`/`SUBTRACT`), cortes y `FLATSHOT` en AutoCAD, el pipeline ejecuta 4 etapas:

1. **Extracción desde Navisworks (`NwdToDwg.NavisworksPlugin`, `.NET 4.8`)**
   - Extrae triángulos mediante la API COM (`InwSimplePrimitivesCB`) aplicando transformaciones mundo (`GetLocalToWorldMatrix`), corrigiendo espejos (determinante negativo) y convirtiendo unidades automáticamente.
   - Conserva **capas de Navisworks** (o archivo fuente), **colores RGB verdaderos**, **transparencia** y **metadatos en XData** (`NWD2DWG`).
2. **Reparación topológica de mallas (`NwdToDwg.Core`, `.NET Standard 2.0`)**
   - Soldadura espacial de vértices duplicados, eliminación de triángulos degenerados/duplicados, separación de cuerpos desconectados, orientación consistente de normales (volumen positivo hacia afuera) y **cierre automático de huecos** (ear-clipping).
3. **Detección de primitivas analíticas (`PrimitiveDetector`)**
   - Identifica matemáticamente cajas orientadas y cilindros/conos (tuberías, columnas, tanques, reductores) dentro de tolerancia estricta para crear **`Solid3d` analíticos suaves sin facetado** (`CreateBox` / `CreateFrustum`).
4. **Construcción nativa en AutoCAD Core Console (`NwdToDwg.AcadWorker`, `.NET 10`)**
   - Mallas cerradas → `SubDMesh.ConvertToSolid(false, optimize)` (fusionando caras coplanares para caras planas limpias).
   - Mallas abiertas manifold → `Surface.Thicken(espesor)` para convertirlas en `Solid3d` con espesor configurable (o respaldo controlado en `SubDMesh` en capa `NWD_FALLBACK_MESH` + reporte JSON).
   - Guarda un `.dwg` nativo compatible con AutoCAD 2018–2027 (`AC1032`).

---

## Requisitos

- **Autodesk Navisworks Manage o Simulate 2025 / 2026 / 2027**
- **Autodesk AutoCAD 2025 / 2026 / 2027** (usa `accoreconsole.exe` sin abrir la interfaz de AutoCAD)
- Para compilar desde código fuente: **.NET SDK** con soporte para `net48` y `net10.0-windows`

---

## Instalación del plugin en Navisworks

1. Ejecuta `scripts\Instalar_NWD_to_DWG_Gabotoxic.bat`.
2. Abre o reinicia **Navisworks Manage 2026**.
3. Verás la pestaña **`NWD to DWG Gabotoxic`** en el Ribbon con el botón **`Exportar a DWG 3D Solid`**.

Para desinstalarlo, ejecuta `scripts\Desinstalar_NWD_to_DWG_Gabotoxic.bat`.

---

## Uso por línea de comandos (CLI independiente)

Una vez instalado el bundle, puedes convertir archivos `.nwd` sin abrir la interfaz de Navisworks:

```powershell
"%APPDATA%\Autodesk\ApplicationPlugins\NWDToDWGGabotoxic.bundle\Contents\nwd2dwg.exe" "C:\ruta\modelo.nwd" "C:\ruta\modelo_3DSolid.dwg"
```

### Opciones CLI

| Opción | Descripción | Por defecto |
|---|---|---|
| `--units <auto\|m\|mm\|cm\|in\|ft>` | Unidades del DWG resultante | `auto` (igual al NWD) |
| `--layers <layer\|file\|zero>` | Capas por capa Navisworks, archivo fuente o capa `0` | `layer` |
| `--fallback <thicken\|strict\|bbox>` | Manejo de mallas abiertas (`thicken` → `SubDMesh`, solo sólidos o caja envolvente) | `thicken` |
| `--thicken-mm <mm>` | Espesor aplicado a superficies abiertas (en mm) | `2.0` |
| `--scope <visible\|all\|section>` | Exportar visibles, todos o solo dentro de la Caja de Sección activa | `visible` |
| `--workers <0\|1\|2\|4\|6>` | Procesos AutoCAD `accoreconsole.exe` en paralelo (`0` = automático) | `0` |
| `--no-primitives` | Desactivar reconstrucción analítica de cajas y cilindros | *(activado)* |
| `--no-optimize` | No fusionar caras coplanares al convertir mallas | *(activado)* |
| `--acad <ruta>` | Ruta explícita a `accoreconsole.exe` | *(autodetección)* |

---

## Compilación y pruebas

```powershell
dotnet build NwdToDwgGabotoxic.sln -c Release
dotnet run --project tests\NwdToDwg.Tests\NwdToDwg.Tests.csproj -c Release
```
