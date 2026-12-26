#ifndef RILL_WATER_INCLUDED
#define RILL_WATER_INCLUDED

// Rill — what shaders see of the water: per-column maps of the water open to the sky (uploaded by Rill.LiquidMaps),
// the rain, and helpers to read them smoothly. Included by Rill/Water; include it in a ground shader to draw the
// thinnest water as a wet, glossy film (RillGroundFilm), raindrop rings (RillRainRipples), and to know what the sky
// reaches (RillSkyExposure).
// _RillRain: rain intensity 0..1 now (LiquidMaps.Rain).
// _RillSkyTop + _RillSkyRect: highest ground per column (world Y, R16F) — what the sky can reach.

float _RillRain;

// The clock water animates by (waves, flow phases, rain rings). Dev tools freeze it (_RillWaterFreeze = 1) so that
// captures taken at different moments show the same waves, and pick a debug view of the water (_RillWaterDebug).
float _RillWaterFreeze;
float _RillWaterFrozenTime;
float _RillWaterDebug;
float RillTime() { return _RillWaterFreeze > 0.5 ? _RillWaterFrozenTime : _Time.y; }
TEXTURE2D(_RillSkyTop);
SAMPLER(sampler_RillSkyTop);
float4 _RillSkyRect; // xy = world XZ of the map's corner, zw = 1 / size (m)
float _RillSkyReady;

// Water open to the sky, per column (Rill.LiquidMaps, same rect as the sky map): x standing water 0..1,
// y its surface height (world), z a film of water on the ground 0..1.
TEXTURE2D(_RillSkyWater); SAMPLER(sampler_RillSkyWater);
float4 _RillSkyWaterTexel; // 1/w, 1/h, w, h

// The open-sky water's motion and shape per column (Rill.LiquidMaps, LiquidWaterMapsJob; same rect and texel
// size as the sky-water map). Flow: xy velocity (m/s), z white water, all × w; w = how much water the column has.
// Shape: xy slope of the surface, z depth (m), all × w. Divide the filtered value by the filtered w.
TEXTURE2D(_RillWaterFlow); SAMPLER(sampler_RillWaterFlow);
TEXTURE2D(_RillWaterShape); SAMPLER(sampler_RillWaterShape);
// Which liquid a column's open water is: the film weight w in the channel of its index (0..3).
TEXTURE2D(_RillWaterKind); SAMPLER(sampler_RillWaterKind);

// Cubic B-spline filtering from four bilinear taps: a C2-smooth field between column centres, so its iso-lines are round
// curves and nothing shaded from it has a kink along a column line (bilinear / per-triangle fields are straight segments
// and corners — the cells' outline).
float4 RillMapSmooth(TEXTURE2D_PARAM(map, smp), float2 uv)
{
    float2 t = uv * _RillSkyWaterTexel.zw - 0.5;
    float2 i = floor(t);
    float2 f = t - i;
    float2 f2 = f * f, f3 = f2 * f;
    float2 w0 = (1.0 - 3.0 * f + 3.0 * f2 - f3) / 6.0;
    float2 w1 = (4.0 - 6.0 * f2 + 3.0 * f3) / 6.0;
    float2 w2 = (1.0 + 3.0 * f + 3.0 * f2 - 3.0 * f3) / 6.0;
    float2 w3 = f3 / 6.0;
    float2 g0 = w0 + w1, g1 = w2 + w3;
    float2 h0 = (i - 0.5 + w1 / g0) * _RillSkyWaterTexel.xy;
    float2 h1 = (i + 1.5 + w3 / g1) * _RillSkyWaterTexel.xy;
    float4 a = SAMPLE_TEXTURE2D_LOD(map, smp, float2(h0.x, h0.y), 0);
    float4 b = SAMPLE_TEXTURE2D_LOD(map, smp, float2(h1.x, h0.y), 0);
    float4 c = SAMPLE_TEXTURE2D_LOD(map, smp, float2(h0.x, h1.y), 0);
    float4 d = SAMPLE_TEXTURE2D_LOD(map, smp, float2(h1.x, h1.y), 0);
    return lerp(lerp(a, b, g1.x), lerp(c, d, g1.x), g1.y);
}

float4 RillSkyWaterSmooth(float2 uv)
{
    return RillMapSmooth(TEXTURE2D_ARGS(_RillSkyWater, sampler_RillSkyWater), uv);
}

