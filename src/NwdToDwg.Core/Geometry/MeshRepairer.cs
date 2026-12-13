using System;
using System.Collections.Generic;

namespace NwdToDwg.Core.Geometry
{
    public static class MeshRepairer
    {
        private readonly struct CellKey : IEquatable<CellKey>
        {
            public readonly long X;
            public readonly long Y;
            public readonly long Z;

            public CellKey(long x, long y, long z)
            {
                X = x;
                Y = y;
                Z = z;
            }

            public bool Equals(CellKey other) => X == other.X && Y == other.Y && Z == other.Z;
            public override bool Equals(object? obj) => obj is CellKey other && Equals(other);
            public override int GetHashCode()
            {
                unchecked
                {
                    int h = 17;
                    h = h * 31 + X.GetHashCode();
                    h = h * 31 + Y.GetHashCode();
                    h = h * 31 + Z.GetHashCode();
                    return h;
                }
            }
        }

        private readonly struct UndirectedEdge : IEquatable<UndirectedEdge>
        {
            public readonly int U;
            public readonly int V;

            public UndirectedEdge(int a, int b)
            {
                if (a < b) { U = a; V = b; }
                else { U = b; V = a; }
            }

            public bool Equals(UndirectedEdge other) => U == other.U && V == other.V;
            public override bool Equals(object? obj) => obj is UndirectedEdge other && Equals(other);
            public override int GetHashCode() => unchecked((U * 397) ^ V);
        }

        private readonly struct DirectedEdge : IEquatable<DirectedEdge>
        {
            public readonly int From;
            public readonly int To;

            public DirectedEdge(int from, int to)
            {
                From = from;
                To = to;
            }

            public bool Equals(DirectedEdge other) => From == other.From && To == other.To;
            public override bool Equals(object? obj) => obj is DirectedEdge other && Equals(other);
            public override int GetHashCode() => unchecked((From * 397) ^ To);
        }

        private readonly struct UnorderedTriple : IEquatable<UnorderedTriple>
        {
            public readonly int A;
            public readonly int B;
            public readonly int C;

            public UnorderedTriple(int a, int b, int c)
            {
                if (a > b) { int t = a; a = b; b = t; }
                if (b > c) { int t = b; b = c; c = t; }
                if (a > b) { int t = a; a = b; b = t; }
                A = a; B = b; C = c;
            }

            public bool Equals(UnorderedTriple other) => A == other.A && B == other.B && C == other.C;
            public override bool Equals(object? obj) => obj is UnorderedTriple other && Equals(other);
            public override int GetHashCode()
            {
                unchecked
                {
                    int h = A;
                    h = (h * 397) ^ B;
                    h = (h * 397) ^ C;
                    return h;
                }
            }
        }

