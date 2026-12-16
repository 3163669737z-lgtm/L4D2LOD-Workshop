using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Threading;

namespace LodStudio.Engine
{
    internal sealed class AssemblyGeometry
    {
        internal readonly struct Triangle
        {
            internal readonly Vector3 A, B, C, Normal;
            internal readonly Vector3 LocalA, LocalB, LocalC;
            internal readonly float LocalToWorld;
            internal readonly int Component;
            internal readonly int TransformIndex;
            internal readonly bool Flipped;
            internal readonly Bounds Box;

            internal Triangle(Vector3 a, Vector3 b, Vector3 c, Vector3 la, Vector3 lb, Vector3 lc,
                float scale, int component, bool flipped, int transformIndex = 0)
            {
                A = a; B = b; C = c;
                LocalA = la; LocalB = lb; LocalC = lc;
                LocalToWorld = scale;
                Component = component;
                TransformIndex = transformIndex;
                Flipped = flipped;
                Normal = Vector3.Normalize(Vector3.Cross(b - a, c - a));
                Box = new Bounds(Vector3.Min(a, Vector3.Min(b, c)), Vector3.Max(a, Vector3.Max(b, c)));
            }

            internal Vector3 Closest(Vector3 point)
            {
                var ab = B - A;
                var ac = C - A;
                var ap = point - A;
                float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
                if (d1 <= 0 && d2 <= 0) return A;
                var bp = point - B;
                float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
                if (d3 >= 0 && d4 <= d3) return B;
                float vc = d1 * d4 - d3 * d2;
                if (vc <= 0 && d1 >= 0 && d3 <= 0) return A + ab * (d1 / (d1 - d3));
                var cp = point - C;
                float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
                if (d6 >= 0 && d5 <= d6) return C;
                float vb = d5 * d2 - d1 * d6;
                if (vb <= 0 && d2 >= 0 && d6 <= 0) return A + ac * (d2 / (d2 - d6));
                float va = d3 * d6 - d5 * d4;
                if (va <= 0 && d4 >= d3 && d5 >= d6)
                    return B + (C - B) * ((d4 - d3) / ((d4 - d3) + (d5 - d6)));
                return A + (ab * vb + ac * vc) / (va + vb + vc);
            }
        }

        internal readonly struct Bounds
        {
            internal readonly Vector3 Min, Max;
            internal Bounds(Vector3 min, Vector3 max) { Min = min; Max = max; }
            internal Bounds Union(Bounds other) => new Bounds(Vector3.Min(Min, other.Min), Vector3.Max(Max, other.Max));
            internal static Bounds Around(Vector3 p, float radius) =>
                new Bounds(p - new Vector3(radius), p + new Vector3(radius));
            internal bool Overlaps(Bounds other) =>
                Min.X <= other.Max.X && Max.X >= other.Min.X &&
                Min.Y <= other.Max.Y && Max.Y >= other.Min.Y &&
                Min.Z <= other.Max.Z && Max.Z >= other.Min.Z;
        }

        private sealed class Node
        {
            internal Bounds Box;
            internal int First, Count;
            internal Node Left, Right;
        }

        internal sealed class VertexNode
        {
            internal Vector3 Local;
            internal Vector3 World;
            internal Vector3 SmoothNormal;
            internal float LocalEdgeScale;
            internal int TransformIndex;
            internal bool IsOpenBoundary;
            internal bool IsMultiInstance;
            internal int[] Neighbors;
        }

        internal readonly Triangle[] Faces;
        internal readonly Matrix4x4[] WorldToLocalTransforms;
        private readonly Node root;
        private Dictionary<Vector3, List<int>> incidentFaces;
        private VertexNode[] vertexGraph;
        internal Bounds Box => root.Box;

        private AssemblyGeometry(List<Triangle> faces, List<Matrix4x4> inverseTransforms)
        {
            Faces = faces.ToArray();
            WorldToLocalTransforms = inverseTransforms.ToArray();
            root = Build(0, Faces.Length);
        }

