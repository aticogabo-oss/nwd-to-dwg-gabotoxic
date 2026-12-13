using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using NwdToDwg.NavisworksPlugin.Extraction;

namespace NwdToDwg.Cli
{
    internal static class Program
    {
        private static string? _navisworksDir;

        [STAThread]
        private static int Main(string[] args)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;

            if (args.Length == 0 || HasFlag(args, "-h") || HasFlag(args, "--help"))
            {
                PrintHelp();
                return 0;
            }

            _navisworksDir = FindNavisworksDir(GetOption(args, "--navisworks"));
            AppDomain.CurrentDomain.AssemblyResolve += ResolveNavisworksAssembly;

            try
            {
                return Run(args);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[ERROR] {ex.GetType().Name}: {ex.Message}");
                Console.Error.WriteLine(ex.StackTrace);
                return 1;
            }
        }

        private static int Run(string[] args)
        {
            string inputPath = Path.GetFullPath(args[0]);
            if (!File.Exists(inputPath))
            {
                Console.Error.WriteLine($"[ERROR] Archivo no encontrado: {inputPath}");
                return 2;
            }

            string outputDwg = (args.Length >= 2 && !args[1].StartsWith("-"))
                ? Path.GetFullPath(args[1])
                : Path.Combine(
                    Path.GetDirectoryName(inputPath) ?? Environment.CurrentDirectory,
                    Path.GetFileNameWithoutExtension(inputPath) + "_3DSolid.dwg");

            string units = GetOption(args, "--units") ?? "auto";
            string layers = GetOption(args, "--layers") ?? "layer";
            string fallback = GetOption(args, "--fallback") ?? "thicken";
            string scope = GetOption(args, "--scope") ?? "visible";
            bool detectPrimitives = !HasFlag(args, "--no-primitives");
            bool optimizeCoplanar = !HasFlag(args, "--no-optimize");
            double thickenMm = double.TryParse(GetOption(args, "--thicken-mm"), NumberStyles.Float, CultureInfo.InvariantCulture, out double tm)
                ? tm
                : 2.0;
            string? acadPath = GetOption(args, "--acad");
            string? workerDll = GetOption(args, "--worker");
            int workers = int.TryParse(GetOption(args, "--workers"), out int w) ? w : 0;
            bool keepMesh = HasFlag(args, "--keep-mesh");

            bool inputIsMesh = inputPath.EndsWith(".nwdmesh", StringComparison.OrdinalIgnoreCase);
            string tempMesh = inputIsMesh
                ? inputPath
                : Path.Combine(Path.GetTempPath(), $"nwd2dwg_cli_{Guid.NewGuid():N}.nwdmesh");
            string navisLog = Path.Combine(Path.GetTempPath(), $"nwd2dwg_navis_{Guid.NewGuid():N}.log");

            try
            {
                if (!inputIsMesh)
                {
                    if (_navisworksDir == null)
                    {
                        Console.Error.WriteLine("[ERROR] No se encontró Autodesk Navisworks Manage 2025/2026/2027 instalado.");
                        return 3;
                    }

                    Console.WriteLine($"[1/2] Abriendo en Navisworks (headless): {inputPath}");
                    int extractCode = ExtractWithNavisworksAutomation(
                        inputPath,
                        tempMesh,
                        units,
                        layers,
                        fallback,
                        scope,
                        detectPrimitives,
                        optimizeCoplanar,
                        thickenMm / 1000.0,
                        navisLog);

                    if (File.Exists(navisLog))
                    {
                        Console.WriteLine(File.ReadAllText(navisLog));
                    }

                    if (extractCode != 0 || !File.Exists(tempMesh))
                    {
                        Console.Error.WriteLine($"[ERROR] Falló la extracción en Navisworks (código={extractCode}).");
                        Console.Error.WriteLine("        Asegúrate de haber instalado el plugin con scripts\\Instalar_NWD_to_DWG_Gabotoxic.bat.");
                        return 4;
                    }
                }

                Console.WriteLine($"[2/2] Construyendo 3D Solids en AutoCAD Core Console → {outputDwg}");
                string reportPath = Path.ChangeExtension(outputDwg, ".report.json");
                var loadedPkg = NwdToDwg.Core.Format.ScenePackage.ReadFromFile(tempMesh);
                AcadRunResult res = AcadConsoleRunner.BuildDwgParallel(
                    loadedPkg,
                    outputDwg,
                    workers,
                    reportPath,
                    acadPath,
                    workerDll,
                    line => Console.WriteLine("  " + line),
                    bp => Console.Write($"\r  Progreso: {bp.DoneItems:N0}/{bp.TotalItems:N0} ({(bp.TotalItems > 0 ? 100 * bp.DoneItems / bp.TotalItems : 0)}%) · {bp.TotalSolids:N0} sólidos ({bp.ClonedSolids:N0} caché)   "));
                Console.WriteLine();

                if (!res.Success)
                {
                    Console.Error.WriteLine($"[ERROR] Falló la generación del DWG: {res.ErrorMessage}");
                    if (!string.IsNullOrWhiteSpace(res.StdOut))
                        Console.Error.WriteLine(res.StdOut);
                    return 5;
                }

                Console.WriteLine($"\n[OK] DWG 3D Solid generado exitosamente: {outputDwg}");
                Console.WriteLine($"     Reporte JSON: {reportPath}");
                return 0;
            }
            finally
            {
                if (!inputIsMesh && !keepMesh && File.Exists(tempMesh))
                {
                    try { File.Delete(tempMesh); } catch { }
                }
                if (File.Exists(navisLog))
                {
                    try { File.Delete(navisLog); } catch { }
                }
            }
        }

