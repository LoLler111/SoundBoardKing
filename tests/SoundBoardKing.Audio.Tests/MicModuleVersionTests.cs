using SoundBoardKing.Audio.MicFx;
using Xunit.Abstractions;

namespace SoundBoardKing.Audio.Tests;

/// <summary>Uses the DLL made by build-native.ps1; without it those tests return early.</summary>
public sealed class MicModuleVersionTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("sbk-micfx-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string? FindModule()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "artifacts", "native", "x64", "Release", "SbkMicFx.dll");
            if (File.Exists(candidate))
                return candidate;
        }
        output.WriteLine("SbkMicFx.dll non trovata: esegui build-native.ps1.");
        return null;
    }

    private string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public void Same_sources_with_different_bytes_are_the_same_module()
    {
        if (FindModule() is not { } module)
            return;
        Assert.Matches("^[0-9a-f]{16}$", MicModuleVersion.SourceHash(module) ?? "(nessuna impronta)");

        // What another compiler does: other bytes, same sources.
        var rebuilt = Write("rebuilt.dll", [.. File.ReadAllBytes(module), 1, 2, 3]);
        Assert.True(MicModuleVersion.IsSame(module, rebuilt));
    }

    [Fact]
    public void Different_sources_are_a_different_module()
    {
        if (FindModule() is not { } module)
            return;
        var hash = MicModuleVersion.SourceHash(module)!;
        var bytes = File.ReadAllBytes(module);
        var at = bytes.AsSpan().IndexOf(System.Text.Encoding.Unicode.GetBytes(hash));
        Assert.True(at > 0);
        bytes[at] = (byte)(hash[0] == 'a' ? 'b' : 'a');
        Assert.False(MicModuleVersion.IsSame(module, Write("changed.dll", bytes)));
    }

    [Fact]
    public void Without_fingerprint_the_bytes_decide()
    {
        var old = Write("old.dll", [1, 2, 3]);
        Assert.Null(MicModuleVersion.SourceHash(old));
        Assert.True(MicModuleVersion.IsSame(old, Write("copy.dll", [1, 2, 3])));
        Assert.False(MicModuleVersion.IsSame(old, Write("other.dll", [1, 2, 4])));
        // The copies installed so far have no fingerprint: the first new module replaces them.
        if (FindModule() is { } module)
            Assert.False(MicModuleVersion.IsSame(old, module));
    }
}
