using Rill;
using UnityEngine;

namespace Rill.Samples
{
    /// <summary>
    /// Draws a field's splashes (<see cref="LiquidField.Thrown"/>, <see cref="LiquidField.Landed"/>): each lump of water in the
    /// air as a torn white sheet and the drops round it, flying the arc the lump itself flies, and a little crown where it
    /// lands. A small start: a game would bring its own particles.
    /// </summary>
    public sealed class Spray : MonoBehaviour
    {
        private LiquidField _field;
        private ParticleSystem _sheets, _drops;

        public void Show(LiquidField field)
        {
            _field = field;
            _sheets = Make("Sheets", Torn(), ParticleSystemRenderMode.Billboard, 1200);
            _drops = Make("Drops", Dot(), ParticleSystemRenderMode.Stretch, 5000);
        }

        private void LateUpdate()
        {
            if (_field == null || !_field.Thrown.IsCreated) return;
            foreach (var e in _field.Thrown)
            {
                var flight = Mathf.Clamp(2f * e.Velocity.y / 9.81f, 0.3f, 2.2f);
                var size = Mathf.Clamp(Mathf.Pow(e.Volume, 1f / 3f) * 2.4f, 0.12f, 1f);
                Emit(_sheets, e.Position, e.Velocity, flight * Random.Range(0.7f, 1f), size * Random.Range(0.8f, 1.3f), Random.Range(0f, 360f));
                for (var k = 0; k < 6; k++)
                    Emit(_drops, (Vector3)e.Position + Random.insideUnitSphere * size * 0.4f,
                        (Vector3)e.Velocity * Random.Range(0.75f, 1.2f) + Random.insideUnitSphere * 0.7f, flight * Random.Range(0.8f, 1.1f), Random.Range(0.03f, 0.08f), 0f);
            }

            foreach (var e in _field.Landed)
                for (var k = 0; k < 3; k++)
                    Emit(_drops, e.Position, new Vector3(Random.Range(-1f, 1f), Random.Range(1f, 2.5f), Random.Range(-1f, 1f)), Random.Range(0.2f, 0.5f), 0.04f, 0f);
            _field.ClearDropEvents();
        }

        private void Emit(ParticleSystem ps, Vector3 at, Vector3 velocity, float life, float size, float turn) =>
            ps.Emit(new ParticleSystem.EmitParams { position = transform.TransformPoint(at), velocity = velocity, startLifetime = life, startSize = size, rotation = turn }, 1);

        private ParticleSystem Make(string what, Texture2D picture, ParticleSystemRenderMode mode, int most)
        {
            var go = new GameObject(what);
            go.transform.SetParent(transform, false);
            var ps = go.AddComponent<ParticleSystem>();
            var main = ps.main;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.gravityModifier = 1f;
            main.maxParticles = most;
            main.startSpeed = 0f;
            var emission = ps.emission;
            emission.enabled = false;
            var shape = ps.shape;
            shape.enabled = false;
            var colour = ps.colorOverLifetime;
            colour.enabled = true;
            var fade = new Gradient();
            fade.SetKeys(new[] { new GradientColorKey(new Color(0.93f, 0.97f, 1f), 0f), new GradientColorKey(new Color(0.93f, 0.97f, 1f), 1f) },
                new[] { new GradientAlphaKey(0.75f, 0f), new GradientAlphaKey(0.55f, 0.6f), new GradientAlphaKey(0f, 1f) });
            colour.color = fade;
            var renderer = go.GetComponent<ParticleSystemRenderer>();
            renderer.renderMode = mode;
            renderer.velocityScale = 0.02f;
            renderer.lengthScale = 1f;
            renderer.sharedMaterial = new Material(Shader.Find("Sprites/Default")) { mainTexture = picture };
            return ps;
        }

        private static Texture2D Dot() => Picture((r, a) => Mathf.Clamp01(1.2f - r * 1.2f));

        /// <summary>A lump of water torn into threads and holes.</summary>
        private static Texture2D Torn() => Picture((r, a) =>
        {
            float x = Mathf.Cos(a) * r, y = Mathf.Sin(a) * r;
            var threads = Mathf.PerlinNoise(x * 5f + 9f, y * 2.2f + 4f) * 0.65f + Mathf.PerlinNoise(x * 12f + 2f, y * 6f + 7f) * 0.35f;
            return Mathf.Clamp01((threads - 0.3f - r * r * 0.4f) * 4.5f) * Mathf.Clamp01((1f - r) * 5f);
        });

        private static Texture2D Picture(System.Func<float, float, float> alpha)
        {
            const int n = 128;
            var t = new Texture2D(n, n, TextureFormat.RGBA32, true) { wrapMode = TextureWrapMode.Clamp };
            for (var y = 0; y < n; y++)
            for (var x = 0; x < n; x++)
            {
                var p = new Vector2(x + 0.5f, y + 0.5f) / n * 2f - Vector2.one;
                t.SetPixel(x, y, new Color(1f, 1f, 1f, alpha(p.magnitude, Mathf.Atan2(p.y, p.x))));
            }

            t.Apply();
            return t;
        }
    }
}
