namespace Overseer.Moonraker;

/// <summary>
/// Resolves the Moonraker HTTP and WebSocket endpoints from the single configured address so both
/// transports agree on host and port.
///
/// The configured value may be a bare address ("192.168.1.100"), an address with a port
/// ("192.168.1.100:7125"), or a reverse-proxy URL ("http://klipper.local/moonraker"). When no port
/// is present Moonraker's default 7125 is used; <see cref="UriBuilder"/> would otherwise pick 80.
/// </summary>
internal static class MoonrakerEndpoint
{
  public const int DefaultPort = 7125;

  /// <summary>
  /// Builds the absolute HTTP API endpoint, or returns null when the address is unusable.
  /// </summary>
  public static string? TryBuildHttpUrl(string? address)
  {
    if (!TryParse(address, out var scheme, out var host, out var port, out var path))
      return null;

    var builder = new UriBuilder(scheme, Bracket(host), port ?? DefaultPort, path);
    return builder.ToString().TrimEnd('/') + "/";
  }

  /// <summary>
  /// Builds the WebSocket endpoint for the same host and port as <paramref name="httpUrl"/>.
  /// </summary>
  public static string? TryBuildWebSocketUrl(string? httpUrl)
  {
    if (string.IsNullOrWhiteSpace(httpUrl) || !Uri.TryCreate(httpUrl, UriKind.Absolute, out var parsed))
      return null;

    var wsScheme = parsed.Scheme == Uri.UriSchemeHttps ? Uri.UriSchemeWss : Uri.UriSchemeWs;
    var builder = new UriBuilder(parsed) { Scheme = wsScheme, Path = "websocket" };
    return builder.Uri.ToString();
  }

  // UriBuilder requires a bracketed IPv6 literal.
  static string Bracket(string host) => host.Contains(':') && !host.StartsWith('[') ? "[" + host + "]" : host;

  static bool TryParse(string? address, out string scheme, out string host, out int? port, out string path)
  {
    scheme = Uri.UriSchemeHttp;
    host = string.Empty;
    port = null;
    path = string.Empty;

    if (string.IsNullOrWhiteSpace(address))
      return false;

    var candidate = address.Trim();
    var hasScheme = candidate.Contains(Uri.SchemeDelimiter);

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

    // An explicit URL keeps whatever port it names (a reverse proxy on 80/443 stays reachable). Only
    // a synthesized scheme falls back to the Moonraker default, so treat the scheme's default port
    // as "unset" in that case.
    if (hasScheme || !parsed.IsDefaultPort)
      port = parsed.Port;

    return port is null || (port > 0 && port <= 65535);
  }
}
