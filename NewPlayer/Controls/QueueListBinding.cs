using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using NewPlayer.Models;
using NewPlayer.Services;

namespace NewPlayer.Controls;

internal sealed class QueueListBinding
{
    private readonly ListView _list;
    private List<QueueRow>? _rows;
    private bool _pending;
    private ScrollIntoViewAlignment? _scroll;

    public QueueListBinding(ListView list)
    {
        _list = list;
        _list.Loaded += (_, _) => ScheduleSelection();
        _list.ItemClick += (_, e) =>
        {
            if (e.ClickedItem is QueueRow row && IsCurrentRow(row))
                _ = AppServices.Playback.PlayIndexAsync(row.Index);
        };
    }

    public bool IsBound => _rows is not null;

    public bool IsCurrentRow(QueueRow row) =>
        _rows is not null && row.Index < _rows.Count && ReferenceEquals(row, _rows[row.Index]) &&
        row.Matches(AppServices.Playback.Queue);

    public void Clear()
    {
        _scroll = null;
        if (_rows is null) return;
        _rows = null;
        _list.ItemsSource = null;
    }

    public void Update(bool refresh, ScrollIntoViewAlignment? scroll)
    {
        var tracks = AppServices.Playback.Queue;
        if (refresh || _rows?.Count != tracks.Count)
        {
            var rows = QueueRow.Sync(_rows, tracks);
            if (!ReferenceEquals(rows, _rows))
            {
                _rows = rows;
                _list.ItemsSource = rows;
            }
        }
        _scroll = scroll ?? _scroll;
        ScheduleSelection();
    }

    // Let WinUI finish its current layout pass. Coalesce rapid mode changes and
    // read the latest index here, never a stale song captured before a reorder.
    private void ScheduleSelection()
    {
        if (_pending || _rows is null || !_list.IsLoaded) return;
        _pending = _list.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _pending = false;
            if (_rows is null || !_list.IsLoaded) return;
            var index = AppServices.Playback.CurrentIndex;
            if (index < 0 || index >= _rows.Count || !IsCurrentRow(_rows[index])) return;
            var row = _rows[index];
            var scroll = _scroll;
            _scroll = null;
            if (_list.SelectedIndex != index) _list.SelectedIndex = index;
            if (scroll.HasValue) _list.ScrollIntoView(row, scroll.Value);
        });
    }
}
