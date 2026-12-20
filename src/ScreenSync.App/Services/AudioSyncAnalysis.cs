using System.Buffers.Binary;
using NAudio.Dsp;

namespace ScreenSync.App.Services;

// Implements the Sound Sync behavior of WLED App v8.1.0-beta.1 using NAudio's FFT
// and the Windows playback mix as input.
internal sealed class AudioSyncAnalysis
{
    internal const int PacketSize = 44, BandOffset = 18, BandCount = 16;
    private const int FftOrder = 10, SampleCount = 1 << FftOrder;
    private static readonly int[] Edges = [43, 86, 129, 216, 301, 430, 560, 818, 1120, 1421, 1895, 2412, 3015, 3704, 4479, 7106, 9259];
    private static readonly float[] Pink = [1.70f, 1.71f, 1.73f, 1.78f, 1.68f, 1.56f, 1.55f, 1.63f, 1.79f, 1.62f, 1.80f, 2.06f, 2.47f, 3.35f, 6.83f, 9.55f];
    private static readonly float[] Window = Enumerable.Range(0, SampleCount)
        .Select(index => (float)FastFourierTransform.HannWindow(index, SampleCount)).ToArray();

    private readonly object _gate = new();
    private readonly Func<long> _clock;
    private readonly float _binHz, _filterCoefficient;
    private readonly int _sampleRate;
    private (float Target, float PeakDecay, float Slow, float Fast)? _agc;
    private float _squelch, _manualGain;
    private readonly float[] _recent = new float[SampleCount], _magnitudes = new float[SampleCount / 2 + 1], _bands = new float[BandCount];
    private readonly int[] _edgeBins;
    private readonly Complex[] _fft = new Complex[SampleCount];
    private float _previousInput, _previousHighPass, _filtered, _rawPeak, _gainedPeak, _level, _averageBeat;
    private float _gain = 3, _peakEnvelope;
    private long? _lastCapture, _lastFrame;
    private bool _hasBeatAverage;
    private int _next, _sampleCount;
    private byte _sequence;

    internal AudioSyncAnalysis(int sampleRate, Func<long>? clock = null, MusicSyncSettings? settings = null)
    {
        settings ??= new();
        _clock = clock ?? (() => Environment.TickCount64);
        _sampleRate = sampleRate;
        _binHz = (float)sampleRate / SampleCount;
        _filterCoefficient = MathF.Exp(-2 * MathF.PI * 55 / sampleRate);
        _edgeBins = Edges.Select(frequency => Math.Clamp((int)(frequency / _binHz + 0.5f), 1, SampleCount / 2)).ToArray();
        UpdateTuning(settings);
    }

    internal void UpdateTuning(MusicSyncSettings settings)
    {
        lock (_gate)
        {
            _squelch = settings.Squelch * 0.0005f;
            _manualGain = settings.Gain * 3;
            if (_agc is null && settings.GainMode != MusicGainMode.Manual)
            {
                _gain = Math.Clamp(_manualGain, 0.1f, 90);
                _peakEnvelope = 0;
            }
            _agc = settings.GainMode switch
            {
                MusicGainMode.Normal => (0.60f, 4, 3, 0.20f),
                MusicGainMode.Vivid => (0.65f, 1.5f, 1.2f, 0.12f),
                MusicGainMode.Lazy => (0.55f, 8, 6, 0.35f),
                _ => null
            };
        }
    }

    internal void Add(ReadOnlySpan<float> samples, int channels)
    {
        int frames = samples.Length / channels;
        if (frames == 0) return;
        lock (_gate)
        {
            for (int first = 0; first < frames; first += 256)
            {
                int count = Math.Min(256, frames - first);
                float chunkPeak = 0;
                float gain = _agc.HasValue ? _gain : _manualGain;
                for (int frame = first; frame < first + count; frame++)
                {
                    float mono = 0;
                    foreach (float sample in samples.Slice(frame * channels, channels))
                    {
                        if (float.IsFinite(sample)) mono += Math.Clamp(sample, -1, 1);
                    }
                    mono /= channels;
                    float highPass = _filterCoefficient * (_previousHighPass + mono - _previousInput);
                    _filtered = _filterCoefficient * (_filtered + highPass - _previousHighPass);
                    _previousInput = mono;
                    _previousHighPass = highPass;
                    chunkPeak = Math.Max(chunkPeak, Math.Abs(_filtered));
                    float adjusted = Math.Clamp(_filtered * gain, -1, 1);
                    _gainedPeak = Math.Max(_gainedPeak, Math.Abs(adjusted));
                    _recent[_next] = adjusted;
                    _next = (_next + 1) % SampleCount;
                }
                _rawPeak = Math.Max(_rawPeak, chunkPeak);
                if (_agc is { } profile) AdvanceGain(chunkPeak, (float)count / _sampleRate, profile);
            }
            _sampleCount = Math.Min(SampleCount, _sampleCount + frames);
            _lastCapture = _clock();
        }
    }

