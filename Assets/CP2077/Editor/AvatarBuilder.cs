// Turns the assembled character into a VRChat avatar: descriptor (view point, eye look, jaw-bone lip sync),
// PhysBones on the game's dangle chains, rotation constraints on the forearm twist and upper-arm roll bones.
// Adds components only when missing; what is already there is left as it was tuned (force = redo).
using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Dynamics.PhysBone.Components;
using VRC.SDK3.Dynamics.Constraint.Components;
using VRC.Dynamics;

namespace Cp2077
{
    public static class AvatarBuilder
    {
        // how far VRChat's eye look turns the eyes up and down; the lid shapes LookUp/LookDown are baked for these
        // same angles (FaceShapes), so the lids follow the eye instead of closing on every downward glance
        public const float EyeUpDeg = 10f, EyeDownDeg = 14f;

        // the game's physics chains: bones named dyng_*; a chain starts where the parent is not one
        public static List<Transform> DangleRoots(GameObject go)
        {
            return go.GetComponentsInChildren<Transform>(true)
                .Where(t => t.name.StartsWith("dyng_") && (t.parent == null || !t.parent.name.StartsWith("dyng_"))).ToList();
        }

        public static void Setup(GameObject go, bool force, StringBuilder log)
        {
            Transform root = go.transform;
            var animator = go.GetComponent<Animator>();

            // ---- descriptor ----
            var desc = go.GetComponent<VRCAvatarDescriptor>();
            bool fresh = desc == null;
            if (fresh) desc = go.AddComponent<VRCAvatarDescriptor>();
            // the SDK's build refuses an avatar without a PipelineManager (its panel adds one only when the avatar is
            // built by hand from it); the blueprint id stays empty: these avatars are built for local test or private upload
            if (go.GetComponent<VRC.Core.PipelineManager>() == null)
            {
                var pm = go.AddComponent<VRC.Core.PipelineManager>();
                pm.contentType = VRC.Core.PipelineManager.ContentType.avatar;
                EditorUtility.SetDirty(pm);
            }
            if (fresh || force)
            {
                Transform le = animator.GetBoneTransform(HumanBodyBones.LeftEye);
                Transform re = animator.GetBoneTransform(HumanBodyBones.RightEye);
                Transform jaw = go.GetComponentsInChildren<Transform>(true).FirstOrDefault(t => t.name == Assembler.JawBone);    // not a humanoid bone
                Transform head = animator.GetBoneTransform(HumanBodyBones.Head);
                if (le != null && re != null)
                {
                    Vector3 mid = root.InverseTransformPoint((le.position + re.position) * 0.5f);
                    desc.ViewPosition = new Vector3(0f, mid.y, mid.z + 0.02f);
                    desc.enableEyeLook = true;
                    var el = desc.customEyeLookSettings;
                    el.leftEye = le;
                    el.rightEye = re;
                    el.eyeMovement = new VRCAvatarDescriptor.CustomEyeLookSettings.EyeMovements { confidence = 0.5f, excitement = 0.5f };
                    el.eyesLookingStraight = Look(root, le, re, 0f, 0f);
                    el.eyesLookingUp = Look(root, le, re, -EyeUpDeg, 0f);
                    el.eyesLookingDown = Look(root, le, re, EyeDownDeg, 0f);
                    el.eyesLookingLeft = Look(root, le, re, 0f, -16f);
                    el.eyesLookingRight = Look(root, le, re, 0f, 16f);
                    el.eyelidType = VRCAvatarDescriptor.EyelidType.None;
                    // blinking and the lids following the gaze: blend shapes of the Face mesh (FaceShapes)
                    SkinnedMeshRenderer lids = FaceShapes.Face(go);
                    if (lids != null && lids.sharedMesh.GetBlendShapeIndex(FaceShapes.Blink) >= 0)
                    {
                        el.eyelidType = VRCAvatarDescriptor.EyelidType.Blendshapes;
                        el.eyelidsSkinnedMesh = lids;
                        el.eyelidsBlendshapes = new[] { lids.sharedMesh.GetBlendShapeIndex(FaceShapes.Blink),
                            lids.sharedMesh.GetBlendShapeIndex(FaceShapes.LookUp), lids.sharedMesh.GetBlendShapeIndex(FaceShapes.LookDown) };
                    }
                    desc.customEyeLookSettings = el;
                }
                else if (head != null)
                {
                    Vector3 h = root.InverseTransformPoint(head.position);
                    desc.ViewPosition = new Vector3(0f, h.y + 0.06f, h.z + 0.1f);
                }
                SkinnedMeshRenderer faceMesh = FaceShapes.Face(go);
                if (faceMesh != null && FaceShapes.Visemes.All(v => faceMesh.sharedMesh.GetBlendShapeIndex(v) >= 0))
                {
                    // visemes baked from the game's facial poses
                    desc.lipSync = VRC.SDKBase.VRC_AvatarDescriptor.LipSyncStyle.VisemeBlendShape;
                    desc.VisemeSkinnedMesh = faceMesh;
                    desc.VisemeBlendShapes = FaceShapes.Visemes.ToArray();
                }
                else if (jaw != null)
                {
                    // no facial pose library: the jaw bone flaps with the voice
                    desc.lipSync = VRC.SDKBase.VRC_AvatarDescriptor.LipSyncStyle.JawFlapBone;
                    desc.lipSyncJawBone = jaw;
                    desc.lipSyncJawClosed = jaw.localRotation;
                    desc.lipSyncJawOpen = LocalAfterWorldRotation(jaw, Quaternion.AngleAxis(9f, root.right));
                }
                desc.customizeAnimationLayers = false;
                desc.baseAnimationLayers = new[]
                {
                    Layer(VRCAvatarDescriptor.AnimLayerType.Base), Layer(VRCAvatarDescriptor.AnimLayerType.Additive),
                    Layer(VRCAvatarDescriptor.AnimLayerType.Gesture), Layer(VRCAvatarDescriptor.AnimLayerType.Action),
                    Layer(VRCAvatarDescriptor.AnimLayerType.FX)
                };
                desc.specialAnimationLayers = new[]
                {
                    Layer(VRCAvatarDescriptor.AnimLayerType.Sitting), Layer(VRCAvatarDescriptor.AnimLayerType.TPose),
                    Layer(VRCAvatarDescriptor.AnimLayerType.IKPose)
                };
                EditorUtility.SetDirty(desc);
                log.AppendLine("  descriptor: view " + desc.ViewPosition.ToString("F3") + ", lip sync " + desc.lipSync + ", eye look " + desc.enableEyeLook);
            }

            // ---- one light probe for every mesh ----
            // Each renderer otherwise samples the world's light and reflection probes at its own bounds: the head mesh at
            // the head, the body at the hips. In worlds with probes the two got different light and the neck showed a
            // seam (never in the editor, which has no probes). All renderers sample at the chest.
            Transform anchor = animator.GetBoneTransform(HumanBodyBones.UpperChest);
            if (anchor == null) anchor = animator.GetBoneTransform(HumanBodyBones.Chest);
            if (anchor != null)
                foreach (var r in go.GetComponentsInChildren<Renderer>(true)) { r.probeAnchor = anchor; EditorUtility.SetDirty(r); }

            // ---- PhysBones on the game's dangle chains ----
            int added = 0;
            var setPbs = new List<VRCPhysBone>();
            foreach (Transform b in DangleRoots(go))
            {
                var pb = b.GetComponent<VRCPhysBone>();
                if (pb != null && !force) continue;
                if (pb == null) pb = b.gameObject.AddComponent<VRCPhysBone>();
                pb.version = VRCPhysBoneBase.Version.Version_1_1;
                pb.integrationType = VRCPhysBoneBase.IntegrationType.Simplified;
                pb.pull = 0.25f;
                pb.spring = 0.35f;
                pb.stiffness = 0.2f;
                pb.gravity = 0.15f;
                pb.gravityFalloff = 1f;      // no gravity sag in the rest pose
                pb.immobileType = VRCPhysBoneBase.ImmobileType.AllMotion;
                pb.immobile = 0.3f;
                pb.limitType = VRCPhysBoneBase.LimitType.Angle;
                pb.maxAngleX = 25f;
                pb.radius = 0f;
                pb.allowCollision = VRCPhysBoneBase.AdvancedBool.False;
                pb.allowGrabbing = VRCPhysBoneBase.AdvancedBool.False;
                pb.allowPosing = VRCPhysBoneBase.AdvancedBool.False;
                // leaf bones need an end point or they never rotate: at the tip of the mesh the leaf carries, along
                // the chain's direction (or straight down); one more bone length if no mesh hangs from it
                Transform leaf = b;
                while (leaf.childCount > 0) leaf = leaf.GetChild(0);
                Vector3 dirWorld = leaf == b ? Vector3.down * 0.06f : (leaf.position - leaf.parent.position);
                float tip = MeshTip(go, leaf, dirWorld.normalized);
                if (tip > 0.005f) dirWorld = dirWorld.normalized * tip;
                pb.endpointPosition = leaf.InverseTransformVector(dirWorld);
                EditorUtility.SetDirty(pb);
                setPbs.Add(pb);
                added++;
            }
            // colliders after the end points: they must not start with a chain point inside
            var colliders = setPbs.Count > 0 ? Colliders(go, animator, force, log) : new List<VRCPhysBoneColliderBase>();
            foreach (var pb in setPbs) { pb.colliders = colliders.Where(c => Reaches(pb.transform, c)).ToList(); EditorUtility.SetDirty(pb); }
            // a collider no chain can reach costs nothing in game but is noise in the hierarchy: drop it
            var usedCols = go.GetComponentsInChildren<VRCPhysBone>(true).SelectMany(x => x.colliders ?? new List<VRCPhysBoneColliderBase>()).ToList();
            foreach (var c in colliders) if (!usedCols.Contains(c)) { log.AppendLine("  collider on " + c.name + " dropped: no chain reaches it"); Object.DestroyImmediate(c); }
            log.AppendLine("  PhysBones set: " + added + "; forearm twist constraints set: " + ForearmTwist(animator, force)
                + "; upper-arm roll constraints set: " + UpperArmRoll(animator, force)
                + "; half-way shoulder constraints set: " + ShoulderHalf(animator, force));
        }

