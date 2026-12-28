using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace SoundBoardKing.Audio.Apps;

/// <summary>
/// The apps whose audio can go into the microphone, as in Windows' volume mixer. These calls take a few
/// tens of milliseconds: keep them off the UI thread.
/// </summary>
public static class AppAudioSources
{
    /// <summary>Apps with audio on any output: those sounding now first, then by name.</summary>
    public static IReadOnlyList<AppAudioSource> List()
    {
        var tree = ProcessTree.Snapshot();
        var recording = SessionsByApp(DataFlow.Capture, tree).Where(a => a.Value).Select(a => a.Key).ToHashSet();
        var apps = new List<AppAudioSource>();
        foreach (var (root, sounding) in SessionsByApp(DataFlow.Render, tree))
        {
            if (Describe(root, sounding, recording.Contains(root), tree) is { } app)
                apps.Add(app);
        }
        return Arrange(apps);
    }

    /// <summary>The app of this file if it is running, also when it has not played anything yet.</summary>
    public static AppAudioSource? Find(string path)
    {
        var tree = ProcessTree.Snapshot();
        var roots = tree.RootsOf(Path.GetFileName(path))
            .Where(id => string.Equals(ProcessTree.PathOf(id), path, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (roots.Count == 0)
            return null;
        var sounding = SessionsByApp(DataFlow.Render, tree);
        var recording = SessionsByApp(DataFlow.Capture, tree);
        // Opened more than once: the one with audio, better if it is playing.
        int root = roots.OrderByDescending(id => sounding.TryGetValue(id, out bool active) ? active ? 2 : 1 : 0).First();
        return Describe(root, sounding.GetValueOrDefault(root), recording.GetValueOrDefault(root), tree);
    }

    /// <summary>The same copy of the app found before, as it is now; null once it has been closed.</summary>
    public static AppAudioSource? Refresh(AppAudioSource app)
    {
        // Windows gives the ids of closed processes to new ones: the file must be the same too.
        if (!string.Equals(ProcessTree.PathOf(app.ProcessId), app.Path, StringComparison.OrdinalIgnoreCase))
            return null;
        var tree = ProcessTree.Snapshot();
        return app with
        {
            IsSounding = SessionsByApp(DataFlow.Render, tree).GetValueOrDefault(app.ProcessId),
            UsesMicrophone = SessionsByApp(DataFlow.Capture, tree).GetValueOrDefault(app.ProcessId),
        };
    }

    /// <summary>One entry per program (the one sounding, of several copies) in the order of the menu.</summary>
    internal static IReadOnlyList<AppAudioSource> Arrange(IEnumerable<AppAudioSource> apps) =>
        apps.GroupBy(a => a.Path, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(a => a.IsSounding).First() with { UsesMicrophone = g.Any(a => a.UsesMicrophone) })
            .OrderByDescending(a => a.IsSounding)
            .ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

    private static AppAudioSource? Describe(int root, bool sounding, bool recording, ProcessTree tree)
    {
        // Not ourselves: the sounds go into the microphone already.
        if (root == tree.RootOf(Environment.ProcessId) || ProcessTree.PathOf(root) is not { } path)
            return null;
        return new AppAudioSource(path, NameOf(path), root, sounding, recording);
    }

    private static string NameOf(string path)
    {
        try
        {
            if (FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim() is { Length: > 0 } description)
                return description;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The file is out of reach: its name will do.
        }
        return Path.GetFileNameWithoutExtension(path);
    }

    /// <summary>First process of each app with a session on any device of this kind; true when one is running now.</summary>
    private static Dictionary<int, bool> SessionsByApp(DataFlow flow, ProcessTree tree)
    {
        var apps = new Dictionary<int, bool>();
        using var enumerator = new MMDeviceEnumerator();
        foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
        {
            using (device)
            {
                try
                {
                    var sessions = device.AudioSessionManager.Sessions;
                    for (int i = 0; i < (sessions?.Count ?? 0); i++)
                    {
                        using var session = sessions![i];
                        int processId = (int)session.GetProcessID;
                        if (processId == 0 || session.IsSystemSoundsSession ||
                            session.State == AudioSessionState.AudioSessionStateExpired)
                            continue;
                        int root = tree.RootOf(processId);
                        apps[root] = apps.GetValueOrDefault(root) || session.State == AudioSessionState.AudioSessionStateActive;
                    }
                }
                catch (COMException)
                {
                    // The device was unplugged, or an app closed, while looking: go on with the others.
                }
            }
        }
        return apps;
    }
}
