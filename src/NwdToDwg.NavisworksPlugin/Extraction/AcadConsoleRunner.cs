using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NwdToDwg.Core.Format;
using NwdToDwg.Core.Geometry;

namespace NwdToDwg.NavisworksPlugin.Extraction
{
    public sealed class AcadRunResult
    {
        public bool Success { get; set; }
        public bool Cancelled { get; set; }
        public int ExitCode { get; set; }
        public string OutputDwgPath { get; set; } = string.Empty;
        public string ReportJsonPath { get; set; } = string.Empty;
        public string StdOut { get; set; } = string.Empty;
        public string ErrorMessage { get; set; } = string.Empty;
    }

    public readonly struct BuildProgress
    {
        public readonly int DoneItems;
        public readonly int TotalItems;
        public readonly int TotalSolids;
        public readonly int ClonedSolids;
        public readonly int FallbackMeshes;

        public BuildProgress(int done, int total, int solids, int cloned, int meshes)
        {
            DoneItems = done;
            TotalItems = total;
            TotalSolids = solids;
            ClonedSolids = cloned;
            FallbackMeshes = meshes;
        }
    }

    /// <summary>
    /// Locates AutoCAD accoreconsole.exe and runs NwdToDwg.AcadWorker.dll headlessly
    /// to build true ACIS 3D Solids inside a native DWG file.
    /// </summary>
    public static class AcadConsoleRunner
    {
        public static string? FindAcCoreConsole(string? explicitPath = null)
        {
            if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
                return explicitPath;

            string? envPath = Environment.GetEnvironmentVariable("NWD2DWG_ACCORECONSOLE");
            if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath))
                return envPath;

            string[] candidates =
            {
                @"C:\Program Files\Autodesk\AutoCAD 2027\accoreconsole.exe",
                @"C:\Program Files\Autodesk\AutoCAD 2026\accoreconsole.exe",
                @"C:\Program Files\Autodesk\AutoCAD 2025\accoreconsole.exe"
            };

            foreach (string c in candidates)
            {
                if (File.Exists(c)) return c;
            }

            string autodeskRoot = @"C:\Program Files\Autodesk";
            if (Directory.Exists(autodeskRoot))
            {
                string[] dirs = Directory.GetDirectories(autodeskRoot, "AutoCAD*");
                Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
                Array.Reverse(dirs);
                foreach (string d in dirs)
                {
                    string exe = Path.Combine(d, "accoreconsole.exe");
                    if (File.Exists(exe)) return exe;
                }
            }

