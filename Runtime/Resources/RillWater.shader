// Rill — the liquid's surface (LiquidSheetJob sheets): one body of liquid with real optics.
//  - Refraction of what's under the surface (_CameraOpaqueTexture), guarded so nearer objects don't bleed in.
//  - Beer–Lambert absorption + in-scattering by the thickness of liquid the view ray crosses (depth texture),
//    per liquid type (LiquidMaps.SetOptics): clear groundwater, muddy rainwater, black oil, toxic sludge.
//  - Schlick fresnel reflection of the environment probe + GGX sun glint with shadows; ambient from SH, so
//    underground water is as dark as the cave around it .
//  - Water open to the sky is shaded per pixel from smooth per-column maps (flow, surface slope, depth, white water,
//    coverage — cubic-filtered, see RillWater.hlsl), not from vertex attributes: no quad, triangle or chunk shows.
//    Water under a roof (caves) keeps the vertex data.
//  - Detail normals carried along the flow (two phases, each undistorted when it is strongest, their hand-over staggered
//    by low-frequency noise), raindrop ripples, soft shoreline, white water on fast flow.
Shader "Rill/Water"
{
    Properties
    {
        [Normal][NoScaleOffset] _NormalMap ("Wave Normals", 2D) = "bump" {}
        _WaveTiling ("Wave Tiling (per m)", Float) = 0.45
        _WaveStrength ("Wave Strength", Range(0, 1.5)) = 0.45
        _WaveSpeed ("Wave Speed", Float) = 0.035
        _FlowSpeed ("Flow Speed", Float) = 6
        _Refraction ("Refraction", Range(0, 0.2)) = 0.045
        _Roughness ("Roughness", Range(0.01, 0.5)) = 0.06
        _ShoreFade ("Shore Fade (m)", Float) = 0.05
        _ShoreFoam ("Shore Foam (m)", Float) = 0.07
        _FoamColor ("Foam Color", Color) = (0.86, 0.84, 0.78, 1)
    }

    SubShader
    {
        Tags { "RenderType" = "Transparent" "Queue" = "Transparent-10" "RenderPipeline" = "UniversalPipeline" }

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }
            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off
            Cull Off

            HLSLPROGRAM
            #pragma target 3.5
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_fog
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareOpaqueTexture.hlsl"
            #include "Packages/dev.rill.water/Runtime/Shaders/RillWater.hlsl"

            TEXTURE2D(_NormalMap);
            SAMPLER(sampler_NormalMap);

            CBUFFER_START(UnityPerMaterial)
                float _WaveTiling;
                half _WaveStrength;
                float _WaveSpeed;
                float _FlowSpeed;
                half _Refraction;
                half _Roughness;
                float _ShoreFade;
                float _ShoreFoam;
                half4 _FoamColor;
            CBUFFER_END

            // Per liquid type (LiquidMaps.SetOptics): rgb = absorption per metre, a = turbidity
            // (0 clear … 1 opaque mud); scatter rgb = the colour light picks up inside, a = surface roughness boost.
            float4 _RillLiquidAbsorb[8];
            float4 _RillLiquidScatter[8];
            // The optics of each channel of the which-liquid map (LiquidField.SetKindSlot; by default type = channel + 1).
            float4 _RillSlotAbsorb[4];
            float4 _RillSlotScatter[4];
            float _RillRainLiquid; // index of rainwater's optics (blended in by the vertex muddiness)

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS : NORMAL;
                float4 data : TEXCOORD0; // flow x, flow z, foam, liquid index
                float2 edge : TEXCOORD1; // x: liquid depth under this vertex (m; 0 where the sheet dives under dry ground), y: 1 = open to the sky (shaded from the maps)
                float mud : TEXCOORD2;   // share of rainwater mixed into groundwater
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float3 normalWS : TEXCOORD1;
                float4 data : TEXCOORD2;
                float4 positionNDC : TEXCOORD3;
                half fogFactor : TEXCOORD4;
                float2 edge : TEXCOORD5;
                float mud : TEXCOORD6;
            };

            Varyings Vert(Attributes input)
            {
                Varyings o;
                VertexPositionInputs pos = GetVertexPositionInputs(input.positionOS.xyz);
                o.positionCS = pos.positionCS;
                o.positionWS = pos.positionWS;
                o.positionNDC = pos.positionNDC;
                o.normalWS = TransformObjectToWorldNormal(input.normalOS);
                o.data = input.data;
                o.fogFactor = ComputeFogFactor(pos.positionCS.z);
                o.edge = input.edge;
                o.mud = input.mud;
                return o;
            }

            half3 SampleWaves(float2 uv)
            {
                return UnpackNormalScale(SAMPLE_TEXTURE2D(_NormalMap, sampler_NormalMap, uv), _WaveStrength);
            }

            float WaterValueNoise(float2 p)
            {
                float2 i = floor(p);
                float2 f = frac(p);
                f = f * f * (3.0 - 2.0 * f);
                float a = RillHash22(i).x;
                float b = RillHash22(i + float2(1, 0)).x;
                float c = RillHash22(i + float2(0, 1)).x;
                float d = RillHash22(i + float2(1, 1)).x;
                return lerp(lerp(a, b, f.x), lerp(c, d, f.x), f.y);
            }

            // Two crossing wave layers; on moving liquid they are carried along the flow (m/s). Two phases half a cycle
            // apart: each is shown undistorted at the moment it is strongest and faded out before it has been dragged far;
            // while a phase is invisible its pattern jumps to a fresh place. The cycle starts at a different moment from
            // place to place (low-frequency noise), so the hand-over never pulses across the whole surface at once.
            half3 DetailNormal(float3 posWS, float2 flow)
            {
                float2 p = posWS.xz * _WaveTiling;
                float t = RillTime() * _WaveSpeed;
                half3 calm = SampleWaves(p + float2(t, t * 0.6)) + SampleWaves(p * 1.9 + float2(-t * 1.3, t * 0.9) + 0.37);
                float speed = length(flow);
                const float cycle = 1.6; // seconds a phase lives
                // The waves travel with the water, up to 1.2 m/s (a faster drag would smear them within one phase).
                float2 carry = flow * (min(1.0, 1.2 / max(speed, 1e-3)) * cycle * 2.2 * _WaveTiling);
                float tt = RillTime() / cycle + WaterValueNoise(posWS.xz * 0.3) * 2.0;
                float ph0 = frac(tt), ph1 = frac(tt + 0.5);
                const float2 jump = float2(0.24, 0.2083333);
                half3 a = SampleWaves(p * 2.2 - carry * (ph0 - 0.5) + jump * floor(tt));
                half3 b = SampleWaves(p * 2.2 - carry * (ph1 - 0.5) + jump * floor(tt + 0.5) + 0.5);
                half wa = (half)(1.0 - abs(1.0 - 2.0 * ph0));
                half3 moving = a * wa + b * (1.0h - wa);
                half k = (half)smoothstep(0.03, 0.3, speed);
                // A fast run is rougher: its ripples stand steeper (they catch the sky and the sun, which is what shows a
                // clear, shallow stream at all).
                half steep = 1.6h + 1.4h * (half)saturate((speed - 0.4) / 0.8);
                return normalize(lerp(calm, moving * half3(steep, steep, 1), k));
            }

            // Open edge of a puddle: where the interpolated depth runs out. The threshold wanders with world-space noise, so
            // the edge is an irregular curve (a real puddle's), not the line between two columns.
            half EdgeMask(float depth, float3 posWS)
            {
                float n = WaterValueNoise(posWS.xz * 1.7) * 0.65 + WaterValueNoise(posWS.xz * 4.6 + 7.1) * 0.35;
                float thr = 0.002 + n * 0.014;
                float aa = max(0.004, fwidth(depth) * 1.5);
                return (half)smoothstep(thr, thr + aa, depth);
            }

            half4 Frag(Varyings input, bool frontFace : SV_IsFrontFace) : SV_Target
            {
                int type = clamp((int)(input.data.w + 0.5), 0, 7);
                int rainType = clamp((int)(_RillRainLiquid + 0.5), 0, 7);

                // Water open to the sky (the mesh says so: edge.y) is shaded from the smooth per-column maps wherever they
                // hold water there; under a roof, and where the maps are empty, from the vertices. Both weights are smooth.
                float2 suv = (input.positionWS.xz - _RillSkyRect.xy) * _RillSkyRect.zw;
                bool mapped = _RillSkyWaterTexel.z > 0 && all(suv > 0.0) && all(suv < 1.0);
                half open = mapped ? (half)saturate(input.edge.y) : 0.0h;
                half falling = (half)saturate(input.edge.y - 1.0); // a waterfall's curtain (edge.y = 2)
                open *= 1.0h - falling;
                float4 flowMap = mapped ? RillMapSmooth(TEXTURE2D_ARGS(_RillWaterFlow, sampler_RillWaterFlow), suv) : float4(0, 0, 0, 0);
                float4 shapeMap = mapped ? RillMapSmooth(TEXTURE2D_ARGS(_RillWaterShape, sampler_RillWaterShape), suv) : float4(0, 0, 0, 0);
                float inv = 1.0 / max(flowMap.w, 1e-3);
                half fromMap = open * (half)smoothstep(0.02, 0.25, flowMap.w);
                float2 flow = lerp(input.data.xy, flowMap.xy * inv, fromMap);
                half foamIn = (half)lerp(input.data.z, flowMap.z * inv, fromMap);
                float depth = lerp(input.edge.x, shapeMap.z * inv, fromMap);
                float3 geo = normalize(lerp(normalize(input.normalWS), normalize(float3(-shapeMap.x * inv, 1.0, -shapeMap.y * inv)), fromMap));

                // A film barely shows its drift; a stream a few centimetres deep shows all of it.
                half3 tn = DetailNormal(input.positionWS, flow * saturate(depth / 0.03) * (1.0h - falling));
                // Falling water: streaks running down it (sampled everywhere — texture derivatives are not defined inside a
                // branch — and blended in by the curtain's flag). They are carried by the time the water here left the
                // lip: the curtain's rows are steps of falling time (their drop goes with its square), so the streaks run
                // down and stretch as the water speeds up, and look the same however long the game has run. (Carried by
                // the clock times a speed that grew down the fall, they were sheared into ever finer bands across it as
                // the minutes went by: a texture, not water. 0.3.0)
                float fallAcross = dot(input.positionWS.xz, float2(-input.data.y, input.data.x));
                float fallT = RillTime();
                float flight = fallT - input.data.z * 0.6;
                // the streaks waver as they fall (a straight, even comb of them read as a corrugated texture, 0.3.0)
                fallAcross += (WaterValueNoise(float2(fallAcross * 0.8 + 7.3, flight * 0.9)) - 0.5) * 0.45;
                float2 fq = float2(fallAcross * 0.9, flight * 1.4);
                half3 fallN = SampleWaves(fq) * half3(1.2, 1.2, 1) + SampleWaves(fq * float2(2.3, 1.7) + 0.37) * half3(0.8, 0.8, 0);
                tn = normalize(lerp(tn, fallN, falling));
                // The curtain is a sheet of water: translucent, with long streaks running down it, whiter toward its foot.
                // Nothing in it is cut out or switched on and off: drawn as strands cut out of a noise, it read as a comb
                // of separate bars whose edges flickered as the noise ran down (0.3.0). The streaks are a smooth noise
                // stretched along the fall; the fine one fades out where the pixels could not hold it.
                float coarse = WaterValueNoise(float2(fallAcross * 2.2, flight * 1.2));
                float fine = WaterValueNoise(float2(fallAcross * 6.5 + 3.1, flight * 2.6 + 5.3));
                float fineHeld = saturate(1.0 - fwidth(fallAcross * 6.5) * 1.5);
                float strands = smoothstep(0.15, 0.85, coarse) * 0.65 + lerp(0.5, fine, fineHeld) * 0.35;
                foamIn = (half)lerp(foamIn, saturate(lerp(0.12, 0.6, input.data.z) + (strands - 0.5) * 0.9), falling);
                // Where the water breaks over the lip it froths: a white band along the top of the curtain, wider here and
                // narrower there (and drifting), so the lip is never a ruled line.
                half lipFroth = falling * (half)(1.0 - smoothstep(0.0, 0.1 + 0.22 * WaterValueNoise(float2(fallAcross * 3.1, fallT * 0.6)), input.data.z))
                                * (half)saturate(input.edge.x * 3.0);
                foamIn = max(foamIn, lipFroth * 0.9h);
                // Rain only rings on open, roughly level surfaces.
                float2 ripple = RillRainRipples(input.positionWS, _RillRain * RillSkyExposure(input.positionWS)) * saturate(geo.y * 2.0 - 1.0);
                float3 n = normalize(float3(geo.x + tn.x + ripple.x, geo.y * tn.z, geo.z + tn.y + ripple.y));

                float3 camPos = GetCameraPositionWS();
                float3 toCam = camPos - input.positionWS;
                float dist = length(toCam);
                float3 v = toCam / dist;
                // Looking up at the surface from inside the liquid: the camera is below it and there is a body of water there.
                // A back face alone isn't enough — a rain film on a heap's far slope shows its back to the camera too, and
                // was drawn as an opaque muddy band over the heap's crest.
                bool under = !frontFace && geo.y > 0.3 && camPos.y < input.positionWS.y && depth > 0.02;
                // Seen from behind — from under a body of water, or the back of a film — the surface faces the eye. (A
                // normal left pointing away gives n·v = 0, a perfect mirror: a film glimpsed from below showed the sky
                // upside down.)
                if (!frontFace) n = -n;
                // A puddle open to the sky: its outline is the smooth wetness field cut at a threshold that wanders with world
                // noise — round, ragged, never a cell or triangle edge. Under a roof (caves) the vertex depth does it.
                // Everything with a screen derivative is evaluated outside branches (derivatives need uniform flow).
                float4 sky = mapped ? RillSkyWaterSharp(saturate(suv)) : float4(0, 0, 0, 0);
                float wet = sky.x;
                float2 q = input.positionWS.xz;
                float nz = WaterValueNoise(q * 0.9 + 3.7) * 0.55 + WaterValueNoise(q * 2.6 + 11.1) * 0.3 + WaterValueNoise(q * 7.0) * 0.15;
                float thr = 0.3 + nz * 0.3; // the edge wanders inside the wet column's half of the way to a dry one
                float aa = max(0.03, fwidth(wet) * 1.5); // never sharper than ~1.5 px: the edge doesn't crawl as the view moves
                half skyMask = (half)smoothstep(thr - aa, thr + aa, wet);
                half depthMask = EdgeMask(input.edge.x, input.positionWS);
                half edgeMask = under ? 1.0h : lerp(depthMask, skyMask, open);
                // (At a ledge the mesh itself ends the sheet on the brink — nothing to cut here.)
                // A curtain is torn at its sides and thins toward its foot.
                if (falling > 0.5h)
                {
                    // edge.x = how much water falls here: a full flow falls as one sheet; where less and less falls (toward
                    // its ends) it fades out. Only a thin flow tears near its foot — softly, along the streaks.
                    half breakup = (half)(saturate(input.data.z * 1.3 - 0.3) * (1.0 - saturate(input.edge.x * 1.4)));
                    edgeMask = (half)(smoothstep(0.0, 0.3, input.edge.x) * (1.0 - breakup * smoothstep(0.6, 0.3, strands)));
                }
                // Muddiness of open water from the smooth, eased map (normalised by the film): the colour drifts between
                // clear and muddy instead of switching per vertex.
                float mud = lerp(saturate(input.mud), saturate(sky.w / max(sky.z, 1e-3)), open * (half)smoothstep(0.01, 0.05, sky.z));
                // Which liquid. Under a roof the vertex says. Open water reads the smooth kind map: each liquid's share
                // here, and where two liquids stand side by side (oil against water — they don't mix) the border is the
                // line where their shares are equal, wandering with the same noise as a puddle's edge. A vertex attribute
                // rounded per pixel drew that border along the mesh's triangles.
                float4 kind = mapped ? RillMapSmooth(TEXTURE2D_ARGS(_RillWaterKind, sampler_RillWaterKind), suv) : float4(0, 0, 0, 0);
                float kBest = max(max(kind.x, kind.y), max(kind.z, kind.w));
                int ka = kind.x >= kBest ? 0 : kind.y >= kBest ? 1 : kind.z >= kBest ? 2 : 3;
                float4 others = float4(ka == 0 ? -1.0 : kind.x, ka == 1 ? -1.0 : kind.y, ka == 2 ? -1.0 : kind.z, ka == 3 ? -1.0 : kind.w);
                float kNext = max(max(others.x, others.y), max(others.z, others.w));
                int kb = others.x >= kNext ? 0 : others.y >= kNext ? 1 : others.z >= kNext ? 2 : 3;
                // Ordered pair, so the noise pushes the line the same way from both sides.
                int k0 = min(ka, kb), k1 = max(ka, kb);
                float w0 = ka == k0 ? kBest : max(kNext, 0.0), w1 = ka == k1 ? kBest : max(kNext, 0.0);
                float lead = (w1 - w0) / max(w0 + w1, 1e-4) + (nz - 0.5) * 0.5;
                float kaa = max(0.07, fwidth(lead) * 1.5);
                float second = smoothstep(-kaa, kaa, lead); // 0 = liquid k0 … 1 = liquid k1
                half kinded = open * (half)smoothstep(0.02, 0.25, kBest);
                float4 absorbOwn = lerp(_RillLiquidAbsorb[type], lerp(_RillSlotAbsorb[k0], _RillSlotAbsorb[k1], second), kinded);
                float4 scatterOwn = lerp(_RillLiquidScatter[type], lerp(_RillSlotScatter[k0], _RillSlotScatter[k1], second), kinded);
                // Rain muddies clear liquids; an opaque one (oil) hides it.
                mud *= 1.0 - saturate(absorbOwn.a);
                float4 absorb = lerp(absorbOwn, _RillLiquidAbsorb[rainType], mud);
                float4 scatterC = lerp(scatterOwn, _RillLiquidScatter[rainType], mud);
                if (edgeMask <= 0.002h) discard;

                float2 screenUV = input.positionNDC.xy / input.positionNDC.w;
                float surfEye = LinearEyeDepth(input.positionCS.z, _ZBufferParams);
                float sceneEye = LinearEyeDepth(SampleSceneDepth(screenUV), _ZBufferParams);
                float pathScale = dist / max(surfEye, 1e-3);
                float path = max(0.0, sceneEye - surfEye) * pathScale; // metres of liquid along the view ray
                float vertical = path * saturate(abs(v.y) + 0.05);
                // Where the sheet runs past a drop or under dry ground its vertex depth is 0, so EdgeMask already fades it;
                // the real thickness below (depth buffer) only softens the shoreline (alpha below).

                // Refraction: bend by the surface slope, more through deeper liquid; never pick up what's in front.
                float2 bend = n.xz * _Refraction * saturate(path * 1.5) / max(1.0, surfEye * 0.15);
                float2 uvR = screenUV + bend;
                float sceneEyeR = LinearEyeDepth(SampleSceneDepth(uvR), _ZBufferParams);
                if (sceneEyeR < surfEye) { uvR = screenUV; sceneEyeR = sceneEye; }
                float pathR = max(0.0, sceneEyeR - surfEye) * pathScale;
                half3 behind = SampleSceneColor(uvR);

                // Light inside: what scatters toward the eye is lit by the sky (SH) and the sun.
                float4 shadowCoord = TransformWorldToShadowCoord(input.positionWS);
                Light sun = GetMainLight(shadowCoord);
                half sunVis = sun.shadowAttenuation * sun.distanceAttenuation;
                half3 ambient = SampleSH(float3(0, 1, 0));
                half3 inLight = ambient + sun.color * sunVis * saturate(sun.direction.y) * 0.6h;

                float turbidity = absorb.a;
                float3 sigma = absorb.rgb + turbidity * 6.0;
                // Water lies on something. Where the opaque scene behind this pixel is far further than the water is deep
                // — seen from below against the sky, or from above with the ground well under it — this bit of the sheet is
                // in the air (the mesh is as coarse as the columns; the drawn ground is not): it is not drawn. The margin is
                // wide, so water over a sloping bed, seen at any angle, is never touched.
                // Only thin water is judged (by the deeper of its mesh's and the map's depth): beside a steep bank a deep
                // pond's smooth depth map says "shallow" where the water is metres deep.
                if (!under)
                {
                    float own = max(depth, input.edge.x);
                    float gap = vertical - own * 3.0;
                    half thin = (half)(1.0 - smoothstep(0.03, 0.08, own));
                    edgeMask *= (half)lerp(1.0, 1.0 - smoothstep(0.25, 0.45, gap), (1.0h - falling) * open * thin);
                }

                // Falling water is a few centimetres thick, whatever lies behind it.
                float3 transmit = exp(-sigma * (under ? min(path, 12.0) : lerp(pathR, min(pathR, 0.04), falling)));
                half3 body = behind * transmit + scatterC.rgb * inLight * (1.0 - transmit);

                // Surface: environment reflection + sun glint.
                half rough = saturate(_Roughness + scatterC.a);
                half nv = saturate(dot(n, v));
                half fresnel = 0.02h + 0.98h * pow(1.0h - nv, 5.0h);
                half3 refl = GlossyEnvironmentReflection(reflect(-v, n), rough, 1.0h);
                half3 color = under ? body : lerp(body, refl, fresnel);

                if (!under)
                {
                    float3 h = normalize(sun.direction + v);
                    half nh = saturate(dot(n, h));
                    half a2 = rough * rough * rough * rough;
                    half d = nh * nh * (a2 - 1.0h) + 1.0h;
                    half ggx = a2 / (PI * d * d + 1e-4h);
                    half nl = saturate(dot(n, sun.direction));
                    color += sun.color * sunVis * ggx * fresnel * nl * 0.9h;
                }

                // Foam: a thin line where liquid meets ground, white water on streams and fast flow.
                // White water only where it moves fast or falls (still puddles have no foam rim); it breaks up with the
                // wave-normal detail, so there's no grid and it moves with the waves.
                // A little foam is flecks riding the wave crests, a lot of it closes into white: the wave detail is cut at a
                // threshold that drops as the foam grows (a veil of even grey over the stream reads as milk, not water).
                // The wave detail gives the patches (they ride the waves); fine bubbles break their rims up.
                half bubbles = (half)(WaterValueNoise(input.positionWS.xz * 13.0 + RillTime() * 0.25) * 0.6
                                      + WaterValueNoise(input.positionWS.xz * 31.0 - RillTime() * 0.4) * 0.4);
                half noise = saturate((tn.x * 2.5h + tn.y * 1.7h + 0.45h) * 0.65h + bubbles * 0.45h);
                half f = saturate(foamIn);
                half foam = saturate(f * 1.5h) * (half)smoothstep(1.0 - f * 1.15, 1.5 - f * 0.9, noise);
                foam *= (half)(1.0 - turbidity * 0.5);
                half3 foamLit = _FoamColor.rgb * inLight * 0.95h;
                color = lerp(color, foamLit * lerp(1.0h, 0.8h, falling), lerp(foam * 0.85h, foamIn, falling)); // falling water breaks into white

                // Soft edge: the shoreline fades into the ground over a few centimetres (where the ground rises through
                // the sheet the terrain cuts it along its own contour); an open edge on level ground is the noisy
                // coverage curve (EdgeMask).
                // Open puddles: the eased, smooth mask alone shapes the edge (the thickness over the ground steps by a millimetre
                // whenever the surface re-meshes, which made the edge shimmer); it only softens it a little.
                // Open water takes its thickness from the smooth depth map: the distance between the water's and the ground's
                // meshes has a kink along every edge of both, which showed in thin water as lines along the grid.
                half thick = (half)lerp(saturate(vertical / max(_ShoreFade, 1e-3)), saturate(depth / max(_ShoreFade, 1e-3)), fromMap);
                // falling water: glassy at the lip (the rock shows through), aerated and dense toward its foot
                half fallAlpha = (half)saturate(lerp(0.4, 0.82, input.data.z) + (strands - 0.5) * 0.5);
                half alpha = under ? 0.9h : edgeMask * lerp(lerp(thick, 0.7h + 0.3h * thick, open), fallAlpha, falling);
                alpha = max(alpha, foam * 0.85h * edgeMask * (1.0h - falling)); // white water is opaque, not glass
                alpha = max(alpha, lipFroth * 0.8h * edgeMask);
                // The shoreline: where the sheet runs into the ground it is cut by the ground's triangles — a polyline of
                // half-metre segments, and with opaque (muddy) water a hard one. Water thins to nothing there: the last
                // few centimetres of real thickness over the ground fade out (how many wanders with world noise, so the
                // fade itself has no straight run); beyond it the terrain shows the same water as wet, glossy ground.
                if (!under)
                {
                    float fadeOver = 0.03 + 0.06 * nz;
                    alpha *= (half)lerp(smoothstep(0.0, fadeOver, vertical), 1.0, falling);
                }
                color = MixFog(color, input.fogFactor);
                // Dev views (game show --waterdebug): what the shading is built from, unlit.
                if (_RillWaterDebug > 0.5)
                {
                    int view = (int)(_RillWaterDebug + 0.5);
                    half3 dbg = view == 1 ? half3(flow * 0.25 + 0.5, 0)                 // flow (m/s, ±2)
                        : view == 2 ? alpha.xxx                                        // alpha
                        : view == 3 ? foam.xxx                                         // foam
                        : view == 4 ? half3(n.xz * 0.5 + 0.5, n.y)                     // shading normal
                        : view == 5 ? half3(fromMap, edgeMask, thick)                  // shaded from the maps / edge mask / shore thickness
                        : view == 7 ? half3(geo.xz * 2.0 + 0.5, geo.y)                 // the surface's own normal (no waves), slope ±0.25
                        : view == 8 ? half3(alpha, saturate(vertical * 20.0), 0)       // shore: opacity, and real thickness over the ground (1 = 5 cm)
                        : half3(saturate(depth * 4.0), saturate(depth * 40.0), 0);     // 6: depth
                    return half4(dbg, 1);
                }

                return half4(color, alpha);
            }
            ENDHLSL
        }
    }

    FallBack "Hidden/Universal Render Pipeline/FallbackError"
}
