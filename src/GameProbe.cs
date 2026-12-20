using System;
using System.Collections;
using System.Reflection;
using System.Text;
using UnityEngine;

namespace ShadowrunCoop
{
    /// <summary>Reflection access to the game's own types, so one CoopMod.dll works against every game build.</summary>
    public static class GameProbe
    {
        public static Type FindType(string name)
        {
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (a.GetName().Name != "Assembly-CSharp") continue;
                Type t = a.GetType(name);
                if (t != null) return t;
            }
            return null;
        }

        static object Get(object o, string member)
        {
            if (o == null) return null;
            BindingFlags f = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            PropertyInfo p = o.GetType().GetProperty(member, f);
            if (p != null) return p.GetValue(o, null);
            FieldInfo fi = o.GetType().GetField(member, f);
            return fi != null ? fi.GetValue(o) : null;
        }

        public static void DumpCampaigns()
        {
            try
            {
                Type ft = FindType("FileLoader");
                if (ft == null) { Log.Write("probe: FileLoader type not found"); return; }
                UnityEngine.Object fl = UnityEngine.Object.FindObjectOfType(ft);
                if (fl == null) { Log.Write("probe: no FileLoader instance yet"); return; }
                MethodInfo gp = ft.GetMethod("GetProjects");
                foreach (bool storyOnly in new bool[] { false, true })
                {
                    IEnumerable list = (IEnumerable)gp.Invoke(fl, new object[] { storyOnly, false });
                    Log.Write("probe: GetProjects(storyOnly=" + storyOnly + ")");
                    foreach (object pi in list)
                    {
                        StringBuilder sb = new StringBuilder("   ");
                        sb.Append(Get(pi, "ProjectId")).Append(" | ").Append(Get(pi, "Name")).Append(" | ").Append(Get(pi, "Title"))
                          .Append(" | v").Append(Get(pi, "Version")).Append(" | ").Append(Get(pi, "State"))
                          .Append(" | deps=").Append(Get(pi, "DependencyState"));
                        Log.Write(sb.ToString());
                    }
                }
            }
            catch (Exception e) { Log.Write("probe failed: " + e); }
        }

        public static bool MainMenuReady()
        {
            Type t = FindType("MainMenuScene");
            return t != null && UnityEngine.Object.FindObjectOfType(t) != null;
        }

        /// <summary>Mirrors NewGameScreen.DefaultCharacter: switch project, create save, enter character-creation scene in DEFAULT mode.</summary>
        public static bool Launch(string projectId, bool newCharacter)
        {
            try
            {
                Type ft = FindType("FileLoader"), st = FindType("SaveManager"), mt = FindType("MainMenuScene"),
                     cct = FindType("CharacterCreationScreen"), ct = FindType("Constants");
                object fl = UnityEngine.Object.FindObjectOfType(ft);
                object sm = UnityEngine.Object.FindObjectOfType(st);
                object mm = UnityEngine.Object.FindObjectOfType(mt);
                if (fl == null || sm == null || mm == null) { Log.Write("launch: missing singleton fl=" + (fl != null) + " sm=" + (sm != null) + " mm=" + (mm != null)); return false; }
                // The game fills Constants in late; launching before that asks for an empty scene name and wedges the loader.
                string scene0 = (string)ct.GetField("CHARACTER_CREATION_SCENE_OVERRIDE").GetValue(null);
                if (string.IsNullOrEmpty(scene0)) { Log.Write("launch: game constants not initialised yet, will retry"); return false; }

                object ok = ft.GetMethod("SwitchToProject").Invoke(fl, new object[] { projectId, true, null });
                Log.Write("launch: SwitchToProject(" + projectId + ") -> " + ok);
                st.GetMethod("SetHardcoreMode").Invoke(sm, new object[] { false });
                Type es = cct.GetNestedType("EnterState");
                cct.GetField("enterState").SetValue(null, Enum.Parse(es, newCharacter ? "NEW" : "DEFAULT"));
                string scene = (string)ct.GetField("CHARACTER_CREATION_SCENE_OVERRIDE").GetValue(null);
                mt.GetMethod("TransitionToGame").Invoke(mm, new object[] { scene });
                Log.Write("launch: TransitionToGame(" + scene + ") called, enterState=" + (newCharacter ? "NEW" : "DEFAULT"));
                return true;
            }
            catch (Exception e) { Log.Write("launch failed: " + (e.InnerException != null ? e.InnerException.ToString() : e.ToString())); return false; }
        }

