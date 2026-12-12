using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using NwdToDwg.Core.Geometry;

namespace NwdToDwg.Core.Format
{
    /// <summary>
    /// Compact binary scene container (.nwdmesh) transferring extracted Navisworks geometry,
    /// hierarchy, colors, layers, and export options to the AutoCAD 3D Solid builder.
    /// </summary>
    public sealed class ScenePackage
    {
        private const string MagicHeader = "NWDMESH1";
        private const int FormatVersion = 1;

        public string SourceFilePath { get; set; } = string.Empty;
        public ExportOptions Options { get; set; } = new ExportOptions();
        public List<ExtractedItem> Items { get; set; } = new List<ExtractedItem>();

        public void WriteToFile(string filePath)
        {
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
            using var bw = new BinaryWriter(fs, Encoding.UTF8);

            bw.Write(Encoding.ASCII.GetBytes(MagicHeader));
            bw.Write(FormatVersion);
            bw.Write(SourceFilePath ?? string.Empty);

            // Options
            bw.Write((int)Options.TargetUnits);
            bw.Write((int)Options.LayerMode);
            bw.Write((int)Options.FallbackMode);
            bw.Write((int)Options.Scope);
            bw.Write(Options.DetectAnalyticPrimitives);
            bw.Write(Options.OptimizeCoplanarFaces);
            bw.Write(Options.WeldToleranceMeters);
            bw.Write(Options.ThickenThicknessMeters);
            bw.Write(Options.MaxHoleFillEdges);
            bw.Write(Options.FallbackLayerName ?? "NWD_FALLBACK_MESH");
            bw.Write(Options.WriteXData);
            bw.Write(Options.DwgVersionYear);

            // Items
            bw.Write(Items.Count);
            foreach (var item in Items)
            {
                bw.Write(item.Id ?? string.Empty);
                bw.Write(item.Name ?? string.Empty);
                bw.Write(item.HierarchyPath ?? string.Empty);
                bw.Write(item.LayerName ?? "0");
                bw.Write(item.SourceFileName ?? string.Empty);
                bw.Write(item.Color.R);
                bw.Write(item.Color.G);
                bw.Write(item.Color.B);
                bw.Write(item.Color.A);

                bw.Write(item.Vertices.Count);
                for (int i = 0; i < item.Vertices.Count; i++)
                {
                    Vec3 v = item.Vertices[i];
                    bw.Write(v.X);
                    bw.Write(v.Y);
                    bw.Write(v.Z);
                }

                bw.Write(item.Triangles.Count);
                for (int i = 0; i < item.Triangles.Count; i++)
                {
                    Triangle t = item.Triangles[i];
                    bw.Write(t.A);
                    bw.Write(t.B);
                    bw.Write(t.C);
                }
            }
        }

        public static ScenePackage ReadFromFile(string filePath)
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
            using var br = new BinaryReader(fs, Encoding.UTF8);

            string magic = Encoding.ASCII.GetString(br.ReadBytes(8));
            if (magic != MagicHeader)
                throw new InvalidDataException($"Archivo .nwdmesh inválido (encabezado: '{magic}').");

            int version = br.ReadInt32();
            if (version != FormatVersion)
                throw new InvalidDataException($"Versión .nwdmesh no soportada: {version}.");

            var pkg = new ScenePackage
            {
                SourceFilePath = br.ReadString(),
                Options = new ExportOptions
                {
                    TargetUnits = (UnitSystem)br.ReadInt32(),
                    LayerMode = (LayerMode)br.ReadInt32(),
                    FallbackMode = (FallbackMode)br.ReadInt32(),
                    Scope = (ExtractionScope)br.ReadInt32(),
                    DetectAnalyticPrimitives = br.ReadBoolean(),
                    OptimizeCoplanarFaces = br.ReadBoolean(),
                    WeldToleranceMeters = br.ReadDouble(),
                    ThickenThicknessMeters = br.ReadDouble(),
                    MaxHoleFillEdges = br.ReadInt32(),
                    FallbackLayerName = br.ReadString(),
                    WriteXData = br.ReadBoolean(),
                    DwgVersionYear = br.ReadInt32()
                }
            };

            int itemCount = br.ReadInt32();
            pkg.Items = new List<ExtractedItem>(itemCount);
            for (int i = 0; i < itemCount; i++)
            {
                var item = new ExtractedItem
                {
                    Id = br.ReadString(),
                    Name = br.ReadString(),
                    HierarchyPath = br.ReadString(),
                    LayerName = br.ReadString(),
                    SourceFileName = br.ReadString(),
                    Color = new ColorRgba(br.ReadByte(), br.ReadByte(), br.ReadByte(), br.ReadByte())
                };

                int vCount = br.ReadInt32();
                item.Vertices = new List<Vec3>(vCount);
                for (int v = 0; v < vCount; v++)
                {
                    item.Vertices.Add(new Vec3(br.ReadDouble(), br.ReadDouble(), br.ReadDouble()));
                }

                int tCount = br.ReadInt32();
                item.Triangles = new List<Triangle>(tCount);
                for (int t = 0; t < tCount; t++)
                {
                    item.Triangles.Add(new Triangle(br.ReadInt32(), br.ReadInt32(), br.ReadInt32()));
                }

                pkg.Items.Add(item);
            }

            return pkg;
        }
    }
}
