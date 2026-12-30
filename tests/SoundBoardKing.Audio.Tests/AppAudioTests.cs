using NAudio.Wave;
using SoundBoardKing.Audio.Apps;
using Xunit.Abstractions;

namespace SoundBoardKing.Audio.Tests;

public class AppAudioTests(ITestOutputHelper output)
{
    private const int Rate = 48000;
    private const int Step = Rate / 100 * 2; // 10 ms, stereo

    private static float[] Level(float value, int samples = Step)
    {
        var data = new float[samples];
        Array.Fill(data, value);
        return data;
    }

    private static float[] Read(ISampleProvider provider, int samples = Step)
    {
        var data = new float[samples];
        Assert.Equal(samples, provider.Read(data, 0, samples));
        return data;
    }

    private static AppAudioBuffer Flowing(float value = 0.5f)
    {
        var buffer = new AppAudioBuffer(Rate);
        buffer.Write(Level(value, Step * 5));
        Read(buffer); // fades in
        return buffer;
    }

    [Fact]
    public void Waits_for_a_little_audio_in_store_before_starting()
    {
        var buffer = new AppAudioBuffer(Rate);
        buffer.Write(Level(0.5f, Step * 3));
        Assert.All(Read(buffer), s => Assert.Equal(0f, s));

        buffer.Write(Level(0.5f));
        var start = Read(buffer);
        Assert.Equal(0f, start[0]); // no click: it fades in
        Assert.InRange(start[^1], 0.49f, 0.5f);
        Assert.All(Read(buffer), s => Assert.Equal(0.5f, s));
    }

    [Fact]
    public void Runs_dry_in_silence_and_starts_again()
    {
        var buffer = Flowing();
        var rest = Read(buffer, Step * 6);
        Assert.Equal(0.5f, rest[0]);
        Assert.Equal(0f, rest[^1]);
        Assert.All(Read(buffer), s => Assert.Equal(0f, s));

        buffer.Write(Level(0.5f, Step * 4));
        Read(buffer);
        Assert.Equal(0.5f, Read(buffer)[0]);
    }

    [Fact]
    public void The_delay_does_not_grow_when_the_app_clock_runs_faster()
    {
        var buffer = Flowing();
        // 10% faster for 20 seconds, far more than two real clocks ever differ.
        for (int i = 0; i < 2000; i++)
        {
            int samples = Step + (i % 5 == 0 ? Step / 2 : 0);
            buffer.Write(Level(0.5f, samples));
            Read(buffer);
        }
        buffer.Write(Level(0.9f)); // comes out within the largest delay allowed: 140 ms and a step
        int steps = 0;
        while (Read(buffer)[^1] < 0.6f)
            Assert.True(++steps <= 16, "the delay grew");
    }

    [Fact]
    public void Volume_glides_and_the_level_follows_it()
    {
        var buffer = Flowing();
        buffer.TakeLevel();
        buffer.Volume = 0.5f;
        var glide = Read(buffer);
        Assert.Equal(0.5f, glide[0]);
        Assert.InRange(glide[^1], 0.25f, 0.26f);
        buffer.TakeLevel();
        Read(buffer);
        Assert.Equal(0.25f, buffer.TakeLevel());
        Assert.Equal(0f, buffer.TakeLevel());
    }

    [Fact]
    public void Stopping_fades_out_and_then_ends()
    {
        var buffer = Flowing();
        buffer.Stop();
        var fade = Read(buffer);
        Assert.Equal(0.5f, fade[0]);
        Assert.InRange(fade[^1], 0f, 0.01f);
        Assert.Equal(0, buffer.Read(fade, 0, fade.Length));
    }

    // chrome (10) started by explorer (5) plays from its helper 12, child of 11.
    private static readonly ProcessTree Tree = new(
    [
        new ProcessEntry(5, 1, "explorer.exe"),
        new ProcessEntry(10, 5, "chrome.exe"),
        new ProcessEntry(11, 10, "chrome.exe"),
        new ProcessEntry(12, 11, "Chrome.exe"),
        new ProcessEntry(20, 99, "game.exe"),
        new ProcessEntry(30, 31, "loop.exe"),
        new ProcessEntry(31, 30, "loop.exe"),
    ]);

    [Theory]
    [InlineData(12, 10)]
    [InlineData(10, 10)]
    [InlineData(20, 20)]
    [InlineData(777, 777)]
    public void An_app_is_its_topmost_process_of_the_same_program(int process, int root) =>
        Assert.Equal(root, Tree.RootOf(process));

    [Fact]
    public void Reused_process_ids_that_look_like_a_loop_do_not_hang() =>
        Assert.Contains(Tree.RootOf(30), new[] { 30, 31 });

    [Fact]
    public void Every_copy_of_a_program_is_found_once() =>
        Assert.Equal([10], Tree.RootsOf("CHROME.EXE"));

    [Fact]
    public void Sounding_apps_come_first_and_copies_of_one_are_joined()
    {
        var apps = AppAudioSources.Arrange(
        [
            new AppAudioSource(@"C:\vlc.exe", "VLC", 1, false, false),
            new AppAudioSource(@"C:\spotify.exe", "Spotify", 2, true, false),
            new AppAudioSource(@"C:\VLC.exe", "VLC", 3, false, true),
            new AppAudioSource(@"C:\chrome.exe", "Chrome", 4, false, false),
            new AppAudioSource(@"C:\chrome.exe", "Chrome", 5, true, false),
        ]);
        Assert.Equal(["Chrome", "Spotify", "VLC"], apps.Select(a => a.Name));
        Assert.Equal(5, apps[0].ProcessId);
        Assert.True(apps[2].UsesMicrophone);
    }

