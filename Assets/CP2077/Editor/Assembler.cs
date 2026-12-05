// Builds the character in Unity straight from WolvenKit's exports: no Blender, no FBX.
//   skeleton  = every bone the parts are skinned to + their ancestors; parents from the game's .rig files, rest
//               placement from the meshes' own bind matrices (so mesh and skeleton agree exactly)
//   meshes    = one SkinnedMeshRenderer per part; the submeshes the chunk mask hides are left out; all vertex data
//               kept: normals, tangents, both UV sets, vertex colours, up to 8 bone weights, the morph target
//   humanoid  = the skeleton turned from the game's A-pose into a T-pose, mapped with the game rig's bone names
// Input: Assets/CP2077/<npc>/source (npc.json, the parts' .glb files, the rigs' JSON), written by the Extractor.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using Unity.Collections;
using UnityEditor;
using UnityEngine;

namespace Cp2077
{
    public static class Assembler
    {
        // the game rig's names for Unity's humanoid bones (the same in every body type)
        public static readonly Dictionary<HumanBodyBones, string> HumanMap = BuildHumanMap();

        // Bones of the game rig that sit BETWEEN two humanoid bones. In VRChat such a bone never moves, and the rig
        // rules (creators.vrchat.com/avatars/rig-requirements, docs.vrchat.com/docs/full-body-tracking) want a plain
        // chain: Hips first under the Armature, no extra bones in the spine or the legs. They are removed when the
        // skeleton is built: their skin weights go to their parent, their children too.
        //   Spine3, Neck1   the game's spine is Spine, Spine1, Spine2, Spine3, Neck, Neck1: two more than a humanoid.
        //                   What stays (Spine, Chest = Spine1, UpperChest = Spine2, Neck) has the shape of ordinary
        //                   VRChat avatars: three short torso segments and a long one up to the neck
        //   Root            between the Armature and the Hips (no skin weights)
        //   Heel            between the Foot and the Toes
        //   InHand*         the palm bones between the Hand and each finger (the thumb's is Unity's thumb proximal: kept)
        public static readonly HashSet<string> Dissolve = new HashSet<string>
        {
            "Spine3", "Neck1", "Root", "LeftHeel", "RightHeel",
            "LeftInHandIndex", "LeftInHandMiddle", "LeftInHandRing", "LeftInHandPinky",
            "RightInHandIndex", "RightInHandMiddle", "RightInHandRing", "RightInHandPinky"
        };

        static Dictionary<HumanBodyBones, string> BuildHumanMap()
        {
            var m = new Dictionary<HumanBodyBones, string>
            {
                { HumanBodyBones.Hips, "Hips" }, { HumanBodyBones.Spine, "Spine" }, { HumanBodyBones.Chest, "Spine1" },
                { HumanBodyBones.UpperChest, "Spine2" }, { HumanBodyBones.Neck, "Neck" }, { HumanBodyBones.Head, "Head" },
                // The jaw is NOT mapped: a humanoid jaw is driven by the "Jaw Close" muscle, and VRChat's default animations
                // leave it at 0, which on this rig is 10 degrees open (measured): the mouth hung open in game and every
                // viseme opened on top of that. The face shapes move the jaw themselves.
                { HumanBodyBones.LeftEye, "l_J_eye_JNT" }, { HumanBodyBones.RightEye, "r_J_eye_JNT" },
            };
            foreach (string side in new[] { "Left", "Right" })
            {
                foreach (var kv in new[] { new[] { "Shoulder", "Shoulder" }, new[] { "UpperArm", "Arm" }, new[] { "LowerArm", "ForeArm" },
                    new[] { "Hand", "Hand" }, new[] { "UpperLeg", "UpLeg" }, new[] { "LowerLeg", "Leg" }, new[] { "Foot", "Foot" }, new[] { "Toes", "ToeBase" } })
                    m[(HumanBodyBones)Enum.Parse(typeof(HumanBodyBones), side + kv[0])] = side + kv[1];
                // fingers: the palm bones (InHand*) are not humanoid bones, except the thumb's, which is Unity's thumb proximal
                foreach (var f in new[] { new[] { "Index", "Index" }, new[] { "Middle", "Middle" }, new[] { "Ring", "Ring" }, new[] { "Little", "Pinky" } })
                {
                    m[(HumanBodyBones)Enum.Parse(typeof(HumanBodyBones), side + f[0] + "Proximal")] = side + "Hand" + f[1] + "1";
                    m[(HumanBodyBones)Enum.Parse(typeof(HumanBodyBones), side + f[0] + "Intermediate")] = side + "Hand" + f[1] + "2";
                    m[(HumanBodyBones)Enum.Parse(typeof(HumanBodyBones), side + f[0] + "Distal")] = side + "Hand" + f[1] + "3";
                }
                m[(HumanBodyBones)Enum.Parse(typeof(HumanBodyBones), side + "ThumbProximal")] = side + "InHandThumb";
                m[(HumanBodyBones)Enum.Parse(typeof(HumanBodyBones), side + "ThumbIntermediate")] = side + "HandThumb1";
                m[(HumanBodyBones)Enum.Parse(typeof(HumanBodyBones), side + "ThumbDistal")] = side + "HandThumb2";
            }
            return m;
        }

        static string Val(JToken t)
        {
            if (t == null) return null;
            if (t.Type == JTokenType.Object)
            {
                if (t["$value"] != null) return (string)t["$value"];
                if (t["DepotPath"] != null) return Val(t["DepotPath"]);
                return null;
            }
            return (string)t;
        }

