using Serilog;
using Serilog.Events;
using ScreenSync.Core;

namespace ScreenSync.App.Services;

// Aggregate noisy stall/interruption samples: diagnostics must not become a
// second frame stream or recreate the performance problem we are investigating.
internal sealed class TelemetryDiagnostics(ILogger log, Func<long> clock)
{
    private long _issues, _nextWarning, _lastIssueAt, _nextDebug;
    private bool _episode;
    private string? _runKey, _car;
    private int? _minimumRpm, _maximumRpm;

    public void Issue(string reason, int? rawRpm = null, int? maxRpm = null, int? rawGear = null, int? status = null)
    {
        long now = clock();
        _episode = true; _issues++; _lastIssueAt = now;
        if (rawRpm is { } rpm) { _minimumRpm = Math.Min(_minimumRpm ?? rpm, rpm); _maximumRpm = Math.Max(_maximumRpm ?? rpm, rpm); }
        if (now < _nextWarning) return;
        log.Warning("Telemetry anomalies: {IssueCount} since last report; reason {Reason}; raw RPM range {MinimumRpm}..{MaximumRpm}; reported max {MaxRpm}; raw gear {RawGear}; game status {GameStatus}",
            _issues, reason, _minimumRpm, _maximumRpm, maxRpm, rawGear, status);
        _issues = 0; _minimumRpm = _maximumRpm = null; _nextWarning = now + 10000;
    }

    public void Observe(TelemetryRead read, RacingGame game)
    {
        long now = clock();
        if (_runKey != read.RunKey)
        {
            if (!string.IsNullOrEmpty(_runKey)) log.Information("Game telemetry source disconnected");
            _runKey = read.RunKey; _car = null;
            if (read.GamePresent) log.Information("Game telemetry source detected: {Game}", game);
        }
        if (read.Frame is { } frame)
        {
            if (_car != frame.Car) { _car = frame.Car; log.Information("Telemetry car selected: {Game} / {Car}; max RPM {MaxRpm}", frame.Game, frame.Car, frame.MaxRpm); }
            if (log.IsEnabled(LogEventLevel.Debug) && now >= _nextDebug)
            {
                _nextDebug = now + 1000;
                log.Debug("Telemetry sample: {Game} / {Car}; RPM {Rpm}; gear {Gear}; live {Live}; driver flag {DriverFlag}; global flag {GlobalFlag}; yellow sectors {YellowSectors}",
                    frame.Game, frame.Car, frame.Rpm, frame.Gear, frame.Live, frame.DriverFlag, frame.GlobalFlag, frame.YellowSectors);
            }
        }
        if (_episode && now - _lastIssueAt >= 1000)
        {
            log.Information("Telemetry anomaly episode ended; {AdditionalIssueCount} additional anomalies; raw RPM range {MinimumRpm}..{MaximumRpm}", _issues, _minimumRpm, _maximumRpm);
            _episode = false; _issues = 0; _minimumRpm = _maximumRpm = null;
        }
    }
}