        internal static AssemblyGeometry Read(GlbModel glb, StudioRef studio, CancellationToken cancel,
            AssemblyPose pose = null)
        {
            var parents = AutomaticLod.GlbParents(glb);
            var faces = new List<Triangle>();
            var inverseTransforms = new List<Matrix4x4>();
            float scale = (float)studio.Scale;
            int componentBase = 0;
            void AddMesh(GlbMesh mesh, Matrix4x4 transform, GlbSkin skin)
            {
                transform *= Matrix4x4.CreateScale(scale);
                float localToWorld = ScaleBound(transform);
                int transformIndex = inverseTransforms.Count;
                inverseTransforms.Add(Matrix4x4.Invert(transform, out var inv) ? inv : Matrix4x4.Identity);
                var points = new Dictionary<Vector3, int>();
                var components = new List<int>();
                int Point(Vector3 p)
                {
                    if (points.TryGetValue(p, out int index)) return index;
                    points.Add(p, index = components.Count);
                    components.Add(index);
                    return index;
                }
                int Root(int i)
                {
                    while (i != components[i])
                    {
                        components[i] = components[components[i]];
                        i = components[i];
                    }
                    return i;
                }

                var instance = new List<Triangle>();
                bool flip = transform.GetDeterminant() < 0;
                var jointTransforms = pose?.Transforms(glb, parents, skin, scale);
                foreach (var primitive in mesh.Primitives)
                {
                    cancel.ThrowIfCancellationRequested();
                    var local = new Vector3[primitive.VertexCount];
                    var world = new Vector3[local.Length];
                    for (int i = 0; i < local.Length; ++i)
                    {
                        int p = i * 3;
                        local[i] = new Vector3(primitive.Positions[p], primitive.Positions[p + 1], primitive.Positions[p + 2]);
                        world[i] = Vector3.Transform(local[i], transform);
                        if (jointTransforms != null && primitive.Joints != null && primitive.Weights != null)
                            world[i] = AssemblyPose.Deform(world[i], primitive, i, jointTransforms);
                    }
                    var indices = primitive.Indices;
                    for (int i = 0; i + 2 < indices.Length; i += 3)
                    {
                        int a = indices[i], b = indices[i + (flip ? 2 : 1)], c = indices[i + (flip ? 1 : 2)];
                        if ((uint)a >= local.Length || (uint)b >= local.Length || (uint)c >= local.Length)
                            throw new InvalidDataException("网格索引越界");
                        var area = Vector3.Cross(world[b] - world[a], world[c] - world[a]).LengthSquared();
                        if (float.IsNaN(area) || float.IsInfinity(area))
                            throw new InvalidDataException("网格包含不可用的坐标或变换");
                        if (area <= 1e-30f) continue;
                        int first = Root(Point(world[a])), second = Root(Point(world[b])), third = Root(Point(world[c]));
                        components[second] = first;
                        components[third] = first;
                        instance.Add(new Triangle(world[a], world[b], world[c], local[a], local[b], local[c], localToWorld, first, flip, transformIndex));
                    }
                }
                foreach (var t in instance)
                    faces.Add(new Triangle(t.A, t.B, t.C, t.LocalA, t.LocalB, t.LocalC, t.LocalToWorld, componentBase + Root(t.Component), t.Flipped, t.TransformIndex));
                componentBase += components.Count;
            }

            bool hasMeshNodes = false;
            for (int i = 0; i < glb.Nodes.Count; ++i)
            {
                var node = glb.Nodes[i];
                int mesh = node.Mesh ?? -1;
                if (mesh < 0 || mesh >= glb.Meshes.Count) continue;
                hasMeshNodes = true;
                if (!string.IsNullOrEmpty(studio.Innnode) &&
                    !string.Equals(studio.Innnode, node.Name, StringComparison.OrdinalIgnoreCase)) continue;
                int skin = node.Skin ?? -1;
                AddMesh(glb.Meshes[mesh], AutomaticLod.GlbWorldTransform(glb, parents, i),
                    skin >= 0 && skin < glb.Skins.Count ? glb.Skins[skin] : null);
            }
            if (!hasMeshNodes && string.IsNullOrEmpty(studio.Innnode))
                foreach (var mesh in glb.Meshes) AddMesh(mesh, Matrix4x4.Identity, null);
            if (faces.Count == 0) throw new InvalidDataException("没有可校验的三角形");
            return new AssemblyGeometry(faces, inverseTransforms);
        }

