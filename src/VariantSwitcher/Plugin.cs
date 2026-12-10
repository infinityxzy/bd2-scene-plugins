using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using Spine;
using Spine.Unity;
using UnityEngine;

namespace BDXVariantProbe
{
    [BepInPlugin("dsh.bdx.variantprobe", "切换差分插件", "1.0.5")]
    public class ProbePlugin : BaseUnityPlugin
    {
        internal static ManualLogSource L;

        private static readonly List<string> Ring = new List<string>();
        private const int RingMax = 10;
        private static string ringPath;
        private static string statePath;

        private static readonly Dictionary<string, string> Saved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<int, string> AppliedOnce = new Dictionary<int, string>();

        private const float ToastSeconds = 1.2f;
        private const float ToastFade = 0.35f;
        private const float ScanInterval = 0.75f;
        private static float nextScan;

        private static string toastText = string.Empty;
        private static float toastUntil = 0f;
        private static GUIStyle styleBox;
        private static GUIStyle styleText;

        private static Target overridden;
        private static string defaultAnim;
        private static bool defaultLoop = true;

        private static Target pinned;
        private static string pinnedName;
        private static bool pinnedLoop = true;
        private static float pinnedUntil;
        private static float nextPinRetry;
        private const float PinSeconds = 3f;

        // remember the last variant per spine, and whether we just reverted on click,
        // so the next hotkey press continues from where the user was instead of resetting
        private static float playSpeed = 1f;
        private static bool paused;

        private static readonly Dictionary<int, string> LastPick = new Dictionary<int, string>();
        private static readonly HashSet<int> Reverted = new HashSet<int>();

        // passive watcher: the game itself changes animations when a dating scene switches,
        // and static layers from the previous scene can stay visible. Track what played last.
        private static readonly Dictionary<int, string> LastSeen = new Dictionary<int, string>();
        private static float nextWatch;
        private const float WatchInterval = 0.35f;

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
            try { Harmony.CreateAndPatchAll(typeof(ProbePatches)); L.LogInfo("[Probe] Harmony patched OK"); }
            catch (Exception e) { L.LogError("[Probe] patch failed: " + e); }

            statePath = Path.Combine(BepInEx.Paths.BepInExRootPath, "BDXVariantProbe.state.txt");
            LoadState();
            L.LogInfo("[Probe] Ctrl+Left/Right stage members, Ctrl+Up/Down stage jump, Ctrl+Tab dump");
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

