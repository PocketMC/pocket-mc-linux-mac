using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace PocketMC.RemoteControl.Services;

public class LocalNetworkAddressService
{
    private readonly Func<IEnumerable<NetworkInterface>> _interfaces;

    public LocalNetworkAddressService() : this(NetworkInterface.GetAllNetworkInterfaces) { }
    public LocalNetworkAddressService(Func<IEnumerable<NetworkInterface>> interfaces) => _interfaces = interfaces;

    public IEnumerable<string> GetLocalIPv4Addresses()
    {
        var addresses = new List<string>();
        try
        {
            foreach (var networkInterface in _interfaces())
            {
                try
                {
                    if (networkInterface.OperationalStatus != OperationalStatus.Up ||
                        networkInterface.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                    foreach (var entry in networkInterface.GetIPProperties().UnicastAddresses)
                    {
                        var address = entry.Address;
                        if (address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address))
                            addresses.Add(address.ToString());
                    }
                }
                catch (Exception ex) when (Unavailable(ex))
                {
                    // Interface disappeared or this runtime won't expose its properties.
                }
            }
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            // UI/status still work if the OS prohibits enumerating interfaces.
        }
        return addresses.Distinct().ToArray();
    }

    private static bool Unavailable(Exception ex) => ex is NetworkInformationException or
        SocketException or UnauthorizedAccessException or PlatformNotSupportedException;

    public IReadOnlyList<string> GetLocalUrls(int port, string scheme = "http")
    {
        // LAN addresses first for QR/copy; loopback is still usable on this PC.
        return GetLocalIPv4Addresses().Append("127.0.0.1").Select(ip => $"{scheme}://{ip}:{port}").ToArray();
    }
}
