using Rill;
using UnityEngine;

namespace Rill.Samples
{
    /// <summary>
    /// A valley with a spring at its head: the stream runs down it, goes over a ledge as a waterfall, fills the pond
    /// below and overflows on; blast the pond, throw a stone in. Put this on an empty object in a URP scene with a light and a camera, and press Play.
    /// (The URP asset needs its Opaque Texture and Depth Texture on: the water refracts what is under it.)
    /// </summary>
    public sealed class ValleyDemo : MonoBehaviour
    {
        public const int Size = 96;
        public const float Cell = 0.5f;

        [Tooltip("What the spring gives, cubic metres a second.")]
        public float Spring = 0.06f;
        [Tooltip("Rain, metres of water a minute (0.33 is a cloudburst).")]
        public float Rain;
        [Tooltip("Glue poured on the valley's side, cubic metres a second: it clings to the slope and sets.")]
        public float Glue;

        /// <summary>The second liquid: a grey glue (LiquidTraits) — 4 mm of it clings to any slope, it takes no rain, never
        /// soaks in or dries, and sets 10 s after it was poured.</summary>
        public const byte GlueType = 2;
        public static readonly LiquidTraits GlueTraits = new LiquidTraits
        {
            Soaks = false, TakesRain = false, Evaporates = false, StickDepth = 0.004f, CureSeconds = 10f,
        };

        /// <summary>Glue that has set so far (m³): it left the field (a game would make it solid ground).</summary>
        public float Set { get; private set; }

        private HeightGround _ground;
        private LiquidField _field;
        private LiquidView _view;

        /// <summary>The valley's ground height (m) at column (x, z).</summary>
        public static float Height(int x, int z)
        {
            var across = (z - Size * 0.5f) * Cell;
            var h = 7f - x * Cell * 0.11f;                        // it falls away from the spring
            h += across * across * 0.007f;                         // between two banks
            h += Mathf.Sin(x * 0.17f) * across * 0.03f;            // and winds a little
            h += (Mathf.PerlinNoise(x * 0.13f + 3.1f, z * 0.13f + 7.7f) - 0.5f) * 0.5f;
            if (x > 40) h -= 1.6f;                                 // a ledge across it
            var pond = new Vector2(x - 58, z - Size * 0.5f).magnitude / 13f;
            h -= 1.3f * Mathf.Clamp01(1f - pond * pond);           // a hollow under the ledge
            return h;
        }

        /// <summary>A field of water over the valley (and its ground, to draw it by).</summary>
        public static LiquidField Build(out HeightGround ground)
        {
            ground = new HeightGround(Size, Size, Height); // (sealed ground: clay. Give it a kind — soil, turf — and it drinks the rain)
            var field = ground.Field(Cell, new[] { 1f, 0.15f }, waterType: 1, rainType: 0);
            field.SetTraits(GlueType, GlueTraits);
            return field;
        }

