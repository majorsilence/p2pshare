using System.Net;

namespace P2PShare.Service;

/// <summary>A command that works on the web logins and then exits, instead of starting the service.</summary>
internal sealed record UserCommand(string Verb, string? Name)
{
    public const string Add = "add-user";
    public const string SetPassword = "set-password";
    public const string Remove = "remove-user";
    public const string List = "list-users";
}

/// <summary>How the service was asked to run, from its command line and environment.</summary>
internal sealed record ServiceOptions(
    string[] Urls, bool AllowInsecureRemote, bool PrintToken,
    UserCommand? User = null, bool NoWeb = false, string? WebRoot = null, IReadOnlyList<IPAddress>? TrustedProxies = null)
{
    public const string UrlsEnvironmentVariable = "P2PSHARE_URLS";
    public const string WebRootEnvironmentVariable = "P2PSHARE_WEB_ROOT";

    /// <summary>Loopback only: reachable from this machine and nowhere else until the owner decides otherwise.</summary>
    public const string DefaultUrl = "http://127.0.0.1:6980";

    public const string Usage =
        "Usage: P2PShare.Service [--urls URL[;URL...]] [--allow-insecure-remote] [--print-token]\n" +
        "                       [--no-web] [--web-root DIR] [--trusted-proxy ADDRESS]...\n" +
        "       P2PShare.Service --add-user NAME | --set-password NAME | --remove-user NAME | --list-users\n\n" +
        $"  --urls URL             where to listen (default {DefaultUrl}; or set {UrlsEnvironmentVariable}).\n" +
        "                         An address other than this machine's own needs https, which means a certificate:\n" +
        "                         set Kestrel__Certificates__Default__Path (and __Password) in the environment.\n" +
        "  --allow-insecure-remote  listen on a non-local address without https. Only behind something that\n" +
        "                         adds it (a reverse proxy, an SSH tunnel, a private network).\n" +
        "  --print-token          print the token clients must use, then exit.\n" +
        "  --no-web               serve nothing but /api, and accept nothing but the token (no browser logins).\n" +
        "  --web-root DIR         where the web interface's files are (default: the 'web' folder next to the\n" +
        $"                         service; or set {WebRootEnvironmentVariable}).\n" +
        "  --trusted-proxy ADDR   believe the X-Forwarded-For/-Proto/-Host headers of the reverse proxy at ADDR\n" +
        "                         (one on this machine is always believed). Repeat for more than one.\n\n" +
        "Browser logins (the web interface needs one; the token alone does not):\n" +
        "  --add-user NAME        create a login; asks for the password twice (or reads one line from standard input).\n" +
        "  --set-password NAME    change a login's password.\n" +
        "  --remove-user NAME     delete a login.\n" +
        "  --list-users           show the logins.\n\n" +
        "The data folder is ~/.p2pshare, or P2PSHARE_HOME. The token is kept there in 'service-token'\n" +
        "(or set P2PSHARE_TOKEN); the logins in 'users.json'.";

    /// <exception cref="ArgumentException">An option is unknown, has no value, or asks for something unsafe.</exception>
    public static ServiceOptions Parse(IReadOnlyList<string> args, Func<string, string?> environment)
    {
        var urls = environment(UrlsEnvironmentVariable);
        var webRoot = environment(WebRootEnvironmentVariable);
        bool insecure = false, printToken = false, noWeb = false;
        UserCommand? user = null;
        var proxies = new List<IPAddress>();

        for (var i = 0; i < args.Count; i++)
        {
            string Value()
            {
                if (i + 1 >= args.Count) throw new ArgumentException($"{args[i]} needs a value.\n\n{Usage}");
                return args[++i];
            }

            void Command(string verb, string? name)
            {
                if (user is not null) throw new ArgumentException($"Give only one of --add-user, --set-password, --remove-user and --list-users.\n\n{Usage}");
                user = new UserCommand(verb, name);
            }

            switch (args[i])
            {
                case "--urls": urls = Value(); break;
                case "--allow-insecure-remote": insecure = true; break;
                case "--print-token": printToken = true; break;
                case "--no-web": noWeb = true; break;
                case "--web-root": webRoot = Value(); break;
                case "--trusted-proxy":
                    var text = Value();
                    if (!IPAddress.TryParse(text.Trim('[', ']'), out var proxy))
                        throw new ArgumentException($"--trusted-proxy needs an IP address, not {text}.");
                    proxies.Add(proxy);
                    break;
                case "--add-user": Command(UserCommand.Add, Value()); break;
                case "--set-password": Command(UserCommand.SetPassword, Value()); break;
                case "--remove-user": Command(UserCommand.Remove, Value()); break;
                case "--list-users": Command(UserCommand.List, null); break;
                case "--help" or "-h" or "-?": throw new ArgumentException(Usage);
                default: throw new ArgumentException($"Unknown option {args[i]}.\n\n{Usage}");
            }
        }

        var list = (string.IsNullOrWhiteSpace(urls) ? DefaultUrl : urls)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var url in list) CheckSafe(url, insecure);
        return new ServiceOptions(list, insecure, printToken, user, noWeb, string.IsNullOrWhiteSpace(webRoot) ? null : webRoot.Trim(), proxies);
    }

    /// <summary>
    /// The token is the only protection, and over plain http on a network it is readable by anyone
    /// on the path, as would be a web login's password. So a listening address that is not this
    /// machine's own must be https, unless the owner says something else is providing the encryption.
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
                $"{url} would send the token and web passwords over the network unprotected. Use an https address (with a certificate), " +
                "listen on 127.0.0.1 and tunnel to it, or pass --allow-insecure-remote if something in front of the service provides https.");
        }
    }
}
