using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Autodesk.AutoCAD.ApplicationServices.Core;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Runtime;
using NwdToDwg.Core.Format;

[assembly: CommandClass(typeof(NwdToDwg.AcadWorker.WorkerCommands))]

namespace NwdToDwg.AcadWorker
{
    public sealed class WorkerCommands
    {
        /// <summary>
        /// Main headless command invoked via accoreconsole.exe.
        /// Reads NWD2DWG_INPUT (.nwdmesh), NWD2DWG_OUTPUT (.dwg), and optional NWD2DWG_REPORT (.json).
        /// </summary>
        [CommandMethod("NWD2DWG_BUILD")]
        public void BuildDwgCommand()
        {
            var doc = Application.DocumentManager.MdiActiveDocument;
            var ed = doc?.Editor;

            void Log(string msg)
            {
                if (ed != null) ed.WriteMessage($"\n[NWD2DWG] {msg}");
                else Console.WriteLine($"[NWD2DWG] {msg}");
            }

            try
            {
                string? inputPath = Environment.GetEnvironmentVariable("NWD2DWG_INPUT");
                string? outputPath = Environment.GetEnvironmentVariable("NWD2DWG_OUTPUT");
                string? reportPath = Environment.GetEnvironmentVariable("NWD2DWG_REPORT");

                if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
                {
                    Log($"ERROR: Variable NWD2DWG_INPUT no encontrada o archivo inexistente: '{inputPath}'");
                    return;
                }

                if (string.IsNullOrWhiteSpace(outputPath))
                {
                    outputPath = Path.ChangeExtension(inputPath, ".dwg");
                }

                Log($"Leyendo paquete de geometría: {inputPath}");
                ScenePackage pkg = ScenePackage.ReadFromFile(inputPath);
                Log($"Elementos cargados: {pkg.Items.Count}. Construyendo 3D Solids en AutoCAD...");

                ConversionReport report = AcadSolidBuilder.BuildDwgFromPackage(pkg, outputPath!, Log);

                if (!string.IsNullOrWhiteSpace(reportPath))
                {
                    report.WriteJsonToFile(reportPath!);
                }

                Log(report.ToHumanSummary());
                Log($"DWG_BUILD_OK: {outputPath}");
            }
            catch (System.Exception ex)
            {
                Log($"DWG_BUILD_ERROR: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
            }
        }

        /// <summary>
        /// Merges multiple shard DWG files (produced by parallel accoreconsole workers) into a single
        /// native DWG using WblockCloneObjects, preserving all Solid3d entities, layers, colors, and XData.
        /// Reads NWD2DWG_MERGE_LIST (newline-separated shard DWG paths), NWD2DWG_OUTPUT, and NWD2DWG_UNITS.
        /// </summary>
        [CommandMethod("NWD2DWG_MERGE")]
        public void MergeDwgsCommand()
        {
            var doc = Application.DocumentManager.MdiActiveDocument;
            var ed = doc?.Editor;

            void Log(string msg)
            {
                if (ed != null) ed.WriteMessage($"\n[NWD2DWG] {msg}");
                else Console.WriteLine($"[NWD2DWG] {msg}");
            }

            try
            {
                string? listFile = Environment.GetEnvironmentVariable("NWD2DWG_MERGE_LIST");
                string? outputPath = Environment.GetEnvironmentVariable("NWD2DWG_OUTPUT");
                string? unitsStr = Environment.GetEnvironmentVariable("NWD2DWG_UNITS");

                if (string.IsNullOrWhiteSpace(listFile) || !File.Exists(listFile) || string.IsNullOrWhiteSpace(outputPath))
                {
                    Log("DWG_MERGE_ERROR: Variables NWD2DWG_MERGE_LIST o NWD2DWG_OUTPUT inválidas.");
                    return;
                }

                string[] shards = File.ReadAllLines(listFile!);
                using var destDb = new Database(buildDefaultDrawing: true, noDocument: true);
                Database prevDb = HostApplicationServices.WorkingDatabase;
                HostApplicationServices.WorkingDatabase = destDb;

                try
                {
                    if (Enum.TryParse<NwdToDwg.Core.Geometry.UnitSystem>(unitsStr, true, out var u))
                    {
                        destDb.Insunits = u switch
                        {
                            NwdToDwg.Core.Geometry.UnitSystem.Millimeters => UnitsValue.Millimeters,
                            NwdToDwg.Core.Geometry.UnitSystem.Centimeters => UnitsValue.Centimeters,
                            NwdToDwg.Core.Geometry.UnitSystem.Inches => UnitsValue.Inches,
                            NwdToDwg.Core.Geometry.UnitSystem.Feet => UnitsValue.Feet,
                            _ => UnitsValue.Meters
                        };
                        destDb.Measurement = (u == NwdToDwg.Core.Geometry.UnitSystem.Inches || u == NwdToDwg.Core.Geometry.UnitSystem.Feet)
                            ? MeasurementValue.English
                            : MeasurementValue.Metric;
                    }

                    ObjectId destMsId;
                    using (Transaction tr = destDb.TransactionManager.StartTransaction())
                    {
                        var bt = (BlockTable)tr.GetObject(destDb.BlockTableId, OpenMode.ForRead);
                        destMsId = bt[BlockTableRecord.ModelSpace];
                        tr.Commit();
                    }

                    int totalCloned = 0;
                    foreach (string rawPath in shards)
                    {
                        string shardPath = rawPath.Trim();
                        if (string.IsNullOrEmpty(shardPath) || !File.Exists(shardPath))
                            continue;

                        using var srcDb = new Database(false, true);
                        srcDb.ReadDwgFile(shardPath, FileOpenMode.OpenForReadAndAllShare, true, null);

                        var ids = new ObjectIdCollection();
                        using (Transaction srcTr = srcDb.TransactionManager.StartTransaction())
                        {
                            var srcBt = (BlockTable)srcTr.GetObject(srcDb.BlockTableId, OpenMode.ForRead);
                            var srcMs = (BlockTableRecord)srcTr.GetObject(srcBt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                            foreach (ObjectId id in srcMs)
                                ids.Add(id);
                            srcTr.Commit();
                        }

                        if (ids.Count > 0)
                        {
                            var idMap = new IdMapping();
                            srcDb.WblockCloneObjects(ids, destMsId, idMap, DuplicateRecordCloning.Ignore, false);
                            totalCloned += ids.Count;
                        }
                    }

                    try { destDb.UpdateExt(true); } catch { }

                    string? outDir = Path.GetDirectoryName(outputPath);
                    if (!string.IsNullOrEmpty(outDir) && !Directory.Exists(outDir))
                        Directory.CreateDirectory(outDir);

                    destDb.SaveAs(outputPath, DwgVersion.AC1032);
                    Log($"Fusión completada: {totalCloned:N0} entidades combinadas desde {shards.Length} procesos.");
                    Log($"DWG_MERGE_OK: {outputPath}");
                }
                finally
                {
                    HostApplicationServices.WorkingDatabase = prevDb;
                }
            }
            catch (System.Exception ex)
            {
                Log($"DWG_MERGE_ERROR: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
            }
        }

        /// <summary>
        /// Verification/inspection command: opens a DWG and counts exact AutoCAD entity types,
        /// total Solid3d volume, and layers, writing JSON to NWD2DWG_INSPECT_OUT.
        /// </summary>
        [CommandMethod("NWD2DWG_INSPECT")]
        public void InspectDwgCommand()
        {
            var doc = Application.DocumentManager.MdiActiveDocument;
            var ed = doc?.Editor;

            void Log(string msg)
            {
                if (ed != null) ed.WriteMessage($"\n[NWD2DWG_INSPECT] {msg}");
                else Console.WriteLine($"[NWD2DWG_INSPECT] {msg}");
            }

            try
            {
                string? dwgPath = Environment.GetEnvironmentVariable("NWD2DWG_INSPECT_FILE");
                string? outJson = Environment.GetEnvironmentVariable("NWD2DWG_INSPECT_OUT");

                if (string.IsNullOrWhiteSpace(dwgPath) || !File.Exists(dwgPath))
                {
                    Log($"ERROR: Archivo DWG no encontrado: '{dwgPath}'");
                    return;
                }

                var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                var layers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                double totalSolidVolume = 0.0;
                int solidCount = 0;

                using var db = new Database(false, true);
                db.ReadDwgFile(dwgPath, FileOpenMode.OpenForReadAndAllShare, true, null);

                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                    var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);

                    foreach (ObjectId id in ms)
                    {
                        var ent = tr.GetObject(id, OpenMode.ForRead) as Entity;
                        if (ent == null) continue;

                        string typeName = ent.GetType().Name;
                        counts[typeName] = counts.TryGetValue(typeName, out int c) ? c + 1 : 1;
                        layers.Add(ent.Layer);

                        if (ent is Solid3d s)
                        {
                            solidCount++;
                            try
                            {
                                totalSolidVolume += s.MassProperties.Volume;
                            }
                            catch
                            {
                                // Ignore massprop errors on degenerate solids
                            }
                        }
                    }

                    tr.Commit();
                }

                var sb = new StringBuilder();
                sb.AppendLine("{");
                sb.AppendLine($"  \"dwgPath\": \"{dwgPath.Replace("\\", "\\\\")}\",");
                sb.AppendLine($"  \"solid3dCount\": {solidCount},");
                sb.AppendLine($"  \"totalSolidVolume\": {totalSolidVolume.ToString("F6", CultureInfo.InvariantCulture)},");
                sb.Append("  \"entityCounts\": {");
                int idx = 0;
                foreach (var kv in counts)
                {
                    if (idx++ > 0) sb.Append(", ");
                    sb.Append($"\"{kv.Key}\": {kv.Value}");
                }
                sb.AppendLine("},");
                sb.Append("  \"layers\": [");
                idx = 0;
                foreach (var l in layers)
                {
                    if (idx++ > 0) sb.Append(", ");
                    sb.Append($"\"{l.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"");
                }
                sb.AppendLine("]");
                sb.AppendLine("}");

                string json = sb.ToString();
                if (!string.IsNullOrWhiteSpace(outJson))
                    File.WriteAllText(outJson!, json, Encoding.UTF8);

                Log(json);
                Log("INSPECT_OK");
            }
            catch (System.Exception ex)
            {
                Log($"INSPECT_ERROR: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }
}
