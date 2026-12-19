using System;
using System.Collections.Generic;

namespace Starward.Features.Update;

internal static class GitHubProxyHelper
{
    public const string DefaultPrimaryProxy = "https://gh-proxy.org/";

    private static readonly string[] DefaultProxies =
    [
        "https://gh-proxy.org/",
        "https://ghfast.top/",
        "https://ghproxy.net/",
        "https://hk.gh-proxy.org/",
    ];

    public static bool IsProxyableGitHubUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }
        return uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
            && (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals("raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase));
    }

    public static string? NormalizeProxyPrefix(string? proxy)
    {
        if (string.IsNullOrWhiteSpace(proxy))
        {
            return null;
        }
        string trimmed = proxy.Trim();
        if (!trimmed.Contains("{url}", StringComparison.OrdinalIgnoreCase))
        {
            if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                && !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = "https://" + trimmed;
            }
            if (!trimmed.EndsWith('/'))
            {
                trimmed += "/";
            }
        }
        return trimmed;
    }

    public static string ApplyProxy(string rawUrl, string proxy)
    {
        string normalized = NormalizeProxyPrefix(proxy) ?? string.Empty;
        if (string.IsNullOrEmpty(normalized))
        {
            return rawUrl;
        }
        if (normalized.Contains("{url}", StringComparison.OrdinalIgnoreCase))
        {
            return normalized.Replace("{url}", rawUrl, StringComparison.OrdinalIgnoreCase);
        }
        return normalized + rawUrl;
    }

    public static IReadOnlyList<string> BuildCandidateUrls(string rawUrl, bool enableProxy, string? customProxy)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string url)
        {
            if (!string.IsNullOrWhiteSpace(url) && seen.Add(url))
            {
                result.Add(url);
            }
        }

        if (enableProxy && IsProxyableGitHubUrl(rawUrl))
        {
            string? normalizedCustom = NormalizeProxyPrefix(customProxy);
            if (!string.IsNullOrWhiteSpace(normalizedCustom))
            {
                Add(ApplyProxy(rawUrl, normalizedCustom));
            }
            foreach (string proxy in DefaultProxies)
            {
                Add(ApplyProxy(rawUrl, proxy));
            }
        }

        Add(rawUrl);
        return result;
    }

    public static string GetPreferredUrl(string rawUrl, bool enableProxy, string? customProxy)
    {
        var candidates = BuildCandidateUrls(rawUrl, enableProxy, customProxy);
        return candidates.Count > 0 ? candidates[0] : rawUrl;
    }
}
