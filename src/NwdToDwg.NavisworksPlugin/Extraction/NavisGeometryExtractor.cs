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
            private bool _localOnly;

            public void Reset(List<Vec3> vertices, List<Triangle> triangles, bool localOnly = false)
            {
                _vertices = vertices;
                _triangles = triangles;
                _localOnly = localOnly;
                if (localOnly)
                {
                    _scale = 1.0;
                    _flipWinding = false;
                }
            }

            public static void ReadMatrix(InwLTransform3f3? lcs, double[] m, out bool flipWinding)
            {
                if (lcs == null)
                {
                    Array.Clear(m, 0, 16);
                    m[0] = 1; m[5] = 1; m[10] = 1; m[15] = 1;
                    flipWinding = false;
                    return;
                }

                Array arr = (Array)lcs.Matrix;
                int lb = arr.GetLowerBound(0);
                if (arr.GetType().GetElementType() == typeof(double))
                {
                    Array.Copy(arr, lb, m, 0, 16);
                }
                else
                {
                    for (int i = 0; i < 16; i++)
                        m[i] = Convert.ToDouble(arr.GetValue(lb + i));
                }

                double det =
                    m[0] * (m[5] * m[10] - m[6] * m[9]) -
                    m[1] * (m[4] * m[10] - m[6] * m[8]) +
                    m[2] * (m[4] * m[9] - m[5] * m[8]);
                flipWinding = det < 0.0;
            }

            public void SetTransform(InwLTransform3f3? lcs, double scaleToTargetUnits)
            {
                _localOnly = false;
                _scale = scaleToTargetUnits;
                ReadMatrix(lcs, _m, out _flipWinding);
            }

            private Vec3 ReadVertex(InwSimpleVertex v)
            {
                Array c = (Array)v.coord;
                int lb = c.GetLowerBound(0);
                double x, y, z;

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

                if (_localOnly)
                    return new Vec3(x, y, z);

                double wx = (x * _m[0] + y * _m[4] + z * _m[8] + _m[12]) * _scale;
                double wy = (x * _m[1] + y * _m[5] + z * _m[9] + _m[13]) * _scale;
                double wz = (x * _m[2] + y * _m[6] + z * _m[10] + _m[14]) * _scale;
                return new Vec3(wx, wy, wz);
            }

            public void Triangle(InwSimpleVertex v1, InwSimpleVertex v2, InwSimpleVertex v3)
            {
                int i0 = _vertices.Count;
                _vertices.Add(ReadVertex(v1));
                _vertices.Add(ReadVertex(v2));
                _vertices.Add(ReadVertex(v3));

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
            var instanceGroups = new InstanceGroups();
            var mBuf = new double[16];
            var uiSw = Stopwatch.StartNew();
            int extractedCount = 0;
            int reusedInstances = 0;

            for (int idx = 0; idx < targetNodes.Count; idx++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                CollectedNode node = targetNodes[idx];
                ModelItem item = node.Item;

                var verts = new List<Vec3>(48);
                var tris = new List<Triangle>(24);

                InwOaPath? oaPath = null;
                try
                {
                    oaPath = ComApiBridge.ToInwOaPath(item);
                    if (oaPath is InwOaPath3 path3)
                    {
                        List<InwOaFragment3> ownFrags = instanceGroups.GetOwnFragments(path3, out var sharedGroup);

                        if (sharedGroup != null && ownFrags.Count == 1)
                        {
                            InwOaFragment3 frag = ownFrags[0];
                            if (!sharedGroup.MeshExtracted)
                            {
                                var localVerts = new List<Vec3>(48);
                                var localTris = new List<Triangle>(24);
                                callback.Reset(localVerts, localTris, localOnly: true);
                                frag.GenerateSimplePrimitives(nwEVertexProperty.eNONE, callback);
                                sharedGroup.CachedLocalMesh = localTris.Count > 0
                                    ? new LocalMeshData(localVerts, localTris)
                                    : null;
                                sharedGroup.MeshExtracted = true;
                            }
                            else
                            {
                                reusedInstances++;
                            }

                            if (sharedGroup.CachedLocalMesh != null)
                            {
                                InwLTransform3f3? lcs = null;
                                try
                                {
                                    lcs = (InwLTransform3f3)frag.GetLocalToWorldMatrix();
                                    TriangleCollectorCallback.ReadMatrix(lcs, mBuf, out bool flip);
                                    TransformLocalMesh(sharedGroup.CachedLocalMesh, mBuf, scaleToTarget, flip, verts, tris);
                                }
                                finally
                                {
                                    ReleaseCom(lcs);
                                }
                            }
                        }
                        else
                        {
                            callback.Reset(verts, tris, localOnly: false);
                            for (int f = 0; f < ownFrags.Count; f++)
                            {
                                InwOaFragment3 frag = ownFrags[f];
                                InwLTransform3f3? lcs = null;
                                try
                                {
                                    lcs = (InwLTransform3f3)frag.GetLocalToWorldMatrix();
                                    callback.SetTransform(lcs, scaleToTarget);
                                    frag.GenerateSimplePrimitives(nwEVertexProperty.eNONE, callback);
                                }
                                finally
                                {
                                    ReleaseCom(lcs);
                                }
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
            progressLog?.Invoke(
                $"Extracción completada: {pkg.Items.Count:N0} elementos en {totalSw.Elapsed.TotalSeconds:F2} s " +
                $"(instancias reutilizadas: {reusedInstances:N0}, fragmentos duplicados evitados: {instanceGroups.ForeignFragmentsSkipped:N0}).");
            return pkg;
        }

        private static void TransformLocalMesh(
            LocalMeshData local,
            double[] m,
            double scale,
            bool flipWinding,
            List<Vec3> outVerts,
            List<Triangle> outTris)
        {
            int baseIdx = outVerts.Count;
            var lv = local.LocalVertices;
            outVerts.Capacity = Math.Max(outVerts.Capacity, baseIdx + lv.Count);
            for (int i = 0; i < lv.Count; i++)
            {
                Vec3 p = lv[i];
                double wx = (p.X * m[0] + p.Y * m[4] + p.Z * m[8] + m[12]) * scale;
                double wy = (p.X * m[1] + p.Y * m[5] + p.Z * m[9] + m[13]) * scale;
                double wz = (p.X * m[2] + p.Y * m[6] + p.Z * m[10] + m[14]) * scale;
                outVerts.Add(new Vec3(wx, wy, wz));
            }

            var lt = local.Triangles;
            outTris.Capacity = Math.Max(outTris.Capacity, outTris.Count + lt.Count);
            if (flipWinding)
            {
                for (int i = 0; i < lt.Count; i++)
                {
                    Triangle t = lt[i];
                    outTris.Add(new Triangle(baseIdx + t.A, baseIdx + t.C, baseIdx + t.B));
                }
            }
            else
            {
                for (int i = 0; i < lt.Count; i++)
                {
                    Triangle t = lt[i];
                    outTris.Add(new Triangle(baseIdx + t.A, baseIdx + t.B, baseIdx + t.C));
                }
            }
        }

        private static void ReleaseCom(object? comObj)
        {
            if (comObj != null && Marshal.IsComObject(comObj))
            {
                try { Marshal.ReleaseComObject(comObj); } catch { }
            }
        }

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
                    // Continue safely if BoundingBox fails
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
