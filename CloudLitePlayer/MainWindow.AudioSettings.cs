using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.IO;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private CancellationTokenSource? _qualityChangeCts;
    private CancellationTokenSource? _startingTrackCts;
    private int _qualityRevision;
    private readonly Slider[] _eqSliders = new Slider[AudioEqualizerDsp.BandCount];
    private readonly TextBlock[] _eqValueLabels = new TextBlock[AudioEqualizerDsp.BandCount];
    private readonly Dictionary<string, Button> _eqPresetButtons = new(StringComparer.OrdinalIgnoreCase);
    private bool _suppressEqEvents;
    private bool _eqUiBuilt;
    private string _soundStudioTab = "Spatial";
    private bool _audioHiFiInitialized;
    private string _activeDeviceProfileKey = string.Empty;
    private DispatcherTimer? _deviceSwitchDebounceTimer;
    private bool _isSwitchingDeviceProfile;

    private static bool IsInvalidDeviceProfileKey(string? key) =>
        string.IsNullOrWhiteSpace(key) ||
        string.Equals(key.Trim(), "Default", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(key.Trim(), "系统默认输出设备", StringComparison.Ordinal);

    private void InitializeAudioHiFiSettings()
    {
        if (_settings.EqBands == null || _settings.EqBands.Length != AudioEqualizerDsp.BandCount)
            _settings.EqBands = DeviceAudioProfile.NormalizeEqBands(_settings.EqBands);
        _settings.DeviceAudioProfiles ??= new(StringComparer.OrdinalIgnoreCase);

        // 清理历史残留的无效占位键（如早期初始化前写入的 "Default"），不丢弃用户顶层已保存的开启状态
        DeviceAudioProfile? migratedDefaultProfile = null;
        if (_settings.DeviceAudioProfiles.Remove("Default", out var oldDefault))
            migratedDefaultProfile = oldDefault;
        _settings.DeviceAudioProfiles.Remove("系统默认输出设备");

        _activeDeviceProfileKey = ResolveEffectiveDeviceProfileKey();
        if (_settings.AutoDeviceAudioProfile && !IsInvalidDeviceProfileKey(_activeDeviceProfileKey))
        {
            if (_settings.DeviceAudioProfiles.TryGetValue(_activeDeviceProfileKey, out var saved))
            {
                CopyProfileIntoSettings(saved);
            }
            else if (migratedDefaultProfile != null)
            {
                // 若磁盘顶层已有用户保存的音效设置，优先保留顶层值（绝不把已开启的独占/丽音/EQ/响度覆盖回关闭）
                _settings.DeviceAudioProfiles[_activeDeviceProfileKey] = CaptureCurrentDeviceAudioProfile();
            }
            else
            {
                _settings.DeviceAudioProfiles[_activeDeviceProfileKey] = CaptureCurrentDeviceAudioProfile();
            }
        }

        NormalizeCurrentAudioFxSettings();

        _player.SetExclusiveModePreference(_settings.AudioExclusiveMode);
        _player.ConfigureEqualizer(_settings.EqEnabled, _settings.EqBands);
        _player.ConfigureSpatialAndLoudness(
            AudioSpatialDsp.ParseMode(_settings.SpatialAudioMode),
            _settings.SpatialOrbitSpeed,
            _settings.SpatialDepth,
            _settings.LoudnessNormEnabled,
            _settings.SpatialClarity);

        if (!_audioHiFiInitialized)
        {
            _audioHiFiInitialized = true;
            _player.AudioEngineStatusChanged += OnAudioEngineStatusChanged;
            _player.DefaultOutputDeviceChanged += OnSystemDefaultOutputDeviceChanged;
            _player.ExclusiveFallbackNotice += msg =>
            {
                _settings.AudioExclusiveMode = false;
                SaveCurrentDeviceAudioProfile();
                AppSettingsService.Save(_settings);
                RefreshAudioHiFiIndicators();
                ShowToast($"独占模式已回退共享：{msg}");
            };
            if (QualityPopup != null)
                QualityPopup.Closed += (_, _) => SyncImmersiveAutoHideTimer();
        }

        BuildEqualizerUi();
        SyncEqualizerUiFromSettings();
        SyncSoundStudioUiFromSettings();
        RefreshAudioHiFiIndicators();
    }

    private void ShutdownAudioDeviceWatcher()
    {
        if (_deviceSwitchDebounceTimer != null)
        {
            _deviceSwitchDebounceTimer.Stop();
            _deviceSwitchDebounceTimer = null;
        }
    }

    private void NormalizeCurrentAudioFxSettings()
    {
        if (_settings.EqBands == null || _settings.EqBands.Length != AudioEqualizerDsp.BandCount)
            _settings.EqBands = DeviceAudioProfile.NormalizeEqBands(_settings.EqBands);

        var spatialMode = AudioSpatialDsp.ParseMode(_settings.SpatialAudioMode);
        // 仅保留 3D 丽音（Wide3D）与直通（Off），兼容旧配置自动收口
        if (spatialMode != SpatialAudioMode.Off && spatialMode != SpatialAudioMode.Wide3D)
            spatialMode = SpatialAudioMode.Wide3D;
        _settings.SpatialAudioMode = spatialMode.ToString();
        _settings.SpatialDepth = Math.Clamp(double.IsFinite(_settings.SpatialDepth) ? _settings.SpatialDepth : 0.70, 0.15, 1.0);
        _settings.SpatialClarity = Math.Clamp(double.IsFinite(_settings.SpatialClarity) ? _settings.SpatialClarity : 0.65, 0.0, 1.0);
        if (string.IsNullOrWhiteSpace(_settings.EqPreset))
            _settings.EqPreset = "Flat";
    }

    private string ResolveEffectiveDeviceProfileKey()
    {
        var statusName = _player.GetAudioEngineStatus().DeviceName;
        if (!IsInvalidDeviceProfileKey(statusName))
            return statusName.Trim();

        var effective = _player.GetEffectiveOutputDeviceName();
        if (!IsInvalidDeviceProfileKey(effective))
            return effective.Trim();

        return !IsInvalidDeviceProfileKey(_settings.PreferredAudioDeviceName)
            ? _settings.PreferredAudioDeviceName.Trim()
            : string.Empty;
    }

    private DeviceAudioProfile CaptureCurrentDeviceAudioProfile() => new()
    {
        AudioExclusiveMode = _settings.AudioExclusiveMode,
        SpatialAudioMode = string.IsNullOrWhiteSpace(_settings.SpatialAudioMode) ? "Off" : _settings.SpatialAudioMode,
        SpatialDepth = Math.Clamp(double.IsFinite(_settings.SpatialDepth) ? _settings.SpatialDepth : 0.70, 0.15, 1.0),
        SpatialClarity = Math.Clamp(double.IsFinite(_settings.SpatialClarity) ? _settings.SpatialClarity : 0.65, 0.0, 1.0),
        LoudnessNormEnabled = _settings.LoudnessNormEnabled,
        EqEnabled = _settings.EqEnabled,
        EqPreset = string.IsNullOrWhiteSpace(_settings.EqPreset) ? "Flat" : _settings.EqPreset,
        EqBands = DeviceAudioProfile.NormalizeEqBands(_settings.EqBands)
    };

    private void CopyProfileIntoSettings(DeviceAudioProfile profile)
    {
        var snap = profile.Snapshot();
        var spatialMode = AudioSpatialDsp.ParseMode(snap.SpatialAudioMode);
        if (spatialMode != SpatialAudioMode.Off && spatialMode != SpatialAudioMode.Wide3D)
            spatialMode = SpatialAudioMode.Wide3D;

        _settings.AudioExclusiveMode = snap.AudioExclusiveMode;
        _settings.SpatialAudioMode = spatialMode.ToString();
        _settings.SpatialDepth = snap.SpatialDepth;
        _settings.SpatialClarity = snap.SpatialClarity;
        _settings.LoudnessNormEnabled = snap.LoudnessNormEnabled;
        _settings.EqEnabled = snap.EqEnabled;
        _settings.EqPreset = snap.EqPreset;
        _settings.EqBands = DeviceAudioProfile.NormalizeEqBands(snap.EqBands);
    }

    private void SaveCurrentDeviceAudioProfile(string? explicitKey = null)
    {
        if (!_settings.AutoDeviceAudioProfile || _isSwitchingDeviceProfile) return;
        string key = string.IsNullOrWhiteSpace(explicitKey) ? _activeDeviceProfileKey : explicitKey.Trim();
        if (string.IsNullOrWhiteSpace(key))
            key = ResolveEffectiveDeviceProfileKey();
        if (IsInvalidDeviceProfileKey(key))
            return;

        _settings.DeviceAudioProfiles ??= new(StringComparer.OrdinalIgnoreCase);
        _settings.DeviceAudioProfiles[key] = CaptureCurrentDeviceAudioProfile();
        _activeDeviceProfileKey = key;
    }

    private bool ApplyDeviceAudioProfileForDevice(string deviceKey, bool allowExclusiveSwitch, out bool loadedExisting)
    {
        loadedExisting = false;
        if (!_settings.AutoDeviceAudioProfile || IsInvalidDeviceProfileKey(deviceKey))
        {
            return false;
        }

        _settings.DeviceAudioProfiles ??= new(StringComparer.OrdinalIgnoreCase);
        _isSwitchingDeviceProfile = true;
        try
        {
            if (_settings.DeviceAudioProfiles.TryGetValue(deviceKey, out var profile))
            {
                loadedExisting = true;
                CopyProfileIntoSettings(profile);
                NormalizeCurrentAudioFxSettings();

                var spatialMode = AudioSpatialDsp.ParseMode(_settings.SpatialAudioMode);
                _player.ConfigureEqualizer(_settings.EqEnabled, _settings.EqBands);
                _player.ConfigureSpatialAndLoudness(
                    spatialMode,
                    _settings.SpatialOrbitSpeed,
                    _settings.SpatialDepth,
                    _settings.LoudnessNormEnabled,
                    _settings.SpatialClarity);

                if (allowExclusiveSwitch)
                {
                    bool currentlyExclusive = _player.GetAudioEngineStatus().IsExclusiveRequested;
                    if (_settings.AudioExclusiveMode != currentlyExclusive)
                    {
                        bool ok = _player.SetExclusiveMode(_settings.AudioExclusiveMode, out string? exErr);
                        if (!ok && _settings.AudioExclusiveMode)
                        {
                            _settings.AudioExclusiveMode = false;
                            _settings.DeviceAudioProfiles[deviceKey].AudioExclusiveMode = false;
                            if (!string.IsNullOrWhiteSpace(exErr))
                                DiagnosticLogger.Warn("AudioProfile", $"Exclusive restore failed on '{deviceKey}': {exErr}");
                        }
                    }
                }

                SyncEqualizerUiFromSettings();
                SyncSoundStudioUiFromSettings();
                return true;
            }
            else
            {
                _settings.DeviceAudioProfiles[deviceKey] = CaptureCurrentDeviceAudioProfile();
                return false;
            }
        }
        finally
        {
            _isSwitchingDeviceProfile = false;
        }
    }

    private void OnAudioEngineStatusChanged()
    {
        if (!_isSwitchingDeviceProfile)
        {
            string actualKey = ResolveEffectiveDeviceProfileKey();
            if (!string.IsNullOrEmpty(actualKey) &&
                !string.Equals(actualKey, _activeDeviceProfileKey, StringComparison.OrdinalIgnoreCase))
            {
                string oldKey = _activeDeviceProfileKey;
                if (!string.IsNullOrEmpty(oldKey))
                    SaveCurrentDeviceAudioProfile(oldKey);
                _activeDeviceProfileKey = actualKey;
                if (_settings.AutoDeviceAudioProfile)
                {
                    if (ApplyDeviceAudioProfileForDevice(actualKey, allowExclusiveSwitch: false, out bool loaded) && loaded)
                        ShowToast($"已加载「{actualKey}」专属音效");
                    AppSettingsService.SaveAsync(_settings);
                }
            }
        }
        RefreshAudioHiFiIndicators();
    }

    private void OnSystemDefaultOutputDeviceChanged()
    {
        if (_isReallyExiting) return;
        if (_deviceSwitchDebounceTimer == null)
        {
            _deviceSwitchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _deviceSwitchDebounceTimer.Tick += (_, _) =>
            {
                _deviceSwitchDebounceTimer?.Stop();
                HandleSystemDefaultDeviceChangedDebounced();
            };
        }
        _deviceSwitchDebounceTimer.Stop();
        _deviceSwitchDebounceTimer.Start();
    }

    private void HandleSystemDefaultDeviceChangedDebounced()
    {
        if (_isReallyExiting) return;
        // 若用户显式固定了某个物理设备，则系统默认设备变更不干扰当前播放
        if (!string.IsNullOrWhiteSpace(_settings.PreferredAudioDeviceName))
            return;

        string oldKey = !string.IsNullOrWhiteSpace(_activeDeviceProfileKey)
            ? _activeDeviceProfileKey
            : ResolveEffectiveDeviceProfileKey();
        if (!string.IsNullOrWhiteSpace(oldKey))
            SaveCurrentDeviceAudioProfile(oldKey);

        _player.SwitchOutputDevice(-1, string.Empty);

        string newKey = ResolveEffectiveDeviceProfileKey();
        if (!string.IsNullOrWhiteSpace(newKey) &&
            !string.Equals(newKey, oldKey, StringComparison.OrdinalIgnoreCase))
        {
            _activeDeviceProfileKey = newKey;
            bool loaded = false;
            if (_settings.AutoDeviceAudioProfile)
                ApplyDeviceAudioProfileForDevice(newKey, allowExclusiveSwitch: true, out loaded);
            AppSettingsService.SaveAsync(_settings);
            RefreshAudioDeviceButtonText();
            RefreshAudioHiFiIndicators();
            ShowToast(loaded
                ? $"已加载「{newKey}」专属音效"
                : $"默认输出设备已切换：{newKey}");
        }
        else
        {
            RefreshAudioDeviceButtonText();
            RefreshAudioHiFiIndicators();
        }
    }

    private void BuildEqualizerUi()
    {
        if (_eqUiBuilt || EqBandsGrid == null || EqPresetsPanel == null) return;
        _eqUiBuilt = true;

        EqPresetsPanel.Children.Clear();
        _eqPresetButtons.Clear();
        foreach (var preset in AudioEqualizerDsp.Presets)
        {
            var btn = new Button
            {
                Content = preset.Name,
                Tag = preset.Key,
                Padding = new Thickness(11, 5, 11, 5),
                Margin = new Thickness(0, 0, 6, 6),
                FontSize = 11.5,
                FontWeight = FontWeights.Medium
            };
            if (Application.Current.Resources["IconButtonStyle"] is Style iconStyle) btn.Style = iconStyle;
            btn.Click += EqPresetBtn_Click;
            _eqPresetButtons[preset.Key] = btn;
            EqPresetsPanel.Children.Add(btn);
        }

        EqBandsGrid.Children.Clear();
        for (int i = 0; i < AudioEqualizerDsp.BandCount; i++)
        {
            int bandIndex = i;
            var col = new Grid();
            col.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            col.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            col.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var valLabel = new TextBlock
            {
                Text = "0.0",
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 6)
            };
            valLabel.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextSecondary");
            Grid.SetRow(valLabel, 0);

            var slider = new Slider
            {
                Orientation = Orientation.Vertical,
                Minimum = -12.0,
                Maximum = 12.0,
                TickFrequency = 0.5,
                IsSnapToTickEnabled = true,
                IsMoveToPointEnabled = true,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Stretch,
                Cursor = Cursors.Hand,
                Value = _settings.EqBands[i]
            };
            slider.ValueChanged += (_, e) => OnEqSliderChanged(bandIndex, e.NewValue);
            Grid.SetRow(slider, 1);

            var freqLabel = new TextBlock
            {
                Text = AudioEqualizerDsp.BandLabels[i],
                FontSize = 10.5,
                FontWeight = FontWeights.Medium,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 8, 0, 0)
            };
            freqLabel.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextPrimary");
            Grid.SetRow(freqLabel, 2);

            col.Children.Add(valLabel);
            col.Children.Add(slider);
            col.Children.Add(freqLabel);
            EqBandsGrid.Children.Add(col);

            _eqSliders[i] = slider;
            _eqValueLabels[i] = valLabel;
        }

        SyncEqualizerUiFromSettings();
    }

    private void SyncEqualizerUiFromSettings()
    {
        if (!_eqUiBuilt) return;
        _suppressEqEvents = true;
        try
        {
            if (ChkEqEnabledModal != null)
                ChkEqEnabledModal.IsChecked = _settings.EqEnabled;

            for (int i = 0; i < AudioEqualizerDsp.BandCount; i++)
            {
                double val = i < _settings.EqBands.Length ? Math.Clamp(_settings.EqBands[i], -12.0, 12.0) : 0.0;
                _eqSliders[i].Value = val;
                _eqSliders[i].Opacity = _settings.EqEnabled ? 1.0 : 0.48;
                _eqValueLabels[i].Text = val > 0.05 ? $"+{val:0.#}" : $"{val:0.#}";
            }

            foreach (var (key, btn) in _eqPresetButtons)
            {
                bool active = _settings.EqEnabled && string.Equals(_settings.EqPreset, key, StringComparison.OrdinalIgnoreCase);
                if (active)
                {
                    btn.SetResourceReference(BackgroundProperty, "ThemeAccentBrush");
                    btn.Foreground = Brushes.White;
                }
                else
                {
                    btn.SetResourceReference(BackgroundProperty, "ThemeSurfaceBrush");
                    btn.SetResourceReference(ForegroundProperty, "ThemeTextPrimary");
                }
            }
        }
        finally
        {
            _suppressEqEvents = false;
        }
    }

    private void SyncSoundStudioUiFromSettings()
    {
        _suppressEqEvents = true;
        try
        {
            bool isSpatialTab = !string.Equals(_soundStudioTab, "Eq", StringComparison.OrdinalIgnoreCase);
            if (SoundSpatialPanel != null) SoundSpatialPanel.Visibility = isSpatialTab ? Visibility.Visible : Visibility.Collapsed;
            if (SoundEqPanel != null) SoundEqPanel.Visibility = isSpatialTab ? Visibility.Collapsed : Visibility.Visible;

            ApplySoundStudioTabPill(SoundTabSpatialBtn, isSpatialTab);
            ApplySoundStudioTabPill(SoundTabEqBtn, !isSpatialTab);

            bool liYinOn = AudioSpatialDsp.ParseMode(_settings.SpatialAudioMode) == SpatialAudioMode.Wide3D;
            if (ChkLiYinEnabledModal != null)
                ChkLiYinEnabledModal.IsChecked = liYinOn;

            int depthPct = (int)Math.Round(Math.Clamp(_settings.SpatialDepth, 0.15, 1.0) * 100.0);
            int clarityPct = (int)Math.Round(Math.Clamp(_settings.SpatialClarity, 0.0, 1.0) * 100.0);

            ApplySpatialModeCardStyle(LiYinPresetBalancedBtn, liYinOn && depthPct == 70 && clarityPct == 65);
            ApplySpatialModeCardStyle(LiYinPresetCrystalBtn, liYinOn && depthPct == 62 && clarityPct == 88);
            ApplySpatialModeCardStyle(LiYinPresetHallBtn, liYinOn && depthPct == 92 && clarityPct == 72);

            if (SpatialDepthSlider != null)
            {
                SpatialDepthSlider.Value = depthPct;
                SpatialDepthSlider.IsEnabled = liYinOn;
            }
            if (SpatialDepthValueText != null)
                SpatialDepthValueText.Text = liYinOn ? $"{depthPct}%" : "直通";

            if (SpatialClaritySlider != null)
            {
                SpatialClaritySlider.Value = clarityPct;
                SpatialClaritySlider.IsEnabled = liYinOn;
            }
            if (SpatialClarityValueText != null)
                SpatialClarityValueText.Text = liYinOn ? $"{clarityPct}%" : "直通";

            if (SpatialParamsCard != null)
                SpatialParamsCard.Opacity = liYinOn ? 1.0 : 0.48;

            if (ChkLoudnessNormModal != null)
                ChkLoudnessNormModal.IsChecked = _settings.LoudnessNormEnabled;
        }
        finally
        {
            _suppressEqEvents = false;
        }
    }

    private static void ApplySoundStudioTabPill(Button? btn, bool active)
    {
        if (btn == null) return;
        if (active)
        {
            btn.SetResourceReference(BackgroundProperty, "ThemeAccentBrush");
            btn.Foreground = Brushes.White;
        }
        else
        {
            btn.Background = Brushes.Transparent;
            btn.SetResourceReference(ForegroundProperty, "ThemeTextPrimary");
        }
    }

    private static void ApplySpatialModeCardStyle(Button? btn, bool active)
    {
        if (btn == null) return;
        if (active)
        {
            btn.SetResourceReference(BorderBrushProperty, "ThemeAccentBrush");
            btn.BorderThickness = new Thickness(1.8);
            btn.SetResourceReference(BackgroundProperty, "ThemeSurfaceBrush");
        }
        else
        {
            btn.SetResourceReference(BorderBrushProperty, "ThemeBorderBrush");
            btn.BorderThickness = new Thickness(1.2);
            btn.SetResourceReference(BackgroundProperty, "ThemeSettingsCardBrush");
        }
    }

    private void ApplySpatialSettingsToEngine()
    {
        var mode = AudioSpatialDsp.ParseMode(_settings.SpatialAudioMode);
        if (mode != SpatialAudioMode.Off) mode = SpatialAudioMode.Wide3D;
        _player.ConfigureSpatialAndLoudness(mode, _settings.SpatialOrbitSpeed, _settings.SpatialDepth, _settings.LoudnessNormEnabled, _settings.SpatialClarity);
        SaveCurrentDeviceAudioProfile();
        AppSettingsService.SaveAsync(_settings);
        SyncSoundStudioUiFromSettings();
        RefreshAudioHiFiIndicators();
    }

    private void RefreshAudioHiFiIndicators()
    {
        var status = _player.GetAudioEngineStatus();
        if (SettingsAudioPipelineText != null)
            SettingsAudioPipelineText.Text = status.FormatSummary();
        if (SettingsAudioPipelineDot != null)
            SettingsAudioPipelineDot.Fill = status.IsExclusiveActive
                ? new SolidColorBrush(Color.FromRgb(48, 209, 88))
                : (Application.Current.Resources["ThemeAccentBrush"] as Brush ?? Brushes.Crimson);
        if (ChkAudioExclusiveMode != null)
            ChkAudioExclusiveMode.IsChecked = _settings.AudioExclusiveMode;
        if (ChkAutoDeviceAudioProfile != null)
            ChkAutoDeviceAudioProfile.IsChecked = _settings.AutoDeviceAudioProfile;

        string profileKey = !string.IsNullOrWhiteSpace(_activeDeviceProfileKey)
            ? _activeDeviceProfileKey
            : ResolveEffectiveDeviceProfileKey();
        string profileHint = _settings.AutoDeviceAudioProfile
            ? (!string.IsNullOrWhiteSpace(profileKey)
                ? $"已为「{profileKey}」独立记忆音效"
                : "已开启按设备自动记忆音效")
            : "按设备自动记忆已关闭（所有设备共用音效）";
        if (EqModalDeviceProfileText != null)
            EqModalDeviceProfileText.Text = profileHint;
        if (SettingsDeviceProfileText != null)
            SettingsDeviceProfileText.Text = profileHint;

        var activeTags = new List<string>(3);
        if (status.SpatialMode != SpatialAudioMode.Off)
            activeTags.Add(AudioSpatialDsp.GetModeShortTag(status.SpatialMode));
        if (_settings.EqEnabled && status.EqActive)
        {
            string eqName = AudioEqualizerDsp.Presets.FirstOrDefault(p => string.Equals(p.Key, _settings.EqPreset, StringComparison.OrdinalIgnoreCase))?.Name ?? "自定义EQ";
            activeTags.Add(eqName);
        }
        if (status.LoudnessNormEnabled)
            activeTags.Add("响度");

        if (SettingsEqBtnText != null)
            SettingsEqBtnText.Text = (activeTags.Count > 0 ? string.Join(" · ", activeTags) : "直通") + " ›";
        if (EqModalSubText != null)
            EqModalSubText.Text = status.FormatSummary();
        if (ChkTaskbarCoverPreview != null)
            ChkTaskbarCoverPreview.IsChecked = _settings.TaskbarCoverPreview;

        bool anyFx = status.AnyDspActive;
        if (MiniAudioFxDot != null)
            MiniAudioFxDot.Visibility = anyFx ? Visibility.Visible : Visibility.Collapsed;
        if (MiniAudioFxIcon != null)
            MiniAudioFxIcon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, anyFx ? "ThemeAccentBrush" : "ThemeIconFill");
        if (MiniAudioFxBtn != null)
            MiniAudioFxBtn.ToolTip = anyFx
                ? $"音效中心（已开启：{string.Join(" · ", activeTags)}）\n音频管线：{status.FormatSummary()}"
                : $"音效中心（直通 · 点击开启 3D 丽音 / EQ / 响度平衡）\n音频管线：{status.FormatSummary()}";

        if (BigAudioFxBtn != null)
        {
            var shortTags = new List<string>(3);
            if (status.SpatialMode != SpatialAudioMode.Off)
                shortTags.Add(AudioSpatialDsp.GetModeShortTag(status.SpatialMode));
            if (status.EqActive)
                shortTags.Add("EQ");
            if (status.LoudnessNormEnabled)
                shortTags.Add("响度");

            BigAudioFxBtn.Content = shortTags.Count > 0 ? string.Join("·", shortTags) : "音效";
            BigAudioFxBtn.Background = anyFx
                ? new SolidColorBrush(Color.FromArgb(0x5A, 0xFA, 0x2D, 0x48))
                : new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));
            BigAudioFxBtn.Foreground = anyFx
                ? Brushes.White
                : new SolidColorBrush(Color.FromArgb(0xD8, 0xFF, 0xFF, 0xFF));
            BigAudioFxBtn.ToolTip = anyFx
                ? $"音效中心（已开启：{string.Join(" + ", shortTags)}）\n点击调整 3D 丽音 / 10 段 EQ / 智能响度"
                : "打开音效中心（3D 丽音 · 10 段 EQ · 智能响度）";
        }

        UpdateBigQualityBadgeLiveText();
    }

    private void ChkAudioExclusiveMode_Click(object sender, RoutedEventArgs e)
    {
        bool wantExclusive = ChkAudioExclusiveMode.IsChecked == true;
        bool ok = _player.SetExclusiveMode(wantExclusive, out string? error);
        if (!ok && wantExclusive)
        {
            _settings.AudioExclusiveMode = false;
            ChkAudioExclusiveMode.IsChecked = false;
            SaveCurrentDeviceAudioProfile();
            AppSettingsService.Save(_settings);
            RefreshAudioHiFiIndicators();
            ShowToast(string.IsNullOrWhiteSpace(error) ? "当前设备不支持 WASAPI 独占模式" : error);
            return;
        }

        _settings.AudioExclusiveMode = wantExclusive;
        SaveCurrentDeviceAudioProfile();
        AppSettingsService.Save(_settings);
        RefreshAudioHiFiIndicators();
        ShowToast(wantExclusive
            ? "已开启 WASAPI 独占模式，优先匹配原生采样率"
            : "已切回 WASAPI 共享模式（自动匹配系统采样率）");
    }

    private void ChkAutoDeviceAudioProfile_Click(object sender, RoutedEventArgs e)
    {
        bool enabled = ChkAutoDeviceAudioProfile.IsChecked == true;
        _settings.AutoDeviceAudioProfile = enabled;
        if (enabled)
        {
            string key = ResolveEffectiveDeviceProfileKey();
            if (!string.IsNullOrWhiteSpace(key))
            {
                _activeDeviceProfileKey = key;
                SaveCurrentDeviceAudioProfile(key);
            }
        }
        AppSettingsService.Save(_settings);
        RefreshAudioHiFiIndicators();
        ShowToast(enabled
            ? "已开启按音频设备自动记忆音效"
            : "已关闭按设备记忆（切换设备保持当前音效）");
    }

    private void ChkTaskbarCoverPreview_Click(object sender, RoutedEventArgs e)
    {
        bool enabled = ChkTaskbarCoverPreview.IsChecked == true;
        _settings.TaskbarCoverPreview = enabled;
        _taskbarPreview.SetCoverPreviewEnabled(enabled);
        AppSettingsService.Save(_settings);
        ShowToast(enabled
            ? "已开启任务栏悬停歌曲封面预览（Alt+Tab 保持正常宽屏尺寸）"
            : "已切回任务栏系统原生窗口实时画面");
    }

    private void OpenEqModal_Click(object sender, RoutedEventArgs e)
    {
        SetImmersiveIdleState(false);
        _idleHideTimer.Stop();
        BuildEqualizerUi();
        SyncEqualizerUiFromSettings();
        SyncSoundStudioUiFromSettings();
        RefreshAudioHiFiIndicators();
        EqOverlay.Visibility = Visibility.Visible;
        EqOverlay.Focus();
    }

    private void SoundStudioTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tab }) return;
        _soundStudioTab = tab;
        SyncSoundStudioUiFromSettings();
    }

    private void ChkLiYinEnabledModal_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEqEvents) return;
        bool enable = ChkLiYinEnabledModal.IsChecked == true;
        _settings.SpatialAudioMode = enable ? SpatialAudioMode.Wide3D.ToString() : SpatialAudioMode.Off.ToString();
        ApplySpatialSettingsToEngine();
        ShowToast(enable ? "已开启 3D 丽音（全息通透声场）" : "已关闭 3D 丽音");
    }

    private void LiYinPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        string name;
        switch (tag)
        {
            case "Crystal":
                _settings.SpatialDepth = 0.62;
                _settings.SpatialClarity = 0.88;
                name = "3D 丽音 · 清澈通透";
                break;
            case "Hall":
                _settings.SpatialDepth = 0.92;
                _settings.SpatialClarity = 0.72;
                name = "3D 丽音 · 沉浸大声场";
                break;
            default:
                _settings.SpatialDepth = 0.70;
                _settings.SpatialClarity = 0.65;
                name = "3D 丽音 · 标准丽音";
                break;
        }
        _settings.SpatialAudioMode = SpatialAudioMode.Wide3D.ToString();
        ApplySpatialSettingsToEngine();
        ShowToast($"已切换：{name}");
    }

    private void SpatialDepthSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressEqEvents || !_eqUiBuilt || _player == null || _settings == null) return;
        _settings.SpatialDepth = Math.Clamp(e.NewValue / 100.0, 0.15, 1.0);
        if (SpatialDepthValueText != null)
            SpatialDepthValueText.Text = $"{Math.Round(e.NewValue)}%";
        ApplySpatialSettingsToEngine();
    }

    private void SpatialClaritySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressEqEvents || !_eqUiBuilt || _player == null || _settings == null) return;
        _settings.SpatialClarity = Math.Clamp(e.NewValue / 100.0, 0.0, 1.0);
        if (SpatialClarityValueText != null)
            SpatialClarityValueText.Text = $"{Math.Round(e.NewValue)}%";
        ApplySpatialSettingsToEngine();
    }

    private void ChkLoudnessNormModal_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEqEvents) return;
        _settings.LoudnessNormEnabled = ChkLoudnessNormModal.IsChecked == true;
        ApplySpatialSettingsToEngine();
        ShowToast(_settings.LoudnessNormEnabled ? "已开启智能响度平衡" : "已关闭智能响度平衡");
    }

    private void ResetAllAudioFx_Click(object sender, RoutedEventArgs e)
    {
        _settings.SpatialAudioMode = SpatialAudioMode.Off.ToString();
        _settings.SpatialDepth = 0.70;
        _settings.SpatialClarity = 0.65;
        _settings.LoudnessNormEnabled = false;
        _settings.EqBands = new double[AudioEqualizerDsp.BandCount];
        _settings.EqPreset = "Flat";
        _settings.EqEnabled = false;

        _player.ConfigureEqualizer(false, _settings.EqBands);
        _player.ConfigureSpatialAndLoudness(SpatialAudioMode.Off, _settings.SpatialOrbitSpeed, _settings.SpatialDepth, false, _settings.SpatialClarity);
        SaveCurrentDeviceAudioProfile();
        AppSettingsService.SaveAsync(_settings);
        SyncEqualizerUiFromSettings();
        SyncSoundStudioUiFromSettings();
        RefreshAudioHiFiIndicators();
        ShowToast("已关闭全部音效，保留当前音量");
    }

    private void CloseEqModal()
    {
        EqOverlay.Visibility = Visibility.Collapsed;
        SyncImmersiveAutoHideTimer();
    }

    private void CloseEqModal_Click(object sender, RoutedEventArgs e) => CloseEqModal();
    private void EqBackdrop_MouseDown(object sender, MouseButtonEventArgs e) => CloseEqModal();
    private void EqCard_MouseDown(object sender, MouseButtonEventArgs e) => e.Handled = true;
    private void EqOverlay_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { e.Handled = true; CloseEqModal(); }
    }

    private void ChkEqEnabledModal_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressEqEvents) return;
        _settings.EqEnabled = ChkEqEnabledModal.IsChecked == true;
        _player.ConfigureEqualizer(_settings.EqEnabled, _settings.EqBands);
        SaveCurrentDeviceAudioProfile();
        AppSettingsService.SaveAsync(_settings);
        SyncEqualizerUiFromSettings();
        RefreshAudioHiFiIndicators();
    }

    private void EqPresetBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string key }) return;
        var preset = AudioEqualizerDsp.Presets.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));
        if (preset == null) return;

        _settings.EqPreset = preset.Key;
        _settings.EqBands = [.. preset.Bands];
        _settings.EqEnabled = !string.Equals(preset.Key, "Flat", StringComparison.OrdinalIgnoreCase);
        _player.ConfigureEqualizer(_settings.EqEnabled, _settings.EqBands);
        SaveCurrentDeviceAudioProfile();
        AppSettingsService.SaveAsync(_settings);
        SyncEqualizerUiFromSettings();
        RefreshAudioHiFiIndicators();
    }

    private void OnEqSliderChanged(int bandIndex, double newValue)
    {
        if (_suppressEqEvents || bandIndex < 0 || bandIndex >= AudioEqualizerDsp.BandCount) return;
        double rounded = Math.Round(newValue * 2.0) / 2.0;
        _settings.EqBands[bandIndex] = rounded;
        _settings.EqEnabled = true;
        _settings.EqPreset = "Custom";
        _eqValueLabels[bandIndex].Text = rounded > 0.05 ? $"+{rounded:0.#}" : $"{rounded:0.#}";
        _player.ConfigureEqualizer(true, _settings.EqBands);
        SaveCurrentDeviceAudioProfile();
        AppSettingsService.SaveAsync(_settings);
        SyncEqualizerUiFromSettings();
        RefreshAudioHiFiIndicators();
    }

    private void ResetEq_Click(object sender, RoutedEventArgs e)
    {
        _settings.EqBands = new double[AudioEqualizerDsp.BandCount];
        _settings.EqPreset = "Flat";
        _settings.EqEnabled = false;
        _player.ConfigureEqualizer(false, _settings.EqBands);
        SaveCurrentDeviceAudioProfile();
        AppSettingsService.SaveAsync(_settings);
        SyncEqualizerUiFromSettings();
        RefreshAudioHiFiIndicators();
        ShowToast("均衡器已归零并切换为直通");
    }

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
        RefreshAudioHiFiIndicators();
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
                        isValid: () => IsPlaybackCurrent(value.Key), cancellationToken: token,
                        replayGainDb: value.ReplayGainDb, replayPeak: value.ReplayPeak);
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
                            isValid: () => IsPlaybackCurrent(value.Key), cancellationToken: token,
                            replayGainDb: value.ReplayGainDb, replayPeak: value.ReplayPeak);
                        token.ThrowIfCancellationRequested();
                        if (started) _bufferedAudio[value.Key] = new(value.Url, value.ActualQuality, value.ReplayGainDb, value.ReplayPeak);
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
            if (local) _bufferedAudio[resolved.Key] = new(resolved.Url, actual, resolved.ReplayGainDb, resolved.ReplayPeak);
            _actualQualityTrackId = track.Id;
            _actualQualitySource = track.Source;
            _actualTrackQuality = actual;

            // 若账号无对应会员权益，回退目标音质；若启动登录态尚未刷新但本地持有有效登录票据，
            // 或账号有权益但仅当前单曲无此母带档位，保留用户的目标音质偏好！
            if (actual is { } granted && granted.ToRank() < quality.ToRank())
            {
                bool pendingNeteaseTicket = source == MusicSource.Netease &&
                                            !_api.CurrentUser.IsLoggedIn &&
                                            _api.HasSavedLoginTicket;
                if (!HasMembershipForQuality(source, quality) && !pendingNeteaseTicket)
                {
                    if (source == MusicSource.QQ) _settings.QQQuality = granted;
                    else _settings.Quality = granted;
                    if (_activeSource == source) _player.Quality = granted;
                    AppSettingsService.Save(_settings);
                    UpdateQualityPopupForSource(source);
                    UpdateQualityBadgeTexts();
                    ShowToast($"当前账号权限不支持「{target}」，已自动回退为「{granted.ToDisplayName(source)}」");
                }
                else
                {
                    UpdateQualityPopupForSource(source);
                    UpdateQualityBadgeTexts();
                    ShowToast($"当前曲目暂无「{target}」音源，本曲以「{granted.ToDisplayName(source)}」播放（已保留目标设置）");
                }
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

        string oldKey = !string.IsNullOrWhiteSpace(_activeDeviceProfileKey)
            ? _activeDeviceProfileKey
            : ResolveEffectiveDeviceProfileKey();
        if (!string.IsNullOrWhiteSpace(oldKey))
            SaveCurrentDeviceAudioProfile(oldKey);

        string savedName = device.Index < 0 ? string.Empty : device.Name;
        string predictedKey = device.Index >= 0
            ? device.Name.Trim()
            : (_player.GetOutputDevices().FirstOrDefault(d => d.Index > 0 && d.IsDefault).Name?.Trim() ?? string.Empty);
        if (_settings.AutoDeviceAudioProfile && !string.IsNullOrWhiteSpace(predictedKey) &&
            _settings.DeviceAudioProfiles.TryGetValue(predictedKey, out var predictedProfile))
        {
            _player.SetExclusiveModePreference(predictedProfile.AudioExclusiveMode);
        }

        bool ok;
        _isSwitchingDeviceProfile = true;
        try
        {
            ok = _player.SwitchOutputDevice(device.Index, savedName);
        }
        finally
        {
            _isSwitchingDeviceProfile = false;
        }
        if (ok)
        {
            _settings.PreferredAudioDeviceName = savedName;
            string newKey = ResolveEffectiveDeviceProfileKey();
            if (string.IsNullOrWhiteSpace(newKey) && device.Index >= 0)
                newKey = device.Name;
            if (!string.IsNullOrWhiteSpace(newKey))
                _activeDeviceProfileKey = newKey;

            bool loadedExisting = false;
            if (_settings.AutoDeviceAudioProfile && !string.IsNullOrWhiteSpace(newKey))
                ApplyDeviceAudioProfileForDevice(newKey, allowExclusiveSwitch: true, out loadedExisting);

            AppSettingsService.Save(_settings);
            RefreshAudioDeviceButtonText();
            RefreshAudioHiFiIndicators();
            if (loadedExisting && !string.Equals(newKey, oldKey, StringComparison.OrdinalIgnoreCase))
                ShowToast($"已加载「{newKey}」专属音效");
            else
                ShowToast($"已切换输出设备：{device.Name}");
        }
        else
        {
            ShowToast($"切换输出设备失败：{device.Name}");
        }
    }
}
