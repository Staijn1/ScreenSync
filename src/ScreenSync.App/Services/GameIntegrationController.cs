using ScreenSync.Core;
using Serilog;

namespace ScreenSync.App.Services;

public sealed record GameIntegrationReport(string State, string Message, string Device, TelemetryFrame? Frame, Rgb[] Preview, bool Enabled, bool Busy, bool RestorePending, bool Testing);

// Runs on the WPF dispatcher. Network operations are asynchronous; only this
// controller sends integration frames, so connect/start/restore cannot race each other.
public sealed class GameIntegrationController : IDisposable
{
    private readonly ITelemetrySource _source;
    private readonly Func<string, CancellationToken, Task<IWledOutput>> _connect;
    private CancellationTokenSource _lifetime = new();
    private IWledOutput? _device;
    private GameIntegrationSettings _settings;
    private readonly Action<GameIntegrationReport> _report;
    private bool _manual, _suppressed, _busy, _testing, _disposed, _stopping, _sending;
    private string _runKey = "", _error = "", _message = "Connect your integration WLED to get started.";
    private TelemetryRead _read = new("", false, null, "Waiting for game");
    private Rgb[] _leds = new Rgb[120];
    private long _testAt, _healthAt, _reportAt;
    private Task? _loop;
    private readonly ILogger _log = Log.ForContext<GameIntegrationController>().ForContext("Output", "GameIntegration");
    private string? _loggedState;
    private string CurrentState => _error.Length > 0 ? "ERROR" : _sending && _device?.HasSavedState == true ? "LIVE" : Wanted || _testing ? "WAITING" : "OFF";
    public GameIntegrationController(GameIntegrationSettings settings, Action<GameIntegrationReport> report)
        : this(settings, report, new GameTelemetry(), async (host, token) => await WledDevice.ConnectAsync(host, token, "GameIntegration")) { }
    internal GameIntegrationController(GameIntegrationSettings settings, Action<GameIntegrationReport> report, ITelemetrySource source, Func<string, CancellationToken, Task<IWledOutput>> connect)
    { _settings = settings; _report = report; _source = source; _connect = connect; }
    public void Update(GameIntegrationSettings settings) => _settings = settings;
    public void StartMonitoring()
    {
        if (_loop is { IsCompleted: false }) return;
        if (_lifetime.IsCancellationRequested) { _lifetime.Dispose(); _lifetime = new(); }
        _stopping = false; _loop = MonitorAsync();
    }
    private bool Wanted => !_stopping && (_manual || (_settings.AutoStart && _read.GamePresent && !_suppressed));
    public bool RestorePending => _device?.HasSavedState == true && _error.Length > 0;
    public bool Busy => _busy;

    public void Start() { if (_disposed || _stopping || RestorePending || _testing) return; _log.Information("Output start requested"); _manual = true; _suppressed = false; _error = ""; Publish(); }
    public void Stop() { _log.Information("Output stop requested; LED test active {Testing}", _testing); _manual = false; _suppressed = true; _testing = false; Publish(); }
    public void Test() { if (_disposed || _stopping || RestorePending || _busy || Wanted) return; _log.Information("LED test requested"); _error = ""; _testing = true; _testAt = Environment.TickCount64; Publish(); }

    public async Task ConnectAsync()
    {
        if (_busy || _stopping || _testing || Wanted || _device?.HasSavedState == true) return;
        _busy = true; _error = ""; Publish();
        try { await ConnectDeviceAsync(); _message = "Connected. Previous WLED state is unchanged."; }
        catch (Exception ex) { _log.Error(ex, "WLED connection failed"); _error = ex.Message; }
        finally { _busy = false; Publish(); }
    }
    private async Task ConnectDeviceAsync()
    {
        _device?.Dispose(); _device = null;
        _device = await _connect(_settings.Host, _lifetime.Token);
        if (_device.LedCount < 2) { _device.Dispose(); _device = null; throw new InvalidOperationException("Split integration output needs at least two LEDs."); }
        _leds = new Rgb[_device.LedCount];
    }
    public void AddressChanged()
    {
        if (_busy || Wanted || _testing || _device?.HasSavedState == true) return;
        _device?.Dispose(); _device = null; _error = ""; _message = "Address changed. Connect to verify the integration device."; Publish();
    }
    public async Task RetryRestoreAsync()
    {
        if (_busy) return;
        _busy = true; Publish();
        try { if (_device is not null) await _device.RestoreAsync(); _error = ""; _message = "Previous integration WLED state restored."; }
        catch (Exception ex) { _log.Error(ex, "WLED restoration retry failed"); _error = $"Restoration pending: {ex.Message}"; }
        finally { _busy = false; Publish(); }
    }

