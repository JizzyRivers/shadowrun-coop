using System;
using System.Text.RegularExpressions;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using UnityEngine;

namespace ShadowrunCoop
{
    /// <summary>
    /// Lockstep command sync. Human-issued commands (move / ability / end turn) are sent to the peer, which replays them
    /// through the game's own code. AI is not sent: both sides run it locally from identical state + the shared SyncRandom.
    /// The hooks below are called by IL the patcher injects into CommandRecorder.Add and AbilityManager.ActivateAbility.
    /// </summary>
    public static class Sync
    {
        public static Session Net;
        public static bool Replaying;
        public static bool TestMoves;                 // -coop-testmove: host walks player zero around to exercise the pipe

        static int globalSeed = 1;
        static int localCounter;
        public static int Applied;                    // commands applied so far (sent + received); must match between peers
        static float lastCommandAt = -100f;
        public static bool Active { get { return Net != null && Net.Connected; } }
        static string Prefix { get { return Net != null && Net.Role == Role.Host ? "H" : "G"; } }

        // A command is forwarded only if the call stack passes through user-input code. Anything else (warps, tethering,
        // AI-controlled party members, scripted moves, auto end-turn) happens deterministically on both machines already.
        static readonly string[] UserTypes = { "HUDManager", "InputManager", "AbilityGroupSelection", "SelectableInteraction", "Sync" };
        static readonly string[] UserMethods = { "InputAdvancePlayer", "InputAdvanceTeam" };
        static bool UserInitiated()
        {
            System.Diagnostics.StackTrace st = new System.Diagnostics.StackTrace(2, false);
            for (int i = 0; i < st.FrameCount; i++)
            {
                System.Reflection.MethodBase m = st.GetFrame(i).GetMethod();
                if (m == null) continue;
                Type t = m.DeclaringType;
                while (t != null && t.DeclaringType != null) t = t.DeclaringType;
                string tn = t == null ? "" : t.Name;
                if (Array.IndexOf(UserTypes, tn) >= 0 || Array.IndexOf(UserMethods, m.Name) >= 0) return true;
            }
            return false;
        }

        // ------------------------------------------------------------ ownership
        // v1 rule: human-controlled units, ordered by actorUID, alternate host / guest. -coop-shared disables the veto.
        public static bool SharedControl;
        static float lastBlockLog;

        static bool Owns(object player)
        {
            if (SharedControl) return true;
            IList l = Players(); int uid = WireUid(player);
            List<int> humans = new List<int>();
            for (int i = 0; i < l.Count; i++) if (l[i] != null && !Refl.Bool(l[i], "isNPC", true)) humans.Add(WireUid(l[i]));
            humans.Sort();
            int idx = humans.IndexOf(uid);
            if (idx < 0) return true;
            bool hostOwns = idx % 2 == 0;
            bool mine = (Net.Role == Role.Host) == hostOwns;
            if (!mine && Time.realtimeSinceStartup - lastBlockLog > 2f) { lastBlockLog = Time.realtimeSinceStartup; Log.Write("blocked: unit " + uid + " belongs to the other player"); }
            return mine;
        }

        // Veto hooks: the patcher makes WalkPath / ActivateAbility / AdvancePlayer return immediately when these say false.
        public static bool CanWalk(object motor)
        {
            try
            {
                if (!Active || Replaying) return true;
                object p = Refl.Get(motor, "thisPlayer");
                if (p == null || Refl.Bool(p, "isNPC", false) || !UserInitiated()) return true;
                return Owns(p);
            }
            catch (Exception e) { Log.Write("CanWalk failed: " + e); return true; }
        }

        // Attack dice are drawn when the shot resolves, seconds after the click. Two attacks in flight at once (host and guest clicking together) drew from the
        // shared stream in a different order on each machine. So attacks never overlap: a peer's attack waits for ours to finish, and ours is refused while theirs plays.
        const float ActWindow = 5f;
        static float lastLocalAct = -100f, lastRemoteAct = -100f, lastBusyLog;
        public static bool RemoteActing() { return Active && Time.realtimeSinceStartup - lastRemoteAct < ActWindow; }
        public static bool LocalActing() { return Active && Time.realtimeSinceStartup - lastLocalAct < ActWindow; }
        static bool IsAttackPayload(string p) { return p.StartsWith("AAT|") || p.StartsWith("AAL|"); }

        public static bool CanAct(object src)
        {
            try
            {
                if (!Active || Replaying || src == null) return true;
                if (Refl.Bool(src, "isNPC", false)) return !(!SharedControl && Net != null && Net.Role == Role.Client);   // guest: NPC abilities only arrive from the host
                if (!UserInitiated()) return true;
                if (!SharedControl && RemoteActing())
                {   // the peer's attack is still resolving here: its dice are drawn over the next seconds, so starting another one now would interleave the two rolls differently on each machine
                    if (Time.realtimeSinceStartup - lastBusyLog > 2f) { lastBusyLog = Time.realtimeSinceStartup; Log.Write("blocked: the other player's action is still resolving, try again in a moment"); }
                    return false;
                }
                return Owns(src);
            }
            catch (Exception e) { Log.Write("CanAct failed: " + e); return true; }
        }

        public static bool CanEndTurn(object turnDirector)
        {
            try
            {
                if (!Active || Replaying) return true;
                object p = Refl.Get(turnDirector, "FocusedPlayer");
                return p == null ? true : CanAct(p);
            }
            catch (Exception e) { Log.Write("CanEndTurn failed: " + e); return true; }
        }

        // ------------------------------------------------------------ hooks (called from patched game code)
        public static void OnCommand(string s)
        {
            try
            {
                if (!Active || Replaying || s == null) return;
                int i = s.IndexOf('|');
                string head = (i < 0 ? s : s.Substring(0, i)).ToUpperInvariant();
                if (head != "MOV" && head != "ENDP") return;      // AAT/AAL are sent by the richer ability hooks; ENDT is AI-side
                if (!UserInitiated()) return;
                if (swapA >= 0)
                {   // MOV|uid,x,y / ENDP|uid : first field is the unit
                    string rest = s.Substring(i + 1); int c = rest.IndexOf(',');
                    string first = c < 0 ? rest : rest.Substring(0, c);
                    int u; if (int.TryParse(first, out u)) s = s.Substring(0, i + 1) + Map(u) + (c < 0 ? "" : rest.Substring(c));
                }
                SendLocal(s);
            }
            catch (Exception e) { Log.Write("OnCommand failed: " + e); }
        }

        // ------------------------------------------------------------ multi-player dialogue
        static int rewriteLogged;

        /// <summary>Street names of every human runner in the scene, host's runner first.</summary>
        static List<string> HumanNames()
        {
            List<KeyValuePair<int, string>> rows = new List<KeyValuePair<int, string>>();
            IList l = Players();
            for (int i = 0; l != null && i < l.Count; i++)
            {
                object p = l[i]; if (p == null || Refl.Bool(p, "isNPC", true)) continue;
                string n = Refl.Get(p, "actorName") as string;
                if (string.IsNullOrEmpty(n)) { object ci = Refl.Get(p, "thisCharacterInstance"); n = ci == null ? null : Refl.Get(ci, "char_name") as string; }
                rows.Add(new KeyValuePair<int, string>(WireUid(p), string.IsNullOrEmpty(n) ? "runner" : n));
            }
            rows.Sort((a, b) => a.Key.CompareTo(b.Key));
            List<string> names = new List<string>(); foreach (var r in rows) names.Add(r.Value);
            return names;
        }

        /// <summary>Utilities.TextExpansion entry: with two or more players "he/she" becomes "they" and the name token lists everyone.</summary>
        public static string RewriteText(string text, object listener, object speaker)
        {
            try
            {
                if (!Active || SharedControl || string.IsNullOrEmpty(text) || text.IndexOf('$') < 0) return text;
                List<string> names = HumanNames(); if (names.Count < 2) return text;
                bool l = listener != null && !Refl.Bool(listener, "isNPC", true), s = speaker != null && !Refl.Bool(speaker, "isNPC", true);
                string r = MultiText.Rewrite(text, names, l, s);
                if (r != text && rewriteLogged++ < 8) Log.Write("dialogue rewrite: \"" + text + "\" -> \"" + r + "\"");
                return r;
            }
            catch (Exception e) { Log.Write("RewriteText failed: " + e.Message); return text; }
        }

        static bool inEval; static float lastEvalLog;

        public static bool EvalOverride(object cm, object link)
        {
            try { return Active && !SharedControl && !inEval && HumanNames().Count >= 2; }
            catch { return false; }
        }

        /// <summary>Evaluate a link as if runner p were the one talking: swaps the conversation's player and, for "Get Map Item (Player)" checks (looked up by spawn number), p's spawn number with whoever holds slot 0.</summary>
        public static bool EvalAs(object cm, object link, object p)
        {
            // make p the only human holding spawn slot 0 (two runners can both hold 0; the lookup then picks the first in the list), restore afterwards
            object ci = Refl.Get(p, "thisCharacterInstance"); int mine = Refl.Int(ci, "pc_spawn_number", 0);
            List<object> demoted = new List<object>(); List<int> old = new List<int>();
            IList l = Players();
            for (int i = 0; l != null && i < l.Count; i++)
            {
                object h = l[i]; if (h == null || h == p || Refl.Bool(h, "isNPC", true)) continue;
                object c = Refl.Get(h, "thisCharacterInstance"); int n = Refl.Int(c, "pc_spawn_number", -1);
                if (n == 0) { demoted.Add(c); old.Add(n); Refl.Set(c, "pc_spawn_number", mine != 0 ? mine : -1); }
            }
            if (mine != 0) Refl.Set(ci, "pc_spawn_number", 0);
            Refl.Set(cm, "thisPlayer", p);
            try { return (bool)Refl.Call(cm, "EvaluateLink", link); }
            finally { if (mine != 0) Refl.Set(ci, "pc_spawn_number", mine); for (int i = 0; i < demoted.Count; i++) Refl.Set(demoted[i], "pc_spawn_number", old[i]); }
        }

