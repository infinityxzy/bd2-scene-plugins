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

namespace BDXVariantProbe
{
    [BepInPlugin("dsh.bdx.variantprobe", "切换差分插件", "1.0.10")]
    public class ProbePlugin : BaseUnityPlugin
    {
        internal static ManualLogSource L;
        internal static ProbePlugin Instance;

        // every initialised spine registers itself; nothing is ever scanned
        private static readonly List<Component> Spines = new List<Component>();
        private static readonly Dictionary<int, List<string>> NameCache = new Dictionary<int, List<string>>();
        private static readonly Dictionary<int, string> LastPick = new Dictionary<int, string>();
        private static readonly HashSet<int> Reverted = new HashSet<int>();
        private static readonly Dictionary<string, string> Saved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static readonly List<string> Ring = new List<string>();

        private static string ringPath;
        private static string statePath;

        private static float playSpeed = 1f;
        private static bool paused;

        private static string toastText = string.Empty;
        private static float toastUntil;
        private static GUIStyle styleBox;
        private static GUIStyle styleText;
        private const float ToastSeconds = 1.2f;
        private const float ToastFade = 0.35f;

        private static Target overridden;
        private static Target pinnedTarget;       // the spine we just switched, keep our choice for a moment
        private static float nextHoldCheck;
        private static string pinnedName;
        private static float pinnedUntil;
        private static string defaultAnim;
        private static bool defaultLoop = true;

        internal class Target
        {
            public Component comp;
            public Skeleton Skeleton;
            public AnimationState State;
            public string AssetName;
            public int Id { get { return comp.GetInstanceID(); } }
            public Transform T { get { return comp.transform; } }
        }

        private void Awake()
        {
            L = Logger;
            Instance = this;
            statePath = Path.Combine(BepInEx.Paths.BepInExRootPath, "BDXVariantProbe.state.txt");
            ringPath = Path.Combine(BepInEx.Paths.BepInExRootPath, "BDXVariantProbe.log");
            LoadState();
            try { ProbePatches.Apply(); }
            catch (Exception e) { L.LogError("[Probe] patch failed: " + e); }
            L.LogInfo("[Probe] ready (no scanning)");
        }

        // ---------- registration ----------

        internal static void Unregister(Component c)
        {
            try
            {
                if (c == null) return;
                int id = c.GetInstanceID();
                Spines.Remove(c);
                NameCache.Remove(id);
                LastPick.Remove(id);
                Reverted.Remove(id);
                if (pinnedTarget != null && pinnedTarget.comp == c) { pinnedTarget = null; pinnedName = null; }
                if (overridden != null && overridden.comp == c) { overridden = null; defaultAnim = null; }
            }
            catch { }
        }

        internal static void Register(Component c)
        {
            try
            {
                if (c == null) return;
                if (!Spines.Contains(c)) Spines.Add(c);
            }
            catch { }
        }

        private static Target Make(Component c)
        {
            if (c == null) return null;

            SkeletonGraphic g = c as SkeletonGraphic;
            if (g != null)
            {
                if (g.Skeleton == null || g.AnimationState == null) return null;
                Target t = new Target();
                t.comp = g; t.Skeleton = g.Skeleton; t.State = g.AnimationState;
                t.AssetName = g.skeletonDataAsset != null ? g.skeletonDataAsset.name : null;
                return t;
            }

            SkeletonAnimation a = c as SkeletonAnimation;
            if (a != null)
            {
                if (a.Skeleton == null || a.AnimationState == null) return null;
                Target t = new Target();
                t.comp = a; t.Skeleton = a.Skeleton; t.State = a.AnimationState;
                t.AssetName = a.skeletonDataAsset != null ? a.skeletonDataAsset.name : null;
                return t;
            }
            return null;
        }

        private static string PathOf(Transform t)
        {
            StringBuilder sb = new StringBuilder(t.name);
            Transform p = t.parent;
            int guard = 0;
            while (p != null && guard++ < 12) { sb.Insert(0, p.name + "/"); p = p.parent; }
            return sb.ToString();
        }

