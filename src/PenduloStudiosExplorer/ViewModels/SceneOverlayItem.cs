using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using PenduloStudiosExplorer.Core.FileSystem;
using PenduloStudiosExplorer.Core.Formats;
using PenduloStudiosExplorer.Services;

namespace PenduloStudiosExplorer.ViewModels;

/// <summary>
/// View-model for one layer in the scene composer's sidebar checklist. Each item owns the
/// <see cref="Avalonia.Controls.Image"/> its layer is drawn with on the scene canvas, and moves it to the
/// right frame and position as the scene clock advances.
/// </summary>
public sealed class SceneOverlayItem : INotifyPropertyChanged
{
    private bool _isChecked = true;
    private readonly Bitmap?[] _bitmaps;
    private int _shownFrame = -1;

    public SceneOverlayItem(SceneLayer layer)
    {
        Layer = layer;
        _bitmaps = new Bitmap?[layer.FrameCount];
        _isChecked = layer.VisibleByDefault;
    }

    /// <summary>The composed layer this row controls.</summary>
    public SceneLayer Layer { get; }

    /// <summary>Display label shown next to the checkbox (e.g. "e03  anim prop (12f)").</summary>
    public string DisplayName => Layer.Description;

    /// <summary>Whether the layer moves when the scene plays.</summary>
    public bool IsAnimated => Layer.Kind == SceneLayerKind.Animation;

    /// <summary>The <see cref="Image"/> control on the scene canvas. Set after the Image is created.</summary>
    public Image? CanvasImage { get; set; }

    /// <summary>Bound to the CheckBox in the sidebar. Toggling hides/shows the canvas image.</summary>
    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked == value) return;
            _isChecked = value;
            OnPropertyChanged();
            if (CanvasImage is not null)
                CanvasImage.IsVisible = value;
        }
    }

    /// <summary>
    /// Shows the layer's frame for <paramref name="tick"/> of the scene clock, or its still frame when
    /// <paramref name="tick"/> is <see langword="null"/>. Bitmaps are converted once per frame and kept.
    /// </summary>
    public void ShowFrame(int? tick)
    {
        if (CanvasImage is null)
            return;
        int index = tick is { } t && IsAnimated
            ? ((t % Layer.FrameCount) + Layer.FrameCount) % Layer.FrameCount
            : Layer.StillFrameIndex;
        if (index == _shownFrame)
            return;
        _shownFrame = index;

        SpriteFrame frame = Layer.FrameAt(index);
        if (frame.Image is null)
        {
            CanvasImage.Source = null;
            return;
        }
        CanvasImage.Source = _bitmaps[index] ??= BitmapConverter.ToBitmap(frame.Image);
        Canvas.SetLeft(CanvasImage, frame.X);
        Canvas.SetTop(CanvasImage, frame.Y);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
