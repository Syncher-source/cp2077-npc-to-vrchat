// Cyberpunk 2077's hair.mt, rebuilt from the game's pixel shader (ps_09dda9fdf7607596, decoded in
// cp2077_to_vrchat/docs/03-shader-recipes.md). Hair cards, eyelashes, beards.
//   colour  = overlay(A, B) on linear values, A = the hair profile's ID gradient at Strand_ID.r,
//             B = its root-to-tip gradient at Strand_Gradient.r (0 = root); B decides the branch by its luminance
//   shadow  = the vertex colour's red (higher = deeper inside the hair): s = smoothstep(saturate((1 - v - ShadowMin)
//             / (ShadowMax - ShadowMin))), colour *= lerp(1, s, ShadowStrength)
//   rough   = saturate(RoughnessScale * Strand_ID.r + RoughnessBias)
//   alpha   = sqrt(Strand_Alpha.r)
// Not the game's: _HairLook. The game's hair lighting (light through and between strands) shows the decoded colour
// far darker than a plain surface does; 0.3 is the estimate from in-game screenshots. _SmoothnessScale tames the
// highlight a surface shader makes of the game's low hair roughness.
// _Ramp: row v = 0.75 the ID gradient, row v = 0.25 the root-to-tip gradient (made by the importer from the .hp).
// _MainTex / _Color are only what VRChat's fallback shader shows when custom shaders are blocked.
Shader "CP2077/Hair"
{
    Properties
    {
        _StrandID ("Strand ID (R)", 2D) = "gray" {}
        _StrandGradient ("Strand Gradient (R, 0 = root)", 2D) = "gray" {}
        _StrandAlpha ("Strand Alpha (R)", 2D) = "white" {}
        [NoScaleOffset] _Ramp ("Hair profile gradients", 2D) = "gray" {}
        _HairLook ("Colour scale (game hair lighting)", Range(0,1)) = 0.3
        _RoughnessScale ("Roughness Scale", Float) = 1
        _RoughnessBias ("Roughness Bias", Float) = 0
        _SmoothnessScale ("Smoothness scale", Range(0,1)) = 0.5
        _ShadowStrength ("Shadow Strength", Range(0,1)) = 0
        _ShadowMin ("Shadow Min", Float) = 0
        _ShadowMax ("Shadow Max", Float) = 1
        _Cutoff ("Alpha cutoff (on sqrt alpha)", Range(0,1)) = 0.5
        [Enum(UnityEngine.Rendering.CullMode)] _Cull ("Cull", Float) = 0
        _MainTex ("Fallback colour (RGB) alpha (A)", 2D) = "white" {}
        _Color ("Fallback tint", Color) = (1,1,1,1)
    }
    SubShader
    {
        Tags { "Queue"="AlphaTest" "RenderType"="TransparentCutout" "VRCFallback"="StandardCutoutDoubleSided" }
        Cull [_Cull]
        AlphaToMask On          // with MSAA the card edges are smoothed; without it this is a plain cutout
        CGPROGRAM
        #pragma surface surf Standard fullforwardshadows addshadow keepalpha vertex:vert
        #pragma target 3.0

        sampler2D _StrandID, _StrandGradient, _StrandAlpha, _Ramp;
        half _HairLook, _RoughnessScale, _RoughnessBias, _SmoothnessScale, _ShadowStrength, _ShadowMin, _ShadowMax, _Cutoff;

        struct Input
        {
            float2 uv_StrandID;
            float shadow;
            fixed facing : VFACE;
        };

        void vert (inout appdata_full v, out Input o)
        {
            UNITY_INITIALIZE_OUTPUT(Input, o);
            float t = saturate((1.0 - v.color.r - _ShadowMin) / max(_ShadowMax - _ShadowMin, 1e-4));
            o.shadow = lerp(1.0, t * t * (3.0 - 2.0 * t), _ShadowStrength);
        }

        void surf (Input IN, inout SurfaceOutputStandard o)
        {
            float2 uv = IN.uv_StrandID;
            float a = sqrt(tex2D(_StrandAlpha, uv).r);
            // one pixel of transition around the cutoff: alpha-to-coverage turns it into a smooth edge
            a = saturate((a - _Cutoff) / max(fwidth(a), 1e-4) + 0.5);
            clip(a - 0.004);
            float id = tex2D(_StrandID, uv).r;
            float3 A = tex2Dlod(_Ramp, float4(id, 0.75, 0, 0)).rgb;
            float3 B = tex2Dlod(_Ramp, float4(tex2D(_StrandGradient, uv).r, 0.25, 0, 0)).rgb;
        #ifdef UNITY_COLORSPACE_GAMMA
            A = GammaToLinearSpace(A); B = GammaToLinearSpace(B);
        #endif
            float3 c = dot(B, float3(0.3, 0.59, 0.11)) < 0.5 ? 2.0 * A * B : 1.0 - 2.0 * (1.0 - A) * (1.0 - B);
            c = saturate(c) * _HairLook * IN.shadow;
        #ifdef UNITY_COLORSPACE_GAMMA
            c = LinearToGammaSpace(c);
        #endif
            o.Albedo = c;
            o.Alpha = a;
            o.Metallic = 0;
            o.Smoothness = (1.0 - saturate(_RoughnessScale * id + _RoughnessBias)) * _SmoothnessScale;
            o.Normal = float3(0, 0, IN.facing > 0 ? 1 : -1);      // back faces are lit as their own side, as the game does
        }
        ENDCG
    }
    FallBack "Legacy Shaders/Transparent/Cutout/Diffuse"
}
