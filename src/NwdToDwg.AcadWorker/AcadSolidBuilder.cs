using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using NwdToDwg.Core.Format;
using NwdToDwg.Core.Geometry;

namespace NwdToDwg.AcadWorker
{
    public static class AcadSolidBuilder
    {
        private const int MicroBatchSize = 250;
        private const int MaxThickenTriangles = 64;
        private const int MaxCachedTemplates = 2000;

        private readonly struct ShapeKey : IEquatable<ShapeKey>
        {
            public readonly int VertCount;
            public readonly int TriCount;
            public readonly ulong Hash1;
            public readonly ulong Hash2;

            public ShapeKey(int vc, int tc, ulong h1, ulong h2)
            {
                VertCount = vc;
                TriCount = tc;
                Hash1 = h1;
                Hash2 = h2;
            }

            public bool Equals(ShapeKey other) =>
                VertCount == other.VertCount && TriCount == other.TriCount &&
                Hash1 == other.Hash1 && Hash2 == other.Hash2;

            public override bool Equals(object? obj) => obj is ShapeKey k && Equals(k);

            public override int GetHashCode()
            {
                unchecked
                {
                    int h = 17;
                    h = h * 31 + VertCount;
                    h = h * 31 + TriCount;
                    h = h * 31 + Hash1.GetHashCode();
                    h = h * 31 + Hash2.GetHashCode();
                    return h;
                }
            }
        }

        private sealed class PreparedShell
        {
            public RepairedShell Shell = null!;
            public Vec3 LocalOrigin;
            public DetectedPrimitive? Primitive;
            public ShapeKey? ShapeKey;
        }

        private sealed class PreparedItem
        {
            public ExtractedItem Item = null!;
            public List<PreparedShell> Shells = new List<PreparedShell>();
            public string? RepairError;
        }

