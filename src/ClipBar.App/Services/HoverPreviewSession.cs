using System.Windows;
using ClipBar.Core.Models;

namespace ClipBar.App.Services;

/// <summary>One candidate and its stationary dwell; independent of dispatcher tick frequency.</summary>
internal sealed class HoverPreviewSession
{
    private ClipItem? _item;
    private Point _point;
    private long _stationarySince;
    private bool _open;

    internal void Move(ClipItem item, Point point, long now)
    {
        if (ReferenceEquals(item, _item) && (_open || (point - _point).LengthSquared <= 1)) return;
        _item = item;
        _point = point;
        _stationarySince = now;
        _open = false;
    }

    internal ClipItem? TryOpen(long now)
    {
        if (_item is null || (!_open && now - _stationarySince < 650)) return null;
        _open = true;
        return _item;
    }

    internal void Cancel()
    {
        _item = null;
        _open = false;
    }
}