        // ---- Colliders for the dangle chains (VR test 2026-12-05: hair and earrings swung into the head) ----
        // Two capsules fitted INSIDE each NPC's own skin (vertices drawn with the CP2077/Skin shader, outward-facing):
        // the skull front-to-back above the eyes, the neck through the centre of its cross-section up to the chin.
        // No PhysBone point may start inside one (VRChat would push it out and the hair would jump on load):
        // a collider shrinks to clear every chain point at rest. Both sit on the bones themselves (no extra
        // transforms under humanoid bones). Capsule height = segment + 2 radius (the SDK's convention).
        public const float SkinMargin = 0.003f, RestClearance = 0.002f, MinColliderRadius = 0.02f;

        static List<VRCPhysBoneColliderBase> Colliders(GameObject go, Animator animator, bool force, StringBuilder log)
        {
            var result = HeadColliders(go, animator, force, log);
            result.AddRange(ShoulderColliders(go, animator, force, log));
            return result;
        }

        // How far the mesh carried by a bone (weight > 0.5) reaches along a direction from it; 0 if none.
        static float MeshTip(GameObject go, Transform bone, Vector3 dir)
        {
            float best = 0f;
            foreach (var r in go.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (r.sharedMesh == null) continue;
                int bi = System.Array.IndexOf(r.bones, bone);
                if (bi < 0) continue;
                var bw = r.sharedMesh.boneWeights;
                var baked = new Mesh(); r.BakeMesh(baked, false); var v = baked.vertices; Object.DestroyImmediate(baked);
                for (int i = 0; i < v.Length; i++)
                {
                    var w = bw[i];
                    float m = (w.boneIndex0 == bi ? w.weight0 : 0f) + (w.boneIndex1 == bi ? w.weight1 : 0f) + (w.boneIndex2 == bi ? w.weight2 : 0f) + (w.boneIndex3 == bi ? w.weight3 : 0f);
                    if (m <= 0.5f) continue;
                    best = Mathf.Max(best, Vector3.Dot(r.transform.position + r.transform.rotation * v[i] - bone.position, dir));
                }
            }
            return best;
        }

