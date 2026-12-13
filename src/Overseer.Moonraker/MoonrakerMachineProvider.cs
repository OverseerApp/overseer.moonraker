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
public sealed class MoonrakerMachineProvider(IPluginLogger log) : IMachineProvider
{
  readonly IPluginLogger _log = log;
  readonly SemaphoreSlim _statusSemaphore = new(1, 1);
  readonly SemaphoreSlim _connectionSemaphore = new(1, 1);

  MoonrakerMachine? _machine;
  Timer? _timer;
  ClientWebSocket? _webSocket;
  CancellationTokenSource? _cancellationTokenSource;
  IMachineStatusSink? _sink;
  MachineStatus? _lastStatus;
  DateTime? _lastStatusUpdate;
  long? _connectionId;
  int _messageId;
  bool _stopped = true;

  public string MachineType => "Moonraker";

  public ValueTask PauseJobAsync(CancellationToken cancellationToken = default) => SendMessage("printer.print.pause", new { }, cancellationToken);

  public ValueTask ResumeJobAsync(CancellationToken cancellationToken = default) => SendMessage("printer.print.resume", new { }, cancellationToken);

  public ValueTask CancelJobAsync(CancellationToken cancellationToken = default) => SendMessage("printer.print.cancel", new { }, cancellationToken);

  public ValueTask StartAsync(Machine machine, int intervalMs, IMachineStatusSink sink, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(machine);
    ArgumentNullException.ThrowIfNull(sink);

    _machine = machine as MoonrakerMachine ?? new MoonrakerMachine(machine);
    _sink = sink;

    StopTimer();
    _timer = new Timer(intervalMs) { AutoReset = true };
    _timer.Elapsed += OnTimerElapsed;
    _timer.Start();

    _stopped = false;
    _ = Connect();

    return ValueTask.CompletedTask;
  }

  public async ValueTask StopAsync(CancellationToken cancellationToken = default)
  {
    if (_stopped)
      return;

    _stopped = true;
    StopTimer();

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

    _webSocket?.Dispose();
    _webSocket = null;
    _cancellationTokenSource?.Dispose();
    _cancellationTokenSource = null;
    _sink = null;
  }

  public async ValueTask DisposeAsync() => await StopAsync();

  void StopTimer()
  {
    if (_timer is null)
      return;

    _timer.Elapsed -= OnTimerElapsed;
    _timer.Dispose();
    _timer = null;
  }

  async void OnTimerElapsed(object? sender, ElapsedEventArgs e)
  {
    try
    {
      bool shouldResend = false;
      MachineStatus? statusToResend = null;

      await _statusSemaphore.WaitAsync();
      try
      {
        if (
          _lastStatus != null
          && _lastStatusUpdate.HasValue
          && DateTime.UtcNow.Subtract(_lastStatusUpdate.Value).TotalMilliseconds > (_timer?.Interval ?? 0)
        )
        {
          shouldResend = true;
          statusToResend = _lastStatus;
        }
      }
      finally
      {
        _statusSemaphore.Release();
      }

      if (shouldResend && statusToResend != null)
      {
        await PublishAsync(statusToResend);
      }

      if (_webSocket == null || _webSocket.State != WebSocketState.Open)
      {
        await Connect();
      }
    }
    catch (Exception ex)
    {
      // This callback is the one place an exception could still escape into the host, so swallow it
      // and let the next tick retry.
      _log.Error("Moonraker timer tick failed", ex);
    }
  }

  async Task Connect()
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

