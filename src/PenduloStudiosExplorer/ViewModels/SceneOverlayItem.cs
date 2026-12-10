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
public sealed class SceneOverlayItem : INotifyPropertyChanged, IDisposable
{
    private const int MaxCachedBitmaps = 32;
    private bool _isChecked = true;
    private readonly Bitmap?[] _bitmaps;
    private readonly Queue<int>? _lruOrder;
    private int _shownFrame = -1;

    public SceneOverlayItem(SceneLayer layer)
    {
        Layer = layer;
        _bitmaps = new Bitmap?[layer.FrameCount];
        if (layer.FrameCount > MaxCachedBitmaps)
            _lruOrder = new Queue<int>(MaxCachedBitmaps + 1);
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
    /// <paramref name="tick"/> is <see langword="null"/>. Keeps up to 32 bitmaps cached per layer.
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

        if (_bitmaps[index] is not { } bmp)
        {
            bmp = BitmapConverter.ToBitmap(frame.Image);
            _bitmaps[index] = bmp;
            if (_lruOrder is not null)
            {
                _lruOrder.Enqueue(index);
                while (_lruOrder.Count > MaxCachedBitmaps)
                {
                    int evict = _lruOrder.Dequeue();
                    if (evict != index && _bitmaps[evict] is { } old)
                    {
                        _bitmaps[evict] = null;
                        old.Dispose();
                    }
                }
            }
        }

        CanvasImage.Source = bmp;
        Canvas.SetLeft(CanvasImage, frame.X);
        Canvas.SetTop(CanvasImage, frame.Y);
    }

    public void Dispose()
    {
        if (CanvasImage is not null)
            CanvasImage.Source = null;
        for (int i = 0; i < _bitmaps.Length; i++)
        {
            _bitmaps[i]?.Dispose();
            _bitmaps[i] = null;
        }
        _lruOrder?.Clear();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
