using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using static LodStudio.Engine.AssemblyGeometry;

namespace LodStudio.Engine
{
    internal sealed class AssemblyClippingGuard
    {
        private sealed class Member
        {
            internal StudioRef Studio;
            internal PlannedModel Model;
            internal GlbModel Original;
            internal AssemblyGeometry Baseline;
            internal bool CanReplace;
            internal bool CanOffset => CanReplace && Model != null && Model.DmxSource == null;
        }

        private readonly struct LayeredPair
        {
            internal readonly int Inner;
            internal readonly int Outer;
            internal LayeredPair(int inner, int outer) { Inner = inner; Outer = outer; }
        }

        private sealed class Assembly
        {
            internal BatchQcPlan Qc;
            internal Member[] Members;
            internal LayeredPair[] LayeredPairs;
            internal float Extent;
        }

        private struct Constraint
        {
            internal float Inward, Outward;
            internal bool Locked;
        }

        private readonly List<Assembly> assemblies = new List<Assembly>();
        private readonly Dictionary<PlannedModel, Dictionary<Vector3, Constraint>> constraints =
            new Dictionary<PlannedModel, Dictionary<Vector3, Constraint>>();
        private readonly object constraintLock = new object();
        private readonly BatchRunOptions options;
        private readonly BatchStats stats;
        private readonly IBatchObserver observer;
        private readonly CancellationToken cancel;

        internal AssemblyClippingGuard(BatchPlan plan, BatchRunOptions options, BatchStats stats,
            IReadOnlyDictionary<string, string> proxies, IBatchObserver observer, CancellationToken cancel)
        {
            this.options = options;
            this.stats = stats;
            this.observer = observer;
            this.cancel = cancel;
            var models = plan.Models.ToDictionary(m => m.Path, StringComparer.OrdinalIgnoreCase);
            var originals = new ConcurrentDictionary<string, GlbModel>(StringComparer.OrdinalIgnoreCase);

            // Preload unique source models in parallel for fast assembly setup.
            var uniqueStudios = plan.QcPlans
                .Where(q => q.Action == BatchQcAction.Process && q.Info != null)
                .SelectMany(q => q.Info.Studios)
                .Where(s => s.Exists && s.ResolvedPath != null)
                .GroupBy(s => s.ResolvedPath, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToArray();

            var readErrors = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Parallel.ForEach(uniqueStudios, new ParallelOptions { CancellationToken = cancel }, studio =>
            {
                models.TryGetValue(studio.ResolvedPath, out var model);
                try
                {
                    string ext = Path.GetExtension(studio.ResolvedPath);
                    GlbModel glb;
                    if (proxies.TryGetValue(studio.ResolvedPath, out var proxy))
                        glb = GlbCodec.ReadGeometryOnly(proxy);
                    else if (string.Equals(ext, ".smd", StringComparison.OrdinalIgnoreCase))
                        glb = GlbCodec.ReadBytes(SmdGlbCodec.SmdToGlb(model?.SmdSource ??
                            SmdCodec.Parse(studio.ResolvedPath)), studio.Name);
                    else if (string.Equals(ext, ".dmx", StringComparison.OrdinalIgnoreCase))
                        glb = GlbCodec.ReadBytes((model?.DmxSource ??
                            DmxLodSource.Read(studio.ResolvedPath, allowMorph: true)).CreateProxy(), studio.Name);
                    else
                        glb = GlbCodec.ReadGeometryOnly(studio.ResolvedPath);
                    originals[studio.ResolvedPath] = glb;
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    readErrors[studio.ResolvedPath] = ex.Message;
                }
            });

            foreach (var qc in plan.QcPlans.Where(q => q.Action == BatchQcAction.Process && q.Info != null))
            {
                bool skipMain = options.SkipMainModel && (options.SkipMainQcPaths == null ||
                    options.SkipMainQcPaths.Any(p => string.Equals(FileUtil.Normalize(p), FileUtil.Normalize(qc.QcPath),
                        StringComparison.OrdinalIgnoreCase)));
                var members = new List<Member>();
                foreach (var studio in qc.Info.Studios.Where(s => s.Exists && s.ResolvedPath != null))
                {
                    cancel.ThrowIfCancellationRequested();
                    var member = new Member { Studio = studio };
                    members.Add(member);
                    if (models.TryGetValue(studio.ResolvedPath, out var model))
                    {
                        member.Model = model;
                        member.CanReplace = !(skipMain && studio.IsMainModel) &&
                            QcPathResolver.IneligibleReason(studio) == null && model.Jobs.Count > 0;
                    }
                    if (originals.TryGetValue(studio.ResolvedPath, out var glb))
                    {
                        member.Original = glb;
                    }
                    else
                    {
                        readErrors.TryGetValue(studio.ResolvedPath, out string err);
                        stats.ClippingUncheckedModels++;
                        observer.Log(LogLevel.Warn, studio.Name + "：无法读取防穿模基线，共显部件将保留已校验网格（" + (err ?? "读取失败") + "）");
                    }
                }
                if (!members.Any(m => m.CanReplace)) continue;

                // Build bind-pose BVHs in parallel.
                var uncheckedCount = 0;
                Parallel.ForEach(members.Where(m => m.Original != null), new ParallelOptions { CancellationToken = cancel }, m =>
                {
                    try
                    {
                        m.Baseline = Read(m.Original, m.Studio, cancel);
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException))
                    {
                        Interlocked.Increment(ref uncheckedCount);
                        observer.Log(LogLevel.Warn, m.Studio.Name + "：无法构建防穿模基线（" + ex.Message + "）");
                    }
                });
                stats.ClippingUncheckedModels += uncheckedCount;

                var readable = members.Where(m => m.Baseline != null).ToArray();
                if (readable.Length == 0)
                {
                    assemblies.Add(new Assembly { Qc = qc, Members = members.ToArray(), LayeredPairs = Array.Empty<LayeredPair>() });
                    continue;
                }
                var bounds = readable.Select(m => m.Baseline.Box).Aggregate((a, b) => a.Union(b));
                float extent = (bounds.Max - bounds.Min).Length();
                var memberArray = members.ToArray();

                // Classify coaxial layered pairs (Inner -> Outer) and build .lodc constraints ONLY against
                // immovable obstacles (or for DMX meshes that cannot be vertex-offset), so movable GLB/SMD
                // garments reduce at full speed without choking gltfpack.
                var pairsToCheck = new List<(int I, int J)>();
                for (int i = 0; i < memberArray.Length; ++i)
                {
                    if (memberArray[i].Baseline == null) continue;
                    for (int j = i + 1; j < memberArray.Length; ++j)
                    {
                        if (memberArray[j].Baseline == null || !CoVisible(memberArray[i].Studio, memberArray[j].Studio)) continue;
                        if (!memberArray[i].CanReplace && !memberArray[j].CanReplace) continue;
                        var pad = new Vector3(extent * 0.012f);
                        var boxA = new Bounds(memberArray[i].Baseline.Box.Min - pad, memberArray[i].Baseline.Box.Max + pad);
                        if (!boxA.Overlaps(memberArray[j].Baseline.Box)) continue;
                        pairsToCheck.Add((i, j));
                    }
                }

                // Pre-build vertex graphs in parallel for participating members.
                var activeIndices = new HashSet<int>();
                foreach (var pair in pairsToCheck) { activeIndices.Add(pair.I); activeIndices.Add(pair.J); }
                Parallel.ForEach(activeIndices, new ParallelOptions { CancellationToken = cancel }, idx =>
                {
                    memberArray[idx].Baseline.GetVertexGraph();
                });

                var layeredBag = new ConcurrentBag<LayeredPair>();
                Parallel.ForEach(pairsToCheck, new ParallelOptions { CancellationToken = cancel }, pair =>
                {
                    var a = memberArray[pair.I];
                    var b = memberArray[pair.J];
                    var classified = ClassifyLayerPair(a.Baseline, b.Baseline, pair.I, pair.J, extent, cancel);
                    if (classified.HasValue) layeredBag.Add(classified.Value);

                    // Emit pre-reduction .lodc bounds only when opposing layer is fixed or source is DMX.
                    if (a.CanReplace && (!b.CanReplace || !a.CanOffset))
                        BoundClearance(a, b, extent);
                    if (b.CanReplace && (!a.CanReplace || !b.CanOffset))
                        BoundClearance(b, a, extent);
                });

                assemblies.Add(new Assembly
                {
                    Qc = qc,
                    Members = memberArray,
                    LayeredPairs = layeredBag.OrderBy(p => p.Inner).ThenBy(p => p.Outer).ToArray(),
                    Extent = extent
                });
            }
        }

