using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;

namespace FisherLogger
{
    /// <summary>
    /// MULTI-BUILD: автоопределение серверного эндпоинта игры.
    /// Steam и VK Play используют один и тот же клиент theFisher.exe, но сервер может отличаться.
    /// Берём активные TCP-соединения процесса игры и выбираем игровой сервер (по умолчанию порт 9205).
    /// </summary>
    public static class GameEndpoint
    {
        public const string DefaultIp = "178.172.136.226";
        public const int DefaultPort = 9205;

        public sealed class Info
        {
            public string Ip = DefaultIp;
            public int Port = DefaultPort;
            public string Process = "";
            public string ExePath = "";
            public string Flavor = "";
            public bool Detected;
            public override string ToString() => Ip + ":" + Port + (Flavor.Length > 0 ? " (" + Flavor + ")" : "");
        }

        private static readonly string[] ProcessNames = { "theFisher", "theFisher-Win64-Shipping" };

        public static string FlavorOf(string? exePath)
        {
            if (string.IsNullOrEmpty(exePath)) return "";
            if (exePath.IndexOf("VK Play", StringComparison.OrdinalIgnoreCase) >= 0 ||
                exePath.IndexOf("VKPlay", StringComparison.OrdinalIgnoreCase) >= 0) return "VK Play";
            if (exePath.IndexOf("steamapps", StringComparison.OrdinalIgnoreCase) >= 0) return "Steam";
            return "локальная копия";
        }

        /// <summary>Процесс игры (любой сборки), или null.</summary>
        public static Process? FindGameProcess()
        {
            foreach (var name in ProcessNames)
            {
                try
                {
                    var list = Process.GetProcessesByName(name);
                    if (list.Length > 0) return list.OrderByDescending(p => { try { return p.StartTime; } catch { return DateTime.MinValue; } }).First();
                }
                catch { }
            }
            return null;
        }

        /// <summary>Определить сервер игры по активным соединениям процесса. null — не удалось (игра не запущена/нет соединения).</summary>
        public static Info? Detect()
        {
            try
            {
                var procs = new List<Process>();
                foreach (var name in ProcessNames)
                {
                    try { procs.AddRange(Process.GetProcessesByName(name)); } catch { }
                }
                if (procs.Count == 0) return null;
                var pids = new HashSet<int>(procs.Select(p => p.Id));
                string exePath = "";
                try { exePath = procs[0].MainModule?.FileName ?? ""; } catch { }

                var rows = TcpConnections();
                var candidates = rows
                    .Where(r => pids.Contains(r.Pid) && r.State == 5 /* MIB_TCP_STATE ESTABLISHED */ && r.RemotePort > 0 && r.RemoteIp != "0.0.0.0")
                    .Where(r => !r.RemoteIp.StartsWith("127.") && !r.RemoteIp.StartsWith("169.254."))
                    .ToList();
                if (candidates.Count == 0) return null;

                // 1) прямое попадание в известный игровой порт
                var best = candidates.Where(c => c.RemotePort == DefaultPort).GroupBy(c => c.RemoteIp + ":" + c.RemotePort)
                                     .OrderByDescending(g => g.Count()).Select(g => g.First()).FirstOrDefault();
                // 2) иначе — самый частый удалённый порт (сервер держит много соединений)
                if (best == null)
                    best = candidates.GroupBy(c => c.RemoteIp + ":" + c.RemotePort)
                                     .OrderByDescending(g => g.Count()).Select(g => g.First()).FirstOrDefault();
                if (best == null) return null;

                return new Info
                {
                    Ip = best.RemoteIp,
                    Port = best.RemotePort,
                    Process = procs[0].ProcessName,
                    ExePath = exePath,
                    Flavor = FlavorOf(exePath),
                    Detected = true
                };
            }
            catch { return null; }
        }

        // ---------------------------------------------------------------- IP Helper
        private sealed class TcpRow { public string RemoteIp = ""; public int RemotePort; public int State; public int Pid; }

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int dwOutBufLen, bool sort, int ipVersion, int tblClass, uint reserved);

        private const int AF_INET = 2;
        private const int TCP_TABLE_OWNER_PID_ALL = 5;

        private static List<TcpRow> TcpConnections()
        {
            var result = new List<TcpRow>();
            int size = 0;
            uint rc = GetExtendedTcpTable(IntPtr.Zero, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
            if (rc != 0 && size <= 0) return result;
            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                rc = GetExtendedTcpTable(buf, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
                if (rc != 0) return result;
                int count = Marshal.ReadInt32(buf);
                IntPtr rowPtr = IntPtr.Add(buf, 4);
                const int rowSize = 24;   // MIB_TCPROW_OWNER_PID
                for (int i = 0; i < count; i++)
                {
                    IntPtr p = IntPtr.Add(rowPtr, i * rowSize);
                    int state = Marshal.ReadInt32(p, 0);
                    uint remoteAddr = (uint)Marshal.ReadInt32(p, 12);
                    uint remotePortRaw = (uint)Marshal.ReadInt32(p, 16);
                    int pid = Marshal.ReadInt32(p, 20);
                    int port = (int)(((remotePortRaw & 0xFF) << 8) | ((remotePortRaw >> 8) & 0xFF));
                    // dwRemoteAddr хранится в сетевом порядке; BitConverter.GetBytes на LE даёт нужные байты
                    var ip = new IPAddress(BitConverter.GetBytes(remoteAddr)).ToString();
                    result.Add(new TcpRow { RemoteIp = ip, RemotePort = port, State = state, Pid = pid });
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
            return result;
        }
    }
}
