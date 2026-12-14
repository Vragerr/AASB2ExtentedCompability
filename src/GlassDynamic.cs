using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using AsAboveSoBelow;
using HarmonyLib;
using LudeonTK;
using UnityEngine;
using Verse;

namespace AASB2ExtendedCompatibility
{
    // Scope only our projected submissions. Normal map draws enter the original method untouched.
    [StaticConstructorOnStartup]
    internal static class GlassDynamic
    {
        [ThreadStatic] private static GlassDrawBuffers current;
        [ThreadStatic] private static Pawn overlayPawn;
        [ThreadStatic] private static float overlayDrop;
        private delegate bool LocalizeOverlay(Map map, Vector3 world, out Vector3 localized);
        private static LocalizeOverlay localizeOverlay;
        private static Func<Map, int> viewedBand;
        private static MethodInfo fleckPosition;
        private static volatile Map fleckDrawMap;
        private static MethodInfo overlayDraw, realtimePosition;
        private static Action<Hediff> drawOverlay;
        internal static bool Ready { get; private set; }
        internal static bool DrawingThroughGlass => current != null;

        static GlassDynamic()
        {
            var method = AccessTools.DeclaredMethod(typeof(Graphics), "DrawMeshCore", new[]
            {
                typeof(Mesh), typeof(Matrix4x4), typeof(Material), typeof(int), typeof(int),
                typeof(MaterialPropertyBlock), typeof(int)
            });
            var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".glass-dynamic");
            try
            {
                if (method?.ReturnType != typeof(void) || !method.IsStatic)
                    throw new InvalidOperationException("Waylith DrawMeshCore signature differs.");
                var patch = new HarmonyMethod(typeof(GlassDynamic), nameof(ClipSubmission));
                harmony.Patch(method, prefix: patch);
                Ready = IntegrationStatus.Registered(method, harmony.Id, patch.method);
                if (Ready)
                {
                    InstallDirectSubmissions();
                    BandDraw.Install();
                    BandDraw.InstallMotes();
                    InstallFleckProjection();
                    InstallPawnOverlayProjection();
                    InstallRealtimeMoteProjection();
                }
            }
            catch (Exception error)
            {
                IntegrationStatus.NoteFailure("Glass dynamic", "DrawMeshCore", error);
                Log.Warning("[AASB2 Extended] Glass dynamic projection unavailable: " + error.Message);
            }
        }

