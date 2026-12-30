using System.Diagnostics;

namespace SoundBoardKing.Audio.MicFx;

/// <summary>Tells whether two copies of SbkMicFx.dll are the same module.</summary>
public static class MicModuleVersion
{
    /// <summary>
    /// Fingerprint of the sources a DLL was built from (see SbkMicFx.rc), or null when it has none:
    /// built before the fingerprint existed, or without build-native.ps1.
    /// </summary>
    public static string? SourceHash(string dll) =>
        FileVersionInfo.GetVersionInfo(dll).ProductVersion?.Trim() is { Length: > 0 } hash ? hash : null;

    /// <summary>
    /// Same sources, even when the bytes differ because GitHub's compiler was updated in between.
    /// Without a fingerprint on both sides only identical files count as the same.
    /// </summary>
    public static bool IsSame(string dll, string other) =>
        SourceHash(dll) is { } hash && SourceHash(other) is { } otherHash
            ? hash == otherHash
            : File.ReadAllBytes(dll).AsSpan().SequenceEqual(File.ReadAllBytes(other));
}