        // materials: "part name|game material name" -> the material to use; null or absent = that submesh is not drawn
        public static GameObject Build(JObject spec, string assetDir, Dictionary<string, Material> materials, StringBuilder log)
        {
            string npc = (string)spec["npc"], source = assetDir + "/source";
            Func<string, string, Material> material = (part, name) =>
            {
                Material found;
                return materials.TryGetValue(part + "|" + name, out found) ? found : null;
            };
            // ---- the game's rigs: parents and local rest transforms ----
            var parentOf = new Dictionary<string, string>();
            var rigLocal = new Dictionary<string, Matrix4x4>();
            foreach (string rp in spec["rigs"].Select(t => source + "/" + (string)t))
            {
                JToken r = JObject.Parse(File.ReadAllText(rp))["Data"]["RootChunk"];
                var names = r["boneNames"].Select(Val).ToList();
                var parents = r["boneParentIndexes"].Select(t => (int)t).ToList();
                var tr = (JArray)r["boneTransforms"];
                for (int i = 0; i < names.Count; i++)
                {
                    if (parentOf.ContainsKey(names[i])) continue;
                    parentOf[names[i]] = parents[i] >= 0 ? names[parents[i]] : null;
                    if (tr != null && i < tr.Count)
                    {
                        // game space: X right, Y forward, Z up (right-handed) -> Unity: Y and Z swapped (a mirror)
                        JToken T = tr[i]["Translation"], R = tr[i]["Rotation"], S = tr[i]["Scale"];
                        var p = new Vector3((float)T["X"], (float)T["Z"], (float)T["Y"]);
                        var q = new Quaternion(-(float)R["i"], -(float)R["k"], -(float)R["j"], (float)R["r"]);
                        var s = S != null ? new Vector3((float)S["X"], (float)S["Z"], (float)S["Y"]) : Vector3.one;
                        rigLocal[names[i]] = Matrix4x4.TRS(p, q, s);
                    }
                }
            }

            // ---- the parts: bind matrices first (they place the skeleton) ----
            var parts = new List<PartData>();
            var bindWorld = new Dictionary<string, Matrix4x4>();
            float worstBind = 0f; string worstBindBone = "";
            foreach (JObject p in (JArray)spec["parts"])
            {
                var pd = new PartData { name = (string)p["name"], variant = (string)p["variant"] };
                pd.glb = Glb.Load(source + "/" + (string)p["glb"]);
                // the submeshes to draw and their materials: npc.json lists, per material, the submeshes left by the chunk mask
                pd.materialOf = new Dictionary<int, string>();
                foreach (JToken m in (JArray)p["materials"])
                    foreach (JToken i in m["submeshes"]) pd.materialOf[(int)i] = (string)m["name"];
                var skin = pd.glb.Json["skins"] != null ? (JObject)pd.glb.Json["skins"][0] : null;
                if (skin == null) { log.AppendLine("  " + pd.name + ": no skin, skipped"); continue; }
                var nodes = (JArray)pd.glb.Json["nodes"];
                pd.joints = skin["joints"].Select(j => (string)nodes[(int)j]["name"]).ToList();
                int comps;
                float[] ibm = pd.glb.Floats((int)skin["inverseBindMatrices"], out comps);
                pd.bindposes = new Matrix4x4[pd.joints.Count];
                for (int i = 0; i < pd.joints.Count; i++)
                {
                    pd.bindposes[i] = GltfSpace.Matrix(ibm, i * 16);
                    Matrix4x4 w = pd.bindposes[i].inverse;
                    Matrix4x4 seen;
                    if (bindWorld.TryGetValue(pd.joints[i], out seen))
                    {
                        float d = ((Vector3)seen.GetColumn(3) - (Vector3)w.GetColumn(3)).magnitude;
                        if (d > worstBind) { worstBind = d; worstBindBone = pd.joints[i] + " in " + pd.name; }
                    }
                    else bindWorld[pd.joints[i]] = w;
                }
                parts.Add(pd);
            }
            log.AppendLine("  bind pose: " + bindWorld.Count + " skinned bones; the parts disagree by at most " + (worstBind * 1000f).ToString("F2") + " mm (" + worstBindBone + ")");

            // ---- skeleton ----
            var root = new GameObject(npc);
            var armature = new GameObject("Armature").transform;
            armature.SetParent(root.transform, false);
            var bones = new Dictionary<string, Transform>();
            var world = new Dictionary<string, Matrix4x4>();
            float worstRig = 0f; string worstRigBone = "";
            Func<string, Matrix4x4> worldOf = null;
            worldOf = name =>
            {
                Matrix4x4 m;
                if (world.TryGetValue(name, out m)) return m;
                string par; parentOf.TryGetValue(name, out par);
                Matrix4x4 fromRig = Matrix4x4.identity; bool hasRig = rigLocal.ContainsKey(name);
                if (hasRig) fromRig = (par != null ? worldOf(par) : Matrix4x4.identity) * rigLocal[name];
                if (bindWorld.TryGetValue(name, out m))
                {
                    if (hasRig)
                    {
                        float d = ((Vector3)fromRig.GetColumn(3) - (Vector3)m.GetColumn(3)).magnitude;
                        if (d > worstRig) { worstRig = d; worstRigBone = name; }
                    }
                }
                else m = fromRig;     // an ancestor no mesh is skinned to: placed by the rig's rest transform
                world[name] = m;
                return m;
            };
            var wanted = new HashSet<string>();
            foreach (string b in bindWorld.Keys)
                for (string n = b; n != null && wanted.Add(n);) parentOf.TryGetValue(n, out n);
            // the nearest bone that stays: itself, or its first ancestor that is not dissolved
            Func<string, string> kept = name =>
            {
                string n = name;
                while (n != null && Dissolve.Contains(n)) { string up; n = parentOf.TryGetValue(n, out up) ? up : null; }
                return n;
            };
            // a bone with skin weights needs a parent to take them; one without (Root) can simply go
            var dissolved = wanted.Where(n => Dissolve.Contains(n) && (kept(n) != null || !bindWorld.ContainsKey(n))).ToList();
            foreach (string n in wanted) worldOf(n);              // every bone placed while the game's hierarchy is whole
            foreach (string n in dissolved) wanted.Remove(n);
            foreach (string n in wanted)
            {
                var t = new GameObject(n).transform;
                Matrix4x4 m = worldOf(n);
                t.position = m.GetColumn(3);
                t.rotation = Quaternion.LookRotation(m.GetColumn(2), m.GetColumn(1));
                bones[n] = t;
            }
            var orphans = new List<string>();
            foreach (string n in wanted)
            {
                string par; parentOf.TryGetValue(n, out par);
                if (par == null && !parentOf.ContainsKey(n)) orphans.Add(n);
                if (dissolved.Contains(par)) par = kept(par);
                bones[n].SetParent(par != null ? bones[par] : armature, true);
            }
            if (dissolved.Count > 0) log.AppendLine("  removed from the skeleton (weights to the parent): " + string.Join(", ", dissolved.Select(d => d + " -> " + (kept(d) ?? "Armature")).ToArray()));
            // VRChat's IK takes the FIRST child of a bone as the next one of the limb: the humanoid bones go before the
            // twist and muscle helpers (set in reverse, so the spine's next bone ends up first, then the limbs)
            var order = new[] { HumanBodyBones.Hips, HumanBodyBones.Spine, HumanBodyBones.Chest, HumanBodyBones.UpperChest, HumanBodyBones.Neck, HumanBodyBones.Head }
                .Concat(Enum.GetValues(typeof(HumanBodyBones)).Cast<HumanBodyBones>()).Distinct().ToList();
            for (int i = order.Count - 1; i >= 0; i--)
            {
                string bn; Transform bt;
                if (HumanMap.TryGetValue(order[i], out bn) && bones.TryGetValue(bn, out bt)) bt.SetAsFirstSibling();
            }
            log.AppendLine("  skeleton: " + bones.Count + " bones (" + bones.Keys.Count(k => !bindWorld.ContainsKey(k)) + " unskinned ancestors); rig rest vs bind pose differ by at most "
                + (worstRig * 1000f).ToString("F1") + " mm (" + worstRigBone + ")" + (orphans.Count > 0 ? "; in no rig: " + string.Join(",", orphans.Take(8).ToArray()) : ""));

            // ---- meshes ----
            Directory.CreateDirectory(assetDir + "/meshes");
            Transform hips; bones.TryGetValue("Hips", out hips);
            int tris = 0, verts = 0, drawn = 0;
            log.AppendLine("  bone frames set the VRChat way: " + OrientBodyBones(bones));

            // The face's parts (head, eyes and lashes, teeth and tongue, eyebrows, beard, makeup) become ONE mesh, "Face":
            // VRChat drives visemes and blinking on a single renderer, and teeth, lashes and beard must move with them.
            var groups = new List<KeyValuePair<string, List<PartData>>>();
            foreach (PartData pd in parts)
            {
                string gname = IsFacePart(pd.name) ? FaceName : pd.name;
                var g = groups.FirstOrDefault(x => x.Key == gname);
                if (g.Value == null) { g = new KeyValuePair<string, List<PartData>>(gname, new List<PartData>()); groups.Add(g); }
                g.Value.Add(pd);
            }
            foreach (var group in groups)
            {
                // bound to the skeleton as it stands now (the first part's placement of each bone): every part
                // rests exactly as authored, even where two parts place a bone slightly differently.
                // A dissolved bone's weights go to the bone that takes its place.
                var joints = new List<string>();
                foreach (PartData pd in group.Value)
                {
                    pd.remap = new int[pd.joints.Count];
                    for (int i = 0; i < pd.joints.Count; i++)
                    {
                        string j = dissolved.Contains(pd.joints[i]) ? kept(pd.joints[i]) : pd.joints[i];
                        int at = joints.IndexOf(j);
                        if (at < 0) { joints.Add(j); at = joints.Count - 1; }
                        pd.remap[i] = at;
                    }
                }
                var bindposes = new Matrix4x4[joints.Count];
                for (int i = 0; i < joints.Count; i++) bindposes[i] = bones[joints[i]].worldToLocalMatrix;
                var mats = new List<Material>();
                Mesh mesh = BuildMesh(group.Value, group.Key, bindposes, material, mats, log);
                if (mesh == null) continue;
                mesh.name = group.Key;
                mesh = SaveAsset(mesh, assetDir + "/meshes/" + group.Key + ".asset");
                var go = new GameObject(group.Key);
                go.transform.SetParent(root.transform, false);
                var smr = go.AddComponent<SkinnedMeshRenderer>();
                smr.sharedMesh = mesh;
                smr.bones = joints.Select(j => bones[j]).ToArray();
                smr.rootBone = hips != null ? hips : armature;
                smr.sharedMaterials = mats.ToArray();
                smr.updateWhenOffscreen = false;
                // bounds in the root bone's space, from the bind pose, with room for movement
                var b = new Bounds(smr.rootBone.InverseTransformPoint(mesh.vertices[0]), Vector3.zero);
                foreach (Vector3 v in mesh.vertices) b.Encapsulate(smr.rootBone.InverseTransformPoint(v));
                b.Expand(0.3f);
                smr.localBounds = b;
                tris += mesh.triangles.Length / 3; verts += mesh.vertexCount; drawn++;
            }
            log.AppendLine("  meshes: " + drawn + " parts, " + verts + " vertices, " + tris + " triangles");

            // ---- humanoid ----
            TPose(bones);
            BuildHumanoid(root, assetDir, log);
            return root;
        }

        // The humanoid avatar from the skeleton as it stands (the T-pose). Called again after Prune: the avatar must
        // describe the bones that exist.
        public static void BuildHumanoid(GameObject root, string assetDir, StringBuilder log)
        {
            var bones = new Dictionary<string, Transform>();
            foreach (Transform t in root.GetComponentsInChildren<Transform>(true)) if (!bones.ContainsKey(t.name)) bones[t.name] = t;
            var animator = root.GetComponent<Animator>();
            if (animator == null) animator = root.AddComponent<Animator>();      // not ??: Unity's missing components are fake nulls
            var hd = new HumanDescription
            {
                upperArmTwist = 0.5f, lowerArmTwist = 0.5f, upperLegTwist = 0.5f, lowerLegTwist = 0.5f,
                armStretch = 0.05f, legStretch = 0.05f, feetSpacing = 0f, hasTranslationDoF = false
            };
            var human = new List<HumanBone>();
            foreach (var kv in HumanMap)
            {
                if (!bones.ContainsKey(kv.Value)) continue;
                var hb = new HumanBone { humanName = HumanTrait.BoneName[(int)kv.Key], boneName = kv.Value };
                hb.limit.useDefaultValues = true;
                human.Add(hb);
            }
            hd.human = human.ToArray();
            hd.skeleton = root.GetComponentsInChildren<Transform>(true).Select(t => new SkeletonBone
                { name = t.name, position = t.localPosition, rotation = t.localRotation, scale = t.localScale }).ToArray();
            Avatar avatar = UnityEngine.AvatarBuilder.BuildHumanAvatar(root, hd);
            avatar.name = root.name + "_humanoid";
            log.AppendLine("  humanoid: " + human.Count + " bones mapped, valid=" + avatar.isValid + " human=" + avatar.isHuman);
            avatar = SaveAsset(avatar, assetDir + "/" + root.name + "_humanoid.asset");
            animator.avatar = avatar;
            animator.applyRootMotion = true;
            AssetDatabase.SaveAssets();
        }

