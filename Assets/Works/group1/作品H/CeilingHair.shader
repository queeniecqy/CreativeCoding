// 作品H：天花板絨毛（殼層 shell 技術）
// 網格是十幾層疊在一起的薄片，每層只畫出絨毛在那個高度的截面，疊起來就有毛茸茸的厚度。
// 哪裡有絨毛、長到多少、消蝕多少，由 CeilingHairGrowth.cs 每幀寫進 _FieldTex（R = 生長、G = 消蝕）。
// 沒有絨毛的地方完全不畫，所以在 MR 裡會直接看到真實的天花板。
// 靠近其他作品的地方，顏色由 _TintTex 漸變到那件作品的平均色。
Shader "Exhibition/CeilingHair"
{
    Properties
    {
        [Header(Color)]
        _RootColor  ("毛根顏色 Root",  Color) = (0.10, 0.08, 0.07, 1)
        _TipColor   ("毛尖顏色 Tip",   Color) = (0.62, 0.55, 0.48, 1)
        _DecayColor ("消蝕顏色 Decay", Color) = (0.86, 0.84, 0.80, 1)
        _TintAmount ("吸收附近作品顏色的強度", Range(0, 1)) = 0.85

        [Header(Fur)]
        _FurLength  ("絨毛長度 (m)", Range(0.003, 0.08)) = 0.025
        _Density    ("密度 (每公尺幾根)", Range(30, 400)) = 160
        _Thickness  ("粗細", Range(0.2, 1.5)) = 0.85
        _SwayAmount ("飄動幅度 (m)", Range(0, 0.02)) = 0.003
        _SwaySpeed  ("飄動速度", Range(0, 3)) = 0.6
    }

    SubShader
    {
        Tags { "RenderType" = "Opaque" "RenderPipeline" = "UniversalPipeline" "Queue" = "AlphaTest" }

        Pass
        {
            Name "CeilingFur"
            Tags { "LightMode" = "UniversalForward" }
            Cull Off
            ZWrite On

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #pragma target 3.5

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            CBUFFER_START(UnityPerMaterial)
                half4 _RootColor;
                half4 _TipColor;
                half4 _DecayColor;
                half  _TintAmount;
                float _FurLength;
                float _Density;
                float _Thickness;
                float _SwayAmount;
                float _SwaySpeed;
            CBUFFER_END

            TEXTURE2D(_FieldTex);
            SAMPLER(sampler_FieldTex);
            TEXTURE2D(_TintTex);            // rgb = 附近作品的顏色、a = 影響程度（CeilingHairGrowth.cs 寫入）
            SAMPLER(sampler_TintTex);

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;     // 絨毛長出去的方向（天花板朝下的那一面）
                float2 uv0        : TEXCOORD0;  // 0~1，對應 _FieldTex
                float4 uv1        : TEXCOORD1;  // xy = 平面座標（公尺）、z = 第幾層（0 = 貼著天花板、1 = 毛尖）
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv         : TEXCOORD0;
                float3 data       : TEXCOORD1; // xy = 公尺座標、z = 層
                UNITY_VERTEX_OUTPUT_STEREO
            };

            float Hash21(float2 p)
            {
                p = frac(p * float2(123.34, 456.21));
                p += dot(p, p + 45.32);
                return frac(p.x * p.y);
            }

            Varyings vert(Attributes v)
            {
                Varyings o = (Varyings)0;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);

                float layer = v.uv1.z;
                float3 posWS = TransformObjectToWorld(v.positionOS.xyz);
                float3 nWS = normalize(TransformObjectToWorldDir(v.normalOS));
                posWS += nWS * layer * _FurLength;

                o.positionCS = TransformWorldToHClip(posWS);
                o.uv = v.uv0;
                o.data = float3(v.uv1.xy, layer);
                return o;
            }

            half4 frag(Varyings i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);

                half2 field = SAMPLE_TEXTURE2D(_FieldTex, sampler_FieldTex, i.uv).rg;
                half life = field.r;
                half decay = field.g;
                clip(life - 0.02h);

                float layer = i.data.z;

                // 越往毛尖彎得越多，看起來像在空氣中微微飄動
                float2 m = i.data.xy;
                float sway = _Time.y * _SwaySpeed;
                m += float2(sin(sway + m.x * 0.8), cos(sway * 0.7 + m.y * 0.8)) * _SwayAmount * layer * layer;

                float2 g = m * _Density;
                float2 cell = floor(g);
                float h1 = Hash21(cell);
                float h2 = frac(h1 * 13.7 + 0.31);

                if (layer < 0.001)
                {
                    // 最底層：連續的底絨，邊緣參差
                    clip(life - (0.12 + h1 * 0.25));
                }
                else
                {
                    // 每根絨毛的高度：隨生長變高、消蝕時變短
                    half strandH = lerp(0.45h, 1.0h, h1) * saturate((life - h2 * 0.3h) / 0.7h) * (1.0h - decay * 0.5h);
                    clip(strandH - layer);

                    // 截面越往上越細
                    float2 jitter = (float2(h1, h2) - 0.5) * 0.35;
                    float r = 0.5 * _Thickness * (1.0 - layer / max(strandH, 1e-3)) * (1.0 - decay * 0.4);
                    clip(r - length(frac(g) - 0.5 + jitter));
                }

                half3 col = lerp(_RootColor.rgb, _TipColor.rgb, saturate(layer * 1.2h));
                col *= lerp(0.8h, 1.1h, h2);

                // 靠近其他作品的地方，染上那件作品的顏色（保留毛根暗、毛尖亮的層次）
                half4 tint = SAMPLE_TEXTURE2D(_TintTex, sampler_TintTex, i.uv);
                half3 tinted = tint.rgb * lerp(0.35h, 1.1h, saturate(layer * 1.2h)) * lerp(0.85h, 1.1h, h2);
                col = lerp(col, tinted, tint.a * _TintAmount);
                col = lerp(col, _DecayColor.rgb, decay * 0.85h);
                col *= lerp(0.6h, 1.0h, saturate(layer * 2.0h + 0.15h)); // 深處較暗，增加厚度感
                return half4(col, 1);
            }
            ENDHLSL
        }
    }
}