        // ---- Shoulders (long hair, pigtails): a capsule per side from the inner collarbone to the shoulder joint, on the
        // shoulder bone. Clothes cover the shoulders and the game deletes the skin under them, so it fits inside the
        // outward surface of every mesh that is not itself on a dangle chain (skin or garment, whichever is innermost).
        // Same rest rule: the game's rest pose is right, so a collider shrinks rather than start with a chain point
        // inside it; its job is to stop hair from going deeper than it hangs at rest.
        static List<VRCPhysBoneColliderBase> ShoulderColliders(GameObject go, Animator animator, bool force, StringBuilder log)
        {
            var result = new List<VRCPhysBoneColliderBase>();
            Vector3 up = go.transform.up, fwd = go.transform.forward;
            var surface = BodySurfacePoints(go);
            var points = ChainPoints(go);
            string msg = "";
            foreach (var side in new[] { new[] { HumanBodyBones.LeftShoulder, HumanBodyBones.LeftUpperArm }, new[] { HumanBodyBones.RightShoulder, HumanBodyBones.RightUpperArm } })
            {
                Transform sh = animator.GetBoneTransform(side[0]), arm = animator.GetBoneTransform(side[1]);
                if (sh == null || arm == null) continue;
                // stop short of the joint: past it the armpit and sleeve openings would pinch the fit, and hair lands on top
                Vector3 a0 = Vector3.Lerp(sh.position, arm.position, 0.25f), b0 = Vector3.Lerp(sh.position, arm.position, 0.8f);
                var near = surface.Where(p => (p.Key - b0).magnitude < 0.3f).ToArray();
                if (near.Length == 0) continue;
                float bestR = 0f; Vector3 bestOff = Vector3.zero;
                for (float ou = -0.06f; ou <= 0.0401f; ou += 0.01f)
                    for (float of = -0.04f; of <= 0.0401f; of += 0.01f)
                    {
                        Vector3 off = up * ou + fwd * of, a = a0 + off, b = b0 + off;
                        float r = float.MaxValue;
                        foreach (var p in near)
                        {
                            Vector3 q = ClosestOnSegment(a, b, p.Key);
                            if (Vector3.Dot(p.Value, p.Key - q) <= 0f) continue;
                            float d = (p.Key - q).magnitude;
                            if (d < r) r = d;
                        }
                        if (r < float.MaxValue && r > bestR) { bestR = r; bestOff = off; }
                    }
                float rad = bestR - SkinMargin;
                Vector3 sa = a0 + bestOff, sb = b0 + bestOff;
                foreach (var pt in points) { float d = (pt - ClosestOnSegment(sa, sb, pt)).magnitude - RestClearance; if (d < rad) rad = d; }
                msg += " " + sh.name + " r " + (rad * 100f).ToString("F1") + " cm (fits " + ((bestR - SkinMargin) * 100f).ToString("F1") + ")";
                if (rad >= MinColliderRadius)
                    result.Add(SetCollider(sh, VRCPhysBoneColliderBase.ShapeType.Capsule, (sa + sb) * 0.5f, (sb - sa).normalized, rad, (sb - sa).magnitude + 2f * rad, force));
            }
            if (msg.Length > 0) log.AppendLine("  shoulder colliders:" + msg);
            return result;
        }