      await _webSocket.ConnectAsync(webSocketUri, _cancellationTokenSource.Token);
      _log.Info($"Connected to Moonraker at {webSocketUri}");
      await OnConnected();
      await ReceiveLoop();
    }
    catch (Exception ex)
    {
      if (!_stopped)
        _log.Error("WebSocket connection failed", ex);

      _webSocket?.Dispose();
      _webSocket = null;
    }
    finally
    {
      _connectionSemaphore.Release();
    }
  }

  async Task OnConnected()
  {
    _messageId = 0;
    _connectionId = null;

    await SendMessage(
      "server.connection.identify",
      new
      {
        client_name = "Overseer",
        version = GetType().Assembly.GetName().Version?.ToString() ?? "1.0.0",
        url = "https://github.com/overseerapp/overseer",
        type = "other",
      }
    );
    await SendMessage(
      "printer.objects.subscribe",
      new
      {
        objects = new
        {
          print_stats = (object?)null,
          pause_resume = (object?)null,
          display_status = (object?)null,
          heaters = (object?)null,
          heater_bed = (object?)null,
          system_stats = (object?)null,
          toolhead = (object?)null,
          extruder = (object?)null,
        },
      }
    );
  }

  async Task ReceiveLoop()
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
          break;
        ms.Write(buffer, 0, receiveResult.Count);
      } while (!receiveResult.EndOfMessage);

      var messageText = Encoding.UTF8.GetString(ms.ToArray());
      await HandleIncomingMessage(messageText);
    }
  }

  async Task HandleIncomingMessage(string messageText)
  {
    if (string.IsNullOrWhiteSpace(messageText))
      return;

    var message = JObject.Parse(messageText);
    if (message == null)
      return;

    if (message["result"]?["connection_id"] != null)
    {
      _connectionId = message["result"]!["connection_id"]!.Value<long>();
    }
    else
    {
      if (message["result"]?["status"] != null)
      {
        await ProcessStatusUpdate((JObject)message["result"]!["status"]!);
      }
      else if (message["params"] is JArray arr && arr.Count > 0)
      {
        await ProcessStatusUpdate((JObject)arr[0]);
      }
    }
  }

  async Task ProcessStatusUpdate(JObject update)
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

    var nextStatus = new MachineStatus { MachineId = _machine.Id, State = nextState ?? _lastStatus?.State ?? MachineState.Idle };

    var bedTool = _machine.Tools.FirstOrDefault(x => x.ToolType == MachineToolType.Heater && x.Name == "bed");
    var currentBedTemp = update["heater_bed"];
    if (bedTool is not null && currentBedTemp != null)
    {
      var lastBedTemp = _lastStatus?.Temperatures.GetValueOrDefault(bedTool.Index);
      nextStatus.Temperatures[bedTool.Index] = new MachineTemperatureStatus
      {
        HeaterIndex = bedTool.Index,
        Actual = currentBedTemp["temperature"]?.Value<float>() ?? lastBedTemp?.Actual ?? 0,
        Target = currentBedTemp["target"]?.Value<float>() ?? lastBedTemp?.Target ?? 0,
      };
    }
    else if (bedTool is not null && _lastStatus?.Temperatures.TryGetValue(bedTool.Index, out var bedTemp) == true)
    {
      nextStatus.Temperatures[bedTool.Index] = bedTemp;
    }

    var heaterTools = _machine.Tools.Where(x => x.ToolType == MachineToolType.Heater && x.Name != "bed").ToList();
    for (int i = 0; i < heaterTools.Count; i++)
    {
      var heaterTool = heaterTools[i];
      var suffix = i == 0 ? string.Empty : i.ToString();
      var extruderKey = $"extruder{suffix}";
      var currentExtruderTemp = update[extruderKey];
      if (currentExtruderTemp is not null)
      {
        var lastExtruderTemp = _lastStatus?.Temperatures.GetValueOrDefault(heaterTool.Index);
        nextStatus.Temperatures[heaterTool.Index] = new MachineTemperatureStatus
        {
          HeaterIndex = heaterTool.Index,
          Actual = currentExtruderTemp["temperature"]?.Value<float>() ?? lastExtruderTemp?.Actual ?? 0,
          Target = currentExtruderTemp["target"]?.Value<float>() ?? lastExtruderTemp?.Target ?? 0,
        };
      }
      else if (_lastStatus?.Temperatures.TryGetValue(heaterTool.Index, out var heaterTemp) == true)
      {
        nextStatus.Temperatures[heaterTool.Index] = heaterTemp;
      }
    }

    if (nextStatus.State != MachineState.Idle)
    {
      var elapsed = printStats?["total_duration"]?.Value<int>() ?? _lastStatus?.ElapsedJobTime ?? 0;
      var progress = update["display_status"]?["progress"] != null
        ? update["display_status"]!["progress"]!.Value<float>() * 100
        : _lastStatus?.Progress ?? 0;

      var estimated = progress > 0 ? (int)((elapsed / (progress / 100.0f)) - elapsed) : _lastStatus?.EstimatedTimeRemaining ?? 0;

      nextStatus = nextStatus with
      {
        ElapsedJobTime = elapsed,
        Progress = progress,
        EstimatedTimeRemaining = estimated,
      };
    }

    await _statusSemaphore.WaitAsync();
    try
    {
      if (_lastStatus is not null && _lastStatus.Equals(nextStatus))
        return;

      _lastStatus = nextStatus;
      _lastStatusUpdate = DateTime.UtcNow;
    }
    finally
    {
      _statusSemaphore.Release();
    }

    await PublishAsync(nextStatus);
  }

  async Task PublishAsync(MachineStatus status)
  {
    var sink = _sink;
    if (sink is null)
      return;

    try
    {
      await sink.PublishAsync(status);
    }
    catch
    {
      // A failed publish must not break the receive loop; the next tick re-emits.
    }
  }

  async ValueTask SendMessage(string method, object @params, CancellationToken cancellationToken = default)
  {
    if (_webSocket == null)
      return;

    if (_cancellationTokenSource is null || _cancellationTokenSource.IsCancellationRequested)
      return;

    try
    {
      var message = new
      {
        jsonrpc = "2.0",
        id = ++_messageId,
        method,
        @params,
      };
      var json = JsonSerializer.Serialize(message);
      var buffer = Encoding.UTF8.GetBytes(json);
      await _webSocket.SendAsync(new ArraySegment<byte>(buffer), WebSocketMessageType.Text, true, cancellationToken);
    }
    catch (Exception ex)
    {
      // The receive loop or timer handles reconnection.
      _log.Error($"Failed to send message: {method}", ex);
    }
  }
}
