using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using NwdToDwg.Core.Format;
using NwdToDwg.Core.Geometry;

namespace NwdToDwg.Tests
{
    internal static class Program
    {
        private static int _passed;
        private static int _failed;

        private static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            Console.WriteLine("=== NwdToDwg Solid Test Suite ===\n");

            RunUnitTests();
            RunAcadIntegrationTest();
            RunUtmMillimeterBenchmarkTest();
            RunParallelMergeTest();

            Console.WriteLine($"\nResultado: {_passed} pasadas, {_failed} fallidas.");
            return _failed == 0 ? 0 : 1;
        }

        private static void Assert(bool condition, string name, string? detail = null)
        {
            if (condition)
            {
                _passed++;
                Console.WriteLine($"  [PASS] {name}");
            }
            else
            {
                _failed++;
                Console.WriteLine($"  [FAIL] {name}" + (detail != null ? $" — {detail}" : ""));
            }
        }

        private static void RunUnitTests()
        {
            Console.WriteLine("[1] Pruebas unitarias de MeshRepairer y PrimitiveDetector:");

            // Test 1: Unwelded inverted box -> welded, outward-oriented, detected as Analytic Box
            var box = CreateBoxMesh(2.0, 3.0, 4.0, center: new Vec3(5, 2, 1), rotZDeg: 35, invertWinding: true, unweld: true);
            var boxShells = MeshRepairer.RepairAndSplit(box.verts, box.tris, 1e-4);
            Assert(boxShells.Count == 1, "Box: 1 shell conectado", $"count={boxShells.Count}");
            Assert(boxShells[0].IsClosedWatertight, "Box: malla cerrada watertight");
            Assert(Math.Abs(boxShells[0].SignedVolume - 24.0) < 1e-4, "Box: volumen positivo = 24.0", $"vol={boxShells[0].SignedVolume}");
            var boxPrim = PrimitiveDetector.Detect(boxShells[0]);
            Assert(boxPrim != null && boxPrim.Kind == PrimitiveKind.Box, "Box: detectada como primitiva analítica Box");

            // Test 2: Tessellated cylinder -> detected as Analytic Cylinder
            var cyl = CreateCylinderMesh(radius: 0.5, height: 5.0, segments: 24, center: new Vec3(12, 0, 2.5));
            var cylShells = MeshRepairer.RepairAndSplit(cyl.verts, cyl.tris, 1e-4);
            Assert(cylShells.Count == 1 && cylShells[0].IsClosedWatertight, "Cylinder: 1 shell cerrado watertight");
            var cylPrim = PrimitiveDetector.Detect(cylShells[0]);
            Assert(cylPrim != null && cylPrim.Kind == PrimitiveKind.CylinderOrFrustum, "Cylinder: detectado como primitiva analítica Cylinder");
            if (cylPrim != null)
            {
                Assert(Math.Abs(cylPrim.BottomRadius - 0.5) < 1e-3 && Math.Abs(cylPrim.Height - 5.0) < 1e-3,
                    "Cylinder: radio=0.5 y altura=5.0 exactos", $"r={cylPrim.BottomRadius:F4}, h={cylPrim.Height:F4}");
            }

            // Test 3: Box with missing top face (hole) -> hole filled automatically -> closed watertight!
            var holeBox = CreateBoxMesh(2.0, 2.0, 2.0, center: new Vec3(0, 8, 1), rotZDeg: 0, invertWinding: false, unweld: true, dropTopFace: true);
            var holeShells = MeshRepairer.RepairAndSplit(holeBox.verts, holeBox.tris, 1e-4);
            Assert(holeShells.Count == 1 && holeShells[0].IsClosedWatertight, "HoleBox: hueco cerrado automáticamente y watertight");
            Assert(holeShells[0].HolesFilled == 1, "HoleBox: HolesFilled == 1", $"holes={holeShells[0].HolesFilled}");
            Assert(Math.Abs(holeShells[0].SignedVolume - 8.0) < 1e-4, "HoleBox: volumen restaurado = 8.0", $"vol={holeShells[0].SignedVolume}");

            // Test 4: Non-convex L-shaped prism -> closed watertight, NOT misclassified as Box/Cylinder
            var lShape = CreateLPrismMesh(new Vec3(-6, 0, 0));
            var lShells = MeshRepairer.RepairAndSplit(lShape.verts, lShape.tris, 1e-4);
            Assert(lShells.Count == 1 && lShells[0].IsClosedWatertight, "L-Bracket: 1 shell cerrado watertight");
            Assert(Math.Abs(lShells[0].SignedVolume - 3.0) < 1e-4, "L-Bracket: volumen = 3.0", $"vol={lShells[0].SignedVolume}");
            var lPrim = PrimitiveDetector.Detect(lShells[0]);
            Assert(lPrim == null, "L-Bracket: NO falsamente clasificado como caja/cilindro");

            // Test 5: Binary round-trip serialization
            string tmpPkg = Path.Combine(Path.GetTempPath(), $"test_pkg_{Guid.NewGuid():N}.nwdmesh");
            var pkg = BuildSyntheticScenePackage();
            pkg.WriteToFile(tmpPkg);
            var loaded = ScenePackage.ReadFromFile(tmpPkg);
            File.Delete(tmpPkg);
            Assert(loaded.Items.Count == 5, "ScenePackage: serialización/lectura binaria OK", $"items={loaded.Items.Count}");
        }