        private void Update()
        {
            try
            {
                if (overridden != null && Input.GetMouseButtonDown(0))
                    RevertToDefault();

                if (Time.unscaledTime > nextScan)
                {
                    nextScan = Time.unscaledTime + ScanInterval;
                    TryApplySavedVariant();
                }



                bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
                bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);

                // playback control: Ctrl+Space pause, Ctrl+1..5 speed up, Shift+1..5 slow down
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

        private static bool InLobby()
        {
            try { return UnityEngine.Object.FindObjectOfType<MenuUI>() != null; }
            catch { return false; }
        }

        private static void TryApplySavedVariant()
        {
            if (Saved.Count == 0 || !InLobby()) return;

            Target t = Pick();
            if (t == null || string.IsNullOrEmpty(t.AssetName)) return;

            string want;
            if (!Saved.TryGetValue(t.AssetName, out want) || string.IsNullOrEmpty(want)) return;
            if (CurrentOf(t) == want) return;

            string applied;
            AppliedOnce.TryGetValue(t.Id, out applied);
            if (applied == want) return;

            try
            {
                t.State.SetAnimation(0, want, true);
                AppliedOnce[t.Id] = want;
                FileLog("auto-apply " + t.AssetName + " -> " + want);
            }
            catch { }
        }

        private static void RevertToDefault()
        {
            pinned = null; pinnedName = null;
            try
            {
                if (overridden != null && defaultAnim != null)
                {
                    overridden.State.SetAnimation(0, defaultAnim, defaultLoop);
                    FileLog("revert -> " + defaultAnim);
                    Reverted.Add(overridden.Id);   // remember that the on-screen animation is no longer ours
                }
            }
            catch { }
            overridden = null; defaultAnim = null;
        }

        private static void FileLog(string line)
        {
            try
            {
                if (ringPath == null)
                    ringPath = Path.Combine(BepInEx.Paths.BepInExRootPath, "BDXVariantProbe.log");
                Ring.Add(DateTime.Now.ToString("HH:mm:ss") + "  " + line);
                while (Ring.Count > RingMax) Ring.RemoveAt(0);
                File.WriteAllLines(ringPath, Ring.ToArray());
            }
            catch { }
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

        private static void Toast(string text)
        {
            toastText = text;
            toastUntil = Time.unscaledTime + ToastSeconds;
        }

        private static string PathOf(Transform t)
        {
            StringBuilder sb = new StringBuilder(t.name);
            Transform p = t.parent;
            int guard = 0;
            while (p != null && guard++ < 12) { sb.Insert(0, p.name + "/"); p = p.parent; }
            return sb.ToString();
        }

        private static readonly Dictionary<int, List<string>> NameCache = new Dictionary<int, List<string>>();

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

        private static List<string> NamesOfOld(Target t)
        {
            List<string> names = new List<string>();
            try
            {
                ExposedList<Animation> anims = t.Skeleton.Data.Animations;
                for (int i = 0; i < anims.Count; i++) names.Add(anims.Items[i].Name);
            }
            catch { }
            return names;
        }

        private static string CurrentOf(Target t)
        {
            try
            {
                TrackEntry track = t.State.GetCurrent(0);
                if (track != null && track.Animation != null) return track.Animation.Name;
            }
            catch { }
            return null;
        }

        private static bool CurrentLoop(Target t)
        {
            try
            {
                TrackEntry track = t.State.GetCurrent(0);
                if (track != null) return track.Loop;
            }
            catch { }
            return true;
        }

        private static List<Target> AllTargets()
        {
            List<Target> res = new List<Target>();

            SkeletonGraphic[] gs = UnityEngine.Object.FindObjectsOfType<SkeletonGraphic>();
            foreach (SkeletonGraphic g in gs)
            {
                if (g == null || g.Skeleton == null || g.AnimationState == null) continue;
                Target t = new Target();
                t.comp = g; t.Skeleton = g.Skeleton; t.State = g.AnimationState;
                t.AssetName = g.skeletonDataAsset != null ? g.skeletonDataAsset.name : null;
                res.Add(t);
            }

            SkeletonAnimation[] sa = UnityEngine.Object.FindObjectsOfType<SkeletonAnimation>();
            foreach (SkeletonAnimation a in sa)
            {
                if (a == null || a.Skeleton == null || a.AnimationState == null) continue;
                Target t = new Target();
                t.comp = a; t.Skeleton = a.Skeleton; t.State = a.AnimationState;
                t.AssetName = a.skeletonDataAsset != null ? a.skeletonDataAsset.name : null;
                res.Add(t);
            }
            return res;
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
            foreach (Target t in AllTargets())
            {
                if (NamesOf(t).Count == 0) continue;
                int sc = Score(t);
                if (sc > bestScore) { best = t; bestScore = sc; }
            }
            return best;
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

        // split an animation name into (type, stage number):
        //   mix1_8_3 -> ("mix", 1)
        //   idle2_All -> ("idle", 2)
        //   motion_2_1 -> ("motion", 2)
        //   face_a -> ("face", 0)
        //   001_something -> ("", 1)  (leading digits only)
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

        // a spine is treated as a dating scene only when it has numbered mix actions
        private static bool IsDatingLike(List<string> all)
        {
            foreach (string n in all)
            {
                AnimId a = ParseId(n);
                if (a.Type == "mix" && a.Stage > 0) return true;
            }
            return false;
        }

        // stage order: idleN first, then mixN actions, then motion transitions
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

        // static layers (pure digit animations such as "00") keep their attachments after
        // switching away, so they cover the live scene. Clear the slots they own unless the
        // target animation uses them as well.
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
                        Slot slot = t.Skeleton.Slots.Items[idx];
                        slot.Attachment = null;
                    }
                }
            }
            catch { }
        }

        // clear slots that the previous static layer added and the current animation does not use
        private static void ClearSlotsBetween(Target t, string prevName, string curName)
        {
            try
            {
                SkeletonData data = t.Skeleton.Data;
                Animation prev = data.FindAnimation(prevName);
                Animation cur = data.FindAnimation(curName);
                if (prev == null || cur == null) return;

                HashSet<int> curSlots = AttachmentSlots(cur);
                foreach (int idx in AttachmentSlots(prev))
                {
                    if (curSlots.Contains(idx)) continue;
                    if (idx < 0 || idx >= t.Skeleton.Slots.Count) continue;
                    t.Skeleton.Slots.Items[idx].Attachment = null;
                }
            }
            catch { }
        }

        // runs on its own: detect animations the game changed by itself (scene transitions)
        private static void ApplySpeed()
        {
            Target t = Pick();
            if (t == null) { Toast("No spine found"); return; }
            try { t.State.TimeScale = paused ? 0f : playSpeed; } catch { }
            string msg = paused ? "Paused" : ("Speed x" + playSpeed.ToString("0.0"));
            Toast(msg);
            FileLog("speed " + (paused ? "paused" : playSpeed.ToString("0.0")));
        }

