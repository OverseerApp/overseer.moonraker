using System.Text.Json.Serialization;

namespace Overseer.Moonraker.Models;

public class CameraListResponse
{
  [JsonPropertyName("result")]
  public CameraListResult? Result { get; set; }
}