        /// <summary>
        /// Low-RAM streaming build directly from a .nwdmesh file on disk in micro-batches of 250 items.
        /// Keeps peak RAM low even on 16 GB machines running alongside Navisworks.
        /// </summary>
        public static ConversionReport BuildDwgFromMeshFile(
            string meshFilePath,
            string outputDwgPath,
            Action<string>? log = null)
        {
            var sw = Stopwatch.StartNew();
            using var reader = new StreamingSceneReader(meshFilePath);

            var options = reader.Options ?? new ExportOptions();
            int totalItems = reader.TotalItemCount;

            // Allow Stall Watchdog safe-retry override via environment variable
            int maxSolidTris = Math.Max(12, options.MaxSolidMeshTriangles);
            int maxOptTris = options.OptimizeCoplanarFaces ? Math.Max(0, options.MaxOptimizeTriangles) : 0;
            string? safeOverride = Environment.GetEnvironmentVariable("NWD2DWG_SAFE_MAX_TRIS");
            if (int.TryParse(safeOverride, out int safeMax) && safeMax > 0)
            {
                maxSolidTris = Math.Min(maxSolidTris, safeMax);
                maxOptTris = Math.Min(maxOptTris, 32);
                log?.Invoke($"Modo seguro anti-bloqueo activo: máx. {maxSolidTris} triángulos por SubDMesh→Solid3d.");
            }

            var report = new ConversionReport
            {
                SourceNwdPath = reader.SourceFilePath,
                OutputDwgPath = outputDwgPath,
                TargetUnits = options.TargetUnits.ToString(),
                InputItems = totalItems
            };

            double weldTol = options.GetWeldToleranceInTargetUnits();
            double thickenDist = Math.Max(options.GetThickenThicknessInTargetUnits(), 1e-4);

            log?.Invoke($"Procesando {totalItems:N0} elementos en micro-lotes de {MicroBatchSize} (máx. {maxSolidTris} tris/malla, opt ≤ {maxOptTris} tris)...");

            var solidCache = new Dictionary<ShapeKey, Solid3d>();
            var failedKeys = new HashSet<ShapeKey>();

            using var db = new Database(buildDefaultDrawing: true, noDocument: true);
            Database prevWorkingDb = HostApplicationServices.WorkingDatabase;
            HostApplicationServices.WorkingDatabase = db;

            try
            {
                db.Insunits = MapUnits(options.TargetUnits);
                db.Measurement = (options.TargetUnits == UnitSystem.Inches || options.TargetUnits == UnitSystem.Feet)
                    ? MeasurementValue.English
                    : MeasurementValue.Metric;

                var layerMgr = new LayerManager();
                var progressSw = Stopwatch.StartNew();
                int processedItems = 0;
                int lastLoggedItem = 0;

                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                    var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

                    while (true)
                    {
                        List<ExtractedItem> batch = reader.ReadNextBatch(MicroBatchSize);
                        if (batch.Count == 0) break;

                        // Multi-core repair + primitive detection on JUST this small micro-batch (< 30 MB RAM)
                        var prepared = new PreparedItem[batch.Count];
                        Parallel.For(0, batch.Count, i =>
                        {
                            ExtractedItem item = batch[i];
                            var pi = new PreparedItem { Item = item };
                            prepared[i] = pi;

                            if (item.Vertices.Count < 3 || item.Triangles.Count == 0)
                                return;

                            try
                            {
                                var shells = MeshRepairer.RepairAndSplit(
                                    item.Vertices,
                                    item.Triangles,
                                    weldTol,
                                    options.MaxHoleFillEdges);

                                for (int s = 0; s < shells.Count; s++)
                                {
                                    var sh = shells[s];
                                    Vec3 origin = (sh.MinBounds + sh.MaxBounds) * 0.5;
                                    DetectedPrimitive? prim = (options.DetectAnalyticPrimitives && sh.IsClosedWatertight)
                                        ? PrimitiveDetector.Detect(sh)
                                        : null;

                                    ShapeKey? key = (prim == null && sh.IsClosedWatertight && sh.Triangles.Count <= maxSolidTris)
                                        ? ComputeShapeKey(sh, origin, weldTol)
                                        : (ShapeKey?)null;

                                    pi.Shells.Add(new PreparedShell
                                    {
                                        Shell = sh,
                                        LocalOrigin = origin,
                                        Primitive = prim,
                                        ShapeKey = key
                                    });
                                }
                            }
                            catch (Exception ex)
                            {
                                pi.RepairError = ex.Message;
                            }
                        });

                        // Convert this micro-batch in AutoCAD centered at (0,0,0) and displace to world/UTM
                        for (int i = 0; i < prepared.Length; i++)
                        {
                            PreparedItem pi = prepared[i];
                            ExtractedItem item = pi.Item;

                            if (pi.RepairError != null)
                            {
                                report.FailedShells++;
                                if (report.Warnings.Count < 100)
                                    report.Warnings.Add($"Error reparando '{item.Name}': {pi.RepairError}");
                            }
                            else
                            {
                                for (int sIdx = 0; sIdx < pi.Shells.Count; sIdx++)
                                {
                                    PreparedShell ps = pi.Shells[sIdx];
                                    report.TotalShellsProcessed++;
                                    report.HolesFilled += ps.Shell.HolesFilled;

                                    Entity? created = TryConvertShell(
                                        ps, item, options, maxSolidTris, maxOptTris, thickenDist,
                                        solidCache, failedKeys, report, out bool isFallbackMesh);
                                    if (created == null)
                                        continue;

                                    try
                                    {
                                        created.SetDatabaseDefaults(db);
                                        ms.AppendEntity(created);
                                        tr.AddNewlyCreatedDBObject(created, true);
                                        layerMgr.ApplyStylingAndMetadata(db, tr, created, item, options, isFallbackMesh);
                                    }
                                    catch (Exception ex)
                                    {
                                        if (!created.IsDisposed && created.ObjectId.IsNull)
                                            created.Dispose();
                                        report.FailedShells++;
                                        if (report.Warnings.Count < 100)
                                            report.Warnings.Add($"Error agregando entidad '{item.Name}' al DWG: {ex.Message}");
                                    }
                                }
                            }

                            processedItems++;
                            if (processedItems == totalItems ||
                                (processedItems - lastLoggedItem >= 20 && progressSw.ElapsedMilliseconds >= 400))
                            {
                                lastLoggedItem = processedItems;
                                progressSw.Restart();
                                log?.Invoke($"[PROG] {processedItems}/{totalItems}|{report.TotalSolids3D}|{report.ClonedSolids}|{report.FallbackMeshes}");
                            }
                        }
                    }

                    tr.Commit();
                }

                try { db.UpdateExt(true); } catch { }

                string? outDir = System.IO.Path.GetDirectoryName(outputDwgPath);
                if (!string.IsNullOrEmpty(outDir) && !System.IO.Directory.Exists(outDir))
                    System.IO.Directory.CreateDirectory(outDir);

                DwgVersion dwgVer = options.DwgVersionYear switch
                {
                    <= 2010 => DwgVersion.AC1024,
                    <= 2013 => DwgVersion.AC1027,
                    _ => DwgVersion.AC1032
                };

                log?.Invoke($"Guardando archivo DWG: {outputDwgPath}...");
                db.SaveAs(outputDwgPath, dwgVer);

                sw.Stop();
                report.LayersCreated = layerMgr.LayersCreated;
                report.ElapsedSeconds = sw.Elapsed.TotalSeconds;
                return report;
            }
            finally
            {
                foreach (var tpl in solidCache.Values)
                {
                    try { tpl.Dispose(); } catch { }
                }
                HostApplicationServices.WorkingDatabase = prevWorkingDb;
            }
        }

