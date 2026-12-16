using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace LodStudio.Engine
{
    // Synthetic LBS poses expose changes around blended joints without requiring a QC animation clip.
    internal sealed class AssemblyPose
    {
        private readonly string bone;
        private readonly Matrix4x4 rotation;
        private readonly Vector3 proxyPivot;

        internal AssemblyPose(string bone, Vector3 axis, float radians, Vector3 proxyPivot)
        {
            this.bone = bone;
            rotation = Matrix4x4.CreateFromAxisAngle(axis, radians);
            this.proxyPivot = proxyPivot;
        }

        internal static IEnumerable<AssemblyPose> Pick(IEnumerable<(GlbModel Model, StudioRef Studio)> inputs)
        {
            var joints = new Dictionary<string, (float Score, Vector3 Sum)>(StringComparer.OrdinalIgnoreCase);
            foreach (var input in inputs)
            {
                var glb = input.Model;
                var parents = AutomaticLod.GlbParents(glb);
                for (int n = 0; n < glb.Nodes.Count; ++n)
                {
                    var node = glb.Nodes[n];
                    int mesh = node.Mesh ?? -1, skinIndex = node.Skin ?? -1;
                    if ((uint)mesh >= glb.Meshes.Count || (uint)skinIndex >= glb.Skins.Count) continue;
                    if (!string.IsNullOrEmpty(input.Studio.Innnode) &&
                        !string.Equals(input.Studio.Innnode, node.Name, StringComparison.OrdinalIgnoreCase)) continue;
                    var transform = AutomaticLod.GlbWorldTransform(glb, parents, n) *
                        Matrix4x4.CreateScale((float)input.Studio.Scale);
                    var skin = glb.Skins[skinIndex];
                    foreach (var p in glb.Meshes[mesh].Primitives)
                    {
                        if (p.Joints == null || p.Weights == null) continue;
                        for (int i = 0; i < p.VertexCount; ++i)
                            for (int k = 0; k < 4; ++k)
                            {
                                int offset = i * 4 + k;
                                float w = p.Weights[offset];
                                if (w <= 0.15f || w >= 0.85f || p.Joints[offset] >= skin.Joints.Length) continue;
                                int joint = skin.Joints[p.Joints[offset]];
                                if (joint < 0 || joint >= parents.Length || parents[joint] < 0) continue;
                                string name = glb.Nodes[joint].Name;
                                if (string.IsNullOrWhiteSpace(name)) continue;
                                float score = w * (1 - w);
                                var point = Vector3.Transform(new Vector3(p.Positions[i * 3], p.Positions[i * 3 + 1],
                                    p.Positions[i * 3 + 2]), transform);
                                joints.TryGetValue(name, out var sum);
                                joints[name] = (sum.Score + score, sum.Sum + point * score);
                            }
                    }
                }
            }
            foreach (var joint in joints.OrderByDescending(x => x.Value.Score).ThenBy(x => x.Key, StringComparer.Ordinal).Take(3))
            {
                var pivot = joint.Value.Sum / joint.Value.Score;
                yield return new AssemblyPose(joint.Key, Vector3.UnitX, (float)Math.PI / 4, pivot);
                yield return new AssemblyPose(joint.Key, Vector3.UnitY, -(float)Math.PI / 4, pivot);
            }
        }

        internal bool Affects(GlbModel glb, StudioRef studio)
        {
            int target = glb.Nodes.FindIndex(node => string.Equals(node.Name, bone, StringComparison.OrdinalIgnoreCase));
            if (target < 0) return false;
            var parents = AutomaticLod.GlbParents(glb);
            var affectedNodes = new HashSet<int>();
            for (int n = 0; n < glb.Nodes.Count; ++n)
                for (int cur = n, depth = 0; cur >= 0 && cur < parents.Length && depth < parents.Length; cur = parents[cur], ++depth)
                    if (cur == target) { affectedNodes.Add(n); break; }
            for (int n = 0; n < glb.Nodes.Count; ++n)
            {
                var node = glb.Nodes[n];
                int mesh = node.Mesh ?? -1, skinIndex = node.Skin ?? -1;
                if ((uint)mesh >= glb.Meshes.Count || (uint)skinIndex >= glb.Skins.Count) continue;
                if (!string.IsNullOrEmpty(studio.Innnode) &&
                    !string.Equals(studio.Innnode, node.Name, StringComparison.OrdinalIgnoreCase)) continue;
                var skin = glb.Skins[skinIndex];
                var affectedJoints = new HashSet<int>();
                for (int j = 0; j < skin.Joints.Length; ++j)
                    if (affectedNodes.Contains(skin.Joints[j])) affectedJoints.Add(j);
                if (affectedJoints.Count == 0) continue;
                foreach (var p in glb.Meshes[mesh].Primitives)
                {
                    if (p.Joints == null || p.Weights == null) continue;
                    for (int i = 0; i < p.Weights.Length; ++i)
                        if (p.Weights[i] > 0.01f && affectedJoints.Contains(p.Joints[i])) return true;
                }
            }
            return false;
        }

        internal Matrix4x4[] Transforms(GlbModel glb, int[] parents, GlbSkin skin, float scale)
        {
            if (skin == null) return null;
            int target = glb.Nodes.FindIndex(node => string.Equals(node.Name, bone, StringComparison.OrdinalIgnoreCase));
            if (target < 0) return null;
            var bind = AutomaticLod.GlbWorldTransform(glb, parents, target);
            // SMD and DMX proxies intentionally carry an identity bind skeleton.
            var pivot = bind == Matrix4x4.Identity ? proxyPivot : bind.Translation * scale;
            var bend = Matrix4x4.CreateTranslation(-pivot) * rotation * Matrix4x4.CreateTranslation(pivot);
            var transforms = new Matrix4x4[skin.Joints.Length];
            for (int j = 0; j < transforms.Length; ++j)
            {
                transforms[j] = Matrix4x4.Identity;
                for (int n = skin.Joints[j], depth = 0; n >= 0 && n < parents.Length && depth < parents.Length; n = parents[n], ++depth)
                {
                    if (n != target) continue;
                    transforms[j] = bend;
                    break;
                }
            }
            return transforms;
        }

        internal static Vector3 Deform(Vector3 point, GlbPrimitive primitive, int vertex, Matrix4x4[] transforms)
        {
            var result = Vector3.Zero;
            float total = 0;
            for (int i = vertex * 4; i < vertex * 4 + 4; ++i)
            {
                float weight = primitive.Weights[i];
                int joint = primitive.Joints[i];
                if (weight <= 0 || joint >= transforms.Length) continue;
                result += Vector3.Transform(point, transforms[joint]) * weight;
                total += weight;
            }
            return total > 0 ? result / total : point;
        }
    }
}
