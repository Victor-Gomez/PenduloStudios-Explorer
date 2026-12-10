using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using PenduloStudiosExplorer.Core.FileSystem;
using PenduloStudiosExplorer.Services;

namespace PenduloStudiosExplorer.ViewModels;

/// <summary>
/// Lazily-populated TreeView wrapper around an <see cref="FsNode"/>. The underlying tree is already
/// fully built in memory by <see cref="VirtualFileSystem.Init"/>, but an install has ~18,000 nodes
/// (11,000 of them voice lines) -- materializing a view-model + TreeViewItem for every one up front
/// would be slow. Each node gets a single placeholder child until it is actually expanded.
/// </summary>
public sealed class FsNodeViewModel : INotifyPropertyChanged
{
    private static readonly Dictionary<EntryKind, string> KindIcons = new()
    {
        [EntryKind.Background] = "ImageTypeIcon",
        [EntryKind.Mask] = "ImageTypeIcon",
        [EntryKind.Overlay] = "ImageTypeIcon",
        [EntryKind.Animation] = "AnimationTypeIcon",
        [EntryKind.CharacterAnimation] = "AnimationTypeIcon",
        [EntryKind.ActorAnimation] = "AnimationTypeIcon",
        [EntryKind.Data] = "DataTypeIcon",
        [EntryKind.Music] = "SoundTypeIcon",
        [EntryKind.Ambient] = "SoundTypeIcon",
        [EntryKind.Cinematic] = "SoundTypeIcon",
        [EntryKind.Voice] = "SoundTypeIcon",
        [EntryKind.Video] = "VideoTypeIcon",
        [EntryKind.Viseme] = "DataTypeIcon",
        [EntryKind.Dialogue] = "DataTypeIcon",
        [EntryKind.GlobalData] = "DataTypeIcon",
        [EntryKind.Font] = "ImageTypeIcon",
        [EntryKind.RawFile] = "RawFileTypeIcon",
        [EntryKind.Savegame] = "ImageTypeIcon",
        [EntryKind.SceneTable] = "DataTypeIcon",
    };

    private const string RootVectorIcon = "HouseIcon";
    private const string ArchiveVectorIcon = "ArchiveTypeIcon";
    private const string FolderClosedVectorIcon = "FolderClosedTypeIcon";
    private const string FolderOpenVectorIcon = "FolderOpenTypeIcon";

    // Icons are requested once per visible row; cache the resolved IImage per key instead of
    // re-looking-up on every binding pull.
    private static readonly Dictionary<string, IImage> IconCache = [];

    private readonly VirtualFileSystem? _vfs;
    private readonly HashSet<FsNode>? _visibleFilter;
    private bool _childrenLoaded;
    private bool _isExpanded;

    public FsNode Node { get; }

    /// <summary>True for the single synthetic "loading" placeholder inserted so an unexpanded node still shows an expander arrow.</summary>
    public bool IsPlaceholder { get; }

    public ObservableCollection<FsNodeViewModel> Children { get; } = [];

    public FsNodeViewModel(FsNode node, VirtualFileSystem vfs)
        : this(node, vfs, isPlaceholder: false, visibleFilter: null)
    {
    }

    private FsNodeViewModel(FsNode node, VirtualFileSystem? vfs, bool isPlaceholder, HashSet<FsNode>? visibleFilter)
    {
        Node = node;
        _vfs = vfs;
        _visibleFilter = visibleFilter;
        IsPlaceholder = isPlaceholder;

        if (!isPlaceholder && HasVisibleChildren(node, visibleFilter))
        {
            Children.Add(new FsNodeViewModel(node, vfs: null, isPlaceholder: true, visibleFilter: null));
        }
    }