        // world position + normal of every vertex of the meshes that do not hang on a dangle chain (current pose)
        static List<KeyValuePair<Vector3, Vector3>> BodySurfacePoints(GameObject go)
        {
            var list = new List<KeyValuePair<Vector3, Vector3>>();
            foreach (var r in go.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (r.sharedMesh == null) continue;
                var bones = r.bones;
                var dangle = new bool[bones.Length];
                for (int i = 0; i < bones.Length; i++) dangle[i] = bones[i] != null && bones[i].name.StartsWith("dyng_");
                if (!dangle.Any(x => x)) { }
                else if (r.sharedMesh.boneWeights.Any(w => (dangle[w.boneIndex0] && w.weight0 > 0f) || (dangle[w.boneIndex1] && w.weight1 > 0f) || (dangle[w.boneIndex2] && w.weight2 > 0f) || (dangle[w.boneIndex3] && w.weight3 > 0f))) continue;
                var baked = new Mesh(); r.BakeMesh(baked, false);
                Vector3[] v = baked.vertices, n = baked.normals; Object.DestroyImmediate(baked);
                for (int i = 0; i < v.Length; i++)
                    list.Add(new KeyValuePair<Vector3, Vector3>(r.transform.position + r.transform.rotation * v[i], (r.transform.rotation * n[i]).normalized));
            }
            return list;
        }

