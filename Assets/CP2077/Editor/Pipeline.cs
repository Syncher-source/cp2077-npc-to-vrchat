// NPC ID in, VRChat avatar out, all inside this Unity project:
//   Extractor (WolvenKit) -> Assets/CP2077/<npc>/source      the NPC's own game data
//   MaterialBuilder       -> materials/, textures/
//   Assembler             -> meshes/, the humanoid avatar, the character in its scene (<npc>.unity)
//   AvatarBuilder         -> descriptor, PhysBones, twist constraints; <npc>.prefab
//   checks, VRChat's performance numbers, views      -> <project>/Captures/<npc>/report.json + PNGs
// Window:      Tools > CP2077 > Import NPC
// Unattended:  Unity.exe -batchmode -projectPath <project> -executeMethod Cp2077.Pipeline.RunFromCommandLine
//              -npc "<appearance file> / <appearance name>" [-game <dir>] [-wolvenkit <WolvenKit.CLI.exe>]
//              [-reextract] [-force] -logFile <file>      exit code 0 = every check passed, 1 = a check failed, 2 = it could not run
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Dynamics.Constraint.Components;
using VRC.SDK3.Dynamics.PhysBone.Components;
using VRC.SDKBase.Validation.Performance;
using VRC.SDKBase.Validation.Performance.Stats;

namespace Cp2077
{
    public static class Pipeline
    {
        static readonly System.Globalization.CultureInfo Inv = System.Globalization.CultureInfo.InvariantCulture;

        static string Arg(string name)
        {
            string[] a = Environment.GetCommandLineArgs();
            int i = Array.IndexOf(a, name);
            return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
        }

        public static void RunFromCommandLine()
        {
            string[] args = Environment.GetCommandLineArgs();
            try
            {
                if (Arg("-game") != null) Settings.GamePath = Arg("-game");
                if (Arg("-wolvenkit") != null) Settings.WolvenKitCli = Arg("-wolvenkit");
                if (Arg("-npc") == null) throw new ArgumentException("-npc \"<appearance file> / <appearance name>\" missing");
                JObject report = Run(Arg("-npc"), args.Contains("-reextract"), args.Contains("-force"));
                Debug.Log("[CP2077] " + report["summary"]);
                EditorApplication.Exit((bool)report["ok"] ? 0 : 1);
            }
            catch (Exception e)
            {
                Debug.LogError("[CP2077] " + e);
                Directory.CreateDirectory("Captures");
                File.WriteAllText("Captures/error.txt", e.ToString());
                EditorApplication.Exit(2);
            }
        }

        // The tools as a package to import into any VRChat avatar project: <project>/Release/
        public static void ExportToolsPackage()
        {
            Directory.CreateDirectory("Release");
            AssetDatabase.ExportPackage(new[] { Settings.Root + "/Editor", Settings.Root + "/Shaders" },
                "Release/CP2077-NPC-to-VRChat.unitypackage", ExportPackageOptions.Recurse);
            Debug.Log("[CP2077] Release/CP2077-NPC-to-VRChat.unitypackage");
            if (Application.isBatchMode) EditorApplication.Exit(0);
        }

        // reextract: run WolvenKit again even when the NPC's source folder is already in the project
        // force: rewrite the materials and their textures (otherwise existing ones are kept as they are)
        public static JObject Run(string npcId, bool reextract, bool force)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) throw new InvalidOperationException("leave Play mode first");
            var log = new StringBuilder();
            var total = System.Diagnostics.Stopwatch.StartNew();
            string npc = Extractor.NpcName(npcId), dir = Settings.NpcDir(npc);
            var report = new JObject();
            report["npc"] = npc;
            try
            {
                // ---- the NPC's data ----
                JObject spec;
                if (!reextract && File.Exists(dir + "/source/npc.json"))
                {
                    spec = JObject.Parse(File.ReadAllText(dir + "/source/npc.json"));
                    log.AppendLine("source already in the project (" + spec["id"] + "): not extracted again");
                }
                else
                {
                    EditorUtility.DisplayProgressBar("Cyberpunk NPC", "WolvenKit is extracting " + npc + " (about a minute)", 0.2f);
                    log.AppendLine("extract:");
                    spec = Extractor.Extract(npcId, log);
                }
                report["id"] = spec["id"];
                EditorUtility.DisplayProgressBar("Cyberpunk NPC", "Importing textures", 0.5f);
                AssetDatabase.Refresh();

                // ---- the scene: one per NPC, next to its assets ----
                string scenePath = dir + "/" + npc + ".unity";
                var scene = EditorSceneManager.GetActiveScene();
                if (scene.path != scenePath)
                {
                    if (scene.isDirty && !string.IsNullOrEmpty(scene.path)) EditorSceneManager.SaveScene(scene);
                    scene = File.Exists(scenePath) ? EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single)
                                                   : EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
                    if (string.IsNullOrEmpty(scene.path))
                    {
                        // a new scene's light shines from behind the avatar (which faces +Z): turn it to the front
                        foreach (Light l in UnityEngine.Object.FindObjectsOfType<Light>())
                            if (l.type == LightType.Directional) l.transform.rotation = Quaternion.Euler(40f, 155f, 0f);
                        EditorSceneManager.SaveScene(scene, scenePath);
                    }
                }
                foreach (GameObject old in scene.GetRootGameObjects().Where(g => g.name == npc).ToList()) UnityEngine.Object.DestroyImmediate(old);

