using System;
using System.Collections.Generic;
using System.Globalization;
using Autodesk.Navisworks.Api.Interop.ComApi;
using NwdToDwg.Core.Geometry;

namespace NwdToDwg.NavisworksPlugin.Extraction
{
    internal sealed class LocalMeshData
    {
        public readonly List<Vec3> LocalVertices;
        public readonly List<Triangle> Triangles;

        public LocalMeshData(List<Vec3> verts, List<Triangle> tris)
        {
            LocalVertices = verts;
            Triangles = tris;
        }
    }

    /// <summary>
    /// Leverages Navisworks' native instancing via InwOaPath3.Fragments():
    /// 1. Filters out foreign instances' fragments (preventing O(k^2) reads and duplicate geometry).
    /// 2. Indexes all k instances on first encounter so instances 2..k skip Fragments() entirely.
    /// 3. Caches the local-space triangle mesh for single-fragment instanced shapes so instances
    ///    2..k skip GenerateSimplePrimitives() completely and only read their 4x4 world matrix.
    /// </summary>
    internal sealed class InstanceGroups
    {
        private const int MaxOpenFragments = 300_000;

        public sealed class Group
        {
            public readonly List<InwOaFragment3> Frags;
            public int OpenMembers;
            public bool MeshExtracted;
            public LocalMeshData? CachedLocalMesh;

            public Group(List<InwOaFragment3> frags)
            {
                Frags = frags;
            }
        }

        private readonly Dictionary<string, (Group group, List<int> fragIndices)> _members =
            new Dictionary<string, (Group, List<int>)>(StringComparer.Ordinal);
        private int _openFrags;

        public int CacheHits { get; private set; }
        public int ForeignFragmentsSkipped { get; private set; }

        public List<InwOaFragment3> GetOwnFragments(InwOaPath3 path, out Group? sharedGroup)
        {
            sharedGroup = null;
            string? mine;
            try { mine = PathKey(path.ArrayData); }
            catch { mine = null; }

            if (mine != null && _members.TryGetValue(mine, out var hit))
            {
                _members.Remove(mine);
                if (--hit.group.OpenMembers == 0)
                    _openFrags -= hit.group.Frags.Count;

                var own = new List<InwOaFragment3>(hit.fragIndices.Count);
                for (int i = 0; i < hit.fragIndices.Count; i++)
                    own.Add(hit.group.Frags[hit.fragIndices[i]]);

                ForeignFragmentsSkipped += hit.group.Frags.Count - own.Count;
                CacheHits++;
                if (own.Count == 1)
                    sharedGroup = hit.group;
                return own;
            }

            var all = new List<InwOaFragment3>();
            foreach (InwOaFragment3 frag in path.Fragments())
                all.Add(frag);

            if (all.Count < 2 || mine == null)
                return all;

            var byMember = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            for (int i = 0; i < all.Count; i++)
            {
                string? k;
                try { k = PathKey(all[i].path.ArrayData); }
                catch { return all; }

                if (k == null) return all;
                if (!byMember.TryGetValue(k, out var list))
                {
                    list = new List<int>(1);
                    byMember[k] = list;
                }
                list.Add(i);
            }

            if (!byMember.TryGetValue(mine, out var ownIdx))
                return all;

            ForeignFragmentsSkipped += all.Count - ownIdx.Count;

            var grp = new Group(all);
            if (byMember.Count > 1 && _openFrags + all.Count <= MaxOpenFragments)
            {
                foreach (var kv in byMember)
                {
                    if (kv.Key == mine) continue;
                    _members[kv.Key] = (grp, kv.Value);
                    grp.OpenMembers++;
                }
                _openFrags += all.Count;
            }

            var result = new List<InwOaFragment3>(ownIdx.Count);
            for (int i = 0; i < ownIdx.Count; i++)
                result.Add(all[ownIdx[i]]);

            if (result.Count == 1 && byMember.Count > 1)
                sharedGroup = grp;

            return result;
        }

        private static string? PathKey(object? arrayData)
        {
            if (arrayData is not Array a) return null;
            int len = a.Length;
            int lb = a.GetLowerBound(0);
            var parts = new string[len];
            for (int i = 0; i < len; i++)
                parts[i] = Convert.ToInt32(a.GetValue(lb + i)).ToString(CultureInfo.InvariantCulture);
            return string.Join(",", parts);
        }
    }
}