        private static Entity? TryConvertShell(
            PreparedShell ps,
            ExtractedItem item,
            ExportOptions options,
            int maxSolidTris,
            int maxOptTris,
            double thickenDist,
            Dictionary<ShapeKey, Solid3d> solidCache,
            HashSet<ShapeKey> failedKeys,
            ConversionReport report,
            out bool isFallbackMesh)
        {
            isFallbackMesh = false;
            RepairedShell shell = ps.Shell;
            Vec3 origin = ps.LocalOrigin;

            // 1. Exact Analytic Primitive fast path (0.1 ms, smooth ACIS solid, unlimited triangles!)
            if (ps.Primitive != null)
            {
                Solid3d? primSolid = TryCreateAnalyticPrimitive(ps.Primitive);
                if (primSolid != null)
                {
                    if (ps.Primitive.Kind == PrimitiveKind.Box) report.AnalyticBoxSolids++;
                    else report.AnalyticCylinderSolids++;
                    return primSolid;
                }
            }

            // 2. Shape-cache hit: clone pre-built origin-centered Solid3d in < 0.1 ms
            if (ps.ShapeKey.HasValue && solidCache.TryGetValue(ps.ShapeKey.Value, out Solid3d? cachedTemplate))
            {
                try
                {
                    if (cachedTemplate.Clone() is Solid3d cloned && !cloned.IsNull)
                    {
                        DisplaceToOrigin(cloned, origin);
                        report.ClonedSolids++;
                        return cloned;
                    }
                }
                catch { }
            }

            // 3. Watertight closed manifold mesh -> origin-centered SubDMesh -> Solid3d -> displace to world/UTM
            SubDMesh? reusableLocalMesh = null;
            if (shell.IsClosedWatertight && shell.Triangles.Count <= maxSolidTris)
            {
                bool skipKnownBad = ps.ShapeKey.HasValue && failedKeys.Contains(ps.ShapeKey.Value);
                if (!skipKnownBad)
                {
                    reusableLocalMesh = TryCreateLocalSubDMesh(shell, origin);
                    if (reusableLocalMesh != null)
                    {
                        bool useOptimize = maxOptTris > 0 && shell.Triangles.Count <= maxOptTris;
                        Solid3d? localSolid = TryConvertLocalSubDMeshToSolid(reusableLocalMesh, useOptimize);
                        if (localSolid != null)
                        {
                            reusableLocalMesh.Dispose();

                            if (ps.ShapeKey.HasValue && solidCache.Count < MaxCachedTemplates)
                            {
                                try
                                {
                                    if (localSolid.Clone() is Solid3d tpl && !tpl.IsNull)
                                        solidCache[ps.ShapeKey.Value] = tpl;
                                }
                                catch { }
                            }

                            DisplaceToOrigin(localSolid, origin);
                            report.MeshConvertedSolids++;
                            return localSolid;
                        }

                        if (ps.ShapeKey.HasValue)
                            failedKeys.Add(ps.ShapeKey.Value);
                    }
                }
            }

            // 4. Fallback handling according to user preference
            if (options.FallbackMode == FallbackMode.StrictSolidOnly)
            {
                reusableLocalMesh?.Dispose();
                report.SkippedShells++;
                return null;
            }

            if (options.FallbackMode == FallbackMode.BoundingBoxSolid)
            {
                reusableLocalMesh?.Dispose();
                Solid3d? bboxSolid = TryCreateBoundingBoxSolid(shell);
                if (bboxSolid != null)
                {
                    report.BoundingBoxSolids++;
                    return bboxSolid;
                }
                report.FailedShells++;
                return null;
            }

            // FallbackMode.ThickenThenMesh:
            // 4a. ONLY try Thicken on genuinely OPEN manifold shells with <= 64 tris
            if (!shell.IsClosedWatertight && shell.IsManifold && shell.Triangles.Count <= MaxThickenTriangles)
            {
                reusableLocalMesh ??= TryCreateLocalSubDMesh(shell, origin);
                if (reusableLocalMesh != null)
                {
                    Solid3d? thickened = TryThickenLocalSubDMesh(reusableLocalMesh, thickenDist, maxOptTris > 0);
                    if (thickened != null)
                    {
                        reusableLocalMesh.Dispose();
                        DisplaceToOrigin(thickened, origin);
                        report.ThickenedSolids++;
                        return thickened;
                    }
                }
            }

            // 4b. Preserve high-poly / open / non-manifold geometry cleanly as SubDMesh on fallback layer
            SubDMesh? fallbackMesh = reusableLocalMesh ?? TryCreateLocalSubDMesh(shell, origin);
            if (fallbackMesh != null)
            {
                DisplaceToOrigin(fallbackMesh, origin);
                isFallbackMesh = true;
                report.FallbackMeshes++;
                if (report.Warnings.Count < 100)
                {
                    report.Warnings.Add(
                        $"Malla en respaldo '{item.Name}' (tris={shell.Triangles.Count}, closed={shell.IsClosedWatertight}, nm={shell.NonManifoldEdgeCount}) → SubDMesh en '{options.FallbackLayerName}'.");
                }
                return fallbackMesh;
            }

            report.FailedShells++;
            if (report.Warnings.Count < 100)
                report.Warnings.Add($"No se pudo convertir cuerpo de '{item.Name}' ({shell.Triangles.Count} triángulos).");
            return null;
        }

