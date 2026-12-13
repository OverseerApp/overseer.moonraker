using Overseer.Server.Integration.Machines;

namespace Overseer.Moonraker.IntegrationTests;

public class MoonrakerIntegrationTests
{
  private MoonrakerMachine CreateMachine()
  {
    var ipAddress = Environment.GetEnvironmentVariable("MOONRAKER_IP_ADDRESS");

    if (string.IsNullOrEmpty(ipAddress))
    {
      throw new InvalidOperationException("MOONRAKER_IP_ADDRESS environment variable is not set.");
    }

    return new MoonrakerMachine
    {
      Id = 1,
      Name = "Test Moonraker",
      IpAddress = ipAddress,
    };
  }

  private static async Task<MachineStatus> GetStatusAsync(MoonrakerMachineProvider provider, MoonrakerMachine machine)
  {
    var sink = new CollectingStatusSink();

    await provider.StartAsync(machine, 1000, sink);

    MachineStatus status;
    try
    {
      status = await sink.WaitForStatusAsync(TimeSpan.FromSeconds(15));
    }
    finally
    {
      await provider.StopAsync();
    }

    return status;
  }

  [StateScenarioFact("idle")]
  public async Task TestIdleState()
  {
    // Setup: Moonraker printer should be connected but not printing.
    var machine = CreateMachine();
    var provider = new MoonrakerMachineProvider(NullPluginLogger.Instance);

    var status = await GetStatusAsync(provider, machine);

    Assert.Equal(MachineState.Idle, status.State);
  }

  [StateScenarioFact("printing")]
  public async Task TestPrintingState()
  {
    // Setup: Moonraker printer should be actively printing a job.
    var machine = CreateMachine();
    var provider = new MoonrakerMachineProvider(NullPluginLogger.Instance);

    var status = await GetStatusAsync(provider, machine);

    Assert.Equal(MachineState.Operational, status.State);
  }
}
