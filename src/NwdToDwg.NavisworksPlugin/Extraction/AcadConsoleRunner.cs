using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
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
        public bool Stalled { get; set; }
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
    /// Locates AutoCAD accoreconsole.exe and runs NwdToDwg.AcadWorker.dll headlessly with:
    /// - Automatic available-RAM detection (prevents OS thrashing on 16 GB PCs running Navisworks).
    /// - Zero-RAM disk-to-disk sharding for parallel workers.
    /// - Stall Watchdog that detects frozen ACIS operations and auto-recovers in safe mode.
    /// </summary>
    public static class AcadConsoleRunner
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        public static double GetAvailableRamGb()
        {
            try
            {
                var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)) };
                if (GlobalMemoryStatusEx(ref mem))
                    return mem.ullAvailPhys / (1024.0 * 1024.0 * 1024.0);
            }
            catch { }
            return 4.0;
        }

        public static int RecommendedWorkerCount(int itemCount)
        {
            if (itemCount < 500) return 1;
            double freeGb = GetAvailableRamGb();
            int maxByRam = freeGb < 4.5 ? 1 : (freeGb < 7.5 ? 2 : (freeGb < 11.0 ? 3 : 4));
            int maxByCpu = Math.Max(1, Environment.ProcessorCount / 3);
            return Math.Max(1, Math.Min(maxByRam, maxByCpu));
        }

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
                @"C:\Program Files\Autodesk\AutoCAD 2025\accoreconsole.exe",
                @"C:\Program Files\Autodesk\AutoCAD 2024\accoreconsole.exe",
                @"C:\Program Files\Autodesk\AutoCAD 2023\accoreconsole.exe",
                @"C:\Program Files\Autodesk\AutoCAD 2022\accoreconsole.exe",
                @"C:\Program Files\Autodesk\AutoCAD 2021\accoreconsole.exe"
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

        /// <summary>
        /// Detects the .NET runtime hosted by the discovered AutoCAD installation:
        /// - "net10" for AutoCAD 2027+
        /// - "net8"  for AutoCAD 2025 / 2026
        /// - "net48" for AutoCAD 2021 - 2024
        /// </summary>
        public static string DetectAutoCADRuntime(string acCoreConsolePath)
        {
            try
            {
                string? dir = Path.GetDirectoryName(acCoreConsolePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    string rtConfig = Path.Combine(dir, "acdbmgd.runtimeconfig.json");
                    if (!File.Exists(rtConfig))
                        return "net48"; // AutoCAD 2021-2024 (.NET Framework 4.8)

                    string content = File.ReadAllText(rtConfig);
                    if (content.IndexOf("net10.0", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        content.IndexOf("net11.0", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        content.IndexOf("\"10.", StringComparison.OrdinalIgnoreCase) >= 0)
                        return "net10";

                    return "net8"; // AutoCAD 2025-2026 (.NET 8.0)
                }
            }
            catch { }
            return "net8";
        }

        public static string? FindAcadWorkerDll(string? explicitPath = null, string? acCoreConsolePath = null)
        {
            if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
                return explicitPath;

            string runtimeTag = !string.IsNullOrWhiteSpace(acCoreConsolePath)
                ? DetectAutoCADRuntime(acCoreConsolePath!)
                : "net8";

            string tfmFolder = runtimeTag switch
            {
                "net48" => "net48",
                "net10" => "net10.0-windows",
                _ => "net8.0-windows"
            };

            string baseDir = Path.GetDirectoryName(typeof(AcadConsoleRunner).Assembly.Location) ?? AppDomain.CurrentDomain.BaseDirectory;
            string[] candidates =
            {
                Path.Combine(baseDir, "AcadWorker", runtimeTag, "NwdToDwg.AcadWorker.dll"),
                Path.Combine(baseDir, "AcadWorker", tfmFolder, "NwdToDwg.AcadWorker.dll"),
                Path.Combine(baseDir, "AcadWorker", "NwdToDwg.AcadWorker.dll"),
                Path.Combine(baseDir, "NwdToDwg.AcadWorker.dll"),
                Path.GetFullPath(Path.Combine(baseDir, "..", "AcadWorker", runtimeTag, "NwdToDwg.AcadWorker.dll")),
                Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "NwdToDwg.AcadWorker", "bin", "Release", tfmFolder, "NwdToDwg.AcadWorker.dll"))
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
            int timeoutMs = 1_800_000,
            int stallTimeoutMs = 45_000,
            int? safeMaxTrisOverride = null)
        {
            var res = BuildDwgSingleAttempt(
                meshPackagePath, outputDwgPath, reportJsonPath, acCoreConsolePath, workerDllPath,
                progressLog, onProgress, cancellationToken, timeoutMs, stallTimeoutMs, safeMaxTrisOverride);

            // Auto-recover if ACIS stalled on a pathological mesh: retry once in strict safe mode (<=150 tris)
            if (res.Stalled && !res.Cancelled && safeMaxTrisOverride == null)
            {
                progressLog?.Invoke("AVISO: AutoCAD se detuvo en una malla compleja (>45 s sin progreso). Reintentando automáticamente en modo seguro (≤ 150 tris/malla)...");
                return BuildDwgSingleAttempt(
                    meshPackagePath, outputDwgPath, reportJsonPath, acCoreConsolePath, workerDllPath,
                    progressLog, onProgress, cancellationToken, timeoutMs, stallTimeoutMs, safeMaxTrisOverride: 150);
            }

            return res;
        }

        private static AcadRunResult BuildDwgSingleAttempt(
            string meshPackagePath,
            string outputDwgPath,
            string? reportJsonPath,
            string? acCoreConsolePath,
            string? workerDllPath,
            Action<string>? progressLog,
            Action<BuildProgress>? onProgress,
            CancellationToken cancellationToken,
            int timeoutMs,
            int stallTimeoutMs,
            int? safeMaxTrisOverride)
        {
            string? exe = FindAcCoreConsole(acCoreConsolePath);
            if (exe == null)
            {
                return new AcadRunResult
                {
                    Success = false,
                    ErrorMessage = "No se encontró AutoCAD accoreconsole.exe (se requiere AutoCAD 2021–2027 instalado)."
                };
            }

            string runtimeTag = DetectAutoCADRuntime(exe);
            string? dll = FindAcadWorkerDll(workerDllPath, exe);
            if (dll == null)
            {
                return new AcadRunResult
                {
                    Success = false,
                    ErrorMessage = $"No se encontró NwdToDwg.AcadWorker.dll ({runtimeTag}) junto al plugin."
                };
            }

            string tempDir = Path.Combine(Path.GetTempPath(), "nwd2dwg_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            string scriptPath = Path.Combine(tempDir, "build.scr");
            reportJsonPath ??= Path.ChangeExtension(outputDwgPath, ".report.json");

            // Universal underscore-prefixed AutoCAD commands work in Spanish, English, and all localized AutoCAD versions
            string dllForScript = dll.Replace('\\', '/');
            string scriptContent =
                "_.SETVAR\r\n" +
                "SECURELOAD\r\n" +
                "0\r\n" +
                "_.NETLOAD\r\n" +
                $"\"{dllForScript}\"\r\n" +
                "NWD2DWG_BUILD\r\n" +
                "_.QUIT\r\n" +
                "_Y\r\n";

            File.WriteAllText(scriptPath, scriptContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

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
            if (safeMaxTrisOverride.HasValue)
                psi.EnvironmentVariables["NWD2DWG_SAFE_MAX_TRIS"] = safeMaxTrisOverride.Value.ToString();

            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            long lastActivityTicks = DateTime.UtcNow.Ticks;

            try
            {
                using var proc = new Process { StartInfo = psi };
                proc.OutputDataReceived += (_, e) =>
                {
                    if (e.Data == null) return;
                    Interlocked.Exchange(ref lastActivityTicks, DateTime.UtcNow.Ticks);
                    string clean = e.Data.Replace("\0", string.Empty);
                    if (clean.Length == 0) return;
                    stdout.AppendLine(clean);

                    int progIdx = clean.IndexOf("[PROG] ", StringComparison.Ordinal);
                    if (progIdx >= 0)
                    {
                        if (TryParseProgress(clean.Substring(progIdx + 7).Trim(), out BuildProgress bp))
                            onProgress?.Invoke(bp);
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

                    long idleMs = (DateTime.UtcNow.Ticks - Interlocked.Read(ref lastActivityTicks)) / TimeSpan.TicksPerMillisecond;
                    // Allow 60s on startup/save, 45s stall watchdog during active processing
                    long allowedIdle = sw.ElapsedMilliseconds < 20_000 ? Math.Max(stallTimeoutMs, 60_000) : stallTimeoutMs;
                    if (idleMs >= allowedIdle)
                    {
                        try { proc.Kill(); } catch { }
                        return new AcadRunResult
                        {
                            Success = false,
                            Stalled = true,
                            ExitCode = -3,
                            StdOut = stdout.ToString(),
                            ErrorMessage = $"Proceso AutoCAD detenido sin progreso durante {idleMs / 1000} s."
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

                string errDetail = string.Empty;
                if (!ok)
                {
                    string tail = ExtractLastLines(stderr.Length > 0 ? stderr.ToString() : fullOut, 10);
                    errDetail = $"La generación del DWG no completó DWG_BUILD_OK (AutoCAD runtime={runtimeTag}, exit={proc.ExitCode}).\n{tail}";
                }

                return new AcadRunResult
                {
                    Success = ok,
                    ExitCode = proc.ExitCode,
                    OutputDwgPath = outputDwgPath,
                    ReportJsonPath = reportJsonPath,
                    StdOut = fullOut,
                    ErrorMessage = errDetail
                };
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        /// <summary>
        /// Zero-RAM disk-to-disk parallel builder from an existing .nwdmesh file.
        /// Respects available system RAM so 16 GB PCs never swap/freeze.
        /// </summary>
        public static AcadRunResult BuildDwgFromMeshFileStreaming(
            string meshFilePath,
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
            string sourceNwd;
            ExportOptions options;
            int totalItems;
            using (var headerReader = new StreamingSceneReader(meshFilePath))
            {
                sourceNwd = headerReader.SourceFilePath;
                options = headerReader.Options;
                totalItems = headerReader.TotalItemCount;
            }

            double freeRamGb = GetAvailableRamGb();
            int workers = requestedWorkers > 0
                ? Math.Min(requestedWorkers, 6)
                : RecommendedWorkerCount(totalItems);
            if (totalItems < 500) workers = 1;

            // Protect 16 GB machines when user selected Auto or high workers while free RAM is low
            if (requestedWorkers == 0 && freeRamGb < 4.5 && workers > 1)
                workers = 1;

            reportJsonPath ??= Path.ChangeExtension(outputDwgPath, ".report.json");

            progressLog?.Invoke($"RAM libre detectada: {freeRamGb:F1} GB → usando {workers} proceso(s) AutoCAD para {totalItems:N0} elementos.");

            if (workers <= 1)
            {
                return BuildDwg(meshFilePath, outputDwgPath, reportJsonPath, acCoreConsolePath, workerDllPath,
                    progressLog, onProgress, cancellationToken, timeoutMs);
            }

            string workDir = Path.Combine(Path.GetTempPath(), "nwd2dwg_par_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(workDir);

            try
            {
                var totalSw = Stopwatch.StartNew();

                // Disk-to-disk streaming shard split (< 5 MB RAM!)
                var shardMeshes = new string[workers];
                var shardDwgs = new string[workers];
                var shardReports = new string[workers];
                var shardWriters = new StreamingSceneWriter[workers];

                try
                {
                    for (int w = 0; w < workers; w++)
                    {
                        shardMeshes[w] = Path.Combine(workDir, $"shard_{w}.nwdmesh");
                        shardDwgs[w] = Path.Combine(workDir, $"shard_{w}.dwg");
                        shardReports[w] = Path.Combine(workDir, $"shard_{w}.report.json");
                        shardWriters[w] = new StreamingSceneWriter(shardMeshes[w], sourceNwd, options);
                    }

                    using (var srcReader = new StreamingSceneReader(meshFilePath))
                    {
                        int idx = 0;
                        while (srcReader.TryReadNextItem(out ExtractedItem? item) && item != null)
                        {
                            shardWriters[idx % workers].WriteItem(item);
                            idx++;
                        }
                    }

                    for (int w = 0; w < workers; w++)
                        shardWriters[w].Complete();
                }
                finally
                {
                    for (int w = 0; w < workers; w++)
                    {
                        try { shardWriters[w]?.Dispose(); } catch { }
                    }
                }

                var workerProgress = new BuildProgress[workers];
                object progLock = new object();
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
                                if (msg.Contains("DWG_BUILD_ERROR") || msg.Contains("AVISO:") || msg.Contains("Modo seguro"))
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
                    shardDwgs, outputDwgPath, options.TargetUnits,
                    acCoreConsolePath, workerDllPath, progressLog, cancellationToken);

                if (!mergeRes.Success)
                    return mergeRes;

                totalSw.Stop();

                ConversionReport mergedReport = AggregateShardReports(
                    shardReports, sourceNwd, outputDwgPath, options.TargetUnits.ToString(),
                    totalItems, totalSw.Elapsed.TotalSeconds);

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

        private static bool TryParseProgress(string payload, out BuildProgress bp)
        {
            bp = default;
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
            string? dll = exe != null ? FindAcadWorkerDll(workerDllPath, exe) : null;
            if (exe == null || dll == null)
                return new AcadRunResult { Success = false, ErrorMessage = "No se encontró accoreconsole.exe o AcadWorker.dll para fusionar." };

            string tempDir = Path.Combine(Path.GetTempPath(), "nwd2dwg_mrg_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string listFile = Path.Combine(tempDir, "shards.txt");
            string scriptPath = Path.Combine(tempDir, "merge.scr");

            File.WriteAllLines(listFile, shardDwgs, new UTF8Encoding(false));
            string dllForScript = dll.Replace('\\', '/');
            File.WriteAllText(scriptPath,
                $"_.SETVAR\r\nSECURELOAD\r\n0\r\n_.NETLOAD\r\n\"{dllForScript}\"\r\nNWD2DWG_MERGE\r\n_.QUIT\r\n_Y\r\n",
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

        private static string ExtractLastLines(string text, int maxLines)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            string[] all = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            int start = Math.Max(0, all.Length - maxLines);
            var sb = new StringBuilder();
            for (int i = start; i < all.Length; i++)
                sb.AppendLine("  " + all[i].Trim());
            return sb.ToString().TrimEnd();
        }
    }
}