        /// <summary>A conversation option is available if ANY human runner meets its conditions (skills, items, whatever the link checks).</summary>
        public static bool EvalAny(object cm, object link)
        {
            inEval = true;
            object original = Refl.Get(cm, "thisPlayer");
            try
            {
                if (original != null && (bool)Refl.Call(cm, "EvaluateLink", link)) return true;
                IList l = Players();
                for (int i = 0; l != null && i < l.Count; i++)
                {
                    object p = l[i]; if (p == null || Refl.Bool(p, "isNPC", true)) continue;
                    if (EvalAs(cm, link, p))
                    {
                        if (Time.realtimeSinceStartup - lastEvalLog > 1f) { lastEvalLog = Time.realtimeSinceStartup; Log.Write("conversation check passed by " + Refl.Get(p, "actorName") + " (not " + (original == null ? "?" : Refl.Get(original, "actorName") + "") + ")"); }
                        return true;
                    }
                }
                return false;
            }
            finally { Refl.Set(cm, "thisPlayer", original); inEval = false; }
        }

        // ------------------------------------------------------------ interactions, conversations, popups
        // Interactions (talk, doors, pickups) go out like moves: the owner's click is sent, the peer replays Interact().
        // One side controls a conversation at a time (the host, or whoever's unit started it); only the controller's choices are sent,
        // the other side's clicks are ignored. Popups are symmetric: a button press is sent, the peer presses the same button if it has that popup.
        static Role? nextConvoCtl; static Role convoCtl = Role.Host;
        static float lastCvsBlockLog;

        static object ConvoMgr() { return Refl.GetStatic(GameProbe.FindType("ConversationManager").BaseType, "Instance"); }
        static bool CvsLive(out object cm) { cm = ConvoMgr(); return cm != null && Refl.Bool(cm, "IsOn", false); }

        static string InteractKey(object io)
        {
            object ppi = Refl.Get(io, "parentPropInstance"); object idr = ppi == null ? null : Refl.Get(ppi, "idRef");
            string id = idr == null ? null : Refl.Get(idr, "id") as string;
            if (!string.IsNullOrEmpty(id)) return id;
            object prop = Refl.Get(io, "thisProp"); object gp = prop == null ? null : Refl.Get(prop, "gridPos");
            return "@" + Refl.Int(gp, "x", 0) + "/" + Refl.Int(gp, "y", 0) + "/" + ((io as Component) != null ? ((Component)io).gameObject.name : "?");
        }

        static object FindInteractable(string key)
        {
            UnityEngine.Object[] all = UnityEngine.Object.FindObjectsOfType(GameProbe.FindType("InteractableObject"));
            foreach (UnityEngine.Object o in all) if (InteractKey(o) == key) return o;
            return null;
        }

        static object FindPopup(bool item)
        {
            Type t = GameProbe.FindType(item ? "ItemPickupPopup" : "FullscreenPopup");
            return t == null ? null : UnityEngine.Object.FindObjectOfType(t);
        }

        static bool ReplayReady(string payload)
        {
            try
            {
                string kind = payload.Substring(0, payload.IndexOf('|')).ToUpperInvariant();
                string body = payload.Substring(payload.IndexOf('|') + 1);
                switch (kind)
                {
                    case "INT": return FindInteractable(body.Split('|')[1]) != null && !ConvoBusy();
                    case "CVS":
                    {
                        object cm; if (!CvsLive(out cm)) return false;
                        if ((bool)Refl.Call(cm, "IsInputLocked")) return false;
                        if (body.StartsWith("sel,")) { IList rl = Refl.Get(cm, "responseList") as IList; return rl != null && rl.Count > 0; }
                        return true;
                    }
                    case "POP": return FindPopup(false) != null;
                    case "IPOP": return FindPopup(true) != null;
                }
            }
            catch (Exception e) { Log.Write("ReplayReady failed: " + e.Message); }
            return true;
        }

        static bool ConvoBusy() { object cm; return CvsLive(out cm) && false; }

        public static bool GuardInteract(object io, object player)
        {
            try
            {
                if (!Active || Replaying || SharedControl || player == null) return true;
                if (Refl.Bool(player, "isNPC", false) || !UserInitiated()) return true;
                if (!Owns(player)) return false;
                nextConvoCtl = Net.Role;
                SendLocal("INT|" + WireUid(player) + "|" + InteractKey(io) + "|" + (Net.Role == Role.Host ? "H" : "G"));
                return true;
            }
            catch (Exception e) { Log.Write("GuardInteract failed: " + e); return true; }
        }

        public static void OnConvoStart(object cm)
        {
            try
            {
                convoCtl = nextConvoCtl ?? Role.Host; nextConvoCtl = null;
                if (Active) Log.Write("conversation started, controlled by " + convoCtl);
            }
            catch { }
        }

        static bool CvsMine(object cm)
        {
            if (!Active || Replaying || SharedControl) return true;
            if (Net.Role == convoCtl) return !(bool)Refl.Call(cm, "IsInputLocked");   // only forward what the game will actually accept
            if (Time.realtimeSinceStartup - lastCvsBlockLog > 2f) { lastCvsBlockLog = Time.realtimeSinceStartup; Log.Write("blocked: this conversation is controlled by the " + convoCtl); }
            return false;
        }

        static bool CvsFwd(object cm, string body)
        {
            if (!Active || Replaying || SharedControl) return true;
            if (!CvsMine(cm)) return false;
            SendLocal("CVS|" + body);
            return true;
        }

        public static bool GuardCvsSelect(object cm, int n) { try { return CvsFwd(cm, "sel," + n); } catch (Exception e) { Log.Write("GuardCvsSelect failed: " + e); return true; } }
        public static bool GuardCvsContinue(object cm, bool auto)
        {
            try
            {
                if (auto) return true;
                if (!Active || Replaying || SharedControl) return true;
                // Continue(false) also fires when the game itself is not waiting for a click; only forward real clicks
                if (!Refl.Bool(cm, "waitForContinue", false) && !Refl.Bool(cm, "IsOn", false)) return true;
                return CvsFwd(cm, "cont");
            }
            catch (Exception e) { Log.Write("GuardCvsContinue failed: " + e); return true; }
        }
        public static bool GuardCvsSubmit(object cm, string text) { try { return CvsFwd(cm, "sub," + text); } catch (Exception e) { Log.Write("GuardCvsSubmit failed: " + e); return true; } }
        public static bool GuardCvsBack(object cm) { try { return CvsFwd(cm, "back"); } catch (Exception e) { Log.Write("GuardCvsBack failed: " + e); return true; } }

        static bool PopupFwd(string kind, string button)
        {
            if (!Active || Replaying || SharedControl || string.IsNullOrEmpty(button)) return true;
            SendLocal(kind + "|" + button);
            return true;
        }
        public static bool GuardPopup(object popup, string button) { try { return PopupFwd("POP", button); } catch { return true; } }
        public static bool GuardItemPopup(object popup, string button) { try { return PopupFwd("IPOP", button); } catch { return true; } }

        // ------------------------------------------------------------ host-authoritative AI
        // Only the host runs AI decisions. Its AI units' moves, attacks and end-of-turn are sent as NMOV / AAT / AAL / NEND and replayed on the guest.
        static readonly string[] AiTypes = { "AI", "Gumbo", "ShadowrunAI", "PlayerAI", "RAIN" };
        static bool AiInitiated()
        {
            System.Diagnostics.StackTrace st = new System.Diagnostics.StackTrace(false);
            for (int i = 1; i < st.FrameCount; i++)
            {
                MethodBase m = st.GetFrame(i).GetMethod(); if (m == null || m.DeclaringType == null) continue;
                Type t = m.DeclaringType; while (t.DeclaringType != null) t = t.DeclaringType;
                string n = t.Name; string ns = t.Namespace ?? "";
                if (ns.StartsWith("RAIN")) return true;
                foreach (string a in AiTypes) if (n.StartsWith(a)) return true;
            }
            return false;
        }

        static bool HostAi() { return Active && !SharedControl && Net != null && Net.Role == Role.Host && !Replaying; }

        static bool AbilityForwardable(object src)
        {
            if (Refl.Bool(src, "isNPC", false)) return HostAi();   // every NPC ability, AI-driven or a reaction/overwatch shot: the host decides
            return UserInitiated() && Owns(src);
        }

        /// <summary>Veto for the AI entry points: the guest's AI stays silent.</summary>
        public static bool AllowAI(object ai)
        {
            try
            {
                if (!Active || SharedControl || Net == null) return true;
                if (Net.Role == Role.Client) return false;
                return !RemoteActing();   // host AI waits while the guest's attack is still resolving (the AI update just retries next frame)
            }
            catch { return true; }
        }

        static readonly Dictionary<int, string> lastNpcMove = new Dictionary<int, string>();

        public static void OnWalk(object motor)
        {
            try
            {
                if (!HostAi()) return;
                object p = Refl.Get(motor, "thisPlayer");
                if (p == null || !Refl.Bool(p, "isNPC", false) || !AiInitiated()) return;
                object end = Refl.Get(motor, "EndTile"); object gp = end == null ? null : Refl.Get(end, "gridPos");
                if (gp == null) return;
                int uid = Refl.Int(p, "actorUID", -1); string xy = Refl.Int(gp, "x", 0) + "," + Refl.Int(gp, "y", 0);
                string last; if (lastNpcMove.TryGetValue(uid, out last) && last == xy) return;
                lastNpcMove[uid] = xy;
                SendLocal("NMOV|" + uid + "," + xy);
            }
            catch (Exception e) { Log.Write("OnWalk failed: " + e); }
        }

