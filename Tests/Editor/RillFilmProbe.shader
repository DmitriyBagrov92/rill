// For LiquidRunsTests: how soaked RillGroundFilm finds a wall that keeps 2 cm under the water's height between two columns.
Shader "Hidden/Rill/Tests/FilmProbe"
{
    SubShader
    {
        Pass
        {
            ZTest Always ZWrite Off Cull Off
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma target 4.5
            // (What RillWater.hlsl takes from the render pipeline's library: the package's own tests run without one.)
            #define TEXTURE2D(name) Texture2D name
            #define SAMPLER(name) SamplerState name
            #define TEXTURE2D_PARAM(name, sampler) Texture2D name, SamplerState sampler
            #define TEXTURE2D_ARGS(name, sampler) name, sampler
            #define SAMPLE_TEXTURE2D(name, sampler, uv) name.Sample(sampler, uv)
            #define SAMPLE_TEXTURE2D_LOD(name, sampler, uv, lod) name.SampleLevel(sampler, uv, lod)
            #define LOAD_TEXTURE2D_LOD(name, at, lod) name.Load(int3(at, lod))
            float4 _Time;
            #include "Packages/dev.rill.water/Runtime/Shaders/RillWater.hlsl"
            float4 _From, _To; // xyz of the wall at its top and foot
            struct V { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
            V Vert(uint id : SV_VertexID)
            {
                V o;
                o.uv = float2((id << 1) & 2, id & 2);
                o.pos = float4(o.uv * 2.0 - 1.0, 0.5, 1.0);
                return o;
            }
            float4 Frag(V i) : SV_Target
            {
                half under;
                RillGroundFilm(lerp(_From.xyz, _To.xyz, i.uv.x), 1.0, under);
                return under;
            }
            ENDHLSL
        }
    }
}
