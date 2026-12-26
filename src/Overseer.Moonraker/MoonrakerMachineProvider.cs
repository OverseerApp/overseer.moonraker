using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Timers;
using Newtonsoft.Json.Linq;
using Overseer.Server.Integration;
using Overseer.Server.Integration.Machines;
using Timer = System.Timers.Timer;

namespace Overseer.Moonraker;

/// <summary>
/// Talks to Moonraker's JSON-RPC websocket and reports printer status.
///
/// One instance per configured machine. All timers and sockets are torn down by
/// <see cref="StopAsync"/>, and no member is <c>async void</c> that can leak an exception into the host.
/// </summary>
public sealed class MoonrakerMachineProvider(IPluginLogger log, Func<HttpClient>? httpClientFactory = null) : IMachineProvider
{
  readonly IPluginLogger _log = log;
  readonly SemaphoreSlim _connectionSemaphore = new(1, 1);

  // ClientWebSocket allows only one outstanding SendAsync, so message-id allocation and the send
  // itself are serialized together.
  readonly SemaphoreSlim _sendGate = new(1, 1);

  MoonrakerMachine? _machine;
  Timer? _timer;
  HttpClient? _httpClient;
  ClientWebSocket? _webSocket;
  CancellationTokenSource? _cancellationTokenSource;
  Task _connectionTask = Task.CompletedTask;

  // Guards _connectionTask and the "a loop is already running" flag so a timer reconnect cannot
  // overwrite the task StopAsync needs to await.
  readonly object _connectionLock = new();
  bool _connectionRunning;
  IMachineStatusSink? _sink;

  // Owns deduplication, delivery order, and retry. Selecting a heartbeat status and then publishing it
  // without a single gate let a tick capture an online status and be overtaken by the offline
  // transition, so the sink received Offline followed by Idle/Operational for a printer that had
  // disconnected.
  MachineStatusPublisher? _publisher;

  // Cancelled by StopAsync only, so a sink applying backpressure can be released during shutdown rather
  // than only when the socket drops.
  CancellationTokenSource? _lifetimeCts;
  CancellationToken LifetimeToken => _lifetimeCts?.Token ?? CancellationToken.None;

  long? _connectionId;
  int _messageId;
  bool _stopped = true;

  public string MachineType => "Moonraker";

  public ValueTask PauseJobAsync(CancellationToken cancellationToken = default) => SendMessage("printer.print.pause", new { }, cancellationToken);

  public ValueTask ResumeJobAsync(CancellationToken cancellationToken = default) => SendMessage("printer.print.resume", new { }, cancellationToken);

  public ValueTask CancelJobAsync(CancellationToken cancellationToken = default) => SendMessage("printer.print.cancel", new { }, cancellationToken);

  public async ValueTask StartAsync(Machine machine, int intervalMs, IMachineStatusSink sink, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(machine);
    ArgumentNullException.ThrowIfNull(sink);

    await StopAsync(cancellationToken);
    cancellationToken.ThrowIfCancellationRequested();

    _machine = machine as MoonrakerMachine ?? new MoonrakerMachine(machine);
    _sink = sink;

    _lifetimeCts?.Cancel();
    _lifetimeCts?.Dispose();
    _lifetimeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

    // Fresh publisher per session so a restart does not suppress its first status as a duplicate of the
    // previous session's last one. The lazy selector drops a publication racing teardown, but on its own
    // it cannot retire this publisher: StartAsync overwrites _sink and clears _stopped, so a callback
    // dispatched before StopAsync would resolve the *new* session's sink and deliver stale state into a
    // live machine. The session token makes this publisher permanently dead once its session is cancelled.
    var publisher = new MachineStatusPublisher(() => _stopped ? null : _sink, LifetimeToken, machine.Id, _log);
    _publisher = publisher;

    StopTimer();
    _timer = new Timer(intervalMs) { AutoReset = true };
    // Bind the tick to this session's publisher rather than letting it read the field when it runs: a
    // tick already in flight when StopAsync returns would otherwise act on the replacement session.
    _timer.Elapsed += (_, _) => OnTimerElapsed(publisher);
    _timer.Start();

    _stopped = false;
    lock (_connectionLock)
    {
      _connectionRunning = true;
      _connectionTask = TrackedConnectAsync(publisher);
    }
  }

