using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace LocalDrop.Linux.Helpers;

public static class NetworkHelper
{
    public static string GetPreferredLanIpAddress()
    {
        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                string desc = (ni.Description + " " + ni.Name).ToLowerInvariant();
                if (desc.Contains("docker") || desc.Contains("veth") || desc.Contains("virbr") ||
                    desc.Contains("wsl") || desc.Contains("hyper-v") || desc.Contains("vmware") ||
                    desc.Contains("virtualbox"))
                {
                    continue;
                }

                foreach (UnicastIPAddressInformation addr in ni.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !IPAddress.IsLoopback(addr.Address) &&
                        !IsLinkLocal(addr.Address))
                    {
                        return addr.Address.ToString();
                    }
                }
            }
        }
        catch
        {
            // Fallback below.
        }

        return "127.0.0.1";
    }

    private static bool IsLinkLocal(IPAddress address)
    {
        byte[] bytes = address.GetAddressBytes();
        return bytes.Length == 4 && bytes[0] == 169 && bytes[1] == 254;
    }
}
