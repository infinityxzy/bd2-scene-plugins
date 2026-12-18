using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using Spine;
using Spine.Unity;
using UnityEngine;

namespace BDXModSwap
{
    [BepInPlugin("dsh.bdx.modswap", "BDX Mod Swap", "0.1.4")]
    public class ModSwapPlugin : BaseUnityPlugin
    {
        internal static ManualLogSource L;

        private static string modsDir;
        private static string disabledDir;
        private static string statePath;
        private static string logPath;

        private static readonly Dictionary<string, List<Entry>> Index = new Dictionary<string, List<Entry>>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, string> Saved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static readonly List<string> Ring = new List<string>();

        private const float ToastSeconds = 1.6f;
        private const float ToastFade = 0.4f;

        private static string toastText = string.Empty;
        private static float toastUntil;
        private static GUIStyle styleBox;
        private static GUIStyle styleText;

        internal class Entry
        {
            public string Folder;
            public string Dir;
            public HashSet<string> Assets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public bool Active { get { return string.Equals(Dir, modsDir, StringComparison.OrdinalIgnoreCase); } }
        }

        private void Awake()
        {
            L = Logger;
            inst = this;
            try { SwapPatches.Apply(); }
            catch (Exception e) { L.LogError("[Swap] patch failed: " + e); }
            modsDir = Path.Combine(Paths.PluginPath, "BrownDustX", "mods");
            disabledDir = Path.Combine(Paths.PluginPath, "BrownDustX", "mods_disabled");
            statePath = Path.Combine(Paths.BepInExRootPath, "BDXModSwap.state.txt");
            logPath = Path.Combine(Paths.BepInExRootPath, "BDXModSwap.log");

            LoadState();
            BuildIndex();
            ApplySavedOnStartup();
            LoadBlocklist();
            DumpConflicts();   // write the conflict list to the log at startup, no hotkey needed

            L.LogInfo("[Swap] ready. mods=" + CountActive() + " disabled=" + CountDisabled());
            L.LogInfo("[Swap] Ctrl+Shift+Up/Down = switch mod for current content");
        }

        private static int CountActive()
        {
            try { return Directory.Exists(modsDir) ? Directory.GetDirectories(modsDir).Length : 0; }
            catch { return 0; }
        }

        private static int CountDisabled()
        {
            try { return Directory.Exists(disabledDir) ? Directory.GetDirectories(disabledDir).Length : 0; }
            catch { return 0; }
        }

        private static void LoadState()
        {
            try
            {
                if (!File.Exists(statePath)) return;
                foreach (string line in File.ReadAllLines(statePath))
                {
                    int tab = line.IndexOf('\t');
                    if (tab <= 0) continue;
                    string k = line.Substring(0, tab).Trim();
                    string v = line.Substring(tab + 1).Trim();
                    if (k.Length > 0 && v.Length > 0) Saved[k] = v;
                }
                L.LogInfo("[Swap] loaded " + Saved.Count + " saved choices");
            }
            catch (Exception e) { L.LogWarning("[Swap] load state failed: " + e.Message); }
        }

        private static void SaveState()
        {
            try
            {
                List<string> lines = new List<string>();
                foreach (KeyValuePair<string, string> kv in Saved) lines.Add(kv.Key + "\t" + kv.Value);
                File.WriteAllLines(statePath, lines.ToArray());
            }
            catch (Exception e) { L.LogWarning("[Swap] save state failed: " + e.Message); }
        }

        private static void RingLog(string line)
        {
            try
            {
                Ring.Add(DateTime.Now.ToString("HH:mm:ss") + "  " + line);
                while (Ring.Count > 10) Ring.RemoveAt(0);
                File.WriteAllLines(logPath, Ring.ToArray());
            }
            catch { }
        }

        private static readonly HashSet<string> Blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static void LoadBlocklist()
        {
            try
            {
                string p = Path.Combine(Paths.BepInExRootPath, "BDXModSwap.blocklist.txt");
                if (!File.Exists(p)) return;
                foreach (string raw in File.ReadAllLines(p))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    Blocked.Add(line);
                }
                L.LogInfo("[Swap] blocklist entries = " + Blocked.Count);
            }
            catch (Exception e) { L.LogWarning("[Swap] blocklist load failed: " + e.Message); }
        }

        // ---------- index ----------

        private static void BuildIndex()
        {
            Index.Clear();
            ScanDir(modsDir);
            ScanDir(disabledDir);
        }

