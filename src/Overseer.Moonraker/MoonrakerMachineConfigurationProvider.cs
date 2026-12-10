using System.Net;
using System.Net.Http.Json;
using Overseer.Moonraker.Models;
using Overseer.Server.Integration.Common;
using Overseer.Server.Integration.Machines;

namespace Overseer.Moonraker;

public class MoonrakerMachineConfigurationProvider(HttpClient client) : IMachineConfigurationProvider
{
  public string MachineType => "Moonraker";

  public async Task<Machine> ConfigureAsync(Machine machine, CancellationToken cancellationToken = default)
  {
    var updatedMachine = new MoonrakerMachine(machine);

    if (string.IsNullOrWhiteSpace(updatedMachine.IpAddress))
    {
      throw new OverseerException("invalid_request");
    }

    if (!IPAddress.TryParse(updatedMachine.IpAddress, out var _))
    {
      throw new OverseerException("invalid_request");
    }

    var urlBuilder = new UriBuilder(updatedMachine.IpAddress) { Scheme = "http" };
    if (urlBuilder.Port == -1)
    {
      urlBuilder.Port = 7125;
    }

    updatedMachine.Url = urlBuilder.ToString();

    // Detect extruders and heaters
    var tools = new List<MachineTool>();
    var objectsUri = new UriBuilder(updatedMachine.Url) { Path = "printer/objects/list" }.Uri;
    var printerObjectList = await client.GetFromJsonAsync<PrinterObjectListResponse>(objectsUri, cancellationToken);
    var extruderObjects = printerObjectList?.Result?.Objects.Where(x => x.StartsWith("extruder"));
    if (extruderObjects != null)
    {
      foreach (var x in extruderObjects)
      {
        var index = x == "extruder" ? 0 : int.Parse(x.Replace("extruder", string.Empty));
        tools.Add(new MachineTool(MachineToolType.Extruder, index));
      }
    }

    var heatersUri = new UriBuilder(updatedMachine.Url) { Path = "printer/objects/query", Query = "heaters" }.Uri;
    var heaters = await client.GetFromJsonAsync<HeatersResponse>(heatersUri, cancellationToken);
    var availableHeaters = heaters?.Result?.Status?.Heaters?.AvailableHeaters;
    if (availableHeaters is not null)
    {
      foreach (var heater in availableHeaters)
      {
        var index = availableHeaters.IndexOf(heater);
        if (heater == "heater_bed")
        {
          tools.Add(new MachineTool(MachineToolType.Heater, index, "bed"));
        }
        else
        {
          tools.Add(new MachineTool(MachineToolType.Heater, index));
        }
      }
    }

    if (tools.Count != 0)
    {
      updatedMachine.Tools = tools;
    }

    // Detect webcams
    var camerasUri = new UriBuilder(updatedMachine.Url) { Path = "server/webcams/list" }.Uri;
    var cameras = await client.GetFromJsonAsync<CameraListResponse>(camerasUri, cancellationToken);
    if (cameras?.Result?.Webcams?.Count > 0)
    {
      // If this is an update, and a webcam in the list is already selected, keep it
      if (!cameras.Result.Webcams.Any(x => updatedMachine.WebcamUrl?.EndsWith(x.StreamUrl ?? string.Empty) == true))
      {
        var firstCamera = cameras.Result.Webcams.First();
        updatedMachine.WebcamUrl = new Uri(new Uri(updatedMachine.Url), firstCamera.StreamUrl).ToString();
        updatedMachine.WebcamOrientation = MachineWebcamOrientation.Default;
      }

      // Always update the list of available cameras.
      // Multiple cameras are supported; if the first one isn't the main camera, allow the user to select another one.
      updatedMachine.AvailableWebcams = cameras
        .Result.Webcams.Where(x => !string.IsNullOrWhiteSpace(x.Name) && !string.IsNullOrWhiteSpace(x.StreamUrl))
        .ToDictionary(x => x.Name!, x => new Uri(new Uri(updatedMachine.Url), x.StreamUrl).ToString());
    }

    return updatedMachine;
  }
}