        internal static bool CoVisible(StudioRef a, StudioRef b) =>
            !a.IsBodygroupVariant || !b.IsBodygroupVariant || a.BodygroupIndex != b.BodygroupIndex;

        private Dictionary<Vector3, Constraint> Constraints(PlannedModel model)
        {
            lock (constraintLock)
            {
                if (!constraints.TryGetValue(model, out var values))
                    constraints.Add(model, values = new Dictionary<Vector3, Constraint>());
                return values;
            }
        }

        private static LayeredPair? ClassifyLayerPair(AssemblyGeometry a, AssemblyGeometry b,
            int indexA, int indexB, float extent, CancellationToken cancel)
        {
            var graphA = a.GetVertexGraph();
            if (graphA.Length == 0) return null;
            float radius = extent * 0.008f;
            float minGap = extent * 0.0002f;
            float radiusSq = radius * radius;
            int step = Math.Max(1, graphA.Length / 2000);
            int aInsideB = 0, aOutsideB = 0;
            var hits = new List<int>();

            for (int i = 0; i < graphA.Length; i += step)
            {
                if ((i & 255) == 0) cancel.ThrowIfCancellationRequested();
                var v = graphA[i];
                if (v.SmoothNormal == Vector3.Zero) continue;
                b.Query(Bounds.Around(v.World, radius), hits);
                if (hits.Count == 0) continue;
                float bestSq = radiusSq;
                float bestSigned = 0;
                foreach (int fi in hits)
                {
                    var face = b.Faces[fi];
                    if (Vector3.Dot(v.SmoothNormal, face.Normal) < 0.55f) continue;
                    var closest = face.Closest(v.World);
                    var delta = closest - v.World;
                    float distSq = delta.LengthSquared();
                    if (distSq >= bestSq) continue;
                    float signed = Vector3.Dot(delta, face.Normal);
                    if (Math.Abs(signed) <= minGap || signed * signed < distSq * 0.25f) continue;
                    bestSq = distSq;
                    bestSigned = signed;
                }
                if (bestSigned > 0) aInsideB++;
                else if (bestSigned < 0) aOutsideB++;
            }

            int total = aInsideB + aOutsideB;
            if (total < 4) return null;
            if (aInsideB >= total * 0.60f) return new LayeredPair(indexA, indexB);
            if (aOutsideB >= total * 0.60f) return new LayeredPair(indexB, indexA);
            return null;
        }

        private void BoundClearance(Member a, Member b, float extent)
        {
            var source = a.Baseline;
            var obstacle = b.Baseline;
            float radius = extent * 0.015f, minimum = extent * 0.0002f;
            if (!new Bounds(source.Box.Min - new Vector3(radius), source.Box.Max + new Vector3(radius))
                .Overlaps(obstacle.Box)) return;

            var graph = source.GetVertexGraph();
            // Build quick per-local-position scale/flip metadata from faces.
            var scaleMap = new Dictionary<Vector3, (float Scale, bool Flipped)>(graph.Length);
            foreach (var face in source.Faces)
            {
                if (!scaleMap.ContainsKey(face.LocalA)) scaleMap[face.LocalA] = (face.LocalToWorld, face.Flipped);
                if (!scaleMap.ContainsKey(face.LocalB)) scaleMap[face.LocalB] = (face.LocalToWorld, face.Flipped);
                if (!scaleMap.ContainsKey(face.LocalC)) scaleMap[face.LocalC] = (face.LocalToWorld, face.Flipped);
            }

            var hits = new List<int>();
            var localConstraints = new List<(Vector3 Key, float Inward, float Outward)>();
            for (int vi = 0; vi < graph.Length; ++vi)
            {
                if ((vi & 255) == 0) cancel.ThrowIfCancellationRequested();
                var v = graph[vi];
                if (v.SmoothNormal == Vector3.Zero) continue;
                obstacle.Query(Bounds.Around(v.World, radius), hits);
                if (hits.Count == 0) continue;

                float bestInward = radius * radius, bestOutward = radius * radius;
                float inwardDist = 0, outwardDist = 0;
                foreach (int fi in hits)
                {
                    var other = obstacle.Faces[fi];
                    if (Math.Abs(Vector3.Dot(v.SmoothNormal, other.Normal)) < 0.4f) continue;
                    var delta = other.Closest(v.World) - v.World;
                    float distance = delta.LengthSquared();
                    float signed = Vector3.Dot(delta, v.SmoothNormal);
                    float absSigned = Math.Abs(signed);
                    if (absSigned <= minimum || signed * signed < distance * 0.36f) continue;
                    bool flipped = scaleMap.TryGetValue(v.Local, out var meta) && meta.Flipped;
                    bool outward = flipped ? signed < 0 : signed > 0;
                    if (outward)
                    {
                        if (distance < bestOutward) { bestOutward = distance; outwardDist = absSigned; }
                    }
                    else
                    {
                        if (distance < bestInward) { bestInward = distance; inwardDist = absSigned; }
                    }
                }
                if (inwardDist == 0 && outwardDist == 0) continue;
                float localToWorld = scaleMap.TryGetValue(v.Local, out var m) && m.Scale > 0 ? m.Scale : 1f;
                float factor = (b.CanReplace ? 0.45f : 0.65f) / localToWorld;
                localConstraints.Add((v.Local,
                    inwardDist > 0 ? inwardDist * factor : float.PositiveInfinity,
                    outwardDist > 0 ? outwardDist * factor : float.PositiveInfinity));
            }

            if (localConstraints.Count == 0) return;
            lock (constraintLock)
            {
                if (!constraints.TryGetValue(a.Model, out var values))
                    constraints.Add(a.Model, values = new Dictionary<Vector3, Constraint>());
                foreach (var item in localConstraints)
                {
                    if (!values.TryGetValue(item.Key, out var value))
                        value.Inward = value.Outward = float.PositiveInfinity;
                    value.Inward = Math.Min(value.Inward, item.Inward);
                    value.Outward = Math.Min(value.Outward, item.Outward);
                    values[item.Key] = value;
                }
            }
        }