        private static void ScanDir(string dir)
        {
            if (!Directory.Exists(dir)) return;
            try
            {
                foreach (string folder in Directory.GetDirectories(dir))
                {
                    HashSet<string> assets = CollectAssets(folder, 3);
                    if (assets.Count == 0) continue;

                    Entry e = new Entry();
                    e.Folder = Path.GetFileName(folder);
                    e.Dir = dir;
                    e.Assets = assets;

                    foreach (string a in assets)
                    {
                        List<Entry> list;
                        if (!Index.TryGetValue(a, out list)) { list = new List<Entry>(); Index[a] = list; }
                        list.Add(e);
                    }
                }
            }
            catch (Exception e) { L.LogWarning("[Swap] scan failed: " + e.Message); }
        }

        // mods may contain nested sub folders, so walk a few levels down.
        // BDX binds a mod by its *.modfile name, not by the asset file names,
        // so the modfile name is the authoritative key.
        private static HashSet<string> CollectAssets(string folder, int depth)
        {
            HashSet<string> modfiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CollectByExtension(folder, depth, ".modfile", modfiles);
            if (modfiles.Count > 0) return modfiles;

            HashSet<string> spines = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CollectByExtension(folder, depth, ".skel", spines);
            CollectByExtension(folder, depth, ".json", spines);
            CollectByExtension(folder, depth, ".atlas", spines);
            return spines;
        }

        private static void CollectByExtension(string folder, int depth, string ext, HashSet<string> into)
        {
            try
            {
                foreach (string f in Directory.GetFiles(folder))
                    if (string.Equals(Path.GetExtension(f), ext, StringComparison.OrdinalIgnoreCase))
                        into.Add(Path.GetFileNameWithoutExtension(f));

                if (depth > 0)
                    foreach (string sub in Directory.GetDirectories(folder))
                        CollectByExtension(sub, depth - 1, ext, into);
            }
            catch { }
        }

        // ---------- current content ----------

        private static string PathOf(Transform t)
        {
            StringBuilder sb = new StringBuilder(t.name);
            Transform p = t.parent;
            int guard = 0;
            while (p != null && guard++ < 12) { sb.Insert(0, p.name + "/"); p = p.parent; }
            return sb.ToString();
        }

        private static int Score(Component c)
        {
            int s = 0;
            string p = PathOf(c.transform);
            if (p.IndexOf("OverBgCutscene", StringComparison.OrdinalIgnoreCase) >= 0) s += 10;
            if (p.IndexOf("Cutscene", StringComparison.OrdinalIgnoreCase) >= 0) s += 6;
            if (p.IndexOf("Preview", StringComparison.OrdinalIgnoreCase) >= 0) s += 5;
            if (p.IndexOf("Dating", StringComparison.OrdinalIgnoreCase) >= 0) s += 8;
            if (p.IndexOf("Interaction", StringComparison.OrdinalIgnoreCase) >= 0) s += 6;
            if (p.IndexOf("Illust", StringComparison.OrdinalIgnoreCase) >= 0) s += 4;
            if (c.gameObject.activeInHierarchy) s += 3;
            return s;
        }

        private static string NormalizeKey(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return raw;
            string k = raw;
            // Unity appends suffixes to the generated SkeletonDataAsset name
            string[] suffixes = new string[] { "_SkeletonData", "_SkeletonDataAsset", "(Clone)" };
            foreach (string suf in suffixes)
                if (k.EndsWith(suf, StringComparison.OrdinalIgnoreCase))
                    k = k.Substring(0, k.Length - suf.Length);
            return k;
        }

        private static SkeletonGraphic lastGraphic;
        private static SkeletonAnimation lastAnimation;

        // spines register themselves when initialised; no scene scanning
        private static readonly List<Component> Spines = new List<Component>();

        internal static void Unregister(Component c)
        {
            try
            {
                if (c == null) return;
                Spines.Remove(c);
                if (lastGraphic != null && (Component)lastGraphic == c) lastGraphic = null;
                if (lastAnimation != null && (Component)lastAnimation == c) lastAnimation = null;
                if (pendingComp == c) pendingComp = null;
            }
            catch { }
        }

        internal static void Register(Component c)
        {
            try { if (c != null && !Spines.Contains(c)) Spines.Add(c); }
            catch { }
        }

