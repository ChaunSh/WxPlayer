namespace NewPlayer.Controls;

internal enum PlayerDisplayMode
{
    Both,
    LyricsOnly,
    ControlsOnly
}

/// <summary>Cycles between Both, LyricsOnly, and ControlsOnly while allowing the queue overlay to cover the side pane.</summary>
internal sealed class PlayerPaneState
{
    public PlayerDisplayMode Mode { get; private set; } = PlayerDisplayMode.Both;
    public bool QueueVisible { get; private set; }
    public bool LyricsVisible => !QueueVisible && Mode != PlayerDisplayMode.ControlsOnly;
    public bool ControlsVisible => QueueVisible || Mode != PlayerDisplayMode.LyricsOnly;
    public bool LyricsOnlyActive => !QueueVisible && Mode == PlayerDisplayMode.LyricsOnly;
    public bool HasSidePane => LyricsVisible || QueueVisible;

    public void ToggleLyrics()
    {
        if (QueueVisible)
        {
            QueueVisible = false;
            if (Mode == PlayerDisplayMode.ControlsOnly)
                Mode = PlayerDisplayMode.Both;
            return;
        }
        Mode = Mode switch
        {
            PlayerDisplayMode.Both => PlayerDisplayMode.LyricsOnly,
            PlayerDisplayMode.LyricsOnly => PlayerDisplayMode.ControlsOnly,
            _ => PlayerDisplayMode.Both
        };
    }

    public void ToggleQueue() => QueueVisible = !QueueVisible;
}