        public static void OnEndTurn(object player)
        {
            try
            {
                if (!HostAi() || !Refl.Bool(player, "isNPC", false) || !AiInitiated()) return;
                int uid = Refl.Int(player, "actorUID", -1);
                lastNpcMove.Remove(uid);
                SendLocal("NEND|" + uid);
            }
            catch (Exception e) { Log.Write("OnEndTurn failed: " + e); }
        }

        public static void OnAbilityTarget(object src, object tgt, object item, object ability, bool spendAP, float toHit)
        {
            try
            {
                if (!Active || Replaying || src == null || tgt == null || item == null) return;
                if (!AbilityForwardable(src)) return;
                SendLocal("AAT|" + WireUid(src) + "," + WireUid(tgt) + "," + ItemId(item) + "," + AbilityId(ability) + "," + (spendAP ? 1 : 0) + "," + toHit.ToString("R", CultureInfo.InvariantCulture));
            }
            catch (Exception e) { Log.Write("OnAbilityTarget failed: " + e); }
        }

        public static void OnAbilityLocation(object src, object tile, object item, object ability)
        {
            try
            {
                if (!Active || Replaying || src == null || tile == null || item == null) return;
                if (!AbilityForwardable(src)) return;
                object gp = Refl.Get(tile, "gridPos");
                SendLocal("AAL|" + WireUid(src) + "," + Refl.Int(gp, "x", 0) + "," + Refl.Int(gp, "y", 0) + "," + ItemId(item) + "," + AbilityId(ability));
            }
            catch (Exception e) { Log.Write("OnAbilityLocation failed: " + e); }
        }

        static void SendLocal(string payload)
        {
            string id = Prefix + (++localCounter);
            SyncRandom.Reseed(SeedFor(id));       // reseed BEFORE the action rolls anything; the peer does the same on receipt
            Applied++; lastCommandAt = Time.realtimeSinceStartup;
            if (IsAttackPayload(payload)) lastLocalAct = Time.realtimeSinceStartup;
            Net.Send("CMD|" + id + "|" + payload);
            Log.Write("send " + id + " " + payload);
        }

        static int SeedFor(string id)
        {
            unchecked
            {
                int h = (int)2166136261u ^ globalSeed;
                for (int i = 0; i < id.Length; i++) h = (h ^ id[i]) * 16777619;
                return h;
            }
        }

        public static void SetSeed(int seed) { globalSeed = seed; SyncRandom.Reseed(seed); }

        // ------------------------------------------------------------ receive (main thread)
        public static void OnMessage(string line)
        {
            try
            {
                if (line.StartsWith("SEED|")) { SetSeed(int.Parse(line.Substring(5))); Log.Write("seed set " + globalSeed); return; }
                if (line == "READY") { peerReady = true; return; }
                if (line.StartsWith("POSD|")) { postPeerDump = line.Substring(5); return; }
                if (line.StartsWith("OWNPOS|")) { string[] xy = line.Substring(7).Split(','); postGX = int.Parse(xy[0]); postGY = int.Parse(xy[1]); return; }
                if (line.StartsWith("SCENE|")) { LoadScene(line.Substring(6)); return; }
                if (line.StartsWith("CHAR|")) { if (peerChar == null) { string[] cp = line.Split(new char[] { '|' }, 3); string[] xy = cp[1].Split(','); peerTileX = int.Parse(xy[0]); peerTileY = int.Parse(xy[1]); peerChar = Convert.FromBase64String(cp[2]); Log.Write("got peer character (" + peerChar.Length + " bytes)"); } return; }
                if (line.StartsWith("CHK|")) { OnPeerCheck(line); return; }
                if (!line.StartsWith("CMD|")) return;
                string[] p = line.Split(new char[] { '|' }, 3);
                Applied++; lastCommandAt = Time.realtimeSinceStartup;
                pending.Add(new string[] { p[1], p[2] });          // always via the queue so order is kept
                Drain();
            }
            catch (Exception e) { Log.Write("OnMessage failed for '" + line + "': " + (e.InnerException != null ? e.InnerException.ToString() : e.ToString())); }
        }

        static readonly List<string[]> pending = new List<string[]>();
        static float pendingSince = -1f, waitSince = -1f, attackWaitSince = -1f;

        /// <summary>Replays queued commands in order; a command whose units/tiles don't exist yet (scene still loading) waits.</summary>
        static void Drain()
        {
            while (pending.Count > 0)
            {
                string[] c = pending[0];
                if (!Ready())
                {
                    if (pendingSince < 0) pendingSince = Time.realtimeSinceStartup;
                    if (Time.realtimeSinceStartup - pendingSince > 60f) { Log.Write("dropping " + pending.Count + " commands, scene never became ready"); pending.Clear(); pendingSince = -1f; }
                    return;
                }
                pendingSince = -1f;
                if (!ReplayReady(c[1]))
                {   // UI-driven commands wait until the matching conversation / popup / object exists here
                    if (waitSince < 0) waitSince = Time.realtimeSinceStartup;
                    if (Time.realtimeSinceStartup - waitSince > 15f) { Log.Write("dropping " + c[0] + " " + c[1] + ": never became possible here"); pending.RemoveAt(0); waitSince = -1f; continue; }
                    return;
                }
                if (IsAttackPayload(c[1]) && LocalActing())
                {   // our own attack is still resolving: let it finish before the peer's starts, so each one draws its dice undisturbed (both machines end up running them in a different order, which is fine)
                    if (attackWaitSince < 0) attackWaitSince = Time.realtimeSinceStartup;
                    if (Time.realtimeSinceStartup - attackWaitSince < 2 * ActWindow) return;
                }
                attackWaitSince = -1f;
                waitSince = -1f; pending.RemoveAt(0);
                if (IsAttackPayload(c[1])) lastRemoteAct = Time.realtimeSinceStartup;
                SyncRandom.Reseed(SeedFor(c[0]));
                Replaying = true;
                try { Replay(c[0], c[1]); }
                catch (Exception e) { Log.Write("replay " + c[0] + " failed: " + (e.InnerException != null ? e.InnerException.ToString() : e.ToString())); }
                finally { Replaying = false; }
            }
        }

        static void Replay(string id, string payload)
        {
            int i = payload.IndexOf('|');
            string kind = payload.Substring(0, i).ToUpperInvariant();
            string[] a = payload.Substring(i + 1).Split(',');
            switch (kind)
            {
                case "MOV":
                case "NMOV":
                {
                    object p = FindPlayer(int.Parse(a[0]));
                    object t = GetTile(int.Parse(a[1]), int.Parse(a[2]));
                    if (p == null || t == null) { Log.Write("replay " + id + " MOV: missing player/tile " + payload); return; }
                    object motor = Refl.Get(p, "motor");
                    if (kind == "NMOV")
                    {   // the host's AI chose a destination the guest can't rebuild a path for (AP, turn state): put the unit there, animated
                        Refl.Call(motor, "WarpTo", t, 2, -1, 0f);
                        Log.Write("replay " + id + " " + payload + " (warp, now at " + TileStr(Refl.Get(p, "ActiveTile")) + ")");
                        break;
                    }
                    Refl.Call(motor, "BuildPathToTile", t, null);
                    Refl.Call(motor, "WalkPath");
                    Log.Write("replay " + id + " " + payload);
                    break;
                }
                case "INT":
                {   // INT|uid|key|role
                    string[] q = payload.Substring(payload.IndexOf('|') + 1).Split('|');
                    object p = FindPlayer(int.Parse(q[0])); object io = FindInteractable(q[1]);
                    if (p == null || io == null) { Log.Write("replay " + id + " INT: missing " + payload); return; }
                    nextConvoCtl = q[2] == "H" ? Role.Host : Role.Client;
                    Refl.Call(io, "Interact", p);
                    Log.Write("replay " + id + " " + payload);
                    break;
                }
                case "CVS":
                {   // CVS|sel,n | CVS|cont | CVS|sub,text | CVS|back
                    string body = payload.Substring(payload.IndexOf('|') + 1); object cm = ConvoMgr();
                    int comma = body.IndexOf(',');
                    string op = comma < 0 ? body : body.Substring(0, comma), arg = comma < 0 ? "" : body.Substring(comma + 1);
                    if (op == "sel") Refl.Call(cm, "SelectResponse", int.Parse(arg));
                    else if (op == "cont") Refl.Call(cm, "Continue", false);
                    else if (op == "sub") Refl.Call(cm, "InputSubmit", arg);
                    else if (op == "back") Refl.Call(cm, "InputBack");
                    Log.Write("replay " + id + " " + payload);
                    break;
                }
                case "POP":
                case "IPOP":
                {
                    string btn = payload.Substring(payload.IndexOf('|') + 1);
                    object pop = FindPopup(kind == "IPOP");
                    if (pop == null) return;
                    Refl.Call(pop, "OnClickMessage", btn);
                    Log.Write("replay " + id + " " + payload);
                    break;
                }
                case "WARP":
                {
                    object p = FindPlayer(int.Parse(a[0])); object t = GetTile(int.Parse(a[1]), int.Parse(a[2]));
                    if (p == null || t == null) { Log.Write("replay " + id + " WARP: missing player/tile"); return; }
                    Refl.Call(Refl.Get(p, "motor"), "WarpTo", t, 2, -1, 0f);
                    Log.Write("replay " + id + " " + payload);
                    break;
                }
                case "ENDP":
                case "NEND":
                {
                    object p = FindPlayer(int.Parse(a[0]));
                    if (p == null) { Log.Write("replay " + id + " ENDP: missing player"); return; }
                    Refl.Call(p, "AdvancePlayerTurn");
                    Log.Write("replay " + id + " " + payload);
                    break;
                }
                case "AAT":
                {
                    object src = FindPlayer(int.Parse(a[0])), tgt = FindPlayer(int.Parse(a[1]));
                    object item = FindItem(src, a[2]);
                    if (src == null || tgt == null || item == null) { Log.Write("replay " + id + " AAT: missing src/tgt/item " + payload); return; }
                    InvokeActivate(src, tgt, item, AbilityDefById(a[3]), a[4] == "1", float.Parse(a[5], CultureInfo.InvariantCulture), true);
                    Log.Write("replay " + id + " " + payload);
                    break;
                }
                case "AAL":
                {
                    object src = FindPlayer(int.Parse(a[0]));
                    object tile = GetTile(int.Parse(a[1]), int.Parse(a[2]));
                    object item = FindItem(src, a[3]);
                    if (src == null || tile == null || item == null) { Log.Write("replay " + id + " AAL: missing src/tile/item " + payload); return; }
                    InvokeActivate(src, tile, item, AbilityDefById(a[4]), true, 0f, false);
                    Log.Write("replay " + id + " " + payload);
                    break;
                }
                default: Log.Write("replay " + id + ": unknown kind " + kind); break;
            }
        }

