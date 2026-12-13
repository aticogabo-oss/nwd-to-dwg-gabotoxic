using System;
using System.Collections.Generic;

namespace NwdToDwg.Core.Geometry
{
    public enum PrimitiveKind
    {
        None = 0,
        Box = 1,
        CylinderOrFrustum = 2
    }

    public sealed class DetectedPrimitive
    {
        public PrimitiveKind Kind { get; set; }
        public Vec3 Center { get; set; }
        public Vec3 AxisX { get; set; }
        public Vec3 AxisY { get; set; }
        public Vec3 AxisZ { get; set; }

        // For Box: SizeX, SizeY, SizeZ
        public double SizeX { get; set; }
        public double SizeY { get; set; }
        public double SizeZ { get; set; }

        // For Cylinder / Frustum: Height along AxisZ, BottomRadius at -Height/2, TopRadius at +Height/2
        public double Height { get; set; }
        public double BottomRadius { get; set; }
        public double TopRadius { get; set; }
    }

    /// <summary>
    /// Conservatively detects exact analytic Boxes and Cylinders/Frustums from closed manifold
    /// triangulated shells so AutoCAD can create smooth, lightweight true ACIS Solid3d primitives.
    /// Returns null whenever there is any doubt (cutouts, hollow pipes, irregular meshes), letting
    /// the general SubDMesh -> Solid3d converter handle exact geometry.
    /// </summary>
    public static class PrimitiveDetector
    {
        private sealed class NormalCluster
        {
            public Vec3 WeightedSum;
            public double TotalArea;
            public Vec3 Direction => WeightedSum.Normalized();
        }

        public static DetectedPrimitive? Detect(RepairedShell shell)
        {
            if (!shell.IsClosedWatertight || shell.SignedVolume <= 1e-12 || shell.Triangles.Count < 12)
                return null;

            double diag = Vec3.Distance(shell.MinBounds, shell.MaxBounds);
            if (diag <= 1e-9) return null;

            var clusters = ClusterFaceNormals(shell, cosThreshold: 0.9994); // ~2 degrees

            // 1. Try Exact Oriented Box (must have exactly 6 normal clusters = 3 orthogonal pairs)
            if (clusters.Count == 6)
            {
                var box = TryDetectBox(shell, clusters, diag);
                if (box != null) return box;
            }

            // 2. Try Exact Analytic Cylinder or Frustum (pipes, columns, tanks, reducers)
            if (clusters.Count >= 10)
            {
                var cyl = TryDetectCylinderOrFrustum(shell, clusters, diag);
                if (cyl != null) return cyl;
            }

            return null;
        }

        private static List<NormalCluster> ClusterFaceNormals(RepairedShell shell, double cosThreshold)
        {
            var clusters = new List<NormalCluster>();
            var verts = shell.Vertices;
            var tris = shell.Triangles;

            for (int i = 0; i < tris.Count; i++)
            {
                Triangle t = tris[i];
                Vec3 cross = Vec3.Cross(verts[t.B] - verts[t.A], verts[t.C] - verts[t.A]);
                double area = cross.Length * 0.5;
                if (area <= 1e-15) continue;
                Vec3 n = cross / (2.0 * area);

                NormalCluster? matched = null;
                for (int c = 0; c < clusters.Count; c++)
                {
                    if (Vec3.Dot(clusters[c].Direction, n) >= cosThreshold)
                    {
                        matched = clusters[c];
                        break;
                    }
                }

                if (matched != null)
                {
                    matched.WeightedSum = matched.WeightedSum + n * area;
                    matched.TotalArea += area;
                }
                else
                {
                    clusters.Add(new NormalCluster
                    {
                        WeightedSum = n * area,
                        TotalArea = area
                    });
                }
            }

            clusters.Sort((a, b) => b.TotalArea.CompareTo(a.TotalArea));
            return clusters;
        }