  public async ValueTask StopAsync(CancellationToken cancellationToken = default)
  {
    if (_stopped)
      return;

    _stopped = true;
    StopTimer();

    // Cancel both tokens before awaiting the loop: the connection token ends the receive loop, and the
    // lifetime token releases any publication the loop is suspended on.
    _lifetimeCts?.Cancel();

    if (_cancellationTokenSource is not null)
    {
      await _cancellationTokenSource.CancelAsync();
    }

    if (_webSocket is { State: WebSocketState.Open or WebSocketState.CloseReceived })
    {
      try
      {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await _webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Stopping", timeout.Token);
      }
      catch (Exception ex)
      {
        _log.Warn($"Failed to gracefully close WebSocket: {ex.Message}");
      }
    }

    // Await the receive loop and anything it was publishing before releasing its resources; a
    // publication still suspended on the sink would otherwise outlive shutdown and keep the
    // connection semaphore held, blocking an immediate restart.
    Task connectionTask;
    lock (_connectionLock)
    {
      connectionTask = _connectionTask;
    }

    try
    {
      await connectionTask;
    }
    catch (OperationCanceledException)
    {
    }
    catch (Exception ex)
    {
      _log.Error("Moonraker connection loop did not stop cleanly", ex);
    }
    finally
    {
      lock (_connectionLock)
      {
        _connectionTask = Task.CompletedTask;
      }
    }

    // Belt and braces: drain anything a publication started outside the loop left behind before the sink
    // is dropped. Bounded, because a sink that ignores cancellation must not stall a monitoring restart.
    if (_publisher is not null)
    {
      using var drainTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
      try
      {
        await _publisher.DrainAsync(drainTimeout.Token);
      }
      catch (OperationCanceledException)
      {
        _log.Warn("Timed out waiting for Moonraker status publications to finish");
      }
    }

    _webSocket?.Dispose();
    _webSocket = null;
    _httpClient?.Dispose();
    _httpClient = null;
    _cancellationTokenSource?.Dispose();
    _cancellationTokenSource = null;
    _publisher = null;
    _sink = null;
    _lifetimeCts?.Dispose();
    _lifetimeCts = null;
  }

  public async ValueTask DisposeAsync() => await StopAsync();

  void StopTimer()
  {
    if (_timer is null)
      return;

    // Disposing is enough to stop the callback: the handler is a closure over this session's publisher,
    // so there is no method group to subtract, and a disposed timer raises no further ticks.
    _timer.Dispose();
    _timer = null;
  }

  async void OnTimerElapsed(MachineStatusPublisher publisher)
  {
    try
    {
      // A tick that lands after this session was retired must not act on whatever session replaced it.
      if (publisher.IsSessionDead)
        return;

      var isConnected = _webSocket is { State: WebSocketState.Open };

      // Retry a status the sink never accepted, regardless of socket state. A failed Offline is exactly
      // the case where no newer status will arrive on its own, so without this the host keeps showing
      // the printer as online for the whole outage.
      if (publisher.NeedsRetry)
      {
        await publisher.RepublishAsync(LifetimeToken);
      }
      else if (isConnected
        && publisher.LastPublished is { State: not MachineState.Offline }
        // Paced from the last status the sink actually accepted, not from the last notification
        // received. PublishAsync suppresses a status equal to the last one delivered, so frequent
        // ignored notifications (system_stats is subscribed but unmapped) would keep postponing the
        // refresh forever and a connected idle printer would look offline.
        && QuietLongEnough(publisher))
      {
        // Periodically re-emit while connected, as the polling contract requires for real-time
        // providers. Refresh bypasses duplicate suppression, which would otherwise drop it.
        await publisher.RefreshAsync(LifetimeToken);
      }

      if (_webSocket == null || _webSocket.State != WebSocketState.Open)
      {
        // Track the reconnect so StopAsync can await it too. Only start one loop at a time so a
        // second tick cannot overwrite the task shutdown is waiting on.
        Task connectionTask;
        lock (_connectionLock)
        {
          if (_connectionRunning)
            return;

          _connectionRunning = true;
          connectionTask = TrackedConnectAsync(publisher);
          _connectionTask = connectionTask;
        }

        await connectionTask;
      }
    }
    catch (Exception ex)
    {
      // This callback is the one place an exception could still escape into the host, so swallow it
      // and let the next tick retry.
      _log.Error("Moonraker timer tick failed", ex);
    }
  }

