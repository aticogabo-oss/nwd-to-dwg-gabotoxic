using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Autodesk.Navisworks.Api;
using Autodesk.Navisworks.Api.ComApi;
using Autodesk.Navisworks.Api.Interop.ComApi;
using NwdToDwg.Core.Format;
using NwdToDwg.Core.Geometry;

namespace NwdToDwg.NavisworksPlugin.Extraction
{
    public static class NavisGeometryExtractor
    {
        private sealed class TriangleCollectorCallback : InwSimplePrimitivesCB
        {
            private readonly List<Vec3> _vertices;
            private readonly List<Triangle> _triangles;
            private readonly double[] _m = new double[16];
            private double _scale = 1.0;
            private bool _flipWinding;

            public TriangleCollectorCallback(List<Vec3> vertices, List<Triangle> triangles)
            {
                _vertices = vertices;
                _triangles = triangles;
            }

            public void SetTransform(InwLTransform3f3? lcs, double scaleToTargetUnits)
            {
                _scale = scaleToTargetUnits;
                if (lcs == null)
                {
                    Array.Clear(_m, 0, 16);
                    _m[0] = 1; _m[5] = 1; _m[10] = 1; _m[15] = 1;
                    _flipWinding = false;
                    return;
                }

                Array arr = (Array)lcs.Matrix;
                int lb = arr.GetLowerBound(0);
                for (int i = 0; i < 16; i++)
                {
                    _m[i] = Convert.ToDouble(arr.GetValue(lb + i));
                }

                // Determinant of upper-left 3x3 to detect mirrored transforms
                double det =
                    _m[0] * (_m[5] * _m[10] - _m[6] * _m[9]) -
                    _m[1] * (_m[4] * _m[10] - _m[6] * _m[8]) +
                    _m[2] * (_m[4] * _m[9] - _m[5] * _m[8]);
                _flipWinding = det < 0.0;
            }

            private Vec3 TransformVertex(InwSimpleVertex v)
            {
                Array c = (Array)v.coord;
                int lb = c.GetLowerBound(0);
                double x = Convert.ToDouble(c.GetValue(lb));
                double y = Convert.ToDouble(c.GetValue(lb + 1));
                double z = Convert.ToDouble(c.GetValue(lb + 2));

                double wx = (x * _m[0] + y * _m[4] + z * _m[8] + _m[12]) * _scale;
                double wy = (x * _m[1] + y * _m[5] + z * _m[9] + _m[13]) * _scale;
                double wz = (x * _m[2] + y * _m[6] + z * _m[10] + _m[14]) * _scale;

                return new Vec3(wx, wy, wz);
            }

            public void Triangle(InwSimpleVertex v1, InwSimpleVertex v2, InwSimpleVertex v3)
            {
                int i0 = _vertices.Count;
                _vertices.Add(TransformVertex(v1));
                _vertices.Add(TransformVertex(v2));
                _vertices.Add(TransformVertex(v3));

                if (_flipWinding)
                    _triangles.Add(new Triangle(i0, i0 + 2, i0 + 1));
                else
                    _triangles.Add(new Triangle(i0, i0 + 1, i0 + 2));
            }

            public void Line(InwSimpleVertex v1, InwSimpleVertex v2) { }
            public void Point(InwSimpleVertex v1) { }
            public void SnapPoint(InwSimpleVertex v1) { }
        }

