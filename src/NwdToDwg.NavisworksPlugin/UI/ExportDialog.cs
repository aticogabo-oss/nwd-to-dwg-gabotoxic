using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using Autodesk.Navisworks.Api;
using NwdToDwg.Core.Format;
using NwdToDwg.Core.Geometry;
using NwdToDwg.NavisworksPlugin.Extraction;
using NwApp = Autodesk.Navisworks.Api.Application;

namespace NwdToDwg.NavisworksPlugin.UI
{
    public sealed class ExportDialog : Form
    {
        private readonly Document _doc;
        private readonly TextBox _txtOutput;
        private readonly ComboBox _cmbScope;
        private readonly ComboBox _cmbUnits;
        private readonly ComboBox _cmbLayers;
        private readonly ComboBox _cmbFallback;
        private readonly CheckBox _chkPrimitives;
        private readonly CheckBox _chkOptimize;
        private readonly CheckBox _chkXData;
        private readonly NumericUpDown _numThickenMm;
        private readonly TextBox _txtLog;
        private readonly Button _btnExport;
        private readonly Button _btnOpenFolder;
        private readonly Button _btnClose;
        private readonly ProgressBar _progress;

        private string? _lastOutputDwg;

        public ExportDialog(Document doc)
        {
            _doc = doc ?? throw new ArgumentNullException(nameof(doc));

            Text = "NWD to DWG Gabotoxic — Exportar a AutoCAD DWG (3D Solid)";
            Size = new Size(680, 620);
            MinimumSize = new Size(640, 560);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", 9.5f);

            var mainLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(14),
                ColumnCount = 1,
                RowCount = 4
            };
            mainLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            mainLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            mainLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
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
            optGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 210));
            optGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

            _cmbScope = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
            _cmbScope.Items.AddRange(new object[]
            {
                "Solo elementos visibles (recomendado)",
                "Todo el modelo (incluidos ocultos)",
                "Solo selección actual"
            });
            _cmbScope.SelectedIndex = doc.CurrentSelection.SelectedItems.Count > 0 ? 2 : 0;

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
                "Estricto: solo 3D Solids (omitir mallas abiertas)",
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

            _chkPrimitives = new CheckBox
            {
                Text = "Detectar cajas y cilindros/tuberías analíticas (3D Solids suaves sin facetado)",
                Checked = true,
                AutoSize = true
            };
            _chkOptimize = new CheckBox
            {
                Text = "Fusionar caras coplanares al convertir mallas a 3D Solid (malla limpia)",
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
            AddRow(optGrid, r++, "Unidades del DWG:", _cmbUnits);
            AddRow(optGrid, r++, "Organización de capas:", _cmbLayers);
            AddRow(optGrid, r++, "Mallas abiertas / defectuosas:", _cmbFallback);
            AddRow(optGrid, r++, "Espesor Thicken (mm):", _numThickenMm);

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

            // 4. Footer buttons + progress
            var footer = new TableLayoutPanel
            {
                Dock = DockStyle.Bottom,
                ColumnCount = 4,
                AutoSize = true,
                Padding = new Padding(0, 8, 0, 0)
            };
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            _progress = new ProgressBar { Dock = DockStyle.Fill, Style = ProgressBarStyle.Continuous, Height = 28 };
            _btnOpenFolder = new Button { Text = "Abrir carpeta", AutoSize = true, Enabled = false, Padding = new Padding(10, 4, 10, 4) };
            _btnOpenFolder.Click += (_, _) => OpenOutputFolder();

            _btnExport = new Button
            {
                Text = "Exportar a DWG 3D Solid",
                AutoSize = true,
                Padding = new Padding(14, 4, 14, 4),
                BackColor = System.Drawing.Color.FromArgb(0, 120, 212),
                ForeColor = System.Drawing.Color.White,
                FlatStyle = FlatStyle.Flat
            };
            _btnExport.Click += async (_, _) => await RunExportAsync();

            _btnClose = new Button { Text = "Cerrar", AutoSize = true, Padding = new Padding(10, 4, 10, 4) };
            _btnClose.Click += (_, _) => Close();

            footer.Controls.Add(_progress, 0, 0);
            footer.Controls.Add(_btnOpenFolder, 1, 0);
            footer.Controls.Add(_btnExport, 2, 0);
            footer.Controls.Add(_btnClose, 3, 0);

            mainLayout.Controls.Add(fileGroup, 0, 0);
            mainLayout.Controls.Add(optGroup, 0, 1);
            mainLayout.Controls.Add(logGroup, 0, 2);
            mainLayout.Controls.Add(footer, 0, 3);

            Controls.Add(mainLayout);

            string? acad = AcadConsoleRunner.FindAcCoreConsole();
            AppendLog(acad != null
                ? $"Motor AutoCAD detectado: {acad}"
                : "ADVERTENCIA: No se detectó AutoCAD accoreconsole.exe en las rutas estándar.");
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

        private void BrowseOutput()
        {
            using var sfd = new SaveFileDialog
            {
                Filter = "AutoCAD Drawing (*.dwg)|*.dwg",
                FileName = Path.GetFileName(_txtOutput.Text),
                InitialDirectory = Path.GetDirectoryName(_txtOutput.Text)
            };
            if (sfd.ShowDialog(this) == DialogResult.OK)
            {
                _txtOutput.Text = sfd.FileName;
            }
        }

        private void AppendLog(string msg)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<string>(AppendLog), msg);
                return;
            }
            _txtLog.AppendText(msg + Environment.NewLine);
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
            _progress.Style = ProgressBarStyle.Marquee;
            _txtLog.Clear();

            var options = new ExportOptions
            {
                Scope = (ExtractionScope)_cmbScope.SelectedIndex,
                TargetUnits = SelectedUnits(),
                LayerMode = (LayerMode)_cmbLayers.SelectedIndex,
                FallbackMode = (FallbackMode)_cmbFallback.SelectedIndex,
                DetectAnalyticPrimitives = _chkPrimitives.Checked,
                OptimizeCoplanarFaces = _chkOptimize.Checked,
                WriteXData = _chkXData.Checked,
                ThickenThicknessMeters = (double)_numThickenMm.Value / 1000.0
            };

            string tempMesh = Path.Combine(Path.GetTempPath(), $"nwd2dwg_{Guid.NewGuid():N}.nwdmesh");

            try
            {
                AppendLog("Paso 1/2: Extrayendo geometría 3D desde Navisworks...");
                System.Windows.Forms.Application.DoEvents();

                ScenePackage pkg = NavisGeometryExtractor.ExtractDocument(_doc, options, msg =>
                {
                    AppendLog(msg);
                    System.Windows.Forms.Application.DoEvents();
                });

                if (pkg.Items.Count == 0)
                {
                    AppendLog("No se encontró geometría en el alcance seleccionado.");
                    MessageBox.Show(this, "No se encontraron elementos con geometría en el alcance seleccionado.",
                        "Sin geometría", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                pkg.WriteToFile(tempMesh);
                AppendLog($"Paquete temporal generado ({new FileInfo(tempMesh).Length / 1024.0:F1} KB).");
                AppendLog("Paso 2/2: Construyendo 3D Solids reales en AutoCAD Core Console...");

                string reportJson = Path.ChangeExtension(outDwg, ".report.json");
                AcadRunResult res = await Task.Run(() =>
                    AcadConsoleRunner.BuildDwg(tempMesh, outDwg, reportJson, progressLog: AppendLog));

                if (res.Success)
                {
                    _lastOutputDwg = outDwg;
                    _btnOpenFolder.Enabled = true;
                    AppendLog($"\n¡EXPORTACIÓN COMPLETADA EXITOSAMENTE!\nArchivo: {outDwg}\nReporte: {reportJson}");
                    MessageBox.Show(this,
                        $"Exportación a DWG 3D Solid completada:\n\n{outDwg}",
                        "Exportación completada", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                else
                {
                    AppendLog($"\nERROR en AutoCAD Core Console:\n{res.ErrorMessage}\n{res.StdOut}");
                    MessageBox.Show(this,
                        $"Ocurrió un error al generar el DWG:\n{res.ErrorMessage}",
                        "Error de exportación", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
            catch (Exception ex)
            {
                AppendLog($"ERROR: {ex.Message}\n{ex.StackTrace}");
                MessageBox.Show(this, ex.Message, "Error inesperado", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                try { if (File.Exists(tempMesh)) File.Delete(tempMesh); } catch { }
                _progress.Style = ProgressBarStyle.Continuous;
                _progress.Value = 100;
                _btnExport.Enabled = true;
                _btnClose.Enabled = true;
            }
        }

        private void OpenOutputFolder()
        {
            if (string.IsNullOrEmpty(_lastOutputDwg) || !File.Exists(_lastOutputDwg)) return;
            Process.Start("explorer.exe", $"/select,\"{_lastOutputDwg}\"");
        }
    }
}
