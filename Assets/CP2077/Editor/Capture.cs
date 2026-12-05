// Verification renders: a temporary camera looks at a scene object and writes PNGs to <project>/Captures (not in git).
using System.IO;
using UnityEngine;

namespace Cp2077
{
    public static class Capture
    {
        // yaw 0 = camera in front of the avatar (avatars face +Z). centre/height in metres relative to the object.
        public static string Shot(string objectName, string file, float yaw, float pitch, float centreY, float viewHeight, int w, int h)
        {
            return ShotAt(objectName, file, yaw, pitch, new Vector3(0f, centreY, 0f), viewHeight, w, h);
        }

        // centre = the point looked at, in the object's local space
        public static string ShotAt(string objectName, string file, float yaw, float pitch, Vector3 centre, float viewHeight, int w, int h)
        {
            var go = GameObject.Find(objectName);
            if (go == null) return "no object " + objectName;
            foreach (var smr in go.GetComponentsInChildren<SkinnedMeshRenderer>())
                smr.forceMatrixRecalculationPerRender = true;   // editor-only: an idle editor renders stale skinning
            var camGo = new GameObject("__cp2077_capture");
            // A scene made a moment ago has no ambient light yet (Unity computes it later, and never in batch mode):
            // the shaded side would come out black. A flat ambient for the shot, put back afterwards.
            var ambientMode = RenderSettings.ambientMode; Color ambient = RenderSettings.ambientLight;
            RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Flat;
            RenderSettings.ambientLight = new Color(0.42f, 0.44f, 0.5f);
            // the same for reflections: a scene loaded a moment ago has no environment map yet, and metal comes out black
            var reflMode = RenderSettings.defaultReflectionMode; Texture reflMap = RenderSettings.customReflectionTexture;
            RenderSettings.defaultReflectionMode = UnityEngine.Rendering.DefaultReflectionMode.Custom;
            RenderSettings.customReflectionTexture = StudioSky();
            try
            {
                var cam = camGo.AddComponent<Camera>();
                cam.orthographic = true;
                cam.orthographicSize = viewHeight * 0.5f;
                cam.nearClipPlane = 0.01f;
                cam.farClipPlane = 20f;
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = new Color(0.35f, 0.36f, 0.4f, 1f);
                Vector3 target = go.transform.TransformPoint(centre);
                Quaternion rot = go.transform.rotation * Quaternion.Euler(pitch, 180f + yaw, 0f);
                cam.transform.rotation = rot;
                cam.transform.position = target - rot * Vector3.forward * 5f;
                // a key light from the camera's upper left, so the side being looked at is never in shadow
                var lightGo = new GameObject("__cp2077_capture_light");   // destroyed with the camera object
                lightGo.transform.SetParent(camGo.transform, false);
                var light = lightGo.AddComponent<Light>();
                light.type = LightType.Directional;
                light.intensity = 0.9f;
                lightGo.transform.rotation = rot * Quaternion.Euler(20f, 25f, 0f);
                var rt = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                rt.antiAliasing = 4;
                cam.targetTexture = rt;
                cam.Render();
                RenderTexture.active = rt;
                var tex = new Texture2D(w, h, TextureFormat.RGB24, false);
                tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                tex.Apply();
                RenderTexture.active = null;
                cam.targetTexture = null;
                Directory.CreateDirectory("Captures");
                File.WriteAllBytes("Captures/" + file, tex.EncodeToPNG());
                Object.DestroyImmediate(rt);
                Object.DestroyImmediate(tex);
            }
            finally
            {
                Object.DestroyImmediate(camGo);
                RenderSettings.ambientMode = ambientMode; RenderSettings.ambientLight = ambient;
                RenderSettings.defaultReflectionMode = reflMode; RenderSettings.customReflectionTexture = reflMap;
                foreach (var smr in go.GetComponentsInChildren<SkinnedMeshRenderer>())
                    smr.forceMatrixRecalculationPerRender = false;
            }
            return "Captures/" + file;
        }

        // a plain studio environment for reflections: light above, a soft horizon, a dark floor
        static Cubemap sky;
        static Cubemap StudioSky()
        {
            if (sky != null) return sky;
            const int n = 32;
            sky = new Cubemap(n, TextureFormat.RGBAHalf, true) { hideFlags = HideFlags.HideAndDontSave };
            for (int f = 0; f < 6; f++)
            {
                var px = new Color[n * n];
                for (int y = 0; y < n; y++)
                    for (int x = 0; x < n; x++)
                    {
                        float a = (x + 0.5f) / n * 2f - 1f, b = (y + 0.5f) / n * 2f - 1f;
                        Vector3 d;
                        switch ((CubemapFace)f)
                        {
                            case CubemapFace.PositiveX: d = new Vector3(1, -b, -a); break;
                            case CubemapFace.NegativeX: d = new Vector3(-1, -b, a); break;
                            case CubemapFace.PositiveY: d = new Vector3(a, 1, b); break;
                            case CubemapFace.NegativeY: d = new Vector3(a, -1, -b); break;
                            case CubemapFace.PositiveZ: d = new Vector3(a, -b, 1); break;
                            default: d = new Vector3(-a, -b, -1); break;
                        }
                        float up = d.normalized.y;
                        Color c = up > 0f ? Color.Lerp(new Color(0.75f, 0.76f, 0.78f), new Color(1.5f, 1.5f, 1.55f), up)
                                          : Color.Lerp(new Color(0.75f, 0.76f, 0.78f), new Color(0.12f, 0.12f, 0.13f), Mathf.Sqrt(-up));
                        px[y * n + x] = c;
                    }
                sky.SetPixels(px, (CubemapFace)f);
            }
            sky.Apply(true);
            return sky;
        }

        // front, side, back, three-quarter and a face close-up
        public static string Turnaround(string objectName, string prefix, float height)
        {
            float c = height * 0.5f, v = height * 1.08f;
            Shot(objectName, prefix + "_front.png", 0f, 0f, c, v, 700, 1100);
            Shot(objectName, prefix + "_side.png", 90f, 0f, c, v, 700, 1100);
            Shot(objectName, prefix + "_back.png", 180f, 0f, c, v, 700, 1100);
            Shot(objectName, prefix + "_34.png", 35f, 8f, c, v, 700, 1100);
            return "ok";
        }
    }
}