        /// <summary>The ground as a mesh: a vertex at every column centre.</summary>
        public static Mesh GroundMesh(HeightGround ground)
        {
            int sx = ground.SizeX, sz = ground.SizeZ;
            var vertices = new Vector3[sx * sz];
            var colours = new Color[sx * sz];
            for (var z = 0; z < sz; z++)
            for (var x = 0; x < sx; x++)
            {
                var h = ground.Height(x, z);
                vertices[z * sx + x] = new Vector3(x * Cell, h, z * Cell);
                var slope = 0f;
                if (x > 0 && z > 0 && x < sx - 1 && z < sz - 1)
                    slope = new Vector2(ground.Height(x + 1, z) - ground.Height(x - 1, z), ground.Height(x, z + 1) - ground.Height(x, z - 1)).magnitude;
                colours[z * sx + x] = Color.Lerp(new Color(0.33f, 0.42f, 0.2f), new Color(0.42f, 0.36f, 0.28f), Mathf.Clamp01(slope * 1.6f));
            }

            var triangles = new int[(sx - 1) * (sz - 1) * 6];
            var t = 0;
            for (var z = 0; z < sz - 1; z++)
            for (var x = 0; x < sx - 1; x++)
            {
                var i = z * sx + x;
                triangles[t++] = i; triangles[t++] = i + sx; triangles[t++] = i + 1;
                triangles[t++] = i + 1; triangles[t++] = i + sx; triangles[t++] = i + sx + 1;
            }

            var mesh = new Mesh { name = "Valley", indexFormat = UnityEngine.Rendering.IndexFormat.UInt32 };
            mesh.vertices = vertices;
            mesh.colors = colours;
            mesh.triangles = triangles;
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        /// <summary>Pours glue for one tick on the valley's left bank, above the stream.</summary>
        public static void PourGlue(LiquidField field, HeightGround ground, float cubicMetresPerSecond)
        {
            const int x = 22, z = Size / 2 - 16;
            field.Add(x, z, ground.Height(x, z) + 0.01f, GlueType, cubicMetresPerSecond / LiquidField.TickRate);
        }

        /// <summary>The middle of the pond, on its bed (grid-local metres).</summary>
        public static Vector3 Pond(HeightGround ground) => new Vector3(58 * Cell, ground.Height(58, Size / 2) + 0.2f, Size / 2 * Cell);

        /// <summary>What the spring gives in one simulation tick, poured at the valley's head.</summary>
        public static void Pour(LiquidField field, HeightGround ground, float cubicMetresPerSecond)
        {
            const int x = 5, z = Size / 2;
            for (var dz = -1; dz <= 1; dz++)
                field.Add(x, z + dz, ground.Height(x, z + dz) + 0.01f, 1, cubicMetresPerSecond / 3f / LiquidField.TickRate);
        }

        private void Start()
        {
            _field = Build(out _ground);
            var land = new GameObject("Ground");
            land.transform.SetParent(transform, false);
            var shape = land.AddComponent<MeshFilter>();
            shape.sharedMesh = GroundMesh(_ground);
            var material = new Material(Shader.Find("Universal Render Pipeline/Lit"));
            material.SetColor("_BaseColor", new Color(0.3f, 0.32f, 0.22f));
            material.SetFloat("_Smoothness", 0.05f);
            land.AddComponent<MeshRenderer>().sharedMaterial = material;
            _view = gameObject.AddComponent<LiquidView>();
            _view.Ground = new[] { shape }; // water on steep ground is drawn on this very mesh
            _view.Simulate = false; // this script steps the field itself, to pour the spring in step with it
            // Clear water, and an opaque light grey glue (absorption rgb + turbidity; scatter rgb + roughness).
            _view.Show(_field, new[] { LiquidMaps.ClearWaterAbsorb, new Vector4(9f, 9f, 9.5f, 1f) },
                new[] { LiquidMaps.ClearWaterScatter, new Vector4(0.62f, 0.62f, 0.6f, 0.25f) });
            gameObject.AddComponent<Spray>().Show(_field);
        }

        private void Update()
        {
            LiquidMaps.Rain = Mathf.Clamp01(Rain / 0.33f);
            // Whole ticks, as LiquidField.Step makes them, with the spring poured before each.
            _carry += Time.deltaTime;
            for (var n = 0; n < 3 && _carry >= 1f / LiquidField.TickRate; n++)
            {
                _carry -= 1f / LiquidField.TickRate;
                if (Spring > 0f) Pour(_field, _ground, Spring);
                if (Glue > 0f) PourGlue(_field, _ground, Glue);
                _field.StepTicks(1, Rain);
                foreach (var c in _field.Cured) Set += c.Volume;
            }

            if (_carry > 1f / LiquidField.TickRate) _carry = 0f;
        }

        private float _carry;

        private void OnGUI()
        {
            GUILayout.BeginArea(new Rect(12, 12, 260, 230), GUI.skin.box);
            GUILayout.Label($"Spring: {Spring * 1000f:0} litres a second");
            Spring = GUILayout.HorizontalSlider(Spring, 0f, 0.2f);
            GUILayout.Label($"Rain: {Rain:0.00} m a minute");
            Rain = GUILayout.HorizontalSlider(Rain, 0f, 0.33f);
            GUILayout.Label($"Glue: {Glue * 1000f:0} litres a second");
            Glue = GUILayout.HorizontalSlider(Glue, 0f, 0.05f);
            GUILayout.Label($"Water: {_field.Total(1):0.0} m³, glue {_field.Total(GlueType) * 1000f:0} L, set {Set * 1000f:0} L, {_field.ActiveCount} tiles awake");
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Blast the pond")) _field.Blast(Pond(_ground), 2.5f, 9f);
            if (GUILayout.Button("Throw a stone in"))
                _field.Splash(Pond(_ground) + new Vector3(Random.Range(-2f, 2f), 0f, Random.Range(-2f, 2f)), 0.7f, 4.5f, 0.12f, 1.5f, new Vector3(0.6f, 0f, 0f));
            GUILayout.EndHorizontal();
            GUILayout.EndArea();
        }

        private void OnDestroy()
        {
            if (_view != null) _view.Hide();
            _field?.Dispose();
        }
    }
}
