using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace Launcher
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            if (args.Length >= 3 && args[0] == "--selftest")
            {   // no ui: find / install / two copies / remove against a game folder, results in a text file (used by the repo's checks)
                List<string> o = new List<string>();
                try
                {
                    string g = GameFiles.Resolve(args[1]); o.Add("resolve: " + g); o.Add("autodetect: " + GameFiles.FindGame());
                    GameFiles.Install(g, x => o.Add("  " + x)); o.Add("installed=" + GameFiles.ModInstalled(g));
                    GameFiles.AllowTwoCopies(g, x => o.Add("  " + x)); o.Add("twoCopies=" + GameFiles.TwoCopiesPatched(g));
                    if (args.Length > 3 && args[3] == "--remove") { GameFiles.Remove(g, x => o.Add("  " + x)); o.Add("after remove installed=" + GameFiles.ModInstalled(g) + " twoCopies=" + GameFiles.TwoCopiesPatched(g)); }
                }
                catch (Exception e) { o.Add("FAILED " + e); }
                File.WriteAllLines(args[2], o); return;
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }

    /// <summary>Everything that touches the game's files (find, install, remove, single instance patch). No UI in here.</summary>
    static class GameFiles
    {
        public const int DefaultPort = 27055;

        public static string Managed(string game) { return Path.Combine(game, "SRHK_Data", "Managed"); }
        public static string Exe(string game) { return Path.Combine(game, "SRHK.exe"); }
        public static bool IsGame(string dir) { return !string.IsNullOrEmpty(dir) && File.Exists(Exe(dir)) && File.Exists(Path.Combine(Managed(dir), "Assembly-CSharp.dll")); }

        /// <summary>The folder with SRHK.exe: the picked folder itself, or a folder inside it (Steam often nests one).</summary>
        public static string Resolve(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
            if (IsGame(dir)) return dir;
            try { foreach (string sub in Directory.GetDirectories(dir)) if (IsGame(sub)) return sub; } catch { }
            return null;
        }

        public static string FindGame()
        {
            List<string> libs = new List<string>();
            string steam = null;
            try { steam = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) as string; } catch { }
            if (steam == null) try { steam = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\SOFTWARE\Valve\Steam", "SteamPath", null) as string; } catch { }
            if (steam != null)
            {
                libs.Add(steam);
                try
                {
                    string vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
                    if (File.Exists(vdf)) foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\"")) libs.Add(m.Groups[1].Value.Replace("\\\\", "\\"));
                }
                catch { }
            }
            foreach (DriveInfo d in DriveInfo.GetDrives()) { libs.Add(Path.Combine(d.Name, "SteamLibrary")); libs.Add(Path.Combine(d.Name, "Games")); libs.Add(Path.Combine(d.Name, "Program Files (x86)", "Steam")); }
            foreach (string lib in libs.Distinct())
            {
                foreach (string rel in new[] { Path.Combine("steamapps", "common", "Shadowrun Hong Kong"), "Shadowrun Hong Kong" })
                {
                    string g = Resolve(Path.Combine(lib, rel));
                    if (g != null) return g;
                }
            }
            return null;
        }

        public static bool ModInstalled(string game) { return File.Exists(Path.Combine(Managed(game), "Assembly-CSharp.dll.orig")) && File.Exists(Path.Combine(Managed(game), "CoopMod.dll")); }
        public static bool TwoCopiesPatched(string game) { return File.Exists(Exe(game) + ".orig"); }

        public static void Install(string game, Action<string> log)
        {
            string tmp = Path.Combine(Path.GetTempPath(), "shadowrun-coop-" + Guid.NewGuid().ToString("N").Substring(0, 8)); Directory.CreateDirectory(tmp);
            try
            {
                string dll = Path.Combine(tmp, "CoopMod.dll");
                using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("CoopMod.dll")) using (FileStream f = File.Create(dll)) s.CopyTo(f);
                Patch.Run(Managed(game), dll, log);
            }
            finally { try { Directory.Delete(tmp, true); } catch { } }
        }

        public static void Remove(string game, Action<string> log)
        {
            string target = Path.Combine(Managed(game), "Assembly-CSharp.dll");
            if (File.Exists(target + ".orig")) { File.Copy(target + ".orig", target, true); File.Delete(target + ".orig"); log("restored the original Assembly-CSharp.dll"); }
            string coop = Path.Combine(Managed(game), "CoopMod.dll");
            if (File.Exists(coop)) { File.Delete(coop); log("removed CoopMod.dll"); }
            if (File.Exists(Exe(game) + ".orig")) { File.Copy(Exe(game) + ".orig", Exe(game), true); File.Delete(Exe(game) + ".orig"); log("restored the original SRHK.exe"); }
        }

        /// <summary>Flips the one check in SRHK.exe that makes Unity refuse a second copy ("Player is already running"). Backs up to SRHK.exe.orig first.</summary>
        public static void AllowTwoCopies(string game, Action<string> log)
        {
            string exe = Exe(game);
            byte[] data = File.ReadAllBytes(exe);
            long va = 0x5fa9a0;
            int pe = BitConverter.ToInt32(data, 0x3C);
            int nsec = BitConverter.ToUInt16(data, pe + 6), optSize = BitConverter.ToUInt16(data, pe + 20), opt = pe + 24;
            long imageBase = BitConverter.ToUInt32(data, opt + 28);
            long rva = va - imageBase; int off = -1;
            for (int i = 0; i < nsec; i++)
            {
                int sh = opt + optSize + i * 40;
                long vsize = BitConverter.ToUInt32(data, sh + 8), vaddr = BitConverter.ToUInt32(data, sh + 12), rawPtr = BitConverter.ToUInt32(data, sh + 20);
                if (rva >= vaddr && rva < vaddr + vsize) { off = (int)(rawPtr + (rva - vaddr)); break; }
            }
            byte[] expect = { 0x80, 0xB8, 0xE1, 0x00, 0x00, 0x00, 0x00, 0x74, 0x22 };   // cmp byte [eax+0xe1],0 ; je +0x22
            if (off < 0 || off + 9 > data.Length) throw new Exception("this SRHK.exe is not the version the patch was made for");
            bool match = true; for (int i = 0; i < 7; i++) if (data[off + i] != expect[i]) match = false;
            if (!match) throw new Exception("this SRHK.exe is not the version the patch was made for");
            if (data[off + 7] == 0xEB) { log("SRHK.exe already allows two copies"); return; }
            if (data[off + 7] != 0x74 || data[off + 8] != 0x22) throw new Exception("this SRHK.exe is not the version the patch was made for");
            if (!File.Exists(exe + ".orig")) File.Copy(exe, exe + ".orig");
            data[off + 7] = 0xEB;   // je -> jmp
            File.WriteAllBytes(exe, data);
            log("SRHK.exe now allows two copies on one pc");
        }

        public static List<string> LocalAddresses()
        {
            List<string> r = new List<string>();
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (UnicastIPAddressInformation u in ni.GetIPProperties().UnicastAddresses)
                        if (u.Address.AddressFamily == AddressFamily.InterNetwork) r.Add(u.Address + "  (" + ni.Name + ")");
                }
            }
            catch { }
            return r;
        }
    }

    class MainForm : Form
    {
        string game;
        readonly TextBox gamePath = new TextBox(), name = new TextBox(), ip = new TextBox(), port = new TextBox(), logBox = new TextBox();
        readonly Label gameStatus = new Label(), modStatus = new Label(), inviteLabel = new Label();
        readonly Button install = new Button(), remove = new Button(), launch = new Button(), copyInvite = new Button();
        readonly RadioButton host = new RadioButton(), join = new RadioButton();
        readonly CheckBox twoCopies = new CheckBox();
        readonly ComboBox addrs = new ComboBox();
        static readonly string SettingsFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ShadowrunCoop", "settings.txt");

        public MainForm()
        {
            AutoScaleDimensions = new SizeF(96f, 96f); AutoScaleMode = AutoScaleMode.Dpi;   // design pixels are 96 dpi, scale on high dpi screens
            Text = "Shadowrun Co-op Launcher"; ClientSize = new Size(640, 690); StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false; Font = new Font("Segoe UI", 9f);

            // ---- step 1
            GroupBox g1 = Box("Step 1  -  find Shadowrun Hong Kong", 12, 10, 616, 100);
            gamePath.SetBounds(12, 26, 490, 24); gamePath.ReadOnly = true; gamePath.TabStop = false;
            Button browse = new Button { Text = "Browse...", Left = 512, Top = 25, Width = 92, Height = 26 }; browse.Click += (s, e) => Browse();
            gameStatus.SetBounds(12, 58, 592, 34);
            g1.Controls.AddRange(new Control[] { gamePath, browse, gameStatus });

            // ---- step 2
            GroupBox g2 = Box("Step 2  -  install the co-op mod (once, both players)", 12, 118, 616, 96);
            modStatus.SetBounds(12, 24, 592, 20);
            install.SetBounds(12, 54, 200, 30); install.Text = "Install co-op mod"; install.Click += (s, e) => DoInstall();
            remove.SetBounds(222, 54, 200, 30); remove.Text = "Remove mod (restore original)"; remove.Click += (s, e) => DoRemove();
            g2.Controls.AddRange(new Control[] { modStatus, install, remove });

            // ---- step 3
            GroupBox g3 = Box("Step 3  -  host or join, then play", 12, 222, 616, 232);
            Label ln = new Label { Text = "Your name", Left = 12, Top = 30, Width = 80 }; name.SetBounds(96, 27, 180, 24);
            host.Text = "I host (friend joins me)"; host.SetBounds(12, 62, 240, 22); host.Checked = true; host.CheckedChanged += (s, e) => UpdateMode();
            join.Text = "I join a friend"; join.SetBounds(262, 62, 200, 22);
            Label lh = new Label { Text = "Friend's address", Left = 12, Top = 96, Width = 100 }; ip.SetBounds(116, 93, 200, 24);
            Label lp = new Label { Text = "Port", Left = 330, Top = 96, Width = 34 }; port.SetBounds(366, 93, 70, 24); port.Text = GameFiles.DefaultPort.ToString();
            Label la = new Label { Text = "Your addresses", Left = 12, Top = 130, Width = 100 }; addrs.SetBounds(116, 127, 320, 24); addrs.DropDownStyle = ComboBoxStyle.DropDownList;
            copyInvite.Text = "Copy invite"; copyInvite.SetBounds(446, 126, 158, 26); copyInvite.Click += (s, e) => CopyInvite();
            inviteLabel.SetBounds(12, 156, 592, 18); inviteLabel.ForeColor = Color.DimGray;
            twoCopies.Text = "I'm testing with two copies on this one PC"; twoCopies.SetBounds(12, 178, 400, 22);
            launch.Text = "Launch game"; launch.SetBounds(12, 200, 592, 26); launch.Font = new Font("Segoe UI", 10f, FontStyle.Bold); launch.Click += (s, e) => Launch();
            g3.Controls.AddRange(new Control[] { ln, name, host, join, lh, ip, lp, port, la, addrs, copyInvite, inviteLabel, twoCopies, launch });

            // ---- help + log
            Button help = new Button { Text = "How do I play over the internet?", Left = 12, Top = 462, Width = 260, Height = 30 }; help.Click += (s, e) => ShowHelp();
            Button open = new Button { Text = "Open game log folder", Left = 282, Top = 462, Width = 180, Height = 30 }; open.Click += (s, e) => OpenLogs();
            logBox.SetBounds(12, 500, 616, 178); logBox.Multiline = true; logBox.ReadOnly = true; logBox.ScrollBars = ScrollBars.Vertical; logBox.BackColor = Color.White;

            Controls.AddRange(new Control[] { g1, g2, g3, help, open, logBox });
            foreach (string a in GameFiles.LocalAddresses()) addrs.Items.Add(a);
            if (addrs.Items.Count > 0) addrs.SelectedIndex = 0;
            LoadSettings();
            if (game == null) { string f = GameFiles.FindGame(); if (f != null) { game = f; Log("found the game: " + f); } }
            if (name.Text.Length == 0) name.Text = "Runner";
            UpdateMode(); Refresh2();
            FormClosing += (s, e) => SaveSettings();
        }

        GroupBox Box(string t, int x, int y, int w, int h) { return new GroupBox { Text = t, Left = x, Top = y, Width = w, Height = h }; }

        void Log(string s) { logBox.AppendText(s + "\r\n"); }

        void Browse()
        {
            using (FolderBrowserDialog d = new FolderBrowserDialog { Description = "Pick the folder that has SRHK.exe in it (the Shadowrun Hong Kong game folder)" })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                string g = GameFiles.Resolve(d.SelectedPath);
                if (g == null) { MessageBox.Show(this, "That folder doesn't have SRHK.exe and SRHK_Data in it. Pick the Shadowrun Hong Kong game folder.", "Not the game", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
                game = g; Refresh2();
            }
        }

        void Refresh2()
        {
            bool ok = game != null && GameFiles.IsGame(game);
            gamePath.Text = ok ? game : "";
            gameStatus.Text = ok ? "Found it. Nothing is changed until you press Install." : "Not found yet. Press Browse and pick the folder with SRHK.exe in it (Steam: right click the game > Manage > Browse local files).";
            gameStatus.ForeColor = ok ? Color.DarkGreen : Color.Firebrick;
            bool inst = ok && GameFiles.ModInstalled(game);
            modStatus.Text = !ok ? "Do step 1 first." : inst ? "Installed. You can launch." : "Not installed yet. Press Install. Your original files are backed up first (.orig).";
            modStatus.ForeColor = inst ? Color.DarkGreen : Color.Black;
            install.Enabled = ok; install.Text = inst ? "Reinstall / update mod" : "Install co-op mod";
            remove.Enabled = inst || (ok && GameFiles.TwoCopiesPatched(game));
            launch.Enabled = inst;
        }

        void UpdateMode()
        {
            bool h = host.Checked;
            ip.Enabled = !h; addrs.Enabled = h; copyInvite.Enabled = h;
            inviteLabel.Text = h ? "Give your friend one of these addresses plus the port. Friends on the internet: see the help button." : "Type the address your friend gave you.";
        }

        void CopyInvite()
        {
            if (addrs.SelectedItem == null) return;
            string a = addrs.SelectedItem.ToString(); a = a.Substring(0, a.IndexOf(' '));
            Clipboard.SetText(a + ":" + port.Text); Log("copied " + a + ":" + port.Text + " (this is the address on ur own network; over the internet use ur public ip or vpn ip, see help)");
        }

        void DoInstall()
        {
            if (!ConfirmClosed()) return;
            try
            {
                Cursor = Cursors.WaitCursor; Log("installing...");
                GameFiles.Install(game, s => Log("  " + s));
                Log("done."); MessageBox.Show(this, "Installed. Your original files were kept next to the patched ones as .orig.\n\nBoth players need to do this step.", "Installed", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception e) { Log("FAILED: " + e.Message); MessageBox.Show(this, "Install failed:\n\n" + e.Message + "\n\nNothing is half done: your original files are still there as .orig. If it keeps failing, use Steam > Properties > Installed Files > Verify integrity, then try again.", "Install failed", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            finally { Cursor = Cursors.Default; Refresh2(); }
        }

        void DoRemove()
        {
            if (!ConfirmClosed()) return;
            if (MessageBox.Show(this, "Put the original game files back and remove the co-op mod?", "Remove mod", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            try { GameFiles.Remove(game, s => Log("  " + s)); Log("mod removed."); }
            catch (Exception e) { Log("FAILED: " + e.Message); }
            Refresh2();
        }

        bool ConfirmClosed()
        {
            if (Process.GetProcessesByName("SRHK").Length == 0) return true;
            MessageBox.Show(this, "Shadowrun Hong Kong is running. Close the game first, then try again.", "Game is running", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        void Launch()
        {
            int p; if (!int.TryParse(port.Text, out p) || p < 1 || p > 65535) { MessageBox.Show(this, "The port has to be a number between 1 and 65535 (default " + GameFiles.DefaultPort + ").", "Port", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            if (join.Checked && ip.Text.Trim().Length == 0) { MessageBox.Show(this, "Type the address your friend gave you first.", "Address", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            try
            {
                if (twoCopies.Checked) GameFiles.AllowTwoCopies(game, s => Log(s));
                else if (Process.GetProcessesByName("SRHK").Length > 0 && !GameFiles.TwoCopiesPatched(game)) { MessageBox.Show(this, "The game is already running. To start a second copy on this PC tick the two copies box.", "Already running", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
                string nm = name.Text.Trim().Replace("\"", ""); if (nm.Length == 0) nm = "Runner";
                string args = host.Checked ? "-coop-host " + p : "-coop-join " + ip.Text.Trim() + " " + p;
                args += " -coop-name \"" + nm + "\"";
                Log("starting: SRHK.exe " + args);
                Process.Start(new ProcessStartInfo(GameFiles.Exe(game), args) { WorkingDirectory = game });
                SaveSettings();
                Log(host.Checked ? "hosting on port " + p + ". Windows may ask about the firewall: press Allow. Pick your campaign and character as usual, your friend joins from their launcher." : "joining " + ip.Text.Trim() + ":" + p + ". Pick the same campaign as your friend.");
            }
            catch (Exception e) { Log("FAILED: " + e.Message); MessageBox.Show(this, "Could not start the game:\n\n" + e.Message, "Launch failed", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        }

        void OpenLogs()
        {
            string d = game == null ? null : Path.Combine(game, "SRHK_Data");
            if (d != null && Directory.Exists(d)) Process.Start(new ProcessStartInfo("explorer.exe", "\"" + d + "\"") { UseShellExecute = true });
            else MessageBox.Show(this, "Do step 1 first. The co-op log (coop.log) is in the game's SRHK_Data folder once you've played.", "No game folder", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        void ShowHelp()
        {
            Form f = new Form { Text = "Playing over the internet", ClientSize = new Size(600, 520), StartPosition = FormStartPosition.CenterParent, Font = Font, MinimizeBox = false, MaximizeBox = false, FormBorderStyle = FormBorderStyle.FixedDialog };
            TextBox t = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, BackColor = Color.White, Text = HelpText.Replace("\n", "\r\n") };
            f.Controls.Add(t); f.ShowDialog(this);
        }

        const string HelpText =
@"PLAYING OVER THE INTERNET

The game talks plain TCP on port 27055 (you can change it). One person hosts, the other joins. The host's PC has to be reachable. There are two ways:

EASIEST: a free VPN app (no router settings)
1. Both of you install the same virtual LAN app: Tailscale, ZeroTier or Radmin VPN all work.
2. Join the same network in that app (the host invites the friend).
3. The app shows each PC a private address (like 100.x.x.x or 26.x.x.x).
4. Host: in this launcher pick 'I host', launch. Tell your friend the host's VPN address and the port.
5. Friend: pick 'I join a friend', type that address, launch.

OR: port forwarding on the host's router
1. Host: find your PC's address on your own network (shown in the 'Your addresses' list, like 192.168.1.20).
2. In your router's settings forward TCP port 27055 to that address (look for 'Port forwarding' or 'Virtual server').
3. Find your public IP (search 'what is my ip' in a browser).
4. Friend joins using your public IP and port 27055.
5. If your internet provider shares one address between customers (CGNAT) forwarding can't work. Use the VPN way.

EITHER WAY
- Windows firewall asks the first time the host launches: press Allow (private and public).
- Only the host needs to forward / be reachable. The friend just connects out.
- There is no password or encryption. Anyone who can reach the host's port while it waits can join, so only open it while you're about to play and only share the address with friends.
- Both of you need the same game version, the mod installed (step 2) and the same campaign. The host should start first.
- Same room or same Wi-Fi? Skip all this: use the 'Your addresses' entry for the host.

IF IT DOESN'T CONNECT
- Check the address and port, and that the host launched first.
- Look at coop.log (button 'Open game log folder') on both PCs.
- A wrong game version shows up as a rejected connection in coop.log.";

        void LoadSettings()
        {
            try
            {
                if (!File.Exists(SettingsFile)) return;
                foreach (string l in File.ReadAllLines(SettingsFile))
                {
                    int i = l.IndexOf('='); if (i < 0) continue; string k = l.Substring(0, i), v = l.Substring(i + 1);
                    if (k == "game" && GameFiles.IsGame(v)) game = v;
                    else if (k == "name") name.Text = v;
                    else if (k == "ip") ip.Text = v;
                    else if (k == "port") port.Text = v;
                    else if (k == "mode" && v == "join") join.Checked = true;
                }
            }
            catch { }
        }

        void SaveSettings()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile));
                File.WriteAllLines(SettingsFile, new[] { "game=" + (game ?? ""), "name=" + name.Text, "ip=" + ip.Text, "port=" + port.Text, "mode=" + (join.Checked ? "join" : "host") });
            }
            catch { }
        }
    }
}
