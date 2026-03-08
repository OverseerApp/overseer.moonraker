using System.Text.Json.Serialization;

namespace Overseer.Moonraker.Models;

public class HeatersStatus
{
  [JsonPropertyName("heaters")]
  public HeatersData? Heaters { get; set; }
}