float4 RillSkyRow(float3 x, float y, float3 w)
{
    return SAMPLE_TEXTURE2D_LOD(_RillSkyWater, sampler_RillSkyWater, float2(x.x, y), 0) * w.x
        + SAMPLE_TEXTURE2D_LOD(_RillSkyWater, sampler_RillSkyWater, float2(x.y, y), 0) * w.y
        + SAMPLE_TEXTURE2D_LOD(_RillSkyWater, sampler_RillSkyWater, float2(x.z, y), 0) * w.z;
}

// Catmull-Rom (interpolating) reconstruction from 16 column centres: smooth (C1) like the B-spline — round iso-lines,
// no cell outline — but it passes through each column's own value, so even a one-column puddle keeps its water over its
// own column and is cut there (the B-spline smears it into its dry neighbours, where the sheet doesn't belong).
float4 RillSkyWaterSharp(float2 uv)
{
    float2 t = uv * _RillSkyWaterTexel.zw - 0.5;
    float2 i = floor(t);
    float2 f = t - i;
    float2 f2 = f * f, f3 = f2 * f;
    float2 w0 = -0.5 * f3 + f2 - 0.5 * f;
    float2 w1 = 1.5 * f3 - 2.5 * f2 + 1.0;
    float2 w2 = -1.5 * f3 + 2.0 * f2 + 0.5 * f;
    float2 w3 = 0.5 * f3 - 0.5 * f2;
    // (Nine reads for sixteen: the two middle columns of each row share one, between them.)
    float2 mid = w1 + w2;
    float2 x0 = (i - 0.5) * _RillSkyWaterTexel.xy, x1 = (i + 0.5 + w2 / mid) * _RillSkyWaterTexel.xy, x3 = (i + 2.5) * _RillSkyWaterTexel.xy;
    float4 sum = RillSkyRow(float3(x0.x, x1.x, x3.x), x0.y, float3(w0.x, mid.x, w3.x)) * w0.y
        + RillSkyRow(float3(x0.x, x1.x, x3.x), x1.y, float3(w0.x, mid.x, w3.x)) * mid.y
        + RillSkyRow(float3(x0.x, x1.x, x3.x), x3.y, float3(w0.x, mid.x, w3.x)) * w3.y;
    return sum;
}

float2 RillHash22(float2 p)
{
    float3 p3 = frac(float3(p.xyx) * float3(0.1031, 0.1030, 0.0973));
    p3 += dot(p3, p3.yzx + 33.33);
    return frac((p3.xx + p3.yz) * p3.zy);
}

float RillValueNoise(float2 p)
{
    float2 i = floor(p), f = p - i;
    f = f * f * (3.0 - 2.0 * f);
    return lerp(lerp(RillHash22(i).x, RillHash22(i + float2(1, 0)).x, f.x), lerp(RillHash22(i + float2(0, 1)).x, RillHash22(i + 1.0).x, f.x), f.y);
}

// Water on steep ground (Rill.LiquidRuns), per column: x how far the sheet gives way to a run, y the curtains,
// z the ground is wet by a run on it, w a run is within two columns.
TEXTURE2D(_RillRunHide); SAMPLER(sampler_RillRunHide);
float _RillRunOn;

// The surface's height between column centres, mixed at full precision. (A texture unit mixes in steps of 1/256: where the
// height drops a metre or two from one column to the next they are half-centimetre stairs, and a wall that follows them
// was soaked in fine level stripes.)
float RillSkyHeight(float2 uv)
{
    float2 t = uv * _RillSkyWaterTexel.zw - 0.5;
    float2 i = floor(t), f = t - i;
    int2 a = (int2)max(i, 0), b = (int2)min(i + 1, _RillSkyWaterTexel.zw - 1);
    return lerp(lerp(LOAD_TEXTURE2D_LOD(_RillSkyWater, a, 0).y, LOAD_TEXTURE2D_LOD(_RillSkyWater, int2(b.x, a.y), 0).y, f.x),
        lerp(LOAD_TEXTURE2D_LOD(_RillSkyWater, int2(a.x, b.y), 0).y, LOAD_TEXTURE2D_LOD(_RillSkyWater, b, 0).y, f.x), f.y);
}

