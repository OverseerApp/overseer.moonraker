using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Timers;
using Newtonsoft.Json.Linq;
using Overseer.Server.Integration.Machines;
using Timer = System.Timers.Timer;

namespace Overseer.Moonraker;

public sealed class MoonrakerMachineProvider : IMachineProvider<MoonrakerMachine>
{
  public event EventHandler<MachineStatusEventArgs>? StatusUpdated;

  MoonrakerMachine? _machine;
  Timer? _timer;
  ClientWebSocket? _webSocket;
  CancellationTokenSource? _cancellationTokenSource;
  MachineStatus? _lastStatus;
  DateTime? _lastStatusUpdate;
  long? _connectionId;
  int _messageId = 0;
  readonly SemaphoreSlim _statusSemaphore = new(1, 1);
  readonly SemaphoreSlim _connectionSemaphore = new(1, 1);

  public Task PauseJob()
  {
    return SendMessage("printer.print.pause", new { });
  }

  public Task ResumeJob()
  {
    return SendMessage("printer.print.resume", new { });
  }

  public Task CancelJob()
  {
    return SendMessage("printer.print.cancel", new { });
  }

  public void Start<TMachine>(int interval, TMachine machine)
    where TMachine : Machine, new()
  {
    _machine = machine as MoonrakerMachine ?? new MoonrakerMachine(machine);

    _timer?.Dispose();
    _timer = new Timer(interval);
    _timer.Elapsed += OnTimerElapsed;
    _timer.AutoReset = true;
    _timer.Start();

    Task.Run(Connect);
  }

  public async void Stop()
  {
    _timer?.Dispose();
    _timer = null;
    _cancellationTokenSource?.Cancel();

    if (_webSocket is { State: WebSocketState.Open or WebSocketState.CloseReceived })
    {
      try
      {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await _webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Stopping", timeout.Token);
      }
      catch
      {
        // Ignore errors during graceful close
      }
    }

    _webSocket?.Dispose();
    _webSocket = null;
    _cancellationTokenSource?.Dispose();
    _cancellationTokenSource = null;
  }

  async void OnTimerElapsed(object? sender, ElapsedEventArgs e)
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
      StatusUpdated?.Invoke(this, new MachineStatusEventArgs(statusToResend));
    }

    if (_webSocket == null || _webSocket.State != WebSocketState.Open)
    {
      await Connect();
    }
  }

  async Task Connect()
  {
    if (_machine is null)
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
      await OnConnected();
      await ReceiveLoop();
    }
    catch
    {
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

    var nextStatus = new MachineStatus { MachineId = _machine!.Id, State = nextState ?? _lastStatus?.State ?? MachineState.Idle };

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
      nextStatus.ElapsedJobTime = printStats?["total_duration"]?.Value<int>() ?? _lastStatus?.ElapsedJobTime ?? 0;

      if (update["display_status"]?["progress"] != null)
      {
        nextStatus.Progress = update["display_status"]!["progress"]!.Value<float>() * 100;
      }
      else
      {
        nextStatus.Progress = _lastStatus?.Progress ?? 0;
      }

      if (nextStatus.Progress > 0)
      {
        nextStatus.EstimatedTimeRemaining = (int)((nextStatus.ElapsedJobTime / (nextStatus.Progress / 100.0f)) - nextStatus.ElapsedJobTime);
      }
      else
      {
        nextStatus.EstimatedTimeRemaining = _lastStatus?.EstimatedTimeRemaining ?? 0;
      }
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

    StatusUpdated?.Invoke(this, new MachineStatusEventArgs(nextStatus));
  }

  async Task SendMessage(string method, object @params)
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
      await _webSocket.SendAsync(new ArraySegment<byte>(buffer), WebSocketMessageType.Text, true, _cancellationTokenSource.Token);
    }
    catch
    {
      // Ignore send errors; the receive loop or timer will handle reconnection
    }
  }
}