        static List<VRCPhysBoneColliderBase> HeadColliders(GameObject go, Animator animator, bool force, StringBuilder log)
        {
            var result = new List<VRCPhysBoneColliderBase>();
            Transform head = animator.GetBoneTransform(HumanBodyBones.Head), neck = animator.GetBoneTransform(HumanBodyBones.Neck);
            if (head == null || neck == null) return result;
            Vector3 up = go.transform.up, fwd = go.transform.forward;
            var skin = SkinPoints(go);
            if (skin.Count == 0) { log.AppendLine("  colliders: no skin found, none made"); return result; }
            Transform eye = animator.GetBoneTransform(HumanBodyBones.LeftEye);
            float eyeH = eye != null ? Vector3.Dot(eye.position - head.position, up) : 0.05f;

            // skull: outward skin of the head above the ear line
            var headPts = skin.Where(p => Vector3.Dot(p.Key - head.position, up) > -0.02f && (p.Key - head.position).magnitude < 0.3f).ToList();
            Vector3 centroid = headPts.Aggregate(Vector3.zero, (a, p) => a + p.Key) / Mathf.Max(1, headPts.Count);
            var outward = headPts.Where(p => Vector3.Dot(p.Value, p.Key - centroid) > 0f).Select(p => p.Key).ToList();
            float top = outward.Count > 0 ? outward.Max(p => Vector3.Dot(p - head.position, up)) : 0.15f;
            float front = outward.Max(p => Vector3.Dot(p - head.position, fwd)), back = outward.Min(p => Vector3.Dot(p - head.position, fwd));
            // a head is longer than wide: a front-to-back capsule fills the skull far better than one sphere
            Vector3 best = head.position; float bestR = 0f, bestL = 0f, bestVol = 0f;
            var outArr = outward.ToArray();
            for (float L = 0f; L <= 0.06f; L += 0.01f)
                for (float h = eyeH - 0.02f; h <= top - 0.03f; h += 0.005f)
                    for (float f = back + 0.03f; f <= front - 0.03f; f += 0.005f)
                    {
                        Vector3 c = head.position + up * h + fwd * f, e0 = c - fwd * (L * 0.5f), e1 = c + fwd * (L * 0.5f);
                        float r2 = float.MaxValue;
                        foreach (var p in outArr) { float d = (p - ClosestOnSegment(e0, e1, p)).sqrMagnitude; if (d < r2) r2 = d; }
                        float r = Mathf.Sqrt(r2), vol = r * r * (4f / 3f * r + L);
                        if (vol > bestVol) { bestVol = vol; bestR = r; bestL = L; best = c; }
                    }
            float skullR = bestR - SkinMargin;

            // neck: a capsule through the centre of the neck's cross-section (the bones run near the nape), from the
            // neck bone's height up to just below the chin, as thick as fits inside all the outward skin around it
            Vector3 right = go.transform.right;
            System.Func<float, Vector3?> centreAt = h =>
            {
                var band = skin.Where(p => Mathf.Abs(Vector3.Dot(p.Key - head.position, up) - h) < 0.005f).Select(p => p.Key - head.position).ToList();
                var mid = band.Where(p => Mathf.Abs(Vector3.Dot(p, right)) < 0.01f).Select(p => Vector3.Dot(p, fwd)).ToList();
                if (mid.Count < 2) return null;
                float zc = (mid.Min() + mid.Max()) * 0.5f;
                var side = band.Where(p => Mathf.Abs(Vector3.Dot(p, fwd) - zc) < 0.01f).Select(p => Vector3.Dot(p, right)).ToList();
                if (side.Count < 2) return null;
                return head.position + up * h + fwd * zc + right * ((side.Min() + side.Max()) * 0.5f);
            };
            float hNeck = Vector3.Dot(neck.position - head.position, up), hTop = hNeck;
            float lastFront = float.NaN;
            for (float h = hNeck; h <= 0f; h += 0.01f)
            {
                var midF = skin.Where(p => Mathf.Abs(Vector3.Dot(p.Key - head.position, up) - h) < 0.005f && Mathf.Abs(Vector3.Dot(p.Key - head.position, right)) < 0.01f)
                    .Select(p => Vector3.Dot(p.Key - head.position, fwd)).ToList();
                if (midF.Count == 0) continue;
                float frontAt = midF.Max();
                if (!float.IsNaN(lastFront) && frontAt - lastFront > 0.02f) break;      // the chin starts here
                lastFront = frontAt; hTop = h;
            }
            Vector3 a = centreAt(hNeck) ?? neck.position, b = centreAt(hTop) ?? head.position;
            if ((b - a).magnitude < 0.02f) b = a + up * 0.02f;
            float neckR = float.MaxValue;
            foreach (var p in skin)
            {
                if ((p.Key - head.position).magnitude > 0.35f) continue;
                Vector3 q = ClosestOnSegment(a, b, p.Key);
                if (Vector3.Dot(p.Value, p.Key - q) <= 0f) continue;          // outward-facing only
                neckR = Mathf.Min(neckR, (p.Key - q).magnitude);
            }
            neckR -= SkinMargin;

            // no chain point may start inside: shrink to clear them
            var points = ChainPoints(go);
            string shrunk = "";
            foreach (var pt in points)
            {
                float ds = (pt - ClosestOnSegment(best - fwd * (bestL * 0.5f), best + fwd * (bestL * 0.5f), pt)).magnitude - RestClearance;
                if (ds < skullR) { shrunk += " skull " + (skullR * 100f).ToString("F1") + ">" + (ds * 100f).ToString("F1"); skullR = ds; }
                float dn = (pt - ClosestOnSegment(a, b, pt)).magnitude - RestClearance;
                if (dn < neckR) { shrunk += " neck " + (neckR * 100f).ToString("F1") + ">" + (dn * 100f).ToString("F1"); neckR = dn; }
            }

            if (skullR >= MinColliderRadius)
                result.Add(SetCollider(head, VRCPhysBoneColliderBase.ShapeType.Capsule, best, fwd, skullR, bestL + 2f * skullR, force));
            if (neckR >= MinColliderRadius)
                result.Add(SetCollider(neck, VRCPhysBoneColliderBase.ShapeType.Capsule, (a + b) * 0.5f, (b - a).normalized, neckR, (b - a).magnitude + 2f * neckR, force));
            log.AppendLine("  colliders: skull capsule r " + (skullR * 100f).ToString("F1") + " cm, " + ((bestL + 2f * skullR) * 100f).ToString("F1") + " cm long, at " + (Vector3.Dot(best - head.position, up) * 100f).ToString("F1")
                + " cm above the head bone; neck capsule r " + (neckR * 100f).ToString("F1") + " cm" + (shrunk.Length > 0 ? "; shrunk to clear chain points:" + shrunk : ""));
            return result;
        }

