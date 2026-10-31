using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Json;

namespace ScreenSync.App.Services;

public static class AppLogging
{
    public const string SeqEndpoint = "https://logging.steinjonker.nl";
    public const string ApiKeyVariable = "SCREENSYNC_SEQ_API_KEY";
    public static string DataFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScreenSync");
    public static string ApiKeyPath => Path.Combine(DataFolder, "seq-api-key.bin");
    public static string LogFolder => Path.Combine(DataFolder, "logs");
    private static int _stopped;

    public static bool Initialize()
    {
        try
        {
            string? key = null;
            bool keyReadFailed = false;
            try { key = LoadApiKey(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException) { keyReadFailed = true; }
            var level = Enum.TryParse<LogEventLevel>(Environment.GetEnvironmentVariable("SCREENSYNC_LOG_LEVEL"), true, out var configured) && Enum.IsDefined(configured)
                ? configured : LogEventLevel.Information;
            Log.Logger = CreateLogger(LogFolder, key, level);
            Log.Information("ScreenSync started; Seq ingestion {SeqEnabled}; minimum level {MinimumLevel}", !string.IsNullOrWhiteSpace(key), level);
            if (keyReadFailed) Log.Warning("Could not read the protected Seq key; run tools/Set-SeqApiKey.ps1 again. Local logging remains enabled");
            else if (string.IsNullOrWhiteSpace(key)) Log.Warning("Seq ingestion is disabled until an API key is configured; run tools/Set-SeqApiKey.ps1. Local logging remains enabled");
            return !string.IsNullOrWhiteSpace(key);
        }
        catch (Exception ex)
        {
            // Diagnostics must never prevent lighting from starting, even if the
            // log directory is unavailable or logger configuration fails.
            Trace.WriteLine($"ScreenSync logging initialization failed: {ex.GetType().Name}");
            return false;
        }
    }

    internal static Logger CreateLogger(string folder, string? apiKey, LogEventLevel minimumLevel = LogEventLevel.Information, HttpMessageHandler? handler = null)
    {
        var config = new LoggerConfiguration().MinimumLevel.Is(minimumLevel)
            .Enrich.WithProperty("Application", "ScreenSync")
            .Enrich.WithProperty("Version", typeof(AppLogging).Assembly.GetName().Version?.ToString())
            .Enrich.WithProperty("SessionId", Guid.NewGuid().ToString("N"))
            .WriteTo.Async(sink => sink.File(new JsonFormatter(renderMessage: true), Path.Combine(folder, "screensync-.jsonl"),
                rollingInterval: RollingInterval.Day, fileSizeLimitBytes: 10 * 1024 * 1024, rollOnFileSizeLimit: true,
                retainedFileCountLimit: 7, shared: true), bufferSize: 1024, blockWhenFull: false);
        if (!string.IsNullOrWhiteSpace(apiKey))
            config.WriteTo.Seq(SeqEndpoint, apiKey: apiKey, batchPostingLimit: 100, period: TimeSpan.FromSeconds(2),
                queueSizeLimit: 1024, eventBodyLimitBytes: 64 * 1024, messageHandler: handler);
        return config.CreateLogger();
    }

    private static string? LoadApiKey()
    {
        string? key = Environment.GetEnvironmentVariable(ApiKeyVariable);
        if (string.IsNullOrWhiteSpace(key)) key = Environment.GetEnvironmentVariable(ApiKeyVariable, EnvironmentVariableTarget.User);
        if (!string.IsNullOrWhiteSpace(key)) return key.Trim();
        if (!File.Exists(ApiKeyPath)) return null;
        byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(ApiKeyPath), null, DataProtectionScope.CurrentUser);
        try { return Encoding.UTF8.GetString(plain).Trim(); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public static async Task ShutdownAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
        Log.Information("ScreenSync shutting down");
        try
        {
            // A slow/offline log server must not hold application shutdown open.
            await Task.Run(async () => await Log.CloseAndFlushAsync()).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch (Exception ex) { Trace.WriteLine($"ScreenSync log flush did not complete: {ex.GetType().Name}"); }
    }
}
