using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;

namespace LodStudio.Engine
{
    /// <summary>
    /// 在 GLB 的原始 BIN chunk 上原位应用局部顶点位置微调，并更新对应 POSITION accessor 的 min/max。
    /// 按唯一局部位置键匹配，保证 UV/法线拆分缝处的重合顶点同步位移、绝不撕裂；
    /// 蒙皮、权重、UV、材质、贴图与节点树保持原字节不变。
    /// </summary>
    internal static class GlbVertexOffsetter
    {
        internal static int ApplyInPlace(string glbPath, IReadOnlyDictionary<Vector3, Vector3> localOffsets)
        {
            if (string.IsNullOrEmpty(glbPath) || localOffsets == null || localOffsets.Count == 0) return 0;
            byte[] source = FileUtil.ReadAllBytesShared(glbPath);
            int moved = Apply(source, localOffsets, glbPath, out byte[] updated);
            if (moved > 0 && updated != null)
                FileUtil.WriteAtomic(glbPath, updated);
            return moved;
        }

        internal static int Apply(byte[] source, IReadOnlyDictionary<Vector3, Vector3> localOffsets,
            string displayName, out byte[] updated)
        {
            updated = null;
            if (source == null || localOffsets == null || localOffsets.Count == 0) return 0;

            var container = GlbJson.SplitGlb(source, displayName);
            var root = container.Root;
            var meshes = GlbJson.Arr(root, "meshes");
            var accessors = GlbJson.Arr(root, "accessors");
            if (meshes == null || accessors == null || container.Bin == null) return 0;

            var positionAccessors = new HashSet<int>();
            foreach (object meshObj in meshes)
            {
                var primitives = GlbJson.Arr(GlbJson.ObjOf(meshObj), "primitives");
                if (primitives == null) continue;
                foreach (object primObj in primitives)
                {
                    var attrs = GlbJson.Obj(GlbJson.ObjOf(primObj), "attributes");
                    int posIndex = GlbJson.Int(attrs, "POSITION", -1);
                    if (posIndex >= 0) positionAccessors.Add(posIndex);
                }
            }
            if (positionAccessors.Count == 0) return 0;

            byte[] bin = container.Bin;
            int movedVertices = 0;

            foreach (int accIndex in positionAccessors)
            {
                var info = GlbJson.ReadAccessorInfo(root, accIndex, displayName);
                if (info.ComponentType != GlbJson.ComponentFloat || info.Components != 3 || info.BufferView < 0 || info.Count <= 0)
                    continue;
                var view = GlbJson.ReadViewInfo(root, info.BufferView, displayName);
                int stride = view.ByteStride > 0 ? view.ByteStride : 12;
                if (stride < 12) continue;
                long baseOffset = (long)view.Offset + info.ByteOffset;
                long lastEnd = baseOffset + (long)(info.Count - 1) * stride + 12;
                if (baseOffset < 0 || lastEnd > bin.Length) continue;

                float minX = float.PositiveInfinity, minY = float.PositiveInfinity, minZ = float.PositiveInfinity;
                float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity, maxZ = float.NegativeInfinity;
                bool accessorChanged = false;

                for (int i = 0; i < info.Count; ++i)
                {
                    int off = (int)(baseOffset + (long)i * stride);
                    float x = BitConverter.ToSingle(bin, off);
                    float y = BitConverter.ToSingle(bin, off + 4);
                    float z = BitConverter.ToSingle(bin, off + 8);
                    var key = new Vector3(x, y, z);
                    if (localOffsets.TryGetValue(key, out var delta) && delta != Vector3.Zero)
                    {
                        float nx = x + delta.X, ny = y + delta.Y, nz = z + delta.Z;
                        if (!float.IsNaN(nx) && !float.IsInfinity(nx) &&
                            !float.IsNaN(ny) && !float.IsInfinity(ny) &&
                            !float.IsNaN(nz) && !float.IsInfinity(nz))
                        {
                            WriteFloat(bin, off, nx);
                            WriteFloat(bin, off + 4, ny);
                            WriteFloat(bin, off + 8, nz);
                            x = nx; y = ny; z = nz;
                            accessorChanged = true;
                            movedVertices++;
                        }
                    }
                    if (x < minX) minX = x; if (x > maxX) maxX = x;
                    if (y < minY) minY = y; if (y > maxY) maxY = y;
                    if (z < minZ) minZ = z; if (z > maxZ) maxZ = z;
                }

                if (accessorChanged)
                {
                    var accObj = accessors[accIndex] as Dictionary<string, object>;
                    if (accObj != null)
                    {
                        accObj["min"] = new List<object> { (double)minX, (double)minY, (double)minZ };
                        accObj["max"] = new List<object> { (double)maxX, (double)maxY, (double)maxZ };
                    }
                }
            }

            if (movedVertices == 0) return 0;
            var sb = new StringBuilder(container.JsonText.Length + 64);
            WriteJsonValue(sb, root);
            byte[] jsonBytes = Encoding.UTF8.GetBytes(sb.ToString());
            updated = GlbJson.PackGlb(jsonBytes, bin);
            return movedVertices;
        }

        private static void WriteJsonValue(StringBuilder sb, object value)
        {
            if (value == null) { sb.Append("null"); return; }
            if (value is bool b) { sb.Append(b ? "true" : "false"); return; }
            if (value is string s) { sb.Append(Json.Escape(s)); return; }
            if (value is double d)
            {
                if (double.IsNaN(d) || double.IsInfinity(d)) sb.Append('0');
                else if (d == Math.Truncate(d) && d >= -9007199254740992.0 && d <= 9007199254740992.0)
                    sb.Append(((long)d).ToString(System.Globalization.CultureInfo.InvariantCulture));
                else
                    sb.Append(d.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
                return;
            }
            if (value is float f)
            {
                sb.Append(float.IsNaN(f) || float.IsInfinity(f) ? "0" : f.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
                return;
            }
            if (value is int i) { sb.Append(i.ToString(System.Globalization.CultureInfo.InvariantCulture)); return; }
            if (value is long l) { sb.Append(l.ToString(System.Globalization.CultureInfo.InvariantCulture)); return; }
            if (value is Dictionary<string, object> dict)
            {
                sb.Append('{');
                bool first = true;
                foreach (var kv in dict)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append(Json.Escape(kv.Key)).Append(':');
                    WriteJsonValue(sb, kv.Value);
                }
                sb.Append('}');
                return;
            }
            if (value is List<object> list)
            {
                sb.Append('[');
                for (int idx = 0; idx < list.Count; ++idx)
                {
                    if (idx > 0) sb.Append(',');
                    WriteJsonValue(sb, list[idx]);
                }
                sb.Append(']');
                return;
            }
            sb.Append(Json.Escape(value.ToString()));
        }

        private static void WriteFloat(byte[] buffer, int offset, float value)
        {
            byte[] bytes = BitConverter.GetBytes(value);
            buffer[offset] = bytes[0];
            buffer[offset + 1] = bytes[1];
            buffer[offset + 2] = bytes[2];
            buffer[offset + 3] = bytes[3];
        }
    }
}
