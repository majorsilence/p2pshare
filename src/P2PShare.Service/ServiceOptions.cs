using System.Net;

namespace P2PShare.Service;

/// <summary>How the service was asked to run, from its command line and environment.</summary>
internal sealed record ServiceOptions(string[] Urls, bool AllowInsecureRemote, bool PrintToken)
{
    public const string UrlsEnvironmentVariable = "P2PSHARE_URLS";

    /// <summary>Loopback only: reachable from this machine and nowhere else until the owner decides otherwise.</summary>
    public const string DefaultUrl = "http://127.0.0.1:6980";

    public const string Usage =
        "Usage: P2PShare.Service [--urls URL[;URL...]] [--allow-insecure-remote] [--print-token]\n\n" +
        $"  --urls URL             where to listen (default {DefaultUrl}; or set {UrlsEnvironmentVariable}).\n" +
        "                         An address other than this machine's own needs https, which means a certificate:\n" +
        "                         set Kestrel__Certificates__Default__Path (and __Password) in the environment.\n" +
        "  --allow-insecure-remote  listen on a non-local address without https. Only behind something that\n" +
        "                         adds it (a reverse proxy, an SSH tunnel, a private network).\n" +
        "  --print-token          print the token clients must use, then exit.\n\n" +
        "The data folder is ~/.p2pshare, or P2PSHARE_HOME. The token is kept there in 'service-token'\n" +
        "(or set P2PSHARE_TOKEN).";

    /// <exception cref="ArgumentException">An option is unknown, has no value, or asks for something unsafe.</exception>
    public static ServiceOptions Parse(IReadOnlyList<string> args, Func<string, string?> environment)
    {
        var urls = environment(UrlsEnvironmentVariable);
        bool insecure = false, printToken = false;

        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--urls":
                    if (i + 1 >= args.Count) throw new ArgumentException($"--urls needs a value.\n\n{Usage}");
                    urls = args[++i];
                    break;
                case "--allow-insecure-remote": insecure = true; break;
                case "--print-token": printToken = true; break;
                case "--help" or "-h" or "-?": throw new ArgumentException(Usage);
                default: throw new ArgumentException($"Unknown option {args[i]}.\n\n{Usage}");
            }
        }

        var list = (string.IsNullOrWhiteSpace(urls) ? DefaultUrl : urls)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var url in list) CheckSafe(url, insecure);
        return new ServiceOptions(list, insecure, printToken);
    }

    /// <summary>
    /// The token is the only protection, and over plain http on a network it is readable by anyone
    /// on the path. So a listening address that is not this machine's own must be https, unless the
    /// owner says something else is providing the encryption.
    /// </summary>
    private static void CheckSafe(string url, bool allowInsecureRemote)
    {
        if (!Uri.TryCreate(url.Replace("://*", "://wildcard").Replace("://+", "://wildcard"), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
            throw new ArgumentException($"{url} is not an http or https address.");

        if (uri.Scheme == "https") return;

        var local = uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                    || (IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));
        if (!local && !allowInsecureRemote)
        {
            throw new ArgumentException(
                $"{url} would send the token over the network unprotected. Use an https address (with a certificate), " +
                "listen on 127.0.0.1 and tunnel to it, or pass --allow-insecure-remote if something in front of the service provides https.");
        }
    }
}
