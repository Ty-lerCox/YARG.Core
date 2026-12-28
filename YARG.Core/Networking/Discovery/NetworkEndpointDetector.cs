using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace YARG.Core.Networking.Discovery
{
    public sealed class LocalNetworkEndpoints
    {
        public string? TailscaleIPv4 { get; set; }
        public string? TailscaleIPv6 { get; set; }
        public string? LanIPv4 { get; set; }
        public string HostName { get; set; } = string.Empty;
        public List<string> AllCandidateIPv4 { get; } = new();

        public string BestShareableHost =>
            !string.IsNullOrWhiteSpace(TailscaleIPv4)
                ? TailscaleIPv4!
                : (!string.IsNullOrWhiteSpace(LanIPv4) ? LanIPv4! : "127.0.0.1");
    }

    public readonly struct ParsedInviteAddress
    {
        public readonly string Host;
        public readonly int Port;
        public readonly string Pin;
        public readonly bool IsValid;

        public ParsedInviteAddress(string host, int port, string pin, bool isValid)
        {
            Host = host;
            Port = port;
            Pin = pin;
            IsValid = isValid;
        }
    }

    /// <summary>
    /// Auto-detects Tailscale (100.64.0.0/10 CGNAT &amp; fd7a:115c:a1e0::/48) and LAN IPv4 addresses,
    /// and formats/parses copy-paste invite strings (fretshift://host:port?pin=XXXXXX).
    /// </summary>
    public static class NetworkEndpointDetector
    {
        public const int DEFAULT_ONLINE_PORT = 27777;
        public const int DEFAULT_LAN_BEACON_PORT = 27778;

        public static LocalNetworkEndpoints DetectLocalEndpoints()
        {
            var result = new LocalNetworkEndpoints();
            try
            {
                result.HostName = Dns.GetHostName();
            }
            catch
            {
                result.HostName = Environment.MachineName;
            }

            try
            {
                var interfaces = NetworkInterface.GetAllNetworkInterfaces();
                foreach (var ni in interfaces)
                {
                    if (ni.OperationalStatus != OperationalStatus.Up ||
                        ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    {
                        continue;
                    }

                    bool nameSuggestsTailscale =
                        (ni.Name?.IndexOf("Tailscale", StringComparison.OrdinalIgnoreCase) >= 0) ||
                        (ni.Description?.IndexOf("Tailscale", StringComparison.OrdinalIgnoreCase) >= 0);

                    IPInterfaceProperties props;
                    try
                    {
                        props = ni.GetIPProperties();
                    }
                    catch
                    {
                        continue;
                    }

                    foreach (var ua in props.UnicastAddresses)
                    {
                        var addr = ua.Address;
                        if (addr.AddressFamily == AddressFamily.InterNetwork)
                        {
                            string ipStr = addr.ToString();
                            if (!result.AllCandidateIPv4.Contains(ipStr))
                            {
                                result.AllCandidateIPv4.Add(ipStr);
                            }

                            if (IsTailscaleIPv4(addr) || nameSuggestsTailscale)
                            {
                                result.TailscaleIPv4 ??= ipStr;
                            }
                            else if (IsPrivateLanIPv4(addr) && !IsLikelyVirtualAdapter(ni))
                            {
                                result.LanIPv4 ??= ipStr;
                            }
                        }
                        else if (addr.AddressFamily == AddressFamily.InterNetworkV6)
                        {
                            if (IsTailscaleIPv6(addr) || (nameSuggestsTailscale && !addr.IsIPv6LinkLocal))
                            {
                                result.TailscaleIPv6 ??= addr.ToString();
                            }
                        }
                    }
                }

                // Fallback LAN IPv4 if only virtual/bridge adapters matched
                if (result.LanIPv4 == null)
                {
                    for (int i = 0; i < result.AllCandidateIPv4.Count; i++)
                    {
                        if (IPAddress.TryParse(result.AllCandidateIPv4[i], out var ip) && IsPrivateLanIPv4(ip))
                        {
                            result.LanIPv4 = result.AllCandidateIPv4[i];
                            break;
                        }
                    }
                }
            }
            catch
            {
                // Keep safe fallback defaults if network interface enumeration fails
            }

            return result;
        }

        public static bool IsTailscaleIPv4(IPAddress address)
        {
            if (address.AddressFamily != AddressFamily.InterNetwork)
            {
                return false;
            }

            byte[] b = address.GetAddressBytes();
            if (b.Length != 4)
            {
                return false;
            }

            // RFC 6598 CGNAT 100.64.0.0/10 => 100.64.0.0 .. 100.127.255.255
            uint ip = ((uint) b[0] << 24) | ((uint) b[1] << 16) | ((uint) b[2] << 8) | b[3];
            return (ip & 0xFFC00000u) == 0x64400000u;
        }

        public static bool IsTailscaleIPv6(IPAddress address)
        {
            if (address.AddressFamily != AddressFamily.InterNetworkV6)
            {
                return false;
            }

            byte[] b = address.GetAddressBytes();
            // Tailscale ULA prefix fd7a:115c:a1e0::/48
            return b.Length == 16 &&
                   b[0] == 0xFD && b[1] == 0x7A &&
                   b[2] == 0x11 && b[3] == 0x5C &&
                   b[4] == 0xA1 && b[5] == 0xE0;
        }

        public static bool IsPrivateLanIPv4(IPAddress address)
        {
            if (address.AddressFamily != AddressFamily.InterNetwork)
            {
                return false;
            }

            byte[] b = address.GetAddressBytes();
            if (b.Length != 4)
            {
                return false;
            }

            if (b[0] == 10) return true;
            if (b[0] == 192 && b[1] == 168) return true;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            return false;
        }

        private static bool IsLikelyVirtualAdapter(NetworkInterface ni)
        {
            string desc = (ni.Description ?? string.Empty) + " " + (ni.Name ?? string.Empty);
            return desc.IndexOf("vEthernet", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   desc.IndexOf("WSL", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   desc.IndexOf("Hyper-V", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   desc.IndexOf("VirtualBox", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   desc.IndexOf("VMware", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   desc.IndexOf("Docker", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static string GenerateSessionPin(int length = 6)
        {
            // Unambiguous uppercase alphabet (no O/0, I/1, L)
            const string ALPHABET = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
            var rng = new Random(Guid.NewGuid().GetHashCode());
            char[] chars = new char[Math.Clamp(length, 4, 12)];
            for (int i = 0; i < chars.Length; i++)
            {
                chars[i] = ALPHABET[rng.Next(ALPHABET.Length)];
            }

            return new string(chars);
        }

        public static string FormatInviteString(string host, int port, string pin)
        {
            string cleanHost = (host ?? "127.0.0.1").Trim();
            if (cleanHost.Contains(':') && !cleanHost.StartsWith("[", StringComparison.Ordinal))
            {
                cleanHost = $"[{cleanHost}]";
            }

            string cleanPin = NormalizePin(pin);
            return string.IsNullOrEmpty(cleanPin)
                ? $"fretshift://{cleanHost}:{port}"
                : $"fretshift://{cleanHost}:{port}?pin={cleanPin}";
        }

        public static string NormalizePin(string? pin)
        {
            if (string.IsNullOrWhiteSpace(pin))
            {
                return string.Empty;
            }

            return pin.Trim().ToUpperInvariant();
        }

        public static ParsedInviteAddress ParseInviteString(string? rawInput, string? fallbackPin = null)
        {
            if (string.IsNullOrWhiteSpace(rawInput))
            {
                return default;
            }

            string text = rawInput.Trim();
            string pin = NormalizePin(fallbackPin);
            int port = DEFAULT_ONLINE_PORT;

            if (text.StartsWith("fretshift://", StringComparison.OrdinalIgnoreCase))
            {
                if (Uri.TryCreate(text, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
                {
                    if (uri.Port > 0)
                    {
                        port = uri.Port;
                    }

                    string query = uri.Query ?? string.Empty;
                    int pinIdx = query.IndexOf("pin=", StringComparison.OrdinalIgnoreCase);
                    if (pinIdx >= 0)
                    {
                        string tail = query.Substring(pinIdx + 4);
                        int amp = tail.IndexOf('&');
                        if (amp >= 0) tail = tail.Substring(0, amp);
                        pin = NormalizePin(Uri.UnescapeDataString(tail));
                    }

                    string host = uri.Host.Trim('[', ']');
                    return new ParsedInviteAddress(host, port, pin, !string.IsNullOrWhiteSpace(host));
                }
            }

            // Support inline space/query pin: "100.64.1.2:27777 PIN123" or "my-pc.ts.net?pin=ABC123"
            int qIdx = text.IndexOf('?');
            if (qIdx >= 0)
            {
                string query = text.Substring(qIdx + 1);
                text = text.Substring(0, qIdx).Trim();
                int pinIdx = query.IndexOf("pin=", StringComparison.OrdinalIgnoreCase);
                if (pinIdx >= 0)
                {
                    string tail = query.Substring(pinIdx + 4);
                    int amp = tail.IndexOf('&');
                    if (amp >= 0) tail = tail.Substring(0, amp);
                    pin = NormalizePin(tail);
                }
            }
            else if (text.IndexOf(' ') > 0)
            {
                string[] parts = text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                text = parts[0].Trim();
                if (parts.Length >= 2 && string.IsNullOrEmpty(pin))
                {
                    pin = NormalizePin(parts[1]);
                }
            }

            // Bracketed IPv6: [fd7a:...]:27777
            if (text.StartsWith("[", StringComparison.Ordinal))
            {
                int close = text.IndexOf(']');
                if (close > 1)
                {
                    string host = text.Substring(1, close - 1);
                    if (close + 2 <= text.Length && text[close + 1] == ':' &&
                        int.TryParse(text.Substring(close + 2), out int parsedPort) &&
                        parsedPort > 0 && parsedPort <= 65535)
                    {
                        port = parsedPort;
                    }

                    return new ParsedInviteAddress(host, port, pin, true);
                }
            }

            // Host:Port (only split if single colon so raw IPv6 stays intact)
            int firstColon = text.IndexOf(':');
            int lastColon = text.LastIndexOf(':');
            if (firstColon > 0 && firstColon == lastColon)
            {
                string hostPart = text.Substring(0, firstColon).Trim();
                string portPart = text.Substring(firstColon + 1).Trim();
                if (int.TryParse(portPart, out int parsedPort) && parsedPort > 0 && parsedPort <= 65535)
                {
                    return new ParsedInviteAddress(hostPart, parsedPort, pin, !string.IsNullOrWhiteSpace(hostPart));
                }
            }

            return new ParsedInviteAddress(text, port, pin, !string.IsNullOrWhiteSpace(text));
        }
    }
}
