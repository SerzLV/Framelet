using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;

namespace Framelet;

/// <summary>
/// Plays the edit as the copy will look: cut parts are skipped, and zooms, covered areas and drawings show over the
/// picture as it plays. MP4 plays with its sound through Windows; a GIF, or an MP4 Windows cannot play, is shown frame
/// by frame without sound.
/// </summary>
internal partial class TrimWindow
{
    // The player may run a little ahead or behind the clock; past this it is put back in step.
    private static readonly long PlayerDrift = TimeSpan.FromMilliseconds(350).Ticks;
    private readonly Stopwatch _playClock = new();
    private DispatcherTimer? _playTimer;
    private long _playFrom;
    private bool _playing;
    private bool _usePlayer;
    private bool _playerFailed;
    private bool _advancing;
    private long _lastResync;
    private static readonly long ResyncEvery = TimeSpan.FromSeconds(2).Ticks;
    // The first check comes half a second in, once the player has had time to open the file.
    private static readonly long FirstResync = TimeSpan.FromMilliseconds(500).Ticks - ResyncEvery;

    internal bool IsPlaying => _playing;

    internal void TogglePlay()
    {
        if (_playing)
            Pause();
        else
            Play();
    }

    internal void Play()
    {
        if (_playing || _saving)
            return;
        if (_drawingHidden)
            SetDrawingHidden(false);
        if (_drawTool is not null)
            SetDrawTool(null);
        // From the start of the kept part when the playhead is outside it or at its very end.
        if (_playhead < _start || _playhead >= _end - TimeSpan.FromMilliseconds(100).Ticks)
            _playhead = _start;
        if (CutAt(_playhead) is { } cut)
            _playhead = cut.End;
        if (_playhead >= _end)
            return;

        _playing = true;
        _playFrom = _playhead;
        _playClock.Restart();
        _lastResync = FirstResync;
        _usePlayer = !_playerFailed && !_source.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);
        if (_usePlayer)
        {
            Player.Source ??= new Uri(_source);
            Player.Position = TimeSpan.FromTicks(_playhead);
            Player.Visibility = Visibility.Visible;
            Player.Play();
        }
        _playTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, (_, _) => Advance(), Dispatcher);
        _playTimer.Start();
        Update();
    }

    internal void Pause()
    {
        if (!_playing)
            return;
        _playing = false;
        _playTimer?.Stop();
        _playClock.Stop();
        if (_usePlayer)
        {
            Player.Pause();
            Player.Visibility = Visibility.Hidden;
        }
        Update();
    }

    /// <summary>Moves the playhead with the clock, jumping over cut parts and stopping at the end of the kept part.</summary>
    private void Advance()
    {
        if (!_playing)
            return;
        var time = _playFrom + _playClock.Elapsed.Ticks;
        if (CutAt(time) is { } cut)
        {
            time = cut.End;
            Restart(time);
        }
        if (time >= _end)
        {
            Pause();
            _playhead = Math.Max(_end - LastPicture, _start);
            Update();
            return;
        }
        // Put back in step at most every couple of seconds: a player that cannot keep up would otherwise be sought
        // over and over and look frozen.
        if (_usePlayer && _playClock.Elapsed.Ticks - _lastResync > ResyncEvery && Math.Abs(Player.Position.Ticks - time) > PlayerDrift)
        {
            Player.Position = TimeSpan.FromTicks(time);
            _lastResync = _playClock.Elapsed.Ticks;
        }
        _playhead = time;
        _advancing = true;
        try
        {
            Update();
        }
        finally
        {
            _advancing = false;
        }
    }

    private void Restart(long time)
    {
        _playFrom = time;
        _playClock.Restart();
        _lastResync = FirstResync;
        if (_usePlayer)
            Player.Position = TimeSpan.FromTicks(time);
    }

    /// <summary>True while the player shows the picture, so the frame-by-frame preview can rest.</summary>
    private bool PlayerShowsPicture => _playing && _usePlayer;

    private void UpdatePlayButton()
    {
        PlayButtonIcon.SetResourceReference(System.Windows.Shapes.Path.DataProperty, _playing ? "PauseIcon" : "PlayIcon");
        PlayButton.SetResourceReference(ToolTipProperty, UiText.Key(_playing ? "TrimPauseTip" : "TrimPlayTip"));
        PlayButton.IsEnabled = !_saving;
    }

    private void Play_Click(object sender, RoutedEventArgs e)
    {
        TogglePlay();
        Timeline.Focus();
    }

    private void Player_MediaFailed(object? sender, ExceptionRoutedEventArgs e)
    {
        // Windows cannot play this file; the picture is then shown frame by frame, without sound.
        Trace.WriteLine(e.ErrorException);
        _playerFailed = true;
        Player.Visibility = Visibility.Hidden;
        if (_playing)
        {
            _usePlayer = false;
            Update();
        }
    }

    private void StopPlayer()
    {
        _playTimer?.Stop();
        _playing = false;
        Player.Stop();
        Player.Close();
    }
}
