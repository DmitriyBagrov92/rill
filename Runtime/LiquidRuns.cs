using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace Rill
{
    /// <summary>
    /// Water running down steep ground, drawn on the ground itself. Where the surface of a <see cref="LiquidField"/> drops
    /// steeply from column to column its flow is followed down the drawn ground in lanes (<see cref="RunTraceJob"/>) — out
    /// through the low places of the lip, into the hollows, over the ledges — and the ground's own meshes are drawn once more
    /// there as a film of water as thick as the lanes say (shader Rill/Run). There is no air under it, whatever the slope.
    /// The sheet and the curtains of <see cref="LiquidSheetJob"/> give way where a run has taken over.
    /// <para>
    /// Once a drawn frame, after the field's step: <see cref="Update"/>, then <see cref="Draw"/> for each of the ground's
    /// meshes that <see cref="Touches"/> a run. Say where the ground has changed: <see cref="GroundChanged"/>. The lanes are
    /// followed on worker threads and only when something about them changed; a steady fall costs its drawing.
    /// </para>
    /// </summary>
    public sealed class LiquidRuns : IDisposable
    {
        private static readonly int LipId = Shader.PropertyToID("_RillRunLip"), LookId = Shader.PropertyToID("_RillRunLook"),
            TableId = Shader.PropertyToID("_RillRunTable"), AtlasId = Shader.PropertyToID("_RillRunAtlas"), OriginId = Shader.PropertyToID("_RillRunOrigin"),
            HideId = Shader.PropertyToID("_RillRunHide"), OnId = Shader.PropertyToID("_RillRunOn"), GrainId = Shader.PropertyToID("_RillRunGrain"), LiquidId = Shader.PropertyToID("_RillRunLiquid");

        private const int MostBricks = 3072, MostSources = 128;
        private const float MinInterval = 1f / 15f, RebakeInterval = 0.4f;

        private readonly LiquidField _field;
        private readonly ILiquidShape _shape;
        private readonly Vector3 _origin;
        private readonly int _cols, _tableX, _tableZ;

        private NativeArray<float> _surface, _surfaceNow, _distance;
        private NativeArray<byte> _run, _runNow;
        private NativeHashMap<int, RunLip> _lips;
        private NativeList<RunSource> _now, _traced;
        private NativeArray<RunPoint> _points;
        private NativeArray<int> _length;
        private NativeParallelHashMap<int3, int> _bricks;
        private NativeParallelHashSet<int3> _missing;
        private NativeArray<half4> _lipMap, _lookMap, _table;
        private NativeHashSet<int> _covered, _flying;
        private NativeHashSet<int3> _used;
        private NativeList<float3x2> _boxes;
        private NativeReference<int> _slots;
        private readonly Stack<int> _free = new Stack<int>();
        private readonly HashSet<int3> _stale = new HashSet<int3>();
        private readonly List<int3> _wanted = new List<int3>(), _drop = new List<int3>();
        private NativeArray<float3> _bakePoints;
        private NativeArray<float> _bakeOut;

        private Texture3D _lipTex, _lookTex;
        private Texture2D _tableTex, _hideTex;
        private readonly float[] _hideTo;
        private NativeArray<byte> _hideShown;
        private readonly List<int> _hideMoving = new List<int>();
        private readonly HashSet<int> _hideOn = new HashSet<int>();
        private readonly List<Bounds> _shown = new List<Bounds>();
        private Bounds _all;
        private JobHandle _job;
        private bool _busy, _again;
        private float _since = 1f, _rebake, _interval = MinInterval;
        private Material _material;
        private readonly bool _ownsMaterial;

        /// <summary>How far from the eye (m) water is drawn this way; past it the sheet and the curtains do.</summary>
        public float Within = 45f;
        /// <summary>Bricks (0.7 m a side) of the ground looked at in one frame at most, as a run finds its way down.</summary>
        public int BakePerFrame = 12;

        /// <summary>Changes whenever what is drawn does (see <see cref="Touches"/>).</summary>
        public int Version { get; private set; }
        public Material Material => _material;
        /// <summary>How much of the ground's light comes through the film (1: all). A host whose ground is drawn wet round a run
        /// (RillGroundFilm) wants it soaked under the run as well: about 0.8. On dry-looking ground less than 1 is a dark slab.</summary>
        public float Bed
        {
            get => _material.GetFloat(BedId);
            set => _material.SetFloat(BedId, value);
        }

        private static readonly int BedId = Shader.PropertyToID("_RillRunBed");
        /// <summary>The lips whose water is drawn as runs now.</summary>
        public NativeArray<RunSource> Sources => _now.AsArray();
        /// <summary>Whether anything is drawn.</summary>
        public bool Any => _shown.Count > 0;
        /// <summary>World boxes around what is drawn.</summary>
        public IReadOnlyList<Bounds> Shown => _shown;

        /// <param name="shape">Who knows how far a point is from the drawn ground; null: the field's ground, if it does.</param>
        /// <param name="origin">World position of the grid's zero.</param>
        public LiquidRuns(LiquidField field, Vector3 origin, ILiquidShape shape = null, Material material = null)
        {
            _field = field;
            _shape = shape ?? field.Ground as ILiquidShape ?? throw new ArgumentException("the ground does not say how far its surface is (ILiquidShape)");
            _origin = origin;
            _cols = field.SizeX * field.SizeZ;
            _tableX = Mathf.CeilToInt(field.SizeX * field.Cell / RunShape.Size) + 1;
            _tableZ = Mathf.CeilToInt(field.SizeZ * field.Cell / RunShape.Size) + 1;
            const Allocator p = Allocator.Persistent;
            _surface = new NativeArray<float>(_cols, p);
            _surfaceNow = new NativeArray<float>(_cols, p);
            _run = new NativeArray<byte>(_cols, p);
            _runNow = new NativeArray<byte>(_cols, p);
            _lips = new NativeHashMap<int, RunLip>(256, p);
            _now = new NativeList<RunSource>(MostSources, p);
            _traced = new NativeList<RunSource>(MostSources, p);
            _bricks = new NativeParallelHashMap<int3, int>(MostBricks, p);
            _missing = new NativeParallelHashSet<int3>(8192, p);
            _table = new NativeArray<half4>(_tableX * _tableZ * 2, p); // (the bricks, and where water may be near)
            _covered = new NativeHashSet<int>(512, p);
            _flying = new NativeHashSet<int>(128, p);
            _used = new NativeHashSet<int3>(512, p);
            _boxes = new NativeList<float3x2>(128, p);
            _slots = new NativeReference<int>(p);
            _hideTo = new float[_cols * 4]; // (per column: the sheet, the curtains, wet by a run, a run is near)
            _hideShown = new NativeArray<byte>(_cols * 4, p);
            _ownsMaterial = material == null;
            Shader.SetGlobalTexture(GrainId, RillDefaults.RunGrain());
            _material = material != null ? material : new Material(Resources.Load<Shader>("RillRun")) { name = "Rill Run", hideFlags = HideFlags.DontSave };
            Shader.SetGlobalFloat(OnId, 0f);
            Shader.SetGlobalFloat(LiquidId, Mathf.Max(0, field.WaterType - 1));
        }

        /// <summary>The working room is made with the first run: most worlds, most of the time, have none.</summary>
        private void Room()
        {
            if (_points.IsCreated) return;
            const Allocator p = Allocator.Persistent;
            _points = new NativeArray<RunPoint>(MostSources * RunTraceJob.Lanes * RunTraceJob.Most, p, NativeArrayOptions.UninitializedMemory);
            _length = new NativeArray<int>(MostSources * RunTraceJob.Lanes, p);
            _distance = new NativeArray<float>(MostBricks * RunShape.Volume, p, NativeArrayOptions.UninitializedMemory);
            for (var i = MostBricks - 1; i >= 0; i--) _free.Push(i);
            const int texels = RunMapJob.MostSlots * RunShape.Volume;
            _lipMap = new NativeArray<half4>(texels, p);
            _lookMap = new NativeArray<half4>(texels, p);
            _tableTex = new Texture2D(_tableX, _tableZ * 2, TextureFormat.RGBAHalf, false, true) { name = "Rill Run Table", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.DontSave };
            _hideTex = new Texture2D(_field.SizeX, _field.SizeZ, TextureFormat.RGBA32, false, true) { name = "Rill Run Hide", wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.DontSave };
            Atlas(1);
        }

        private void Atlas(int layers)
        {
            // (Grown when there is need; given back when there is far less, so that it isn't uploaded for nothing.)
            if (_lipTex != null && _lipTex.depth >= layers * RunShape.Side && _lipTex.depth <= (layers + 1) * RunShape.Side) return;
            Kill(_lipTex);
            Kill(_lookTex);
            const int side = RunMapJob.AcrossSlots * RunShape.Side;
            Texture3D Make(string name) => new Texture3D(side, side, layers * RunShape.Side, TextureFormat.RGBAHalf, false) { name = name, wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear, hideFlags = HideFlags.DontSave };
            _lipTex = Make("Rill Run Lip");
            _lookTex = Make("Rill Run Look");
        }

        /// <summary>The drawn ground may have changed in this box (grid-local metres): what is known of it is looked at again.</summary>
        public void GroundChanged(Vector3 min, Vector3 max)
        {
            if (!_points.IsCreated || _bricks.IsEmpty) return;
            Finish();
            int3 lo = RunShape.KeyAt((float3)min - 0.3f), hi = RunShape.KeyAt((float3)max + 0.3f);
            foreach (var b in _bricks) if (math.all(b.Key >= lo) && math.all(b.Key <= hi)) _stale.Add(b.Key);
        }

        private bool _finished; // the job was waited for, its result isn't shown yet

        private void Finish()
        {
            if (!_busy || _finished) return;
            _job.Complete();
            _finished = true;
        }

        /// <summary>
        /// Brings the runs up to the simulation. <paramref name="eye"/>: the camera, in the world. <paramref name="snap"/>: at
        /// once and to the end (a capture then shows exactly this tick).
        /// </summary>
        public void Update(float deltaTime, Vector3 eye, bool snap = false)
        {
            if (snap)
            {
                Collect(0f, eye, true);
                for (var guard = 0; guard < 96; guard++)
                {
                    if (_busy) { Finish(); Show(); }
                    var more = Bake(256) | _again;
                    if (guard > 0 && !more) break;
                    Trace();
                }

                Hide(1e3f);
                return;
            }

            if (_busy && (_finished || _job.IsCompleted)) { Finish(); Show(); }
            Collect(deltaTime, eye, false);
            _since += deltaTime;
            _rebake += deltaTime;
            if (!_busy)
            {
                if (Bake(BakePerFrame)) _again = true;
                if (_since >= _interval && (_again || Changed())) Trace();
            }

            Hide(deltaTime);
        }

        private float3 _eye; // grid-local

        private void Collect(float dt, Vector3 eye, bool snap)
        {
            _eye = eye - _origin;
            new RunSourcesJob
            {
                Count = _field.Count, Type = _field.Type, Floor = _field.Floor, Ceil = _field.Ceil, Depth = _field.Depth,
                Mud = _field.Mud, Flux = _field.Flux, Target = _field.Target, Surface = _surfaceNow, Run = _runNow, Lips = _lips, Sources = _now,
                Water = _field.WaterType != 0 ? _field.WaterType : (byte)1, Rain = _field.RainType, SizeX = _field.SizeX, SizeZ = _field.SizeZ, Most = MostSources, Cell = _field.Cell,
                Dt = dt, Within = Within, Eye = eye - _origin, Snap = snap,
            }.Run();
        }

        /// <summary>Whether the lips have changed enough since their lanes were last followed for it to be seen.</summary>
        private bool Changed()
        {
            if (_now.Length != _traced.Length) return true;
            for (var i = 0; i < _now.Length; i++)
            {
                RunSource a = _now[i], b = _traced[i];
                if (a.Column != b.Column || math.abs(a.Flow - b.Flow) > 0.0001f + b.Flow * 0.03f || math.dot(a.Dir, b.Dir) < 0.9995f
                    || math.distancesq(a.At, b.At) > 1e-4f || math.abs(a.Mud - b.Mud) > 0.03f) return true;
            }

            return false;
        }

        private void Trace()
        {
            if (_now.Length == 0 && _traced.Length == 0) { _again = false; return; }
            Room();
            _traced.CopyFrom(_now);
            _surface.CopyFrom(_surfaceNow);
            _run.CopyFrom(_runNow);
            _missing.Clear();
            for (var i = _traced.Length * RunTraceJob.Lanes; i < _length.Length; i++) _length[i] = 0;
            var shape = new RunShape { Bricks = _bricks, Distance = _distance };
            _job = new RunTraceJob
            {
                Sources = _traced.AsArray(), Surface = _surface, Run = _run, Shape = shape, Points = _points, Length = _length, Missing = _missing.AsParallelWriter(),
                SizeX = _field.SizeX, SizeZ = _field.SizeZ, Cell = _field.Cell,
            }.Schedule(_traced.Length, 1);
            _job = new RunMapJob
            {
                Points = _points, Length = _length, Shape = shape, Lip = _lipMap, Look = _lookMap, Table = _table, Covered = _covered, Flying = _flying, Sources = _traced.AsArray(), Used = _used, Missing = _missing,
                Boxes = _boxes, Slots = _slots, TableX = _tableX, TableZ = _tableZ, SizeX = _field.SizeX, Columns = _cols, Eye = _eye, Cell = _field.Cell,
            }.Schedule(_job);
            JobHandle.ScheduleBatchedJobs();
            _busy = true;
            _finished = false;
            _again = false;
            _since = 0f;
        }

        private void Show()
        {
            _busy = false;
            _finished = false;
            Version++;
            var layers = Mathf.Max(1, (_slots.Value + RunMapJob.LayerSlots - 1) / RunMapJob.LayerSlots);
            Atlas(layers);
            _interval = MinInterval * Mathf.Max(1, layers * 1.5f - 0.5f); // (the more there is, the less a late change shows)
            var used = _lipTex.width * _lipTex.height * _lipTex.depth;
            _lipTex.SetPixelData(_lipMap.GetSubArray(0, used), 0);
            _lookTex.SetPixelData(_lookMap.GetSubArray(0, used), 0);
            _lipTex.Apply(false, false);
            _lookTex.Apply(false, false);
            _tableTex.SetPixelData(_table, 0);
            _tableTex.Apply(false, false);
            Shader.SetGlobalTexture(LipId, _lipTex);
            Shader.SetGlobalTexture(LookId, _lookTex);
            Shader.SetGlobalTexture(TableId, _tableTex);
            Shader.SetGlobalVector(AtlasId, new Vector4(RunMapJob.AcrossSlots, RunMapJob.AcrossSlots, _lipTex.depth / RunShape.Side, 0f));
            Shader.SetGlobalVector(OriginId, _origin);
            _shown.Clear();
            for (var i = 0; i < _boxes.Length; i++)
            {
                var b = new Bounds();
                b.SetMinMax((Vector3)_boxes[i].c0 + _origin, (Vector3)_boxes[i].c1 + _origin);
                _shown.Add(b);
                if (i == 0) _all = b;
                else _all.Encapsulate(b);
            }

            // Where a run has taken over, the sheet and its curtains give way: wholly on the slope, up to its brink at a lip.
            foreach (var c in _hideOn) SetHide(c, 0f);
            _hideOn.Clear();
            foreach (var c in _covered)
            {
                if (_run[c] != 0 && !_flying.Contains(c)) HideOn(c * 4, 1f);
                Around(c, 1, 1, 1f); // (a curtain hangs a column out from its lip)
                if (_run[c] == 0) continue;
                HideOn(c * 4 + 2, 1f);
                Around(c, 2, 3, 1f);
            }

            for (var i = 0; i < _traced.Length; i++)
                if (_traced[i].Flow > 0.004f && _hideOn.Contains(_traced[i].Column * 4)) SetHide(_traced[i].Column * 4, 0.45f);
            foreach (var c in _flying) Around(c, 1, 1, 0f); // where the water leaps clear of the ground its curtain is what shows it
        }

        private void Around(int c, int by, int channel, float to)
        {
            int sx = _field.SizeX, x = c % sx, z = c / sx;
            for (var dz = Mathf.Max(z - by, 0); dz <= Mathf.Min(z + by, _field.SizeZ - 1); dz++)
            for (var dx = Mathf.Max(x - by, 0); dx <= Mathf.Min(x + by, sx - 1); dx++)
                HideOn((dz * sx + dx) * 4 + channel, to);
        }

        private void HideOn(int c, float to)
        {
            SetHide(c, to);
            _hideOn.Add(c);
        }

        private void SetHide(int c, float to)
        {
            if (_hideTo[c] == to) return;
            _hideTo[c] = to;
            _hideMoving.Add(c);
        }

        /// <summary>The sheet fades where a run takes over, and back.</summary>
        private void Hide(float dt)
        {
            if (_hideTex == null || _hideMoving.Count == 0) return;
            var step = Mathf.Max(1, Mathf.RoundToInt(Mathf.Min(dt * 4f, 1f) * 255f));
            for (var i = _hideMoving.Count - 1; i >= 0; i--)
            {
                var c = _hideMoving[i];
                var to = Mathf.RoundToInt(_hideTo[c] * 255f);
                var at = Mathf.Clamp(to, _hideShown[c] - step, _hideShown[c] + step);
                _hideShown[c] = (byte)at;
                if (at != to) continue;
                _hideMoving[i] = _hideMoving[_hideMoving.Count - 1];
                _hideMoving.RemoveAt(_hideMoving.Count - 1);
            }

            _hideTex.SetPixelData(_hideShown, 0);
            _hideTex.Apply(false, false);
            Shader.SetGlobalTexture(HideId, _hideTex);
            Shader.SetGlobalFloat(OnId, 1f);
        }

        /// <summary>Looks at the ground where lanes came to a place not known yet, then again where it changed. True: something new is known.</summary>
        private bool Bake(int most)
        {
            if (!_points.IsCreated) return false;
            _wanted.Clear();
            foreach (var k in _missing)
            {
                if (_wanted.Count >= most) break;
                if (_bricks.ContainsKey(k)) continue;
                _wanted.Add(k);
            }

            if (_stale.Count > 0 && _wanted.Count < most && (_rebake >= RebakeInterval || most > BakePerFrame))
            {
                _drop.Clear();
                foreach (var k in _stale)
                {
                    if (_wanted.Count >= most) break;
                    _drop.Add(k);
                    if (_used.Contains(k)) _wanted.Add(k); // (until then the lanes keep to what was there)
                    else if (_bricks.TryGetValue(k, out var slot)) { _free.Push(slot); _bricks.Remove(k); }
                }

                foreach (var k in _drop) _stale.Remove(k);
                if (_stale.Count == 0) _rebake = 0f;
            }

            if (_wanted.Count == 0) return false;
            if (_free.Count < _wanted.Count) Forget();
            var n = Mathf.Min(_wanted.Count, _free.Count + CountKnown());
            var points = n * RunShape.Volume;
            if (!_bakePoints.IsCreated || _bakePoints.Length < points)
            {
                if (_bakePoints.IsCreated) { _bakePoints.Dispose(); _bakeOut.Dispose(); }
                _bakePoints = new NativeArray<float3>(points, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                _bakeOut = new NativeArray<float>(points, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            }

            for (var b = 0; b < n; b++)
            for (int y = 0, i = b * RunShape.Volume; y < RunShape.Side; y++)
            for (var z = 0; z < RunShape.Side; z++)
            for (var x = 0; x < RunShape.Side; x++, i++)
                _bakePoints[i] = (float3)(_wanted[b] * RunShape.Span + new int3(x, y, z)) * RunShape.Step;
            _shape.Distance(_bakePoints, _bakeOut, points);
            for (var b = 0; b < n; b++)
            {
                if (!_bricks.TryGetValue(_wanted[b], out var slot))
                {
                    if (_free.Count == 0) break;
                    slot = _free.Pop();
                    _bricks.Add(_wanted[b], slot);
                }

                for (var i = 0; i < RunShape.Volume; i++) _distance[slot * RunShape.Volume + i] = math.clamp(_bakeOut[b * RunShape.Volume + i], -0.5f, 0.6f);
            }

            return true;
        }

        private int CountKnown()
        {
            var n = 0;
            foreach (var k in _wanted) if (_bricks.ContainsKey(k)) n++;
            return n;
        }

        /// <summary>Room for more: the ground no run touches now is forgotten.</summary>
        private void Forget()
        {
            _drop.Clear();
            foreach (var b in _bricks) if (!_used.Contains(b.Key)) _drop.Add(b.Key);
            foreach (var k in _drop)
            {
                _free.Push(_bricks[k]);
                _bricks.Remove(k);
                _stale.Remove(k);
            }
        }

        /// <summary>Whether a run is drawn in this (world) box: the ground's meshes there are to be drawn (<see cref="Draw"/>).</summary>
        public bool Touches(Bounds box)
        {
            if (_shown.Count == 0 || !_all.Intersects(box)) return false;
            for (var i = 0; i < _shown.Count; i++) if (_shown[i].Intersects(box)) return true;
            return false;
        }

        /// <summary>Draws the water on one of the ground's meshes, this frame.</summary>
        public void Draw(Mesh mesh, Matrix4x4 toWorld, Bounds world, int layer = 0)
        {
            var rp = new RenderParams(_material)
            {
                worldBounds = world, layer = layer, shadowCastingMode = ShadowCastingMode.Off, receiveShadows = true,
                reflectionProbeUsage = ReflectionProbeUsage.BlendProbes, lightProbeUsage = LightProbeUsage.BlendProbes,
            };
            for (var s = 0; s < mesh.subMeshCount; s++) Graphics.RenderMesh(rp, mesh, s, toWorld);
        }

        /// <summary>The lanes as last followed, for tests and tools: lane by lane (a lip's side by side), grid-local.</summary>
        public List<RunPoint[]> Lanes()
        {
            var all = new List<RunPoint[]>();
            if (!_points.IsCreated) return all;
            Finish();
            for (var l = 0; l < _traced.Length * RunTraceJob.Lanes; l++) all.Add(_points.GetSubArray(l * RunTraceJob.Most, _length[l]).ToArray());
            return all;
        }

        /// <summary>How far (0..1) the sheet of a column gives way to a run now; <paramref name="curtains"/>: the falls over it.</summary>
        public float Hidden(int x, int z, bool curtains = false) => _hideShown[(z * _field.SizeX + x) * 4 + (curtains ? 1 : 0)] / 255f;

        /// <summary>How far (0..1) the ground of a column is wet by a run on it (x), and whether one is within two columns (y).</summary>
        public Vector2 Wet(int x, int z)
        {
            var at = (z * _field.SizeX + x) * 4;
            return new Vector2(_hideShown[at + 2], _hideShown[at + 3]) / 255f;
        }

        /// <summary>Bricks that hold water whose ground has not been looked at yet (0 once a run has settled).</summary>
        public int Unknown
        {
            get
            {
                Finish();
                var n = 0;
                foreach (var k in _used) if (!_bricks.ContainsKey(k)) n++;
                return n;
            }
        }

        private static void Kill(UnityEngine.Object o)
        {
            if (o == null) return;
            if (Application.isPlaying) UnityEngine.Object.Destroy(o);
            else UnityEngine.Object.DestroyImmediate(o);
        }

        public void Dispose()
        {
            if (!_surface.IsCreated) return;
            if (_busy) _job.Complete();
            Shader.SetGlobalFloat(OnId, 0f);
            _surface.Dispose(); _surfaceNow.Dispose(); _run.Dispose(); _runNow.Dispose(); _lips.Dispose(); _now.Dispose(); _traced.Dispose();
            _bricks.Dispose(); _missing.Dispose(); _table.Dispose(); _covered.Dispose(); _flying.Dispose(); _used.Dispose(); _boxes.Dispose(); _slots.Dispose(); _hideShown.Dispose();
            if (_points.IsCreated) { _points.Dispose(); _length.Dispose(); _distance.Dispose(); _lipMap.Dispose(); _lookMap.Dispose(); }
            if (_bakePoints.IsCreated) { _bakePoints.Dispose(); _bakeOut.Dispose(); }
            Kill(_lipTex); Kill(_lookTex); Kill(_tableTex); Kill(_hideTex);
            if (_ownsMaterial) Kill(_material);
            _shown.Clear();
        }
    }
}