// A film of water lying on open, level-ish ground (returned), and `under`: how far the ground here lies under a sheet of
// standing water (soaked through — it reads as a lake bed through the surface; the water above it is what reflects, the
// bed does not).
half RillGroundFilm(float3 posWS, float normalY, out half under)
{
    under = 0;
    if (_RillSkyWaterTexel.z <= 0) return 0;
    float2 uv = (posWS.xz - _RillSkyRect.xy) * _RillSkyRect.zw;
    if (any(uv < 0.0) || any(uv > 1.0)) return 0;
    float4 near = SAMPLE_TEXTURE2D_LOD(_RillSkyWater, sampler_RillSkyWater, uv, 0);
    if (near.z <= 0.001 || posWS.y < near.y - 3.0) return 0; // dry here, or far under the open ground (a tunnel)
    // On a steep face water running down it is what wets it, not a level: soaked by height it had a straight level edge,
    // which no wall has. It is wet under the run and a little to its sides, along an edge that goes down with the water.
    half byRun = 0;
    if (_RillRunOn > 0.5 && normalY < 0.8)
    {
        float2 run = SAMPLE_TEXTURE2D_LOD(_RillRunHide, sampler_RillRunHide, uv, 0).ba;
        byRun = (half)(smoothstep(0.0, 0.5, run.y) * (1.0 - smoothstep(0.6, 0.8, normalY)));
        if (byRun > 0.0h && run.x > 0.0) // (dry beside it: nothing to work out)
        {
            float2 q = float2(posWS.x + posWS.z, posWS.x - posWS.z) * 2.3 + posWS.y * 0.35;
            float ragged = (RillValueNoise(q) - 0.5) * 0.5 + (RillValueNoise(q * 3.1 + 7.0) - 0.5) * 0.25;
            under = (half)smoothstep(0.25, 0.8, run.x + ragged * saturate(run.x * 4.0));
        }
    }

    if (byRun < 1.0h) under = lerp((half)(saturate((RillSkyHeight(uv) - posWS.y) * 20.0) * saturate(near.x * 4.0)), under, byRun);
    if (normalY <= 0.7) return 0; // (no film on a wall: nothing to look up)

    // Films lie on level ground: none on a slope steeper than ~45°, a full one under ~25°.
    return (half)smoothstep(0.15, 0.6, RillSkyWaterSmooth(uv).z) * (half)smoothstep(0.7, 0.9, normalY);
}

// 1 where the sky reaches this point (nothing solid above it), fading over half a metre under an overhang's edge.
half RillSkyExposure(float3 posWS)
{
    if (_RillSkyReady < 0.5) return 1.0h;
    float2 uv = (posWS.xz - _RillSkyRect.xy) * _RillSkyRect.zw;
    if (any(uv < 0.0) || any(uv > 1.0)) return 1.0h; // outside the field: open ground
    float top = SAMPLE_TEXTURE2D_LOD(_RillSkyTop, sampler_RillSkyTop, uv, 0).r;
    return (half)saturate((posWS.y - top) * 2.0 + 1.0);
}

// Exposure of a surface point: the sky-line is read a little out along the surface normal, so a pit's floor reads its own
// column (not the rim next to it), a pit wall reads the open pit it faces, and a tunnel ceiling reads the ground above it.
half RillSkyExposureAt(float3 posWS, float3 normalWS)
{
    if (_RillSkyReady < 0.5) return 1.0h;
    float3 p = posWS + normalWS * 0.4;
    float2 uv = (p.xz - _RillSkyRect.xy) * _RillSkyRect.zw;
    if (any(uv < 0.0) || any(uv > 1.0)) return 1.0h;
    float top = SAMPLE_TEXTURE2D_LOD(_RillSkyTop, sampler_RillSkyTop, uv, 0).r;
    return (half)saturate((p.y - top) * 2.0 + 1.5);
}

// One layer of drop impacts: each cell holds one drop at a random spot and time; its ring spreads and fades.
// Returns the slope (d height / d xz) of the ripple surface.
float2 RillRippleLayer(float2 p, float time, float density)
{
    float2 cell = floor(p);
    float2 f = p - cell;
    float2 h = RillHash22(cell);
    float life = frac(time * (0.9 + h.y * 0.4) + h.x);
    if (h.y > density) return 0.0;
    float2 c = 0.3 + 0.4 * RillHash22(cell + 17.31);
    float2 d = f - c;
    float r = length(d) + 1e-4;
    float radius = life * 0.3;
    float x = (r - radius) * 28.0;
    float fade = (1.0 - life) * (1.0 - life);
    float ring = sin(x * 3.14159) * exp(-x * x * 0.25) * fade;
    return d / r * ring;
}

// Raindrop ripples on a horizontal surface: slope in xz (add to a normal's xz), scaled by the rain intensity.
float2 RillRainRipples(float3 posWS, float intensity)
{
    if (intensity <= 0.001) return 0.0;
    float t = RillTime() * 1.6;
    float2 p = posWS.xz * 3.1;
    float2 s = RillRippleLayer(p, t, intensity) + RillRippleLayer(p * 1.37 + 5.17, t + 0.43, intensity * 0.8);
    return s * 0.55 * intensity;
}

#endif