                // ---- build ----
                EditorUtility.DisplayProgressBar("Cyberpunk NPC", "Materials", 0.6f);
                log.AppendLine("build:");
                var materials = MaterialBuilder.Build(spec, dir, force, log);
                EditorUtility.DisplayProgressBar("Cyberpunk NPC", "Meshes and skeleton", 0.8f);
                GameObject go = Assembler.Build(spec, dir, materials, log);
                FaceShapes.LastOpenings = new Dictionary<string, float>();
                FaceShapes.Build(go, spec, dir, log);
                // the face shapes are baked: the bones VRChat never moves can go, and the humanoid avatar follows
                Assembler.Prune(go, log);
                Assembler.BuildHumanoid(go, dir, log);
                Assembler.LimitWeights(go, 4, log);
                Assembler.ShoulderHelpers(go, log);
                Assembler.FollowSkin(go, spec, 0.0008f, log);
                Assembler.SetBounds(go, 0.25f, log);
                AvatarBuilder.Setup(go, true, log);
                string prefabPath = dir + "/" + npc + ".prefab";
                PrefabUtility.SaveAsPrefabAssetAndConnect(go, prefabPath, InteractionMode.AutomatedAction);
                EditorSceneManager.MarkSceneDirty(scene);
                EditorSceneManager.SaveScene(scene);
                AssetDatabase.SaveAssets();
                // The scene's environment lighting (sky light, sky reflections) is only computed by a lighting bake: without
                // it metal reflects black in the editor and a metal skirt looked matte. Nothing in the scene is static, so
                // this bakes no lightmaps: a second or two. (VRChat worlds bring their own.)
                Lightmapping.Bake();
                EditorSceneManager.SaveScene(scene);      // the bake's lighting data is kept only by saving the scene after it
                // Everything from here on works on what a user gets after opening the project: the prefab imported
                // again (Unity may have imported it before its meshes were written, and then shows an empty
                // character although the files are right) and the scene loaded from disk.
                AssetDatabase.Refresh();
                AssetDatabase.ImportAsset(prefabPath, ImportAssetOptions.ForceUpdate);
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
                go = scene.GetRootGameObjects().First(g => g.name == npc);

                // ---- check, measure, look ----
                EditorUtility.DisplayProgressBar("Cyberpunk NPC", "Checks and views", 0.9f);
                var checks = new JArray();
                report["checks"] = checks;
                Check(go, spec, checks);
                CheckSaved(dir, npc, checks);
                report["performance"] = Performance(go, npc);
                report["views"] = Views(go, npc);
                EditorSceneManager.SaveScene(scene);

