namespace Overseer.Moonraker;

/// <summary>
/// Resolves the Moonraker HTTP and WebSocket endpoints from the single configured address so both
/// transports agree on host, port and any reverse-proxy path prefix.
///
/// The configured value may be a bare address ("192.168.1.100"), an address with a port
/// ("192.168.1.100:7125"), or a reverse-proxy URL ("http://klipper.local/moonraker"). When no port
/// is present Moonraker's default 7125 is used; <see cref="UriBuilder"/> would otherwise pick 80.
///
/// The Moonraker API port serves only the API. The printer's web interface is served by the Klipper
/// front-end (Mainsail/Fluidd), which typically listens on the scheme's default port, so
/// <see cref="TryBuildWebUrl"/> resolves that address from the same configured value.
/// </summary>
internal static class MoonrakerEndpoint
{
  public const int DefaultPort = 7125;

  /// <summary>
  /// Builds the absolute HTTP API base endpoint, or returns null when the address is unusable.
  /// The returned value always ends with '/', so routes can simply be appended to it.
  /// </summary>
  public static string? TryBuildHttpUrl(string? address)
  {
    if (!TryParse(address, out var scheme, out var host, out var port, out var path))
      return null;

    var builder = new UriBuilder(scheme, Bracket(host), port ?? DefaultPort, path);
    return builder.ToString().TrimEnd('/') + "/";
  }

  /// <summary>
  /// Builds the address of the printer's web interface, which is what Overseer links to and what
  /// relative webcam paths are resolved against.
  ///
  /// The Moonraker API port never serves the interface, so it is discarded: a bare address falls
  /// back to the scheme's default port, and a port equal to <see cref="DefaultPort"/> is dropped
  /// even when it was typed. Any other explicit port is kept so a reverse proxy mounted on a
  /// non-standard port stays reachable.
  /// </summary>
  public static string? TryBuildWebUrl(string? address)
  {
    if (!TryParse(address, out var scheme, out var host, out var port, out var path, out var hasScheme))
      return null;

    var webPort = port == DefaultPort ? null : port;
    var builder = hasScheme
      ? new UriBuilder(scheme, Bracket(host), webPort ?? DefaultWebPort(scheme), path.Length == 0 ? "/" : path)
      : new UriBuilder(scheme, Bracket(host), DefaultWebPort(scheme), "/");

    // UriBuilder writes an explicit ":80"/":443" once its Port has been assigned, even when it is
    // the scheme default; clearing it lets the Uri drop the port from the rendered address.
    if (builder.Port == DefaultWebPort(scheme))
      builder.Port = -1;

    return builder.Uri.ToString();
  }

  static int DefaultWebPort(string scheme) => scheme == Uri.UriSchemeHttps ? 443 : 80;

  /// <summary>
  /// Builds the WebSocket endpoint for the same host, port and path prefix as <paramref name="httpUrl"/>.
  /// A reverse-proxy mount such as "http://host/moonraker/" must reach "/moonraker/websocket", not
  /// "/websocket", so the base path is preserved rather than replaced.
  /// </summary>
  public static string? TryBuildWebSocketUrl(string? httpUrl)
  {
    if (string.IsNullOrWhiteSpace(httpUrl) || !Uri.TryCreate(httpUrl, UriKind.Absolute, out var parsed))
      return null;

    var wsScheme = parsed.Scheme == Uri.UriSchemeHttps ? Uri.UriSchemeWss : Uri.UriSchemeWs;
    var basePath = parsed.AbsolutePath.TrimEnd('/');
    var builder = new UriBuilder(parsed) { Scheme = wsScheme, Path = basePath + "/websocket" };
    return builder.Uri.ToString();
  }

  /// <summary>
  /// Resolves an API route such as "printer/objects/query" against a base endpoint produced by
  /// <see cref="TryBuildHttpUrl"/>, keeping the base path prefix intact.
  /// </summary>
  public static Uri BuildApiUri(string baseUrl, string route) => new(new Uri(baseUrl, UriKind.Absolute), route.TrimStart('/'));

  // UriBuilder requires a bracketed IPv6 literal.
  static string Bracket(string host) => host.Contains(':') && !host.StartsWith('[') ? "[" + host + "]" : host;

  static bool TryParse(string? address, out string scheme, out string host, out int? port, out string path) =>
    TryParse(address, out scheme, out host, out port, out path, out _);

  static bool TryParse(string? address, out string scheme, out string host, out int? port, out string path, out bool hasScheme)
  {
    scheme = Uri.UriSchemeHttp;
    host = string.Empty;
    port = null;
    path = string.Empty;
    hasScheme = false;

    if (string.IsNullOrWhiteSpace(address))
      return false;

    var candidate = address.Trim();
    hasScheme = candidate.Contains(Uri.SchemeDelimiter);

    // Remember the scheme-less text before it is rewritten, so an explicitly typed port can be found
    // in it later.
    var bareAuthority = candidate;

    // A bare "host" or "host:port" needs a scheme before Uri can parse it. A bare IPv6 literal has
    // to be bracketed in that form.
    if (!hasScheme)
    {
      if (candidate.Count(c => c == ':') > 1 && !candidate.StartsWith('['))
        candidate = $"[{candidate}]";

      candidate = Uri.UriSchemeHttp + Uri.SchemeDelimiter + candidate;
    }

    if (!Uri.TryCreate(candidate, UriKind.Absolute, out var parsed))
      return false;

    if (parsed.HostNameType == UriHostNameType.Unknown || string.IsNullOrEmpty(parsed.Host))
      return false;

    scheme = parsed.Scheme;
    host = parsed.Host;
    path = parsed.AbsolutePath == "/" ? string.Empty : parsed.AbsolutePath;

    // Neither Uri.IsDefaultPort nor Uri.Authority can tell "host" from "host:80" — .NET normalises a
    // port that equals the scheme default away — so decide from the text the user actually typed.
    //
    // A full URL keeps whatever port applies, including an implicit 80/443, because a reverse proxy
    // mounted at "https://host/moonraker" must stay reachable. A bare address only uses its own port
    // when one was written, and otherwise falls back to the Moonraker default.
    if (hasScheme)
      port = parsed.Port;
    else if (TryFindTextualPort(bareAuthority, out var explicitPort))
      port = explicitPort;

    return port is null || (port > 0 && port <= 65535);
  }

  // Looks for a trailing ":digits" port on a scheme-less address. An unbracketed IPv6 literal such as
  // "fe80::1" also ends in digits after a colon, so it is rejected by the colon count.
  static bool TryFindTextualPort(string candidate, out int port)
  {
    port = 0;

    var bracket = candidate.IndexOf(']');
    var searchFrom = bracket >= 0 ? bracket : 0;
    if (bracket < 0 && candidate.Count(c => c == ':') != 1)
      return false;

    var separator = candidate.LastIndexOf(':');
    if (separator <= searchFrom)
      return false;

    return int.TryParse(candidate[(separator + 1)..], out port) && port is > 0 and <= 65535;
  }
}