        internal bool WriteConstraints(PlannedModel model, string path, HashSet<Vector3> locks = null)
        {
            var values = Constraints(model);
            if (values.Count == 0 && (locks == null || locks.Count == 0)) return false;
            using (var writer = new BinaryWriter(File.Create(path)))
            {
                writer.Write(0x43444f4cu); // LODC
                writer.Write(1u);
                writer.Write(values.Count + (locks?.Count(p => !values.ContainsKey(p)) ?? 0));
                void Record(Vector3 position, Constraint c)
                {
                    writer.Write(position.X); writer.Write(position.Y); writer.Write(position.Z);
                    writer.Write(c.Inward); writer.Write(c.Outward); writer.Write(c.Locked ? 1u : 0u);
                }
                foreach (var kv in values)
                {
                    var c = kv.Value;
                    c.Locked = locks?.Contains(kv.Key) == true;
                    Record(kv.Key, c);
                }
                if (locks != null)
                    foreach (var point in locks.Where(p => !values.ContainsKey(p)))
                        Record(point, new Constraint { Inward = float.PositiveInfinity, Outward = float.PositiveInfinity, Locked = true });
            }
            return true;
        }

        internal HashSet<int> Audit(IReadOnlyList<ReductionJob> jobs, IReadOnlyList<PlannedModel> owners,
            IReadOnlyList<ReductionResult> results, Action<Dictionary<int, HashSet<Vector3>>> retry)
        {
            var withheld = new HashSet<int>();
            var previous = new Dictionary<PlannedModel, int>();
            var active = new Dictionary<Member, (int Index, AssemblyGeometry Surface)>();
            bool Eligible(int i) => results[i]?.Ok == true && File.Exists(jobs[i].Destination) &&
                results[i].AfterTriangles < (previous.TryGetValue(owners[i], out int count) ? count : owners[i].Triangles);

            var baselineCache = new ConcurrentDictionary<(AssemblyGeometry A, AssemblyGeometry B, bool Self), BaselineIndex>();
            var adjustedJobs = new HashSet<int>();

            foreach (var level in Enumerable.Range(0, jobs.Count).Where(i => !jobs[i].ShadowMode).GroupBy(i => jobs[i].Level).OrderBy(g => g.Key))
            {
                cancel.ThrowIfCancellationRequested();
                var changes = level.Where(Eligible).ToDictionary(i => owners[i]);
                var glbs = new ConcurrentDictionary<int, GlbModel>();
                var prepared = new ConcurrentDictionary<Member, (string Path, AssemblyGeometry Surface)>();
                var clearPairs = new HashSet<(AssemblyGeometry A, AssemblyGeometry B)>();

                for (int pass = 0; changes.Count > 0; ++pass)
                {
                    cancel.ThrowIfCancellationRequested();

                    // Load newly-produced candidate GLBs in parallel.
                    var toLoad = new List<(Member M, int Job, string Path)>();
                    var seenMembers = new HashSet<Member>();
                    foreach (var assembly in assemblies)
                    {
                        if (level.Key > assembly.Qc.Levels?.Count) continue;
                        foreach (var m in assembly.Members)
                        {
                            if (!m.CanReplace || !changes.TryGetValue(m.Model, out int job) ||
                                !assembly.Qc.CanReplaceAtLevel(m.Model, level.Key, options)) continue;
                            if (!seenMembers.Add(m)) continue;
                            string path = jobs[job].Destination;
                            if (!prepared.TryGetValue(m, out var cached) || cached.Path != path)
                                toLoad.Add((m, job, path));
                        }
                    }

                    Parallel.ForEach(toLoad, new ParallelOptions { CancellationToken = cancel }, item =>
                    {
                        try
                        {
                            if (item.M.Baseline == null) throw new InvalidDataException("没有源网格基线");
                            var glb = glbs.GetOrAdd(item.Job, _ => GlbCodec.ReadGeometryOnly(item.Path));
                            prepared[item.M] = (item.Path, Read(glb, item.M.Studio, cancel));
                        }
                        catch (Exception ex) when (!(ex is OperationCanceledException))
                        {
                            prepared[item.M] = (item.Path, null);
                            observer.Log(LogLevel.Warn, item.M.Studio.Name + "：无法校验候选网格（" + ex.Message + "）");
                        }
                    });

                    // Pass 0 fast surgical resolution: push ONLY newly-intersecting covered inner-layer patches
                    // slightly inward (e.g. thigh under stockings) in-place on candidate GLB meshes, up to 2 passes.
                    if (pass == 0)
                    {
                        for (int resolveIter = 0; resolveIter < 2; ++resolveIter)
                        {
                            if (!ResolveLayeredPenetrations(level.Key, changes, active, jobs, glbs, prepared, baselineCache, adjustedJobs))
                                break;
                        }
                    }

                    var bad = new Dictionary<int, HashSet<Vector3>>();
                    var conflicts = new List<(int? A, int? B)>();
                    var selected = new Dictionary<Member, (int Index, AssemblyGeometry Surface)>();
                    var checksThisPass = 0;
                    var conflictsThisPass = 0;

                    foreach (var assembly in assemblies)
                    {
                        if (level.Key > assembly.Qc.Levels?.Count) continue;
                        var members = assembly.Members;
                        var changed = new bool[members.Length];
                        for (int i = 0; i < members.Length; ++i)
                        {
                            var m = members[i];
                            if (!m.CanReplace || !changes.TryGetValue(m.Model, out int job) ||
                                !assembly.Qc.CanReplaceAtLevel(m.Model, level.Key, options)) continue;
                            changed[i] = true;
                            prepared.TryGetValue(m, out var cached);
                            selected[m] = (job, cached.Surface);
                        }
                        AssemblyGeometry CurrentSurface(int i)
                        {
                            var m = members[i];
                            if (changed[i]) return selected[m].Surface;
                            if (active.TryGetValue(m, out var earlier)) return earlier.Surface;
                            return m.Baseline;
                        }

                        var pairWork = new List<(int I, int J, AssemblyGeometry A, AssemblyGeometry B)>();
                        for (int i = 0; i < members.Length; ++i)
                            for (int j = i + 1; j < members.Length; ++j)
                            {
                                if (!(changed[i] || changed[j]) || !CoVisible(members[i].Studio, members[j].Studio))
                                    continue;
                                // Only run strict crossing rollback for pairs involving an immovable obstacle
                                // (e.g. Facial LOD0 / KeepOriginal) or non-offsettable DMX mesh.
                                // Movable GLB/SMD garment pairs are resolved directly in-place by ResolveLayeredPenetrations
                                // without multi-minute retry loops or false rejections on decorative accessories.
                                bool requiresStrictAudit =
                                    !members[i].CanReplace || !members[j].CanReplace ||
                                    !members[i].CanOffset || !members[j].CanOffset;
                                if (!requiresStrictAudit) continue;
                                var a = CurrentSurface(i);
                                var b = CurrentSurface(j);
                                if (a == null || b == null)
                                {
                                    if (changed[i])
                                    {
                                        int jobI = selected[members[i]].Index;
                                        if (!bad.ContainsKey(jobI)) bad[jobI] = new HashSet<Vector3>();
                                        conflicts.Add((jobI, null));
                                    }
                                    if (changed[j])
                                    {
                                        int jobJ = selected[members[j]].Index;
                                        if (!bad.ContainsKey(jobJ)) bad[jobJ] = new HashSet<Vector3>();
                                        conflicts.Add((jobJ, null));
                                    }
                                    continue;
                                }
                                if (clearPairs.Contains((a, b))) continue;
                                pairWork.Add((i, j, a, b));
                            }

                        float minSignificantLength = assembly.Extent * 0.025f;
                        var pairResults = new ConcurrentBag<(int I, int J, AssemblyGeometry A, AssemblyGeometry B, bool Clipped, List<(Triangle FaceA, Triangle FaceB)> Hits)>();

                        Parallel.ForEach(pairWork, new ParallelOptions { CancellationToken = cancel }, item =>
                        {
                            Interlocked.Increment(ref checksThisPass);
                            var hits = new List<(Triangle, Triangle)>();
                            bool clipped = FindCrossing(item.A, item.B, members[item.I].Baseline, members[item.J].Baseline,
                                false, assembly.Extent, cancel, out _, out _, (fa, fb) => hits.Add((fa, fb)),
                                baselineCache, minSignificantLength);
                            pairResults.Add((item.I, item.J, item.A, item.B, clipped, hits));
                        });

                        void Mark(int i, Triangle triangle)
                        {
                            if (!changed[i]) return;
                            int job = selected[members[i]].Index;
                            if (!bad.TryGetValue(job, out var locks)) bad.Add(job, locks = new HashSet<Vector3>());
                            LockArea(locks, triangle, members[i].Baseline, assembly.Extent);
                        }

                        foreach (var pr in pairResults.OrderBy(r => r.I).ThenBy(r => r.J))
                        {
                            if (!pr.Clipped)
                            {
                                clearPairs.Add((pr.A, pr.B));
                                continue;
                            }
                            conflictsThisPass++;
                            foreach (var hit in pr.Hits)
                            {
                                Mark(pr.I, hit.FaceA);
                                Mark(pr.J, hit.FaceB);
                            }
                            conflicts.Add((changed[pr.I] ? selected[members[pr.I]].Index : (int?)null,
                                changed[pr.J] ? selected[members[pr.J]].Index : (int?)null));
                            if (pass == 0)
                                observer.Log(LogLevel.Detail, "LOD" + level.Key + " 检出大面积穿模：" +
                                    members[pr.I].Studio.Name + " / " + members[pr.J].Studio.Name);
                        }
                    }

                    stats.ClippingChecks += checksThisPass;
                    stats.ClippingConflicts += conflictsThisPass;

                    if (bad.Count == 0)
                    {
                        foreach (var pair in selected) active[pair.Key] = pair.Value;
                        break;
                    }

                    if (pass < 2)
                    {
                        var fixes = bad.Where(x => x.Value.Count > 0).ToDictionary(x => x.Key, x => x.Value);
                        if (fixes.Count > 0)
                        {
                            retry(fixes);
                            foreach (int job in fixes.Keys)
                            {
                                glbs.TryRemove(job, out _);
                                if (!Eligible(job))
                                {
                                    changes.Remove(owners[job]);
                                    withheld.Add(job);
                                }
                            }
                            continue;
                        }
                    }

                    // A collision between two new candidates can disappear when only one is reverted.
                    var revert = new HashSet<int>();
                    foreach (var pair in conflicts.Where(p => !p.A.HasValue || !p.B.HasValue || p.A == p.B))
                        revert.Add((pair.A ?? pair.B).Value);
                    int Savings(int job) => (previous.TryGetValue(owners[job], out int count) ? count : owners[job].Triangles)
                        - results[job].AfterTriangles;
                    foreach (var pair in conflicts)
                        if (pair.A.HasValue && pair.B.HasValue && !revert.Contains(pair.A.Value) && !revert.Contains(pair.B.Value))
                            revert.Add(Savings(pair.A.Value) <= Savings(pair.B.Value) ? pair.A.Value : pair.B.Value);
                    foreach (int job in revert)
                    {
                        changes.Remove(owners[job]);
                        withheld.Add(job);
                        observer.Log(LogLevel.Warn, owners[job].BaseName + " LOD" + level.Key + "：防穿模校验未通过，沿用已校验网格");
                    }
                }
                foreach (var change in changes) previous[change.Key] = results[change.Value].AfterTriangles;
            }
            stats.ClippingFallbacks = withheld.Count;
            stats.ClippingAdjustedModels = adjustedJobs.Count;
            return withheld;
        }