        private static string CurrentAssetKey()
        {
            // prefer the visible spine whose asset has the most mod candidates
            string best = null;
            int bestCand = -1, bestScore = -1;
            lastGraphic = null;
            lastAnimation = null;

            for (int i = Spines.Count - 1; i >= 0; i--)
            {
                Component c = Spines[i];
                if (c == null) { Spines.RemoveAt(i); continue; }

                SkeletonDataAsset sda = null;
                SkeletonGraphic g = c as SkeletonGraphic;
                SkeletonAnimation a = c as SkeletonAnimation;
                if (g != null) sda = g.skeletonDataAsset;
                else if (a != null) sda = a.skeletonDataAsset;
                if (sda == null) continue;

                string key = NormalizeKey(sda.name);
                int cand = 0;
                List<Entry> list;
                if (key != null && Index.TryGetValue(key, out list)) cand = list.Count;
                int sc = Score(c);

                if (cand > bestCand || (cand == bestCand && sc > bestScore))
                {
                    bestCand = cand; bestScore = sc; best = key;
                    lastGraphic = g; lastAnimation = a;
                }
            }
            return best;
        }

        // ---------- swapping ----------

        private void Update()
        {
            try
            {
                bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
                bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
                if (!ctrl || !shift) return;

                if (Input.GetKeyDown(KeyCode.UpArrow)) Switch(-1);
                else if (Input.GetKeyDown(KeyCode.DownArrow)) Switch(1);
                else if (Input.GetKeyDown(KeyCode.Tab)) DumpCurrent();
            }
            catch (Exception e) { L.LogError("[Swap] update error: " + e); }
        }

        private static void MoveEntry(Entry e, string targetDir)
        {
            try
            {
                string src = Path.Combine(e.Dir, e.Folder);
                string dst = Path.Combine(targetDir, e.Folder);
                if (!Directory.Exists(src)) return;
                if (Directory.Exists(dst)) return;
                Directory.Move(src, dst);
                e.Dir = targetDir;
            }
            catch (Exception ex) { L.LogWarning("[Swap] move " + e.Folder + " failed: " + ex.Message); }
        }

        private static void Switch(int dir)
        {
            string key = CurrentAssetKey();
            if (string.IsNullOrEmpty(key)) { Toast("No content detected"); return; }

            List<Entry> list;
            if (!Index.TryGetValue(key, out list) || list.Count == 0)
            {
                Toast("No mod provides " + key);
                RingLog("switch: no candidates for " + key);
                return;
            }

            if (list.Count < 2)
            {
                Toast("Only one mod for " + key + "  (" + list[0].Folder + ")");
                RingLog("switch: single candidate for " + key);
                return;
            }

            list.Sort(delegate (Entry a, Entry b) { return string.Compare(a.Folder, b.Folder, StringComparison.OrdinalIgnoreCase); });

            // drop blocked folders so a mislabelled mod never hijacks another costume
            List<Entry> usable = new List<Entry>();
            foreach (Entry e in list) if (!Blocked.Contains(e.Folder)) usable.Add(e);
            if (usable.Count < list.Count) list = usable;

            if (list.Count == 0)
            {
                Toast("All candidates blocked for " + key);
                RingLog("switch: all candidates blocked for " + key);
                return;
            }

            if (switching) { Toast("Still switching, please wait"); return; }

            Entry current = null;
            foreach (Entry e in list) if (e.Active) { current = e; break; }

            int idx = current != null ? list.IndexOf(current) : -1;
            idx += dir;
            if (idx >= list.Count) idx = 0;
            if (idx < 0) idx = list.Count - 1;
            Entry next = list[idx];

            if (next == current) { Toast("Only one mod for " + key); return; }

            // disable every active mod that provides this asset except the chosen one
            List<string> moved = new List<string>();
            foreach (Entry e in list)
            {
                if (e.Active && e != next)
                {
                    string oldPath = Path.Combine(e.Dir, e.Folder);
                    MoveEntry(e, disabledDir);
                    moved.Add(oldPath);
                    moved.Add(Path.Combine(disabledDir, e.Folder));
                }
            }
            string nextOld = Path.Combine(next.Dir, next.Folder);
            MoveEntry(next, modsDir);
            moved.Add(nextOld);
            moved.Add(Path.Combine(modsDir, next.Folder));

            Saved[key] = next.Folder;
            SaveState();

            switching = true;
            HotRefresh(key, next.Folder, moved);

            string msg = key + "  ->  " + next.Folder + "   (" + (idx + 1) + "/" + list.Count + ")";
            Toast(msg);
            RingLog(msg);
        }

        // ---------- hot swap ----------