        private static int Score(Target t)
        {
            int s = 0;
            string p = PathOf(t.T);
            if (p.IndexOf("OverBgCutscene", StringComparison.OrdinalIgnoreCase) >= 0) s += 10;
            if (p.IndexOf("Cutscene", StringComparison.OrdinalIgnoreCase) >= 0) s += 6;
            if (p.IndexOf("Preview", StringComparison.OrdinalIgnoreCase) >= 0) s += 5;
            if (p.IndexOf("Dating", StringComparison.OrdinalIgnoreCase) >= 0) s += 8;
            if (p.IndexOf("Interaction", StringComparison.OrdinalIgnoreCase) >= 0) s += 6;
            if (p.IndexOf("Illust", StringComparison.OrdinalIgnoreCase) >= 0) s += 4;
            if (t.comp.gameObject.activeInHierarchy) s += 3;
            if (NamesOf(t).Count > 3) s += 1;
            return s;
        }

        private static Target Pick()
        {
            Target best = null;
            int bestScore = -1;
            for (int i = Spines.Count - 1; i >= 0; i--)
            {
                Component c = Spines[i];
                if (c == null) { Spines.RemoveAt(i); continue; }
                Target t = Make(c);
                if (t == null) continue;
                if (NamesOf(t).Count == 0) continue;
                int sc = Score(t);
                if (sc > bestScore) { best = t; bestScore = sc; }
            }
            return best;
        }

        private static List<string> NamesOf(Target t)
        {
            List<string> cached;
            if (NameCache.TryGetValue(t.Id, out cached)) return cached;

            List<string> names = new List<string>();
            try
            {
                ExposedList<Animation> anims = t.Skeleton.Data.Animations;
                for (int i = 0; i < anims.Count; i++) names.Add(anims.Items[i].Name);
            }
            catch { }
            NameCache[t.Id] = names;
            return names;
        }

        private static string CurrentOf(Target t)
        {
            try
            {
                TrackEntry e = t.State.GetCurrent(0);
                if (e != null && e.Animation != null) return e.Animation.Name;
            }
            catch { }
            return null;
        }

        private static bool CurrentLoop(Target t)
        {
            try
            {
                TrackEntry e = t.State.GetCurrent(0);
                if (e != null) return e.Loop;
            }
            catch { }
            return true;
        }

        // ---------- input ----------

        private void Update()
        {
            try
            {
                if (overridden != null && Input.GetMouseButtonDown(0)) RevertToDefault();

                // hold our animation, but never fight the game more than a few times per second:
                // calling SetAnimation every frame allocates a TrackEntry each time and causes GC hitches
                if (pinnedTarget != null && Time.unscaledTime >= nextHoldCheck)
                {
                    nextHoldCheck = Time.unscaledTime + 0.15f;
                    if (Time.unscaledTime > pinnedUntil) pinnedTarget = null;
                    else if (pinnedTarget.comp == null) pinnedTarget = null;
                    else
                    {
                        Target p = Make(pinnedTarget.comp);
                        if (p == null) pinnedTarget = null;
                        else if (CurrentOf(p) != pinnedName)
                        {
                            try { p.State.SetAnimation(0, pinnedName, true); } catch { }
                        }
                    }
                }

                bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
                bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);

                if (ctrl && !shift)
                {
                    if (Input.GetKeyDown(KeyCode.Space)) { paused = !paused; ApplySpeed(); return; }
                    for (int d = 1; d <= 5; d++)
                    {
                        if (Input.GetKeyDown(KeyCode.Alpha0 + d) || Input.GetKeyDown(KeyCode.Keypad0 + d))
                        { playSpeed = d; paused = false; ApplySpeed(); return; }
                    }
                }
                else if (shift && !ctrl)
                {
                    for (int d = 1; d <= 5; d++)
                    {
                        if (Input.GetKeyDown(KeyCode.Alpha0 + d) || Input.GetKeyDown(KeyCode.Keypad0 + d))
                        { playSpeed = 1f / d; paused = false; ApplySpeed(); return; }
                    }
                }

                if (!ctrl || shift) return;

                if (Input.GetKeyDown(KeyCode.RightArrow)) Cycle(1);
                else if (Input.GetKeyDown(KeyCode.LeftArrow)) Cycle(-1);
                else if (Input.GetKeyDown(KeyCode.UpArrow)) StageJump(-1);
                else if (Input.GetKeyDown(KeyCode.DownArrow)) StageJump(1);
                else if (Input.GetKeyDown(KeyCode.Tab)) LogAll();
            }
            catch (Exception e) { L.LogError("[Probe] update error: " + e); }
        }

