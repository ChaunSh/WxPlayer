namespace NewPlayer.Controls;

/// <summary>The queue temporarily covers the selected player view.</summary>
internal sealed class PlayerPaneState
{
    private bool _showLyrics = true;
    public bool QueueVisible { get; private set; }
    public bool LyricsVisible => _showLyrics && !QueueVisible;
    public bool HasSidePane => LyricsVisible || QueueVisible;

    public void ToggleLyrics()
    {
        _showLyrics = !LyricsVisible;
        QueueVisible = false;
    }

    public void ToggleQueue() => QueueVisible = !QueueVisible;
}
