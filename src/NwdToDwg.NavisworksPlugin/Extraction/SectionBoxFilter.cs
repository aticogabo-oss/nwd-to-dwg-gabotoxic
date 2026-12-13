using System;
using System.Globalization;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Autodesk.Navisworks.Api;

namespace NwdToDwg.NavisworksPlugin.Extraction
{
    /// <summary>
    /// Axis-aligned bounding box representing the active Navisworks Section Box (or clipping planes)
    /// in document units. Used to rapidly prune entire subtrees outside the section volume.
    /// </summary>
    public sealed class SectionBoxBounds
    {
        public double MinX, MinY, MinZ;
        public double MaxX, MaxY, MaxZ;

        public SectionBoxBounds Normalized()
        {
            if (MinX > MaxX) { double t = MinX; MinX = MaxX; MaxX = t; }
            if (MinY > MaxY) { double t = MinY; MinY = MaxY; MaxY = t; }
            if (MinZ > MaxZ) { double t = MinZ; MinZ = MaxZ; MaxZ = t; }
            return this;
        }

        public bool Overlaps(BoundingBox3D bb, double margin = 1e-4)
        {
            if (bb == null || bb.IsEmpty) return true;
            return bb.Max.X >= MinX - margin && bb.Min.X <= MaxX + margin &&
                   bb.Max.Y >= MinY - margin && bb.Min.Y <= MaxY + margin &&
                   bb.Max.Z >= MinZ - margin && bb.Min.Z <= MaxZ + margin;
        }

        public override string ToString() =>
            $"[{MinX:F2}, {MinY:F2}, {MinZ:F2}] → [{MaxX:F2}, {MaxY:F2}, {MaxZ:F2}]";
    }

    public static class SectionBoxReader
    {
        public static SectionBoxBounds? TryGetActiveSectionBox(Document doc)
        {
            try
            {
                string? json = doc?.ActiveView?.GetClippingPlanes();
                if (string.IsNullOrWhiteSpace(json))
                    return null;
                return ParseJson(json!);
            }
            catch
            {
                return null;
            }
        }

        public static SectionBoxBounds? ParseJson(string json)
        {
            try
            {
                XElement root;
                using (var reader = JsonReaderWriterFactory.CreateJsonReader(
                    Encoding.UTF8.GetBytes(json), XmlDictionaryReaderQuotas.Max))
                {
                    root = XElement.Load(reader);
                }

                if (BoolOf(root.Element("Enabled")) == false)
                    return null;

                string? mode = root.Element("Mode")?.Value;
                bool wantBox = mode == null || mode.IndexOf("box", StringComparison.OrdinalIgnoreCase) >= 0;
                bool wantPlanes = mode == null || mode.Equals("Planes", StringComparison.OrdinalIgnoreCase);

                if (wantBox && FromOrientedBox(root) is SectionBoxBounds b) return b;
                if (wantPlanes && FromPlaneList(root) is SectionBoxBounds p) return p;
                return null;
            }
            catch
            {
                return null;
            }
        }

        private static SectionBoxBounds? FromOrientedBox(XElement root)
        {
            var ob = root.Element("OrientedBox") ?? root.Element("Box");
            if (ob == null) return null;

            var cornersEl = ob.Element("Box") ?? (IsArray(ob) ? ob : null);
            var corners = cornersEl?.Elements("item").ToList();
            if (corners == null || corners.Count < 2) return null;
            if (!TryVec3(corners[0], out var min) || !TryVec3(corners[1], out var max)) return null;

            double qx = 0, qy = 0, qz = 0, qw = 1;
            var rot = (ob.Element("Rotation") ?? root.Element("Rotation"))?.Elements("item").Select(NumOf).ToArray();
            if (rot != null && rot.Length >= 4)
            {
                qx = rot[0]; qy = rot[1]; qz = rot[2]; qw = rot[3];
            }

            if (Math.Abs(qx) < 1e-9 && Math.Abs(qy) < 1e-9 && Math.Abs(qz) < 1e-9)
            {
                return new SectionBoxBounds
                {
                    MinX = min.x, MinY = min.y, MinZ = min.z,
                    MaxX = max.x, MaxY = max.y, MaxZ = max.z
                }.Normalized();
            }

            // Conservative AABB of the 8 rotated corners
            double cx = 0.5 * (min.x + max.x);
            double cy = 0.5 * (min.y + max.y);
            double cz = 0.5 * (min.z + max.z);
            var res = new SectionBoxBounds
            {
                MinX = double.MaxValue, MinY = double.MaxValue, MinZ = double.MaxValue,
                MaxX = double.MinValue, MaxY = double.MinValue, MaxZ = double.MinValue
            };

            for (int i = 0; i < 8; i++)
            {
                double lx = ((i & 1) == 0 ? min.x : max.x) - cx;
                double ly = ((i & 2) == 0 ? min.y : max.y) - cy;
                double lz = ((i & 4) == 0 ? min.z : max.z) - cz;

                double tx = 2 * (qy * lz - qz * ly);
                double ty = 2 * (qz * lx - qx * lz);
                double tz = 2 * (qx * ly - qy * lx);

                double wx = cx + lx + qw * tx + (qy * tz - qz * ty);
                double wy = cy + ly + qw * ty + (qz * tx - qx * tz);
                double wz = cz + lz + qw * tz + (qx * ty - qy * tx);

                if (wx < res.MinX) res.MinX = wx; if (wx > res.MaxX) res.MaxX = wx;
                if (wy < res.MinY) res.MinY = wy; if (wy > res.MaxY) res.MaxY = wy;
                if (wz < res.MinZ) res.MinZ = wz; if (wz > res.MaxZ) res.MaxZ = wz;
            }

            return res.Normalized();
        }