        private static void DisplaceToOrigin(Entity entity, Vec3 origin)
        {
            if (Math.Abs(origin.X) > 1e-12 || Math.Abs(origin.Y) > 1e-12 || Math.Abs(origin.Z) > 1e-12)
            {
                entity.TransformBy(Matrix3d.Displacement(new Vector3d(origin.X, origin.Y, origin.Z)));
            }
        }

        private static Solid3d? TryCreateAnalyticPrimitive(DetectedPrimitive prim)
        {
            try
            {
                var solid = new Solid3d();
                Vec3 ax = prim.AxisX, ay = prim.AxisY, az = prim.AxisZ;

                if (prim.Kind == PrimitiveKind.Box)
                {
                    solid.CreateBox(prim.SizeX, prim.SizeY, prim.SizeZ);
                }
                else if (prim.Kind == PrimitiveKind.CylinderOrFrustum)
                {
                    double rBot = prim.BottomRadius;
                    double rTop = prim.TopRadius;
                    if (rBot < 1e-6 && rTop > 1e-6)
                    {
                        double tmp = rBot; rBot = rTop; rTop = tmp;
                        az = -az;
                        ay = -ay;
                    }
                    if (rBot <= 1e-6)
                    {
                        solid.Dispose();
                        return null;
                    }
                    solid.CreateFrustum(prim.Height, rBot, rBot, Math.Max(0.0, rTop));
                }
                else
                {
                    solid.Dispose();
                    return null;
                }

                Matrix3d xform = Matrix3d.AlignCoordinateSystem(
                    Point3d.Origin,
                    Vector3d.XAxis,
                    Vector3d.YAxis,
                    Vector3d.ZAxis,
                    new Point3d(prim.Center.X, prim.Center.Y, prim.Center.Z),
                    new Vector3d(ax.X, ax.Y, ax.Z),
                    new Vector3d(ay.X, ay.Y, ay.Z),
                    new Vector3d(az.X, az.Y, az.Z));

                solid.TransformBy(xform);
                if (solid.IsNull)
                {
                    solid.Dispose();
                    return null;
                }
                return solid;
            }
            catch
            {
                return null;
            }
        }

        private static SubDMesh? TryCreateLocalSubDMesh(RepairedShell shell, Vec3 localOrigin)
        {
            try
            {
                var pts = new Point3dCollection();
                for (int i = 0; i < shell.Vertices.Count; i++)
                {
                    Vec3 v = shell.Vertices[i];
                    pts.Add(new Point3d(v.X - localOrigin.X, v.Y - localOrigin.Y, v.Z - localOrigin.Z));
                }

                var faces = new Int32Collection();
                for (int i = 0; i < shell.Triangles.Count; i++)
                {
                    Triangle t = shell.Triangles[i];
                    faces.Add(3);
                    faces.Add(t.A);
                    faces.Add(t.B);
                    faces.Add(t.C);
                }

                var mesh = new SubDMesh();
                mesh.SetSubDMesh(pts, faces, 0);
                return mesh;
            }
            catch
            {
                return null;
            }
        }

