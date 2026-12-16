using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;

namespace LodStudio.Engine
{
    internal static class SelfTestAssemblyClipping
    {
        private static readonly CancellationToken NoCancellation = CancellationToken.None;

        private static SmdModel Shell(float height, bool coarse = false, bool skinned = false, bool drift = false)
        {
            var model = new SmdModel();
            if (skinned)
            {
                model.Bones.Add(new SmdBone { Index = 0, Name = "root" });
                model.Bones.Add(new SmdBone { Index = 1, Name = "bend", Parent = 0 });
            }
            SmdVertex Vertex(int x, int y)
            {
                var v = new SmdVertex { X = x, Y = y, Z = height + (x == 0 ? 0.8f : 0), Nz = 1,
                    U = (x + 2) / 4f, V = y / 2f };
                if (skinned)
                {
                    float w = drift && y == 2 ? 0.9f : 0;
                    v.Weights.Add(new SmdWeight { BoneIndex = 0, Weight = 1 - w });
                    if (w > 0) v.Weights.Add(new SmdWeight { BoneIndex = 1, Weight = w });
                }
                return v;
            }
            int step = coarse ? 4 : 2;
            for (int x = -2; x < 2; x += step)
            {
                var a = Vertex(x, 0);
                var b = Vertex(x + step, 0);
                var c = Vertex(x + step, 2);
                var d = Vertex(x, 2);
                model.Triangles.Add(new SmdTriangle { Material = "shell", V0 = a, V1 = b, V2 = c });
                model.Triangles.Add(new SmdTriangle { Material = "shell", V0 = a, V1 = c, V2 = d });
            }
            return model;
        }

        private static AssemblyGeometry Surface(SmdModel model, AssemblyPose pose = null)
        {
            var glb = GlbCodec.ReadBytes(SmdGlbCodec.SmdToGlb(model), "assembly fixture");
            return AssemblyGeometry.Read(glb, new StudioRef(), NoCancellation, pose);
        }

        private static bool Crosses(AssemblyGeometry a, AssemblyGeometry b, AssemblyGeometry originalA,
            AssemblyGeometry originalB, bool self = false) =>
            AssemblyClippingGuard.FindCrossing(a, b, originalA, originalB, self, 5, NoCancellation, out _, out _);

        [SelfTest("防穿模：弦高穿入固定网格、原有相交和同文件薄片")]
        public static void Geometry(SelfTestContext ctx)
        {
            var inner = Shell(0);
            var outer = Shell(0.15f);
            var reduced = Shell(0.15f, coarse: true);
            var a = Surface(inner);
            var b = Surface(outer);
            var clipped = Surface(reduced);
            ctx.Assert(!Crosses(a, b, a, b), "两层源曲面间隙 0.15");
            ctx.Assert(Crosses(a, clipped, a, b), "简化割弦穿入固定内层");
            ctx.Assert(!Crosses(a, clipped, a, clipped), "源模型中的装饰穿插应保留");

            var doubleSided = Shell(0);
            var thinSide = Shell(0.05f);
            foreach (var t in thinSide.Triangles)
                (t.V1, t.V2) = (t.V2, t.V1);
            doubleSided.Triangles.AddRange(thinSide.Triangles);
            var thinLod = Shell(0);
            thinLod.Triangles.AddRange(Shell(0.05f, coarse: true).Triangles);
            var source = Surface(doubleSided);
            var candidate = Surface(thinLod);
            ctx.Assert(!Crosses(source, source, source, source, true), "薄片两面原有间隙应保留");
            ctx.Assert(Crosses(candidate, candidate, source, source, true), "检出同文件跨岛穿模");

            // Nearly-coplanar manifold fan sharing a single vertex must not trigger false self-crossings.
            var fanA = new AssemblyGeometry.Triangle(
                new Vector3(0, 0, 0), new Vector3(1, 0, 0), new Vector3(0.5f, 1, 0.0005f),
                new Vector3(0, 0, 0), new Vector3(1, 0, 0), new Vector3(0.5f, 1, 0.0005f), 1, 0, false);
            var fanB = new AssemblyGeometry.Triangle(
                new Vector3(0, 0, 0), new Vector3(-0.5f, 1, 0.0005f), new Vector3(-1, 0, 0),
                new Vector3(0, 0, 0), new Vector3(-0.5f, 1, 0.0005f), new Vector3(-1, 0, 0), 1, 0, false);
            ctx.Assert(!AssemblyGeometry.Crossing(fanA, fanB, 1e-4f, out _, out _),
                "共单顶点的光滑邻面不应误报自穿模");

            var cli = LodStudio.Cli.CommandLine.Parse(new[] { "--batch", "--no-anti-clip", @"C:\demo\project" });
            ctx.Assert(cli.HasFlag("no-anti-clip") && cli.Paths.Count == 1 && cli.Paths[0] == @"C:\demo\project",
                "--no-anti-clip 开关不应吞掉后续路径参数");
        }

