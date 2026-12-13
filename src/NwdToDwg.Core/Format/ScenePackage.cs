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
    /// Supports both in-memory ScenePackage and zero-RAM StreamingSceneWriter / StreamingSceneReader.
    /// </summary>
    public sealed class ScenePackage
    {
        internal const string MagicHeader = "NWDMESH1";
        internal const int FormatVersionV1 = 1;
        internal const int FormatVersionV2 = 2;

        public string SourceFilePath { get; set; } = string.Empty;
        public ExportOptions Options { get; set; } = new ExportOptions();
        public List<ExtractedItem> Items { get; set; } = new List<ExtractedItem>();

        public void WriteToFile(string filePath)
        {
            using var writer = new StreamingSceneWriter(filePath, SourceFilePath, Options);
            for (int i = 0; i < Items.Count; i++)
                writer.WriteItem(Items[i]);
            writer.Complete();
        }

        public static ScenePackage ReadFromFile(string filePath)
        {
            using var reader = new StreamingSceneReader(filePath);
            var pkg = new ScenePackage
            {
                SourceFilePath = reader.SourceFilePath,
                Options = reader.Options,
                Items = new List<ExtractedItem>(reader.TotalItemCount)
            };
            while (reader.TryReadNextItem(out ExtractedItem? item) && item != null)
            {
                pkg.Items.Add(item);
            }
            return pkg;
        }

        internal static void WriteOptions(BinaryWriter bw, ExportOptions opt)
        {
            bw.Write((int)opt.TargetUnits);
            bw.Write((int)opt.LayerMode);
            bw.Write((int)opt.FallbackMode);
            bw.Write((int)opt.Scope);
            bw.Write(opt.DetectAnalyticPrimitives);
            bw.Write(opt.OptimizeCoplanarFaces);
            bw.Write(opt.WeldToleranceMeters);
            bw.Write(opt.ThickenThicknessMeters);
            bw.Write(opt.MaxHoleFillEdges);
            bw.Write(opt.FallbackLayerName ?? "NWD_FALLBACK_MESH");
            bw.Write(opt.WriteXData);
            bw.Write(opt.DwgVersionYear);
            // V2 fields
            bw.Write(opt.MaxSolidMeshTriangles);
            bw.Write(opt.MaxOptimizeTriangles);
            bw.Write(opt.SplitBySourceFile);
        }

        internal static ExportOptions ReadOptions(BinaryReader br, int version)
        {
            var opt = new ExportOptions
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
            };

            if (version >= FormatVersionV2)
            {
                opt.MaxSolidMeshTriangles = br.ReadInt32();
                opt.MaxOptimizeTriangles = br.ReadInt32();
                opt.SplitBySourceFile = br.ReadBoolean();
            }

            return opt;
        }

        internal static void WriteItemPayload(BinaryWriter bw, ExtractedItem item)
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

        internal static ExtractedItem ReadItemPayload(BinaryReader br)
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

            return item;
        }
    }

    /// <summary>
    /// Streams ExtractedItem records directly to disk so Navisworks never accumulates
    /// gigabytes of mesh data in managed RAM on large mining models (150k+ items).
    /// </summary>
    public sealed class StreamingSceneWriter : IDisposable
    {
        private readonly FileStream _fs;
        private readonly BinaryWriter _bw;
        private readonly long _itemCountPosition;
        private bool _completed;
        private bool _disposed;

        public string FilePath { get; }
        public int ItemCount { get; private set; }

        public StreamingSceneWriter(string filePath, string sourceFilePath, ExportOptions options)
        {
            FilePath = filePath;
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            _fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None, 131072);
            _bw = new BinaryWriter(_fs, Encoding.UTF8, leaveOpen: true);

            _bw.Write(Encoding.ASCII.GetBytes(ScenePackage.MagicHeader));
            _bw.Write(ScenePackage.FormatVersionV2);
            _bw.Write(sourceFilePath ?? string.Empty);
            ScenePackage.WriteOptions(_bw, options ?? new ExportOptions());

            _bw.Flush();
            _itemCountPosition = _fs.Position;
            _bw.Write(0); // placeholder updated in Complete()
        }

        public void WriteItem(ExtractedItem item)
        {
            ScenePackage.WriteItemPayload(_bw, item);
            ItemCount++;
        }

        public void Complete()
        {
            if (_completed) return;
            _bw.Flush();
            long endPos = _fs.Position;
            _fs.Seek(_itemCountPosition, SeekOrigin.Begin);
            _bw.Write(ItemCount);
            _bw.Flush();
            _fs.Seek(endPos, SeekOrigin.Begin);
            _completed = true;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (!_completed) Complete();
            }
            finally
            {
                _bw.Dispose();
                _fs.Dispose();
            }
        }
    }

    /// <summary>
    /// Streams ExtractedItem records from disk in bounded micro-batches so AutoCAD Core Console
    /// keeps peak RAM low even when processing huge .nwdmesh files.
    /// </summary>
    public sealed class StreamingSceneReader : IDisposable
    {
        private readonly FileStream _fs;
        private readonly BinaryReader _br;
        private int _readCount;

        public string SourceFilePath { get; }
        public ExportOptions Options { get; }
        public int TotalItemCount { get; }
        public int FormatVersion { get; }

        public StreamingSceneReader(string filePath)
        {
            _fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 131072);
            _br = new BinaryReader(_fs, Encoding.UTF8, leaveOpen: true);

            string magic = Encoding.ASCII.GetString(_br.ReadBytes(8));
            if (magic != ScenePackage.MagicHeader)
                throw new InvalidDataException($"Archivo .nwdmesh inválido (encabezado: '{magic}').");

            FormatVersion = _br.ReadInt32();
            if (FormatVersion != ScenePackage.FormatVersionV1 && FormatVersion != ScenePackage.FormatVersionV2)
                throw new InvalidDataException($"Versión .nwdmesh no soportada: {FormatVersion}.");

            SourceFilePath = _br.ReadString();
            Options = ScenePackage.ReadOptions(_br, FormatVersion);
            TotalItemCount = _br.ReadInt32();
        }

        public bool TryReadNextItem(out ExtractedItem? item)
        {
            if (_readCount >= TotalItemCount)
            {
                item = null;
                return false;
            }
            item = ScenePackage.ReadItemPayload(_br);
            _readCount++;
            return true;
        }

        public List<ExtractedItem> ReadNextBatch(int maxCount)
        {
            int rem = TotalItemCount - _readCount;
            int take = Math.Min(maxCount, rem);
            var batch = new List<ExtractedItem>(Math.Max(0, take));
            for (int i = 0; i < take; i++)
            {
                batch.Add(ScenePackage.ReadItemPayload(_br));
                _readCount++;
            }
            return batch;
        }

        public void Dispose()
        {
            _br.Dispose();
            _fs.Dispose();
        }
    }
}