        /// <summary>
        /// Welds vertices, removes degenerate/duplicate faces, splits disconnected shells,
        /// fixes winding consistency, fills small boundary holes, and orients closed shells outward.
        /// </summary>
        public static List<RepairedShell> RepairAndSplit(
            IReadOnlyList<Vec3> rawVertices,
            IReadOnlyList<Triangle> rawTriangles,
            double weldTolerance,
            int maxHoleFillEdges = 64)
        {
            var results = new List<RepairedShell>();
            if (rawVertices == null || rawTriangles == null || rawVertices.Count < 3 || rawTriangles.Count == 0)
                return results;

            // Compute scale-aware tolerance
            double tol = Math.Max(weldTolerance, 1e-8);
            double tolSq = tol * tol;
            double cellSize = tol;

            // 1. Spatial-hash vertex welding (checks 27 neighboring cells)
            var weldedVertices = new List<Vec3>(rawVertices.Count);
            var indexMap = new int[rawVertices.Count];
            var grid = new Dictionary<CellKey, List<int>>(rawVertices.Count);

            for (int i = 0; i < rawVertices.Count; i++)
            {
                Vec3 v = rawVertices[i];
                if (!v.IsFinite)
                {
                    indexMap[i] = -1;
                    continue;
                }

                long cx = (long)Math.Floor(v.X / cellSize);
                long cy = (long)Math.Floor(v.Y / cellSize);
                long cz = (long)Math.Floor(v.Z / cellSize);

                int found = -1;
                double bestDistSq = tolSq;

                for (long dx = -1; dx <= 1 && found == -1; dx++)
                {
                    for (long dy = -1; dy <= 1 && found == -1; dy++)
                    {
                        for (long dz = -1; dz <= 1; dz++)
                        {
                            var key = new CellKey(cx + dx, cy + dy, cz + dz);
                            if (!grid.TryGetValue(key, out var bucket)) continue;
                            for (int b = 0; b < bucket.Count; b++)
                            {
                                int candidateIdx = bucket[b];
                                double d2 = Vec3.DistanceSquared(v, weldedVertices[candidateIdx]);
                                if (d2 <= bestDistSq)
                                {
                                    bestDistSq = d2;
                                    found = candidateIdx;
                                    break;
                                }
                            }
                            if (found != -1) break;
                        }
                    }
                }

                if (found != -1)
                {
                    indexMap[i] = found;
                }
                else
                {
                    int newIdx = weldedVertices.Count;
                    weldedVertices.Add(v);
                    indexMap[i] = newIdx;
                    var key = new CellKey(cx, cy, cz);
                    if (!grid.TryGetValue(key, out var bucket))
                    {
                        bucket = new List<int>(4);
                        grid[key] = bucket;
                    }
                    bucket.Add(newIdx);
                }
            }

            if (weldedVertices.Count < 3)
                return results;

            // 2. Clean degenerate & duplicate triangles
            double areaEpsSq = tolSq * tolSq * 0.01;
            if (areaEpsSq < 1e-24) areaEpsSq = 1e-24;

            var cleanTris = new List<Triangle>(rawTriangles.Count);
            var seenTriples = new HashSet<UnorderedTriple>();

            for (int i = 0; i < rawTriangles.Count; i++)
            {
                Triangle t = rawTriangles[i];
                if (t.A < 0 || t.B < 0 || t.C < 0 ||
                    t.A >= indexMap.Length || t.B >= indexMap.Length || t.C >= indexMap.Length)
                    continue;

                int a = indexMap[t.A];
                int b = indexMap[t.B];
                int c = indexMap[t.C];
                if (a < 0 || b < 0 || c < 0) continue;
                if (a == b || b == c || c == a) continue;

                Vec3 va = weldedVertices[a];
                Vec3 vb = weldedVertices[b];
                Vec3 vc = weldedVertices[c];
                Vec3 cross = Vec3.Cross(vb - va, vc - va);
                if (cross.LengthSquared <= areaEpsSq) continue;

                var triple = new UnorderedTriple(a, b, c);
                if (!seenTriples.Add(triple)) continue;

                cleanTris.Add(new Triangle(a, b, c));
            }

            if (cleanTris.Count == 0)
                return results;

            // 3. Split into connected components by shared edges (falls back cleanly to separate solids)
            var edgeToTris = new Dictionary<UndirectedEdge, List<int>>(cleanTris.Count * 2);
            for (int ti = 0; ti < cleanTris.Count; ti++)
            {
                Triangle t = cleanTris[ti];
                AddEdgeTri(edgeToTris, new UndirectedEdge(t.A, t.B), ti);
                AddEdgeTri(edgeToTris, new UndirectedEdge(t.B, t.C), ti);
                AddEdgeTri(edgeToTris, new UndirectedEdge(t.C, t.A), ti);
            }

            var visited = new bool[cleanTris.Count];
            var queue = new Queue<int>();

            for (int seed = 0; seed < cleanTris.Count; seed++)
            {
                if (visited[seed]) continue;

                var compTriIndices = new List<int>();
                visited[seed] = true;
                queue.Enqueue(seed);

                while (queue.Count > 0)
                {
                    int cur = queue.Dequeue();
                    compTriIndices.Add(cur);
                    Triangle ct = cleanTris[cur];

                    EnqueueNeighbors(edgeToTris, new UndirectedEdge(ct.A, ct.B), visited, queue);
                    EnqueueNeighbors(edgeToTris, new UndirectedEdge(ct.B, ct.C), visited, queue);
                    EnqueueNeighbors(edgeToTris, new UndirectedEdge(ct.C, ct.A), visited, queue);
                }

                // Compact component vertices and repair shell
                var shell = BuildAndRepairComponent(weldedVertices, cleanTris, compTriIndices, maxHoleFillEdges);
                if (shell != null && shell.Triangles.Count > 0)
                {
                    results.Add(shell);
                }
            }

            return results;
        }

