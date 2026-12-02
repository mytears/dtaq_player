using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;

namespace dtaq_player
{
    internal sealed class PlayerSettings
    {
        public int WebPort { get; private set; }
        public int UdpPort { get; private set; }
        public bool UdpReceive { get; private set; }
        public IPAddress UdpTargetIP { get; private set; }
        public int Top { get; private set; }
        public int Left { get; private set; }
        public int Width { get; private set; }
        public int Height { get; private set; }
        public double WebViewZoom { get; private set; }
        public bool Fullscreen { get; private set; }
        public bool AlwaysTop { get; private set; }
        public string TargetUrl { get; private set; }

        public static PlayerSettings Load(string path)
        {
            if (!File.Exists(path))
                throw new FileNotFoundException("EXE 폴더에 config.ini 파일이 없습니다.", path);

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string section = "";
            int lineNumber = 0;
            foreach (string raw in File.ReadAllLines(path))
            {
                lineNumber++;
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith(";") || line.StartsWith("#")) continue;
                if (line.StartsWith("[") && line.EndsWith("]"))
                {
                    section = line.Substring(1, line.Length - 2).Trim();
                    continue;
                }
                int equal = line.IndexOf('=');
                if (equal < 1 || section.Length == 0)
                    throw new FormatException("config.ini " + lineNumber + "행의 형식이 잘못되었습니다.");
                string key = section + "." + line.Substring(0, equal).Trim();
                if (values.ContainsKey(key)) throw new FormatException("config.ini 중복 설정: " + key);
                values.Add(key, line.Substring(equal + 1).Trim());
            }

            var settings = new PlayerSettings
            {
                WebPort = ReadInt(values, "SERVER.webPort", null, 1, 65535),
                UdpPort = ReadInt(values, "SERVER.udpPort", null, 1, 65535),
                UdpReceive = ReadBool(values, "SERVER.udpReceive", false),
                UdpTargetIP = ReadTargetIP(values),
                Top = ReadInt(values, "PLAYER.top", 0, int.MinValue, int.MaxValue),
                Left = ReadInt(values, "PLAYER.left", 0, int.MinValue, int.MaxValue),
                Width = ReadInt(values, "PLAYER.width", 960, 1, 32767),
                Height = ReadInt(values, "PLAYER.height", 540, 1, 32767),
                Fullscreen = ReadBool(values, "PLAYER.fullscreen", true),
                AlwaysTop = ReadBool(values, "PLAYER.alwaysTop", true),
                TargetUrl = Read(values, "PLAYER.targetUrl", "")
            };
            if (!settings.UdpReceive && settings.UdpTargetIP == null)
                throw new FormatException("SERVER.udPTargetIP는 udpReceive=false일 때 필수입니다.");
            string zoom = Read(values, "PLAYER.webViewZoom", "0.5");
            double parsed;
            if (!double.TryParse(zoom, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed)
                || double.IsNaN(parsed) || double.IsInfinity(parsed) || parsed < 0.25 || parsed > 5.0)
                throw new FormatException("PLAYER.webViewZoom은 0.25~5.0 사이의 숫자여야 합니다.");
            settings.WebViewZoom = parsed;
            return settings;
        }

        private static string Read(Dictionary<string, string> values, string key, string fallback)
        {
            string value;
            if (values.TryGetValue(key, out value) && value.Length > 0) return value;
            if (fallback != null) return fallback;
            throw new FormatException("config.ini 필수 설정이 없습니다: " + key);
        }

        private static int ReadInt(Dictionary<string, string> values, string key, int? fallback, int min, int max)
        {
            string value = Read(values, key, fallback.HasValue ? fallback.Value.ToString(CultureInfo.InvariantCulture) : null);
            int parsed;
            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) || parsed < min || parsed > max)
                throw new FormatException(key + " 값은 " + min + "~" + max + " 사이의 정수여야 합니다.");
            return parsed;
        }

        private static bool ReadBool(Dictionary<string, string> values, string key, bool fallback)
        {
            bool parsed;
            if (!bool.TryParse(Read(values, key, fallback ? "true" : "false"), out parsed))
                throw new FormatException(key + " 값은 true 또는 false여야 합니다.");
            return parsed;
        }

        private static IPAddress ReadTargetIP(Dictionary<string, string> values)
        {
            string value;
            if (!values.TryGetValue("SERVER.udPTargetIP", out value) || value.Length == 0) return null;
            IPAddress address;
            if (!TryParseStrictIPv4(value, out address)
                || address.GetAddressBytes()[0] == 0
                || address.Equals(IPAddress.Broadcast)
                || address.GetAddressBytes()[0] >= 224)
                throw new FormatException("SERVER.udPTargetIP는 전송할 장비의 IPv4 주소여야 합니다.");
            return address;
        }

        private static bool TryParseStrictIPv4(string value, out IPAddress address)
        {
            address = null;
            string[] parts = value.Split('.');
            if (parts.Length != 4) return false;
            byte[] octets = new byte[4];
            for (int i = 0; i < 4; i++)
            {
                string part = parts[i];
                if (part.Length == 0 || part.Length > 3) return false;
                if (part.Length > 1 && part[0] == '0') return false;
                for (int j = 0; j < part.Length; j++)
                    if (part[j] < '0' || part[j] > '9') return false;
                if (!byte.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out octets[i]))
                    return false;
            }
            address = new IPAddress(octets);
            return true;
        }
    }
}