        // Separated into its own method so AssemblyResolve is registered before JIT loads Automation types
        private static int ExtractWithNavisworksAutomation(
            string nwdPath,
            string meshOutPath,
            string units,
            string layers,
            string fallback,
            string scope,
            bool detectPrimitives,
            bool optimizeCoplanar,
            double thickenMeters,
            string logPath)
        {
            using var nwApp = new Autodesk.Navisworks.Api.Automation.NavisworksApplication();
            nwApp.Visible = false;
            nwApp.DisableProgress();
            nwApp.OpenFile(nwdPath);

            int code = nwApp.ExecuteAddInPlugin(
                "NwdToDwg.Headless.GABO",
                meshOutPath,
                units,
                layers,
                fallback,
                scope,
                detectPrimitives ? "true" : "false",
                optimizeCoplanar ? "true" : "false",
                thickenMeters.ToString("G", CultureInfo.InvariantCulture),
                logPath);

            return code;
        }

        private static Assembly? ResolveNavisworksAssembly(object sender, ResolveEventArgs args)
        {
            if (string.IsNullOrEmpty(_navisworksDir)) return null;
            string name = new AssemblyName(args.Name).Name + ".dll";
            string candidate = Path.Combine(_navisworksDir!, name);
            return File.Exists(candidate) ? Assembly.LoadFrom(candidate) : null;
        }

        private static string? FindNavisworksDir(string? explicitDir)
        {
            if (!string.IsNullOrWhiteSpace(explicitDir) && Directory.Exists(explicitDir))
                return explicitDir;

            string[] candidates =
            {
                @"C:\Program Files\Autodesk\Navisworks Manage 2027",
                @"C:\Program Files\Autodesk\Navisworks Manage 2026",
                @"C:\Program Files\Autodesk\Navisworks Manage 2025",
                @"C:\Program Files\Autodesk\Navisworks Simulate 2027",
                @"C:\Program Files\Autodesk\Navisworks Simulate 2026",
                @"C:\Program Files\Autodesk\Navisworks Simulate 2025"
            };

            foreach (string dir in candidates)
            {
                if (File.Exists(Path.Combine(dir, "Autodesk.Navisworks.Automation.dll")))
                    return dir;
            }

            return null;
        }

        private static bool HasFlag(string[] args, string flag)
        {
            foreach (string a in args)
                if (string.Equals(a, flag, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        private static string? GetOption(string[] args, string key)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], key, StringComparison.OrdinalIgnoreCase))
                    return args[i + 1];
            }
            return null;
        }

        private static void PrintHelp()
        {
            Console.WriteLine("NWD to DWG Gabotoxic (nwd2dwg) — Exportador de Navisworks (.nwd/.nwf/.nwc) a AutoCAD DWG 3D Solid");
            Console.WriteLine();
            Console.WriteLine("Uso:");
            Console.WriteLine("  nwd2dwg <entrada.nwd|entrada.nwdmesh> [salida.dwg] [opciones]");
            Console.WriteLine();
            Console.WriteLine("Opciones:");
            Console.WriteLine("  --units <auto|m|mm|cm|in|ft>        Unidades del DWG (por defecto: auto)");
            Console.WriteLine("  --layers <layer|file|zero>          Modo de capas (por defecto: layer)");
            Console.WriteLine("  --fallback <thicken|strict|bbox>    Manejo de mallas abiertas (por defecto: thicken)");
            Console.WriteLine("  --thicken-mm <mm>                   Espesor Thicken en mm (por defecto: 2.0)");
            Console.WriteLine("  --scope <visible|all|section>       Alcance de elementos (por defecto: visible)");
            Console.WriteLine("  --workers <0|1|2|4|6>               Procesos AutoCAD en paralelo (0 = automático)");
            Console.WriteLine("  --no-primitives                     Desactivar detección de cajas/cilindros analíticos");
            Console.WriteLine("  --no-optimize                       No fusionar caras coplanares al convertir mallas");
            Console.WriteLine("  --acad <ruta accoreconsole.exe>     Ruta explícita a AutoCAD accoreconsole.exe");
            Console.WriteLine("  --worker <ruta AcadWorker.dll>      Ruta explícita a NwdToDwg.AcadWorker.dll");
            Console.WriteLine("  --navisworks <carpeta Navisworks>   Carpeta de instalación de Navisworks");
            Console.WriteLine("  --keep-mesh                         Conservar archivo intermedio .nwdmesh");
        }
    }
}