    private async Task MonitorAsync()
    {
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                if (!_busy)
                {
                    await StepAsync();
                }
                if (Environment.TickCount64 >= _reportAt) { _reportAt = Environment.TickCount64 + 200; Publish(); }
                await Task.Delay(33, _lifetime.Token);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        finally
        {
            _sending = false;
            _busy = true;
            try { if (_device is not null) await _device.RestoreAsync(); }
            catch (Exception ex) { _log.Error(ex, "WLED shutdown restoration failed"); _error = $"Restoration pending: {ex.Message}"; }
            finally { _busy = false; Publish(); }
        }
    }
    internal async Task StepAsync()
    {
        _busy = true;
        try { await TickAsync(); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _log.Error(ex, "Game integration stopped after an output failure");
            _sending = false;
            _error = ex.Message; _manual = false; _suppressed = true; _testing = false;
            try { if (_device is not null) await _device.RestoreAsync(); }
            catch (Exception restore) { _log.Error(restore, "WLED restoration failed after output failure"); _error += $" Restoration pending: {restore.Message}"; }
        }
        finally { _busy = false; LogState(); }
    }
    private async Task TickAsync()
    {
        _read = _source.Read(_settings.Game);
        if (_read.RunKey != _runKey) { _runKey = _read.RunKey; _suppressed = false; }
        if (_error.Length > 0) return;
        var frame = _read.Frame;
        double testSeconds = (Environment.TickCount64 - _testAt) / 1000.0;
        if (_testing && testSeconds >= 23) { _testing = false; _log.Information("LED test completed"); }
        if (_testing)
        {
            var flags = Enum.GetValues<RaceFlag>();
            var flag = testSeconds < 3 ? RaceFlag.None : flags[Math.Min(flags.Length - 1, 1 + (int)(testSeconds - 3) / 2)];
            frame = new(RacingGame.AssettoCorsa, "LED test", (int)(5000 + (Math.Sin(testSeconds * 2) + 1) * 2500), 10000, 3, true, flag);
        }
        bool active = _testing || (Wanted && frame?.Live == true);
        if (!active)
        {
            _sending = false;
            if (_device?.HasSavedState == true) await _device.RestoreAsync();
            Array.Clear(_leds);
            _message = Wanted ? _read.Message : "Game Integration stopped. Ambient Lighting is controlled independently.";
            return;
        }
        if (_device is null) await ConnectDeviceAsync();
        if (!_device!.HasSavedState)
        {
            await _device.BeginAsync(_lifetime.Token);
            _healthAt = Environment.TickCount64 + 5000;
        }
        if (Environment.TickCount64 >= _healthAt)
        {
            await _device.CheckConnectionAsync(_lifetime.Token);
            _healthAt = Environment.TickCount64 + 5000;
        }
        TelemetryRenderer.Render(frame!, _settings, _leds, Environment.TickCount64 / 1000.0);
        _device.Send(_leds);
        _sending = true;
        _message = _testing ? "LED test — Stop ends the test and restores WLED." : _read.Message;
    }
    private void Publish()
    {
        LogState();
        _report(Snapshot());
    }
    private void LogState()
    {
        string state = CurrentState;
        if (_loggedState == state) return;
        _log.Information("Output state changed from {PreviousState} to {State}; testing {Testing}; reason {Reason}", _loggedState, state, _testing, _error.Length > 0 ? _error : _message);
        _loggedState = state;
    }
    internal GameIntegrationReport Snapshot()
    {
        string state = CurrentState;
        return new(state, _error.Length > 0 ? _error : _message, _device is null ? "WLED · disconnected" : $"{_device.Name} · {_device.LedCount:N0} LEDs",
            _read.Frame, (Rgb[])_leds.Clone(), Wanted, _busy, RestorePending, _testing);
    }
    public async Task<bool> ShutdownAsync()
    {
        _stopping = true;
        _manual = false; _suppressed = true; _testing = false;
        while (_busy) await Task.Delay(25);
        _lifetime.Cancel();
        if (_loop is not null) await _loop;
        // An explicit connection/retry action can still be completing while closing.
        while (_busy) await Task.Delay(25);
        if (_device?.HasSavedState == true) await RetryRestoreAsync();
        return _device?.HasSavedState != true;
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true; _lifetime.Cancel(); _source.Dispose(); _device?.Dispose(); _lifetime.Dispose();
    }
}
