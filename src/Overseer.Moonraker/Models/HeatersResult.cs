using System.Text.Json.Serialization;

namespace Overseer.Moonraker.Models;

public class HeatersResult
{
  [JsonPropertyName("eventtime")]
  public double EventTime { get; set; }

  [JsonPropertyName("status")]
  public HeatersStatus? Status { get; set; }
}