        [SelfTest("防穿模：两个骨骼的 60 度弯曲检出新增蒙皮穿模")]
        public static void Animated(SelfTestContext ctx)
        {
            var inner = Shell(0, skinned: true);
            var outer = Shell(0.15f, skinned: true);
            var drifted = Shell(0.15f, skinned: true, drift: true);
            ctx.Assert(!Crosses(Surface(inner), Surface(drifted), Surface(inner), Surface(outer)),
                "问题仅在弯曲姿势出现");
            var bend = new AssemblyPose("bend", Vector3.UnitX, -(float)Math.PI / 3, Vector3.Zero);
            var a = Surface(inner, bend);
            var b = Surface(outer, bend);
            ctx.Assert(Crosses(a, Surface(drifted, bend), a, b), "检测同一姿势下的新增穿模");
        }

        [SelfTest("防穿模：固定表情、互斥选项、前档沿用和局部硬锁回退")]
        public static void Audit(SelfTestContext ctx)
        {
            foreach (bool exclusive in new[] { false, true })
            {
                string dir = ctx.NewDir(exclusive ? "exclusive" : "co_visible");
                string face = Path.Combine(dir, "face.glb"), hair = Path.Combine(dir, "hair.glb");
                string qc = Path.Combine(dir, "main.qc");
                File.WriteAllBytes(face, SmdGlbCodec.SmdToGlb(Shell(0)));
                var original = Shell(0.1f);
                original.Triangles.AddRange(Shell(6).Triangles);
                File.WriteAllBytes(hair, SmdGlbCodec.SmdToGlb(original));
                File.WriteAllText(qc, "$modelname \"test/assembly.mdl\"\n" + (exclusive
                    ? "$bodygroup \"variants\"\n{\n studio \"face.glb\"\n studio \"hair.glb\"\n}\n"
                    : "$model \"face\" \"face.glb\" { flexfile \"expression.vta\" }\n$body \"hair\" \"hair.glb\"\n"));
                var options = new BatchRunOptions { Plan = new LodPlan(), KeepOriginalModels = "face.glb" };
                options.Plan.Levels.Add(new LodLevel(20, 0.75));
                options.Plan.Levels.Add(new LodLevel(60, 0.25));
                var plan = BatchPlanner.Build(new[] { new TaskRef(TaskKind.Qc, qc) }, dir, options,
                    NullObserver.Instance, NoCancellation);
                var model = plan.Models.Single(m => m.Path == hair);
                var jobs = model.Jobs;
                jobs[0].Destination = Path.Combine(dir, "safe.glb");
                jobs[1].Destination = Path.Combine(dir, "clipped.glb");
                var safe = Shell(0.1f);
                safe.Triangles.AddRange(Shell(6, coarse: true).Triangles);
                File.WriteAllBytes(jobs[0].Destination, SmdGlbCodec.SmdToGlb(safe));
                File.WriteAllBytes(jobs[1].Destination, SmdGlbCodec.SmdToGlb(Shell(0.1f, coarse: true)));
                var stats = new BatchStats();
                var guard = new AssemblyClippingGuard(plan, options, stats,
                    new Dictionary<string, string>(), NullObserver.Instance, NoCancellation);
                string constraints = Path.Combine(dir, "contact.lodc");
                ctx.AssertEqual(exclusive ? 0 : 1, guard.WriteConstraints(model, constraints) ? 1 : 0, "只对共显层生成约束");
                int retries = 0;
                var skipped = guard.Audit(jobs, new[] { model, model }, new[]
                {
                    new ReductionResult { Ok = true, AfterTriangles = 6 },
                    new ReductionResult { Ok = true, AfterTriangles = 2 }
                }, locks =>
                {
                    ++retries;
                    ctx.Assert(locks.ContainsKey(1) && locks[1].Count > 0, "在穿模候选中锁定局部源顶点");
                });
                ctx.Assert(exclusive ? skipped.Count == 0 : skipped.SetEquals(new[] { 1 }), "仅回退穿过固定网格的档位");
                ctx.AssertEqual(exclusive ? 0 : 2, retries, "局部重算有明确上限");
            }
        }