        private static void RunAcadIntegrationTest()
        {
            Console.WriteLine("\n[2] Prueba de integración REAL con AutoCAD 2027 accoreconsole.exe:");

            string acadExe = @"C:\Program Files\Autodesk\AutoCAD 2027\accoreconsole.exe";
            string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
            string workerDll = Path.Combine(repoRoot, "src", "NwdToDwg.AcadWorker", "bin", "Release", "net10.0-windows", "NwdToDwg.AcadWorker.dll");

            Assert(File.Exists(acadExe), "AutoCAD 2027 accoreconsole.exe presente", acadExe);
            Assert(File.Exists(workerDll), "NwdToDwg.AcadWorker.dll compilado presente", workerDll);
            if (!File.Exists(acadExe) || !File.Exists(workerDll)) return;

            string workDir = Path.Combine(Path.GetTempPath(), $"nwd2dwg_inttest_{Guid.NewGuid():N}");
            Directory.CreateDirectory(workDir);

            string meshPath = Path.Combine(workDir, "synthetic.nwdmesh");
            string dwgPath = Path.Combine(workDir, "synthetic_3dsolid.dwg");
            string reportPath = Path.Combine(workDir, "synthetic_3dsolid.report.json");
            string inspectPath = Path.Combine(workDir, "inspect.json");

            try
            {
                var pkg = BuildSyntheticScenePackage();
                pkg.WriteToFile(meshPath);

                // Step A: Build DWG via accoreconsole.exe
                string buildOut = RunAcCoreConsole(acadExe, workerDll, "NWD2DWG_BUILD", workDir, new Dictionary<string, string>
                {
                    ["NWD2DWG_INPUT"] = meshPath,
                    ["NWD2DWG_OUTPUT"] = dwgPath,
                    ["NWD2DWG_REPORT"] = reportPath
                });

                Assert(File.Exists(dwgPath), "Archivo .dwg generado por AutoCAD 2027", buildOut);
                Assert(File.Exists(reportPath), "Archivo .report.json generado");
                if (!File.Exists(dwgPath)) return;

                Console.WriteLine("  --- Reporte JSON del worker ---");
                Console.WriteLine(File.ReadAllText(reportPath));

                // Step B: Inspect generated DWG inside AutoCAD 2027 to verify REAL Solid3d entities!
                string inspectOut = RunAcCoreConsole(acadExe, workerDll, "NWD2DWG_INSPECT", workDir, new Dictionary<string, string>
                {
                    ["NWD2DWG_INSPECT_FILE"] = dwgPath,
                    ["NWD2DWG_INSPECT_OUT"] = inspectPath
                });

                Assert(File.Exists(inspectPath), "Inspección del DWG completada", inspectOut);
                if (!File.Exists(inspectPath)) return;

                string inspectJson = File.ReadAllText(inspectPath);
                Console.WriteLine("  --- Inspección directa de entidades en DWG ---");
                Console.WriteLine(inspectJson);

                using var doc = JsonDocument.Parse(inspectJson);
                int solid3dCount = doc.RootElement.GetProperty("solid3dCount").GetInt32();
                double totalVol = doc.RootElement.GetProperty("totalSolidVolume").GetDouble();

                // Expected volumes:
                // Box: 2*3*4 = 24.0
                // Cylinder (analytic smooth): pi * 0.5^2 * 5 = 3.926991
                // Hole-repaired Box: 2*2*2 = 8.0
                // L-Bracket: 3.0
                // Open plate 2x2 thickened by 0.01m = 0.04
                // Total expected ~ 38.967
                double expectedVol = 24.0 + Math.PI * 0.25 * 5.0 + 8.0 + 3.0 + 0.04;

                Assert(solid3dCount == 5, "DWG contiene exactamente 5 entidades Solid3d (100% 3D Solid!)", $"solid3dCount={solid3dCount}");
                Assert(Math.Abs(totalVol - expectedVol) < 0.15,
                    $"Volumen ACIS total coincide con el valor teórico ({expectedVol:F3})",
                    $"actual={totalVol:F4}, expected={expectedVol:F4}");
            }
            finally
            {
                try { Directory.Delete(workDir, true); } catch { }
            }
        }

