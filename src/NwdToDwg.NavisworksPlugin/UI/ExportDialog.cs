using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Autodesk.Navisworks.Api;
using NwdToDwg.Core.Geometry;
using NwdToDwg.NavisworksPlugin.Extraction;

namespace NwdToDwg.NavisworksPlugin.UI
{
    public sealed class ExportDialog : Form
    {
        private readonly Document _doc;
        private readonly TextBox _txtOutput;
        private readonly ComboBox _cmbScope;
        private readonly ComboBox _cmbProfile;
        private readonly ComboBox _cmbUnits;
        private readonly ComboBox _cmbLayers;
        private readonly ComboBox _cmbFallback;
        private readonly ComboBox _cmbWorkers;
        private readonly CheckBox _chkSplitByFile;
        private readonly CheckBox _chkPrimitives;
        private readonly CheckBox _chkOptimize;
        private readonly CheckBox _chkXData;
        private readonly NumericUpDown _numThickenMm;
        private readonly TextBox _txtLog;
        private readonly Label _lblStatus;
        private readonly Button _btnExport;
        private readonly Button _btnCancel;
        private readonly Button _btnOpenFolder;
        private readonly Button _btnClose;
        private readonly ProgressBar _progress;

        private string? _lastOutputPath;
        private CancellationTokenSource? _cts;
        private Stopwatch? _extractSw;
        private Stopwatch? _buildSw;

        public ExportDialog(Document doc)
        {
            _doc = doc ?? throw new ArgumentNullException(nameof(doc));
            SectionBoxBounds? activeSection = SectionBoxReader.TryGetActiveSectionBox(doc);

            Text = "NWD to DWG Gabotoxic — Exportar a AutoCAD DWG (3D Solid)";
            Size = new Size(750, 740);
            MinimumSize = new Size(680, 650);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", 9.5f);

            var mainLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(14),
                ColumnCount = 1,
                RowCount = 5
            };
            mainLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            mainLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            mainLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            mainLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            mainLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            // 1. Output file row
            var fileGroup = new GroupBox
            {
                Text = "Archivo DWG de destino",
                Dock = DockStyle.Top,
                AutoSize = true,
                Padding = new Padding(10)
            };
            var fileRow = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                AutoSize = true
            };
            fileRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            fileRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            string defaultDwg = SuggestOutputPath(doc.FileName);
            _txtOutput = new TextBox { Dock = DockStyle.Fill, Text = defaultDwg };
            var btnBrowse = new Button { Text = "Examinar...", AutoSize = true, Padding = new Padding(8, 2, 8, 2) };
            btnBrowse.Click += (_, _) => BrowseOutput();
            fileRow.Controls.Add(_txtOutput, 0, 0);
            fileRow.Controls.Add(btnBrowse, 1, 0);
            fileGroup.Controls.Add(fileRow);

