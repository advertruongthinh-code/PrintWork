using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;

namespace PrintWork.Deployer.Core.Services
{
    public enum LanGuardStatus
    {
        InOfficeLan,
        OutsideOfficeLan,
        NotConfigured,
    }

    /// <summary>
    /// Advisory client-side check that the admin PC sits in the office LAN. It is not enforcement: the real limit is
    /// that SSH to the DS923+ only accepts the office LAN.
    /// </summary>
    public static class LanGuard
    {
        private const string Octet = "(25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9]?[0-9])";
        private static readonly System.Text.RegularExpressions.Regex Decimal =
            new System.Text.RegularExpressions.Regex(@"\A" + Octet + @"(\." + Octet + @"){3}\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        public static bool TryParseCidr(string? text, out IPAddress? network, out int prefix)
        {
            network = null;
            prefix = 0;
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            string[] parts = text!.Trim().Split('/');
            // IPAddress.TryParse on .NET Framework reads 010 as octal and accepts hex: only plain decimal octets are valid here.
            if (parts.Length != 2 || !Decimal.IsMatch(parts[0]) || !IPAddress.TryParse(parts[0], out IPAddress? address) || address.AddressFamily != AddressFamily.InterNetwork)
            {
                return false;
            }

            if (parts[0].Split('.').Length != 4 || !int.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out prefix))
            {
                return false;
            }

            // A /0 to /7 range would call almost any address "office".
            if (prefix < 8 || prefix > 32)
            {
                return false;
            }

            network = address;
            return true;
        }

        public static bool Contains(string cidr, IPAddress address)
        {
            if (address.AddressFamily != AddressFamily.InterNetwork || !TryParseCidr(cidr, out IPAddress? network, out int prefix))
            {
                return false;
            }

            uint mask = prefix == 32 ? uint.MaxValue : ~(uint.MaxValue >> prefix);
            return (ToUInt(address) & mask) == (ToUInt(network!) & mask);
        }

        public static LanGuardStatus Evaluate(IEnumerable<IPAddress> localAddresses, IReadOnlyList<string> officeCidrs)
        {
            if (officeCidrs.Count == 0)
            {
                return LanGuardStatus.NotConfigured;
            }

            bool inside = localAddresses.Any(a => officeCidrs.Any(c => Contains(c, a)));
            return inside ? LanGuardStatus.InOfficeLan : LanGuardStatus.OutsideOfficeLan;
        }

        private static uint ToUInt(IPAddress address)
        {
            byte[] b = address.GetAddressBytes();
            return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        }
    }
}
