using System.Globalization;
using System.Net.Http.Json;
using Overseer.Moonraker.Models;
using Overseer.Server.Integration.Common;
using Overseer.Server.Integration.Machines;

namespace Overseer.Moonraker;

public class MoonrakerMachineConfigurationProvider : IMachineConfigurationProvider
{
  readonly Func<HttpClient> _httpClientFactory;
  readonly bool _ownsClient;

  public MoonrakerMachineConfigurationProvider(Func<HttpClient> httpClientFactory)
  {
    _httpClientFactory = httpClientFactory;
    _ownsClient = true;
  }

  public MoonrakerMachineConfigurationProvider(HttpClient client)
  {
    _httpClientFactory = () => client;
    _ownsClient = false;
  }

  public string MachineType => "Moonraker";

  public async Task<Machine> ConfigureAsync(Machine machine, CancellationToken cancellationToken = default)
  {
    var client = _httpClientFactory();
    try
    {
      return await ConfigureCoreAsync(client, machine, cancellationToken);
    }
    finally
    {
      if (_ownsClient)
        client.Dispose();
    }
  }

  async Task<Machine> ConfigureCoreAsync(HttpClient client, Machine machine, CancellationToken cancellationToken)
  {
    var updatedMachine = new MoonrakerMachine(machine);

    if (string.IsNullOrWhiteSpace(updatedMachine.IpAddress))
    {
      throw new OverseerException("invalid_request");
    }

    // Accept a bare address, an address with a port (e.g. "192.168.1.100:7125") or a full
    // reverse-proxy URL, and resolve one endpoint that both the API and the websocket use.
    var apiUrl = MoonrakerEndpoint.TryBuildHttpUrl(updatedMachine.IpAddress);
    if (apiUrl is null)
    {
      throw new OverseerException("invalid_request");
    }

    // Machine.Url holds the printer's web interface address: Overseer links to it and resolves
    // relative webcam paths against it. The API endpoint is derived from the configured address at
    // each use and is not stored.
    var webUrl = MoonrakerEndpoint.TryBuildWebUrl(updatedMachine.IpAddress);
    if (webUrl is null)
    {
      throw new OverseerException("invalid_request");
    }

    updatedMachine.Url = webUrl;

    var tools = new List<MachineTool>();
    var heaterObjectNames = new Dictionary<int, string>();

    // Detect extruders. Klipper also exposes objects such as "extruder_stepper <name>", which are
    // not heaters, so only "extruder" and numerically suffixed extruders are accepted.
    var objectsUri = MoonrakerEndpoint.BuildApiUri(apiUrl, "printer/objects/list");
    var printerObjectList = await client.GetFromJsonAsync<PrinterObjectListResponse>(objectsUri, cancellationToken);
    var extruderObjects = printerObjectList?.Result?.Objects.Select(x => x.Trim()).Where(x => x.StartsWith("extruder"));
    if (extruderObjects != null)
    {
      foreach (var x in extruderObjects)
      {
        var suffix = x.Substring("extruder".Length);
        var index = suffix.Length == 0 ? 0 : int.TryParse(suffix, out var parsed) ? parsed : -1;
        if (index < 0)
          continue;

        tools.Add(new MachineTool(MachineToolType.Extruder, index));
      }
    }

    // Detect heaters, keeping each object's name so temperature lookups do not depend on list order.
    var heatersUri = MoonrakerEndpoint.BuildApiUri(apiUrl, "printer/objects/query?heaters");
    var heaters = await client.GetFromJsonAsync<HeatersResponse>(heatersUri, cancellationToken);
    var availableHeaters = heaters?.Result?.Status?.Heaters?.AvailableHeaters;
    if (availableHeaters is not null)
    {
      var extruderIndices = tools.Where(t => t.ToolType == MachineToolType.Extruder).Select(t => t.Index).ToHashSet();
      var nextHeaterIndex = 0;

      foreach (var heater in availableHeaters.Select(x => x.Trim()).Where(x => x.Length > 0).Distinct())
      {
        // An extruder heater shares its index with the matching extruder tool; everything else
        // (heater_bed, heater_generic, ...) gets its own index.
        int index;
        var isNumberedExtruder = heater.StartsWith("extruder", StringComparison.Ordinal);
        var extruderSuffix = isNumberedExtruder ? heater["extruder".Length..] : string.Empty;
        isNumberedExtruder = isNumberedExtruder && (extruderSuffix.Length == 0 || int.TryParse(extruderSuffix, out _));

        if (isNumberedExtruder)
        {
          index = extruderSuffix.Length == 0 ? 0 : int.Parse(extruderSuffix, CultureInfo.InvariantCulture);
        }
        else
        {
          while (extruderIndices.Contains(nextHeaterIndex))
            nextHeaterIndex++;

          index = nextHeaterIndex++;
        }

        tools.Add(heater == "heater_bed" ? new MachineTool(MachineToolType.Heater, index, "bed") : new MachineTool(MachineToolType.Heater, index));
        heaterObjectNames[index] = heater;
      }
    }

    if (tools.Count != 0)
    {
      updatedMachine.Tools = tools;
    }

    if (heaterObjectNames.Count != 0)
    {
      updatedMachine.HeaterObjectNames = heaterObjectNames;
    }

    // Detect webcams
    var camerasUri = MoonrakerEndpoint.BuildApiUri(apiUrl, "server/webcams/list");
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