        private static DetectedPrimitive? TryDetectBox(RepairedShell shell, List<NormalCluster> clusters, double diag)
        {
            // Pair up opposite normals
            var axes = new List<Vec3>(3);
            var used = new bool[6];
            for (int i = 0; i < 6; i++)
            {
                if (used[i]) continue;
                Vec3 ni = clusters[i].Direction;
                int opp = -1;
                for (int j = i + 1; j < 6; j++)
                {
                    if (used[j]) continue;
                    if (Vec3.Dot(ni, clusters[j].Direction) <= -0.999)
                    {
                        opp = j;
                        break;
                    }
                }
                if (opp == -1) return null;
                used[i] = true;
                used[opp] = true;
                axes.Add(ni);
            }

            if (axes.Count != 3) return null;

            // Check mutual orthogonality
            Vec3 ax = axes[0].Normalized();
            Vec3 ay = axes[1].Normalized();
            Vec3 az = axes[2].Normalized();

            if (Math.Abs(Vec3.Dot(ax, ay)) > 0.01 ||
                Math.Abs(Vec3.Dot(ax, az)) > 0.01 ||
                Math.Abs(Vec3.Dot(ay, az)) > 0.01)
                return null;

            // Make right-handed orthonormal frame
            ay = (ay - ax * Vec3.Dot(ay, ax)).Normalized();
            az = Vec3.Cross(ax, ay).Normalized();

            // Shift all projections relative to shell center so UTM coordinates (~1e10) keep full precision
            Vec3 refOrigin = (shell.MinBounds + shell.MaxBounds) * 0.5;

            double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
            double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
            double minZ = double.PositiveInfinity, maxZ = double.NegativeInfinity;

            for (int i = 0; i < shell.Vertices.Count; i++)
            {
                Vec3 p = shell.Vertices[i] - refOrigin;
                double px = Vec3.Dot(p, ax);
                double py = Vec3.Dot(p, ay);
                double pz = Vec3.Dot(p, az);
                if (px < minX) minX = px; if (px > maxX) maxX = px;
                if (py < minY) minY = py; if (py > maxY) maxY = py;
                if (pz < minZ) minZ = pz; if (pz > maxZ) maxZ = pz;
            }

            double sx = maxX - minX;
            double sy = maxY - minY;
            double sz = maxZ - minZ;
            if (sx <= 1e-7 || sy <= 1e-7 || sz <= 1e-7) return null;

            // Volume check: eliminates boxes with notches, L-shapes, or hollow interiors!
            double boxVol = sx * sy * sz;
            double volErr = Math.Abs(shell.SignedVolume - boxVol) / boxVol;
            if (volErr > 0.005) return null;

            // Every vertex must lie on the boundary of the box
            double eps = Math.Max(1e-5, diag * 1e-3);
            for (int i = 0; i < shell.Vertices.Count; i++)
            {
                Vec3 p = shell.Vertices[i] - refOrigin;
                double px = Vec3.Dot(p, ax);
                double py = Vec3.Dot(p, ay);
                double pz = Vec3.Dot(p, az);

                bool onSurface =
                    Math.Abs(px - minX) <= eps || Math.Abs(px - maxX) <= eps ||
                    Math.Abs(py - minY) <= eps || Math.Abs(py - maxY) <= eps ||
                    Math.Abs(pz - minZ) <= eps || Math.Abs(pz - maxZ) <= eps;

                if (!onSurface) return null;
            }

            Vec3 center = refOrigin +
                          ax * ((minX + maxX) * 0.5) +
                          ay * ((minY + maxY) * 0.5) +
                          az * ((minZ + maxZ) * 0.5);

            return new DetectedPrimitive
            {
                Kind = PrimitiveKind.Box,
                Center = center,
                AxisX = ax,
                AxisY = ay,
                AxisZ = az,
                SizeX = sx,
                SizeY = sy,
                SizeZ = sz
            };
        }

