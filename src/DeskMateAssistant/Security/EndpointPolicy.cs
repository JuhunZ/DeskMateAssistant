using System.Net;
using DeskMateAssistant.Configuration;

namespace DeskMateAssistant.Security;

public static class EndpointPolicy
{
    public static bool TryValidate(string value, AppSettings settings, bool hasCredential, out Uri? endpoint, out string error)
    {
        endpoint = null;
        error = string.Empty;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var parsed) || parsed.Scheme is not ("http" or "https"))
        {
            error = "请输入有效的 HTTP 或 HTTPS 服务地址。";
            return false;
        }

        if (!string.IsNullOrEmpty(parsed.UserInfo) || !string.IsNullOrEmpty(parsed.Query) || !string.IsNullOrEmpty(parsed.Fragment))
        {
            error = "服务地址不能包含账号、密码、查询参数或片段。";
            return false;
        }

        if (IPAddress.TryParse(parsed.DnsSafeHost, out var ip) && IPAddress.IsLoopback(ip))
        {
            endpoint = parsed;
            return true;
        }

        if (!IPAddress.TryParse(parsed.DnsSafeHost, out var lanAddress) || !IsPrivateLanAddress(lanAddress) ||
            !settings.AuthorizedLanAddresses.Any(address => IPAddress.TryParse(address, out var allowed) && allowed.Equals(lanAddress)))
        {
            error = "只允许本机地址或设置中逐项授权的局域网 IP 地址。";
            return false;
        }

        if (parsed.Scheme != Uri.UriSchemeHttps || !hasCredential)
        {
            error = "局域网服务必须使用 HTTPS，并配置访问令牌。";
            return false;
        }

        endpoint = parsed;
        return true;
    }

    public static bool IsPrivateLanAddress(IPAddress address)
    {
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            var bytes = address.GetAddressBytes();
            return (bytes[0] & 0xFE) == 0xFC;
        }

        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return false;
        var octets = address.GetAddressBytes();
        return octets[0] == 10 ||
               (octets[0] == 172 && octets[1] is >= 16 and <= 31) ||
               (octets[0] == 192 && octets[1] == 168);
    }
}
