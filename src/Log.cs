using System;
using System.IO;

namespace ShadowrunCoop
{
    public static class Log
    {
        static readonly object gate = new object();
        public static string Path_;
        static readonly int Pid = System.Diagnostics.Process.GetCurrentProcess().Id;

        public static void Write(string msg)
        {
            string line = DateTime.Now.ToString("HH:mm:ss.fff") + " [coop:" + Pid + "] " + msg;
            try { UnityEngine.Debug.Log(line); } catch { }
            lock (gate)
            {
                try { if (Path_ != null) File.AppendAllText(Path_, line + Environment.NewLine); } catch { }
            }
        }
    }
}
