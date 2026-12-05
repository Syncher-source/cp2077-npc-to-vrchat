// Pulls one NPC out of the game with the WolvenKit console and copies what belongs to it into the avatar project.
//   NPC ID = "<appearance file> / <appearance name>", as the gallery shows it, e.g.
//            "base\characters\appearances\citizen\citizen__rich_wa.app / rich_14"  (the file's short name works when
//            only one file has it)
//   1. unbundle the .app, read the appearance: its mesh components (mesh, colour variant, chunk mask), its rigs
//   2. uncook the meshes: .glb + Material.json, textures as PNG
//   3. unbundle the rigs (the body's base rigs, the face's, the hair's) as JSON
//   4. copy the NPC's own files into Assets/CP2077/<npc>/source and describe them in source/npc.json:
//      the meshes, the rigs, and per material every parameter and every texture it references
// WolvenKit works in a temporary folder (game paths are long and Windows refuses paths over 260 characters, so it
// must be a short one); it is deleted at the end. In the project the files get short flat names.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using UnityEditor;

namespace Cp2077
{
    public static class Settings
    {
        const string KGame = "Cp2077.GamePath", KWk = "Cp2077.WolvenKitCli";
        public const string Root = "Assets/CP2077";

        public static string GamePath
        {
            get { return EditorPrefs.GetString(KGame, ""); }
            set { EditorPrefs.SetString(KGame, value ?? ""); }
        }

        public static string WolvenKitCli
        {
            get { return EditorPrefs.GetString(KWk, ""); }
            set { EditorPrefs.SetString(KWk, value ?? ""); }
        }

        public static string NpcDir(string npc) { return Root + "/" + npc; }

        public static string Problem()
        {
            if (!File.Exists(WolvenKitCli)) return "WolvenKit.CLI.exe not found: '" + WolvenKitCli + "'";
            if (!Directory.Exists(Path.Combine(GamePath, "archive", "pc", "content"))) return "Cyberpunk 2077 not found at '" + GamePath + "'";
            return null;
        }
    }

    public static class Extractor
    {
        public static string Val(JToken t)
        {
            if (t == null) return null;
            if (t.Type == JTokenType.Object)
            {
                if (t["$value"] != null) return (string)t["$value"];
                if (t["DepotPath"] != null) return Val(t["DepotPath"]);
                return null;
            }
            return t.Type == JTokenType.Null ? null : t.ToString();
        }

        static bool IsPath(string s) { return !string.IsNullOrEmpty(s) && s != "0" && s.Contains("\\"); }

