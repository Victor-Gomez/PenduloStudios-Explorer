using System.Threading.Channels;
using Avalonia.Threading;
using LibVLCSharp.Shared;

namespace PenduloStudiosExplorer.Services;

/// <summary>
/// Thin wrapper around a LibVLCSharp <see cref="MediaPlayer"/> shaped to match the WPF
/// <c>System.Windows.Media.MediaPlayer</c>/<c>MediaElement</c> API the app used to call directly, so the
/// sound and video panel call sites need only a mechanical rename. Used headless (no attached
/// <c>VideoView</c>) for the sound panel; the video panel additionally attaches <see cref="NativePlayer"/>
/// to a <c>LibVLCSharp.Avalonia.VideoView</c>.
/// </summary>
/// <remarks>
/// <para>
/// LibVLC's native events fire on its own callback threads, not the UI thread. <see cref="MediaOpened"/>
/// and <see cref="MediaEnded"/> are re-posted onto <see cref="Dispatcher.UIThread"/> here so callers can
/// touch UI state directly.
/// </para>
/// <para>
/// State-mutating commands (<see cref="Open"/>, <see cref="Play"/>, <see cref="Pause"/>, <see cref="Stop"/>,
/// <see cref="Close"/>, <see cref="CloseAsync"/>) are serialized through a single-consumer channel so
/// non-blocking <see cref="CloseAsync"/> calls can never race with a subsequent <see cref="Open"/> or
/// <see cref="Play"/>.
/// </para>
/// </remarks>
public sealed class LibVlcMediaPlayer : IDisposable
{
    private readonly Channel<Action> _commands = Channel.CreateUnbounded<Action>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly Task _worker;
    private volatile bool _disposed;

    public MediaPlayer NativePlayer { get; }

    /// <summary>Fires once the media's duration becomes known.</summary>
    public event EventHandler? MediaOpened;

    /// <summary>Fires when playback reaches the end of the media.</summary>
    public event EventHandler? MediaEnded;

    public LibVlcMediaPlayer()
    {
        NativePlayer = new MediaPlayer(LibVlcRuntime.Shared);
        NativePlayer.LengthChanged += (_, _) => Dispatcher.UIThread.Post(() => MediaOpened?.Invoke(this, EventArgs.Empty));
        NativePlayer.EndReached += (_, _) => Dispatcher.UIThread.Post(() => MediaEnded?.Invoke(this, EventArgs.Empty));
        _worker = Task.Run(ProcessCommandsAsync);
    }

    private async Task ProcessCommandsAsync()
    {
        await foreach (Action cmd in _commands.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (_disposed)
                break;
            try { cmd(); }
            catch { /* Native LibVLC teardown/state errors must not crash the worker */ }
        }
    }

    private void Enqueue(Action action)
    {
        if (!_disposed)
            _commands.Writer.TryWrite(action);
    }

    /// <summary>Attaches <paramref name="path"/> as the current media without starting playback.</summary>
    public void Open(string path) => Enqueue(() =>
    {
        using var media = new Media(LibVlcRuntime.Shared, path);
        NativePlayer.Media = media;
    });

    public void Play() => Enqueue(() => NativePlayer.Play());

    public void Pause() => Enqueue(() => NativePlayer.Pause());

    public void Stop() => Enqueue(() => NativePlayer.Stop());

    /// <summary>Detaches the current media synchronously on the caller's thread.</summary>
    public void Close()
    {
        var done = new ManualResetEventSlim(false);
        Enqueue(() =>
        {
            try
            {
                NativePlayer.Stop();
                NativePlayer.Media = null;
            }
            finally
            {
                done.Set();
            }
        });
        if (!_disposed)
            done.Wait(TimeSpan.FromSeconds(5));
        done.Dispose();
    }

    /// <summary>
    /// Enqueues a non-blocking close on the serialized command worker, optionally invoking
    /// <paramref name="onClosed"/> once LibVLC has detached the media.
    /// </summary>
    public void CloseAsync(Action? onClosed = null) => Enqueue(() =>
    {
        try
        {
            NativePlayer.Stop();
            NativePlayer.Media = null;
        }
        finally
        {
            onClosed?.Invoke();
        }
    });

    public bool HasDurationTimeSpan => NativePlayer.Length >= 0;

    /// <summary>Media duration, or <see langword="null"/> if not yet known.</summary>
    public TimeSpan? Duration => NativePlayer.Length >= 0 ? TimeSpan.FromMilliseconds(NativePlayer.Length) : null;

    public TimeSpan Position
    {
        get => TimeSpan.FromMilliseconds(Math.Max(0, NativePlayer.Time));
        set => NativePlayer.Time = (long)value.TotalMilliseconds;
    }

    /// <summary>Playback volume (0 to 100).</summary>
    public int Volume
    {
        get => NativePlayer.Volume;
        set => NativePlayer.Volume = Math.Clamp(value, 0, 100);
    }

    /// <summary>Whether playback is muted.</summary>
    public bool IsMuted
    {
        get => NativePlayer.Mute;
        set => NativePlayer.Mute = value;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _commands.Writer.TryComplete();
        try { _worker.Wait(TimeSpan.FromSeconds(2)); } catch { }
        NativePlayer.Dispose();
    }
}