    private static bool HasVisibleChildren(FsNode node, HashSet<FsNode>? visibleFilter)
    {
        if (node.Children.Count == 0)
            return false;
        if (visibleFilter is null)
            return true;
        foreach (FsNode child in node.Children)
        {
            if (visibleFilter.Contains(child))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Computes the set of matching nodes on a background thread and returns a lazy root
    /// <see cref="FsNodeViewModel"/> whose children are materialized on demand as folders expand.
    /// Returns <see langword="null"/> if nothing under <paramref name="node"/> matches.
    /// </summary>
    public static FsNodeViewModel? BuildFiltered(
        FsNode node,
        VirtualFileSystem vfs,
        Func<FsNode, bool> matchesFile,
        CancellationToken cancellationToken = default)
    {
        var visible = new HashSet<FsNode>();
        if (!CollectVisible(node, matchesFile, visible, cancellationToken))
            return null;

        return new FsNodeViewModel(node, vfs, isPlaceholder: false, visibleFilter: visible);
    }

    /// <summary>
    /// Top-down variant where <paramref name="tokens"/> are checked once per directory rather than
    /// re-walking ancestor chains for every leaf.
    /// </summary>
    public static FsNodeViewModel? BuildFilteredByTokens(
        FsNode node,
        VirtualFileSystem vfs,
        Func<FsNode, bool> matchesType,
        string[] tokens,
        CancellationToken cancellationToken = default)
    {
        var visible = new HashSet<FsNode>();
        if (!CollectVisibleByTokens(node, matchesType, tokens, ancestorMask: 0UL, visible, cancellationToken))
            return null;

        return new FsNodeViewModel(node, vfs, isPlaceholder: false, visibleFilter: visible);
    }

    private static bool CollectVisible(FsNode node, Func<FsNode, bool> matchesFile, HashSet<FsNode> visible, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (node.IsFile)
        {
            if (!matchesFile(node))
                return false;
            visible.Add(node);
            return true;
        }

        bool any = false;
        foreach (FsNode child in node.Children)
        {
            if (CollectVisible(child, matchesFile, visible, ct))
                any = true;
        }
        if (any)
            visible.Add(node);
        return any;
    }

    private static bool CollectVisibleByTokens(
        FsNode node,
        Func<FsNode, bool> matchesType,
        string[] tokens,
        ulong ancestorMask,
        HashSet<FsNode> visible,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (node.IsFile)
        {
            if (!matchesType(node))
                return false;
            for (int i = 0; i < tokens.Length; i++)
            {
                if (i < 64 && (ancestorMask & (1UL << i)) != 0)
                    continue;
                string tok = tokens[i];
                if (!node.DisplayName.Contains(tok, StringComparison.OrdinalIgnoreCase) &&
                    !node.Name.Contains(tok, StringComparison.OrdinalIgnoreCase) &&
                    (node.Subtitle is null || !node.Subtitle.Contains(tok, StringComparison.OrdinalIgnoreCase)))
                {
                    return false;
                }
            }
            visible.Add(node);
            return true;
        }

        ulong mask = ancestorMask;
        if (node.Parent is not null)
        {
            for (int i = 0; i < tokens.Length && i < 64; i++)
            {
                if ((mask & (1UL << i)) != 0)
                    continue;
                string tok = tokens[i];
                if (node.DisplayName.Contains(tok, StringComparison.OrdinalIgnoreCase) ||
                    node.Name.Contains(tok, StringComparison.OrdinalIgnoreCase))
                {
                    mask |= 1UL << i;
                }
            }
        }

        bool any = false;
        foreach (FsNode child in node.Children)
        {
            if (CollectVisibleByTokens(child, matchesType, tokens, mask, visible, ct))
                any = true;
        }
        if (any)
            visible.Add(node);
        return any;
    }

    public bool IsDirectory => Node.IsDirectory;

    public bool IsFile => Node.IsFile;

    public string DisplayName => IsPlaceholder ? "Loading..." : Node.DisplayName;

    /// <summary>A vector icon from <c>Assets/Icons/VectorIcons.axaml</c> for this node's kind.</summary>
    public IImage? IconSource
    {
        get
        {
            if (IsPlaceholder)
                return null;

            if (IsDirectory)
            {
                if ((Node.NodeType & FsNodeType.Root) != 0)
                    return GetVectorIcon(RootVectorIcon);
                if ((Node.NodeType & FsNodeType.InArchive) != 0)
                    return GetVectorIcon(IsExpanded ? FolderOpenVectorIcon : FolderClosedVectorIcon);
                if (Node.ArchivePath is not null)
                    return GetVectorIcon(ArchiveVectorIcon);
                return GetVectorIcon(IsExpanded ? FolderOpenVectorIcon : FolderClosedVectorIcon);
            }

            if (ResourceTypeFilter.IsNavigationMesh(Node))
                return GetVectorIcon("ModelTypeIcon");

            if (ResourceTypeFilter.IsPalette(Node))
                return GetVectorIcon("ImageTypeIcon");

            if (Node.Kind == EntryKind.GlobalData
                && Node.ArchivePath is not null
                && ActorArchive.IsActorArchive(System.IO.Path.GetFileName(Node.ArchivePath), Node.GameVersion ?? GameVersion.Runaway1)
                && ActorArchive.FromDataSlot(Node.EntryIndex) is not null)
            {
                return GetVectorIcon("AnimationTypeIcon");
            }

            return GetVectorIcon(KindIcons.TryGetValue(Node.Kind, out string? key) ? key : "RawFileTypeIcon");
        }
    }

    private static IImage GetVectorIcon(string resourceKey)
    {
        string cacheKey = "vector:" + resourceKey;
        if (IconCache.TryGetValue(cacheKey, out IImage? cached))
            return cached;

        // TryFindResource walks merged dictionaries; the plain Resources[key] indexer does not, and these
        // icons live in a merged ResourceInclude.
        if (!Application.Current!.TryFindResource(resourceKey, out object? resource) || resource is not IImage image)
            throw new InvalidOperationException($"Vector icon resource '{resourceKey}' was not found.");

        IconCache[cacheKey] = image;
        return image;
    }

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value)
                return;

            _isExpanded = value;

            if (value && !_childrenLoaded)
                LoadChildren();

            OnPropertyChanged();
            if (IsDirectory)
                OnPropertyChanged(nameof(IconSource));
        }
    }

    private void LoadChildren()
    {
        _childrenLoaded = true;
        Children.Clear();

        if (_vfs is null)
            return;

        foreach (FsNode dir in _vfs.GetDirectories(Node))
        {
            if (_visibleFilter is null || _visibleFilter.Contains(dir))
                Children.Add(new FsNodeViewModel(dir, _vfs, isPlaceholder: false, _visibleFilter));
        }

        foreach (FsNode file in _vfs.GetFiles(Node))
        {
            if (_visibleFilter is null || _visibleFilter.Contains(file))
                Children.Add(new FsNodeViewModel(file, _vfs, isPlaceholder: false, _visibleFilter));
        }
    }

    /// <summary>Recursively expands this directory and all descendant directories.</summary>
    public void ExpandAll()
    {
        if (!IsDirectory)
            return;

        IsExpanded = true;
        foreach (FsNodeViewModel child in Children)
        {
            if (child.IsDirectory)
                child.ExpandAll();
        }
    }

    /// <summary>Recursively collapses this directory and all descendant directories.</summary>
    public void CollapseAll()
    {
        if (!IsDirectory)
            return;

        foreach (FsNodeViewModel child in Children)
        {
            if (child.IsDirectory)
                child.CollapseAll();
        }
        IsExpanded = false;
    }

    /// <summary>Notifies that DisplayName has changed, recursively updating children.</summary>
    public void NotifyDisplayNameChanged()
    {
        OnPropertyChanged(nameof(DisplayName));
        foreach (FsNodeViewModel child in Children)
        {
            if (!child.IsPlaceholder)
                child.NotifyDisplayNameChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
