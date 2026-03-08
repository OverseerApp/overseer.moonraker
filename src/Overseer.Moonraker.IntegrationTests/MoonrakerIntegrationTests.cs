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
    var tcs = new TaskCompletionSource<MachineStatus>();

    provider.StatusUpdated += (s, e) =>
    {
      tcs.TrySetResult(e.Status);
    };

    provider.Start(1000, machine);

    var delayTask = Task.Delay(TimeSpan.FromSeconds(15));
    var completedTask = await Task.WhenAny(tcs.Task, delayTask);

    provider.Stop();

    if (completedTask == delayTask)
    {
      throw new TimeoutException("Timed out waiting for status update.");
    }

    return await tcs.Task;
  }

  [Fact]
  public async Task TestIdleState()
  {
    // Setup: Moonraker printer should be connected but not printing.
    var machine = CreateMachine();
    var provider = new MoonrakerMachineProvider();

    var status = await GetStatusAsync(provider, machine);

    Assert.Equal(MachineState.Idle, status.State);
  }

  [Fact]
  public async Task TestPrintingState()
  {
    // Setup: Moonraker printer should be actively printing a job.
    var machine = CreateMachine();
    var provider = new MoonrakerMachineProvider();

    var status = await GetStatusAsync(provider, machine);

    Assert.Equal(MachineState.Operational, status.State);
  }
}
