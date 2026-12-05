// Standard-lit cutout drawn on both faces (hair cards, lashes, brows): Unity's Standard shader culls back faces,
// which leaves holes in card hair. Same property names as Standard, so materials switch over without loss.
Shader "CP2077/Cutout Double Sided"
{
    Properties
    {
        _Color ("Color", Color) = (1,1,1,1)
        _MainTex ("Albedo (RGB) Alpha (A)", 2D) = "white" {}
        _Cutoff ("Alpha Cutoff", Range(0,1)) = 0.5
        _Glossiness ("Smoothness", Range(0,1)) = 0.5
        _Metallic ("Metallic", Range(0,1)) = 0.0
        [Toggle(_METALLICGLOSSMAP)] _UseMetallicGlossMap ("Use Metallic/Smoothness map", Float) = 0
        _MetallicGlossMap ("Metallic (R) Smoothness (A)", 2D) = "white" {}
        _GlossMapScale ("Smoothness Scale", Range(0,1)) = 1.0
        [Normal] _BumpMap ("Normal Map", 2D) = "bump" {}
    }
    SubShader
    {
        Tags { "Queue"="AlphaTest" "RenderType"="TransparentCutout" }
        Cull Off
        CGPROGRAM
        #pragma surface surf Standard fullforwardshadows alphatest:_Cutoff addshadow
        #pragma target 3.0
        #pragma shader_feature_local _METALLICGLOSSMAP

        sampler2D _MainTex, _MetallicGlossMap, _BumpMap;
        fixed4 _Color;
        half _Glossiness, _Metallic, _GlossMapScale;

        struct Input
        {
            float2 uv_MainTex;
            fixed facing : VFACE;
        };

        void surf (Input IN, inout SurfaceOutputStandard o)
        {
            fixed4 c = tex2D(_MainTex, IN.uv_MainTex) * _Color;
            o.Albedo = c.rgb;
            o.Alpha = c.a;
        #ifdef _METALLICGLOSSMAP
            fixed4 ms = tex2D(_MetallicGlossMap, IN.uv_MainTex);
            o.Metallic = ms.r;
            o.Smoothness = ms.a * _GlossMapScale;
        #else
            o.Metallic = _Metallic;
            o.Smoothness = _Glossiness;
        #endif
            float3 n = UnpackNormal(tex2D(_BumpMap, IN.uv_MainTex));
            n.z *= IN.facing > 0 ? 1 : -1;   // back faces are lit as their own side
            o.Normal = n;
        }
        ENDCG
    }
    FallBack "Legacy Shaders/Transparent/Cutout/Diffuse"
}