        static void InvokeActivate(object src, object target, object item, object ability, bool spendAP, float toHit, bool targetIsPlayer)
        {
            Type am = GameProbe.FindType("AbilityManager");
            foreach (MethodInfo m in am.GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                if (m.Name != "ActivateAbility") continue;
                ParameterInfo[] ps = m.GetParameters();
                if (!ps[1].ParameterType.IsInstanceOfType(target)) continue;
                object[] args = new object[ps.Length];
                args[0] = src; args[1] = target; args[2] = item; args[3] = ability;
                if (targetIsPlayer) { args[4] = spendAP; args[5] = toHit; args[6] = null; }
                else { args[4] = null; args[5] = false; }
                m.Invoke(null, args);
                return;
            }
            throw new MissingMethodException("AbilityManager.ActivateAbility");
        }

        // ------------------------------------------------------------ game lookups
        static object Grid() { return Refl.Get(Refl.GetStatic(GameProbe.FindType("RunManager"), "Instance"), "grid"); }
        static IList Players() { return Refl.Get(Grid(), "allPlayers") as IList; }

        // On the guest, local unit U (its own runner) is the guest unit and local 900 is the host's runner; the wire uses the host's numbering.
        static int swapA = -1;
        static int Map(int uid) { if (swapA < 0) return uid; return uid == swapA ? CompanionUid : uid == CompanionUid ? swapA : uid; }
        static int WireUid(object p) { return Map(Refl.Int(p, "actorUID", -1)); }

        public static object FindPlayer(int wireUid)
        {
            int uid = Map(wireUid);
            IList l = Players();
            if (l == null) return null;
            for (int i = 0; i < l.Count; i++) if (l[i] != null && Refl.Int(l[i], "actorUID", -2) == uid) return l[i];
            return null;
        }

        static object GetTile(int x, int y)
        {
            object g = Grid();
            MethodInfo m = g.GetType().GetMethod("getTile", new Type[] { typeof(int), typeof(int), typeof(bool) });
            return m.Invoke(g, new object[] { x, y, true });
        }

        static string ItemId(object item) { return (Refl.Get(Refl.Get(item, "def"), "id") as string) ?? ""; }
        static string AbilityId(object ability) { return ability == null ? "" : ((Refl.Get(ability, "id") as string) ?? ""); }

        static object FindItem(object player, string id)
        {
            if (player == null) return null;
            object inv = Refl.Get(player, "inventory");
            if (inv == null) return null;
            object cur = Refl.Get(player, "CurWeapon");
            if (cur != null && ItemId(cur) == id) return cur;
            foreach (FieldInfo f in inv.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
            {
                object v = f.GetValue(inv);
                if (v == null) continue;
                if (f.FieldType.Name == "Item") { if (ItemId(v) == id) return v; }
                else if (v is IEnumerable && !(v is string))
                    foreach (object o in (IEnumerable)v) if (o != null && o.GetType().Name == "Item" && ItemId(o) == id) return o;
            }
            return null;
        }

        static object AbilityDefById(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            Type am = GameProbe.FindType("AbilityManager");
            object inst = UnityEngine.Object.FindObjectOfType(am);
            if (inst == null) inst = Refl.GetStatic(am.BaseType, "Instance");
            return inst == null ? null : Refl.Call(inst, "GetAbilityDef", id);
        }

        // ------------------------------------------------------------ readiness, checksum, test driver
        static bool peerReady, selfReady, wasConnected;
        static float nextReadySend, nextChk, nextWatch, readyAt = -1f;
        static string peerChk; static int peerChkApplied = -1; static bool peerChkIdle;
        static string lastReport = "";
        static int testStage; static float testNextAt;

        static bool InScene()
        {
            Type td = GameProbe.FindType("TurnDirector");
            if (td == null) return false;
            object d = UnityEngine.Object.FindObjectOfType(td);
            object pz = d == null ? null : Refl.Get(d, "PlayerZero");
            if (pz == null || Players() == null || Players().Count == 0) return false;
            IList sp = Refl.Get(Refl.GetStatic(GameProbe.FindType("RunManager"), "Instance"), "playerSpawners") as IList;
            if (sp == null || sp.Count == 0) return false;   // the character-creation preview has a runner but no spawn points
            object t = Refl.Get(pz, "ActiveTile"); object gp = t == null ? null : Refl.Get(t, "gridPos");
            return gp != null && GetTile(Refl.Int(gp, "x", 0), Refl.Int(gp, "y", 0)) != null;   // grid is built around the player
        }
        static bool Ready() { try { return InScene() && (placed || postScene || SharedControl || Net == null || !Net.Connected); } catch { return false; } }

        // ------------------------------------------------------------ guest character
        // Both machines spawn the same second human unit (uid CompanionUid) from a copy of the first runner, once both are in the scene.
        // Deterministic on purpose: no data has to cross the wire, so both sides end up with identical units. v1: the guest's unit is
        // a clone of the host's runner named "Guest Runner"; sending the guest's own creation over is a follow-up.
        public const int CompanionUid = 900;
        static bool companionDone, charSent;
        static byte[] peerChar; static int peerTileX, peerTileY, ownTileX, ownTileY;

        static byte[] SerializeChar(object ci)
        {
            MethodInfo m = GameProbe.FindType("Utilities").GetMethod("ProtobufSerialize");
            return (byte[])m.MakeGenericMethod(ci.GetType()).Invoke(null, new object[] { ci });
        }
        static object DeserializeChar(byte[] data)
        {
            Type ct = GameProbe.FindType("CharacterInstance");
            if (ct == null) foreach (var asm in AppDomain.CurrentDomain.GetAssemblies()) { ct = asm.GetType("isogame.CharacterInstance"); if (ct != null) break; }
            MethodInfo m = GameProbe.FindType("Utilities").GetMethod("ProtobufDeserialize");
            return m.MakeGenericMethod(ct).Invoke(null, new object[] { data, null });
        }

        static void SpawnCompanion()
        {
            companionDone = true;   // set first: never retry half-way, a failed spawn is logged and the session carries on
            if (SharedControl) { placed = true; return; }
            Replaying = true;
            try
            {
                Type tdT = GameProbe.FindType("TurnDirector");
                object pz = Refl.Get(UnityEngine.Object.FindObjectOfType(tdT), "PlayerZero");
                object ci = DeserializeChar(peerChar);
                if (ci == null) { Log.Write("companion: could not read the peer's character"); placed = true; return; }
                string nm = Refl.Get(ci, "char_name") as string;
                int ownUid = Refl.Int(pz, "actorUID", -1);
                Refl.Set(ci, "actor_uid", CompanionUid);
                Refl.Set(ci, "pc_spawn_number", 1);
                object rm = Refl.GetStatic(GameProbe.FindType("RunManager"), "Instance");
                IList spawners = Refl.Get(rm, "playerSpawners") as IList;
                if (spawners == null || spawners.Count == 0) { Log.Write("companion: scene has no player spawners"); placed = true; return; }
                object pf = Refl.GetStatic(GameProbe.FindType("PlayerFactory").BaseType, "Instance");
                if (pf == null) pf = UnityEngine.Object.FindObjectOfType(GameProbe.FindType("PlayerFactory"));
                Type rmT = rm.GetType();
                int savedNext = (int)rmT.GetMethod("GetNextActorUID").Invoke(null, null);
                Refl.Call(rm, "AddToCurrentParty", ci);
                object p = Refl.Call(pf, "CreatePlayerFromCharacterAndProp", ci, spawners[0]);
                // creating unit 900 bumps the engine's uid counter; put it back so units spawned later (enemies) get the same uids on both machines
                rmT.GetMethod("ResetActorUID").Invoke(null, new object[] { rmT.GetMethod("GetFirstActorUID").Invoke(null, null), savedNext });
                if (p == null) { Log.Write("companion: spawn returned null"); placed = true; return; }
                pendingP = p; pendingPz = pz; placeAt = Time.realtimeSinceStartup + 2f;   // let the new unit settle before placing
                spawnLogAt = Time.realtimeSinceStartup;
                Log.Write("pre-warp spawn tiles: pz=" + TileStr(Refl.Get(pz, "ActiveTile")) + " p=" + TileStr(Refl.Get(p, "ActiveTile")));
                if (Net.Role == Role.Client) swapA = ownUid;   // the guest's own runner is the second unit in the shared numbering
                Log.Write("companion spawned: '" + nm + "' as local uid " + CompanionUid + (swapA >= 0 ? " (wire " + swapA + ")" : "") + ", " + Players().Count + " players now");
            }
            catch (Exception e) { placed = true; Log.Write("SpawnCompanion failed: " + (e.InnerException != null ? e.InnerException.ToString() : e.ToString())); }
            finally { Replaying = false; }
        }

