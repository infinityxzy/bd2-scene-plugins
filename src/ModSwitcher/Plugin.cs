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
    [BepInPlugin("dsh.bdx.modswap", "BDX Mod Swap", "0.1.8")]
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
        private static readonly Dictionary<int, SdaOriginal> Originals = new Dictionary<int, SdaOriginal>();
        private const string VanillaMarker = "@vanilla";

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

        internal class SdaOriginal
        {
            public TextAsset SkeletonJSON;
            public AtlasAssetBase[] AtlasAssets;
            public float DefaultMix;
        }

        private void Awake()
        {
            L = Logger;
            inst = this;
            try { SwapPatches.Apply(); }
            catch (Exception e) { L.LogError("[Swap] patch failed: " + e); }
            try { StartCoroutine(SwapPatches.WaitPatchBdx()); } catch { }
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

        internal static void CaptureOriginal(SkeletonDataAsset sda)
        {
            try
            {
                if (sda == null) return;
                int id = sda.GetInstanceID();
                if (Originals.ContainsKey(id)) return;
                SdaOriginal o = new SdaOriginal();
                o.SkeletonJSON = sda.skeletonJSON;
                o.AtlasAssets = sda.atlasAssets;
                o.DefaultMix = sda.defaultMix;
                Originals[id] = o;
                if (L != null) L.LogInfo("[Swap] saved original sda: " + sda.name);
            }
            catch { }
        }

        private static string CurrentAssetKey()
        {
            // prefer the visible spine whose asset has the most mod candidates
            string best = null;
            int bestCand = -1, bestScore = int.MinValue;
            bool bestActive = false;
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
                Behaviour behaviour = c as Behaviour;
                bool active = c.gameObject.activeInHierarchy && (behaviour == null || behaviour.enabled);

                // Pick the spine that is actually on screen. Previously we picked the spine
                // with the most mod candidates, which could select a hidden spine left over
                // from a previous screen (e.g. char003801 while the dating19 screen is open).
                bool better;
                if (active != bestActive) better = active;
                else if (sc != bestScore) better = sc > bestScore;
                else better = cand > bestCand;

                if (better)
                {
                    bestActive = active; bestCand = cand; bestScore = sc; best = key;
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

            list.Sort(delegate (Entry a, Entry b) { return string.Compare(a.Folder, b.Folder, StringComparison.OrdinalIgnoreCase); });

            // drop blocked folders so a mislabelled mod never hijacks another costume
            List<Entry> usable = new List<Entry>();
            foreach (Entry e in list) if (!Blocked.Contains(e.Folder)) usable.Add(e);

            if (usable.Count == 0)
            {
                Toast("All candidates blocked for " + key);
                RingLog("switch: all candidates blocked for " + key);
                return;
            }

            if (switching) { Toast("Still switching, please wait"); return; }

            Entry current = null;
            foreach (Entry e in usable) if (e.Active) { current = e; break; }

            // choices are: all usable mods, then vanilla (no mod for this asset)
            int total = usable.Count + 1;
            int idx = current != null ? usable.IndexOf(current) : usable.Count;
            idx += dir;
            if (idx >= total) idx = 0;
            if (idx < 0) idx = total - 1;
            bool nextIsVanilla = idx == usable.Count;
            Entry next = nextIsVanilla ? null : usable[idx];

            // disable every active mod that provides this asset except the chosen one;
            // when vanilla is chosen, disable every active mod
            List<string> moved = new List<string>();
            foreach (Entry e in list)
            {
                // Only move the mod folder currently in use for this asset. When switching
                // to vanilla that is exactly one folder; for a normal switch it is the
                // current mod (and the target is moved into mods below).
                bool disable = e.Active && e != next && (!nextIsVanilla || e == current);
                if (disable)
                {
                    string oldPath = Path.Combine(e.Dir, e.Folder);
                    MoveEntry(e, disabledDir);
                    moved.Add(oldPath);
                    moved.Add(Path.Combine(disabledDir, e.Folder));
                }
            }
            if (next != null)
            {
                string nextOld = Path.Combine(next.Dir, next.Folder);
                MoveEntry(next, modsDir);
                moved.Add(nextOld);
                moved.Add(Path.Combine(modsDir, next.Folder));
            }

            Saved[key] = nextIsVanilla ? VanillaMarker : next.Folder;
            SaveState();

            switching = true;
            HotRefresh(key, nextIsVanilla ? null : next.Folder, moved, nextIsVanilla);

            string label = nextIsVanilla ? "原版 (Vanilla)" : next.Folder;
            string msg = key + "  ->  " + label + "   (" + (idx + 1) + "/" + total + ")";
            Toast(msg);
            RingLog(msg);
        }
        // ---------- hot swap ----------

        internal static Type FindType(string fullName)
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
        private static bool pendingVanilla;
        private static bool switching;

        private static void HotRefresh(string assetKey, string newFolderName, List<string> movedPaths, bool toVanilla)
        {
            try
            {
                // Tell BrownDustX which folders changed and start its own reload coroutine.
                // The watcher API changed in BDX 2.42: OnModsFolderChanged(HashSet<string>) sets
                // the pending flag/directories, and the coroutine method now takes no arguments.
                // The old 2.41 signature (bool, FileSystemEventArgs) is kept as a fallback.
                Type bdxType = FindType("BrownDustX.BrownDustX");
                if (bdxType != null)
                {
                    FieldInfo fInst = bdxType.GetField("Instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    FieldInfo fDirs = bdxType.GetField("WatcherModifiedDirectories", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    FieldInfo fFlag = bdxType.GetField("WatcherChangesDetected", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    object bdx = fInst != null ? fInst.GetValue(null) : null;
                    HashSet<string> dirs = fDirs != null ? fDirs.GetValue(null) as HashSet<string> : null;
                    MethodInfo onChanged = bdxType.GetMethod("OnModsFolderChanged", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    MethodInfo start = bdxType.GetMethod("StartGetModsCoroutine", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    bool notified = false;
                    if (bdx != null)
                    {
                        if (onChanged != null)
                        {
                            ParameterInfo[] ops = onChanged.GetParameters();
                            if (ops.Length == 1 && ops[0].ParameterType == typeof(HashSet<string>))
                            {
                                HashSet<string> set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                foreach (string p in movedPaths) set.Add(p);
                                onChanged.Invoke(null, new object[] { set });
                                notified = true;
                            }
                        }
                        if (!notified && dirs != null)
                        {
                            lock (dirs) { foreach (string p in movedPaths) dirs.Add(p); }
                            if (fFlag != null) fFlag.SetValue(null, true);
                            notified = true;
                        }
                        if (start != null && movedPaths.Count > 0)
                        {
                            ParameterInfo[] sp = start.GetParameters();
                            if (sp.Length == 0)
                            {
                                start.Invoke(bdx, new object[0]);
                            }
                            else
                            {
                                // BDX 2.41 dereferences e.FullPath when fromWatcher is true.
                                FileSystemEventArgs ev = new FileSystemEventArgs(WatcherChangeTypes.Changed, movedPaths[0], "x");
                                start.Invoke(bdx, new object[] { true, ev });
                            }
                        }
                        else if (start == null) RingLog("BDX StartGetModsCoroutine not found");
                        if (!notified) RingLog("BDX watcher API not found");
                    }
                    else RingLog("BDX watcher API not found");
                }

                pendingComp = lastGraphic != null ? (Component)lastGraphic : (Component)lastAnimation;
                pendingAsset = assetKey;
                pendingFolder = newFolderName;
                pendingVanilla = toVanilla;
                pendingMoved = movedPaths != null ? movedPaths : new List<string>();
                if (inst != null && pendingComp != null) inst.StartCoroutine(RebuildCo());
                else switching = false;
                RingLog("switched (BDX reload requested): " + assetKey + " -> " + (toVanilla ? "原版" : newFolderName));
            }
            catch (Exception e)
            {
                switching = false;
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
            if (comp == null) { switching = false; pendingVanilla = false; yield break; }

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

                if (!pendingVanilla)
                {
                    Type sr = FindType("BrownDustX.HarmonyPatches.SpineReplacer");
                    if (sr != null)
                    {
                        MethodInfo rep = sr.GetMethod("ReplaceSpineData", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                        if (rep != null) rep.Invoke(null, new object[] { sda, comp.gameObject });
                    }
                }
                else
                {
                    SdaOriginal orig;
                    if (Originals.TryGetValue(sda.GetInstanceID(), out orig))
                    {
                        sda.skeletonJSON = orig.SkeletonJSON;
                        sda.atlasAssets = orig.AtlasAssets != null ? (AtlasAssetBase[])orig.AtlasAssets.Clone() : null;
                        sda.defaultMix = orig.DefaultMix;
                        RingLog("vanilla restored original sda: " + sda.name);
                    }
                    else RingLog("vanilla FAILED: no original snapshot for " + sda.name);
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
            pendingVanilla = false;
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

                bool toVanilla = pendingVanilla;
                string expect = (!toVanilla && !string.IsNullOrEmpty(pendingFolder)) ? Path.Combine(modsDir, pendingFolder) : null;
                string active = lm[pendingAsset] as string;
                RingLog("bdx verify: " + pendingAsset + " -> " + (active != null ? active : "<none>") + " (expect " + (expect != null ? expect : "原版") + ")");
                if (!toVanilla && string.Equals(active, expect, StringComparison.OrdinalIgnoreCase)) return;

                RingLog(toVanilla ? "bdx vanilla cleanup" : "bdx reload missed, manual refresh");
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

                if (!toVanilla)
                {
                    MethodInfo add = mm.GetMethod("AddModFolder", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    if (add != null && expect != null && Directory.Exists(expect))
                    {
                        add.Invoke(null, new object[] { expect, new List<string>(), new List<string>(), false });
                        RingLog("manual AddModFolder ok: " + pendingFolder);
                    }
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

                    // Never move an already-enabled mod out at startup. If another mod is
                    // active for this asset, the user or the mod manager has made a newer
                    // choice and that choice wins. Only restore the remembered folder when
                    // nothing is enabled for this asset.
                    bool anyActive = false;
                    foreach (Entry e in list) if (e.Active) { anyActive = true; break; }
                    if (anyActive) continue;

                    if (string.Equals(kv.Value, VanillaMarker, StringComparison.OrdinalIgnoreCase))
                        continue;

                    Entry want = null;
                    foreach (Entry e in list)
                        if (string.Equals(e.Folder, kv.Value, StringComparison.OrdinalIgnoreCase)) { want = e; break; }
                    if (want != null) MoveEntry(want, modsDir);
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
            PatchInit(h, typeof(SkeletonGraphic), "Initialize", "GraphicCapture", "GraphicInit");
            PatchInit(h, typeof(SkeletonAnimation), "Initialize", "AnimationCapture", "AnimationInit");
            Patch(h, typeof(SkeletonGraphic), "OnDestroy", "GraphicDestroy", false);
            Patch(h, typeof(SkeletonRenderer), "OnDestroy", "AnimationDestroy", false);
        }

        private static void PatchInit(Harmony h, Type type, string target, string prefixName, string postfixName)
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
                MethodInfo pre = typeof(SwapPatches).GetMethod(prefixName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                MethodInfo post = typeof(SwapPatches).GetMethod(postfixName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (pre == null || post == null) return;
                HarmonyMethod hpre = new HarmonyMethod(pre);
                hpre.priority = 0; // capture the untouched asset before BrownDustX replaces it
                HarmonyMethod hpost = new HarmonyMethod(post);
                h.Patch(mi, prefix: hpre, postfix: hpost);
            }
            catch (Exception e)
            {
                if (ModSwapPlugin.L != null) ModSwapPlugin.L.LogWarning("[Swap] init patch " + target + " skipped: " + e.Message);
            }
        }

        private static bool bdxCapturePatched;
        private static Harmony bdxCaptureHarmony;

        internal static bool TryPatchBdxReplace()
        {
            if (bdxCapturePatched) return true;
            try
            {
                Type sr = ModSwapPlugin.FindType("BrownDustX.HarmonyPatches.SpineReplacer");
                if (sr == null) return false;
                MethodInfo mi = null;
                foreach (MethodInfo m in sr.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (m.Name == "ReplaceSpineData" && m.GetParameters().Length == 2) { mi = m; break; }
                }
                if (mi == null) return false;
                MethodInfo pre = typeof(SwapPatches).GetMethod("BdxReplaceCapture", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (pre == null) return false;
                if (bdxCaptureHarmony == null) bdxCaptureHarmony = new Harmony("dsh.bdx.modswap.bdxcapture");
                HarmonyMethod hm = new HarmonyMethod(pre);
                hm.priority = 0;
                bdxCaptureHarmony.Patch(mi, prefix: hm);
                bdxCapturePatched = true;
                if (ModSwapPlugin.L != null) ModSwapPlugin.L.LogInfo("[Swap] hooked BDX ReplaceSpineData");
                return true;
            }
            catch { return false; }
        }

        private static bool introCapturePatched;
        private static Harmony introCaptureHarmony;

        internal static bool TryPatchBdxIntro()
        {
            if (introCapturePatched) return true;
            try
            {
                Type iu = ModSwapPlugin.FindType("BrownDustX.HarmonyPatches.IntroUIUtils");
                if (iu == null) return false;
                MethodInfo mi = null;
                foreach (MethodInfo m in iu.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    var ps = m.GetParameters();
                    if (m.Name == "ReplaceSpine" && ps.Length == 3 && ps[0].ParameterType == typeof(SkeletonGraphic)) { mi = m; break; }
                }
                if (mi == null) return false;
                MethodInfo pre = typeof(SwapPatches).GetMethod("BdxIntroCapture", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (pre == null) return false;
                if (introCaptureHarmony == null) introCaptureHarmony = new Harmony("dsh.bdx.modswap.introcapture");
                HarmonyMethod hm = new HarmonyMethod(pre);
                hm.priority = 0;
                introCaptureHarmony.Patch(mi, prefix: hm);
                introCapturePatched = true;
                if (ModSwapPlugin.L != null) ModSwapPlugin.L.LogInfo("[Swap] hooked BDX IntroUIUtils");
                return true;
            }
            catch { return false; }
        }

        internal static IEnumerator WaitPatchBdx()
        {
            for (int i = 0; i < 300; i++)
            {
                bool a = TryPatchBdxReplace();
                bool b = TryPatchBdxIntro();
                if (a && b) yield break;
                yield return new WaitForSecondsRealtime(0.5f);
            }
            if (ModSwapPlugin.L != null) ModSwapPlugin.L.LogWarning("[Swap] BDX capture hooks missing; replacer=" + (TryPatchBdxReplace() ? "ok" : "no") + " intro=" + (TryPatchBdxIntro() ? "ok" : "no"));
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

        public static void GraphicCapture(SkeletonGraphic __instance)
        {
            try { ModSwapPlugin.CaptureOriginal(__instance.skeletonDataAsset); } catch { }
        }

        public static void AnimationCapture(SkeletonAnimation __instance)
        {
            try { ModSwapPlugin.CaptureOriginal(__instance.skeletonDataAsset); } catch { }
        }

        public static void BdxReplaceCapture(SkeletonDataAsset __0)
        {
            try { ModSwapPlugin.CaptureOriginal(__0); } catch { }
        }

        public static void BdxIntroCapture(SkeletonGraphic __0)
        {
            try { ModSwapPlugin.CaptureOriginal(__0.skeletonDataAsset); } catch { }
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