        public static ScenePackage ExtractDocument(
            Document doc,
            ExportOptions options,
            Action<string>? progressLog = null,
            CancellationToken cancellationToken = default)
        {
            if (doc == null) throw new ArgumentNullException(nameof(doc));
            options ??= new ExportOptions();

            var pkg = new ScenePackage
            {
                SourceFilePath = doc.FileName ?? string.Empty,
                Options = options
            };

            double metersPerDocUnit = UnitsToMeters(doc.Units);
            double scaleToTarget = options.MetersToTargetUnits(metersPerDocUnit);

            progressLog?.Invoke($"Unidades del modelo Navisworks: {doc.Units} → destino: {options.TargetUnits} (factor={scaleToTarget:G6})");

            // Collect target geometry items
            var targetItems = CollectGeometryItems(doc, options.Scope);
            progressLog?.Invoke($"Elementos con geometría detectados: {targetItems.Count}");

            InwOpState10 comState = ComApiBridge.State;
            int extractedCount = 0;

            for (int idx = 0; idx < targetItems.Count; idx++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ModelItem item = targetItems[idx];

                var verts = new List<Vec3>();
                var tris = new List<Triangle>();
                var callback = new TriangleCollectorCallback(verts, tris);

                try
                {
                    var single = new ModelItemCollection { item };
                    InwOpSelection comSel = ComApiBridge.ToInwOpSelection(single);
                    foreach (InwOaPath3 path in comSel.Paths())
                    {
                        foreach (InwOaFragment3 frag in path.Fragments())
                        {
                            var lcs = (InwLTransform3f3)frag.GetLocalToWorldMatrix();
                            callback.SetTransform(lcs, scaleToTarget);
                            frag.GenerateSimplePrimitives(nwEVertexProperty.eNORMAL, callback);
                        }
                    }
                }
                catch (Exception ex)
                {
                    progressLog?.Invoke($"Advertencia extrayendo '{item.DisplayName}': {ex.Message}");
                    continue;
                }

                if (verts.Count < 3 || tris.Count == 0)
                    continue;

                var extracted = new ExtractedItem
                {
                    Id = item.InstanceGuid.ToString(),
                    Name = ResolveDisplayName(item),
                    HierarchyPath = BuildHierarchyPath(item),
                    LayerName = ResolveLayerName(item),
                    SourceFileName = ResolveSourceFileName(item),
                    Color = ResolveColor(item),
                    Vertices = verts,
                    Triangles = tris
                };

                pkg.Items.Add(extracted);
                extractedCount++;

                if (extractedCount % 250 == 0)
                {
                    progressLog?.Invoke($"Extraídos {extractedCount}/{targetItems.Count} elementos...");
                }
            }

            progressLog?.Invoke($"Extracción completada: {pkg.Items.Count} elementos con geometría.");
            return pkg;
        }

        private static List<ModelItem> CollectGeometryItems(Document doc, ExtractionScope scope)
        {
            var result = new List<ModelItem>();
            var visited = new HashSet<ModelItem>();

            IEnumerable<ModelItem> roots;
            if (scope == ExtractionScope.Selection && doc.CurrentSelection.SelectedItems.Count > 0)
            {
                roots = doc.CurrentSelection.SelectedItems;
            }
            else
            {
                roots = doc.Models.RootItems;
            }

            foreach (ModelItem root in roots)
            {
                Traverse(root, scope == ExtractionScope.Visible, visited, result);
            }

            return result;
        }

        private static void Traverse(
            ModelItem item,
            bool skipHidden,
            HashSet<ModelItem> visited,
            List<ModelItem> output)
        {
            if (item == null) return;
            if (skipHidden && item.IsHidden) return;

            if (item.HasGeometry)
            {
                if (visited.Add(item))
                {
                    output.Add(item);
                }
                return;
            }

            foreach (ModelItem child in item.Children)
            {
                Traverse(child, skipHidden, visited, output);
            }
        }

        private static string ResolveDisplayName(ModelItem item)
        {
            if (!string.IsNullOrWhiteSpace(item.DisplayName))
                return item.DisplayName.Trim();

            ModelItem? p = item.Parent;
            while (p != null)
            {
                if (!string.IsNullOrWhiteSpace(p.DisplayName))
                    return p.DisplayName.Trim();
                p = p.Parent;
            }

            return "Elemento_NWD";
        }

