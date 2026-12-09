using System.Net;
using System.Net.Sockets;

namespace RaindropServer.Security;

/// <summary>
/// Who a call comes from, for limits on calls that carry no session (<see cref="RequestThrottle"/>). An
/// IPv6 caller is its /64 network rather than its address: a single home or server is usually handed a
/// whole /64, so counting addresses would let one caller step around the limit by changing address. An
/// IPv4 address written as IPv6 (<c>::ffff:a.b.c.d</c>) is the IPv4 address.
/// </summary>
public static class CallerAddress
{
    /// <summary>The key one caller is counted under; <c>local</c> when there is no address.</summary>
    public static string Of(IPAddress? address)
    {
        if (address is null)
            return "local";

        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (address.AddressFamily != AddressFamily.InterNetworkV6 || IPAddress.IsLoopback(address))
            return address.ToString();

        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return $"{new IPAddress(bytes)}/64";
    }
}
