using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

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
    }
}