        // Bones VRChat never moves go, once the face shapes are baked: the face rig (270), the muscle and helper bones
        // (127). Nothing animates them in VRChat, so each stays fixed to its parent; the skin weighted to one is moved to
        // the nearest bone that stays, bound so that every vertex keeps its place: the avatar looks and bends the same.
        // Stay: the humanoid bones, the PhysBone chains (dyng_*), the forearm twist bones, the jaw (lip-sync fallback),
        // the upper-arm and thigh twist bones (to be driven later), and every ancestor of those.
        public static readonly string[] KeepAlso = { JawBone, "l_SHL_0_JNT", "l_SHL_1_JNT", "r_SHL_0_JNT", "r_SHL_1_JNT",
            "l_thigh_0_JNT", "l_thigh_1_JNT", "r_thigh_0_JNT", "r_thigh_1_JNT" };

        public static string Prune(GameObject root, StringBuilder log)
        {
            var animator = root.GetComponent<Animator>();
            var keep = new HashSet<Transform>();
            Action<Transform> keepUp = t => { for (; t != null && t != root.transform; t = t.parent) keep.Add(t); };
            for (int i = 0; i < (int)HumanBodyBones.LastBone; i++) { Transform t = animator.GetBoneTransform((HumanBodyBones)i); if (t != null) keepUp(t); }
            foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
                if (t.name.StartsWith("dyng_") || t.name.Contains("_Wrist_") || KeepAlso.Contains(t.name) || t.GetComponent<Renderer>() != null) keepUp(t);
            int before = root.GetComponentsInChildren<Transform>(true).Count(t => t != root.transform && t.GetComponent<Renderer>() == null);

            float worst = 0f; string worstWhere = "";
            var probe = new Mesh();
            // compared with every bone weight (the project's quality setting may skin with only the 4 strongest, and
            // merging weights changes which 4 those are)
            var skinQ = QualitySettings.skinWeights;
            QualitySettings.skinWeights = SkinWeights.Unlimited;
            foreach (SkinnedMeshRenderer smr in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                Mesh mesh = smr.sharedMesh;
                smr.BakeMesh(probe, true);
                Vector3[] beforeV = probe.vertices;
                Transform[] old = smr.bones;
                Matrix4x4[] oldBind = mesh.bindposes;
                var bonesNew = new List<Transform>(); var bindNew = new List<Matrix4x4>();
                var map = new int[old.Length];
                for (int i = 0; i < old.Length; i++)
                {
                    Transform b = old[i], k = b;
                    while (k != null && !keep.Contains(k)) k = k.parent;
                    if (k == null) k = root.transform;
                    int at = bonesNew.IndexOf(k);
                    if (at < 0)
                    {
                        // the kept bone's bind pose, from the removed one's: L = the fixed offset between them
                        Matrix4x4 bind = k == b ? oldBind[i] : (k.worldToLocalMatrix * b.localToWorldMatrix) * oldBind[i];
                        bonesNew.Add(k); bindNew.Add(bind); at = bonesNew.Count - 1;
                    }
                    map[i] = at;
                }
                if (bonesNew.Count == old.Length && bonesNew.SequenceEqual(old)) continue;
                var per = mesh.GetBonesPerVertex(); var w = mesh.GetAllBoneWeights();
                var newPer = new List<byte>(per.Length); var newW = new List<BoneWeight1>(w.Length);
                int idx = 0;
                var inf = new List<BoneWeight1>(8);
                for (int v = 0; v < per.Length; v++)
                {
                    inf.Clear();
                    for (int j = 0; j < per[v]; j++)
                    {
                        BoneWeight1 bw = w[idx + j];
                        int nb = map[bw.boneIndex];
                        int have = inf.FindIndex(x => x.boneIndex == nb);
                        if (have >= 0) inf[have] = new BoneWeight1 { boneIndex = nb, weight = inf[have].weight + bw.weight };
                        else inf.Add(new BoneWeight1 { boneIndex = nb, weight = bw.weight });
                    }
                    idx += per[v];
                    inf.Sort((a2, b2) => b2.weight.CompareTo(a2.weight));
                    newPer.Add((byte)inf.Count); newW.AddRange(inf);
                }
                var nPer = new Unity.Collections.NativeArray<byte>(newPer.ToArray(), Unity.Collections.Allocator.Temp);
                var nW = new Unity.Collections.NativeArray<BoneWeight1>(newW.ToArray(), Unity.Collections.Allocator.Temp);
                mesh.SetBoneWeights(nPer, nW);
                nPer.Dispose(); nW.Dispose();
                mesh.bindposes = bindNew.ToArray();
                smr.bones = bonesNew.ToArray();
                EditorUtility.SetDirty(mesh);
                // the same surface as before, vertex for vertex
                smr.BakeMesh(probe, true);
                Vector3[] afterV = probe.vertices;
                for (int i = 0; i < afterV.Length; i++)
                {
                    float d = (afterV[i] - beforeV[i]).magnitude;
                    if (d > worst) { worst = d; worstWhere = smr.name; }
                }
            }
            UnityEngine.Object.DestroyImmediate(probe);
            QualitySettings.skinWeights = skinQ;
            // the bones nobody uses any more
            var gone = root.GetComponentsInChildren<Transform>(true).Where(t => t != root.transform && !keep.Contains(t)).ToList();
            var goneSet = new HashSet<Transform>(gone);
            var tops = gone.Where(t => !goneSet.Contains(t.parent)).ToList();      // listed before anything is destroyed
            foreach (Transform t in tops) UnityEngine.Object.DestroyImmediate(t.gameObject);
            AssetDatabase.SaveAssets();
            int after = root.GetComponentsInChildren<Transform>(true).Count(t => t != root.transform && t.GetComponent<Renderer>() == null);
            string r = before + " -> " + after + " transforms; the surface moved by at most " + (worst * 1000f).ToString("F3") + " mm" + (worst > 0f ? " (" + worstWhere + ")" : "");
            log.AppendLine("  bones VRChat never moves removed (weights to the nearest bone that stays): " + r);
            return r;
        }

        // Writes an asset, keeping the file's identity when it already exists: CreateAsset over an existing file gives
        // it a new GUID, and the scene and prefab saved in the same run then point at a mesh that no longer exists
        // (the character looks fine until the editor reloads, then every mesh is missing).
        static T SaveAsset<T>(T fresh, string path) where T : UnityEngine.Object
        {
            T existing = AssetDatabase.LoadAssetAtPath<T>(path);
            if (existing == null) { AssetDatabase.CreateAsset(fresh, path); return fresh; }
            string name = fresh.name;
            EditorUtility.CopySerialized(fresh, existing);
            existing.name = name;
            EditorUtility.SetDirty(existing);
            UnityEngine.Object.DestroyImmediate(fresh);
            return existing;
        }

        // Every mesh gets the same bounds, taken in the T-pose: the box of the whole avatar around the hips, plus a margin
        // for any pose. The bounds were made in the game's A-pose, so after the T-pose the hands and fingers stuck out of
        // them, and Unity (and VRChat) dropped a mesh from the frame when its box left the view: a close look at a hand
        // showed nothing.
        public static string SetBounds(GameObject root, float margin, StringBuilder log)
        {
            var rs = root.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(r => r.sharedMesh != null).ToList();
            Transform hips = root.GetComponent<Animator>().GetBoneTransform(HumanBodyBones.Hips);
            var probe = new Mesh(); bool first = true; var box = new Bounds();
            foreach (var r in rs)
            {
                r.BakeMesh(probe, true);
                Matrix4x4 toHips = hips.worldToLocalMatrix * r.transform.localToWorldMatrix;
                foreach (Vector3 v in probe.vertices)
                {
                    Vector3 p = toHips.MultiplyPoint3x4(v);
                    if (first) { box = new Bounds(p, Vector3.zero); first = false; } else box.Encapsulate(p);
                }
            }
            UnityEngine.Object.DestroyImmediate(probe);
            box.Expand(margin * 2f);
            foreach (var r in rs) { r.rootBone = hips; r.localBounds = box; r.updateWhenOffscreen = false; EditorUtility.SetDirty(r); }
            string res = "size " + box.size.ToString("F2");
            log.AppendLine("  bounds of every mesh: the whole avatar in the T-pose + " + (margin * 100f).ToString("F0") + " cm, " + res);
            return res;
        }

