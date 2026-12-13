using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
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
        private sealed class CollectedNode
        {
            public ModelItem Item = null!;
            public string Name = string.Empty;
            public string LayerName = "0";
            public string SourceFileName = "NWD_MODEL";
            public string HierarchyPath = string.Empty;
        }

        private sealed class TriangleCollectorCallback : InwSimplePrimitivesCB
        {
            private List<Vec3> _vertices = null!;
            private List<Triangle> _triangles = null!;
            private readonly double[] _m = new double[16];
            private readonly float[] _fCoord = new float[3];
            private readonly double[] _dCoord = new double[3];
            private double _scale = 1.0;
            private bool _flipWinding;

            public void Reset(List<Vec3> vertices, List<Triangle> triangles)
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
                // Fast zero-boxing copy from 1-based COM SAFEARRAY
                if (arr.GetType().GetElementType() == typeof(double))
                {
                    Array.Copy(arr, lb, _m, 0, 16);
                }
                else
                {
                    for (int i = 0; i < 16; i++)
                        _m[i] = Convert.ToDouble(arr.GetValue(lb + i));
                }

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
                double x, y, z;

                // Zero-boxing copy from 1-based COM SAFEARRAY (avoids millions of heap allocations)
                Type? elemType = c.GetType().GetElementType();
                if (elemType == typeof(float))
                {
                    Array.Copy(c, lb, _fCoord, 0, 3);
                    x = _fCoord[0];
                    y = _fCoord[1];
                    z = _fCoord[2];
                }
                else if (elemType == typeof(double))
                {
                    Array.Copy(c, lb, _dCoord, 0, 3);
                    x = _dCoord[0];
                    y = _dCoord[1];
                    z = _dCoord[2];
                }
                else
                {
                    x = Convert.ToDouble(c.GetValue(lb));
                    y = Convert.ToDouble(c.GetValue(lb + 1));
                    z = Convert.ToDouble(c.GetValue(lb + 2));
                }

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
            CancellationToken cancellationToken = default,
            Action<int, int>? onExtractProgress = null)
        {
            if (doc == null) throw new ArgumentNullException(nameof(doc));
            options ??= new ExportOptions();

            var totalSw = Stopwatch.StartNew();
            var pkg = new ScenePackage
            {
                SourceFilePath = doc.FileName ?? string.Empty,
                Options = options
            };

            double metersPerDocUnit = UnitsToMeters(doc.Units);
            double scaleToTarget = options.MetersToTargetUnits(metersPerDocUnit);

            progressLog?.Invoke($"Unidades Navisworks: {doc.Units} → destino: {options.TargetUnits} (factor={scaleToTarget:G6})");

            SectionBoxBounds? sectionBox = null;
            if (options.Scope == ExtractionScope.SectionBox)
            {
                sectionBox = SectionBoxReader.TryGetActiveSectionBox(doc);
                if (sectionBox != null)
                {
                    progressLog?.Invoke($"Caja de Sección activa detectada: {sectionBox}");
                }
                else
                {
                    progressLog?.Invoke("AVISO: No hay Caja de Sección activa; se exportarán todos los elementos visibles.");
                }
            }

            var collectSw = Stopwatch.StartNew();
            var targetNodes = CollectGeometryNodes(doc, options, sectionBox, cancellationToken);
            collectSw.Stop();

            progressLog?.Invoke($"Elementos seleccionados: {targetNodes.Count:N0} (escaneo de árbol en {collectSw.Elapsed.TotalSeconds:F2} s)");
            onExtractProgress?.Invoke(0, targetNodes.Count);

            var callback = new TriangleCollectorCallback();
            var uiSw = Stopwatch.StartNew();
            int extractedCount = 0;

            for (int idx = 0; idx < targetNodes.Count; idx++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                CollectedNode node = targetNodes[idx];
                ModelItem item = node.Item;

                var verts = new List<Vec3>(48);
                var tris = new List<Triangle>(24);
                callback.Reset(verts, tris);

                InwOaPath? oaPath = null;
                try
                {
                    oaPath = ComApiBridge.ToInwOaPath(item);
                    if (oaPath is InwOaPath3 path3)
                    {
                        foreach (InwOaFragment3 frag in path3.Fragments())
                        {
                            InwLTransform3f3? lcs = null;
                            try
                            {
                                lcs = (InwLTransform3f3)frag.GetLocalToWorldMatrix();
                                callback.SetTransform(lcs, scaleToTarget);
                                frag.GenerateSimplePrimitives(nwEVertexProperty.eNORMAL, callback);
                            }
                            finally
                            {
                                ReleaseCom(lcs);
                                ReleaseCom(frag);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (extractedCount < 20)
                        progressLog?.Invoke($"Advertencia extrayendo '{node.Name}': {ex.Message}");
                    continue;
                }
                finally
                {
                    ReleaseCom(oaPath);
                }

                if (verts.Count >= 3 && tris.Count > 0)
                {
                    pkg.Items.Add(new ExtractedItem
                    {
                        Id = item.InstanceGuid.ToString(),
                        Name = node.Name,
                        HierarchyPath = node.HierarchyPath,
                        LayerName = node.LayerName,
                        SourceFileName = node.SourceFileName,
                        Color = ResolveColor(item),
                        Vertices = verts,
                        Triangles = tris
                    });
                    extractedCount++;
                }

                if (uiSw.ElapsedMilliseconds >= 250 || idx == targetNodes.Count - 1)
                {
                    uiSw.Restart();
                    onExtractProgress?.Invoke(idx + 1, targetNodes.Count);
                }
            }

            totalSw.Stop();
            progressLog?.Invoke($"Extracción completada: {pkg.Items.Count:N0} elementos con geometría en {totalSw.Elapsed.TotalSeconds:F2} s.");
            return pkg;
        }

        private static void ReleaseCom(object? comObj)
        {
            if (comObj != null && Marshal.IsComObject(comObj))
            {
                try { Marshal.ReleaseComObject(comObj); } catch { }
            }
        }

        /// <summary>
        /// Single top-down traversal that inherits Layer, SourceFile, and HierarchyPath from ancestors
        /// (eliminating hundreds of thousands of repeated PropertyCategory COM lookups) and prunes
        /// entire subtrees outside the active Section Box in O(1) per branch.
        /// </summary>
        private static List<CollectedNode> CollectGeometryNodes(
            Document doc,
            ExportOptions options,
            SectionBoxBounds? sectionBox,
            CancellationToken ct)
        {
            var result = new List<CollectedNode>();
            var visited = new HashSet<ModelItem>();
            bool skipHidden = options.Scope != ExtractionScope.All;

            if (options.Scope == ExtractionScope.Selection && doc.CurrentSelection.SelectedItems.Count > 0)
            {
                foreach (ModelItem sel in doc.CurrentSelection.SelectedItems)
                {
                    ct.ThrowIfCancellationRequested();
                    string initLayer = ResolveInitialAncestorLayer(sel);
                    string initSrc = ResolveInitialAncestorSourceFile(sel);
                    string initPath = options.WriteXData ? BuildAncestorPath(sel.Parent) : string.Empty;
                    Traverse(sel, skipHidden, sectionBox, options.WriteXData, initLayer, initSrc, initPath, visited, result, ct);
                }
            }
            else
            {
                foreach (ModelItem root in doc.Models.RootItems)
                {
                    ct.ThrowIfCancellationRequested();
                    string src = root.Model != null && !string.IsNullOrWhiteSpace(root.Model.FileName)
                        ? Path.GetFileNameWithoutExtension(root.Model.FileName)
                        : "NWD_MODEL";
                    Traverse(root, skipHidden, sectionBox, options.WriteXData, "0", src, string.Empty, visited, result, ct);
                }
            }

            return result;
        }

        private static void Traverse(
            ModelItem item,
            bool skipHidden,
            SectionBoxBounds? sectionBox,
            bool buildPath,
            string inheritedLayer,
            string inheritedSourceFile,
            string parentPath,
            HashSet<ModelItem> visited,
            List<CollectedNode> output,
            CancellationToken ct)
        {
            if (item == null) return;
            if (skipHidden && item.IsHidden) return;

            // Fast subtree pruning by active Section Box (skips tens of thousands of out-of-box items instantly!)
            if (sectionBox != null)
            {
                try
                {
                    BoundingBox3D bb = item.BoundingBox(!skipHidden);
                    if (!sectionBox.Overlaps(bb))
                        return;
                }
                catch
                {
                    // If BoundingBox fails on a node, continue safely into children
                }
            }

            string curSource = inheritedSourceFile;
            if (item.Model != null && !string.IsNullOrWhiteSpace(item.Model.FileName))
            {
                curSource = Path.GetFileNameWithoutExtension(item.Model.FileName);
            }

            string disp = item.DisplayName ?? string.Empty;
            string curLayer = inheritedLayer;
            if (item.IsLayer && !string.IsNullOrWhiteSpace(disp))
            {
                curLayer = disp.Trim();
            }

            string curPath = parentPath;
            if (buildPath && !string.IsNullOrWhiteSpace(disp))
            {
                curPath = string.IsNullOrEmpty(parentPath)
                    ? disp.Trim()
                    : (parentPath.Length < 220 ? parentPath + " / " + disp.Trim() : parentPath);
            }

            if (item.HasGeometry)
            {
                if (visited.Add(item))
                {
                    string finalLayer = !string.Equals(curLayer, "0", StringComparison.Ordinal)
                        ? curLayer
                        : (!string.IsNullOrWhiteSpace(curSource) ? curSource : "0");

                    string finalName = !string.IsNullOrWhiteSpace(disp)
                        ? disp.Trim()
                        : (!string.IsNullOrWhiteSpace(item.Parent?.DisplayName) ? item.Parent!.DisplayName.Trim() : "Elemento_NWD");

                    output.Add(new CollectedNode
                    {
                        Item = item,
                        Name = finalName,
                        LayerName = finalLayer,
                        SourceFileName = curSource,
                        HierarchyPath = curPath
                    });
                }
                return;
            }

            foreach (ModelItem child in item.Children)
            {
                ct.ThrowIfCancellationRequested();
                Traverse(child, skipHidden, sectionBox, buildPath, curLayer, curSource, curPath, visited, output, ct);
            }
        }

        private static string ResolveInitialAncestorLayer(ModelItem item)
        {
            foreach (ModelItem anc in item.AncestorsAndSelf)
            {
                if (anc.IsLayer && !string.IsNullOrWhiteSpace(anc.DisplayName))
                    return anc.DisplayName.Trim();
            }
            return "0";
        }

        private static string ResolveInitialAncestorSourceFile(ModelItem item)
        {
            foreach (ModelItem anc in item.AncestorsAndSelf)
            {
                if (anc.Model != null && !string.IsNullOrWhiteSpace(anc.Model.FileName))
                    return Path.GetFileNameWithoutExtension(anc.Model.FileName);
            }
            return "NWD_MODEL";
        }

        private static string BuildAncestorPath(ModelItem? item)
        {
            if (item == null) return string.Empty;
            var stack = new Stack<string>();
            ModelItem? cur = item;
            int depth = 0;
            while (cur != null && depth++ < 16)
            {
                if (!string.IsNullOrWhiteSpace(cur.DisplayName))
                    stack.Push(cur.DisplayName.Trim());
                cur = cur.Parent;
            }
            return string.Join(" / ", stack);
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
