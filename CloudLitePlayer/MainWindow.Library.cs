using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using CloudLitePlayer.Views;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private const string CloudViewKey = "cloud_drive";
    private bool IsMixedView => _activeViewKey.StartsWith("mixed:", StringComparison.Ordinal);
    private readonly MixedPlaylistStore _mixedStore = new();
    private MixedPlaylist? _openMix;
    private Guid? _lastMixId;
    private CancellationTokenSource? _libraryRequest;
    private int? _nextCloudOffset;
    private readonly HashSet<TrackKey> _cloudTrackKeys = [];
    private bool _cloudNeedsLogin;
    private CancellationTokenSource? _cloudUpload;
    private int _uploadPercent;

    private void UpdateUploadButton()
    {
        CloudUploadBtn.Visibility = VisibleIf(_activeViewKey == CloudViewKey && _api.CurrentUser.IsLoggedIn && !_cloudNeedsLogin);
        CloudUploadBtn.Content = _cloudUpload == null ? "上传音乐" : $"取消上传（{_uploadPercent}%）";
        CloudUploadBtn.IsEnabled = _cloudUpload?.IsCancellationRequested != true;
    }

    private async void CloudUpload_Click(object sender, RoutedEventArgs e)
    {
        if (_cloudUpload is { } running) { running.Cancel(); UpdateUploadButton(); return; }
        long owner = _api.CurrentUser.UserId;
        if (owner <= 0 || _cloudNeedsLogin || _activeViewKey != CloudViewKey) return;
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = $"选择要上传到“{_api.CurrentUser.Nickname}”网易云盘的音乐",
            Filter = "音乐文件 (*.mp3;*.flac;*.m4a)|*.mp3;*.flac;*.m4a", CheckFileExists = true
        };
        if (picker.ShowDialog(this) != true || _api.CurrentUser.UserId != owner) return;
        using var cts = _cloudUpload = new CancellationTokenSource();
        _uploadPercent = 0;
        UpdateUploadButton();
        var progress = new Progress<int>(percent =>
        {
            if (_cloudUpload != cts || percent == _uploadPercent) return;
            _uploadPercent = percent;
            UpdateUploadButton();
        });
        try
        {
            await _api.UploadCloudTrackAsync(picker.FileName, progress, cts.Token);
            if (_api.CurrentUser.UserId != owner) return;
            ShowToast("网易云已确认上传");
            if (_activeViewKey == CloudViewKey) await OpenCloudAsync(false);
        }
        catch (OperationCanceledException) { if (IsLoaded) ShowToast("上传已停止，可刷新云盘查看结果"); }
        catch (Exception ex) { if (IsLoaded) ShowToast($"云盘上传未完成：{ex.Message}"); }
        finally { _cloudUpload = null; UpdateUploadButton(); }
    }

    private static Visibility VisibleIf(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    private void CancelLibraryRequest()
    {
        _libraryRequest?.Cancel();
        _libraryRequest?.Dispose();
        _libraryRequest = null;
    }

    private CancellationToken StartLibraryRequest()
    {
        CancelLibraryRequest();
        _libraryRequest = new();
        return _libraryRequest.Token;
    }

    private void ShowLibrary(string key, string title, string subtitle)
    {
        SearchSuggestPopup.IsOpen = false;
        UserPlaylistsList.SelectedItem = FavPlaylistsList.SelectedItem = FavAlbumsList.SelectedItem = null;
        _activeViewKey = key;
        _currentSourcePlaylistId = 0;
        UpdateNavIndicators();
        ShowTrackView(title, subtitle);
        ReplaceCurrentTracks([]);
        LibraryTools.Visibility = Visibility.Visible;
        PickMixBtn.Visibility = ManageMixBtn.Visibility = CloudMoreBtn.Visibility = Visibility.Collapsed;
        NewMixBtn.Visibility = VisibleIf(IsMixedView);
        CloudActionBtn.Visibility = VisibleIf(!IsMixedView);
        UpdateUploadButton();
        TracksListBox.Tag = IsMixedView ? "mixed" : null;
        SetLibraryNotice(null);
    }

    private void SetLibraryNotice(string? title, string? detail = null)
    {
        bool hasTracks = _allTracksInView.Count > 0;
        HeroActionRow.Visibility = TrackTableHeader.Visibility = VisibleIf(hasTracks);
        bool noMatches = hasTracks && _currentTracks.Count == 0;
        LibraryNoticeTitle.Text = noMatches ? "没有匹配的歌曲" : title ?? string.Empty;
        LibraryNoticeText.Text = noMatches ? "试试其他歌名、歌手或专辑，也可以清空搜索。" : detail ?? string.Empty;
        LibraryNotice.Visibility = VisibleIf(noMatches || (!hasTracks && title != null));
    }

    private async void NavMixed_Click(object sender, RoutedEventArgs e) => await OpenMixAsync(_lastMixId);

    private async Task OpenMixAsync(Guid? id, bool navigate = true)
    {
        if (navigate) PushNavAction(() => OpenMixAsync(id));
        var ct = StartLibraryRequest();
        _cloudTrackKeys.Clear();
        _openMix = null;
        ShowLibrary($"mixed:{id}", "混合歌单", "在本机保存，播放时使用歌曲所属平台的账号。");
        try
        {
            var lists = await Task.Run(_mixedStore.List, ct);
            if (ct.IsCancellationRequested) return;
            _openMix = lists.FirstOrDefault(p => p.Id == id) ?? lists.FirstOrDefault();
            if (_openMix is not { } mix)
            {
                _lastMixId = null;
                SetLibraryNotice("还没有混合歌单", "点“新建歌单”，也可以从搜索结果中的歌曲直接创建。");
                return;
            }
            _lastMixId = mix.Id;
            _activeViewKey = $"mixed:{mix.Id}";
            PickMixBtn.Visibility = VisibleIf(lists.Count > 1);
            ManageMixBtn.Visibility = Visibility.Visible;
            ViewTitleText.Text = mix.Name;
            int qq = mix.Tracks.Count(t => t.Source == MusicSource.QQ);
            ViewSubtitleText.Text = $"本机混合歌单 · 网易云音乐 {mix.Tracks.Count - qq} 首 · QQ 音乐 {qq} 首";
            ReplaceCurrentTracks([.. mix.Tracks]);
            SetLibraryNotice("歌单里还没有歌曲", "搜索歌曲，点歌曲右侧的“⋯”，再选择要加入的混合歌单。");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            SetLibraryNotice("无法读取本地歌单", ex.Message);
            NewMixBtn.Visibility = Visibility.Collapsed;
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
    }

    private async void NavCloud_Click(object sender, RoutedEventArgs e) => await OpenCloudAsync();

    private async Task OpenCloudAsync(bool navigate = true)
    {
        if (navigate) PushNavAction(() => OpenCloudAsync());
        CancelLibraryRequest();
        _nextCloudOffset = null;
        _cloudTrackKeys.Clear();
        ShowLibrary(CloudViewKey, "音乐云盘", "网易云音乐个人云盘");
        _cloudNeedsLogin = !_api.CurrentUser.IsLoggedIn;
        UpdateUploadButton();
        CloudActionBtn.IsEnabled = true;
        if (_cloudNeedsLogin)
        {
            ShowCloudLoginState();
            return;
        }
        await LoadCloudPageAsync(0);
    }

    private void ShowCloudLoginState()
    {
        _cloudNeedsLogin = true;
        UpdateUploadButton();
        _nextCloudOffset = null;
        CloudMoreBtn.Visibility = Visibility.Collapsed;
        CloudActionBtn.Content = "登录网易云音乐";
        ViewSubtitleText.Text = "网易云音乐个人云盘";
        ReplaceCurrentTracks([]);
        SetLibraryNotice("登录后查看云盘歌曲", "使用上传歌曲的网易云账号登录，可在这里播放或加入混合歌单。");
    }

    private async Task LoadCloudPageAsync(int offset)
    {
        var ct = StartLibraryRequest();
        long owner = _api.CurrentUser.UserId;
        CloudActionBtn.Content = "刷新";
        CloudActionBtn.IsEnabled = CloudMoreBtn.IsEnabled = false;
        int gen = BeginLoading(offset == 0 ? "正在读取云盘…" : "正在读取更多歌曲…");
        try
        {
            var page = await _api.GetCloudDrivePageAsync(offset, 100, ct);
            if (ct.IsCancellationRequested || _activeViewKey != CloudViewKey || _api.CurrentUser.UserId != owner) return;
            var fresh = page.Tracks.Where(t => _cloudTrackKeys.Add(TrackKey.From(t))).ToList();
            // Offset counts upstream records (including unplayable or duplicated rows), not displayed rows.
            _nextCloudOffset = page.NextOffset is int next && next > offset ? next : null;
            if (offset == 0) ReplaceCurrentTracks(fresh, animateReveal: fresh.Count > 0);
            else
            {
                SyncLikedFlags(fresh);
                SyncPlayingFlags(fresh);
                // The player owns a separate queue snapshot. Extend the view without copying old pages.
                _allTracksInView.AddRange(fresh);
                var scroll = FindDescendant<ScrollViewer>(TracksListBox);
                double at = scroll?.VerticalOffset ?? 0;
                if (string.IsNullOrWhiteSpace(PlaylistFilterBox.Text)) TracksListBox.Items.Refresh();
                else ApplyPlaylistFilter(PlaylistFilterBox.Text);
                scroll?.ScrollToVerticalOffset(at);
            }
            var name = string.IsNullOrWhiteSpace(_api.CurrentUser.Nickname) ? "网易云音乐" : _api.CurrentUser.Nickname;
            ViewSubtitleText.Text = $"{name} · 已显示 {_allTracksInView.Count} 首" +
                (page.Total is int total ? $" / 共 {total} 首" : string.Empty) +
                (page.UsedBytes is >= 0 && page.CapacityBytes is > 0
                    ? $" · 已用 {page.UsedBytes / 1073741824d:0.##} / {page.CapacityBytes / 1073741824d:0.##} GiB" : string.Empty);
            CloudMoreBtn.Visibility = VisibleIf(_nextCloudOffset.HasValue);
            SetLibraryNotice(_nextCloudOffset.HasValue ? "这一页没有可显示的歌曲" : "云盘里还没有可显示的歌曲",
                _nextCloudOffset.HasValue ? "点“加载更多”查看后续歌曲。" : "上传歌曲后，点“刷新”即可查看。");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested || _activeViewKey != CloudViewKey) return;
            if (ex is NeteaseCloudException { RequiresLogin: true }) ShowCloudLoginState();
            else if (_allTracksInView.Count > 0) ShowToast($"本页读取失败，可重新加载：{ex.Message}");
            else SetLibraryNotice("云盘读取失败", $"{ex.Message}  点“刷新”重试。");
        }
        finally
        {
            EndLoading(gen);
            if (!ct.IsCancellationRequested) CloudActionBtn.IsEnabled = CloudMoreBtn.IsEnabled = true;
        }
    }

    private async void CloudAction_Click(object sender, RoutedEventArgs e)
    {
        if (!_cloudNeedsLogin) { await OpenCloudAsync(false); return; }
        if (!await ShowLoginOverlayAsync(MusicSource.Netease)) return;
        // Login invalidation has already refreshed the drive; don't switch the browsing source.
        if (_activeSource == MusicSource.Netease) await RefreshAccountPanelAsync();
        else UpdateSourceVisuals();
    }

    private async void CloudMore_Click(object sender, RoutedEventArgs e)
    {
        if (_activeViewKey == CloudViewKey && _nextCloudOffset is int offset) await LoadCloudPageAsync(offset);
    }

    private void SignOut(MusicSource source)
    {
        if (source == MusicSource.Netease) _api.Logout();
        else _qq.ClearCookie();
        InvalidatePlaybackForAccountChange(source);
    }

    private void OnLibraryAccountChanged(MusicSource source)
    {
        if (source == MusicSource.Netease)
        {
            _cloudUpload?.Cancel();
            if (_activeViewKey == CloudViewKey) _ = OpenCloudAsync(false);
        }
        if (source == _activeSource)
        {
            _dailyPreviewTracks = [];
            if (_activeViewKey.StartsWith("daily_", StringComparison.Ordinal) || _activeViewKey.StartsWith("pl_", StringComparison.Ordinal))
            {
                _navHistory.Clear();
                _currentNavAction = null;
                _ = LoadDiscoverAsync();
            }
        }
        SyncLikedFlags(_allTracksInView);
    }

    private ContextMenu LibraryMenu(FrameworkElement anchor)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = anchor, Placement = PlacementMode.Bottom, MinWidth = 175, MaxWidth = 370,
            MaxHeight = Math.Max(210, ActualHeight * 0.65), Padding = new Thickness(4)
        };
        menu.Resources[typeof(MenuItem)] = (Style)FindResource("LibraryMenuItemStyle");
        menu.SetResourceReference(BackgroundProperty, "ThemeSettingsBgBrush");
        menu.SetResourceReference(BorderBrushProperty, "ThemeBorderBrush");
        return menu;
    }

    private void MenuAction(ContextMenu menu, string label, Func<Task> action)
    {
        var item = new MenuItem { Header = label, ToolTip = label };
        item.Click += async (_, _) => await RunLibraryActionAsync(action);
        menu.Items.Add(item);
    }

    private async Task RunLibraryActionAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { ShowToast($"歌单操作失败：{ex.Message}"); }
    }

    private async void PickMix_Click(object sender, RoutedEventArgs e) => await RunLibraryActionAsync(async () =>
    {
        string key = _activeViewKey;
        var lists = await Task.Run(_mixedStore.List);
        if (_activeViewKey != key) return;
        var menu = LibraryMenu(PickMixBtn);
        foreach (var list in lists) MenuAction(menu, $"{list.Name}（{list.Tracks.Count} 首）", () => OpenMixAsync(list.Id));
        if (menu.HasItems) menu.IsOpen = true;
    });

    private async void NewMix_Click(object sender, RoutedEventArgs e) => await RunLibraryActionAsync(() => NewMixAsync(null));

    private async Task NewMixAsync(TrackItem? first)
    {
        var dialog = new LibraryDialog(this, "新建混合歌单", first == null ? "歌单名称" : $"为《{first.Name}》新建歌单", first == null ? "创建" : "创建并加入", "");
        if (dialog.ShowDialog() != true) return;
        string name = dialog.PlaylistName, view = _activeViewKey;
        Guid id = await Task.Run(() => _mixedStore.Create(name, first));
        ShowToast(first == null ? $"已创建“{name}”" : $"已加入“{name}”");
        if (view == _activeViewKey && IsMixedView) await OpenMixAsync(id, false);
    }

    private void ManageMix_Click(object sender, RoutedEventArgs e)
    {
        if (!IsMixedView || _openMix is not { } mix) return;
        var menu = LibraryMenu(ManageMixBtn);
        MenuAction(menu, "重命名", async () =>
        {
            var dialog = new LibraryDialog(this, "重命名混合歌单", "歌单名称", "保存", mix.Name);
            if (dialog.ShowDialog() != true) return;
            var name = dialog.PlaylistName;
            await Task.Run(() => _mixedStore.Rename(mix.Id, name));
            await RefreshMixIfOpenAsync(mix.Id);
        });
        MenuAction(menu, "删除歌单…", async () =>
        {
            if (new LibraryDialog(this, "删除混合歌单", $"删除本机的“{mix.Name}”？网易云和 QQ 音乐中的歌曲不会被删除。", "删除歌单").ShowDialog() != true) return;
            await Task.Run(() => _mixedStore.Delete(mix.Id));
            await RefreshMixIfOpenAsync(mix.Id);
        });
        menu.IsOpen = true;
    }

    private Task RefreshMixIfOpenAsync(Guid id) => IsMixedView && _openMix?.Id == id ? OpenMixAsync(id, false) : Task.CompletedTask;

    private async void RowActions_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement { DataContext: TrackItem track } anchor) return;
        await RunLibraryActionAsync(async () =>
        {
            string key = _activeViewKey;
            var lists = await Task.Run(_mixedStore.List);
            if (!anchor.IsVisible || !ReferenceEquals(anchor.DataContext, track) || _activeViewKey != key) return;
            var menu = LibraryMenu(anchor);
            menu.Items.Add(new MenuItem { Header = "加入混合歌单", IsEnabled = false });
            foreach (var list in lists)
                MenuAction(menu, list.Name, async () =>
                {
                    bool added = await Task.Run(() => _mixedStore.AddTrack(list.Id, track));
                    ShowToast(added ? $"已加入“{list.Name}”" : $"“{list.Name}”里已有这首歌");
                    if (added) await RefreshMixIfOpenAsync(list.Id);
                });
            MenuAction(menu, "新建歌单并加入…", () => NewMixAsync(track));
            if (IsMixedView && _openMix is { } mix)
            {
                menu.Items.Add(new Separator());
                MenuAction(menu, "从这个歌单移除", async () =>
                {
                    await Task.Run(() => _mixedStore.RemoveTrack(mix.Id, track));
                    await RefreshMixIfOpenAsync(mix.Id);
                });
            }
            if (key == CloudViewKey && track.CloudOwnerId > 0)
            {
                menu.Items.Add(new Separator());
                MenuAction(menu, "从网易云盘删除…", () => DeleteCloudFileAsync(track));
            }
            menu.IsOpen = true;
        });
    }

    private async Task DeleteCloudFileAsync(TrackItem track)
    {
        if (_activeViewKey != CloudViewKey || track.CloudOwnerId != _api.CurrentUser.UserId) return;
        if (_cloudUpload != null) { ShowToast("请在上传结束或取消后删除云盘文件"); return; }
        string prompt = $"从“{_api.CurrentUser.Nickname}”的网易云盘永久删除《{track.Name}》？此操作会同步到网易云音乐。";
        if (new LibraryDialog(this, "删除云盘歌曲", prompt, "从云盘删除").ShowDialog() != true) return;
        var ct = StartLibraryRequest();
        try
        {
            await _api.DeleteCloudTrackAsync(track, ct);
            _prefetchedUrl = null;
            if (_player.HasPreloadedTrack(track)) _player.InvalidatePreload();
            if (!ct.IsCancellationRequested && _activeViewKey == CloudViewKey)
            {
                ShowToast("已从网易云盘删除");
                await OpenCloudAsync(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { if (!ct.IsCancellationRequested) ShowToast($"云盘删除未确认，请刷新查看：{ex.Message}"); }
    }
}
