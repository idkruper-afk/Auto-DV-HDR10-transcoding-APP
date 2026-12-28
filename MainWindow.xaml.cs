using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace HDRDeck;

public partial class MainWindow : Window
{
    private sealed record AudioStreamInfo(
        int Index,
        string CodecName,
        int Channels,
        string ChannelLayout,
        string Language,
        string Title);

    private sealed record VideoMetadataInfo(
        bool HasDolbyVision,
        bool HasHdr10Plus,
        bool IsHdr10,
        bool IsHlg,
        string FrameRate,
        double DurationSeconds,
        string? MasterDisplayX265,
        string? MaxCllX265);

    public sealed record AudioSourceOption(int Index, string Display);

    public sealed class AudioTrackConfig : INotifyPropertyChanged
    {
        private int _sourceIndex;
        private string _codec = "AC3";
        private string _qualityMode = "Bitrate";
        private string _bitrateKbps = "640";
        private string _mixdown = "Auto";
        private string _sampleRate = "Auto";
        private double _gainDb;
        private double _drc;

        public int SourceIndex { get => _sourceIndex; set { _sourceIndex = value; OnPropertyChanged(); } }
        public string Codec
        {
            get => _codec;
            set
            {
                _codec = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsTranscode));
            }
        }
        public string QualityMode { get => _qualityMode; set { _qualityMode = value; OnPropertyChanged(); } }
        public string BitrateKbps { get => _bitrateKbps; set { _bitrateKbps = value; OnPropertyChanged(); } }
        public string Mixdown { get => _mixdown; set { _mixdown = value; OnPropertyChanged(); } }
        public string SampleRate { get => _sampleRate; set { _sampleRate = value; OnPropertyChanged(); } }
        public double GainDb { get => _gainDb; set { _gainDb = value; OnPropertyChanged(); } }
        public double Drc { get => _drc; set { _drc = value; OnPropertyChanged(); } }

        public bool IsTranscode =>
            !Codec.Contains("Passthru", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(Codec, "Copy", StringComparison.OrdinalIgnoreCase);

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public ObservableCollection<AudioSourceOption> SourceAudioOptions { get; } = [];
    public ObservableCollection<AudioTrackConfig> AudioTrackConfigs { get; } = [];
    public string[] AudioCodecOptions { get; } = ["AC3 Passthru", "E-AC3 Passthru", "Copy", "AC3", "E-AC3", "AAC", "Opus", "FLAC"];
    public string[] AudioQualityModes { get; } = ["Bitrate"];
    public string[] AudioBitrateOptions { get; } = ["128", "192", "256", "384", "448", "640"];
    public string[] AudioMixdownOptions { get; } = ["Auto", "Stereo", "5.1 Channels", "7.1 Channels"];
    public string[] AudioSampleRateOptions { get; } = ["Auto", "48000", "96000"];

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };
    private static readonly Regex FfmpegTimeRegex = new(@"time=(\d+):(\d+):(\d+(?:\.\d+)?)", RegexOptions.Compiled);

    private CancellationTokenSource? _cts;
    private DispatcherTimer? _inputScanDebounce;
    private bool _toolsCheckedOnStart;
    private string _audioSelectionBehavior = "All AC3 Smart";
    private Point _audioDragStartPoint;
    private AudioTrackConfig? _draggedAudioTrack;
    private List<AudioStreamInfo> _inspectedAudioStreams = [];
    private VideoMetadataInfo _inspectedVideoMeta = new(false, false, false, false, "24000/1001", 0, null, null);
    private FileSystemWatcher? _watcher;
    private DispatcherTimer? _watchTimer;
    private DispatcherTimer? _ffmpegLogFlushTimer;
    private sealed record WatchFileState(
        long Length,
        DateTime LastWriteUtc,
        bool LoggedWaiting,
        DateTime? ReadySinceUtc,
        DateTime AddedUtc,
        long Sequence);
    private readonly ConcurrentDictionary<string, WatchFileState> _watchPending = new(StringComparer.OrdinalIgnoreCase);
    private long _watchSequence;
    private Forms.NotifyIcon? _trayIcon;
    private bool _allowExit;
    private bool _trayHintShown;
    private readonly ConcurrentQueue<string> _ffmpegLogQueue = new();
    private bool _watchRunning, _loadingSettings;
    private bool _hasIntelQsvEncode, _hasIntelQsvDecode, _hasNvidiaNvenc, _hasNvidiaCuda, _hasD3d11va;
    private bool _userHasSavedEncoder;

    private string SourceWatchDir => Path.Combine(AppContext.BaseDirectory, "source");
    private string OutputWatchDir => Path.Combine(AppContext.BaseDirectory, "output");
    private string SettingsFilePath => Path.Combine(AppContext.BaseDirectory, "settings.json");
    private string ToolsDir => Path.Combine(AppContext.BaseDirectory, "Tools");
    private string TempDir => Path.Combine(AppContext.BaseDirectory, "Temp");

    public MainWindow()
    {
        InitializeComponent();
        DataContext = this;
        AudioTracksList.ItemsSource = AudioTrackConfigs;
        RebuildSourceAudioOptions();
        CleanupTempFolder();
        _loadingSettings = true;
        LoadSettings();
        _loadingSettings = false;

        _inputScanDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _inputScanDebounce.Tick += async (_, _) =>
        {
            _inputScanDebounce.Stop();
            var path = TxtInput.Text.Trim();
            if (File.Exists(path))
                await InspectInputAsync(path);
        };

        _ffmpegLogFlushTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _ffmpegLogFlushTimer.Tick += (_, _) => FlushFfmpegLog();
        _ffmpegLogFlushTimer.Start();

        UpdateAudioControlsState();
        RefreshPreview();
        InitializeWatchFolder();
        InitializeTrayIcon();
    }

    private void InitializeTrayIcon()
    {
        Drawing.Icon icon;
        try
        {
            var streamInfo = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/HDRDeck.ico"));
            icon = streamInfo != null ? new Drawing.Icon(streamInfo.Stream) : Drawing.SystemIcons.Application;
        }
        catch
        {
            icon = Drawing.SystemIcons.Application;
        }

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open HDRDeck", null, (_, _) => Dispatcher.Invoke(RestoreFromTray));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => Dispatcher.Invoke(ExitFromTray));

        _trayIcon = new Forms.NotifyIcon
        {
            Icon = icon,
            Text = "HDRDeck",
            Visible = true,
            ContextMenuStrip = menu
        };
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(RestoreFromTray);
    }

    private void HideToTray(bool showHint)
    {
        ShowInTaskbar = false;
        Hide();
        if (showHint && !_trayHintShown && _trayIcon != null)
        {
            _trayHintShown = true;
            _trayIcon.ShowBalloonTip(2500, "HDRDeck", "Still running in the system tray. Right-click the tray icon to exit.", Forms.ToolTipIcon.Info);
        }
    }

    private void RestoreFromTray()
    {
        ShowInTaskbar = true;
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    private void ExitFromTray()
    {
        _allowExit = true;
        _cts?.Cancel();
        _watchTimer?.Stop();
        _ffmpegLogFlushTimer?.Stop();
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        Close();
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == WindowState.Minimized)
            HideToTray(showHint: false);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowExit)
        {
            e.Cancel = true;
            HideToTray(showHint: true);
            return;
        }

        _watchTimer?.Stop();
        _ffmpegLogFlushTimer?.Stop();
        _watcher?.Dispose();
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        base.OnClosing(e);
    }

    private void RebuildSourceAudioOptions()
    {
        SourceAudioOptions.Clear();
        if (_inspectedAudioStreams.Count == 0)
        {
            SourceAudioOptions.Add(new AudioSourceOption(0, "1 (No source scanned yet)"));
            return;
        }
        foreach (var s in _inspectedAudioStreams)
        {
            var lang = string.IsNullOrWhiteSpace(s.Language) || s.Language == "und" ? "" : $" [{s.Language}]";
            var layout = string.IsNullOrWhiteSpace(s.ChannelLayout) ? $"{s.Channels}ch" : s.ChannelLayout;
            var title = string.IsNullOrWhiteSpace(s.Title) ? "" : $" - {s.Title}";
            SourceAudioOptions.Add(new AudioSourceOption(
                s.Index,
                $"{s.Index + 1}{lang} {s.CodecName.ToUpperInvariant()} ({layout}){title}"));
        }
    }

    private void PopulateAudioTracksFromStreams(IReadOnlyList<AudioStreamInfo> streams)
    {
        AudioTrackConfigs.Clear();
        RebuildSourceAudioOptions();
        if (streams.Count == 0)
        {
            UpdateAudioControlsState();
            return;
        }

        var rows = new List<AudioTrackConfig>(streams.Count);
        foreach (var s in streams)
        {
            bool isAc3 = s.CodecName == "ac3";
            bool isEac3 = s.CodecName == "eac3";
            string codec = _audioSelectionBehavior == "All Passthrough"
                ? "Copy"
                : isAc3 ? "AC3 Passthru"
                : (isEac3 && _audioSelectionBehavior == "Prefer E-AC3") ? "E-AC3 Passthru"
                : "AC3";

            rows.Add(new AudioTrackConfig
            {
                SourceIndex = s.Index,
                Codec = codec,
                QualityMode = "Bitrate",
                BitrateKbps = s.Channels >= 6 ? "640" : "192",
                Mixdown = s.Channels >= 6 ? "5.1 Channels" : "Stereo",
                SampleRate = "Auto",
                GainDb = 0,
                Drc = 0
            });
        }

        AudioTracksList.ItemsSource = null;
        AudioTrackConfigs.Clear();
        foreach (var r in rows) AudioTrackConfigs.Add(r);
        AudioTracksList.ItemsSource = AudioTrackConfigs;
        UpdateAudioControlsState();
    }

    private void TracksMenu_Click(object sender, RoutedEventArgs e)
    {
        if (BtnTracksMenu.ContextMenu != null)
        {
            BtnTracksMenu.ContextMenu.PlacementTarget = BtnTracksMenu;
            BtnTracksMenu.ContextMenu.IsOpen = true;
        }
    }

    private async void AddAllAudioTracks_Click(object sender, RoutedEventArgs e)
    {
        if (_inspectedAudioStreams.Count == 0 && File.Exists(TxtInput.Text.Trim()))
            _inspectedAudioStreams = await ProbeAudioStreamsAsync(TxtInput.Text.Trim());
        PopulateAudioTracksFromStreams(_inspectedAudioStreams);
        RefreshPreview();
    }

    private async void AddFirstAudioTrack_Click(object sender, RoutedEventArgs e)
    {
        if (_inspectedAudioStreams.Count == 0 && File.Exists(TxtInput.Text.Trim()))
            _inspectedAudioStreams = await ProbeAudioStreamsAsync(TxtInput.Text.Trim());
        PopulateAudioTracksFromStreams(_inspectedAudioStreams.Take(1).ToList());
        RefreshPreview();
    }

    private void AddAudioTrackRow_Click(object sender, RoutedEventArgs e)
    {
        int nextIdx = _inspectedAudioStreams.Count > 0 ? _inspectedAudioStreams[AudioTrackConfigs.Count % _inspectedAudioStreams.Count].Index : 0;
        AudioTrackConfigs.Add(new AudioTrackConfig { SourceIndex = nextIdx, Codec = "AC3", BitrateKbps = "640", Mixdown = "Auto" });
        UpdateAudioControlsState();
        RefreshPreview();
    }

    private void ClearAudioTracks_Click(object sender, RoutedEventArgs e) { AudioTrackConfigs.Clear(); UpdateAudioControlsState(); RefreshPreview(); }

    private async void ReloadAudioTracks_Click(object sender, RoutedEventArgs e)
    {
        var p = TxtInput.Text.Trim();
        if (!File.Exists(p)) { AppendLog("Select an input MKV file first to scan audio tracks."); return; }
        await InspectInputAsync(p);
    }

    private void RemoveAudioTrack_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AudioTrackConfig cfg }) { AudioTrackConfigs.Remove(cfg); UpdateAudioControlsState(); RefreshPreview(); }
    }

    private void SelectionBehavior_Click(object sender, RoutedEventArgs e)
    {
        _audioSelectionBehavior = _audioSelectionBehavior switch
        {
            "All AC3 Smart" => "All Passthrough",
            "All Passthrough" => "Prefer E-AC3",
            _ => "All AC3 Smart"
        };
        AppendLog($"Audio selection behavior: {_audioSelectionBehavior}");
        if (_inspectedAudioStreams.Count > 0) PopulateAudioTracksFromStreams(_inspectedAudioStreams);
        RefreshPreview();
    }

    private void AudioRow_Changed(object sender, SelectionChangedEventArgs e) { if (IsLoaded) { UpdateAudioControlsState(); RefreshPreview(); } }
    private void AudioRowText_Changed(object sender, TextChangedEventArgs e) { if (IsLoaded) RefreshPreview(); }

    private void AudioRow_PreviewMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep &&
            (FindAncestor<System.Windows.Controls.Primitives.ButtonBase>(dep) != null ||
             FindAncestor<ComboBox>(dep) != null ||
             FindAncestor<TextBox>(dep) != null))
            return;
        _audioDragStartPoint = e.GetPosition(null);
        if (sender is FrameworkElement { Tag: AudioTrackConfig track })
            _draggedAudioTrack = track;
    }

    private void AudioRow_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (e.LeftButton != System.Windows.Input.MouseButtonState.Pressed || _draggedAudioTrack == null) return;
        var pos = e.GetPosition(null);
        if (Math.Abs(pos.X - _audioDragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _audioDragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var data = new DataObject(typeof(AudioTrackConfig), _draggedAudioTrack);
        DragDrop.DoDragDrop((DependencyObject)sender, data, DragDropEffects.Move);
        _draggedAudioTrack = null;
    }

    private void AudioRow_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(typeof(AudioTrackConfig))) return;
        if (e.Data.GetData(typeof(AudioTrackConfig)) is not AudioTrackConfig sourceTrack) return;
        if (sender is not FrameworkElement { Tag: AudioTrackConfig targetTrack }) return;
        if (ReferenceEquals(sourceTrack, targetTrack)) return;
        int oldIndex = AudioTrackConfigs.IndexOf(sourceTrack);
        int newIndex = AudioTrackConfigs.IndexOf(targetTrack);
        if (oldIndex < 0 || newIndex < 0 || oldIndex == newIndex) return;
        AudioTrackConfigs.Move(oldIndex, newIndex);
        UpdateAudioControlsState();
        RefreshPreview();
        e.Handled = true;
    }

    private static T? FindAncestor<T>(DependencyObject current) where T : DependencyObject
    {
        while (current != null)
        {
            if (current is T match) return match;
            current = System.Windows.Media.VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private void UpdateAudioControlsState()
    {
        if (TxtDetectedStreamsBanner != null)
        {
            TxtDetectedStreamsBanner.Text = _inspectedAudioStreams.Count == 0
                ? "Detected Source Audio Tracks: None scanned yet (click Scan / Reload Tracks or Inspect)"
                : "Detected Source Audio Tracks: " + string.Join("  •  ", _inspectedAudioStreams.Select(s =>
                {
                    var lang = string.IsNullOrWhiteSpace(s.Language) || s.Language == "und" ? "" : $"[{s.Language}] ";
                    var layout = string.IsNullOrWhiteSpace(s.ChannelLayout) ? $"{s.Channels}ch" : s.ChannelLayout;
                    return $"{s.Index + 1}. {lang}{s.CodecName.ToUpperInvariant()} ({layout})";
                }));
        }

        if (TxtAudioRuleSummary != null)
        {
            TxtAudioRuleSummary.Text = AudioTrackConfigs.Count == 0
                ? "No output audio tracks active."
                : $"{AudioTrackConfigs.Count} output audio track(s) configured | Behavior: {_audioSelectionBehavior}";
        }
    }

    private string BuildConfiguredAudioArgs(int inputIndex)
    {
        if (AudioTrackConfigs.Count == 0) return "";
        var sb = new StringBuilder();
        for (int i = 0; i < AudioTrackConfigs.Count; i++)
        {
            var t = AudioTrackConfigs[i];
            sb.Append($" -map {inputIndex}:a:{t.SourceIndex}?");
            if (!t.IsTranscode) { sb.Append($" -c:a:{i} copy"); continue; }

            string ffCodec = t.Codec switch
            {
                "E-AC3" => "eac3",
                "AAC" => "aac",
                "Opus" => "libopus",
                "FLAC" => "flac",
                _ => "ac3"
            };
            sb.Append($" -c:a:{i} {ffCodec}");
            if (ffCodec != "flac") sb.Append($" -b:a:{i} {t.BitrateKbps}k");

            int? ch = t.Mixdown switch
            {
                "Stereo" => 2,
                "5.1 Channels" => 6,
                "7.1 Channels" => 8,
                _ => (ffCodec == "ac3" ? 6 : null)
            };
            if (ch.HasValue) sb.Append($" -ac:a:{i} {ch.Value}");
            if (t.SampleRate is "48000" or "96000") sb.Append($" -ar:a:{i} {t.SampleRate}");

            var filters = new List<string>();
            if (Math.Abs(t.GainDb) > 0.001) filters.Add($"volume={t.GainDb.ToString(CultureInfo.InvariantCulture)}dB");
            if (Math.Abs(t.Drc) > 0.001) filters.Add("loudnorm=I=-16:TP=-1.5:LRA=11");
            if (filters.Count > 0) sb.Append($" -filter:a:{i} \"{string.Join(",", filters)}\"");
        }
        return sb.ToString();
    }

    private void CleanupTempFolder()
    {
        try
        {
            if (!Directory.Exists(TempDir)) return;
            foreach (var d in Directory.GetDirectories(TempDir)) try { Directory.Delete(d, true); } catch { }
            foreach (var f in Directory.GetFiles(TempDir)) try { File.Delete(f); } catch { }
        }
        catch { }
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_toolsCheckedOnStart) return;
        _toolsCheckedOnStart = true;
        CleanupTempFolder();
        await EnsureVcRuntimeAsync();
        await EnsureToolsAsync(installIfMissing: true);
        await DetectGpuCapabilitiesAsync();
        ApplyGpuCapabilitiesToCombos(selectBestDefaults: !_userHasSavedEncoder);
        if (File.Exists(TxtInput.Text.Trim()))
            await InspectInputAsync(TxtInput.Text.Trim());
        RefreshPreview();
    }

    private bool IsVcRuntimeAvailable()
    {
        string[] dirs = [Environment.SystemDirectory, AppContext.BaseDirectory, ToolsDir];
        bool hasVc140 = dirs.Any(d => !string.IsNullOrEmpty(d) && File.Exists(Path.Combine(d, "vcruntime140.dll")));
        bool hasVc140_1 = dirs.Any(d => !string.IsNullOrEmpty(d) && File.Exists(Path.Combine(d, "vcruntime140_1.dll")));
        return hasVc140 && hasVc140_1;
    }

    private async Task EnsureVcRuntimeAsync()
    {
        if (IsVcRuntimeAvailable()) return;

        AppendLog("Missing Visual C++ Redistributable (vcruntime140.dll). Installing silently...");
        try
        {
            BtnStart.IsEnabled = false;
            Directory.CreateDirectory(TempDir);
            var installerPath = Path.Combine(TempDir, "vc_redist.x64.exe");
            AppendLog("Downloading Microsoft Visual C++ Redistributable (x64)...");
            await DownloadFileAsync("https://aka.ms/vs/17/release/vc_redist.x64.exe", installerPath);

            AppendLog("Installing Microsoft Visual C++ Redistributable (x64) silently...");
            var psi = new ProcessStartInfo(installerPath, "/install /quiet /norestart")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var proc = Process.Start(psi);
            if (proc != null)
            {
                await proc.WaitForExitAsync();
                if (proc.ExitCode is 0 or 1638 or 3010)
                    AppendLog(proc.ExitCode == 3010
                        ? "Installed VC++ Redistributable silently (reboot recommended if tools still fail)."
                        : "Installed Microsoft Visual C++ Redistributable (x64) silently.");
                else
                    AppendLog($"VC++ Redistributable installer exited with code {proc.ExitCode}.");
            }
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            AppendLog("VC++ Redistributable installation canceled at UAC prompt.");
        }
        catch (Exception ex)
        {
            AppendLog($"VC++ Redistributable install failed: {ex.Message}");
        }
        finally
        {
            BtnStart.IsEnabled = true;
        }
    }

    private static async Task<bool> ProbeFfmpegHardwareAsync(string ffmpegExe, string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo(ffmpegExe, arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p == null) return false;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var outTask = p.StandardOutput.ReadToEndAsync(cts.Token);
            var errTask = p.StandardError.ReadToEndAsync(cts.Token);
            try
            {
                await p.WaitForExitAsync(cts.Token);
                await Task.WhenAll(outTask, errTask);
                return p.ExitCode == 0;
            }
            catch (OperationCanceledException)
            {
                try { if (!p.HasExited) p.Kill(true); } catch { }
                return false;
            }
        }
        catch
        {
            return false;
        }
    }

    private async Task DetectGpuCapabilitiesAsync()
    {
        _hasIntelQsvEncode = _hasIntelQsvDecode = _hasNvidiaNvenc = _hasNvidiaCuda = _hasD3d11va = false;
        var ffmpegExe = ResolveToolPath("ffmpeg.exe");
        if (!File.Exists(ffmpegExe)) return;

        AppendLog("Checking available GPUs for hardware decoding & encoding...");

        var qsvEncTask = ProbeFfmpegHardwareAsync(
            ffmpegExe,
            "-hide_banner -v error -init_hw_device qsv=hw -f lavfi -i color=c=black:s=256x256:d=0.04 -vf format=nv12 -c:v hevc_qsv -frames:v 1 -f null -");
        var qsvDecTask = ProbeFfmpegHardwareAsync(
            ffmpegExe,
            "-hide_banner -v error -init_hw_device qsv=hw -f lavfi -i color=c=black:s=64x64:d=0.04 -frames:v 1 -f null -");
        var nvencTask = ProbeFfmpegHardwareAsync(
            ffmpegExe,
            "-hide_banner -v error -f lavfi -i color=c=black:s=256x256:d=0.04 -vf format=nv12 -c:v hevc_nvenc -frames:v 1 -f null -");
        var cudaTask = ProbeFfmpegHardwareAsync(
            ffmpegExe,
            "-hide_banner -v error -init_hw_device cuda=gpu -f lavfi -i color=c=black:s=64x64:d=0.04 -frames:v 1 -f null -");
        var d3d11Task = ProbeFfmpegHardwareAsync(
            ffmpegExe,
            "-hide_banner -v error -init_hw_device d3d11va=gpu -f lavfi -i color=c=black:s=64x64:d=0.04 -frames:v 1 -f null -");

        await Task.WhenAll(qsvEncTask, qsvDecTask, nvencTask, cudaTask, d3d11Task);

        _hasIntelQsvEncode = qsvEncTask.Result;
        _hasIntelQsvDecode = qsvDecTask.Result || _hasIntelQsvEncode;
        _hasNvidiaNvenc = nvencTask.Result;
        _hasNvidiaCuda = cudaTask.Result;
        _hasD3d11va = d3d11Task.Result;

        AppendLog(
            $"GPU check: Intel QSV (Enc={(_hasIntelQsvEncode ? "Yes" : "No")}, Dec={(_hasIntelQsvDecode ? "Yes" : "No")}) | " +
            $"NVIDIA (NVENC={(_hasNvidiaNvenc ? "Yes" : "No")}, CUDA={(_hasNvidiaCuda ? "Yes" : "No")}) | " +
            $"D3D11VA={(_hasD3d11va ? "Yes" : "No")}");
    }

    private static void SetComboItemEnabled(ComboBox? cb, string itemText, bool enabled, string unavailableReason)
    {
        if (cb == null) return;
        foreach (var item in cb.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Content?.ToString(), itemText, StringComparison.OrdinalIgnoreCase))
            {
                item.IsEnabled = enabled;
                item.ToolTip = enabled ? null : unavailableReason;
                return;
            }
        }
    }

    private void ApplyGpuCapabilitiesToCombos(bool selectBestDefaults)
    {
        SetComboItemEnabled(CmbEncoder, "H.265 10-bit (Intel QSV)", _hasIntelQsvEncode, "Unavailable: no Intel Quick Sync GPU detected");
        SetComboItemEnabled(CmbEncoder, "H.265 10-bit (NVENC)", _hasNvidiaNvenc, "Unavailable: no NVIDIA NVENC GPU detected");

        SetComboItemEnabled(CmbDecoder, "Intel QSV", _hasIntelQsvDecode, "Unavailable: no Intel Quick Sync GPU detected");
        SetComboItemEnabled(CmbDecoder, "NVIDIA CUDA", _hasNvidiaCuda, "Unavailable: no NVIDIA CUDA GPU detected");
        SetComboItemEnabled(CmbDecoder, "D3D11VA", _hasD3d11va, "Unavailable: D3D11VA hardware device not available");

        bool encInvalid = CmbEncoder.SelectedItem is ComboBoxItem encItem && !encItem.IsEnabled;
        if (selectBestDefaults || encInvalid)
        {
            if (_hasNvidiaNvenc) SelectComboByText(CmbEncoder, "H.265 10-bit (NVENC)");
            else if (_hasIntelQsvEncode) SelectComboByText(CmbEncoder, "H.265 10-bit (Intel QSV)");
            else SelectComboByText(CmbEncoder, "H.265 10-bit (x265)");
        }

        bool decInvalid = CmbDecoder.SelectedItem is ComboBoxItem decItem && !decItem.IsEnabled;
        if (selectBestDefaults || decInvalid)
        {
            if (_hasIntelQsvDecode) SelectComboByText(CmbDecoder, "Intel QSV");
            else if (_hasNvidiaCuda) SelectComboByText(CmbDecoder, "NVIDIA CUDA");
            else if (_hasD3d11va) SelectComboByText(CmbDecoder, "D3D11VA");
            else SelectComboByText(CmbDecoder, "Auto (Default)");
        }
    }

    private string ResolveToolPath(string exeName)
    {
        var bundled = Path.Combine(ToolsDir, exeName);
        if (File.Exists(bundled)) return bundled;
        var sameDir = Path.Combine(AppContext.BaseDirectory, exeName);
        if (File.Exists(sameDir)) return sameDir;
        if (string.Equals(exeName, "mkvmerge.exe", StringComparison.OrdinalIgnoreCase))
        {
            var bundledSub = Path.Combine(ToolsDir, "MKVToolNix", "mkvmerge.exe");
            if (File.Exists(bundledSub)) return bundledSub;
            var pf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "MKVToolNix", "mkvmerge.exe");
            if (File.Exists(pf)) return pf;
            var pf86 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "MKVToolNix", "mkvmerge.exe");
            if (File.Exists(pf86)) return pf86;
            var localApp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "MKVToolNix", "mkvmerge.exe");
            if (File.Exists(localApp)) return localApp;
        }
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var c = Path.Combine(dir.Trim(), exeName);
            if (File.Exists(c)) return c;
        }
        return exeName;
    }

    private bool IsToolAvailable(string exeName) => File.Exists(ResolveToolPath(exeName));

    private async Task EnsureToolsAsync(bool installIfMissing)
    {
        Directory.CreateDirectory(ToolsDir);
        if (IsToolAvailable("ffmpeg.exe") &&
            IsToolAvailable("ffprobe.exe") &&
            IsToolAvailable("dovi_tool.exe") &&
            IsToolAvailable("hdr10plus_tool.exe") &&
            IsToolAvailable("mkvmerge.exe"))
            return;

        if (!installIfMissing) return;
        try
        {
            BtnStart.IsEnabled = false;
            if (!IsToolAvailable("ffmpeg.exe") || !IsToolAvailable("ffprobe.exe")) await InstallFfmpegFromGitHubAsync();
            if (!IsToolAvailable("dovi_tool.exe")) await InstallDoviToolFromGitHubAsync();
            if (!IsToolAvailable("hdr10plus_tool.exe")) await InstallHdr10PlusToolFromGitHubAsync();
            if (!IsToolAvailable("mkvmerge.exe")) await InstallMkvToolNixAsync();
        }
        catch (Exception ex) { AppendLog($"Tool check warning: {ex.Message}"); }
        finally { BtnStart.IsEnabled = true; }
    }

    private async Task InstallFfmpegFromGitHubAsync()
    {
        AppendLog("Downloading FFmpeg...");
        var json = await GetGitHubReleaseJsonAsync("https://api.github.com/repos/GyanD/codexffmpeg/releases/latest");
        using var doc = JsonDocument.Parse(json);
        string? url = null;
        if (doc.RootElement.TryGetProperty("assets", out var assets))
            foreach (var a in assets.EnumerateArray())
                if ((a.GetProperty("name").GetString() ?? "").EndsWith("essentials_build.zip", StringComparison.OrdinalIgnoreCase))
                    url = a.GetProperty("browser_download_url").GetString();
        if (string.IsNullOrWhiteSpace(url)) return;
        Directory.CreateDirectory(TempDir);
        var zip = Path.Combine(TempDir, "ffmpeg.zip");
        var ext = Path.Combine(TempDir, "ffmpeg_ext");
        await DownloadFileAsync(url, zip);
        ZipFile.ExtractToDirectory(zip, ext, true);
        foreach (var exe in new[] { "ffmpeg.exe", "ffprobe.exe" })
        {
            var f = Directory.GetFiles(ext, exe, SearchOption.AllDirectories).FirstOrDefault();
            if (f != null) File.Copy(f, Path.Combine(ToolsDir, exe), true);
        }
        AppendLog("Installed ffmpeg.exe & ffprobe.exe.");
    }

    private async Task InstallDoviToolFromGitHubAsync()
    {
        AppendLog("Downloading dovi_tool...");
        var json = await GetGitHubReleaseJsonAsync("https://api.github.com/repos/quietvoid/dovi_tool/releases/latest");
        using var doc = JsonDocument.Parse(json);
        string? url = null;
        if (doc.RootElement.TryGetProperty("assets", out var assets))
            foreach (var a in assets.EnumerateArray())
            {
                var n = a.GetProperty("name").GetString() ?? "";
                if (n.StartsWith("dovi_tool", StringComparison.OrdinalIgnoreCase) &&
                    n.Contains("x86_64-pc-windows-msvc", StringComparison.OrdinalIgnoreCase) &&
                    n.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    url = a.GetProperty("browser_download_url").GetString();
                    break;
                }
            }
        if (string.IsNullOrWhiteSpace(url))
            throw new InvalidOperationException("Could not find dovi_tool Windows zip in latest GitHub release.");
        Directory.CreateDirectory(TempDir);
        var zip = Path.Combine(TempDir, "dovi.zip");
        var ext = Path.Combine(TempDir, "dovi_ext");
        if (Directory.Exists(ext)) Directory.Delete(ext, true);
        await DownloadFileAsync(url, zip);
        ZipFile.ExtractToDirectory(zip, ext, true);
        var f = Directory.GetFiles(ext, "dovi_tool.exe", SearchOption.AllDirectories).FirstOrDefault()
                ?? throw new FileNotFoundException("dovi_tool.exe was not found inside the downloaded archive.");
        File.Copy(f, Path.Combine(ToolsDir, "dovi_tool.exe"), true);
        AppendLog("Installed dovi_tool.exe.");
    }

    private async Task InstallHdr10PlusToolFromGitHubAsync()
    {
        AppendLog("Downloading hdr10plus_tool...");
        var json = await GetGitHubReleaseJsonAsync("https://api.github.com/repos/quietvoid/hdr10plus_tool/releases/latest");
        using var doc = JsonDocument.Parse(json);
        string? url = null;
        if (doc.RootElement.TryGetProperty("assets", out var assets))
            foreach (var a in assets.EnumerateArray())
            {
                var n = a.GetProperty("name").GetString() ?? "";
                if (n.StartsWith("hdr10plus_tool", StringComparison.OrdinalIgnoreCase) &&
                    n.Contains("x86_64-pc-windows-msvc", StringComparison.OrdinalIgnoreCase) &&
                    n.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    url = a.GetProperty("browser_download_url").GetString();
                    break;
                }
            }
        if (string.IsNullOrWhiteSpace(url))
            throw new InvalidOperationException("Could not find hdr10plus_tool Windows zip in latest GitHub release.");
        Directory.CreateDirectory(TempDir);
        var zip = Path.Combine(TempDir, "hdr10plus.zip");
        var ext = Path.Combine(TempDir, "hdr10plus_ext");
        if (Directory.Exists(ext)) Directory.Delete(ext, true);
        await DownloadFileAsync(url, zip);
        ZipFile.ExtractToDirectory(zip, ext, true);
        var f = Directory.GetFiles(ext, "hdr10plus_tool.exe", SearchOption.AllDirectories).FirstOrDefault()
                ?? throw new FileNotFoundException("hdr10plus_tool.exe was not found inside the downloaded archive.");
        File.Copy(f, Path.Combine(ToolsDir, "hdr10plus_tool.exe"), true);
        AppendLog("Installed hdr10plus_tool.exe.");
    }

    private async Task InstallMkvToolNixAsync()
    {
        AppendLog("Installing MKVToolNix (mkvmerge.exe) for compliant Dolby Vision MKV muxing...");

        string? portableUrl = null;
        string? setupUrl = null;

        // 1. Discover latest version from official MKVToolNix latest-release.xml
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://mkvtoolnix.download/latest-release.xml");
            req.Headers.UserAgent.ParseAdd("HDRDeck/1.0");
            using var resp = await Http.SendAsync(req);
            if (resp.IsSuccessStatusCode)
            {
                var xml = await resp.Content.ReadAsStringAsync();
                var verMatch = Regex.Match(xml, @"<version>\s*([0-9]+(?:\.[0-9]+)+)\s*</version>", RegexOptions.IgnoreCase);
                if (verMatch.Success)
                {
                    var ver = verMatch.Groups[1].Value;
                    portableUrl = $"https://mkvtoolnix.download/windows/releases/{ver}/mkvtoolnix-64-bit-{ver}.7z";
                    setupUrl = $"https://mkvtoolnix.download/windows/releases/{ver}/mkvtoolnix-64-bit-{ver}-setup.exe";
                    AppendLog($"Found MKVToolNix v{ver}.");
                }
            }
        }
        catch (Exception ex)
        {
            AppendLog($"MKVToolNix version check via XML failed: {ex.Message}");
        }

        // 2. Fallback: parse downloads.html (handles both relative and absolute URLs)
        if (string.IsNullOrWhiteSpace(portableUrl) || string.IsNullOrWhiteSpace(setupUrl))
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, "https://mkvtoolnix.download/downloads.html");
                req.Headers.UserAgent.ParseAdd("HDRDeck/1.0");
                using var resp = await Http.SendAsync(req);
                if (resp.IsSuccessStatusCode)
                {
                    var html = await resp.Content.ReadAsStringAsync();
                    var pMatch = Regex.Match(html, @"(?:https?://mkvtoolnix\.download)?/?windows/releases/[^""'\s<>]+/mkvtoolnix-64-bit-[^""'\s<>]+\.7z", RegexOptions.IgnoreCase);
                    var sMatch = Regex.Match(html, @"(?:https?://mkvtoolnix\.download)?/?windows/releases/[^""'\s<>]+/mkvtoolnix-64-bit-[^""'\s<>]+-setup\.exe", RegexOptions.IgnoreCase);
                    if (pMatch.Success)
                        portableUrl = pMatch.Value.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                            ? pMatch.Value
                            : "https://mkvtoolnix.download/" + pMatch.Value.TrimStart('/');
                    if (sMatch.Success)
                        setupUrl = sMatch.Value.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                            ? sMatch.Value
                            : "https://mkvtoolnix.download/" + sMatch.Value.TrimStart('/');
                }
            }
            catch (Exception ex)
            {
                AppendLog($"MKVToolNix downloads page check failed: {ex.Message}");
            }
        }

        Directory.CreateDirectory(TempDir);

        // Method A: Portable .7z extracted via 7-Zip or Windows tar.exe into Tools\MKVToolNix (no UAC required)
        if (!string.IsNullOrWhiteSpace(portableUrl))
        {
            try
            {
                var archivePath = Path.Combine(TempDir, "mkvtoolnix.7z");
                var extractDir = Path.Combine(TempDir, "mkvtoolnix_ext");
                if (Directory.Exists(extractDir)) Directory.Delete(extractDir, true);
                Directory.CreateDirectory(extractDir);

                AppendLog($"Downloading portable MKVToolNix ({Path.GetFileName(portableUrl)})...");
                await DownloadFileAsync(portableUrl, archivePath);

                bool extracted = false;
                var sevenZip = new[]
                {
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7z.exe"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "7-Zip", "7z.exe")
                }.FirstOrDefault(File.Exists);

                if (sevenZip != null)
                {
                    var psi7z = new ProcessStartInfo(sevenZip, $"x -y \"-o{extractDir}\" \"{archivePath}\"")
                    {
                        RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
                    };
                    using var p7z = Process.Start(psi7z);
                    if (p7z != null) { await p7z.WaitForExitAsync(); extracted = p7z.ExitCode == 0; }
                }

                if (!extracted)
                {
                    var tarPsi = new ProcessStartInfo("tar.exe", $"-xf \"{archivePath}\" -C \"{extractDir}\"")
                    {
                        RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
                    };
                    using var tarProc = Process.Start(tarPsi);
                    if (tarProc != null) { await tarProc.WaitForExitAsync(); extracted = tarProc.ExitCode == 0; }
                }

                if (extracted)
                {
                    var mkvmerge = Directory.GetFiles(extractDir, "mkvmerge.exe", SearchOption.AllDirectories).FirstOrDefault();
                    if (mkvmerge != null)
                    {
                        var srcDir = Path.GetDirectoryName(mkvmerge)!;
                        var destDir = Path.Combine(ToolsDir, "MKVToolNix");
                        Directory.CreateDirectory(destDir);
                        foreach (var file in Directory.GetFiles(srcDir))
                            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), true);
                        AppendLog("Installed mkvmerge.exe (portable) to Tools\\MKVToolNix.");
                        return;
                    }
                }
                AppendLog("Portable .7z extraction not supported on this OS; falling back to official MKVToolNix installer...");
            }
            catch (Exception ex)
            {
                AppendLog($"Portable MKVToolNix install failed: {ex.Message}");
            }
        }

        // Method B: Official 64-bit silent installer
        if (!string.IsNullOrWhiteSpace(setupUrl))
        {
            try
            {
                var setupPath = Path.Combine(TempDir, "mkvtoolnix-setup.exe");
                AppendLog($"Downloading MKVToolNix installer ({Path.GetFileName(setupUrl)})...");
                await DownloadFileAsync(setupUrl, setupPath);
                AppendLog("Running MKVToolNix installer silently...");
                var psi = new ProcessStartInfo(setupPath, "/S")
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                using var proc = Process.Start(psi);
                if (proc != null)
                {
                    await proc.WaitForExitAsync();
                    if (IsToolAvailable("mkvmerge.exe"))
                    {
                        AppendLog("Installed MKVToolNix (mkvmerge.exe).");
                        return;
                    }
                }
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                AppendLog("MKVToolNix installer UAC prompt was canceled.");
            }
            catch (Exception ex)
            {
                AppendLog($"MKVToolNix installer failed: {ex.Message}");
            }
        }

        // Method C: winget fallback
        try
        {
            AppendLog("Trying winget to install MKVToolNix...");
            var wingetPsi = new ProcessStartInfo("winget", "install --id MoritzBunkus.MKVToolNix -e --silent --accept-package-agreements --accept-source-agreements")
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
            };
            using var wp = Process.Start(wingetPsi);
            if (wp != null)
            {
                await wp.WaitForExitAsync();
                if (IsToolAvailable("mkvmerge.exe"))
                {
                    AppendLog("Installed MKVToolNix via winget.");
                    return;
                }
            }
        }
        catch { }

        if (!IsToolAvailable("mkvmerge.exe"))
            throw new InvalidOperationException("Failed to install mkvmerge.exe (MKVToolNix). Install MKVToolNix or place mkvmerge.exe in the Tools folder.");
    }

    private static async Task<string> GetGitHubReleaseJsonAsync(string url)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("HDRDeck/1.0");
        using var resp = await Http.SendAsync(req);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync();
    }

    private static async Task DownloadFileAsync(string url, string dest)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("HDRDeck/1.0");
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        resp.EnsureSuccessStatusCode();
        await using var fs = File.Create(dest);
        await resp.Content.CopyToAsync(fs);
    }

    private string GetSanitizedOutputSuffix()
    {
        var raw = TxtOutputSuffix?.Text ?? "";
        if (string.IsNullOrEmpty(raw)) return "";
        var invalid = Path.GetInvalidFileNameChars();
        return new string(raw.Where(c => !invalid.Contains(c)).ToArray());
    }

    private string BuildOutputPath(string inputPath, string targetDirectory)
    {
        var baseName = Path.GetFileNameWithoutExtension(inputPath);
        var suffix = GetSanitizedOutputSuffix();
        return Path.Combine(targetDirectory, $"{baseName}{suffix}.mkv");
    }

    private void OutputSuffix_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loadingSettings || !IsLoaded) return;
        var input = TxtInput.Text.Trim();
        if (!string.IsNullOrWhiteSpace(input))
        {
            var currentOutDir = !string.IsNullOrWhiteSpace(TxtOutput.Text)
                ? Path.GetDirectoryName(TxtOutput.Text.Trim())
                : null;
            var targetDir = !string.IsNullOrWhiteSpace(currentOutDir)
                ? currentOutDir
                : (Path.GetDirectoryName(input) ?? "");
            TxtOutput.Text = BuildOutputPath(input, targetDir);
        }
        RefreshPreview();
    }

    private void BrowseInput_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "MKV Videos (*.mkv)|*.mkv|All files (*.*)|*.*" };
        if (dlg.ShowDialog(this) == true)
        {
            TxtInput.Text = dlg.FileName;
            _inputScanDebounce?.Stop();
            TxtOutput.Text = BuildOutputPath(dlg.FileName, Path.GetDirectoryName(dlg.FileName) ?? "");
            _ = InspectInputAsync(dlg.FileName);
        }
    }

    private void BrowseOutput_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog { Filter = "MKV Videos (*.mkv)|*.mkv", FileName = Path.GetFileName(TxtOutput.Text) };
        if (dlg.ShowDialog(this) == true) { TxtOutput.Text = dlg.FileName; RefreshPreview(); }
    }

    private void Inspect_Click(object sender, RoutedEventArgs e)
    {
        if (File.Exists(TxtInput.Text.Trim())) _ = InspectInputAsync(TxtInput.Text.Trim());
        else AppendLog("Input MKV file not found.");
    }

    private void InputPath_TextChanged(object sender, TextChangedEventArgs e)
    {
        RefreshPreview();
        if (!IsLoaded) return;
        _inputScanDebounce?.Stop();
        if (File.Exists(TxtInput.Text.Trim()))
            _inputScanDebounce?.Start();
    }

    private async Task<List<AudioStreamInfo>> ProbeAudioStreamsAsync(string inputPath)
    {
        var list = new List<AudioStreamInfo>();
        var ffprobeExe = ResolveToolPath("ffprobe.exe");
        if (!File.Exists(ffprobeExe)) return list;

        var psi = new ProcessStartInfo(ffprobeExe, $"-v quiet -print_format json -show_streams -select_streams a \"{inputPath}\"")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
        };
        using var proc = Process.Start(psi);
        if (proc == null) return list;
        var json = await proc.StandardOutput.ReadToEndAsync();
        await proc.WaitForExitAsync();
        if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(json)) return list;

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("streams", out var streams))
        {
            int idx = 0;
            foreach (var s in streams.EnumerateArray())
            {
                var codec = s.TryGetProperty("codec_name", out var c) ? (c.GetString() ?? "unknown").ToLowerInvariant() : "unknown";
                int ch = s.TryGetProperty("channels", out var cp) && cp.TryGetInt32(out var cv) ? cv : 2;
                var layout = s.TryGetProperty("channel_layout", out var lp) ? (lp.GetString() ?? "") : "";
                string lang = "und", title = "";
                if (s.TryGetProperty("tags", out var tags))
                {
                    if (tags.TryGetProperty("language", out var ltag)) lang = (ltag.GetString() ?? "und").ToLowerInvariant();
                    if (tags.TryGetProperty("title", out var ttag)) title = ttag.GetString() ?? "";
                }
                list.Add(new AudioStreamInfo(idx++, codec, ch, layout, lang, title));
            }
        }
        return list;
    }

    private static int ParseRationalScaled(string? rational, int scale)
    {
        if (string.IsNullOrWhiteSpace(rational)) return 0;
        var parts = rational.Split('/');
        if (parts.Length == 2 &&
            double.TryParse(parts[0], NumberStyles.Any, CultureInfo.InvariantCulture, out var num) &&
            double.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out var den) &&
            den != 0)
            return (int)Math.Round((num / den) * scale);
        return double.TryParse(rational, NumberStyles.Any, CultureInfo.InvariantCulture, out var v) ? (int)Math.Round(v * scale) : 0;
    }

    private async Task<VideoMetadataInfo> ProbeVideoMetadataAsync(string inputPath, CancellationToken ct = default)
    {
        var ffprobeExe = ResolveToolPath("ffprobe.exe");
        if (!File.Exists(ffprobeExe)) return new VideoMetadataInfo(false, false, false, false, "24000/1001", 0, null, null);

        var psi = new ProcessStartInfo(
            ffprobeExe,
            $"-v quiet -select_streams v:0 -show_format -show_streams -show_frames -read_intervals \"%+#1\" -print_format json \"{inputPath}\"")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
        };
        using var proc = Process.Start(psi);
        if (proc == null) return new VideoMetadataInfo(false, false, false, false, "24000/1001", 0, null, null);
        var json = await proc.StandardOutput.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(json)) return new VideoMetadataInfo(false, false, false, false, "24000/1001", 0, null, null);

        bool hasDv = json.Contains("DOVI configuration record", StringComparison.OrdinalIgnoreCase) ||
                     json.Contains("dovi_configuration_record", StringComparison.OrdinalIgnoreCase);
        bool hasHdr10Plus = json.Contains("SMPTE2094-40", StringComparison.OrdinalIgnoreCase) ||
                            json.Contains("hdr_dynamic_metadata_plus", StringComparison.OrdinalIgnoreCase);
        bool isHdr10 = json.Contains("smpte2084", StringComparison.OrdinalIgnoreCase);
        bool isHlg = json.Contains("arib-std-b67", StringComparison.OrdinalIgnoreCase);

        string fps = "24000/1001";
        double duration = 0;
        string? masterDisplay = null;
        string? maxCll = null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("format", out var fmt) &&
                fmt.TryGetProperty("duration", out var durEl) &&
                double.TryParse(durEl.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var d))
                duration = d;

            if (doc.RootElement.TryGetProperty("streams", out var streams) && streams.GetArrayLength() > 0)
            {
                var v = streams[0];
                if (v.TryGetProperty("r_frame_rate", out var rfr) && !string.IsNullOrWhiteSpace(rfr.GetString()))
                    fps = rfr.GetString()!;
            }

            if (doc.RootElement.TryGetProperty("frames", out var frames) && frames.GetArrayLength() > 0 &&
                frames[0].TryGetProperty("side_data_list", out var sideDataList))
            {
                foreach (var sd in sideDataList.EnumerateArray())
                {
                    var type = sd.TryGetProperty("side_data_type", out var t) ? (t.GetString() ?? "") : "";
                    if (type.Contains("Mastering display", StringComparison.OrdinalIgnoreCase))
                    {
                        int gx = ParseRationalScaled(sd.TryGetProperty("green_x", out var p1) ? p1.GetString() : null, 50000);
                        int gy = ParseRationalScaled(sd.TryGetProperty("green_y", out var p2) ? p2.GetString() : null, 50000);
                        int bx = ParseRationalScaled(sd.TryGetProperty("blue_x", out var p3) ? p3.GetString() : null, 50000);
                        int by = ParseRationalScaled(sd.TryGetProperty("blue_y", out var p4) ? p4.GetString() : null, 50000);
                        int rx = ParseRationalScaled(sd.TryGetProperty("red_x", out var p5) ? p5.GetString() : null, 50000);
                        int ry = ParseRationalScaled(sd.TryGetProperty("red_y", out var p6) ? p6.GetString() : null, 50000);
                        int wx = ParseRationalScaled(sd.TryGetProperty("white_point_x", out var p7) ? p7.GetString() : null, 50000);
                        int wy = ParseRationalScaled(sd.TryGetProperty("white_point_y", out var p8) ? p8.GetString() : null, 50000);
                        int maxL = ParseRationalScaled(sd.TryGetProperty("max_luminance", out var p9) ? p9.GetString() : null, 10000);
                        int minL = ParseRationalScaled(sd.TryGetProperty("min_luminance", out var p10) ? p10.GetString() : null, 10000);
                        if (gx > 0 && maxL > 0)
                            masterDisplay = $"G({gx},{gy})B({bx},{by})R({rx},{ry})WP({wx},{wy})L({maxL},{minL})";
                    }
                    else if (type.Contains("Content light level", StringComparison.OrdinalIgnoreCase))
                    {
                        int maxContent = sd.TryGetProperty("max_content", out var mc) && mc.TryGetInt32(out var mcv) ? mcv : 0;
                        int maxAvg = sd.TryGetProperty("max_average", out var ma) && ma.TryGetInt32(out var mav) ? mav : 0;
                        if (maxContent > 0 || maxAvg > 0)
                            maxCll = $"{maxContent},{maxAvg}";
                    }
                }
            }
        }
        catch { }

        return new VideoMetadataInfo(hasDv, hasHdr10Plus, isHdr10, isHlg, fps, duration, masterDisplay, maxCll);
    }

    private async Task InspectInputAsync(string inputPath)
    {
        AppendLog($"Inspecting: {inputPath}");
        _inspectedAudioStreams = await ProbeAudioStreamsAsync(inputPath);
        _inspectedVideoMeta = await ProbeVideoMetadataAsync(inputPath);
        PopulateAudioTracksFromStreams(_inspectedAudioStreams);

        var hdrTags = new List<string>();
        if (_inspectedVideoMeta.HasDolbyVision) hdrTags.Add("Dolby Vision");
        if (_inspectedVideoMeta.HasHdr10Plus) hdrTags.Add("HDR10+");
        if (_inspectedVideoMeta.IsHdr10) hdrTags.Add("HDR10");
        if (_inspectedVideoMeta.IsHlg) hdrTags.Add("HLG");
        var hdrLabel = hdrTags.Count > 0 ? string.Join(" + ", hdrTags) : "SDR";

        var audioSummary = _inspectedAudioStreams.Count == 0
            ? "No audio"
            : string.Join(" | ", _inspectedAudioStreams.Select(s => $"{s.Index + 1}. {s.CodecName.ToUpperInvariant()} {s.Channels}ch ({s.Language})"));

        var summary = $"Video: {hdrLabel} ({_inspectedVideoMeta.FrameRate} fps)  •  Audio: {audioSummary}";
        TxtMetaSummary.Text = summary;
        AppendLog(summary);
        RefreshPreview();
    }

    private void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshPreview();
    private void AnyControl_Changed(object sender, RoutedEventArgs e) => RefreshPreview();
    private void Decoder_Changed(object sender, SelectionChangedEventArgs e) => RefreshPreview();
    private void Encoder_Changed(object sender, SelectionChangedEventArgs e) => RefreshPreview();
    private void PresetSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TxtPresetLabel != null)
            TxtPresetLabel.Text = ((int)SldPreset.Value) switch { 0 => "Speed", 1 => "Balanced", _ => "Quality" };
        RefreshPreview();
    }

    private string ParseDecoder() => (CmbDecoder.SelectedItem as ComboBoxItem)?.Content?.ToString() switch
    {
        var s when s?.Contains("CPU") == true => "cpu",
        var s when s?.Contains("QSV") == true => "qsv",
        var s when s?.Contains("CUDA") == true => "cuda",
        var s when s?.Contains("D3D11VA") == true => "d3d11va",
        _ => "auto"
    };

    private string ParseEncoder() => (CmbEncoder.SelectedItem as ComboBoxItem)?.Content?.ToString() switch
    {
        var s when s?.Contains("NVENC") == true => "hevc_nvenc",
        var s when s?.Contains("x265") == true => "libx265",
        var s when s?.Contains("Copy") == true => "copy",
        _ => "hevc_qsv"
    };

    private string ParseDvAction() => (CmbDvAction.SelectedItem as ComboBoxItem)?.Content?.ToString() switch
    {
        var s when s?.Contains("P7", StringComparison.OrdinalIgnoreCase) == true => "convert_p8",
        var s when s?.Contains("Skip", StringComparison.OrdinalIgnoreCase) == true => "skip",
        _ => "extract"
    };

    private string ParseHdr10PlusAction() => (CmbHdr10PlusAction.SelectedItem as ComboBoxItem)?.Content?.ToString() switch
    {
        var s when s?.Contains("Skip", StringComparison.OrdinalIgnoreCase) == true => "skip",
        _ => "extract"
    };

    private string BuildVideoFilterChain(string decoder, string encoder, bool convertHlgToHdr10)
    {
        var filters = new List<string>();
        bool crossGpuQsvDecode = decoder == "qsv" && encoder != "hevc_qsv";
        bool crossGpuCudaDecode = decoder == "cuda" && encoder != "hevc_nvenc";
        bool needsCpuFrames = crossGpuQsvDecode || crossGpuCudaDecode ||
                              (convertHlgToHdr10 && (decoder == "qsv" || decoder == "cuda"));

        if (needsCpuFrames)
        {
            // Download hardware-decoded frames into system RAM for CPU filters (zscale) or cross-GPU encoding.
            filters.Add("hwdownload");
            filters.Add(convertHlgToHdr10 ? "format=p010le" : "format=nv12|p010le");
        }

        if (convertHlgToHdr10)
        {
            // Convert HLG (arib-std-b67) to HDR10 PQ (smpte2084) at 1000-nit BT.2100 reference peak luminance.
            filters.Add("zscale=tin=arib-std-b67:t=smpte2084:pin=bt2020:p=bt2020:min=bt2020nc:m=bt2020nc:npl=1000:r=tv");
        }

        var scaleText = (CmbScale.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "";
        if (scaleText.Contains('x'))
        {
            var parts = scaleText.Split('x');
            if (parts.Length == 2)
            {
                string w = parts[0], h = parts[1];
                if (!convertHlgToHdr10 && decoder == "cuda" && encoder == "hevc_nvenc")
                    filters.Add($"scale_cuda={w}:{h}");
                else if (!convertHlgToHdr10 && decoder == "qsv" && encoder == "hevc_qsv")
                    filters.Add($"scale_qsv=w={w}:h={h}");
                else
                    filters.Add($"scale={w}:{h}:flags=lanczos");
            }
        }

        return filters.Count > 0 ? $"-vf \"{string.Join(",", filters)}\"" : "";
    }

    private string BuildDecodePrefix(string decoder, string encoder)
    {
        var sb = new StringBuilder();
        if (decoder == "qsv")
        {
            if (encoder == "hevc_qsv")
                sb.Append("-init_hw_device qsv=hw -filter_hw_device hw -hwaccel qsv -hwaccel_output_format qsv ");
            else
                sb.Append("-init_hw_device qsv=qsv_dec -hwaccel qsv -hwaccel_device qsv_dec -hwaccel_output_format qsv ");
        }
        else if (decoder == "cuda")
        {
            if (encoder == "hevc_qsv")
                sb.Append("-init_hw_device qsv=hw -filter_hw_device hw -hwaccel cuda -hwaccel_output_format cuda ");
            else
                sb.Append("-hwaccel cuda -hwaccel_output_format cuda ");
        }
        else if (decoder == "d3d11va")
        {
            if (encoder == "hevc_qsv")
                sb.Append("-init_hw_device qsv=hw -filter_hw_device hw -hwaccel d3d11va ");
            else
                sb.Append("-hwaccel d3d11va ");
        }
        else if (encoder == "hevc_qsv")
        {
            sb.Append("-init_hw_device qsv=hw -filter_hw_device hw ");
        }
        return sb.ToString();
    }

    private string BuildVideoEncodeArgs(string decoder, string encoder, VideoMetadataInfo meta)
    {
        var br = string.IsNullOrWhiteSpace(TxtVideoBitrate.Text) ? "25000" : TxtVideoBitrate.Text.Trim();
        var profile = (CmbProfile.SelectedItem as ComboBoxItem)?.Content?.ToString();
        var level = (CmbLevel.SelectedItem as ComboBoxItem)?.Content?.ToString();
        var tune = (CmbTune.SelectedItem as ComboBoxItem)?.Content?.ToString();
        bool convertHlgToHdr10 = meta.IsHlg && ChkConvertHlgToHdr10?.IsChecked == true;
        var vf = BuildVideoFilterChain(decoder, encoder, convertHlgToHdr10);
        var advanced = TxtAdvancedOptions.Text.Trim();
        bool outputIsHdr10 = meta.IsHdr10 || meta.HasDolbyVision || meta.HasHdr10Plus || convertHlgToHdr10;
        bool outputIsHlg = meta.IsHlg && !convertHlgToHdr10;

        var sb = new StringBuilder();
        if (encoder == "hevc_qsv")
        {
            var preset = ((int)SldPreset.Value) switch { 0 => "veryfast", 1 => "medium", _ => "slow" };
            sb.Append($"-c:v hevc_qsv -preset {preset} -b:v {br}k");
            if (decoder != "qsv" || convertHlgToHdr10) sb.Append(" -pix_fmt p010le");
        }
        else if (encoder == "hevc_nvenc")
        {
            var preset = ((int)SldPreset.Value) switch { 0 => "p3", 1 => "p5", _ => "p7" };
            sb.Append($"-c:v hevc_nvenc -preset {preset} -b:v {br}k -rc vbr -spatial-aq 1");
            if (decoder != "cuda" || convertHlgToHdr10) sb.Append(" -pix_fmt p010le");
        }
        else
        {
            var preset = ((int)SldPreset.Value) switch { 0 => "fast", 1 => "medium", _ => "slow" };
            sb.Append($"-c:v libx265 -pix_fmt yuv420p10le -preset {preset} -b:v {br}k");
            if (tune is "Grain" or "Animation") sb.Append($" -tune {tune.ToLowerInvariant()}");

            if (outputIsHdr10)
            {
                var x265Params = new List<string>
                {
                    "hdr-opt=1",
                    "repeat-headers=1",
                    "colorprim=bt2020",
                    "transfer=smpte2084",
                    "colormatrix=bt2020nc"
                };
                var masterDisplay = !string.IsNullOrWhiteSpace(meta.MasterDisplayX265)
                    ? meta.MasterDisplayX265
                    : (convertHlgToHdr10 ? "G(8500,39850)B(6550,2300)R(35400,14600)WP(15635,16450)L(10000000,1)" : null);
                var maxCll = !string.IsNullOrWhiteSpace(meta.MaxCllX265)
                    ? meta.MaxCllX265
                    : (convertHlgToHdr10 ? "1000,400" : null);
                if (!string.IsNullOrWhiteSpace(masterDisplay))
                    x265Params.Add($"master-display={masterDisplay}");
                if (!string.IsNullOrWhiteSpace(maxCll))
                    x265Params.Add($"max-cll={maxCll}");
                sb.Append($" -x265-params \"{string.Join(":", x265Params)}\"");
            }
            else if (outputIsHlg)
            {
                sb.Append(" -x265-params \"repeat-headers=1:colorprim=bt2020:transfer=arib-std-b67:colormatrix=bt2020nc\"");
            }
        }

        if (profile == "main10") sb.Append(" -profile:v main10");
        if (level is "5.1" or "5.2") sb.Append($" -level:v {level}");
        if (outputIsHdr10) sb.Append(" -color_primaries bt2020 -color_trc smpte2084 -colorspace bt2020nc");
        else if (outputIsHlg) sb.Append(" -color_primaries bt2020 -color_trc arib-std-b67 -colorspace bt2020nc");
        if (!string.IsNullOrEmpty(vf)) sb.Append($" {vf}");
        if (!string.IsNullOrEmpty(advanced)) sb.Append($" {advanced}");

        return sb.ToString();
    }

    private void RefreshPreview()
    {
        if (TxtCommandPreview == null || CmbEncoder == null || CmbDecoder == null ||
            CmbDvAction == null || CmbHdr10PlusAction == null || CmbScale == null ||
            ChkCopySubs == null || ChkCopyChapters == null || TxtVideoBitrate == null)
            return;

        SaveSettings();
        var input = string.IsNullOrWhiteSpace(TxtInput.Text) ? "input.mkv" : TxtInput.Text;
        var output = string.IsNullOrWhiteSpace(TxtOutput.Text) ? "output.mkv" : TxtOutput.Text;
        var encoder = ParseEncoder();
        var decoder = ParseDecoder();
        var audioArgs = BuildConfiguredAudioArgs(0);
        var subsArgs = ChkCopySubs.IsChecked == true ? " -map 0:s? -c:s copy" : " -sn";
        var chapArgs = ChkCopyChapters.IsChecked == true ? " -map_chapters 0" : " -map_chapters -1";

        if (encoder == "copy")
        {
            TxtCommandPreview.Text = $"ffmpeg -i \"{input}\" -map 0:v:0 -c:v copy{audioArgs}{subsArgs}{chapArgs} \"{output}\"";
            return;
        }

        var sb = new StringBuilder();
        var dvAction = ParseDvAction();
        var hdr10PlusAction = ParseHdr10PlusAction();
        bool showDv = _inspectedVideoMeta.HasDolbyVision && dvAction != "skip";
        bool showHdr10Plus = _inspectedVideoMeta.HasHdr10Plus && hdr10PlusAction != "skip";

        if (showDv)
        {
            var mFlag = dvAction == "convert_p8" ? "-m 2 " : "";
            sb.AppendLine("# 1. Extract Dolby Vision RPU (piped from MKV, no raw video demux):");
            sb.AppendLine($"ffmpeg -i \"{input}\" -map 0:v:0 -c:v copy -bsf:v hevc_mp4toannexb -f hevc - | dovi_tool {mFlag}extract-rpu - -o RPU.bin");
        }
        if (showHdr10Plus)
        {
            sb.AppendLine("# 2. Extract HDR10+ metadata (piped from MKV, no raw video demux):");
            sb.AppendLine($"ffmpeg -i \"{input}\" -map 0:v:0 -c:v copy -bsf:v hevc_mp4toannexb -f hevc - | hdr10plus_tool extract - -o hdr10plus.json");
        }

        if (showDv || showHdr10Plus)
        {
            sb.AppendLine("# 3. Transcode video & audio straight from MKV:");
            sb.AppendLine($"ffmpeg {BuildDecodePrefix(decoder, encoder)}-i \"{input}\" -map 0:v:0 {BuildVideoEncodeArgs(decoder, encoder, _inspectedVideoMeta)} -f hevc video_enc.hevc -vn{audioArgs}{subsArgs}{chapArgs} tracks.mkv");
            sb.AppendLine($"# 4. Inject dynamic HDR metadata & mux to \"{output}\"");
        }
        else
        {
            sb.AppendLine($"ffmpeg {BuildDecodePrefix(decoder, encoder)}-i \"{input}\" -map 0:v:0 {BuildVideoEncodeArgs(decoder, encoder, _inspectedVideoMeta)}{audioArgs}{subsArgs}{chapArgs} \"{output}\"");
        }

        TxtCommandPreview.Text = sb.ToString();
    }

    private sealed record AppSettings(
        bool WatchFolderEnabled,
        string VideoBitrate,
        int Preset,
        string? Encoder = null,
        string? Decoder = null,
        string? DvAction = null,
        string? Hdr10PlusAction = null,
        bool? CopySubs = null,
        bool? CopyChapters = null,
        string? AdvancedOptions = null,
        string? OutputSuffix = null,
        bool? ConvertHlgToHdr10 = null);

    private void SaveSettings()
    {
        if (_loadingSettings || !IsLoaded) return;
        try
        {
            var settings = new AppSettings(
                ChkWatchFolder.IsChecked == true,
                TxtVideoBitrate.Text,
                (int)SldPreset.Value,
                (CmbEncoder.SelectedItem as ComboBoxItem)?.Content?.ToString(),
                (CmbDecoder.SelectedItem as ComboBoxItem)?.Content?.ToString(),
                (CmbDvAction.SelectedItem as ComboBoxItem)?.Content?.ToString(),
                (CmbHdr10PlusAction.SelectedItem as ComboBoxItem)?.Content?.ToString(),
                ChkCopySubs.IsChecked == true,
                ChkCopyChapters.IsChecked == true,
                TxtAdvancedOptions.Text,
                TxtOutputSuffix?.Text ?? "",
                ChkConvertHlgToHdr10?.IsChecked == true);
            File.WriteAllText(SettingsFilePath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    private void LoadSettings()
    {
        try
        {
            if (!File.Exists(SettingsFilePath)) return;
            var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsFilePath));
            if (s == null) return;
            ChkWatchFolder.IsChecked = s.WatchFolderEnabled;
            if (!string.IsNullOrWhiteSpace(s.VideoBitrate)) TxtVideoBitrate.Text = s.VideoBitrate;
            SldPreset.Value = Math.Clamp(s.Preset, 0, 2);
            if (!string.IsNullOrWhiteSpace(s.Encoder)) { SelectComboByText(CmbEncoder, s.Encoder); _userHasSavedEncoder = true; }
            if (!string.IsNullOrWhiteSpace(s.Decoder)) SelectComboByText(CmbDecoder, s.Decoder);
            if (!string.IsNullOrWhiteSpace(s.DvAction)) SelectComboByText(CmbDvAction, s.DvAction);
            if (!string.IsNullOrWhiteSpace(s.Hdr10PlusAction)) SelectComboByText(CmbHdr10PlusAction, s.Hdr10PlusAction);
            if (s.CopySubs.HasValue) ChkCopySubs.IsChecked = s.CopySubs.Value;
            if (s.CopyChapters.HasValue) ChkCopyChapters.IsChecked = s.CopyChapters.Value;
            if (s.AdvancedOptions != null) TxtAdvancedOptions.Text = s.AdvancedOptions;
            if (s.OutputSuffix != null && TxtOutputSuffix != null) TxtOutputSuffix.Text = s.OutputSuffix;
            if (s.ConvertHlgToHdr10.HasValue && ChkConvertHlgToHdr10 != null) ChkConvertHlgToHdr10.IsChecked = s.ConvertHlgToHdr10.Value;
        }
        catch { }
    }

    private static void SelectComboByText(ComboBox? cb, string? v)
    {
        if (cb == null || string.IsNullOrWhiteSpace(v)) return;
        foreach (var i in cb.Items.OfType<ComboBoxItem>())
            if (string.Equals(i.Content?.ToString(), v, StringComparison.OrdinalIgnoreCase))
            {
                cb.SelectedItem = i;
                return;
            }
    }

    private void InitializeWatchFolder()
    {
        Directory.CreateDirectory(SourceWatchDir);
        Directory.CreateDirectory(OutputWatchDir);
        TxtWatchPaths.Text = $"Source: {SourceWatchDir}  |  Output: {OutputWatchDir}";
        _watchTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _watchTimer.Tick += async (_, _) => await ProcessWatchQueueAsync();
        _watchTimer.Start();
        ConfigureWatcher(ChkWatchFolder.IsChecked == true);

        if (ChkWatchFolder.IsChecked == true)
            EnqueueExistingWatchFiles();
    }

    private void EnqueueExistingWatchFiles()
    {
        if (!Directory.Exists(SourceWatchDir)) return;
        var existing = Directory.GetFiles(SourceWatchDir, "*.mkv", SearchOption.AllDirectories)
            .Select(f => new FileInfo(f))
            .OrderBy(fi => fi.CreationTimeUtc)
            .ThenBy(fi => fi.LastWriteTimeUtc);

        foreach (var fi in existing)
            EnqueueWatchFile(fi.FullName, fi.CreationTimeUtc);
    }

    private void EnqueueWatchFile(string? path, DateTime? addedUtc = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (!path.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase)) return;

        var seq = Interlocked.Increment(ref _watchSequence);
        _watchPending.TryAdd(
            path,
            new WatchFileState(-1, DateTime.MinValue, false, null, addedUtc ?? DateTime.UtcNow, seq));
    }

    private void ConfigureWatcher(bool enabled)
    {
        _watcher?.Dispose();
        _watcher = null;
        if (!enabled) return;
        _watcher = new FileSystemWatcher(SourceWatchDir, "*.mkv")
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite,
            EnableRaisingEvents = true
        };
        _watcher.Created += (_, e) => EnqueueWatchFile(e.FullPath);
        _watcher.Renamed += (_, e) => EnqueueWatchFile(e.FullPath);
    }

    private static bool TryCheckFileUnlockedAndInfo(string path, out long length, out DateTime lastWriteUtc)
    {
        length = 0;
        lastWriteUtc = DateTime.MinValue;
        try
        {
            if (!File.Exists(path)) return false;
            var attrs = File.GetAttributes(path);
            var access = (attrs & FileAttributes.ReadOnly) != 0 ? FileAccess.Read : FileAccess.ReadWrite;
            using var fs = new FileStream(path, FileMode.Open, access, FileShare.None);
            length = fs.Length;
            lastWriteUtc = File.GetLastWriteTimeUtc(path);
            return length > 0;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task ProcessWatchQueueAsync()
    {
        // Strict one-file-at-a-time guard
        if (_watchRunning || _cts != null || ChkWatchFolder.IsChecked != true || _watchPending.IsEmpty) return;

        var ordered = _watchPending
            .ToArray()
            .OrderBy(kvp => kvp.Value.AddedUtc)
            .ThenBy(kvp => kvp.Value.Sequence)
            .ToList();

        string? readyFile = null;

        foreach (var kvp in ordered)
        {
            var path = kvp.Key;
            var state = kvp.Value;

            if (!File.Exists(path))
            {
                _watchPending.TryRemove(path, out _);
                continue;
            }

            if (!TryCheckFileUnlockedAndInfo(path, out var len, out var lastWrite))
            {
                if (!state.LoggedWaiting || state.ReadySinceUtc != null)
                {
                    _watchPending[path] = state with { Length = -1, LoggedWaiting = true, ReadySinceUtc = null };
                    AppendLog($"Watch folder: waiting for file to be free (in use / copying): {Path.GetFileName(path)}");
                }
                continue;
            }

            // Require file size & timestamp to stay unchanged while unlocked; reset 30s timer if modified
            if (state.Length != len || state.LastWriteUtc != lastWrite)
            {
                _watchPending[path] = state with { Length = len, LastWriteUtc = lastWrite, LoggedWaiting = true, ReadySinceUtc = null };
                if (!state.LoggedWaiting)
                    AppendLog($"Watch folder: verifying file finished copying: {Path.GetFileName(path)}");
                continue;
            }

            // File is unlocked and stable — start or check the 30-second cooldown timer
            if (state.ReadySinceUtc == null)
            {
                _watchPending[path] = state with { ReadySinceUtc = DateTime.UtcNow };
                AppendLog($"Watch folder: file is free, waiting 30s before starting: {Path.GetFileName(path)}");
                continue;
            }

            if ((DateTime.UtcNow - state.ReadySinceUtc.Value) < TimeSpan.FromSeconds(30))
                continue;

            // Pick the earliest file (by time added) that has finished its 30s wait
            if (readyFile == null && _watchPending.TryRemove(path, out _))
                readyFile = path;
        }

        if (readyFile == null) return;

        _watchRunning = true;
        try
        {
            AppendLog($"Watch folder: file is ready, starting job: {Path.GetFileName(readyFile)}");
            await InspectInputAsync(readyFile);
            var outPath = BuildOutputPath(readyFile, OutputWatchDir);
            if (await RunTranscodePipelineAsync(readyFile, outPath))
                try { File.Delete(readyFile); } catch { }
        }
        finally
        {
            _watchRunning = false;
        }
    }

    private void WatchFolder_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        SaveSettings();
        bool enabled = ChkWatchFolder.IsChecked == true;
        ConfigureWatcher(enabled);
        if (enabled)
            EnqueueExistingWatchFiles();
    }

    private async void ScanWatchNow_Click(object sender, RoutedEventArgs e)
    {
        EnqueueExistingWatchFiles();
        await ProcessWatchQueueAsync();
    }

    private void OpenSourceFolder_Click(object sender, RoutedEventArgs e) => Process.Start(new ProcessStartInfo("explorer.exe", SourceWatchDir) { UseShellExecute = true });
    private void OpenOutputFolder_Click(object sender, RoutedEventArgs e) => Process.Start(new ProcessStartInfo("explorer.exe", OutputWatchDir) { UseShellExecute = true });

    private async Task<bool> RunTranscodePipelineAsync(string input, string output)
    {
        await EnsureToolsAsync(true);
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        BtnStart.IsEnabled = false;
        BtnCancel.IsEnabled = true;
        SetOverallProgress(0);
        SetTranscodeProgress(0);

        var jobTempDir = Path.Combine(TempDir, $"job_{Guid.NewGuid():N}");
        Directory.CreateDirectory(jobTempDir);

        try
        {
            var ffmpegExe = ResolveToolPath("ffmpeg.exe");
            var doviExe = ResolveToolPath("dovi_tool.exe");
            var hdr10PlusExe = ResolveToolPath("hdr10plus_tool.exe");

            var encoder = ParseEncoder();
            var decoder = ParseDecoder();
            var dvAction = ParseDvAction();
            var hdr10PlusAction = ParseHdr10PlusAction();
            var audioArgs = BuildConfiguredAudioArgs(0);
            var subsArgs = ChkCopySubs.IsChecked == true ? " -map 0:s? -c:s copy" : " -sn";
            var chapArgs = ChkCopyChapters.IsChecked == true ? " -map_chapters 0" : " -map_chapters -1";

            if (encoder == "copy")
            {
                AppendLog("Video set to Copy — remuxing directly...");
                var copyArgs = $"-y -i \"{input}\" -map 0:v:0 -c:v copy{audioArgs}{subsArgs}{chapArgs} \"{output}\"";
                await RunToolAsync(ffmpegExe, copyArgs, ct);
                SetOverallProgress(100);
                AppendLog($"Done: {output}");
                return true;
            }

            // 1. Probe video HDR metadata, FPS, and duration
            AppendLog("Probing Dolby Vision, HDR10+, and stream metadata...");
            var meta = await ProbeVideoMetadataAsync(input, ct);
            bool doDv = meta.HasDolbyVision && dvAction != "skip";
            bool doHdr10Plus = meta.HasHdr10Plus && hdr10PlusAction != "skip";
            bool convertHlgToHdr10 = meta.IsHlg && ChkConvertHlgToHdr10?.IsChecked == true;
            AppendLog($"Detected: DV={meta.HasDolbyVision} (Action={dvAction}), HDR10+={meta.HasHdr10Plus} (Action={hdr10PlusAction}), HLG={meta.IsHlg} (ConvertToHDR10={convertHlgToHdr10}), FPS={meta.FrameRate}");
            if (convertHlgToHdr10)
                AppendLog("HLG source detected — converting HLG -> HDR10 (PQ 1000-nit) via zscale...");
            if ((doDv || doHdr10Plus) && !IsToolAvailable("mkvmerge.exe"))
            {
                await InstallMkvToolNixAsync();
                if (!IsToolAvailable("mkvmerge.exe"))
                    throw new FileNotFoundException("mkvmerge.exe (MKVToolNix) is required for Dolby Vision / HDR10+ muxing and could not be installed.");
            }
            SetOverallProgress(5);

            string? rpuPath = null;
            string? hdr10PlusJsonPath = null;

            // 2. Extract dynamic metadata via single-pass in-memory tee pipe (reads MKV once, no raw source video written to disk)
            var pipeHevcArgs = $"-v error -i \"{input}\" -map 0:v:0 -c:v copy -bsf:v hevc_mp4toannexb -f hevc -";
            var extractConsumers = new List<(string Exe, string Args)>();

            if (doDv)
            {
                rpuPath = Path.Combine(jobTempDir, "RPU.bin");
                var modeFlag = dvAction == "convert_p8" ? "-m 2 " : "";
                extractConsumers.Add((doviExe, $"{modeFlag}extract-rpu - -o \"{rpuPath}\""));
            }
            if (doHdr10Plus)
            {
                hdr10PlusJsonPath = Path.Combine(jobTempDir, "hdr10plus.json");
                extractConsumers.Add((hdr10PlusExe, $"extract - -o \"{hdr10PlusJsonPath}\""));
            }

            if (extractConsumers.Count > 0)
            {
                var labels = new List<string>();
                if (doDv) labels.Add("Dolby Vision RPU");
                if (doHdr10Plus) labels.Add("HDR10+");
                AppendLog($"Extracting {string.Join(" + ", labels)} in a single piped pass from MKV...");
                await RunTeePipedToolsAsync(ffmpegExe, pipeHevcArgs, extractConsumers, ct);
            }
            SetOverallProgress(20);

            // If no dynamic metadata to inject, transcode directly to output MKV
            if (rpuPath == null && hdr10PlusJsonPath == null)
            {
                AppendLog("No dynamic HDR metadata to inject — transcoding directly to output MKV...");
                var directArgs = $"-y {BuildDecodePrefix(decoder, encoder)}-i \"{input}\" -map 0:v:0 {BuildVideoEncodeArgs(decoder, encoder, meta)}{audioArgs}{subsArgs}{chapArgs} \"{output}\"";
                await RunToolAsync(ffmpegExe, directArgs, ct, meta.DurationSeconds, 20, 100, trackTranscodeProgress: true);
                SetTranscodeProgress(100);
                SetOverallProgress(100);
                AppendLog($"Done: {output}");
                return true;
            }

            // 3. Single-pass transcode straight from MKV into raw HEVC + tracks MKV
            var encodedHevc = Path.Combine(jobTempDir, "video_enc.hevc");
            var tempTracksMkv = Path.Combine(jobTempDir, "tracks.mkv");

            AppendLog($"Transcoding video (and audio) straight from MKV ({decoder} -> {encoder})...");
            var transcodeArgs =
                $"-y {BuildDecodePrefix(decoder, encoder)}-i \"{input}\" " +
                $"-map 0:v:0 {BuildVideoEncodeArgs(decoder, encoder, meta)} -f hevc \"{encodedHevc}\" " +
                $"-vn{audioArgs}{subsArgs}{chapArgs} \"{tempTracksMkv}\"";

            await RunToolAsync(ffmpegExe, transcodeArgs, ct, meta.DurationSeconds, 20, 80, trackTranscodeProgress: true);
            SetTranscodeProgress(100);
            SetOverallProgress(80);

            // 4. Inject dynamic metadata back into transcoded HEVC stream
            var currentHevc = encodedHevc;

            if (hdr10PlusJsonPath != null && File.Exists(hdr10PlusJsonPath))
            {
                var hevcWithHdr10Plus = Path.Combine(jobTempDir, "video_hdr10plus.hevc");
                AppendLog("Injecting HDR10+ metadata...");
                await RunToolAsync(hdr10PlusExe, $"inject -i \"{currentHevc}\" -j \"{hdr10PlusJsonPath}\" -o \"{hevcWithHdr10Plus}\"", ct);
                currentHevc = hevcWithHdr10Plus;
            }
            SetOverallProgress(88);

            if (rpuPath != null && File.Exists(rpuPath))
            {
                var hevcWithDv = Path.Combine(jobTempDir, "video_dv.hevc");
                AppendLog("Injecting Dolby Vision RPU...");
                await RunToolAsync(doviExe, $"inject-rpu -i \"{currentHevc}\" --rpu-in \"{rpuPath}\" -o \"{hevcWithDv}\"", ct);
                currentHevc = hevcWithDv;
            }
            SetOverallProgress(94);

            // 5. Force mkvmerge.exe for compliant, stutter-free Dolby Vision / HDR10+ MKV muxing
            if (!IsToolAvailable("mkvmerge.exe"))
                await InstallMkvToolNixAsync();

            var mkvmergeExe = ResolveToolPath("mkvmerge.exe");
            if (!File.Exists(mkvmergeExe))
                throw new FileNotFoundException("mkvmerge.exe (MKVToolNix) is required for Dolby Vision / HDR10+ muxing and could not be found or installed.");

            AppendLog("Muxing final MKV with mkvmerge...");
            await RunToolAsync(mkvmergeExe, $"-o \"{output}\" --default-duration 0:{meta.FrameRate}p \"{currentHevc}\" \"{tempTracksMkv}\"", ct);

            SetOverallProgress(100);
            AppendLog($"Done: {output}");
            return true;
        }
        catch (OperationCanceledException)
        {
            AppendLog("Canceled by user.");
            return false;
        }
        catch (Exception ex)
        {
            AppendLog($"Error: {ex.Message}");
            return false;
        }
        finally
        {
            try { if (Directory.Exists(jobTempDir)) Directory.Delete(jobTempDir, true); } catch { }
            BtnStart.IsEnabled = true;
            BtnCancel.IsEnabled = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (!File.Exists(TxtInput.Text)) { AppendLog("Input MKV does not exist."); return; }
        await RunTranscodePipelineAsync(TxtInput.Text, string.IsNullOrWhiteSpace(TxtOutput.Text) ? BuildOutputPath(TxtInput.Text, Path.GetDirectoryName(TxtInput.Text) ?? "") : TxtOutput.Text);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    private async Task RunTeePipedToolsAsync(
        string producerExe, string producerArgs,
        IReadOnlyList<(string Exe, string Args)> consumers,
        CancellationToken ct)
    {
        AppendFfmpegLog($"$ {Path.GetFileName(producerExe)} {producerArgs}");
        foreach (var (cExe, cArgs) in consumers)
            AppendFfmpegLog($"  | {Path.GetFileName(cExe)} {cArgs}");

        var prodPsi = new ProcessStartInfo(producerExe, producerArgs)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
        };
        using var prod = Process.Start(prodPsi) ?? throw new InvalidOperationException($"Failed to start {producerExe}");

        var consProcs = new List<(string Name, Process Proc, Task<string> OutTask, Task<string> ErrTask)>();
        try
        {
            foreach (var (exe, args) in consumers)
            {
                var cPsi = new ProcessStartInfo(exe, args)
                {
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
                };
                var p = Process.Start(cPsi) ?? throw new InvalidOperationException($"Failed to start {exe}");
                consProcs.Add((Path.GetFileName(exe), p, p.StandardOutput.ReadToEndAsync(ct), p.StandardError.ReadToEndAsync(ct)));
            }

            using var reg = ct.Register(() =>
            {
                try { if (!prod.HasExited) prod.Kill(true); } catch { }
                foreach (var c in consProcs) try { if (!c.Proc.HasExited) c.Proc.Kill(true); } catch { }
            });

            var prodErrTask = prod.StandardError.ReadToEndAsync(ct);

            var pipeTask = Task.Run(async () =>
            {
                var buffer = new byte[1024 * 256];
                try
                {
                    int read;
                    while ((read = await prod.StandardOutput.BaseStream.ReadAsync(buffer, ct)) > 0)
                    {
                        if (consProcs.Count == 1)
                        {
                            await consProcs[0].Proc.StandardInput.BaseStream.WriteAsync(buffer.AsMemory(0, read), ct);
                        }
                        else
                        {
                            var writes = consProcs.Select(c => c.Proc.StandardInput.BaseStream.WriteAsync(buffer.AsMemory(0, read), ct).AsTask());
                            await Task.WhenAll(writes);
                        }
                    }
                }
                finally
                {
                    foreach (var c in consProcs) try { c.Proc.StandardInput.Close(); } catch { }
                }
            }, ct);

            var waitTasks = new List<Task> { pipeTask, prod.WaitForExitAsync(ct) };
            waitTasks.AddRange(consProcs.Select(c => c.Proc.WaitForExitAsync(ct)));
            await Task.WhenAll(waitTasks);

            var prodErr = await prodErrTask;
            if (prod.ExitCode != 0)
                throw new InvalidOperationException($"{Path.GetFileName(producerExe)} failed ({prod.ExitCode}): {prodErr.Trim()}");

            foreach (var c in consProcs)
            {
                _ = await c.OutTask;
                var cErr = await c.ErrTask;
                if (c.Proc.ExitCode != 0)
                    throw new InvalidOperationException($"{c.Name} failed ({c.Proc.ExitCode}): {cErr.Trim()}");
            }
        }
        finally
        {
            foreach (var c in consProcs) c.Proc.Dispose();
        }
    }

    private async Task RunToolAsync(
        string fileName, string arguments, CancellationToken ct,
        double totalDurationSeconds = 0, double progressStart = 0, double progressEnd = 0,
        bool trackTranscodeProgress = false)
    {
        var toolName = Path.GetFileName(fileName);
        AppendFfmpegLog($"$ {toolName} {arguments}");

        var psi = new ProcessStartInfo(fileName, arguments)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {fileName}");
        using var reg = ct.Register(() => { try { if (!proc.HasExited) proc.Kill(true); } catch { } });

        var errTail = new Queue<string>();
        var outTask = Task.Run(async () =>
        {
            string? line;
            while ((line = await proc.StandardOutput.ReadLineAsync(ct)) != null)
            {
                if (!string.IsNullOrWhiteSpace(line))
                    AppendFfmpegLog(line);
            }
        }, ct);

        var errTask = Task.Run(async () =>
        {
            string? line;
            while ((line = await proc.StandardError.ReadLineAsync(ct)) != null)
            {
                if (!string.IsNullOrWhiteSpace(line))
                    AppendFfmpegLog(line);

                errTail.Enqueue(line);
                if (errTail.Count > 15) errTail.Dequeue();

                if (totalDurationSeconds > 0 && (trackTranscodeProgress || progressEnd > progressStart))
                {
                    var m = FfmpegTimeRegex.Match(line);
                    if (m.Success)
                    {
                        var secs = int.Parse(m.Groups[1].Value) * 3600 +
                                   int.Parse(m.Groups[2].Value) * 60 +
                                   double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
                        var pct = Math.Clamp(secs / totalDurationSeconds, 0, 1);
                        if (trackTranscodeProgress)
                            SetTranscodeProgress(pct * 100.0);
                        if (progressEnd > progressStart)
                            SetOverallProgress(progressStart + pct * (progressEnd - progressStart));
                    }
                }
            }
        }, ct);

        await Task.WhenAll(outTask, errTask, proc.WaitForExitAsync(ct));
        FlushFfmpegLog();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"{toolName} exited with {proc.ExitCode}: {string.Join(" | ", errTail)}");
    }

    private void AppendFfmpegLog(string line)
    {
        _ffmpegLogQueue.Enqueue($"{DateTime.Now:HH:mm:ss}  {line}");
    }

    private void FlushFfmpegLog()
    {
        if (TxtFfmpegLog == null || _ffmpegLogQueue.IsEmpty) return;
        var sb = new StringBuilder();
        while (_ffmpegLogQueue.TryDequeue(out var line))
            sb.AppendLine(line);
        if (sb.Length == 0) return;

        if (!Dispatcher.CheckAccess())
        {
            var text = sb.ToString();
            Dispatcher.InvokeAsync(() => AppendToFfmpegTextBox(text));
            return;
        }
        AppendToFfmpegTextBox(sb.ToString());
    }

    private void AppendToFfmpegTextBox(string text)
    {
        if (TxtFfmpegLog == null) return;
        const int maxChars = 200_000;
        if (TxtFfmpegLog.Text.Length + text.Length > maxChars)
        {
            var keep = TxtFfmpegLog.Text.Length > maxChars / 2
                ? TxtFfmpegLog.Text[^(maxChars / 2)..]
                : TxtFfmpegLog.Text;
            TxtFfmpegLog.Text = keep + text;
        }
        else
        {
            TxtFfmpegLog.AppendText(text);
        }

        if (ChkFfmpegAutoScroll?.IsChecked == true)
            TxtFfmpegLog.ScrollToEnd();
    }

    private void ClearFfmpegLog_Click(object sender, RoutedEventArgs e)
    {
        while (_ffmpegLogQueue.TryDequeue(out _)) { }
        TxtFfmpegLog?.Clear();
    }

    private void CopyFfmpegLog_Click(object sender, RoutedEventArgs e)
    {
        if (TxtFfmpegLog != null && !string.IsNullOrEmpty(TxtFfmpegLog.Text))
            Clipboard.SetText(TxtFfmpegLog.Text);
    }

    private void SetOverallProgress(double value)
    {
        var v = Math.Clamp(value, 0, 100);
        Dispatcher.InvokeAsync(() =>
        {
            PrgOverall.Value = v;
            if (TxtOverallPercent != null) TxtOverallPercent.Text = $"{v:0}%";
        });
    }

    private void SetTranscodeProgress(double value)
    {
        var v = Math.Clamp(value, 0, 100);
        Dispatcher.InvokeAsync(() =>
        {
            PrgTranscode.Value = v;
            if (TxtTranscodePercent != null) TxtTranscodePercent.Text = $"{v:0.0}%";
        });
    }

    private void AppendLog(string msg)
    {
        Dispatcher.Invoke(() =>
        {
            TxtLog.AppendText($"{DateTime.Now:HH:mm:ss}  {msg}{Environment.NewLine}");
            TxtLog.ScrollToEnd();
            TxtStatus.Text = msg;
        });
    }
}
