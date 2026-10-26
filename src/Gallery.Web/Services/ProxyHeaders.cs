using System.Net;
using Gallery.Core.Models;
using Microsoft.AspNetCore.HttpOverrides;

namespace Gallery.Web.Services;

/// <summary>
/// Behind a reverse proxy (nginx, Caddy…), every request comes from the proxy, over plain http. The proxy says who the
/// browser was and how it connected in X-Forwarded-For and X-Forwarded-Proto, and Gallery believes those headers when
/// they come from a trusted proxy: this machine always, and the addresses or networks in Gallery:TrustedProxies. Then
/// the log shows the browser's address, and the sign-in cookie is marked HTTPS-only when the browser used HTTPS.
/// Headers from anyone else are ignored, so a browser can't pass itself off as another address.
/// </summary>
public static class ProxyHeaders
{
    public static ForwardedHeadersOptions Options(GalleryOptions options, ILogger log)
    {
        // The defaults trust this machine (127.0.0.0/8 and ::1) and take the last address the proxy added.
        var o = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto };
        foreach (var entry in options.TrustedProxies.Select(p => p.Trim()).Where(p => p.Length > 0))
        {
            if (entry.Contains('/') && System.Net.IPNetwork.TryParse(entry, out var network)) o.KnownIPNetworks.Add(network);
            else if (IPAddress.TryParse(entry, out var address)) o.KnownProxies.Add(address);
            else log.LogWarning("Gallery:TrustedProxies: \"{Entry}\" is not an IP address or a network such as 192.168.1.0/24; ignored", entry);
        }
        return o;
    }
}