        static object FindLocal(int uid) { IList l = Players(); for (int i = 0; l != null && i < l.Count; i++) if (l[i] != null && Refl.Int(l[i], "actorUID", -2) == uid) return l[i]; return null; }
        static float spawnLogAt = -1f; static int spawnLogN;
        static object pendingP, pendingPz, nTile; static float placeAt = -1f; static bool placed;
        static int placePhase;
        static void Place()
        {
            Replaying = true;
            try
            {
                // Placement: the guest's runner keeps (guest) / gets (host) the guest's own start tile G; the host's runner goes to the free tile N beside G.
                // The guest never warps its own original unit (that warp turned out to be a no-op there), only the newly spawned one.
            object p = pendingP, pz = pendingPz;
            int gx = Net.Role == Role.Host ? peerTileX : ownTileX, gy = Net.Role == Role.Host ? peerTileY : ownTileY;
            object gTile = GetTile(gx, gy);
            object hostUnit = Net.Role == Role.Host ? pz : p;
            object guestUnit = Net.Role == Role.Host ? p : pz;
            if (placePhase == 0)
            {   // phase 0: park the newly spawned unit on a far free tile S so it can't block the real targets
                object sTile = Refl.Call(Grid(), "LookForWalkableFromTile", gTile, 8, 12, null);
                WarpIfNeeded(p, sTile);
                Log.Write("placement 0: parked new unit at " + TileStr(sTile));
                placePhase = 1; placeAt = Time.realtimeSinceStartup + 2f; return;
            }
            if (placePhase == 1)
            {   // phase 1: the host's runner steps aside to a free tile N next to G
                object nearT = Refl.Call(Grid(), "LookForWalkableFromTile", gTile, 1, 6, null);
                WarpIfNeeded(hostUnit, nearT);
                Log.Write("placement 1: G=" + gx + "," + gy + " N=" + TileStr(nearT));
                placePhase = 2; placeAt = Time.realtimeSinceStartup + 2f; return;
            }
            // phase 2 (G is free now): host puts the guest's runner on G; the guest's own unit never moves
            if (Net.Role == Role.Host) WarpIfNeeded(guestUnit, gTile);
            Log.Write("placement 2 done");
            placed = true;
            }
            catch (Exception e) { Log.Write("Place failed: " + e); }
            finally { Replaying = false; }
        }

        static void WarpIfNeeded(object unit, object tile)
        {
            if (unit == null || tile == null || TileStr(Refl.Get(unit, "ActiveTile")) == TileStr(tile)) return;   // warping onto its own tile displaces it
            Refl.Call(Refl.Get(unit, "motor"), "WarpTo", tile, 0, -1, 0f);
        }
        static string TileStr(object t) { if (t == null) return "null"; object g = Refl.Get(t, "gridPos"); return Refl.Int(g, "x", -999) + "," + Refl.Int(g, "y", -999); }

        static void SendOwnChar()
        {
            try
            {
                object pz = Refl.Get(UnityEngine.Object.FindObjectOfType(GameProbe.FindType("TurnDirector")), "PlayerZero");
                byte[] b = SerializeChar(Refl.Get(pz, "thisCharacterInstance"));
                object at0 = Refl.Get(pz, "ActiveTile"); object gp0 = Refl.Get(at0, "gridPos"); ownTileX = Refl.Int(gp0, "x", 0); ownTileY = Refl.Int(gp0, "y", 0);
                Net.Send("CHAR|" + Refl.Int(gp0, "x", 0) + "," + Refl.Int(gp0, "y", 0) + "|" + Convert.ToBase64String(b));
                charSent = true; Log.Write("sent own character (" + b.Length + " bytes)");
            }
            catch (Exception e) { charSent = true; Log.Write("SendOwnChar failed: " + e); }
        }

        public static void Tick(float now)
        {
            if (Net == null) return;
            bool conn = Net.Connected;
            if (conn && !wasConnected && Net.Role == Role.Host)
            {
                int seed = Environment.TickCount & 0x7FFFFFFF;
                SetSeed(seed); Net.Send("SEED|" + seed); Log.Write("host seed " + seed);
            }
            if (!conn) { peerReady = false; peerChk = null; }
            wasConnected = conn;
            if (!conn) return;

            selfReady = InScene();
            // a scene change (the game reloads everything, both runners come back from the party save at spawn points in each machine's own slot order):
            // detect it, wait for both sides to be in the new scene again, then the host re-places both runners and the guest just replays the WARPs
            if (!selfReady && wasSelfReady && placed && !SharedControl) { placed = false; postScene = true; readyAt = -1f; peerReady = false; postStage = 0; postTries = 0; postPeerDump = null; Log.Write("scene change: waiting for both machines to load"); }
            wasSelfReady = selfReady;
            DrivePostScene(now);
            if (spawnLogAt > 0 && spawnLogN < 3 && now > spawnLogAt + 1f + spawnLogN * 1.5f)
            {
                spawnLogN++;
                Log.Write("post-warp +" + (now - spawnLogAt).ToString("0.0") + "s: local101=" + TileStr(Refl.Get(FindLocal(101), "ActiveTile")) + " local900=" + TileStr(Refl.Get(FindLocal(900), "ActiveTile")));
            }
            if (companionDone && !placed && placeAt > 0 && now > placeAt) { placeAt = now + 1000f; Place(); }
            if (selfReady && !charSent) SendOwnChar();
            if (selfReady && peerReady && peerChar != null && !companionDone) SpawnCompanion();
            Drain();
            if (selfReady && now > nextReadySend) { nextReadySend = now + 2f; Net.Send("READY"); }   // keep announcing: the peer may connect/load later
            if (selfReady && peerReady && readyAt < 0) { readyAt = now; Log.Write("both peers in scene, " + Players().Count + " players here"); }

            if (selfReady && now > nextWatch) { nextWatch = now + 0.5f; WatchWorld(now); }
            if (selfReady && placed && !postScene && now > nextChk) { nextChk = now + 2f; SendCheck(now); }
            DriveScene(now); DriveConvo(now); DriveSkill(now);
            if (TestMoves && sceneStage == 0 && readyAt > 0 && (Net.Role == Role.Host || testStage < 1)) DriveTest(now);   // guest tries once: must be blocked
        }

        static string lastDumpSeen; static float lastDumpChange;
        static void WatchWorld(float now)
        {
            string d = Dump();
            if (d != lastDumpSeen) { lastDumpSeen = d; lastDumpChange = now; }
        }

        static bool IsIdle(float now)
        {
            if (now - lastCommandAt < 4f || now - lastDumpChange < 3f || LocalActing() || RemoteActing() || pending.Count > 0) return false;
            IList l = Players();
            for (int i = 0; i < l.Count; i++)
            {
                object p = l[i]; if (p == null) continue;
                if (Refl.Bool(Refl.Get(p, "motor"), "IsMoving", false)) return false;
            }
            return true;
        }

        public static string Dump()
        {
            List<string> rows = new List<string>();
            IList l = Players();
            for (int i = 0; i < l.Count; i++)
            {
                object p = l[i]; if (p == null) continue;
                object t = Refl.Get(p, "ActiveTile"); object gp = t == null ? null : Refl.Get(t, "gridPos");
                rows.Add(WireUid(p).ToString("D4") + ":" + Refl.Int(gp, "x", -999) + "," + Refl.Int(gp, "y", -999) + ",hp" + Refl.Int(p, "HP", -1));
            }
            rows.Sort();
            return string.Join(";", rows.ToArray());
        }

        static string Hash(string s) { unchecked { uint h = 2166136261u; for (int i = 0; i < s.Length; i++) h = (h ^ s[i]) * 16777619u; return h.ToString("x8"); } }

        static void SendCheck(float now)
        {
            string d = Dump();
            bool idle = IsIdle(now);
            Net.Send("CHK|" + Applied + "|" + (idle ? 1 : 0) + "|" + (idle ? "idle" : SyncRandom.State.ToString("x8")) + "|" + d);
        }

        static void OnPeerCheck(string line)
        {
            string[] p = line.Split(new char[] { '|' }, 5);
            peerChkApplied = int.Parse(p[1]); peerChkIdle = p[2] == "1"; peerChk = p[3] + "|" + p[4];
            if (!selfReady || !placed) return;
            float now = Time.realtimeSinceStartup;
            if (!peerChkIdle || !IsIdle(now) || peerChkApplied != Applied) return;
            // every command reseeds the stream from its own id, so between commands the stream position carries no meaning (and differs when two attacks ran in a different order on each side): compare the world, not the position
            string mine = "idle|" + Dump();
            string report = mine == peerChk ? "SYNC OK applied=" + Applied + " state=" + Hash(mine) : "DESYNC applied=" + Applied + "\n    mine : " + mine + "\n    peer : " + peerChk;
            if (report != lastReport) { lastReport = report; Log.Write(report); }
        }

        // ------------------------------------------------------------ combat test (-coop-scene <file.srt> -coop-combat)
        public static bool TestCombat; public static string TestScene;
        static int combatPhase, combatNoTarget; static object watchFoe; static float watchAt; static int sceneStage; static float sceneAt; static int combatShots; static float combatNext;

        /// <summary>Host moves any unit and tells the guest to do the same (replayed as a WARP command).</summary>
        static void HostWarp(object unit, object tile)
        {
            if (unit == null || tile == null) return;
            object gp = Refl.Get(tile, "gridPos");
            SendLocal("WARP|" + WireUid(unit) + "," + Refl.Int(gp, "x", 0) + "," + Refl.Int(gp, "y", 0));
            Refl.Call(Refl.Get(unit, "motor"), "WarpTo", tile, 2, -1, 0f);
        }

