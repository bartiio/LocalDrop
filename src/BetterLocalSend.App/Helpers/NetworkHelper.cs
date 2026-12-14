using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace BetterLocalSend.App.Helpers;

public static class NetworkHelper
{
    public static string GetPreferredLanIpAddress()
    {
        try
        {
            var candidates = new List<(int Score, IPAddress Address)>();
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                IPInterfaceProperties props = ni.GetIPProperties();
                bool hasGateway = props.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.Any.Equals(g.Address));

                foreach (UnicastIPAddressInformation unicast in props.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }

                    byte[] bytes = unicast.Address.GetAddressBytes();
                    // Skip APIPA 169.254.x.x
                    if (bytes[0] == 169 && bytes[1] == 254)
                    {
                        continue;
                    }

                    int score = hasGateway ? 10 : 1;
                    if (ni.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)
                    {
                        score += 5;
                    }

                    if (bytes[0] == 192 && bytes[1] == 168)
                    {
                        score += 3;
                    }
                    else if (bytes[0] == 10 || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31))
                    {
                        score += 2;
                    }

                    candidates.Add((score, unicast.Address));
                }
            }

            if (candidates.Count > 0)
            {
                return candidates.OrderByDescending(c => c.Score).First().Address.ToString();
            }
        }
        catch
        {
            // Fallback below.
        }

        return "127.0.0.1";
    }
}
