// Cyberpunk 2077's skin.mt, the part a baked texture cannot hold: the pores (MicroDetail), rebuilt from the game's
// pixel shader (ps_aa40739ee280a8fd, decoded in cp2077_to_vrchat/docs/03-shader-recipes.md).
//   _MainTex   the albedo with the skin tint already in (made by the importer)
//   _BumpMap   Normal with DetailNormal laid on (made by the importer)
//   _Roughness the game's roughness texture: R = roughness, B = how strong the pores are
//   _MicroDetail  two square tiles side by side (left = fine, right = coarse), X and Y of a normal
//   _TintColorMask  G and B choose the pore scale per face region
//     a = smoothstep(floor(mask.b * 5) / 5), w = smoothstep(floor(mask.g * 6) / 6)
//     M1 = left tile at uv * MicroDetailUVScale01 * (1.4 + a), M2 = right tile at uv * MicroDetailUVScale02 * (1 + a)
//     M = lerp(M2, M1, w); laid on the normal by (N.xy M.z + M.xy N.z, N.z M.z), lerp by MicroDetailInfluence * Roughness.b
// Not the game's: the lighting is Unity's standard one (no subsurface scattering).
// UV3.x (made by the importer, FaceShapes): 1 on the eyelid skin the blink unfolds. The game never shows that skin
// (it sits in the crease), and its normal map there is stretched streaks that light as white glare on a closed lid;
// the base normal is faded to flat there (the pores stay), and its roughness (painted glossy, like the wet inner
// crease) to plain skin.
Shader "CP2077/Skin"
{
    Properties
    {
        _Color ("Color", Color) = (1,1,1,1)
        _MainTex ("Albedo (tinted)", 2D) = "white" {}
        [Normal] _BumpMap ("Normal (base + detail)", 2D) = "bump" {}
        [NoScaleOffset] _Roughness ("Roughness (R), pore strength (B)", 2D) = "gray" {}
        _RoughnessScale ("Roughness scale", Range(0,2)) = 1
        [NoScaleOffset] _MicroDetail ("Micro detail tiles (RG)", 2D) = "gray" {}
        [NoScaleOffset] _TintColorMask ("Tint colour mask (G, B = pore regions)", 2D) = "black" {}
        _MicroScale1 ("Micro detail UV scale 1 (fine)", Float) = 20
        _MicroScale2 ("Micro detail UV scale 2 (coarse)", Float) = 8
        _MicroInfluence ("Micro detail influence", Range(0,2)) = 0.8
        _LidRoughness ("Roughness of the unfolded eyelid (UV3)", Range(0,1)) = 0.6
    }
    SubShader
    {
        Tags { "RenderType"="Opaque" "VRCFallback"="Standard" }
        CGPROGRAM
        #pragma surface surf Standard fullforwardshadows vertex:vert
        #pragma target 3.0

        sampler2D _MainTex, _BumpMap, _Roughness, _MicroDetail, _TintColorMask;
        float4 _MicroDetail_TexelSize;
        fixed4 _Color;
        half _RoughnessScale, _MicroScale1, _MicroScale2, _MicroInfluence, _LidRoughness;

        struct Input { float2 uv_MainTex; float lidFade; };

        void vert (inout appdata_full v, out Input o)
        {
            UNITY_INITIALIZE_OUTPUT(Input, o);
            o.lidFade = saturate(v.texcoord3.x);
        }

        // one tile of the pair: the game's UV runs down, so the tile is addressed there and flipped back for Unity
        float3 MicroTile (float2 uvGame, float scale, float offset)
        {
            float2 s = uvGame * scale;
            float2 t = frac(s);
            float inset = _MicroDetail_TexelSize.x;           // half a texel of the tile (the texture is two tiles wide)
            float2 c = float2(clamp(t.x, inset, 1.0 - inset) * 0.5 + offset, 1.0 - t.y);
            // the gradients of the unwrapped coordinate, so the frac seam does not drop the mip
            float2 xy = tex2Dgrad(_MicroDetail, c, ddx(s) * float2(0.5, 1.0), ddy(s) * float2(0.5, 1.0)).rg * 2.0 - 1.0;
            return float3(xy, sqrt(max(1.0 - dot(xy, xy), 0.0)));
        }

        void surf (Input IN, inout SurfaceOutputStandard o)
        {
            float2 uv = IN.uv_MainTex;
            fixed4 c = tex2D(_MainTex, uv) * _Color;
            float3 rough = tex2D(_Roughness, uv).rgb;
            float3 mask = tex2D(_TintColorMask, uv).rgb;
            float a = floor(mask.b * 5.0) / 5.0; a = a * a * (3.0 - 2.0 * a);
            float w = floor(mask.g * 6.0) / 6.0; w = w * w * (3.0 - 2.0 * w);
            float2 uvGame = float2(uv.x, 1.0 - uv.y);
            float3 M1 = MicroTile(uvGame, _MicroScale1 * (1.4 + a), 0.0);
            float3 M2 = MicroTile(uvGame, _MicroScale2 * (1.0 + a), 0.5);
            float3 M = lerp(M2, M1, w);
            float3 N = UnpackNormal(tex2D(_BumpMap, uv));
            N = normalize(lerp(N, float3(0, 0, 1), IN.lidFade));
            float3 B = float3(N.xy * M.z + M.xy * N.z, N.z * M.z);
            o.Normal = normalize(lerp(N, B, saturate(_MicroInfluence * rough.b)));
            o.Albedo = c.rgb;
            o.Metallic = 0;
            o.Smoothness = 1.0 - lerp(saturate(rough.r * _RoughnessScale), _LidRoughness, IN.lidFade);
        }
        ENDCG
    }
    FallBack "Standard"
}
