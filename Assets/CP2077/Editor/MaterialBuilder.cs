// Game materials (source/npc.json: template, parameters, textures) -> Unity materials.
// One rule per game shader template; what a rule cannot use straight from the source textures it writes as a new PNG
// in <npc>/textures (skin with its tint, hair colour with the strand alpha, the layered materials composited).
// The same game material on several parts becomes ONE Unity material.
// Existing .mat files are never overwritten (they may have been tuned by hand) unless force is set.
//
// The rules follow the game's pixel shaders as decoded in cp2077_to_vrchat/docs/03-shader-recipes.md (2026-12-03):
//   every template    normal maps hold X and Y only: xy = rg * 2 - 1, z = sqrt(1 - xy.xy), green as it is (the
//                     convention Unity uses too); two-sided drawing only where the game's mesh chunk says so
//   skin.mt           our shader CP2077/Skin adds the tiled pores (MicroDetail) per pixel; the importer makes:
//                     albedo x TintColor by TintScale x TintColorMask.r; normal = Normal with DetailNormal laid on
//                     (B = (N.xy D.z + D.xy N.z, N.z D.z), lerp by DetailNormalInfluence); roughness = Roughness.r
//   hair.mt           our shader CP2077/Hair (the game's maths per pixel, see the shader); the importer makes its
//                     gradient strip from the hair profile
//   mesh_decal_gradientmap_recolor.mt (hair cap)   colour = GradientMap at u = DiffuseTexture.r, x DiffuseColor;
//                     alpha = DiffuseAlpha x GradientMap.a x MaskTexture.r; blended onto the surface below
//   mesh_decal_double_diffuse.mt (eyebrows, makeup)  two diffuse layers composited as its shader does, blended
//   metal_base.remt   BaseColor x BaseColorScale; metal/rough = texture x Scale + Bias; alpha test = the colour texture's alpha (Scale.W unused)
//                     against AlphaThreshold (a piece below it everywhere is never drawn); textures tiled by
//                     LayerTile; normal xy x NormalStrength; emission when EmissiveEV > 0
//   multilayered.mt   the layer stack, top layer first with the coverage that is left (BakeLayers)
//   glass*.mt, signages.mt   approximations: a smooth tinted surface; a glow in the sign's first colour
//   eye_shadow.mt     not drawn (a darkening overlay that needs the game's blending)
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace Cp2077
{
    public static class MaterialBuilder
    {
        // an image as floats, row 0 = the TOP row (the game's UV origin), so tiling offsets match the game's
        class Img
        {
            public int w, h;
            public Color32[] px;

            public static Img Load(string path)
            {
                if (path == null || !File.Exists(path)) return null;
                var t = new Texture2D(2, 2, TextureFormat.RGBA32, false, true);
                t.LoadImage(File.ReadAllBytes(path));
                var i = new Img { w = t.width, h = t.height };
                Color32[] src = t.GetPixels32();
                i.px = new Color32[src.Length];
                for (int y = 0; y < i.h; y++) Array.Copy(src, (i.h - 1 - y) * i.w, i.px, y * i.w, i.w);
                UnityEngine.Object.DestroyImmediate(t);
                return i;
            }

            public static Img New(int w, int h) { return new Img { w = w, h = h, px = new Color32[w * h] }; }

            public void Save(string path)
            {
                var t = new Texture2D(w, h, TextureFormat.RGBA32, false, true);
                var dst = new Color32[px.Length];
                for (int y = 0; y < h; y++) Array.Copy(px, y * w, dst, (h - 1 - y) * w, w);
                t.SetPixels32(dst);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllBytes(path, t.EncodeToPNG());
                UnityEngine.Object.DestroyImmediate(t);
            }

            // nearest texel at a UV (for a mask of another size than the image it modulates)
            public Color32 Near(float u, float v) { return px[Mathf.Min(h - 1, (int)(v * h)) * w + Mathf.Min(w - 1, (int)(u * w))]; }

            // bilinear, repeating; channels 0..1
            public Vector4 Wrap(float u, float v)
            {
                u -= Mathf.Floor(u); v -= Mathf.Floor(v);
                float fx = u * w - 0.5f, fy = v * h - 0.5f;
                int x0 = Mathf.FloorToInt(fx), y0 = Mathf.FloorToInt(fy);
                float tx = fx - x0, ty = fy - y0;
                int xa = ((x0 % w) + w) % w, xb = (xa + 1) % w, ya = ((y0 % h) + h) % h, yb = (ya + 1) % h;
                Color32 a = px[ya * w + xa], b = px[ya * w + xb], c = px[yb * w + xa], d = px[yb * w + xb];
                float wa = (1 - tx) * (1 - ty), wb = tx * (1 - ty), wc = (1 - tx) * ty, wd = tx * ty;
                return new Vector4(a.r * wa + b.r * wb + c.r * wc + d.r * wd, a.g * wa + b.g * wb + c.g * wc + d.g * wd,
                                   a.b * wa + b.b * wb + c.b * wc + d.b * wd, a.a * wa + b.a * wb + c.a * wc + d.a * wd) / 255f;
            }
        }

        static readonly float[] S2LTable = Enumerable.Range(0, 256).Select(i => Mathf.GammaToLinearSpace(i / 255f)).ToArray();
        static float S2L(byte b) { return S2LTable[b]; }
        static byte L2S(float v) { return (byte)(Mathf.Clamp01(Mathf.LinearToGammaSpace(Mathf.Max(0f, v))) * 255f + 0.5f); }
        static byte B(float v) { return (byte)(Mathf.Clamp01(v) * 255f + 0.5f); }

        static float F(JToken p, string key, float fallback)
        {
            JToken t = p[key];
            return t != null && (t.Type == JTokenType.Float || t.Type == JTokenType.Integer) ? (float)t : fallback;
        }

        static Vector3 LinearColor(JToken c)        // {"Red","Green","Blue"} 0-255 sRGB -> linear
        {
            return new Vector3(S2L((byte)(int)c["Red"]), S2L((byte)(int)c["Green"]), S2L((byte)(int)c["Blue"]));
        }

        static float ConstantOf(string game)        // the engine's flat textures stand for numbers
        {
            if (game == null) return -1f;
            string n = game.Substring(game.LastIndexOf('\\') + 1).ToLowerInvariant();
            if (n == "white.xbm") return 1f;
            if (n == "grey.xbm" || n == "gray.xbm") return 0.5f;
            if (n == "black.xbm") return 0f;
            return -1f;
        }

        class Ctx
        {
            public string dir, source;      // Assets/CP2077/<npc>, <dir>/source
            public JObject npc;
            public Vector3? skin;           // the body skin's mean colour (linear), once worked out
            public string part;             // the part whose material is being made
            public Dictionary<string, Vector3> partColour = new Dictionary<string, Vector3>();   // part -> mean colour (linear)
            public bool force;
            public StringBuilder log;
            public List<string> written = new List<string>();

            public string File(JToken material, string textureParam)
            {
                JToken t = material["textures"][textureParam];
                return t != null && t["file"] != null ? source + "/" + (string)t["file"] : null;
            }

            public string Game(JToken material, string textureParam)
            {
                JToken t = material["textures"][textureParam];
                return t != null ? (string)t["game"] : null;
            }
        }

        // what a rule decides
        class Look
        {
            public bool draw = true, cutout, blend, twoSided;
            public string baseTex;                  // asset path of the albedo (+ alpha) texture
            public Color color = Color.white;       // multiplies it (gamma)
            public float cutoff = 0.5f, roughness = 0.55f, metallic = 0f, tile = 1f;
            public string msTex;                    // metallic (RGB) + smoothness (A) map
            public string normalTex;                // tangent-space normal map
            public Color emission = Color.black;
            public string shader;                   // one of our own shaders, with its inputs:
            public Dictionary<string, string> tex = new Dictionary<string, string>();       // property -> texture asset path
            public Dictionary<string, float> num = new Dictionary<string, float>();
            public List<string> linear = new List<string>();        // source textures that hold data, not colour
            public string ramp;                     // a gradient strip: no mipmaps, no compression, clamped
        }

        // (part name, game material name) -> material, or null when it is not drawn
        public static Dictionary<string, Material> Build(JObject npc, string dir, bool force, StringBuilder log)
        {
            var ctx = new Ctx { dir = dir, source = dir + "/source", force = force, log = log, npc = npc };
            Directory.CreateDirectory(dir + "/materials");
            Directory.CreateDirectory(dir + "/textures");
            var pathOf = new Dictionary<string, string>();              // "part|game material" -> .mat path, null = not drawn
            var byContent = new Dictionary<string, string>();           // the material's description -> .mat path
            var looks = new List<KeyValuePair<string, Look>>();
            var names = new HashSet<string>();
            int notDrawn = 0;
            // decals last: they are blended against the colour of the part they lie on, which must be made first
            var order = new List<KeyValuePair<JObject, JObject>>();
            foreach (JObject part in (JArray)npc["parts"])
                foreach (JObject m in (JArray)part["materials"]) order.Add(new KeyValuePair<JObject, JObject>(part, m));
            order = order.OrderBy(pm => ((string)pm.Value["template"] ?? "").StartsWith("mesh_decal") ? 1 : 0).ToList();
            foreach (var pm in order)
                {
                    JObject part = pm.Key, m = pm.Value;
                    ctx.part = (string)part["name"];
                    var copy = (JObject)m.DeepClone(); copy.Remove("submeshes");
                    string key = copy.ToString(Newtonsoft.Json.Formatting.None);
                    string path;
                    if (!byContent.TryGetValue(key, out path))
                    {
                        string name = Extractor.SafeName((string)m["name"]);
                        string unique = name; int n = 2;
                        while (!names.Add(unique)) unique = name + "_" + n++;
                        Look look;
                        try { look = Rule(ctx, m, unique); }
                        catch (Exception e) { log.AppendLine("  material " + m["name"] + " (" + m["template"] + "): " + e.Message); look = new Look(); }
                        look.twoSided = m["two_sided"] != null && m["two_sided"].Type == JTokenType.Boolean && (bool)m["two_sided"];
                        if (look.draw && !look.blend && !ctx.partColour.ContainsKey(ctx.part)) ctx.partColour[ctx.part] = MeanColour(look);
                        if (look.draw)
                        {
                            path = dir + "/materials/" + unique + ".mat";
                            looks.Add(new KeyValuePair<string, Look>(path, look));
                        }
                        else notDrawn++;
                        byContent[key] = path;
                    }
                    pathOf[(string)part["name"] + "|" + (string)m["name"]] = path;
                }

            // the new PNGs become assets, with their import settings
            AssetDatabase.Refresh();
            foreach (var kv in looks)
            {
                Look l = kv.Value;
                if (l.baseTex != null) Import(l.baseTex, true, l.cutout || l.blend, false);
                if (l.msTex != null) Import(l.msTex, false, false, false);
                if (l.normalTex != null) Import(l.normalTex, false, false, true);
                foreach (string t in l.linear) Import(t, false, false, false);
                if (l.ramp != null)
                {
                    var ti = AssetImporter.GetAtPath(l.ramp) as TextureImporter;
                    if (ti != null && (ti.mipmapEnabled || ti.wrapMode != TextureWrapMode.Clamp || ti.textureCompression != TextureImporterCompression.Uncompressed))
                    {
                        ti.ignorePngGamma = true;
                        ti.mipmapEnabled = false; ti.wrapMode = TextureWrapMode.Clamp; ti.sRGBTexture = true;
                        ti.textureCompression = TextureImporterCompression.Uncompressed; ti.npotScale = TextureImporterNPOTScale.None;
                        ti.SaveAndReimport();
                    }
                }
            }
            int created = 0;
            var made = new Dictionary<string, Material>();
            foreach (var kv in looks)
            {
                var mat = AssetDatabase.LoadAssetAtPath<Material>(kv.Key);
                if (mat == null || force)
                {
                    Material fresh = Make(kv.Value);
                    fresh.name = Path.GetFileNameWithoutExtension(kv.Key);
                    if (mat == null) { AssetDatabase.CreateAsset(fresh, kv.Key); mat = fresh; }
                    else { mat.shader = fresh.shader; mat.CopyPropertiesFromMaterial(fresh); EditorUtility.SetDirty(mat); UnityEngine.Object.DestroyImmediate(fresh); }
                    created++;
                }
                made[kv.Key] = mat;
            }
            AssetDatabase.SaveAssets();
            var final = new Dictionary<string, Material>();
            foreach (var kv in pathOf) final[kv.Key] = kv.Value != null ? made[kv.Value] : null;
            log.AppendLine("  materials: " + looks.Count + " (" + created + " written, " + (looks.Count - created) + " kept as they are), " + notDrawn
                + " game materials not drawn, " + ctx.written.Count + " textures made, " + looks.Count(l => l.Value.normalTex != null) + " with a normal map, "
                + looks.Count(l => l.Value.twoSided) + " two-sided");
            return final;
        }

        static void Import(string path, bool srgb, bool alpha, bool normal)
        {
            var ti = AssetImporter.GetAtPath(path) as TextureImporter;
            if (ti == null) return;
            bool dirty = false;
            // WolvenKit's PNGs of linear textures carry a gamma chunk of 1.0, and Unity then "corrects" them on import
            // (0.5 becomes 0.73: masks, roughness and two-channel normals all shift). The stored values are the data.
            if (!ti.ignorePngGamma) { ti.ignorePngGamma = true; dirty = true; }
            var type = normal ? TextureImporterType.NormalMap : TextureImporterType.Default;
            if (ti.textureType != type) { ti.textureType = type; dirty = true; }
            if (!normal && ti.sRGBTexture != srgb) { ti.sRGBTexture = srgb; dirty = true; }
            if (!normal && ti.alphaIsTransparency != alpha) { ti.alphaIsTransparency = alpha; dirty = true; }
            if (!ti.streamingMipmaps) { ti.streamingMipmaps = true; dirty = true; }
            if (!normal && ti.mipMapsPreserveCoverage != alpha) { ti.mipMapsPreserveCoverage = alpha; ti.alphaTestReferenceValue = 0.5f; dirty = true; }
            // alpha, smoothness and normal maps: the high-quality formats (DXT5's alpha blocks show on hair cards and in highlights)
            var comp = (alpha || !srgb || normal) ? TextureImporterCompression.CompressedHQ : TextureImporterCompression.Compressed;
            if (ti.textureCompression != comp) { ti.textureCompression = comp; dirty = true; }
            if (dirty) ti.SaveAndReimport();
        }

        static Material Make(Look l)
        {
            if (l.shader != null)
            {
                var own2 = new Material(Shader.Find(l.shader));
                foreach (var kv in l.tex) own2.SetTexture(kv.Key, AssetDatabase.LoadAssetAtPath<Texture2D>(kv.Value));
                foreach (var kv in l.num) own2.SetFloat(kv.Key, kv.Value);
                if (l.baseTex != null) own2.SetTexture("_MainTex", AssetDatabase.LoadAssetAtPath<Texture2D>(l.baseTex));
                if (l.normalTex != null && own2.HasProperty("_BumpMap")) own2.SetTexture("_BumpMap", AssetDatabase.LoadAssetAtPath<Texture2D>(l.normalTex));
                own2.SetColor("_Color", l.color);
                if (own2.HasProperty("_Cull")) own2.SetFloat("_Cull", l.twoSided ? 0f : 2f);
                return own2;
            }
            bool own = l.twoSided && !l.blend;        // drawn on both faces: our cutout shader (opaque pieces pass its alpha test whole)
            var mat = new Material(Shader.Find(own ? "CP2077/Cutout Double Sided" : "Standard"));
            if (l.baseTex != null) mat.SetTexture("_MainTex", AssetDatabase.LoadAssetAtPath<Texture2D>(l.baseTex));
            mat.SetColor("_Color", l.color);
            if (l.tile != 1f) mat.mainTextureScale = new Vector2(l.tile, l.tile);
            if (own) mat.SetFloat("_Cutoff", l.cutout ? l.cutoff : 0.01f);
            else if (l.blend)
            {
                // a decal blended onto the surface below
                mat.SetFloat("_Mode", 2f);
                mat.SetOverrideTag("RenderType", "Transparent");
                mat.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
                mat.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                mat.SetInt("_ZWrite", 0);
                mat.EnableKeyword("_ALPHABLEND_ON");
                mat.renderQueue = (int)UnityEngine.Rendering.RenderQueue.AlphaTest + 20;     // after the skin, before the hair cards' sorting matters
            }
            else if (l.cutout)
            {
                mat.SetFloat("_Cutoff", l.cutoff);
                mat.SetFloat("_Mode", 1f);
                mat.SetOverrideTag("RenderType", "TransparentCutout");
                mat.EnableKeyword("_ALPHATEST_ON");
                mat.renderQueue = (int)UnityEngine.Rendering.RenderQueue.AlphaTest;
            }
            if (l.msTex != null)
            {
                mat.SetTexture("_MetallicGlossMap", AssetDatabase.LoadAssetAtPath<Texture2D>(l.msTex));
                mat.EnableKeyword("_METALLICGLOSSMAP");
                if (mat.HasProperty("_UseMetallicGlossMap")) mat.SetFloat("_UseMetallicGlossMap", 1f);
                mat.SetFloat("_GlossMapScale", 1f);
            }
            else
            {
                mat.SetFloat("_Metallic", l.metallic);
                mat.SetFloat("_Glossiness", 1f - l.roughness);
            }
            if (l.normalTex != null)
            {
                mat.SetTexture("_BumpMap", AssetDatabase.LoadAssetAtPath<Texture2D>(l.normalTex));
                mat.EnableKeyword("_NORMALMAP");
            }
            if (l.emission.maxColorComponent > 0f && mat.HasProperty("_EmissionColor"))
            {
                mat.EnableKeyword("_EMISSION");
                mat.globalIlluminationFlags = MaterialGlobalIlluminationFlags.None;
                mat.SetColor("_EmissionColor", l.emission);
            }
            return mat;
        }

        static string Out(Ctx c, string name, string suffix) { return c.dir + "/textures/" + name + suffix + ".png"; }

        static bool Needs(Ctx c, string path) { return c.force || !File.Exists(path); }

        // ---- normal maps: the game's hold X and Y only ----
        static Vector3 Decode(Vector4 t)
        {
            float x = t.x * 2f - 1f, y = t.y * 2f - 1f;
            return new Vector3(x, y, Mathf.Sqrt(Mathf.Max(1f - x * x - y * y, 0f)));
        }

        static Color32 Encode(Vector3 n)
        {
            n.Normalize();
            return new Color32(B(n.x * 0.5f + 0.5f), B(n.y * 0.5f + 0.5f), B(n.z * 0.5f + 0.5f), 255);
        }

        static bool IsFlat(Img n)
        {
            if (n == null) return true;
            for (int i = 0; i < n.px.Length; i += 7)
                if (Mathf.Abs(n.px[i].r - 127.5f) > 3f || Mathf.Abs(n.px[i].g - 127.5f) > 3f) return false;
            return true;
        }

        // a full RGB normal map from the game's two-channel one (xy x strength), optionally with a detail map laid on;
        // null when there is nothing to show (missing or flat)
        static string NormalMap(Ctx c, string name, string file, float strength, string detailFile, float detailInfluence)
        {
            if (file == null || strength == 0f) return null;
            string path = Out(c, name, "_normal");
            if (!Needs(c, path)) return path;
            Img n = Img.Load(file), d = detailInfluence > 0f ? Img.Load(detailFile) : null;
            if (d != null && IsFlat(d)) d = null;
            if (IsFlat(n) && d == null) return null;
            int w = d != null ? Mathf.Max(n.w, d.w) : n.w, h = d != null ? Mathf.Max(n.h, d.h) : n.h;
            Img o = Img.New(w, h);
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    float u = (x + 0.5f) / w, v = (y + 0.5f) / h;
                    Vector3 N = Decode(n.w == w ? (Vector4)(Color)n.px[y * w + x] : n.Wrap(u, v));
                    N.x *= strength; N.y *= strength;
                    if (d != null)
                    {
                        // the skin shader's partial-derivative blend
                        Vector3 D = Decode(d.w == w ? (Vector4)(Color)d.px[y * w + x] : d.Wrap(u, v));
                        var bl = new Vector3(N.x * D.z + D.x * N.z, N.y * D.z + D.y * N.z, N.z * D.z);
                        N = Vector3.Lerp(N, bl, detailInfluence);
                    }
                    o.px[y * w + x] = Encode(N);
                }
            o.Save(path); c.written.Add(path);
            return path;
        }

        static Look Rule(Ctx c, JObject m, string name)
        {
            string tmpl = ((string)m["template"] ?? "").ToLowerInvariant();
            JToken p = m["parameters"];
            var look = new Look();
            if (tmpl == "skin.mt")
            {
                string albedo = c.File(m, "Albedo");
                float scale = F(p, "TintScale", 0f);
                if (albedo == null) return look;
                look.normalTex = NormalMap(c, name, c.File(m, "Normal"), 1f, c.File(m, "DetailNormal"), F(p, "DetailNormalInfluence", 1f));
                // roughness = the Roughness texture's red channel (its blue is the pore detail's strength)
                string rough = ConstantOf(c.Game(m, "Roughness")) < 0f ? c.File(m, "Roughness") : null;
                if (rough != null)
                {
                    look.msTex = Out(c, name, "_ms");
                    if (Needs(c, look.msTex))
                    {
                        Img r = Img.Load(rough);
                        for (int i = 0; i < r.px.Length; i++) r.px[i] = new Color32(0, 0, 0, (byte)(255 - r.px[i].r));
                        r.Save(look.msTex); c.written.Add(look.msTex);
                    }
                }
                // the pores: our skin shader lays the tiled micro detail on, as the game does (a bake would be noise)
                string micro = c.File(m, "MicroDetail"), tcm = c.File(m, "TintColorMask");
                if (rough != null && micro != null && tcm != null && F(p, "MicroDetailInfluence", 0f) > 0f)
                {
                    look.shader = "CP2077/Skin";
                    look.tex["_Roughness"] = rough; look.tex["_MicroDetail"] = micro; look.tex["_TintColorMask"] = tcm;
                    look.linear.Add(rough); look.linear.Add(micro); look.linear.Add(tcm);
                    look.num["_MicroScale1"] = F(p, "MicroDetailUVScale01", 20f); look.num["_MicroScale2"] = F(p, "MicroDetailUVScale02", 8f);
                    look.num["_MicroInfluence"] = F(p, "MicroDetailInfluence", 0f);
                }
                if (scale <= 0f || p["TintColor"] == null) { look.baseTex = albedo; return look; }
                look.baseTex = Out(c, name, "_base");
                if (Needs(c, look.baseTex))
                {
                    Img a = Img.Load(albedo), mask = Img.Load(c.File(m, "TintColorMask"));
                    Vector3 tint = LinearColor(p["TintColor"]);
                    for (int y = 0; y < a.h; y++)
                        for (int x = 0; x < a.w; x++)
                        {
                            Color32 s = a.px[y * a.w + x];
                            float f = scale * (mask != null ? mask.Near((x + 0.5f) / a.w, (y + 0.5f) / a.h).r / 255f : 1f);
                            float r = S2L(s.r), g = S2L(s.g), b = S2L(s.b);
                            a.px[y * a.w + x] = new Color32(L2S(r + (r * tint.x - r) * f), L2S(g + (g * tint.y - g) * f), L2S(b + (b * tint.z - b) * f), 255);
                        }
                    a.Save(look.baseTex); c.written.Add(look.baseTex);
                }
            }
            else if (tmpl == "hair.mt")
            {
                // our hair shader does the game's maths per pixel; the flat-colour texture is only VRChat's fallback
                const float hairLook = 0.3f;
                look.cutout = true; look.roughness = 0.6f;
                Vector3 col = HairColour(c, m) * hairLook;
                string alpha = c.File(m, "Strand_Alpha"), id = c.File(m, "Strand_ID"), grad = c.File(m, "Strand_Gradient");
                if (alpha == null) { look.cutout = false; look.color = new Color(col.x, col.y, col.z, 1f).gamma; return look; }
                look.baseTex = Out(c, name, "_base");
                if (Needs(c, look.baseTex))
                {
                    Img a = Img.Load(alpha);
                    byte r = L2S(col.x), g = L2S(col.y), b = L2S(col.z);
                    for (int i = 0; i < a.px.Length; i++) a.px[i] = new Color32(r, g, b, a.px[i].r);
                    a.Save(look.baseTex); c.written.Add(look.baseTex);
                }
                string ramp = HairRamp(c, m, name);
                if (ramp != null && id != null && grad != null)
                {
                    look.shader = "CP2077/Hair";
                    look.ramp = ramp;
                    look.tex["_StrandID"] = id; look.tex["_StrandGradient"] = grad; look.tex["_StrandAlpha"] = alpha; look.tex["_Ramp"] = ramp;
                    look.linear.Add(id); look.linear.Add(grad); look.linear.Add(alpha);
                    look.num["_HairLook"] = hairLook;
                    look.num["_RoughnessScale"] = F(p, "RoughnessScale", 1f); look.num["_RoughnessBias"] = F(p, "RoughnessBias", 0f);
                    look.num["_ShadowStrength"] = F(p, "ShadowStrength", 0f);
                    look.num["_ShadowMin"] = F(p, "ShadowMin", 0f); look.num["_ShadowMax"] = F(p, "ShadowMax", 1f);
                }
            }
            else if (tmpl == "mesh_decal_gradientmap_recolor.mt")
            {
                // colour = GradientMap at (DiffuseTexture.r, 0.5) x DiffuseColor; alpha = DiffuseAlpha x GradientMap.a x
                // MaskTexture.r x lerp(1, SecondaryMask.r, SecondaryMaskInfluence), contrast by AlphaMaskContrast
                look.blend = true;
                Img grad = Img.Load(c.File(m, "GradientMap")), mask = Img.Load(c.File(m, "MaskTexture"));
                Img diff = Img.Load(c.File(m, "DiffuseTexture")), sec = Img.Load(c.File(m, "SecondaryMask"));
                if (grad == null || (mask == null && diff == null)) { look.draw = false; return look; }
                // the engine's flat grey is an sRGB texture: the shader reads 0.21, not 0.5 (other DiffuseTextures taken as linear data)
                bool diffIsGamma = (c.Game(m, "DiffuseTexture") ?? "").ToLowerInvariant().StartsWith(@"engine\textures\editor\");
                Vector3 dc = p["DiffuseColor"] != null && p["DiffuseColor"].Type == JTokenType.Object ? LinearColor(p["DiffuseColor"]) : Vector3.one;
                float da = F(p, "DiffuseAlpha", 1f), si = F(p, "SecondaryMaskInfluence", 0f);
                float k = Mathf.Tan(F(p, "AlphaMaskContrast", 0f) * Mathf.PI / 4f + Mathf.PI / 4f);
                look.baseTex = Out(c, name, "_base");
                if (Needs(c, look.baseTex))
                {
                    Img size = mask ?? diff;
                    Img o = Img.New(size.w, size.h);
                    for (int y = 0; y < o.h; y++)
                        for (int x = 0; x < o.w; x++)
                        {
                            float u = (x + 0.5f) / o.w, v = (y + 0.5f) / o.h;
                            float du = diff != null ? diff.Wrap(u, v).x : 0.5f;
                            if (diffIsGamma) du = Mathf.GammaToLinearSpace(du);
                            Vector4 g = grad.Wrap(Mathf.Clamp(du, 0.5f / grad.w, 1f - 0.5f / grad.w), 0.5f);
                            float a = da * g.w * (mask != null ? mask.Wrap(u, v).x : 1f) * Mathf.Lerp(1f, sec != null ? sec.Wrap(u, v).x : 1f, si);
                            a = k * (a - 0.5f) + 0.5f;
                            o.px[y * o.w + x] = new Color32(L2S(Mathf.GammaToLinearSpace(g.x) * dc.x), L2S(Mathf.GammaToLinearSpace(g.y) * dc.y),
                                                            L2S(Mathf.GammaToLinearSpace(g.z) * dc.z), B(a));
                        }
                    o.Save(look.baseTex); c.written.Add(look.baseTex);
                }
            }
            else if (tmpl == "mesh_decal_double_diffuse.mt")
            {
                // eyebrows, makeup, tattoos (ps_2dd241e0dac9d927, read 2026-12-03). D = DiffuseTexture, S = SecondaryDiffuseAlpha.a:
                //   k = tan(AlphaMaskContrast pi/4 + pi/4), a1 = saturate(k (D.a - 0.5) + 0.5), a2 = saturate(k (S - 0.5) + 0.5)
                //   colour = D.rgb x (UseGradientMap ? saturate(GradientMapIntensity x GradientMap at (GradientMapUV, 0.5)) : DiffuseColor)
                //          + SecondaryDiffuseColor x a2 x SecondaryDiffuseAlphaIntensity x (1 - D.a)
                //   alpha  = DiffuseAlpha x (a1 + a2 (1 - a1) SecondaryDiffuseAlphaIntensity)^2 x (1 - SecondaryMaskInfluence x SecondaryMask.r)
                // blended onto the surface below
                look.blend = true;
                Img d = Img.Load(c.File(m, "DiffuseTexture")), sd = Img.Load(c.File(m, "SecondaryDiffuseAlpha"));
                Img sm = Img.Load(c.File(m, "SecondaryMask")), grad = Img.Load(c.File(m, "GradientMap"));
                if (d == null) { look.draw = false; return look; }
                look.baseTex = Out(c, name, "_base");
                if (Needs(c, look.baseTex))
                {
                    float k = Mathf.Tan(F(p, "AlphaMaskContrast", 0f) * Mathf.PI / 4f + Mathf.PI / 4f);
                    float si = F(p, "SecondaryDiffuseAlphaIntensity", 0f), da = F(p, "DiffuseAlpha", 1f);
                    float smi = F(p, "SecondaryMaskInfluence", 0f), sms = F(p, "SecondaryMaskUVScale", 1f);
                    Vector3 c1 = p["DiffuseColor"] != null && p["DiffuseColor"].Type == JTokenType.Object ? LinearColor(p["DiffuseColor"]) : Vector3.one;
                    Vector3 c2 = p["SecondaryDiffuseColor"] != null && p["SecondaryDiffuseColor"].Type == JTokenType.Object ? LinearColor(p["SecondaryDiffuseColor"]) : Vector3.zero;
                    if (F(p, "UseGradientMap", 0f) > 0.5f && grad != null)
                    {
                        Vector4 g = grad.Wrap(Mathf.Clamp(F(p, "GradientMapUV", 0f), 0.5f / grad.w, 1f - 0.5f / grad.w), 0.5f);
                        float gi = F(p, "GradientMapIntensity", 1f);
                        c1 = new Vector3(Mathf.Clamp01(gi * Mathf.GammaToLinearSpace(g.x)), Mathf.Clamp01(gi * Mathf.GammaToLinearSpace(g.y)), Mathf.Clamp01(gi * Mathf.GammaToLinearSpace(g.z)));
                    }
                    Vector3 under = Under(c);
                    Img o = Img.New(d.w, d.h);
                    for (int y = 0; y < o.h; y++)
                        for (int x = 0; x < o.w; x++)
                        {
                            float u = (x + 0.5f) / o.w, v = (y + 0.5f) / o.h;
                            Color32 D = d.px[y * d.w + x];
                            float dA = D.a / 255f, S = sd != null ? sd.Wrap(u, v).w : 0f;
                            float a1 = Mathf.Clamp01(k * (dA - 0.5f) + 0.5f), a2 = Mathf.Clamp01(k * (S - 0.5f) + 0.5f);
                            float sec = a2 * si * (1f - dA);
                            float cover = a1 + a2 * (1f - a1) * si;
                            float alpha = da * cover * cover * (1f - smi * (sm != null ? sm.Wrap(u * sms, v * sms).x : 0f));
                            Vector3 col = new Vector3(S2L(D.r) * c1.x + c2.x * sec, S2L(D.g) * c1.y + c2.y * sec, S2L(D.b) * c1.z + c2.z * sec);
                            alpha = GameBlend(col, under, alpha);        // the game blends into its square-root G-buffer
                            o.px[y * o.w + x] = new Color32(L2S(col.x), L2S(col.y), L2S(col.z), B(alpha));
                        }
                    o.Save(look.baseTex); c.written.Add(look.baseTex);
                }
                // roughness and metal: texture x Scale + Bias (the engine's flat textures are numbers)
                float rc = ConstantOf(c.Game(m, "RoughnessTexture")), mc = ConstantOf(c.Game(m, "MetalnessTexture"));
                look.roughness = Mathf.Clamp01((rc < 0f ? 0.5f : rc) * F(p, "RoughnessScale", 1f) + F(p, "RoughnessBias", 0f));
                look.metallic = Mathf.Clamp01((mc < 0f ? 0f : mc) * F(p, "MetalnessScale", 1f) + F(p, "MetalnessBias", 0f));
                look.normalTex = NormalMap(c, name, c.File(m, "NormalTexture"), F(p, "NormalAlpha", 1f), null, 0f);
            }
            else if (tmpl == "mesh_decal.mt")
            {
                // tattoos, prints, stickers (ps_15a6d649ee1138cb, read 2026-12-04): blended onto what is below, not cut out
                //   colour = DiffuseTexture.rgb x DiffuseColor
                //   alpha  = DiffuseAlpha x saturate(k (D.a - 0.5) + 0.5)^2 x (1 - SecondaryMaskInfluence x SecondaryMask.r),
                //            k = tan(AlphaMaskContrast pi/4 + pi/4)
                // (as a cutout at 0.5 a dark-ink tattoo came out as a solid black shape)
                look.blend = true;
                Img d = Img.Load(c.File(m, "DiffuseTexture")), sm = Img.Load(c.File(m, "SecondaryMask"));
                if (d == null) { look.draw = false; return look; }
                look.baseTex = Out(c, name, "_base");
                if (Needs(c, look.baseTex))
                {
                    Vector3 dc = p["DiffuseColor"] != null && p["DiffuseColor"].Type == JTokenType.Object ? LinearColor(p["DiffuseColor"]) : Vector3.one;
                    float da = F(p, "DiffuseAlpha", 1f), smi = F(p, "SecondaryMaskInfluence", 0f), sms = F(p, "SecondaryMaskUVScale", 1f);
                    float k = Mathf.Tan(F(p, "AlphaMaskContrast", 0f) * Mathf.PI / 4f + Mathf.PI / 4f);
                    Vector3 skinCol = Under(c);
                    Img o = Img.New(d.w, d.h);
                    for (int y = 0; y < o.h; y++)
                        for (int x = 0; x < o.w; x++)
                        {
                            Color32 D = d.px[y * d.w + x];
                            float a1 = Mathf.Clamp01(k * (D.a / 255f - 0.5f) + 0.5f);
                            float mask = sm != null ? sm.Wrap((x + 0.5f) / o.w * sms, (y + 0.5f) / o.h * sms).x : 0f;
                            float alpha = da * a1 * a1 * (1f - smi * mask);
                            Vector3 col = new Vector3(S2L(D.r) * dc.x, S2L(D.g) * dc.y, S2L(D.b) * dc.z);
                            alpha = GameBlend(col, skinCol, alpha);
                            o.px[y * o.w + x] = new Color32(L2S(col.x), L2S(col.y), L2S(col.z), B(alpha));
                        }
                    o.Save(look.baseTex); c.written.Add(look.baseTex);
                }
                // the decal's own placement on its UVs (rotation not followed)
                float sx = F(p, "UVScaleX", 1f), sy = F(p, "UVScaleY", 1f);
                if (sx != 1f || sy != 1f || F(p, "UVOffsetX", 0f) != 0f || F(p, "UVOffsetY", 0f) != 0f)
                    c.log.AppendLine("  material " + m["name"] + ": decal UV scale/offset not applied (" + sx + ", " + sy + ")");
                float rc = ConstantOf(c.Game(m, "RoughnessTexture"));
                look.roughness = Mathf.Clamp01((rc < 0f ? 0.5f : rc) * F(p, "RoughnessScale", 1f) + F(p, "RoughnessBias", 0f));
                look.normalTex = NormalMap(c, name, c.File(m, "NormalTexture"), F(p, "NormalAlpha", 1f), null, 0f);
            }
            else if (tmpl == "metal_base.remt")
            {
                JToken sc = p["BaseColorScale"];
                Vector4 scale = sc != null && sc.Type == JTokenType.Object ? new Vector4((float)sc["X"], (float)sc["Y"], (float)sc["Z"], (float)sc["W"]) : Vector4.one;
                float thr = F(p, "AlphaThreshold", 0f);
                // BaseColorScale.w is NOT part of the alpha (DXIL: the alpha test reads the colour texture's alpha only, dithered);
                // black nail polish is BaseColorScale (0,0,0,0) and was wrongly hidden as "below the alpha test"
                float lt = F(p, "LayerTile", 1f);
                look.tile = lt > 0f ? lt : 1f;
                string bc = c.File(m, "BaseColor");
                bool tinted = scale.x != 1f || scale.y != 1f || scale.z != 1f;
                look.cutout = thr > 0f; look.cutoff = Mathf.Clamp(thr, 0.01f, 0.99f);
                if (bc == null) look.color = new Color(scale.x, scale.y, scale.z, 1f).gamma;
                else if (!tinted) look.baseTex = bc;
                else
                {
                    look.baseTex = Out(c, name, "_base");
                    if (Needs(c, look.baseTex))
                    {
                        Img a = Img.Load(bc);
                        for (int i = 0; i < a.px.Length; i++)
                        {
                            Color32 s = a.px[i];
                            a.px[i] = new Color32(L2S(S2L(s.r) * scale.x), L2S(S2L(s.g) * scale.y), L2S(S2L(s.b) * scale.z), look.cutout ? s.a : (byte)255);
                        }
                        a.Save(look.baseTex); c.written.Add(look.baseTex);
                    }
                }
                float mk = F(p, "MetalnessScale", 1f), mb = F(p, "MetalnessBias", 0f), rk = F(p, "RoughnessScale", 1f), rb = F(p, "RoughnessBias", 0f);
                float mc = ConstantOf(c.Game(m, "Metalness")), rc = ConstantOf(c.Game(m, "Roughness"));
                string mf = mc < 0f ? c.File(m, "Metalness") : null, rf = rc < 0f ? c.File(m, "Roughness") : null;
                look.metallic = Mathf.Clamp01((mc < 0f ? 0f : mc) * mk + mb);
                look.roughness = Mathf.Clamp01((rc < 0f ? 0.5f : rc) * rk + rb);
                if (mf != null || rf != null)
                {
                    look.msTex = Out(c, name, "_ms");
                    if (Needs(c, look.msTex))
                    {
                        Img mi = Img.Load(mf), ri = Img.Load(rf);
                        Img o = Img.New((ri ?? mi).w, (ri ?? mi).h);
                        for (int y = 0; y < o.h; y++)
                            for (int x = 0; x < o.w; x++)
                            {
                                float u = (x + 0.5f) / o.w, v = (y + 0.5f) / o.h;
                                float metal = mi != null ? Mathf.Clamp01(mi.Near(u, v).r / 255f * mk + mb) : look.metallic;
                                float rough = ri != null ? Mathf.Clamp01(ri.Near(u, v).r / 255f * rk + rb) : look.roughness;
                                byte mv = B(metal);
                                o.px[y * o.w + x] = new Color32(mv, mv, mv, B(1f - rough));
                            }
                        o.Save(look.msTex); c.written.Add(look.msTex);
                    }
                }
                look.normalTex = NormalMap(c, name, c.File(m, "Normal"), F(p, "NormalStrength", 1f), null, 0f);
                float ev = F(p, "EmissiveEV", 0f);
                if (ev > 0f && p["EmissiveColor"] != null && p["EmissiveColor"].Type == JTokenType.Object)
                {
                    Vector3 e = LinearColor(p["EmissiveColor"]) * Mathf.Pow(2f, ev);
                    look.emission = new Color(e.x, e.y, e.z, 1f);
                }
            }
            else if (tmpl == "multilayered.mt")
            {
                look.baseTex = Out(c, name, "_base");
                look.msTex = Out(c, name, "_ms");
                look.normalTex = Out(c, name, "_normal");
                if (Needs(c, look.baseTex) || Needs(c, look.msTex) || Needs(c, look.normalTex))
                {
                    BakeLayers(c, m, look.baseTex, look.msTex, look.normalTex);
                    c.written.Add(look.baseTex); c.written.Add(look.msTex); c.written.Add(look.normalTex);
                }
            }
            else if (tmpl == "glass_onesided.mt" || tmpl == "glass.mt")
            {
                // APPROXIMATION (the shader is not decoded): a smooth surface in the glass's tint; see-through only when
                // the material says so (Opacity below 1)
                Vector3 tint = p["TintColor"] != null && p["TintColor"].Type == JTokenType.Object ? LinearColor(p["TintColor"]) : Vector3.one * 0.5f;
                float opacity = F(p, "Opacity", 1f);
                look.color = new Color(tint.x, tint.y, tint.z, 1f).gamma;
                look.color.a = Mathf.Clamp01(opacity);
                look.blend = opacity < 0.99f;
                look.roughness = Mathf.Clamp01(0.15f + F(p, "GlassRoughnessBias", 0f));
                look.metallic = Mathf.Clamp01(F(p, "SurfaceMetalness", 0f));
                look.normalTex = NormalMap(c, name, c.File(m, "Normal"), 1f, null, 0f);
            }
            else if (tmpl == "signages.mt")
            {
                // APPROXIMATION (the shader is not decoded): light-up pieces glow in their first colour
                Vector3 e = p["ColorOneStart"] != null && p["ColorOneStart"].Type == JTokenType.Object ? LinearColor(p["ColorOneStart"]) : Vector3.one;
                look.color = new Color(e.x, e.y, e.z, 1f).gamma * 0.2f; look.color.a = 1f;
                look.roughness = F(p, "Roughness", 0.3f);
                look.emission = F(p, "EmissiveEV", 0f) > 0f ? new Color(e.x, e.y, e.z, 1f) * 2f : Color.black;
            }
            else if (tmpl == "eye_shadow.mt") look.draw = false;
            else if (tmpl.StartsWith("eye"))
            {
                look.baseTex = c.File(m, "Albedo");
                look.roughness = 0.15f;
                look.normalTex = NormalMap(c, name, c.File(m, "Normal"), 1f, null, 0f);
            }
            else
            {
                look.baseTex = c.File(m, "Albedo") ?? c.File(m, "DiffuseTexture") ?? c.File(m, "BaseColor");
                c.log.AppendLine("  material " + m["name"] + ": no rule for " + m["template"] + ", using its plain colour texture");
            }
            return look;
        }

        // The hair profile's two gradients as a 256 x 2 strip: top row = the ID gradient, bottom row = root to tip
        // (entries interpolated on linear values, stored as an sRGB picture).
        static string HairRamp(Ctx c, JObject m, string name)
        {
            JToken hp = m["hair_profile"];
            string file = hp != null && hp["file"] != null && hp["file"].Type != JTokenType.Null ? c.source + "/" + (string)hp["file"] : null;
            if (file == null || !File.Exists(file)) return null;
            string path = Out(c, name, "_ramp");
            if (!Needs(c, path)) return path;
            JToken r = JObject.Parse(File.ReadAllText(file))["Data"]["RootChunk"];
            Img o = Img.New(256, 2);
            int row = 0;
            foreach (string key in new[] { "gradientEntriesID", "gradientEntriesRootToTip" })
            {
                var ents = new List<KeyValuePair<float, Vector3>>();
                if (r[key] != null && r[key].Type == JTokenType.Array)
                    foreach (JToken e in r[key]) ents.Add(new KeyValuePair<float, Vector3>(F(e, "value", 0f), LinearColor(e["color"])));
                ents.Sort((a, b) => a.Key.CompareTo(b.Key));
                for (int x = 0; x < 256; x++)
                {
                    float t = (x + 0.5f) / 256f;
                    Vector3 col = Vector3.one;
                    if (ents.Count > 0)
                    {
                        col = ents[0].Value;
                        for (int i = 0; i < ents.Count; i++)
                        {
                            if (t < ents[i].Key) break;
                            col = ents[i].Value;
                            if (i + 1 < ents.Count && ents[i + 1].Key > ents[i].Key)
                                col = Vector3.Lerp(ents[i].Value, ents[i + 1].Value, Mathf.Clamp01((t - ents[i].Key) / (ents[i + 1].Key - ents[i].Key)));
                        }
                    }
                    o.px[row * 256 + x] = new Color32(L2S(col.x), L2S(col.y), L2S(col.z), 255);
                }
                row++;
            }
            o.Save(path); c.written.Add(path);
            return path;
        }

        // The game blends decals into its G-buffer, which holds the SQUARE ROOT of the albedo: mixing there darkens more
        // than Unity's blend of linear colours (a 30% dark-ink tattoo on light skin: 35% darker in game, 27% in Unity).
        // The alpha is raised so that Unity's blend gives the game's result over the NPC's own skin colour.
        static float GameBlend(Vector3 d, Vector3 s, float a)
        {
            if (a <= 0f) return 0f;
            float num = 0f, den = 0f;
            for (int i = 0; i < 3; i++)
            {
                float t = a * Mathf.Sqrt(d[i]) + (1f - a) * Mathf.Sqrt(s[i]); t *= t;
                num += (t - s[i]) * (d[i] - s[i]); den += (d[i] - s[i]) * (d[i] - s[i]);
            }
            return den < 1e-6f ? a : Mathf.Clamp01(num / den);
        }

        // the colour a decal lies on: a print's garment (its part name starts with the garment's: "..._tank__basic_dec_samurai"
        // lies on "..._tank__basic"), else the skin (tattoos)
        static Vector3 Under(Ctx c)
        {
            string best = null;
            foreach (string pn in c.partColour.Keys)
                if (c.part != null && pn != c.part && c.part.StartsWith(pn) && (best == null || pn.Length > best.Length)) best = pn;
            if (best != null) { c.log.AppendLine("  decal " + c.part + " blended against " + best); return c.partColour[best]; }
            return SkinMean(c);
        }

        // a made material's mean colour (linear): its colour texture's mean times its colour
        static Vector3 MeanColour(Look l)
        {
            Color tint = l.color.linear;
            Vector3 res = new Vector3(tint.r, tint.g, tint.b);
            Img t = l.baseTex != null ? Img.Load(l.baseTex) : null;
            if (t == null) return res;
            Vector3 sum = Vector3.zero; int n = 0;
            for (int i = 0; i < t.px.Length; i += 13) { Color32 q = t.px[i]; if (q.a < 128) continue; sum += new Vector3(S2L(q.r), S2L(q.g), S2L(q.b)); n++; }
            return n == 0 ? res : Vector3.Scale(sum / n, res);
        }

        // the body skin's mean colour (linear, tint included): what decals are mostly laid on
        static Vector3 SkinMean(Ctx c)
        {
            if (c.skin.HasValue) return c.skin.Value;
            Vector3 res = new Vector3(0.35f, 0.25f, 0.2f);
            foreach (JObject part in (JArray)c.npc["parts"])
                foreach (JObject m in (JArray)part["materials"])
                {
                    if ((string)m["template"] != "skin.mt" || !((string)part["name"]).StartsWith("t0_")) continue;
                    Img a = Img.Load(c.File(m, "Albedo")), mask = Img.Load(c.File(m, "TintColorMask"));
                    if (a == null) continue;
                    JToken p = m["parameters"]; float scale = F(p, "TintScale", 0f);
                    Vector3 tint = p["TintColor"] != null && p["TintColor"].Type == JTokenType.Object ? LinearColor(p["TintColor"]) : Vector3.one;
                    Vector3 sum = Vector3.zero; int n = 0;
                    for (int i = 0; i < a.px.Length; i += 17)
                    {
                        Color32 q = a.px[i];
                        float f = scale * (mask != null ? mask.Near((i % a.w + 0.5f) / a.w, (i / a.w + 0.5f) / a.h).r / 255f : 1f);
                        var l = new Vector3(S2L(q.r), S2L(q.g), S2L(q.b));
                        sum += l + (Vector3.Scale(l, tint) - l) * f; n++;
                    }
                    res = sum / n;
                    c.skin = res;
                    return res;
                }
            c.skin = res;
            return res;
        }

        static Vector3 HairColour(Ctx c, JObject m)
        {
            JToken hp = m["hair_profile"];
            string file = hp != null && hp["file"] != null && hp["file"].Type != JTokenType.Null ? c.source + "/" + (string)hp["file"] : null;
            if (file == null || !File.Exists(file)) return new Vector3(0.02f, 0.018f, 0.015f);
            JToken r = JObject.Parse(File.ReadAllText(file))["Data"]["RootChunk"];
            Func<JToken, Vector3> mean = list =>
            {
                if (list == null || list.Type != JTokenType.Array || !list.Any()) return Vector3.one;
                Vector3 s = Vector3.zero; int n = 0;
                foreach (JToken e in list) { s += LinearColor(e["color"]); n++; }
                return s / n;
            };
            return Vector3.Scale(mean(r["gradientEntriesID"]), mean(r["gradientEntriesRootToTip"]));
        }

        // ---- multilayered.mt, as the game's pixel shader does it (ps_35da97564010ca03; docs/03-shader-recipes.md) ----
        //  - layers TOP-DOWN with the coverage that is left: w = min(left, alpha), left -= w; the base layer last, mask 1
        //  - alpha = saturate(lerp(1 - mb.a, mask, K)) x opacity, mb = the layer's microblend (tiled by mbTile),
        //    K = 1 / (1 - microblendContrast) (inferred)
        //  - colour += w x texture x lerp(1, colorScale, colourMask), colourMask = levels(roughness texture, the
        //    template's colorMaskLevelsIn/Out); roughness/metal += w x levels(texture, In, Out);
        //    levels(x, In, Out) = saturate(saturate(x In[0] + In[1]) Out[0] + Out[1])
        //  - normals: the layers' xy x normalStrength summed by w; the microblend's xy x microblendNormalStrength near
        //    each mask edge; detail = lerp(layers, microblend, amount), laid on the global normal (reoriented normal mapping)
        static float[] Pair(JToken t, float a, float b)
        {
            if (t != null && t.Type == JTokenType.Array && t.Count() >= 2) return new[] { (float)t[0], (float)t[1] };
            return new[] { a, b };
        }

        static float Levels(float x, float[] In, float[] Out)
        {
            return Mathf.Clamp01(Mathf.Clamp01(x * In[0] + In[1]) * Out[0] + Out[1]);
        }

        static void BakeLayers(Ctx c, JObject m, string basePath, string msPath, string normalPath)
        {
            var layers = (JArray)m["multilayer"]["layers"];
            JToken p = m["parameters"];
            var masks = new List<Img>();
            int size = 0;
            foreach (JToken L in layers)
            {
                Img mk = L["mask"] != null && L["mask"].Type != JTokenType.Null ? Img.Load(c.source + "/" + (string)L["mask"]) : null;
                masks.Add(mk);
                if (mk != null) size = Mathf.Max(size, mk.w);
            }
            Img global = Img.Load(c.File(m, "GlobalNormal"));
            if (global != null && IsFlat(global)) global = null;
            if (global != null) size = Mathf.Max(size, global.w);
            size = Mathf.Clamp(size, 1024, 2048);
            int n = size * size;
            var col = new float[n * 3]; var rough = new float[n]; var metal = new float[n];
            var nl = new float[n * 2]; var nmb = new float[n * 2]; var mbAmt = new float[n]; var alphaSum = new float[n];
            var left = new float[n];
            for (int i = 0; i < n; i++) left[i] = 1f;
            for (int li = layers.Count - 1; li >= 0; li--)
            {
                JToken L = layers[li];
                float op = F(L, "opacity", 1f);
                string tgame = (string)L["template"]["game"] ?? "";
                if (L["resolved"] == null || tgame.Contains("unused")) continue;
                if (li > 0 && (op <= 0f || masks[li] == null)) continue;
                float tile = F(L, "matTile", 1f) * F(L, "tilingMultiplier", 1f);
                float ou = F(L, "offsetU", 0f), ov = F(L, "offsetV", 0f);
                float mbt = F(L, "mbTile", 1f), mbou = F(L, "microblendOffsetU", 0f), mbov = F(L, "microblendOffsetV", 0f);
                float K = 1f / Mathf.Max(1f - F(L, "microblendContrast", 1f), 1e-3f), mbstr = F(L, "microblendNormalStrength", 0f);
                JToken res = L["resolved"];
                JToken cs = res["colorScale"];
                Vector3 scale = cs != null && cs.Type == JTokenType.Array && cs.Count() >= 3 ? new Vector3((float)cs[0], (float)cs[1], (float)cs[2]) : Vector3.one;
                // a metal/rough level pair of [0, 0] is a real [0, 0] (forces 0): reading it as "not set" made queen_14's
                // white silk skirt metallic, but in game (user's screenshot, 2026-12-04) it is matte cream fabric
                float[] rin = Pair(res["roughLevelsIn"], 1f, 0f), rout = Pair(res["roughLevelsOut"], 1f, 0f);
                float[] min = Pair(res["metalLevelsIn"], 1f, 0f), mout = Pair(res["metalLevelsOut"], 1f, 0f);
                float[] cmin = Pair(L["colorMaskLevelsIn"], 1f, 0f), cmout = Pair(L["colorMaskLevelsOut"], 1f, 0f);
                if (cmout[0] == 0f && cmout[1] == 0f) cmout = new[] { 0f, 1f };          // 'not set' = full tint (inferred)
                float ns = res["normalStrength"] != null && res["normalStrength"].Type != JTokenType.Null && res["normalStrength"].Type != JTokenType.Array ? (float)res["normalStrength"] : 1f;
                Func<string, Img> tex = key => L[key] != null && L[key]["file"] != null ? Img.Load(c.source + "/" + (string)L[key]["file"]) : null;
                Img ci = tex("colorTexture"), ri = tex("roughnessTexture"), mi = tex("metalnessTexture"), ni = tex("normalTexture"), mb = tex("microblend");
                Img mask = masks[li];
                for (int y = 0; y < size; y++)
                {
                    float v = (y + 0.5f) / size;
                    for (int x = 0; x < size; x++)
                    {
                        int i = y * size + x;
                        float u = (x + 0.5f) / size;
                        float mba = 1f, mbx = 0f, mby = 0f;
                        if (mb != null) { Vector4 s = mb.Wrap(u * mbt + mbou, v * mbt + mbov); mba = s.w; mbx = s.x * 2f - 1f; mby = s.y * 2f - 1f; }
                        float mk = li == 0 ? 1f : mask.Wrap(u, v).x;
                        float raw = Mathf.Clamp01((1f - mba) + K * (mk - (1f - mba)));
                        float alpha = raw * op;
                        // the microblend's normal: strongest at the mask's edge, where the layers above have not covered yet
                        float edge = Mathf.Sqrt(Mathf.Clamp01(1f - 2f * Mathf.Abs(raw - 0.5f))) * op;
                        float mbw = Mathf.Clamp01(edge - alphaSum[i]);
                        nmb[i * 2] += (mbx * mbstr - nmb[i * 2]) * mbw; nmb[i * 2 + 1] += (mby * mbstr - nmb[i * 2 + 1]) * mbw;
                        mbAmt[i] = Mathf.Max(mbAmt[i], Mathf.Abs(mbstr) * mbw);
                        alphaSum[i] += alpha;
                        float w = Mathf.Min(left[i], alpha);
                        left[i] -= w;
                        if (w <= 0f) continue;
                        float tu = u * tile + ou, tv = v * tile + ov;
                        float r = ri != null ? ri.Wrap(tu, tv).x : 0.5f;
                        float cm = Levels(r, cmin, cmout);
                        Vector4 d = ci != null ? ci.Wrap(tu, tv) : Vector4.one;
                        float dr = ci != null ? Mathf.GammaToLinearSpace(d.x) : 1f, dg = ci != null ? Mathf.GammaToLinearSpace(d.y) : 1f, db = ci != null ? Mathf.GammaToLinearSpace(d.z) : 1f;
                        col[i * 3] += w * dr * (1f + cm * (scale.x - 1f)); col[i * 3 + 1] += w * dg * (1f + cm * (scale.y - 1f)); col[i * 3 + 2] += w * db * (1f + cm * (scale.z - 1f));
                        rough[i] += w * Levels(r, rin, rout);
                        metal[i] += w * Levels(mi != null ? mi.Wrap(tu, tv).x : 0f, min, mout);
                        if (ni != null) { Vector4 t = ni.Wrap(tu, tv); nl[i * 2] += w * (t.x * 2f - 1f) * ns; nl[i * 2 + 1] += w * (t.y * 2f - 1f) * ns; }
                    }
                }
            }
            JToken gs = p["GlobalNormalUVScale"], gb = p["GlobalNormalUVBias"];
            float gsx = gs != null && gs.Type == JTokenType.Object ? (float)gs["X"] : 1f, gsy = gs != null && gs.Type == JTokenType.Object ? (float)gs["Y"] : 1f;
            float gbx = gb != null && gb.Type == JTokenType.Object ? (float)gb["X"] : 0f, gby = gb != null && gb.Type == JTokenType.Object ? (float)gb["Y"] : 0f;
            if (gsx == 0f) gsx = 1f; if (gsy == 0f) gsy = 1f;
            float inten = F(p, "GlobalNormalIntensity", 1f);
            Img ob = Img.New(size, size), oms = Img.New(size, size), on = Img.New(size, size);
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    int i = y * size + x;
                    ob.px[i] = new Color32(L2S(col[i * 3]), L2S(col[i * 3 + 1]), L2S(col[i * 3 + 2]), 255);
                    byte mv = B(metal[i]);
                    oms.px[i] = new Color32(mv, mv, mv, B(1f - rough[i]));
                    // detail normal = lerp(layers, microblend, amount)
                    float ax = nl[i * 2], ay = nl[i * 2 + 1], az = Mathf.Sqrt(Mathf.Clamp01(1f - ax * ax - ay * ay));
                    float bx = nmb[i * 2], by = nmb[i * 2 + 1], bz = Mathf.Sqrt(Mathf.Clamp01(1f - bx * bx - by * by));
                    var det = new Vector3(ax + (bx - ax) * mbAmt[i], ay + (by - ay) * mbAmt[i], az + (bz - az) * mbAmt[i]);
                    Vector3 g = Vector3.forward;
                    if (global != null)
                    {
                        Vector4 t = global.Wrap((x + 0.5f) / size * gsx + gbx, (y + 0.5f) / size * gsy + gby);
                        float gx = t.x * 2f - 1f, gy = t.y * 2f - 1f, gz = Mathf.Sqrt(Mathf.Clamp01(1f - gx * gx - gy * gy));
                        g = new Vector3(gx * inten, gy * inten, 1f + inten * (gz - 1f)).normalized;
                    }
                    // reoriented normal mapping: the detail laid on the global normal
                    var tt = new Vector3(g.x, g.y, g.z + 1f); var uu = new Vector3(-det.x, -det.y, det.z);
                    on.px[i] = Encode(tt * Vector3.Dot(tt, uu) - uu * tt.z);
                }
            ob.Save(basePath); oms.Save(msPath); on.Save(normalPath);
        }
    }
}