        // Pieces lying on the skin (fashionware lines, tattoo and decal meshes) sat 0.1-0.2 mm above it, with their own
        // bone weights: in VR they flickered into the skin and, in some poses, sank up to 10 mm under it. A part whose
        // vertices nearly all lie on the skin now takes the skin's own weights (the nearest skin vertex's) and is lifted
        // to at least `lift` above it along the skin's normal, so it moves with the skin and stays in front of it.
        // Also printed decals lying on a garment (a T-shirt's print as its own mesh): they take the garment's weights and
        // are lifted by at least the material's VertexOffsetFactor (the game pushes them out that much), else they
        // clipped through the garment in game.
        public static string FollowSkin(GameObject root, JObject spec, float lift, StringBuilder log)
        {
            var all = root.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(r => r.sharedMesh != null).ToList();
            // each renderer's game shader templates and the decal offset its materials ask for
            var templates = new Dictionary<string, HashSet<string>>(); var offset = new Dictionary<string, float>();
            foreach (JObject part in (JArray)spec["parts"])
            {
                string rn = IsFacePart((string)part["name"]) ? FaceName : (string)part["name"];
                HashSet<string> t; if (!templates.TryGetValue(rn, out t)) templates[rn] = t = new HashSet<string>();
                foreach (JToken m in part["materials"])
                {
                    t.Add(((string)m["template"] ?? "").ToLowerInvariant());
                    JToken vo = m["parameters"] != null ? m["parameters"]["VertexOffsetFactor"] : null;
                    if (vo != null && (vo.Type == JTokenType.Float || vo.Type == JTokenType.Integer))
                    { float o; offset.TryGetValue(rn, out o); offset[rn] = Mathf.Max(o, (float)vo); }
                }
            }
            Func<SkinnedMeshRenderer, bool> isSkin = r => r.name == FaceName || (templates.ContainsKey(r.name) && templates[r.name].Contains("skin.mt"));
            Func<SkinnedMeshRenderer, bool> isDecal = r => templates.ContainsKey(r.name) && templates[r.name].Count > 0 && templates[r.name].All(t => t.StartsWith("mesh_decal"));
            var probe = new Mesh();
            var baked = new Dictionary<SkinnedMeshRenderer, KeyValuePair<Vector3[], Vector3[]>>();
            foreach (var r in all) { r.BakeMesh(probe, true); baked[r] = new KeyValuePair<Vector3[], Vector3[]>(probe.vertices, probe.normals); }
            var report = new List<string>();
            foreach (var r in all)
            {
                if (isSkin(r)) continue;
                bool decal = isDecal(r);
                var bases = all.Where(b => b != r && (decal ? !isDecal(b) : isSkin(b))).ToList();
                float reach = decal ? 0.006f : 0.003f;
                Vector3[] v = baked[r].Key;
                var nearB = new int[v.Length]; var nearJ = new int[v.Length]; int on = 0;
                for (int i = 0; i < v.Length; i++)
                {
                    nearB[i] = -1; float bd = reach * reach;
                    for (int b = 0; b < bases.Count; b++)
                    {
                        Vector3[] S = baked[bases[b]].Key;
                        for (int j = 0; j < S.Length; j++) { float d = (S[j] - v[i]).sqrMagnitude; if (d < bd) { bd = d; nearB[i] = b; nearJ[i] = j; } }
                    }
                    if (nearB[i] >= 0) on++;
                }
                if (on < v.Length * (decal ? 0.8f : 0.9f)) continue;          // not lying on a surface: a garment of its own
                // one surface only: the one under most of the piece (a tattoo near a skirt's hem must not follow the skirt)
                int dom = Enumerable.Range(0, bases.Count).OrderByDescending(bi => nearB.Count(x => x == bi)).First();
                {
                    Vector3[] S = baked[bases[dom]].Key;
                    for (int i = 0; i < v.Length; i++)
                    {
                        nearB[i] = -1; float bd = reach * reach * 4f;
                        for (int j = 0; j < S.Length; j++) { float d = (S[j] - v[i]).sqrMagnitude; if (d < bd) { bd = d; nearB[i] = dom; nearJ[i] = j; } }
                    }
                }
                float want = lift; float vo2; if (offset.TryGetValue(r.name, out vo2)) want = Mathf.Max(want, vo2);
                Mesh mesh = r.sharedMesh;
                var bones = r.bones.ToList(); var bind = mesh.bindposes.ToList();
                var oldPer = mesh.GetBonesPerVertex(); var oldW = mesh.GetAllBoneWeights();
                var finalPer = new byte[v.Length]; var finalW = new List<BoneWeight1>();
                Vector3[] mv = mesh.vertices; float raised = 0f; int oi = 0;
                var perCache = new Dictionary<SkinnedMeshRenderer, KeyValuePair<int[], Unity.Collections.NativeArray<BoneWeight1>>>();
                for (int i = 0; i < v.Length; i++)
                {
                    int b = nearB[i];
                    if (b < 0)
                    {
                        // nothing under it (an edge of the piece): keeps its own weights
                        for (int k = 0; k < oldPer[i]; k++) { var bw = oldW[oi + k]; finalW.Add(new BoneWeight1 { boneIndex = bones.IndexOf(r.bones[bw.boneIndex]), weight = bw.weight }); }
                        finalPer[i] = oldPer[i];
                    }
                    else
                    {
                        SkinnedMeshRenderer under = bases[b]; Mesh um = under.sharedMesh; int j = nearJ[i];
                        KeyValuePair<int[], Unity.Collections.NativeArray<BoneWeight1>> pw;
                        if (!perCache.TryGetValue(under, out pw))
                        {
                            var up = um.GetBonesPerVertex(); var starts = new int[up.Length]; int acc = 0;
                            for (int k = 0; k < up.Length; k++) { starts[k] = acc; acc += up[k]; }
                            pw = new KeyValuePair<int[], Unity.Collections.NativeArray<BoneWeight1>>(starts, um.GetAllBoneWeights());
                            perCache[under] = pw;
                        }
                        var uPer = um.GetBonesPerVertex();
                        for (int k = 0; k < uPer[j]; k++)
                        {
                            BoneWeight1 bw = pw.Value[pw.Key[j] + k];
                            Transform bt = under.bones[bw.boneIndex];
                            int at = bones.IndexOf(bt);
                            if (at < 0) { bones.Add(bt); bind.Add(um.bindposes[bw.boneIndex]); at = bones.Count - 1; }
                            else bind[at] = um.bindposes[bw.boneIndex];
                            finalW.Add(new BoneWeight1 { boneIndex = at, weight = bw.weight });
                        }
                        finalPer[i] = uPer[j];
                        Vector3 un = baked[under].Value[j];
                        float h = Vector3.Dot(v[i] - baked[under].Key[j], un);
                        if (h < want) { mv[i] += un * (want - h); raised = Mathf.Max(raised, want - h); }
                    }
                    oi += oldPer[i];
                }
                mesh.vertices = mv;
                var nPer = new Unity.Collections.NativeArray<byte>(finalPer, Unity.Collections.Allocator.Temp);
                var nW = new Unity.Collections.NativeArray<BoneWeight1>(finalW.ToArray(), Unity.Collections.Allocator.Temp);
                mesh.SetBoneWeights(nPer, nW);
                nPer.Dispose(); nW.Dispose();
                mesh.bindposes = bind.ToArray();
                r.bones = bones.ToArray();
                mesh.RecalculateBounds();
                EditorUtility.SetDirty(mesh);
                var underNames = Enumerable.Range(0, v.Length).Where(i => nearB[i] >= 0).Select(i => bases[nearB[i]].name).Distinct();
                report.Add(r.name + " on " + string.Join("+", underNames.ToArray()) + " (lifted up to " + (raised * 1000f).ToString("F1") + " mm)");
            }
            UnityEngine.Object.DestroyImmediate(probe);
            AssetDatabase.SaveAssets();
            string res = report.Count == 0 ? "none" : string.Join(", ", report.ToArray());
            log.AppendLine("  pieces lying on another surface now follow it: " + res);
            return res;
        }

        // The orientation (the local axes) of the hips, spine and leg bones, set the way Blender rigs have them and VRChat's
        // full-body IK expects: Y along the bone towards its child, Z forward (the foot and toes: Z up), no roll.
        // The game's own frames are mirrored on one side (its right thigh read 9 degrees in the SDK's "angle between
        // pelvis and thigh bones should be close to 180" test). Only the axes change: every bone keeps its place, its
        // children keep theirs, and the meshes are bound afterwards, so nothing moves.
        // Not touched: the neck and head (the face poses are offsets in their bones' parent space), arms and fingers.
        static string OrientBodyBones(Dictionary<string, Transform> bones)
        {
            var chain = new List<string[]>     // bone, the child it points to
            {
                new[] { "Hips", "Spine" }, new[] { "Spine", "Spine1" }, new[] { "Spine1", "Spine2" }, new[] { "Spine2", "Neck" },
            };
            foreach (string side in new[] { "Left", "Right" })
            {
                chain.Add(new[] { side + "UpLeg", side + "Leg" });
                chain.Add(new[] { side + "Leg", side + "Foot" });
                chain.Add(new[] { side + "Foot", side + "ToeBase" });
                chain.Add(new[] { side + "ToeBase", null });
            }
            int n = 0;
            foreach (string[] link in chain)
            {
                Transform b, child;
                if (!bones.TryGetValue(link[0], out b)) continue;
                Vector3 y;
                // the hips point straight up, whatever the lean of the spine above them ("ideally, the hip bone is pointing
                // straight up and the upper leg bones point straight down in the TPose": creators.vrchat.com rig requirements)
                if (link[0] == "Hips") y = Vector3.up;
                else if (link[1] != null && bones.TryGetValue(link[1], out child) && (child.position - b.position).sqrMagnitude > 1e-8f) y = (child.position - b.position).normalized;
                else if (b.parent != null) y = (b.position - b.parent.position).normalized;      // the toes: on from the foot
                else continue;
                bool flat = Mathf.Abs(y.y) < 0.7f;                  // foot and toes lie along the ground
                Vector3 z = flat ? Vector3.up : Vector3.forward;
                z = (z - Vector3.Dot(z, y) * y).normalized;
                // children stay where they are
                var kids = new List<KeyValuePair<Transform, Matrix4x4>>();
                foreach (Transform c in b) kids.Add(new KeyValuePair<Transform, Matrix4x4>(c, Matrix4x4.TRS(c.position, c.rotation, Vector3.one)));
                b.rotation = Quaternion.LookRotation(z, y);
                foreach (var kv in kids) { kv.Key.position = kv.Value.GetColumn(3); kv.Key.rotation = kv.Value.rotation; }
                n++;
            }
            return n + " bones";
        }

