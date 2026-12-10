using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using CloudLitePlayer.Views;

namespace CloudLitePlayer;

public partial class MainWindow
{
    public static readonly DependencyProperty IsTrackBatchModeProperty =
        DependencyProperty.Register(nameof(IsTrackBatchMode), typeof(bool), typeof(MainWindow), new PropertyMetadata(false));

    public static readonly DependencyProperty IsPlaylistBatchModeProperty =
        DependencyProperty.Register(nameof(IsPlaylistBatchMode), typeof(bool), typeof(MainWindow), new PropertyMetadata(false));

    public bool IsTrackBatchMode
    {
        get => (bool)GetValue(IsTrackBatchModeProperty);
        set => SetValue(IsTrackBatchModeProperty, value);
    }

    public bool IsPlaylistBatchMode
    {
        get => (bool)GetValue(IsPlaylistBatchModeProperty);
        set => SetValue(IsPlaylistBatchModeProperty, value);
    }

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
    private int _lastBatchAnchorIndex = -1;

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
        AddViewToMixBtn.Visibility = VisibleIf(hasTracks && !IsMixedView);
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
                SetLibraryNotice("还没有混合歌单", "点“新建歌单”，也可以从搜索结果或歌单直接创建。");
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
            SetLibraryNotice("歌单里还没有歌曲", "右键歌曲或点右侧“⋯”，也可以把整张歌单加入混合歌单。");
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
            else if (fresh.Count > 0)
            {
                SyncLikedFlags(fresh);
                SyncPlayingFlags(fresh);
                _allTracksInView.AddRange(fresh);
                IndexViewTracks(fresh);
                var scroll = FindDescendant<ScrollViewer>(TracksListBox);
                double at = scroll?.VerticalOffset ?? 0;
                var kw = PlaylistFilterBox.Text?.Trim();
                if (string.IsNullOrEmpty(kw))
                {
                    TracksListBox.Items.Refresh();
                }
                else
                {
                    // Incremental filter: only check newly arrived page instead of rescanning old pages.
                    foreach (var t in fresh)
                        if (MatchesFilter(t, kw)) _currentTracks.Add(t);
                    TracksListBox.Items.Refresh();
                }
                TrackPlaybackButtons.IsEnabled = _currentTracks.Count != 0;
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
        ExitPlaylistBatchMode();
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

    private ContextMenu LibraryMenu(FrameworkElement anchor, PlacementMode placement = PlacementMode.Bottom) => new()
    {
        PlacementTarget = anchor,
        Placement = placement,
        MinWidth = 185,
        MaxWidth = 360,
        MaxHeight = Math.Max(220, ActualHeight * 0.65)
    };

    private void MenuAction(ContextMenu menu, string label, Func<Task> action)
    {
        var item = new MenuItem { Header = label };
        // Only show a tooltip when the label is long enough to risk truncation.
        if (label.Length > 24) item.ToolTip = label;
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
        var lists = await Task.Run(_mixedStore.ListSummaries);
        if (_activeViewKey != key) return;
        var menu = LibraryMenu(PickMixBtn);
        foreach (var list in lists) MenuAction(menu, $"{list.Name}（{list.TrackCount} 首）", () => OpenMixAsync(list.Id));
        if (menu.HasItems) menu.IsOpen = true;
    });

    private async void NewMix_Click(object sender, RoutedEventArgs e) => await RunLibraryActionAsync(() => NewMixAsync([]));