        private bool ResolveLayeredPenetrations(
            int levelKey,
            Dictionary<PlannedModel, int> changes,
            Dictionary<Member, (int Index, AssemblyGeometry Surface)> active,
            IReadOnlyList<ReductionJob> jobs,
            ConcurrentDictionary<int, GlbModel> glbs,
            ConcurrentDictionary<Member, (string Path, AssemblyGeometry Surface)> prepared,
            ConcurrentDictionary<(AssemblyGeometry A, AssemblyGeometry B, bool Self), BaselineIndex> baselineCache,
            HashSet<int> adjustedJobs)
        {
            // Collect per-job local position offsets across all coaxial layered pairs (Inner -> Outer),
            // strictly triggered ONLY where the two LOD meshes actually have NEW triangle-triangle intersections.
            var jobOffsets = new ConcurrentDictionary<int, ConcurrentDictionary<Vector3, Vector3>>();
            var affectedMembersByJob = new Dictionary<int, List<Member>>();

            var tasks = new List<(Assembly Asm, LayeredPair Pair, int TargetJob, Member TargetMember,
                AssemblyGeometry InnerCur, AssemblyGeometry OuterCur, AssemblyGeometry InnerBase, AssemblyGeometry OuterBase, bool MoveInner)>();

            foreach (var assembly in assemblies)
            {
                if (levelKey > assembly.Qc.Levels?.Count || assembly.LayeredPairs.Length == 0) continue;
                var members = assembly.Members;

                bool IsChanged(Member m, out int job)
                {
                    job = -1;
                    return m.CanReplace && changes.TryGetValue(m.Model, out job) &&
                           assembly.Qc.CanReplaceAtLevel(m.Model, levelKey, options);
                }

                AssemblyGeometry SurfaceOf(Member m, bool isChanged)
                {
                    if (isChanged && prepared.TryGetValue(m, out var p)) return p.Surface;
                    if (active.TryGetValue(m, out var a)) return a.Surface;
                    return m.Baseline;
                }

                foreach (var pair in assembly.LayeredPairs)
                {
                    var inner = members[pair.Inner];
                    var outer = members[pair.Outer];
                    bool innerChanged = IsChanged(inner, out int innerJob);
                    bool outerChanged = IsChanged(outer, out int outerJob);
                    if (!innerChanged && !outerChanged) continue;

                    var innerCur = SurfaceOf(inner, innerChanged);
                    var outerCur = SurfaceOf(outer, outerChanged);
                    if (innerCur == null || outerCur == null || inner.Baseline == null || outer.Baseline == null) continue;

                    // Prefer pushing the covered inner layer inward (keeps outer garment silhouette untouched).
                    // Only nudge outer outward when inner is immovable (e.g. Facial LOD0 under Hair).
                    bool moveInner;
                    int targetJob;
                    Member targetMember;
                    if (innerChanged && inner.CanOffset)
                    {
                        moveInner = true;
                        targetJob = innerJob;
                        targetMember = inner;
                    }
                    else if (outerChanged && outer.CanOffset && !inner.CanReplace)
                    {
                        moveInner = false;
                        targetJob = outerJob;
                        targetMember = outer;
                    }
                    else continue;

                    tasks.Add((assembly, pair, targetJob, targetMember, innerCur, outerCur, inner.Baseline, outer.Baseline, moveInner));
                    if (!affectedMembersByJob.TryGetValue(targetJob, out var list))
                        affectedMembersByJob[targetJob] = list = new List<Member>();
                    if (!list.Contains(targetMember)) list.Add(targetMember);
                }
            }

            if (tasks.Count == 0) return false;

            Parallel.ForEach(tasks.Select(t => t.MoveInner ? t.InnerCur : t.OuterCur).Distinct(),
                new ParallelOptions { CancellationToken = cancel }, g => g.GetVertexGraph());

            Parallel.ForEach(tasks, new ParallelOptions { CancellationToken = cancel }, task =>
            {
                float extent = task.Asm.Extent;
                float epsilon = Math.Max(extent * 0.000002f, 1e-10f);
                float baselineRadius = Math.Max(extent * 0.005f, epsilon * 128);
                float layerBand = extent * 0.008f;
                float maxPush = extent * (task.MoveInner ? 0.0040f : 0.0025f);

                var targetSurface = task.MoveInner ? task.InnerCur : task.OuterCur;
                var partnerCur = task.MoveInner ? task.OuterCur : task.InnerCur;
                var targetBase = task.MoveInner ? task.InnerBase : task.OuterBase;
                var partnerBase = task.MoveInner ? task.OuterBase : task.InnerBase;

                if (!targetSurface.Box.Overlaps(partnerCur.Box)) return;
                var graph = targetSurface.GetVertexGraph();
                if (graph.Length == 0) return;

                var localToIndex = new Dictionary<Vector3, int>(graph.Length);
                for (int i = 0; i < graph.Length; ++i) localToIndex[graph[i].Local] = i;

                // 1) EXACT NEW-INTERSECTION SEEDING: find ONLY triangles that ACTUALLY cross partnerCur
                //    and did NOT already intersect in LOD0. Non-intersecting regions stay 100% untouched.
                var seedVertices = new HashSet<int>();
                var seedNeed = new Dictionary<int, float>();
                var hits = new List<int>();
                BaselineIndex baseline = null;

                bool InBaseline(Vector3 point)
                {
                    if (baseline == null)
                    {
                        var key = (targetBase, partnerBase, false);
                        baseline = baselineCache.GetOrAdd(key, _ => BaselineIndex.Build(targetBase, partnerBase, false, epsilon, cancel));
                    }
                    return baseline.Near(point, baselineRadius);
                }

                for (int i = 0; i < targetSurface.Faces.Length; ++i)
                {
                    if ((i & 127) == 0) cancel.ThrowIfCancellationRequested();
                    var tf = targetSurface.Faces[i];
                    partnerCur.Query(tf.Box, hits);
                    if (hits.Count == 0) continue;

                    foreach (int j in hits)
                    {
                        var pf = partnerCur.Faces[j];
                        if (Vector3.Dot(tf.Normal, pf.Normal) < 0.35f) continue;
                        if (!Crossing(tf, pf, epsilon, out var u, out var v)) continue;
                        if (InBaseline(u) && InBaseline((u + v) * 0.5f) && InBaseline(v)) continue;

                        // Always seed all 3 corners of the newly-crossing target triangle so MeasureVertex
                        // can evaluate each corner against its own true nearest face on partnerCur.
                        void SeedCorner(Vector3 localPos, Vector3 worldPos)
                        {
                            if (!localToIndex.TryGetValue(localPos, out int vi)) return;
                            var node = graph[vi];
                            if (node.IsOpenBoundary || node.IsMultiInstance || node.SmoothNormal == Vector3.Zero) return;
                            seedVertices.Add(vi);
                            var delta = worldPos - pf.Closest(worldPos);
                            if (delta.LengthSquared() > layerBand * layerBand) return;
                            float cosA = Math.Max(0.5f, Vector3.Dot(node.SmoothNormal, pf.Normal));
                            float s = Vector3.Dot(delta, pf.Normal);
                            float pen = (task.MoveInner ? s : -s) / cosA;
                            if (pen > 0 && pen <= maxPush * 2.5f)
                            {
                                if (!seedNeed.TryGetValue(vi, out float prev) || pen > prev)
                                    seedNeed[vi] = pen;
                            }
                        }
                        SeedCorner(tf.LocalA, tf.A);
                        SeedCorner(tf.LocalB, tf.B);
                        SeedCorner(tf.LocalC, tf.C);
                    }
                }

                // Zero new intersections -> move ZERO vertices!
                if (seedVertices.Count == 0) return;

                // Helper: measure true nearest coaxial penetration of vertex vi against partnerCur,
                // verifying vi was layered on the expected side of partnerBase in LOD0.
                bool MeasureVertex(int vi, out float penetration, out float origGap)
                {
                    penetration = 0;
                    origGap = 0;
                    var node = graph[vi];
                    if (node.IsOpenBoundary || node.IsMultiInstance || node.SmoothNormal == Vector3.Zero) return false;

                    partnerBase.Query(Bounds.Around(node.World, layerBand), hits);
                    float bestBaseSq = layerBand * layerBand;
                    float nearestBaseSigned = 0;
                    bool foundBase = false;
                    foreach (int fi in hits)
                    {
                        var f = partnerBase.Faces[fi];
                        if (Vector3.Dot(node.SmoothNormal, f.Normal) < 0.4f) continue;
                        var delta = node.World - f.Closest(node.World);
                        float dSq = delta.LengthSquared();
                        if (dSq >= bestBaseSq) continue;
                        bestBaseSq = dSq;
                        nearestBaseSigned = Vector3.Dot(delta, f.Normal);
                        foundBase = true;
                    }
                    if (!foundBase) return false;
                    // Verify vi lies squarely over partnerBase's interior (not bare skin off a hem/cuff rim).
                    // Note: node.World is the post-LOD vertex, which may itself have drifted outward past a
                    // tight LOD0 stocking during Body simplification, so allow small positive drift up to maxPush.
                    float baseDist = (float)Math.Sqrt(bestBaseSq);
                    if (baseDist > epsilon * 8f && Math.Abs(nearestBaseSigned) < baseDist * 0.6f) return false;
                    bool withinBaseLayer = task.MoveInner
                        ? nearestBaseSigned <= maxPush
                        : nearestBaseSigned >= -maxPush;
                    if (!withinBaseLayer) return false;
                    origGap = task.MoveInner
                        ? Math.Max(0f, -nearestBaseSigned)
                        : Math.Max(0f, nearestBaseSigned);

                    partnerCur.Query(Bounds.Around(node.World, layerBand), hits);
                    float bestSq = layerBand * layerBand;
                    float nearestSigned = 0;
                    float nearestDot = 1f;
                    bool foundCur = false;
                    foreach (int fi in hits)
                    {
                        var f = partnerCur.Faces[fi];
                        float dot = Vector3.Dot(node.SmoothNormal, f.Normal);
                        if (dot < 0.4f) continue;
                        var delta = node.World - f.Closest(node.World);
                        float dSq = delta.LengthSquared();
                        if (dSq >= bestSq) continue;
                        bestSq = dSq;
                        nearestSigned = Vector3.Dot(delta, f.Normal);
                        nearestDot = dot;
                        foundCur = true;
                    }
                    if (!foundCur) return false;
                    penetration = (task.MoveInner ? nearestSigned : -nearestSigned) / Math.Max(0.5f, nearestDot);
                    return true;
                }

                float LocalCap(int vi) => Math.Min(maxPush, graph[vi].LocalEdgeScale * 0.32f);

                // 2) Flood-fill from intersecting triangles ONLY into directly connected protruding vertices
                //    (captures the interior peak of a poking patch bounded by the crossing contour, up to 4 rings).
                var push = new float[graph.Length];
                var inPatch = new bool[graph.Length];
                var visited = new HashSet<int>(seedVertices);
                var queue = new Queue<(int Index, int Depth)>();
                bool anyPush = false;

                foreach (int vi in seedVertices)
                {
                    float cap = LocalCap(vi);
                    if (cap <= 1e-6f) continue;
                    if (!MeasureVertex(vi, out float pen, out float origGap)) continue;
                    if (seedNeed.TryGetValue(vi, out float planePen) && planePen > pen) pen = planePen;
                    if (pen > 0 && pen <= maxPush * 2.5f)
                    {
                        float margin = Math.Min(Math.Max(origGap * 0.5f, extent * 0.00025f), extent * 0.0008f);
                        push[vi] = Math.Min(cap, pen + margin);
                        inPatch[vi] = true;
                        anyPush = true;
                        queue.Enqueue((vi, 0));
                    }
                    else
                    {
                        // Crossing vertex right on the rim (slightly inside) seeds BFS into any protruding interior neighbor.
                        inPatch[vi] = true;
                        queue.Enqueue((vi, 0));
                    }
                }

                while (queue.Count > 0)
                {
                    var (cur, depth) = queue.Dequeue();
                    if (depth >= 4) continue;
                    foreach (int nb in graph[cur].Neighbors)
                    {
                        if (!visited.Add(nb)) continue;
                        float cap = LocalCap(nb);
                        if (cap <= 1e-6f) continue;
                        if (!MeasureVertex(nb, out float pen, out float origGap)) continue;
                        if (pen > 0 && pen <= maxPush * 2.5f)
                        {
                            float margin = Math.Min(Math.Max(origGap * 0.5f, extent * 0.00025f), extent * 0.0008f);
                            push[nb] = Math.Min(cap, pen + margin);
                            inPatch[nb] = true;
                            anyPush = true;
                            queue.Enqueue((nb, depth + 1));
                        }
                    }
                }

                if (!anyPush) return;

                // 3) Single-ring gentle feathering ONLY onto covered direct neighbors of the intersecting patch
                //    (keeps transition smooth inside the garment without ever pinching exposed skin outside it).
                var feathered = (float[])push.Clone();
                for (int i = 0; i < graph.Length; ++i)
                {
                    if (push[i] > 0 || graph[i].IsOpenBoundary || graph[i].IsMultiInstance) continue;
                    float neighborMax = 0;
                    foreach (int nb in graph[i].Neighbors)
                        if (inPatch[nb] && push[nb] > neighborMax) neighborMax = push[nb];
                    if (neighborMax > 0 && MeasureVertex(i, out _, out _))
                    {
                        float cap = LocalCap(i);
                        feathered[i] = Math.Min(cap, neighborMax * 0.4f);
                    }
                }
                push = feathered;

                // 4) Clamp middle-layer inward push so it never pushes into an inner layer beneath it.
                if (task.MoveInner)
                {
                    var deeperSurfaces = new List<AssemblyGeometry>();
                    foreach (var otherPair in task.Asm.LayeredPairs)
                    {
                        if (otherPair.Outer != task.Pair.Inner) continue;
                        var deeperMember = task.Asm.Members[otherPair.Inner];
                        if (deeperMember.Baseline == null) continue;
                        AssemblyGeometry deeperSurface = deeperMember.Baseline;
                        if (prepared.TryGetValue(deeperMember, out var p) && p.Surface != null) deeperSurface = p.Surface;
                        else if (active.TryGetValue(deeperMember, out var a) && a.Surface != null) deeperSurface = a.Surface;
                        deeperSurfaces.Add(deeperSurface);
                    }
                    if (deeperSurfaces.Count > 0)
                    {
                        for (int i = 0; i < graph.Length; ++i)
                        {
                            if (push[i] <= 1e-6f) continue;
                            var node = graph[i];
                            float maxAllowed = push[i];
                            foreach (var deeper in deeperSurfaces)
                            {
                                deeper.Query(Bounds.Around(node.World, push[i] * 1.6f), hits);
                                float bestDeeperSq = push[i] * push[i] * 2.56f;
                                float nearestGap = float.PositiveInfinity;
                                foreach (int di in hits)
                                {
                                    var df = deeper.Faces[di];
                                    if (Vector3.Dot(node.SmoothNormal, df.Normal) < 0.4f) continue;
                                    var delta = node.World - df.Closest(node.World);
                                    float dSq = delta.LengthSquared();
                                    if (dSq >= bestDeeperSq) continue;
                                    bestDeeperSq = dSq;
                                    nearestGap = Vector3.Dot(delta, df.Normal);
                                }
                                if (nearestGap < float.PositiveInfinity)
                                    maxAllowed = nearestGap > 0 ? Math.Min(maxAllowed, nearestGap * 0.5f) : 0;
                            }
                            push[i] = maxAllowed;
                        }
                    }
                }

                // 5) Hard Triangle-Flip & Pinch Guard: mathematically prevents spikes, folds, or inverted faces.
                float sign = task.MoveInner ? -1f : 1f;
                for (int guardPass = 0; guardPass < 4; ++guardPass)
                {
                    bool anyBad = false;
                    foreach (var f in targetSurface.Faces)
                    {
                        if (!localToIndex.TryGetValue(f.LocalA, out int ia) ||
                            !localToIndex.TryGetValue(f.LocalB, out int ib) ||
                            !localToIndex.TryGetValue(f.LocalC, out int ic)) continue;
                        if (push[ia] <= 1e-6f && push[ib] <= 1e-6f && push[ic] <= 1e-6f) continue;

                        var na = f.A + graph[ia].SmoothNormal * (sign * push[ia]);
                        var nb = f.B + graph[ib].SmoothNormal * (sign * push[ib]);
                        var nc = f.C + graph[ic].SmoothNormal * (sign * push[ic]);
                        var oldCross = Vector3.Cross(f.B - f.A, f.C - f.A);
                        var newCross = Vector3.Cross(nb - na, nc - na);
                        float oldAreaSq = oldCross.LengthSquared();
                        float newAreaSq = newCross.LengthSquared();
                        bool badTri = newAreaSq < oldAreaSq * 0.25f ||
                                      Vector3.Dot(oldCross, newCross) < (float)Math.Sqrt(oldAreaSq * newAreaSq) * 0.65f;
                        if (badTri)
                        {
                            anyBad = true;
                            float scale = guardPass == 3 ? 0f : 0.4f;
                            push[ia] *= scale;
                            push[ib] *= scale;
                            push[ic] *= scale;
                        }
                    }
                    if (!anyBad) break;
                }

                var offsets = jobOffsets.GetOrAdd(task.TargetJob, _ => new ConcurrentDictionary<Vector3, Vector3>());
                for (int i = 0; i < graph.Length; ++i)
                {
                    if (push[i] <= 1e-6f) continue;
                    var node = graph[i];
                    var worldDelta = node.SmoothNormal * (sign * push[i]);
                    var localDelta = Vector3.TransformNormal(worldDelta, targetSurface.WorldToLocalTransforms[node.TransformIndex]);
                    offsets.AddOrUpdate(node.Local, localDelta, (_, existing) =>
                        localDelta.LengthSquared() > existing.LengthSquared() ? localDelta : existing);
                }
            });

            if (jobOffsets.IsEmpty) return false;

            // Apply local vertex offsets in-place to each modified candidate GLB and refresh its BVH.
            int totalMoved = 0;
            Parallel.ForEach(jobOffsets, new ParallelOptions { CancellationToken = cancel }, kv =>
            {
                int jobIndex = kv.Key;
                string path = jobs[jobIndex].Destination;
                try
                {
                    int moved = GlbVertexOffsetter.ApplyInPlace(path, kv.Value);
                    if (moved <= 0) return;
                    Interlocked.Add(ref totalMoved, moved);
                    var freshGlb = GlbCodec.ReadGeometryOnly(path);
                    glbs[jobIndex] = freshGlb;
                    if (affectedMembersByJob.TryGetValue(jobIndex, out var list))
                    {
                        foreach (var m in list)
                            prepared[m] = (path, Read(freshGlb, m.Studio, cancel));
                    }
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    observer.Log(LogLevel.Warn, Path.GetFileName(jobs[jobIndex].DisplayDestination ?? path) +
                        "：局部防穿模微调跳过（" + ex.Message + "）");
                }
            });

            if (totalMoved > 0)
            {
                stats.ClippingAdjustedVertices += totalMoved;
                foreach (int jobIndex in jobOffsets.Keys) adjustedJobs.Add(jobIndex);
                return true;
            }
            return false;
        }

