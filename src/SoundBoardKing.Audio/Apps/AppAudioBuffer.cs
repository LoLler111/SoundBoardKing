using NAudio.Wave;

namespace SoundBoardKing.Audio.Apps;

/// <summary>
/// Between the capture of an app's audio and the microphone's mixer. The two run on different clocks and
/// in different steps, so a little audio is kept in store: too little and it waits in silence until there
/// is enough again, too much (the capture's clock is faster) and the oldest is dropped, so the delay never
/// grows. Written by the capture thread, read by the mixer's; the gain glides, so nothing clicks.
/// </summary>
internal sealed class AppAudioBuffer : ISampleProvider
{
    private const double StoreMs = 40;
    private const double MaxExtraMs = 100;
    private const double CapacityMs = 500;

    private readonly object _gate = new();
    private readonly float[] _ring;
    private readonly int _store;
    private readonly int _maxExtra;
    private int _readAt;
    private int _count;
    private bool _flowing;
    private float _gain;
    private float _level;
    private bool _ended;
    private volatile float _volume = 1f;
    private volatile bool _stopping;

    public AppAudioBuffer(int sampleRate, int channels = 2)
    {
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        _ring = new float[Samples(CapacityMs)];
        _store = Samples(StoreMs);
        _maxExtra = Samples(MaxExtraMs);

        int Samples(double ms) => (int)(sampleRate * ms / 1000) * channels;
    }

    public WaveFormat WaveFormat { get; }

    public float Volume
    {
        get => _volume;
        set => _volume = Math.Clamp(value, 0f, 1f);
    }

    /// <summary>Loudest sample since the last call, 0..1, after the volume: what the listeners get.</summary>
    public float TakeLevel()
    {
        lock (_gate)
        {
            float level = _level;
            _level = 0;
            return Math.Min(level, 1f);
        }
    }

    /// <summary>Fades out within the next read, then ends: the mixer drops it by itself.</summary>
    public void Stop() => _stopping = true;

    /// <summary>Whole frames only.</summary>
    public void Write(ReadOnlySpan<float> samples)
    {
        lock (_gate)
        {
            if (samples.Length > _ring.Length)
                samples = samples[^_ring.Length..];
            Drop(_count + samples.Length - _ring.Length);

            int at = (_readAt + _count) % _ring.Length;
            int first = Math.Min(samples.Length, _ring.Length - at);
            samples[..first].CopyTo(_ring.AsSpan(at));
            samples[first..].CopyTo(_ring);
            _count += samples.Length;
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        lock (_gate)
        {
            if (_ended)
                return 0;

            bool stopping = _stopping;
            int extra = _count - count;
            if (_flowing && extra > _maxExtra)
            {
                Drop(extra - _store);
                _gain = 0;
            }
            if (!_flowing && _count >= _store)
            {
                _flowing = true;
                _gain = 0;
            }

            int read = _flowing ? Math.Min(count, _count) : 0;
            float target = stopping ? 0f : _volume;
            float step = read > 0 ? (target - _gain) / read : 0;
            for (int i = 0; i < read; i++)
            {
                float sample = _ring[(_readAt + i) % _ring.Length] * (_gain + step * i);
                buffer[offset + i] = sample;
                _level = Math.Max(_level, Math.Abs(sample));
            }
            Drop(read);
            if (read > 0)
                _gain = target;
            if (read < count)
            {
                Array.Clear(buffer, offset + read, count - read);
                _flowing = false;
            }
            _ended = stopping;
            return count;
        }
    }

    private void Drop(int samples)
    {
        if (samples <= 0)
            return;
        _readAt = (_readAt + samples) % _ring.Length;
        _count -= samples;
    }
}