        private static void ApplySpeed()
        {
            Target t = Pick();
            if (t == null) { Toast("No spine found"); return; }
            try { t.State.TimeScale = paused ? 0f : playSpeed; } catch { }
            Toast(paused ? "Paused" : ("Speed x" + playSpeed.ToString("0.0")));
            FileLog("speed " + (paused ? "paused" : playSpeed.ToString("0.0")));
        }

        // ---------- animation helpers ----------

        internal class AnimId
        {
            public string Type;
            public int Stage;
        }

        private static AnimId ParseId(string name)
        {
            AnimId id = new AnimId();
            id.Type = string.Empty;
            id.Stage = 0;
            if (string.IsNullOrEmpty(name)) return id;

            int i = 0;
            while (i < name.Length && char.IsLetter(name[i])) i++;
            id.Type = name.Substring(0, i).ToLowerInvariant();

            int d = i;
            while (i < name.Length && char.IsDigit(name[i])) i++;
            if (i > d)
            {
                int v;
                if (int.TryParse(name.Substring(d, i - d), out v)) id.Stage = v;
            }
            return id;
        }

        private static bool IsDatingLike(List<string> all)
        {
            foreach (string n in all)
            {
                AnimId a = ParseId(n);
                if (a.Type == "mix" && a.Stage > 0) return true;
            }
            return false;
        }

        private static List<string> BuildStageGroup(int stage, List<string> all)
        {
            List<string> idle = new List<string>();
            List<string> mix = new List<string>();
            List<string> motion = new List<string>();

            foreach (string n in all)
            {
                AnimId a = ParseId(n);
                if (a.Stage != stage) continue;
                if (a.Type == "idle") idle.Add(n);
                else if (a.Type == "mix") mix.Add(n);
                else if (a.Type == "motion") motion.Add(n);
            }

            idle.Sort(NaturalCompare);
            mix.Sort(NaturalCompare);
            motion.Sort(NaturalCompare);

            List<string> res = new List<string>();
            res.AddRange(idle);
            res.AddRange(mix);
            res.AddRange(motion);
            return res;
        }

        private static int NaturalCompare(string a, string b)
        {
            int i = 0, j = 0;
            while (i < a.Length && j < b.Length)
            {
                if (char.IsDigit(a[i]) && char.IsDigit(b[j]))
                {
                    int si = i, sj = j;
                    while (i < a.Length && char.IsDigit(a[i])) i++;
                    while (j < b.Length && char.IsDigit(b[j])) j++;
                    string na = a.Substring(si, i - si).TrimStart('0');
                    string nb = b.Substring(sj, j - sj).TrimStart('0');
                    if (na.Length != nb.Length) return na.Length - nb.Length;
                    int c = string.CompareOrdinal(na, nb);
                    if (c != 0) return c;
                }
                else
                {
                    char ca = char.ToLowerInvariant(a[i]);
                    char cb = char.ToLowerInvariant(b[j]);
                    if (ca != cb) return ca.CompareTo(cb);
                    i++; j++;
                }
            }
            return (a.Length - i) - (b.Length - j);
        }

        private static bool IsStaticName(string n)
        {
            if (string.IsNullOrEmpty(n)) return false;
            for (int i = 0; i < n.Length; i++) if (!char.IsDigit(n[i])) return false;
            return true;
        }

        private static HashSet<int> AttachmentSlots(Animation a)
        {
            HashSet<int> set = new HashSet<int>();
            if (a == null) return set;
            try
            {
                for (int i = 0; i < a.Timelines.Count; i++)
                {
                    AttachmentTimeline at = a.Timelines.Items[i] as AttachmentTimeline;
                    if (at != null) set.Add(at.SlotIndex);
                }
            }
            catch { }
            return set;
        }

