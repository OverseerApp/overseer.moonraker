using System.Text.Json.Serialization;
using Overseer.Server.Integration.Machines;

namespace Overseer.Moonraker;

[MachineType("Moonraker")]
public record MoonrakerMachine : Machine
{
  public MoonrakerMachine() { }

  public MoonrakerMachine(Machine? machine)
  {
    if (machine is not null)
    {
      MachineType = machine.MachineType;
      Id = machine.Id;
      Name = machine.Name;
      Disabled = machine.Disabled;
      WebcamUrl = machine.WebcamUrl;
      WebcamOrientation = machine.WebcamOrientation;
      Tools = machine.Tools;
      SortIndex = machine.SortIndex;
      Properties = machine.Properties;
    }
  }

  [MachineProperty(displayType: MachinePropertyDisplayType.UpdateOnly)]
  public override string? WebcamUrl
  {
    get => base.WebcamUrl;
    set => base.WebcamUrl = value;
  }

  [MachineProperty(displayType: MachinePropertyDisplayType.UpdateOnly)]
  public override MachineWebcamOrientation? WebcamOrientation
  {
    get => base.WebcamOrientation;
    set => base.WebcamOrientation = value;
  }

  [MachineProperty(
    displayName: "IP Address",
    description: "The IP address of the Moonraker printer (e.g., 192.168.1.100).",
    isRequired: true,
    displayType: MachinePropertyDisplayType.SetupOnly
  )]
  public string? IpAddress
  {
    get => GetProperty<string?>(nameof(IpAddress));
    set => SetProperty(nameof(IpAddress), value ?? string.Empty);
  }

  /// <summary>
  /// This is constructed from the IP address and is not meant to be set by the user.
  /// However, if Overseer finds a URL in the properties it will link to the web interface.
  /// </summary>
  [MachineProperty(isIgnored: true)]
  public string? Url
  {
    get => GetProperty<string?>(nameof(Url));
    set => SetProperty(nameof(Url), value ?? string.Empty);
  }

  /// <summary>
  /// The available webcams discovered from the Moonraker API. Used to allow the user
  /// to select a webcam when multiple cameras are available.
  /// </summary>
  /// <remarks>
  /// Support for this will be added later
  /// </remarks>
  [MachineProperty(isIgnored: true)]
  public Dictionary<string, string> AvailableWebcams
  {
    get => GetProperty<Dictionary<string, string>>(nameof(AvailableWebcams)) ?? [];
    set => SetProperty(nameof(AvailableWebcams), value);
  }

  /// <summary>
  /// Maps each heater tool's index to the Moonraker object that reports its temperature
  /// ("extruder", "extruder1", "heater_bed", "heater_generic dry_box", ...).
  ///
  /// Klipper object names cannot be reconstructed from a tool's position: extruders may be
  /// discovered out of order and <c>heater_generic</c> objects are interleaved with them, so the
  /// name has to be recorded when the machine is configured.
  /// </summary>
  [MachineProperty(isIgnored: true)]
  public Dictionary<int, string> HeaterObjectNames
  {
    get => GetProperty<Dictionary<int, string>>(nameof(HeaterObjectNames)) ?? [];
    set => SetProperty(nameof(HeaterObjectNames), value);
  }

  /// <summary>
  /// The Moonraker objects to subscribe to for temperature updates. Derived from
  /// <see cref="HeaterObjectNames"/> so every discovered heater is reported.
  ///
  /// A machine configured before the mapping existed has no recorded names, so fall back to the
  /// single-extruder plus heated-bed objects rather than subscribing to nothing.
  /// </summary>
  [JsonIgnore]
  internal IReadOnlyCollection<string> HeaterSubscriptionObjects =>
    HeaterObjectNames.Count > 0
      ? HeaterObjectNames.Values.Distinct().ToList()
      : Tools.Any(t => t.Name == "bed")
        ? ["extruder", "heater_bed"]
        : ["extruder"];

  [JsonIgnore]
  internal Uri? WebSocketUri
  {
    get
    {
      // Url is normally populated by the configuration provider, but a machine that has not been
      // reconfigured since (or a test fixture that only sets IpAddress) still has to connect, so
      // resolve the endpoint from the address when the cached URL is missing or unusable.
      var wsUrl = MoonrakerEndpoint.TryBuildWebSocketUrl(Url) ?? MoonrakerEndpoint.TryBuildWebSocketUrl(MoonrakerEndpoint.TryBuildHttpUrl(IpAddress));
      if (wsUrl is null || !Uri.TryCreate(wsUrl, UriKind.Absolute, out var uri))
        return null;

      return uri;
    }
  }
}