        private static void LockArea(HashSet<Vector3> locks, Triangle candidate, AssemblyGeometry source, float extent)
        {
            if (source.LockIncidentFaces(candidate, locks)) return;
            var hits = new List<int>();
            float radius = extent * 0.02f;
            source.Query(new Bounds(candidate.Box.Min - new Vector3(radius), candidate.Box.Max + new Vector3(radius)), hits);
            foreach (int index in hits)
            {
                var face = source.Faces[index];
                locks.Add(face.LocalA);
                locks.Add(face.LocalB);
                locks.Add(face.LocalC);
            }
        }

        internal sealed class BaselineIndex
        {
            private readonly struct Segment
            {
                internal readonly Vector3 Start, End;
                internal readonly Bounds Box;
                internal Segment(Vector3 start, Vector3 end)
                {
                    Start = start; End = end;
                    Box = new Bounds(Vector3.Min(start, end), Vector3.Max(start, end));
                }
            }

            private sealed class Node
            {
                internal Bounds Box;
                internal int First, Count;
                internal Node Left, Right;
            }

            private readonly Segment[] segments;
            private readonly Node root;

            private BaselineIndex(Segment[] segments)
            {
                this.segments = segments;
                root = segments.Length > 0 ? Build(0, segments.Length) : null;
            }