        // static layers ("00", "01"...) keep their attachments after a switch and cover the scene
        private static void ClearStaticOverlays(Target t, string targetName)
        {
            try
            {
                SkeletonData data = t.Skeleton.Data;
                Animation tgt = data.FindAnimation(targetName);
                HashSet<int> tgtSlots = AttachmentSlots(tgt);

                for (int i = 0; i < data.Animations.Count; i++)
                {
                    Animation a = data.Animations.Items[i];
                    if (!IsStaticName(a.Name)) continue;
                    foreach (int idx in AttachmentSlots(a))
                    {
                        if (tgtSlots.Contains(idx)) continue;
                        if (idx < 0 || idx >= t.Skeleton.Slots.Count) continue;
                        t.Skeleton.Slots.Items[idx].Attachment = null;
                    }
                }
            }
            catch { }
        }

        // ---------- actions ----------

        private static void RevertToDefault()
        {
            pinnedTarget = null; pinnedName = null;   // release the hold first
            try
            {
                if (overridden != null && defaultAnim != null)
                {
                    overridden.State.SetAnimation(0, defaultAnim, defaultLoop);
                    Reverted.Add(overridden.Id);
                    FileLog("revert -> " + defaultAnim);
                }
            }
            catch { }
            overridden = null;
            defaultAnim = null;
        }

        private static void Apply(Target t, string from, string target, bool loop, string suffix, bool remember)
        {
            if (overridden == null || overridden.Id != t.Id)
            {
                defaultAnim = from;
                defaultLoop = loop;
            }

            try { t.State.SetAnimation(0, target, loop); } catch { }

            ClearStaticOverlays(t, target);

            LastPick[t.Id] = target;
            Reverted.Remove(t.Id);
            overridden = t;

            pinnedTarget = t;
            pinnedName = target;
            pinnedUntil = Time.unscaledTime + 99999f;   // keep it until the user clicks

            if (remember && !string.IsNullOrEmpty(t.AssetName))
            {
                Saved[t.AssetName] = target;
                SaveState();
            }

            string msg = target + (loop ? "  (loop)" : "  (once)") + suffix;
            Toast(msg);
            FileLog(PathOf(t.T) + " -> " + msg);
        }

        private static void Cycle(int dir)
        {
            Target t = Pick();
            if (t == null) { Toast("No spine found"); return; }

            string current = CurrentOf(t);
            if (current == null) { Toast("No current animation"); return; }

            string anchor = current;
            string last;
            if (Reverted.Contains(t.Id) && LastPick.TryGetValue(t.Id, out last) && last != current) anchor = last;

            List<string> all = NamesOf(t);
            AnimId cur = ParseId(anchor);

            bool dating = IsDatingLike(all);
            List<string> members;
            if (dating && cur.Stage > 0) members = BuildStageGroup(cur.Stage, all);
            else { members = new List<string>(all); members.Sort(NaturalCompare); }

            if (members.Count == 0) { Toast("No animation"); return; }

            int idx = members.IndexOf(anchor);
            if (idx < 0) idx = members.IndexOf(current);
            if (idx < 0) idx = 0;
            idx = (idx + dir) % members.Count;
            if (idx < 0) idx += members.Count;

            Apply(t, current, members[idx], CurrentLoop(t),
                  "   [" + (idx + 1) + "/" + members.Count + (dating ? ("  stage " + cur.Stage) : "") + "]", true);
        }

        private static void StageJump(int dir)
        {
            Target t = Pick();
            if (t == null) { Toast("No spine found"); return; }

            string current = CurrentOf(t);
            if (current == null) { Toast("No current animation"); return; }

            string anchor = current;
            string last;
            if (Reverted.Contains(t.Id) && LastPick.TryGetValue(t.Id, out last) && last != current) anchor = last;

            List<string> all = NamesOf(t);
            if (!IsDatingLike(all)) { Toast("Not a dating scene"); return; }

            List<int> stages = new List<int>();
            foreach (string n in all)
            {
                AnimId a = ParseId(n);
                if ((a.Type == "mix" || a.Type == "idle") && a.Stage > 0 && !stages.Contains(a.Stage)) stages.Add(a.Stage);
            }
            stages.Sort();
            if (stages.Count < 2) { Toast("Only one stage"); return; }

            int curStage = ParseId(anchor).Stage;
            int si = stages.IndexOf(curStage);
            if (si < 0) si = dir > 0 ? -1 : 0;
            si = (si + dir) % stages.Count;
            if (si < 0) si += stages.Count;
            int newStage = stages[si];

            List<string> group = BuildStageGroup(newStage, all);
            if (group.Count == 0) { Toast("Empty stage " + newStage); return; }

            Apply(t, current, group[0], CurrentLoop(t),
                  "   [stage " + newStage + " " + (si + 1) + "/" + stages.Count + "]", false);
        }

