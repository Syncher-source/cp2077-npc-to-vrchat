// Tools > CP2077 > Import NPC: asks where the game and WolvenKit are (once) and for the NPC ID, then runs the pipeline.
using System.IO;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace Cp2077
{
    public class ImportWindow : EditorWindow
    {
        string npcId = "";
        bool reextract, force;
        string result = "";
        Vector2 scroll;

        [MenuItem("Tools/CP2077/Import NPC")]
        static void Open()
        {
            var w = GetWindow<ImportWindow>(true, "Cyberpunk 2077 NPC to VRChat avatar");
            w.minSize = new Vector2(640, 420);
        }

        void OnEnable()
        {
            if (string.IsNullOrEmpty(Settings.GamePath))
                foreach (string guess in new[] {
                    @"C:\Program Files (x86)\GOG Galaxy\Games\Cyberpunk 2077", @"C:\Program Files\GOG Galaxy\Games\Cyberpunk 2077", @"C:\GOG Games\Cyberpunk 2077",
                    @"C:\Program Files (x86)\Steam\steamapps\common\Cyberpunk 2077", @"C:\Program Files\Epic Games\Cyberpunk2077" })
                    if (Directory.Exists(Path.Combine(guess, "archive", "pc", "content"))) { Settings.GamePath = guess; break; }
        }

        void OnGUI()
        {
            EditorGUILayout.LabelField("1. Where things are", EditorStyles.boldLabel);
            using (new EditorGUILayout.HorizontalScope())
            {
                Settings.GamePath = EditorGUILayout.TextField(new GUIContent("Cyberpunk 2077 folder", "The folder that contains 'archive' and 'bin'"), Settings.GamePath);
                if (GUILayout.Button("...", GUILayout.Width(30)))
                {
                    string d = EditorUtility.OpenFolderPanel("Cyberpunk 2077 folder", Settings.GamePath, "");
                    if (!string.IsNullOrEmpty(d)) Settings.GamePath = d.Replace('/', '\\');
                }
            }
            using (new EditorGUILayout.HorizontalScope())
            {
                Settings.WolvenKitCli = EditorGUILayout.TextField(new GUIContent("WolvenKit.CLI.exe", "From the WolvenKit console download (needs the .NET runtime it asks for)"), Settings.WolvenKitCli);
                if (GUILayout.Button("...", GUILayout.Width(30)))
                {
                    string f = EditorUtility.OpenFilePanel("WolvenKit.CLI.exe", Path.GetDirectoryName(Settings.WolvenKitCli ?? ""), "exe");
                    if (!string.IsNullOrEmpty(f)) Settings.WolvenKitCli = f.Replace('/', '\\');
                }
            }
            string problem = Settings.Problem();
            if (problem != null) EditorGUILayout.HelpBox(problem, MessageType.Warning);

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("2. The NPC", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox("In the gallery, click the button under the character's picture: it copies the NPC ID. Paste it here.\n"
                + @"An NPC ID looks like   base\characters\appearances\citizen\citizen__rich_wa.app / rich_14", MessageType.None);
            npcId = EditorGUILayout.TextField("NPC ID", npcId);
            string idProblem = IdProblem(npcId);
            if (idProblem != null) EditorGUILayout.HelpBox(idProblem, MessageType.Warning);
            reextract = EditorGUILayout.ToggleLeft("Extract again from the game, even if this NPC is already in the project", reextract);
            force = EditorGUILayout.ToggleLeft("Rewrite its materials and textures (hand-made changes to them are lost)", force);

            EditorGUILayout.Space();
            using (new EditorGUI.DisabledScope(problem != null && !AlreadyHere() || string.IsNullOrEmpty(npcId) || !npcId.Contains(" / ")))
                if (GUILayout.Button("Import", GUILayout.Height(32)))
                {
                    JObject report = Pipeline.Run(npcId.Trim(), reextract, force);
                    result = report["summary"] + "\n\n" + report["log"];
                    foreach (JToken c in report["checks"] ?? new JArray())
                        if (!(bool)c["ok"]) result = "FAILED: " + c["name"] + ": " + c["detail"] + "\n" + result;
                    Debug.Log("[CP2077] " + report["summary"]);
                }
            EditorGUILayout.HelpBox("Private use only: these are CD PROJEKT RED's assets. Do not upload the avatar as public or cloneable.", MessageType.Info);
            scroll = EditorGUILayout.BeginScrollView(scroll);
            EditorGUILayout.TextArea(result, GUILayout.ExpandHeight(true));
            EditorGUILayout.EndScrollView();
        }

        // what is wrong with the pasted text, or null
        static string IdProblem(string text)
        {
            string t = (text ?? "").Trim();
            if (t.Length == 0) return null;
            if (System.Text.RegularExpressions.Regex.IsMatch(t, "^[0-9a-f]{10}$"))
                return "That is a picture's code, not an NPC ID. In the gallery, click the button under the picture (one per outfit) and paste what it copies.";
            if (!t.Contains(" / "))
                return "An NPC ID has two parts: <appearance file> / <appearance name>. Use the gallery's button under the picture to copy it whole.";
            if (!t.Substring(0, t.LastIndexOf(" / ")).Contains("\\"))
                return "This ID names the appearance file without its folder. It works only when one file has that name; the gallery's button copies the full one.";
            return null;
        }

        bool AlreadyHere()
        {
            if (string.IsNullOrEmpty(npcId) || !npcId.Contains(" / ") || reextract) return false;
            try { return File.Exists(Settings.NpcDir(Extractor.NpcName(npcId)) + "/source/npc.json"); }
            catch { return false; }
        }
    }
}