            internal static BaselineIndex Build(AssemblyGeometry originalA, AssemblyGeometry originalB,
                bool self, float epsilon, CancellationToken cancel)
            {
                if (!originalA.Box.Overlaps(originalB.Box)) return new BaselineIndex(Array.Empty<Segment>());
                var list = new List<Segment>();
                var hits = new List<int>();
                for (int i = 0; i < originalA.Faces.Length; ++i)
                {
                    if ((i & 255) == 0) cancel.ThrowIfCancellationRequested();
                    var x = originalA.Faces[i];
                    originalB.Query(x.Box, hits);
                    foreach (int j in hits)
                    {
                        if (self && i >= j) continue;
                        if (Crossing(x, originalB.Faces[j], epsilon, out var u, out var v))
                            list.Add(new Segment(u, v));
                    }
                }
                return new BaselineIndex(list.ToArray());
            }

            private Node Build(int first, int count)
            {
                var box = segments[first].Box;
                for (int i = first + 1; i < first + count; ++i) box = box.Union(segments[i].Box);
                var node = new Node { Box = box, First = first, Count = count };
                if (count <= 8) return node;
                var size = box.Max - box.Min;
                int axis = size.X >= size.Y && size.X >= size.Z ? 0 : size.Y >= size.Z ? 1 : 2;
                float Mid(Segment s) => axis == 0 ? s.Start.X + s.End.X : axis == 1 ? s.Start.Y + s.End.Y : s.Start.Z + s.End.Z;
                Array.Sort(segments, first, count, Comparer<Segment>.Create((a, b) => Mid(a).CompareTo(Mid(b))));
                int half = count / 2;
                node.Left = Build(first, half);
                node.Right = Build(first + half, count - half);
                return node;
            }