        internal VertexNode[] GetVertexGraph()
        {
            if (vertexGraph != null) return vertexGraph;
            var byLocal = new Dictionary<Vector3, int>(Faces.Length);
            var nodes = new List<VertexNode>(Faces.Length / 2);
            var normalSums = new List<Vector3>(Faces.Length / 2);
            var adj = new List<HashSet<int>>(Faces.Length / 2);
            var edgeCount = new Dictionary<long, int>(Faces.Length * 2);

            int GetOrAdd(Vector3 local, Vector3 world, int transformIndex)
            {
                if (byLocal.TryGetValue(local, out int idx))
                {
                    var n = nodes[idx];
                    if (Vector3.DistanceSquared(n.World, world) > 1e-6f) n.IsMultiInstance = true;
                    return idx;
                }
                idx = nodes.Count;
                byLocal.Add(local, idx);
                nodes.Add(new VertexNode { Local = local, World = world, TransformIndex = transformIndex });
                normalSums.Add(Vector3.Zero);
                adj.Add(new HashSet<int>());
                return idx;
            }

            void AddEdge(int u, int v)
            {
                if (u == v) return;
                adj[u].Add(v);
                adj[v].Add(u);
                long key = u < v ? ((long)u << 32) | (uint)v : ((long)v << 32) | (uint)u;
                edgeCount.TryGetValue(key, out int c);
                edgeCount[key] = c + 1;
            }

            for (int i = 0; i < Faces.Length; ++i)
            {
                var f = Faces[i];
                int ia = GetOrAdd(f.LocalA, f.A, f.TransformIndex);
                int ib = GetOrAdd(f.LocalB, f.B, f.TransformIndex);
                int ic = GetOrAdd(f.LocalC, f.C, f.TransformIndex);
                var weightedNormal = Vector3.Cross(f.B - f.A, f.C - f.A);
                normalSums[ia] += weightedNormal;
                normalSums[ib] += weightedNormal;
                normalSums[ic] += weightedNormal;
                AddEdge(ia, ib);
                AddEdge(ib, ic);
                AddEdge(ic, ia);
            }

            foreach (var kv in edgeCount)
            {
                if (kv.Value == 1)
                {
                    int u = (int)(kv.Key >> 32);
                    int v = (int)(uint)kv.Key;
                    nodes[u].IsOpenBoundary = true;
                    nodes[v].IsOpenBoundary = true;
                }
            }

            for (int i = 0; i < nodes.Count; ++i)
            {
                var sum = normalSums[i];
                float lenSq = sum.LengthSquared();
                nodes[i].SmoothNormal = lenSq > 1e-24f ? sum / (float)Math.Sqrt(lenSq) : Vector3.Zero;
                nodes[i].Neighbors = new int[adj[i].Count];
                adj[i].CopyTo(nodes[i].Neighbors);
                float edgeSum = 0;
                foreach (int nb in nodes[i].Neighbors)
                    edgeSum += Vector3.Distance(nodes[i].World, nodes[nb].World);
                nodes[i].LocalEdgeScale = nodes[i].Neighbors.Length > 0 ? edgeSum / nodes[i].Neighbors.Length : 0;
            }
            vertexGraph = nodes.ToArray();
            return vertexGraph;
        }

        private static float ScaleBound(Matrix4x4 transform)
        {
            // Bound the largest singular value. This is exact for orthogonal transform axes.
            var x = new Vector3(transform.M11, transform.M12, transform.M13);
            var y = new Vector3(transform.M21, transform.M22, transform.M23);
            var z = new Vector3(transform.M31, transform.M32, transform.M33);
            float xy = Math.Abs(Vector3.Dot(x, y)), xz = Math.Abs(Vector3.Dot(x, z)), yz = Math.Abs(Vector3.Dot(y, z));
            return (float)Math.Sqrt(Math.Max(x.LengthSquared() + xy + xz,
                Math.Max(y.LengthSquared() + xy + yz, z.LengthSquared() + xz + yz)));
        }

        private Node Build(int first, int count)
        {
            var box = Faces[first].Box;
            for (int i = first + 1; i < first + count; ++i) box = box.Union(Faces[i].Box);
            var node = new Node { Box = box, First = first, Count = count };
            if (count <= 8) return node;
            var size = box.Max - box.Min;
            int axis = size.X >= size.Y && size.X >= size.Z ? 0 : size.Y >= size.Z ? 1 : 2;
            Array.Sort(Faces, first, count, Comparer<Triangle>.Create((a, b) =>
                Axis(a.Box.Min + a.Box.Max, axis).CompareTo(Axis(b.Box.Min + b.Box.Max, axis))));
            int half = count / 2;
            node.Left = Build(first, half);
            node.Right = Build(first + half, count - half);
            return node;
        }

        private static float Axis(Vector3 v, int axis) => axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;

