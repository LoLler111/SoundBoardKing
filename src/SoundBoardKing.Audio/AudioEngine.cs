using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SoundBoardKing.Audio.Apps;

namespace SoundBoardKing.Audio;

public sealed record AudioDevice(string Id, string Name);

/// <summary>
/// Plays sounds on the selected output device and, when a mic feed is available, into the microphone.
/// Each destination has its own mixer and decodes its own copy of the file, so the two sides are
/// paced by their own clocks. Public members are meant to be called from the UI thread; events are
/// raised on the thread that created the engine.
/// </summary>
public sealed class AudioEngine : IDisposable
{
    private const int OutputLatencyMs = 60;

    private readonly SynchronizationContext? _sync = SynchronizationContext.Current;
    private readonly IMicFeed _micFeed;
    private readonly object _gate = new();
    private readonly List<Playback> _playing = [];

    private WasapiOut? _output;
    private MixingSampleProvider? _speakerMixer;
    private VolumeSampleProvider? _speakerMaster;
    private MixingSampleProvider? _micMixer;
    private VolumeSampleProvider? _micMaster;
    private readonly LevelingSwitch _leveling = new();
    private readonly LevelingSwitch _micLimiting = new();
    private SpectrumTap? _speakerTap;
    private SpectrumTap? _micTap;
    private string? _deviceId;
    private float _speakerVolume = 1f;
    private float _micVolume = 1f;

    private readonly Func<int, AppAudioBuffer, Action<Exception>, IDisposable> _captureApp;
    private int? _appProcessId;
    private AppAudioBuffer? _app;
    private IDisposable? _appCapture;
    private float _appVolume = 1f;

    public AudioEngine(IMicFeed? micFeed = null)
        : this(micFeed, (processId, buffer, failed) => new AppAudioCapture(processId, buffer, failed)) { }

    /// <summary>Tests pass their own capture of an app's audio.</summary>
    internal AudioEngine(IMicFeed? micFeed, Func<int, AppAudioBuffer, Action<Exception>, IDisposable> captureApp)
    {
        _micFeed = micFeed ?? new NullMicFeed();
        _captureApp = captureApp;
    }

    public event EventHandler<Playback>? PlaybackStarted;
    public event EventHandler<Playback>? PlaybackEnded;
    public event EventHandler<Exception>? OutputFailed;

    /// <summary>The audio of the app sent to the microphone could not be captured; nothing is sent any more.</summary>
    public event EventHandler<Exception>? AppCaptureFailed;

    public bool IsMicAvailable => _micFeed.IsAvailable;

    /// <summary>Strength of the voice effect, shared by every playing sound: changes are heard at once.</summary>
    public EffectControl EffectControl { get; } = new();
    /// <summary>True when something is playing and every sound is paused.</summary>
    public bool IsPaused
    {
        get { lock (_gate) return _playing.Count > 0 && _playing.TrueForAll(p => p.IsPaused); }
    }

    /// <summary>The most recently started sound that is still playing.</summary>
    public Playback? Current
    {
        get { lock (_gate) return _playing.Count > 0 ? _playing[^1] : null; }
    }

    public float SpeakerVolume
    {
        get => _speakerVolume;
        set
        {
            _speakerVolume = Math.Clamp(value, 0f, 1f);
            if (_speakerMaster is not null)
                _speakerMaster.Volume = _speakerVolume;
        }
    }

    public float MicVolume
    {
        get => _micVolume;
        set
        {
            _micVolume = Math.Clamp(value, 0f, 1f);
            if (_micMaster is not null)
                _micMaster.Volume = _micVolume;
        }
    }

    /// <summary>
    /// Brings every sound to the same loudness (with its <see cref="PlayRequest.LevelGain"/>) and keeps
    /// the mixes from clipping when sounds overlap; also applies to the sounds already playing.
    /// </summary>
    public bool LevelingEnabled
    {
        get => _leveling.Enabled;
        set
        {
            _leveling.Enabled = value;
            UpdateMicLimiting();
        }
    }

    public static IReadOnlyList<AudioDevice> GetOutputDevices() => GetDevices(DataFlow.Render);

    /// <summary>Microphones, for installing the mic module on one of them.</summary>
    public static IReadOnlyList<AudioDevice> GetCaptureDevices() => GetDevices(DataFlow.Capture);

