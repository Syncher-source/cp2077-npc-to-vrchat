// Visemes, blinking and a few expressions as blend shapes of the Face mesh, baked from the game's facial pose library
// (source/face_poses.json, from the head's .facialsetup: named poses such as jaw_mid_open or lips_l_funnel, each a
// list of bone offsets for the 344-bone face rig). The game mixes those poses at run time; VRChat wants blend shapes:
// each shape here is a recipe of poses, applied to the bones, and the difference of the skinned mesh is kept.
// The face bones stay in the avatar (the jaw, the eyes and the hair still use the skeleton).
//
// A pose offset is additive in the bone's local space: rotation = rest x offset, position = rest + offset.
// The recipes are OURS (the game has no visemes: its lip sync drives the poses from audio analysis): tune them here.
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
    public static class FaceShapes
    {
        // VRChat's fifteen visemes, in the order the avatar descriptor lists them
        public static readonly string[] Visemes =
        {
            "vrc.v_sil", "vrc.v_pp", "vrc.v_ff", "vrc.v_th", "vrc.v_dd", "vrc.v_kk", "vrc.v_ch", "vrc.v_ss",
            "vrc.v_nn", "vrc.v_rr", "vrc.v_aa", "vrc.v_e", "vrc.v_ih", "vrc.v_oh", "vrc.v_ou"
        };
        public const string Blink = "Blink", LookUp = "LookUp", LookDown = "LookDown";

        // shape -> pose, weight, pose, weight... A pose name with {s} stands for its left and right pose (l, r).
        static readonly Dictionary<string, object[]> Recipes = new Dictionary<string, object[]>
        {
            { "vrc.v_sil", new object[] { } },
            { "vrc.v_pp", new object[] { "lips_together_up", 1f, "lips_together_dn", 1f, "lips_suck_up", 0.4f, "lips_suck_dn", 0.4f } },      // lips pressed
            { "vrc.v_ff", new object[] { "jaw_mid_open", 0.15f, "lips_{s}_lower_raise", 0.7f, "lips_suck_dn", 0.6f, "lips_apart_up", 0.3f } },
            { "vrc.v_th", new object[] { "jaw_mid_open", 0.35f, "lips_apart_up", 0.5f, "lips_apart_dn", 0.5f, "tongue_mid_fwd", 0.5f, "tongue_mid_lift", 0.3f } },
            { "vrc.v_dd", new object[] { "jaw_mid_open", 0.3f, "lips_apart_up", 0.6f, "lips_apart_dn", 0.6f, "tongue_mid_tip_up", 0.9f } },
            { "vrc.v_kk", new object[] { "jaw_mid_open", 0.4f, "lips_apart_up", 0.5f, "lips_apart_dn", 0.5f, "tongue_mid_base_up", 0.9f } },
            { "vrc.v_ch", new object[] { "jaw_mid_open", 0.25f, "lips_{s}_funnel", 0.7f, "lips_apart_up", 0.5f, "lips_apart_dn", 0.5f } },
            { "vrc.v_ss", new object[] { "jaw_mid_open", 0.12f, "lips_{s}_corner_wide", 0.6f, "lips_apart_up", 0.6f, "lips_apart_dn", 0.6f } },
            { "vrc.v_nn", new object[] { "jaw_mid_open", 0.2f, "lips_apart_up", 0.4f, "lips_apart_dn", 0.4f, "tongue_mid_tip_up", 0.7f } },
            { "vrc.v_rr", new object[] { "jaw_mid_open", 0.25f, "lips_{s}_purse", 0.45f, "lips_{s}_funnel", 0.35f, "lips_apart_up", 0.3f, "lips_apart_dn", 0.3f } },
            { "vrc.v_aa", new object[] { "jaw_mid_open", 1f, "lips_apart_up", 0.4f, "lips_apart_dn", 0.5f } },
            { "vrc.v_e", new object[] { "jaw_mid_open", 0.45f, "lips_{s}_corner_wide", 0.7f, "lips_apart_up", 0.5f, "lips_apart_dn", 0.5f } },
            { "vrc.v_ih", new object[] { "jaw_mid_open", 0.3f, "lips_{s}_corner_wide", 0.45f, "lips_apart_up", 0.5f, "lips_apart_dn", 0.5f } },
            { "vrc.v_oh", new object[] { "jaw_mid_open", 0.65f, "lips_{s}_funnel", 0.9f } },
            { "vrc.v_ou", new object[] { "jaw_mid_open", 0.3f, "lips_{s}_purse", 0.9f, "lips_{s}_funnel", 0.3f } },
            { Blink, new object[] { "eye_{s}_blink", 1f } },
            { "Blink_L", new object[] { "eye_l_blink", 1f } },
            { "Blink_R", new object[] { "eye_r_blink", 1f } },
            // the lids following the gaze; the eyeballs themselves are turned by VRChat's eye look
            { LookUp, new object[] { "eye_{s}_dir_up", 1f } },
            { LookDown, new object[] { "eye_{s}_dir_dn", 1f } },
            { "Smile", new object[] { "lips_{s}_corner_up", 1f, "lips_{s}_pull", 0.4f, "eye_{s}_oculi_squint_outer_lower", 0.4f } },
            { "Frown", new object[] { "lips_{s}_corner_dn", 1f, "eye_{s}_brows_lower", 0.6f } },
            { "BrowsUp", new object[] { "eye_{s}_brows_raise_in", 1f, "eye_{s}_brows_raise_out", 1f } },
            { "JawOpen", new object[] { "jaw_mid_open", 1f } },
        };

        // How far each viseme may open the mouth at 100%, in mm between the lips (upper and lower lip on the midline).
        // VRChat's lip sync reaches 100% on ordinary speech, so 100% must look like ordinary talking, not a shout.
        // Before these limits (rich_14): aa 29, oh 35, ch 22, ou 21 mm, more than the game's own jaw_mid_open (27).
        // A shape that opens more is scaled down as a whole (its shape kept). ESTIMATES of conversational speech: tune here.
        public static readonly Dictionary<string, float> MaxOpening = new Dictionary<string, float>
        {
            { "vrc.v_pp", 1f }, { "vrc.v_ff", 5f }, { "vrc.v_th", 8f }, { "vrc.v_dd", 8f }, { "vrc.v_kk", 9f },
            { "vrc.v_ch", 10f }, { "vrc.v_ss", 5f }, { "vrc.v_nn", 6f }, { "vrc.v_rr", 10f }, { "vrc.v_aa", 16f },
            { "vrc.v_e", 11f }, { "vrc.v_ih", 9f }, { "vrc.v_oh", 14f }, { "vrc.v_ou", 9f },
        };

        // The mouth's opening for a set of vertex offsets: the vertices on the midline just above and below the lips'
        // centre (between the game's lip_up_0 and lip_dn_0 bones); the 90th percentile of the upper ones going up plus
        // the lower ones going down, in mm.
        class Mouth
        {
            public List<int> up = new List<int>(), down = new List<int>();

            public static Mouth Find(SkinnedMeshRenderer face, Vector3[] restV)
            {
                Vector3 cu = Vector3.zero, cd = Vector3.zero; int nu = 0, nd = 0;
                foreach (Transform b in face.bones)
                {
                    Vector3 p = face.transform.InverseTransformPoint(b.position);
                    if (b.name.EndsWith("J_mug_lip_up_0_JNT")) { cu += p; nu++; }
                    if (b.name.EndsWith("J_mug_lip_dn_0_JNT")) { cd += p; nd++; }
                }
                if (nu == 0 || nd == 0) return null;
                Vector3 c = (cu / nu + cd / nd) * 0.5f;
                var m = new Mouth();
                for (int i = 0; i < restV.Length; i++)
                {
                    Vector3 d = restV[i] - c;
                    if (Mathf.Abs(d.x) > 0.008f || d.z < -0.005f) continue;          // the midline, the front of the face
                    if (d.y > 0f && d.y < 0.02f) m.up.Add(i);
                    else if (d.y <= 0f && d.y > -0.03f) m.down.Add(i);
                }
                return m.up.Count > 0 && m.down.Count > 0 ? m : null;
            }

            public float Opening(Vector3[] dv)
            {
                Func<IEnumerable<float>, float> p90 = l => { var a = l.OrderBy(x => x).ToList(); return a[(int)(a.Count * 0.9f)]; };
                return (p90(up.Select(i => dv[i].y)) + p90(down.Select(i => -dv[i].y))) * 1000f;
            }
        }

        // each viseme's mouth opening at 100% (mm), measured on the mesh as it is saved; empty when the lips are not found
        public static Dictionary<string, float> Openings(SkinnedMeshRenderer face)
        {
            var result = new Dictionary<string, float>();
            Mesh m = face.sharedMesh;
            Mouth mouth = Mouth.Find(face, m.vertices);
            if (mouth == null) return result;
            var dv = new Vector3[m.vertexCount];
            foreach (string v in Visemes)
            {
                int i = m.GetBlendShapeIndex(v);
                if (i < 0) continue;
                m.GetBlendShapeFrameVertices(i, 0, dv, null, null);
                result[v] = mouth.Opening(dv);
            }
            return result;
        }

        // VR test 2026-12-05 (closed lid with white glare and a dark band): the skin the blink unfolds out of the crease
        // is never seen in the game, and the normal map there is stretched streaks. UV3.x = how much CP2077/Skin fades
        // its base normal to flat: 1 where the blink moves the skin 2 mm or more, 0 below 0.5 mm.
        public const float LidFadeFromMm = 0.5f, LidFadeFullMm = 2f;      // 4 mm left a glossy ring at the top of the lid

        static string LidFadeMask(SkinnedMeshRenderer face)
        {
            Mesh m = face.sharedMesh;
            int bi = m.GetBlendShapeIndex(Blink);
            if (bi < 0) return "no lid fade (no Blink)";
            var dv = new Vector3[m.vertexCount];
            m.GetBlendShapeFrameVertices(bi, 0, dv, null, null);
            var mats = face.sharedMaterials;
            var skin = new bool[m.vertexCount];
            for (int s = 0; s < m.subMeshCount && s < mats.Length; s++)
                if (mats[s] != null && mats[s].shader != null && mats[s].shader.name == "CP2077/Skin")
                    foreach (int i in m.GetTriangles(s)) skin[i] = true;
            var fade = new List<Vector2>(m.vertexCount);
            int full = 0;
            for (int i = 0; i < m.vertexCount; i++)
            {
                float f = skin[i] ? Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(LidFadeFromMm, LidFadeFullMm, dv[i].magnitude * 1000f)) : 0f;
                if (f > 0.99f) full++;
                fade.Add(new Vector2(f, 0f));
            }
            m.SetUVs(3, fade);
            return "lid normal fade on " + full + " skin vertices (UV3)";
        }

        // the eye's turn in a facial pose (degrees), 0 if the pose does not turn it
        static float EyeAngle(JObject poses, string poseName)
        {
            var pose = poses[poseName] as JObject;
            if (pose == null) return 0f;
            var pb = (JArray)pose["bones"]; var q = (JArray)pose["q"];
            for (int i = 0; i < pb.Count; i++)
                if ((string)pb[i] == "l_J_eye_JNT" || (string)pb[i] == "r_J_eye_JNT")
                    return 2f * Mathf.Acos(Mathf.Min(1f, Mathf.Abs((float)q[i * 4 + 3]))) * Mathf.Rad2Deg;
            return 0f;
        }

        // the most any vertex moves in a blend shape (m)
        public static float Travel(Mesh m, string shape)
        {
            int i = m.GetBlendShapeIndex(shape);
            if (i < 0) return 0f;
            var dv = new Vector3[m.vertexCount];
            m.GetBlendShapeFrameVertices(i, m.GetBlendShapeFrameCount(i) - 1, dv, null, null);
            return dv.Max(v => v.magnitude);
        }

        public static SkinnedMeshRenderer Face(GameObject go)
        {
            return go.GetComponentsInChildren<SkinnedMeshRenderer>(true).FirstOrDefault(r => r.name == Assembler.FaceName && r.sharedMesh != null);
        }

        // each viseme's mouth opening (mm) as baked, kept for the report: after the face bones are removed the lips
        // can no longer be found from them
        public static Dictionary<string, float> LastOpenings = new Dictionary<string, float>();

        // Adds the blend shapes to the Face mesh asset. Returns how many were made.
        public static int Build(GameObject go, JObject spec, string dir, StringBuilder log)
        {
            SkinnedMeshRenderer face = Face(go);
            string file = spec["face_poses"] != null && spec["face_poses"].Type == JTokenType.String ? dir + "/source/" + (string)spec["face_poses"] : null;
            if (face == null || file == null || !File.Exists(file))
            {
                log.AppendLine("  face shapes: none (" + (face == null ? "no Face mesh" : "no facial pose library") + ")");
                return 0;
            }
            var poses = (JObject)JObject.Parse(File.ReadAllText(file))["poses"];
            var bones = new Dictionary<string, Transform>();
            foreach (Transform t in go.GetComponentsInChildren<Transform>(true)) if (!bones.ContainsKey(t.name)) bones[t.name] = t;
            var eyes = new HashSet<string> { "l_J_eye_JNT", "r_J_eye_JNT", "l_J_eye_pupil_JNT", "r_J_eye_pupil_JNT" };

            Mesh mesh = face.sharedMesh;
            var baked = new Mesh();
            face.BakeMesh(baked, true);
            Vector3[] restV = baked.vertices, restN = baked.normals;
            // tangents too (VR test 2026-12-05): without tangent deltas a closing lid turns ~90 degrees while its
            // tangent frame stays put, so the skin's normal map lights it wrongly (white glare, dark patches)
            Vector4[] restT = baked.tangents;
            bool hasT = restT != null && restT.Length == restV.Length;
            var rest = new Dictionary<Transform, KeyValuePair<Vector3, Quaternion>>();
            Mouth mouth = Mouth.Find(face, restV);
            var openings = new List<string>();
            int made = 0;
            var missing = new HashSet<string>();
            var weak = new List<string>();
            var gazeNotes = new List<string>();
            try
            {
                foreach (var recipe in Recipes)
                {
                    // the recipe's poses summed per bone
                    var rot = new Dictionary<Transform, Quaternion>(); var pos = new Dictionary<Transform, Vector3>();
                    object[] r = recipe.Value;
                    // VR test 2026-12-05 (blink "stuck half open, then snaps open"): the game's dir_dn / dir_up lid poses
                    // go with a 30 / 21 degree gaze, but VRChat's eye look turns the eyes 14 / 10 degrees and applies
                    // the lid shape in full: every downward glance closed the lid like a blink. Bake them for the
                    // descriptor's angle instead (the fraction = descriptor angle / the pose's own eye angle).
                    float gaze = 1f;
                    if (recipe.Key == LookUp || recipe.Key == LookDown)
                    {
                        float poseDeg = EyeAngle(poses, ((string)r[0]).Replace("{s}", "l"));
                        float want = recipe.Key == LookDown ? AvatarBuilder.EyeDownDeg : AvatarBuilder.EyeUpDeg;
                        if (poseDeg > 1f) gaze = Mathf.Clamp01(want / poseDeg);
                        gazeNotes.Add(recipe.Key + " " + want.ToString("F0") + "/" + poseDeg.ToString("F0") + " deg");
                    }
                    for (int k = 0; k + 1 < r.Length; k += 2)
                    {
                        string pattern = (string)r[k]; float w = (float)r[k + 1] * gaze;
                        foreach (string name in pattern.Contains("{s}") ? new[] { pattern.Replace("{s}", "l"), pattern.Replace("{s}", "r") } : new[] { pattern })
                        {
                            var pose = poses[name] as JObject;
                            if (pose == null) { missing.Add(name); continue; }
                            var pb = (JArray)pose["bones"]; var q = (JArray)pose["q"]; var tr = (JArray)pose["t"];
                            for (int i = 0; i < pb.Count; i++)
                            {
                                string bn = (string)pb[i];
                                Transform b;
                                if (!bones.TryGetValue(bn, out b)) continue;
                                if (eyes.Contains(bn) && (recipe.Key == LookUp || recipe.Key == LookDown)) continue;
                                // game space -> Unity: Y and Z swapped (a mirror)
                                var dq = new Quaternion(-(float)q[i * 4], -(float)q[i * 4 + 2], -(float)q[i * 4 + 1], (float)q[i * 4 + 3]);
                                var dt = new Vector3((float)tr[i * 3], (float)tr[i * 3 + 2], (float)tr[i * 3 + 1]);
                                Quaternion have; Vector3 hp;
                                rot[b] = (rot.TryGetValue(b, out have) ? have : Quaternion.identity) * Quaternion.SlerpUnclamped(Quaternion.identity, dq, w);
                                pos[b] = (pos.TryGetValue(b, out hp) ? hp : Vector3.zero) + dt * w;
                            }
                        }
                    }
                    foreach (var kv in rot)
                    {
                        Transform b = kv.Key;
                        if (!rest.ContainsKey(b)) rest[b] = new KeyValuePair<Vector3, Quaternion>(b.localPosition, b.localRotation);
                        b.localRotation = rest[b].Value * kv.Value;
                        b.localPosition = rest[b].Key + pos[b];
                    }
                    face.BakeMesh(baked, true);
                    Vector3[] v = baked.vertices, n = baked.normals;
                    var dv = new Vector3[v.Length]; var dn = new Vector3[v.Length];
                    Vector4[] t = hasT ? baked.tangents : null;
                    var dtan = hasT ? new Vector3[v.Length] : null;
                    float most = 0f;
                    for (int i = 0; i < v.Length; i++)
                    {
                        dv[i] = v[i] - restV[i]; dn[i] = n[i] - restN[i];
                        if (hasT) dtan[i] = (Vector3)t[i] - (Vector3)restT[i];
                        float m = dv[i].sqrMagnitude; if (m > most) most = m;
                    }
                    float limit;
                    if (mouth != null && MaxOpening.TryGetValue(recipe.Key, out limit))
                    {
                        float open = mouth.Opening(dv);
                        if (open > limit && open > 0.01f)
                        {
                            float k = limit / open;
                            for (int i = 0; i < dv.Length; i++) { dv[i] *= k; dn[i] *= k; if (hasT) dtan[i] *= k; }
                            openings.Add(recipe.Key.Replace("vrc.v_", "") + " " + open.ToString("F0") + ">" + limit.ToString("F0"));
                        }
                    }
                    mesh.AddBlendShapeFrame(recipe.Key, 100f, dv, dn, dtan);
                    made++;
                    if (r.Length > 0 && Mathf.Sqrt(most) < 0.0005f) weak.Add(recipe.Key);
                    foreach (var kv in rot) { kv.Key.localPosition = rest[kv.Key].Key; kv.Key.localRotation = rest[kv.Key].Value; }
                }
            }
            finally
            {
                foreach (var kv in rest) { kv.Key.localPosition = kv.Value.Key; kv.Key.localRotation = kv.Value.Value; }
                UnityEngine.Object.DestroyImmediate(baked);
            }
            string lid = LidFadeMask(face);
            EditorUtility.SetDirty(mesh);
            AssetDatabase.SaveAssets();
            LastOpenings = Openings(face);
            log.AppendLine("  face shapes: " + made + " blend shapes on " + face.name + " from " + poses.Count + " poses"
                + (missing.Count > 0 ? "; poses not in this face: " + string.Join(", ", missing.ToArray()) : "")
                + "; " + lid
                + (gazeNotes.Count > 0 ? "; lids baked for the eye-look angles: " + string.Join(", ", gazeNotes.ToArray()) : "")
                + (weak.Count > 0 ? "; shapes that move nothing: " + string.Join(", ", weak.ToArray()) : "")
                + (mouth == null ? "; LIPS NOT FOUND: visemes not limited" : openings.Count > 0 ? "; mouth opening limited (mm): " + string.Join(", ", openings.ToArray()) : ""));
            return made;
        }
    }
}