        internal bool LockIncidentFaces(Triangle triangle, HashSet<Vector3> locks)
        {
            if (incidentFaces == null)
            {
                incidentFaces = new Dictionary<Vector3, List<int>>();
                for (int i = 0; i < Faces.Length; ++i)
                {
                    var face = Faces[i];
                    Index(face.LocalA, i);
                    Index(face.LocalB, i);
                    Index(face.LocalC, i);
                }
            }
            void Index(Vector3 p, int index)
            {
                if (!incidentFaces.TryGetValue(p, out var faces)) incidentFaces.Add(p, faces = new List<int>());
                faces.Add(index);
            }
            bool Lock(Vector3 point)
            {
                if (!incidentFaces.TryGetValue(point, out var faces)) return false;
                foreach (int index in faces)
                {
                    locks.Add(Faces[index].LocalA);
                    locks.Add(Faces[index].LocalB);
                    locks.Add(Faces[index].LocalC);
                }
                return true;
            }
            return Lock(triangle.LocalA) | Lock(triangle.LocalB) | Lock(triangle.LocalC);
        }

        internal void Query(Bounds bounds, List<int> hits)
        {
            hits.Clear();
            Query(root, bounds, hits);
        }

        private void Query(Node node, Bounds bounds, List<int> hits)
        {
            if (!node.Box.Overlaps(bounds)) return;
            if (node.Left != null)
            {
                Query(node.Left, bounds, hits);
                Query(node.Right, bounds, hits);
            }
            else
                for (int i = node.First; i < node.First + node.Count; ++i)
                    if (Faces[i].Box.Overlaps(bounds)) hits.Add(i);
        }

        internal static bool Crossing(Triangle a, Triangle b, float epsilon, out Vector3 start, out Vector3 end)
        {
            start = end = default;
            var line = Vector3.Cross(a.Normal, b.Normal);
            var lengthSquared = line.LengthSquared();
            if (lengthSquared < 1e-12f) return false;
            bool SharesPoint(Vector3 p) => p == b.A || p == b.B || p == b.C;
            if ((SharesPoint(a.A) ? 1 : 0) + (SharesPoint(a.B) ? 1 : 0) + (SharesPoint(a.C) ? 1 : 0) >= 2)
                return false;

            line /= (float)Math.Sqrt(lengthSquared);
            if (!PlaneSlice(a, b, line, a.A, epsilon, out float fromA, out float toA, out Vector3 origin) ||
                !PlaneSlice(b, a, line, a.A, epsilon, out float fromB, out float toB, out _)) return false;
            float from = Math.Max(fromA, fromB), to = Math.Min(toA, toB);
            if (to - from <= epsilon) return false;
            float offset = Vector3.Dot(origin - a.A, line);
            start = origin + line * (from - offset);
            end = origin + line * (to - offset);
            return true;
        }

        private static bool PlaneSlice(Triangle a, Triangle b, Vector3 line, Vector3 anchor, float epsilon,
            out float from, out float to, out Vector3 origin)
        {
            float da = Vector3.Dot(a.A - b.A, b.Normal), db = Vector3.Dot(a.B - b.A, b.Normal),
                dc = Vector3.Dot(a.C - b.A, b.Normal);
            from = float.PositiveInfinity; to = float.NegativeInfinity; origin = default;
            // Require a strict transversal crossing (vertices strictly on both sides of the other plane).
            // This eliminates tangent / single-shared-vertex fan neighbors that never penetrate each other.
            if (Math.Min(Math.Min(da, db), dc) >= -epsilon || Math.Max(Math.Max(da, db), dc) <= epsilon) return false;
            float low = from, high = to;
            Vector3 point = default;
            bool hasPoint = false;
            void Add(Vector3 p)
            {
                float t = Vector3.Dot(p - anchor, line);
                if (!hasPoint || t < low) low = t;
                if (!hasPoint || t > high) high = t;
                point = p;
                hasPoint = true;
            }
            void Edge(Vector3 p, Vector3 q, float dp, float dq)
            {
                if (Math.Abs(dp) <= epsilon) Add(p);
                if ((dp < -epsilon && dq > epsilon) || (dp > epsilon && dq < -epsilon))
                    Add(Vector3.Lerp(p, q, dp / (dp - dq)));
            }
            Edge(a.A, a.B, da, db);
            Edge(a.B, a.C, db, dc);
            Edge(a.C, a.A, dc, da);
            from = low; to = high; origin = point;
            return hasPoint && high - low > epsilon;
        }
    }
}