        private static DetectedPrimitive? TryDetectCylinderOrFrustum(
            RepairedShell shell,
            List<NormalCluster> clusters,
            double diag)
        {
            // Find the antiparallel end-cap normal pair (works even for very long slender pipes
            // whose end-cap areas are smaller than lateral strip facets).
            // For the true cylinder/frustum axis, ALL other clusters have a constant axial dot product
            // (0 for a cylinder, constant sin(taper) for a frustum).
            Vec3? candidateAxis = null;

            for (int i = 0; i < clusters.Count && candidateAxis == null; i++)
            {
                Vec3 ni = clusters[i].Direction;
                for (int j = i + 1; j < clusters.Count; j++)
                {
                    if (Vec3.Dot(ni, clusters[j].Direction) > -0.999)
                        continue;

                    double dotSum = 0;
                    int otherCount = 0;
                    double minDot = 1.0, maxDot = -1.0;

                    for (int k = 0; k < clusters.Count; k++)
                    {
                        if (k == i || k == j) continue;
                        double d = Vec3.Dot(clusters[k].Direction, ni);
                        if (d < minDot) minDot = d;
                        if (d > maxDot) maxDot = d;
                        dotSum += d;
                        otherCount++;
                    }

                    if (otherCount >= 8 && (maxDot - minDot) <= 0.08 && Math.Abs(dotSum / otherCount) < 0.85)
                    {
                        candidateAxis = ni.Normalized();
                        break;
                    }
                }
            }

            if (candidateAxis == null) return null;

            Vec3 az = candidateAxis.Value;
            Vec3 refV = Math.Abs(az.X) < 0.9 ? Vec3.UnitX : Vec3.UnitY;
            Vec3 ax = Vec3.Cross(az, refV).Normalized();
            Vec3 ay = Vec3.Cross(az, ax).Normalized();

            // Shift all projections relative to shell center so UTM coordinates (~1e10) keep full precision
            Vec3 refOrigin = (shell.MinBounds + shell.MaxBounds) * 0.5;

            // Project vertices onto axis to find minZ, maxZ
            double minZ = double.PositiveInfinity, maxZ = double.NegativeInfinity;
            var verts = shell.Vertices;
            for (int i = 0; i < verts.Count; i++)
            {
                double z = Vec3.Dot(verts[i] - refOrigin, az);
                if (z < minZ) minZ = z;
                if (z > maxZ) maxZ = z;
            }

            double height = maxZ - minZ;
            if (height <= 1e-6) return null;

            double zTol = Math.Max(1e-5, diag * 1e-3);

            // Collect bottom-ring and top-ring vertices (excluding any center vertex on caps)
            var bottomPts = new List<(double x, double y)>();
            var topPts = new List<(double x, double y)>();
            var allProj = new (double x, double y, double z)[verts.Count];

            for (int i = 0; i < verts.Count; i++)
            {
                Vec3 rel = verts[i] - refOrigin;
                double x = Vec3.Dot(rel, ax);
                double y = Vec3.Dot(rel, ay);
                double z = Vec3.Dot(rel, az);
                allProj[i] = (x, y, z);

                if (Math.Abs(z - minZ) <= zTol) bottomPts.Add((x, y));
                if (Math.Abs(z - maxZ) <= zTol) topPts.Add((x, y));
            }

            if (bottomPts.Count < 8 || topPts.Count < 8) return null;

            // Estimate 2D circle center from bounding box of bottom & top rings
            double bMinX = double.PositiveInfinity, bMaxX = double.NegativeInfinity;
            double bMinY = double.PositiveInfinity, bMaxY = double.NegativeInfinity;
            foreach (var p in bottomPts)
            {
                if (p.x < bMinX) bMinX = p.x; if (p.x > bMaxX) bMaxX = p.x;
                if (p.y < bMinY) bMinY = p.y; if (p.y > bMaxY) bMaxY = p.y;
            }
            double tMinX = double.PositiveInfinity, tMaxX = double.NegativeInfinity;
            double tMinY = double.PositiveInfinity, tMaxY = double.NegativeInfinity;
            foreach (var p in topPts)
            {
                if (p.x < tMinX) tMinX = p.x; if (p.x > tMaxX) tMaxX = p.x;
                if (p.y < tMinY) tMinY = p.y; if (p.y > tMaxY) tMaxY = p.y;
            }

            double cxBottom = 0.5 * (bMinX + bMaxX);
            double cyBottom = 0.5 * (bMinY + bMaxY);
            double cxTop = 0.5 * (tMinX + tMaxX);
            double cyTop = 0.5 * (tMinY + tMaxY);

            // Axis must be coaxial (not a sheared/skewed cylinder)
            double rBotEst = 0.25 * ((bMaxX - bMinX) + (bMaxY - bMinY));
            double rTopEst = 0.25 * ((tMaxX - tMinX) + (tMaxY - tMinY));
            double maxR = Math.Max(rBotEst, rTopEst);
            if (maxR <= 1e-6) return null;

            double centerShift = Math.Sqrt((cxBottom - cxTop) * (cxBottom - cxTop) + (cyBottom - cyTop) * (cyBottom - cyTop));
            if (centerShift > Math.Max(1e-4, maxR * 0.015)) return null;

            double cx = 0.5 * (cxBottom + cxTop);
            double cy = 0.5 * (cyBottom + cyTop);

            // Refine bottom & top radii using outer ring points (ignoring cap center vertex if r ~ 0)
            double rBotSum = 0; int rBotCnt = 0;
            foreach (var p in bottomPts)
            {
                double r = Math.Sqrt((p.x - cx) * (p.x - cx) + (p.y - cy) * (p.y - cy));
                if (r > rBotEst * 0.2) { rBotSum += r; rBotCnt++; }
            }
            double rTopSum = 0; int rTopCnt = 0;
            foreach (var p in topPts)
            {
                double r = Math.Sqrt((p.x - cx) * (p.x - cx) + (p.y - cy) * (p.y - cy));
                if (r > rTopEst * 0.2) { rTopSum += r; rTopCnt++; }
            }

            if (rBotCnt < 8 || rTopCnt < 8) return null;

            double rBot = rBotSum / rBotCnt;
            double rTop = rTopSum / rTopCnt;
            if (Math.Abs(rBot - rTop) < maxR * 0.002)
            {
                double avgR = 0.5 * (rBot + rTop);
                rBot = avgR;
                rTop = avgR;
            }

            // Validate EVERY vertex against the frustum surface (or cap center)
            double rTol = Math.Max(1e-4, maxR * 0.015);
            for (int i = 0; i < allProj.Length; i++)
            {
                var (x, y, z) = allProj[i];
                double r = Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
                double t = (z - minZ) / height;
                double expectedR = rBot + (rTop - rBot) * t;

                bool onCap = (Math.Abs(z - minZ) <= zTol && r <= rBot + rTol) ||
                             (Math.Abs(z - maxZ) <= zTol && r <= rTop + rTol);
                bool onLateral = Math.Abs(r - expectedR) <= rTol;

                if (!onCap && !onLateral)
                    return null;

                // Reject hollow pipes: if there's an inner ring of vertices on caps with 0.1*R < r < 0.95*R
                if (onCap && r > maxR * 0.05 && Math.Abs(r - expectedR) > rTol)
                    return null;
            }

            // Validate volume against polygonal frustum volume (eliminates partial arcs / D-shapes / notches!)
            int segs = Math.Min(rBotCnt, rTopCnt);
            double chordFactor = segs >= 8 ? (segs / (2.0 * Math.PI)) * Math.Sin(2.0 * Math.PI / segs) : 1.0;
            double analyticVol = (Math.PI * height / 3.0) * (rBot * rBot + rBot * rTop + rTop * rTop);
            double expectedPolyVol = analyticVol * chordFactor;

            double volErr = Math.Abs(shell.SignedVolume - expectedPolyVol) / expectedPolyVol;
            if (volErr > 0.03) return null;

            Vec3 center = refOrigin + ax * cx + ay * cy + az * (0.5 * (minZ + maxZ));
            return new DetectedPrimitive
            {
                Kind = PrimitiveKind.CylinderOrFrustum,
                Center = center,
                AxisX = ax,
                AxisY = ay,
                AxisZ = az,
                Height = height,
                BottomRadius = rBot,
                TopRadius = rTop
            };
        }
    }
}