        private static SectionBoxBounds? FromPlaneList(XElement root)
        {
            var planes = root.Element("Planes");
            if (planes == null) return null;

            const double tol = 0.001;
            double xMin = double.MinValue, yMin = double.MinValue, zMin = double.MinValue;
            double xMax = double.MaxValue, yMax = double.MaxValue, zMax = double.MaxValue;
            int found = 0;

            foreach (var plane in planes.Elements("item"))
            {
                if (BoolOf(plane.Element("Enabled")) == false) continue;

                double nx, ny, nz, d;
                var coef = plane.Element("Plane")?.Elements("item").Select(NumOf).ToArray();
                if (coef != null && coef.Length >= 4)
                {
                    nx = coef[0]; ny = coef[1]; nz = coef[2]; d = coef[3];
                }
                else if (plane.Element("Normal") is XElement nEl && TryVec3(nEl, out var n) &&
                         plane.Element("Distance") is XElement dEl)
                {
                    nx = n.x; ny = n.y; nz = n.z; d = NumOf(dEl);
                }
                else continue;

                if (Math.Abs(nx - 1) < tol && Math.Abs(ny) < tol && Math.Abs(nz) < tol) { xMin = Math.Max(xMin, -d); found++; }
                else if (Math.Abs(nx + 1) < tol && Math.Abs(ny) < tol && Math.Abs(nz) < tol) { xMax = Math.Min(xMax, d); found++; }
                else if (Math.Abs(ny - 1) < tol && Math.Abs(nx) < tol && Math.Abs(nz) < tol) { yMin = Math.Max(yMin, -d); found++; }
                else if (Math.Abs(ny + 1) < tol && Math.Abs(nx) < tol && Math.Abs(nz) < tol) { yMax = Math.Min(yMax, d); found++; }
                else if (Math.Abs(nz - 1) < tol && Math.Abs(nx) < tol && Math.Abs(ny) < tol) { zMin = Math.Max(zMin, -d); found++; }
                else if (Math.Abs(nz + 1) < tol && Math.Abs(nx) < tol && Math.Abs(ny) < tol) { zMax = Math.Min(zMax, d); found++; }
            }

            if (found < 2) return null;

            return new SectionBoxBounds
            {
                MinX = xMin == double.MinValue ? -1e12 : xMin,
                MinY = yMin == double.MinValue ? -1e12 : yMin,
                MinZ = zMin == double.MinValue ? -1e12 : zMin,
                MaxX = xMax == double.MaxValue ? 1e12 : xMax,
                MaxY = yMax == double.MaxValue ? 1e12 : yMax,
                MaxZ = zMax == double.MaxValue ? 1e12 : zMax
            }.Normalized();
        }

        private static bool IsArray(XElement el) =>
            string.Equals(el.Attribute("type")?.Value, "array", StringComparison.OrdinalIgnoreCase);

        private static bool TryVec3(XElement el, out (double x, double y, double z) v)
        {
            var items = el.Elements("item").ToList();
            if (items.Count >= 3)
            {
                v = (NumOf(items[0]), NumOf(items[1]), NumOf(items[2]));
                return true;
            }
            v = default;
            return false;
        }

        private static double NumOf(XElement el) =>
            double.Parse(el.Value, NumberStyles.Float, CultureInfo.InvariantCulture);

        private static bool? BoolOf(XElement? el) =>
            el == null ? (bool?)null : string.Equals(el.Value, "true", StringComparison.OrdinalIgnoreCase);
    }
}