                int failed = checks.Count(c => !(bool)c["ok"]);
                report["ok"] = failed == 0;
                JToken perf = report["performance"];
                report["summary"] = npc + ": " + (failed == 0 ? "all " + checks.Count + " checks passed" : failed + " of " + checks.Count + " checks FAILED")
                    + ", " + perf["triangles"] + " triangles, " + perf["bones"] + " bones, " + perf["material_slots"] + " material slots, "
                    + total.Elapsed.TotalSeconds.ToString("F0", Inv) + " s";
            }
            catch (Exception e)
            {
                report["ok"] = false;
                report["summary"] = npc + ": FAILED: " + e.Message;
                log.AppendLine("EXCEPTION " + e);
            }
            finally { EditorUtility.ClearProgressBar(); }
            report["log"] = log.ToString();
            Directory.CreateDirectory("Captures/" + npc);
            File.WriteAllText("Captures/" + npc + "/report.json", report.ToString());
            return report;
        }

        static void Add(JArray checks, string name, bool ok, string detail)
        {
            var o = new JObject();
            o["name"] = name; o["ok"] = ok; o["detail"] = detail;
            checks.Add(o);
        }

        static JObject Performance(GameObject go, string npc)
        {
            var stats = new AvatarPerformanceStats(false);
            AvatarPerformance.CalculatePerformanceStats(npc, go, stats, false);
            var perf = new JObject();
            perf["overall"] = stats.GetPerformanceRatingForCategory(AvatarPerformanceCategory.Overall).ToString();
            perf["triangles"] = stats.polyCount;
            perf["bones"] = stats.boneCount;
            perf["material_slots"] = stats.materialCount;
            perf["skinned_meshes"] = stats.skinnedMeshCount;
            perf["physbone_components"] = stats.physBone.HasValue ? stats.physBone.Value.componentCount : 0;
            perf["constraints"] = stats.constraintsCount;
            perf["texture_mb"] = Math.Round(stats.textureMegabytes ?? 0f, 1);
            return perf;
        }

        static JArray Views(GameObject go, string npc)
        {
            string sub = npc + "/";
            Directory.CreateDirectory("Captures/" + npc);
            Transform head = go.GetComponent<Animator>().GetBoneTransform(HumanBodyBones.Head);
            float h = head != null ? go.transform.InverseTransformPoint(head.position).y + 0.2f : 1.8f;
            float c2 = h * 0.5f, v = h * 1.08f;
            var views = new JArray();
            views.Add(Capture.Shot(npc, sub + "front.png", 0f, 0f, c2, v, 1100, 1100));
            views.Add(Capture.Shot(npc, sub + "three_quarter.png", 35f, 8f, c2, v, 1100, 1100));
            views.Add(Capture.Shot(npc, sub + "side.png", 90f, 0f, c2, v, 700, 1100));
            views.Add(Capture.Shot(npc, sub + "back.png", 180f, 0f, c2, v, 1100, 1100));
            var desc = go.GetComponent<VRCAvatarDescriptor>();
            float eyeY = desc != null ? desc.ViewPosition.y : h * 0.92f;
            views.Add(Capture.Shot(npc, sub + "face.png", 0f, 0f, eyeY - 0.01f, 0.36f, 900, 900));
            views.Add(Capture.Shot(npc, sub + "face_three_quarter.png", 40f, 5f, eyeY - 0.01f, 0.36f, 900, 900));
            views.Add(PoseTest(go, sub + "pose.png", h));
            return views;
        }

        static void Check(GameObject go, JObject spec, JArray checks)
        {
            var animator = go.GetComponent<Animator>();
            bool human = animator != null && animator.avatar != null && animator.avatar.isValid && animator.avatar.isHuman;
            Add(checks, "humanoid avatar valid", human, human ? animator.avatar.name : "no valid humanoid avatar");
            if (human)
            {
                var wrong = new List<string>();
                var bones = new HashSet<string>(go.GetComponentsInChildren<Transform>(true).Select(t => t.name));
                foreach (var kv in Assembler.HumanMap)
                {
                    if (!bones.Contains(kv.Value)) continue;
                    Transform t = animator.GetBoneTransform(kv.Key);
                    if (t == null || t.name != kv.Value) wrong.Add(kv.Key + "=" + (t == null ? "none" : t.name));
                }
                Add(checks, "humanoid bones on the game rig's bones", wrong.Count == 0, string.Join(", ", wrong.ToArray()));
                // the spine as VRChat expects it: each humanoid bone the direct child of the one before
                var chain = new[] { HumanBodyBones.Hips, HumanBodyBones.Spine, HumanBodyBones.Chest, HumanBodyBones.UpperChest, HumanBodyBones.Neck, HumanBodyBones.Head }
                    .Select(b => animator.GetBoneTransform(b)).Where(t => t != null).ToList();
                var gaps = new List<string>();
                for (int i = 1; i < chain.Count; i++)
                    if (chain[i].parent != chain[i - 1]) gaps.Add(chain[i - 1].name + " .. " + chain[i].parent.name + " .. " + chain[i].name);
                Add(checks, "spine chain without extra bones", gaps.Count == 0 && chain.Count >= 5,
                    gaps.Count == 0 ? string.Join(" > ", chain.Select(t => t.name + " " + go.transform.InverseTransformPoint(t.position).y.ToString("F2", Inv)).ToArray()) : string.Join("; ", gaps.ToArray()));
                // VRChat's rig rules (creators.vrchat.com/avatars/rig-requirements)
                var rules = new List<string>();
                Func<HumanBodyBones, Transform> hb = b => animator.GetBoneTransform(b);
                foreach (var pair in new[] {
                    new[] { HumanBodyBones.LeftUpperArm, HumanBodyBones.LeftLowerArm }, new[] { HumanBodyBones.LeftLowerArm, HumanBodyBones.LeftHand },
                    new[] { HumanBodyBones.RightUpperArm, HumanBodyBones.RightLowerArm }, new[] { HumanBodyBones.RightLowerArm, HumanBodyBones.RightHand },
                    new[] { HumanBodyBones.LeftUpperLeg, HumanBodyBones.LeftLowerLeg }, new[] { HumanBodyBones.LeftLowerLeg, HumanBodyBones.LeftFoot },
                    new[] { HumanBodyBones.RightUpperLeg, HumanBodyBones.RightLowerLeg }, new[] { HumanBodyBones.RightLowerLeg, HumanBodyBones.RightFoot } })
                {
                    Transform par = hb(pair[0]), child = hb(pair[1]);
                    if (par == null || child == null || par.childCount == 0 || par.GetChild(0) != child) rules.Add(pair[1] + " is not the first child of " + pair[0]);
                }
                Transform hipsT = hb(HumanBodyBones.Hips);
                if (hipsT == null || hipsT.parent == null || hipsT.parent.parent != go.transform || hipsT.GetSiblingIndex() != 0) rules.Add("Hips is not the first bone under the Armature");
                Transform chestT = hb(HumanBodyBones.UpperChest) ?? hb(HumanBodyBones.Chest);
                foreach (var b in new[] { HumanBodyBones.Neck, HumanBodyBones.LeftShoulder, HumanBodyBones.RightShoulder })
                    if (hb(b) == null || hb(b).parent != chestT) rules.Add(b + " is not a direct child of the chest");
                // no bone between a humanoid bone and its humanoid parent (the jaw hangs under the face rig's own root: left)
                var mapped = new HashSet<Transform>(Enum.GetValues(typeof(HumanBodyBones)).Cast<HumanBodyBones>().Where(b => b != HumanBodyBones.LastBone).Select(hb).Where(t => t != null));
                foreach (Transform t in mapped)
                    if (t != hipsT && !mapped.Contains(t.parent)) rules.Add(t.parent.name + " sits between " + t.name + " and its humanoid parent");
                Add(checks, "VRChat rig rules (first children, Hips under Armature, chest parenting, no extra bones)", rules.Count == 0, string.Join("; ", rules.ToArray()));
                var required = new[] { HumanBodyBones.LeftThumbProximal, HumanBodyBones.LeftIndexProximal, HumanBodyBones.LeftMiddleProximal,
                    HumanBodyBones.LeftRingProximal, HumanBodyBones.LeftLittleProximal, HumanBodyBones.Chest, HumanBodyBones.Neck,
                    HumanBodyBones.LeftShoulder, HumanBodyBones.LeftToes, HumanBodyBones.LeftEye };
                var absent = required.Where(b => animator.GetBoneTransform(b) == null).Select(b => b.ToString()).ToArray();
                // the mouth at rest: whatever the humanoid muscles are set to, nothing of the face may move (a mapped jaw
                // follows "Jaw Close", which VRChat's default animations leave at 0 = an open mouth)
                {
                    var hph = new HumanPoseHandler(animator.avatar, go.transform);
                    var all = go.GetComponentsInChildren<Transform>(true);
                    // SetHumanPose moves the hips too: positions and rotations are both put back
                    var saved = all.ToDictionary(t => t, t => t.localRotation);
                    var savedPos = all.ToDictionary(t => t, t => t.localPosition);
                    Transform jawT = all.FirstOrDefault(t => t.name == Assembler.JawBone);
                    float moved = 0f;
                    try
                    {
                        var hp = new HumanPose();
                        hph.GetHumanPose(ref hp);
                        for (int i = 0; i < hp.muscles.Length; i++) hp.muscles[i] = 0f;
                        Quaternion before = jawT != null ? jawT.localRotation : Quaternion.identity;
                        hph.SetHumanPose(ref hp);
                        if (jawT != null) moved = Quaternion.Angle(before, jawT.localRotation);
                    }
                    finally
                    {
                        hph.Dispose();
                        foreach (var kv in saved) { kv.Key.localRotation = kv.Value; kv.Key.localPosition = savedPos[kv.Key]; }
                    }
                    Add(checks, "mouth closed whatever the humanoid muscles do", jawT != null && moved < 0.5f,
                        jawT == null ? "no jaw bone" : "the jaw turns " + moved.ToString("F1", Inv) + " deg with every muscle at 0");
                }
                // the SDK's full-body test (VRCSdkControlPanelAvatarBuilder.AnalyzeIK): world up seen in the hips' axes,
                // then turned by each thigh's axes, must point down (at least 175 degrees)
                {
                    Transform pel = animator.GetBoneTransform(HumanBodyBones.Hips);
                    Vector3 hipUp = pel.InverseTransformVector(Vector3.up);
                    float aL = Vector3.Angle(Vector3.up, animator.GetBoneTransform(HumanBodyBones.LeftUpperLeg).TransformVector(hipUp));
                    float aR = Vector3.Angle(Vector3.up, animator.GetBoneTransform(HumanBodyBones.RightUpperLeg).TransformVector(hipUp));
                    Add(checks, "pelvis-thigh angle for full-body tracking (SDK test, at least 175)", aL >= 175f && aR >= 175f,
                        "left " + aL.ToString("F1", Inv) + ", right " + aR.ToString("F1", Inv) + " degrees");
                }
                Add(checks, "fingers, chest, toes, eyes mapped", absent.Length == 0, string.Join(", ", absent));
            }

            // every part of the appearance is there, with its mesh and its materials
            var smrs = go.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            var missingParts = spec["parts"].Select(p => (string)p["name"])
                .Where(n => !smrs.Any(s => s.name == (Assembler.IsFacePart(n) ? Assembler.FaceName : n) && s.sharedMesh != null)).ToList();
            Add(checks, "every part of the appearance built", missingParts.Count == 0,
                missingParts.Count == 0 ? spec["parts"].Count() + " parts in " + smrs.Length + " meshes" : "missing: " + string.Join(", ", missingParts.ToArray()));
            var bad = new List<string>();
            int slots = 0;
            foreach (var r in smrs)
                foreach (Material m in r.sharedMaterials)
                {
                    slots++;
                    if (m == null) { bad.Add("empty slot on " + r.name); continue; }
                    if (m.shader == null || m.shader.name == "Hidden/InternalErrorShader") bad.Add(m.name + " has no shader");
                    else if (m.HasProperty("_MainTex") && m.mainTexture == null && m.color == Color.white) bad.Add(m.name + " has no colour texture");
                }
            Add(checks, "materials and textures", bad.Count == 0, bad.Count == 0 ? slots + " slots" : string.Join("; ", bad.Distinct().ToArray()));
            var gone = spec["missing"] != null ? spec["missing"].Select(t => (string)t).ToList() : new List<string>();
            Add(checks, "every referenced game texture exported", gone.Count == 0, string.Join(", ", gone.ToArray()));

            // size and placement: standing on the ground, human-sized, facing +Z
            if (smrs.Length > 0 && human)
            {
                var baked = new Mesh();
                float minY = float.MaxValue, maxY = float.MinValue;
                foreach (var smr in smrs)
                {
                    if (smr.sharedMesh == null) continue;
                    smr.BakeMesh(baked, true);
                    Matrix4x4 toRoot = go.transform.worldToLocalMatrix * smr.transform.localToWorldMatrix;
                    foreach (Vector3 p in baked.vertices) { float y = toRoot.MultiplyPoint3x4(p).y; if (y < minY) minY = y; if (y > maxY) maxY = y; }
                }
                UnityEngine.Object.DestroyImmediate(baked);
                bool sizeOk = Mathf.Abs(minY) < 0.05f && maxY > 1.2f && maxY < 2.4f;
                Add(checks, "stands on the ground, human height", sizeOk, "lowest " + minY.ToString("F3", Inv) + " m, highest " + maxY.ToString("F3", Inv) + " m");
                Transform lt = animator.GetBoneTransform(HumanBodyBones.LeftToes) ?? animator.GetBoneTransform(HumanBodyBones.LeftFoot);
                Transform lf = animator.GetBoneTransform(HumanBodyBones.LeftFoot);
                Transform lh = animator.GetBoneTransform(HumanBodyBones.LeftHand), rh = animator.GetBoneTransform(HumanBodyBones.RightHand);
                Vector3 toe = go.transform.InverseTransformPoint(lt.position), foot = go.transform.InverseTransformPoint(lf.position);
                Vector3 l = go.transform.InverseTransformPoint(lh.position), r = go.transform.InverseTransformPoint(rh.position);
                Add(checks, "faces +Z, left side at -X", (lt == lf || toe.z > foot.z) && l.x < 0f, "");
                Add(checks, "T-pose: arms level", Mathf.Abs(l.y - r.y) < 0.02f && (r.x - l.x) > 1.0f, "hands " + (r.x - l.x).ToString("F2", Inv) + " m apart");
            }

            var desc = go.GetComponent<VRCAvatarDescriptor>();
            Add(checks, "avatar descriptor with a view point", desc != null && desc.ViewPosition.y > 1.0f, desc == null ? "none" : "view " + desc.ViewPosition.ToString("F3")
                + ", lip sync " + desc.lipSync + ", eye look " + desc.enableEyeLook);
            // lip sync and blinking: fifteen visemes and the blink on the Face mesh, each moving something
            SkinnedMeshRenderer faceR = FaceShapes.Face(go);
            if (spec["face_poses"] != null && spec["face_poses"].Type == JTokenType.String)
            {
                var problems = new List<string>();
                if (faceR == null) problems.Add("no Face mesh");
                else
                {
                    Mesh fm = faceR.sharedMesh;
                    var dv = new Vector3[fm.vertexCount];
                    foreach (string shape in FaceShapes.Visemes.Concat(new[] { FaceShapes.Blink, FaceShapes.LookUp, FaceShapes.LookDown }))
                    {
                        int idx = fm.GetBlendShapeIndex(shape);
                        if (idx < 0) { problems.Add(shape + " missing"); continue; }
                        if (shape == "vrc.v_sil") continue;
                        fm.GetBlendShapeFrameVertices(idx, 0, dv, null, null);
                        if (dv.Max(d => d.sqrMagnitude) < 0.0005f * 0.0005f) problems.Add(shape + " moves nothing");
                    }
                    if (desc == null || desc.lipSync != VRC.SDKBase.VRC_AvatarDescriptor.LipSyncStyle.VisemeBlendShape || desc.VisemeSkinnedMesh != faceR
                        || desc.VisemeBlendShapes == null || desc.VisemeBlendShapes.Length != 15) problems.Add("the descriptor's lip sync is not set to the visemes");
                    if (desc == null || desc.customEyeLookSettings.eyelidType != VRCAvatarDescriptor.EyelidType.Blendshapes
                        || desc.customEyeLookSettings.eyelidsSkinnedMesh != faceR) problems.Add("the descriptor's eyelids are not set to the blink shape");
                }
                if (faceR != null)
                {
                    var open = FaceShapes.LastOpenings;
                    var tooWide = open.Where(kv => FaceShapes.MaxOpening.ContainsKey(kv.Key) && kv.Value > FaceShapes.MaxOpening[kv.Key] + 0.5f)
                        .Select(kv => kv.Key + " " + kv.Value.ToString("F0", Inv) + " mm").ToList();
                    Add(checks, "visemes open the mouth like talking, not shouting", open.Count > 0 && tooWide.Count == 0,
                        open.Count == 0 ? "lips not found" : tooWide.Count > 0 ? string.Join(", ", tooWide.ToArray())
                        : string.Join(" ", open.Select(kv => kv.Key.Replace("vrc.v_", "") + " " + kv.Value.ToString("F0", Inv)).ToArray()) + " (mm)");
                }
                // the lids follow the gaze without closing: at the eye-look angle the game moves the upper lid about
                // half as far as a blink (rich_14 before: LookDown = 100% of a blink, closing on every glance down)
                if (faceR != null)
                {
                    float blinkMm = FaceShapes.Travel(faceR.sharedMesh, FaceShapes.Blink) * 1000f;
                    float downMm = FaceShapes.Travel(faceR.sharedMesh, FaceShapes.LookDown) * 1000f, upMm = FaceShapes.Travel(faceR.sharedMesh, FaceShapes.LookUp) * 1000f;
                    // a closing lid turns ~90 degrees: its tangents must turn too, or the normal map lights it wrongly
                    Mesh fmT = faceR.sharedMesh; int bi = fmT.GetBlendShapeIndex(FaceShapes.Blink);
                    float tanTurn = 0f;
                    if (bi >= 0 && fmT.tangents.Length == fmT.vertexCount)
                    {
                        var bdt = new Vector3[fmT.vertexCount];
                        fmT.GetBlendShapeFrameVertices(bi, 0, new Vector3[fmT.vertexCount], new Vector3[fmT.vertexCount], bdt);
                        tanTurn = bdt.Max(x => x.magnitude);
                    }
                    var fadeUv = new List<Vector2>(); fmT.GetUVs(3, fadeUv);
                    int fadeN = fadeUv.Count(x => x.x > 0.99f);
                    Add(checks, "eyelid skin the blink unfolds has its normal map faded (UV3)", fadeN > 20,
                        fadeN + " vertices fully faded");
                    Add(checks, "blend shapes carry tangents (the closed lid is lit like skin)", fmT.tangents.Length != fmT.vertexCount || tanTurn > 0.3f,
                        fmT.tangents.Length != fmT.vertexCount ? "mesh has no tangents" : "Blink turns tangents by up to " + tanTurn.ToString("F2", Inv) + " (unit length)");
                    Add(checks, "lids follow the gaze without closing (LookDown well under a blink)", blinkMm > 1f && downMm > 0.5f && downMm <= 0.6f * blinkMm,
                        "blink " + blinkMm.ToString("F1", Inv) + " mm, LookDown " + downMm.ToString("F1", Inv) + " mm (" + (downMm / Mathf.Max(0.001f, blinkMm) * 100f).ToString("F0", Inv)
                        + "%), LookUp " + upMm.ToString("F1", Inv) + " mm; eyes turn " + AvatarBuilder.EyeDownDeg.ToString("F0", Inv) + " deg down / " + AvatarBuilder.EyeUpDeg.ToString("F0", Inv) + " up");
                }
                Add(checks, "visemes and blink", problems.Count == 0, problems.Count == 0 ? faceR.sharedMesh.blendShapeCount + " blend shapes on Face" : string.Join("; ", problems.ToArray()));
            }
            // the bounds hold every vertex in the rest pose (else a mesh disappears when its box leaves the view)
            {
                var probeB = new Mesh(); int outside = 0; string where = "";
                foreach (var r in go.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(r2 => r2.sharedMesh != null))
                {
                    r.BakeMesh(probeB, true);
                    Matrix4x4 toRoot = r.rootBone.worldToLocalMatrix * r.transform.localToWorldMatrix;
                    int o = probeB.vertices.Count(v => !r.localBounds.Contains(toRoot.MultiplyPoint3x4(v)));
                    if (o > 0) { outside += o; where = r.name; }
                }
                UnityEngine.Object.DestroyImmediate(probeB);
                Add(checks, "every mesh's bounds hold the whole avatar", outside == 0, outside == 0 ? "" : outside + " vertices outside (" + where + ")");
            }
            // every renderer lit from the same probe position (else a seam at the neck in worlds with light probes)
            var anchors = go.GetComponentsInChildren<Renderer>(true).Select(r => r.probeAnchor).Distinct().ToList();
            Add(checks, "one light-probe anchor for every mesh", anchors.Count == 1 && anchors[0] != null, string.Join(", ", anchors.Select(a2 => a2 == null ? "none" : a2.name).ToArray()));
            // fingers straight in the rest pose: the humanoid's "open hand" (else a full curl goes into the palm)
            if (human)
            {
                float bent = 0f; string where = "";
                foreach (string f in new[] { "Index", "Middle", "Ring", "Little" })
                    foreach (string sd in new[] { "Left", "Right" })
                    {
                        Transform a1 = animator.GetBoneTransform((HumanBodyBones)Enum.Parse(typeof(HumanBodyBones), sd + f + "Proximal"));
                        Transform a2 = animator.GetBoneTransform((HumanBodyBones)Enum.Parse(typeof(HumanBodyBones), sd + f + "Intermediate"));
                        Transform a3 = animator.GetBoneTransform((HumanBodyBones)Enum.Parse(typeof(HumanBodyBones), sd + f + "Distal"));
                        if (a1 == null || a2 == null || a3 == null) continue;
                        float ang = Vector3.Angle(a2.position - a1.position, a3.position - a2.position);
                        if (ang > bent) { bent = ang; where = sd + " " + f; }
                    }
                Add(checks, "fingers straight in the rest pose", bent < 10f, "most bent: " + where + " " + bent.ToString("F1", Inv) + " degrees");
            }
            int over = go.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(r => r.sharedMesh != null).Sum(r => r.sharedMesh.GetBonesPerVertex().Count(c => c > 4));
            Add(checks, "at most 4 bone weights per vertex (what VRChat skins with)", over == 0, over == 0 ? "" : over + " vertices have more");
            // the 4 kept weights must still follow the game's skinning when the hair chains and twist bones move on their own
            // The fault this guards (VR 2026-12-05, hair "waves of triangles"): a vertex's weight handed to ANOTHER hair
            // chain, so it follows the wrong strand when PhysBones move them apart (rich_14: 3,522 hair vertices before
            // the fix, 3 after). Spread-out hair (8 bones over several chains) cannot be matched exactly with 4 weights:
            // the millimetres are reported, with only a loose limit (queen_14's skater cut: 95% within 5.9, worst 15 mm,
            // and renders with every chain swung show whole strands).
            int movingV = Assembler.LastMovingVertices, wrongChain = Assembler.LastWrongChain;
            Add(checks, "hair chains and twist bones keep their own vertices when weights are reduced to 4",
                movingV >= 0 && wrongChain <= Math.Max(5, movingV / 100) && Assembler.LastHoldOutMm < 25f,
                wrongChain + " of " + movingV + " reduced vertices lost >30% of their weight to another chain; unseen pose: 95% within "
                + Assembler.LastHoldOutP95Mm.ToString("F1", Inv) + " mm, worst " + Assembler.LastHoldOutMm.ToString("F1", Inv) + " mm");
            int wantPb = AvatarBuilder.DangleRoots(go).Count;
            int pb = go.GetComponentsInChildren<VRCPhysBone>(true).Length;
            Add(checks, "PhysBones on the dangle chains", pb >= wantPb, pb + " of " + wantPb);
            if (wantPb > 0)
            {
                // colliders on the head and neck, on every chain that can reach them; no chain point starts inside one
                var cols = go.GetComponentsInChildren<VRCPhysBoneCollider>(true);
                var pbs = go.GetComponentsInChildren<VRCPhysBone>(true);
                bool allUse = pbs.All(x => cols.All(c => !AvatarBuilder.Reaches(x.GetRootTransform(), c) || (x.colliders != null && x.colliders.Contains(c))))
                    && cols.All(c => pbs.Any(x => x.colliders != null && x.colliders.Contains(c)));
                float worst = float.MaxValue;
                foreach (var pt in AvatarBuilder.ChainPoints(go))
                    foreach (var c in cols) worst = Mathf.Min(worst, AvatarBuilder.Distance(c, pt));
                int checksCount = pbs.Sum(x => (x.colliders == null ? 0 : x.colliders.Count) * x.GetRootTransform().GetComponentsInChildren<Transform>(true).Length);
                Add(checks, "head, neck and shoulder colliders on every chain that can reach them, none unused, no chain point starts inside one",
                    cols.Length >= 1 && allUse && worst > 0f,
                    cols.Length + " colliders, " + (allUse ? "on every chain in reach" : "MISSING on a chain in reach, or unused") + ", ~" + checksCount + " collision checks"
                    + ", nearest chain point " + (worst * 1000f).ToString("F0", Inv) + " mm outside");
            }
            // fingers parallel in the rest pose (the humanoid reads the rest pose as "no spread")
            {
                var anF = go.GetComponent<Animator>(); var fan = new List<string>(); float worstFan = 0f;
                foreach (string side in new[] { "Left", "Right" })
                {
                    Transform handF = anF.GetBoneTransform((HumanBodyBones)Enum.Parse(typeof(HumanBodyBones), side + "Hand"));
                    Transform midF = anF.GetBoneTransform((HumanBodyBones)Enum.Parse(typeof(HumanBodyBones), side + "MiddleProximal"));
                    if (handF == null || midF == null) continue;
                    Vector3 along = (midF.position - handF.position).normalized;
                    foreach (string f in new[] { "Index", "Middle", "Ring", "Little" })
                    {
                        Transform p1 = anF.GetBoneTransform((HumanBodyBones)Enum.Parse(typeof(HumanBodyBones), side + f + "Proximal"));
                        Transform p2 = anF.GetBoneTransform((HumanBodyBones)Enum.Parse(typeof(HumanBodyBones), side + f + "Intermediate"));
                        if (p1 == null || p2 == null) continue;
                        float ang = Vector3.Angle(along, p2.position - p1.position);
                        worstFan = Mathf.Max(worstFan, ang);
                        if (ang > 5f) fan.Add(side + f + " " + ang.ToString("F0", Inv));
                    }
                }
                Add(checks, "fingers parallel in the rest pose (no built-in spread)", fan.Count == 0,
                    fan.Count > 0 ? "degrees off the hand's direction: " + string.Join(", ", fan.ToArray()) : "at most " + worstFan.ToString("F1", Inv) + " degrees off the hand's direction");
            }
            Add(checks, "PipelineManager on the avatar (the SDK cannot build without it)", go.GetComponent<VRC.Core.PipelineManager>() != null, "");
            var twistBones = go.GetComponentsInChildren<Transform>(true).Where(t => t.name.Contains("_Wrist_") && t.name.EndsWith("_JNT")).ToList();
            int cons = twistBones.Count(t => t.GetComponent<VRCRotationConstraint>() != null);
            Add(checks, "forearm twist bones constrained", cons >= twistBones.Count, cons + " of " + twistBones.Count);
            // the half-way shoulder bones: constrained at half weight to the arm side, and carrying skin
            var halves = go.GetComponentsInChildren<Transform>(true).Where(t => t.name.EndsWith(Assembler.ShoulderHalfSuffix)).ToList();
            var halfBad = halves.Where(t => { var c = t.GetComponent<VRCRotationConstraint>();
                return c == null || !c.IsActive || c.Sources.Count != 1 || c.Sources[0].SourceTransform == null || Mathf.Abs(c.GlobalWeight - 0.5f) > 0.01f
                    || !go.GetComponentsInChildren<SkinnedMeshRenderer>(true).Any(r => r.bones.Contains(t)); }).Select(t => t.name).ToList();
            Add(checks, "half-way shoulder bones turn half as far as the arm and carry the shoulder skin", halves.Count == 2 && halfBad.Count == 0,
                halves.Count + " bones" + (halfBad.Count > 0 ? ", not set: " + string.Join(", ", halfBad.ToArray()) : ""));
            // the upper-arm roll bones follow the shoulder about the arm's axis: more near the shoulder, less near the elbow
            var rollBones = go.GetComponentsInChildren<Transform>(true).Where(t => t.name.Contains("_SHL_") && t.name.EndsWith("_JNT")).ToList();
            var rollBad = rollBones.Where(t => { var c = t.GetComponent<VRCRotationConstraint>();
                return c == null || !c.IsActive || c.Sources.Count != 1 || c.Sources[0].SourceTransform == null || c.Sources[0].SourceTransform != t.parent.parent
                    || c.GlobalWeight <= 0.05f || c.GlobalWeight >= 0.95f; }).Select(t => t.name).ToList();
            Add(checks, "upper-arm roll bones spread the roll between shoulder and elbow", rollBad.Count == 0,
                rollBad.Count > 0 ? "not set: " + string.Join(", ", rollBad.ToArray())
                : string.Join(", ", rollBones.Select(t => t.name.Replace("_JNT", "") + " " + t.GetComponent<VRCRotationConstraint>().GlobalWeight.ToString("F2", Inv)).ToArray()) + " (share of the shoulder's roll kept)");
        }

        // What is in memory can look right while the files do not: the saved prefab and scene are read back as text and
        // every mesh, avatar and material they name must be a file of this project.
        static void CheckSaved(string dir, string npc, JArray checks)
        {
            var bad = new List<string>(); int refs = 0;
            foreach (string file in new[] { dir + "/" + npc + ".prefab", dir + "/" + npc + ".unity" })
            {
                if (!File.Exists(file)) { bad.Add(file + " not written"); continue; }
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(file),
                    @"(m_Mesh|m_Avatar|m_SourcePrefab): \{fileID: -?\d+, guid: ([0-9a-f]{32})"))
                {
                    refs++;
                    string path = AssetDatabase.GUIDToAssetPath(m.Groups[2].Value);
                    if (string.IsNullOrEmpty(path) || !File.Exists(path)) bad.Add(Path.GetFileName(file) + ": " + m.Groups[1].Value + " " + m.Groups[2].Value + " is no file");
                }
                if (file.EndsWith(".prefab") && !File.ReadAllText(file).Contains("m_Mesh: {fileID: 4300000")) bad.Add("the prefab names no mesh");
            }
            // and as Unity has it imported
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(dir + "/" + npc + ".prefab");
            if (prefab == null) bad.Add("the prefab does not load");
            else
            {
                int empty = prefab.GetComponentsInChildren<SkinnedMeshRenderer>(true).Count(r => r.sharedMesh == null);
                if (empty > 0) bad.Add(empty + " renderers of the imported prefab have no mesh");
                var pa = prefab.GetComponent<Animator>();
                if (pa == null || pa.avatar == null) bad.Add("the imported prefab has no humanoid avatar");
            }
            Add(checks, "saved prefab and scene point at existing files", bad.Count == 0, bad.Count == 0 ? refs + " references" : string.Join("; ", bad.Distinct().Take(6).ToArray()));
        }

        // bends an arm, a knee, turns the head, opens the jaw; renders; puts everything back
        static string PoseTest(GameObject go, string file, float height)
        {
            var an = go.GetComponent<Animator>();
            var all = go.GetComponentsInChildren<Transform>(true);
            var saved = all.ToDictionary(t => t, t => t.localRotation);
            try
            {
                Transform root = go.transform;
                Turn(an, HumanBodyBones.RightUpperArm, Quaternion.AngleAxis(-60f, root.forward));
                Turn(an, HumanBodyBones.RightLowerArm, Quaternion.AngleAxis(-80f, root.up));
                Turn(an, HumanBodyBones.LeftUpperArm, Quaternion.AngleAxis(70f, root.forward));
                Turn(an, HumanBodyBones.LeftUpperLeg, Quaternion.AngleAxis(-45f, root.right));
                Turn(an, HumanBodyBones.LeftLowerLeg, Quaternion.AngleAxis(70f, root.right));
                Turn(an, HumanBodyBones.Head, Quaternion.AngleAxis(25f, root.up));
                var desc = go.GetComponent<VRCAvatarDescriptor>();
                if (desc != null && desc.lipSyncJawBone != null) desc.lipSyncJawBone.localRotation = desc.lipSyncJawOpen;
                return Capture.Shot(go.name, file, -20f, 5f, height * 0.5f, height * 1.08f, 900, 1100);
            }
            finally
            {
                foreach (var kv in saved) kv.Key.localRotation = kv.Value;
                foreach (Transform t in all)
                    if (t != go.transform) PrefabUtility.RevertObjectOverride(t, InteractionMode.AutomatedAction);
            }
        }

        static void Turn(Animator an, HumanBodyBones bone, Quaternion worldDelta)
        {
            Transform t = an.GetBoneTransform(bone);
            if (t != null) t.rotation = worldDelta * t.rotation;
        }
    }
}