        // WolvenKit reads standard input: it gets an empty one, or it would wait for ever
        public static string WolvenKit(StringBuilder log, params string[] args)
        {
            var psi = new ProcessStartInfo(Settings.WolvenKitCli)
            {
                Arguments = string.Join(" ", args.Select(a => a.Contains(" ") || a.Contains("|") || a.Contains("^") || a.Contains("(") ? "\"" + a + "\"" : a).ToArray()),
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            var sw = Stopwatch.StartNew();
            var output = new StringBuilder();
            using (var p = new Process { StartInfo = psi })
            {
                p.OutputDataReceived += (s, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
                p.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
                p.Start();
                p.StandardInput.Close();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                p.WaitForExit();
                log.AppendLine("  wolvenkit " + args[0] + ": " + sw.Elapsed.TotalSeconds.ToString("F0") + " s, exit " + p.ExitCode);
                if (p.ExitCode != 0)
                {
                    string o = output.ToString();
                    log.AppendLine("    command: " + psi.FileName + " " + psi.Arguments);
                    log.AppendLine("    output: " + (o.Length > 1500 ? o.Substring(o.Length - 1500) : o));
                }
            }
            return output.ToString();
        }

        static string RegexOf(IEnumerable<string> gamePaths)
        {
            return "^(" + string.Join("|", gamePaths.Select(Regex.Escape).ToArray()) + ")$";
        }

        static string Local(string dir, string gamePath) { return Path.Combine(dir, gamePath.Replace('\\', Path.DirectorySeparatorChar)); }

        class Run
        {
            public string work, raw, outDir, matDir;
            public StringBuilder log;

            // game files -> <work>/raw/<game path>
            public void Unbundle(IEnumerable<string> gamePaths, string regex)
            {
                Func<List<string>> missing = () => gamePaths != null ? gamePaths.Where(p => !File.Exists(Local(raw, p))).ToList() : null;
                // the base game's archives, then Phantom Liberty's (unbundle takes one archive folder at a time)
                foreach (string set in new[] { "content", "ep1" })
                {
                    var need = missing();
                    if (need != null && need.Count == 0) return;
                    string archives = Path.Combine(Settings.GamePath, "archive", "pc", set);
                    if (Directory.Exists(archives)) WolvenKit(log, "unbundle", archives, "-o", raw, "-r", regex ?? RegexOf(need));
                }
            }

            // WolvenKit's JSON of a game file, written next to it (<file>.json)
            public JToken Json(string gamePath)
            {
                string file = Local(raw, gamePath);
                if (!File.Exists(file)) return null;
                if (!File.Exists(file + ".json")) WolvenKit(log, "convert", "serialize", file);
                return File.Exists(file + ".json") ? JObject.Parse(File.ReadAllText(file + ".json"))["Data"]["RootChunk"] : null;
            }
        }

        class Comp { public string name, mesh, variant; public ulong mask = ulong.MaxValue; }

        static void MeshComponents(JToken list, List<Comp> comps, List<string> rigs, ref string facial)
        {
            if (list == null || list.Type != JTokenType.Array) return;
            foreach (JToken c in list)
            {
                if (c.Type != JTokenType.Object) continue;
                string type = (string)c["$type"] ?? "";
                string rig = Val(c["rig"]);
                if (IsPath(rig) && !rigs.Contains(rig)) rigs.Add(rig);
                string fs = Val(c["facialSetup"]);
                if (IsPath(fs)) facial = fs;
                string mesh = Val(c["mesh"]);
                if (!IsPath(mesh) || !type.Contains("MeshComponent")) continue;
                string file = mesh.Substring(mesh.LastIndexOf('\\') + 1);
                if (mesh.Contains("\\proxy\\") || file.Contains("shadow")) continue;         // low-detail stand-ins, shadow casters
                string cname = Val(c["name"]) ?? "";
                if (comps.Any(x => x.name == cname && x.mesh == mesh)) continue;
                var comp = new Comp { name = cname, mesh = mesh, variant = Val(c["meshAppearance"]) ?? "default" };
                ulong m;
                if (c["chunkMask"] != null && ulong.TryParse(c["chunkMask"].ToString(), out m)) comp.mask = m;
                comps.Add(comp);
            }
        }

        public static string SafeName(string s)
        {
            var sb = new StringBuilder();
            foreach (char ch in s) sb.Append(char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' ? ch : '_');
            return sb.ToString().Trim('_');
        }

        public static string NpcName(string npcId)
        {
            int cut = npcId.LastIndexOf(" / ", StringComparison.Ordinal);
            if (cut < 0) throw new ArgumentException("an NPC ID looks like '<appearance file> / <appearance name>': " + npcId);
            return SafeName(npcId.Substring(cut + 3).Trim());
        }

        // Extracts the NPC and returns Assets/CP2077/<npc>/source/npc.json's content.
        public static JObject Extract(string npcId, StringBuilder log)
        {
            string problem = Settings.Problem();
            if (problem != null) throw new InvalidOperationException(problem);
            string npc = NpcName(npcId);
            int cut = npcId.LastIndexOf(" / ", StringComparison.Ordinal);
            string appRef = npcId.Substring(0, cut).Trim(), appearance = npcId.Substring(cut + 3).Trim();

            var run = new Run { log = log, work = Path.Combine(Path.GetTempPath(), "cp77vrc") };
            run.raw = Path.Combine(run.work, "raw"); run.outDir = Path.Combine(run.work, "out"); run.matDir = Path.Combine(run.work, "mat");
            if (Directory.Exists(run.work)) Directory.Delete(run.work, true);
            Directory.CreateDirectory(run.raw); Directory.CreateDirectory(run.outDir); Directory.CreateDirectory(run.matDir);
            try
            {
                return ExtractInto(run, npc, appRef, appearance);
            }
            finally
            {
                try { Directory.Delete(run.work, true); } catch (Exception e) { log.AppendLine("  could not delete " + run.work + ": " + e.Message); }
            }
        }

        static JObject ExtractInto(Run run, string npc, string appRef, string appearance)
        {
            StringBuilder log = run.log;
            // ---- 1. the appearance file ----
            string appPath;
            if (appRef.Contains("\\"))
            {
                appPath = appRef.EndsWith(".app") ? appRef : appRef + ".app";
                run.Unbundle(new[] { appPath }, null);
            }
            else
            {
                string shortName = appRef.EndsWith(".app") ? appRef : appRef + ".app";
                run.Unbundle(null, @"\\" + Regex.Escape(shortName) + "$");
                var found = Directory.GetFiles(run.raw, shortName, SearchOption.AllDirectories).Select(f => f.Substring(run.raw.Length + 1).Replace('/', '\\')).ToList();
                if (found.Count == 0) throw new FileNotFoundException("no appearance file named " + shortName + " in the game");
                if (found.Count > 1) throw new InvalidOperationException("several files are named " + shortName + ": give the full path, one of: " + string.Join("; ", found.ToArray()));
                appPath = found[0];
            }
            JToken app = run.Json(appPath);
            if (app == null) throw new FileNotFoundException("could not read " + appPath + " from the game");
            JToken data = null;
            foreach (JToken a in app["appearances"])
                if (Val(a["Data"]["name"]) == appearance) data = a["Data"];
            if (data == null) throw new ArgumentException("'" + appearance + "' is not an appearance of " + appPath);

            var comps = new List<Comp>(); var rigs = new List<string>(); string facial = null;
            MeshComponents(data["components"], comps, rigs, ref facial);
            // parts kept in separate entity files (partsValues), with the appearance's overrides on their components
            var partEnts = new List<string>();
            if (data["partsValues"] != null)
                foreach (JToken pv in data["partsValues"]) { string e = Val(pv["resource"]); if (IsPath(e) && !partEnts.Contains(e)) partEnts.Add(e); }
            if (partEnts.Count > 0)
            {
                run.Unbundle(partEnts, null);
                foreach (string e in partEnts)
                {
                    JToken ent = run.Json(e);
                    if (ent == null) { log.AppendLine("  part entity not found: " + e); continue; }
                    int before = comps.Count;
                    MeshComponents(ent["components"], comps, rigs, ref facial);
                    JToken cd = ent["compiledData"];
                    if (cd != null && cd.Type == JTokenType.Object && cd["Data"] != null && cd["Data"].Type == JTokenType.Object)
                        MeshComponents(cd["Data"]["Chunks"], comps, rigs, ref facial);
                    log.AppendLine("  part entity " + e.Substring(e.LastIndexOf('\\') + 1) + ": " + (comps.Count - before) + " meshes");
                }
                if (data["partsOverrides"] != null)
                    foreach (JToken po in data["partsOverrides"])
                        foreach (JToken co in po["componentsOverrides"] ?? new JArray())
                        {
                            string cn = Val(co["componentName"]);
                            foreach (Comp c in comps.Where(x => x.name == cn))
                            {
                                string v = Val(co["meshAppearance"]);
                                if (!string.IsNullOrEmpty(v) && v != "None") c.variant = v;
                                ulong m;
                                if (co["chunkMask"] != null && ulong.TryParse(co["chunkMask"].ToString(), out m)) c.mask = m;
                            }
                        }
            }
            if (comps.Count == 0) throw new InvalidOperationException("the appearance lists no meshes");
            log.AppendLine("  " + appPath + " / " + appearance + ": " + comps.Count + " meshes, " + rigs.Count + " rigs of its own");

            // ---- 2. the meshes ----
            Func<string, string> glbOf = m => Local(run.outDir, m.Substring(0, m.Length - 5) + ".glb");
            WolvenKit(log, "uncook", "-gp", Settings.GamePath, "-o", run.outDir, "--mesh-export-material-repo", run.matDir,
                "--uext", "png", "--mesh-export-lod-filter", "-r", RegexOf(comps.Select(c => c.mesh).Distinct()));

            // the meshes' render chunk flags: MCF_IsTwoSided is the game's only two-sided switch (its shaders all cull
            // back faces, and WolvenKit's glb marks every material double-sided, so the glb cannot tell)
            run.Unbundle(comps.Select(c => c.mesh).Distinct(), null);
            WolvenKit(log, "convert", "serialize", run.raw, "-r", @"\.mesh$");

            // ---- 3. the rigs: the appearance's own, and every body's base rigs (the right one is chosen below) ----
            run.Unbundle(rigs, null);
            string baseRoot = @"base\characters\base_entities";
            run.Unbundle(null, "^" + Regex.Escape(baseRoot) + @"\\[^\\]+\\([^\\]+|deformations_rigs\\[^\\]+)\.rig$");
            string baseLocal = Local(run.raw, baseRoot);
            if (Directory.Exists(baseLocal)) WolvenKit(log, "convert", "serialize", baseLocal);

            // ---- 4. into the project ----
            string source = Settings.NpcDir(npc) + "/source";
            if (Directory.Exists(source)) Directory.Delete(source, true);
            Directory.CreateDirectory(source);
            var files = new Collector { repo = run.matDir, source = source };
            var parts = new JArray();
            var used = new HashSet<string>();
            var skipped = new List<string>();
            foreach (Comp c in comps)
            {
                string glb = glbOf(c.mesh);
                string mj = glb.Substring(0, glb.Length - 4) + ".Material.json";
                if (!File.Exists(glb) || !File.Exists(mj)) { skipped.Add(c.mesh); continue; }
                Glb g = Glb.Load(glb);
                var nodes = (JArray)g.Json["nodes"];
                if (g.Json["skins"] != null)
                    foreach (JToken j in g.Json["skins"][0]["joints"]) used.Add((string)nodes[(int)j]["name"]);
                // chunk mask: bit i = chunk i of the mesh, the highest-detail LOD's submeshes first
                int subs = 0;
                foreach (JToken m in (JArray)g.Json["meshes"])
                {
                    var sm = Regex.Match((string)m["name"] ?? "", @"submesh_(\d+)");
                    if (sm.Success) subs = Math.Max(subs, int.Parse(sm.Groups[1].Value) + 1);
                }
                var keep = new List<int>();
                for (int i = 0; i < subs && i < 64; i++) if ((c.mask >> i & 1UL) != 0) keep.Add(i);
                if (keep.Count == 0 && subs > 0) { skipped.Add(c.mesh + " (chunk mask hides everything)"); continue; }
                string name = Path.GetFileNameWithoutExtension(c.mesh);
                if (parts.Any(x => (string)x["name"] == name)) name = name + "_" + parts.Count;
                File.Copy(glb, source + "/" + name + ".glb", true);

                // the appearance's materials, one per submesh
                var mjson = JObject.Parse(File.ReadAllText(mj));
                var byName = new Dictionary<string, JObject>();
                foreach (JToken m in (JArray)mjson["Materials"]) byName[(string)m["Name"]] = (JObject)m;
                List<string> names = null;
                foreach (var kv in (JObject)mjson["Appearances"])
                    if (Regex.Replace(kv.Key, @"\d+$", "") == c.variant) names = kv.Value.Select(t => (string)t).ToList();
                if (names == null)
                {
                    var first = ((JObject)mjson["Appearances"]).Properties().FirstOrDefault(x => Regex.Replace(x.Name, @"\d+$", "") == "default")
                                ?? ((JObject)mjson["Appearances"]).Properties().FirstOrDefault();
                    names = first != null ? first.Value.Select(t => (string)t).ToList() : new List<string>();
                    log.AppendLine("  " + name + ": variant '" + c.variant + "' is not in the mesh, using " + (first != null ? first.Name : "nothing"));
                }
                // submeshes of the highest-detail LOD that the game draws on both faces
                var twoSided = new HashSet<int>();
                string meshJson = Local(run.raw, c.mesh) + ".json";
                if (File.Exists(meshJson))
                {
                    JToken infos = JObject.Parse(File.ReadAllText(meshJson))["Data"]["RootChunk"]["renderResourceBlob"]["Data"]["header"]["renderChunkInfos"];
                    int sub = 0;
                    foreach (JToken ci in infos)
                    {
                        int lodMask = ci["lodMask"] != null ? (int)ci["lodMask"] : 1;
                        if ((lodMask & 1) == 0) continue;
                        if (((string)ci["renderMask"] ?? "").Contains("MCF_IsTwoSided")) twoSided.Add(sub);
                        sub++;
                    }
                }
                else log.AppendLine("  " + name + ": no chunk flags (two-sided pieces unknown)");
                var mats = new JArray();
                foreach (string mn in names.Distinct())
                {
                    var subsOf = new JArray();
                    for (int i = 0; i < names.Count && i < subs; i++) if (names[i] == mn && keep.Contains(i)) subsOf.Add(i);
                    if (subsOf.Count == 0 || !byName.ContainsKey(mn)) continue;
                    JObject e = files.Material(byName[mn]);
                    e["submeshes"] = subsOf;
                    e["two_sided"] = subsOf.Any(i => twoSided.Contains((int)i));
                    mats.Add(e);
                }
                var part = new JObject();
                part["name"] = name;
                part["component"] = c.name;
                part["mesh"] = c.mesh;
                part["glb"] = name + ".glb";
                part["variant"] = c.variant;
                part["keep"] = keep.Count == subs ? null : new JArray(keep.Cast<object>().ToArray());
                part["materials"] = mats;
                parts.Add(part);
            }
            if (skipped.Count > 0) log.AppendLine("  not exported or hidden: " + string.Join("; ", skipped.ToArray()));
            if (parts.Count == 0) throw new InvalidOperationException("WolvenKit exported none of the appearance's meshes");

            // base rig folder = the one whose rigs name most of the bones in use (bodies share bone names, helpers differ)
            var ownBones = new HashSet<string>();
            foreach (string r in rigs) { JToken j = run.Json(r); if (j != null) foreach (JToken b in j["boneNames"]) ownBones.Add(Val(b)); }
            string bestDir = null; int best = -1; string hint = (Val(app["baseEntityType"]) ?? "").ToLowerInvariant();
            var bodyRigs = new List<string>();
            if (Directory.Exists(baseLocal))
                foreach (string dir in Directory.GetDirectories(baseLocal))
                {
                    var rf = Directory.GetFiles(dir, "*.rig", SearchOption.AllDirectories).Where(f => File.Exists(f + ".json")).OrderBy(f => f.Length).ToList();
                    var names = new HashSet<string>();
                    foreach (string f in rf)
                        foreach (JToken b in JObject.Parse(File.ReadAllText(f + ".json"))["Data"]["RootChunk"]["boneNames"]) names.Add(Val(b));
                    int score = used.Count(b => !ownBones.Contains(b) && names.Contains(b)) * 2;
                    string dn = Path.GetFileName(dir).ToLowerInvariant();                      // woman_base, man_big_base...
                    if (hint.StartsWith("woman") == dn.StartsWith("woman")) score++;             // ties: the same sex as the appearance file says
                    if (score > best) { best = score; bestDir = dir; bodyRigs = rf; }
                }
            var rigFiles = new JArray();
            var named = new HashSet<string>(ownBones);
            foreach (string f in bodyRigs.Concat(rigs.Select(r => Local(run.raw, r)).Where(f => File.Exists(f + ".json"))))
            {
                string flat = Path.GetFileName(f) + ".json";
                File.Copy(f + ".json", source + "/" + flat, true);
                rigFiles.Add(flat);
                foreach (JToken b in JObject.Parse(File.ReadAllText(f + ".json"))["Data"]["RootChunk"]["boneNames"]) named.Add(Val(b));
            }
            log.AppendLine("  rigs: body " + (bestDir != null ? Path.GetFileName(bestDir) : "NONE") + " (" + bodyRigs.Count + " files) + " + rigs.Count
                + " of the appearance; they name " + used.Count(named.Contains) + " of the " + used.Count + " bones in use");

            // the face's pose library (.facialsetup): 121 named poses, each a list of bone offsets
            string poseFile = null;
            if (IsPath(facial))
            {
                try { poseFile = FacePoses(run, facial, source, log); }
                catch (Exception e) { log.AppendLine("  facial poses not read (" + e.Message + "): no visemes"); }
            }

            var npcJson = new JObject();
            npcJson["face_poses"] = poseFile;
            npcJson["npc"] = npc;
            npcJson["id"] = appPath + " / " + appearance;
            npcJson["app"] = appPath;
            npcJson["appearance"] = appearance;
            npcJson["body_type"] = Val(app["baseEntityType"]);
            npcJson["facial_setup"] = facial;
            npcJson["parts"] = parts;
            npcJson["rigs"] = rigFiles;
            npcJson["missing"] = new JArray(files.missing.Cast<object>().ToArray());
            File.WriteAllText(source + "/npc.json", npcJson.ToString());
            log.AppendLine("  copied into " + source + ": " + parts.Count + " meshes, " + rigFiles.Count + " rigs, " + files.copied.Values.Count(v => v != null)
                + " textures and resources (" + (files.bytes / 1048576f).ToString("F0") + " MB)" + (files.missing.Count > 0 ? "; MISSING " + string.Join(", ", files.missing.ToArray()) : ""));
            return npcJson;
        }

        // The .facialsetup's main poses as source/face_poses.json: {"poses": {name: {"bones": [..], "q": [i,j,k,r, ..],
        // "t": [x,y,z, ..]}}}, values as the game stores them (additive, in each bone's local space). A pose with
        // in-between steps keeps its full step. Face, tongue and eye poses of one name are joined (the tongue follows
        // the jaw); the eyes' pupil scales are left out.
        static string FacePoses(Run run, string facial, string source, StringBuilder log)
        {
            run.Unbundle(new[] { facial }, null);
            JToken fs = run.Json(facial);
            if (fs == null) throw new FileNotFoundException(facial);
            string rigPath = Val(fs["rig"]);
            run.Unbundle(new[] { rigPath }, null);
            JToken rig = run.Json(rigPath);
            if (rig == null) throw new FileNotFoundException(rigPath);
            var bones = rig["boneNames"].Select(Val).ToList();
            var tracks = rig["trackNames"].Select(Val).ToList();
            var poses = new JObject();
            int transforms = 0;
            foreach (string part in new[] { "Face", "Tongue", "Eyes" })
            {
                JToken baked = fs["bakedData"]["Data"][part], main = fs["mainPosesData"]["Data"][part];
                if (baked == null || main == null) continue;
                var list = (JArray)main["Poses"]; var tr = (JArray)main["Transforms"]; var steps = (JArray)baked["AllMainPosesInbetweens"];
                int k = 0;
                foreach (JToken mp in baked["AllMainPoses"])
                {
                    int n = (int)mp["NumInbetweens"];
                    string name = tracks[(int)mp["Track"]];
                    // the step whose scope is the largest (1 = the full pose)
                    int full = k; float best = float.MinValue;
                    for (int j = 0; j < n && k + j < list.Count; j++)
                    {
                        float scope = k + j < steps.Count ? (float)steps[k + j] : 1f;
                        if (scope >= best) { best = scope; full = k + j; }
                    }
                    k += n;
                    if (full >= list.Count) continue;
                    JToken pose = list[full];
                    if ((int)pose["IsScale"] != 0) continue;
                    JObject o = poses[name] as JObject;
                    if (o == null) { o = new JObject(); o["bones"] = new JArray(); o["q"] = new JArray(); o["t"] = new JArray(); poses[name] = o; }
                    int first = (int)pose["TransformIdx"], count = (int)pose["NumTransforms"];
                    for (int i = first; i < first + count && i < tr.Count; i++)
                    {
                        JToken t = tr[i], q = t["Rotation"], v = t["Translation"];
                        int b = (int)t["Bone"];
                        if (b < 0 || b >= bones.Count) continue;
                        ((JArray)o["bones"]).Add(bones[b]);
                        foreach (string c in new[] { "i", "j", "k", "r" }) ((JArray)o["q"]).Add(Math.Round((double)q[c], 6));
                        foreach (string c in new[] { "X", "Y", "Z" }) ((JArray)o["t"]).Add(Math.Round((double)v[c], 6));
                        transforms++;
                    }
                }
            }
            var file = new JObject();
            file["facialsetup"] = facial;
            file["rig"] = rigPath;
            file["poses"] = poses;
            File.WriteAllText(source + "/face_poses.json", file.ToString(Newtonsoft.Json.Formatting.None));
            log.AppendLine("  facial poses: " + poses.Count + " (" + transforms + " bone offsets)");
            return "face_poses.json";
        }

        // Copies the resources a material references from WolvenKit's material repo into the source folder, under
        // short flat names, and describes the material: template, parameters, textures, the layer stack.
        class Collector
        {
            public string repo, source;
            public Dictionary<string, string> copied = new Dictionary<string, string>();     // repo-relative path -> flat name or null
            public List<string> missing = new List<string>();
            public long bytes;
            readonly HashSet<string> taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            static readonly Regex Res = new Regex(@"\.(xbm|mlsetup|mlmask|mltemplate|hp|gradient|mi|mt|remt|texarray|cubemap|sp)$", RegexOptions.IgnoreCase);

            string Copy(string rel)
            {
                string flat;
                if (copied.TryGetValue(rel, out flat)) return flat;
                string src = Path.Combine(repo, rel.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(src)) { copied[rel] = null; return null; }
                flat = Path.GetFileName(src);
                if (!taken.Add(flat))            // the same file name from another game folder
                {
                    string stem = flat.Substring(0, flat.IndexOf('.')), rest = flat.Substring(flat.IndexOf('.'));
                    uint h = 2166136261;
                    foreach (char ch in rel.ToLowerInvariant()) h = (h ^ ch) * 16777619;
                    flat = stem + "_" + (h & 0xFFFFFF).ToString("x6") + rest;
                    taken.Add(flat);
                }
                File.Copy(src, source + "/" + flat, true);
                bytes += new FileInfo(src).Length;
                copied[rel] = flat;
                return flat;
            }

            void Miss(string depot) { if (!missing.Contains(depot)) missing.Add(depot); }

            JObject Texture(JToken depotToken)
            {
                string depot = Val(depotToken);
                if (!IsPath(depot)) return null;
                var e = new JObject(); e["game"] = depot;
                string f = Copy(depot.Substring(0, depot.LastIndexOf('.')).Replace('\\', '/') + ".png");
                if (f != null) e["file"] = f; else Miss(depot);
                return e;
            }

            JToken Resource(string depot, out string file)
            {
                file = null;
                if (!IsPath(depot)) return null;
                file = Copy(depot.Replace('\\', '/') + ".json");
                if (file == null) { Miss(depot); return null; }
                return JObject.Parse(File.ReadAllText(source + "/" + file))["Data"]["RootChunk"];
            }

            public JObject Material(JObject m)
            {
                var e = new JObject();
                e["name"] = (string)m["Name"];
                e["template"] = ((string)m["MaterialTemplate"] ?? (string)m["BaseMaterial"] ?? "").Split('\\').Last();
                var pars = new JObject(); var tex = new JObject();
                var d = m["Data"] as JObject ?? new JObject();
                foreach (var kv in d)
                {
                    string s = kv.Value.Type == JTokenType.String ? (string)kv.Value : (kv.Value.Type == JTokenType.Object && kv.Value["DepotPath"] != null ? Val(kv.Value) : null);
                    if (s != null && Res.IsMatch(s))
                    {
                        string ext = s.Substring(s.LastIndexOf('.') + 1).ToLowerInvariant();
                        if (ext == "xbm") { JObject t = Texture(s); if (t != null) tex[kv.Key] = t; }
                        else if (ext == "hp")
                        {
                            string f; Resource(s, out f);
                            var hp = new JObject(); hp["game"] = s; hp["file"] = f; e["hair_profile"] = hp;
                        }
                        else if (ext != "mlsetup" && ext != "mlmask") pars[kv.Key] = s;      // other resources: named only
                    }
                    else pars[kv.Key] = kv.Value.DeepClone();
                }
                e["parameters"] = pars;
                e["textures"] = tex;
                if (IsPath(Val(d["MultilayerSetup"]))) e["multilayer"] = Multilayer(Val(d["MultilayerSetup"]), Val(d["MultilayerMask"]));
                return e;
            }

            JObject Multilayer(string setupDepot, string maskDepot)
            {
                var o = new JObject();
                string f; JToken setup = Resource(setupDepot, out f);
                var s = new JObject(); s["game"] = setupDepot; s["file"] = f; o["setup"] = s;
                o["mask"] = maskDepot;
                var layers = new JArray(); o["layers"] = layers;
                if (setup == null) return o;
                string stem = IsPath(maskDepot) ? maskDepot.Substring(0, maskDepot.LastIndexOf('.')).Replace('\\', '/') : null;
                string mname = stem != null ? stem.Substring(stem.LastIndexOf('/') + 1) : null;
                int i = 0; bool anyMask = false;
                foreach (JToken L in setup["layers"])
                {
                    var e = new JObject();
                    e["index"] = i;
                    string mask = stem != null ? Copy(stem + "_layers/" + mname + "_" + i + ".png") : null;
                    e["mask"] = mask; anyMask |= mask != null;
                    string tdepot = Val(L["material"]);
                    string tf; JToken tmpl = Resource(tdepot, out tf);
                    var t = new JObject(); t["game"] = tdepot; t["file"] = tf; e["template"] = t;
                    foreach (JProperty p in ((JObject)L).Properties())
                    {
                        if (p.Name == "$type" || p.Name == "material" || p.Name == "microblend") continue;
                        e[p.Name] = p.Value.Type == JTokenType.Object ? (JToken)Val(p.Value) : p.Value.DeepClone();
                    }
                    JObject mb = Texture(L["microblend"]);
                    if (mb != null) e["microblend"] = mb;
                    if (tmpl != null)
                    {
                        e["tilingMultiplier"] = tmpl["tilingMultiplier"] != null && tmpl["tilingMultiplier"].Type != JTokenType.Null ? tmpl["tilingMultiplier"].DeepClone() : 1;
                        foreach (string key in new[] { "colorMaskLevelsIn", "colorMaskLevelsOut" })
                            if (tmpl[key] != null && tmpl[key].Type == JTokenType.Object && tmpl[key]["Elements"] != null) e[key] = tmpl[key]["Elements"].DeepClone();
                        foreach (string key in new[] { "colorTexture", "normalTexture", "roughnessTexture", "metalnessTexture" })
                        {
                            JObject tx = Texture(tmpl[key]);
                            if (tx != null) e[key] = tx;
                        }
                        // the layer's named choices (colorScale...) looked up in the template's override tables
                        var res = new JObject();
                        JToken ov = tmpl["overrides"];
                        if (ov != null && ov.Type == JTokenType.Object)
                            foreach (string kind in new[] { "colorScale", "normalStrength", "roughLevelsIn", "roughLevelsOut", "metalLevelsIn", "metalLevelsOut" })
                            {
                                string want = (string)e[kind];
                                JToken table = ov[kind];
                                if (table == null || table.Type != JTokenType.Array) continue;
                                foreach (JToken row in table)
                                    if (Val(row["n"]) == want)
                                    {
                                        JToken v = row["v"];
                                        res[kind] = v != null && v.Type == JTokenType.Object && v["Elements"] != null ? v["Elements"].DeepClone() : (v != null ? v.DeepClone() : null);
                                    }
                            }
                        e["resolved"] = res;
                    }
                    layers.Add(e);
                    i++;
                }
                if (!anyMask && IsPath(maskDepot)) Miss(maskDepot);
                return o;
            }
        }
    }
}
