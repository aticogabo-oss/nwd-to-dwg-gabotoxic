using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace NwdToDwg.Core.Format
{
    public sealed class ConversionReport
    {
        public string SourceNwdPath { get; set; } = string.Empty;
        public string OutputDwgPath { get; set; } = string.Empty;
        public string TargetUnits { get; set; } = string.Empty;
        public int InputItems { get; set; }
        public int TotalShellsProcessed { get; set; }
        public int AnalyticBoxSolids { get; set; }
        public int AnalyticCylinderSolids { get; set; }
        public int MeshConvertedSolids { get; set; }
        public int ClonedSolids { get; set; }
        public int ThickenedSolids { get; set; }
        public int BoundingBoxSolids { get; set; }
        public int FallbackMeshes { get; set; }
        public int SkippedShells { get; set; }
        public int FailedShells { get; set; }
        public int HolesFilled { get; set; }
        public int LayersCreated { get; set; }
        public double ElapsedSeconds { get; set; }
        public List<string> Warnings { get; set; } = new List<string>();

        public int TotalSolids3D =>
            AnalyticBoxSolids +
            AnalyticCylinderSolids +
            MeshConvertedSolids +
            ClonedSolids +
            ThickenedSolids +
            BoundingBoxSolids;

        public double SolidSuccessRate =>
            TotalShellsProcessed == 0 ? 0.0 : (100.0 * TotalSolids3D / TotalShellsProcessed);

        public string ToHumanSummary()
        {
            var sb = new StringBuilder();
            sb.AppendLine("=== NWD to DWG Gabotoxic — Reporte de Exportación 3D Solid ===");
            sb.AppendLine($"Origen NWD:             {SourceNwdPath}");
            sb.AppendLine($"Destino DWG:            {OutputDwgPath}");
            sb.AppendLine($"Unidades DWG:           {TargetUnits}");
            sb.AppendLine($"Elementos leídos:       {InputItems}");
            sb.AppendLine($"Cuerpos procesados:     {TotalShellsProcessed}");
            sb.AppendLine($"-------------------------------------------------");
            sb.AppendLine($"TOTAL 3D SOLIDS:        {TotalSolids3D} ({SolidSuccessRate:F1}%)");
            sb.AppendLine($"  • Cajas analíticas:   {AnalyticBoxSolids}");
            sb.AppendLine($"  • Cilindros/Conos:    {AnalyticCylinderSolids}");
            sb.AppendLine($"  • Mallas → 3D Solid:  {MeshConvertedSolids}");
            sb.AppendLine($"  • Clonados (caché):   {ClonedSolids}");
            sb.AppendLine($"  • Espesor (Thicken):  {ThickenedSolids}");
            sb.AppendLine($"  • Bounding Box Solid: {BoundingBoxSolids}");
            sb.AppendLine($"Mallas de respaldo:     {FallbackMeshes}");
            sb.AppendLine($"Omitidos / Fallidos:    {SkippedShells} / {FailedShells}");
            sb.AppendLine($"Huecos cerrados auto.:  {HolesFilled}");
            sb.AppendLine($"Capas creadas:          {LayersCreated}");
            sb.AppendLine($"Tiempo total:           {ElapsedSeconds:F2} s");
            if (Warnings.Count > 0)
            {
                sb.AppendLine($"Advertencias ({Warnings.Count}):");
                int show = Math.Min(Warnings.Count, 15);
                for (int i = 0; i < show; i++)
                    sb.AppendLine($"  - {Warnings[i]}");
                if (Warnings.Count > show)
                    sb.AppendLine($"  ... y {Warnings.Count - show} más.");
            }
            return sb.ToString();
        }

        public void WriteJsonToFile(string filePath)
        {
            var sb = new StringBuilder();
            sb.AppendLine("{");
            sb.AppendLine($"  \"sourceNwdPath\": \"{Escape(SourceNwdPath)}\",");
            sb.AppendLine($"  \"outputDwgPath\": \"{Escape(OutputDwgPath)}\",");
            sb.AppendLine($"  \"targetUnits\": \"{Escape(TargetUnits)}\",");
            sb.AppendLine($"  \"inputItems\": {InputItems},");
            sb.AppendLine($"  \"totalShellsProcessed\": {TotalShellsProcessed},");
            sb.AppendLine($"  \"totalSolids3D\": {TotalSolids3D},");
            sb.AppendLine($"  \"solidSuccessRatePercent\": {SolidSuccessRate.ToString("F2", CultureInfo.InvariantCulture)},");
            sb.AppendLine($"  \"analyticBoxSolids\": {AnalyticBoxSolids},");
            sb.AppendLine($"  \"analyticCylinderSolids\": {AnalyticCylinderSolids},");
            sb.AppendLine($"  \"meshConvertedSolids\": {MeshConvertedSolids},");
            sb.AppendLine($"  \"clonedSolids\": {ClonedSolids},");
            sb.AppendLine($"  \"thickenedSolids\": {ThickenedSolids},");
            sb.AppendLine($"  \"boundingBoxSolids\": {BoundingBoxSolids},");
            sb.AppendLine($"  \"fallbackMeshes\": {FallbackMeshes},");
            sb.AppendLine($"  \"skippedShells\": {SkippedShells},");
            sb.AppendLine($"  \"failedShells\": {FailedShells},");
            sb.AppendLine($"  \"holesFilled\": {HolesFilled},");
            sb.AppendLine($"  \"layersCreated\": {LayersCreated},");
            sb.AppendLine($"  \"elapsedSeconds\": {ElapsedSeconds.ToString("F3", CultureInfo.InvariantCulture)},");
            sb.Append("  \"warnings\": [");
            for (int i = 0; i < Warnings.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append($"\"{Escape(Warnings[i])}\"");
            }
            sb.AppendLine("]");
            sb.AppendLine("}");
            File.WriteAllText(filePath, sb.ToString(), Encoding.UTF8);
        }

        private static string Escape(string s) =>
            (s ?? string.Empty).Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "").Replace("\n", "\\n");
    }
}
