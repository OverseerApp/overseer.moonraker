using System.Text.Json.Serialization;

namespace Overseer.Moonraker.Models;

public class HeatersData
{
  [JsonPropertyName("available_heaters")]
  public List<string>? AvailableHeaters { get; set; }

  [JsonPropertyName("available_sensors")]
  public List<string>? AvailableSensors { get; set; }

  [JsonPropertyName("available_monitors")]
  public List<string>? AvailableMonitors { get; set; }
}