    private void AdvanceGain(float peak, float seconds, (float Target, float PeakDecay, float Slow, float Fast) profile)
    {
        float decayed = _peakEnvelope * MathF.Exp(-seconds / profile.PeakDecay);
        float noiseFloor = Math.Max(0.0001f, _squelch);
        if (peak < noiseFloor)
        {
            _peakEnvelope = decayed;
            return;
        }
        _peakEnvelope = _peakEnvelope < noiseFloor ? peak
            : peak > _peakEnvelope || _peakEnvelope * _gain > 1.25f ? (_peakEnvelope + peak) / 2
            : decayed;
        float desired = Math.Clamp(profile.Target / _peakEnvelope, 0.1f, 90);
        float outputPeak = peak * _gain;
        float speed = outputPeak < noiseFloor + 0.12f || outputPeak > 0.9f ? profile.Fast : profile.Slow;
        float retention = MathF.Exp(-seconds / speed);
        _gain = _gain * retention + desired * (1 - retention);
    }

    internal void WritePacket(Span<byte> packet)
    {
        packet.Clear();
        "00002"u8.CopyTo(packet);
        packet[17] = ++_sequence;

        long now = _clock();
        float elapsedFrames = Math.Clamp((now - (_lastFrame ?? now - 20)) / 20f, 0.25f, 6);
        _lastFrame = now;
        float peak;
        lock (_gate)
        {
            // WASAPI can stop delivering buffers when playback goes silent.
            if (now - _lastCapture >= 150)
            {
                _lastCapture = null;
                _next = _sampleCount = 0;
                _rawPeak = _gainedPeak = 0;
                Array.Clear(_recent);
            }

            peak = _rawPeak < _squelch ? 0 : _gainedPeak;
            _rawPeak = _gainedPeak = 0;
            float volume = peak * 255;
            _level = Follow(_level, volume, volume > _level ? 0.50f : 0.85f, elapsedFrames);
            if (_level < 1) _level = 0;
            BinaryPrimitives.WriteSingleLittleEndian(packet[8..], volume);
            BinaryPrimitives.WriteSingleLittleEndian(packet[12..], _level);
            if (_level > 0)
            {
                int first = _sampleCount == SampleCount ? _next : 0;
                for (int i = 0; i < SampleCount; i++)
                    _fft[i] = new Complex { X = _recent[(first + i) % SampleCount] * Window[i] };
            }
        }

        bool beat = _hasBeatAverage && peak > 0.05f && peak > _averageBeat * 1.5f;
        _averageBeat = !_hasBeatAverage || beat ? peak : _averageBeat * 0.85f + peak * 0.15f;
        _hasBeatAverage = true;
        packet[16] = beat ? (byte)1 : (byte)0;
        WriteSpectrum(packet, elapsedFrames);
    }

    private void WriteSpectrum(Span<byte> packet, float elapsedFrames)
    {
        bool silent = _level == 0;
        float strongest = 0.001f, frequency = 0;
        if (!silent)
        {
            FastFourierTransform.FFT(true, FftOrder, _fft);
            strongest = 0;
            for (int bin = 1; bin < _magnitudes.Length; bin++)
            {
                var value = _fft[bin];
                // NAudio normalizes its forward FFT. Restore WLED's GEQ units.
                float magnitude = MathF.Sqrt(value.X * value.X + value.Y * value.Y) * 16384;
                _magnitudes[bin] = magnitude;
                if (magnitude > strongest)
                {
                    strongest = magnitude;
                    frequency = bin * _binHz;
                }
            }
            strongest *= 16;
        }

        for (int band = 0; band < BandCount; band++)
        {
            float smoothed = _bands[band];
            if (silent) smoothed *= MathF.Pow(0.85f, elapsedFrames);
            else
            {
                int start = _edgeBins[band], stop = _edgeBins[band + 1];
                float total = 0;
                for (int bin = start; bin <= stop; bin++) total += _magnitudes[bin];
                float damping = band == 14 ? 0.88f : band == 15 ? 0.70f : 1;
                float energy = total / (stop - start + 1) * damping * Pink[band] * 0.40f;
                smoothed = Follow(smoothed, energy, energy >= smoothed ? 0.25f : 0.78f, elapsedFrames);
            }
            _bands[band] = smoothed < 4 ? 0 : smoothed;
            float scale = _bands[band] * 0.38f - 6;
            if (scale > 1)
                packet[BandOffset + band] = (byte)Math.Clamp(MathF.Sqrt(scale) * (0.85f + band / 4.5f) * (255f / 16), 0, 254);
        }
        BinaryPrimitives.WriteSingleLittleEndian(packet[36..], strongest);
        BinaryPrimitives.WriteSingleLittleEndian(packet[40..], frequency);
    }

    private static float Follow(float current, float target, float retention, float frames) =>
        target + (current - target) * MathF.Pow(retention, frames);
}