        private static void AddEdgeTri(Dictionary<UndirectedEdge, List<int>> map, UndirectedEdge e, int triIdx)
        {
            if (!map.TryGetValue(e, out var list))
            {
                list = new List<int>(2);
                map[e] = list;
            }
            list.Add(triIdx);
        }

        private static void EnqueueNeighbors(
            Dictionary<UndirectedEdge, List<int>> map,
            UndirectedEdge e,
            bool[] visited,
            Queue<int> queue)
        {
            if (!map.TryGetValue(e, out var list)) return;
            for (int i = 0; i < list.Count; i++)
            {
                int n = list[i];
                if (!visited[n])
                {
                    visited[n] = true;
                    queue.Enqueue(n);
                }
            }
        }

        private static RepairedShell? BuildAndRepairComponent(
            List<Vec3> globalVerts,
            List<Triangle> globalTris,
            List<int> compTriIndices,
            int maxHoleFillEdges)
        {
            var localVertMap = new Dictionary<int, int>();
            var verts = new List<Vec3>();
            var tris = new List<Triangle>(compTriIndices.Count);

            int MapVert(int gv)
            {
                if (localVertMap.TryGetValue(gv, out int lv)) return lv;
                lv = verts.Count;
                localVertMap[gv] = lv;
                verts.Add(globalVerts[gv]);
                return lv;
            }

            for (int i = 0; i < compTriIndices.Count; i++)
            {
                Triangle t = globalTris[compTriIndices[i]];
                tris.Add(new Triangle(MapVert(t.A), MapVert(t.B), MapVert(t.C)));
            }

            // 1. Enforce consistent winding via BFS over manifold edges
            FixConsistentWinding(tris);

            // 2. Inspect topology & fill small boundary holes if manifold
            AnalyzeTopology(tris, out int boundaryCount, out int nonManifoldCount);
            int holesFilled = 0;

            if (boundaryCount > 0 && nonManifoldCount == 0 && maxHoleFillEdges >= 3)
            {
                holesFilled = TryFillBoundaryHoles(verts, tris, maxHoleFillEdges);
                if (holesFilled > 0)
                {
                    FixConsistentWinding(tris);
                    AnalyzeTopology(tris, out boundaryCount, out nonManifoldCount);
                }
            }

            bool isManifold = nonManifoldCount == 0;
            bool isClosed = isManifold && boundaryCount == 0 && tris.Count >= 4;

            // 3. Orient closed shell outward (positive signed volume)
            double signedVol = ComputeSignedVolume(verts, tris);
            if (isClosed && signedVol < 0)
            {
                for (int i = 0; i < tris.Count; i++)
                {
                    tris[i] = tris[i].Flipped();
                }
                signedVol = -signedVol;
            }

            // 4. Compute bounding box
            Vec3 minB = verts[0];
            Vec3 maxB = verts[0];
            for (int i = 1; i < verts.Count; i++)
            {
                Vec3 p = verts[i];
                minB = new Vec3(Math.Min(minB.X, p.X), Math.Min(minB.Y, p.Y), Math.Min(minB.Z, p.Z));
                maxB = new Vec3(Math.Max(maxB.X, p.X), Math.Max(maxB.Y, p.Y), Math.Max(maxB.Z, p.Z));
            }

            return new RepairedShell
            {
                Vertices = verts,
                Triangles = tris,
                IsClosedWatertight = isClosed,
                IsManifold = isManifold,
                SignedVolume = signedVol,
                HolesFilled = holesFilled,
                BoundaryEdgeCount = boundaryCount,
                NonManifoldEdgeCount = nonManifoldCount,
                MinBounds = minB,
                MaxBounds = maxB
            };
        }