        private static void InstallFleckProjection()
        {
            var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".projected-flecks");
            try
            {
                var native = AccessTools.DeclaredMethod(AccessTools.TypeByName("AsAboveSoBelow.ABBelowOverlays"),
                    "TryLocalizeToView", new[] { typeof(Map), typeof(Vector3), typeof(Vector3).MakeByRefType() });
                var view = AccessTools.DeclaredMethod(AccessTools.TypeByName("AsAboveSoBelow.ABBandView"),
                    "CurrentBand", new[] { typeof(Map) });
                var mirror = AccessTools.DeclaredMethod(AccessTools.TypeByName("AsAboveSoBelow.ABFleckMirror"),
                    "MirrorCore", new[] { typeof(Map), typeof(FleckCreationData) });
                var draw = AccessTools.DeclaredMethod(typeof(FleckStatic), nameof(FleckStatic.Draw),
                    new[] { typeof(float), typeof(DrawBatch) });
                var thrown = AccessTools.DeclaredMethod(typeof(FleckThrown), nameof(FleckThrown.Draw), new[] { typeof(DrawBatch) });
                var drawStatic = AccessTools.DeclaredMethod(typeof(FleckStatic), nameof(FleckStatic.Draw), new[] { typeof(DrawBatch) });
                fleckPosition = AccessTools.PropertyGetter(typeof(FleckStatic), nameof(FleckStatic.DrawPos));
                var frame = AccessTools.DeclaredMethod(typeof(FleckManager), nameof(FleckManager.FleckManagerDraw));
                var flush = AccessTools.DeclaredMethod(typeof(DrawBatch), "Flush", new[] { typeof(bool) });
                NativePatchContract.RequireCalls(frame, flush, 1, "Fleck draw scope");
                NativePatchContract.RequireCalls(draw, fleckPosition, 1, "Fleck draw position");
                NativePatchContract.RequireCalls(thrown, drawStatic, 1, "Thrown fleck draw");
                NativePatchContract.Check(draw);
                NativePatchContract.Check(mirror);
                localizeOverlay = native.CreateDelegate<LocalizeOverlay>();
                viewedBand = view.CreateDelegate<Func<Map, int>>();
                harmony.Patch(frame, prefix: new HarmonyMethod(typeof(GlassDynamic), nameof(BeginFleckDraw)),
                    finalizer: new HarmonyMethod(typeof(GlassDynamic), nameof(EndFleckDraw)));
                harmony.Patch(draw, transpiler: new HarmonyMethod(typeof(GlassDynamic), nameof(ProjectFleckDraw)));
                harmony.Patch(mirror, prefix: new HarmonyMethod(typeof(GlassDynamic), nameof(KeepNativeMirror)));
                if (!IntegrationStatus.Registered(frame, harmony.Id) || !IntegrationStatus.Registered(draw, harmony.Id) ||
                    !IntegrationStatus.Registered(mirror, harmony.Id))
                    throw new InvalidOperationException("The native fleck draw and mirror hooks did not register together.");
            }
            catch (Exception error)
            {
                harmony.UnpatchAll(harmony.Id);
                IntegrationStatus.NoteFailure("Fleck projection", "native fleck draw", error);
            }
        }

        private static IEnumerable<CodeInstruction> ProjectFleckDraw(IEnumerable<CodeInstruction> instructions)
        {
            var body = instructions.ToList();
            var site = body.Single(instruction => instruction.Calls(fleckPosition));
            site.operand = AccessTools.DeclaredMethod(typeof(GlassDynamic), nameof(ProjectedFleckPosition));
            return body;
        }

        private static bool UsesFleckProjection(FleckDef def) =>
            BandDraw.Enabled &&
            (def?.fleckSystemClass == typeof(FleckSystemStatic) || def?.fleckSystemClass == typeof(FleckSystemThrown));

        private static bool KeepNativeMirror(Map __0, FleckCreationData __1) =>
            !UsesFleckProjection(__1.def) ||
            !BandCompatibility.TryLocate(__0, __1.spawnPosition.ToIntVec3(), out _, out int source) ||
            source >= viewedBand(__0);

        private static void BeginFleckDraw(FleckManager __instance, out Map __state)
        {
            __state = fleckDrawMap;
            // Verse sets the owner on the manager. FleckStatic.Setup does not set its map field.
            // Drawing can use worker threads, joined before the manager returns.
            fleckDrawMap = __instance.parent;
        }

        private static void EndFleckDraw(Map __state) => fleckDrawMap = __state;

        private static Vector3 ProjectedFleckPosition(ref FleckStatic fleck)
        {
            var position = fleck.DrawPos;
            var map = fleckDrawMap ?? fleck.map;
            var origin = fleck.position.worldPosition;
            var cell = origin.ToIntVec3();
            if (UsesFleckProjection(fleck.def) && map != null && cell.InBounds(map) && !cell.Fogged(map))
            {
                bool projected = localizeOverlay(map, origin, out var shown);
                if (projected)
                    position.z += shown.z - origin.z;
            }
            return position;
        }

        private static void InstallRealtimeMoteProjection()
        {
            var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".projected-mote-position");
            try
            {
                var projector = AccessTools.TypeByName("AsAboveSoBelow.ABBelowDynamicDraw");
                if (projector?.Module.ModuleVersionId != new Guid("2b17a38e-90bb-4621-8a32-bcf4fd445b98"))
                    return;
                var draw = AccessTools.DeclaredMethod(projector, "DrawBelowRealtimeThings");
                realtimePosition = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.Position));
                NativePatchContract.Check(draw);
                NativePatchContract.RequireCalls(draw, realtimePosition, 1, "RealtimeBelowCell");
                harmony.Patch(draw, transpiler: new HarmonyMethod(typeof(GlassDynamic), nameof(UseMoteCell)));
                NativePatchContract.Require(draw, IntegrationStatus.Registered(draw, harmony.Id), "RealtimeBelowCell");
            }
            catch (Exception error)
            {
                harmony.UnpatchAll(harmony.Id);
                IntegrationStatus.NoteFailure("Mote projection", "native realtime position", error);
            }
        }

        private static IEnumerable<CodeInstruction> UseMoteCell(IEnumerable<CodeInstruction> instructions)
        {
            var body = instructions.ToList();
            var position = body.Single(instruction => instruction.Calls(realtimePosition));
            int index = body.IndexOf(position);
            var thing = body[index - 1];
            if (!thing.IsLdloc())
                throw new InvalidOperationException("The native realtime thing must come from its loop local.");
            var native = AccessTools.DeclaredMethod(typeof(ABBands), nameof(ABBands.TryResolveVisibleBelow));
            var locate = body.Single(instruction => instruction.Calls(native));
            NativePatchContract.Replace(body, position, AccessTools.DeclaredMethod(typeof(GlassDynamic), nameof(RealtimeMoteCell)));
            NativePatchContract.Replace(body, locate, AccessTools.DeclaredMethod(typeof(BandDraw), nameof(BandDraw.VisibleRealtimeBelow)),
                new CodeInstruction(thing.opcode, thing.operand));
            return body;
        }

        private static IntVec3 RealtimeMoteCell(Thing thing)
        {
            var spawn = thing.Position;
            if (thing is Mote && BandDraw.Enabled)
            {
                var drawn = thing.DrawPos.ToIntVec3();
                if (drawn != spawn && BandCompatibility.SameFloor(thing.Map, spawn, drawn))
                    return drawn;
            }
            return spawn;
        }

        private static void InstallPawnOverlayProjection()
        {
            var manager = AccessTools.TypeByName("VanillaPsycastsExpanded.MapComponent_PsycastsManager");
            if (manager == null)
                return;
            try
            {
                var overlay = manager.Assembly.GetType("VanillaPsycastsExpanded.Hediff_Overlay", true);
                var update = AccessTools.DeclaredMethod(manager, nameof(MapComponent.MapComponentUpdate), Type.EmptyTypes);
                overlayDraw = AccessTools.DeclaredMethod(overlay, "Draw", Type.EmptyTypes);
                var native = AccessTools.DeclaredMethod(AccessTools.TypeByName("AsAboveSoBelow.ABBelowOverlays"),
                    "TryLocalizeToView", new[] { typeof(Map), typeof(Vector3), typeof(Vector3).MakeByRefType() });
                if (update?.ReturnType != typeof(void) || overlayDraw?.ReturnType != typeof(void) ||
                    !overlayDraw.IsVirtual || !typeof(Hediff).IsAssignableFrom(overlay) ||
                    native?.ReturnType != typeof(bool) || !native.IsStatic)
                    throw new InvalidOperationException("Pawn overlay or below-floor localization signature changed.");

                localizeOverlay = native.CreateDelegate<LocalizeOverlay>();
                drawOverlay = (Action<Hediff>)AccessTools.DeclaredMethod(typeof(GlassDynamic), nameof(BindOverlayDraw))
                    .MakeGenericMethod(overlay).Invoke(null, new object[] { overlayDraw });
                var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".projected-pawn-overlays");
                harmony.Patch(update, transpiler: new HarmonyMethod(typeof(GlassDynamic), nameof(ReplaceOverlayDraw))
                    { priority = Priority.Last });
            }
            catch (Exception error)
            {
                IntegrationStatus.NoteFailure("Pawn overlay projection", "native overlay draw", error);
            }
        }

        private static Action<Hediff> BindOverlayDraw<T>(MethodInfo method) where T : Hediff
        {
            var draw = method.CreateDelegate<Action<T>>();
            return overlay => draw((T)overlay);
        }

        private static IEnumerable<CodeInstruction> ReplaceOverlayDraw(IEnumerable<CodeInstruction> instructions)
        {
            var body = instructions.ToList();
            var site = body.Single(instruction => instruction.Calls(overlayDraw));
            site.opcode = System.Reflection.Emit.OpCodes.Call;
            site.operand = AccessTools.DeclaredMethod(typeof(GlassDynamic), nameof(DrawProjectedOverlay));
            return body;
        }

        private static void DrawProjectedOverlay(Hediff overlay)
        {
            // Use AASB2's own visibility and localization for the attached pawn.
            // Only mesh submissions from this draw call see the floor offset.
            if (!BandDraw.Enabled || overlayPawn != null || !DebugViewSettings.drawThingsDynamic ||
                overlay.pawn is not Pawn { Spawned: true } pawn || pawn.Map != Find.CurrentMap ||
                pawn.Position.Fogged(pawn.Map))
            {
                drawOverlay(overlay);
                return;
            }
            var origin = pawn.Position.ToVector3Shifted();
            if (!localizeOverlay(pawn.Map, origin, out var shown))
            {
                drawOverlay(overlay);
                return;
            }

            overlayDrop = shown.z - origin.z;
            overlayPawn = pawn;
            try
            {
                drawOverlay(overlay);
            }
            finally
            {
                overlayPawn = null;
                overlayDrop = 0f;
            }
        }

        private static void InstallDirectSubmissions()
        {
            var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".glass-direct");
            foreach (var method in AccessTools.GetDeclaredMethods(typeof(Graphics)))
            {
                if (method.Name != nameof(Graphics.DrawMesh) || !method.IsStatic || method.ReturnType != typeof(void))
                    continue;
                var parameters = method.GetParameters();
                if (parameters.Length < 3 || parameters[0].ParameterType != typeof(Mesh) ||
                    parameters[1].ParameterType != typeof(Matrix4x4))
                    continue;
                try
                {
                    var body = PatchProcessor.GetOriginalInstructions(method);
                    if (!body.Exists(code => code.operand is MethodInfo call &&
                        call.Name == "Enqueue" && call.DeclaringType?.FullName == "Waylith.Rendering.MeshDrawSubmission"))
                        continue;
                    int part = Array.FindIndex(parameters, argument => argument.Name == "submeshIndex");
                    string hook = part == -1 ? nameof(ClipDirect) : part == 5 && parameters[part].ParameterType == typeof(int)
                        ? nameof(ClipDirectPart) : null;
                    if (hook == null)
                        continue;
                    var patch = new HarmonyMethod(typeof(GlassDynamic), hook);
                    harmony.Patch(method, prefix: patch);
                    if (!IntegrationStatus.Registered(method, harmony.Id, patch.method))
                        throw new InvalidOperationException("Direct submission hook did not register.");
                }
                catch (Exception error)
                {
                    IntegrationStatus.NoteFailure("Glass direct submissions", method.ToString(), error);
                }
            }
        }

        private static bool ClipDirect(ref Mesh __0, ref Matrix4x4 __1)
        {
            int part = 0;
            return ClipSubmission(ref __0, ref __1, ref part);
        }

        private static bool ClipDirectPart(ref Mesh __0, ref Matrix4x4 __1, ref int __5) =>
            ClipSubmission(ref __0, ref __1, ref __5);

        internal static void Draw(GlassDrawBuffers buffers, Thing thing)
        {
            if (current != null)
                return;
            current = buffers;
            try
            {
                if (FactoryGlass.TryDraw(thing))
                    return;
                var position = thing.DrawPos;
                if (thing is Pawn || GlassViewStorage.HasNativeDraw(thing))
                {
                    thing.DynamicDrawPhaseAt((DrawPhase)0, position, false);
                    thing.DynamicDrawPhaseAt(DrawPhase.ParallelPreDraw, position, false);
                    thing.DynamicDrawPhaseAt(DrawPhase.Draw, position, false);
                }
                else if (thing.def.drawerType == DrawerType.RealtimeOnly)
                    thing.DynamicDrawPhaseAt(DrawPhase.Draw, position, false);
            }
            catch (Exception error)
            {
                Log.WarningOnce("[AASB2 Extended] Glass dynamic projection skipped " + thing.def.defName +
                    ": " + error.GetBaseException().Message, thing.def.defName.GetHashCode() ^ 173806);
            }
            finally
            {
                current = null;
            }
        }

        private static bool ClipSubmission(ref Mesh __0, ref Matrix4x4 __1, ref int __4)
        {
            if (overlayPawn is Pawn pawn && BandCompatibility.SameFloor(pawn.Map, pawn.Position,
                    new Vector3(__1.m03, 0f, __1.m23).ToIntVec3()))
                __1.m23 += overlayDrop;
            try
            {
                if (current == null)
                {
                    BandDraw.Project(ref __1);
                    return BandDraw.ClipProjectedEffect(ref __0, ref __1, ref __4);
                }
                var coverage = current.ProjectBounds(__0, __4, ref __1);
                if (coverage == GlassCoverage.Outside)
                    return false;
                if (coverage == GlassCoverage.Covered)
                    return true;
                var clipped = current.Clip(__0, __1, __4);
                if (clipped == null)
                    return false;
                __0 = clipped;
                __1 = Matrix4x4.identity;
                __4 = 0;
                return true;
            }
            catch (Exception error)
            {
                Log.WarningOnce("[AASB2 Extended] Glass mesh clipping skipped: " + error.Message, 16360841);
                return false;
            }
        }
    }

    public sealed class GlassDrawBuffers : MapComponent
    {
        private const int MaxMeshes = 4096;
        private readonly List<Mesh>[] pools = { new List<Mesh>(), new List<Mesh>() };
        private readonly List<Vector3> positions = new List<Vector3>();
        private readonly List<Vector2> uv = new List<Vector2>();
        private readonly List<Color32> colors = new List<Color32>();
        private readonly List<GlassStaticPrint.Vertex> a = new List<GlassStaticPrint.Vertex>(8);
        private readonly List<GlassStaticPrint.Vertex> b = new List<GlassStaticPrint.Vertex>(8);
        private readonly Dictionary<(Mesh mesh, int part), int[]> meshIndices = new Dictionary<(Mesh, int), int[]>();
        private LayerSubMesh output;
        private Dictionary<IntVec3, IntVec3> windows;
        private int frame = -1;
        private int used;
        private float altitude;
        private CellRect apertureBounds;
        private int attempted, readable, emittedTriangles;

        [DebugAction("AASB2 Extended", "Inspect glass draw budget", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        private static void InspectBudget()
        {
            var buffers = Find.CurrentMap?.GetComponent<GlassDrawBuffers>();
            if (buffers != null)
                DiagnosticReports.Write("glass-rendering", $"[AASB2 Extended] Glass draw frame={buffers.frame} attempts={buffers.attempted} " +
                    $"readable={buffers.readable} meshes={buffers.used} triangles={buffers.emittedTriangles} " +
                    $"pool={buffers.pools[0].Count}+{buffers.pools[1].Count} limit={MaxMeshes}");
        }

        public GlassDrawBuffers(Map map) : base(map) { }

        internal void Begin(Dictionary<IntVec3, IntVec3> mask, CellRect bounds, float layer)
        {
            windows = mask;
            apertureBounds = bounds;
            altitude = layer;
            if (frame != Time.frameCount)
            {
                frame = Time.frameCount;
                used = attempted = readable = emittedTriangles = 0;
                meshIndices.Clear();
            }
        }

        internal GlassCoverage ProjectBounds(Mesh mesh, int part, ref Matrix4x4 matrix)
        {
            if (mesh == null || !mesh.isReadable || part < 0 || part >= mesh.subMeshCount || mesh.vertexCount > 1024)
                return GlassCoverage.Partial;
            var bounds = mesh.bounds;
            var extent = bounds.extents;
            var center = matrix.MultiplyPoint3x4(bounds.center);
            float x = Math.Abs(matrix.m00) * extent.x + Math.Abs(matrix.m01) * extent.y + Math.Abs(matrix.m02) * extent.z;
            float z = Math.Abs(matrix.m20) * extent.x + Math.Abs(matrix.m21) * extent.y + Math.Abs(matrix.m22) * extent.z;
            var coverage = GlassFootprint.Classify(windows, apertureBounds, center.x - x, center.z - z,
                center.x + x, center.z + z, out var offset);
            if (coverage != GlassCoverage.Covered)
                return coverage;
            matrix.m03 += offset.x;
            matrix.m23 += offset.z;
            matrix.m10 *= GlassFootprint.DepthScale;
            matrix.m11 *= GlassFootprint.DepthScale;
            matrix.m12 *= GlassFootprint.DepthScale;
            matrix.m13 = matrix.m13 * GlassFootprint.DepthScale + altitude;
            return GlassCoverage.Covered;
        }

        internal Mesh Clip(Mesh source, Matrix4x4 matrix, int submesh)
        {
            attempted++;
            if (source == null || !source.isReadable || submesh < 0 || submesh >= source.subMeshCount ||
                source.vertexCount > 1024 || used >= MaxMeshes)
                return null;
            readable++;
            positions.Clear();
            uv.Clear();
            colors.Clear();
            source.GetVertices(positions);
            source.GetUVs(0, uv);
            source.GetColors(colors);
            if (!meshIndices.TryGetValue((source, submesh), out var indices))
            {
                indices = source.GetIndices(submesh);
                if (meshIndices.Count < 512)
                    meshIndices.Add((source, submesh), indices);
            }
            if (indices.Length % 3 != 0 || indices.Length > 3072)
                return null;
            var pool = pools[frame & 1];
            if (output == null)
            {
                var scratch = new Mesh();
                output = new LayerSubMesh(scratch, MatBases.LightOverlay, null);
            }
            output.verts.Clear();
            output.uvs.Clear();
            output.colors.Clear();
            output.tris.Clear();
            for (int i = 0; i < indices.Length; i += 3)
                GlassStaticPrint.ClipTriangle(output, Read(indices[i]), Read(indices[i + 1]), Read(indices[i + 2]),
                    windows, a, b, altitude, bounds: apertureBounds);
            if (output.tris.Count == 0)
                return null;
            if (used == pool.Count)
            {
                var created = new Mesh();
                created.MarkDynamic();
                pool.Add(created);
            }
            emittedTriangles += output.tris.Count / 3;
            var result = pool[used++];
            result.Clear();
            result.SetVertices(output.verts);
            result.SetUVs(0, output.uvs);
            result.SetColors(output.colors);
            result.SetTriangles(output.tris, 0);
            return result;

            GlassStaticPrint.Vertex Read(int index)
            {
                var p = matrix.MultiplyPoint3x4(positions[index]);
                return new GlassStaticPrint.Vertex(p,
                    index < uv.Count ? new Vector3(uv[index].x, uv[index].y, 0f) : default,
                    index < colors.Count ? colors[index] : new Color32(255, 255, 255, 255));
            }
        }

        public override void MapRemoved()
        {
            foreach (var pool in pools)
            {
                foreach (var mesh in pool)
                    UnityEngine.Object.Destroy(mesh);
                pool.Clear();
            }
            if (output != null)
                UnityEngine.Object.Destroy(output.mesh);
            output = null;
            windows = null;
            meshIndices.Clear();
        }
    }
}