        // VRChat (and this project's quality setting) skins with the 4 strongest bone weights of a vertex and drops the
        // rest; the game's meshes have up to 8. Dropping them bent rich_14's dress up to 47 mm away from the game's
        // shape. Each vertex with more than 4 gets the 4 bones and weights that follow its full skinning best over a set
        // of poses (legs, knees, spine, neck, arms, twists): a small least-squares fit, weights summing to 1, none
        // negative. The rest pose stays exact (any weights summing to 1 give it).
        // Bones VRChat moves on their own: PhysBones on the dangle chains, rotation constraints on the twist and roll
        // bones. The weight fit must see each of them move independently, or it cannot tell one from its parent and
        // may hand a vertex's weight to another chain (the hair's "waves of triangles" in VR, 2026-12-05).
        public static bool MovesOnItsOwn(Transform t)
        {
            return t.name.StartsWith("dyng_") || t.name.Contains("_Wrist_") || t.name.Contains("_SHL_");
        }

        // ---- Half-way shoulder bones (user, 2026-12-05: the shoulder sags when the arm is raised) ----
        // The game drives helper bones around the shoulder; nothing does in VRChat, and they are pruned. One new bone
        // per side (l/r_ShoulderHalf_JNT, under the shoulder bone at the arm joint) turns half as far as the arm
        // (constraint set in AvatarBuilder). The skin in the blend between the chest side (shoulder bone, chest) and the
        // arm side (upper arm, its roll bones) is moved onto it: 2 * min(chest side, arm side), fading out from
        // 9 to 14 cm from the joint. Linear blending between two bones cuts the corner; a bone that turns half-way
        // keeps the skin at its distance from the joint.
        public const string ShoulderHalfSuffix = "_ShoulderHalf_JNT";
        public const float ShoulderHalfNear = 0.09f, ShoulderHalfFar = 0.14f;
        // how much of that blend moves to the half-way bone: 1 keeps the full volume, which in VR looked too big with
        // the arms over the head (2026-12-05); 0 is the plain two-bone bend that pinches
        public const float ShoulderHalfShare = 0.5f;

        public static string ShoulderHelpers(GameObject root, StringBuilder log)
        {
            var an = root.GetComponent<Animator>();
            if (an == null) return "";
            int moved = 0, meshes = 0;
            foreach (bool left in new[] { true, false })
            {
                Transform sh = an.GetBoneTransform(left ? HumanBodyBones.LeftShoulder : HumanBodyBones.RightShoulder);
                Transform arm = an.GetBoneTransform(left ? HumanBodyBones.LeftUpperArm : HumanBodyBones.RightUpperArm);
                if (sh == null || arm == null) continue;
                string name = (left ? "l" : "r") + ShoulderHalfSuffix;
                Transform helper = sh.Find(name);
                if (helper == null) { helper = new GameObject(name).transform; helper.SetParent(sh, false); }
                helper.position = arm.position; helper.rotation = arm.rotation; helper.localScale = Vector3.one;
                helper.SetAsLastSibling();                        // the upper arm stays the shoulder's first child
                var proximal = new HashSet<Transform> { sh };
                if (sh.parent != null) { proximal.Add(sh.parent); if (sh.parent.parent != null) proximal.Add(sh.parent.parent); }
                var distal = new HashSet<Transform> { arm };
                foreach (Transform c in arm) if (c.name.Contains("_SHL_")) distal.Add(c);

                foreach (var r in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                {
                    Mesh mesh = r.sharedMesh;
                    if (mesh == null) continue;
                    var bones = r.bones.ToList();
                    if (bones.Contains(helper)) continue;                  // already done
                    var side = new int[bones.Count];                       // 1 = chest side, 2 = arm side
                    for (int i = 0; i < bones.Count; i++) side[i] = bones[i] == null ? 0 : proximal.Contains(bones[i]) ? 1 : distal.Contains(bones[i]) ? 2 : 0;
                    if (!side.Contains(1) || !side.Contains(2)) continue;
                    var bw = mesh.boneWeights; var v = mesh.vertices;
                    Vector3 joint = r.transform.InverseTransformPoint(arm.position);
                    int hi = bones.Count, changed = 0;
                    for (int i = 0; i < bw.Length; i++)
                    {
                        var idx = new[] { bw[i].boneIndex0, bw[i].boneIndex1, bw[i].boneIndex2, bw[i].boneIndex3 };
                        var w = new[] { bw[i].weight0, bw[i].weight1, bw[i].weight2, bw[i].weight3 };
                        float wp = 0f, wd = 0f;
                        for (int k = 0; k < 4; k++) { if (side[idx[k]] == 1) wp += w[k]; else if (side[idx[k]] == 2) wd += w[k]; }
                        if (wp <= 0.001f || wd <= 0.001f) continue;
                        float fade = 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(ShoulderHalfNear, ShoulderHalfFar, (v[i] - joint).magnitude));
                        float h = 2f * Mathf.Min(wp, wd) * fade * ShoulderHalfShare;
                        if (h < 0.01f) continue;
                        for (int k = 0; k < 4; k++)
                        {
                            if (side[idx[k]] == 1) w[k] -= h * 0.5f * w[k] / wp;
                            else if (side[idx[k]] == 2) w[k] -= h * 0.5f * w[k] / wd;
                        }
                        // the helper takes the weakest slot (after the transfer at least one side is at or near zero)
                        int weakest = 0; for (int k = 1; k < 4; k++) if (w[k] < w[weakest]) weakest = k;
                        float lost = w[weakest];
                        idx[weakest] = hi; w[weakest] = h;
                        float sum = w[0] + w[1] + w[2] + w[3];
                        if (sum <= 0f) continue;
                        var order = new[] { 0, 1, 2, 3 }.OrderByDescending(k => w[k]).ToArray();
                        bw[i] = new BoneWeight { boneIndex0 = idx[order[0]], weight0 = w[order[0]] / sum, boneIndex1 = idx[order[1]], weight1 = w[order[1]] / sum,
                            boneIndex2 = idx[order[2]], weight2 = w[order[2]] / sum, boneIndex3 = idx[order[3]], weight3 = w[order[3]] / sum };
                        changed++;
                    }
                    if (changed == 0) continue;
                    bones.Add(helper);
                    var bind = mesh.bindposes.ToList();
                    bind.Add(helper.worldToLocalMatrix * r.transform.localToWorldMatrix);
                    mesh.boneWeights = bw;
                    mesh.bindposes = bind.ToArray();
                    r.bones = bones.ToArray();
                    EditorUtility.SetDirty(mesh); EditorUtility.SetDirty(r);
                    moved += changed; meshes++;
                }
            }
            AssetDatabase.SaveAssets();
            string msg = "half-way shoulder bones: " + moved + " vertices in " + meshes + " mesh/side pairs now follow them";
            log.AppendLine("  " + msg);
            return msg;
        }

        // worst vertex error (mm) of the last LimitWeights in the pose it was not fitted on (body bent + moving bones turned)
        public static float LastHoldOutMm = -1f, LastHoldOutP95Mm = -1f;
        // vertices on bones that move on their own, and how many of them lost >30% of their weight to another chain
        public static int LastMovingVertices = -1, LastWrongChain = -1;

