Shader "Custom/CrossSectionHeart"
{
    Properties
    {
        _BaseMap ("Texture", 2D) = "white" {}
        _BaseColor ("Color", Color) = (1, 1, 1, 1)
        _PlanePos ("Cut Plane World Position", Vector) = (0, -0.5, -1.5, 0)
        _PlaneNormal ("Cut Plane World Normal", Vector) = (0, 0, 1, 0)
        _SlicePlane ("Slice Plane (XYZ: Normal, W: Distance)", Vector) = (0, 0, 1, -1.5)
        [Toggle] _SliceEnabled ("Slice Enabled", Float) = 0
        [Toggle] _FlipClipSide ("Flip Clip Side", Float) = 0
        _SliceDepthOffset ("Slice Depth Offset", Float) = 0
        _InteriorColor ("Interior Muscle Color", Color) = (0.48, 0.05, 0.08, 1)
        _CutEdgeColor ("Cut Edge Glow Color", Color) = (0.133, 0.90, 1.0, 1)
        _EdgeWidth ("Cut Edge Width", Float) = 0.008
        _CutEdgeWidth ("Cut Edge Width (Legacy)", Float) = 0.008
    }
    SubShader
    {
        Tags
        {
            "RenderType" = "Opaque"
            "RenderPipeline" = "UniversalPipeline"
            "Queue" = "Geometry"
        }
        LOD 200

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

        TEXTURE2D(_BaseMap);
        SAMPLER(sampler_BaseMap);

        CBUFFER_START(UnityPerMaterial)
            float4 _BaseMap_ST;
            float4 _BaseColor;
            float4 _PlanePos;
            float4 _PlaneNormal;
            float4 _SlicePlane;
            float  _SliceEnabled;
            float  _FlipClipSide;
            float  _SliceDepthOffset;
            float4 _InteriorColor;
            float4 _CutEdgeColor;
            float  _EdgeWidth;
            float  _CutEdgeWidth;
        CBUFFER_END

        float EvaluateSliceSignedDistance(float3 worldPos)
        {
            float normalSq = dot(_PlaneNormal.xyz, _PlaneNormal.xyz);
            float rawDist;
            if (normalSq > 1e-5)
            {
                float3 unitNormal = normalize(_PlaneNormal.xyz);
                rawDist = dot(worldPos - _PlanePos.xyz, unitNormal) - _SliceDepthOffset;
            }
            else
            {
                float legacySq = dot(_SlicePlane.xyz, _SlicePlane.xyz);
                float3 legacyNormal = legacySq > 1e-5 ? normalize(_SlicePlane.xyz) : float3(0.0, 0.0, 1.0);
                rawDist = dot(worldPos, legacyNormal) - (_SlicePlane.w + _SliceDepthOffset);
            }

            float clipSign = (_FlipClipSide > 0.5) ? -1.0 : 1.0;
            return rawDist * clipSign;
        }
        ENDHLSL

        // Pass 1: Stencil Mask Pass (URP SRPDefaultUnlit runs prior to UniversalForward)
        // Counts clipped backfaces (+1) vs frontfaces (-1) independently of depth ordering
        // so CrossSectionCap.shader fills ONLY solid interior cross-sections where Stencil != 0.
        Pass
        {
            Name "CrossSectionStencilMask"
            Tags { "LightMode" = "SRPDefaultUnlit" }

            Cull Off
            ZWrite Off
            ZTest LEqual
            ColorMask 0

            Stencil
            {
                Ref 1
                Comp Always
                PassFront DecrWrap
                PassBack IncrWrap
            }

            HLSLPROGRAM
            #pragma vertex vertStencil
            #pragma fragment fragStencil

            struct StencilAttributes
            {
                float4 positionOS : POSITION;
            };

            struct StencilVaryings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
            };

            StencilVaryings vertStencil(StencilAttributes input)
            {
                StencilVaryings output;
                VertexPositionInputs posInputs = GetVertexPositionInputs(input.positionOS.xyz);
                output.positionCS = posInputs.positionCS;
                output.positionWS = posInputs.positionWS;
                return output;
            }

            half4 fragStencil(StencilVaryings input) : SV_Target
            {
                if (_SliceEnabled < 0.5)
                {
                    discard;
                }

                float planeDist = EvaluateSliceSignedDistance(input.positionWS);
                clip(planeDist);
                return half4(0, 0, 0, 0);
            }
            ENDHLSL
        }

        // Pass 2: Main Lit Tissue & Interior Wall Shading Pass
        Pass
        {
            Name "UniversalForward"
            Tags { "LightMode" = "UniversalForward" }

            Cull Off
            ZWrite On
            ZTest LEqual

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE
            #pragma multi_compile _ _ADDITIONAL_LIGHTS
            #pragma multi_compile_fragment _ _SHADOWS_SOFT

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                float2 uv         : TEXCOORD0;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD1;
                float3 normalWS   : TEXCOORD2;
                float2 uv         : TEXCOORD0;
            };

            Varyings vert(Attributes input)
            {
                Varyings output;
                VertexPositionInputs posInputs = GetVertexPositionInputs(input.positionOS.xyz);
                VertexNormalInputs normInputs = GetVertexNormalInputs(input.normalOS);

                output.positionCS = posInputs.positionCS;
                output.positionWS = posInputs.positionWS;
                output.normalWS = normInputs.normalWS;
                output.uv = TRANSFORM_TEX(input.uv, _BaseMap);
                return output;
            }

            half4 frag(Varyings input, bool isFrontFace : SV_IsFrontFace) : SV_Target
            {
                float planeDist = 100.0;
                if (_SliceEnabled > 0.5)
                {
                    planeDist = EvaluateSliceSignedDistance(input.positionWS);
                    clip(planeDist);
                }

                Light mainLight = GetMainLight();
                float3 worldNormal = normalize(input.normalWS);
                float3 viewDir = normalize(GetWorldSpaceViewDir(input.positionWS));
                float activeEdgeWidth = max(0.0005, max(_EdgeWidth, _CutEdgeWidth));
                float cutRimFactor = (_SliceEnabled > 0.5) ? (1.0 - smoothstep(0.0, activeEdgeWidth, planeDist)) : 0.0;

                // Cleanly shaded interior backface walls
                if (!isFrontFace)
                {
                    float3 innerNormal = -worldNormal;
                    half innerNdotL = saturate(dot(innerNormal, mainLight.direction) * 0.5 + 0.5);
                    half innerRim = pow(1.0 - saturate(dot(innerNormal, viewDir)), 2.5);
                    half3 innerColor = _InteriorColor.rgb * (mainLight.color * (innerNdotL * 0.65 + 0.35)) + (_InteriorColor.rgb * 0.25 * innerRim);
                    innerColor = lerp(innerColor, _CutEdgeColor.rgb, cutRimFactor * 0.90);
                    return half4(innerColor, 1.0);
                }

                // Exterior lit anatomical tissue
                half4 texColor = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv) * _BaseColor;
                half3 albedo = texColor.rgb;

                half NdotL = saturate(dot(worldNormal, mainLight.direction));
                half wrapNdotL = saturate((dot(worldNormal, mainLight.direction) + 0.35) / 1.35);
                half fresnel = pow(1.0 - saturate(dot(worldNormal, viewDir)), 3.0);

                half3 lighting = mainLight.color * (NdotL * 0.55 + wrapNdotL * 0.30 + 0.18);
                half3 specularTint = mainLight.color * pow(saturate(dot(normalize(mainLight.direction + viewDir), worldNormal)), 24.0) * 0.08;
                half3 ambient = half3(0.04, 0.06, 0.10) + half3(0.03, 0.08, 0.12) * fresnel;

                half3 finalColor = albedo * lighting + albedo * ambient + specularTint;
                finalColor = lerp(finalColor, _CutEdgeColor.rgb, cutRimFactor * 0.92);

                return half4(finalColor, 1.0);
            }
            ENDHLSL
        }
    }
    FallBack "Universal Render Pipeline/Lit"
}
