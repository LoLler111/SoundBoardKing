using System.ComponentModel;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;

namespace SoundBoardKing.MicSetup;

/// <summary>Where in the capture chain the APO is attached. Values are the FX property ids.</summary>
public enum FxSlot
{
    /// <summary>Picks <see cref="Sfx"/> or <see cref="Lfx"/> from the effects the driver already declares.</summary>
    Auto = 0,

    /// <summary>Windows 7-style local (pre-mix) effect, used by drivers without signal processing modes.</summary>
    Lfx = 1,

    /// <summary>Windows 7-style global (post-mix) effect.</summary>
    Gfx = 2,

    /// <summary>Per-stream effect: one instance per application capturing.</summary>
    Sfx = 5,

    /// <summary>Per-mode effect (default, communications…).</summary>
    Mfx = 6,

    /// <summary>Endpoint effect: one instance for the microphone, also applied to raw streams.</summary>
    Efx = 7,
}

internal sealed class MicInstaller(Action<string> log)
{
    public const string Clsid = "{228F867B-1B0E-46D9-A9B4-2338E70D1F42}";
    public const string StateKeyPath = @"SOFTWARE\SoundBoardKing\MicFx";

    private const string CaptureRoot = @"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Capture";
    private const string AudioPolicyKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Audio";
    private const string FxPropertyFormat = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d}";
    private const string ModesPropertyFormat = "{d3993a3f-99c2-4402-b5ec-a92a0367664b}";
    // Default (ordinary recording), communications (call apps) and speech (voice recognition).
    private static readonly string[] OwnModes =
    [
        "{C18E2F7E-933D-4965-B7D1-1EEF228D2AF3}",
        "{98951333-B9CD-48B1-A0A3-FF40682D73F7}",
        "{FC1CFC9B-B9D1-4CFA-B5BE-DB5D6F5A8F8E}",
    ];
    private const string DisableSysFx = "{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},5";
    private const string FxStore = "FxProperties";
    private const string PropertiesStore = "Properties";
    private const string DllName = "SbkMicFx.dll";

    private static string InstallDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "SoundBoardKing", "MicFx");

    private static string DataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SoundBoardKing");

    /// <summary>"{0.0.1.00000000}.{guid}" → "{guid}"; only capture devices are accepted.</summary>
    public static string EndpointGuid(string deviceId)
    {
        if (!deviceId.StartsWith("{0.0.1.", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"\"{deviceId}\" non è un dispositivo di registrazione.");
        var guid = deviceId[(deviceId.LastIndexOf('.') + 1)..];
        if (!Guid.TryParse(guid, out _))
            throw new ArgumentException($"Id dispositivo non valido: {deviceId}");
        return guid;
    }

    public void Install(string deviceId, FxSlot slot, string sourceDll)
    {
        var guid = EndpointGuid(deviceId);
        var endpointPath = $@"{CaptureRoot}\{guid}";
        using (var probe = Registry.LocalMachine.OpenSubKey(endpointPath))
        {
            if (probe is null)
                throw new InvalidOperationException($"Microfono non trovato nel registro: {deviceId}");
        }

        PrepareDataDirectory();
        var dll = CopyDll(sourceDll);
        ComRegistration.Register(dll);
        log($"APO registrata: {dll}");

        using var state = Registry.LocalMachine.CreateSubKey(StateKeyPath);
        state.SetValue("InstallPath", dll);
        DisableProtectedAudioDg(state);

        using var backupKey = state.CreateSubKey($@"Endpoints\{guid}");
        var backup = new EndpointBackup(backupKey);
        backupKey.SetValue("DeviceId", deviceId);
        // Kept for the app: Windows may forget the microphone (another USB port gives it a new id).
        var name = DeviceName(endpointPath);
        backupKey.SetValue("Name", name);

        // Make the endpoint writable first: creating FxProperties needs it.
        RegistryAccess.OpenWritable(endpointPath, sddl => backup.SaveSecurity("", sddl)).Dispose();

        using (var fx = OpenOrCreateChild(endpointPath, FxStore, backup))
        {
            // Reinstalling (e.g. with another slot) starts again from the original values.
            backup.Restore(FxStore, fx);
            if (slot == FxSlot.Auto)
            {
                slot = ChooseSlot(fx);
                log($"Posizione scelta automaticamente: {slot}.");
            }
            backupKey.SetValue("Slot", slot.ToString());
            ApplySlot(fx, slot, backup);
        }

        using (var properties = OpenOrCreateChild(endpointPath, PropertiesStore, backup))
        {
            backup.SaveOriginal(PropertiesStore, properties, DisableSysFx);
            properties.SetValue(DisableSysFx, 0, RegistryValueKind.DWord);
            log("Miglioramenti audio attivati sul microfono.");
        }

        ForgetGoneDevices();
        AudioService.Restart(log);
        log($"Installazione completata su {name} {deviceId} ({slot}).");
    }

    /// <summary>
    /// Puts a new <paramref name="sourceDll"/> in place of the installed copy, e.g. after an app update,
    /// keeping every microphone as it is. The audio service restarts to load it.
    /// </summary>
    public void Refresh(string sourceDll)
    {
        if (!InstalledDevices().Any())
        {
            log("Il modulo non è installato su nessun microfono: niente da aggiornare.");
            return;
        }

        ForgetGoneDevices();
        if (!InstalledDevices().Any())
        {
            log("Nessuno dei microfoni con il modulo esiste più: il modulo viene tolto.");
            Uninstall(null);
            return;
        }

        var dll = CopyDll(sourceDll);
        ComRegistration.Register(dll);
        using (var state = Registry.LocalMachine.CreateSubKey(StateKeyPath))
            state.SetValue("InstallPath", dll);
        AudioService.Restart(log);
        log($"Modulo microfono aggiornato: {dll}");
    }

    // Drops the microphones Windows deleted from its registry (another USB port or a new driver gives a new
    // id): nothing is left to put back on them. Those only unplugged or disabled keep their key there, and
    // the module, as they may come back.
    private void ForgetGoneDevices()
    {
        using var capture = Registry.LocalMachine.OpenSubKey(CaptureRoot);
        using var endpoints = Registry.LocalMachine.OpenSubKey($@"{StateKeyPath}\Endpoints", writable: true);
        if (capture is null || endpoints is null)
            return;
        var known = capture.GetSubKeyNames().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var guid in endpoints.GetSubKeyNames().Where(guid => !known.Contains(guid)))
        {
            string name;
            using (var endpoint = endpoints.OpenSubKey(guid))
                name = endpoint?.GetValue("Name") as string ?? "Microfono";
            endpoints.DeleteSubKeyTree(guid);
            log($"Tolto dall'elenco: {name} {guid}, Windows non lo conosce più.");
        }
    }

    /// <summary>Removes the module from the given microphones, connected or not; null for all.</summary>
    public void Uninstall(IReadOnlyList<string>? deviceIds)
    {
        using var state = Registry.LocalMachine.OpenSubKey(StateKeyPath, writable: true);
        using var endpoints = state?.OpenSubKey("Endpoints", writable: true);
        if (state is null || endpoints is null)
        {
            log("SoundBoardKing non è installato su nessun microfono.");
            return;
        }

        var guids = deviceIds is null ? endpoints.GetSubKeyNames() : deviceIds.Select(EndpointGuid).ToArray();
        // One microphone that cannot be restored must not keep the module on the others.
        var failures = new List<string>();
        foreach (var guid in guids)
        {
            try
            {
                RestoreEndpoint(endpoints, guid);
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException
                                           or InvalidOperationException or Win32Exception)
            {
                failures.Add($"{guid}: {ex.Message}");
            }
        }

        if (endpoints.SubKeyCount > 0)
        {
            AudioService.Restart(log);
            if (failures.Count > 0)
                throw new InvalidOperationException("Modulo non rimosso da " + string.Join("; ", failures));
            return;
        }

        // Last microphone gone: remove the APO itself.
        RestoreProtectedAudioDg(state);
        var dll = state.GetValue("InstallPath") as string;
        AudioService.Stop(log);
        if (dll is not null && File.Exists(dll))
        {
            ComRegistration.Unregister(dll);
            File.Delete(dll);
            log($"APO rimossa: {dll}");
        }
        endpoints.Dispose();
        state.Dispose();
        Registry.LocalMachine.DeleteSubKeyTree(StateKeyPath, throwOnMissingSubKey: false);
        using (var company = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\SoundBoardKing"))
        {
            if (company is { SubKeyCount: 0, ValueCount: 0 })
                Registry.LocalMachine.DeleteSubKey(@"SOFTWARE\SoundBoardKing", throwOnMissingSubKey: false);
        }
        AudioService.Start(log);
        log("Disinstallazione completata.");
    }

    public IEnumerable<string> InstalledDevices()
    {
        using var endpoints = Registry.LocalMachine.OpenSubKey($@"{StateKeyPath}\Endpoints");
        if (endpoints is null)
            yield break;
        foreach (var guid in endpoints.GetSubKeyNames())
        {
            using var endpoint = endpoints.OpenSubKey(guid);
            yield return $"{endpoint?.GetValue("Name")} {endpoint?.GetValue("DeviceId")} ({endpoint?.GetValue("Slot")})".TrimStart();
        }
    }

    // Windows reads either the Windows 8.1+ positions (SFX/MFX/EFX) or the Windows 7 ones
    // (LFX/GFX), depending on the driver. A driver that already declares modern effects gets SFX;
    // one with none or only legacy effects (seen with VB-CABLE: only LFX/GFX load) gets LFX.
    private static FxSlot ChooseSlot(RegistryKey fx)
    {
        // SoundPad already injects from the endpoint position on this microphone: that one works here.
        if (IsSoundpad(fx.GetValue($"{FxPropertyFormat},{(int)FxSlot.Efx}") as string))
            return FxSlot.Efx;
        var names = fx.GetValueNames();
        bool modern = new[] { 5, 6, 7, 13, 14, 15 }
            .Any(id => names.Contains($"{FxPropertyFormat},{id}", StringComparer.OrdinalIgnoreCase));
        return modern ? FxSlot.Sfx : FxSlot.Lfx;
    }

    // With a free slot the APO goes straight in. When the driver already put its own effect
    // there, both are listed in the composite property so the driver's effect keeps working.
    private void ApplySlot(RegistryKey fx, FxSlot slot, EndpointBackup backup)
    {
        var single = $"{FxPropertyFormat},{(int)slot}";
        backup.SaveOriginal(FxStore, fx, single);
        var current = fx.GetValue(single) as string;

        // The Windows 7-style positions have no composite list: the driver's effect, if any,
        // is replaced until uninstall puts it back.
        if (slot is FxSlot.Lfx or FxSlot.Gfx)
        {
            fx.SetValue(single, Clsid, RegistryValueKind.String);
            log(string.IsNullOrEmpty(current) || string.Equals(current, Clsid, StringComparison.OrdinalIgnoreCase)
                ? $"Impostata in {single}."
                : $"Impostata in {single} al posto di {current} (verrà ripristinato alla rimozione).");
            return;
        }

        EnsureModes(fx, slot, backup);
        var composite = $"{FxPropertyFormat},{(int)slot + 8}";
        backup.SaveOriginal(FxStore, fx, composite);
        var list = fx.GetValue(composite) as string[];
        if (list is not null)
        {
            if (!list.Contains(Clsid, StringComparer.OrdinalIgnoreCase))
                fx.SetValue(composite, list.Append(Clsid).ToArray(), RegistryValueKind.MultiString);
            log($"Aggiunta alla lista composita {composite} ({list.Length} effetti del driver mantenuti).");
        }
        else if (string.IsNullOrEmpty(current) || string.Equals(current, Clsid, StringComparison.OrdinalIgnoreCase))
        {
            fx.SetValue(single, Clsid, RegistryValueKind.String);
            log($"Impostata in {single}.");
        }
        else if (IsSoundpad(current))
        {
            // SoundPad's own APO wraps the device effect and does not share the slot: listing both
            // in the composite property left the microphone without effects at all. Take its place
            // instead, as SoundPad does with the driver's; uninstall puts it back.
            fx.SetValue(single, Clsid, RegistryValueKind.String);
            log($"Impostata in {single} al posto del modulo di SoundPad {current} (verrà ripristinato alla rimozione).");
        }
        else
        {
            fx.SetValue(composite, new[] { current, Clsid }, RegistryValueKind.MultiString);
            log($"Lo slot {single} era occupato da {current}: create la lista composita {composite} con entrambi.");
        }
    }

    // SoundPad (Leppsoft UniteFx) registers its APO under these CLSIDs, one per variant.
    private static bool IsSoundpad(string? clsid) =>
        clsid is not null && clsid.StartsWith("{27384E53-9860-0AC", StringComparison.OrdinalIgnoreCase) &&
        clsid.EndsWith("-9519-C60EBCAA2C71}", StringComparison.OrdinalIgnoreCase);

    // The Windows 8.1+ positions only run in the processing modes listed next to them: an effect
    // without that list is ignored (seen with a SteelSeries headset declaring only its own EFX).
    // Without one from the driver, declare the modes recording and call apps use.
    private void EnsureModes(RegistryKey fx, FxSlot slot, EndpointBackup backup)
    {
        var modes = $"{ModesPropertyFormat},{(int)slot}";
        backup.SaveOriginal(FxStore, fx, modes);
        if (fx.GetValue(modes) is string[] { Length: > 0 } list)
        {
            log($"Modalità già dichiarate dal driver per {slot}: {string.Join(", ", list)}.");
            return;
        }
        fx.SetValue(modes, OwnModes, RegistryValueKind.MultiString);
        log($"Dichiarate le modalità predefinita, comunicazioni e parlato per {slot} ({modes}).");
    }

    /// <summary>"Microfono (Arctis 7)", put together from the parts Windows keeps in the registry.</summary>
    private static string DeviceName(string endpointPath)
    {
        using var properties = Registry.LocalMachine.OpenSubKey($@"{endpointPath}\{PropertiesStore}");
        var description = properties?.GetValue("{a45c254e-df1c-4efd-8020-67d146a850e0},2") as string;
        var adapter = properties?.GetValue("{b3f8fa53-0004-438e-9003-51a46e139bfc},6") as string;
        return (description, adapter) switch
        {
            ({ Length: > 0 }, { Length: > 0 }) => $"{description} ({adapter})",
            ({ Length: > 0 }, _) => description,
            (_, { Length: > 0 }) => adapter,
            _ => "Microfono",
        };
    }

    private void RestoreEndpoint(RegistryKey endpoints, string guid)
    {
        var name = "Microfono";
        using (var backupKey = endpoints.OpenSubKey(guid, writable: true))
        {
            if (backupKey is null)
            {
                log($"Nessun backup per il microfono {guid}.");
                return;
            }

            var backup = new EndpointBackup(backupKey);
            var endpointPath = $@"{CaptureRoot}\{guid}";
            name = backupKey.GetValue("Name") as string ?? DeviceName(endpointPath);
            foreach (var store in new[] { FxStore, PropertiesStore })
            {
                using var key = OpenIfPresent($@"{endpointPath}\{store}", sddl => backup.SaveSecurity(store, sddl));
                if (key is not null)
                    backup.Restore(store, key);
            }

            using (var endpoint = OpenIfPresent(endpointPath, sddl => backup.SaveSecurity("", sddl)))
            {
                foreach (var created in backup.CreatedKeys)
                {
                    bool empty;
                    using (var child = endpoint?.OpenSubKey(created))
                        empty = child is { ValueCount: 0, SubKeyCount: 0 };
                    if (empty)
                        endpoint!.DeleteSubKey(created, throwOnMissingSubKey: false);
                }
            }

            foreach (var (child, sddl) in backup.SavedSecurity())
                RegistryAccess.RestoreSecurity(child.Length == 0 ? endpointPath : $@"{endpointPath}\{child}", sddl);
        }

        endpoints.DeleteSubKeyTree(guid);
        log($"Ripristinato: {name} {guid}.");
    }

    // Null when Windows no longer has the key: the microphone is gone and there is nothing to put back.
    // Protected again since the install (a driver update makes the keys anew) is dealt with as when installing.
    private static RegistryKey? OpenIfPresent(string path, Action<string> saveOriginal)
    {
        using (var probe = Registry.LocalMachine.OpenSubKey(path))
        {
            if (probe is null)
                return null;
        }
        return RegistryAccess.OpenWritable(path, saveOriginal);
    }

    private RegistryKey OpenOrCreateChild(string endpointPath, string child, EndpointBackup backup)
    {
        var path = $@"{endpointPath}\{child}";
        using (var existing = Registry.LocalMachine.OpenSubKey(path))
        {
            if (existing is not null)
                return RegistryAccess.OpenWritable(path, sddl => backup.SaveSecurity(child, sddl));
        }

        using var endpoint = Registry.LocalMachine.OpenSubKey(endpointPath, writable: true)!;
        backup.MarkCreated(child);
        return endpoint.CreateSubKey(child);
    }

    private void DisableProtectedAudioDg(RegistryKey state)
    {
        using var audio = Registry.LocalMachine.CreateSubKey(AudioPolicyKey);
        if (state.GetValue("ProtectedAudioDGBackup") is null)
            state.SetValue("ProtectedAudioDGBackup", audio.GetValue("DisableProtectedAudioDG") is int value ? value.ToString() : "absent");
        audio.SetValue("DisableProtectedAudioDG", 1, RegistryValueKind.DWord);
        log("DisableProtectedAudioDG = 1");
    }

    private void RestoreProtectedAudioDg(RegistryKey state)
    {
        using var audio = Registry.LocalMachine.CreateSubKey(AudioPolicyKey);
        var saved = state.GetValue("ProtectedAudioDGBackup") as string;
        if (saved is null or "absent")
            audio.DeleteValue("DisableProtectedAudioDG", throwOnMissingValue: false);
        else
            audio.SetValue("DisableProtectedAudioDG", int.Parse(saved), RegistryValueKind.DWord);
        log($"DisableProtectedAudioDG ripristinato ({saved ?? "absent"}).");
    }

    private string CopyDll(string source)
    {
        if (!File.Exists(source))
            throw new FileNotFoundException($"{DllName} non trovata accanto all'installer.", source);
        Directory.CreateDirectory(InstallDirectory);
        var target = Path.Combine(InstallDirectory, DllName);
        if (File.Exists(target) && File.ReadAllBytes(target).AsSpan().SequenceEqual(File.ReadAllBytes(source)))
            return target;

        try
        {
            File.Copy(source, target, overwrite: true);
        }
        catch (IOException)
        {
            // The old copy is loaded by audiodg.exe; stopping the audio service releases it.
            AudioService.Stop(log);
            File.Copy(source, target, overwrite: true);
        }
        log($"Copiata {DllName} in {InstallDirectory}");
        return target;
    }

    // The APO writes its log here while running as LOCAL SERVICE.
    private static void PrepareDataDirectory()
    {
        var directory = Directory.CreateDirectory(DataDirectory);
        var security = directory.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null),
            FileSystemRights.Modify,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        directory.SetAccessControl(security);
    }
}
