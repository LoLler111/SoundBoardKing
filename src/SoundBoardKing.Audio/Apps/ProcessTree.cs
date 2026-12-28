using System.Runtime.InteropServices;
using System.Text;

namespace SoundBoardKing.Audio.Apps;

internal readonly record struct ProcessEntry(int Id, int ParentId, string FileName);

/// <summary>The processes running at one moment, to tell which ones make up an app.</summary>
internal sealed class ProcessTree
{
    private readonly Dictionary<int, ProcessEntry> _byId = [];

    public ProcessTree(IEnumerable<ProcessEntry> entries)
    {
        foreach (var entry in entries)
            _byId[entry.Id] = entry;
    }

    public static ProcessTree Snapshot() => new(ReadAll());

    public string? FileNameOf(int processId) => _byId.TryGetValue(processId, out var entry) ? entry.FileName : null;

    /// <summary>
    /// The first process of the app: up through the parents for as long as they are the same program. A
    /// browser plays its audio from a helper process, whose top one is the browser itself.
    /// </summary>
    public int RootOf(int processId)
    {
        var seen = new HashSet<int>();
        while (seen.Add(processId) &&
               _byId.TryGetValue(processId, out var entry) &&
               _byId.TryGetValue(entry.ParentId, out var parent) &&
               string.Equals(parent.FileName, entry.FileName, StringComparison.OrdinalIgnoreCase))
            processId = parent.Id;
        return processId;
    }

    /// <summary>The first processes of every app running from a file with this name.</summary>
    public IEnumerable<int> RootsOf(string fileName) =>
        _byId.Values
            .Where(e => string.Equals(e.FileName, fileName, StringComparison.OrdinalIgnoreCase))
            .Select(e => RootOf(e.Id))
            .Distinct();

    /// <summary>The file a process runs from, also when it runs as administrator; null when Windows will not say.</summary>
    public static string? PathOf(int processId)
    {
        const uint queryLimitedInformation = 0x1000;
        var process = OpenProcess(queryLimitedInformation, false, (uint)processId);
        if (process == IntPtr.Zero)
            return null;
        try
        {
            var path = new StringBuilder(1024);
            uint length = (uint)path.Capacity;
            return QueryFullProcessImageName(process, 0, path, ref length) ? path.ToString() : null;
        }
        finally
        {
            CloseHandle(process);
        }
    }

    private static List<ProcessEntry> ReadAll()
    {
        const uint snapProcess = 2;
        var entries = new List<ProcessEntry>();
        var snapshot = CreateToolhelp32Snapshot(snapProcess, 0);
        if (snapshot == new IntPtr(-1))
            return entries;
        try
        {
            var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };
            for (bool more = Process32First(snapshot, ref entry); more; more = Process32Next(snapshot, ref entry))
                entries.Add(new ProcessEntry((int)entry.ProcessId, (int)entry.ParentProcessId, entry.ExeFile));
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return entries;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public UIntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll")]
    private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder path, ref uint length);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
