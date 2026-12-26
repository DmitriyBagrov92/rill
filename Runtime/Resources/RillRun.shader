// Rill — water running down steep ground (LiquidRuns). The ground's own mesh drawn once more, lifted by the water's thickness,
// so there is never air under it. How much water runs over a point, how fast, and which place on the lip it came from are read from
// bricks of space round the lanes; its threads keep the place on the lip they left by, all the way down and round every bend.
//  - Whether there is water at a point is the steady flow's word alone; lumps running down only swell a thread, the less the
//    thinner it is. (A trickle that showed only while a lump ran through it blinked.)
//  - Nothing here changes at a point faster than ~6 times a second: quicker is a strobe at 30 frames a second, not a flow.
Shader "Rill/Run"
{
    Properties
    {
        // How much of the ground's light comes through the film: less than 1 where the ground round it is drawn wet too (RillGroundFilm).
        _RillRunBed ("Ground Through The Film", Range(0.5, 1)) = 1
    }

    HLSLINCLUDE
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareOpaqueTexture.hlsl"
            #include "Packages/dev.rill.water/Runtime/Shaders/RillWater.hlsl"

            TEXTURE3D(_RillRunLip);   // (from here to its lip: x, z; metres come down; 1) × amount
            TEXTURE3D(_RillRunLook);  // (speed, 1 = runs along x, share of rainwater) × amount; distance to the ground
            TEXTURE2D(_RillRunTable); // per 0.7 m square of the ground plan: lowest brick, how many, the first one's slot
            TEXTURE2D(_RillRunGrain); SAMPLER(sampler_RillRunGrain);
            float4 _RillRunTable_TexelSize;
            float4 _RillRunAtlas; // bricks across, up, deep
            float4 _RillRunOrigin; // world position of the grid's zero
            float _RillRunLiquid;  // index of water's optics
            float _RillRainLiquid;
            CBUFFER_START(UnityPerMaterial)
                float _RillRunBed;
            CBUFFER_END
            float4 _RillLiquidAbsorb[8];
            float4 _RillLiquidScatter[8];

            static const float Step = 0.1, Span = 7.0, Side = 8.0, Amount = 64.0; // (RunShape, LiquidTuning.RunAmount)
            static const float Froth = 0.52; // how far air whitens a thread at most: low down it is still the water of the lip, not paint
            static const float Fall = 2.5; // how fast the pattern comes down (m/s of height)

            // Where a point is in the atlas; false: no water is known there.
            bool Brick(float3 p, out float3 uvw)
            {
                uvw = 0;
                float3 key = floor(p / (Span * Step));
                if (key.x < 0 || key.z < 0 || key.x >= _RillRunTable_TexelSize.z || key.z >= _RillRunTable_TexelSize.w * 0.5) return false;
                float4 t = LOAD_TEXTURE2D_LOD(_RillRunTable, int2(key.xz), 0);
                float up = key.y - t.x;
                if (up < 0 || up >= t.y) return false;
                float slot = t.z + up + 0.5;
                float3 at = float3(fmod(floor(slot), _RillRunAtlas.x), fmod(floor(slot / _RillRunAtlas.x), _RillRunAtlas.y), floor(slot / (_RillRunAtlas.x * _RillRunAtlas.y)));
                uvw = (at * Side + p / Step - key * Span + 0.5) / (_RillRunAtlas.xyz * Side);
                return true;
            }

            // Whether any water may be within a triangle's length of a vertex (the table's second half: the same, spread).
            bool Near(float3 p)
            {
                float3 key = floor(p / (Span * Step));
                float rows = _RillRunTable_TexelSize.w * 0.5;
                if (key.x < 0 || key.z < 0 || key.x >= _RillRunTable_TexelSize.z || key.z >= rows) return false;
                float2 t = LOAD_TEXTURE2D_LOD(_RillRunTable, int2(key.x, key.z + rows), 0).xy;
                return key.y >= t.x && key.y < t.x + t.y;
            }

            float4 Lip(float3 p)
            {
                float3 uvw;
                if (!Brick(p, uvw)) return 0;
                return SAMPLE_TEXTURE3D_LOD(_RillRunLip, sampler_LinearClamp, uvw, 0) / Amount;
            }

            // The same between its eight neighbours, mixed at full precision, for places a hair's breadth apart. (A texture unit
            // mixes in steps of 1/256: the water's slope, taken over a centimetre, came out in level ripples across the film.)
            struct Cube { float4 c[8]; float3 at; };

            Cube LipCube(float3 uvw)
            {
                Cube o;
                float3 t = uvw * _RillRunAtlas.xyz * Side - 0.5, i = floor(t);
                o.at = t - i;
                [unroll] for (int k = 0; k < 8; k++) o.c[k] = LOAD_TEXTURE3D_LOD(_RillRunLip, (int3)i + int3(k & 1, (k >> 1) & 1, k >> 2), 0) / Amount;
                return o;
            }

            float4 In(Cube o, float3 aside)
            {
                float3 t = o.at + aside / Step;
                float4 r = lerp(lerp(lerp(o.c[0], o.c[1], t.x), lerp(o.c[2], o.c[3], t.x), t.y), lerp(lerp(o.c[4], o.c[5], t.x), lerp(o.c[6], o.c[7], t.x), t.y), t.z);
                return float4(r.xyz, max(r.w, 0.0));
            }

            float4 Look(float3 p)
            {
                float3 uvw;
                if (!Brick(p, uvw)) return float4(0, 0, 0, 0.16); // (level ground, neither hollow nor hump)
                float4 l = SAMPLE_TEXTURE3D_LOD(_RillRunLook, sampler_LinearClamp, uvw, 0);
                return float4(l.xyz / Amount, l.w);
            }

            float Noise(float2 p)
            {
                float2 i = floor(p), f = p - i;
                return SAMPLE_TEXTURE2D_LOD(_RillRunGrain, sampler_RillRunGrain, (i + f * f * (3.0 - 2.0 * f) + 0.5) / 256.0, 0).r;
            }

            // The same with a detail given up (0.5) where it would be finer than two pixels: `wide` = metres of lip a pixel spans.
            // (Where the flow spreads, a hand of wall holds metres of lip: its threads beat against the pixels in level combs.)
            float Fine(float2 p, float often, float wide)
            {
                float keep = saturate(2.0 - wide * often * 3.0);
                return keep > 0.0 ? lerp(0.5, Noise(p), keep) : 0.5;
            }

            // `Fine` here and at two places a hair's breadth aside (`move`: how far off they are in the noise's own cells), by its
            // slope: all three from the one cell's four corners.
            float3 Fine3(float2 p, float often, float wide, float4 move)
            {
                float keep = saturate(2.0 - wide * often * 3.0);
                if (keep <= 0.0) return 0.5;
                float2 i = floor(p), f = p - i, u = f * f * (3.0 - 2.0 * f), du = 6.0 * f * (1.0 - f);
                #if SHADER_TARGET >= 45
                float4 c = GATHER_RED_TEXTURE2D(_RillRunGrain, sampler_RillRunGrain, (i + 1.0) / 256.0); // (0,1) (1,1) (1,0) (0,0)
                #else
                int2 a = (int2)i & 255, b = (a + 1) & 255;
                float4 c = float4(LOAD_TEXTURE2D_LOD(_RillRunGrain, int2(a.x, b.y), 0).r, LOAD_TEXTURE2D_LOD(_RillRunGrain, b, 0).r,
                    LOAD_TEXTURE2D_LOD(_RillRunGrain, int2(b.x, a.y), 0).r, LOAD_TEXTURE2D_LOD(_RillRunGrain, a, 0).r);
                #endif
                float low = lerp(c.w, c.z, u.x), high = lerp(c.x, c.y, u.x);
                float2 slope = float2(lerp(c.z - c.w, c.y - c.x, u.y), high - low) * du;
                move = clamp(move, -0.5, 0.5);
                float here = lerp(low, high, u.y);
                return lerp(0.5, saturate(float3(here, here + dot(slope, move.xy), here + dot(slope, move.zw))), keep);
            }

            // The moment the water now at this height would have been at height 0: carried down, never sheared.
            float Born(float y) { return RillTime() + y / Fall; }

            // Threads of water in the stream's own frame: metres along the lip, and the moment. (Each of these: here, and at the
            // two places aside; `aside` = how far off they are along the lip, `up` = in height.)
            float3 Threads(float across, float born, float held, float wide, float2 aside, float2 up)
            {
                float4 move = float4(aside.x, up.x / Fall, aside.y, up.y / Fall);
                float3 a = Fine3(float2(across * 7.0, born * 1.6), 7.0, wide, move * float4(7.0, 1.6, 7.0, 1.6));
                float3 b = Fine3(float2(across * 16.0 + 9.0, born * 3.0), 16.0, wide, move * float4(16.0, 3.0, 16.0, 3.0));
                float3 c = held > 0.01 ? lerp(0.5, Fine3(float2(across * 38.0 + 5.0, born * 5.0), 38.0, wide, move * float4(38.0, 5.0, 38.0, 5.0)), held) : 0.5;
                return a * 0.5 + b * 0.32 + c * 0.18;
            }

            // How far the threads wander aside here: x those that keep their place, y the water running along them.
            float2 WanderOf(float lip, float y)
            {
                float own = (Noise(float2(lip * 3.0, y * 1.3)) - 0.5) * 0.16 + (Noise(float2(lip * 9.0 + 4.0, y * 3.5)) - 0.5) * 0.05;
                float at = lip + own, born = Born(y);
                return float2(own, own + (Noise(float2(at * 1.6 + 3.0, born * 0.9)) - 0.5) * 0.22 + (Noise(float2(at * 6.0, born * 2.6 + 40.0)) - 0.5) * 0.06);
            }

            // How soon the thread that left the lip here breaks into white.
            float Soon(float lip, float wide)
            {
                float soon = Fine(float2(lip * 7.0 + 60.0, 1.7), 7.0, wide) * 0.6 + Fine(float2(lip * 19.0 + 31.0, 8.3), 19.0, wide) * 0.4;
                return saturate((soon - 0.5) * 1.7 + 0.5);
            }

            // still: threads that keep their place on the wall, run: water running along them.
            struct Pair { float3 still, run; };

            Pair StrandsOf(float lip, float2 wander, float y, float held, float wide, float2 aside, float2 up)
            {
                Pair o;
                float at = lip + wander.x;
                float4 move = float4(aside.x, up.x, aside.y, up.y);
                o.still = Fine3(float2(at * 10.0 + 21.0, y * 0.7), 10.0, wide, move * float4(10.0, 0.7, 10.0, 0.7)) * 0.6
                    + Fine3(float2(at * 27.0 + 5.0, y * 1.1), 27.0, wide, move * float4(27.0, 1.1, 27.0, 1.1)) * 0.4;
                o.run = Threads(lip + wander.y, Born(y), held, wide, aside, up);
                return o;
            }

            // Water running along x has its threads side by side along z, and the other way; where two such runs meet, both.
            Pair Strands(float2 lip, float4 wander, float alongX, float y, float held, float wide, float2 lipX, float2 lipY, float2 up)
            {
                Pair a = (Pair)0, b = (Pair)0;
                if (alongX < 0.97) a = StrandsOf(lip.x, wander.xy, y, held, wide, float2(lipX.x, lipY.x) - lip.x, up);
                if (alongX > 0.03) b = StrandsOf(lip.y, wander.zw, y, held, wide, float2(lipX.y, lipY.y) - lip.y, up);
                float to = alongX >= 0.97 ? 1.0 : alongX <= 0.03 ? 0.0 : alongX;
                a.still = lerp(a.still, b.still, to);
                a.run = lerp(a.run, b.run, to);
                return a;
            }

            float Level(float w, float hollowAt)
            {
                float hollow = clamp((0.16 - hollowAt) * 11.0, -0.7, 0.9);
                return pow(saturate(w * 40.0), 0.26) * (1.0 + 0.7 * hollow); // (a thin film still shows)
            }

            float Lumps(float level, float strong) { return lerp(0.06, 0.5, smoothstep(0.45, 1.1, level) * lerp(0.35, 1.0, strong)); }

            // How thick the water is (m): threads gathered in the hollows, lumps of water running down them.
            float3 Height(Pair st, float level, float3 w, float m)
            {
                float3 body = saturate((lerp(st.still, st.run, m) - 0.62 + level * 0.54) * 2.6);
                return body * body * (3.0 - 2.0 * body) * (0.008 + 0.05 * level * (0.75 + (st.run - 0.5) * 1.6 * m)) * smoothstep(0.0, 0.02, w * 32.0);
            }

            struct Attributes { float4 positionOS : POSITION; float3 normalOS : NORMAL; };
            struct Varyings { float4 positionCS : SV_POSITION; float3 positionWS : TEXCOORD0; float3 normalWS : TEXCOORD1; half fog : TEXCOORD2; nointerpolation half3 sky : TEXCOORD3; };

            Varyings Vert(Attributes i)
            {
                Varyings o = (Varyings)0;
                o.positionWS = TransformObjectToWorld(i.positionOS.xyz);
                if (!Near(o.positionWS - _RillRunOrigin.xyz))
                {
                    o.positionCS = asfloat(0x7fc00000).xxxx; // no water within a triangle's reach: it is not drawn at all
                    return o;
                }

                o.normalWS = TransformObjectToWorldNormal(i.normalOS);
                float3 p = o.positionWS - _RillRunOrigin.xyz;
                float w = Lip(p + o.normalWS * 0.05).w;
                float lift = w > 0.0 ? Level(w, Look(p + o.normalWS * 0.16).w) : 0.0;
                o.positionWS += o.normalWS * (0.004 + 0.022 * lift);
                o.positionCS = TransformWorldToHClip(o.positionWS);
                o.sky = SampleSH(half3(0, 1, 0));
                o.fog = ComputeFogFactor(o.positionCS.z);
                return o;
            }

            half4 Frag(Varyings i) : SV_Target
            {
                float3 n = normalize(i.normalWS), g = i.positionWS - _RillRunOrigin.xyz;
                float3 q = g + n * 0.04;
                float3 uvw;
                if (!Brick(q, uvw)) discard;
                float4 f = SAMPLE_TEXTURE3D_LOD(_RillRunLip, sampler_LinearClamp, uvw, 0) / Amount;
                if (f.w < 0.0001) discard;
                float rough = 1.0 / f.w; // (what Look gives is mixed in the same steps: it is divided by this one)
                Cube cube = LipCube(uvw);
                f = In(cube, 0.0);
                if (f.w < 0.0001) discard;
                float3 look = SAMPLE_TEXTURE3D_LOD(_RillRunLook, sampler_LinearClamp, uvw, 0).xyz / Amount;
                float inv = 1.0 / f.w, speed = look.x * rough, alongX = saturate(look.y * rough), mud = saturate(look.z * rough);
                float2 lip = q.xz + f.xy * inv;
                float3 toEye = GetCameraPositionWS() - i.positionWS;
                float dist = length(toEye);
                float held = saturate(1.3 - dist * 0.16);
                float strong = smoothstep(0.002, 0.02, f.w);
                float level = Level(f.w, Look(g + n * 0.16).w);
                float m = Lumps(level, strong);
                float4 wander = 0;
                if (alongX < 0.97) wander.xy = WanderOf(lip.x, g.y);
                if (alongX > 0.03) wander.zw = WanderOf(lip.y, g.y);
                float3 tx = normalize(cross(n, abs(n.y) < 0.9 ? float3(0, 1, 0) : float3(1, 0, 0))), ty = cross(n, tx);
                float e = max(0.012, 0.0016 * dist);
                float4 fx = In(cube, tx * e), fy = In(cube, ty * e);
                float2 lipX = q.xz + tx.xz * e + fx.xy / max(fx.w, 1e-6), lipY = q.xz + ty.xz * e + fy.xy / max(fy.w, 1e-6);
                float2 spread = max(abs(lipX - lip), abs(lipY - lip));
                float wide = (alongX > 0.97 ? spread.y : alongX < 0.03 ? spread.x : max(spread.x, spread.y)) / e * dist * 2.0 / (abs(UNITY_MATRIX_P._m11) * _ScreenParams.y);
                Pair st = Strands(lip, wander, alongX, g.y, held, wide, lipX, lipY, float2(tx.y, ty.y) * e);
                float3 hs = Height(st, level, float3(f.w, fx.w, fy.w), m);
                float h = hs.x;
                if (h < 0.0015) discard;

                float3 wn = normalize(n - (tx * (hs.y - h) + ty * (hs.z - h)) / e * 0.9);

                float across = alongX > 0.5 ? lip.y : lip.x, born = Born(g.y);
                // Ripples break the sun's glint up (or it lines up along the bend of the lip); the thinner the water, the fainter.
                float thin = saturate(0.25 + m * 1.5) * lerp(0.3, 1.0, strong);
                if (held > 0.01)
                {
                    float2 rip = float2(across * 70.0, born * 4.5);
                    wn = normalize(wn + (tx * (Fine(rip, 70.0, wide) - 0.5) + ty * (Fine(rip * 1.3 + 37.0, 91.0, wide) - 0.5)) * 0.7 * held * thin);
                }

                // Air gets into each thread at its own place: a thick one stays glassy for long, a thin one breaks at once.
                float white = 0.0, come = (f.z * inv - 0.15) * 2.5, air = min(speed - 0.6, come);
                if (air > 0.0)
                {
                    float late = Fine(float2(across * 13.0 + 80.0, 4.1), 13.0, wide);
                    air = min(speed - (0.6 + 2.9 * Soon(across + (alongX > 0.5 ? wander.z : wander.x), wide)), come - 3.75 * late * late);
                }

                if (air > 0.0)
                {
                    float fizz = Fine(float2(across * 42.0, born * 4.0), 42.0, wide) * 0.5 + (held > 0.01 ? lerp(0.5, Fine(float2(across * 120.0 + 7.0, born * 6.0), 120.0, wide), held) : 0.5) * 0.5;
                    white = smoothstep(0.0, 1.6, air) * saturate(h * 60.0 - 0.3) * Froth
                        * lerp(0.62, smoothstep(0.3, 0.72, fizz * 0.75 + (st.run.x - 0.5) * 0.7 + saturate(air * 0.25) * 0.22), saturate(0.3 + m * 1.4));
                }

                // What is behind it, seen through it; the sky on it; the sun.
                float2 uv = i.positionCS.xy / _ScaledScreenParams.xy;
                // (Bent by as much as the film is thick: more, and the ground's bumps are drawn out sideways into level stripes.)
                half3 behind = SampleSceneColor(uv + TransformWorldToViewDir(wn - n).xy * min(h * 0.25 / max(dist, 0.4), 0.006));
                float3 v = toEye / max(dist, 1e-4);
                if (dot(wn, v) < 0.02) wn = normalize(wn + v * (0.02 - dot(wn, v)));
                float4 absorb = lerp(_RillLiquidAbsorb[(int)_RillRunLiquid], _RillLiquidAbsorb[(int)_RillRainLiquid], mud);
                float4 scatter = lerp(_RillLiquidScatter[(int)_RillRunLiquid], _RillLiquidScatter[(int)_RillRainLiquid], mud);
                // (Ground that turns from the sun is in its own shade: the shadow map only combs it with fine level lines.)
                Light sun = GetMainLight();
                half3 sunLit = sun.color * smoothstep(0.02, 0.2, dot(n, sun.direction));
                if (dot(n, sun.direction) > 0.02) sunLit *= MainLightRealtimeShadow(TransformWorldToShadowCoord(i.positionWS + n * 0.03));
                half3 light = i.sky + sunLit * saturate(sun.direction.y) * 0.6;
                float3 through = exp(-(absorb.rgb + absorb.a * 6.0) * h * 4.0);
                half3 color = behind * through * _RillRunBed + scatter.rgb * light * (1.0 - through);
                half fresnel = (0.02 + 0.98 * pow(1.0 - saturate(dot(wn, v)), 5.0)) * smoothstep(0.001, 0.006, h); // (its hair-thin rim is no mirror)
                color = lerp(color, GlossyEnvironmentReflection(reflect(-v, wn), 0.12, 1.0), fresnel);
                half facing = dot(wn, sun.direction);
                color += sunLit * pow(saturate(dot(wn, normalize(sun.direction + v))), 220.0) * 0.7 * thin * saturate(facing * 4.0);
                half3 foam = (white > 0.0 ? SampleSH(wn) : i.sky) * 0.75 + sunLit * (0.25 + 0.75 * saturate(facing)) * 0.9;
                #if defined(_ADDITIONAL_LIGHTS)
                {
                    InputData inputData = (InputData)0;
                    inputData.positionWS = i.positionWS;
                    inputData.normalizedScreenSpaceUV = uv;
                    uint pixelLightCount = GetAdditionalLightsCount();
                    LIGHT_LOOP_BEGIN(pixelLightCount)
                        Light l = GetAdditionalLight(lightIndex, i.positionWS);
                        half3 lit = l.color * l.distanceAttenuation;
                        foam += 0.8 * lit * (0.3 + 0.7 * saturate(dot(wn, l.direction)));
                        color += lit * pow(saturate(dot(wn, normalize(l.direction + v))), 160.0) * 1.5 * thin;
                    LIGHT_LOOP_END
                }
                #endif
                half3 foamTint = lerp(half3(0.68, 0.79, 0.84), saturate(scatter.rgb * 2.0 + 0.35), mud * 0.5);
                color = lerp(color, foam * foamTint, saturate(white));
                return half4(MixFog(color, i.fog), smoothstep(0.0015, 0.008, h));
            }
    ENDHLSL

    SubShader
    {
        Tags { "RenderType" = "Transparent" "Queue" = "Transparent-5" "RenderPipeline" = "UniversalPipeline" }

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }
            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite On

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_fog
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH
            #pragma multi_compile_fragment _ _ADDITIONAL_LIGHTS
            #pragma multi_compile _ _CLUSTER_LIGHT_LOOP

            ENDHLSL
        }
    }

    SubShader
    {
        Tags { "RenderType" = "Transparent" "Queue" = "Transparent-5" "RenderPipeline" = "UniversalPipeline" }

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }
            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite On

            HLSLPROGRAM
            #pragma target 3.5
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_fog
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH
            #pragma multi_compile_fragment _ _ADDITIONAL_LIGHTS
            #pragma multi_compile _ _CLUSTER_LIGHT_LOOP

            ENDHLSL
        }
    }

    FallBack "Hidden/Universal Render Pipeline/FallbackError"
}