        static VRCPhysBoneColliderBase SetCollider(Transform bone, VRCPhysBoneColliderBase.ShapeType shape, Vector3 centreWorld, Vector3 axisWorld, float radius, float height, bool force)
        {
            var c = bone.GetComponent<VRCPhysBoneCollider>();
            if (c != null && !force) return c;
            if (c == null) c = bone.gameObject.AddComponent<VRCPhysBoneCollider>();
            float scale = bone.lossyScale.x;
            c.rootTransform = bone;
            c.shapeType = shape;
            c.radius = radius / scale;
            c.height = height / scale;
            c.position = bone.InverseTransformPoint(centreWorld);
            c.rotation = Quaternion.Inverse(bone.rotation) * Quaternion.FromToRotation(Vector3.up, axisWorld);
            c.insideBounds = false;
            EditorUtility.SetDirty(c);
            return c;
        }

        // world position + normal of every vertex drawn with the skin shader (current pose)
        static List<KeyValuePair<Vector3, Vector3>> SkinPoints(GameObject go)
        {
            var list = new List<KeyValuePair<Vector3, Vector3>>();
            foreach (var r in go.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (r.sharedMesh == null) continue;
                var mats = r.sharedMaterials; var used = new HashSet<int>();
                for (int s = 0; s < r.sharedMesh.subMeshCount && s < mats.Length; s++)
                    if (mats[s] != null && mats[s].shader != null && mats[s].shader.name == "CP2077/Skin")
                        foreach (int i in r.sharedMesh.GetTriangles(s)) used.Add(i);
                if (used.Count == 0) continue;
                var baked = new Mesh();
                r.BakeMesh(baked, false);                     // renderer scale baked in: world = position + rotation * v
                Vector3[] v = baked.vertices, n = baked.normals;
                Object.DestroyImmediate(baked);
                foreach (int i in used)
                    list.Add(new KeyValuePair<Vector3, Vector3>(r.transform.position + r.transform.rotation * v[i], (r.transform.rotation * n[i]).normalized));
            }
            return list;
        }

        // every point of the dangle chains that moves: the bones below each chain root and the end points
        public static List<Vector3> ChainPoints(GameObject go)
        {
            return DangleRoots(go).SelectMany(r => ChainPoints(r)).ToList();
        }

        // the points of one chain (bones below the root, and its end point)
        public static List<Vector3> ChainPoints(Transform root)
        {
            var pts = new List<Vector3>();
            foreach (Transform t in root.GetComponentsInChildren<Transform>(true)) if (t != root) pts.Add(t.position);
            Transform leaf = root;
            while (leaf.childCount > 0) leaf = leaf.GetChild(0);
            var pb = root.GetComponent<VRCPhysBone>();
            pts.Add(pb != null && pb.endpointPosition != Vector3.zero ? leaf.TransformPoint(pb.endpointPosition)
                : leaf.position + (leaf == root ? Vector3.down * 0.06f : leaf.position - leaf.parent.position));
            return pts;
        }

        // distance from a point to a collider's surface (negative inside). The SDK's capsule height INCLUDES the rounded
        // ends: its segment half-length is max(0, height/2 - radius) (VRC.Dynamics ShapeData.UpdateShape, SDK 3.x IL)
        public static float Distance(VRCPhysBoneColliderBase c, Vector3 pt)
        {
            Transform t = c.rootTransform != null ? c.rootTransform : c.transform;
            float sc = t.lossyScale.x, r = c.radius * sc;
            Vector3 centre = t.TransformPoint(c.position), axis = t.rotation * c.rotation * Vector3.up;
            float half = c.shapeType == VRCPhysBoneColliderBase.ShapeType.Capsule ? Mathf.Max(0f, c.height * sc * 0.5f - r) : 0f;
            return (pt - ClosestOnSegment(centre - axis * half, centre + axis * half, pt)).magnitude - r;
        }