        [SelfTest("防穿模：丝袜与大腿类贴合层自动局部内缩消穿模，且开放边界零位移")]
        public static void LocalizedPushIn(SelfTestContext ctx)
        {
            SmdModel Tube(float radius, int sides, int rings, float z0, float z1)
            {
                var smd = new SmdModel();
                SmdVertex V(int s, int r)
                {
                    double ang = 2.0 * Math.PI * (s % sides) / sides;
                    float nx = (float)Math.Cos(ang), ny = (float)Math.Sin(ang);
                    return new SmdVertex
                    {
                        X = radius * nx, Y = radius * ny, Z = z0 + (z1 - z0) * r / rings,
                        Nx = nx, Ny = ny, Nz = 0,
                        U = s / (float)sides, V = r / (float)rings
                    };
                }
                for (int s = 0; s < sides; ++s)
                    for (int r = 0; r < rings; ++r)
                    {
                        var a = V(s, r); var b = V(s + 1, r); var c = V(s + 1, r + 1); var d = V(s, r + 1);
                        smd.Triangles.Add(new SmdTriangle { Material = "tube", V0 = a, V1 = b, V2 = c });
                        smd.Triangles.Add(new SmdTriangle { Material = "tube", V0 = a, V1 = c, V2 = d });
                    }
                return smd;
            }

            string dir = ctx.NewDir("localized_pushin");
            string thigh = Path.Combine(dir, "thigh.glb");
            string sock = Path.Combine(dir, "sock.glb");
            string qc = Path.Combine(dir, "main.qc");
            // Source: thigh (z=0..24, r=5.0), stocking covering mid-leg (z=4..20, r=5.08, 0.08 gap).
            File.WriteAllBytes(thigh, SmdGlbCodec.SmdToGlb(Tube(5.0f, 32, 6, 0f, 24f)));
            File.WriteAllBytes(sock, SmdGlbCodec.SmdToGlb(Tube(5.08f, 32, 4, 4f, 20f)));
            File.WriteAllText(qc, "$modelname \"test/stocking.mdl\"\n$body \"thigh\" \"thigh.glb\"\n$body \"sock\" \"sock.glb\"\n");

            var options = new BatchRunOptions { Plan = new LodPlan(), MinTriangles = 0, AntiClipping = true };
            options.Plan.Levels.Add(new LodLevel(40, 0.30));
            var plan = BatchPlanner.Build(new[] { new TaskRef(TaskKind.Qc, qc) }, dir, options, NullObserver.Instance, NoCancellation);
            var thighModel = plan.Models.Single(m => m.Path == thigh);
            var sockModel = plan.Models.Single(m => m.Path == sock);
            var thighJob = thighModel.Jobs[0];
            var sockJob = sockModel.Jobs[0];
            thighJob.Destination = Path.Combine(dir, "thigh_lod1.glb");
            sockJob.Destination = Path.Combine(dir, "sock_lod1.glb");

            // Simulate coarse LOD where stocking drops to 12 sides (chord midpoints dip to ~4.91 < thigh 5.0!).
            File.WriteAllBytes(thighJob.Destination, SmdGlbCodec.SmdToGlb(Tube(5.0f, 24, 6, 0f, 24f)));
            File.WriteAllBytes(sockJob.Destination, SmdGlbCodec.SmdToGlb(Tube(5.08f, 12, 4, 4f, 20f)));

            var beforeGlb = GlbCodec.Read(thighJob.Destination);
            var beforeThigh = AssemblyGeometry.Read(beforeGlb, new StudioRef(), NoCancellation);
            var beforeSock = AssemblyGeometry.Read(GlbCodec.Read(sockJob.Destination), new StudioRef(), NoCancellation);
            var baseThigh = AssemblyGeometry.Read(GlbCodec.Read(thigh), new StudioRef(), NoCancellation);
            var baseSock = AssemblyGeometry.Read(GlbCodec.Read(sock), new StudioRef(), NoCancellation);
            ctx.Assert(AssemblyClippingGuard.FindCrossing(beforeThigh, beforeSock, baseThigh, baseSock, false, 28f, NoCancellation, out _, out _),
                "修复前粗糙丝袜割弦应穿入大腿");

            var stats = new BatchStats();
            var guard = new AssemblyClippingGuard(plan, options, stats, new Dictionary<string, string>(), NullObserver.Instance, NoCancellation);
            var skipped = guard.Audit(
                new[] { thighJob, sockJob },
                new[] { thighModel, sockModel },
                new[] { new ReductionResult { Ok = true, AfterTriangles = 288 }, new ReductionResult { Ok = true, AfterTriangles = 96 } },
                _ => { });

            ctx.Assert(stats.ClippingAdjustedModels == 1 && stats.ClippingAdjustedVertices > 0, "应自动微调内层大腿顶点");
            ctx.AssertEqual(0, skipped.Count, "微调消穿模后两层均应通过校验、不回退");

            var adjustedThigh = GlbCodec.Read(thighJob.Destination);
            var afterThigh = AssemblyGeometry.Read(adjustedThigh, new StudioRef(), NoCancellation);
            var afterSock = AssemblyGeometry.Read(GlbCodec.Read(sockJob.Destination), new StudioRef(), NoCancellation);
            ctx.Assert(!AssemblyClippingGuard.FindCrossing(afterThigh, afterSock, baseThigh, baseSock, false, 28f, NoCancellation, out _, out _),
                "局部内缩后大腿与丝袜穿模必须归零");
            ctx.AssertEqual(beforeThigh.Faces.Length, afterThigh.Faces.Length, "局部内缩不得产生退化或消失面");
            var beforePrim = beforeGlb.Meshes[0].Primitives[0];
            var afterPrim = adjustedThigh.Meshes[0].Primitives[0];
            Vector3 PosOf(GlbPrimitive p, int v) => new Vector3(p.Positions[v * 3], p.Positions[v * 3 + 1], p.Positions[v * 3 + 2]);
            for (int k = 0; k + 2 < beforePrim.Indices.Length; k += 3)
            {
                int a = beforePrim.Indices[k], b = beforePrim.Indices[k + 1], c = beforePrim.Indices[k + 2];
                var n0 = Vector3.Normalize(Vector3.Cross(PosOf(beforePrim, b) - PosOf(beforePrim, a), PosOf(beforePrim, c) - PosOf(beforePrim, a)));
                var n1 = Vector3.Normalize(Vector3.Cross(PosOf(afterPrim, b) - PosOf(afterPrim, a), PosOf(afterPrim, c) - PosOf(afterPrim, a)));
                ctx.Assert(Vector3.Dot(n0, n1) > 0.65f, "局部内缩不得导致三角面翻转或尖刺畸变");
            }
            bool sawShrunkInterior = false;
            foreach (var prim in adjustedThigh.Meshes.SelectMany(m => m.Primitives))
            {
                for (int i = 0; i < prim.VertexCount; ++i)
                {
                    float x = prim.Positions[i * 3], y = prim.Positions[i * 3 + 1], z = prim.Positions[i * 3 + 2];
                    float r = (float)Math.Sqrt(x * x + y * y);
                    if (z <= 0.01f || z >= 23.99f)
                        ctx.Assert(Math.Abs(r - 5.0f) < 1e-4f, "开放边界顶点必须保持零位移，防止接缝撕裂");
                    else if (z >= 4f && z <= 20f && r < 4.91f)
                        sawShrunkInterior = true;
                }
            }
            ctx.Assert(sawShrunkInterior, "大腿中段被丝袜覆盖的顶点应内缩至丝袜割弦内侧");

            // Non-intersecting close layers (gap 0.08, no crossings) must move ZERO vertices.
            string dirClean = ctx.NewDir("localized_pushin_clean");
            string cleanThigh = Path.Combine(dirClean, "thigh.glb");
            string cleanSock = Path.Combine(dirClean, "sock.glb");
            string cleanQc = Path.Combine(dirClean, "main.qc");
            File.WriteAllBytes(cleanThigh, SmdGlbCodec.SmdToGlb(Tube(5.0f, 32, 6, 0f, 24f)));
            File.WriteAllBytes(cleanSock, SmdGlbCodec.SmdToGlb(Tube(5.08f, 32, 4, 4f, 20f)));
            File.WriteAllText(cleanQc, "$modelname \"test/stocking_clean.mdl\"\n$body \"thigh\" \"thigh.glb\"\n$body \"sock\" \"sock.glb\"\n");
            var cleanPlan = BatchPlanner.Build(new[] { new TaskRef(TaskKind.Qc, cleanQc) }, dirClean, options, NullObserver.Instance, NoCancellation);
            var cleanThighModel = cleanPlan.Models.Single(m => m.Path == cleanThigh);
            var cleanSockModel = cleanPlan.Models.Single(m => m.Path == cleanSock);
            var cleanThighJob = cleanThighModel.Jobs[0];
            var cleanSockJob = cleanSockModel.Jobs[0];
            cleanThighJob.Destination = Path.Combine(dirClean, "thigh_lod1.glb");
            cleanSockJob.Destination = Path.Combine(dirClean, "sock_lod1.glb");
            // Both LODs stay 32-sided (or 28-sided sock, chord midpoint = 5.08*cos(pi/28)=5.048 > 5.0 -> 0 crossings).
            File.WriteAllBytes(cleanThighJob.Destination, SmdGlbCodec.SmdToGlb(Tube(5.0f, 28, 6, 0f, 24f)));
            File.WriteAllBytes(cleanSockJob.Destination, SmdGlbCodec.SmdToGlb(Tube(5.08f, 28, 4, 4f, 20f)));

            var cleanStats = new BatchStats();
            var cleanGuard = new AssemblyClippingGuard(cleanPlan, options, cleanStats, new Dictionary<string, string>(), NullObserver.Instance, NoCancellation);
            var cleanSkipped = cleanGuard.Audit(
                new[] { cleanThighJob, cleanSockJob },
                new[] { cleanThighModel, cleanSockModel },
                new[] { new ReductionResult { Ok = true, AfterTriangles = 336 }, new ReductionResult { Ok = true, AfterTriangles = 224 } },
                _ => { });
            ctx.AssertEqual(0, cleanSkipped.Count, "未相交的贴合层应直接通过");
            ctx.AssertEqual(0, cleanStats.ClippingAdjustedModels, "未发生穿模相交的贴合层不得微调模型");
            ctx.AssertEqual(0, cleanStats.ClippingAdjustedVertices, "未发生穿模相交的贴合层必须保持零顶点内缩");
        }
    }
}
