using System.Windows;
using System.Windows.Controls;
using System.IO;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private CancellationTokenSource? _qualityChangeCts;
    private CancellationTokenSource? _startingTrackCts;
    private int _qualityRevision;

    private static bool FixedQuality(TrackItem? track) =>
        track is { Source: MusicSource.Local } or { CloudSongId: > 0 } or { CloudOwnerId: > 0 };

    private void SettingsQuality_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string tag ||
            !Enum.TryParse<MusicSource>(tag, out var source)) return;
        _qualityPopupSource = source;
        QualityPopup.PlacementTarget = button;
        QualityPopup.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        UpdateQualityPopupForSource(source);
        QualityPopup.IsOpen = true;
    }

    private void RefreshQualitySettings()
    {
        SettingsNeteaseQualityBtn.Content = GetPreferredQuality(MusicSource.Netease).ToDisplayName() + " ›";
        SettingsQQQualityBtn.Content = GetPreferredQuality(MusicSource.QQ).ToDisplayName(MusicSource.QQ) + " ›";
        RefreshAudioDeviceButtonText();
        var track = _player.CurrentTrack;
        if (track == null)
        {
            SettingsQualityStatusText.Text = "两个音源分别保存偏好，重新打开后继续使用。";
            return;
        }
        if (FixedQuality(track))
        {
            SettingsQualityStatusText.Text = track.Source == MusicSource.Local
                ? "本地音乐按文件音质播放，在线音质设置仅用于在线歌曲。"
                : "云盘歌曲不支持切换音质，在线音质设置仅用于在线歌曲。";
            return;
        }
        string source = track.Source == MusicSource.QQ ? "QQ 音乐" : "网易云音乐";
        string actual = _actualQualityTrackId == track.Id && _actualQualitySource == track.Source && _actualTrackQuality is { } quality
            ? quality.ToDisplayName(track.Source) : "待音源确认";
        SettingsQualityStatusText.Text = $"{source} · 目标：{GetPreferredQuality(track.Source).ToDisplayName(track.Source)} · 实际：{actual}";
    }

    private void QualityOption_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag } ||
            !Enum.TryParse<AudioQuality>(tag, out var quality) || !Enum.IsDefined(quality)) return;
        if (ReferenceEquals(QualityPopup.PlacementTarget, BigQualityBadge) && FixedQuality(_player.CurrentTrack))
        {
            QualityPopup.IsOpen = false;
            return;
        }
        var source = _qualityPopupSource;
        if (source == MusicSource.QQ && quality == AudioQuality.Higher) quality = AudioQuality.ExHigh;
        bool changed = GetPreferredQuality(source) != quality;
        QualityPopup.IsOpen = false;
        if (source == MusicSource.QQ) _settings.QQQuality = quality;
        else _settings.Quality = quality;
        if (_activeSource == source) _player.Quality = quality;
        AppSettingsService.Save(_settings);
        UpdateQualityBadgeTexts();
        UpdateQualityPopupForSource(source);
        if (!changed) return;

        bool affectsCurrentTrack = _player.CurrentTrack?.Source == source && !FixedQuality(_player.CurrentTrack);
        if (affectsCurrentTrack)
        {
            ++_qualityRevision;
            _qualityChangeCts?.Cancel();
        }
        _playbackRevisions.Advance(source);
        InvalidatePlaybackArtifacts(source);
        // 首次起播仍由 PlayTrackAsync 独占提交；它会发现新偏好并重新取链。
        if (_startingTrackCts != null && ReferenceEquals(_startingTrackCts, _playTrackCts)) return;
        if (_player.PeekNextTrack()?.Source == source)
            _ = _player.NetworkStreamingUnsupported ? PrefetchNextTrackAudioAsync() : PrefetchNextTrackUrlAsync();
        if (affectsCurrentTrack)
            _ = ApplyQualityToCurrentTrackAsync(quality, source);
        else
            ShowToast($"已保存{(source == MusicSource.QQ ? "QQ 音乐" : "网易云音乐")}目标音质：{quality.ToDisplayName(source)}");
    }

    private async Task ApplyQualityToCurrentTrackAsync(AudioQuality quality, MusicSource source)
    {
        if (_player.CurrentTrack is not TrackItem track || track.Source != source || FixedQuality(track)) return;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_playTrackCts?.Token ?? CancellationToken.None);
        _qualityChangeCts = cts;
        var ct = cts.Token;
        int revision = _qualityRevision;
        bool IsCurrentRequest() => !ct.IsCancellationRequested && revision == _qualityRevision &&
            ReferenceEquals(_player.CurrentTrack, track) && GetPreferredQuality(source) == quality;
        string target = quality.ToDisplayName(source);
        try
        {
            bool local = _player.NetworkStreamingUnsupported;
            bool openFailed = false;
            var resolved = await PlaybackPreparation.PrepareAsync(() =>
                {
                    if (!IsCurrentRequest()) throw new OperationCanceledException(ct);
                    return CapturePlaybackKey(track);
                },
                (key, token) =>
                {
                    openFailed = false;
                    return ResolvePlayUrlAsync(track, key, token);
                },
                async (value, token) =>
                {
                    if (local) value = await PrepareBufferedPlaybackAsync(track, value, token);
                    token.ThrowIfCancellationRequested();
                    if (!IsCurrentRequest()) throw new OperationCanceledException(token);
                    if (!IsPlaybackCurrent(value.Key)) return value;
                    if (string.IsNullOrEmpty(value.Url) || (local && !File.Exists(value.Url)))
                        return value with { Url = null, Error = $"音质缓冲失败，已保存目标「{target}」，继续当前播放" };
                    // 每次提交读取进度；同一请求的原生重试保留最新播放/暂停意图。
                    bool started = await _player.SwitchQualityKeepingPositionAsync(track, value.Url,
                        _player.Position, _player.PlayWhenReady, local,
                        isValid: () => IsPlaybackCurrent(value.Key), cancellationToken: token);
                    token.ThrowIfCancellationRequested();
                    if (!started && IsPlaybackCurrent(value.Key) && !local)
                    {
                        value = await PrepareBufferedPlaybackAsync(track, value, token);
                        token.ThrowIfCancellationRequested();
                        if (!IsCurrentRequest()) throw new OperationCanceledException(token);
                        if (!IsPlaybackCurrent(value.Key)) return value;
                        if (string.IsNullOrEmpty(value.Url) || !File.Exists(value.Url))
                            return value with { Url = null, Error = $"音质缓冲失败，已保存目标「{target}」，继续当前播放" };
                        started = await _player.SwitchQualityKeepingPositionAsync(track, value.Url,
                            _player.Position, _player.PlayWhenReady, isLocalFile: true,
                            isValid: () => IsPlaybackCurrent(value.Key), cancellationToken: token);
                        token.ThrowIfCancellationRequested();
                        if (started) _bufferedAudio[value.Key] = new(value.Url, value.ActualQuality);
                    }
                    openFailed = !started;
                    return started ? value : value with { Url = null };
                }, IsPlaybackCurrent, ct);
            if (!IsCurrentRequest()) return;
            if (string.IsNullOrEmpty(resolved.Url))
            {
                if (!openFailed)
                    ShowToast(resolved.Error ?? $"《{track.Name}》暂无可播音质，已保存目标「{target}」，继续当前播放");
                return;
            }
            var actual = resolved.ActualQuality;
            if (local) _bufferedAudio[resolved.Key] = new(resolved.Url, actual);
            _actualQualityTrackId = track.Id;
            _actualQualitySource = track.Source;
            _actualTrackQuality = actual;

            // 若当前账号无权限或曲目缺档导致服务端降档，音质选择与显示同步回退到实际可用音质
            if (actual is { } granted && granted.ToRank() < quality.ToRank())
            {
                if (source == MusicSource.QQ) _settings.QQQuality = granted;
                else _settings.Quality = granted;
                if (_activeSource == source) _player.Quality = granted;
                AppSettingsService.Save(_settings);
                UpdateQualityPopupForSource(source);
                UpdateQualityBadgeTexts();
                ShowToast($"当前账号或曲目不支持「{target}」，已自动回退为「{granted.ToDisplayName(source)}」");
            }
            else
            {
                UpdateQualityBadgeTexts();
                string result = actual is { } okQ ? okQ.ToDisplayName(source) : target;
                ShowToast($"已切换音质：{result}");
            }
            _ = PrefetchNextTrackUrlAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (IsCurrentRequest()) ShowToast($"切换音质失败：{ex.Message}；目标「{target}」已保存，继续当前播放");
        }
        finally
        {
            if (ReferenceEquals(_qualityChangeCts, cts)) _qualityChangeCts = null;
        }
    }

    private void RefreshAudioDeviceButtonText()
    {
        if (SettingsAudioDeviceBtnText == null) return;
        string name = string.IsNullOrWhiteSpace(_settings.PreferredAudioDeviceName)
            ? "系统默认输出设备"
            : _settings.PreferredAudioDeviceName;
        SettingsAudioDeviceBtnText.Text = name + " ›";
    }

    private void SettingsAudioDevice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        var devices = _player.GetOutputDevices();
        AudioDeviceList.ItemsSource = devices;
        AudioDevicePopup.PlacementTarget = fe;
        AudioDevicePopup.IsOpen = true;
    }

    private void AudioDeviceOption_Click(object sender, RoutedEventArgs e)
    {
        AudioDevicePopup.IsOpen = false;
        if (sender is not FrameworkElement fe || fe.Tag is not AudioOutputDevice device)
            return;

        string savedName = device.Index < 0 ? string.Empty : device.Name;
        bool ok = _player.SwitchOutputDevice(device.Index, savedName);
        if (ok)
        {
            _settings.PreferredAudioDeviceName = savedName;
            AppSettingsService.Save(_settings);
            RefreshAudioDeviceButtonText();
            ShowToast($"已切换输出设备：{device.Name}");
        }
        else
        {
            ShowToast($"切换输出设备失败：{device.Name}");
        }
    }
}
