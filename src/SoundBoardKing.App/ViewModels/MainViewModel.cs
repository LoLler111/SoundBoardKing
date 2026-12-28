using System.Collections;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using System.Xml;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SoundBoardKing.App.Hotkeys;
using SoundBoardKing.App.Services;
using SoundBoardKing.Audio;
using SoundBoardKing.Audio.MicFx;
using SoundBoardKing.Core.Import;
using SoundBoardKing.Core.Models;
using SoundBoardKing.Core.Storage;

namespace SoundBoardKing.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly ProfileStorage _storage;
    private readonly AudioEngine _engine;
    private readonly ApoMicFeed _micFeed;
    private readonly VoiceSpectrum _voiceSpectrum;
    private readonly HotkeyService _hotkeys;
    private readonly IDialogService _dialogs;
    private readonly DispatcherTimer _saveTimer;
    private readonly DispatcherTimer _progressTimer;
    private readonly DispatcherTimer _micTimer;
    private readonly Dictionary<Guid, SoundItemViewModel> _soundsById = [];

    private SoundLibrary _library = new();
    private AppSettings _settings = new();
    private CategoryNodeViewModel? _allSoundsNode;
    private bool _initialized;
    private bool _canSaveProfile = true;

    [ObservableProperty]
    private IReadOnlyList<SoundItemViewModel> visibleSounds = [];

    [ObservableProperty]
    private SoundItemViewModel? selectedSound;

    [ObservableProperty]
    private CategoryNodeViewModel? selectedCategory;

    [ObservableProperty]
    private string searchText = "";

    [ObservableProperty]
    private int hotbarPage;

    [ObservableProperty]
    private bool isPlaying;

    [ObservableProperty]
    private bool isPaused;

    [ObservableProperty]
    private string statusText = "";

    [ObservableProperty]
    private string micStatusText = "Microfono: …";

    [ObservableProperty]
    private bool isMicActive;

    /// <summary>The colour of the dot on the mic button: "active", "idle", "off", "problem" or "missing".</summary>
    [ObservableProperty]
    private string micIndicator = "missing";

    public MainViewModel(
        ProfileStorage storage,
        AudioEngine engine,
        ApoMicFeed micFeed,
        HotkeyService hotkeys,
        IDialogService dialogs,
        UpdateService updates)
    {
        _storage = storage;
        _updates = updates;
        _engine = engine;
        _micFeed = micFeed;
        _voiceSpectrum = new VoiceSpectrum(micFeed);
        _hotkeys = hotkeys;
        _dialogs = dialogs;

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _saveTimer.Tick += (_, _) => SaveNow();
        _progressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _progressTimer.Tick += (_, _) => UpdateProgress();
        _micTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _micTimer.Tick += (_, _) => UpdateMicStatus();

        for (int slot = 0; slot < Hotbar.SlotsPerPage; slot++)
            HotbarSlots.Add(new HotbarSlotViewModel(slot));

        _engine.PlaybackStarted += OnPlaybackStarted;
        _engine.PlaybackEnded += OnPlaybackEnded;
        _engine.OutputFailed += (_, ex) => StatusText = $"Dispositivo audio non disponibile: {ex.Message}";
        _engine.AppCaptureFailed += OnAppCaptureFailed;
    }

    public ObservableCollection<CategoryNodeViewModel> CategoryRoots { get; } = [];
    public ObservableCollection<HotbarSlotViewModel> HotbarSlots { get; } = [];

    /// <summary>Every sound playing right now, oldest first; each gets its own bar.</summary>
    public ObservableCollection<PlayingSoundViewModel> NowPlaying { get; } = [];

    public string LibrarySummary
    {
        get
        {
            int missing = _soundsById.Values.Count(s => s.IsMissing);
            return missing == 0
                ? $"{_library.Sounds.Count} suoni"
                : $"{_library.Sounds.Count} suoni · {missing} file mancanti";
        }
    }

    public double SpeakerVolume
    {
        get => _settings.SpeakerVolume * 100;
        set
        {
            var volume = (float)Math.Clamp(value / 100, 0, 1);
            if (Math.Abs(volume - _settings.SpeakerVolume) < 0.0001f)
                return;
            _settings.SpeakerVolume = volume;
            _engine.SpeakerVolume = volume;
            OnPropertyChanged();
            ScheduleSave();
        }
    }

    /// <summary>Spectrum of what the speakers play, for the meter behind the volume slider.</summary>
    public Action<float[]> SpeakerSpectrum => _engine.ReadSpeakerSpectrum;

    /// <summary>Spectrum of only what goes into the microphone.</summary>
    public Action<float[]> MicSpectrum => _engine.ReadMicSpectrum;

    /// <summary>Spectrum of the voice in the microphone, while some app records it.</summary>
    public Action<float[]> VoiceSpectrum => _voiceSpectrum.Read;

    public double MicVolume
    {
        get => _settings.MicVolume * 100;
        set
        {
            var volume = (float)Math.Clamp(value / 100, 0, 1);
            if (Math.Abs(volume - _settings.MicVolume) < 0.0001f)
                return;
            _settings.MicVolume = volume;
            _engine.MicVolume = volume;
            OnPropertyChanged();
            ScheduleSave();
        }
    }

    /// <summary>The choices of the effect menu, with the current one ticked.</summary>
    public IReadOnlyList<EffectOptionViewModel> EffectOptions { get; } =
        Enum.GetValues<SoundEffect>().Select(e => new EffectOptionViewModel(e)).ToList();

    /// <summary>Voice effect of the sounds, the ones already playing too.</summary>
    public SoundEffect SoundEffect
    {
        get => _settings.SoundEffect;
        set
        {
            if (value == _settings.SoundEffect)
                return;
            _settings.SoundEffect = value;
            _engine.EffectControl.Effect = value;
            foreach (var option in EffectOptions)
                option.IsSelected = option.Effect == value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SoundEffectLabel));
            OnPropertyChanged(nameof(HasEffect));
            PushVoiceEffect();
            EffectChanged?.Invoke(this, EventArgs.Empty);
            ScheduleSave();
        }
    }

    public string SoundEffectLabel => EffectOptionViewModel.LabelOf(SoundEffect);

    public bool HasEffect => SoundEffect != SoundEffect.None;

    /// <summary>Sounds only, voice only, both or nothing; the button steps through them.</summary>
    public EffectTarget EffectTarget
    {
        get => _settings.EffectTarget;
        set
        {
            if (value == _settings.EffectTarget)
                return;
            _settings.EffectTarget = value;
            ApplyEffectTarget();
            OnPropertyChanged();
            OnPropertyChanged(nameof(EffectTargetLabel));
            EffectChanged?.Invoke(this, EventArgs.Empty);
            ScheduleSave();
        }
    }

    public string EffectTargetLabel => EffectTargetOptionViewModel.ShortLabelOf(EffectTarget);

    private bool EffectOnSounds => EffectTarget is EffectTarget.Sounds or EffectTarget.Both;
    private bool EffectOnVoice => EffectTarget is EffectTarget.Voice or EffectTarget.Both;

    /// <summary>The choices of the "where" menu, with the current one ticked.</summary>
    public IReadOnlyList<EffectTargetOptionViewModel> EffectTargetOptions { get; } =
        Enum.GetValues<EffectTarget>().Select(t => new EffectTargetOptionViewModel(t)).ToList();

    [RelayCommand]
    private void SetEffectTarget(EffectTargetOptionViewModel? option)
    {
        if (option is not null)
            EffectTarget = option.Target;
    }

    private void ApplyEffectTarget()
    {
        foreach (var option in EffectTargetOptions)
            option.IsSelected = option.Target == EffectTarget;
        _engine.EffectControl.SoundsEnabled = EffectOnSounds;
        PushVoiceEffect();
    }

    // Also the heartbeat the mic module waits for: called every second by the mic timer.
    private void PushVoiceEffect() =>
        _micFeed.SetVoiceEffect(EffectOnVoice ? (int)SoundEffect : 0, _settings.EffectAmount);

    /// <summary>Effect strength 0-100 for the knob; also changes the sounds already playing.</summary>
    public double EffectAmount
    {
        get => _settings.EffectAmount * 100;
        set
        {
            float amount = (float)Math.Clamp(value / 100, 0, 1);
            if (amount == _settings.EffectAmount)
                return;
            _settings.EffectAmount = amount;
            _engine.EffectControl.Amount = amount;
            OnPropertyChanged();
            OnPropertyChanged(nameof(EffectAmountPercent));
            PushVoiceEffect();
            EffectChanged?.Invoke(this, EventArgs.Empty);
            ScheduleSave();
        }
    }

    public int EffectAmountPercent => (int)Math.Round(_settings.EffectAmount * 100);

    /// <summary>
    /// Pad across, -100 (half speed) .. 0 (normal) .. 100 (double speed), for every sound, the
    /// ones playing too; the pitch stays. Not saved: the next start always plays at normal speed.
    /// </summary>
    public double PadSpeed
    {
        get => Math.Log2(_engine.EffectControl.Speed) * 100;
        set
        {
            float speed = (float)Math.Pow(2, Math.Clamp(value, -100, 100) / 100);
            if (Math.Abs(speed - _engine.EffectControl.Speed) < 0.0005f)
                return;
            _engine.EffectControl.Speed = speed;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SpeedText));
            EffectChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public float PlaybackSpeed => _engine.EffectControl.Speed;

    public string SpeedText => $"×{_engine.EffectControl.Speed:0.00}";

    /// <summary>
    /// Pad height, -100 (an octave lower) .. 0 (normal) .. 100 (an octave higher), for every sound,
    /// the ones playing too; the speed stays. Not saved, like the speed.
    /// </summary>
    public double PadPitch
    {
        get => Math.Log2(_engine.EffectControl.Pitch) * 100;
        set
        {
            float pitch = (float)Math.Pow(2, Math.Clamp(value, -100, 100) / 100);
            if (Math.Abs(pitch - _engine.EffectControl.Pitch) < 0.0005f)
                return;
            _engine.EffectControl.Pitch = pitch;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PitchText));
            EffectChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public float PlaybackPitch => _engine.EffectControl.Pitch;

    /// <summary>The pitch in semitones: "tono +3", "tono 0".</summary>
    public string PitchText => $"tono {Math.Round(12 * Math.Log2(_engine.EffectControl.Pitch)):+0;-0;0}";

    /// <summary>Back to normal speed and pitch.</summary>
    [RelayCommand]
    private void ResetPad()
    {
        PadSpeed = 0;
        PadPitch = 0;
    }

    [RelayCommand]
    private void SetSoundEffect(EffectOptionViewModel? option)
    {
        if (option is not null)
            SoundEffect = option.Effect;
    }

    /// <summary>Whether sounds are also sent into the microphone (when the module is active).</summary>
    public bool PlayOnMic
    {
        get => _settings.PlayOnMic;
        set
        {
            if (value == _settings.PlayOnMic)
                return;
            _settings.PlayOnMic = value;
            if (!value)
                StopMicApp(); // off means nothing of ours in the microphone
            OnPropertyChanged();
            UpdateMicStatus();
            ScheduleSave();
        }
    }

    /// <summary>Whether a new sound plays over the ones already playing instead of stopping them.</summary>
    public bool AllowOverlap
    {
        get => _settings.AllowOverlap;
        set
        {
            if (value == _settings.AllowOverlap)
                return;
            _settings.AllowOverlap = value;
            OnPropertyChanged();
            ScheduleSave();
        }
    }

    public void Initialize()
    {
        LoadProfile();

        _engine.SpeakerVolume = _settings.SpeakerVolume;
        _engine.MicVolume = _settings.MicVolume;
        _engine.LevelingEnabled = _settings.LevelSounds;
        _engine.SetOutputDevice(_storage.Local.OutputDeviceId);
        HotbarPage = Math.Clamp(_settings.HotbarPage, 0, Hotbar.PageCount - 1);
        OnPropertyChanged(nameof(SpeakerVolume));
        OnPropertyChanged(nameof(MicVolume));
        OnPropertyChanged(nameof(PlayOnMic));
        OnPropertyChanged(nameof(AllowOverlap));
        foreach (var option in EffectOptions)
            option.IsSelected = option.Effect == _settings.SoundEffect;
        OnPropertyChanged(nameof(SoundEffect));
        OnPropertyChanged(nameof(SoundEffectLabel));
        _engine.EffectControl.Amount = _settings.EffectAmount;
        _engine.EffectControl.Effect = _settings.SoundEffect;
        OnPropertyChanged(nameof(EffectAmount));
        OnPropertyChanged(nameof(EffectAmountPercent));
        OnPropertyChanged(nameof(HasEffect));
        ApplyEffectTarget();
        OnPropertyChanged(nameof(EffectTarget));
        OnPropertyChanged(nameof(EffectTargetLabel));
        InitializeMicApp();
        UpdateMicStatus();
        _micTimer.Start();

        RebuildAll();
        RegisterHotkeys();
        _initialized = true;

        CheckGpuCrash();
        if (_library.Sounds.Count == 0 && StatusText.Length == 0)
            StatusText = "Libreria vuota: trascina qui dei file audio, o importa la lista di SoundPad dalle impostazioni.";
        MeasureLoudness();
    }

    // ---- Playback ----------------------------------------------------------------------------

    [RelayCommand]
    private void PlaySound(SoundItemViewModel? sound)
    {
        sound ??= SelectedSound;
        if (sound is not null)
            TryPlay(sound);
    }

    /// <summary>Preview: only in the headphones, never in the microphone.</summary>
    [RelayCommand]
    private void PreviewSound(SoundItemViewModel? sound)
    {
        sound ??= SelectedSound;
        if (sound is not null)
            TryPlay(sound, PlayTarget.Speakers);
    }

    [RelayCommand]
    private void PlaySoundOnMic(SoundItemViewModel? sound)
    {
        sound ??= SelectedSound;
        if (sound is not null)
            TryPlay(sound, PlayTarget.Mic);
    }

    /// <summary>Returns why the sound could not start (also shown in the status bar), or null.</summary>
    private string? TryPlay(SoundItemViewModel sound, PlayTarget target = PlayTarget.Default)
    {
        if (target == PlayTarget.Mic && !_engine.IsMicAvailable)
            return StatusText = "Microfono non disponibile: installa il modulo dalle impostazioni.";
        try
        {
            _engine.Play(sound.Model.Path, new PlayRequest(
                sound.Id,
                sound.Model.Volume,
                Speakers: target != PlayTarget.Mic,
                Mic: target switch
                {
                    PlayTarget.Speakers => false,
                    PlayTarget.Mic => true,
                    _ => _settings.PlayOnMic && _engine.IsMicAvailable,
                },
                AllowOverlap: _settings.AllowOverlap,
                LevelGain: LevelGainOf(sound.Model)));
            if (target != PlayTarget.Speakers) // previews do not count as uses
            {
                sound.Model.PlayCount++;
                sound.Model.LastPlayed = DateTime.UtcNow;
                ScheduleSave();
            }
            return null;
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            sound.RefreshFileState();
            OnPropertyChanged(nameof(LibrarySummary));
            StatusText = sound.IsMissing
                ? $"File non trovato: {sound.Model.Path}"
                : $"Impossibile riprodurre \"{sound.Title}\": {ex.Message}";
            return StatusText;
        }
    }

    [RelayCommand]
    private void Stop() => _engine.StopAll();

    [RelayCommand]
    private void TogglePause()
    {
        _engine.TogglePause();
        PauseChanged();
    }

    /// <summary>Pauses or resumes one of the sounds in the playback bar.</summary>
    [RelayCommand]
    private void PauseOne(PlayingSoundViewModel? item)
    {
        if (item is null)
            return;
        _engine.TogglePause(item.Playback);
        PauseChanged();
    }

    private void PauseChanged()
    {
        foreach (var item in NowPlaying)
            item.Refresh();
        IsPaused = _engine.IsPaused;
        RaisePlaybackChanged();
    }

    /// <summary>Stops one of the sounds in the playback bar.</summary>
    [RelayCommand]
    private void StopOne(PlayingSoundViewModel? item)
    {
        if (item is not null)
            _engine.Stop(item.Playback);
    }

    private long _lastSeekAt;

    /// <summary>
    /// Moves a sound of the playback bar to <paramref name="seconds"/>. While the bar is dragged the
    /// sound follows a few times a second; <paramref name="final"/> (let go) always lands and tells the phones.
    /// </summary>
    public void SeekPlayback(PlayingSoundViewModel item, double seconds, bool final)
    {
        if (!item.Playback.CanSeek)
            return;
        item.ShowSeek(seconds);
        long now = Environment.TickCount64;
        if (!final && now - _lastSeekAt < 100)
            return;
        _lastSeekAt = now;
        _engine.Seek(item.Playback, TimeSpan.FromSeconds(seconds));
        if (final)
            RaisePlaybackChanged();
    }

    /// <summary>
    /// Esc: pauses the last sound started; pressed again on that paused sound, stops it. The next Esc then
    /// pauses the one before it, and so on.
    /// </summary>
    [RelayCommand]
    private void StopLatest()
    {
        // A stopped sound leaves the bar only when the audio thread ends it, so skip those.
        if (NowPlaying.LastOrDefault(p => !p.Playback.IsStopping) is not { } item)
            return;
        if (item.Playback.IsPaused)
            _engine.Stop(item.Playback);
        else
            PauseOne(item);
    }

    private void OnPlaybackStarted(object? sender, Playback playback)
    {
        var sound = playback.Tag is Guid id ? _soundsById.GetValueOrDefault(id) : null;
        if (sound is not null)
            sound.IsPlaying = true;

        var item = new PlayingSoundViewModel(playback, sound?.Title ?? (playback.Tag as SpokenTextTag)?.Title ?? "");
        item.Refresh();
        NowPlaying.Add(item);
        UpdateNowPlaying();
    }

    private void OnPlaybackEnded(object? sender, Playback playback)
    {
        // The same sound may already have been restarted, so check before clearing the marker.
        if (playback.Tag is Guid id && _soundsById.TryGetValue(id, out var sound) && !_engine.IsPlayingTag(id))
            sound.IsPlaying = false;

        if (NowPlaying.FirstOrDefault(p => p.Playback == playback) is { } item)
            NowPlaying.Remove(item);
        UpdateNowPlaying();
    }

    private void UpdateNowPlaying()
    {
        IsPlaying = NowPlaying.Count > 0;
        IsPaused = _engine.IsPaused;
        if (IsPlaying)
            _progressTimer.Start();
        else
            _progressTimer.Stop();
        RaisePlaybackChanged();
    }

    private void UpdateProgress()
    {
        foreach (var item in NowPlaying)
            item.Refresh();
    }

    private void UpdateMicStatus()
    {
        PushVoiceEffect();
        var status = _micFeed.GetStatus();
        if (status.State != _micState || PlayOnMic != _micReportedEnabled)
        {
            _micState = status.State;
            _micReportedEnabled = PlayOnMic;
            MicChanged?.Invoke(this, CurrentMic());
        }
        IsMicActive = PlayOnMic && status.State == MicFxState.Active;
        MicIndicator = !PlayOnMic ? "off"
            : status.State switch
            {
                MicFxState.Active => "active",
                MicFxState.Idle => "idle",
                MicFxState.Incompatible or MicFxState.AccessDenied => "problem",
                _ => "missing",
            };
        MicStatusText = !PlayOnMic
            ? "Microfono: spento"
            : status.State switch
            {
                MicFxState.Active => "Microfono: attivo",
                MicFxState.Idle => "Microfono: in attesa",
                MicFxState.Incompatible => "Microfono: reinstalla il modulo",
                MicFxState.AccessDenied => "Microfono: accesso negato",
                _ => "Microfono: non installato",
            };
        UpdateMicApp();
    }

    // ---- Hotbar ------------------------------------------------------------------------------

    /// <summary>Favourites came from a SoundPad list whose hotbar rows were this wide: the view lays them out the same.</summary>
    public event EventHandler<int>? HotbarImported;

    partial void OnHotbarPageChanged(int value)
    {
        RefreshHotbar();
        _settings.HotbarPage = value;
        ScheduleSave();
    }

    [RelayCommand]
    private void NextHotbarPage() => HotbarPage = (HotbarPage + 1) % Hotbar.PageCount;

    [RelayCommand]
    private void PreviousHotbarPage() => HotbarPage = (HotbarPage + Hotbar.PageCount - 1) % Hotbar.PageCount;

    [RelayCommand]
    private void PlayHotbarSlot(HotbarSlotViewModel? slot)
    {
        if (slot?.Sound is { } sound)
            PlaySound(sound);
    }

    [RelayCommand]
    private void PreviewHotbarSlot(HotbarSlotViewModel? slot)
    {
        if (slot?.Sound is { } sound)
            TryPlay(sound, PlayTarget.Speakers);
    }

    [RelayCommand]
    private void PlayHotbarSlotOnMic(HotbarSlotViewModel? slot)
    {
        if (slot?.Sound is { } sound)
            TryPlay(sound, PlayTarget.Mic);
    }

    [RelayCommand]
    private void ClearHotbarSlot(HotbarSlotViewModel? slot)
    {
        if (slot is null)
            return;
        _library.Hotbar.Set(HotbarPage, slot.Slot, null);
        slot.Sound = null;
        LibraryEdited();
    }

    public void AssignHotbarSlot(HotbarSlotViewModel slot, SoundItemViewModel sound)
    {
        _library.Hotbar.Set(HotbarPage, slot.Slot, sound.Id);
        slot.Sound = sound;
        LibraryEdited();
    }

    [RelayCommand]
    private void AddToHotbar(SoundItemViewModel? sound)
    {
        sound ??= SelectedSound;
        if (sound is null)
            return;
        var free = HotbarSlots.FirstOrDefault(s => s.IsEmpty);
        if (free is null)
        {
            StatusText = $"La pagina {HotbarPage + 1} dei preferiti è piena: trascina il suono su uno slot per sostituirlo.";
            return;
        }
        AssignHotbarSlot(free, sound);
        StatusText = $"\"{sound.Title}\" aggiunto ai preferiti (pagina {HotbarPage + 1}, slot {free.Number}).";
    }

    private void RefreshHotbar()
    {
        var categories = _library.CategoryOfSounds();
        foreach (var slot in HotbarSlots)
        {
            var id = _library.Hotbar.Get(HotbarPage, slot.Slot);
            slot.Sound = id is Guid soundId ? _soundsById.GetValueOrDefault(soundId) : null;
            slot.Category = slot.Sound is { } sound && categories.TryGetValue(sound.Id, out var category) ? category.Name : "";
        }
    }

    // ---- Library -----------------------------------------------------------------------------

    [RelayCommand]
    private async Task ImportSplAsync()
    {
        var path = _dialogs.OpenSplFile(_storage.Local.LastImportFolder);
        if (path is null)
            return;
        if (_library.Sounds.Count > 0 &&
            !_dialogs.Confirm($"La libreria attuale ({_library.Sounds.Count} suoni) verrà sostituita dalla lista importata. Continuare?"))
            return;

        StatusText = "Importazione in corso… 0%";
        bool importing = true;
        var progress = new Progress<int>(percent =>
        {
            // Reports arrive asynchronously, so ignore any that land after the import finished.
            if (importing)
                StatusText = $"Importazione in corso… {percent}%";
        });
        SplImportResult result;
        try
        {
            result = await Task.Run(() => SplImporter.Import(path, progress));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or XmlException)
        {
            importing = false;
            StatusText = "";
            _dialogs.ShowError($"Importazione non riuscita: {ex.Message}");
            return;
        }
        importing = false;

        _engine.StopAll();
        _library = result.Library;
        _storage.Local.LastImportFolder = Path.GetDirectoryName(path);
        HotbarPage = 0;
        HotbarImported?.Invoke(this, result.HotbarColumns);
        RebuildAll();
        RegisterHotkeys();
        SaveNow();
        NotifyLibraryChanged();

        var message = $"Importati {_library.Sounds.Count} suoni, {_library.EnumerateCategories().Count()} categorie " +
                      $"e {_library.Hotbar.Slots.Count} preferiti.";
        if (result.MissingFiles > 0)
            message += $"\n\n{result.MissingFiles} file non trovati: sono evidenziati in rosso nella lista.";
        if (result.Warnings.Count > 0)
            message += $"\n\nAvvisi:\n{string.Join("\n", result.Warnings.Take(8))}";
        StatusText = $"Importati {_library.Sounds.Count} suoni da {Path.GetFileName(path)}.";
        _dialogs.ShowInfo(message);
        MeasureLoudness();
    }

    [RelayCommand]
    private async Task AddFilesAsync()
    {
        var files = _dialogs.OpenAudioFiles();
        if (files.Count > 0)
            await AddPathsAsync(files);
    }

    /// <summary>
    /// Adds audio files (folders are scanned recursively) to the library and the selected category,
    /// first copying them into the sounds folder when there is one.
    /// </summary>
    public async Task AddPathsAsync(IEnumerable<string> paths)
    {
        var known = _library.Sounds.Select(s => s.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool folderChosen = OfferSoundFolder();
        var folder = SoundFolderPath;
        if (folder is not null)
            StatusText = "Copia nella cartella dei suoni…";
        var (copied, copyError) = await Task.Run(() => CopyIntoSoundFolder(ExpandAudioFiles(paths), folder));
        var files = copied.Where(f => !known.Contains(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        IncludeInSoundFolder(files);
        if (files.Count == 0)
            StatusText = "Nessun nuovo file audio da aggiungere.";
        else
        {
            StatusText = $"Aggiunta di {files.Count} suoni…";
            var sounds = await Task.Run(() => files.Select(NewSoundFrom).ToList());
            AddToLibrary(sounds, TargetCategory);
            if (copyError is not null)
                StatusText += $" Non ho potuto copiarli tutti nella cartella dei suoni ({copyError}): quelli restano dove sono.";
        }
        if (folderChosen)
            await ScanSoundFolderAsync(atStartup: false, folderChanged: true);
    }

    /// <summary>Puts new sounds in the library and, when given, in <paramref name="target"/>.</summary>
    private void AddToLibrary(IReadOnlyList<Sound> sounds, Category? target)
    {
        foreach (var sound in sounds)
        {
            _library.Sounds.Add(sound);
            target?.SoundIds.Add(sound.Id);
            _soundsById[sound.Id] = new SoundItemViewModel(sound);
        }

        RefreshCounts();
        RefreshVisible();
        LibraryEdited();
        StatusText = target is null
            ? $"Aggiunti {sounds.Count} suoni."
            : $"Aggiunti {sounds.Count} suoni alla categoria \"{target.Name}\".";
        MeasureLoudness();
    }

    // Each file with where it goes in the sounds folder: a dropped folder keeps its name and subfolders.
    private static IEnumerable<(string File, string RelativeTarget)> ExpandAudioFiles(IEnumerable<string> paths)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        foreach (var path in paths)
        {
            if (Directory.Exists(path))
            {
                var root = Path.GetFullPath(path);
                var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(root)); // empty for a whole drive
                foreach (var file in Directory.EnumerateFiles(root, "*", options).Where(AudioFileProbe.IsSupported))
                    yield return (file, Path.Combine(name, Path.GetRelativePath(root, file)));
            }
            else if (File.Exists(path) && AudioFileProbe.IsSupported(path))
            {
                yield return (Path.GetFullPath(path), Path.GetFileName(path));
            }
        }
    }

    [RelayCommand]
    private void RemoveSounds(IList? selection)
    {
        var sounds = GetSelection(selection);
        if (sounds.Count == 0)
            return;
        var question = sounds.Count == 1
            ? $"Rimuovere \"{sounds[0].Title}\" dalla libreria?"
            : $"Rimuovere {sounds.Count} suoni dalla libreria?";
        int downloaded = sounds.Count(s => IsMyinstantsDownload(s.Model.Path));
        var files = downloaded == 0 ? "\nI file audio sul disco non vengono cancellati."
            : downloaded == sounds.Count ? "\nI file scaricati da Myinstants vengono cancellati."
            : "\nI file audio sul disco non vengono cancellati, tranne quelli scaricati da Myinstants.";
        if (SoundFolderPath is { } folder && sounds.Any(s => SoundFolder.Contains(folder, s.Model.Path) && !IsMyinstantsDownload(s.Model.Path)))
            files += "\nQuelli nella cartella dei suoni non verranno riaggiunti cercando nuovi suoni.";
        if (!_dialogs.Confirm(question + files))
            return;

        var ids = sounds.Select(s => s.Id).ToHashSet();
        ExcludeFromSoundFolder(sounds.Select(s => s.Model.Path));
        _library.RemoveSounds(ids);
        foreach (var id in ids)
            _soundsById.Remove(id);
        DeleteUnusedDownloads(sounds.Select(s => s.Model.Path));

        RefreshCounts();
        RefreshVisible();
        RefreshHotbar();
        RegisterHotkeys();
        LibraryEdited();
        StatusText = $"Rimossi {ids.Count} suoni.";
    }

    /// <summary>The view edits the title right in the list: F2 and "Rinomina" ask it to start.</summary>
    public event EventHandler<SoundItemViewModel>? RenameRequested;

    [RelayCommand]
    private void RenameSound(SoundItemViewModel? sound)
    {
        sound ??= SelectedSound;
        if (sound is not null)
            RenameRequested?.Invoke(this, sound);
    }

    public const int MaxTitleLength = 200;

    /// <summary>Changes the title shown in the app and on the phones; the file on disk keeps its name.</summary>
    public bool RenameSound(SoundItemViewModel sound, string title)
    {
        title = title.Trim();
        if (title.Length > MaxTitleLength)
            title = title[..MaxTitleLength];
        if (title.Length == 0 || title == sound.Title)
            return false;
        sound.Title = title;
        LibraryEdited(); // with the "name" order the sound also moves to its new place
        return true;
    }

    /// <summary>Tidies the titles of the selected sounds the way new files are named on import.</summary>
    [RelayCommand]
    private void CleanTitles(IList? selection)
    {
        var changes = GetSelection(selection)
            .Select(s => (sound: s, title: TitleCleaner.Clean(s.Title)))
            .Where(c => c.title != c.sound.Title)
            .ToList();
        if (changes.Count == 0)
        {
            StatusText = "I nomi selezionati sono già puliti.";
            return;
        }
        var preview = string.Join("\n", changes.Take(8).Select(c => $"{c.sound.Title}  →  {c.title}"));
        if (changes.Count > 8)
            preview += $"\n… e altri {changes.Count - 8}";
        if (!_dialogs.Confirm($"Sistemare {changes.Count} nomi?\n\n{preview}\n\nI file sul disco non vengono rinominati."))
            return;
        foreach (var (sound, title) in changes)
            sound.Title = title;
        LibraryEdited();
        StatusText = $"Sistemati {changes.Count} nomi.";
    }

    // ---- Order -------------------------------------------------------------------------------

    /// <summary>The choices of the "order by" menu, with the current list's one ticked.</summary>
    public IReadOnlyList<SortOptionViewModel> SortOptions { get; } =
        Enum.GetValues<SoundSort>().Select(s => new SortOptionViewModel(s)).ToList();

    /// <summary>How the list on screen (all sounds or the selected category) is ordered; each keeps its own.</summary>
    public SoundSort CurrentSort
    {
        get => SelectedCategory?.Model?.Sort ?? _library.Sort;
        set
        {
            if (value == CurrentSort)
                return;
            if (SelectedCategory?.Model is { } category)
                category.Sort = value;
            else
                _library.Sort = value;
            SortChanged();
            LibraryEdited();
        }
    }

    public string CurrentSortLabel => SortOptionViewModel.LabelOf(CurrentSort);

    [RelayCommand]
    private void SetSort(SortOptionViewModel? option)
    {
        if (option is not null)
            CurrentSort = option.Sort;
    }

    private void SortChanged()
    {
        foreach (var option in SortOptions)
            option.IsSelected = option.Sort == CurrentSort;
        OnPropertyChanged(nameof(CurrentSort));
        OnPropertyChanged(nameof(CurrentSortLabel));
    }

    /// <summary>
    /// Drag and drop inside the list: puts <paramref name="sounds"/> right before <paramref name="before"/>
    /// (at the end when null). The list switches to the manual order, starting from the one on screen.
    /// </summary>
    public bool MoveSounds(IReadOnlyList<SoundItemViewModel> sounds, SoundItemViewModel? before)
    {
        if (SearchText.Trim().Length > 0)
        {
            StatusText = "Per spostare i suoni svuota prima la ricerca.";
            return false;
        }
        var moving = sounds.Select(s => s.Id).ToHashSet();
        if (moving.Count == 0 || (before is not null && moving.Contains(before.Id)))
            return false;

        if (SelectedCategory?.Model is { } category)
        {
            category.Sort = SoundSort.Manual;
            MoveIds(category.SoundIds, moving, before?.Id);
        }
        else
        {
            _library.Sort = SoundSort.Manual;
            var ids = _library.Sounds.Select(s => s.Id).ToList();
            MoveIds(ids, moving, before?.Id);
            var byId = _library.Sounds.ToDictionary(s => s.Id);
            _library.Sounds.Clear();
            _library.Sounds.AddRange(ids.Select(id => byId[id]));
        }
        SortChanged();
        LibraryEdited();
        return true;
    }

    private static void MoveIds(List<Guid> ids, HashSet<Guid> moving, Guid? before)
    {
        var moved = ids.Where(moving.Contains).ToList();
        ids.RemoveAll(moving.Contains);
        int index = before is Guid id ? ids.IndexOf(id) : -1;
        ids.InsertRange(index < 0 ? ids.Count : index, moved);
    }

    /// <summary>Whether any sound has an artist: otherwise the column only takes room.</summary>
    public bool HasArtists => _library.Sounds.Any(s => s.Artist.Length > 0);

    [RelayCommand]
    private void OpenFileLocation(SoundItemViewModel? sound)
    {
        sound ??= SelectedSound;
        if (sound is null)
            return;
        if (!File.Exists(sound.Model.Path))
        {
            StatusText = $"File non trovato: {sound.Model.Path}";
            return;
        }
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{sound.Model.Path}\"") { UseShellExecute = true });
    }

    private List<SoundItemViewModel> GetSelection(IList? selection)
    {
        var sounds = selection?.OfType<SoundItemViewModel>().ToList() ?? [];
        if (sounds.Count == 0 && SelectedSound is not null)
            sounds.Add(SelectedSound);
        return sounds;
    }

    // ---- Categories --------------------------------------------------------------------------

    partial void OnSelectedCategoryChanged(CategoryNodeViewModel? value)
    {
        OnPropertyChanged(nameof(IsAllSounds));
        SortChanged();
        RefreshVisible();
    }

    partial void OnSearchTextChanged(string value) => RefreshVisible();

    [RelayCommand]
    private void NewCategory() => CreateCategory(null);

    [RelayCommand]
    private void NewSubcategory() => CreateCategory(TargetCategory);

    // "Senza categoria" is kept by the app: it says so instead of being edited by hand.
    private bool RefuseUncategorized(Category category, string what)
    {
        if (!category.IsUncategorized)
            return false;
        StatusText = $"\"{category.Name}\" {what}: contiene da sola i suoni che non sono in nessun'altra categoria.";
        return true;
    }

    private Category? CreateCategory(Category? parent)
    {
        var name = _dialogs.AskText(
            parent is null ? "Nuova categoria" : $"Nuova sottocategoria di \"{parent.Name}\"",
            "Nome della categoria:")?.Trim();
        if (string.IsNullOrEmpty(name))
            return null;

        var category = new Category { Name = name, Icon = name[..1].ToUpperInvariant() };
        (parent?.Children ?? _library.Categories).Add(category);
        RebuildCategories(select: category);
        LibraryEdited();
        return category;
    }

    [RelayCommand]
    private void RenameCategory()
    {
        if (SelectedCategory is not { Model: { } category } node || RefuseUncategorized(category, "non si rinomina"))
            return;
        var name = _dialogs.AskText("Rinomina categoria", "Nome della categoria:", category.Name)?.Trim();
        if (string.IsNullOrEmpty(name) || name == category.Name)
            return;
        category.Name = name;
        node.NotifyNameChanged();
        RefreshSoundCategories();
        LibraryEdited();
    }

    [RelayCommand]
    private void DeleteCategory()
    {
        if (SelectedCategory?.Model is not { } category || RefuseUncategorized(category, "non si elimina"))
            return;
        if (!_dialogs.Confirm($"Eliminare la categoria \"{category.Name}\" e le sue sottocategorie?\nI suoni restano nella libreria."))
            return;
        _library.RemoveCategory(category);
        RebuildCategories(select: null);
        LibraryEdited();
    }

    public void AddSoundsToCategory(CategoryNodeViewModel node, IReadOnlyList<SoundItemViewModel> sounds)
    {
        if (node.Model is not { } category || RefuseUncategorized(category, "non si riempie a mano"))
            return;
        int added = 0;
        foreach (var sound in sounds.Where(s => !category.SoundIds.Contains(s.Id)))
        {
            category.SoundIds.Add(sound.Id);
            added++;
        }
        if (added == 0)
            return;

        RefreshCounts();
        if (node == SelectedCategory)
            RefreshVisible();
        LibraryEdited();
        StatusText = $"{added} suoni aggiunti a \"{category.Name}\".";
    }

    [RelayCommand]
    private void RemoveFromCategory(IList? selection)
    {
        if (SelectedCategory?.Model is not { } category)
        {
            StatusText = "Seleziona prima una categoria.";
            return;
        }
        if (RefuseUncategorized(category, "si svuota da sola mettendo i suoni in un'altra categoria"))
            return;
        var ids = GetSelection(selection).Select(s => s.Id).ToHashSet();
        if (category.SoundIds.RemoveAll(ids.Contains) == 0)
            return;
        RefreshCounts();
        RefreshVisible();
        LibraryEdited();
    }

    private void RebuildAll()
    {
        _library.SyncUncategorized();
        _library.ApplySorts();
        OnPropertyChanged(nameof(HasArtists));
        _soundsById.Clear();
        foreach (var sound in _library.Sounds)
            _soundsById[sound.Id] = new SoundItemViewModel(sound, checkFile: false);

        RebuildCategories(select: SelectedCategory?.Model);
        RefreshVisible();
        RefreshHotbar();
        OnPropertyChanged(nameof(LibrarySummary));
        _ = RefreshMissingFilesAsync();
    }

    // Off the UI thread: on a cold start checking every file took seconds, with the list still empty.
    private async Task RefreshMissingFilesAsync()
    {
        var sounds = _soundsById.Values.Select(s => (Item: s, s.Model.Path)).ToList();
        var missing = await Task.Run(() => MissingFiles.Find(sounds.Select(s => s.Path)));
        bool changed = false;
        foreach (var (item, path) in sounds)
        {
            // A sound relinked meanwhile has been checked again already.
            if (item.Model.Path != path || item.IsMissing == missing.Contains(path))
                continue;
            item.IsMissing = !item.IsMissing;
            changed = true;
        }
        if (!changed)
            return;
        OnPropertyChanged(nameof(LibrarySummary));
        NotifyLibraryChanged(); // phones mark missing files too
    }

    private void RebuildCategories(Category? select)
    {
        CategoryRoots.Clear();
        _allSoundsNode = new CategoryNodeViewModel(null, null, OnCategoryNodeSelected) { IsExpanded = true };
        CategoryRoots.Add(_allSoundsNode);
        foreach (var category in _library.Categories)
            CategoryRoots.Add(BuildNode(category, null));
        RefreshCounts();

        var target = select is null
            ? null
            : CategoryRoots.SelectMany(n => n.SelfAndDescendants()).FirstOrDefault(n => n.Model == select);
        for (var ancestor = target?.Parent; ancestor is not null; ancestor = ancestor.Parent)
            ancestor.IsExpanded = true;

        var node = target ?? _allSoundsNode;
        node.IsSelected = true;
        SelectedCategory = node;
    }

    private CategoryNodeViewModel BuildNode(Category category, CategoryNodeViewModel? parent)
    {
        var node = new CategoryNodeViewModel(category, parent, OnCategoryNodeSelected);
        foreach (var child in category.Children)
            node.Children.Add(BuildNode(child, node));
        return node;
    }

    private void OnCategoryNodeSelected(CategoryNodeViewModel node) => SelectedCategory = node;

    private void RefreshCounts()
    {
        foreach (var node in CategoryRoots.SelectMany(n => n.SelfAndDescendants()))
            node.Count = node.Model?.SoundIds.Count ?? _library.Sounds.Count;
        OnPropertyChanged(nameof(LibrarySummary));
        RefreshSoundCategories();
    }

    /// <summary>True on "Tutti i suoni": the list then also shows each sound's categories.</summary>
    public bool IsAllSounds => SelectedCategory?.Model is null;

    // Subcategories with their path ("Meme › Italiani"), so two with the same name stay apart.
    private void RefreshSoundCategories()
    {
        var names = new Dictionary<Guid, List<string>>();
        void Visit(Category category, string path)
        {
            foreach (var id in category.SoundIds)
            {
                if (!names.TryGetValue(id, out var list))
                    names[id] = list = [];
                if (!list.Contains(path))
                    list.Add(path);
            }
            foreach (var child in category.Children)
                Visit(child, $"{path} › {child.Name}");
        }
        foreach (var category in _library.Categories)
            Visit(category, category.Name);

        foreach (var sound in _soundsById.Values)
            sound.Categories = names.TryGetValue(sound.Id, out var list) ? string.Join(", ", list) : "";
    }

    private void RefreshVisible()
    {
        // A search always looks in the whole library, whatever category is open.
        var search = new SoundSearch(SearchText);
        IEnumerable<SoundItemViewModel> sounds = !search.IsEmpty
            ? _library.Sounds.Select(s => _soundsById[s.Id]).Where(s => search.Matches(s.Title, s.Artist))
            : SelectedCategory?.Model is { } category
                ? category.SoundIds.Select(id => _soundsById.GetValueOrDefault(id)).OfType<SoundItemViewModel>()
                : _library.Sounds.Select(s => _soundsById[s.Id]);
        // Same sounds in the same order: keep the list as it is, with its selection and scroll position.
        var list = sounds.ToList();
        if (!list.SequenceEqual(VisibleSounds))
            VisibleSounds = list;
    }

    // ---- Hotkeys and settings ----------------------------------------------------------------

    [RelayCommand]
    private void AssignHotkey(SoundItemViewModel? sound)
    {
        sound ??= SelectedSound;
        if (sound is null)
            return;
        var result = _dialogs.CaptureHotkey($"Tasto rapido per \"{sound.Title}\"", sound.Hotkey);
        if (result is null)
            return;

        var hotkey = result.Length == 0 ? null : result;
        if (hotkey is not null)
            ReleaseHotkey(hotkey, except: sound);
        sound.Hotkey = hotkey;
        RegisterHotkeys();
        LibraryEdited();
    }

    /// <summary>A combination can do only one thing: take it away from whoever had it.</summary>
    private void ReleaseHotkey(string hotkey, SoundItemViewModel? except)
    {
        foreach (var sound in _soundsById.Values)
        {
            if (sound != except && string.Equals(sound.Hotkey, hotkey, StringComparison.OrdinalIgnoreCase))
                sound.Hotkey = null;
        }
        if (string.Equals(_settings.StopHotkey, hotkey, StringComparison.OrdinalIgnoreCase))
            _settings.StopHotkey = null;
        if (string.Equals(_settings.PauseHotkey, hotkey, StringComparison.OrdinalIgnoreCase))
            _settings.PauseHotkey = null;
    }

    private void RegisterHotkeys()
    {
        _hotkeys.UnregisterAll();
        var failed = new List<string>();

        void Register(string? text, Action action, string label)
        {
            if (string.IsNullOrWhiteSpace(text))
                return;
            if (!HotkeyGesture.TryParse(text, out var gesture) || !_hotkeys.Register(gesture, action))
                failed.Add($"{text} ({label})");
        }

        Register(_settings.StopHotkey, Stop, "ferma");
        Register(_settings.PauseHotkey, TogglePause, "pausa");
        foreach (var sound in _soundsById.Values)
            Register(sound.Hotkey, () => PlaySound(sound), sound.Title);

        if (failed.Count > 0)
            StatusText = "Tasti rapidi non disponibili (forse usati da un'altra app): " + string.Join(", ", failed);
    }

    [RelayCommand]
    private void OpenSettings()
    {
        var devices = new List<AudioDevice> { new("", "Predefinito di Windows") };
        try
        {
            devices.AddRange(AudioEngine.GetOutputDevices());
        }
        catch (COMException ex)
        {
            StatusText = $"Impossibile elencare i dispositivi audio: {ex.Message}";
        }

        var model = new SettingsDialogModel(devices, this, this)
        {
            SelectedDevice = devices.FirstOrDefault(d => d.Id == (_storage.Local.OutputDeviceId ?? "")) ?? devices[0],
            LevelSounds = _settings.LevelSounds,
            StopHotkey = _settings.StopHotkey,
            PauseHotkey = _settings.PauseHotkey,
            SoundsFolder = _settings.SoundsFolder ?? "",
        };
        bool accepted = _dialogs.EditSettings(model);
        UpdateMicStatus(); // the module may have been installed or removed from the dialog
        if (model.RestartRequested)
        {
            RestartRequested?.Invoke(this, EventArgs.Empty);
            return;
        }
        if (!accepted)
            return;

        var deviceId = string.IsNullOrEmpty(model.SelectedDevice?.Id) ? null : model.SelectedDevice.Id;
        if (deviceId != _storage.Local.OutputDeviceId)
        {
            _storage.Local.OutputDeviceId = deviceId;
            _engine.SetOutputDevice(deviceId);
        }
        _settings.LevelSounds = model.LevelSounds;
        _engine.LevelingEnabled = model.LevelSounds;

        var stop = model.StopHotkey;
        var pause = string.Equals(model.PauseHotkey, stop, StringComparison.OrdinalIgnoreCase) ? null : model.PauseHotkey;
        _settings.StopHotkey = null;
        _settings.PauseHotkey = null;
        if (stop is not null)
            ReleaseHotkey(stop, except: null);
        if (pause is not null)
            ReleaseHotkey(pause, except: null);
        _settings.StopHotkey = stop;
        _settings.PauseHotkey = pause;

        var soundsFolder = model.SoundsFolder.Trim();
        var previousSoundsFolder = SoundFolderPath;
        _settings.SoundsFolder = soundsFolder.Length == 0 ? null : soundsFolder;
        // Only another place counts: switching between "..\Suoni" and its full path changes nothing.
        bool newSoundsFolder = SoundFolderPath is { } current
            && !string.Equals(current, previousSoundsFolder, StringComparison.OrdinalIgnoreCase);

        RegisterHotkeys();
        ScheduleSave();
        if (newSoundsFolder)
            _ = ScanSoundFolderAsync(atStartup: false, folderChanged: true, previousSoundsFolder);
        if (model.UpdateRestartRequested)
            RestartToUpdate(); // "Riavvia e aggiorna" also confirms the dialog
        else if (model.ImportSplRequested)
            ImportSplCommand.Execute(null); // so does "Importa…"
    }

    // ---- Persistence -------------------------------------------------------------------------

    private void ScheduleSave()
    {
        if (!_initialized)
            return;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void SaveNow()
    {
        _saveTimer.Stop();
        try
        {
            _storage.SaveLocal();
            if (_canSaveProfile)
                _storage.Save(CurrentProfile());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText = $"Salvataggio non riuscito: {ex.Message}";
        }
    }

    public void Dispose()
    {
        _loudnessCancel.Cancel();
        _progressTimer.Stop();
        _micTimer.Stop();
        _micAppLevelTimer.Stop();
        if (_initialized)
            SaveNow();
        _micFeed.SetVoiceEffect(0, 0); // the voice goes back to normal at once, not after the timeout
        _hotkeys.Dispose();
        _engine.Dispose();
        _speech.Dispose();
        DeletePendingDownloads(); // nothing plays them any more
        ApplyDownloadedUpdate();
    }
}
