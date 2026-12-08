using System;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Rill
{
    /// <summary>
    /// What the shaders see of a <see cref="LiquidField"/>'s water open to the sky: per-column textures, set as globals
    /// (RillWater.hlsl) — where there is standing water and where a film, its surface height, its flow, slope, depth,
    /// white water, which liquid — and the highest ground per column (what the sky reaches: rain, wetness). What is
    /// shown eases toward the simulation, so puddle edges drift instead of flickering. Call <see cref="Update"/> once
    /// a drawn frame.
    /// </summary>
    public sealed class LiquidMaps : IDisposable
    {
        private static readonly int SkyTopId = Shader.PropertyToID("_RillSkyTop");
        private static readonly int SkyRectId = Shader.PropertyToID("_RillSkyRect");
        private static readonly int SkyReadyId = Shader.PropertyToID("_RillSkyReady");
        private static readonly int SkyWaterId = Shader.PropertyToID("_RillSkyWater");
        private static readonly int SkyWaterTexelId = Shader.PropertyToID("_RillSkyWaterTexel");
        private static readonly int WaterFlowId = Shader.PropertyToID("_RillWaterFlow");
        private static readonly int WaterShapeId = Shader.PropertyToID("_RillWaterShape");
        private static readonly int WaterKindId = Shader.PropertyToID("_RillWaterKind");
        private static readonly int LiquidAbsorbId = Shader.PropertyToID("_RillLiquidAbsorb");
        private static readonly int LiquidScatterId = Shader.PropertyToID("_RillLiquidScatter");
        private static readonly int RainLiquidId = Shader.PropertyToID("_RillRainLiquid");
        private static readonly int SlotAbsorbId = Shader.PropertyToID("_RillSlotAbsorb");
        private static readonly int SlotScatterId = Shader.PropertyToID("_RillSlotScatter");
        private static readonly int RainId = Shader.PropertyToID("_RillRain");
        private static readonly int FreezeId = Shader.PropertyToID("_RillWaterFreeze");
        private static readonly int FrozenTimeId = Shader.PropertyToID("_RillWaterFrozenTime");
        private static readonly int DebugId = Shader.PropertyToID("_RillWaterDebug");

        /// <summary>How hard it rains now, 0..1: raindrop rings on the water (and on ground drawn with RillRainRipples).</summary>
        public static float Rain
        {
            get => Shader.GetGlobalFloat(RainId);
            set => Shader.SetGlobalFloat(RainId, value);
        }

        /// <summary>Dev tools: stop the clock the water's waves, flow phases and rain rings move by (captures taken at different moments then show the same waves).</summary>
        public static void FreezeWaves(bool frozen, float at)
        {
            Shader.SetGlobalFloat(FrozenTimeId, at);
            Shader.SetGlobalFloat(FreezeId, frozen ? 1f : 0f);
        }

        /// <summary>
        /// Dev tools: an unlit view of what the water's shading is built from. 0 none, 1 flow, 2 alpha, 3 foam,
        /// 4 shading normal, 5 from the maps / edge / shore thickness, 6 depth, 7 the surface's own normal, 8 shore.
        /// </summary>
        public static float DebugView
        {
            get => Shader.GetGlobalFloat(DebugId);
            set => Shader.SetGlobalFloat(DebugId, value);
        }

        private readonly LiquidField _field;
        private readonly Vector3 _origin;
        private Texture2D _skyTop, _skyWater, _waterFlow, _waterShape, _waterKind;
        private ushort[] _skyPixels;
        private float _skyUploadAt;
        private NativeArray<half4> _skyWaterTarget, _skyWaterPixels;
        private NativeArray<int> _skyWaterMoving;
        private bool _skyWaterEasing;
        private NativeArray<half4> _waterFlowTarget, _waterFlowShown, _waterShapeTarget, _waterShapeShown, _waterKindTarget, _waterKindShown;
        private int _waterMapsIdle;

        /// <param name="origin">World position of the grid's zero: column (x, z) is centred at origin + (x, 0, z) · cell, heights are origin.y + the field's.</param>
        public LiquidMaps(LiquidField field, Vector3 origin)
        {
            _field = field;
            _origin = origin;
        }

        /// <summary>
        /// Per liquid type (index = type − 1, up to 8): <paramref name="absorb"/> rgb = absorption per metre, a = turbidity
        /// (0 clear … 1 opaque mud); <paramref name="scatter"/> rgb = the colour light picks up inside, a = surface
        /// roughness boost. Types left out are clear water. Each channel of the which-liquid map is drawn with the optics of
        /// the type it was given to (<see cref="LiquidField.SetKindSlot"/>): set the slots first.
        /// </summary>
        public void SetOptics(Vector4[] absorb, Vector4[] scatter)
        {
            var a = new Vector4[8];
            var s = new Vector4[8];
            for (var i = 0; i < 8; i++)
            {
                a[i] = absorb != null && i < absorb.Length ? absorb[i] : ClearWaterAbsorb;
                s[i] = scatter != null && i < scatter.Length ? scatter[i] : ClearWaterScatter;
            }

            Shader.SetGlobalVectorArray(LiquidAbsorbId, a);
            Shader.SetGlobalFloat(RainLiquidId, _field.RainType > 0 ? _field.RainType - 1 : 0);
            Shader.SetGlobalVectorArray(LiquidScatterId, s);
            var sa = new Vector4[LiquidWaterMapsJob.Kinds];
            var ss = new Vector4[LiquidWaterMapsJob.Kinds];
            for (var k = 0; k < sa.Length; k++)
            {
                var owner = Mathf.Clamp(_field.SlotOwner(k) - 1, 0, 7);
                sa[k] = a[owner];
                ss[k] = s[owner];
            }

            Shader.SetGlobalVectorArray(SlotAbsorbId, sa);
            Shader.SetGlobalVectorArray(SlotScatterId, ss);
        }

        /// <summary>The optics of clear water (see <see cref="SetOptics"/>).</summary>
        public static readonly Vector4 ClearWaterAbsorb = new Vector4(0.45f, 0.09f, 0.06f, 0f), ClearWaterScatter = new Vector4(0.03f, 0.12f, 0.13f, 0f);

        /// <summary>
        /// Brings the maps up to the simulation: once a drawn frame. <paramref name="snap"/>: at once, not eased (a
        /// capture then shows exactly this tick; the white water is run on a few seconds, to what this flow makes of it).
        /// </summary>
        public void Update(float deltaTime, bool snap = false)
        {
            if (!snap || _skyTop == null) UploadSkyTop();
            if (snap) _field.SkyWaterDirty = true;
            UploadSkyWater(deltaTime, snap);
        }

        /// <summary>Highest ground per column (world Y) for shaders: rain and wetness reach only what the sky sees.</summary>
        private void UploadSkyTop()
        {
            if (!_field.SkyDirty || Time.unscaledTime < _skyUploadAt) return;
            _skyUploadAt = Time.unscaledTime + 0.25f;
            _field.SkyDirty = false;
            int sx = _field.SizeX, sz = _field.SizeZ;
            var vs = _field.Cell;
            if (_skyTop == null)
            {
                _skyTop = new Texture2D(sx, sz, TextureFormat.RHalf, false, true)
                {
                    // The sky's floor per column is the smooth ground height, so it filters smoothly (no per-column steps).
                    name = "Sky Top", wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear,
                };
                _skyPixels = new ushort[sx * sz];
                var p = _origin;
                Shader.SetGlobalTexture(SkyTopId, _skyTop);
                Shader.SetGlobalVector(SkyRectId, new Vector4(p.x - vs * 0.5f, p.z - vs * 0.5f, 1f / (sx * vs), 1f / (sz * vs)));
            }

            var y0 = _origin.y;
            for (var z = 0; z < sz; z++)
            for (var x = 0; x < sx; x++)
                _skyPixels[z * sx + x] = Mathf.FloatToHalf(y0 + _field.SkyFloor(x, z));
            _skyTop.SetPixelData(_skyPixels, 0);
            _skyTop.Apply(false, false);
            Shader.SetGlobalFloat(SkyReadyId, 1f);
        }

        /// <summary>
        /// Per-column map of the water open to the sky (standing water, surface height, film) for the water shader and
        /// a ground shader that draws the film.
        /// </summary>
        private void UploadSkyWater(float deltaTime, bool snap)
        {
            int sx = _field.SizeX, sz = _field.SizeZ;
            var first = _skyWater == null || snap;
            if (_skyWater == null)
            {
                _skyWater = new Texture2D(sx, sz, TextureFormat.RGBAHalf, false, true)
                {
                    name = "Sky Water", wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear,
                };
                _skyWaterTarget = new NativeArray<half4>(sx * sz, Allocator.Persistent);
                _skyWaterPixels = new NativeArray<half4>(sx * sz, Allocator.Persistent);
                _skyWaterMoving = new NativeArray<int>(1, Allocator.Persistent);
                Shader.SetGlobalTexture(SkyWaterId, _skyWater);
                Shader.SetGlobalVector(SkyWaterTexelId, new Vector4(1f / sx, 1f / sz, sx, sz));
            }

            if (_field.SkyWaterDirty)
            {
                _field.WriteSkyWater(_skyWaterTarget, _origin.y);
                _skyWaterEasing = true;
            }

            UploadWaterMaps(deltaTime, snap);
            if (!_skyWaterEasing && !snap) return;
            _skyWaterMoving[0] = 0;
            new LiquidSkySmoothJob
            {
                Target = _skyWaterTarget, Shown = _skyWaterPixels, Moving = _skyWaterMoving,
                K = first ? 1f : 1f - Mathf.Exp(-deltaTime / 0.25f),
            }.Schedule(_skyWaterPixels.Length, 1024).Complete();
            _skyWaterEasing = _skyWaterMoving[0] != 0;
            _skyWater.SetPixelData(_skyWaterPixels, 0);
            _skyWater.Apply(false, false);
        }

        /// <summary>
        /// The open-sky water's flow and shape maps (<see cref="LiquidWaterMapsJob"/>) for the water shader, eased over a
        /// third of a second. Refreshed while any liquid moves, and for a moment after.
        /// </summary>
        private void UploadWaterMaps(float deltaTime, bool snap)
        {
            int sx = _field.SizeX, sz = _field.SizeZ;
            var first = _waterFlow == null;
            if (first)
            {
                Texture2D Map(string name) => new Texture2D(sx, sz, TextureFormat.RGBAHalf, false, true)
                {
                    name = name, wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear,
                };
                _waterFlow = Map("Water Flow");
                _waterShape = Map("Water Shape");
                _waterKind = Map("Water Kind");
                var n = sx * sz;
                _waterFlowTarget = new NativeArray<half4>(n, Allocator.Persistent);
                _waterFlowShown = new NativeArray<half4>(n, Allocator.Persistent);
                _waterShapeTarget = new NativeArray<half4>(n, Allocator.Persistent);
                _waterShapeShown = new NativeArray<half4>(n, Allocator.Persistent);
                _waterKindTarget = new NativeArray<half4>(n, Allocator.Persistent);
                _waterKindShown = new NativeArray<half4>(n, Allocator.Persistent);
                Shader.SetGlobalTexture(WaterKindId, _waterKind);
                Shader.SetGlobalTexture(WaterFlowId, _waterFlow);
                Shader.SetGlobalTexture(WaterShapeId, _waterShape);
            }

            // Still water has nothing to refresh: a moment after the last tile fell asleep and the last foam faded, the
            // maps rest too.
            if (!first && !snap && _waterMapsIdle > 90)
            {
                if (_field.ActiveCount > 0) _waterMapsIdle = 0;
                return;
            }

            // The white water moves on with the drawn frames (a capture of a frozen scene shows it settled: what a few
            // seconds of this flow make of it).
            var foam = false;
            if (snap)
            {
                for (var step = 0; step < 120; step++) foam = _field.AdvanceFoam(1f / 30f);
            }
            else if (!_field.Paused) foam = _field.AdvanceFoam(deltaTime);
            _waterMapsIdle = _field.ActiveCount > 0 || foam ? 0 : _waterMapsIdle + 1;
            _field.WriteWaterMaps(_waterFlowTarget, _waterShapeTarget, _waterKindTarget);
            var k = first || snap ? 1f : 1f - Mathf.Exp(-deltaTime / 0.3f);
            var a = new LiquidMapEaseJob { Target = _waterFlowTarget, Shown = _waterFlowShown, K = k }.Schedule(_waterFlowShown.Length, 2048);
            var b = new LiquidMapEaseJob { Target = _waterShapeTarget, Shown = _waterShapeShown, K = k }.Schedule(_waterShapeShown.Length, 2048);
            var kinds = new LiquidMapEaseJob { Target = _waterKindTarget, Shown = _waterKindShown, K = k }.Schedule(_waterKindShown.Length, 2048);
            JobHandle.CombineDependencies(a, b, kinds).Complete();
            _waterFlow.SetPixelData(_waterFlowShown, 0);
            _waterFlow.Apply(false, false);
            _waterShape.SetPixelData(_waterShapeShown, 0);
            _waterShape.Apply(false, false);
            _waterKind.SetPixelData(_waterKindShown, 0);
            _waterKind.Apply(false, false);
        }

        public void Dispose()
        {
            if (_skyTop != null)
            {
                Kill(_skyTop);
                _skyTop = null;
                Shader.SetGlobalFloat(SkyReadyId, 0f);
            }

            if (_skyWaterPixels.IsCreated) _skyWaterPixels.Dispose();
            if (_skyWaterTarget.IsCreated) _skyWaterTarget.Dispose();
            if (_skyWaterMoving.IsCreated) _skyWaterMoving.Dispose();
            if (_skyWater != null)
            {
                Kill(_skyWater);
                _skyWater = null;
                Shader.SetGlobalVector(SkyWaterTexelId, Vector4.zero); // no map: shaders read no water from it
            }

            if (_waterFlowTarget.IsCreated)
            {
                _waterFlowTarget.Dispose(); _waterFlowShown.Dispose(); _waterShapeTarget.Dispose(); _waterShapeShown.Dispose();
                _waterKindTarget.Dispose(); _waterKindShown.Dispose();
            }

            if (_waterFlow != null) Kill(_waterFlow);
            if (_waterShape != null) Kill(_waterShape);
            if (_waterKind != null) Kill(_waterKind);
            _waterFlow = _waterShape = _waterKind = null;
        }

        private static void Kill(UnityEngine.Object o)
        {
            if (Application.isPlaying) UnityEngine.Object.Destroy(o);
            else UnityEngine.Object.DestroyImmediate(o);
        }
    }
}