            internal bool Near(Vector3 point, float radius)
            {
                if (root == null) return false;
                return Near(root, point, Bounds.Around(point, radius), radius * radius);
            }

            private bool Near(Node node, Vector3 point, Bounds area, float radiusSquared)
            {
                if (!node.Box.Overlaps(area)) return false;
                if (node.Left != null)
                    return Near(node.Left, point, area, radiusSquared) || Near(node.Right, point, area, radiusSquared);
                for (int i = node.First; i < node.First + node.Count; ++i)
                {
                    var seg = segments[i];
                    if (!seg.Box.Overlaps(area)) continue;
                    var edge = seg.End - seg.Start;
                    float lenSq = edge.LengthSquared();
                    float t = lenSq > 0 ? Math.Max(0, Math.Min(1, Vector3.Dot(point - seg.Start, edge) / lenSq)) : 0;
                    if (Vector3.DistanceSquared(point, seg.Start + edge * t) <= radiusSquared) return true;
                }
                return false;
            }
        }

        internal static bool FindCrossing(AssemblyGeometry a, AssemblyGeometry b, AssemblyGeometry originalA,
            AssemblyGeometry originalB, bool self, float extent, CancellationToken cancel, out Triangle faceA, out Triangle faceB,
            Action<Triangle, Triangle> collect = null,
            ConcurrentDictionary<(AssemblyGeometry A, AssemblyGeometry B, bool Self), BaselineIndex> baselineCache = null,
            float minTotalLength = 0)
        {
            faceA = faceB = default;
            if (!a.Box.Overlaps(b.Box)) return false;
            float epsilon = Math.Max(extent * 0.000002f, 1e-10f);
            float baselineRadius = Math.Max(extent * 0.005f, epsilon * 128);
            var regions = collect == null && minTotalLength <= 0 ? null : new List<Vector3>(24);
            var collected = minTotalLength > 0 ? new List<(Triangle A, Triangle B)>(24) : null;
            int crossingsExamined = 0;
            float totalLength = 0;
            var hits = new List<int>();
            BaselineIndex baseline = null;

            bool InBaseline(Vector3 point)
            {
                if (baseline == null)
                {
                    var key = (originalA, originalB, self);
                    if (baselineCache != null)
                        baseline = baselineCache.GetOrAdd(key, _ => BaselineIndex.Build(originalA, originalB, self, epsilon, cancel));
                    else
                        baseline = BaselineIndex.Build(originalA, originalB, self, epsilon, cancel);
                }
                return baseline.Near(point, baselineRadius);
            }

            for (int i = 0; i < a.Faces.Length; ++i)
            {
                if ((i & 127) == 0) cancel.ThrowIfCancellationRequested();
                var x = a.Faces[i];
                b.Query(x.Box, hits);
                foreach (int j in hits)
                {
                    if (self && i >= j) continue;
                    var y = b.Faces[j];
                    if (!Crossing(x, y, epsilon, out var u, out var v)) continue;
                    if (InBaseline(u) && InBaseline((u + v) * 0.5f) && InBaseline(v)) continue;
                    faceA = x;
                    faceB = y;
                    if (collect == null && minTotalLength <= 0) return true;
                    float segLen = Vector3.Distance(u, v);
                    totalLength += segLen;
                    var center = (u + v) * 0.5f;
                    float separation = extent * 0.0075f;
                    bool newRegion = !regions.Any(p => Vector3.DistanceSquared(p, center) <= separation * separation);
                    if (newRegion && regions.Count < 24)
                    {
                        regions.Add(center);
                        if (collected != null) collected.Add((x, y));
                        else collect?.Invoke(x, y);
                    }
                    if (++crossingsExamined >= 256 || regions.Count >= 24)
                    {
                        if (minTotalLength <= 0 || totalLength >= minTotalLength || regions.Count >= 4)
                        {
                            if (collected != null && collect != null)
                                foreach (var pair in collected) collect(pair.A, pair.B);
                            return true;
                        }
                        break;
                    }
                }
            }

            if (minTotalLength > 0)
            {
                if (totalLength < minTotalLength && (regions == null || regions.Count < 4)) return false;
                if (collected != null && collect != null)
                    foreach (var pair in collected) collect(pair.A, pair.B);
                return true;
            }
            return regions?.Count > 0;
        }
    }
}
