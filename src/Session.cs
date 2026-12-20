using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace ShadowrunCoop
{
    public enum Role { None, Host, Client }

    /// <summary>
    /// One host, one peer, line-based TCP protocol.
    ///   client -> HELLO|proto|name
    ///   host   -> WELCOME|proto|hostName   (or REJECT|reason)
    ///   both   -> PING|ticks  /  PONG|ticks
    /// Network threads never touch Unity: they enqueue events, the behaviour drains them.
    /// </summary>
    public class Session
    {
        public const int Proto = 1;
        public const int DefaultPort = 27055;

        public Role Role = Role.None;
        public string Status = "idle";
        public string LocalName = "Player";
        public string PeerName = null;
        public bool Connected;
        public int RttMs = -1;

        public event Action<string> MessageReceived;   // raised on main thread via Pump()

        readonly Queue<string> inbox = new Queue<string>();
        TcpListener listener;
        TcpClient client;
        StreamWriter writer;
        Thread worker;
        volatile bool stop;
        readonly object sendGate = new object();

        void Enqueue(string s) { lock (inbox) inbox.Enqueue(s); }

        public void Pump()
        {
            while (true)
            {
                string s;
                lock (inbox) { if (inbox.Count == 0) break; s = inbox.Dequeue(); }
                Handle(s);
            }
        }

        // ---- public API (main thread) ----
        public void StartHost(int port)
        {
            Shutdown();
            Role = Role.Host; stop = false;
            Status = "hosting on port " + port + ", waiting for player";
            worker = new Thread(delegate () { HostLoop(port); }); worker.IsBackground = true; worker.Start();
        }

        public void StartJoin(string host, int port)
        {
            Shutdown();
            Role = Role.Client; stop = false;
            Status = "connecting to " + host + ":" + port;
            worker = new Thread(delegate () { ClientLoop(host, port); }); worker.IsBackground = true; worker.Start();
        }

        public void Shutdown()
        {
            stop = true;
            try { if (client != null) client.Close(); } catch { }
            try { if (listener != null) listener.Stop(); } catch { }
            client = null; listener = null; writer = null;
            Connected = false; PeerName = null; RttMs = -1;
            Role = Role.None; Status = "idle";
        }

        public void Send(string line)
        {
            StreamWriter w = writer;
            if (w == null) return;
            lock (sendGate) { try { w.WriteLine(line); w.Flush(); } catch (Exception e) { Enqueue("!ERR|" + e.Message); } }
        }

        // ---- network threads ----
        void HostLoop(int port)
        {
            try
            {
                listener = new TcpListener(IPAddress.Any, port);
                listener.Start();
                Log.Write("host listening on " + port);
                TcpClient c = listener.AcceptTcpClient();
                client = c;
                Log.Write("incoming connection from " + c.Client.RemoteEndPoint);
                ReadLoop(c);
            }
            catch (Exception e) { if (!stop) Enqueue("!ERR|" + e.Message); }
        }

        void ClientLoop(string host, int port)
        {
            try
            {
                TcpClient c = new TcpClient();
                c.Connect(host, port);
                client = c;
                Log.Write("connected to " + host + ":" + port);
                writer = new StreamWriter(c.GetStream(), new UTF8Encoding(false));
                Send("HELLO|" + Proto + "|" + LocalName);
                ReadLoop(c);
            }
            catch (Exception e) { if (!stop) Enqueue("!ERR|" + e.Message); }
        }

        void ReadLoop(TcpClient c)
        {
            NetworkStream ns = c.GetStream();
            if (writer == null) writer = new StreamWriter(ns, new UTF8Encoding(false));
            StreamReader r = new StreamReader(ns, new UTF8Encoding(false));
            string line;
            while (!stop && (line = r.ReadLine()) != null) Enqueue(line);
            if (!stop) Enqueue("!CLOSED|");
        }

        // ---- protocol (main thread) ----
        float lastPing;
        public void Tick(float now)
        {
            if (Connected && now - lastPing > 2f)
            {
                lastPing = now;
                Send("PING|" + DateTime.UtcNow.Ticks);
            }
        }

        void Handle(string line)
        {
            int i = line.IndexOf('|');
            string cmd = i < 0 ? line : line.Substring(0, i);
            string arg = i < 0 ? "" : line.Substring(i + 1);
            switch (cmd)
            {
                case "HELLO":
                {
                    string[] p = arg.Split('|');
                    int proto; int.TryParse(p[0], out proto);
                    if (proto != Proto) { Send("REJECT|protocol " + Proto + " expected, got " + proto); Status = "rejected peer (protocol mismatch)"; break; }
                    PeerName = p.Length > 1 ? p[1] : "?";
                    Send("WELCOME|" + Proto + "|" + LocalName);
                    Connected = true; Status = "connected: " + PeerName + " joined";
                    Log.Write(Status);
                    break;
                }
                case "WELCOME":
                {
                    string[] p = arg.Split('|');
                    PeerName = p.Length > 1 ? p[1] : "?";
                    Connected = true; Status = "connected to host " + PeerName;
                    Log.Write(Status);
                    break;
                }
                case "REJECT": Status = "host rejected us: " + arg; Log.Write(Status); break;
                case "PING": Send("PONG|" + arg); break;
                case "PONG":
                {
                    long t; if (long.TryParse(arg, out t)) RttMs = (int)((DateTime.UtcNow.Ticks - t) / TimeSpan.TicksPerMillisecond);
                    break;
                }
                case "!ERR": Connected = false; Status = "error: " + arg; Log.Write(Status); break;
                case "!CLOSED": Connected = false; Status = "peer disconnected"; Log.Write(Status); break;
                default:
                    if (MessageReceived != null) MessageReceived(line);
                    break;
            }
        }
    }
}