            return null;
        }

        public static string? FindAcadWorkerDll(string? explicitPath = null)
        {
            if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
                return explicitPath;

            string baseDir = Path.GetDirectoryName(typeof(AcadConsoleRunner).Assembly.Location) ?? AppDomain.CurrentDomain.BaseDirectory;
            string[] candidates =
            {
                Path.Combine(baseDir, "AcadWorker", "NwdToDwg.AcadWorker.dll"),
                Path.Combine(baseDir, "NwdToDwg.AcadWorker.dll"),
                Path.GetFullPath(Path.Combine(baseDir, "..", "AcadWorker", "NwdToDwg.AcadWorker.dll")),
                Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "NwdToDwg.AcadWorker", "bin", "Release", "net10.0-windows", "NwdToDwg.AcadWorker.dll"))
            };

            foreach (string c in candidates)
            {
                if (File.Exists(c)) return c;
            }

            return null;
        }

        public static AcadRunResult BuildDwg(
            string meshPackagePath,
            string outputDwgPath,
            string? reportJsonPath = null,
            string? acCoreConsolePath = null,
            string? workerDllPath = null,
            Action<string>? progressLog = null,
            Action<BuildProgress>? onProgress = null,
            CancellationToken cancellationToken = default,
            int timeoutMs = 1_800_000)
        {
            string? exe = FindAcCoreConsole(acCoreConsolePath);
            if (exe == null)
            {
                return new AcadRunResult
                {
                    Success = false,
                    ErrorMessage = "No se encontró AutoCAD accoreconsole.exe (se requiere AutoCAD 2025/2026/2027 instalado)."
                };
            }

            string? dll = FindAcadWorkerDll(workerDllPath);
            if (dll == null)
            {
                return new AcadRunResult
                {
                    Success = false,
                    ErrorMessage = "No se encontró NwdToDwg.AcadWorker.dll junto al plugin."
                };
            }

            string tempDir = Path.Combine(Path.GetTempPath(), "nwd2dwg_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            string scriptPath = Path.Combine(tempDir, "build.scr");
            reportJsonPath ??= Path.ChangeExtension(outputDwgPath, ".report.json");

            string dllForScript = dll.Replace('\\', '/');
            string scriptContent =
                "SECURELOAD\r\n" +
                "0\r\n" +
                "NETLOAD\r\n" +
                $"\"{dllForScript}\"\r\n" +
                "NWD2DWG_BUILD\r\n" +
                "QUIT\r\n" +
                "Y\r\n";

            File.WriteAllText(scriptPath, scriptContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            progressLog?.Invoke($"Ejecutando AutoCAD Core Console: {exe}");

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = $"/s \"{scriptPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.Unicode,
                StandardErrorEncoding = Encoding.Unicode
            };

            psi.EnvironmentVariables["NWD2DWG_INPUT"] = Path.GetFullPath(meshPackagePath);
            psi.EnvironmentVariables["NWD2DWG_OUTPUT"] = Path.GetFullPath(outputDwgPath);
            psi.EnvironmentVariables["NWD2DWG_REPORT"] = Path.GetFullPath(reportJsonPath);

            var stdout = new StringBuilder();
            var stderr = new StringBuilder();

            try
            {
                using var proc = new Process { StartInfo = psi };
                proc.OutputDataReceived += (_, e) =>
                {
                    if (e.Data == null) return;
                    string clean = e.Data.Replace("\0", string.Empty);
                    if (clean.Length == 0) return;
                    stdout.AppendLine(clean);

                    int progIdx = clean.IndexOf("[PROG] ", StringComparison.Ordinal);
                    if (progIdx >= 0)
                    {
                        if (TryParseProgress(clean.Substring(progIdx + 7).Trim(), out BuildProgress bp))
                        {
                            onProgress?.Invoke(bp);
                        }
                        return;
                    }

                    if (clean.Contains("[NWD2DWG]"))
                        progressLog?.Invoke(clean.Trim());
                };
                proc.ErrorDataReceived += (_, e) =>
                {
                    if (e.Data == null) return;
                    string clean = e.Data.Replace("\0", string.Empty);
                    if (clean.Length > 0) stderr.AppendLine(clean);
                };

                proc.Start();
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();

                var sw = Stopwatch.StartNew();
                while (!proc.WaitForExit(200))
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        try { proc.Kill(); } catch { }
                        return new AcadRunResult
                        {
                            Success = false,
                            Cancelled = true,
                            ExitCode = -2,
                            StdOut = stdout.ToString(),
                            ErrorMessage = "Exportación cancelada por el usuario."
                        };
                    }

                    if (sw.ElapsedMilliseconds >= timeoutMs)
                    {
                        try { proc.Kill(); } catch { }
                        return new AcadRunResult
                        {
                            Success = false,
                            ExitCode = -1,
                            StdOut = stdout.ToString(),
                            ErrorMessage = $"AutoCAD Core Console excedió el tiempo límite ({timeoutMs / 1000} s)."
                        };
                    }
                }

                proc.WaitForExit();

                string fullOut = stdout.ToString();
                bool ok = File.Exists(outputDwgPath) && fullOut.Contains("DWG_BUILD_OK:");

                return new AcadRunResult
                {
                    Success = ok,
                    ExitCode = proc.ExitCode,
                    OutputDwgPath = outputDwgPath,
                    ReportJsonPath = reportJsonPath,
                    StdOut = fullOut,
                    ErrorMessage = ok ? string.Empty : (stderr.Length > 0 ? stderr.ToString() : "La generación del DWG no completó DWG_BUILD_OK.")
                };
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        private static bool TryParseProgress(string payload, out BuildProgress bp)
        {
            bp = default;
            // Format: done/total|solids|cloned|meshes
            string[] parts = payload.Split('|');
            if (parts.Length < 4) return false;
            string[] frac = parts[0].Split('/');
            if (frac.Length != 2) return false;

            if (int.TryParse(frac[0], out int done) &&
                int.TryParse(frac[1], out int total) &&
                int.TryParse(parts[1], out int solids) &&
                int.TryParse(parts[2], out int cloned) &&
                int.TryParse(parts[3], out int meshes))
            {
                bp = new BuildProgress(done, total, solids, cloned, meshes);
                return true;
            }
            return false;
        }

        public static int RecommendedWorkerCount(int itemCount)
        {
            if (itemCount < 400) return 1;
            int cores = Environment.ProcessorCount;
            if (cores >= 12) return 4;
            if (cores >= 6) return 3;
            if (cores >= 4) return 2;
            return 1;
        }

        /// <summary>
        /// Splits large ScenePackages across multiple parallel accoreconsole.exe workers and merges
        /// the resulting DWG shards into one final native DWG file via NWD2DWG_MERGE.
        /// </summary>
        public static AcadRunResult BuildDwgParallel(
            ScenePackage pkg,
            string outputDwgPath,
            int requestedWorkers = 0,
            string? reportJsonPath = null,
            string? acCoreConsolePath = null,
            string? workerDllPath = null,
            Action<string>? progressLog = null,
            Action<BuildProgress>? onProgress = null,
            CancellationToken cancellationToken = default,
            int timeoutMs = 1_800_000)
        {
            int workers = requestedWorkers > 0
                ? Math.Min(requestedWorkers, 6)
                : RecommendedWorkerCount(pkg.Items.Count);
            if (pkg.Items.Count < 400) workers = 1;

            string workDir = Path.Combine(Path.GetTempPath(), "nwd2dwg_par_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(workDir);
            reportJsonPath ??= Path.ChangeExtension(outputDwgPath, ".report.json");

            try
            {
                if (workers <= 1)
                {
                    string meshPath = Path.Combine(workDir, "scene.nwdmesh");
                    pkg.WriteToFile(meshPath);
                    return BuildDwg(meshPath, outputDwgPath, reportJsonPath, acCoreConsolePath, workerDllPath,
                        progressLog, onProgress, cancellationToken, timeoutMs);
                }

                var totalSw = Stopwatch.StartNew();
                progressLog?.Invoke($"Modo paralelo activado: dividiendo {pkg.Items.Count:N0} elementos en {workers} procesos AutoCAD simultáneos...");

                // Round-robin balanced sharding so every worker gets a similar complexity mix
                var shardPkgs = new ScenePackage[workers];
                for (int w = 0; w < workers; w++)
                {
                    shardPkgs[w] = new ScenePackage
                    {
                        SourceFilePath = pkg.SourceFilePath,
                        Options = pkg.Options
                    };
                }
                for (int i = 0; i < pkg.Items.Count; i++)
                {
                    shardPkgs[i % workers].Items.Add(pkg.Items[i]);
                }

                var shardMeshes = new string[workers];
                var shardDwgs = new string[workers];
                var shardReports = new string[workers];
                for (int w = 0; w < workers; w++)
                {
                    shardMeshes[w] = Path.Combine(workDir, $"shard_{w}.nwdmesh");
                    shardDwgs[w] = Path.Combine(workDir, $"shard_{w}.dwg");
                    shardReports[w] = Path.Combine(workDir, $"shard_{w}.report.json");
                    shardPkgs[w].WriteToFile(shardMeshes[w]);
                }

                var workerProgress = new BuildProgress[workers];
                object progLock = new object();
                int totalItems = pkg.Items.Count;

                var results = new AcadRunResult[workers];
                var tasks = new Task[workers];

                for (int w = 0; w < workers; w++)
                {
                    int wi = w;
                    tasks[wi] = Task.Run(() =>
                    {
                        results[wi] = BuildDwg(
                            shardMeshes[wi],
                            shardDwgs[wi],
                            shardReports[wi],
                            acCoreConsolePath,
                            workerDllPath,
                            progressLog: msg =>
                            {
                                if (msg.Contains("DWG_BUILD_ERROR") || msg.Contains("Preprocesamiento completado"))
                                    progressLog?.Invoke($"[Worker {wi + 1}] {msg}");
                            },
                            onProgress: bp =>
                            {
                                lock (progLock)
                                {
                                    workerProgress[wi] = bp;
                                    int sumDone = 0, sumSolids = 0, sumCloned = 0, sumMeshes = 0;
                                    for (int k = 0; k < workers; k++)
                                    {
                                        sumDone += workerProgress[k].DoneItems;
                                        sumSolids += workerProgress[k].TotalSolids;
                                        sumCloned += workerProgress[k].ClonedSolids;
                                        sumMeshes += workerProgress[k].FallbackMeshes;
                                    }
                                    onProgress?.Invoke(new BuildProgress(sumDone, totalItems, sumSolids, sumCloned, sumMeshes));
                                }
                            },
                            cancellationToken: cancellationToken,
                            timeoutMs: timeoutMs);
                    });
                }

                Task.WaitAll(tasks);

                for (int w = 0; w < workers; w++)
                {
                    if (results[w].Cancelled)
                        return results[w];
                    if (!results[w].Success)
                    {
                        return new AcadRunResult
                        {
                            Success = false,
                            ExitCode = results[w].ExitCode,
                            StdOut = results[w].StdOut,
                            ErrorMessage = $"Fallo en worker paralelo #{w + 1}: {results[w].ErrorMessage}"
                        };
                    }
                }

                progressLog?.Invoke($"Combinando {workers} bloques DWG en el archivo final...");
                AcadRunResult mergeRes = MergeShardDwgs(
                    shardDwgs,
                    outputDwgPath,
                    pkg.Options.TargetUnits,
                    acCoreConsolePath,
                    workerDllPath,
                    progressLog,
                    cancellationToken);

                if (!mergeRes.Success)
                    return mergeRes;

                totalSw.Stop();

                // Aggregate shard JSON reports into unified final report
                ConversionReport mergedReport = AggregateShardReports(
                    shardReports,
                    pkg.SourceFilePath,
                    outputDwgPath,
                    pkg.Options.TargetUnits.ToString(),
                    pkg.Items.Count,
                    totalSw.Elapsed.TotalSeconds);

                mergedReport.WriteJsonToFile(reportJsonPath);
                progressLog?.Invoke(mergedReport.ToHumanSummary());

                return new AcadRunResult
                {
                    Success = true,
                    ExitCode = 0,
                    OutputDwgPath = outputDwgPath,
                    ReportJsonPath = reportJsonPath,
                    StdOut = mergeRes.StdOut
                };
            }
            finally
            {
                try { Directory.Delete(workDir, true); } catch { }
            }
        }

        private static AcadRunResult MergeShardDwgs(
            string[] shardDwgs,
            string outputDwgPath,
            UnitSystem units,
            string? acCoreConsolePath,
            string? workerDllPath,
            Action<string>? progressLog,
            CancellationToken cancellationToken)
        {
            string? exe = FindAcCoreConsole(acCoreConsolePath);
            string? dll = FindAcadWorkerDll(workerDllPath);
            if (exe == null || dll == null)
                return new AcadRunResult { Success = false, ErrorMessage = "No se encontró accoreconsole.exe o AcadWorker.dll para fusionar." };

            string tempDir = Path.Combine(Path.GetTempPath(), "nwd2dwg_mrg_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string listFile = Path.Combine(tempDir, "shards.txt");
            string scriptPath = Path.Combine(tempDir, "merge.scr");

            File.WriteAllLines(listFile, shardDwgs, new UTF8Encoding(false));
            string dllForScript = dll.Replace('\\', '/');
            File.WriteAllText(scriptPath,
                $"SECURELOAD\r\n0\r\nNETLOAD\r\n\"{dllForScript}\"\r\nNWD2DWG_MERGE\r\nQUIT\r\nY\r\n",
                new UTF8Encoding(false));

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = $"/s \"{scriptPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.Unicode,
                StandardErrorEncoding = Encoding.Unicode
            };
            psi.EnvironmentVariables["NWD2DWG_MERGE_LIST"] = listFile;
            psi.EnvironmentVariables["NWD2DWG_OUTPUT"] = Path.GetFullPath(outputDwgPath);
            psi.EnvironmentVariables["NWD2DWG_UNITS"] = units.ToString();

            var stdout = new StringBuilder();
            try
            {
                using var proc = new Process { StartInfo = psi };
                proc.OutputDataReceived += (_, e) =>
                {
                    if (e.Data == null) return;
                    string clean = e.Data.Replace("\0", string.Empty);
                    if (clean.Length == 0) return;
                    stdout.AppendLine(clean);
                    if (clean.Contains("[NWD2DWG]"))
                        progressLog?.Invoke(clean.Trim());
                };
                proc.Start();
                proc.BeginOutputReadLine();

                while (!proc.WaitForExit(200))
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        try { proc.Kill(); } catch { }
                        return new AcadRunResult { Success = false, Cancelled = true, ErrorMessage = "Cancelado durante fusión." };
                    }
                }
                proc.WaitForExit();

                string full = stdout.ToString();
                bool ok = File.Exists(outputDwgPath) && full.Contains("DWG_MERGE_OK:");
                return new AcadRunResult
                {
                    Success = ok,
                    ExitCode = proc.ExitCode,
                    OutputDwgPath = outputDwgPath,
                    StdOut = full,
                    ErrorMessage = ok ? string.Empty : "No se pudo completar la fusión DWG_MERGE_OK."
                };
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        private static ConversionReport AggregateShardReports(
            string[] reportPaths,
            string sourceNwd,
            string outputDwg,
            string targetUnits,
            int inputItems,
            double totalElapsedSeconds)
        {
            var agg = new ConversionReport
            {
                SourceNwdPath = sourceNwd,
                OutputDwgPath = outputDwg,
                TargetUnits = targetUnits,
                InputItems = inputItems,
                ElapsedSeconds = totalElapsedSeconds
            };

            int ReadInt(string json, string key)
            {
                var m = Regex.Match(json, $"\"{key}\"\\s*:\\s*(-?\\d+)");
                return m.Success && int.TryParse(m.Groups[1].Value, out int v) ? v : 0;
            }

            int maxLayers = 0;
            foreach (string path in reportPaths)
            {
                if (!File.Exists(path)) continue;
                string json = File.ReadAllText(path, Encoding.UTF8);
                agg.TotalShellsProcessed += ReadInt(json, "totalShellsProcessed");
                agg.AnalyticBoxSolids += ReadInt(json, "analyticBoxSolids");
                agg.AnalyticCylinderSolids += ReadInt(json, "analyticCylinderSolids");
                agg.MeshConvertedSolids += ReadInt(json, "meshConvertedSolids");
                agg.ClonedSolids += ReadInt(json, "clonedSolids");
                agg.ThickenedSolids += ReadInt(json, "thickenedSolids");
                agg.BoundingBoxSolids += ReadInt(json, "boundingBoxSolids");
                agg.FallbackMeshes += ReadInt(json, "fallbackMeshes");
                agg.SkippedShells += ReadInt(json, "skippedShells");
                agg.FailedShells += ReadInt(json, "failedShells");
                agg.HolesFilled += ReadInt(json, "holesFilled");
                maxLayers = Math.Max(maxLayers, ReadInt(json, "layersCreated"));
            }

            agg.LayersCreated = maxLayers;
            return agg;
        }
    }
}