    private async Task NewMixAsync(IReadOnlyList<TrackItem> tracks, string? sourceDescription = null)
    {
        string prompt = tracks.Count switch
        {
            0 => "歌单名称",
            1 => $"为《{tracks[0].Name}》新建歌单",
            _ => sourceDescription is not null
                ? $"为{sourceDescription}（共 {tracks.Count} 首）新建混合歌单"
                : $"为所选 {tracks.Count} 首歌曲新建混合歌单"
        };
        var dialog = new LibraryDialog(this, "新建混合歌单", prompt, tracks.Count == 0 ? "创建" : "创建并加入", "");
        if (dialog.ShowDialog() != true) return;
        string name = dialog.PlaylistName, view = _activeViewKey;
        Guid id = await Task.Run(() => _mixedStore.Create(name, tracks));
        ShowToast(tracks.Count == 0
            ? $"已创建“{name}”"
            : tracks.Count == 1 ? $"已加入“{name}”" : $"已创建“{name}”并加入 {tracks.Count} 首歌曲");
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

    #region Track Context Menu, Play Next & Batch Selection

    private async Task AddTracksToMixAsync(Guid mixId, string mixName, IReadOnlyList<TrackItem> tracks, string? sourceLabel = null)
    {
        if (tracks.Count == 0) { ShowToast("没有可加入的歌曲"); return; }
        var (added, skipped) = await Task.Run(() => _mixedStore.AddTracks(mixId, tracks));
        string prefix = string.IsNullOrEmpty(sourceLabel) ? string.Empty : $"从{sourceLabel}";
        if (added == 0)
            ShowToast(tracks.Count == 1 ? $"“{mixName}”里已有这首歌" : $"“{mixName}”里已包含全部 {tracks.Count} 首歌曲");
        else if (tracks.Count == 1)
            ShowToast($"已加入“{mixName}”");
        else
            ShowToast(skipped > 0
                ? $"已{prefix}加入 {added} 首歌曲到“{mixName}”（跳过 {skipped} 首重复）"
                : $"已{prefix}加入 {added} 首歌曲到“{mixName}”");
        if (added > 0) await RefreshMixIfOpenAsync(mixId);
    }

    private async Task EnqueueTracksNextAsync(IReadOnlyList<TrackItem> tracks)
    {
        if (tracks.Count == 0) return;
        var result = _player.EnqueueNext(tracks);
        if (result.Added == 0)
        {
            ShowToast("当前正在播放这首歌");
            return;
        }
        if (result.ShouldStartPlayback && result.FirstTrack is { } first)
        {
            _isRoamingMode = false;
            _queueSourceName = ViewTitleText.Text?.Trim() ?? string.Empty;
            _isMixedQueue = _player.HasMixedSources;
            if (_isQueueOpen) RefreshQueueList();
            await PlayTrackAsync(first);
            return;
        }
        _prefetchedUrl = null;
        _isMixedQueue = _player.HasMixedSources;
        if (_isQueueOpen) RefreshQueueList();
        ShowToast(result.Added == 1 ? $"已添加到下一首播放：《{result.FirstTrack!.Name}》" : $"已将 {result.Added} 首歌曲添加到下一首播放");
    }

    private async void RowActions_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement { DataContext: TrackItem track } anchor) return;
        IReadOnlyList<TrackItem> targets = IsTrackBatchMode && track.IsSelected
            ? GetSelectedTracks()
            : [track];
        await OpenTrackMenuAsync(anchor, targets, PlacementMode.Bottom, allowBatchToggle: true, clickedTrack: track);
    }

    private async void TrackRow_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBoxItem { DataContext: TrackItem track } row) return;
        e.Handled = true;
        IReadOnlyList<TrackItem> targets;
        if (IsTrackBatchMode)
        {
            if (!track.IsSelected)
            {
                track.IsSelected = true;
                UpdateTrackBatchBar();
            }
            targets = GetSelectedTracks();
        }
        else
        {
            targets = [track];
        }
        await OpenTrackMenuAsync(row, targets, PlacementMode.MousePoint, allowBatchToggle: true, clickedTrack: track);
    }

    private async void NewSongCard_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: TrackItem track } card) return;
        e.Handled = true;
        await OpenTrackMenuAsync(card, [track], PlacementMode.MousePoint, allowBatchToggle: false, clickedTrack: track);
    }

    private async Task OpenTrackMenuAsync(
        FrameworkElement anchor,
        IReadOnlyList<TrackItem> targets,
        PlacementMode placement,
        bool allowBatchToggle,
        TrackItem? clickedTrack = null)
    {
        if (targets.Count == 0) return;
        await RunLibraryActionAsync(async () =>
        {
            string key = _activeViewKey;
            var lists = await Task.Run(_mixedStore.ListSummaries);
            if (!anchor.IsVisible || _activeViewKey != key) return;
            if (clickedTrack != null && anchor.DataContext is TrackItem bound && !ReferenceEquals(bound, clickedTrack)) return;

            bool isBatch = targets.Count > 1;
            var menu = LibraryMenu(anchor, placement);
            MenuAction(menu, isBatch ? $"下一首播放（{targets.Count} 首）" : "下一首播放", () => EnqueueTracksNextAsync(targets));

            if (allowBatchToggle)
            {
                if (!IsTrackBatchMode)
                    MenuAction(menu, "批量选择", () => { EnterTrackBatchMode(clickedTrack); return Task.CompletedTask; });
                else
                    MenuAction(menu, "退出批量选择", () => { ExitTrackBatchMode(); return Task.CompletedTask; });
            }

            menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem { Header = isBatch ? $"将 {targets.Count} 首加入混合歌单" : "加入混合歌单", IsEnabled = false });
            foreach (var list in lists)
            {
                var dest = list;
                MenuAction(menu, dest.Name, () => AddTracksToMixAsync(dest.Id, dest.Name, targets));
            }
            MenuAction(menu, "新建歌单并加入…", () => NewMixAsync(targets));

            if (IsMixedView && _openMix is { } mix)
            {
                menu.Items.Add(new Separator());
                MenuAction(menu, isBatch ? $"从这个歌单移除（{targets.Count} 首）" : "从这个歌单移除", async () =>
                {
                    int removed = await Task.Run(() => _mixedStore.RemoveTracks(mix.Id, targets));
                    if (IsTrackBatchMode) ExitTrackBatchMode();
                    if (removed > 0)
                    {
                        ShowToast(removed == 1 ? "已从混合歌单移除" : $"已从混合歌单移除 {removed} 首歌曲");
                        await RefreshMixIfOpenAsync(mix.Id);
                    }
                });
            }

            if (key == CloudViewKey)
            {
                var cloudTargets = targets.Where(t => t.CloudOwnerId > 0).ToList();
                if (cloudTargets.Count > 0)
                {
                    menu.Items.Add(new Separator());
                    MenuAction(menu, cloudTargets.Count > 1 ? $"从网易云盘删除（{cloudTargets.Count} 首）…" : "从网易云盘删除…",
                        () => DeleteCloudFilesAsync(cloudTargets));
                }
            }

            menu.IsOpen = true;
        });
    }

    private List<TrackItem> GetSelectedTracks()
    {
        var list = new List<TrackItem>();
        foreach (var t in _currentTracks)
            if (t.IsSelected) list.Add(t);
        return list;
    }

    private void EnterTrackBatchMode(TrackItem? initialSelect = null)
    {
        if (!IsTrackBatchMode)
        {
            foreach (var t in _allTracksInView) t.IsSelected = false;
            IsTrackBatchMode = true;
            _lastBatchAnchorIndex = -1;
        }
        if (initialSelect != null)
        {
            initialSelect.IsSelected = true;
            _lastBatchAnchorIndex = _currentTracks.IndexOf(initialSelect);
        }
        TrackBatchBar.Visibility = Visibility.Visible;
        BatchSelectBtn.Content = "退出批量";
        UpdateTrackBatchBar();
    }

    private void ExitTrackBatchMode()
    {
        if (!IsTrackBatchMode && TrackBatchBar.Visibility == Visibility.Collapsed) return;
        foreach (var t in _allTracksInView) t.IsSelected = false;
        IsTrackBatchMode = false;
        _lastBatchAnchorIndex = -1;
        TrackBatchBar.Visibility = Visibility.Collapsed;
        BatchSelectBtn.Content = "批量选择";
    }

    private void UpdateTrackBatchBar()
    {
        if (!IsTrackBatchMode) return;
        int selected = 0;
        foreach (var t in _currentTracks)
            if (t.IsSelected) selected++;
        int total = _currentTracks.Count;
        TrackBatchCountText.Text = $"已选 {selected} 首";
        TrackBatchSelectAllBtn.Content = (total > 0 && selected == total) ? "取消全选" : "全选";
        bool any = selected > 0;
        TrackBatchPlayNextBtn.IsEnabled = any;
        TrackBatchAddMixBtn.IsEnabled = any;
        TrackBatchRemoveMixBtn.Visibility = VisibleIf(IsMixedView && _openMix != null);
        TrackBatchRemoveMixBtn.IsEnabled = any;
        TrackBatchDeleteCloudBtn.Visibility = VisibleIf(_activeViewKey == CloudViewKey);
        TrackBatchDeleteCloudBtn.IsEnabled = any;
    }

    private void BatchSelectBtn_Click(object sender, RoutedEventArgs e)
    {
        if (IsTrackBatchMode) ExitTrackBatchMode();
        else EnterTrackBatchMode();
    }

    private void TrackBatchExit_Click(object sender, RoutedEventArgs e) => ExitTrackBatchMode();

    private void TrackBatchCheck_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: TrackItem track })
            _lastBatchAnchorIndex = _currentTracks.IndexOf(track);
        UpdateTrackBatchBar();
    }

    private void TrackRow_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!IsTrackBatchMode || sender is not ListBoxItem { DataContext: TrackItem track }) return;
        // Let the CheckBox itself handle direct clicks on the circle.
        if (e.OriginalSource is DependencyObject d && FindAncestor<CheckBox>(d) != null) return;
        // Let the ⋯ button still open the menu.
        if (e.OriginalSource is DependencyObject d2 && FindAncestor<Button>(d2) != null) return;

        int index = _currentTracks.IndexOf(track);
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0 && _lastBatchAnchorIndex >= 0 && index >= 0)
        {
            bool targetState = !track.IsSelected;
            int from = Math.Min(_lastBatchAnchorIndex, index);
            int to = Math.Max(_lastBatchAnchorIndex, index);
            for (int i = from; i <= to && i < _currentTracks.Count; i++)
                _currentTracks[i].IsSelected = targetState;
        }
        else
        {
            track.IsSelected = !track.IsSelected;
            _lastBatchAnchorIndex = index;
        }
        UpdateTrackBatchBar();
        e.Handled = true;
    }

    private void TrackBatchSelectAll_Click(object sender, RoutedEventArgs e)
    {
        if (!IsTrackBatchMode || _currentTracks.Count == 0) return;
        bool allSelected = _currentTracks.All(t => t.IsSelected);
        foreach (var t in _currentTracks) t.IsSelected = !allSelected;
        UpdateTrackBatchBar();
    }

    private async void TrackBatchPlayNext_Click(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedTracks();
        if (selected.Count == 0) return;
        await EnqueueTracksNextAsync(selected);
    }

    private async void TrackBatchAddMix_Click(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedTracks();
        if (selected.Count == 0) return;
        await OpenMixDestinationMenuAsync(TrackBatchAddMixBtn, PlacementMode.Bottom, selected);
    }

    private async void TrackBatchRemoveMix_Click(object sender, RoutedEventArgs e)
    {
        if (!IsMixedView || _openMix is not { } mix) return;
        var selected = GetSelectedTracks();
        if (selected.Count == 0) return;
        await RunLibraryActionAsync(async () =>
        {
            int removed = await Task.Run(() => _mixedStore.RemoveTracks(mix.Id, selected));
            ExitTrackBatchMode();
            if (removed > 0)
            {
                ShowToast($"已从混合歌单移除 {removed} 首歌曲");
                await RefreshMixIfOpenAsync(mix.Id);
            }
        });
    }

    private async void TrackBatchDeleteCloud_Click(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedTracks().Where(t => t.CloudOwnerId > 0).ToList();
        if (selected.Count == 0) return;
        await DeleteCloudFilesAsync(selected);
    }

    private async void AddViewToMixBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_allTracksInView.Count == 0) return;
        var snapshot = _allTracksInView.ToList();
        string label = string.IsNullOrWhiteSpace(ViewTitleText.Text) ? "当前列表" : $"《{ViewTitleText.Text.Trim()}》";
        await OpenMixDestinationMenuAsync(AddViewToMixBtn, PlacementMode.Bottom, snapshot, label);
    }

    private async Task OpenMixDestinationMenuAsync(
        FrameworkElement anchor,
        PlacementMode placement,
        IReadOnlyList<TrackItem> tracks,
        string? sourceLabel = null)
    {
        await RunLibraryActionAsync(async () =>
        {
            var lists = await Task.Run(_mixedStore.ListSummaries);
            if (!anchor.IsVisible) return;
            var menu = LibraryMenu(anchor, placement);
            menu.Items.Add(new MenuItem
            {
                Header = sourceLabel is not null ? $"将{sourceLabel}（{tracks.Count} 首）加入混合歌单" : $"将 {tracks.Count} 首加入混合歌单",
                IsEnabled = false
            });
            foreach (var list in lists)
            {
                var dest = list;
                MenuAction(menu, dest.Name, () => AddTracksToMixAsync(dest.Id, dest.Name, tracks, sourceLabel));
            }
            MenuAction(menu, "新建歌单并加入…", () => NewMixAsync(tracks, sourceLabel));
            menu.IsOpen = true;
        });
    }

    #endregion

    #region Playlist Multi-Select & Import to Mixed Playlist

    private IEnumerable<PlaylistItem> AllSidebarPlaylists()
    {
        if (UserPlaylistsList.ItemsSource is IEnumerable<PlaylistItem> created)
            foreach (var p in created) yield return p;
        if (FavPlaylistsList.ItemsSource is IEnumerable<PlaylistItem> fav)
            foreach (var p in fav) yield return p;
    }

    private List<PlaylistItem> GetSelectedSidebarPlaylists() => AllSidebarPlaylists().Where(p => p.IsSelected).ToList();

    private void EnterPlaylistBatchMode(PlaylistItem? initialSelect = null)
    {
        if (!IsPlaylistBatchMode)
        {
            foreach (var p in AllSidebarPlaylists()) p.IsSelected = false;
            IsPlaylistBatchMode = true;
            UserPlaylistsList.SelectedItem = FavPlaylistsList.SelectedItem = null;
        }
        if (initialSelect != null) initialSelect.IsSelected = true;
        SidebarBatchBar.Visibility = Visibility.Visible;
        SidebarBatchToggleBtn.Content = "完成";
        UpdateSidebarBatchBar();
    }

    private void ExitPlaylistBatchMode()
    {
        if (!IsPlaylistBatchMode && SidebarBatchBar.Visibility == Visibility.Collapsed) return;
        foreach (var p in AllSidebarPlaylists()) p.IsSelected = false;
        IsPlaylistBatchMode = false;
        SidebarBatchBar.Visibility = Visibility.Collapsed;
        SidebarBatchToggleBtn.Content = "多选";
    }

    private void UpdateSidebarBatchBar()
    {
        if (!IsPlaylistBatchMode) return;
        int count = GetSelectedSidebarPlaylists().Count;
        SidebarBatchCountText.Text = $"已选 {count} 个歌单";
        SidebarBatchAddMixBtn.IsEnabled = count > 0;
    }

    private void SidebarBatchToggle_Click(object sender, RoutedEventArgs e)
    {
        if (IsPlaylistBatchMode) ExitPlaylistBatchMode();
        else EnterPlaylistBatchMode();
    }

    private void SidebarBatchExit_Click(object sender, RoutedEventArgs e) => ExitPlaylistBatchMode();

    private void PlaylistBatchCheck_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        UpdateSidebarBatchBar();
    }

    private void SidebarPlaylist_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!IsPlaylistBatchMode || sender is not ListBoxItem { DataContext: PlaylistItem pl }) return;
        if (e.OriginalSource is DependencyObject d && FindAncestor<CheckBox>(d) != null) return;
        pl.IsSelected = !pl.IsSelected;
        UpdateSidebarBatchBar();
        e.Handled = true;
    }

    private async void SidebarBatchAddMix_Click(object sender, RoutedEventArgs e)
    {
        var playlists = GetSelectedSidebarPlaylists();
        if (playlists.Count == 0) return;
        await OpenPlaylistsImportMenuAsync(SidebarBatchAddMixBtn, PlacementMode.Bottom, playlists);
    }

    private async void SidebarPlaylist_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBoxItem { DataContext: PlaylistItem pl } row) return;
        e.Handled = true;
        IReadOnlyList<PlaylistItem> targets;
        if (IsPlaylistBatchMode)
        {
            if (!pl.IsSelected)
            {
                pl.IsSelected = true;
                UpdateSidebarBatchBar();
            }
            targets = GetSelectedSidebarPlaylists();
        }
        else
        {
            targets = [pl];
        }
        await OpenPlaylistsImportMenuAsync(row, PlacementMode.MousePoint, targets, isSidebar: true, clickedPlaylist: pl);
    }

    private async void DiscoverCard_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: PlaylistItem pl } card) return;
        e.Handled = true;
        await OpenPlaylistsImportMenuAsync(card, PlacementMode.MousePoint, [pl], isSidebar: false, clickedPlaylist: pl);
    }

    private async Task OpenPlaylistsImportMenuAsync(
        FrameworkElement anchor,
        PlacementMode placement,
        IReadOnlyList<PlaylistItem> playlists,
        bool isSidebar = false,
        PlaylistItem? clickedPlaylist = null)
    {
        if (playlists.Count == 0) return;
        await RunLibraryActionAsync(async () =>
        {
            var lists = await Task.Run(_mixedStore.ListSummaries);
            if (!anchor.IsVisible) return;
            bool isBatch = playlists.Count > 1;
            var menu = LibraryMenu(anchor, placement);

            if (clickedPlaylist != null && !isBatch)
                MenuAction(menu, "打开歌单", () => OpenPlaylistAsync(clickedPlaylist));

            if (isSidebar)
            {
                if (!IsPlaylistBatchMode)
                    MenuAction(menu, "多选歌单", () => { EnterPlaylistBatchMode(clickedPlaylist); return Task.CompletedTask; });
                else
                    MenuAction(menu, "退出多选", () => { ExitPlaylistBatchMode(); return Task.CompletedTask; });
            }

            if (menu.HasItems) menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem
            {
                Header = isBatch ? $"将所选 {playlists.Count} 个歌单加入混合歌单" : "将整张歌单加入混合歌单",
                IsEnabled = false
            });
            foreach (var list in lists)
            {
                var dest = list;
                MenuAction(menu, dest.Name, () => ImportPlaylistsToMixAsync(playlists, dest.Id, dest.Name));
            }
            MenuAction(menu, "新建歌单并加入…", () => ImportPlaylistsToMixAsync(playlists, null, null));
            menu.IsOpen = true;
        });
    }

    private async Task<List<TrackItem>> FetchPlaylistTracksForImportAsync(PlaylistItem pl)
    {
        var cacheKey = PlaylistCacheKey(pl);
        var cached = await GetCachedTracksAsync(cacheKey);
        if (cached is { Count: > 0 }) return cached;
        var tracks = pl.Source == MusicSource.QQ
            ? await _qq.GetPlaylistSongsAsync(pl.ExternalId, pl.ExternalKind)
            : await _api.GetPlaylistTracksAsync(pl.Id);
        if (tracks.Count > 0)
        {
            CachePlaylistInMemory(cacheKey, tracks);
            _ = Task.Run(() => LocalCacheService.SavePlaylistTracks(cacheKey, tracks));
        }
        return tracks;
    }

    private async Task ImportPlaylistsToMixAsync(IReadOnlyList<PlaylistItem> playlists, Guid? targetMixId, string? targetMixName)
    {
        if (playlists.Count == 0) return;
        int loadGen = BeginLoading(playlists.Count == 1 ? $"正在读取《{playlists[0].Name}》…" : $"正在读取 {playlists.Count} 个歌单…");
        try
        {
            var combined = new List<TrackItem>();
            var seen = new HashSet<TrackKey>();
            int failed = 0;

            foreach (var pl in playlists)
            {
                try
                {
                    var tracks = await FetchPlaylistTracksForImportAsync(pl);
                    foreach (var t in tracks)
                        if (seen.Add(TrackKey.From(t))) combined.Add(t);
                }
                catch { failed++; }
            }

            if (combined.Count == 0)
            {
                ShowToast(failed > 0 ? "读取歌单失败，未能获取到歌曲" : "所选歌单里没有歌曲");
                return;
            }

            string desc = playlists.Count == 1 ? $"《{playlists[0].Name}》" : $" {playlists.Count} 个歌单";
            if (targetMixId is Guid mixId && targetMixName is not null)
                await AddTracksToMixAsync(mixId, targetMixName, combined, desc);
            else
                await NewMixAsync(combined, desc);

            if (IsPlaylistBatchMode) ExitPlaylistBatchMode();
        }
        finally
        {
            EndLoading(loadGen);
        }
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current != null)
        {
            if (current is T match) return match;
            current = System.Windows.Media.VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    #endregion

    private async Task DeleteCloudFilesAsync(IReadOnlyList<TrackItem> tracks)
    {
        if (_activeViewKey != CloudViewKey || tracks.Count == 0) return;
        long owner = _api.CurrentUser.UserId;
        var owned = tracks.Where(t => t.CloudOwnerId == owner && owner > 0).ToList();
        if (owned.Count == 0) return;
        if (_cloudUpload != null) { ShowToast("请在上传结束或取消后删除云盘文件"); return; }

        string prompt = owned.Count == 1
            ? $"从“{_api.CurrentUser.Nickname}”的网易云盘永久删除《{owned[0].Name}》？此操作会同步到网易云音乐。"
            : $"从“{_api.CurrentUser.Nickname}”的网易云盘永久删除所选 {owned.Count} 首歌曲？此操作会同步到网易云音乐。";
        if (new LibraryDialog(this, "删除云盘歌曲", prompt, "从云盘删除").ShowDialog() != true) return;

        var ct = StartLibraryRequest();
        int deleted = 0;
        try
        {
            foreach (var track in owned)
            {
                if (ct.IsCancellationRequested || _api.CurrentUser.UserId != owner) break;
                await _api.DeleteCloudTrackAsync(track, ct);
                deleted++;
                if (_player.HasPreloadedTrack(track)) _player.InvalidatePreload();
            }
            _prefetchedUrl = null;
            if (IsTrackBatchMode) ExitTrackBatchMode();
            if (!ct.IsCancellationRequested && _activeViewKey == CloudViewKey)
            {
                ShowToast(deleted == 1 ? "已从网易云盘删除" : $"已从网易云盘删除 {deleted} 首歌曲");
                await OpenCloudAsync(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                ShowToast(deleted > 0 ? $"已删除 {deleted} 首，其余未确认：{ex.Message}" : $"云盘删除未确认，请刷新查看：{ex.Message}");
        }
    }
}
