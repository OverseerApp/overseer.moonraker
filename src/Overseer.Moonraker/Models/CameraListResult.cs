using System.Text.Json.Serialization;

namespace Overseer.Moonraker.Models;

public class CameraListResult
{
  [JsonPropertyName("webcams")]
  public List<Webcam>? Webcams { get; set; }
}