        private static void Apply(Target t, string from, string target, bool loop, string suffix, bool remember)
        {
            if (overridden == null || overridden.Id != t.Id)
            {
                defaultAnim = from;
                defaultLoop = loop;
            }

            try
            {
                t.State.ClearTracks();
                t.Skeleton.SetToSetupPose();
                t.State.SetAnimation(0, target, loop);
                t.State.Apply(t.Skeleton);
                t.Skeleton.Update(0f);
            }
            catch { }

            ClearStaticOverlays(t, target);
            LastPick[t.Id] = target;
            Reverted.Remove(t.Id);
            overridden = t;

            pinned = t; pinnedName = target; pinnedLoop = loop;
            pinnedUntil = Time.unscaledTime + PinSeconds;
            nextPinRetry = 0f;

            if (remember && InLobby() && !string.IsNullOrEmpty(t.AssetName))
            {
                Saved[t.AssetName] = target;
                SaveState();
                AppliedOnce[t.Id] = target;
            }

            string msg = target + (loop ? "  (loop)" : "  (once)") + suffix;
            Toast(msg);
            FileLog(PathOf(t.T) + " -> " + msg);
        }

        // Ctrl+Left / Right : walk through every animation of the current stage
        private static void Cycle(int dir)
        {
            Target t = Pick();
            if (t == null) { Toast("No spine found"); return; }

            string current = CurrentOf(t);
            if (current == null) { Toast("No current animation"); return; }

            // after a click we revert to the game animation; keep using the variant the user
            // was on as the anchor so the next press continues from there
            string anchor = current;
            string last;
            if (Reverted.Contains(t.Id) && LastPick.TryGetValue(t.Id, out last) && last != current)
                anchor = last;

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

            string label = dating ? ("stage " + cur.Stage) : "all";
            FileLog("cycle cur=" + current + " anchor=" + anchor + " dating=" + dating + " stage=" + cur.Stage
                    + " members=" + members.Count + " pick=" + members[idx]);

            try
            {
                Apply(t, current, members[idx], CurrentLoop(t),
                      "   [" + (idx + 1) + "/" + members.Count + "  " + label + "]", true);
            }
            catch (Exception e) { L.LogError("[Probe] SetAnimation failed: " + e); Toast("SetAnimation failed"); }
        }

        // Ctrl+Up / Down : next / previous stage, landing on its first animation
        private static void StageJump(int dir)
        {
            Target t = Pick();
            if (t == null) { Toast("No spine found"); return; }

            string current = CurrentOf(t);
            if (current == null) { Toast("No current animation"); return; }

            string anchor = current;
            string last;
            if (Reverted.Contains(t.Id) && LastPick.TryGetValue(t.Id, out last) && last != current)
                anchor = last;

            List<string> all = NamesOf(t);
            if (!IsDatingLike(all)) { Toast("Not a dating scene"); return; }

            // stage numbers that actually exist (mix or idle)
            List<int> stages = new List<int>();
            foreach (string n in all)
            {
                AnimId a = ParseId(n);
                if ((a.Type == "mix" || a.Type == "idle") && a.Stage > 0 && !stages.Contains(a.Stage))
                    stages.Add(a.Stage);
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

            string target = group[0];   // idle first, otherwise the first mix action
            FileLog("stagejump dir=" + dir + " cur=" + current + " from=" + curStage + " to=" + newStage
                    + " target=" + target + " stages=" + stages.Count);

            try
            {
                Apply(t, current, target, CurrentLoop(t),
                      "   [stage " + newStage + " " + (si + 1) + "/" + stages.Count + "  1/" + group.Count + "]", false);
            }
            catch (Exception e) { L.LogError("[Probe] stage jump failed: " + e); Toast("Stage jump failed"); }
        }

        private static void LogAll()
        {
            List<Target> all = AllTargets();
            L.LogInfo("[Probe] spine targets = " + all.Count);
            foreach (Target t in all)
            {
                L.LogInfo("[Probe]   " + PathOf(t.T) + " active=" + t.comp.gameObject.activeInHierarchy
                          + " score=" + Score(t) + " asset=" + t.AssetName + " cur=" + CurrentOf(t)
                          + " anims=[" + string.Join(", ", NamesOf(t).ToArray()) + "]");
            }
            Toast("Dumped " + all.Count + " spines");
        }
    }

    public static class ProbePatches
    {
        [HarmonyPatch(typeof(SkeletonGraphic), "Initialize")]
        [HarmonyPrefix]
        public static void InitPrefix(SkeletonGraphic __instance)
        {
            try
            {
                if (__instance == null) return;
                string skel = __instance.skeletonDataAsset != null ? __instance.skeletonDataAsset.name : "null";
                ProbePlugin.L.LogInfo("[Probe] init skel=" + skel + " anim=" + __instance.startingAnimation
                                      + " path=" + __instance.transform.name);
            }
            catch { }
        }
    }
}
