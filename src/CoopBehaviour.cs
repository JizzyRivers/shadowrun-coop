using System;
using UnityEngine;

namespace ShadowrunCoop
{
    public static class Bootstrap
    {
        static bool done;
        public static void Init()
        {
            if (done) return;
            done = true;
            try
            {
                Log.Path_ = System.IO.Path.Combine(Application.dataPath, "coop.log");
                GameObject go = new GameObject("ShadowrunCoop");
                UnityEngine.Object.DontDestroyOnLoad(go);
                go.AddComponent<CoopBehaviour>();
                Log.Write("bootstrap ok, pid " + System.Diagnostics.Process.GetCurrentProcess().Id);
            }
            catch (Exception e) { Log.Write("bootstrap failed: " + e); }
        }
    }

    public class CoopBehaviour : MonoBehaviour
    {
        Session s = new Session();
        bool showPanel;
        string ip = "127.0.0.1";
        string port = Session.DefaultPort.ToString();
        string pname = "Player";
        float probeAt = -1;
        string launchId; bool launchNew = true; bool confirmed; bool launched; float launchedAt; float lastShot; float nextLaunchTry; float nextContinue; int shots; string lastLevel = "";

        void Start()
        {
            Sync.Net = s;
            s.MessageReceived += Sync.OnMessage;
            // Command line, so two local instances can be driven without the UI:
            //   -coop-host [port]     -coop-join <ip> [port]     -coop-name <name>
            string[] a = Environment.GetCommandLineArgs();
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] == "-coop-name" && i + 1 < a.Length) pname = a[i + 1];
            }
            s.LocalName = pname;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] == "-coop-launch" && i + 1 < a.Length)
                {
                    launchId = a[i + 1];
                    if (launchId == "dms") launchId = "518d7674643431b03f0041ab";       // Returns: Dead Man's Switch
                    else if (launchId == "df") launchId = "53472c8f3234370824006c6a";   // Dragonfall Director's Cut
                    else if (launchId == "hk") launchId = "54469bed32343784240005f9";   // Hong Kong
                }
                if (a[i] == "-coop-defaultchar") launchNew = false;
                if (a[i] == "-coop-testmove") Sync.TestMoves = true;
                if (a[i] == "-coop-startscene" && i + 1 < a.Length) GameProbe.StartScene = a[i + 1];
                if (a[i] == "-coop-gun" && i + 1 < a.Length) GameProbe.GiveGun = a[i + 1];
                if (a[i] == "-coop-skilltest") Sync.TestSkill = true;
                if (a[i] == "-coop-convo") Sync.TestConvo = true;
                if (a[i] == "-coop-convo-stat" && i + 1 < a.Length) Sync.ConvoStat = a[++i];
                if (a[i] == "-coop-convo-choose" && i + 1 < a.Length) Sync.ConvoChoose = int.Parse(a[++i]);
                if (a[i] == "-coop-convo-pick" && i + 1 < a.Length) Sync.ConvoPick = a[++i];
                if (a[i] == "-coop-convo-guest") { Sync.TestConvo = true; Sync.TestConvoGuest = true; }
                if (a[i] == "-coop-combat") Sync.TestCombat = true;
                if (a[i] == "-coop-scene" && i + 1 < a.Length) Sync.TestScene = a[i + 1];
                if (a[i] == "-coop-shared") Sync.SharedControl = true;
            }
            for (int i = 0; i < a.Length; i++) if (a[i] == "-coop-probe") probeAt = Time.realtimeSinceStartup + 25f;
            for (int i = 0; i < a.Length; i++)
            {
                int p = Session.DefaultPort;
                if (a[i] == "-coop-host")
                {
                    if (i + 1 < a.Length) int.TryParse(a[i + 1], out p);
                    s.StartHost(p);
                }
                else if (a[i] == "-coop-join" && i + 1 < a.Length)
                {
                    if (i + 2 < a.Length) int.TryParse(a[i + 2], out p);
                    s.StartJoin(a[i + 1], p);
                }
            }
        }

        void Update()
        {
            if (Input.GetKeyDown(KeyCode.F10)) showPanel = !showPanel;
            if (Input.GetKeyDown(KeyCode.F9)) GameProbe.DumpCampaigns();
            if (probeAt > 0 && Time.realtimeSinceStartup > probeAt) { probeAt = -1; GameProbe.DumpCampaigns(); }
            s.Pump();
            s.Tick(Time.realtimeSinceStartup);
            Sync.Tick(Time.realtimeSinceStartup);
            LaunchTest();
        }

        void LaunchTest()
        {
            float now = Time.realtimeSinceStartup;
            if (launchId != null && !launched && now > 15f && now > nextLaunchTry && GameProbe.MainMenuReady())
            {
                nextLaunchTry = now + 2f;
                Log.Write("launch test: starting " + launchId);
                if (GameProbe.Launch(launchId, launchNew)) { launched = true; launchedAt = now; lastShot = now; }
            }
            if (!launched) return;
            if (now > nextContinue) { nextContinue = now + 1f; GameProbe.TryPressContinue(); }
            if (launchNew && !confirmed && now - launchedAt > 3f)
                confirmed = GameProbe.TryConfirmCreation();
            if (Application.loadedLevelName != lastLevel)
            {
                lastLevel = Application.loadedLevelName;
                Log.Write("level loaded: '" + lastLevel + "' (" + Application.loadedLevel + ") at +" + (now - launchedAt).ToString("0.0") + "s");
            }
            if (now - lastShot > 10f && shots < 12)
            {
                lastShot = now; shots++;
                string f = System.IO.Path.Combine(Application.dataPath, "coop_shot_" + shots.ToString("00") + ".png");
                Application.CaptureScreenshot(f);
                Log.Write("screenshot " + f + " level='" + lastLevel + "' +" + (now - launchedAt).ToString("0") + "s");
            }
        }

        void OnDestroy() { s.Shutdown(); }
        void OnApplicationQuit() { s.Shutdown(); }

        void OnGUI()
        {
            GUI.depth = -1000;
            string line = "Co-op: " + (s.Role == Role.None ? "off (F10)" : s.Role + " - " + s.Status + (s.Connected && s.RttMs >= 0 ? " [" + s.RttMs + " ms]" : ""));
            GUI.Label(new Rect(8, 4, 700, 22), line);
            if (!showPanel) return;

            GUILayout.BeginArea(new Rect(8, 28, 280, 220), GUI.skin.box);
            GUILayout.Label("Shadowrun Co-op");
            GUILayout.BeginHorizontal(); GUILayout.Label("Name", GUILayout.Width(50)); pname = GUILayout.TextField(pname); GUILayout.EndHorizontal();
            GUILayout.BeginHorizontal(); GUILayout.Label("IP", GUILayout.Width(50)); ip = GUILayout.TextField(ip); GUILayout.EndHorizontal();
            GUILayout.BeginHorizontal(); GUILayout.Label("Port", GUILayout.Width(50)); port = GUILayout.TextField(port); GUILayout.EndHorizontal();
            int p; if (!int.TryParse(port, out p)) p = Session.DefaultPort;
            if (s.Role == Role.None)
            {
                if (GUILayout.Button("Host")) { s.LocalName = pname; s.StartHost(p); }
                if (GUILayout.Button("Join")) { s.LocalName = pname; s.StartJoin(ip, p); }
            }
            else if (GUILayout.Button("Disconnect")) s.Shutdown();
            GUILayout.EndArea();
        }
    }
}
