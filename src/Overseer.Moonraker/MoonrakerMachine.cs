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

  [JsonIgnore]
  internal Uri? WebSocketUri
  {
    get
    {
      if (string.IsNullOrWhiteSpace(IpAddress))
        return null;

      return new UriBuilder(IpAddress) { Scheme = "ws", Path = "websocket" }.Uri;
    }
  }
}