            // 2. Options group
            var optGroup = new GroupBox
            {
                Text = "Opciones de conversión a 3D Solid",
                Dock = DockStyle.Top,
                AutoSize = true,
                Padding = new Padding(10)
            };
            var optGrid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                AutoSize = true
            };
            optGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 215));
            optGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

            _cmbScope = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
            _cmbScope.Items.AddRange(new object[]
            {
                "Solo elementos visibles",
                "Todo el modelo (incluidos ocultos)",
                "Solo selección actual",
                activeSection != null
                    ? "Solo dentro de la Caja de Sección activa (DETECTADA ✓)"
                    : "Solo dentro de la Caja de Sección activa"
            });
            if (doc.CurrentSelection.SelectedItems.Count > 0)
                _cmbScope.SelectedIndex = 2;
            else if (activeSection != null)
                _cmbScope.SelectedIndex = 3;
            else
                _cmbScope.SelectedIndex = 0;

            _cmbProfile = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
            _cmbProfile.Items.AddRange(new object[]
            {
                "Mina / Proyectos Grandes (≤ 400 tris → 3D Solid · rápido y anti-cuelgues)",
                "Máximo 3D Solid (≤ 2,500 tris → 3D Solid · modelos pequeños/medianos)"
            });
            _cmbProfile.SelectedIndex = 0;

            _cmbUnits = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
            _cmbUnits.Items.AddRange(new object[] { "Metros (m)", "Milímetros (mm)", "Centímetros (cm)", "Pulgadas (in)", "Pies (ft)" });
            _cmbUnits.SelectedIndex = MapUnitToComboIndex(NavisGeometryExtractor.MapNavisUnits(doc.Units));

            _cmbLayers = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
            _cmbLayers.Items.AddRange(new object[]
            {
                "Capa / Jerarquía de Navisworks + RGB (recomendado)",
                "Por archivo fuente del NWD federado + RGB",
                "Todo en capa 0 + colores RGB"
            });
            _cmbLayers.SelectedIndex = 0;

            _cmbFallback = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
            _cmbFallback.Items.AddRange(new object[]
            {
                "Reparar → Espesor (Thicken) → Malla respaldo (recomendado)",
                "Estricto: solo 3D Solids (omitir mallas abiertas/complejas)",
                "Reparar → Bounding Box 3D Solid"
            });
            _cmbFallback.SelectedIndex = 0;

            _numThickenMm = new NumericUpDown
            {
                Minimum = 0.1m,
                Maximum = 500m,
                DecimalPlaces = 1,
                Increment = 0.5m,
                Value = 2.0m,
                Width = 100
            };

            double freeGb = AcadConsoleRunner.GetAvailableRamGb();
            int autoWorkers = AcadConsoleRunner.RecommendedWorkerCount(2000);
            _cmbWorkers = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
            _cmbWorkers.Items.AddRange(new object[]
            {
                $"Automático según RAM libre ({freeGb:F1} GB → {autoWorkers} proceso(s))",
                "1 proceso AutoCAD (recomendado para 16 GB RAM)",
                "2 procesos AutoCAD en paralelo",
                "4 procesos AutoCAD en paralelo (requiere 32+ GB RAM)"
            });
            _cmbWorkers.SelectedIndex = 0;

            _chkSplitByFile = new CheckBox
            {
                Text = "Dividir en múltiples DWG (1 DWG por archivo fuente / disciplina — ideal para modelos de mina)",
                Checked = doc.Models.Count > 1,
                AutoSize = true
            };
            _chkPrimitives = new CheckBox
            {
                Text = "Detectar cajas y cilindros/tuberías analíticas (3D Solids suaves y ultrarrápidos)",
                Checked = true,
                AutoSize = true
            };
            _chkOptimize = new CheckBox
            {
                Text = "Fusionar caras coplanares en sólidos simples (malla limpia)",
                Checked = true,
                AutoSize = true
            };
            _chkXData = new CheckBox
            {
                Text = "Guardar metadatos de Navisworks (nombre y ruta) en XData de cada sólido",
                Checked = true,
                AutoSize = true
            };

            int r = 0;
            AddRow(optGrid, r++, "Alcance de exportación:", _cmbScope);
            AddRow(optGrid, r++, "Perfil de velocidad:", _cmbProfile);
            AddRow(optGrid, r++, "Unidades del DWG:", _cmbUnits);
            AddRow(optGrid, r++, "Organización de capas:", _cmbLayers);
            AddRow(optGrid, r++, "Mallas abiertas / complejas:", _cmbFallback);
            AddRow(optGrid, r++, "Espesor Thicken (mm):", _numThickenMm);
            AddRow(optGrid, r++, "Paralelismo AutoCAD:", _cmbWorkers);

            optGrid.SetColumnSpan(_chkSplitByFile, 2);
            optGrid.Controls.Add(_chkSplitByFile, 0, r++);
            optGrid.SetColumnSpan(_chkPrimitives, 2);
            optGrid.Controls.Add(_chkPrimitives, 0, r++);
            optGrid.SetColumnSpan(_chkOptimize, 2);
            optGrid.Controls.Add(_chkOptimize, 0, r++);
            optGrid.SetColumnSpan(_chkXData, 2);
            optGrid.Controls.Add(_chkXData, 0, r++);

            optGroup.Controls.Add(optGrid);

            // 3. Log box
            var logGroup = new GroupBox
            {
                Text = "Progreso y reporte de conversión",
                Dock = DockStyle.Fill,
                Padding = new Padding(8)
            };
            _txtLog = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                Font = new Font("Consolas", 9f),
                BackColor = System.Drawing.Color.FromArgb(248, 249, 250)
            };
            logGroup.Controls.Add(_txtLog);

            // 4. Live status line
            _lblStatus = new Label
            {
                Text = activeSection != null
                    ? $"Caja de Sección activa detectada · RAM libre: {freeGb:F1} GB · Streaming de baja RAM listo."
                    : $"RAM libre: {freeGb:F1} GB · Streaming de baja RAM + watchdog anti-cuelgues listo.",
                Dock = DockStyle.Fill,
                AutoSize = true,
                ForeColor = activeSection != null
                    ? System.Drawing.Color.FromArgb(4, 120, 87)
                    : System.Drawing.Color.FromArgb(55, 65, 81),
                Padding = new Padding(2, 4, 2, 2)
            };

            // 5. Footer buttons + progress
            var footer = new TableLayoutPanel
            {
                Dock = DockStyle.Bottom,
                ColumnCount = 5,
                AutoSize = true,
                Padding = new Padding(0, 4, 0, 0)
            };
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            _progress = new ProgressBar { Dock = DockStyle.Fill, Style = ProgressBarStyle.Continuous, Minimum = 0, Maximum = 100, Height = 28 };
            _btnOpenFolder = new Button { Text = "Abrir carpeta", AutoSize = true, Enabled = false, Padding = new Padding(8, 4, 8, 4) };
            _btnOpenFolder.Click += (_, _) => OpenOutputFolder();

            _btnCancel = new Button { Text = "Cancelar", AutoSize = true, Enabled = false, Padding = new Padding(10, 4, 10, 4) };
            _btnCancel.Click += (_, _) => RequestCancel();

            _btnExport = new Button
            {
                Text = "Exportar a DWG 3D Solid",
                AutoSize = true,
                Padding = new Padding(12, 4, 12, 4),
                BackColor = System.Drawing.Color.FromArgb(0, 120, 212),
                ForeColor = System.Drawing.Color.White,
                FlatStyle = FlatStyle.Flat
            };
            _btnExport.Click += async (_, _) => await RunExportAsync();

            _btnClose = new Button { Text = "Cerrar", AutoSize = true, Padding = new Padding(10, 4, 10, 4) };
            _btnClose.Click += (_, _) => Close();

            footer.Controls.Add(_progress, 0, 0);
            footer.Controls.Add(_btnOpenFolder, 1, 0);
            footer.Controls.Add(_btnCancel, 2, 0);
            footer.Controls.Add(_btnExport, 3, 0);
            footer.Controls.Add(_btnClose, 4, 0);

            mainLayout.Controls.Add(fileGroup, 0, 0);
            mainLayout.Controls.Add(optGroup, 0, 1);
            mainLayout.Controls.Add(logGroup, 0, 2);
            mainLayout.Controls.Add(_lblStatus, 0, 3);
            mainLayout.Controls.Add(footer, 0, 4);

            Controls.Add(mainLayout);

            FormClosing += (_, _) =>
            {
                if (_cts != null && !_cts.IsCancellationRequested)
                    _cts.Cancel();
            };

            string? acad = AcadConsoleRunner.FindAcCoreConsole();
            AppendLog(acad != null
                ? $"Motor AutoCAD detectado: {acad} (runtime: {AcadConsoleRunner.DetectAutoCADRuntime(acad)}, RAM libre: {freeGb:F1} GB)"
                : "ADVERTENCIA: No se detectó AutoCAD accoreconsole.exe (se requiere AutoCAD 2021–2027).");
        }

        private static void AddRow(TableLayoutPanel grid, int row, string labelText, Control ctrl)
        {
            var lbl = new Label { Text = labelText, AutoSize = true, Anchor = AnchorStyles.Left, Padding = new Padding(0, 5, 0, 5) };
            grid.Controls.Add(lbl, 0, row);
            grid.Controls.Add(ctrl, 1, row);
        }

        private static string SuggestOutputPath(string? nwdPath)
        {
            if (!string.IsNullOrWhiteSpace(nwdPath))
            {
                string dir = Path.GetDirectoryName(nwdPath) ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                string name = Path.GetFileNameWithoutExtension(nwdPath);
                return Path.Combine(dir, name + "_3DSolid.dwg");
            }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Modelo_NWD_3DSolid.dwg");
        }

        private static int MapUnitToComboIndex(UnitSystem u) => u switch
        {
            UnitSystem.Meters => 0,
            UnitSystem.Millimeters => 1,
            UnitSystem.Centimeters => 2,
            UnitSystem.Inches => 3,
            UnitSystem.Feet => 4,
            _ => 0
        };

        private UnitSystem SelectedUnits() => _cmbUnits.SelectedIndex switch
        {
            1 => UnitSystem.Millimeters,
            2 => UnitSystem.Centimeters,
            3 => UnitSystem.Inches,
            4 => UnitSystem.Feet,
            _ => UnitSystem.Meters
        };

        private int SelectedWorkerCount() => _cmbWorkers.SelectedIndex switch
        {
            1 => 1,
            2 => 2,
            3 => 4,
            _ => 0 // Auto RAM-aware
        };

        private void BrowseOutput()
        {
            using var sfd = new SaveFileDialog
            {
                Filter = "AutoCAD Drawing (*.dwg)|*.dwg",
                FileName = Path.GetFileName(_txtOutput.Text),
                InitialDirectory = Path.GetDirectoryName(_txtOutput.Text)
            };
            if (sfd.ShowDialog(this) == DialogResult.OK)
                _txtOutput.Text = sfd.FileName;
        }

        private void AppendLog(string msg)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action<string>(AppendLog), msg);
                return;
            }
            _txtLog.AppendText(msg + Environment.NewLine);
        }

        private void SetStatus(string text)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action<string>(SetStatus), text);
                return;
            }
            _lblStatus.Text = text;
            System.Windows.Forms.Application.DoEvents();
        }

        private void UpdateExtractProgress(int done, int total)
        {
            if (IsDisposed) return;
            if (_progress.Style != ProgressBarStyle.Continuous)
                _progress.Style = ProgressBarStyle.Continuous;

            int pct = total > 0 ? Math.Min(100, Math.Max(0, (int)(100L * done / total))) : 0;
            _progress.Value = pct;

            string eta = string.Empty;
            if (_extractSw != null && done > 50 && total > done && _extractSw.Elapsed.TotalSeconds > 0.5)
            {
                double rate = done / _extractSw.Elapsed.TotalSeconds;
                double rem = (total - done) / Math.Max(rate, 1.0);
                eta = rem < 60 ? $" · {rate:F0} elem/s · ~{rem:F0} s" : $" · {rate:F0} elem/s · ~{rem / 60.0:F1} min";
            }

            _lblStatus.Text = $"Paso 1/2 (Navisworks streaming): {done:N0} / {total:N0} ({pct}%){eta}";
            System.Windows.Forms.Application.DoEvents();
        }

        private void UpdateBuildProgress(string prefix, BuildProgress bp)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action<string, BuildProgress>(UpdateBuildProgress), prefix, bp);
                return;
            }

            if (_progress.Style != ProgressBarStyle.Continuous)
                _progress.Style = ProgressBarStyle.Continuous;

            int pct = bp.TotalItems > 0 ? Math.Min(100, Math.Max(0, (int)(100L * bp.DoneItems / bp.TotalItems))) : 0;
            _progress.Value = pct;

            string etaText = string.Empty;
            if (_buildSw != null && bp.DoneItems > 15 && bp.TotalItems > bp.DoneItems)
            {
                double secsPerItem = _buildSw.Elapsed.TotalSeconds / bp.DoneItems;
                double remSecs = secsPerItem * (bp.TotalItems - bp.DoneItems);
                etaText = remSecs < 60
                    ? $" · ~{remSecs:F0} s restantes"
                    : $" · ~{remSecs / 60.0:F1} min restantes";
            }

            _lblStatus.Text = $"{prefix}{bp.DoneItems:N0}/{bp.TotalItems:N0} ({pct}%) · {bp.TotalSolids:N0} sólidos ({bp.ClonedSolids:N0} caché) · {bp.FallbackMeshes:N0} respaldo{etaText}";
        }

        private void RequestCancel()
        {
            if (_cts != null && !_cts.IsCancellationRequested)
            {
                _btnCancel.Enabled = false;
                _lblStatus.Text = "Cancelando exportación...";
                AppendLog("Cancelando exportación a solicitud del usuario...");
                _cts.Cancel();
            }
        }

        private async Task RunExportAsync()
        {
            string outDwg = _txtOutput.Text.Trim();
            if (string.IsNullOrWhiteSpace(outDwg))
            {
                MessageBox.Show(this, "Selecciona una ruta de archivo .dwg de salida.", "Ruta requerida",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (!outDwg.EndsWith(".dwg", StringComparison.OrdinalIgnoreCase))
                outDwg += ".dwg";

            _btnExport.Enabled = false;
            _btnClose.Enabled = false;
            _btnOpenFolder.Enabled = false;
            _btnCancel.Enabled = true;
            _progress.Style = ProgressBarStyle.Continuous;
            _progress.Value = 0;
            _txtLog.Clear();
            _lblStatus.Text = "Paso 1/2: Escaneando árbol de Navisworks...";

            _cts = new CancellationTokenSource();
            var token = _cts.Token;

            bool fastMineProfile = _cmbProfile.SelectedIndex == 0;
            var options = new ExportOptions
            {
                Scope = (ExtractionScope)_cmbScope.SelectedIndex,
                TargetUnits = SelectedUnits(),
                LayerMode = (LayerMode)_cmbLayers.SelectedIndex,
                FallbackMode = (FallbackMode)_cmbFallback.SelectedIndex,
                DetectAnalyticPrimitives = _chkPrimitives.Checked,
                OptimizeCoplanarFaces = _chkOptimize.Checked,
                WriteXData = _chkXData.Checked,
                ThickenThicknessMeters = (double)_numThickenMm.Value / 1000.0,
                MaxSolidMeshTriangles = fastMineProfile ? 400 : 2500,
                MaxOptimizeTriangles = fastMineProfile ? 80 : 300,
                SplitBySourceFile = _chkSplitByFile.Checked
            };

            int requestedWorkers = SelectedWorkerCount();
            string tempDir = Path.Combine(Path.GetTempPath(), $"nwd2dwg_stream_{Guid.NewGuid():N}");

            try
            {
                AppendLog($"Paso 1/2: Extrayendo geometría en streaming directo a disco (perfil: {(fastMineProfile ? "Mina/Rápido ≤400 tris" : "Máximo ≤2500 tris")})...");
                System.Windows.Forms.Application.DoEvents();

                _extractSw = Stopwatch.StartNew();
                StreamingExtractionResult ext = NavisGeometryExtractor.ExtractToDiskStreaming(
                    _doc,
                    options,
                    tempDir,
                    Path.GetFileNameWithoutExtension(outDwg),
                    msg =>
                    {
                        AppendLog(msg);
                        System.Windows.Forms.Application.DoEvents();
                    },
                    token,
                    UpdateExtractProgress,
                    SetStatus);
                _extractSw.Stop();

                if (ext.TotalItemsExtracted == 0 || ext.Chunks.Count == 0)
                {
                    AppendLog("No se encontró geometría en el alcance seleccionado.");
                    _lblStatus.Text = "Sin geometría para exportar.";
                    MessageBox.Show(this, "No se encontraron elementos con geometría en el alcance seleccionado.",
                        "Sin geometría", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                // Multi-DWG mode if SplitBySourceFile produced > 1 file
                bool multiDwg = options.SplitBySourceFile && ext.Chunks.Count > 1;
                string outFolder = multiDwg
                    ? Path.Combine(Path.GetDirectoryName(outDwg)!, Path.GetFileNameWithoutExtension(outDwg) + "_DWGs")
                    : Path.GetDirectoryName(outDwg)!;
                if (!Directory.Exists(outFolder))
                    Directory.CreateDirectory(outFolder);

                AppendLog(multiDwg
                    ? $"Paso 2/2: Generando {ext.Chunks.Count} archivos DWG independientes en {outFolder}..."
                    : $"Paso 2/2: Construyendo {ext.TotalItemsExtracted:N0} elementos en 3D Solid con AutoCAD Core Console...");

                var totalBuildSw = Stopwatch.StartNew();
                int okCount = 0;

                for (int c = 0; c < ext.Chunks.Count; c++)
                {
                    token.ThrowIfCancellationRequested();
                    ExtractedChunkInfo chunk = ext.Chunks[c];
                    string targetDwg = multiDwg
                        ? Path.Combine(outFolder, $"{c + 1:D2}_{chunk.GroupName}_3DSolid.dwg")
                        : outDwg;
                    string reportJson = Path.ChangeExtension(targetDwg, ".report.json");
                    string prefix = multiDwg
                        ? $"DWG {c + 1}/{ext.Chunks.Count} ({chunk.GroupName}): "
                        : "AutoCAD 3D Solid: ";

                    if (multiDwg)
                        AppendLog($"\n--- [{c + 1}/{ext.Chunks.Count}] {chunk.GroupName} ({chunk.ItemCount:N0} elem.) → {Path.GetFileName(targetDwg)} ---");

                    _buildSw = Stopwatch.StartNew();
                    AcadRunResult res = await Task.Run(() =>
                        AcadConsoleRunner.BuildDwgFromMeshFileStreaming(
                            chunk.MeshFilePath,
                            targetDwg,
                            requestedWorkers,
                            reportJson,
                            progressLog: AppendLog,
                            onProgress: bp => UpdateBuildProgress(prefix, bp),
                            cancellationToken: token));
                    _buildSw.Stop();

                    if (res.Cancelled)
                    {
                        _lblStatus.Text = "Exportación cancelada.";
                        AppendLog("Exportación cancelada por el usuario.");
                        return;
                    }

                    if (res.Success)
                    {
                        okCount++;
                        _lastOutputPath = multiDwg ? outFolder : targetDwg;
                        _btnOpenFolder.Enabled = true;
                    }
                    else
                    {
                        AppendLog($"ERROR en '{chunk.GroupName}': {res.ErrorMessage}");
                        if (!multiDwg)
                        {
                            _lblStatus.Text = "Error durante la generación del DWG.";
                            MessageBox.Show(this, $"Ocurrió un error al generar el DWG:\n{res.ErrorMessage}",
                                "Error de exportación", MessageBoxButtons.OK, MessageBoxIcon.Error);
                            return;
                        }
                    }
                }

                totalBuildSw.Stop();
                _progress.Value = 100;
                double totalSecs = _extractSw.Elapsed.TotalSeconds + totalBuildSw.Elapsed.TotalSeconds;
                _lblStatus.Text = $"Completado en {totalSecs:F1} s ({okCount}/{ext.Chunks.Count} DWG generados)";

                string finalDest = multiDwg ? outFolder : outDwg;
                AppendLog($"\n¡EXPORTACIÓN COMPLETADA EXITOSAMENTE ({okCount}/{ext.Chunks.Count} DWG)!\nDestino: {finalDest}");
                MessageBox.Show(this,
                    $"Exportación a DWG 3D Solid completada en {totalSecs:F1} s ({okCount}/{ext.Chunks.Count} DWG):\n\n{finalDest}",
                    "NWD to DWG Gabotoxic", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (OperationCanceledException)
            {
                _lblStatus.Text = "Exportación cancelada.";
                AppendLog("Exportación cancelada por el usuario.");
            }
            catch (Exception ex)
            {
                _lblStatus.Text = "Error inesperado.";
                AppendLog($"ERROR: {ex.Message}\n{ex.StackTrace}");
                MessageBox.Show(this, ex.Message, "Error inesperado", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
                _cts?.Dispose();
                _cts = null;
                _btnCancel.Enabled = false;
                _btnExport.Enabled = true;
                _btnClose.Enabled = true;
            }
        }

        private void OpenOutputFolder()
        {
            if (string.IsNullOrEmpty(_lastOutputPath)) return;
            if (Directory.Exists(_lastOutputPath))
                Process.Start("explorer.exe", $"\"{_lastOutputPath}\"");
            else if (File.Exists(_lastOutputPath))
                Process.Start("explorer.exe", $"/select,\"{_lastOutputPath}\"");
        }
    }
}
