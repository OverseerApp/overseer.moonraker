using Microsoft.Extensions.DependencyInjection;
using Overseer.Server.Integration;
using Overseer.Server.Integration.Machines;

namespace Overseer.Moonraker;

public class MoonrakerPluginConfiguration : IPluginConfiguration
{
  public void ConfigureServices(IServiceCollection services)
  {
    services.AddHttpClient();
    services.AddTransient<IMachineConfigurationProvider<MoonrakerMachine>, MoonrakerMachineConfigurationProvider>();
    services.AddTransient<IMachineProvider<MoonrakerMachine>, MoonrakerMachineProvider>();
  }
}