        private static Solid3d? TryConvertLocalSubDMeshToSolid(SubDMesh localMesh, bool optimize)
        {
            try
            {
                Solid3d solid = localMesh.ConvertToSolid(false, optimize);
                if (solid != null && !solid.IsNull)
                    return solid;
                solid?.Dispose();
            }
            catch
            {
                if (optimize)
                {
                    try
                    {
                        Solid3d solid = localMesh.ConvertToSolid(false, false);
                        if (solid != null && !solid.IsNull)
                            return solid;
                        solid?.Dispose();
                    }
                    catch { }
                }
            }
            return null;
        }

        private static Solid3d? TryThickenLocalSubDMesh(SubDMesh localMesh, double thickness, bool optimize)
        {
            Autodesk.AutoCAD.DatabaseServices.Surface? surf = null;
            try { surf = localMesh.ConvertToSurface(false, optimize); }
            catch
            {
                if (optimize)
                {
                    try { surf = localMesh.ConvertToSurface(false, false); }
                    catch { surf = null; }
                }
            }

            if (surf == null) return null;

            using (surf)
            {
                try
                {
                    Entity thickened = surf.Thicken(thickness, true);
                    if (thickened is Solid3d s && !s.IsNull)
                        return s;
                    thickened?.Dispose();
                }
                catch { }
            }
            return null;
        }

        private static Solid3d? TryCreateBoundingBoxSolid(RepairedShell shell)
        {
            try
            {
                double sx = Math.Max(shell.MaxBounds.X - shell.MinBounds.X, 1e-4);
                double sy = Math.Max(shell.MaxBounds.Y - shell.MinBounds.Y, 1e-4);
                double sz = Math.Max(shell.MaxBounds.Z - shell.MinBounds.Z, 1e-4);
                double cx = 0.5 * (shell.MinBounds.X + shell.MaxBounds.X);
                double cy = 0.5 * (shell.MinBounds.Y + shell.MaxBounds.Y);
                double cz = 0.5 * (shell.MinBounds.Z + shell.MaxBounds.Z);

                var solid = new Solid3d();
                solid.CreateBox(sx, sy, sz);
                solid.TransformBy(Matrix3d.Displacement(new Vector3d(cx, cy, cz)));
                return solid;
            }
            catch
            {
                return null;
            }
        }

        private static ShapeKey ComputeShapeKey(RepairedShell shell, Vec3 origin, double tol)
        {
            double invStep = 1.0 / Math.Max(tol * 2.0, 1e-5);
            ulong h1 = 14695981039346656037UL;
            ulong h2 = 1099511628211UL ^ 0x9E3779B97F4A7C15UL;

            static void Mix(ref ulong a, ref ulong b, long val)
            {
                ulong u = unchecked((ulong)val);
                a = (a ^ u) * 1099511628211UL;
                b = (b ^ (u * 0xBF58476D1CE4E5B9UL)) * 1099511628211UL;
            }

            for (int i = 0; i < shell.Vertices.Count; i++)
            {
                Vec3 v = shell.Vertices[i];
                Mix(ref h1, ref h2, (long)Math.Round((v.X - origin.X) * invStep));
                Mix(ref h1, ref h2, (long)Math.Round((v.Y - origin.Y) * invStep));
                Mix(ref h1, ref h2, (long)Math.Round((v.Z - origin.Z) * invStep));
            }

            for (int i = 0; i < shell.Triangles.Count; i++)
            {
                Triangle t = shell.Triangles[i];
                Mix(ref h1, ref h2, t.A);
                Mix(ref h1, ref h2, t.B);
                Mix(ref h1, ref h2, t.C);
            }

            return new ShapeKey(shell.Vertices.Count, shell.Triangles.Count, h1, h2);
        }

        private static UnitsValue MapUnits(UnitSystem u) => u switch
        {
            UnitSystem.Millimeters => UnitsValue.Millimeters,
            UnitSystem.Centimeters => UnitsValue.Centimeters,
            UnitSystem.Meters => UnitsValue.Meters,
            UnitSystem.Inches => UnitsValue.Inches,
            UnitSystem.Feet => UnitsValue.Feet,
            _ => UnitsValue.Meters
        };
    }
}