        public static string LimitWeights(GameObject root, int max, StringBuilder log)
        {
            var an = root.GetComponent<Animator>();
            Transform R = root.transform;
            var poses = new List<KeyValuePair<HumanBodyBones, Quaternion>[]>();
            Func<HumanBodyBones, Vector3, float, KeyValuePair<HumanBodyBones, Quaternion>> rot = (b, axis, deg) =>
                new KeyValuePair<HumanBodyBones, Quaternion>(b, Quaternion.AngleAxis(deg, axis));
            foreach (float s in new[] { 1f, -1f })
            {
                HumanBodyBones ul = s > 0 ? HumanBodyBones.LeftUpperLeg : HumanBodyBones.RightUpperLeg, ll = s > 0 ? HumanBodyBones.LeftLowerLeg : HumanBodyBones.RightLowerLeg;
                HumanBodyBones ua = s > 0 ? HumanBodyBones.LeftUpperArm : HumanBodyBones.RightUpperArm, la = s > 0 ? HumanBodyBones.LeftLowerArm : HumanBodyBones.RightLowerArm;
                poses.Add(new[] { rot(ul, Vector3.right, -70f), rot(ll, Vector3.right, 90f) });                 // knee up
                poses.Add(new[] { rot(ul, Vector3.right, 35f) });                                                 // leg back
                poses.Add(new[] { rot(ul, Vector3.forward, s * -40f) });                                          // leg out
                poses.Add(new[] { rot(ul, Vector3.up, s * 35f), rot(ll, Vector3.right, 40f) });                   // leg turned
                poses.Add(new[] { rot(ua, Vector3.forward, s * 70f) });                                           // arm down
                poses.Add(new[] { rot(ua, Vector3.forward, s * -60f) });                                          // arm up
                poses.Add(new[] { rot(ua, Vector3.up, s * 60f), rot(la, Vector3.up, s * 90f) });                  // arm forward, elbow
                poses.Add(new[] { rot(HumanBodyBones.Spine, Vector3.forward, s * 20f), rot(HumanBodyBones.Chest, Vector3.forward, s * 15f) });
                poses.Add(new[] { rot(HumanBodyBones.Spine, Vector3.up, s * 25f), rot(HumanBodyBones.Neck, Vector3.up, s * 40f) });
            }
            poses.Add(new[] { rot(HumanBodyBones.Spine, Vector3.right, 25f), rot(HumanBodyBones.Chest, Vector3.right, 20f), rot(HumanBodyBones.Neck, Vector3.right, 30f) });
            poses.Add(new[] { rot(HumanBodyBones.Spine, Vector3.right, -15f), rot(HumanBodyBones.Neck, Vector3.right, -30f) });
            poses.Add(new[] { rot(HumanBodyBones.LeftUpperLeg, Vector3.right, -90f), rot(HumanBodyBones.RightUpperLeg, Vector3.right, -90f),
                              rot(HumanBodyBones.LeftLowerLeg, Vector3.right, 90f), rot(HumanBodyBones.RightLowerLeg, Vector3.right, 90f) });   // sitting

            // the bones that move on their own, each turned independently (body at rest)
            var moving = root.GetComponentsInChildren<Transform>(true).Where(MovesOnItsOwn).ToList();
            var turns = new List<KeyValuePair<Transform, Quaternion>[]>();
            foreach (var _ in poses) turns.Add(null);
            var random = new System.Random(2077);
            Func<KeyValuePair<Transform, Quaternion>[]> randomTurns = () => moving.Select(t =>
            {
                var axis = new Vector3((float)random.NextDouble() * 2f - 1f, (float)random.NextDouble() * 2f - 1f, (float)random.NextDouble() * 2f - 1f);
                if (axis.sqrMagnitude < 1e-4f) axis = Vector3.up;
                return new KeyValuePair<Transform, Quaternion>(t, Quaternion.AngleAxis(25f + 15f * (float)random.NextDouble(), axis.normalized));
            }).ToArray();
            if (moving.Count > 0)
                for (int k = 0; k < 8; k++) { poses.Add(new KeyValuePair<HumanBodyBones, Quaternion>[0]); turns.Add(randomTurns()); }

            // a pose the fit does not see, to measure the result honestly: several bends at once
            poses.Add(new[] { rot(HumanBodyBones.LeftUpperLeg, Vector3.right, -40f), rot(HumanBodyBones.RightUpperLeg, Vector3.forward, 25f),
                              rot(HumanBodyBones.RightUpperArm, Vector3.forward, 45f), rot(HumanBodyBones.Spine, Vector3.right, 30f),
                              rot(HumanBodyBones.Chest, Vector3.up, 20f), rot(HumanBodyBones.Neck, Vector3.right, 35f) });
            turns.Add(moving.Count > 0 ? randomTurns() : null);       // ... and the moving bones turned too
            int fitPoses = poses.Count - 1;
            var all = root.GetComponentsInChildren<Transform>(true);
            var saved = all.ToDictionary(t => t, t => t.localRotation);
            var renderers = root.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(r => r.sharedMesh != null).ToList();
            // the skinning matrices of every renderer in every pose
            var mats = renderers.Select(r => new Matrix4x4[poses.Count][]).ToList();
            try
            {
                for (int p = 0; p < poses.Count; p++)
                {
                    foreach (var kv in saved) kv.Key.localRotation = kv.Value;
                    foreach (var turn in poses[p])
                    {
                        Transform t = an.GetBoneTransform(turn.Key);
                        if (t != null) t.rotation = turn.Value * t.rotation;
                    }
                    if (turns[p] != null) foreach (var turn in turns[p]) turn.Key.localRotation = turn.Key.localRotation * turn.Value;
                    for (int r = 0; r < renderers.Count; r++)
                    {
                        Transform[] bs = renderers[r].bones; Matrix4x4[] bind = renderers[r].sharedMesh.bindposes;
                        var m = new Matrix4x4[bs.Length];
                        for (int j = 0; j < bs.Length; j++) m[j] = R.worldToLocalMatrix * bs[j].localToWorldMatrix * bind[j];
                        mats[r][p] = m;
                    }
                }
            }
            finally { foreach (var kv in saved) kv.Key.localRotation = kv.Value; }

            int changed = 0, verts = 0, movingVerts = 0, wrongChain = 0;
            float holdMine = 0f, holdUnity = 0f;
            var holdPer = new List<float>();
            var worstPer = new List<float>(); var worstWhere = new Dictionary<string, float>();
            double errBefore = 0, errAfter = 0; float worstBefore = 0f, worstAfter = 0f;
            for (int r = 0; r < renderers.Count; r++)
            {
                Mesh mesh = renderers[r].sharedMesh;
                // the chain each bone moves with: its top-most ancestor that moves on its own (-1 = the body)
                Transform[] rb = renderers[r].bones;
                var chainOf = new int[rb.Length];
                for (int j = 0; j < rb.Length; j++)
                {
                    chainOf[j] = -1;
                    for (Transform t = rb[j]; t != null && t != R && MovesOnItsOwn(t); t = t.parent) chainOf[j] = t.GetInstanceID();
                }
                var per = mesh.GetBonesPerVertex(); var w = mesh.GetAllBoneWeights(); Vector3[] vs = mesh.vertices;
                var newPer = new byte[per.Length]; var newW = new List<BoneWeight1>(w.Length);
                Matrix4x4[][] M = mats[r].Take(fitPoses).ToArray(), H = mats[r].Skip(fitPoses).ToArray();
                int P = M.Length, idx = 0;
                var target = new Vector3[P];
                for (int v = 0; v < per.Length; v++)
                {
                    int n = per[v];
                    var inf = new List<BoneWeight1>(n);
                    for (int j = 0; j < n; j++) inf.Add(w[idx + j]);
                    idx += n;
                    if (n <= max) { newPer[v] = (byte)n; newW.AddRange(inf); continue; }
                    verts++;
                    for (int p = 0; p < P; p++)
                    {
                        Vector3 t = Vector3.zero;
                        foreach (var bw in inf) t += M[p][bw.boneIndex].MultiplyPoint3x4(vs[v]) * bw.weight;
                        target[p] = t;
                    }
                    // Unity's own choice (the 4 strongest, renormalised): the error to beat
                    var top = inf.OrderByDescending(x => x.weight).Take(max).ToList();
                    float topSum = top.Sum(x => x.weight);
                    float eTop = 0f, eTopMax = 0f;
                    for (int p = 0; p < P; p++)
                    {
                        Vector3 q = Vector3.zero;
                        foreach (var bw in top) q += M[p][bw.boneIndex].MultiplyPoint3x4(vs[v]) * (bw.weight / topSum);
                        float d = (q - target[p]).sqrMagnitude; eTop += d; eTopMax = Mathf.Max(eTopMax, d);
                    }
                    // candidate sets: every set of 4 of the vertex's bones
                    var order = inf.OrderByDescending(x => x.weight).Select(x => x.boneIndex).ToList();
                    var pool = order;                                  // every set of 4 (at most 70 for 8 bones)
                    float bestE = eTop; int[] bestB = top.Select(x => x.boneIndex).ToArray(); float[] bestX = top.Select(x => x.weight / topSum).ToArray();
                    for (int a = 0; a < pool.Count; a++)
                        for (int b = a + 1; b < pool.Count; b++)
                            for (int c = b + 1; c < pool.Count; c++)
                                for (int d = c + 1; d < pool.Count; d++)
                                {
                                    var set = new List<int> { pool[a], pool[b], pool[c], pool[d] };
                                    float[] x; float e = Fit(set, M, vs[v], target, out x);
                                    if (e < bestE) { bestE = e; bestB = set.ToArray(); bestX = x; }
                                }
                    var outW = new List<BoneWeight1>();
                    for (int k = 0; k < bestB.Length; k++) if (bestX[k] > 1e-5f) outW.Add(new BoneWeight1 { boneIndex = bestB[k], weight = bestX[k] });
                    float sum = outW.Sum(x => x.weight);
                    outW = outW.Select(x => new BoneWeight1 { boneIndex = x.boneIndex, weight = x.weight / sum }).OrderByDescending(x => x.weight).ToList();
                    newPer[v] = (byte)outW.Count; newW.AddRange(outW);
                    if (inf.Any(x => chainOf[x.boneIndex] != -1))
                    {
                        movingVerts++;
                        var mass = new Dictionary<int, float>();
                        foreach (var x in inf) { float m0; mass.TryGetValue(chainOf[x.boneIndex], out m0); mass[chainOf[x.boneIndex]] = m0 + x.weight; }
                        foreach (var x in outW) { float m0; mass.TryGetValue(chainOf[x.boneIndex], out m0); mass[chainOf[x.boneIndex]] = m0 - x.weight; }
                        if (mass.Values.Sum(m => Mathf.Abs(m)) / 2f > 0.3f) wrongChain++;
                    }
                    errBefore += eTop; errAfter += bestE; changed++;
                    worstBefore = Mathf.Max(worstBefore, Mathf.Sqrt(eTopMax));
                    float eMax = 0f;
                    for (int p = 0; p < P; p++)
                    {
                        Vector3 q = Vector3.zero;
                        foreach (var bw in outW) q += M[p][bw.boneIndex].MultiplyPoint3x4(vs[v]) * bw.weight;
                        eMax = Mathf.Max(eMax, (q - target[p]).sqrMagnitude);
                    }
                    worstAfter = Mathf.Max(worstAfter, Mathf.Sqrt(eMax));
                    foreach (Matrix4x4[] h in H)
                    {
                        Vector3 full = Vector3.zero, mine = Vector3.zero, unity = Vector3.zero;
                        foreach (var bw in inf) full += h[bw.boneIndex].MultiplyPoint3x4(vs[v]) * bw.weight;
                        foreach (var bw in outW) mine += h[bw.boneIndex].MultiplyPoint3x4(vs[v]) * bw.weight;
                        foreach (var bw in top) unity += h[bw.boneIndex].MultiplyPoint3x4(vs[v]) * (bw.weight / topSum);
                        holdMine = Mathf.Max(holdMine, (mine - full).magnitude); holdUnity = Mathf.Max(holdUnity, (unity - full).magnitude);
                        holdPer.Add((mine - full).magnitude);
                    }
                    worstPer.Add(Mathf.Sqrt(eMax));
                    float wr; worstWhere.TryGetValue(renderers[r].name, out wr); worstWhere[renderers[r].name] = Mathf.Max(wr, Mathf.Sqrt(eMax));
                }
                var nPer = new Unity.Collections.NativeArray<byte>(newPer, Unity.Collections.Allocator.Temp);
                var nW = new Unity.Collections.NativeArray<BoneWeight1>(newW.ToArray(), Unity.Collections.Allocator.Temp);
                mesh.SetBoneWeights(nPer, nW);
                nPer.Dispose(); nW.Dispose();
                EditorUtility.SetDirty(mesh);
            }
            AssetDatabase.SaveAssets();
            worstPer.Sort();
            string p95 = worstPer.Count > 0 ? (worstPer[(int)(worstPer.Count * 0.95f)] * 1000f).ToString("F1") : "0";
            string where = string.Join(", ", worstWhere.OrderByDescending(kv => kv.Value).Take(3).Select(kv => kv.Key + " " + (kv.Value * 1000f).ToString("F0")).ToArray());
            string res = changed + " vertices had more than " + max + " bone weights; in " + fitPoses + " test poses 95% of them stay within " + p95
                + " mm (worst per part: " + where + " mm); the worst vertex is off by "
                + (worstAfter * 1000f).ToString("F1") + " mm (dropping the weakest, as Unity would: " + (worstBefore * 1000f).ToString("F1") + " mm)";
            LastHoldOutMm = holdMine * 1000f;
            LastMovingVertices = movingVerts; LastWrongChain = wrongChain;
            holdPer.Sort();
            LastHoldOutP95Mm = holdPer.Count > 0 ? holdPer[(int)(holdPer.Count * 0.95f)] * 1000f : 0f;
            res += "; in a pose it was not fitted on (body bent, hair chains and twist bones turned 25-40 degrees): 95% within " + LastHoldOutP95Mm.ToString("F1") + " mm, worst " + (holdMine * 1000f).ToString("F1") + " mm (Unity's choice: " + (holdUnity * 1000f).ToString("F1") + " mm)";
            res += "; reduced vertices on hair chains / twist bones: " + movingVerts + ", with more than 30% of their weight moved to another chain: " + wrongChain;
            log.AppendLine("  bone weights limited to " + max + ": " + res);
            return res;
        }