        private static void LogAll()
        {
            L.LogInfo("[Probe] registered spines = " + Spines.Count);
            foreach (Component c in new List<Component>(Spines))
            {
                Target t = Make(c);
                if (t == null) continue;
                L.LogInfo("[Probe]   " + PathOf(t.T) + " asset=" + t.AssetName + " cur=" + CurrentOf(t)
                          + " anims=" + string.Join(", ", NamesOf(t).ToArray()));
            }
            Toast("Dumped " + Spines.Count + " spines");
        }

        // ---------- state / log / toast ----------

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
            }
            catch { }
        }

        private static void SaveState()
        {
            try
            {
                List<string> lines = new List<string>();
                foreach (KeyValuePair<string, string> kv in Saved) lines.Add(kv.Key + "\t" + kv.Value);
                File.WriteAllLines(statePath, lines.ToArray());
            }
            catch { }
        }

        private static void FileLog(string line)
        {
            try
            {
                Ring.Add(DateTime.Now.ToString("HH:mm:ss") + "  " + line);
                while (Ring.Count > 10) Ring.RemoveAt(0);
                File.WriteAllLines(ringPath, Ring.ToArray());
            }
            catch { }
        }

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
                    styleText.fontSize = 16;
                }
                float remain = toastUntil - Time.unscaledTime;
                float a = remain < ToastFade ? Mathf.Clamp01(remain / ToastFade) : 1f;
                Color old = GUI.color;
                GUI.color = new Color(1f, 1f, 1f, a);
                styleText.normal.textColor = new Color(1f, 1f, 1f, a);
                float w = 760f, h = 44f;
                Rect r = new Rect((Screen.width - w) * 0.5f, Screen.height - 150f, w, h);
                GUI.Box(r, GUIContent.none, styleBox);
                GUI.Label(r, toastText, styleText);
                GUI.color = old;
            }
            catch { }
        }

        internal static bool HasSaved(string assetName)
        {
            return !string.IsNullOrEmpty(assetName) && Saved.ContainsKey(assetName);
        }
    }

    public static class ProbePatches
    {
        // patch each method on its own: one missing method must not kill the rest
        internal static void Apply()
        {
            Harmony h = new Harmony("dsh.bdx.variantprobe.patches");
            Patch(h, typeof(SkeletonGraphic), "Initialize", "GraphicInit", true);
            Patch(h, typeof(SkeletonAnimation), "Initialize", "AnimationInit", true);
            Patch(h, typeof(SkeletonGraphic), "OnDestroy", "GraphicDestroy", false);
            Patch(h, typeof(SkeletonAnimation), "OnDestroy", "AnimationDestroy", false);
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

                MethodInfo pm = typeof(ProbePatches).GetMethod(patchName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (pm == null) return;

                HarmonyMethod hm = new HarmonyMethod(pm);
                if (postfix) h.Patch(mi, postfix: hm);
                else h.Patch(mi, prefix: hm);
            }
            catch (Exception e)
            {
                if (ProbePlugin.L != null) ProbePlugin.L.LogWarning("[Probe] patch " + target + " skipped: " + e.Message);
            }
        }

        public static void GraphicInit(SkeletonGraphic __instance)
        {
            try { if (__instance != null) ProbePlugin.Register(__instance); } catch { }
        }

        public static void AnimationInit(SkeletonAnimation __instance)
        {
            try { if (__instance != null) ProbePlugin.Register(__instance); } catch { }
        }

        public static void GraphicDestroy(SkeletonGraphic __instance)
        {
            try { ProbePlugin.Unregister(__instance); } catch { }
        }

        public static void AnimationDestroy(SkeletonAnimation __instance)
        {
            try { ProbePlugin.Unregister(__instance); } catch { }
        }
    }
}
