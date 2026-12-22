using System;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Rill
{
    // Splashes: liquid pushed aside and thrown into the air by a blast or a body, and its way back.
    public sealed partial class LiquidField
    {
        /// <summary>Lumps of liquid in the air at once, at most: past that a splash throws fewer, bigger ones.</summary>
        public const int MaxDrops = 512;

        private NativeArray<LiquidDrop> _drops;
        private NativeList<LiquidDropEvent> _thrown, _landed;
        private int _dropCount;
        private Unity.Mathematics.Random _splashRandom = new Unity.Mathematics.Random(0x52696C6C);

        /// <summary>Lumps of liquid in the air now.</summary>
        public int DropCount => _dropCount;

        /// <summary>The lumps in the air (the first <see cref="DropCount"/>).</summary>
        public NativeArray<LiquidDrop> Drops => _drops;

        /// <summary>Lumps thrown and landed since <see cref="ClearDropEvents"/>: what a host draws spray and sounds from.</summary>
        public NativeArray<LiquidDropEvent> Thrown => _thrown.IsCreated ? _thrown.AsArray() : default;
        /// <inheritdoc cref="Thrown"/>
        public NativeArray<LiquidDropEvent> Landed => _landed.IsCreated ? _landed.AsArray() : default;

        public void ClearDropEvents()
        {
            if (!_thrown.IsCreated) return;
            _thrown.Clear();
            _landed.Clear();
        }

        /// <summary>Liquid in the air (m³): not in <see cref="TotalVolume"/> until it lands.</summary>
        public float AirborneVolume
        {
            get
            {
                var v = 0f;
                for (var i = 0; i < _dropCount; i++) v += _drops[i].Volume;
                return v;
            }
        }

        /// <summary>
        /// A blast at a grid-local point: the liquid within <paramref name="radius"/> m is thrown up — the share
        /// <paramref name="thrown"/> of it at the middle, less toward the rim — at up to <paramref name="speed"/> m/s, and the
        /// liquid out to twice as far is driven away from it. It falls back as lumps (<see cref="Drops"/>), and the wave and the
        /// hole it leaves are the field's own: no liquid is made or lost. Returns the m³ thrown.
        /// </summary>
        public float Blast(float3 at, float radius, float speed, float thrown = 0.5f) => Splash(at, radius, speed, thrown, speed * 0.6f, float3.zero);

        /// <summary>
        /// The same for a body that hits the surface: <paramref name="push"/> is how fast the liquid is driven aside (m/s), and
        /// <paramref name="lean"/> is added to what is thrown (the way the body was going).
        /// </summary>
        public float Splash(float3 at, float radius, float speed, float thrown, float push, float3 lean)
        {
            if (radius <= 0f) return 0f;
            var reach = radius * 2f;
            int cx = (int)math.round(at.x / _vs), cz = (int)math.round(at.z / _vs), r = (int)math.ceil(reach / _vs);
            // First what there is to throw, so the lumps can be sized to the room for them.
            var total = 0f;
            for (var pass = 0; pass < 2; pass++)
            {
                var lump = math.max(0.002f, total / math.max(1, (MaxDrops - _dropCount) * 0.8f));
                for (var z = math.max(0, cz - r); z <= math.min(_sz - 1, cz + r); z++)
                for (var x = math.max(0, cx - r); x <= math.min(_sx - 1, cx + r); x++)
                {
                    var c = Column(x, z);
                    var s = SpanAt(c, at.y);
                    if (s < 0 || _depth[s] <= 0.02f) continue;
                    // Water far over or under the blast is out of its reach.
                    var over = _floor[s] + _depth[s] - at.y;
                    if (over < -radius || over > radius * 3f) continue;
                    var off = new float2(x * _vs - at.x, z * _vs - at.z);
                    var dist = math.length(off);
                    if (dist >= reach) continue;
                    var near = math.saturate(1f - dist / radius);
                    // A sluggish liquid (oil, glue) heaves where water splashes.
                    var type = _type[s];
                    var lively = math.sqrt(math.saturate(_flowRates[math.clamp(type - 1, 0, _flowRates.Length - 1)]));
                    var volume = _depth[s] * _vs * _vs * thrown * lively * math.smoothstep(0f, 0.6f, near);
                    if (pass == 0)
                    {
                        total += volume;
                        continue;
                    }

                    var away = dist > 1e-3f ? off / dist : float2.zero;
                    Push(x, z, s, away * (push * lively * math.saturate((reach - dist) / reach)));
                    WakeColumn(c);
                    if (volume < 1e-4f) continue;
                    var lumps = math.clamp((int)math.round(volume / lump), 1, 24);
                    var mud = _mud[s];
                    var top = _floor[s] + _depth[s];
                    for (var i = 0; i < lumps && _dropCount < MaxDrops; i++)
                    {
                        var taken = Remove(s, volume / lumps);
                        if (taken <= 0f) break;
                        var a = _splashRandom.NextFloat2(-0.5f, 0.5f) * _vs;
                        var pos = new float3(x * _vs + a.x, top, z * _vs + a.y);
                        var o = off + a;
                        var od = math.length(o);
                        // A column goes up in the middle, a crown opens round it.
                        var outward = od > 1e-3f ? o / od : float2.zero;
                        var up = speed * lively * math.lerp(0.45f, 1f, near) * _splashRandom.NextFloat(0.55f, 1f);
                        var aside = speed * lively * math.lerp(0.45f, 0.12f, near) * _splashRandom.NextFloat(0.4f, 1.1f);
                        Throw(new LiquidDrop
                        {
                            Position = pos, Velocity = new float3(outward.x * aside, up, outward.y * aside) + lean, Volume = taken, Mud = mud,
                            Type = type, Span = s,
                        });
                    }
                }

                if (pass == 0 && _dropCount >= MaxDrops) total = 0f;
            }

            return total;
        }

        /// <summary>Drives the liquid of a span along (its pipes that way get the flow of that speed; the field takes it from there).</summary>
        private void Push(int x, int z, int s, float2 u)
        {
            var f = _flux[s];
            var t = _target[s];
            for (var d = 0; d < 4; d++)
            {
                var along = u.x * LiquidMath.Dx(d) + u.y * LiquidMath.Dz(d);
                int nx = x + LiquidMath.Dx(d), nz = z + LiquidMath.Dz(d);
                if (along <= 0f || nx < 0 || nz < 0 || nx >= _sx || nz >= _sz) continue;
                var n = SpanAt(Column(nx, nz), _floor[s] + _depth[s]);
                if (n < 0 || !LiquidMath.Compatible(_type[s], _type[n], _water, _rain)) continue;
                f[d] = math.max(t[d] == n ? f[d] : 0f, along * _depth[s] * _vs);
                t[d] = n;
            }

            _flux[s] = f;
            _target[s] = t;
        }

        private void Throw(LiquidDrop drop)
        {
            if (!_drops.IsCreated)
            {
                _drops = new NativeArray<LiquidDrop>(MaxDrops, Allocator.Persistent);
                _thrown = new NativeList<LiquidDropEvent>(MaxDrops, Allocator.Persistent);
                _landed = new NativeList<LiquidDropEvent>(MaxDrops, Allocator.Persistent);
            }

            _drops[_dropCount++] = drop;
            Tell(_thrown, drop, true);
        }

        private static void Tell(NativeList<LiquidDropEvent> list, in LiquidDrop d, bool intoLiquid)
        {
            if (list.Length >= MaxDrops * 2) return; // nobody listens
            list.Add(new LiquidDropEvent { Position = d.Position, Velocity = d.Velocity, Volume = d.Volume, Type = d.Type, IntoLiquid = intoLiquid });
        }

        private void FlyDrops(float dt)
        {
            if (_dropCount == 0) return;
            new LiquidDropJob
            {
                Drops = _drops, Count = _count, Floor = _floor, Ceil = _ceil, Depth = _depth, SizeX = _sx, SizeZ = _sz, N = _dropCount,
                Dt = dt, Cell = _vs,
            }.Run();
            for (var i = _dropCount - 1; i >= 0; i--)
            {
                if (_drops[i].Landed == 0) continue;
                Land(_drops[i]);
                _drops[i] = _drops[--_dropCount];
            }
        }

        /// <summary>Lands everything in the air now where it is (before a save: a save holds the field, not the air).</summary>
        public void LandDrops()
        {
            if (_dropCount == 0) return;
            for (var i = _dropCount - 1; i >= 0; i--) Land(_drops[i]);
            _dropCount = 0;
            // The host's own copy of the liquid (what it saves) learns of it now, not at the next tick.
            TakeWakes();
            BuildActiveList();
            _ground.LiquidChanged(_active.AsArray(), Spans);
        }

        private void Land(in LiquidDrop d)
        {
            int x = (int)math.round(d.Position.x / _vs), z = (int)math.round(d.Position.z / _vs);
            x = math.clamp(x, 0, _sx - 1);
            z = math.clamp(z, 0, _sz - 1);
            var s = SpanAt(Column(x, z), d.Position.y);
            var wet = s >= 0 && _depth[s] > 0.02f;
            Tell(_landed, d, wet);
            if (Add(x, z, d.Position.y, d.Type, d.Volume, d.Mud) > 0f) return;
            // The ground closed there, or another liquid lies there: back to where it last had room.
            var c = d.Span / MaxSpans;
            if (d.Span % MaxSpans < _count[c]) Add(c % _sx, c / _sx, _floor[d.Span], d.Type, d.Volume, d.Mud);
        }

        private void DisposeSplash()
        {
            if (!_drops.IsCreated) return;
            _drops.Dispose();
            _thrown.Dispose();
            _landed.Dispose();
        }
    }
}
