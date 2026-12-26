using System.Collections.Generic;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace Rill
{
    /// <summary>
    /// Draws a <see cref="LiquidField"/> and keeps it running: steps it every frame, re-meshes the sheets of the
    /// parts whose surface changed (<see cref="LiquidSheetJob"/>, in chunks), and keeps the maps the water shader
    /// reads up to date (<see cref="LiquidMaps"/>). Put it on an object at the grid's zero corner — column (x, z) is
    /// centred at its position + (x, 0, z) · cell — and call <see cref="Show"/>.
    /// <para>A host with its own chunks and frame order (a voxel world) can skip this component and use the mesher
    /// and the maps directly, as this one does.</para>
    /// </summary>
    [AddComponentMenu("Rill/Liquid View")]
    public sealed class LiquidView : MonoBehaviour
    {
        [Tooltip("The water's material (shader Rill/Water). None: one is made, with generated wave normals.")]
        public Material Material;
        [Tooltip("Steps the mesh of a wave takes between two columns, on a curve through their heights (1: flat facets).")]
        [Range(1, 4)] public int Smooth = 4;
        [Tooltip("How far from the main camera (m) waves are drawn curved. 0: everywhere.")]
        [Min(0f)] public float SmoothWithin = 40f;
        [Tooltip("The ground's own meshes: water on steep ground is drawn on them, as a film (LiquidRuns). None: as sheets and curtains.")]
        public MeshFilter[] Ground;
        [Tooltip("Columns a side of one mesh chunk.")]
        public int ChunkSize = 16;
        [Tooltip("Step the liquid every frame. Off: the host steps the field itself.")]
        public bool Simulate = true;
        [Tooltip("Rain now, in metres of water a minute on open ground (0.33 is a cloudburst that fills pits in minutes).")]
        public float RainMetersPerMinute;

        private const int RebuildCap = 256;

        private LiquidField _field;
        private LiquidMaps _maps;
        private bool _ownsMaterial;
        private readonly Dictionary<Vector3Int, Chunk> _chunks = new Dictionary<Vector3Int, Chunk>();
        private readonly HashSet<Vector3Int> _dirty = new HashSet<Vector3Int>();
        private readonly List<Vector3Int> _batch = new List<Vector3Int>();
        private readonly List<Mesh> _meshes = new List<Mesh>();

        private struct Chunk
        {
            public Mesh Mesh;
            public MeshRenderer Renderer;
        }

        public LiquidField Field => _field;
        public LiquidMaps Maps => _maps;
        /// <summary>The water on steep ground (null without <see cref="Ground"/>).</summary>
        public LiquidRuns Runs => _runs;
        private LiquidRuns _runs;

        /// <summary>Starts drawing a field. <paramref name="absorb"/>, <paramref name="scatter"/>: the liquids' optics (<see cref="LiquidMaps.SetOptics"/>); none = clear water.</summary>
        public void Show(LiquidField field, Vector4[] absorb = null, Vector4[] scatter = null)
        {
            Hide();
            _field = field;
            _field.SurfaceChanged += OnSurfaceChanged;
            _maps = new LiquidMaps(field, transform.position);
            _maps.SetOptics(absorb, scatter);
            if (Ground != null && Ground.Length > 0 && field.Ground is ILiquidShape) _runs = new LiquidRuns(field, transform.position);
            if (Material == null)
            {
                Material = RillDefaults.WaterMaterial();
                _ownsMaterial = true;
            }

            // Whatever liquid the field holds already.
            OnSurfaceChanged(0, 0, field.SizeX - 1, field.SizeZ - 1, field.Lowest(), field.Highest());
        }

        /// <summary>Stops drawing (the field itself is left alone).</summary>
        public void Hide()
        {
            if (_field != null) _field.SurfaceChanged -= OnSurfaceChanged;
            _field = null;
            _maps?.Dispose();
            _maps = null;
            _runs?.Dispose();
            _runs = null;
            foreach (var chunk in _chunks.Values)
            {
                if (chunk.Renderer != null) Kill(chunk.Renderer.gameObject);
                Kill(chunk.Mesh);
            }

            _chunks.Clear();
            _dirty.Clear();
            if (_ownsMaterial && Material != null)
            {
                Kill(Material);
                Material = null;
                _ownsMaterial = false;
            }
        }

        private void OnDestroy() => Hide();

        private void Update()
        {
            if (_field != null && Simulate) _field.Step(Time.deltaTime, RainMetersPerMinute);
        }

        private void LateUpdate()
        {
            if (_field == null) return;
            _maps.Update(Time.deltaTime);
            Rebuild();
            if (_runs == null) return;
            _runs.Update(Time.deltaTime, Eye);
            DrawRuns();
        }

        private Vector3 Eye => Camera.main != null ? Camera.main.transform.position : transform.position;

        /// <summary>Draws the water on the ground's meshes, this frame (done by itself while playing).</summary>
        public void DrawRuns()
        {
            if (_runs == null || !_runs.Any) return;
            foreach (var g in Ground)
            {
                if (g == null || g.sharedMesh == null) continue;
                var box = g.GetComponent<Renderer>().bounds;
                if (_runs.Touches(box)) _runs.Draw(g.sharedMesh, g.transform.localToWorldMatrix, box);
            }
        }

        /// <summary>Brings the picture up to the simulation's present state at once (a capture then shows exactly this tick).</summary>
        public void Flush()
        {
            if (_field == null) return;
            for (var guard = 0; guard < 64 && _dirty.Count > 0; guard++) Rebuild();
            _maps.Update(0f, snap: true);
            _runs?.Update(0f, Eye, snap: true);
        }

        /// <summary>A tile's liquid surface changed (columns x0..x1, z0..z1, heights lo..hi m): the chunks that show it are re-meshed.</summary>
        private void OnSurfaceChanged(int x0, int z0, int x1, int z1, float lo, float hi)
        {
            if (lo > hi) return;
            var vs = _field.Cell;
            var y0 = Mathf.FloorToInt(lo / vs + 0.5f) - 1;
            var y1 = Mathf.CeilToInt(hi / vs + 0.5f) + 1;
            // Surface quads join a column to its +x/+z neighbours, and the chunk past the tile's far edge shares that
            // edge's vertices: all of them re-mesh together, or a stale neighbour keeps old heights along the edge.
            var size = Mathf.Max(4, ChunkSize);
            int cx0 = Mathf.FloorToInt((x0 - 1) / (float)size), cx1 = Mathf.FloorToInt((x1 + 1) / (float)size);
            int cz0 = Mathf.FloorToInt((z0 - 1) / (float)size), cz1 = Mathf.FloorToInt((z1 + 1) / (float)size);
            int cy0 = Mathf.FloorToInt(y0 / (float)size), cy1 = Mathf.FloorToInt(y1 / (float)size);
            for (var cy = cy0; cy <= cy1; cy++)
            for (var cz = Mathf.Max(0, cz0); cz <= cz1 && cz * size < _field.SizeZ; cz++)
            for (var cx = Mathf.Max(0, cx0); cx <= cx1 && cx * size < _field.SizeX; cx++)
                _dirty.Add(new Vector3Int(cx, cy, cz));
        }

        private void Rebuild()
        {
            if (_dirty.Count == 0) return;
            _batch.Clear();
            foreach (var key in _dirty)
            {
                _batch.Add(key);
                if (_batch.Count >= RebuildCap) break;
            }

            foreach (var key in _batch) _dirty.Remove(key);
            var n = _batch.Count;
            var size = Mathf.Max(4, ChunkSize);
            var origins = new NativeArray<int3>(n, Allocator.TempJob);
            var counts = new NativeArray<int>(n, Allocator.TempJob);
            var bounds = new NativeArray<float3x2>(n, Allocator.TempJob);
            for (var i = 0; i < n; i++) origins[i] = new int3(_batch[i].x, _batch[i].y, _batch[i].z) * size;
            _field.TraceFaces();
            var camera = Camera.main;
            float3 eye = camera != null ? transform.InverseTransformPoint(camera.transform.position) : Vector3.zero;
            var data = Mesh.AllocateWritableMeshData(n);
            new LiquidSheetJob
            {
                Faces = _field.Faces, Smooth = Smooth, Eye = eye, SmoothWithin = SmoothWithin,
                Count = _field.Count, Type = _field.Type, Floor = _field.Floor, Ceil = _field.Ceil, Depth = _field.Depth,
                Mud = _field.Mud, Vel = _field.Velocity, Flux = _field.Flux, Target = _field.Target,
                ChunkOrigins = origins, SizeX = _field.SizeX, SizeZ = _field.SizeZ, ChunkSize = size,
                Water = _field.WaterType, Rain = _field.RainType, VoxelSize = _field.Cell,
                Output = data, IndexCounts = counts, Bounds = bounds,
            }.Schedule(n, 1).Complete();

            _meshes.Clear();
            for (var i = 0; i < n; i++) _meshes.Add(ChunkAt(_batch[i], size).Mesh);
            Mesh.ApplyAndDisposeWritableMeshData(data, _meshes, MeshUpdateFlags.DontValidateIndices | MeshUpdateFlags.DontRecalculateBounds);
            for (var i = 0; i < n; i++)
            {
                var b = bounds[i];
                _meshes[i].bounds = new Bounds((b.c0 + b.c1) * 0.5f, b.c1 - b.c0 + new float3(0.2f));
                _chunks[_batch[i]].Renderer.enabled = counts[i] > 0;
            }

            origins.Dispose();
            counts.Dispose();
            bounds.Dispose();
        }

        private Chunk ChunkAt(Vector3Int key, int size)
        {
            if (_chunks.TryGetValue(key, out var chunk)) return chunk;
            var go = new GameObject($"Liquid {key.x} {key.y} {key.z}") { hideFlags = HideFlags.DontSave };
            go.transform.SetParent(transform, false);
            go.transform.localPosition = (Vector3)(key * size) * _field.Cell;
            var mesh = new Mesh { name = go.name, hideFlags = HideFlags.DontSave };
            mesh.MarkDynamic();
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var renderer = go.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = Material;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.enabled = false;
            chunk = new Chunk { Mesh = mesh, Renderer = renderer };
            _chunks[key] = chunk;
            return chunk;
        }

        private static void Kill(Object o)
        {
            if (o == null) return;
            if (Application.isPlaying) Destroy(o);
            else DestroyImmediate(o);
        }
    }

    /// <summary>What the package makes for a host that brings nothing of its own: the water's material and its wave normals.</summary>
    public static class RillDefaults
    {
        private static Texture2D _waves, _grain;

        /// <summary>A material of the water shader (Rill/Water) with generated wave normals.</summary>
        public static Material WaterMaterial()
        {
            var shader = Resources.Load<Shader>("RillWater");
            if (shader == null) shader = Shader.Find("Rill/Water");
            var material = new Material(shader) { name = "Rill Water", hideFlags = HideFlags.DontSave };
            material.SetTexture("_NormalMap", WaveNormals());
            return material;
        }

        /// <summary>
        /// A tiling normal map of small wind waves, made once: a few dozen sine waves of whole periods per tile (so it
        /// tiles), mostly along one wind, steeper for the short ones.
        /// </summary>
        public static Texture2D WaveNormals(int size = 256)
        {
            if (_waves != null) return _waves;
            var rng = new System.Random(4242);
            const int waves = 48;
            var kx = new int[waves];
            var kz = new int[waves];
            var amp = new float[waves];
            var phase = new float[waves];
            for (var w = 0; w < waves; w++)
            {
                var k = 2f + (float)System.Math.Pow(rng.NextDouble(), 1.6) * 26f; // periods per tile
                var angle = 0.35f + (float)(rng.NextDouble() - 0.5) * 2.4f;     // wind ± ~70°
                kx[w] = Mathf.RoundToInt(Mathf.Cos(angle) * k);
                kz[w] = Mathf.RoundToInt(Mathf.Sin(angle) * k);
                if (kx[w] == 0 && kz[w] == 0) kx[w] = 2;
                var len = Mathf.Sqrt(kx[w] * kx[w] + kz[w] * kz[w]);
                amp[w] = 1f / Mathf.Pow(len, 1.5f);
                phase[w] = (float)(rng.NextDouble() * Mathf.PI * 2);
            }

            // sin(kx·u + kz·v + phase) along a row is sin(a + kx·u): one sine and cosine table per wave number does it.
            var sin = new float[size];
            var cos = new float[size];
            var height = new float[size * size];
            for (var w = 0; w < waves; w++)
            {
                for (var x = 0; x < size; x++)
                {
                    var u = x / (float)size * Mathf.PI * 2f * kx[w];
                    sin[x] = Mathf.Sin(u);
                    cos[x] = Mathf.Cos(u);
                }

                for (var z = 0; z < size; z++)
                {
                    var a = z / (float)size * Mathf.PI * 2f * kz[w] + phase[w];
                    float sa = Mathf.Sin(a), ca = Mathf.Cos(a);
                    for (var x = 0; x < size; x++)
                    {
                        var s = sa * cos[x] + ca * sin[x];
                        height[z * size + x] += amp[w] * (s - 0.25f * s * s * s); // slightly sharpened crests
                    }
                }
            }

            var pixels = new Color32[size * size];
            var strength = 6f * size / 512f; // the slope a texel's step stands for
            for (var z = 0; z < size; z++)
            for (var x = 0; x < size; x++)
            {
                var dx = height[z * size + (x + 1) % size] - height[z * size + (x + size - 1) % size];
                var dz = height[(z + 1) % size * size + x] - height[(z + size - 1) % size * size + x];
                var n = new Vector3(-dx * strength, -dz * strength, 1f).normalized;
                pixels[z * size + x] = new Color32((byte)((n.x * 0.5f + 0.5f) * 255f), (byte)((n.y * 0.5f + 0.5f) * 255f),
                    (byte)((n.z * 0.5f + 0.5f) * 255f), 255);
            }

            _waves = new Texture2D(size, size, TextureFormat.RGBA32, true, true)
            {
                name = "Rill Wave Normals", wrapMode = TextureWrapMode.Repeat, anisoLevel = 4, hideFlags = HideFlags.DontSave,
            };
            _waves.SetPixels32(pixels);
            _waves.Apply(true, false);
            return _waves;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Forget() => _waves = _grain = null;

        /// <summary>Plain noise for the runs' threads (shader Rill/Run): made once.</summary>
        internal static Texture2D RunGrain()
        {
            if (_grain != null) return _grain;
            const int size = 256;
            var bytes = new byte[size * size];
            new System.Random(5).NextBytes(bytes);
            _grain = new Texture2D(size, size, TextureFormat.R8, false, true) { name = "Rill Run Grain", wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Bilinear, hideFlags = HideFlags.DontSave };
            _grain.SetPixelData(bytes, 0);
            _grain.Apply(false, true);
            return _grain;
        }
    }
}
