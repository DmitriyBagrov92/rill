using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Rill
{
    /// <summary>
    /// Liquid as one continuous fluid over the ground: layered shallow water (virtual pipes).
    /// <para>
    /// The ground is a grid of square columns (half a metre, say). Every column holds a few <b>spans</b> — the open gaps
    /// between solid ground (the open sky above the field, a pit, a cave, a pocket). A span knows its floor and ceiling
    /// — the host's <see cref="ILiquidGround"/> says where they are — and how deep the liquid in it is (a
    /// float, metres — no cell units, no thresholds). Spans of
    /// neighbouring columns exchange liquid through the window where their height ranges overlap, driven by the difference
    /// of their heads through a pipe as deep as the water over the window (shallow-water behaviour: a sheet on a slope runs
    /// at Manning's speed, a pond sloshes); the flux has momentum (waves, a gush from a breached pocket) and the outflow is
    /// limited to what's there (mass is exact to float precision). A completely full span is slightly compressible: its head rises far
    /// above its ceiling, so pressure pushes liquid out through any opening (U-tubes, a shaft refilling from below).
    /// </para>
    /// <para>
    /// Rain lands in every span open to the sky; floors of turf, loose spoil and soil soak liquid in up to what they hold;
    /// pools in the open evaporate slowly. Runoff isn't programmed — water simply runs downhill and gathers in hollows.
    /// Ground edits (<see cref="MarkColumnsDirty"/>) rebuild the spans of the touched columns and carry their liquid over,
    /// so ground poured into a pool raises its level and the excess spills (displacement comes for free).
    /// </para>
    /// A host that keeps its own copy of the liquid (cells for saves, say) is told after each tick which columns changed
    /// (<see cref="ILiquidGround.LiquidChanged"/>) and may put liquid into the spans when the field is set up.
    /// All tuning numbers are in <see cref="LiquidTuning"/>. Heights are metres above the grid's own zero.
    /// </summary>
    public sealed partial class LiquidField : IDisposable
    {
        public const int MaxSpans = 6;
        /// <summary>Fixed simulation rate (Hz) and substeps per tick.</summary>
        public const int TickRate = 60;
        public const int Substeps = 2;
        /// <summary>Liquid shallower than this (m) counts as dry: no surface, no flow out.</summary>
        public const float WetDepth = 0.0005f;
        /// <summary>Columns per side of an activity tile.</summary>
        public const int TileSize = 16;
        private const int QuietTicksToSleep = LiquidTuning.QuietTicksToSleep;
        private const float MeshEpsilon = LiquidTuning.MeshEpsilon;

        private readonly ILiquidGround _ground;
        private readonly float _vs, _top;
        private readonly int _sx, _sz, _cols, _tilesX, _tilesZ;
        private readonly byte _water, _rain;
        private NativeArray<byte> _count, _type, _kind, _typePrev, _wake, _oldCount, _oldType;
        private NativeArray<float> _floor, _ceil, _depth, _mud, _mudPrev, _moist, _activity, _speed, _soakDebt, _flowRates;
        private NativeArray<float> _oldFloor, _oldCeil, _oldDepth, _oldMud; // the spans a rebuilt column had, while its liquid is carried over
        private NativeArray<float4> _flux;
        private NativeArray<int4> _target;
        // Per type (index = type − 1): its traits, and the slot of the which-liquid map it is drawn in.
        private NativeArray<LiquidTraitsData> _traits;
        private NativeArray<byte> _slots;
        private readonly byte[] _slotOwner = { 1, 2, 3, 4 }; // the type each channel of the which-liquid map draws
        private NativeArray<float> _age, _agePrev; // seconds since each span's liquid was poured (only liquids that cure)
        private NativeList<LiquidCured> _cured;
        private float[] _rebuildAge = new float[64];
        private bool _anyCure;
        private NativeArray<float2> _vel;
        private NativeList<int> _active;
        private NativeList<int> _rebuild;
        private readonly bool[] _tileActive;
        private readonly int[] _tileQuiet;
        private NativeArray<float> _tileChange, _tileSpeed, _tileMoved, _tileLo, _tileHi;
        private NativeArray<byte> _tileActiveFlags;
        private readonly HashSet<int> _dirtyColumns = new HashSet<int>();
        // Columns whose spans stay but whose floor / ceiling heights may have moved (a host whose drawn ground is smoothed
        // reshapes it several columns around an edit: ILiquidGround.Reach).
        private readonly HashSet<int> _dirtyGround = new HashSet<int>();
        private NativeList<int> _refreshList;
        private float _acc;
        private int _tick;
        private float _surfaceDt;

        /// <param name="ground">Where the ground is: the floors and ceilings of every column's open gaps.</param>
        /// <param name="sizeX">Columns along x.</param>
        /// <param name="sizeZ">Columns along z.</param>
        /// <param name="cell">Side of a column (m).</param>
        /// <param name="top">The height (m) no liquid surface is ever reported above (the top of the host's world).</param>
        /// <param name="flowRates">Per liquid type (index = type − 1): 1 = water; lower flows more sluggishly. None = one liquid.
        /// The rest of how each type behaves: <see cref="SetTraits"/>.</param>
        /// <param name="waterType">The type that is water, if any: rainwater mixes into it as its muddiness.</param>
        /// <param name="rainType">The type that is rainwater, if any (what <see cref="Step"/>'s rain adds).</param>
        public LiquidField(ILiquidGround ground, int sizeX, int sizeZ, float cell, float top, float[] flowRates = null, byte waterType = 0, byte rainType = 0)
        {
            _ground = ground ?? throw new ArgumentNullException(nameof(ground));
            _sx = sizeX;
            _sz = sizeZ;
            _top = top;
            _vs = cell;
            _cols = sizeX * sizeZ;
            _water = waterType;
            _rain = rainType;
            _tilesX = (sizeX + TileSize - 1) / TileSize;
            _tilesZ = (sizeZ + TileSize - 1) / TileSize;
            var spans = _cols * MaxSpans;
            _count = new NativeArray<byte>(_cols, Allocator.Persistent);
            _type = new NativeArray<byte>(spans, Allocator.Persistent);
            _typePrev = new NativeArray<byte>(spans, Allocator.Persistent);
            _kind = new NativeArray<byte>(spans, Allocator.Persistent);
            _floor = new NativeArray<float>(spans, Allocator.Persistent);
            _ceil = new NativeArray<float>(spans, Allocator.Persistent);
            _depth = new NativeArray<float>(spans, Allocator.Persistent);
            _mud = new NativeArray<float>(spans, Allocator.Persistent);
            _mudPrev = new NativeArray<float>(spans, Allocator.Persistent);
            _oldCount = new NativeArray<byte>(_cols, Allocator.Persistent);
            _oldType = new NativeArray<byte>(spans, Allocator.Persistent);
            _oldFloor = new NativeArray<float>(spans, Allocator.Persistent);
            _oldCeil = new NativeArray<float>(spans, Allocator.Persistent);
            _oldDepth = new NativeArray<float>(spans, Allocator.Persistent);
            _oldMud = new NativeArray<float>(spans, Allocator.Persistent);
            _flux = new NativeArray<float4>(spans, Allocator.Persistent);
            _target = new NativeArray<int4>(spans, Allocator.Persistent);
            _vel = new NativeArray<float2>(spans, Allocator.Persistent);
            _moist = new NativeArray<float>(_cols, Allocator.Persistent);
            _activity = new NativeArray<float>(_cols, Allocator.Persistent);
            _speed = new NativeArray<float>(_cols, Allocator.Persistent);
            _soakDebt = new NativeArray<float>(_cols, Allocator.Persistent);
            _refreshList = new NativeList<int>(1024, Allocator.Persistent);
            _wake = new NativeArray<byte>(_tilesX * _tilesZ, Allocator.Persistent);
            _flowRates = new NativeArray<float>(Mathf.Max(1, flowRates?.Length ?? 0), Allocator.Persistent);
            for (var i = 0; flowRates != null && i < flowRates.Length; i++) _flowRates[i] = Mathf.Max(0.05f, flowRates[i]);
            if (flowRates == null || flowRates.Length == 0) _flowRates[0] = 1f;
            _active = new NativeList<int>(1024, Allocator.Persistent);
            _rebuild = new NativeList<int>(256, Allocator.Persistent);
            _tileActive = new bool[_tilesX * _tilesZ];
            _tileQuiet = new int[_tileActive.Length];
            _tileChange = new NativeArray<float>(_tileActive.Length, Allocator.Persistent);
            _tileSpeed = new NativeArray<float>(_tileActive.Length, Allocator.Persistent);
            _tileActiveFlags = new NativeArray<byte>(_tileActive.Length, Allocator.Persistent);
            _tileMoved = new NativeArray<float>(_tileActive.Length, Allocator.Persistent);
            _tileLo = new NativeArray<float>(_tileActive.Length, Allocator.Persistent);
            _tileHi = new NativeArray<float>(_tileActive.Length, Allocator.Persistent);
            for (var i = 0; i < _target.Length; i++) _target[i] = new int4(-1);
            _traits = new NativeArray<LiquidTraitsData>(255, Allocator.Persistent);
            _slots = new NativeArray<byte>(255, Allocator.Persistent);
            for (var i = 0; i < 255; i++)
            {
                _traits[i] = LiquidTraitsData.From(LiquidTraits.Default(i + 1 == (waterType != 0 ? waterType : 1))); // as before: the water dries
                _slots[i] = (byte)Mathf.Min(i, LiquidWaterMapsJob.Kinds - 1);
            }

            _age = new NativeArray<float>(spans, Allocator.Persistent);
            _agePrev = new NativeArray<float>(spans, Allocator.Persistent);
            _cured = new NativeList<LiquidCured>(64, Allocator.Persistent);
            Face = ground as ILiquidFace;
            Init();
        }

        /// <summary>How liquid <paramref name="type"/> behaves (soaking, rain, drying, sticking, setting).</summary>
        public void SetTraits(byte type, LiquidTraits traits)
        {
            if (type == 0) return;
            _traits[type - 1] = LiquidTraitsData.From(traits);
            _anyCure = false;
            for (var i = 0; i < _traits.Length; i++) _anyCure |= _traits[i].CureSeconds > 0f;
        }

        /// <summary>The traits liquid <paramref name="type"/> has now.</summary>
        public LiquidTraits TraitsOf(byte type)
        {
            if (type == 0) return default;
            var t = _traits[type - 1];
            return new LiquidTraits
            {
                Soaks = t.Soaks != 0, TakesRain = t.TakesRain != 0, Evaporates = t.Evaporates != 0, StickDepth = t.StickDepth,
                CureSeconds = t.CureSeconds,
            };
        }

        /// <summary>
        /// Which channel (0..3) of the which-liquid map (<see cref="WriteWaterMaps"/>, the shader's optics) liquid
        /// <paramref name="type"/> is drawn with. Default: type − 1, the fourth and later types share the last one.
        /// </summary>
        public void SetKindSlot(byte type, int slot)
        {
            if (type == 0) return;
            var k = (byte)Mathf.Clamp(slot, 0, LiquidWaterMapsJob.Kinds - 1);
            _slots[type - 1] = k;
            _slotOwner[k] = type;
        }

        /// <summary>The type whose optics channel <paramref name="slot"/> of the which-liquid map is drawn with (the last given it; by default slot + 1).</summary>
        public byte SlotOwner(int slot) => _slotOwner[Mathf.Clamp(slot, 0, _slotOwner.Length - 1)];

        /// <summary>
        /// Liquid that set during the last <see cref="Step"/> or <see cref="StepTicks"/> call
        /// (<see cref="LiquidTraits.CureSeconds"/>): it has left the field; the host makes it solid.
        /// </summary>
        public NativeArray<LiquidCured> Cured => _cured.AsArray();

        /// <summary>Seconds since the liquid in span s was poured (liquids that cure; 0 for the rest).</summary>
        public float AgeOf(int s) => s < 0 ? 0f : _age[s];

        public byte WaterType => _water;
        public byte RainType => _rain;
        /// <summary>Side of a column (m).</summary>
        public float Cell => _vs;
        public int SizeX => _sx;
        public int SizeZ => _sz;
        /// <summary>The ground the field stands on.</summary>
        public ILiquidGround Ground => _ground;

        /// <summary>The spans' arrays and the grid's measures, as the ground is handed them.</summary>
        public LiquidSpans Spans => new LiquidSpans
        {
            Count = _count, Kind = _kind, Type = _type, Floor = _floor, Ceil = _ceil, Depth = _depth, Mud = _mud, Activity = _activity,
            Wake = _wake, SizeX = _sx, SizeZ = _sz, TilesX = _tilesX, TileSize = TileSize, Cell = _vs, Water = _water, Rain = _rain,
        };

        // ---- read access for the mesher, the sky map and tests (spans of column c are c·MaxSpans … + Count[c] − 1) ----
        public NativeArray<byte> Count => _count;
        public NativeArray<float> Floor => _floor;
        public NativeArray<float> Ceil => _ceil;
        public NativeArray<float> Depth => _depth;
        public NativeArray<byte> Type => _type;
        public NativeArray<float> Mud => _mud;
        /// <summary>Water soaked into the ground under each column (m), per column (not per span).</summary>
        public NativeArray<float> Moist => _moist;
        public NativeArray<float2> Velocity => _vel;
        public NativeArray<float4> Flux => _flux;
        public NativeArray<int4> Target => _target;

        /// <summary>Active (simulated) tiles right now.</summary>
        public int ActiveCount
        {
            get
            {
                var n = 0;
                foreach (var a in _tileActive) if (a) n++;
                return n;
            }
        }

        /// <summary>How busy the liquid was in the last tick: the sum over active columns of their largest depth change × column area (m³, debug).</summary>
        public float LastMoved { get; private set; }

        /// <summary>The sky's floor per column changed (ground edits): shaders need a new sky map.</summary>
        public bool SkyDirty { get; set; } = true;

        /// <summary>Open-sky water changed since <see cref="WriteSkyWater"/> last ran.</summary>
        public bool SkyWaterDirty { get; set; } = true;

        /// <summary>Fills the per-column map of water open to the sky (see <see cref="LiquidSkyMapJob"/>).</summary>
        public void WriteSkyWater(NativeArray<half4> map, float originY)
        {
            SkyWaterDirty = false;
            new LiquidSkyMapJob
            {
                Count = _count, Floor = _floor, Ceil = _ceil, Depth = _depth, Mud = _mud, Flux = _flux, Target = _target, Map = map,
                OriginY = originY, VoxelSize = _vs, SizeX = _sx, SizeZ = _sz,
            }.Schedule(_cols, 512).Complete();
        }

        /// <summary>Fills the per-column flow and shape maps of the water open to the sky (see <see cref="LiquidWaterMapsJob"/>).</summary>
        public void WriteWaterMaps(NativeArray<half4> flow, NativeArray<half4> shape, NativeArray<half4> kind)
        {
            EnsureFoam();
            new LiquidWaterMapsJob
            {
                Count = _count, Floor = _floor, Ceil = _ceil, Depth = _depth, Vel = _vel, Foam = _foam, Type = _type, Flow = flow,
                Shape = shape, Kind = kind, Slots = _slots, SizeX = _sx, SizeZ = _sz, VoxelSize = _vs, Water = _water, Rain = _rain,
            }.Schedule(_cols, 512).Complete();
        }

        private NativeArray<float> _foam, _foamNext, _impact, _impactY;
        private NativeList<int> _falls;
        private NativeArray<int> _anyFoam;

        /// <summary>White water 0..1 of each column's water open to the sky (<see cref="LiquidFoamJob"/>).</summary>
        public NativeArray<float> Foam
        {
            get
            {
                EnsureFoam();
                return _foam;
            }
        }

        /// <summary>Columns water is falling into right now (as of the last <see cref="AdvanceFoam"/>).</summary>
        public NativeArray<int> Falls
        {
            get
            {
                EnsureFoam();
                return _falls.AsArray();
            }
        }

        /// <summary>How hard water lands in a column, 0..1, and the height (grid metres) of the surface it lands on.</summary>
        public float FallStrength(int column, out float surface)
        {
            EnsureFoam();
            surface = _impactY[column];
            return _impact[column];
        }

        private void EnsureFoam()
        {
            if (_foam.IsCreated) return;
            _foam = new NativeArray<float>(_cols, Allocator.Persistent);
            _foamNext = new NativeArray<float>(_cols, Allocator.Persistent);
            _impact = new NativeArray<float>(_cols, Allocator.Persistent);
            _impactY = new NativeArray<float>(_cols, Allocator.Persistent);
            _falls = new NativeList<int>(64, Allocator.Persistent);
            _anyFoam = new NativeArray<int>(1, Allocator.Persistent);
        }

        /// <summary>
        /// Moves the white water on by <paramref name="dt"/> seconds: makes it where the water churns, riffles or lands from
        /// a ledge, carries it with the flow and fades it. A look, not a part of the simulation — the caller advances it
        /// once a drawn frame. Returns whether any foam is left.
        /// </summary>
        public bool AdvanceFoam(float dt)
        {
            EnsureFoam();
            new LiquidFoamJob
            {
                Count = _count, Floor = _floor, Ceil = _ceil, Depth = _depth, Prev = _foam, Vel = _vel, Flux = _flux, Target = _target,
                Next = _foamNext, Impact = _impact, ImpactY = _impactY, SizeX = _sx, SizeZ = _sz, VoxelSize = _vs,
                Dt = math.clamp(dt, 0f, 0.1f),
            }.Schedule(_cols, 512).Complete();
            (_foam, _foamNext) = (_foamNext, _foam);
            new LiquidFallListJob { Impact = _impact, Foam = _foam, Falls = _falls, AnyFoam = _anyFoam }.Run();
            return _anyFoam[0] != 0;
        }

        /// <summary>Raised after a tick for each tile whose liquid surface changed: the column box (inclusive) and its height range (m).</summary>
        public event Action<int, int, int, int, float, float> SurfaceChanged;

        public int Column(int x, int z) => z * _sx + x;

        /// <summary>Floor (m, grid-local) of the span open to the sky in column (x,z) — what rain lands on; −1000 if none.</summary>
        public float SkyFloor(int x, int z)
        {
            var c = Column(x, z);
            int n = _count[c];
            if (n == 0) return -1000f;
            var s = c * MaxSpans + n - 1;
            return _ceil[s] > LiquidMath.Sky * 0.5f ? _floor[s] : -1000f;
        }

        /// <summary>
        /// What the floor of this one column is made of changed (see <see cref="LiquidSpans.Kind"/>), not where it is:
        /// its spans are rebuilt before the next tick; nothing around it is looked at.
        /// </summary>
        public void MarkColumnDirty(int x, int z) => _dirtyColumns.Add(Column(x, z));

        // ------------------------------------------------------------------ setup

        /// <summary>Builds every column's spans and takes the liquid the ground holds, if it holds any (generation, a loaded save).</summary>
        private void Init()
        {
            var all = new NativeArray<int>(_cols, Allocator.TempJob);
            for (var i = 0; i < _cols; i++) all[i] = i;
            _ground.BuildSpans(all, Spans, true);
            all.Dispose();
            for (var c = 0; c < _cols; c++) _dirtyGround.Add(c);
            FollowGround();
            SkyDirty = true;
            // Whatever isn't at rest (a pocket broken open in the save, a pool mid-flow) settles from here.
            for (var c = 0; c < _cols; c++)
            {
                int n = _count[c];
                for (var k = 0; k < n; k++)
                {
                    if (_depth[c * MaxSpans + k] > 0f)
                    {
                        WakeColumn(c);
                        break;
                    }
                }
            }
        }

        // ------------------------------------------------------------------ edits

        /// <summary>
        /// Ground changed in this column box (inclusive): its spans are rebuilt before the next tick, and the heights of
        /// the spans around it are looked at again, as far out as the ground says an edit reaches
        /// (<see cref="ILiquidGround.Reach"/>).
        /// </summary>
        public void MarkColumnsDirty(int x0, int z0, int x1, int z1)
        {
            for (var z = Mathf.Max(0, z0); z <= Mathf.Min(_sz - 1, z1); z++)
            for (var x = Mathf.Max(0, x0); x <= Mathf.Min(_sx - 1, x1); x++)
                _dirtyColumns.Add(Column(x, z));

            var reach = _ground.Reach;
            for (var z = Mathf.Max(0, z0 - reach); z <= Mathf.Min(_sz - 1, z1 + reach); z++)
            for (var x = Mathf.Max(0, x0 - reach); x <= Mathf.Min(_sx - 1, x1 + reach); x++)
                _dirtyGround.Add(Column(x, z));
        }

        /// <summary>Span of column c whose height range holds <paramref name="y"/> (m, grid-local), or the nearest one above it; −1 if none.</summary>
        public int SpanAt(int c, float y)
        {
            int n = _count[c];
            var best = -1;
            for (var k = 0; k < n; k++)
            {
                var s = c * MaxSpans + k;
                if (y >= _floor[s] - 0.05f && y <= _ceil[s] + 0.05f) return s;
                if (best < 0 && _floor[s] > y) best = s;
            }

            return best;
        }

        /// <summary>Pours <paramref name="volume"/> m³ of liquid <paramref name="type"/> into the span at (x, y, z). Returns m³ added.</summary>
        public float Add(int x, int z, float y, byte type, float volume, float mud = -1f)
        {
            if (volume <= 0f || type == 0 || x < 0 || z < 0 || x >= _sx || z >= _sz) return 0f;
            var c = Column(x, z);
            var s = SpanAt(c, y);
            if (s < 0) return 0f;
            var t = _type[s];
            var family = LiquidMath.Family(t, _water, _rain) && LiquidMath.Family(type, _water, _rain);
            if (t != 0 && t != type && !family && _depth[s] > WetDepth) return 0f; // never mixes oil into water
            var area = _vs * _vs;
            var d = volume / area;
            var m = mud >= 0f ? mud : type == _rain ? 1f : 0f;
            var old = _depth[s];
            _mud[s] = old + d > 0f ? (_mud[s] * old + m * d) / (old + d) : m;
            // A fresh portion makes a curing layer younger by its share of the volume.
            _age[s] = old > WetDepth && old + d > 0f ? _age[s] * old / (old + d) : 0f;
            _depth[s] = old + d;
            _type[s] = t == 0 || old <= WetDepth ? (type == _rain && _water != 0 ? _water : type) : t;
            if (family && _water != 0) _type[s] = _water;
            WakeColumn(c);
            MarkChanged(c, _floor[s], _floor[s] + _depth[s]);
            return volume;
        }

        /// <summary>Takes up to <paramref name="volume"/> m³ of the liquid in span s. Returns m³ taken.</summary>
        public float Remove(int s, float volume)
        {
            if (s < 0 || volume <= 0f) return 0f;
            var area = _vs * _vs;
            var have = _depth[s] * area;
            var take = Mathf.Min(have, volume);
            if (take <= 0f) return 0f;
            _depth[s] = (have - take) / area;
            if (_depth[s] <= 1e-6f)
            {
                _depth[s] = 0f;
                _type[s] = 0;
                _mud[s] = 0f;
                _age[s] = 0f;
            }

            var c = s / MaxSpans;
            WakeColumn(c);
            MarkChanged(c, _floor[s], _floor[s] + _depth[s] + 0.01f);
            return take;
        }

        /// <summary>Liquid at a grid-local point: type (0 = none), how far under the surface (m), the surface height (m).</summary>
        public byte SampleAt(int x, int z, float y, out float under, out float surface) => SampleAt(x, z, y, out under, out surface, out _);

        /// <inheritdoc cref="SampleAt(int,int,float,out float,out float)"/>
        public byte SampleAt(int x, int z, float y, out float under, out float surface, out int span)
        {
            under = 0f;
            surface = float.NegativeInfinity;
            span = -1;
            if (x < 0 || z < 0 || x >= _sx || z >= _sz) return 0;
            var c = Column(x, z);
            int n = _count[c];
            for (var k = 0; k < n; k++)
            {
                var s = c * MaxSpans + k;
                if (y < _floor[s] - 0.05f || y > _ceil[s] + 0.05f) continue;
                if (_depth[s] <= WetDepth) return 0;
                surface = LiquidMath.Surface(_floor[s], _ceil[s], _depth[s]);
                if (y > surface) return 0;
                under = surface - y;
                span = s;
                return _type[s];
            }

            return 0;
        }

        /// <summary>Floor (m, grid-local) of the span at (x, y, z) as the liquid sees the ground, or −∞ if there is none.</summary>
        public float FloorAt(int x, int z, float y)
        {
            if (x < 0 || z < 0 || x >= _sx || z >= _sz) return float.NegativeInfinity;
            var s = SpanAt(Column(x, z), y);
            return s < 0 ? float.NegativeInfinity : _floor[s];
        }

        /// <summary>Surface height (m) of the liquid in the span of column (x,z) that holds height y (or the one above it), −∞ when dry.</summary>
        public float SurfaceAt(int x, int z, float y)
        {
            if (x < 0 || z < 0 || x >= _sx || z >= _sz) return float.NegativeInfinity;
            var s = SpanAt(Column(x, z), y);
            if (s < 0 || _depth[s] <= WetDepth) return float.NegativeInfinity;
            return LiquidMath.Surface(_floor[s], _ceil[s], _depth[s]);
        }

        /// <summary>
        /// Something moving through the liquid at (x, y, z) shoves <paramref name="volume"/> m³ of it one column along
        /// (<paramref name="dirX"/>, <paramref name="dirZ"/>): a bow wave that then runs and sloshes back by itself.
        /// </summary>
        public void Disturb(int x, int z, float y, float dirX, float dirZ, float volume)
        {
            if (volume <= 0f || x < 0 || z < 0 || x >= _sx || z >= _sz) return;
            var s = SpanAt(Column(x, z), y);
            if (s < 0 || _depth[s] <= 0.02f) return;
            int nx = x, nz = z;
            if (Mathf.Abs(dirX) >= Mathf.Abs(dirZ)) nx += dirX > 0f ? 1 : -1;
            else nz += dirZ > 0f ? 1 : -1;
            if (nx < 0 || nz < 0 || nx >= _sx || nz >= _sz) return;
            var n = SpanAt(Column(nx, nz), y);
            if (n < 0 || n == s || !LiquidMath.Compatible(_type[s], _type[n], _water, _rain)) return;
            var area = _vs * _vs;
            var d = Mathf.Min(volume / area, _depth[s] * 0.5f);
            var old = _depth[n];
            _mud[n] = old + d > 0f ? (_mud[n] * old + _mud[s] * d) / (old + d) : _mud[s];
            if (_type[n] == 0) _type[n] = _type[s];
            _depth[s] -= d;
            _depth[n] = old + d;
            WakeColumn(Column(x, z));
        }

        /// <summary>Dev tools and tests: the ground everywhere has soaked up all it can hold, so nothing more infiltrates.</summary>
        public void SaturateGround()
        {
            for (var c = 0; c < _cols; c++) _moist[c] = 100f;
        }

        /// <summary>Velocity (m/s, xz) of the liquid in span s.</summary>
        public Vector2 VelocityOf(int s) => s < 0 ? Vector2.zero : new Vector2(_vel[s].x, _vel[s].y);

        /// <summary>Total liquid (m³) of a type; groundwater and rainwater are split by their muddiness.</summary>
        public float Total(byte type)
        {
            var area = _vs * _vs;
            double sum = 0;
            for (var s = 0; s < _depth.Length; s++)
            {
                var d = _depth[s];
                if (d <= 0f) continue;
                var t = _type[s];
                if (type == _rain && _rain != 0 && t == _water) sum += d * _mud[s];
                else if (type == _water && t == _water) sum += d * (1f - _mud[s]);
                else if (t == type) sum += d;
            }

            return (float)(sum * area);
        }

        /// <summary>The lowest floor that has liquid on it (m); <see cref="float.MaxValue"/> when there is none.</summary>
        public float Lowest()
        {
            var lo = float.MaxValue;
            for (var c = 0; c < _cols; c++)
            for (var k = 0; k < _count[c]; k++)
            {
                var s = c * MaxSpans + k;
                if (_depth[s] > 0f) lo = Mathf.Min(lo, _floor[s]);
            }

            return lo;
        }

        /// <summary>The highest liquid surface (m); <see cref="float.MinValue"/> when there is none.</summary>
        public float Highest()
        {
            var hi = float.MinValue;
            for (var c = 0; c < _cols; c++)
            for (var k = 0; k < _count[c]; k++)
            {
                var s = c * MaxSpans + k;
                if (_depth[s] > 0f) hi = Mathf.Max(hi, LiquidMath.Surface(_floor[s], _ceil[s], _depth[s]));
            }

            return hi;
        }

        /// <summary>All liquid (m³), every type.</summary>
        public float TotalVolume()
        {
            double sum = 0;
            for (var s = 0; s < _depth.Length; s++) sum += _depth[s];
            return (float)(sum * _vs * _vs);
        }

        // ------------------------------------------------------------------ simulation

        /// <summary>
        /// Advances the fluid by <paramref name="dt"/> seconds of game time with rain falling at
        /// <paramref name="rainMetersPerMinute"/> on open ground. Runs whole fixed ticks (at most a few per call).
        /// </summary>
        public void Step(float dt, float rainMetersPerMinute)
        {
            _cured.Clear();
            if (Paused) return;
            _acc += dt;
            var tickDt = 1f / TickRate;
            var ticks = 0;
            while (_acc >= tickDt && ticks < 3)
            {
                _acc -= tickDt;
                Tick(tickDt, rainMetersPerMinute);
                ticks++;
            }

            if (_acc > tickDt) _acc = tickDt; // don't spiral after a hitch
        }

        /// <summary>Dev tools and tests: while set, <see cref="Step"/> does nothing (the state is frozen; <see cref="StepTicks"/> still runs).</summary>
        public bool Paused { get; set; }

        /// <summary>
        /// Evaporation (m of water a minute) the host's sun drives: open water of a liquid that evaporates
        /// (<see cref="LiquidTraits.Evaporates"/>) under the sky loses depth at this rate — ponds sink and puddles dry, not
        /// only films — and the ground under the sky dries at <see cref="LiquidTuning.GroundEvaporationShare"/> of it. Never
        /// while it rains, never under a roof. 0 (the default): only thin films dry off, as before.
        /// </summary>
        public float EvaporationMetersPerMinute { get; set; }

        /// <summary>Fixed ticks run so far.</summary>
        public int TickCount => _tick;

        /// <summary>Runs exactly <paramref name="ticks"/> fixed ticks now, whatever the frame time (deterministic runs).</summary>
        public void StepTicks(int ticks, float rainMetersPerMinute)
        {
            _cured.Clear();
            for (var i = 0; i < ticks; i++) Tick(1f / TickRate, rainMetersPerMinute);
        }

        private void Tick(float dt, float rainMetersPerMinute)
        {
            _tick++;
            RebuildDirtyColumns();
            FlyDrops(dt);

            _surfaceDt += dt;
            if (_tick % LiquidTuning.SoakEvery == 0)
            {
                if (_anyCure)
                {
                    if (_cured.Capacity < _cured.Length + _cols * MaxSpans) _cured.Capacity = _cured.Length + _cols * MaxSpans;
                    new LiquidCureJob
                    {
                        Count = _count, Floor = _floor, Depth = _depth, Mud = _mud, Type = _type, Age = _age, Activity = _activity,
                        Wake = _wake, Traits = _traits, Cured = _cured.AsParallelWriter(), SizeX = _sx, TilesX = _tilesX,
                        TileSize = TileSize, Dt = _surfaceDt, VoxelSize = _vs,
                    }.Schedule(_cols, 256).Complete();
                }

                new LiquidSoakJob
                {
                    Count = _count, Ceil = _ceil, Depth = _depth, Type = _type, Mud = _mud, Kind = _kind, Moist = _moist,
                    Activity = _activity, Debt = _soakDebt, Wake = _wake, SizeX = _sx, TilesX = _tilesX, TileSize = TileSize,
                    Dt = _surfaceDt, Rain = rainMetersPerMinute / 60f, Water = _water != 0 ? _water : (byte)1, Traits = _traits,
                    Evaporation = Mathf.Max(0f, EvaporationMetersPerMinute) / 60f,
                }.Schedule(_cols, 256).Complete();
                _surfaceDt = 0f;
            }

            TakeWakes();
            BuildActiveList();
            if (_active.Length == 0) return;

            var sub = dt / Substeps;
            var moved = 0f;
            // The jobs of a tick wait for each other on the worker threads, not on the main one: it waits only for each
            // substep's fluxes (the tiles they wake decide the next jobs' columns) and for the tiles' stats at the end.
            // (Each wait costs a round trip to the workers: seven a tick were a tenth of it and more, 0.3.0.)
            var applied = default(JobHandle);
            for (var k = 0; k < Substeps; k++)
            {
                new LiquidFluxJob
                {
                    Columns = _active.AsArray(), Count = _count, Floor = _floor, Ceil = _ceil, Depth = _depth, Type = _type,
                    FlowRates = _flowRates, Traits = _traits, Flux = _flux, Target = _target, Wake = _wake,
                    SizeX = _sx, SizeZ = _sz, TilesX = _tilesX, TileSize = TileSize, Dt = sub, VoxelSize = _vs,
                    Water = _water, Rain = _rain,
                    Mud = _mud, Age = _age, MudPrev = _mudPrev, TypePrev = _typePrev, AgePrev = _agePrev, Cures = _anyCure,
                }.Schedule(_active.Length, 32, applied).Complete();

                // Liquid flowing over a tile border wakes the tile it flows into before anything is applied. (Its columns
                // were not in the fluxes' list: the snapshot is taken again, for all of them.)
                var snapshot = default(JobHandle);
                if (TakeWakes())
                {
                    BuildActiveList();
                    snapshot = new LiquidSnapshotJob
                        {
                            Columns = _active.AsArray(), Count = _count, Mud = _mud, Type = _type, MudPrev = _mudPrev, TypePrev = _typePrev,
                            Age = _age, AgePrev = _agePrev, Cures = _anyCure,
                        }
                        .Schedule(_active.Length, 128);
                }

                applied = new LiquidApplyJob
                {
                    Columns = _active.AsArray(), Count = _count, Floor = _floor, Ceil = _ceil, Flux = _flux, Target = _target,
                    MudPrev = _mudPrev, TypePrev = _typePrev, Depth = _depth, Mud = _mud, Type = _type, Vel = _vel, Age = _age,
                    AgePrev = _agePrev, Cures = _anyCure,
                    Activity = _activity, Speed = _speed, SizeX = _sx, SizeZ = _sz, Dt = sub, VoxelSize = _vs,
                }.Schedule(_active.Length, 32, snapshot);
            }

            // Tiles: what changed (meshes, saves), what went quiet (sleep).
            new LiquidTileStatsJob
            {
                TileActive = _tileActiveFlags, Count = _count, Floor = _floor, Ceil = _ceil, Depth = _depth, Activity = _activity,
                Speed = _speed, TileChange = _tileChange, TileSpeed = _tileSpeed, TileMoved = _tileMoved, TileLo = _tileLo,
                TileHi = _tileHi, SizeX = _sx, SizeZ = _sz, TilesX = _tilesX,
            }.Schedule(_tileActive.Length, 4, applied).Complete();
            for (var t = 0; t < _tileActive.Length; t++) moved += _tileMoved[t];
            LastMoved = moved * _vs * _vs;
            _ground.LiquidChanged(_active.AsArray(), Spans);

            for (var t = 0; t < _tileActive.Length; t++)
            {
                if (!_tileActive[t]) continue;
                var change = _tileChange[t];
                if (change > MeshEpsilon * LiquidTuning.QuietShare || _tileSpeed[t] > LiquidTuning.QuietSpeed) _tileQuiet[t] = 0;
                else if (++_tileQuiet[t] >= QuietTicksToSleep) Sleep(t);
                // A surface that moved is re-meshed at once; one that creeps, or that stands still while water runs through it
                // (its sheet carries the flow, and a fall is drawn from the discharge over its lip), a few times a second.
                var running = _tileSpeed[t] > LiquidTuning.QuietSpeed;
                if (change > MeshEpsilon || ((change > 0f || running) && _tick % LiquidTuning.SlowReportEvery == 0)) ReportTile(t, true);
            }
        }

        /// <summary>Brings the spans up to date with the ground now (normally done at the start of the next tick).</summary>
        public void SyncGround() => RebuildDirtyColumns();

        private void RebuildDirtyColumns()
        {
            if (_dirtyColumns.Count == 0)
            {
                FollowGround();
                return;
            }

            _rebuild.Clear();
            foreach (var c in _dirtyColumns) _rebuild.Add(c);
            _dirtyColumns.Clear();
            // A setting liquid keeps its age through the rebuild (ground settling round a puddle rebuilds its columns
            // again and again: started afresh each time, it would never set). One age per column, by volume.
            if (_anyCure)
            {
                if (_rebuildAge.Length < _rebuild.Length) _rebuildAge = new float[_rebuild.Length * 2];
                for (var i = 0; i < _rebuild.Length; i++)
                {
                    var c = _rebuild[i];
                    float v = 0f, a = 0f;
                    for (var k = 0; k < _count[c]; k++)
                    {
                        var sp = c * MaxSpans + k;
                        v += _depth[sp];
                        a += _depth[sp] * _age[sp];
                    }

                    _rebuildAge[i] = v > 0f ? a / v : 0f;
                }
            }

            var ms = _rebuild.Length * MaxSpans;
            var oldFlux = new NativeArray<float4>(ms, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
            var oldTarget = new NativeArray<int4>(ms, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
            var oldVel = new NativeArray<float2>(ms, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
            // The columns' liquid is set aside, the ground says where their gaps are now, and the liquid is put back
            // into the new spans (LiquidCarryJob).
            new LiquidStashJob
            {
                Columns = _rebuild.AsArray(), Count = _count, Floor = _floor, Ceil = _ceil, Depth = _depth, Mud = _mud, Type = _type,
                Flux = _flux, Target = _target, Vel = _vel, OldCount = _oldCount, OldFloor = _oldFloor, OldCeil = _oldCeil,
                OldDepth = _oldDepth, OldMud = _oldMud, OldType = _oldType, OldFlux = oldFlux, OldTarget = oldTarget, OldVel = oldVel,
            }.Schedule(_rebuild.Length, 16).Complete();
            _ground.BuildSpans(_rebuild.AsArray(), Spans, false);
            new LiquidCarryJob
            {
                Columns = _rebuild.AsArray(), Count = _count, Floor = _floor, Ceil = _ceil, Depth = _depth, Mud = _mud, Type = _type,
                OldCount = _oldCount, OldFloor = _oldFloor, OldCeil = _oldCeil, OldDepth = _oldDepth, OldMud = _oldMud, OldType = _oldType,
                Water = _water, Rain = _rain,
            }.Schedule(_rebuild.Length, 16).Complete();
            new LiquidMomentumJob
            {
                Columns = _rebuild.AsArray(), Count = _count, OldCount = _oldCount, Floor = _floor, Ceil = _ceil, Depth = _depth,
                OldFloor = _oldFloor, OldCeil = _oldCeil, OldFlux = oldFlux, OldTarget = oldTarget, OldVel = oldVel, Flux = _flux,
                Target = _target, Vel = _vel, SizeX = _sx, SizeZ = _sz,
            }.Run();
            oldFlux.Dispose();
            oldTarget.Dispose();
            oldVel.Dispose();
            foreach (var c in _rebuild) _dirtyGround.Add(c); // new spans start where the ground first put them
            FollowGround();

            for (var i = 0; i < _rebuild.Length; i++)
            {
                var c = _rebuild[i];
                for (var k = 0; k < MaxSpans; k++) _age[c * MaxSpans + k] = _anyCure && k < _count[c] && _depth[c * MaxSpans + k] > 0f ? _rebuildAge[i] : 0f;
                WakeColumn(c);
                MarkChanged(c, -1000f, 1000f);
            }

            // The host hears of the rebuilt columns' liquid (the edit may have overwritten or displaced its own copy).
            _ground.LiquidChanged(_rebuild.AsArray(), Spans);
            SkyDirty = true;
        }

        /// <summary>Lets the ground move the floors and ceilings of the columns in <see cref="_dirtyGround"/> (<see cref="ILiquidGround.FollowGround"/>).</summary>
        private void FollowGround()
        {
            if (_dirtyGround.Count == 0) return;
            _refreshList.Clear();
            foreach (var c in _dirtyGround)
            {
                ForgetFaces(c);
                if (_count[c] != 0) _refreshList.Add(c);
            }

            _dirtyGround.Clear();
            if (_refreshList.Length > 0 && _ground.FollowGround(_refreshList.AsArray(), Spans)) SkyDirty = true;
        }

        private int TileOf(int c)
        {
            var x = c % _sx;
            var z = c / _sx;
            return z / TileSize * _tilesX + x / TileSize;
        }

        private void WakeColumn(int c)
        {
            var t = TileOf(c);
            _wake[t] = 1;
            // Liquid at a tile's edge talks to the next tile: wake that one too.
            var x = c % _sx;
            var z = c / _sx;
            int lx = x % TileSize, lz = z % TileSize, tx = x / TileSize, tz = z / TileSize;
            if (lx == 0 && tx > 0) _wake[t - 1] = 1;
            if (lx == TileSize - 1 && tx + 1 < _tilesX) _wake[t + 1] = 1;
            if (lz == 0 && tz > 0) _wake[t - _tilesX] = 1;
            if (lz == TileSize - 1 && tz + 1 < _tilesZ) _wake[t + _tilesX] = 1;
        }

        /// <summary>Activates the tiles flagged in <see cref="_wake"/>. True when any became active.</summary>
        private bool TakeWakes()
        {
            var any = false;
            for (var t = 0; t < _wake.Length; t++)
            {
                if (_wake[t] == 0) continue;
                _wake[t] = 0;
                _tileQuiet[t] = 0;
                if (_tileActive[t]) continue;
                _tileActive[t] = true;
                any = true;
            }

            return any;
        }

        private void BuildActiveList()
        {
            for (var t = 0; t < _tileActive.Length; t++) _tileActiveFlags[t] = _tileActive[t] ? (byte)1 : (byte)0;
            new LiquidActiveListJob
            {
                TileActive = _tileActiveFlags, Count = _count, Active = _active, SizeX = _sx, SizeZ = _sz, TilesX = _tilesX,
                TileSize = TileSize,
            }.Run();
        }

        private void Sleep(int t)
        {
            _tileActive[t] = false;
            _tileQuiet[t] = 0;
            // A sleeping column must not keep pushing into its neighbours: its pipes stop.
            int tx = t % _tilesX, tz = t / _tilesX;
            int x1 = Mathf.Min(_sx, (tx + 1) * TileSize), z1 = Mathf.Min(_sz, (tz + 1) * TileSize);
            for (var z = tz * TileSize; z < z1; z++)
            for (var x = tx * TileSize; x < x1; x++)
            {
                var c = Column(x, z);
                for (var k = 0; k < MaxSpans; k++)
                {
                    var s = c * MaxSpans + k;
                    _flux[s] = float4.zero;
                    _vel[s] = float2.zero;
                }
            }

            ReportTile(t);
        }

        private void MarkChanged(int c, float y0, float y1)
        {
            var t = TileOf(c);
            _tileChange[t] = Mathf.Max(_tileChange[t], MeshEpsilon * 2f);
            _changedLo[t] = Mathf.Min(_changedLo.TryGetValue(t, out var lo) ? lo : float.MaxValue, y0);
            _changedHi[t] = Mathf.Max(_changedHi.TryGetValue(t, out var hi) ? hi : float.MinValue, y1);
            if (!_tileActive[t]) ReportTile(t);
        }

        private readonly Dictionary<int, float> _changedLo = new Dictionary<int, float>();
        private readonly Dictionary<int, float> _changedHi = new Dictionary<int, float>();
        private readonly Dictionary<int, float> _reportedLo = new Dictionary<int, float>();
        private readonly Dictionary<int, float> _reportedHi = new Dictionary<int, float>();

        /// <summary>Tells the world which part of a tile has a new liquid surface (its whole wet height range, plus edits).</summary>
        /// <summary>
        /// Tells the listeners a tile's liquid changed. <paramref name="measured"/>: the tick's statistics job has just
        /// measured the height range of the tile's liquid (<see cref="LiquidTileStatsJob"/>) — else it is measured here.
        /// </summary>
        private void ReportTile(int t, bool measured = false)
        {
            _tileChange[t] = 0f;
            int tx = t % _tilesX, tz = t / _tilesX;
            int x0 = tx * TileSize, z0 = tz * TileSize;
            int x1 = Mathf.Min(_sx, x0 + TileSize) - 1, z1 = Mathf.Min(_sz, z0 + TileSize) - 1;
            var lo = measured ? _tileLo[t] : float.MaxValue;
            var hi = measured ? _tileHi[t] : float.MinValue;
            for (var z = z0; z <= z1 && !measured; z++)
            for (var x = x0; x <= x1; x++)
            {
                var c = Column(x, z);
                int n = _count[c];
                for (var k = 0; k < n; k++)
                {
                    var s = c * MaxSpans + k;
                    if (_depth[s] <= 0f) continue;
                    lo = Mathf.Min(lo, _floor[s]);
                    hi = Mathf.Max(hi, LiquidMath.Surface(_floor[s], _ceil[s], _depth[s]));
                }
            }

            // What the tile showed last time must go too (water that sank out of a chunk leaves no quads behind).
            if (_reportedLo.TryGetValue(t, out var plo))
            {
                var nlo = lo;
                var nhi = hi;
                lo = Mathf.Min(lo, plo);
                hi = Mathf.Max(hi, _reportedHi[t]);
                _reportedLo[t] = nlo;
                _reportedHi[t] = nhi;
            }
            else
            {
                _reportedLo[t] = lo;
                _reportedHi[t] = hi;
            }

            if (_changedLo.TryGetValue(t, out var elo))
            {
                lo = Mathf.Min(lo, Mathf.Max(elo, -_vs));
                hi = Mathf.Max(hi, Mathf.Min(_changedHi[t], _top));
                _changedLo.Remove(t);
                _changedHi.Remove(t);
            }

            SkyWaterDirty = true;
            if (lo > hi) return;
            SurfaceChanged?.Invoke(x0, z0, x1, z1, lo, hi);
        }

        public void Dispose()
        {
            if (!_count.IsCreated) return;
            _count.Dispose(); _type.Dispose(); _typePrev.Dispose(); _kind.Dispose(); _floor.Dispose(); _ceil.Dispose();
            _depth.Dispose(); _mud.Dispose(); _mudPrev.Dispose(); _flux.Dispose();
            _target.Dispose(); _vel.Dispose(); _moist.Dispose(); _activity.Dispose(); _wake.Dispose();
            _flowRates.Dispose(); _active.Dispose(); _rebuild.Dispose();
            _refreshList.Dispose(); _speed.Dispose(); _soakDebt.Dispose();
            _oldCount.Dispose(); _oldType.Dispose(); _oldFloor.Dispose(); _oldCeil.Dispose(); _oldDepth.Dispose(); _oldMud.Dispose();
            (_ground as IDisposable)?.Dispose();
            _tileChange.Dispose(); _tileSpeed.Dispose(); _tileActiveFlags.Dispose(); _tileMoved.Dispose(); _tileLo.Dispose(); _tileHi.Dispose();
            _traits.Dispose(); _slots.Dispose(); _age.Dispose(); _agePrev.Dispose(); _cured.Dispose();
            DisposeSplash();
            if (_faces.IsCreated) _faces.Dispose();
            if (_lips.IsCreated) _lips.Dispose();
            if (!_foam.IsCreated) return;
            _foam.Dispose(); _foamNext.Dispose(); _impact.Dispose(); _impactY.Dispose(); _falls.Dispose(); _anyFoam.Dispose();
        }
    }
}