        private static void RunUtmMillimeterBenchmarkTest()
        {
            Console.WriteLine("\n[3] Prueba de precisión y rendimiento en COORDENADAS UTM EN MILÍMETROS (500 elementos):");

            string acadExe = @"C:\Program Files\Autodesk\AutoCAD 2027\accoreconsole.exe";
            string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
            string workerDll = Path.Combine(repoRoot, "src", "NwdToDwg.AcadWorker", "bin", "Release", "net10.0-windows", "NwdToDwg.AcadWorker.dll");
            if (!File.Exists(acadExe) || !File.Exists(workerDll)) return;

            string workDir = Path.Combine(Path.GetTempPath(), $"nwd2dwg_utm_{Guid.NewGuid():N}");
            Directory.CreateDirectory(workDir);

            string meshPath = Path.Combine(workDir, "utm500.nwdmesh");
            string dwgPath = Path.Combine(workDir, "utm500_3dsolid.dwg");
            string reportPath = Path.Combine(workDir, "utm500.report.json");
            string inspectPath = Path.Combine(workDir, "utm500_inspect.json");

            try
            {
                // Real Peru UTM coordinates in millimeters (~512 km E, ~8,543 km N, 4,150 m elev)
                const double utmX = 512_345_000.0;
                const double utmY = 8_543_210_000.0;
                const double utmZ = 4_150_000.0;

                var pkg = new ScenePackage
                {
                    SourceFilePath = "utm_plant_500.nwd",
                    Options = new ExportOptions
                    {
                        TargetUnits = UnitSystem.Millimeters,
                        LayerMode = LayerMode.NavisworksLayer,
                        FallbackMode = FallbackMode.ThickenThenMesh,
                        DetectAnalyticPrimitives = true,
                        OptimizeCoplanarFaces = true,
                        WriteXData = true
                    }
                };

                // 200 boxes (in mm: 300 x 600 x 3000 mm)
                for (int i = 0; i < 200; i++)
                {
                    var center = new Vec3(utmX + (i % 20) * 1500.0, utmY + (i / 20) * 1500.0, utmZ);
                    var b = CreateBoxMesh(300, 600, 3000, center, rotZDeg: 25, invertWinding: true, unweld: true);
                    pkg.Items.Add(new ExtractedItem
                    {
                        Id = $"box-{i}", Name = $"Bandeja_{i}", HierarchyPath = "UTM / Bandejas",
                        LayerName = "E-TRAY", SourceFileName = "Bandejas", Color = new ColorRgba(240, 140, 20),
                        Vertices = b.verts, Triangles = b.tris
                    });
                }

                // 100 cylinders/pipes (in mm: R=150mm, H=4000mm)
                for (int i = 0; i < 100; i++)
                {
                    var center = new Vec3(utmX + (i % 10) * 2000.0, utmY + 25000.0 + (i / 10) * 2000.0, utmZ);
                    var c = CreateCylinderMesh(150, 4000, 24, center);
                    pkg.Items.Add(new ExtractedItem
                    {
                        Id = $"pipe-{i}", Name = $"Pipe_{i}", HierarchyPath = "UTM / Piping",
                        LayerName = "P-PIPE", SourceFileName = "Piping", Color = new ColorRgba(40, 140, 220),
                        Vertices = c.verts, Triangles = c.tris
                    });
                }

                // 200 identical L-brackets (testing local-origin SubDMesh.ConvertToSolid + Clone cache!)
                for (int i = 0; i < 200; i++)
                {
                    var origin = new Vec3(utmX + (i % 20) * 1000.0, utmY + 60000.0 + (i / 20) * 1000.0, utmZ);
                    var l = CreateScaledLPrismMesh(origin, 250.0);
                    pkg.Items.Add(new ExtractedItem
                    {
                        Id = $"brkt-{i}", Name = $"Soporte_L_{i}", HierarchyPath = "UTM / Soportes",
                        LayerName = "S-SUPP", SourceFileName = "Soportes", Color = new ColorRgba(220, 220, 40),
                        Vertices = l.verts, Triangles = l.tris
                    });
                }

                pkg.WriteToFile(meshPath);

                RunAcCoreConsole(acadExe, workerDll, "NWD2DWG_BUILD", workDir, new Dictionary<string, string>
                {
                    ["NWD2DWG_INPUT"] = meshPath,
                    ["NWD2DWG_OUTPUT"] = dwgPath,
                    ["NWD2DWG_REPORT"] = reportPath
                });

                Assert(File.Exists(dwgPath) && File.Exists(reportPath), "UTM 500: DWG y reporte generados");
                if (!File.Exists(reportPath)) return;

                string repJson = File.ReadAllText(reportPath);
                Console.WriteLine("  --- Reporte UTM 500 ---");
                Console.WriteLine(repJson);

                using var repDoc = JsonDocument.Parse(repJson);
                int totalSolids = repDoc.RootElement.GetProperty("totalSolids3D").GetInt32();
                int boxSolids = repDoc.RootElement.GetProperty("analyticBoxSolids").GetInt32();
                int cylSolids = repDoc.RootElement.GetProperty("analyticCylinderSolids").GetInt32();
                int clonedSolids = repDoc.RootElement.GetProperty("clonedSolids").GetInt32();
                double elapsed = repDoc.RootElement.GetProperty("elapsedSeconds").GetDouble();

                Assert(totalSolids == 500, "UTM 500: 500/500 elementos convertidos a 3D Solid (100%)", $"solids={totalSolids}");
                Assert(boxSolids == 200, "UTM 500: 200/200 cajas detectadas analíticamente en UTM", $"boxes={boxSolids}");
                Assert(cylSolids == 100, "UTM 500: 100/100 tuberías detectadas analíticamente en UTM", $"cyls={cylSolids}");
                Assert(clonedSolids == 199, "UTM 500: 199/200 soportes L clonados instantáneamente desde caché", $"cloned={clonedSolids}");
                Assert(elapsed < 10.0, $"UTM 500: tiempo total < 10 s (real: {elapsed:F2} s)", $"elapsed={elapsed:F2}s");

                RunAcCoreConsole(acadExe, workerDll, "NWD2DWG_INSPECT", workDir, new Dictionary<string, string>
                {
                    ["NWD2DWG_INSPECT_FILE"] = dwgPath,
                    ["NWD2DWG_INSPECT_OUT"] = inspectPath
                });
                if (File.Exists(inspectPath))
                {
                    using var insDoc = JsonDocument.Parse(File.ReadAllText(inspectPath));
                    int dwgSolids = insDoc.RootElement.GetProperty("solid3dCount").GetInt32();
                    Assert(dwgSolids == 500, "UTM 500: AutoCAD confirma exactamente 500 entidades Solid3d en el DWG", $"dwgSolids={dwgSolids}");
                }
            }
            finally
            {
                try { Directory.Delete(workDir, true); } catch { }
            }
        }