        // Settings.Write/Read/ClearScenePath are redirected here (patcher 2f): two game copies on one pc share PlayerPrefs, so the next-scene path must not live there.
        static string scenePathMem; static bool scenePathInit;
        static void InitScenePath() { if (!scenePathInit) { scenePathInit = true; try { scenePathMem = PlayerPrefs.GetString("s_autoLoadFile", string.Empty); } catch { scenePathMem = string.Empty; } } }
        public static void SetScenePath(string f) { InitScenePath(); scenePathMem = f; }
        public static string GetScenePath() { InitScenePath(); return scenePathMem ?? string.Empty; }
        public static void ClearScenePath() { InitScenePath(); scenePathMem = string.Empty; }

        static object postHostUnit, postN; static int postTries; static string postPeerDump; static bool wasSelfReady, postScene; static int postStage; static float postAt; static int postGX = int.MinValue, postGY;
        /// <summary>After a scene change both runners come back at spawn points in each machine's own slot order. Same idea as the first placement: the guest's own runner
        /// stays where it is (the guest never warps its own unit, that is unreliable), the host moves its runner next to it (WARP, replayed on both) and puts its copy of the
        /// guest's runner on the guest's tile.</summary>
        static void DrivePostScene(float now)
        {
            if (!postScene || readyAt < 0) return;
            if (postStage == 0) { postStage = 1; postAt = now + 3f; return; }
            if (now < postAt) return;
            if (postStage == 1)
            {
                if (Net.Role == Role.Client)
                {
                    object own = null; IList pl = Players();
                    for (int i = 0; i < pl.Count; i++) if (pl[i] != null && !Refl.Bool(pl[i], "isNPC", true) && Owns(pl[i])) { own = pl[i]; break; }
                    object gp = own == null ? null : Refl.Get(Refl.Get(own, "ActiveTile"), "gridPos");
                    if (gp != null) Net.Send("OWNPOS|" + Refl.Int(gp, "x", 0) + "," + Refl.Int(gp, "y", 0));
                    postStage = 2; postAt = now + 6f; return;
                }
                if (postGX == int.MinValue) { postAt = now + 0.5f; return; }   // host waits for the guest's tile
                object gTile = GetTile(postGX, postGY); object hostUnit = null; IList l = Players();
                for (int i = 0; i < l.Count; i++) if (l[i] != null && !Refl.Bool(l[i], "isNPC", true) && WireUid(l[i]) == 101) hostUnit = l[i];
                Replaying = true;
                try { object n = Refl.Call(Grid(), "LookForWalkableFromTile", gTile, 1, 6, null); postHostUnit = hostUnit; postN = n; HostWarp(hostUnit, n); Log.Write("after scene change: guest runner at " + postGX + "," + postGY + ", host runner to " + TileStr(n)); }
                finally { Replaying = false; }
                postStage = 2; postAt = now + 2.5f; return;
            }
            if (postStage == 2)
            {
                if (Net.Role == Role.Host)
                {
                    object gTile = GetTile(postGX, postGY); object guestUnit = null; IList l = Players();
                    for (int i = 0; i < l.Count; i++) if (l[i] != null && !Refl.Bool(l[i], "isNPC", true) && WireUid(l[i]) == 900) guestUnit = l[i];
                    Replaying = true;
                    try { WarpIfNeeded(guestUnit, gTile); } finally { Replaying = false; }
                    postAt = now + 3f; postStage = 3; return;
                }
                postStage = 3; postAt = now; return;
            }
            if (postStage == 3)
            {   // verify: a warp that lands on a tile somebody is still leaving gets displaced by one. The guest reports where it sees everyone, the host fixes what differs
                if (Net.Role == Role.Client)
                {
                    Net.Send("POSD|" + Dump());
                    if (++postTries >= 6) postStage = 4;
                    postAt = now + 2.5f; return;
                }
                if (postPeerDump == null) { postAt = now + 0.5f; return; }
                string mine = Dump(); bool ok = true;
                Dictionary<string, string> pr = new Dictionary<string, string>();
                foreach (string row in postPeerDump.Split(';')) { int c = row.IndexOf(':'); if (c > 0) pr[row.Substring(0, c)] = row; }
                foreach (string row in mine.Split(';'))
                {
                    int c = row.IndexOf(':'); if (c < 0) continue; string key = row.Substring(0, c);
                    if (!pr.ContainsKey(key) || pr[key] != row) { ok = false; Log.Write("after scene change: " + key + " differs (host " + row + " / guest " + (pr.ContainsKey(key) ? pr[key] : "missing") + ")"); if (key == "0101" && postHostUnit != null && postN != null)
                    {   // fix whichever copy is off the intended tile N; never warp a copy that is already there (that would displace it)
                        string want = "0101:" + TileStr(postN) + ",";
                        if (!row.StartsWith(want)) { Replaying = true; try { WarpIfNeeded(postHostUnit, postN); } finally { Replaying = false; } }
                        if (!pr.ContainsKey(key) || !pr[key].StartsWith(want)) { object gp = Refl.Get(postN, "gridPos"); SendLocal("WARP|101," + Refl.Int(gp, "x", 0) + "," + Refl.Int(gp, "y", 0)); }
                    } }
                }
                postPeerDump = null;
                if (ok || ++postTries >= 6) postStage = 4;
                postAt = now + 2.5f; return;
            }
            placed = true; postScene = false; postGX = int.MinValue; Log.Write("scene change done");
        }

        static void LoadScene(string file)
        {
            object rm = Refl.GetStatic(GameProbe.FindType("RunManager"), "Instance");
            object sl = Refl.Get(rm, "sceneLoader");
            Log.Write("loading scene " + file);
            Refl.Call(sl, "forceSceneLoad", file, false);
            sceneStage = 1; sceneAt = Time.realtimeSinceStartup; readyAt = -1f; peerReady = false;
        }

        // ------------------------------------------------------------ conversation test (-coop-convo)
        public static bool TestConvo, TestConvoGuest; public static string ConvoPick, ConvoStat; public static int ConvoChoose = -1; static bool statApplied; static float convoDiag; static object probedNode; static int convoStage, convoSteps; static float convoNext;
        static void DriveConvo(float now)
        {
            if (!TestConvo || readyAt < 0 || !placed || now < Mathf.Max(convoNext, readyAt + 10f)) return;
            object cm; bool live = CvsLive(out cm);
            Role drv = TestConvoGuest ? Role.Client : Role.Host;
            if (Net.Role != drv)
            {   // the other side tries to click through once: it must be ignored because the driving side controls this conversation
                if (live && convoStage == 0 && !(bool)Refl.Call(cm, "IsInputLocked") && Refl.Bool(cm, "waitForContinue", false))
                { convoStage = 1; Log.Write("CONVO TEST[" + Net.Role + "] trying to click Continue (should be blocked)"); Refl.Call(cm, "Continue", false); }
                return;
            }
            convoNext = now + 1.5f;
            object ipop = FindPopup(true);
            if (ipop != null) { Log.Write("CONVO TEST[driver] item popup is up, pressing confirm (should reach the guest as IPOP)"); Refl.Call(ipop, "OnClickMessage", "confirm"); convoNext = now + 4f; return; }
            if (convoStage == 0 && !live && ConvoStat != null && !statApplied)
            {   // give ONLY the non-driving runner this skill (guest when the host drives, host when the guest drives) (identically on both machines; test-only, not synced): "Skill_Etq_Security:1"
                statApplied = true; string[] kv = ConvoStat.Split(':');
                IList hl2 = Players();
                for (int i = 0; i < hl2.Count; i++) if (hl2[i] != null && !Refl.Bool(hl2[i], "isNPC", true) && WireUid(hl2[i]) == (TestConvoGuest ? 101 : 900))
                {
                    Type st = GameProbe.FindType("StatsUtil"); MethodInfo ss = st.GetMethod("SetSkill", BindingFlags.Public | BindingFlags.Static);
                    ss.Invoke(null, new object[] { hl2[i], Enum.Parse(ss.GetParameters()[1].ParameterType, kv[0]), int.Parse(kv[1]) });
                    Log.Write("CONVO TEST gave " + Refl.Get(hl2[i], "actorName") + " " + kv[0] + "=" + kv[1] + " (the other runner has none)");
                }
            }
            if (convoStage == 0 && !live)
            {
                UnityEngine.Object[] all = UnityEngine.Object.FindObjectsOfType(GameProbe.FindType("InteractableObject"));
                object pick = null; string typ = "";
                foreach (UnityEngine.Object o in all) { string t = Refl.Get(o, "interactionType") + ""; if (t.Contains("Conversation") && Refl.Bool(o, "interactionEnabled", false) && (ConvoPick == null || (InteractKey(o) + "|" + ConvoId(o)).IndexOf(ConvoPick, StringComparison.OrdinalIgnoreCase) >= 0)) { pick = o; typ = t; break; } }
                if (pick == null) { Log.Write("CONVO TEST: no enabled conversation interactable here"); if (ConvoPick != null) foreach (UnityEngine.Object o in all) if ((Refl.Get(o, "interactionType") + "").Contains("Conversation")) Log.Write("  candidate " + InteractKey(o) + " convo=" + ConvoId(o) + " enabled=" + Refl.Bool(o, "interactionEnabled", false)); convoNext = now + 5f; return; }
                object pz = null; { IList hl = Players(); for (int i = 0; i < hl.Count; i++) if (hl[i] != null && !Refl.Bool(hl[i], "isNPC", true) && Owns(hl[i])) { pz = hl[i]; break; } }
                Log.Write("CONVO TEST[driver " + Net.Role + "] interacting with " + InteractKey(pick) + " (" + typ + ")");
                convoStage = 1; Refl.Call(pick, "Interact", pz); return;
            }
            if (convoStage == 1 && now > convoDiag) { convoDiag = now + 4f; Log.Write("CONVO TEST diag: live=" + live + (live ? " locked=" + Refl.Call(cm, "IsInputLocked") + " wait=" + Refl.Bool(cm, "waitForContinue", false) + " responses=" + (Refl.Get(cm, "responseList") as IList).Count : "")); }
            if (convoStage == 1 && !live && convoSteps > 0) { convoStage = 2; Log.Write("CONVO TEST: conversation finished after " + convoSteps + " inputs"); return; }
            if (!live || (bool)Refl.Call(cm, "IsInputLocked")) return;
            ProbeLinks(cm);
            IList rl = Refl.Get(cm, "responseList") as IList;
            if (rl != null && rl.Count > 0) { Log.Write("CONVO TEST[driver] choosing response " + (ConvoChoose >= 0 ? "#" + ConvoChoose : "0") + " of " + rl.Count); convoSteps++; object r0 = rl[0]; foreach (object r in rl) if (ConvoChoose >= 0 && Refl.Int(r, "index", -1) == ConvoChoose) r0 = r; Refl.Call(cm, "SelectResponse", Refl.Int(r0, "index", 0)); }
            else if (Refl.Bool(cm, "waitForContinue", false)) { Log.Write("CONVO TEST[driver] continue"); convoSteps++; Refl.Call(cm, "Continue", false); }
        }

