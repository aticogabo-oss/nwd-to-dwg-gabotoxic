using System;
using System.Collections.Generic;
using System.Text;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using NwdToDwg.Core.Geometry;

namespace NwdToDwg.AcadWorker
{
    public sealed class LayerManager
    {
        public const string XDataAppName = "NWD2DWG";

        private readonly Dictionary<string, string> _createdLayers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private bool _regAppRegistered;

        public int LayersCreated => _createdLayers.Count;

        public string ResolveLayerName(ExtractedItem item, ExportOptions options, bool isFallbackMesh)
        {
            if (isFallbackMesh)
            {
                string fb = string.IsNullOrWhiteSpace(options.FallbackLayerName)
                    ? "NWD_FALLBACK_MESH"
                    : options.FallbackLayerName;
                return SanitizeLayerName(fb);
            }

            return options.LayerMode switch
            {
                LayerMode.SingleLayerZero => "0",
                LayerMode.SourceFile => SanitizeLayerName(
                    string.IsNullOrWhiteSpace(item.SourceFileName) ? "NWD_MODEL" : item.SourceFileName),
                _ => SanitizeLayerName(
                    string.IsNullOrWhiteSpace(item.LayerName) ? "0" : item.LayerName)
            };
        }

        public string EnsureLayer(Database db, Transaction tr, string rawName, ColorRgba? defaultColor = null)
        {
            string name = SanitizeLayerName(rawName);
            if (string.Equals(name, "0", StringComparison.OrdinalIgnoreCase))
                return "0";

            if (_createdLayers.TryGetValue(name, out string? cached))
                return cached;

            var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
            if (!lt.Has(name))
            {
                lt.UpgradeOpen();
                var ltr = new LayerTableRecord
                {
                    Name = name,
                    Color = defaultColor.HasValue
                        ? Color.FromRgb(defaultColor.Value.R, defaultColor.Value.G, defaultColor.Value.B)
                        : Color.FromColorIndex(ColorMethod.ByAci, 7)
                };
                lt.Add(ltr);
                tr.AddNewlyCreatedDBObject(ltr, true);
            }

            _createdLayers[name] = name;
            return name;
        }

        public void ApplyStylingAndMetadata(
            Database db,
            Transaction tr,
            Entity entity,
            ExtractedItem item,
            ExportOptions options,
            bool isFallbackMesh)
        {
            string targetLayer = ResolveLayerName(item, options, isFallbackMesh);
            entity.Layer = EnsureLayer(db, tr, targetLayer, item.Color);
            entity.Color = Color.FromRgb(item.Color.R, item.Color.G, item.Color.B);

            if (item.Color.A < 250)
            {
                byte alpha = Math.Max((byte)25, item.Color.A);
                entity.Transparency = new Transparency(alpha);
            }

            if (options.WriteXData)
            {
                EnsureRegApp(db, tr);
                using var rb = new ResultBuffer(
                    new TypedValue((int)DxfCode.ExtendedDataRegAppName, XDataAppName),
                    new TypedValue((int)DxfCode.ExtendedDataAsciiString, Truncate(item.Name, 250)),
                    new TypedValue((int)DxfCode.ExtendedDataAsciiString, Truncate(item.HierarchyPath, 250)),
                    new TypedValue((int)DxfCode.ExtendedDataAsciiString, Truncate(item.SourceFileName, 250)),
                    new TypedValue((int)DxfCode.ExtendedDataAsciiString, Truncate(item.Id, 250)));
                entity.XData = rb;
            }
        }

        private void EnsureRegApp(Database db, Transaction tr)
        {
            if (_regAppRegistered) return;
            var rat = (RegAppTable)tr.GetObject(db.RegAppTableId, OpenMode.ForRead);
            if (!rat.Has(XDataAppName))
            {
                rat.UpgradeOpen();
                var record = new RegAppTableRecord { Name = XDataAppName };
                rat.Add(record);
                tr.AddNewlyCreatedDBObject(record, true);
            }
            _regAppRegistered = true;
        }

        public static string SanitizeLayerName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return "0";

            var sb = new StringBuilder(raw.Length);
            foreach (char ch in raw.Trim())
            {
                if (ch < 32 || "<>/\\\":;?*|,=`".IndexOf(ch) >= 0)
                    sb.Append('_');
                else
                    sb.Append(ch);
            }

            string clean = sb.ToString().Trim('_', ' ');
            if (string.IsNullOrEmpty(clean)) return "NWD_LAYER";
            if (clean.Length > 200) clean = clean.Substring(0, 200);
            return clean;
        }

        private static string Truncate(string? s, int maxLen)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return s!.Length <= maxLen ? s : s.Substring(0, maxLen);
        }
    }
}