    /// <summary>
    /// Name of a device that may be unplugged or disabled; null when Windows no longer knows it.
    /// </summary>
    public static string? FindDeviceName(string id)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDevice(id);
            // NAudio answers "Unknown" when the name is missing.
            return device.FriendlyName is { Length: > 0 } name && name != "Unknown" ? name : null;
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or IOException)
        {
            return null;
        }
    }

    private static IReadOnlyList<AudioDevice> GetDevices(DataFlow flow)
    {
        using var enumerator = new MMDeviceEnumerator();
        var devices = new List<AudioDevice>();
        foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
        {
            using (device)
                devices.Add(new AudioDevice(device.ID, device.FriendlyName));
        }
        return devices;
    }

    /// <summary>Spectrum of what goes to the headphones/speakers, 0..1 per band.</summary>
    public void ReadSpeakerSpectrum(float[] levels) => ReadSpectrum(_speakerTap, levels);

    /// <summary>Spectrum of what goes into the microphone only.</summary>
    public void ReadMicSpectrum(float[] levels) => ReadSpectrum(_micTap, levels);

    private static void ReadSpectrum(SpectrumTap? tap, float[] levels)
    {
        if (tap is null)
            Array.Clear(levels);
        else
            tap.Read(levels);
    }

    public bool IsPlayingTag(object tag)
    {
        lock (_gate) return _playing.Exists(p => Equals(p.Tag, tag));
    }

    /// <summary>Switches the speaker output; null follows the Windows default device.</summary>
    public void SetOutputDevice(string? deviceId)
    {
        _deviceId = deviceId;
        CloseOutput();
    }

    /// <exception cref="COMException">The file cannot be decoded or no output device exists.</exception>
    public Playback Play(string path, PlayRequest request)
    {
        var playback = new Playback(request.Tag);
        Voice? speaker = null;
        Voice? mic = null;
        try
        {
            if (request.Speakers)
            {
                EnsureOutput();
                speaker = new Voice(path, _speakerMixer!.WaveFormat, request.Volume, playback, EffectControl, request.LevelGain, _leveling);
            }
            if (request.Mic && EnsureMic())
                mic = new Voice(path, _micMixer!.WaveFormat, request.Volume, playback, EffectControl, request.LevelGain, _leveling);
        }
        catch
        {
            speaker?.Dispose();
            mic?.Dispose();
            throw;
        }

        if (speaker is null && mic is null)
            throw new InvalidOperationException("Nessuna uscita attiva: abilita le cuffie o il microfono.");

        if (!request.AllowOverlap)
            StopAll();
        // A new sound after the pause key resumes everything, as before; sounds paused one by one stay paused.
        if (IsPaused)
            SetAllPaused(false);

        playback.Attach(speaker, mic);
        lock (_gate)
            _playing.Add(playback);
        if (speaker is not null)
            _speakerMixer!.AddMixerInput(speaker);
        if (mic is not null)
            _micMixer!.AddMixerInput(mic);

        Post(PlaybackStarted, playback);
        return playback;
    }

    /// <summary>Stops one sound; the others keep playing.</summary>
    public void Stop(Playback playback) => playback.Stop();

    /// <summary>Moves a sound to another point; ignored once it plays backwards.</summary>
    public void Seek(Playback playback, TimeSpan position)
    {
        if (playback.CanSeek && !playback.IsStopping)
            playback.Seek(position);
    }

    /// <summary>Stops every play of the sound with this tag, e.g. before its file is rewritten.</summary>
    public void StopTag(object tag)
    {
        foreach (var playback in Snapshot().Where(p => Equals(p.Tag, tag)))
            playback.Stop();
    }

    public void StopAll()
    {
        foreach (var playback in Snapshot())
            playback.Stop();
    }

    /// <summary>Pauses every sound, or resumes them all when they are all paused.</summary>
    public void TogglePause() => SetAllPaused(!IsPaused);

    /// <summary>Pauses or resumes one sound; the others carry on.</summary>
    public void TogglePause(Playback playback) => playback.SetPaused(!playback.IsPaused);

    private void SetAllPaused(bool paused)
    {
        foreach (var playback in Snapshot())
            playback.SetPaused(paused);
    }

    private List<Playback> Snapshot()
    {
        lock (_gate) return [.. _playing];
    }

    private void EnsureOutput()
    {
        if (_output is not null)
            return;

        using var enumerator = new MMDeviceEnumerator();
        var device = FindDevice(enumerator, _deviceId)
            ?? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);

        // Mix at the device's own rate so Windows does not have to resample; voices are converted to it.
        var mixFormat = device.AudioClient.MixFormat;
        _speakerMixer = new MixingSampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(mixFormat.SampleRate, 2))
        {
            ReadFully = true,
        };
        _speakerMixer.MixerInputEnded += OnMixerInputEnded;
        _speakerMaster = new VolumeSampleProvider(_speakerMixer) { Volume = _speakerVolume };
        _speakerTap = new SpectrumTap(new Limiter(_speakerMaster, _leveling));
        ISampleProvider final = mixFormat.Channels == 2
            ? _speakerTap
            : new ChannelMapSampleProvider(_speakerTap, mixFormat.Channels);

        var output = new WasapiOut(device, AudioClientShareMode.Shared, true, OutputLatencyMs);
        output.PlaybackStopped += OnOutputStopped;
        output.Init(new SampleToWaveProvider(final));
        output.Play();
        _output = output;
    }

    private static MMDevice? FindDevice(MMDeviceEnumerator enumerator, string? id)
    {
        if (string.IsNullOrEmpty(id))
            return null;
        try
        {
            var device = enumerator.GetDevice(id);
            return device.State == DeviceState.Active ? device : null;
        }
        catch (COMException)
        {
            return null;
        }
    }

    private bool EnsureMic()
    {
        if (_micMixer is not null)
            return true;
        if (!_micFeed.IsAvailable || _micFeed.Format is not { } format)
            return false;

        _micMixer = new MixingSampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(format.SampleRate, format.Channels))
        {
            ReadFully = true,
        };
        _micMixer.MixerInputEnded += OnMixerInputEnded;
        _micMaster = new VolumeSampleProvider(_micMixer) { Volume = _micVolume };
        _micTap = new SpectrumTap(new Limiter(_micMaster, _micLimiting));
        _micFeed.Attach(_micTap);
        return true;
    }

    // ---- An app's audio into the microphone -----------------------------------------------------

    /// <summary>The app is going into the microphone (false while waiting for some program to record).</summary>
    public bool IsSendingApp => _app is not null;

    /// <summary>Volume of the app in the microphone, before <see cref="MicVolume"/>; the sounds keep theirs.</summary>
    public float AppVolume
    {
        get => _appVolume;
        set
        {
            _appVolume = Math.Clamp(value, 0f, 1f);
            if (_app is { } app)
                app.Volume = _appVolume;
        }
    }

    /// <summary>Loudest the app has been in the microphone since the last call, 0..1.</summary>
    public float TakeAppLevel() => _app?.TakeLevel() ?? 0f;

    /// <summary>
    /// Sends what an app plays into the microphone, together with the sounds, until <see cref="StopApp"/>:
    /// stopping or pausing the sounds leaves it alone, and the effects do not touch it. It starts as soon as
    /// the microphone is in use, see <see cref="ConnectApp"/>.
    /// </summary>
    public void SendApp(int processId)
    {
        StopApp();
        _appProcessId = processId;
        ConnectApp();
    }

    /// <summary>Starts sending the chosen app if the microphone has become available; call it now and then.</summary>
    public void ConnectApp()
    {
        if (_appProcessId is not { } processId || _app is not null || !EnsureMic())
            return;
        var app = new AppAudioBuffer(_micMixer!.WaveFormat.SampleRate) { Volume = _appVolume };
        _app = app;
        UpdateMicLimiting();
        _micMixer.AddMixerInput(SampleChains.ToFormat(app, _micMixer.WaveFormat));
        _appCapture = _captureApp(processId, app, ex => Post((_, error) =>
        {
            if (!ReferenceEquals(_app, app))
                return; // stopped or changed in the meantime
            StopApp();
            AppCaptureFailed?.Invoke(this, error);
        }, ex));
    }

    public void StopApp()
    {
        _appProcessId = null;
        _appCapture?.Dispose();
        _appCapture = null;
        _app?.Stop();
        _app = null;
        UpdateMicLimiting();
    }

    // An app is as loud as it likes, whatever the sounds do: with one in the mix the limiter is always on.
    private void UpdateMicLimiting() => _micLimiting.Enabled = _leveling.Enabled || _app is not null;

    // Runs on the audio thread, inside the mixer's lock: never call back into a mixer from here.
    private void OnMixerInputEnded(object? sender, SampleProviderEventArgs e)
    {
        if (e.SampleProvider is Voice voice)
            EndVoice(voice);
    }

    private void EndVoice(Voice voice)
    {
        if (!voice.TryMarkEnded())
            return;
        voice.Dispose();

        var playback = voice.Owner;
        bool ended;
        lock (_gate)
        {
            ended = playback.OnVoiceEnded();
            if (ended)
                _playing.Remove(playback);
        }
        if (ended)
            Post(PlaybackEnded, playback);
    }

    private void OnOutputStopped(object? sender, StoppedEventArgs e)
    {
        if (!ReferenceEquals(sender, _output))
            return;
        CloseOutput();
        if (e.Exception is not null)
            Post(OutputFailed, e.Exception);
    }

    private void CloseOutput()
    {
        if (_output is null)
            return;

        _output.PlaybackStopped -= OnOutputStopped;
        _output.Dispose();
        _output = null;
        _speakerMixer = null;
        _speakerMaster = null;
        _speakerTap = null;

        // The output thread has stopped, so nothing reads the speaker voices any more.
        foreach (var playback in Snapshot())
        {
            playback.Stop();
            if (playback.SpeakerVoice is { } voice)
                EndVoice(voice);
        }
    }

    private void Post<T>(EventHandler<T>? handler, T argument)
    {
        if (handler is null)
            return;
        if (_sync is null)
            handler(this, argument);
        else
            _sync.Post(_ => handler(this, argument), null);
    }

    public void Dispose()
    {
        StopApp();
        CloseOutput();
        _micFeed.Detach();
        _micFeed.Dispose();
        foreach (var playback in Snapshot())
        {
            foreach (var voice in playback.Voices)
                EndVoice(voice);
        }
    }
}