        private static void FixConsistentWinding(List<Triangle> tris)
        {
            if (tris.Count <= 1) return;

            var edgeMap = new Dictionary<UndirectedEdge, List<int>>(tris.Count * 2);
            for (int i = 0; i < tris.Count; i++)
            {
                Triangle t = tris[i];
                AddEdgeTri(edgeMap, new UndirectedEdge(t.A, t.B), i);
                AddEdgeTri(edgeMap, new UndirectedEdge(t.B, t.C), i);
                AddEdgeTri(edgeMap, new UndirectedEdge(t.C, t.A), i);
            }

            var visited = new bool[tris.Count];
            var queue = new Queue<int>();

            for (int seed = 0; seed < tris.Count; seed++)
            {
                if (visited[seed]) continue;
                visited[seed] = true;
                queue.Enqueue(seed);

                while (queue.Count > 0)
                {
                    int curIdx = queue.Dequeue();
                    Triangle cur = tris[curIdx];
                    int[] v = { cur.A, cur.B, cur.C };

                    for (int e = 0; e < 3; e++)
                    {
                        int u = v[e];
                        int w = v[(e + 1) % 3];
                        var ue = new UndirectedEdge(u, w);
                        if (!edgeMap.TryGetValue(ue, out var adj) || adj.Count != 2)
                            continue;

                        int neighborIdx = adj[0] == curIdx ? adj[1] : adj[0];
                        if (visited[neighborIdx]) continue;

                        Triangle nt = tris[neighborIdx];
                        // In a consistently oriented mesh, if cur has directed edge (u -> w),
                        // neighbor MUST have directed edge (w -> u).
                        bool neighborHasSameDirection =
                            (nt.A == u && nt.B == w) ||
                            (nt.B == u && nt.C == w) ||
                            (nt.C == u && nt.A == w);

                        if (neighborHasSameDirection)
                        {
                            tris[neighborIdx] = nt.Flipped();
                        }

                        visited[neighborIdx] = true;
                        queue.Enqueue(neighborIdx);
                    }
                }
            }
        }

        private static void AnalyzeTopology(List<Triangle> tris, out int boundaryEdges, out int nonManifoldEdges)
        {
            var counts = new Dictionary<UndirectedEdge, int>(tris.Count * 2);
            for (int i = 0; i < tris.Count; i++)
            {
                Triangle t = tris[i];
                IncrementEdge(counts, new UndirectedEdge(t.A, t.B));
                IncrementEdge(counts, new UndirectedEdge(t.B, t.C));
                IncrementEdge(counts, new UndirectedEdge(t.C, t.A));
            }

            boundaryEdges = 0;
            nonManifoldEdges = 0;
            foreach (var kv in counts)
            {
                if (kv.Value == 1) boundaryEdges++;
                else if (kv.Value > 2) nonManifoldEdges++;
            }
        }

        private static void IncrementEdge(Dictionary<UndirectedEdge, int> map, UndirectedEdge e)
        {
            if (map.TryGetValue(e, out int c)) map[e] = c + 1;
            else map[e] = 1;
        }

