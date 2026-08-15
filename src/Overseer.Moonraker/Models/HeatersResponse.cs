using System.Text.Json.Serialization;

namespace Overseer.Moonraker.Models;

public class HeatersResponse
{
  [JsonPropertyName("result")]
  public HeatersResult? Result { get; set; }
}