        /// <summary>Test aid: for every link of the current node that has conditions, log who passes it alone and what EvalAny says.</summary>
        // ------------------------------------------------------------ any-player skill check test (-coop-skilltest)
        public static bool TestSkill; static bool skillDone;
        static void DriveSkill(float now)
        {
            if (!TestSkill || skillDone || readyAt < 0 || !placed || now < readyAt + 10f) return;
            skillDone = true;
            try
            {
                Type cmT = GameProbe.FindType("ConversationManager");
                object cm = ConvoMgr(); if (cm == null) cm = UnityEngine.Object.FindObjectOfType(cmT);
                if (cm == null) { Log.Write("SKILLTEST no ConversationManager"); return; }
                List<object> hum = new List<object>(); IList pl = Players();
                for (int i = 0; i < pl.Count; i++) if (pl[i] != null && !Refl.Bool(pl[i], "isNPC", true)) hum.Add(pl[i]);
                hum.Sort((x, y) => WireUid(x).CompareTo(WireUid(y)));
                if (hum.Count < 2) { Log.Write("SKILLTEST needs 2 humans, have " + hum.Count); return; }
                Type statsT = GameProbe.FindType("StatsUtil"), skillT = GameProbe.FindType("isogame.Skill") ?? GameProbe.FindType("Skill"), actorT = GameProbe.FindType("Actor");
                MethodInfo setS = statsT.GetMethod("SetSkill", BindingFlags.Public | BindingFlags.Static);
                skillT = setS.GetParameters()[1].ParameterType;
                MethodInfo setA = statsT.GetMethod("SetAttribute", BindingFlags.Public | BindingFlags.Static); Type attrT = setA.GetParameters()[1].ParameterType;
                MethodInfo getA = null; foreach (MethodInfo m2 in statsT.GetMethods(BindingFlags.Public | BindingFlags.Static)) if (m2.Name == "GetAttribute" && m2.GetParameters().Length == 4 && m2.GetParameters()[0].ParameterType == actorT) { getA = m2; break; }
                MethodInfo getS = null; foreach (MethodInfo m in statsT.GetMethods(BindingFlags.Public | BindingFlags.Static)) if (m.Name == "GetSkill" && m.GetParameters().Length >= 2 && m.GetParameters()[0].ParameterType == actorT) { getS = m; break; }
                MethodInfo load = null; for (Type t = cmT; t != null && load == null; t = t.BaseType) load = t.GetMethod("LoadConversationFromDef", BindingFlags.Public | BindingFlags.Static);
                Log.Write("SKILLTEST setS=" + (setS != null) + " getS=" + (getS != null) + " load=" + (load != null));
                string[] ids = { "51aa6b53623331c40100159e", "51cb142a6233317810005f36", "51d1a24b6233318c12006406", "51d1d5d26233311811007a5d", "6079ba346233317c16000064", "ff03fac93064668409005f20", "51a7b5663561644c0e006fd9", "519ce41d623331c81f003dac", "51ad8467633635580a00179e", "51b153a96336355417001692", "51bcdf80356164580b00167e", "51d21a8f623331a019004926", "51d34f96623331dc10005876", "860024c7303031e4160044bd", "aa3ffe88623331441b0031ac", "51a5703a396163240d007b09", "51a7ecc53561649c15006f37" };
                object origPlayer = Refl.Get(cm, "thisPlayer");
                foreach (object h in hum) Log.Write("SKILLTEST spawn numbers: " + Refl.Get(h, "actorName") + " wire " + WireUid(h) + " local " + Refl.Int(h, "actorUID", -1) + " pc_spawn_number=" + Refl.Int(Refl.Get(h, "thisCharacterInstance"), "pc_spawn_number", -9));
                string A = Refl.Get(hum[0], "actorName") + "", B = Refl.Get(hum[1], "actorName") + "";
                int fails = 0, rows = 0;
                foreach (string id in ids)
                {
                    object conv = load.Invoke(null, new object[] { id });
                    if (conv == null) { Log.Write("SKILLTEST convo " + id + " not found"); continue; }
                    foreach (object node in (IList)Refl.Get(conv, "nodes"))
                        foreach (object link in (IList)Refl.Get(node, "branches"))
                        try {
                            string txt = Refl.Get(link, "responseText") + "";
                            Match m = Regex.Match(txt, @"\{\{CC\}\}\s*(?:Etiquette:\s*(\w+)|(\w+):\s*\d+)\s*\{\{/CC\}\}");
                            if (!m.Success) continue;
                            string nm = m.Groups[1].Success ? "Skill_Etq_" + m.Groups[1].Value : "Skill_" + m.Groups[2].Value;
                            object sk; bool isAttr = false;
                            try { sk = Enum.Parse(skillT, nm); } catch { try { nm = "Attribute_" + m.Groups[2].Value; sk = Enum.Parse(attrT, nm); isAttr = true; } catch (Exception pe) { Log.Write("SKILLTEST skip " + nm + ": " + pe.Message); continue; } }
                            MethodInfo setX = isAttr ? setA : setS;
                            int[] bef = new int[2]; for (int k = 0; k < 2; k++) bef[k] = (int)(isAttr ? getA : getS).Invoke(null, new object[] { hum[k], sk, true, false });
                            int need = -1;   // find the gate by raising one runner's skill until the check passes alone
                            setX.Invoke(null, new object[] { hum[1], sk, 0 });
                            Refl.Set(cm, "thisPlayer", hum[0]);
                            for (int lv = 0; lv <= 10 && need < 0; lv++)
                            {
                                setX.Invoke(null, new object[] { hum[0], sk, lv });
                                inEval = true; try { if (EvalAs(cm, link, hum[0])) need = lv; } finally { inEval = false; }
                            }
                            if (need < 0) { Log.Write("SKILLTEST " + id.Substring(0, 6) + " " + nm + ": gate not reachable by level alone, skipped"); for (int k = 0; k < 2; k++) setX.Invoke(null, new object[] { hum[k], sk, bef[k] }); continue; }
                            int[][] cases = { new[] { 0, 0 }, new[] { need, 0 }, new[] { 0, need } };
                            string res = "";
                            foreach (int[] c in cases)
                            {
                                for (int k = 0; k < 2; k++) setX.Invoke(null, new object[] { hum[k], sk, c[k] });
                                string r = "[" + c[0] + "," + c[1] + "]";
                                for (int st = 0; st < 2; st++)
                                {
                                    Refl.Set(cm, "thisPlayer", hum[st]);
                                    inEval = true; bool alone; try { alone = EvalAs(cm, link, hum[st]); } finally { inEval = false; }
                                    bool any = EvalAny(cm, link);
                                    bool expect = c[0] >= need || c[1] >= need;
                                    rows++; if (any != expect) fails++;
                                    r += " " + (st == 0 ? A : B) + ":alone=" + alone + "/any=" + any;
                                }
                                res += r + " | ";
                            }
                            for (int k = 0; k < 2; k++) setX.Invoke(null, new object[] { hum[k], sk, bef[k] });
                            Log.Write("SKILLTEST " + id.Substring(0, 6) + " " + nm + ">=" + need + " (" + A + "," + B + ") " + res);
                        }
                        catch (Exception le) { Log.Write("SKILLTEST link failed in " + id.Substring(0, 6) + ": " + (le.InnerException ?? le).Message + " @ " + ((le.InnerException ?? le).StackTrace + "").Replace("\n", " ").Substring(0, 200)); }
                }
                Refl.Set(cm, "thisPlayer", origPlayer);
                Log.Write("SKILLTEST done: " + rows + " evaluations, " + fails + " wrong (any must equal 'some runner has the skill')");
            }
            catch (Exception e) { Log.Write("SKILLTEST failed: " + e); }
        }

        static string ConvoId(object io) { try { return Refl.Get(Refl.Get(io, "interactionData"), "conversationPoint") is object cp ? Refl.Get(cp, "conversationID") + "" : ""; } catch { return ""; } }

        static void ProbeLinks(object cm)
        {
            try
            {
                object node = Refl.Get(cm, "currentNode"); if (node == null || node == probedNode) return; probedNode = node;
                IList br = Refl.Get(node, "branches") as IList; if (br == null) return;
                object orig = Refl.Get(cm, "thisPlayer");
                for (int i = 0; i < br.Count; i++)
                {
                    object link = br[i]; string txt = (Refl.Get(link, "responseText") + "").Replace("\n", " "); if (txt.Length > 60) txt = txt.Substring(0, 60);
                    string per = "";
                    inEval = true;
                    try
                    {
                        IList l = Players();
                        for (int k = 0; k < l.Count; k++)
                        {
                            object p = l[k]; if (p == null || Refl.Bool(p, "isNPC", true)) continue;
                            per += Refl.Get(p, "actorName") + "=" + EvalAs(cm, link, p) + " ";
                        }
                    }
                    finally { Refl.Set(cm, "thisPlayer", orig); inEval = false; }
                    bool any = EvalOverride(cm, link) ? EvalAny(cm, link) : (bool)Refl.Call(cm, "EvaluateLink", link);
                    if (txt.Length > 0) Log.Write("SKILLPROBE link " + i + " [" + txt + "] alone: " + per + "=> any=" + any + " (starter " + Refl.Get(orig, "actorName") + ")");
                }
            }
            catch (Exception e) { Log.Write("ProbeLinks failed: " + e.Message); }
        }

