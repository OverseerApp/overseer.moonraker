using Overseer.Server.Integration;
using Overseer.Server.Integration.Machines;

namespace Overseer.Moonraker;

/// <summary>
/// Entry point for the Moonraker plugin. Overseer creates one instance per plugin load and asks it
/// for providers; there is no dependency injection container to register into.
/// </summary>
public sealed class MoonrakerPlugin : IOverseerPlugin
{
  IPluginContext _context = null!;

  public PluginDescriptor Initialize(IPluginContext context)
  {
    _context = context;
    return new PluginDescriptor(
      "overseer.moonraker",
      "Moonraker",
      typeof(MoonrakerPlugin).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
      PluginCapabilities.MachineProvider
    );
  }

  public ValueTask StartAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

  public ValueTask StopAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

  public IReadOnlyList<MachineTypeDescriptor> GetMachineTypes() => MachineTypeDescriptorBuilder.FromAssembly(GetType().Assembly);

  public IMachineProvider? CreateProvider(string machineType) => machineType == "Moonraker" ? new MoonrakerMachineProvider(_context.Logs) : null;

  public IMachineConfigurationProvider? CreateConfigurationProvider(string machineType) =>
    machineType == "Moonraker" ? new MoonrakerMachineConfigurationProvider(_context.CreateHttpClient()) : null;

  public async ValueTask DisposeAsync() => await ValueTask.CompletedTask;
}