        // the weights (summing to 1, none negative) of a set of bones that best follow the targets over the poses
        static float Fit(List<int> set, Matrix4x4[][] M, Vector3 v, Vector3[] target, out float[] x)
        {
            int P = target.Length;
            var active = new List<int>(set);
            while (true)
            {
                int k = active.Count;
                var a = new Vector3[P, k];
                for (int p = 0; p < P; p++) for (int j = 0; j < k; j++) a[p, j] = M[p][active[j]].MultiplyPoint3x4(v);
                // x_last = 1 - sum(others): least squares in the others
                int n = k - 1;
                var y = new double[n];
                if (n > 0)
                {
                    var A = new double[n, n]; var B = new double[n];
                    for (int p = 0; p < P; p++)
                    {
                        Vector3 r = target[p] - a[p, n];
                        for (int i = 0; i < n; i++)
                        {
                            Vector3 di = a[p, i] - a[p, n];
                            B[i] += Vector3.Dot(di, r);
                            for (int j = 0; j < n; j++) A[i, j] += Vector3.Dot(di, a[p, j] - a[p, n]);
                        }
                    }
                    for (int i = 0; i < n; i++) A[i, i] += 1e-9;
                    y = Solve(A, B, n);
                }
                var xs = new float[k];
                float last = 1f;
                for (int i = 0; i < n; i++) { xs[i] = (float)y[i]; last -= xs[i]; }
                xs[n] = last;
                int neg = -1; float most = 0f;
                for (int i = 0; i < k; i++) if (xs[i] < most) { most = xs[i]; neg = i; }
                if (neg >= 0 && k > 1) { active.RemoveAt(neg); continue; }
                x = set.Select(b => { int i = active.IndexOf(b); return i >= 0 ? Mathf.Max(0f, xs[i]) : 0f; }).ToArray();
                float e = 0f;
                for (int p = 0; p < P; p++)
                {
                    Vector3 q = Vector3.zero;
                    for (int j = 0; j < k; j++) q += a[p, j] * xs[j];
                    e += (q - target[p]).sqrMagnitude;
                }
                return e;
            }
        }

        static double[] Solve(double[,] A, double[] B, int n)
        {
            var m = new double[n, n + 1];
            for (int i = 0; i < n; i++) { for (int j = 0; j < n; j++) m[i, j] = A[i, j]; m[i, n] = B[i]; }
            for (int c = 0; c < n; c++)
            {
                int piv = c;
                for (int r = c + 1; r < n; r++) if (Math.Abs(m[r, c]) > Math.Abs(m[piv, c])) piv = r;
                for (int j = 0; j <= n; j++) { double t = m[c, j]; m[c, j] = m[piv, j]; m[piv, j] = t; }
                double d = Math.Abs(m[c, c]) < 1e-15 ? 1e-15 : m[c, c];
                for (int r = 0; r < n; r++)
                {
                    if (r == c) continue;
                    double f = m[r, c] / d;
                    for (int j = c; j <= n; j++) m[r, j] -= f * m[c, j];
                }
            }
            var x = new double[n];
            for (int i = 0; i < n; i++) x[i] = m[i, n] / (Math.Abs(m[i, i]) < 1e-15 ? 1e-15 : m[i, i]);
            return x;
        }

        public const string FaceName = "Face";

        // the game's part names: h0_ head, he_ eyes and lashes, ht_ teeth and tongue, heb eyebrows, hb_ beard, hx_ makeup
        public const string JawBone = "mid_J_jaw_JNT";

        public static bool IsFacePart(string part)
        {
            return part.StartsWith("h0_") || part.StartsWith("he_") || part.StartsWith("ht_") || part.StartsWith("heb") || part.StartsWith("hb_") || part.StartsWith("hx_");
        }

        class PartData
        {
            public string name, variant;
            public Glb glb;
            public Dictionary<int, string> materialOf;
            public List<string> joints;
            public Matrix4x4[] bindposes;
            public int[] remap;                     // the glb's joint index -> the index in joints
        }

