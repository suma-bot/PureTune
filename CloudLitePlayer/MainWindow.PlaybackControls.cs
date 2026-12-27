using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private int _sleepChoice;
    private long _sleepDeadline;
    private TrackItem? _sleepTarget;
    private DispatcherTimer? _sleepClock;

    private void ToggleTraySpatial()
    {
        if (_isReallyExiting) return;
        bool enable = AudioSpatialDsp.ParseMode(_settings.SpatialAudioMode) != SpatialAudioMode.Wide3D;
        _settings.SpatialAudioMode = (enable ? SpatialAudioMode.Wide3D : SpatialAudioMode.Off).ToString();
        ApplySpatialSettingsToEngine();
        ShowToast(enable ? "已开启 3D 丽音" : "已关闭 3D 丽音");
    }

    private void Sleep_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out int choice)) SetSleep(choice);
    }

    private void StopSleepClock()
    {
        if (_sleepClock == null) return;
        _sleepClock.Stop();
        _sleepClock.Tick -= SleepTick;
        _sleepClock = null;
    }

    private void SetSleep(int choice)
    {
        if (_isReallyExiting || choice is < 0 or > 4) return;
        if (choice == 4 && _player.CurrentTrack == null)
        {
            ShowToast("请先选择一首歌");
            return;
        }
        StopSleepClock();
        _sleepChoice = choice;
        _sleepTarget = choice == 4 ? _player.CurrentTrack : null;
        _player.PauseAtEndOf(_sleepTarget);
        int minutes = choice switch { 1 => 15, 2 => 30, 3 => 60, _ => 0 };
        _sleepDeadline = Environment.TickCount64 + minutes * 60000L;
        if (minutes != 0)
        {
            _sleepClock = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher);
            _sleepClock.Tick += SleepTick;
        }
        RefreshSleepStatus();
    }

    private void SleepTick(object? sender, EventArgs e)
    {
        if (sender != _sleepClock || _isReallyExiting) return;
        if (Environment.TickCount64 < _sleepDeadline) { RefreshSleepStatus(); return; }
        SetSleep(0);
        ++_transportRevision;
        _reconnectCts?.Cancel();
        _qualityChangeCts?.Cancel();
        if (ReferenceEquals(_startingTrackCts, _playTrackCts)) _startingTrackCts?.Cancel();
        _player.PauseForSleep();
        ShowToast("睡眠定时结束，已暂停播放");
    }

    private void SleepTrackFinished()
    {
        if (_sleepChoice != 4) return;
        SetSleep(0);
        ShowToast("本首已播完，已暂停播放");
    }

    private void RefreshSleepStatus(TrackItem? track = null)
    {
        string status = _sleepChoice == 4 ? "本首结束后暂停" : "未开启";
        if (_sleepClock != null)
        {
            long left = Math.Max(1, _sleepDeadline - Environment.TickCount64);
            status = $"剩余 {(left + 59999) / 60000} 分钟";
            // Schedule only the next minute boundary. Delays never accumulate.
            _sleepClock.Stop();
            _sleepClock.Interval = TimeSpan.FromMilliseconds((left - 1) % 60000 + 1);
            _sleepClock.Start();
        }
        SleepStatus.Text = status;
        SleepStatus.SetResourceReference(TextBlock.ForegroundProperty, _sleepChoice != 0 ? "ThemeAccentBrush" : "ThemeTextSecondary");
        foreach (var b in new[] { SleepOff, Sleep15, Sleep30, Sleep60, SleepEnd })
        {
            bool selected = Equals(b.Tag, _sleepChoice.ToString());
            if (selected)
            {
                b.SetResourceReference(BackgroundProperty, "ThemeAccentBrush");
                b.Foreground = Brushes.White;
            }
            else
            {
                b.Background = Brushes.Transparent;
                b.SetResourceReference(ForegroundProperty, "ThemeTextPrimary");
            }
        }
        track ??= _player.CurrentTrack;
        string title = track == null ? "PureTune" : $"{track.Name} - {track.Artists} | PureTune";
        _trayIcon?.UpdateTooltip(_sleepChoice == 0 ? title : $"睡眠定时 · {status}\n{title}");
    }

    private static bool EditingText()
    {
        for (var node = Keyboard.FocusedElement as DependencyObject; node != null;)
        {
            if (node is TextBoxBase or PasswordBox or ComboBox or ComboBoxItem or DatePicker or MenuBase or MenuItem)
                return true;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        }
        return false;
    }

    private bool DismissTopLayer(RoutedEventArgs e)
    {
        if (Keyboard.FocusedElement is ComboBox { IsDropDownOpen: true } or ComboBoxItem or MenuItem) return false;
        if (QualityPopup.IsOpen) QualityPopup.IsOpen = false;
        else if (AudioDevicePopup.IsOpen) AudioDevicePopup.IsOpen = false;
        else if (AddToPlaylistPopup.IsOpen) AddToPlaylistPopup.IsOpen = false;
        else if (SearchSuggestPopup.IsOpen) SearchSuggestPopup.IsOpen = false;
        else if (EqOverlay.IsVisible) CloseEqModal();
        else if (_isQueueOpen) SetQueueOpen(false);
        else if (LoginOverlay.IsVisible) LoginClose_Click(this, e);
        else if (_isSettingsOpen) CloseSettingsPanel();
        else if (WhatsNewOverlay.IsVisible) CloseWhatsNew_Click(this, e);
        else if (ArtistBioOverlay.IsVisible) CloseArtistBio_Click(this, e);
        else if (_isLyricsFullscreen) SetLyricsFullscreen(false);
        else if (_isLyricsViewOpen) CloseLyricsView_Click(this, e);
        else return false;
        return true;
    }

    private bool HandlePlaybackKey(Key key, ModifierKeys mods, bool repeat, RoutedEventArgs e)
    {
        if (key == Key.Escape) return !repeat && DismissTopLayer(e);
        if (EditingText() || LoginOverlay.IsVisible || WhatsNewOverlay.IsVisible ||
            _globalHotkeys?.Owns(mods, key) == true) return false;
        if (mods == ModifierKeys.Control && key is Key.Left or Key.Right)
        {
            if (!repeat)
            {
                if (key == Key.Left) PrevBtn_Click(this, e);
                else NextBtn_Click(this, e);
            }
            return true;
        }
        if (mods == ModifierKeys.Control && key is Key.Up or Key.Down)
        {
            AdjustVolumeByDelta(key == Key.Up ? 2 : -2);
            return true;
        }
        if (mods != ModifierKeys.None) return false;
        if (repeat && key is Key.Space or Key.M or Key.L or Key.E or Key.F11) return true;
        switch (key)
        {
            case Key.Space:
                if (_player.CurrentTrack == null && _pendingResumeTrack == null) return false;
                PlayPauseBtn_Click(this, e);
                break;
            case Key.Left:
            case Key.Right:
                if (_player.CurrentTrack == null) return false;
                double seconds = _pendingResumeTrack == null ? _player.Position.TotalSeconds : _pendingResumeSeconds;
                double target = Math.Clamp(seconds + (key == Key.Left ? -5 : 5), 0, _player.Duration.TotalSeconds);
                if (_pendingResumeTrack != null) _pendingResumeSeconds = target;
                SeekCurrentTrack(TimeSpan.FromSeconds(target));
                break;
            case Key.Up: AdjustVolumeByDelta(5); break;
            case Key.Down: AdjustVolumeByDelta(-5); break;
            case Key.M: MuteBtn_Click(this, e); break;
            case Key.L:
                if (_isLyricsViewOpen) CloseLyricsView_Click(this, e);
                else OpenLyricsView_Click(this, e);
                break;
            case Key.E:
                if (EqOverlay.IsVisible) CloseEqModal();
                else OpenEqModal_Click(this, e);
                break;
            case Key.F11:
                if (!_isLyricsViewOpen) OpenLyricsView_Click(this, e);
                SetLyricsFullscreen(!_isLyricsFullscreen);
                break;
            default: return false;
        }
        return true;
    }
}
