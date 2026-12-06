// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Http;

namespace Shoko.Plugin.TrackerSync;

/// <summary>
/// The address a browser opened Shoko on, as best the plugin can tell. It is
/// the default callback base when the admin has set none.
/// </summary>
/// <remarks>
/// Behind a reverse proxy Shoko sees plain http on its own port. The proxy's
/// <c>Forwarded</c> header, else its <c>X-Forwarded-Proto</c> and
/// <c>X-Forwarded-Host</c>, give the address the browser used. Without them,
/// a host that is not on the local network is taken to be https: a public
/// name is nearly always reached through a proxy that ends TLS. Only
/// localhost, LAN addresses and LAN-only names keep plain http.
/// </remarks>
internal static class PublicAddress
{
    /// <summary>The base address (scheme, host, port and path base) of a request.</summary>
    public static Uri Of(HttpRequest request)
    {
        var (proto, host) = Forwarded(request.Headers["Forwarded"].ToString());
        proto ??= First(request.Headers["X-Forwarded-Proto"].ToString());
        host ??= First(request.Headers["X-Forwarded-Host"].ToString());

        proto = proto?.ToLowerInvariant();
        if (proto is not ("http" or "https"))
            proto = null;
        var hostString = host is not null && IsValidHost(host) ? new HostString(host) : request.Host;

        var scheme = proto ?? (IsLocal(hostString.Host) ? request.Scheme : "https");
        var port = hostString.Port ?? (scheme == "https" ? 443 : 80);
        return new UriBuilder(scheme, hostString.Host, port, request.PathBase.Value ?? string.Empty).Uri;
    }

    /// <summary>
    /// Whether a host is on this machine or the local network: localhost, a
    /// loopback, private, link-local or carrier-grade NAT (Tailscale) IP, or
    /// a name that only resolves there (no dot, or <c>.local</c>,
    /// <c>.lan</c>, <c>.home.arpa</c>, <c>.internal</c>, <c>.localhost</c>).
    /// </summary>
    public static bool IsLocal(string host)
    {
        host = host.Trim('[', ']').TrimEnd('.');
        if (host.Length == 0)
            return true;
        if (IPAddress.TryParse(host, out var ip))
            return IsLocal(ip);
        if (!host.Contains('.'))
            return true;
        foreach (var suffix in LocalSuffixes)
        {
            if (host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static readonly string[] LocalSuffixes = [".localhost", ".local", ".lan", ".home.arpa", ".internal"];

    private static bool IsLocal(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip))
            return true;
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b6 = ip.GetAddressBytes();
            // fc00::/7 unique local, fe80::/10 link-local.
            return (b6[0] & 0xFE) == 0xFC || ip.IsIPv6LinkLocal;
        }

        var b = ip.GetAddressBytes();
        return b[0] == 10
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254)
            || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
    }

    /// <summary>The proto and host of the first (the browser's) element of an RFC 7239 Forwarded header.</summary>
    private static (string? Proto, string? Host) Forwarded(string header)
    {
        if (string.IsNullOrWhiteSpace(header))
            return (null, null);
        string? proto = null, host = null;
        foreach (var pair in header.Split(',')[0].Split(';'))
        {
            var parts = pair.Split('=', 2);
            if (parts.Length != 2)
                continue;
            var value = parts[1].Trim().Trim('"');
            switch (parts[0].Trim().ToLowerInvariant())
            {
                case "proto":
                    proto = value;
                    break;
                case "host":
                    host = value;
                    break;
            }
        }

        return (NullIfEmpty(proto), NullIfEmpty(host));
    }

    private static string? First(string header) => NullIfEmpty(header.Split(',')[0].Trim());

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static bool IsValidHost(string host)
    {
        var parsed = new HostString(host);
        return parsed.HasValue
            && Uri.CheckHostName(parsed.Host.Trim('[', ']')) != UriHostNameType.Unknown
            && host.IndexOfAny(['/', '\\', '@', '?', '#', ' ']) < 0;
    }
}
