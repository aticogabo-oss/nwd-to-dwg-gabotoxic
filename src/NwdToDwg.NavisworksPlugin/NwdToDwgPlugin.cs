using System;
using System.Globalization;
using System.IO;
using System.Windows.Forms;
using Autodesk.Navisworks.Api;
using Autodesk.Navisworks.Api.Plugins;
using NwdToDwg.Core.Format;
using NwdToDwg.Core.Geometry;
using NwdToDwg.NavisworksPlugin.Extraction;
using NwdToDwg.NavisworksPlugin.UI;
using NwApp = Autodesk.Navisworks.Api.Application;

namespace NwdToDwg.NavisworksPlugin
{
    /// <summary>
    /// Ribbon Add-In inside Navisworks Manage 2026.
    /// </summary>
    [Plugin("NwdToDwg.Ribbon", "GABO",
        DisplayName = "NWD to DWG Gabotoxic",
        ToolTip = "Exporta modelos NWD/NWF/NWC a AutoCAD DWG en formato 3D Solid")]
    [RibbonLayout("NwdToDwgPlugin.xaml")]
    [RibbonTab("ID_Tab_NwdToDwg", DisplayName = "NWD to DWG Gabotoxic")]
    [Command("ID_Button_ExportDwg",
        DisplayName = "Exportar a\nDWG 3D Solid",
        Icon = "Resources\\export_16.png",
        LargeIcon = "Resources\\export_32.png",
        ToolTip = "Convierte la geometría 3D del modelo Navisworks en sólidos 3D reales de AutoCAD (.dwg)")]
    public sealed class NwdToDwgRibbonPlugin : CommandHandlerPlugin
    {
        public override CommandState CanExecuteCommand(string name)
        {
            return new CommandState(true);
        }

        public override int ExecuteCommand(string name, params string[] parameters)
        {
            if (name == "ID_Button_ExportDwg")
            {
                OpenExportDialog();
            }

            return 0;
        }

        internal static void OpenExportDialog()
        {
            try
            {
                Document? doc = NwApp.ActiveDocument;
                if (doc == null || doc.Models.Count == 0)
                {
                    MessageBox.Show(
                        "Abre primero un archivo .nwd / .nwf / .nwc en Navisworks.",
                        "NWD to DWG Gabotoxic",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                    return;
                }

                using var dlg = new ExportDialog(doc);
                dlg.ShowDialog();
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"Error al abrir NWD to DWG Gabotoxic:\n{ex.Message}",
                    "NWD to DWG Gabotoxic",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        }
    }

    /// <summary>
    /// Headless Add-In plugin invoked by the standalone CLI tool (nwd2dwg.exe) via
    /// NavisworksApplication.ExecuteAddInPlugin("NwdToDwg.Headless.GABO", args).
    /// Hidden from Tool Add-ins UI via AddInLocation.None.
    /// </summary>
    [Plugin("NwdToDwg.Headless", "GABO",
        DisplayName = "NWD to DWG Gabotoxic (Headless)")]
    [AddInPlugin(AddInLocation.None)]
    public sealed class NwdToDwgHeadlessPlugin : AddInPlugin
    {
        public override int Execute(params string[] parameters)
        {
            // If invoked interactively with no CLI parameters, open the export UI dialog instead of failing silently
            if (parameters == null || parameters.Length == 0)
            {
                NwdToDwgRibbonPlugin.OpenExportDialog();
                return 0;
            }

            // Expected parameters:
            // [0] output .nwdmesh path
            // [1] units (m|mm|cm|in|ft|auto)
            // [2] layerMode (layer|file|zero)
            // [3] fallbackMode (thicken|strict|bbox)
            // [4] scope (visible|all)
            // [5] detectPrimitives (true|false)
            // [6] optimizeCoplanar (true|false)
            // [7] thickenMeters (double, InvariantCulture)
            // [8] logFilePath (optional)
            string? logPath = parameters.Length > 8 ? parameters[8] : null;

            void Log(string msg)
            {
                if (!string.IsNullOrWhiteSpace(logPath))
                {
                    try { File.AppendAllText(logPath!, msg + Environment.NewLine); } catch { }
                }
            }

            try
            {
                if (string.IsNullOrWhiteSpace(parameters[0]))
                {
                    Log("ERROR: Falta ruta de salida .nwdmesh en parámetros.");
                    return 2;
                }

                string meshOutPath = parameters[0];
                Document? doc = NwApp.ActiveDocument;
                if (doc == null || doc.Models.Count == 0)
                {
                    Log("ERROR: No hay documento abierto en Navisworks.");
                    return 3;
                }

                var options = new ExportOptions
                {
                    TargetUnits = ParseUnits(parameters.Length > 1 ? parameters[1] : "auto", doc.Units),
                    LayerMode = ParseLayerMode(parameters.Length > 2 ? parameters[2] : "layer"),
                    FallbackMode = ParseFallbackMode(parameters.Length > 3 ? parameters[3] : "thicken"),
                    Scope = ParseScope(parameters.Length > 4 ? parameters[4] : "visible"),
                    DetectAnalyticPrimitives = !(parameters.Length > 5 && parameters[5].Equals("false", StringComparison.OrdinalIgnoreCase)),
                    OptimizeCoplanarFaces = !(parameters.Length > 6 && parameters[6].Equals("false", StringComparison.OrdinalIgnoreCase)),
                    ThickenThicknessMeters = parameters.Length > 7 && double.TryParse(parameters[7], NumberStyles.Float, CultureInfo.InvariantCulture, out double th)
                        ? th
                        : 0.002
                };

                options.SplitBySourceFile = false;
                string outDir = Path.GetDirectoryName(meshOutPath) ?? Path.GetTempPath();
                string baseName = Path.GetFileNameWithoutExtension(meshOutPath);
                var extRes = NavisGeometryExtractor.ExtractToDiskStreaming(doc, options, outDir, baseName, Log);
                Log($"EXTRACTION_OK: {extRes.TotalItemsExtracted} items -> {meshOutPath}");
                return 0;
            }
            catch (Exception ex)
            {
                Log($"EXTRACTION_ERROR: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
                return 1;
            }
        }

        private static ExtractionScope ParseScope(string s)
        {
            switch ((s ?? "visible").ToLowerInvariant())
            {
                case "all": return ExtractionScope.All;
                case "section": return ExtractionScope.SectionBox;
                default: return ExtractionScope.Visible;
            }
        }

        private static UnitSystem ParseUnits(string s, Units docUnits)
        {
            switch ((s ?? "auto").ToLowerInvariant())
            {
                case "mm": return UnitSystem.Millimeters;
                case "cm": return UnitSystem.Centimeters;
                case "m": return UnitSystem.Meters;
                case "in": return UnitSystem.Inches;
                case "ft": return UnitSystem.Feet;
                default: return NavisGeometryExtractor.MapNavisUnits(docUnits);
            }
        }

        private static LayerMode ParseLayerMode(string s)
        {
            switch ((s ?? "layer").ToLowerInvariant())
            {
                case "file": return LayerMode.SourceFile;
                case "zero": return LayerMode.SingleLayerZero;
                default: return LayerMode.NavisworksLayer;
            }
        }

        private static FallbackMode ParseFallbackMode(string s)
        {
            switch ((s ?? "thicken").ToLowerInvariant())
            {
                case "strict": return FallbackMode.StrictSolidOnly;
                case "bbox": return FallbackMode.BoundingBoxSolid;
                default: return FallbackMode.ThickenThenMesh;
            }
        }
    }
}
