using Overseer.Server.Integration.Machines;

namespace Overseer.Moonraker.IntegrationTests;

/// <summary>
/// Collects statuses published by a provider so tests can await them, replacing the old
/// <c>StatusUpdated</c> event.
/// </summary>
sealed class CollectingStatusSink() : IMachineStatusSink
{
  readonly TaskCompletionSource<MachineStatus> _first = new(TaskCreationOptions.RunContinuationsAsynchronously);

  public MachineStatus? Latest { get; private set; }

  public ValueTask PublishAsync(MachineStatus status, CancellationToken cancellationToken = default)
  {
    Latest = status;
    _first.TrySetResult(status);
    return ValueTask.CompletedTask;
  }

  public async Task<MachineStatus> WaitForStatusAsync(TimeSpan timeout)
  {
    var completed = await Task.WhenAny(_first.Task, Task.Delay(timeout));
    if (completed != _first.Task)
      throw new TimeoutException("Timed out waiting for status update.");

    return await _first.Task;
  }
}
