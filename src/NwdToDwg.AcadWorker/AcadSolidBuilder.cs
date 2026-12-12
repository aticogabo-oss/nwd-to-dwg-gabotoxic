using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using NwdToDwg.Core.Format;
using NwdToDwg.Core.Geometry;

namespace NwdToDwg.AcadWorker
{
    public static class AcadSolidBuilder
    {
        private const int MaxOptimizeTriangles = 1500;
        private const int MaxSolidMeshTriangles = 4000;
        private const int MaxThickenTriangles = 128;

        public static ConversionReport BuildDwgFromPackage(
            ScenePackage pkg,
            string outputDwgPath,
            Action<string>? log = null)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var options = pkg.Options ?? new ExportOptions();
            var report = new ConversionReport
            {
                SourceNwdPath = pkg.SourceFilePath,
                OutputDwgPath = outputDwgPath,
                TargetUnits = options.TargetUnits.ToString(),
                InputItems = pkg.Items.Count
            };

            double weldTol = options.GetWeldToleranceInTargetUnits();
            double thickenDist = Math.Max(options.GetThickenThicknessInTargetUnits(), 1e-4);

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

                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                    var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

                    for (int itemIdx = 0; itemIdx < pkg.Items.Count; itemIdx++)
                    {
                        ExtractedItem item = pkg.Items[itemIdx];
                        if (item.Vertices.Count < 3 || item.Triangles.Count == 0)
                            continue;

                        List<RepairedShell> shells;
                        try
                        {
                            shells = MeshRepairer.RepairAndSplit(
                                item.Vertices,
                                item.Triangles,
                                weldTol,
                                options.MaxHoleFillEdges);
                        }
                        catch (Exception ex)
                        {
                            report.FailedShells++;
                            report.Warnings.Add($"Error reparando '{item.Name}': {ex.Message}");
                            continue;
                        }

                        foreach (var shell in shells)
                        {
                            report.TotalShellsProcessed++;
                            report.HolesFilled += shell.HolesFilled;

                            if (shell.Triangles.Count >= 500 || !shell.IsClosedWatertight)
                            {
                                log?.Invoke($"[{itemIdx + 1}/{pkg.Items.Count}] Procesando '{item.Name}' ({shell.Triangles.Count} tris, closed={shell.IsClosedWatertight}, bnd={shell.BoundaryEdgeCount}, nm={shell.NonManifoldEdgeCount})...");
                            }

                            var shellSw = System.Diagnostics.Stopwatch.StartNew();
                            Entity? created = TryConvertShell(shell, item, options, thickenDist, report, out bool isFallbackMesh);
                            shellSw.Stop();

                            if (shellSw.ElapsedMilliseconds > 250 || report.TotalShellsProcessed <= 15 || report.TotalShellsProcessed % 50 == 0)
                            {
                                log?.Invoke($"[{itemIdx + 1}/{pkg.Items.Count}] '{item.Name}' ({shell.Triangles.Count} tris, closed={shell.IsClosedWatertight}, bnd={shell.BoundaryEdgeCount}) -> {created?.GetType().Name ?? "skip"} ({shellSw.ElapsedMilliseconds} ms)");
                            }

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
                                report.Warnings.Add($"Error agregando entidad '{item.Name}' al DWG: {ex.Message}");
                            }
                        }
                    }

