using System.Collections.ObjectModel;
using System.ComponentModel;
using ClipBar.App.ViewModels;

namespace ClipBar.App.Services;

/// <summary>An immutable, complete logical group, not a WPF physical item group.</summary>
public sealed class HistoryDisplayGroup
{
    internal HistoryDisplayGroup(object name, ClipItemViewModel[] rows, int headerNodeIndex)
    {
        Name = name;
        Rows = Array.AsReadOnly(rows);
        HeaderNodeIndex = headerNodeIndex;
    }

    public object Name { get; }
    public int ItemCount => Rows.Count;
    public int Count => Rows.Count;
    public IReadOnlyList<ClipItemViewModel> Rows { get; }
    public int HeaderNodeIndex { get; }
}

public enum HistoryDisplayNodeKind
{
    Header,
    Clip,
}

/// <summary>One semantic position in the full scroll extent. Headers are never clips.</summary>
public sealed class HistoryDisplayNode
{
    internal HistoryDisplayNode(int index, ClipItemViewModel row)
    {
        Index = index;
        Row = row;
        Kind = HistoryDisplayNodeKind.Clip;
    }

    internal HistoryDisplayNode(int index, HistoryDisplayGroup header)
    {
        Index = index;
        Header = header;
        Kind = HistoryDisplayNodeKind.Header;
    }

    public int Index { get; }
    public HistoryDisplayNodeKind Kind { get; }
    public ClipItemViewModel? Row { get; }
    public HistoryDisplayGroup? Header { get; }
    public object Content => (object?)Row ?? Header!;
}

/// <summary>
/// A stable physical generator item. Only Content participates in presentation bindings;
/// the other properties are inspectable diagnostics/semantic lookup, not binding inputs.
/// A slot is explicitly padding when no semantic node is assigned to it. Padding is not
/// a logical history result, and the physical view's Count is NOT the history row count.
/// </summary>
public sealed class RowSlot : INotifyPropertyChanged
{
    private HistoryDisplayNode? _node;

    internal RowSlot(int physicalIndex) => PhysicalIndex = physicalIndex;

    public int PhysicalIndex { get; }
    public int SemanticIndex => _node?.Index ?? -1;
    public HistoryDisplayNode? Node => _node;
    public object? Content => _node?.Content;
    public ClipItemViewModel? Row => _node?.Row;
    public HistoryDisplayGroup? Header => _node?.Header;
    public bool IsClip => Row is not null;
    public bool IsHeader => Header is not null;
    public bool IsPadding => _node is null;
    public long BindingVersion { get; private set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    internal bool Matches(HistoryDisplayNode? node)
        => ReferenceEquals(Content, node?.Content) && SemanticIndex == (node?.Index ?? -1);

    internal void ReleaseAfterOwnerClosed()
    {
        // A disposed owner must not publish Content changes into its already-closed WPF
        // cells. Break event and snapshot references without touching their visual DPs.
        PropertyChanged = null;
        if (_node is null) return;
        _node = null;
        BindingVersion++;
    }

    internal void Rebind(HistoryDisplayNode? node)
    {
        var oldContent = Content;
        if (Matches(node)) return;
        _node = node;
        BindingVersion++;
        // A move of the same real row only changes its inspectable semantic position.
        // Never broadcast row properties, empty property names, or collection Replace.
        if (!ReferenceEquals(oldContent, Content))
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Content)));
    }
}