        /// <summary>Drives the character-creation screen like pressing Confirm, using the default preview character.</summary>
        static float creationSeenAt = -1f; static bool creationForced;
        static void SetEnum(object o, FieldInfo f, string name) { try { f.SetValue(o, Enum.Parse(f.FieldType, name)); } catch (Exception e) { Log.Write("confirm: cannot set " + f.Name + "=" + name + ": " + e.Message); } }

        public static bool TryConfirmCreation()
        {
            try
            {
                Type cct = FindType("CharacterCreationScreen");
                object cc = UnityEngine.Object.FindObjectOfType(cct);
                if (cc == null) return false;
                BindingFlags bf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                FieldInfo tp = cct.GetField("thisPlayer", bf);
                if (tp == null) { Log.Write("confirm: thisPlayer field missing"); return false; }
                if (tp.GetValue(cc) == null)
                {
                    // The screen only builds its preview character once gender/race/archetype are chosen. Choose a fixed one
                    // (male human, no archetype) so every machine ends up with the same character, then ask for the preview.
                    if (creationSeenAt < 0) creationSeenAt = Time.realtimeSinceStartup;
                    if (!creationForced && Time.realtimeSinceStartup - creationSeenAt > 6f)
                    {
                        creationForced = true;
                        SetEnum(cc, cct.GetField("gender", bf), "MALE");
                        SetEnum(cc, cct.GetField("race", bf), "HUMAN");
                        SetEnum(cc, cct.GetField("archetype", bf), "NONE");
                        Refl.Call(cc, "RefreshPlayerPreview", true);
                        Log.Write("confirm: creation screen idle, requested a fixed male human preview");
                    }
                    return false;                                  // preview player not built yet
                }
                MethodInfo m = cct.GetMethod("Confirm");
                ApplyStartScene();
                bool isGuest = Array.IndexOf(Environment.GetCommandLineArgs(), "-coop-join") >= 0;
                object extra = null;
                if (GiveGun != null)
                {
                    Type eqT = null; foreach (var asm in AppDomain.CurrentDomain.GetAssemblies()) { eqT = asm.GetType("isogame.Equipment"); if (eqT != null) break; }
                    object eq = Activator.CreateInstance(eqT); Refl.Set(eq, "prefab_name", GiveGun);
                    Type lt = typeof(System.Collections.Generic.List<>).MakeGenericType(eqT);
                    extra = Activator.CreateInstance(lt); lt.GetMethod("Add").Invoke(extra, new object[] { eq });
                    Log.Write("creation: extra equipment " + GiveGun);
                }
                m.Invoke(cc, new object[] { isGuest ? "Guest Runner" : "Test Runner", isGuest ? "Guest" : "Test", "Runner", extra });
                Log.Write("confirm: character creation confirmed");
                return true;
            }
            catch (Exception e) { Log.Write("confirm failed: " + (e.InnerException != null ? e.InnerException.ToString() : e.ToString())); return true; }
        }

        /// <summary>Presses the loading screen's Continue button through the screen's own click handler (launch-test mode only).</summary>
        public static string GiveGun;   // -coop-gun <item id>: extra starting weapon at character creation
        public static string StartScene;   // -coop-startscene <name>: begin the campaign in this scene instead of its first one
        static void ApplyStartScene()
        {
            if (string.IsNullOrEmpty(StartScene)) return;
            object story = Refl.Get(Refl.GetStatic(FindType("FileLoader").BaseType, "Instance"), "activeStory");
            if (story != null && Refl.Set(story, "startScene", StartScene)) Log.Write("start scene overridden: " + StartScene);
        }

        public static bool TryPressContinue()
        {
            try
            {
                Type t = FindType("TempLoadScene");
                if (t == null) return false;
                object o = UnityEngine.Object.FindObjectOfType(t);
                if (o == null || !Refl.Bool(o, "requiresContinueButton", false) || Refl.Bool(o, "continuePressed", false)) return false;
                Refl.Call(o, "OnClickMessage", "continue");
                Log.Write("pressed Continue on the loading screen");
                return true;
            }
            catch (Exception e) { Log.Write("press continue failed: " + (e.InnerException != null ? e.InnerException.ToString() : e.ToString())); return false; }
        }
    }
}