  async Task TrackedConnectAsync(MachineStatusPublisher publisher)
  {
    try
    {
      await Connect(publisher);
    }
    finally
    {
      lock (_connectionLock)
      {
        _connectionRunning = false;
      }
    }
  }

  async Task Connect(MachineStatusPublisher publisher)
  {
    if (_machine is null || _stopped)
      return;

    if (!await _connectionSemaphore.WaitAsync(0))
      return;

    try
    {
      if (_webSocket != null && _webSocket.State == WebSocketState.Open)
        return;

      _cancellationTokenSource?.Cancel();
      _cancellationTokenSource = new CancellationTokenSource();

      _webSocket?.Dispose();
      _webSocket = new ClientWebSocket();

      var webSocketUri = _machine?.WebSocketUri;
      if (webSocketUri == null)
        return;

      _httpClient ??= httpClientFactory?.Invoke();
      if (_httpClient is not null)
        await _webSocket.ConnectAsync(webSocketUri, _httpClient, _cancellationTokenSource.Token);
      else
        await _webSocket.ConnectAsync(webSocketUri, _cancellationTokenSource.Token);

      _log.Info($"Connected to Moonraker at {webSocketUri}");
      await OnConnected();
      await ReceiveLoop(publisher);

      if (!_stopped)
        await PublishOfflineAsync(publisher);
    }
    catch (Exception ex)
    {
      _webSocket?.Dispose();
      _webSocket = null;

      if (!_stopped)
      {
        _log.Error("WebSocket connection failed", ex);
        await PublishOfflineAsync(publisher);
      }
    }
    finally
    {
      _connectionSemaphore.Release();
    }
  }

