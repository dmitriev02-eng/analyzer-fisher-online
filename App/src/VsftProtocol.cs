using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace FisherLogger
{
    /// <summary>
    /// NEW-PROTOCOL: разбор кадров обновлённого клиента игры (13.12.2026).
    /// Формат кадра (подтверждён на 900+ кадрах):
    ///   0..3   "VSFT"
    ///   4..5   u16 LE версия = 1
    ///   6      kind: 1 = клиент→сервер, 2 = сервер→клиент (ответ), 3 = сервер→клиент (событие)
    ///   7..8   u16 LE команда (нумерация та же, что в старом FB/Photon-протоколе: 1110 заброс, 1120 проверка, 1006 позиция, 255 время, 180/181 инвентарь)
    ///   9..10  00 00
    ///   11     seq (клиент: счётчик кадров; сервер: 01)
    ///   12..15 u32 BE длина body
    ///   16..17 u16 BE длина bulk (сырой блоб после body, напр. XML каталога предметов)
    ///   18..22 служебное
    ///   23..   body[bodyLen], затем bulk[bulkLen]
    /// Старый протокол (кадры "FB") не затрагивается — он разбирается прежним кодом.
    /// </summary>
    public static class VsftProtocol
    {
        public const int HeaderSize = 23;
        public const int MaxBody = 1 << 20;
        private static readonly byte[] Magic = { (byte)'V', (byte)'S', (byte)'F', (byte)'T' };

        /// <summary>Команды, которые нужно разбирать (нумерация совпадает со старым протоколом).</summary>
        public static class Cmd
        {
            public const int PlayerPosition = 1006;   // c2s: pid u32@0, byte@8, f64 x@9, y@17, z@25
            public const int Cast = 1110;             // c2s: rod i32@0, f64 x@4, y@12, z@20, i64 bait_uid@28
            public const int Groundbait = 1112;       // c2s: i64 uid@0, i64 feeder@8, f64 xyz@16/24/32
            public const int RodCheck = 1120;         // c2s 112B и s2c (wait flag=0 / bite flag=1)
            public const int EmptyBite = 1122;
            public const int CatchSummary = 1130;
            public const int BaitReload = 200;
            public const int HookChange = 1125;
            public const int TakeFish = 1135;
            public const int GameTime = 255;          // s2c: u32@0, u16 year@4, month@6, day@8, hour@10, min@12, sec@14
            public const int Weather = 1001;
            public const int InventoryPage = 180;     // s2c: body + bulk XML (<wpn_add>, <priceCr> ...)
            public const int InventoryIssue = 181;
            public const int InventoryRemove = 190;
            public const int PublicCatch = 6;         // kind3: u64 playerId + u16-len UTF-8 имя ...
        }

        public sealed class Frame
        {
            public int Kind;          // 1 клиент, 2/3 сервер
            public int Command;       // u16 LE @7
            public int Seq;           // u8 @11
            public byte[] Body = Array.Empty<byte>();
            public byte[] Bulk = Array.Empty<byte>();
            public bool FromServer;
            public DateTime At;
            public bool IsClient => !FromServer;

            /// <summary>Логический payload = body + bulk (в старом протоколе это был blob Photon-параметра).</summary>
            public byte[] Payload
            {
                get
                {
                    if (Bulk.Length == 0) return Body;
                    var all = new byte[Body.Length + Bulk.Length];
                    Buffer.BlockCopy(Body, 0, all, 0, Body.Length);
                    Buffer.BlockCopy(Bulk, 0, all, Body.Length, Bulk.Length);
                    return all;
                }
            }

            /// <summary>Время игры из кадра cmd 255 (если это он и данные валидны).</summary>
            public bool TryGameTime(out DateTime gameTime)
            {
                gameTime = default;
                if (Command != Cmd.GameTime || Body.Length < 16) return false;
                int year = Body[4] | (Body[5] << 8);
                int month = Body[6] | (Body[7] << 8);
                int day = Body[8] | (Body[9] << 8);
                int hour = Body[10] | (Body[11] << 8);
                int minute = Body[12] | (Body[13] << 8);
                int sec = Body[14] | (Body[15] << 8);
                if (year < 2000 || year > 2100 || month < 1 || month > 12 || day < 1 || day > 31 ||
                    hour > 23 || minute > 59 || sec > 60) return false;
                try
                {
                    gameTime = new DateTime(year, month, day, hour, minute, Math.Min(sec, 59), DateTimeKind.Unspecified);
                    return true;
                }
                catch { return false; }
            }

            public bool TryPosition(out double x, out double y, out double z)
            {
                x = y = z = 0;
                if (Command != Cmd.PlayerPosition || Body.Length < 33) return false;
                x = BitConverter.ToDouble(Body, 9);
                y = BitConverter.ToDouble(Body, 17);
                z = BitConverter.ToDouble(Body, 25);
                return Plausible(x) && Plausible(y) && Plausible(z);
            }

            public bool TryCast(out int rod, out double x, out double y, out double z, out long baitUid)
            {
                rod = 0; x = y = z = 0; baitUid = 0;
                if (Command != Cmd.Cast || Body.Length < 36) return false;
                rod = BitConverter.ToInt32(Body, 0);
                x = BitConverter.ToDouble(Body, 4);
                y = BitConverter.ToDouble(Body, 12);
                z = BitConverter.ToDouble(Body, 20);
                baitUid = BitConverter.ToInt64(Body, 28);
                return Plausible(x) && Plausible(y) && Plausible(z) && rod >= 0 && rod < 16;
            }

            private static bool Plausible(double v) => !double.IsNaN(v) && !double.IsInfinity(v) && Math.Abs(v) < 100000;

            public override string ToString() => (FromServer ? "S" : "C") + " kind=" + Kind + " cmd=" + Command + " body=" + Body.Length + " bulk=" + Bulk.Length;
        }

        public static bool Looks(byte[] payload) => payload != null && payload.Length >= 4 &&
                                                    payload[0] == Magic[0] && payload[1] == Magic[1] && payload[2] == Magic[2] && payload[3] == Magic[3];

        /// <summary>Накопитель потока: TCP-сегменты режутся произвольно, кадры собираются по длине.</summary>
        public sealed class Stream
        {
            private readonly List<byte> _buf = new List<byte>(8192);

            public List<Frame> Feed(byte[] payload, bool fromServer, DateTime at)
            {
                var res = new List<Frame>();
                if (payload != null && payload.Length > 0) _buf.AddRange(payload);
                if (_buf.Count > 800000) _buf.RemoveRange(0, _buf.Count - 800000);
                int pos = 0;
                while (_buf.Count - pos >= HeaderSize)
                {
                    if (_buf[pos] != Magic[0] || _buf[pos + 1] != Magic[1] || _buf[pos + 2] != Magic[2] || _buf[pos + 3] != Magic[3])
                    {
                        pos++;
                        continue;
                    }
                    // Универсальная раскладка для обоих направлений (проверено на 129 клиентских и 560 серверных кадрах):
                    //   @12 флаг (0 у сервера, 2 у клиента), @13..16 u24 BE длина body, @16..18 u16 BE длина bulk.
                    int bodyLen = (_buf[pos + 13] << 16) | (_buf[pos + 14] << 8) | _buf[pos + 15];
                    int bulkLen = (_buf[pos + 16] << 8) | _buf[pos + 17];
                    if (bodyLen > MaxBody) { pos++; continue; }
                    int total = HeaderSize + bodyLen + bulkLen;
                    if (_buf.Count - pos < total) break;
                    var f = new Frame
                    {
                        Kind = _buf[pos + 6],
                        Command = _buf[pos + 7] | (_buf[pos + 8] << 8),
                        Seq = _buf[pos + 11],
                        FromServer = fromServer,
                        At = at,
                        Body = new byte[bodyLen]
                    };
                    _buf.CopyTo(pos + HeaderSize, f.Body, 0, (int)bodyLen);
                    if (bulkLen > 0)
                    {
                        f.Bulk = new byte[bulkLen];
                        _buf.CopyTo(pos + HeaderSize + (int)bodyLen, f.Bulk, 0, bulkLen);
                    }
                    res.Add(f);
                    pos += total;
                }
                if (pos > 0) _buf.RemoveRange(0, pos);
                return res;
            }
        }

        /// <summary>Диагностика: пишет команды/размеры и текстовые фрагменты в logs/vsft_types.log.</summary>
        public sealed class Diagnostics
        {
            private readonly object _gate = new object();
            private int _lines;
            private readonly int _max = 20000;

            public string Path { get; set; } = "";

            public void Note(List<Frame> frames)
            {
                if (frames == null || frames.Count == 0) return;
                var sb = new StringBuilder();
                lock (_gate)
                {
                    if (_lines >= _max) return;
                    foreach (var f in frames)
                    {
                        if (_lines++ >= _max) break;
                        string text = Printable(f.Body) + (f.Bulk.Length > 0 ? " BULK:" + Printable(f.Bulk) : "");
                        sb.Append(f.FromServer ? "S " : "C ")
                          .Append(f.At.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)).Append(' ')
                          .Append("kind=").Append(f.Kind).Append(" cmd=").Append(f.Command)
                          .Append(" body=").Append(f.Body.Length).Append(" bulk=").Append(f.Bulk.Length)
                          .Append(" | ").Append(Hex(f.Body, 40));
                        if (text.Length > 0) sb.Append(" | ").Append(text);
                        sb.AppendLine();
                    }
                    try
                    {
                        if (Path.Length > 0)
                        {
                            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path) ?? ".");
                            File.AppendAllText(Path, sb.ToString());
                        }
                    }
                    catch { }
                }
            }

            private static string Hex(byte[] b, int max)
            {
                var sb = new StringBuilder();
                for (int i = 0; i < b.Length && i < max; i++) sb.Append(b[i].ToString("x2"));
                return sb.ToString();
            }

            private static string Printable(byte[] b)
            {
                var chars = new StringBuilder();
                foreach (byte x in b)
                {
                    if (x >= 0x20 && x < 0x7f) chars.Append((char)x);
                    else if (x == 0) { if (chars.Length > 0) chars.Append(' '); }
                }
                string s = chars.ToString().Trim();
                return s.Length >= 6 ? s : "";
            }
        }
    }
}