        static void DriveScene(float now)
        {
            if (watchFoe != null && now > watchAt) { Log.Write("  foe " + Refl.Int(watchFoe, "actorUID", -1) + " hp now " + Refl.Int(watchFoe, "HP", -1)); watchFoe = null; }
            if (TestScene != null && sceneStage == 0 && Net.Role == Role.Host && readyAt > 0 && companionDone && now > readyAt + 8f)
            { Net.Send("SCENE|" + TestScene); LoadScene(TestScene); return; }
            if (GameProbe.StartScene != null && TestScene == null && sceneStage == 0 && readyAt > 0 && companionDone) { sceneStage = 2; combatNext = now + 8f; Log.Write("combat scene ready: " + Players().Count + " units"); }
            if (sceneStage == 1 && now > sceneAt + 25f && selfReady && peerReady) { sceneStage = 2; combatNext = now + 5f; Log.Write("combat scene ready: " + Players().Count + " units"); }
            if (sceneStage != 2 || !TestCombat || combatShots >= 10 || now < combatNext) return;
            if (!IsIdle(now)) return;
            if (combatPhase < 3)
            {
                IList hl = Players(); List<object> hum = new List<object>(), foe0 = new List<object>();
                for (int i = 0; i < hl.Count; i++)
                {
                    object u = hl[i]; if (u == null) continue;
                    if (!Refl.Bool(u, "isNPC", true)) hum.Add(u);
                    else { object tm = Refl.Get(u, "thisTeam"); if (tm != null && Refl.Bool(tm, "IsAITeam", false) && Refl.Int(u, "HP", 0) > 0) foe0.Add(u); }
                }
                foe0.Sort((x, y) => Refl.Int(x, "actorUID", 0).CompareTo(Refl.Int(y, "actorUID", 0)));
                hum.Sort((x, y) => WireUid(x).CompareTo(WireUid(y)));
                Replaying = true;
                try
                {
                    if (combatPhase == 0)
                    {   // test gear: every human gets the same pistol on both machines (not synced; identical by construction)
                        foreach (object hp in hum) Log.Write("unit " + WireUid(hp) + " CurWeapon=" + ItemId(Refl.Get(hp, "CurWeapon")));
                    }
                    else if (combatPhase == 1)
                    {
                        foreach (object hp in hum)
                        {
                            object inv = Refl.Get(hp, "inventory"); object gun = FindItem(hp, "pi 1 fichetti security 500");
                            Log.Write("unit " + WireUid(hp) + " gun=" + (gun != null) + (gun != null ? " equip=" + Refl.Call(inv, "equipWeapon", gun) : "") + " CurWeapon=" + ItemId(Refl.Get(hp, "CurWeapon")));
                        }
                        if (foe0.Count > 0 && hum.Count > 0 && Net.Role == Role.Host) { HostWarp(hum[0], Refl.Call(Grid(), "LookForWalkableFromTile", Refl.Get(foe0[0], "ActiveTile"), 4, 8, null)); Log.Write("warped " + WireUid(hum[0]) + " toward foe " + Refl.Int(foe0[0], "actorUID", -1)); }
                    }
                    else if (combatPhase == 2)
                    {
                        if (foe0.Count > 0 && hum.Count > 1 && Net.Role == Role.Host) { HostWarp(hum[1], Refl.Call(Grid(), "LookForWalkableFromTile", Refl.Get(foe0[0], "ActiveTile"), 5, 9, null)); Log.Write("warped " + WireUid(hum[1]) + " toward foe " + Refl.Int(foe0[0], "actorUID", -1)); }
                    }
                }
                finally { Replaying = false; }
                combatPhase++; combatNext = now + (combatPhase == 1 ? 6f : 3f); return;
            }
            IList l = Players(); List<object> foes = new List<object>(); object mine = null;
            for (int i = 0; i < l.Count; i++)
            {
                object p = l[i]; if (p == null) continue;
                if (!Refl.Bool(p, "isNPC", true)) { if (mine == null && Owns(p)) mine = p; continue; }
                object team = Refl.Get(p, "thisTeam");
                if (team != null && Refl.Bool(team, "IsAITeam", false) && Refl.Int(p, "HP", 0) > 0) foes.Add(p);
            }
            foes.Sort((x, y) => Refl.Int(x, "actorUID", 0).CompareTo(Refl.Int(y, "actorUID", 0)));
            {   // shoot only in the players' phase, with the unit the game has focused (that is how the HUD does it)
                object td = UnityEngine.Object.FindObjectOfType(GameProbe.FindType("TurnDirector"));
                object focused = Refl.Get(td, "FocusedPlayer");
                bool playersPhase = focused != null && (bool)Refl.Call(td, "CanUserAdvanceTeam");
                if (!playersPhase || Refl.Bool(focused, "isNPC", true) || !Owns(focused)) { combatNext = now + 0.5f; return; }
                mine = focused;
                if (RemoteActing()) { combatNext = now + 0.5f; return; }   // the peer's shot is still resolving, a click now would be refused
            }
            if (mine == null || foes.Count == 0) { Log.Write("COMBAT TEST: no attacker/target (mine=" + (mine != null) + " foes=" + foes.Count + ")"); combatShots = 99; return; }
            object foe = foes[0];

            object weapon = Refl.Get(mine, "CurWeapon");
            if (weapon == null) { Log.Write("COMBAT TEST: no weapon"); combatShots = 99; return; }
            {   // the HUD only lets you attack when actorToHit >= 0 (range / line of sight / visibility); log it for every enemy and prefer one that qualifies
                object wdef = Refl.Get(weapon, "def"); object ab = Refl.Get(weapon, "activeAbility");
                MethodInfo th = GameProbe.FindType("GameEffect").GetMethod("actorToHit", BindingFlags.Public | BindingFlags.Static);
                object pick = null; string rep = "";
                foreach (object f in foes)
                {
                    float v = (float)th.Invoke(null, new object[] { mine, mine, f, ab, wdef });
                    rep += Refl.Int(f, "actorUID", -1) + "=" + v.ToString("0.00", CultureInfo.InvariantCulture) + " ";
                    if (pick == null && v >= 0f) pick = f;
                }
                Log.Write("  toHit per foe: " + rep);
                if (pick == null) { combatNext = now + 3f; if (combatShots < 98) combatNoTarget++; if (combatNoTarget > 4) { Log.Write("COMBAT TEST: no foe is attackable from here"); combatShots = 99; } return; }
                foe = pick;
            }
            Log.Write("COMBAT TEST[" + Net.Role + "] shot " + combatShots + ": unit " + WireUid(mine) + " -> foe " + Refl.Int(foe, "actorUID", -1) + " hp " + Refl.Int(foe, "HP", -1) + " with " + ItemId(weapon));
            object act = Refl.Get(weapon, "activeAbility");
            Log.Write("  shot detail: activeAbility=" + (act == null ? "null" : AbilityId(act)) + " AP=" + Refl.Int(mine, "AP", -1) + " from " + TileStr(Refl.Get(mine, "ActiveTile")) + " to " + TileStr(Refl.Get(foe, "ActiveTile")) + " foeAlive=" + (Refl.Int(foe, "HP", 0) > 0));
            watchFoe = foe; watchAt = now + 4f;
            combatShots++; combatNext = now + 8f;
            InvokeActivate(mine, foe, weapon, null, true, 0f, true);
        }

        static void DriveTest(float now)
        {
            if (now < readyAt + 6f || now < testNextAt || testStage >= 4) return;
            object p = Refl.Get(UnityEngine.Object.FindObjectOfType(GameProbe.FindType("TurnDirector")), "PlayerZero");
            object motor = p == null ? null : Refl.Get(p, "motor");
            if (motor == null || Refl.Bool(motor, "IsMoving", false) || !IsIdle(now)) return;     // wait for the previous walk + settle
            object cur = Refl.Get(p, "ActiveTile"); object gp = cur == null ? null : Refl.Get(cur, "gridPos");
            if (gp == null) return;
            int gx = Refl.Int(gp, "x", 0), gy = Refl.Int(gp, "y", 0);
            for (int r = 3 + testStage; r < 9 + testStage; r++)
                for (int dx = -r; dx <= r; dx++)
                    for (int dy = -r; dy <= r; dy++)
                    {
                        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r) continue;
                        object t = GetTile(gx + dx, gy + dy);
                        if (t == null || !Refl.Bool(t, "IsWalkable", false) || Refl.Get(t, "playerAtTile") != null) continue;
                        Refl.Call(motor, "BuildPathToTile", t, null);
                        if (!Refl.Bool(motor, "HasPath", false)) continue;
                        Log.Write("TEST[" + Net.Role + "] move " + testStage + ": player " + Refl.Int(p, "actorUID", -1) + " (" + gx + "," + gy + ") -> (" + (gx + dx) + "," + (gy + dy) + ")");
                        Refl.Call(motor, "WalkPath");                       // fires CommandRecorder.Add -> our hook -> peer
                        testStage++; testNextAt = now + 3f;
                        return;
                    }
            Log.Write("TEST move " + testStage + ": no reachable tile found");
            testStage++;
        }
    }
}
