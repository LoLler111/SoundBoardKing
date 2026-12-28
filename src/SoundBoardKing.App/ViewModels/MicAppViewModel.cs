using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using SoundBoardKing.App.Services;

namespace SoundBoardKing.App.ViewModels;

/// <summary>An app whose audio can go into the microphone.</summary>
public sealed partial class MicAppViewModel(string path, string name) : ObservableObject
{
    [ObservableProperty]
    private bool isSounding;

    [ObservableProperty]
    private bool isSelected;

    public string Path { get; } = path;
    public string Name { get; } = name;
    public ImageSource? Icon { get; } = AppIcons.Of(path);

    public bool Is(string? path) => string.Equals(Path, path, StringComparison.OrdinalIgnoreCase);
}