        private static string BuildHierarchyPath(ModelItem item)
        {
            var parts = new Stack<string>();
            ModelItem? cur = item;
            int depth = 0;
            while (cur != null && depth++ < 32)
            {
                if (!string.IsNullOrWhiteSpace(cur.DisplayName))
                    parts.Push(cur.DisplayName.Trim());
                cur = cur.Parent;
            }
            return string.Join(" / ", parts);
        }

        private static string ResolveLayerName(ModelItem item)
        {
            // 1. Walk ancestors for native Navisworks Layer node
            foreach (ModelItem anc in item.AncestorsAndSelf)
            {
                if (anc.IsLayer && !string.IsNullOrWhiteSpace(anc.DisplayName))
                    return anc.DisplayName.Trim();
            }

            // 2. Check Item -> Layer property
            foreach (ModelItem anc in item.AncestorsAndSelf)
            {
                DataProperty? prop = anc.PropertyCategories.FindPropertyByName(
                    PropertyCategoryNames.Item, DataPropertyNames.ItemLayer);
                if (prop != null && !prop.Value.IsNone)
                {
                    string val = prop.Value.ToDisplayString();
                    if (!string.IsNullOrWhiteSpace(val))
                        return val.Trim();
                }
            }

            // 3. Fallback to first meaningful parent group or source file
            if (item.Parent != null && !string.IsNullOrWhiteSpace(item.Parent.DisplayName))
                return item.Parent.DisplayName.Trim();

            string src = ResolveSourceFileName(item);
            return string.IsNullOrWhiteSpace(src) ? "0" : src;
        }

        private static string ResolveSourceFileName(ModelItem item)
        {
            foreach (ModelItem anc in item.AncestorsAndSelf)
            {
                if (anc.Model != null && !string.IsNullOrWhiteSpace(anc.Model.FileName))
                    return Path.GetFileNameWithoutExtension(anc.Model.FileName);

                DataProperty? prop = anc.PropertyCategories.FindPropertyByName(
                    PropertyCategoryNames.Item, DataPropertyNames.ItemSourceFileName);
                if (prop != null && !prop.Value.IsNone)
                {
                    string val = prop.Value.ToDisplayString();
                    if (!string.IsNullOrWhiteSpace(val))
                        return Path.GetFileNameWithoutExtension(val.Trim());
                }
            }
            return "NWD_MODEL";
        }

        private static ColorRgba ResolveColor(ModelItem item)
        {
            try
            {
                if (item.Geometry != null)
                {
                    Color c = item.Geometry.ActiveColor;
                    double transp = item.Geometry.ActiveTransparency;
                    byte r = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(c.R * 255.0)));
                    byte g = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(c.G * 255.0)));
                    byte b = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(c.B * 255.0)));
                    byte a = (byte)Math.Max(0, Math.Min(255, (int)Math.Round((1.0 - transp) * 255.0)));
                    return new ColorRgba(r, g, b, a);
                }
            }
            catch
            {
                // Fallback to default gray
            }
            return ColorRgba.DefaultGray;
        }

        public static double UnitsToMeters(Units units)
        {
            switch (units)
            {
                case Units.Meters: return 1.0;
                case Units.Centimeters: return 0.01;
                case Units.Millimeters: return 0.001;
                case Units.Feet: return 0.3048;
                case Units.Inches: return 0.0254;
                case Units.Yards: return 0.9144;
                case Units.Kilometers: return 1000.0;
                case Units.Miles: return 1609.344;
                case Units.Micrometers: return 1e-6;
                case Units.Microinches: return 2.54e-8;
                case Units.Mils: return 2.54e-5;
                default: return 1.0;
            }
        }

        public static UnitSystem MapNavisUnits(Units units)
        {
            switch (units)
            {
                case Units.Millimeters: return UnitSystem.Millimeters;
                case Units.Centimeters: return UnitSystem.Centimeters;
                case Units.Inches: return UnitSystem.Inches;
                case Units.Feet: return UnitSystem.Feet;
                default: return UnitSystem.Meters;
            }
        }
    }
}
