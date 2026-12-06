Shader "Custom/CrossSectionCap"
{
    Properties
    {
        _PlanePos ("Cut Plane World Position", Vector) = (0, -0.5, -1.5, 0)
        _PlaneNormal ("Cut Plane World Normal", Vector) = (0, 0, 1, 0)
        _HeartCenter ("Heart Center World Position", Vector) = (0, -0.5, 0, 0)
        _HeartRadius ("Approximate Heart Radius", Float) = 0.55
        [Toggle] _SliceEnabled ("Slice Enabled", Float) = 0
        _InteriorColor ("Myocardial Interior Color", Color) = (0.54, 0.07, 0.10, 1)
        _DeepMuscleColor ("Deep Septal Muscle Color", Color) = (0.30, 0.03, 0.05, 1)
        _CutEdgeColor ("Perimeter Rim Cyan Color", Color) = (0.133, 0.92, 1.0, 1)
    }
    SubShader
    {
        Tags
        {
            "RenderType" = "Opaque"
            "RenderPipeline" = "UniversalPipeline"
            "Queue" = "Geometry+10"
        }

        // Render ONLY where CrossSectionHeart's stencil mask indicates solid sliced interior (Stencil != 0).
        // Zero pixels are rendered outside the heart mesh volume or when Slice Mode is OFF.
        Pass
        {
            Name "UniversalForward"
            Tags { "LightMode" = "UniversalForward" }

            Cull Off
            ZWrite On
            ZTest LEqual

            Stencil
            {
                Ref 0
                Comp NotEqual
                Pass Zero
            }

            HLSLPROGRAM
            #pragma vertex vertCap
            #pragma fragment fragCap

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                float2 uv         : TEXCOORD0;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float3 normalWS   : TEXCOORD1;
            };

            CBUFFER_START(UnityPerMaterial)
                float4 _PlanePos;
                float4 _PlaneNormal;
                float4 _HeartCenter;
                float  _HeartRadius;
                float  _SliceEnabled;
                float4 _InteriorColor;
                float4 _DeepMuscleColor;
                float4 _CutEdgeColor;
            CBUFFER_END

            Varyings vertCap(Attributes input)
            {
                Varyings output;
                VertexPositionInputs posInputs = GetVertexPositionInputs(input.positionOS.xyz);
                VertexNormalInputs normInputs = GetVertexNormalInputs(input.normalOS);
                output.positionCS = posInputs.positionCS;
                output.positionWS = posInputs.positionWS;
                output.normalWS = normInputs.normalWS;
                return output;
            }

            half4 fragCap(Varyings input, bool isFrontFace : SV_IsFrontFace) : SV_Target
            {
                if (_SliceEnabled < 0.5)
                {
                    discard;
                }

                // Orient normal toward active camera view
                float3 capNormal = normalize(_PlaneNormal.xyz);
                if (dot(capNormal, capNormal) < 1e-5)
                {
                    capNormal = normalize(input.normalWS);
                }
                float3 viewDir = normalize(GetWorldSpaceViewDir(input.positionWS));
                if (dot(capNormal, viewDir) < 0.0)
                {
                    capNormal = -capNormal;
                }

                // Anatomical radial depth gradient from Heart Center toward periphery
                float radialDist = length(input.positionWS - _HeartCenter.xyz);
                float radial01 = saturate(radialDist / max(0.15, _HeartRadius));

                // Subtle organic myocardial fiber micro-texture across the cut face
                float3 p = input.positionWS * 28.0;
                float fiber = 0.5 + 0.5 * sin(p.x * 1.4 + sin(p.y * 0.9 + p.z * 1.1));
                half3 baseTissue = lerp(_DeepMuscleColor.rgb, _InteriorColor.rgb, saturate(0.25 + 0.55 * (1.0 - radial01) + 0.20 * fiber));

                // URP directional shading + warm myocardial subsurface fill (prevents black cavities) + grazing rim
                Light mainLight = GetMainLight();
                half NdotL = saturate(dot(capNormal, mainLight.direction) * 0.45 + 0.55);
                half fresnel = pow(1.0 - saturate(dot(capNormal, viewDir)), 2.8);

                half3 subsurfaceAmbient = half3(0.28, 0.045, 0.055);
                half3 litCap = baseTissue * (mainLight.color * NdotL + subsurfaceAmbient) + baseTissue * 0.22;
                half rimGlow = saturate(pow(radial01, 4.0) * 0.45 + fresnel * 0.35);
                half3 finalColor = lerp(litCap, _CutEdgeColor.rgb, rimGlow * 0.42);

                return half4(finalColor, 1.0);
            }
            ENDHLSL
        }
    }
    FallBack Off
}
