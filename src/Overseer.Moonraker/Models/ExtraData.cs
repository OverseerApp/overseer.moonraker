using System.Text.Json.Serialization;

namespace Overseer.Moonraker.Models;

public class ExtraData
{
  [JsonPropertyName("hideFps")]
  public bool? HideFps { get; set; }

  [JsonPropertyName("nozzleCrosshair")]
  public bool? NozzleCrosshair { get; set; }
}