    [Fact]
    public void Windows_accepts_the_capture_of_a_process()
    {
        if (!AppAudioCapture.IsSupported)
            return;
        // Nothing has to play, not even a device has to exist: this checks what is asked to Windows.
        Exception? error = null;
        using var failed = new ManualResetEventSlim();
        using (new AppAudioCapture(Environment.ProcessId, new AppAudioBuffer(Rate), ex =>
        {
            error = ex;
            failed.Set();
        }))
            failed.Wait(TimeSpan.FromSeconds(2));

        const int serviceNotRunning = unchecked((int)0x88890010);
        output.WriteLine(error?.ToString() ?? "cattura avviata");
        if (error?.HResult != serviceNotRunning) // a server without the audio service
            Assert.Null(error);
    }

    // ---- Together with the sounds, in the real engine ----------------------------------------

    private sealed class FakeMic : IMicFeed
    {
        public bool IsAvailable { get; set; } = true;
        public WaveFormat? Format => IsAvailable ? WaveFormat.CreateIeeeFloatWaveFormat(Rate, 1) : null;
        public ISampleProvider? Source { get; private set; }
        public void Attach(ISampleProvider source) => Source = source;
        public void Detach() => Source = null;
        public void Dispose() { }

        public float Hear()
        {
            var data = new float[Rate / 100];
            Source!.Read(data, 0, data.Length);
            return data.Max(Math.Abs);
        }
    }

    private sealed class FakeCapture(int processId, AppAudioBuffer buffer, Action<Exception> failed) : IDisposable
    {
        public int ProcessId => processId;
        public bool Stopped { get; private set; }
        public void Play(float value) => buffer.Write(Level(value));
        public void Fail() => failed(new InvalidOperationException("rotto"));
        public void Dispose() => Stopped = true;
    }

    private readonly FakeMic _mic = new();
    private readonly List<FakeCapture> _captures = [];

    private AudioEngine Engine()
    {
        // The engine raises its events through the context it is made in, and xUnit's runs them on another
        // thread: without one they come at once, so a test does not race with them.
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            return new AudioEngine(_mic, (id, buffer, failed) =>
            {
                _captures.Add(new FakeCapture(id, buffer, failed));
                return _captures[^1];
            });
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(context);
        }
    }

    private float HearApp(float value, int steps = 12)
    {
        float heard = 0;
        for (int i = 0; i < steps; i++)
        {
            _captures[^1].Play(value);
            heard = _mic.Hear();
        }
        return heard;
    }

    [Fact]
    public void Stopping_and_pausing_the_sounds_leaves_the_app_in_the_microphone()
    {
        using var engine = Engine();
        engine.SendApp(42);
        Assert.Equal(42, _captures[0].ProcessId);
        Assert.InRange(HearApp(0.4f), 0.39f, 0.41f);

        engine.StopAll();
        engine.TogglePause();
        Assert.InRange(HearApp(0.4f), 0.39f, 0.41f);
        Assert.True(engine.IsSendingApp);
        Assert.False(engine.IsPaused);

        engine.StopApp();
        Assert.True(_captures[0].Stopped);
        for (int i = 0; i < 5; i++)
            _mic.Hear();
        Assert.Equal(0f, _mic.Hear());
    }

    [Fact]
    public void A_sound_plays_over_the_app_and_ends_without_stopping_it()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".wav");
        try
        {
            using (var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(Rate, 1)))
                writer.WriteSamples(Level(0.3f, Rate / 2), 0, Rate / 2);

            using var engine = Engine();
            engine.LevelingEnabled = false;
            engine.SendApp(42);
            HearApp(0.4f);
            // "Più suoni insieme" off: it stops the other sounds, not the app.
            engine.Play(path, new PlayRequest("suono", Speakers: false, Mic: true, AllowOverlap: false));
            Assert.InRange(HearApp(0.4f), 0.65f, 0.75f);
            HearApp(0.4f, steps: 60);
            Assert.Null(engine.Current);
            Assert.InRange(HearApp(0.4f), 0.39f, 0.41f);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Waits_for_the_microphone_to_be_in_use()
    {
        _mic.IsAvailable = false;
        using var engine = Engine();
        engine.SendApp(42);
        Assert.False(engine.IsSendingApp);
        Assert.Empty(_captures);

        _mic.IsAvailable = true;
        engine.ConnectApp();
        engine.ConnectApp();
        Assert.True(engine.IsSendingApp);
        Assert.Single(_captures);
    }

    [Fact]
    public void A_loud_app_is_limited_even_with_leveling_off()
    {
        using var engine = Engine();
        engine.LevelingEnabled = false;
        engine.SendApp(42);
        Assert.InRange(HearApp(1.6f, steps: 30), 0.5f, 0.9f);
    }

    [Fact]
    public void Choosing_another_app_replaces_the_first()
    {
        using var engine = Engine();
        engine.AppVolume = 0.5f;
        engine.SendApp(1);
        engine.SendApp(2);
        Assert.True(_captures[0].Stopped);
        Assert.InRange(HearApp(0.8f), 0.39f, 0.41f);
    }

    [Fact]
    public void A_capture_that_breaks_stops_the_app_and_says_so()
    {
        using var engine = Engine();
        Exception? error = null;
        engine.AppCaptureFailed += (_, ex) => error = ex;
        engine.SendApp(1);
        engine.SendApp(2);
        _captures[0].Fail(); // the old one: nobody cares
        Assert.Null(error);
        _captures[1].Fail();
        Assert.NotNull(error);
        Assert.False(engine.IsSendingApp);
    }
}