  async Task PublishOfflineAsync(MachineStatusPublisher publisher)
  {
    if (_machine is null || publisher.IsSessionDead)
      return;

    // Drain first so a status captured before the disconnect cannot be delivered after Offline. Bounded,
    // because this runs from the connection loop and a stuck sink must not wedge teardown.
    using (var drainTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
    {
      try
      {
        await publisher.DrainAsync(drainTimeout.Token);
      }
      catch (OperationCanceledException)
      {
      }
    }

    await publisher.PublishOfflineAsync(LifetimeToken);
  }

  async Task OnConnected()
  {
    _messageId = 0;
    _connectionId = null;

    // The handshake is not a user-initiated control call, so a failure here is logged and the
    // reconnect loop retries rather than surfacing an error.
    await TrySend(
      "server.connection.identify",
      new
      {
        client_name = "Overseer",
        version = GetType().Assembly.GetName().Version?.ToString() ?? "1.0.0",
        url = "https://github.com/overseerapp/overseer",
        type = "other",
      }
    );

    // Moonraker only reports subscribed objects, so every heater discovered during configuration
    // must be listed here or its temperature never arrives.
    var objects = new Dictionary<string, object?>
    {
      ["print_stats"] = null,
      ["pause_resume"] = null,
      ["display_status"] = null,
      ["heaters"] = null,
      ["system_stats"] = null,
      ["toolhead"] = null,
    };

    foreach (var heaterObject in _machine?.HeaterSubscriptionObjects ?? [])
    {
      objects[heaterObject] = null;
    }

    await TrySend("printer.objects.subscribe", new { objects });
  }

  /// <summary>
  /// Sends a request for the provider's own bookkeeping, swallowing failures so the reconnect loop
  /// can retry instead of tearing the connection down.
  /// </summary>
  async Task TrySend(string method, object @params)
  {
    try
    {
      await SendMessage(method, @params);
    }
    catch (Exception ex)
    {
      _log.Warn($"Failed to send {method}: {ex.Message}");
    }
  }

  async Task ReceiveLoop(MachineStatusPublisher publisher)
  {
    while (_cancellationTokenSource?.IsCancellationRequested == false)
    {
      if (_webSocket == null || _webSocket.State != WebSocketState.Open)
        break;

      var buffer = new byte[4096];
      using var ms = new MemoryStream();
      WebSocketReceiveResult receiveResult;
      do
      {
        receiveResult = await _webSocket.ReceiveAsync(new ArraySegment<byte>(buffer), _cancellationTokenSource.Token);
        if (receiveResult.MessageType == WebSocketMessageType.Close)
          return;
        ms.Write(buffer, 0, receiveResult.Count);
      } while (!receiveResult.EndOfMessage);

      var messageText = Encoding.UTF8.GetString(ms.ToArray());
      await HandleIncomingMessage(messageText, publisher);
    }
  }

  async Task HandleIncomingMessage(string messageText, MachineStatusPublisher publisher)
  {
    if (string.IsNullOrWhiteSpace(messageText))
      return;

    var message = JObject.Parse(messageText);
    if (message == null)
      return;

    // A control call can answer with a scalar such as "ok", so only inspect object-shaped results.
    if (message["result"] is JObject result)
    {
      if (result["connection_id"] != null)
      {
        _connectionId = result["connection_id"]!.Value<long>();
        return;
      }

      if (result["status"] is JObject status)
      {
        await ProcessStatusUpdate(status, publisher);
        return;
      }
    }

    // Only status notifications carry a status payload in params; other notifications (such as
    // notify_gcode_response) carry strings and must not be treated as status updates.
    if (message["method"]?.Value<string>() == "notify_status_update" && message["params"] is JArray arr && arr.Count > 0)
    {
      if (arr[0] is JObject statusUpdate)
      {
        await ProcessStatusUpdate(statusUpdate, publisher);
      }
    }
  }

  // Reproduces the pre-mapping naming scheme for machines configured without HeaterObjectNames:
  // "heater_bed" for the bed, and extruder / extruder1 / ... for the remaining heaters in the order
  // they were discovered.
  static Dictionary<int, string> BuildFallbackObjectNames(IEnumerable<MachineTool> heaterTools)
  {
    var names = new Dictionary<int, string>();
    var extruderCount = 0;

    foreach (var tool in heaterTools)
    {
      if (tool.Name == "bed")
      {
        names[tool.Index] = "heater_bed";
        continue;
      }

      names[tool.Index] = extruderCount == 0 ? "extruder" : $"extruder{extruderCount}";
      extruderCount++;
    }

    return names;
  }

  async Task ProcessStatusUpdate(JObject update, MachineStatusPublisher publisher)
  {
    if (_machine is null)
      return;

    MachineState? nextState = null;
    var printStats = update["print_stats"];
    if (printStats != null && printStats["state"] != null)
    {
      var stateStr = printStats["state"]!.ToString();
      nextState = stateStr switch
      {
        "printing" => MachineState.Operational,
        "paused" => MachineState.Paused,
        _ => MachineState.Idle,
      };
    }

    // The most recent status this provider produced, used to carry forward values Moonraker omits from
    // a partial update. LastRequested rather than LastPublished: a status still waiting on the sink is
    // still the best knowledge available about the printer.
    var lastStatus = publisher.LastRequested;

    var nextStatus = new MachineStatus { MachineId = _machine.Id, State = nextState ?? lastStatus?.State ?? MachineState.Idle };

    // Read each heater from the Moonraker object recorded for it. Reconstructing names from the
    // tool's position assigns nozzle readings to the wrong tool when objects are discovered out of
    // order or a heater_generic is present.
    var heaterObjectNames = _machine.HeaterObjectNames;
    var heaterTools = _machine.Tools.Where(x => x.ToolType == MachineToolType.Heater).ToList();

    // A machine configured before the mapping existed has no recorded names. Its indices came from
    // the order available_heaters were listed in, so number the non-bed heaters in that same list
    // order; deriving the name from the index would look for extruder1 on a single-nozzle machine
    // whose nozzle happened to be listed second.
    var fallbackObjectNames = heaterObjectNames.Count > 0 ? [] : BuildFallbackObjectNames(heaterTools);

    foreach (var heaterTool in heaterTools)
    {
      var objectName =
        heaterObjectNames.TryGetValue(heaterTool.Index, out var recorded)
          ? recorded
          : fallbackObjectNames.TryGetValue(heaterTool.Index, out var fallback)
            ? fallback
            : "extruder";

      var current = update[objectName];
      if (current is not null)
      {
        var last = lastStatus?.Temperatures.GetValueOrDefault(heaterTool.Index);
        nextStatus.Temperatures[heaterTool.Index] = new MachineTemperatureStatus
        {
          HeaterIndex = heaterTool.Index,
          Actual = current["temperature"]?.Value<float>() ?? last?.Actual ?? 0,
          Target = current["target"]?.Value<float>() ?? last?.Target ?? 0,
        };
      }
      else if (lastStatus?.Temperatures.TryGetValue(heaterTool.Index, out var previous) == true)
      {
        nextStatus.Temperatures[heaterTool.Index] = previous;
      }
    }

    if (nextStatus.State != MachineState.Idle)
    {
      var elapsed = printStats?["total_duration"]?.Value<int>() ?? lastStatus?.ElapsedJobTime ?? 0;
      var progress = update["display_status"]?["progress"] != null
        ? update["display_status"]!["progress"]!.Value<float>() * 100
        : lastStatus?.Progress ?? 0;

      var estimated = progress > 0 ? (int)((elapsed / (progress / 100.0f)) - elapsed) : lastStatus?.EstimatedTimeRemaining ?? 0;

      nextStatus = nextStatus with
      {
        ElapsedJobTime = elapsed,
        Progress = progress,
        EstimatedTimeRemaining = estimated,
      };
    }

    // Lifetime token, not the connection's: the connection token is cancelled on every disconnect, which
    // would abandon a status that still needs delivering and would not help shutdown at all.
    await publisher.PublishAsync(nextStatus, LifetimeToken);
  }

  /// <summary>
  /// True when nothing has reached the sink for a full polling interval, so a keep-alive is due.
  /// Never delivered counts as quiet: the first status must go out immediately.
  ///
  /// Paced from the monotonic <see cref="MachineStatusPublisher.TimeSinceLastDelivery"/> so a backward
  /// clock adjustment cannot stall the keep-alive and make a connected idle machine look offline.
  /// </summary>
  bool QuietLongEnough(MachineStatusPublisher publisher) =>
    publisher.TimeSinceLastDelivery is not { } elapsed
      || elapsed >= TimeSpan.FromMilliseconds(_timer?.Interval ?? 0);

  /// <summary>
  /// Sends a JSON-RPC request. Failures and caller cancellation are propagated so a control
  /// operation is never reported as successful when its command did not reach the printer.
  /// </summary>
  async ValueTask SendMessage(string method, object @params, CancellationToken cancellationToken = default)
  {
    var webSocket = _webSocket;
    if (webSocket is null || webSocket.State != WebSocketState.Open)
      throw new InvalidOperationException($"{MachineType} is not connected; {method} was not sent.");

    await _sendGate.WaitAsync(cancellationToken);
    try
    {
      // Allocate the id inside the gate so concurrent sends cannot reuse one.
      var message = new
      {
        jsonrpc = "2.0",
        id = ++_messageId,
        method,
        @params,
      };
      var json = JsonSerializer.Serialize(message);
      var buffer = Encoding.UTF8.GetBytes(json);
      await webSocket.SendAsync(new ArraySegment<byte>(buffer), WebSocketMessageType.Text, true, cancellationToken);
    }
    catch (OperationCanceledException)
    {
      // The caller cancelled the operation, not the provider; report it rather than success.
      throw;
    }
    catch (Exception ex)
    {
      // The receive loop or timer handles reconnection, but the caller must learn that its command
      // did not reach the printer.
      _log.Error($"Failed to send message: {method}", ex);
      throw new InvalidOperationException($"Failed to send {method}.", ex);
    }
    finally
    {
      _sendGate.Release();
    }
  }
}
