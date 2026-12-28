using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SoundBoardKing.Audio.Apps;
using SoundBoardKing.Audio.MicFx;

namespace SoundBoardKing.App.ViewModels;

// The audio of another program into the microphone, together with the sounds: the button beside the
// microphone's, its menu and its place in the playback bar.
public sealed partial class MainViewModel
{
    private readonly DispatcherTimer _micAppLevelTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private const int WatchSeconds = 3;
    private int _micAppWatchIn;
    private bool _micAppsRefreshing;
    private AppAudioSource? _micAppSource; // the running copy of the app being sent
    private int _micAppRequest; // a newer click makes the answers to the older ones void

    /// <summary>The app chosen last, sent or not; null until the first choice.</summary>
    [ObservableProperty]
    private MicAppViewModel? micApp;

    /// <summary>The user wants <see cref="MicApp"/> in the microphone. Always off when the program starts.</summary>
    [ObservableProperty]
    private bool isMicAppOn;

    /// <summary>For the dot on the button: "active", "idle" (nobody is recording) or "off".</summary>
    [ObservableProperty]
    private string micAppIndicator = "off";

    [ObservableProperty]
    private string micAppToolTip = "";

    /// <summary>Under its name in the playback bar.</summary>
    [ObservableProperty]
    private string micAppState = "";

    /// <summary>How loud it is in the microphone right now, 0..1.</summary>
    [ObservableProperty]
    private double micAppLevel;

    /// <summary>The menu of the apps; while it is open the list keeps up with what plays.</summary>
    [ObservableProperty]
    private bool isMicAppMenuOpen;

    [ObservableProperty]
    private bool hasMicApps;

    [ObservableProperty]
    private bool hasMicAppsInCall;

    /// <summary>What can be chosen: the apps with audio, those sounding now first.</summary>
    public ObservableCollection<MicAppViewModel> MicApps { get; } = [];

    /// <summary>Using the microphone themselves: shown, with the reason why they cannot be chosen.</summary>
    public ObservableCollection<MicAppViewModel> MicAppsInCall { get; } = [];

    /// <summary>With the microphone's button off, or on a Windows that cannot do it, there is nothing to press.</summary>
    public bool CanSendMicApp => PlayOnMic && AppAudioCapture.IsSupported;

    public double MicAppVolume
    {
        get => _storage.Local.MicAppVolume * 100;
        set
        {
            var volume = (float)Math.Clamp(value / 100, 0, 1);
            if (Math.Abs(volume - _storage.Local.MicAppVolume) < 0.0001f)
                return;
            _storage.Local.MicAppVolume = volume;
            _engine.AppVolume = volume;
            OnPropertyChanged();
            ScheduleSave();
        }
    }

    private void InitializeMicApp()
    {
        var local = _storage.Local;
        if (local is { MicAppPath: { Length: > 0 } path, MicAppName: { } name })
            MicApp = new MicAppViewModel(path, name);
        _engine.AppVolume = local.MicAppVolume;
        OnPropertyChanged(nameof(MicAppVolume));
        _micAppLevelTimer.Tick += (_, _) => MicAppLevel = _engine.TakeAppLevel();
    }