                    tr.Commit();
                }

                try
                {
                    db.UpdateExt(true);
                }
                catch
                {
                    // Ignore empty drawing extents update errors
                }

                string? outDir = System.IO.Path.GetDirectoryName(outputDwgPath);
                if (!string.IsNullOrEmpty(outDir) && !System.IO.Directory.Exists(outDir))
                    System.IO.Directory.CreateDirectory(outDir);

                DwgVersion dwgVer = options.DwgVersionYear switch
                {
                    <= 2010 => DwgVersion.AC1024,
                    <= 2013 => DwgVersion.AC1027,
                    _ => DwgVersion.AC1032 // AutoCAD 2018-2027 native format
                };

                db.SaveAs(outputDwgPath, dwgVer);

                sw.Stop();
                report.LayersCreated = layerMgr.LayersCreated;
                report.ElapsedSeconds = sw.Elapsed.TotalSeconds;
                return report;
            }
            finally
            {
                HostApplicationServices.WorkingDatabase = prevWorkingDb;
            }
        }

        private static Entity? TryConvertShell(
            RepairedShell shell,
            ExtractedItem item,
            ExportOptions options,
            double thickenDist,
            ConversionReport report,
            out bool isFallbackMesh)
        {
            isFallbackMesh = false;

            // 1. Exact Analytic Primitive fast path (smooth true ACIS boxes & cylinders/cones)
            if (options.DetectAnalyticPrimitives && shell.IsClosedWatertight)
            {
                DetectedPrimitive? prim = PrimitiveDetector.Detect(shell);
                if (prim != null)
                {
                    Solid3d? primSolid = TryCreateAnalyticPrimitive(prim);
                    if (primSolid != null)
                    {
                        if (prim.Kind == PrimitiveKind.Box) report.AnalyticBoxSolids++;
                        else report.AnalyticCylinderSolids++;
                        return primSolid;
                    }
                }
            }

            // 2. Watertight closed manifold mesh -> SubDMesh -> Solid3d
            if (shell.IsClosedWatertight && shell.Triangles.Count <= MaxSolidMeshTriangles)
            {
                bool useOptimize = options.OptimizeCoplanarFaces && shell.Triangles.Count <= MaxOptimizeTriangles;
                Solid3d? solid = TrySubDMeshToSolid(shell, useOptimize);
                if (solid != null)
                {
                    report.MeshConvertedSolids++;
                    return solid;
                }
            }

            // 3. Fallback handling according to user preference
            if (options.FallbackMode == FallbackMode.StrictSolidOnly)
            {
                report.SkippedShells++;
                return null;
            }

            if (options.FallbackMode == FallbackMode.BoundingBoxSolid)
            {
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
            // 3a. Try converting open/repaired manifold mesh into Surface and thickening it into a real Solid3d
            //     (only when manifold and within safe ACIS offset complexity limit)
            if (shell.IsManifold && shell.Triangles.Count <= MaxThickenTriangles)
            {
                Solid3d? thickened = TryThickenShellToSolid(shell, thickenDist, options.OptimizeCoplanarFaces);
                if (thickened != null)
                {
                    report.ThickenedSolids++;
                    return thickened;
                }
            }

            // 3b. Last resort: keep geometry as SubDMesh on dedicated fallback layer so nothing is lost
            SubDMesh? fallbackMesh = TryCreateSubDMesh(shell);
            if (fallbackMesh != null)
            {
                isFallbackMesh = true;
                report.FallbackMeshes++;
                if (report.Warnings.Count < 100)
                {
                    report.Warnings.Add(
                        $"Malla abierta/no-sólida en '{item.Name}' (bordes abiertos={shell.BoundaryEdgeCount}, no-manifold={shell.NonManifoldEdgeCount}) → guardada como SubDMesh en '{options.FallbackLayerName}'.");
                }
                return fallbackMesh;
            }

            report.FailedShells++;
            if (report.Warnings.Count < 100)
                report.Warnings.Add($"No se pudo convertir cuerpo de '{item.Name}' ({shell.Triangles.Count} triángulos).");
            return null;
        }

        private static Solid3d? TryCreateAnalyticPrimitive(DetectedPrimitive prim)
        {
            try
            {
                var solid = new Solid3d();
                solid.SetDatabaseDefaults();

                Vec3 ax = prim.AxisX;
                Vec3 ay = prim.AxisY;
                Vec3 az = prim.AxisZ;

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
                        // Flip so bottom radius is > 0 (required by CreateFrustum)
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

        private static SubDMesh? TryCreateSubDMesh(RepairedShell shell)
        {
            try
            {
                var pts = new Point3dCollection();
                for (int i = 0; i < shell.Vertices.Count; i++)
                {
                    Vec3 v = shell.Vertices[i];
                    pts.Add(new Point3d(v.X, v.Y, v.Z));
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
                mesh.SetDatabaseDefaults();
                mesh.SetSubDMesh(pts, faces, 0);
                return mesh;
            }
            catch
            {
                return null;
            }
        }

        private static Solid3d? TrySubDMeshToSolid(RepairedShell shell, bool optimize)
        {
            using SubDMesh? mesh = TryCreateSubDMesh(shell);
            if (mesh == null) return null;

            try
            {
                Solid3d solid = mesh.ConvertToSolid(false, optimize);
                if (solid != null && !solid.IsNull)
                    return solid;
                solid?.Dispose();
            }
            catch
            {
                // Retry without coplanar optimization if ACIS face merging threw on sliver faces
                if (optimize)
                {
                    try
                    {
                        Solid3d solid = mesh.ConvertToSolid(false, false);
                        if (solid != null && !solid.IsNull)
                            return solid;
                        solid?.Dispose();
                    }
                    catch
                    {
                        // Fall through
                    }
                }
            }

            return null;
        }

        private static Solid3d? TryThickenShellToSolid(RepairedShell shell, double thickness, bool optimize)
        {
            using SubDMesh? mesh = TryCreateSubDMesh(shell);
            if (mesh == null) return null;

            // First try ConvertToSolid directly in case ACIS can close it anyway
            try
            {
                Solid3d direct = mesh.ConvertToSolid(false, false);
                if (direct != null && !direct.IsNull)
                    return direct;
                direct?.Dispose();
            }
            catch
            {
                // Expected for open shells
            }

            // Convert to Surface, then Thicken into Solid3d
            Autodesk.AutoCAD.DatabaseServices.Surface? surf = null;
            try
            {
                surf = mesh.ConvertToSurface(false, optimize);
            }
            catch
            {
                if (optimize)
                {
                    try { surf = mesh.ConvertToSurface(false, false); }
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
                catch
                {
                    // Could not thicken (e.g., severe self-intersection)
                }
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
                solid.SetDatabaseDefaults();
                solid.CreateBox(sx, sy, sz);
                solid.TransformBy(Matrix3d.Displacement(new Vector3d(cx, cy, cz)));
                return solid;
            }
            catch
            {
                return null;
            }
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