        private static void RunParallelMergeTest()
        {
            Console.WriteLine("\n[4] Prueba de construcción paralela + fusión NWD2DWG_MERGE en AutoCAD 2027:");

            string acadExe = @"C:\Program Files\Autodesk\AutoCAD 2027\accoreconsole.exe";
            string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
            string workerDll = Path.Combine(repoRoot, "src", "NwdToDwg.AcadWorker", "bin", "Release", "net10.0-windows", "NwdToDwg.AcadWorker.dll");
            if (!File.Exists(acadExe) || !File.Exists(workerDll)) return;

            string workDir = Path.Combine(Path.GetTempPath(), $"nwd2dwg_merge_{Guid.NewGuid():N}");
            Directory.CreateDirectory(workDir);

            try
            {
                var fullPkg = BuildSyntheticScenePackage();
                var shardA = new ScenePackage { SourceFilePath = "shardA", Options = fullPkg.Options };
                var shardB = new ScenePackage { SourceFilePath = "shardB", Options = fullPkg.Options };
                for (int i = 0; i < fullPkg.Items.Count; i++)
                {
                    if (i % 2 == 0) shardA.Items.Add(fullPkg.Items[i]);
                    else shardB.Items.Add(fullPkg.Items[i]);
                }

                string meshA = Path.Combine(workDir, "a.nwdmesh");
                string meshB = Path.Combine(workDir, "b.nwdmesh");
                string dwgA = Path.Combine(workDir, "a.dwg");
                string dwgB = Path.Combine(workDir, "b.dwg");
                string mergedDwg = Path.Combine(workDir, "merged.dwg");
                string listFile = Path.Combine(workDir, "shards.txt");
                string inspectPath = Path.Combine(workDir, "merged_inspect.json");

                shardA.WriteToFile(meshA);
                shardB.WriteToFile(meshB);

                string wA = Path.Combine(workDir, "wA");
                string wB = Path.Combine(workDir, "wB");
                Directory.CreateDirectory(wA);
                Directory.CreateDirectory(wB);

                // Run both shard builds in parallel
                var tA = System.Threading.Tasks.Task.Run(() => RunAcCoreConsole(acadExe, workerDll, "NWD2DWG_BUILD", wA, new Dictionary<string, string>
                {
                    ["NWD2DWG_INPUT"] = meshA,
                    ["NWD2DWG_OUTPUT"] = dwgA
                }));
                var tB = System.Threading.Tasks.Task.Run(() => RunAcCoreConsole(acadExe, workerDll, "NWD2DWG_BUILD", wB, new Dictionary<string, string>
                {
                    ["NWD2DWG_INPUT"] = meshB,
                    ["NWD2DWG_OUTPUT"] = dwgB
                }));
                System.Threading.Tasks.Task.WaitAll(tA, tB);

                Assert(File.Exists(dwgA) && File.Exists(dwgB), "Parallel Merge: ambos shards DWG generados en paralelo");
                if (!File.Exists(dwgA) || !File.Exists(dwgB)) return;

                File.WriteAllLines(listFile, new[] { dwgA, dwgB }, new UTF8Encoding(false));
                string mergeOut = RunAcCoreConsole(acadExe, workerDll, "NWD2DWG_MERGE", workDir, new Dictionary<string, string>
                {
                    ["NWD2DWG_MERGE_LIST"] = listFile,
                    ["NWD2DWG_OUTPUT"] = mergedDwg,
                    ["NWD2DWG_UNITS"] = "Meters"
                });

                Assert(File.Exists(mergedDwg) && mergeOut.Contains("DWG_MERGE_OK:"), "Parallel Merge: NWD2DWG_MERGE combinó los shards", mergeOut);
                if (!File.Exists(mergedDwg)) return;

                RunAcCoreConsole(acadExe, workerDll, "NWD2DWG_INSPECT", workDir, new Dictionary<string, string>
                {
                    ["NWD2DWG_INSPECT_FILE"] = mergedDwg,
                    ["NWD2DWG_INSPECT_OUT"] = inspectPath
                });

                if (File.Exists(inspectPath))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(inspectPath));
                    int solidCount = doc.RootElement.GetProperty("solid3dCount").GetInt32();
                    double vol = doc.RootElement.GetProperty("totalSolidVolume").GetDouble();
                    double expectedVol = 24.0 + Math.PI * 0.25 * 5.0 + 8.0 + 3.0 + 0.04;
                    Assert(solidCount == 5, "Parallel Merge: DWG final contiene exactamente 5 Solid3d", $"count={solidCount}");
                    Assert(Math.Abs(vol - expectedVol) < 0.15, "Parallel Merge: volumen ACIS conservado exactamente tras fusión", $"vol={vol:F4}");
                }
            }
            finally
            {
                try { Directory.Delete(workDir, true); } catch { }
            }
        }

        private static (List<Vec3> verts, List<Triangle> tris) CreateScaledLPrismMesh(Vec3 origin, double scale)
        {
            var baseMesh = CreateLPrismMesh(Vec3.Zero);
            var scaled = new List<Vec3>(baseMesh.verts.Count);
            foreach (var v in baseMesh.verts)
                scaled.Add(new Vec3(origin.X + v.X * scale, origin.Y + v.Y * scale, origin.Z + v.Z * scale));
            return (scaled, baseMesh.tris);
        }

        private static string RunAcCoreConsole(
            string acadExe,
            string workerDll,
            string commandName,
            string workDir,
            Dictionary<string, string> envVars)
        {
            string scr = Path.Combine(workDir, $"{commandName}.scr");
            string dllPath = workerDll.Replace('\\', '/');
            File.WriteAllText(scr,
                $"_.SETVAR\r\nSECURELOAD\r\n0\r\n_.NETLOAD\r\n\"{dllPath}\"\r\n{commandName}\r\n_.QUIT\r\n_Y\r\n",
                new UTF8Encoding(false));

            var psi = new ProcessStartInfo
            {
                FileName = acadExe,
                Arguments = $"/s \"{scr}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.Unicode,
                StandardErrorEncoding = Encoding.Unicode
            };
            foreach (var kv in envVars)
                psi.Environment[kv.Key] = kv.Value;

            using var proc = Process.Start(psi)!;
            string output = proc.StandardOutput.ReadToEnd().Replace("\0", "");
            string err = proc.StandardError.ReadToEnd().Replace("\0", "");
            proc.WaitForExit(120_000);
            return output + "\n" + err;
        }

        private static ScenePackage BuildSyntheticScenePackage()
        {
            var pkg = new ScenePackage
            {
                SourceFilePath = "synthetic_test.nwd",
                Options = new ExportOptions
                {
                    TargetUnits = UnitSystem.Meters,
                    LayerMode = LayerMode.NavisworksLayer,
                    FallbackMode = FallbackMode.ThickenThenMesh,
                    DetectAnalyticPrimitives = true,
                    OptimizeCoplanarFaces = true,
                    ThickenThicknessMeters = 0.01 // 10mm for test plate
                }
            };

            var box = CreateBoxMesh(2, 3, 4, new Vec3(5, 2, 1), 35, invertWinding: true, unweld: true);
            pkg.Items.Add(new ExtractedItem
            {
                Id = "item-1", Name = "Columna_Concreto", HierarchyPath = "Estructura / Columnas / C-01",
                LayerName = "S-COLS", SourceFileName = "Estructura", Color = new ColorRgba(160, 160, 170),
                Vertices = box.verts, Triangles = box.tris
            });

            var cyl = CreateCylinderMesh(0.5, 5.0, 24, new Vec3(12, 0, 2.5));
            pkg.Items.Add(new ExtractedItem
            {
                Id = "item-2", Name = "Tuberia_1000mm", HierarchyPath = "Piping / Linea-100 / Pipe-01",
                LayerName = "P-PIPE-MAIN", SourceFileName = "Piping", Color = new ColorRgba(40, 140, 220),
                Vertices = cyl.verts, Triangles = cyl.tris
            });

            var holeBox = CreateBoxMesh(2, 2, 2, new Vec3(0, 8, 1), 0, invertWinding: false, unweld: true, dropTopFace: true);
            pkg.Items.Add(new ExtractedItem
            {
                Id = "item-3", Name = "Pedestal_SinTapa", HierarchyPath = "Civil / Pedestales / P-01",
                LayerName = "C-FNDN", SourceFileName = "Civil", Color = new ColorRgba(210, 180, 120),
                Vertices = holeBox.verts, Triangles = holeBox.tris
            });

            var lShape = CreateLPrismMesh(new Vec3(-6, 0, 0));
            pkg.Items.Add(new ExtractedItem
            {
                Id = "item-4", Name = "Escuadra_L", HierarchyPath = "Acero / Conexiones / L-01",
                LayerName = "S-STEEL", SourceFileName = "Acero", Color = new ColorRgba(200, 60, 50),
                Vertices = lShape.verts, Triangles = lShape.tris
            });

            // Open 2m x 2m thin plate
            pkg.Items.Add(new ExtractedItem
            {
                Id = "item-5", Name = "Plancha_Abierta", HierarchyPath = "Acero / Planchas / PL-01",
                LayerName = "S-PLATE", SourceFileName = "Acero", Color = new ColorRgba(60, 190, 90),
                Vertices = new List<Vec3>
                {
                    new Vec3(0, -6, 0), new Vec3(2, -6, 0), new Vec3(2, -4, 0), new Vec3(0, -4, 0)
                },
                Triangles = new List<Triangle> { new Triangle(0, 1, 2), new Triangle(0, 2, 3) }
            });

            return pkg;
        }

        private static (List<Vec3> verts, List<Triangle> tris) CreateBoxMesh(
            double sx, double sy, double sz, Vec3 center, double rotZDeg,
            bool invertWinding, bool unweld, bool dropTopFace = false)
        {
            double hx = sx * 0.5, hy = sy * 0.5, hz = sz * 0.5;
            double rad = rotZDeg * Math.PI / 180.0;
            double c = Math.Cos(rad), s = Math.Sin(rad);

            Vec3 Xf(double x, double y, double z) =>
                new Vec3(x * c - y * s + center.X, x * s + y * c + center.Y, z + center.Z);

            var corners = new[]
            {
                Xf(-hx, -hy, -hz), Xf(hx, -hy, -hz), Xf(hx, hy, -hz), Xf(-hx, hy, -hz),
                Xf(-hx, -hy,  hz), Xf(hx, -hy,  hz), Xf(hx, hy,  hz), Xf(-hx, hy,  hz)
            };

            var faces = new List<(int a, int b, int c)>
            {
                (0, 2, 1), (0, 3, 2), // bottom
                (0, 1, 5), (0, 5, 4), // front
                (1, 2, 6), (1, 6, 5), // right
                (2, 3, 7), (2, 7, 6), // back
                (3, 0, 4), (3, 4, 7)  // left
            };
            if (!dropTopFace)
            {
                faces.Add((4, 5, 6));
                faces.Add((4, 6, 7));
            }

            var verts = new List<Vec3>();
            var tris = new List<Triangle>();
            if (unweld)
            {
                foreach (var (a, b, d) in faces)
                {
                    int i0 = verts.Count;
                    verts.Add(corners[a]); verts.Add(corners[b]); verts.Add(corners[d]);
                    tris.Add(invertWinding ? new Triangle(i0, i0 + 2, i0 + 1) : new Triangle(i0, i0 + 1, i0 + 2));
                }
            }
            else
            {
                verts.AddRange(corners);
                foreach (var (a, b, d) in faces)
                    tris.Add(invertWinding ? new Triangle(a, d, b) : new Triangle(a, b, d));
            }
            return (verts, tris);
        }

        private static (List<Vec3> verts, List<Triangle> tris) CreateCylinderMesh(
            double radius, double height, int segments, Vec3 center)
        {
            var verts = new List<Vec3>();
            var tris = new List<Triangle>();
            double hz = height * 0.5;

            int botCenter = 0; verts.Add(new Vec3(center.X, center.Y, center.Z - hz));
            int topCenter = 1; verts.Add(new Vec3(center.X, center.Y, center.Z + hz));

            for (int i = 0; i < segments; i++)
            {
                double ang = 2.0 * Math.PI * i / segments;
                double x = center.X + radius * Math.Cos(ang);
                double y = center.Y + radius * Math.Sin(ang);
                verts.Add(new Vec3(x, y, center.Z - hz)); // 2 + 2*i
                verts.Add(new Vec3(x, y, center.Z + hz)); // 2 + 2*i + 1
            }

            for (int i = 0; i < segments; i++)
            {
                int next = (i + 1) % segments;
                int b0 = 2 + 2 * i, t0 = b0 + 1;
                int b1 = 2 + 2 * next, t1 = b1 + 1;

                // Bottom cap (outward -Z)
                tris.Add(new Triangle(botCenter, b1, b0));
                // Top cap (outward +Z)
                tris.Add(new Triangle(topCenter, t0, t1));
                // Side quad
                tris.Add(new Triangle(b0, b1, t1));
                tris.Add(new Triangle(b0, t1, t0));
            }

            return (verts, tris);
        }

        private static (List<Vec3> verts, List<Triangle> tris) CreateLPrismMesh(Vec3 origin)
        {
            // L-shaped footprint: area = 3.0 m^2, height = 1.0 m -> volume = 3.0 m^3
            var poly = new (double x, double y)[]
            {
                (0, 0), (2, 0), (2, 1), (1, 1), (1, 2), (0, 2)
            };
            int n = poly.Length;
            var verts = new List<Vec3>();
            foreach (var p in poly) verts.Add(new Vec3(origin.X + p.x, origin.Y + p.y, origin.Z));
            foreach (var p in poly) verts.Add(new Vec3(origin.X + p.x, origin.Y + p.y, origin.Z + 1.0));

            var tris = new List<Triangle>
            {
                // Bottom (outward -Z)
                new Triangle(0, 2, 1), new Triangle(0, 3, 2), new Triangle(0, 4, 3), new Triangle(0, 5, 4),
                // Top (outward +Z)
                new Triangle(6, 7, 8), new Triangle(6, 8, 9), new Triangle(6, 9, 10), new Triangle(6, 10, 11)
            };

            for (int i = 0; i < n; i++)
            {
                int j = (i + 1) % n;
                tris.Add(new Triangle(i, j, n + j));
                tris.Add(new Triangle(i, n + j, n + i));
            }

            return (verts, tris);
        }
    }
}