        private static Type FindType(string fullName)
        {
            Assembly[] asms = AppDomain.CurrentDomain.GetAssemblies();
            foreach (Assembly a in asms)
            {
                try
                {
                    Type t = a.GetType(fullName, false);
                    if (t != null) return t;
                }
                catch { }
            }
            return null;
        }

        private static void ClearCacheEntry(Type mm, string fieldName, string key)
        {
            try
            {
                FieldInfo f = mm.GetField(fieldName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (f == null) return;
                IDictionary d = f.GetValue(null) as IDictionary;
                if (d != null && d.Contains(key)) d.Remove(key);
            }
            catch { }
        }

        // The old version re-added the folder and rebuilt the skeleton immediately. That ran on
        // the main thread and could hang the game while a scene was loading, so now we only drop
        // the cached entries; the new mod is picked up the next time the asset is loaded.
        private static ModSwapPlugin inst;
        private static Component pendingComp;
        private static string pendingAsset;
        private static string pendingFolder;
        private static List<string> pendingMoved = new List<string>();
        private static bool switching;

        private static void HotRefresh(string assetKey, string newFolderName, List<string> movedPaths)
        {
            try
            {
                // BDX 2.41 watches the mods folder, but its watcher keys on the changed file's
                // parent directory; moving whole folders is not always picked up right. Feed the
                // moved folder paths into BDX's own watcher set and ask it to reload, so its
                // caches (including the extra aliases added in 2.41) are updated by BDX itself.
                Type bdxType = FindType("BrownDustX.BrownDustX");
                if (bdxType != null)
                {
                    FieldInfo fInst = bdxType.GetField("Instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    FieldInfo fDirs = bdxType.GetField("WatcherModifiedDirectories", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    object bdx = fInst != null ? fInst.GetValue(null) : null;
                    HashSet<string> dirs = fDirs != null ? fDirs.GetValue(null) as HashSet<string> : null;
                    MethodInfo start = bdxType.GetMethod("StartGetModsCoroutine", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (bdx != null && dirs != null)
                    {
                        lock (dirs) { foreach (string p in movedPaths) dirs.Add(p); }
                        // BDX dereferences e.FullPath when fromWatcher is true, so a real event is
                        // required. Point it at a child of the first moved folder; the resulting
                        // ModifiedDirectories entry is exactly that folder path.
                        if (start != null && movedPaths.Count > 0)
                        {
                            FileSystemEventArgs ev = new FileSystemEventArgs(WatcherChangeTypes.Changed, movedPaths[0], "x");
                            start.Invoke(bdx, new object[] { true, ev });
                        }
                    }
                    else RingLog("BDX watcher API not found");
                }

                pendingComp = lastGraphic != null ? (Component)lastGraphic : (Component)lastAnimation;
                pendingAsset = assetKey;
                pendingFolder = newFolderName;
                pendingMoved = movedPaths != null ? movedPaths : new List<string>();
                if (inst != null && pendingComp != null) inst.StartCoroutine(RebuildCo());
                else switching = false;
                RingLog("switched (BDX reload requested): " + assetKey + " -> " + newFolderName);
            }
            catch (Exception e)
            {
                L.LogError("[Swap] refresh failed: " + e);
                RingLog("refresh failed: " + e.Message);
            }
        }

        private static bool GetBdxFlag(string name)
        {
            try
            {
                Type t = FindType("BrownDustX.BrownDustX");
                if (t == null) return false;
                FieldInfo f = t.GetField(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (f == null) return false;
                object v = f.GetValue(null);
                return v is bool && (bool)v;
            }
            catch { return false; }
        }

        private static IEnumerator RebuildCo()
        {
            yield return new WaitForEndOfFrame();

            // let the FileSystemWatcher notice the folder move and BDX start its reload
            yield return new WaitForSecondsRealtime(1.0f);

            float t0 = Time.realtimeSinceStartup;
            int quiet = 0;
            while (Time.realtimeSinceStartup - t0 < 30f)
            {
                bool running = GetBdxFlag("IsModCoroutineRunning");
                bool pending = GetBdxFlag("WatcherChangesDetected");
                if (!running && !pending) { quiet++; if (quiet >= 8) break; }
                else quiet = 0;
                yield return new WaitForSecondsRealtime(0.25f);
            }

            yield return new WaitForEndOfFrame();
            yield return new WaitForEndOfFrame();

            Component comp = pendingComp;
            pendingComp = null;
            if (comp == null) { switching = false; yield break; }

            // check whether BDX's own reload actually picked up the new folder; if not, update
            // its tables ourselves (keys are removed by folder path, since BDX 2.41 keeps several
            // alias keys pointing at the same mod folder)
            try { VerifyBdxTables(); } catch (Exception e) { RingLog("verify bdx failed: " + e.Message); }

            try
            {
                SkeletonDataAsset sda = null;
                SkeletonGraphic g = comp as SkeletonGraphic;
                SkeletonAnimation a = comp as SkeletonAnimation;
                if (g != null) sda = g.skeletonDataAsset;
                else if (a != null) sda = a.skeletonDataAsset;
                if (sda == null) { RingLog("rebuild skipped: no asset"); yield break; }

                Type sr = FindType("BrownDustX.HarmonyPatches.SpineReplacer");
                if (sr != null)
                {
                    MethodInfo rep = sr.GetMethod("ReplaceSpineData", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    if (rep != null) rep.Invoke(null, new object[] { sda, comp.gameObject });
                }

                sda.Clear();
                if (g != null) g.Initialize(true);
                else if (a != null) a.Initialize(true);

                RingLog("rebuild ok: " + pendingAsset);
            }
            catch (Exception e)
            {
                L.LogError("[Swap] rebuild failed: " + e);
                RingLog("rebuild failed: " + e.Message);
            }
            switching = false;
        }

        private static void VerifyBdxTables()
        {
            try
            {
                Type mm = FindType("BrownDustX.ModManager");
                if (mm == null) { RingLog("bdx verify: ModManager not found"); return; }
                FieldInfo fLM = mm.GetField("LoadedMods", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                IDictionary lm = fLM != null ? fLM.GetValue(null) as IDictionary : null;
                if (lm == null) { RingLog("bdx verify: LoadedMods not found"); return; }

                string expect = Path.Combine(modsDir, pendingFolder);
                string active = lm[pendingAsset] as string;
                RingLog("bdx verify: " + pendingAsset + " -> " + active + " (expect " + expect + ")");
                if (string.Equals(active, expect, StringComparison.OrdinalIgnoreCase)) return;

                RingLog("bdx reload missed, manual refresh");
                List<string> keys = new List<string>();
                foreach (DictionaryEntry kv in lm)
                {
                    string k = kv.Key as string;
                    string v = kv.Value as string;
                    if (k == null) continue;
                    if (string.Equals(k, pendingAsset, StringComparison.OrdinalIgnoreCase)) { keys.Add(k); continue; }
                    if (v == null) continue;
                    foreach (string mp in pendingMoved)
                        if (string.Equals(v, mp, StringComparison.OrdinalIgnoreCase)) { keys.Add(k); break; }
                }

                string[] dicts = { "LoadedMods", "LoadedModfileDatas", "LoadedSpriteAtlasModfileDatas", "LoadedModsData", "PreparedModsData", "InteractionMods" };
                foreach (string dn in dicts)
                {
                    FieldInfo fd = mm.GetField(dn, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    IDictionary d = fd != null ? fd.GetValue(null) as IDictionary : null;
                    if (d == null) continue;
                    foreach (string k in keys) { try { d.Remove(k); } catch { } }
                }

                MethodInfo add = mm.GetMethod("AddModFolder", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (add != null && Directory.Exists(expect))
                {
                    add.Invoke(null, new object[] { expect, new List<string>(), new List<string>(), false });
                    RingLog("manual AddModFolder ok: " + pendingFolder);
                }
            }
            catch (Exception e)
            {
                RingLog("bdx manual refresh failed: " + e.Message);
            }
        }

        private static void DumpCurrent()
        {
            string key = CurrentAssetKey();
            L.LogInfo("[Swap] current asset = " + key);
            List<Entry> list;
            if (key != null && Index.TryGetValue(key, out list))
            {
                foreach (Entry e in list)
                    L.LogInfo("[Swap]   " + (e.Active ? "[on ] " : "[off] ") + e.Folder + "   (" + e.Dir + ")");
                Toast("Dumped " + list.Count + " mods for " + key);
            }
            else Toast("No candidates: " + key);

            DumpConflicts();
        }

        // every asset that more than one mod provides - i.e. the conflict / duplicate list
        private static void DumpConflicts()
        {
            int shown = 0, total = 0;
            foreach (KeyValuePair<string, List<Entry>> kv in Index)
            {
                if (kv.Value.Count < 2) continue;
                total++;
                if (shown >= 80) continue;
                shown++;

                StringBuilder sb = new StringBuilder();
                sb.Append("[Swap] CONFLICT ").Append(kv.Key).Append(" : ");
                for (int i = 0; i < kv.Value.Count; i++)
                {
                    if (i > 0) sb.Append("  |  ");
                    sb.Append(kv.Value[i].Active ? "[on] " : "[off] ").Append(kv.Value[i].Folder);
                }
                L.LogInfo(sb.ToString());
            }
            L.LogInfo("[Swap] conflicts total = " + total + " (logged " + shown + ")");
            Toast("Conflicts: " + total + " (see LogOutput.log)");
        }

        // ---------- startup state ----------

        private static void ApplySavedOnStartup()
        {
            try
            {
                foreach (KeyValuePair<string, string> kv in Saved)
                {
                    List<Entry> list;
                    if (!Index.TryGetValue(kv.Key, out list)) continue;
                    Entry want = null;
                    foreach (Entry e in list)
                        if (string.Equals(e.Folder, kv.Value, StringComparison.OrdinalIgnoreCase)) { want = e; break; }
                    if (want == null) continue;

                    foreach (Entry e in list)
                        if (e.Active && e != want) MoveEntry(e, disabledDir);
                    if (!want.Active) MoveEntry(want, modsDir);
                }
            }
            catch (Exception e) { L.LogWarning("[Swap] apply state failed: " + e.Message); }
        }

        // ---------- ui ----------

        private static void Toast(string text)
        {
            toastText = text;
            toastUntil = Time.unscaledTime + ToastSeconds;
        }

        private void OnGUI()
        {
            try
            {
                if (string.IsNullOrEmpty(toastText) || Time.unscaledTime > toastUntil) return;

                if (styleBox == null)
                {
                    styleBox = new GUIStyle(GUI.skin.box);
                    styleText = new GUIStyle(GUI.skin.label);
                    styleText.alignment = TextAnchor.MiddleCenter;
                    styleText.fontSize = 15;
                }

                float remain = toastUntil - Time.unscaledTime;
                float a = remain < ToastFade ? Mathf.Clamp01(remain / ToastFade) : 1f;

                Color old = GUI.color;
                GUI.color = new Color(1f, 1f, 1f, a);
                styleText.normal.textColor = new Color(1f, 1f, 1f, a);

                float w = 780f, h = 44f;
                Rect r = new Rect((Screen.width - w) * 0.5f, Screen.height - 210f, w, h);
                GUI.Box(r, GUIContent.none, styleBox);
                GUI.Label(r, toastText, styleText);
                GUI.color = old;
            }
            catch { }
        }
    }

    public static class SwapPatches
    {
        internal static void Apply()
        {
            Harmony h = new Harmony("dsh.bdx.modswap.patches");
            Patch(h, typeof(SkeletonGraphic), "Initialize", "GraphicInit", true);
            Patch(h, typeof(SkeletonAnimation), "Initialize", "AnimationInit", true);
            Patch(h, typeof(SkeletonGraphic), "OnDestroy", "GraphicDestroy", false);
            Patch(h, typeof(SkeletonRenderer), "OnDestroy", "AnimationDestroy", false);
        }

        private static void Patch(Harmony h, Type type, string target, string patchName, bool postfix)
        {
            try
            {
                MethodInfo mi = null;
                MethodInfo[] all = type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i].Name == target && !all[i].IsAbstract) { mi = all[i]; break; }
                }
                if (mi == null) return;

                MethodInfo pm = typeof(SwapPatches).GetMethod(patchName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (pm == null) return;

                HarmonyMethod hm = new HarmonyMethod(pm);
                if (postfix) h.Patch(mi, postfix: hm);
                else h.Patch(mi, prefix: hm);
            }
            catch (Exception e)
            {
                if (ModSwapPlugin.L != null) ModSwapPlugin.L.LogWarning("[Swap] patch " + target + " skipped: " + e.Message);
            }
        }

        public static void GraphicInit(SkeletonGraphic __instance)
        {
            try { ModSwapPlugin.Register(__instance); } catch { }
        }

        public static void AnimationInit(SkeletonAnimation __instance)
        {
            try { ModSwapPlugin.Register(__instance); } catch { }
        }

        public static void GraphicDestroy(SkeletonGraphic __instance)
        {
            try { ModSwapPlugin.Unregister(__instance); } catch { }
        }

        public static void AnimationDestroy(SkeletonRenderer __instance)
        {
            try { ModSwapPlugin.Unregister(__instance); } catch { }
        }
    }
}