        // one mesh from one part, or from several (the face's parts become one, so one renderer has every viseme)
        static Mesh BuildMesh(List<PartData> group, string name, Matrix4x4[] bindposes, Func<string, string, Material> material, List<Material> mats, StringBuilder log)
        {
            var pos = new List<Vector3>(); var nor = new List<Vector3>(); var tan = new List<Vector4>();
            var uv0 = new List<Vector2>(); var uv1 = new List<Vector2>(); var col = new List<Color>();
            var dPos = new List<Vector3>(); var dNor = new List<Vector3>();
            var perVertex = new List<byte>(); var weights = new List<BoneWeight1>();
            var groups = new List<KeyValuePair<Material, List<int>>>();
            bool anyTarget = false, anyUv1 = false, anyCol = false, anyTan = false;
            string targetName = "GarmentSupport";
            int most = 0;

            foreach (PartData pd in group)
            {
            Glb g = pd.glb;
            // the lowest LOD the file has (WolvenKit's LOD filter leaves one)
            var meshNodes = ((JArray)g.Json["nodes"]).Where(n => n["mesh"] != null).ToList();
            Func<JToken, string> meshName = n => (string)(g.Json["meshes"][(int)n["mesh"]]["name"] ?? n["name"] ?? "");
            Func<string, int> lodOf = s => { var m = Regex.Match(s, @"LOD_(\d+)"); return m.Success ? int.Parse(m.Groups[1].Value) : 1; };
            int lod = meshNodes.Count > 0 ? meshNodes.Min(n => lodOf(meshName(n))) : 1;

            foreach (JToken node in meshNodes.OrderBy(n => meshName(n)))
            {
                string mname = meshName(node);
                if (lodOf(mname) != lod) continue;
                var sm = Regex.Match(mname, @"submesh_(\d+)");
                int index = sm.Success ? int.Parse(sm.Groups[1].Value) : 0;
                string matName;
                if (!pd.materialOf.TryGetValue(index, out matName)) continue;      // hidden by the chunk mask
                Material mat = material(pd.name, matName);
                if (mat == null) continue;                                   // a material that is never drawn
                JToken gm = g.Json["meshes"][(int)node["mesh"]];
                if (gm["extras"] != null && gm["extras"]["targetNames"] != null && gm["extras"]["targetNames"].Any())
                    targetName = (string)gm["extras"]["targetNames"][0];
                foreach (JObject prim in (JArray)gm["primitives"])
                {
                    if (prim["mode"] != null && (int)prim["mode"] != 4) continue;      // triangles only
                    var at = (JObject)prim["attributes"];
                    int c;
                    float[] P = g.Floats((int)at["POSITION"], out c);
                    int n = P.Length / 3, first = pos.Count;
                    float[] N = at["NORMAL"] != null ? g.Floats((int)at["NORMAL"], out c) : null;
                    float[] T = at["TANGENT"] != null ? g.Floats((int)at["TANGENT"], out c) : null;
                    float[] U0 = at["TEXCOORD_0"] != null ? g.Floats((int)at["TEXCOORD_0"], out c) : null;
                    float[] U1 = at["TEXCOORD_1"] != null ? g.Floats((int)at["TEXCOORD_1"], out c) : null;
                    int cc = 4;
                    float[] C = at["COLOR_0"] != null ? g.Floats((int)at["COLOR_0"], out cc) : null;
                    var J = new List<int[]>(); var W = new List<float[]>();
                    for (int set = 0; at["JOINTS_" + set] != null && at["WEIGHTS_" + set] != null; set++)
                    {
                        J.Add(g.Ints((int)at["JOINTS_" + set], out c));
                        W.Add(g.Floats((int)at["WEIGHTS_" + set], out c));
                    }
                    float[] TP = null, TN = null;
                    if (prim["targets"] != null && prim["targets"].Any())
                    {
                        JToken t0 = prim["targets"][0];
                        if (t0["POSITION"] != null) TP = g.Floats((int)t0["POSITION"], out c);
                        if (t0["NORMAL"] != null) TN = g.Floats((int)t0["NORMAL"], out c);
                    }
                    anyTarget |= TP != null; anyUv1 |= U1 != null; anyCol |= C != null; anyTan |= T != null;
                    var inf = new List<BoneWeight1>(8);
                    for (int i = 0; i < n; i++)
                    {
                        pos.Add(GltfSpace.Point(P, i * 3));
                        nor.Add(N != null ? GltfSpace.Point(N, i * 3) : Vector3.up);
                        tan.Add(T != null ? GltfSpace.Tangent(T, i * 4) : new Vector4(1, 0, 0, 1));
                        uv0.Add(U0 != null ? GltfSpace.Uv(U0, i * 2) : Vector2.zero);
                        uv1.Add(U1 != null ? GltfSpace.Uv(U1, i * 2) : Vector2.zero);
                        col.Add(C != null ? new Color(C[i * cc], C[i * cc + 1], C[i * cc + 2], cc > 3 ? C[i * cc + 3] : 1f) : Color.white);
                        dPos.Add(TP != null ? GltfSpace.Point(TP, i * 3) : Vector3.zero);
                        dNor.Add(TN != null ? GltfSpace.Point(TN, i * 3) : Vector3.zero);
                        inf.Clear();
                        for (int set = 0; set < J.Count; set++)
                            for (int k = 0; k < 4; k++)
                            {
                                float w = W[set][i * 4 + k];
                                if (w <= 0f) continue;
                                int bone = pd.remap[J[set][i * 4 + k]];
                                int have = inf.FindIndex(x => x.boneIndex == bone);       // two of its bones may now be one
                                if (have >= 0) inf[have] = new BoneWeight1 { boneIndex = bone, weight = inf[have].weight + w };
                                else inf.Add(new BoneWeight1 { boneIndex = bone, weight = w });
                            }
                        if (inf.Count == 0) inf.Add(new BoneWeight1 { boneIndex = 0, weight = 1f });
                        inf.Sort((a, b) => b.weight.CompareTo(a.weight));       // Unity wants them strongest first
                        float sum = 0f; foreach (var x in inf) sum += x.weight;
                        foreach (var x in inf) weights.Add(new BoneWeight1 { boneIndex = x.boneIndex, weight = x.weight / sum });
                        perVertex.Add((byte)inf.Count);
                        if (inf.Count > most) most = inf.Count;
                    }
                    int[] I = prim["indices"] != null ? g.Ints((int)prim["indices"], out c) : Enumerable.Range(0, n).ToArray();
                    var list = groups.Where(x => x.Key == mat).Select(x => x.Value).FirstOrDefault();
                    if (list == null) { list = new List<int>(); groups.Add(new KeyValuePair<Material, List<int>>(mat, list)); }
                    for (int i = 0; i + 2 < I.Length; i += 3)
                    {
                        list.Add(first + I[i]); list.Add(first + I[i + 2]); list.Add(first + I[i + 1]);     // mirrored: winding reversed
                    }
                }
            }
            }
            if (pos.Count == 0 || groups.Count == 0) return null;

            var mesh = new Mesh();
            if (pos.Count > 65535) mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
            mesh.SetVertices(pos);
            mesh.SetNormals(nor);
            if (anyTan) mesh.SetTangents(tan);
            mesh.SetUVs(0, uv0);
            if (anyUv1) mesh.SetUVs(1, uv1);
            if (anyCol) mesh.SetColors(col);
            mesh.subMeshCount = groups.Count;
            for (int i = 0; i < groups.Count; i++) { mesh.SetTriangles(groups[i].Value, i); mats.Add(groups[i].Key); }
            var nPer = new NativeArray<byte>(perVertex.ToArray(), Allocator.Temp);
            var nW = new NativeArray<BoneWeight1>(weights.ToArray(), Allocator.Temp);
            mesh.SetBoneWeights(nPer, nW);
            nPer.Dispose(); nW.Dispose();
            mesh.bindposes = bindposes;
            if (anyTarget) mesh.AddBlendShapeFrame(targetName, 100f, dPos.ToArray(), dNor.ToArray(), null);
            mesh.RecalculateBounds();
            log.AppendLine("    " + name + (group.Count > 1 ? " (" + string.Join(" + ", group.Select(x => x.name).ToArray()) + ")" : "") + ": " + pos.Count + " vertices, " + groups.Sum(x => x.Value.Count) / 3 + " triangles, " + groups.Count
                + " material" + (groups.Count != 1 ? "s" : "") + ", up to " + most + " bone weights" + (anyTarget ? ", morph " + targetName : ""));
            return mesh;
        }

        // The game binds its characters in an A-pose; Unity's humanoid needs a T-pose as the reference: arms straight
        // out along X, legs straight down. Only bone rotations change, the meshes follow through their skinning.
        static void TPose(Dictionary<string, Transform> bones)
        {
            // Not perfectly straight: VRChat's IK reads the way a limb bends from the rest pose ("a very slight bend in
            // the knee and elbows", elbows to the back, knees to the front: docs.vrchat.com/docs/full-body-tracking).
            const float bend = 0.03f;           // about 1.7 degrees per bone
            foreach (string side in new[] { "Left", "Right" })
            {
                Vector3 outward = side == "Left" ? Vector3.left : Vector3.right;
                Aim(bones, side + "Arm", side + "ForeArm", (outward + Vector3.back * bend).normalized);
                Aim(bones, side + "ForeArm", side + "Hand", (outward + Vector3.forward * bend).normalized);
                Aim(bones, side + "Hand", side + "HandMiddle1", outward);
                StraightenFingers(bones, side, outward);
                Aim(bones, side + "UpLeg", side + "Leg", (Vector3.down + Vector3.forward * bend).normalized);
                Aim(bones, side + "Leg", side + "Foot", (Vector3.down + Vector3.back * bend).normalized);
            }
        }

        // The game's hands rest half closed. The humanoid takes the rest pose as "fingers straight", so VRChat's full
        // curl (a fist, finger tracking) came on top of that and the fingers went into the palm. Each finger is laid out
        // straight along the hand, parallel to the others; the thumb's last two joints straightened along its first.
        static void StraightenFingers(Dictionary<string, Transform> bones, string side, Vector3 outward)
        {
            Transform hand;
            if (!bones.TryGetValue(side + "Hand", out hand)) return;
            foreach (string f in new[] { "Index", "Middle", "Ring", "Pinky" })
            {
                Transform f1, f2, f3;
                if (!bones.TryGetValue(side + "Hand" + f + "1", out f1) || !bones.TryGetValue(side + "Hand" + f + "2", out f2)) continue;
                bones.TryGetValue(side + "Hand" + f + "3", out f3);
                // The four fingers lie parallel, along the hand. They used to fan out from the wrist (index +15, ring -15,
                // little finger -30 degrees); the humanoid takes the rest pose as "no spread" and VRChat's hand poses add
                // their own spread on top, so the hands rested wide open (VR test 2026-12-05).
                Vector3 d = outward;
                Aim(bones, f1.name, f2.name, d);
                if (f3 != null) { Aim(bones, f2.name, f3.name, d); AimLeaf(f3, f2, f3.localPosition, d); }
                else AimLeaf(f2, f1, f2.localPosition, d);
            }
            // thumb: InHandThumb (Unity's thumb proximal) keeps its angle out of the palm; the next joints follow it
            Transform t0, t1, t2;
            if (bones.TryGetValue(side + "InHandThumb", out t0) && bones.TryGetValue(side + "HandThumb1", out t1))
            {
                Vector3 d = (t1.position - t0.position).normalized;
                if (bones.TryGetValue(side + "HandThumb2", out t2)) { Aim(bones, t1.name, t2.name, d); AimLeaf(t2, t1, t2.localPosition, d); }
            }
        }

        // a last joint has no child to aim at: it is turned so that it points the way its parent points to it
        static void AimLeaf(Transform leaf, Transform parent, Vector3 parentToLeafLocal, Vector3 dir)
        {
            if (parentToLeafLocal.sqrMagnitude < 1e-12f) return;
            Vector3 axisLocal = parentToLeafLocal.normalized;                 // the bone's own axis, as its parent has it
            Vector3 cur = leaf.rotation * axisLocal;
            leaf.rotation = Quaternion.FromToRotation(cur, dir) * leaf.rotation;
        }

        static void Aim(Dictionary<string, Transform> bones, string bone, string child, Vector3 dir)
        {
            Transform b, c;
            if (!bones.TryGetValue(bone, out b) || !bones.TryGetValue(child, out c)) return;
            Vector3 cur = c.position - b.position;
            if (cur.sqrMagnitude < 1e-10f) return;
            b.rotation = Quaternion.FromToRotation(cur.normalized, dir) * b.rotation;
        }
    }
}