        private static int TryFillBoundaryHoles(List<Vec3> verts, List<Triangle> tris, int maxHoleEdges)
        {
            // Collect directed edges; boundary half-edges have no opposite directed edge
            var directedCounts = new Dictionary<DirectedEdge, int>(tris.Count * 3);
            for (int i = 0; i < tris.Count; i++)
            {
                Triangle t = tris[i];
                AddDirected(directedCounts, new DirectedEdge(t.A, t.B));
                AddDirected(directedCounts, new DirectedEdge(t.B, t.C));
                AddDirected(directedCounts, new DirectedEdge(t.C, t.A));
            }

            // For each boundary half-edge (u -> v), the closing patch needs opposite edge (v -> u).
            var nextMap = new Dictionary<int, List<int>>();
            foreach (var kv in directedCounts)
            {
                if (kv.Value != 1) continue;
                var rev = new DirectedEdge(kv.Key.To, kv.Key.From);
                if (directedCounts.ContainsKey(rev)) continue;

                // Patch edge goes from To -> From
                int pFrom = kv.Key.To;
                int pTo = kv.Key.From;
                if (!nextMap.TryGetValue(pFrom, out var list))
                {
                    list = new List<int>(2);
                    nextMap[pFrom] = list;
                }
                list.Add(pTo);
            }

            // Existing unordered triples so we never cap a flat open sheet back on top of itself
            var existingTriples = new HashSet<UnorderedTriple>();
            for (int i = 0; i < tris.Count; i++)
                existingTriples.Add(new UnorderedTriple(tris[i].A, tris[i].B, tris[i].C));

            // Only chain clean simple boundary loops (degree 1 in/out)
            var usedEdges = new HashSet<DirectedEdge>();
            int filledLoops = 0;

            foreach (var kv in nextMap)
            {
                int start = kv.Key;
                for (int li = 0; li < kv.Value.Count; li++)
                {
                    int firstNext = kv.Value[li];
                    var firstEdge = new DirectedEdge(start, firstNext);
                    if (usedEdges.Contains(firstEdge)) continue;

                    var loop = new List<int> { start };
                    usedEdges.Add(firstEdge);
                    int curr = firstNext;
                    bool closed = false;

                    while (loop.Count <= maxHoleEdges)
                    {
                        if (curr == start)
                        {
                            closed = true;
                            break;
                        }
                        if (loop.Contains(curr)) break; // figure-8 / non-simple loop
                        loop.Add(curr);

                        if (!nextMap.TryGetValue(curr, out var outs) || outs.Count != 1)
                            break;

                        int nxt = outs[0];
                        var de = new DirectedEdge(curr, nxt);
                        if (!usedEdges.Add(de)) break;
                        curr = nxt;
                    }

                    if (!closed || loop.Count < 3 || loop.Count > maxHoleEdges)
                        continue;

                    var patchTris = TriangulateLoopEarClipping(verts, loop);
                    if (patchTris != null && patchTris.Count == loop.Count - 2)
                    {
                        bool overlapsExisting = false;
                        for (int pt = 0; pt < patchTris.Count; pt++)
                        {
                            if (existingTriples.Contains(new UnorderedTriple(patchTris[pt].A, patchTris[pt].B, patchTris[pt].C)))
                            {
                                overlapsExisting = true;
                                break;
                            }
                        }

                        if (!overlapsExisting)
                        {
                            tris.AddRange(patchTris);
                            for (int pt = 0; pt < patchTris.Count; pt++)
                                existingTriples.Add(new UnorderedTriple(patchTris[pt].A, patchTris[pt].B, patchTris[pt].C));
                            filledLoops++;
                        }
                    }
                }
            }

            return filledLoops;
        }

        private static void AddDirected(Dictionary<DirectedEdge, int> map, DirectedEdge e)
        {
            if (map.TryGetValue(e, out int c)) map[e] = c + 1;
            else map[e] = 1;
        }