        // a chain gets a collider only if it can swing into it: the collider is within the chain's length of its root
        // (each collider on each bone is a PhysBone collision check, which VRChat counts in the performance rank)
        public static bool Reaches(Transform chainRoot, VRCPhysBoneColliderBase c)
        {
            float reach = ChainPoints(chainRoot).Max(p => (p - chainRoot.position).magnitude);
            return Distance(c, chainRoot.position) < reach + 0.01f;
        }

        public static Vector3 ClosestOnSegment(Vector3 a, Vector3 b, Vector3 p)
        {
            Vector3 ab = b - a; float t = ab.sqrMagnitude < 1e-12f ? 0f : Mathf.Clamp01(Vector3.Dot(p - a, ab) / ab.sqrMagnitude);
            return a + ab * t;
        }

        // The game drives the forearm twist bones (l_Wrist_0/1/2_JNT, children of the forearm) from the hand; nothing
        // does in VRChat, and the wrist pinches like a candy wrapper. Each one follows the hand's rotation about the
        // forearm's long axis, by its position along the forearm (0.33 / 0.67 / 0.98). These are not humanoid bones,
        // so constraints on them do not disturb IK.
        static int ForearmTwist(Animator animator, bool force)
        {
            int n = 0;
            foreach (bool left in new[] { true, false })
            {
                Transform fore = animator.GetBoneTransform(left ? HumanBodyBones.LeftLowerArm : HumanBodyBones.RightLowerArm);
                Transform hand = animator.GetBoneTransform(left ? HumanBodyBones.LeftHand : HumanBodyBones.RightHand);
                if (fore == null || hand == null) continue;
                Vector3 along = hand.localPosition;              // the forearm's long axis, in its own space
                int axis = Mathf.Abs(along.x) >= Mathf.Abs(along.y) && Mathf.Abs(along.x) >= Mathf.Abs(along.z) ? 0
                         : Mathf.Abs(along.y) >= Mathf.Abs(along.z) ? 1 : 2;
                foreach (Transform b in fore)
                {
                    if (!b.name.Contains("_Wrist_")) continue;
                    var c = b.GetComponent<VRCRotationConstraint>();
                    if (c != null && !force) continue;
                    if (c == null) c = b.gameObject.AddComponent<VRCRotationConstraint>();
                    float t = Mathf.Clamp01(Vector3.Dot(b.localPosition, along) / along.sqrMagnitude);
                    c.Sources.Clear();
                    c.Sources.Add(new VRCConstraintSource(hand, 1f, Vector3.zero, Vector3.zero));
                    c.GlobalWeight = t;
                    c.RotationAtRest = b.localEulerAngles;
                    c.RotationOffset = (Quaternion.Inverse(hand.rotation) * b.rotation).eulerAngles;
                    c.AffectsRotationX = axis == 0;
                    c.AffectsRotationY = axis == 1;
                    c.AffectsRotationZ = axis == 2;
                    c.SolveInLocalSpace = false;
                    c.Locked = true;
                    c.IsActive = true;
                    EditorUtility.SetDirty(c);
                    n++;
                }
            }
            return n;
        }

