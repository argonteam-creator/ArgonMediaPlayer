using System;
using NAudio.Dsp;
using NAudio.Wave;

namespace ArgonMediaPlayer.Models;

/// <summary>
/// Шестиполосный параметрический эквалайзер для interleaved PCM sample stream.
/// Для каждого аудиоканала создаётся собственный набор фильтров, чтобы состояние
/// левого и правого каналов не смешивалось.
/// </summary>
public sealed class EqualizerSampleProvider : ISampleProvider
{
    public const int BandCount = 6;

    private static readonly float[] CenterFrequencies = { 60f, 170f, 350f, 1000f, 3500f, 10000f };
    private const float FilterQuality = 0.9f;
    private const float MinGainDb = -12f;
    private const float MaxGainDb = 12f;

    private readonly ISampleProvider _source;
    private readonly BiQuadFilter[][] _filters;
    private readonly BiQuadFilter?[][] _previousFilters;
    private readonly int[][] _fadeSamplesRemaining;
    private readonly float[][] _filterGains;
    private readonly int _fadeLengthSamples;
    private readonly float[] _gains = new float[BandCount];
    private readonly object _filterLock = new();
    private bool _isEnabled = true;
    private int _nextChannel;

    public EqualizerSampleProvider(ISampleProvider source, ReadOnlySpan<float> initialGains)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));

        if (initialGains.Length != BandCount)
            throw new ArgumentException($"Ожидалось ровно {BandCount} значений эквалайзера.", nameof(initialGains));

        int channels = Math.Max(1, source.WaveFormat.Channels);
        _filters = new BiQuadFilter[channels][];
        _previousFilters = new BiQuadFilter?[channels][];
        _fadeSamplesRemaining = new int[channels][];
        _filterGains = new float[channels][];
        _fadeLengthSamples = Math.Max(64, source.WaveFormat.SampleRate / 100); // ~10 ms per channel

        for (int band = 0; band < BandCount; band++)
        {
            float initialGain = initialGains[band];
            _gains[band] = float.IsFinite(initialGain)
                ? Math.Clamp(initialGain, MinGainDb, MaxGainDb)
                : 0f;
        }

        for (int channel = 0; channel < channels; channel++)
        {
            _filters[channel] = new BiQuadFilter[BandCount];
            _previousFilters[channel] = new BiQuadFilter?[BandCount];
            _fadeSamplesRemaining[channel] = new int[BandCount];
            _filterGains[channel] = new float[BandCount];

            for (int band = 0; band < BandCount; band++)
            {
                _filters[channel][band] = CreateFilter(band, _gains[band]);
                _filterGains[channel][band] = _gains[band];
            }
        }
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public bool IsEnabled
    {
        get
        {
            lock (_filterLock)
                return _isEnabled;
        }
        set
        {
            lock (_filterLock)
            {
                if (_isEnabled == value)
                    return;

                if (value)
                {
                    // Rebuild filter state when the effect is re-enabled so old samples
                    // from before bypass do not cause a transient in the output.
                    for (int channel = 0; channel < _filters.Length; channel++)
                    {
                        for (int band = 0; band < BandCount; band++)
                        {
                            _filters[channel][band] = CreateFilter(band, _gains[band]);
                            _filterGains[channel][band] = _gains[band];
                            _previousFilters[channel][band] = null;
                            _fadeSamplesRemaining[channel][band] = 0;
                        }
                    }
                }

                _isEnabled = value;
            }
        }
    }

    public float GetGain(int band)
    {
        ValidateBand(band);
        lock (_filterLock)
            return _gains[band];
    }

    public void SetGain(int band, float gainDb)
    {
        ValidateBand(band);
        if (!float.IsFinite(gainDb))
            throw new ArgumentOutOfRangeException(nameof(gainDb), "Усиление должно быть конечным числом.");

        float safeGain = Math.Clamp(gainDb, MinGainDb, MaxGainDb);

        lock (_filterLock)
        {
            _gains[band] = safeGain;
            for (int channel = 0; channel < _filters.Length; channel++)
            {
                if (_isEnabled)
                {
                    // If a transition is already running, only remember the latest target.
                    // The audio thread starts the next transition when the current fade ends.
                    if (_previousFilters[channel][band] is null &&
                        Math.Abs(_filterGains[channel][band] - safeGain) >= 0.001f)
                    {
                        BeginFilterTransition(channel, band, safeGain);
                    }
                }
                else
                {
                    _filters[channel][band] = CreateFilter(band, safeGain);
                    _filterGains[channel][band] = safeGain;
                    _previousFilters[channel][band] = null;
                    _fadeSamplesRemaining[channel][band] = 0;
                }
            }
        }
    }

    public int Read(Span<float> buffer)
    {
        int samplesRead = _source.Read(buffer);

        if (samplesRead <= 0)
            return samplesRead;

        lock (_filterLock)
        {
            int channels = _filters.Length;

            if (!_isEnabled)
            {
                _nextChannel = (_nextChannel + samplesRead) % channels;
                return samplesRead;
            }

            int channel = _nextChannel;

            for (int sampleIndex = 0; sampleIndex < samplesRead; sampleIndex++)
            {
                float sample = buffer[sampleIndex];

                for (int band = 0; band < BandCount; band++)
                {
                    float newSample = _filters[channel][band].Transform(sample);

                    BiQuadFilter? previousFilter = _previousFilters[channel][band];

                    if (previousFilter is not null)
                    {
                        float oldSample = previousFilter.Transform(sample);

                        int remaining = _fadeSamplesRemaining[channel][band];

                        float blend =
                            1f - (float)(remaining - 1) / _fadeLengthSamples;

                        sample = oldSample + (newSample - oldSample) * blend;

                        remaining--;

                        _fadeSamplesRemaining[channel][band] = remaining;

                        if (remaining <= 0)
                        {
                            _previousFilters[channel][band] = null;

                            float latestGain = _gains[band];

                            if (Math.Abs(
                                _filterGains[channel][band] - latestGain) >= 0.001f)
                            {
                                BeginFilterTransition(
                                    channel,
                                    band,
                                    latestGain);
                            }
                        }
                    }
                    else
                    {
                        sample = newSample;
                    }
                }

                buffer[sampleIndex] = sample;

                channel++;

                if (channel == channels)
                    channel = 0;
            }

            _nextChannel = channel;
        }

        return samplesRead;
    }

    private void BeginFilterTransition(int channel, int band, float gainDb)
    {
        _previousFilters[channel][band] = _filters[channel][band];
        _filters[channel][band] = CreateFilter(band, gainDb);
        _filterGains[channel][band] = gainDb;
        _fadeSamplesRemaining[channel][band] = _fadeLengthSamples;
    }

    private BiQuadFilter CreateFilter(int band, float gainDb)
        => BiQuadFilter.PeakingEQ(
            WaveFormat.SampleRate,
            GetSafeFrequency(CenterFrequencies[band]),
            FilterQuality,
            gainDb);

    private float GetSafeFrequency(float frequency)
        => Math.Min(frequency, Math.Max(20f, WaveFormat.SampleRate * 0.45f));

    private static void ValidateBand(int band)
    {
        if ((uint)band >= BandCount)
            throw new ArgumentOutOfRangeException(nameof(band));
    }
}