        private static List<Triangle>? TriangulateLoopEarClipping(List<Vec3> verts, List<int> loop)
        {
            int n = loop.Count;
            if (n == 3)
            {
                return new List<Triangle> { new Triangle(loop[0], loop[1], loop[2]) };
            }

            // Shift to local origin verts[loop[0]] so UTM coordinates (~1e10) never lose precision
            Vec3 origin = verts[loop[0]];

            // Newell normal of polygon (relative to local origin)
            Vec3 normal = Vec3.Zero;
            for (int i = 0; i < n; i++)
            {
                Vec3 a = verts[loop[i]] - origin;
                Vec3 b = verts[loop[(i + 1) % n]] - origin;
                normal = new Vec3(
                    normal.X + (a.Y - b.Y) * (a.Z + b.Z),
                    normal.Y + (a.Z - b.Z) * (a.X + b.X),
                    normal.Z + (a.X - b.X) * (a.Y + b.Y));
            }

            double nLen = normal.Length;
            if (nLen < 1e-12) return null;
            normal = normal / nLen;

            // Project onto 2D plane orthonormal basis (u, v) relative to local origin
            Vec3 refAxis = Math.Abs(normal.X) < 0.9 ? Vec3.UnitX : Vec3.UnitY;
            Vec3 uAxis = Vec3.Cross(normal, refAxis).Normalized();
            Vec3 vAxis = Vec3.Cross(normal, uAxis).Normalized();

            var pts2D = new (double x, double y)[n];
            for (int i = 0; i < n; i++)
            {
                Vec3 p = verts[loop[i]] - origin;
                pts2D[i] = (Vec3.Dot(p, uAxis), Vec3.Dot(p, vAxis));
            }

            // Ensure 2D signed area sign matches loop order (CCW in (u,v))
            double area2 = 0;
            for (int i = 0; i < n; i++)
            {
                var p0 = pts2D[i];
                var p1 = pts2D[(i + 1) % n];
                area2 += p0.x * p1.y - p1.x * p0.y;
            }
            double orient = area2 >= 0 ? 1.0 : -1.0;

            var remaining = new List<int>(n);
            for (int i = 0; i < n; i++) remaining.Add(i);

            var result = new List<Triangle>(n - 2);
            int guard = n * n;

            while (remaining.Count > 3 && guard-- > 0)
            {
                bool earFound = false;
                int m = remaining.Count;

                for (int i = 0; i < m; i++)
                {
                    int prevI = remaining[(i - 1 + m) % m];
                    int currI = remaining[i];
                    int nextI = remaining[(i + 1) % m];

                    var a = pts2D[prevI];
                    var b = pts2D[currI];
                    var c = pts2D[nextI];

                    double cross = ((b.x - a.x) * (c.y - a.y) - (b.y - a.y) * (c.x - a.x)) * orient;
                    if (cross <= 1e-12) continue;

                    bool anyInside = false;
                    for (int j = 0; j < m; j++)
                    {
                        int testI = remaining[j];
                        if (testI == prevI || testI == currI || testI == nextI) continue;
                        if (PointInTriangle2D(pts2D[testI], a, b, c, orient))
                        {
                            anyInside = true;
                            break;
                        }
                    }

                    if (!anyInside)
                    {
                        result.Add(new Triangle(loop[prevI], loop[currI], loop[nextI]));
                        remaining.RemoveAt(i);
                        earFound = true;
                        break;
                    }
                }

                if (!earFound) break;
            }

            if (remaining.Count == 3)
            {
                result.Add(new Triangle(loop[remaining[0]], loop[remaining[1]], loop[remaining[2]]));
                return result;
            }

            return null;
        }

        private static bool PointInTriangle2D(
            (double x, double y) p,
            (double x, double y) a,
            (double x, double y) b,
            (double x, double y) c,
            double orient)
        {
            double c1 = ((b.x - a.x) * (p.y - a.y) - (b.y - a.y) * (p.x - a.x)) * orient;
            double c2 = ((c.x - b.x) * (p.y - b.y) - (c.y - b.y) * (p.x - b.x)) * orient;
            double c3 = ((a.x - c.x) * (p.y - c.y) - (a.y - c.y) * (p.x - c.x)) * orient;
            return c1 >= -1e-12 && c2 >= -1e-12 && c3 >= -1e-12;
        }

        public static double ComputeSignedVolume(IReadOnlyList<Vec3> verts, IReadOnlyList<Triangle> tris)
        {
            if (verts.Count == 0 || tris.Count == 0) return 0.0;
            // Translate relative to verts[0] to prevent catastrophic cancellation at UTM coordinates (~1e10)
            Vec3 origin = verts[0];
            double vol6 = 0;
            for (int i = 0; i < tris.Count; i++)
            {
                Triangle t = tris[i];
                Vec3 a = verts[t.A] - origin;
                Vec3 b = verts[t.B] - origin;
                Vec3 c = verts[t.C] - origin;
                vol6 += Vec3.Dot(a, Vec3.Cross(b, c));
            }
            return vol6 / 6.0;
        }
    }
}
