using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace ScreenSync.App.Services;

public sealed record MusicSyncSettings
{
    public string Host { get; init; } = "";
    public string AudioOutputId { get; init; } = "";
    public int Preset { get; init; }
    public int Port { get; init; } = 11988;
    public MusicGainMode GainMode { get; init; }
    public float Gain { get; init; } = 1;
    public int Squelch { get; init; } = 10;
}

public enum MusicGainMode { Manual, Normal, Vivid, Lazy }

internal sealed record PlaybackOutput(string Id, string Name)
{
    public override string ToString() => Name;
}

internal static class MusicSync
{
    internal static PlaybackOutput[] PlaybackOutputs()
    {
        using var devices = new MMDeviceEnumerator();
        var outputs = new List<PlaybackOutput> { new("", "Default Windows playback device") };
        foreach (var endpoint in devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            using (endpoint)
                outputs.Add(new(endpoint.ID, endpoint.FriendlyName));
        }
        return outputs.ToArray();
    }

    internal static async Task StreamAsync(WledDevice device, MusicSyncSettings settings, Action started,
        Action<byte[]> reportSpectrum, CancellationToken token, Func<MusicSyncSettings>? readSettings = null,
        Action<string, string, Exception>? playbackRejected = null)
    {
        using var devices = new MMDeviceEnumerator();
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        token.ThrowIfCancellationRequested();
        var playback = OpenPlayback(devices, settings);
        try
        {
            var packet = new byte[AudioSyncAnalysis.PacketSize];
            long nextHealth = Environment.TickCount64 + 5000;
            long nextPreview = 0;
            bool streaming = false;
            byte sequence = 0;
            string requestedOutput = settings.AudioOutputId;
            string activeOutput = requestedOutput;
            var destination = new IPEndPoint(device.Address, settings.Port);
            var tuning = settings;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var latest = readSettings?.Invoke() ?? settings;
                if (latest.AudioOutputId != requestedOutput)
                {
                    requestedOutput = latest.AudioOutputId;
                    if (requestedOutput != activeOutput)
                    {
                        try
                        {
                            var replacement = OpenPlayback(devices, latest);
                            var previous = playback;
                            playback = replacement;
                            activeOutput = requestedOutput;
                            previous.Dispose();
                        }
                        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException or IOException)
                        {
                            playbackRejected?.Invoke(requestedOutput, activeOutput, ex);
                        }
                    }
                }
                if (playback.Stopped.IsCompleted)
                    throw new IOException("Windows playback capture stopped.", await playback.Stopped);

                if (latest.Port != destination.Port)
                    destination = new(device.Address, latest.Port);
                if (latest.Gain != tuning.Gain || latest.GainMode != tuning.GainMode || latest.Squelch != tuning.Squelch)
                {
                    playback.Analysis.UpdateTuning(latest);
                    tuning = latest;
                }

                playback.Analysis.WritePacket(packet);
                packet[17] = ++sequence;
                await udp.SendAsync(packet.AsMemory(), destination, token);
                if (!streaming)
                {
                    streaming = true;
                    started();
                }
                if (Environment.TickCount64 >= nextPreview)
                {
                    nextPreview = Environment.TickCount64 + 50;
                    reportSpectrum(packet.AsSpan(AudioSyncAnalysis.BandOffset, AudioSyncAnalysis.BandCount).ToArray());
                }
                if (Environment.TickCount64 >= nextHealth)
                {
                    await device.CheckConnectionAsync(token);
                    nextHealth = Environment.TickCount64 + 5000;
                }
                await Task.Delay(20, token);
            }
        }
        finally { playback.Dispose(); }
    }

    private static PlaybackSession OpenPlayback(MMDeviceEnumerator devices, MusicSyncSettings settings)
    {
        using var endpoint = string.IsNullOrEmpty(settings.AudioOutputId)
            ? devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
            : devices.GetDevice(settings.AudioOutputId);
        var capture = new PlaybackCapture(endpoint);
        try
        {
            var mix = capture.WaveFormat;
            capture.WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(mix.SampleRate, mix.Channels);
            var analysis = new AudioSyncAnalysis(mix.SampleRate, settings: settings);
            var stopped = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            capture.DataAvailable += (_, data) => analysis.Add(MemoryMarshal.Cast<byte, float>(data.Buffer.AsSpan(0, data.BytesRecorded)), mix.Channels);
            capture.RecordingStopped += (_, result) => stopped.TrySetResult(result.Exception);
            capture.StartRecording();
            return new(capture, analysis, stopped.Task);
        }
        catch
        {
            capture.Dispose();
            throw;
        }
    }

    private sealed record PlaybackSession(PlaybackCapture Capture, AudioSyncAnalysis Analysis, Task<Exception?> Stopped) : IDisposable
    {
        public void Dispose() => Capture.Dispose();
    }

    private sealed class PlaybackCapture(MMDevice endpoint) : WasapiCapture(endpoint, useEventSync: true, audioBufferMillisecondsLength: 20)
    {
        protected override AudioClientStreamFlags GetAudioClientStreamFlags() =>
            base.GetAudioClientStreamFlags() | AudioClientStreamFlags.Loopback;
    }
}