    /// <summary>The button: on and off for the app chosen last; the first time it opens the menu.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleMicApp()
    {
        if (IsMicAppOn)
        {
            var name = MicApp?.Name;
            StopMicApp();
            StatusText = $"{name} non è più nel microfono.";
        }
        else if (MicApp is { } app)
        {
            await SendMicAppAsync(app);
        }
        else
        {
            IsMicAppMenuOpen = true;
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task PickMicApp(MicAppViewModel? app)
    {
        if (app is null || (IsMicAppOn && app.Is(MicApp?.Path)))
            return;
        StopMicApp();
        MicApp = app;
        _storage.Local.MicAppPath = app.Path;
        _storage.Local.MicAppName = app.Name;
        ScheduleSave();
        await SendMicAppAsync(app);
    }

    private async Task SendMicAppAsync(MicAppViewModel app)
    {
        int request = ++_micAppRequest;
        AppAudioSource? source;
        try
        {
            source = await Task.Run(() => AppAudioSources.Find(app.Path));
        }
        catch (COMException ex)
        {
            StatusText = $"Impossibile leggere le app che suonano: {ex.Message}";
            return;
        }
        if (request != _micAppRequest || !CanSendMicApp)
            return;
        if (source is null)
        {
            StatusText = $"{app.Name} non è aperto.";
            return;
        }
        if (source.UsesMicrophone)
        {
            StatusText = $"{app.Name} sta usando il microfono: chi ti ascolta sentirebbe la propria voce tornare indietro.";
            return;
        }
        IsMicAppOn = true;
        _micAppSource = source;
        _engine.SendApp(source.ProcessId);
        _micAppLevelTimer.Start();
        UpdateMicApp();
        StatusText = MicAppIndicator == "active"
            ? $"Chi ti ascolta sente anche {app.Name}."
            : $"{app.Name} andrà nel microfono appena un programma lo usa.";
    }

    private void StopMicApp()
    {
        _micAppRequest++;
        _micAppSource = null;
        _engine.StopApp();
        _micAppLevelTimer.Stop();
        MicAppLevel = 0;
        IsMicAppOn = false;
        UpdateMicApp();
    }

    private void OnAppCaptureFailed(object? sender, Exception error)
    {
        StopMicApp();
        StatusText = $"Impossibile prendere l'audio di {MicApp?.Name}: {error.Message}";
    }

    // Every second, with the microphone's status: that is also when a call starts and the app can go.
    private void UpdateMicApp()
    {
        if (IsMicAppOn)
            _engine.ConnectApp();
        bool heard = _engine.IsSendingApp && _micState == MicFxState.Active;
        MicAppIndicator = !IsMicAppOn ? "off" : heard ? "active" : "idle";
        MicAppState = heard ? "nel microfono" : "in attesa";
        MicAppToolTip = !AppAudioCapture.IsSupported ? "Mandare un'app nel microfono richiede Windows 11, o Windows 10 dalla versione 2004"
            : !PlayOnMic ? "Per mandare un'app nel microfono riaccendi prima il pulsante del microfono"
            : MicApp is not { } app ? "Manda nel microfono l'audio di un'app: scegli quale"
            : !IsMicAppOn ? $"Clic: manda {app.Name} nel microfono, insieme ai suoni"
            : heard ? $"{app.Name} è nel microfono. Clic: smetti"
            : $"{app.Name} partirà appena un programma usa il microfono. Clic: annulla";
        OnPropertyChanged(nameof(CanSendMicApp));
        foreach (var item in MicApps)
            item.IsSelected = item.Is(MicApp?.Path);
        if (IsMicAppMenuOpen || (IsMicAppOn && --_micAppWatchIn <= 0))
        {
            _micAppWatchIn = WatchSeconds;
            _ = RefreshMicAppsAsync();
        }
    }

    partial void OnIsMicAppMenuOpenChanged(bool value)
    {
        if (value)
            _ = RefreshMicAppsAsync();
    }

    // Fills the menu and watches the app being sent: closed, or gone into a call, it stops.
    private async Task RefreshMicAppsAsync()
    {
        if (_micAppsRefreshing)
            return;
        _micAppsRefreshing = true;
        try
        {
            int request = _micAppRequest;
            bool menu = IsMicAppMenuOpen;
            var watched = _micAppSource;
            var (apps, current) = await Task.Run(() =>
                (menu ? AppAudioSources.List() : null, watched is null ? null : AppAudioSources.Refresh(watched)));

            if (apps is not null)
            {
                Show(MicApps, apps.Where(a => !a.UsesMicrophone));
                Show(MicAppsInCall, apps.Where(a => a.UsesMicrophone));
                HasMicApps = MicApps.Count > 0;
                HasMicAppsInCall = MicAppsInCall.Count > 0;
            }

            if (watched is null || request != _micAppRequest || current is { UsesMicrophone: false })
                return;
            StopMicApp();
            StatusText = current is null
                ? $"{watched.Name} è stato chiuso: non è più nel microfono."
                : $"{watched.Name} ha iniziato a usare il microfono: fermato, o chi ti ascolta sentirebbe la propria voce tornare indietro.";
        }
        catch (COMException)
        {
            // The audio service is restarting: the next round will tell.
        }
        finally
        {
            _micAppsRefreshing = false;
        }
    }

    // Keeps the rows that stay, so the menu does not flicker under the pointer.
    private void Show(ObservableCollection<MicAppViewModel> shown, IEnumerable<AppAudioSource> apps)
    {
        int at = 0;
        foreach (var app in apps)
        {
            int found = -1;
            for (int i = at; i < shown.Count && found < 0; i++)
                if (shown[i].Is(app.Path))
                    found = i;
            if (found < 0)
                shown.Insert(at, new MicAppViewModel(app.Path, app.Name));
            else if (found != at)
                shown.Move(found, at);
            shown[at].IsSounding = app.IsSounding;
            shown[at].IsSelected = app.Path.Equals(MicApp?.Path, StringComparison.OrdinalIgnoreCase);
            at++;
        }
        while (shown.Count > at)
            shown.RemoveAt(at);
    }
}