        // The upper-arm roll bones (l/r_SHL_0/1_JNT, children of the upper arm at 1/3 and 2/3 of it) carry nearly all
        // the upper-arm skin. Left rigid, the whole arm rolls as one piece and the shoulder seam tears (VR test
        // 2026-12-05). Each one now keeps part of the shoulder's (clavicle's) orientation about the arm's long axis:
        // 2/3 of it at SHL_0, 1/3 at SHL_1, so the roll spreads from the shoulder to the elbow. Measured in Play mode
        // (corporate_03, roll +-60): exact with the arm in the body's frontal plane (T, down, up), about half the
        // correction with the arm stretched forward, never off the arm's axis. Not humanoid bones: IK is untouched.
        static int UpperArmRoll(Animator animator, bool force)
        {
            int n = 0;
            foreach (bool left in new[] { true, false })
            {
                Transform sh = animator.GetBoneTransform(left ? HumanBodyBones.LeftShoulder : HumanBodyBones.RightShoulder);
                Transform arm = animator.GetBoneTransform(left ? HumanBodyBones.LeftUpperArm : HumanBodyBones.RightUpperArm);
                Transform fore = animator.GetBoneTransform(left ? HumanBodyBones.LeftLowerArm : HumanBodyBones.RightLowerArm);
                if (sh == null || arm == null || fore == null) continue;
                Vector3 along = fore.localPosition;              // the upper arm's long axis, in its own space
                int axis = Mathf.Abs(along.x) >= Mathf.Abs(along.y) && Mathf.Abs(along.x) >= Mathf.Abs(along.z) ? 0
                         : Mathf.Abs(along.y) >= Mathf.Abs(along.z) ? 1 : 2;
                foreach (Transform b in arm)
                {
                    if (!b.name.Contains("_SHL_")) continue;
                    var c = b.GetComponent<VRCRotationConstraint>();
                    if (c != null && !force) continue;
                    if (c == null) c = b.gameObject.AddComponent<VRCRotationConstraint>();
                    float t = Mathf.Clamp01(Vector3.Dot(b.localPosition, along) / along.sqrMagnitude);
                    c.Sources.Clear();
                    c.Sources.Add(new VRCConstraintSource(sh, 1f, Vector3.zero, Vector3.zero));
                    c.GlobalWeight = 1f - t;
                    c.RotationAtRest = b.localEulerAngles;
                    c.RotationOffset = (Quaternion.Inverse(sh.rotation) * b.rotation).eulerAngles;
                    c.AffectsRotationX = axis == 0;
                    c.AffectsRotationY = axis == 1;
                    c.AffectsRotationZ = axis == 2;
                    c.SolveInLocalSpace = false;
                    c.Locked = true;
                    c.IsActive = true;
                    EditorUtility.SetDirty(c);
                    n++;
                }
            }
            return n;
        }

        // The half-way shoulder bones (made by Assembler.ShoulderHelpers) turn half as far as the arm. The source is the
        // first roll bone where there is one (it already carries only a third of the arm's roll), else the upper arm.
        static int ShoulderHalf(Animator animator, bool force)
        {
            int n = 0;
            foreach (bool left in new[] { true, false })
            {
                Transform sh = animator.GetBoneTransform(left ? HumanBodyBones.LeftShoulder : HumanBodyBones.RightShoulder);
                Transform arm = animator.GetBoneTransform(left ? HumanBodyBones.LeftUpperArm : HumanBodyBones.RightUpperArm);
                if (sh == null || arm == null) continue;
                Transform b = sh.Find((left ? "l" : "r") + Assembler.ShoulderHalfSuffix);
                if (b == null) continue;
                Transform src = arm;
                foreach (Transform c in arm) if (c.name.Contains("_SHL_0")) src = c;
                var con = b.GetComponent<VRCRotationConstraint>();
                if (con != null && !force) continue;
                if (con == null) con = b.gameObject.AddComponent<VRCRotationConstraint>();
                con.Sources.Clear();
                con.Sources.Add(new VRCConstraintSource(src, 1f, Vector3.zero, Vector3.zero));
                con.GlobalWeight = 0.5f;
                con.RotationAtRest = b.localEulerAngles;
                con.RotationOffset = (Quaternion.Inverse(src.rotation) * b.rotation).eulerAngles;
                con.AffectsRotationX = true; con.AffectsRotationY = true; con.AffectsRotationZ = true;
                con.SolveInLocalSpace = false;
                con.Locked = true;
                con.IsActive = true;
                EditorUtility.SetDirty(con);
                n++;
            }
            return n;
        }

        static VRCAvatarDescriptor.CustomAnimLayer Layer(VRCAvatarDescriptor.AnimLayerType type)
        {
            return new VRCAvatarDescriptor.CustomAnimLayer { type = type, isDefault = true };
        }

        // the bone's local rotation after turning it by `worldDelta` (given in world space)
        static Quaternion LocalAfterWorldRotation(Transform bone, Quaternion worldDelta)
        {
            Quaternion parent = bone.parent != null ? bone.parent.rotation : Quaternion.identity;
            return Quaternion.Inverse(parent) * worldDelta * bone.rotation;
        }

        // pitch > 0 looks down, yaw > 0 looks to the avatar's right
        static VRCAvatarDescriptor.CustomEyeLookSettings.EyeRotations Look(Transform root, Transform le, Transform re, float pitch, float yaw)
        {
            Quaternion d = Quaternion.AngleAxis(yaw, root.up) * Quaternion.AngleAxis(pitch, root.right);
            return new VRCAvatarDescriptor.CustomEyeLookSettings.EyeRotations
            {
                linked = false,
                left = LocalAfterWorldRotation(le, d),
                right = LocalAfterWorldRotation(re, d)
            };
        }
    }
}
