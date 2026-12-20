using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using RaceLens.Core;
using RaceLens.Vision;
using RaceLens.WebRTC;
using Windows.Graphics;
using Windows.UI;

namespace RaceLens.App;

public sealed partial class MainWindow : Window
{
    private const int MaxBufferBytes = 1920 * 1080 * 4;
    private const int VisionIntervalMs = 100;

    private readonly WebRtcReceiver _receiver = new();
    private readonly BoardAnalyzer _analyzer = new();
    private readonly object _analyzerGate = new();
    private readonly List<RaceRecord> _records = new();

    private readonly byte[] _uiBuffer = new byte[MaxBufferBytes];
    private readonly byte[] _visionBuffer = new byte[MaxBufferBytes];
    private readonly byte[] _calibrationBuffer = new byte[MaxBufferBytes];

    private WriteableBitmap? _bitmap;
    private int _bitmapWidth;
    private int _bitmapHeight;

    private DispatcherQueueTimer? _uiTimer;
    private CancellationTokenSource? _visionCts;
    private Task? _visionTask;

    private RacePhase _phase = RacePhase.Idle;
    private long _startTimestamp;
    private TimeSpan _elapsed;
    private string _serverUrl = "";
    private string? _visionError;

    // 题库：选了关就出题、等摆好再开表
    private LevelLibrary _library = LevelLibrary.Empty;
    private int _levelIndex;
    private bool _useLibrary = true;
    private int _armStreak;
    private const int ArmConfirmFrames = 3;

    private BoardSnapshot? _snapshot;
    private bool _hasSignal;
    private long _lastFrameSeq;
    private int _frameCountInWindow;
    private long _fpsWindowStart;
    private double _fps;

    private sealed record RaceRecord(int Index, TimeSpan Duration, DateTime At);

    public MainWindow()
    {
        StartupLog.Write("ctor begin");
        InitializeComponent();
        StartupLog.Write("ctor xaml ok");

        Title = "华容镜 RaceLens";
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarDragRegion);
        try
        {
            SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
        }
        catch (Exception ex)
        {
            StartupLog.Write("mica failed: " + ex.Message);
        }

        CenterWindow(1600, 900);
        StartupLog.Write("ctor window props ok");

        LoadRecords();
        RebuildRecordList();
        UpdateTimerText();

        LibraryToggle.IsOn = true;
        _useLibrary = true;
        UpdateLevelUi();

        _receiver.Frames.StateChanged += OnSourceStateChanged;

        _uiTimer = DispatcherQueue.CreateTimer();
        _uiTimer.Interval = TimeSpan.FromMilliseconds(33);
        _uiTimer.Tick += OnUiTick;
        _uiTimer.Start();

        Closed += OnClosed;
        StartupLog.Write("ctor end, starting init");
        _ = InitializeAsync();
    }

    private void CenterWindow(int width, int height)
    {
        try
        {
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
            int w = Math.Min(width, area.Width - 60);
            int h = Math.Min(height, area.Height - 60);
            AppWindow.MoveAndResize(new RectInt32(
                area.X + (area.Width - w) / 2,
                area.Y + (area.Height - h) / 2,
                w, h));
        }
        catch
        {
            AppWindow.Resize(new SizeInt32(width, height));
        }
    }

    private static void Log(string message)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RaceLens");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "startup.log"), DateTime.Now.ToString("O") + " " + message + Environment.NewLine);
        }
        catch
        {
        }
    }

    /// <summary>
    /// 嵌入播放页接收手机的视频轨。画面由浏览器解码（手机端用硬件编码），
    /// 桌面端不碰 H.264，也不给 OBS 添麻烦：整个窗口是 DirectComposition，WGC 能抓。
    /// </summary>
    private async Task EnsureWatchViewAsync()
    {
        try
        {
            string dataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "RaceLens", "WebView2");
            Directory.CreateDirectory(dataDir);

            var options = new CoreWebView2EnvironmentOptions();
            var env = await CoreWebView2Environment.CreateWithOptionsAsync(null, dataDir, options);
            await WatchView.EnsureCoreWebView2Async(env);

            // 本地是自签证书，播放页只在内嵌视图里用，直接放行
            WatchView.CoreWebView2.ServerCertificateErrorDetected += (_, e) =>
                e.Action = CoreWebView2ServerCertificateErrorAction.AlwaysAllow;

            WatchView.Source = new Uri($"https://localhost:{_receiver.Port}/watch.html");
            Log("watch view ready");
        }
        catch (Exception ex)
        {
            // 嵌入式播放不可用时退回识别预览，功能不至于全废
            Log("watch view failed: " + ex.GetType().Name + " " + ex.Message);
            try { WatchView.Visibility = Visibility.Collapsed; } catch { }
            PreviewImage.Visibility = Visibility.Visible;
        }
    }

    private async Task InitializeAsync()
    {
        string wwwRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        Exception? last = null;

        string levelPath = Path.Combine(AppContext.BaseDirectory, "levels.csv");
        _library = LevelLibrary.Load(levelPath);
        Log($"levels={_library.Count} path={levelPath}");

        // 手机一请求页面就冒个泡：用来区分"网络没通"和"页面通了但推流没起来"
        _receiver.PageServed += path =>
        {
            DispatcherQueue.TryEnqueue(() => HintText.Text = "手机已打开页面 " + path);
        };

        Log("init start wwwroot=" + wwwRoot + " exists=" + Directory.Exists(wwwRoot));

        for (int port = 8080; port <= 8090; port++)
        {
            try
            {
                // 手机输 http://ip:8080 也能用：明文端口只做跳转，真正服务在 https 上。
                _serverUrl = await _receiver.StartAsync(wwwRoot, httpsPort: port + 363, httpPort: port);
                Log("listening " + _serverUrl);
                break;
            }
            catch (Exception ex)
            {
                last = ex;
                Log("port " + port + " failed: " + ex.GetType().Name + " " + ex.Message);
            }
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (string.IsNullOrEmpty(_serverUrl))
            {
                HintText.Text = "端口 8080-8090 均被占用，无法开启推流服务";
                NoSignalHint.Text = "推流服务未启动";
                ApplySourceState(VideoSourceState.Error);
                return;
            }

            // 双网卡时两个地址都摆出来，手机在哪张网卡上就开哪个
            string display = _receiver.LocalAddresses.Count > 1
                ? string.Join("\n", _receiver.LocalAddresses.Select(a => $"https://{a}:{_receiver.Port}/"))
                : _serverUrl;

            NoSignalHint.Text = display;
            HintText.Text = display.Replace("\n", "   ");
            ApplySourceState(VideoSourceState.Idle);
            UpdateLevelUi();
        });

        if (!string.IsNullOrEmpty(_serverUrl))
        {
            _visionCts = new CancellationTokenSource();
            _visionTask = Task.Run(() => VisionLoop(_visionCts.Token));
            await EnsureWatchViewAsync();
        }
        else if (last is not null)
        {
            Log("all ports failed: " + last);
        }
    }

    // ---------- 界面刷新 ----------

    private void OnUiTick(DispatcherQueueTimer sender, object args)
    {
        UpdateFrame();
        UpdateTimerText();
        UpdateTelemetry();
        UpdateBoardReadout();
    }

    private void UpdateFrame()
    {
        var frames = _receiver.Frames;

        // 画面刷新只是"看"，不能把帧从识别线程嘴里抢走，否则识别会被饿到 1Hz。
        long latest = frames.LatestSequence;
        if (latest == _lastUiSequence) return;
        if (!frames.TryCopyLatest(_uiBuffer.AsSpan(), out var meta, ignoreConsumed: true)) return;
        _lastUiSequence = meta.Sequence;

        EnsureBitmap(meta.Width, meta.Height);

        WindowsRuntimeBufferExtensions.CopyTo(_uiBuffer, 0, _bitmap!.PixelBuffer, 0u, meta.ByteCount);
        _bitmap.Invalidate();

        if (!_hasSignal)
        {
            _hasSignal = true;
            NoSignalPanel.Visibility = Visibility.Collapsed;
            TelemetryPanel.Visibility = Visibility.Visible;
            ApplySourceState(VideoSourceState.Streaming);
        }

        if (meta.Sequence != _lastFrameSeq)
        {
            _lastFrameSeq = meta.Sequence;
            _frameCountInWindow++;
        }

        _lastWidth = meta.Width;
        _lastHeight = meta.Height;
    }

    private int _lastWidth;
    private int _lastHeight;

    private void EnsureBitmap(int width, int height)
    {
        if (_bitmap is not null && _bitmapWidth == width && _bitmapHeight == height) return;

        _bitmapWidth = width;
        _bitmapHeight = height;
        _bitmap = new WriteableBitmap(width, height);
        PreviewImage.Source = _bitmap;
    }

    private void UpdateTimerText()
    {
        TimerText.Text = FormatDuration(ElapsedNow());
    }

    /// <summary>当前成绩：已结算的片段 + 正在跑的这一段。暂停时只算已结算部分。</summary>
    private TimeSpan ElapsedNow() =>
        _phase == RacePhase.Running ? _elapsed + Stopwatch.GetElapsedTime(_startTimestamp) : _elapsed;

    private static string FormatDuration(TimeSpan ts)
    {
        if (ts < TimeSpan.Zero) ts = TimeSpan.Zero;

        int minutes = (int)ts.TotalMinutes;
        return string.Create(CultureInfo.InvariantCulture, $"{minutes:00}:{ts.Seconds:00}.{ts.Milliseconds / 10:00}");
    }

    private void UpdateTelemetry()
    {
        long now = Stopwatch.GetTimestamp();
        double sinceStart = (now - _fpsWindowStart) / (double)Stopwatch.Frequency;

        if (sinceStart >= 0.5)
        {
            _fps = _frameCountInWindow / sinceStart;
            _frameCountInWindow = 0;
            _fpsWindowStart = now;
        }

        if (!_hasSignal)
        {
            TelemetryText.Text = "—";
            return;
        }

        double analysis = 0;
        var snap = _snapshot;
        if (snap is not null) analysis = _analyzer.LastDurationMs;

        TelemetryText.Text = string.Create(CultureInfo.InvariantCulture,
            $"{_lastWidth}×{_lastHeight}  {_fps:0.0} fps  {analysis:0} ms");
    }

    private void UpdateBoardReadout()
    {
        CalibText.Text = _analyzer.IsCalibrated ? "已标定" : "未标定";

        var snap = _snapshot;
        if (snap is null)
        {
            BoardText.Text = "—";
            ExitText.Text = "—";
            VisionText.Text = "—";
            return;
        }

        BoardText.Text = string.Create(CultureInfo.InvariantCulture, $"{snap.ValidCellCount}/20");

        // 没标定空盘之前，明暗基准不可信，出口占位也就不可信——不要给用户一个看起来权威的错值。
        ExitText.Text = !_analyzer.IsCalibrated ? "—" : snap.ExitOccupied ? "已占" : "空";
        ExitText.Foreground = new SolidColorBrush(
            snap.ExitOccupied ? Color.FromArgb(255, 76, 187, 108) : Color.FromArgb(255, 200, 200, 200));

        VisionText.Text = _visionError is null
            ? string.Create(CultureInfo.InvariantCulture, $"{_analyzer.LastDurationMs:0} ms")
            : "错误";

        CalibText.Text = _analyzer.IsCalibrated ? "已标定" : "未标定";
    }

    private void ApplySourceState(VideoSourceState state)
    {
        (StatusText.Text, StatusDot.Fill) = state switch
        {
            VideoSourceState.Idle => ("待连接", new SolidColorBrush(Color.FromArgb(255, 110, 110, 110))),
            VideoSourceState.Connecting => ("握手中", new SolidColorBrush(Color.FromArgb(255, 214, 168, 62))),
            VideoSourceState.Streaming => ("已连接", new SolidColorBrush(Color.FromArgb(255, 76, 187, 108))),
            VideoSourceState.Disconnected => ("已断开", new SolidColorBrush(Color.FromArgb(255, 200, 86, 76))),
            VideoSourceState.Error => ("错误", new SolidColorBrush(Color.FromArgb(255, 200, 86, 76))),
            _ => ("未知", new SolidColorBrush(Color.FromArgb(255, 110, 110, 110))),
        };

        if (state is VideoSourceState.Disconnected or VideoSourceState.Error)
        {
            _hasSignal = false;
            if (_phase != RacePhase.Stopped) _snapshot = null;

            NoSignalPanel.Visibility = Visibility.Visible;
            TelemetryPanel.Visibility = Visibility.Collapsed;
            UpdateBoardReadout();
            NoSignalHint.Text = _receiver.LastError ?? "相机连接断开，请检查同一局域网";
            HintText.Text = _receiver.LastError ?? "";
        }
    }

    private void OnSourceStateChanged(VideoSourceState state)
    {
        DispatcherQueue.TryEnqueue(() => ApplySourceState(state));
    }

    // ---------- 识别线程 ----------

    private long _lastUiSequence = -1;
    private int _visionFrameCount;
    private int _visionAnalyzed;
    private int _visionAttempts;
    private int _visionLoopCount;
    private long _visionStart;

    private void VisionLoop(CancellationToken token)
    {
        _visionStart = Stopwatch.GetTimestamp();

        while (!token.IsCancellationRequested)
        {
            try
            {
                _visionAttempts++;
                if (++_visionLoopCount % 1000 == 0)
                {
                    var el = Stopwatch.GetElapsedTime(_visionStart);
                    StartupLog.Write($"loop attempts={_visionAttempts} analyzed={_visionAnalyzed} in {el.TotalSeconds:0.0}s latest={_receiver.Frames.LatestSequence}");
                }

                if (_receiver.Frames.TryCopyLatest(_visionBuffer.AsSpan(), out var meta))
                {
                    BoardSnapshot? snap;
                    lock (_analyzerGate)
                    {
                        snap = _analyzer.Analyze(_visionBuffer.AsSpan(0, meta.ByteCount), meta);
                    }

                    if (snap is not null)
                    {
                        _snapshot = snap;
                        _visionAnalyzed++;

                        // 等摆盘：连续几帧和题目一致就开表
                        if (_phase == RacePhase.Arming)
                        {
                            if (LevelMatches(snap))
                            {
                                if (Interlocked.Increment(ref _armStreak) >= ArmConfirmFrames)
                                {
                                    Interlocked.Exchange(ref _armStreak, 0);
                                    DispatcherQueue.TryEnqueue(() =>
                                    {
                                        if (_phase == RacePhase.Arming) BeginTiming();
                                    });
                                }
                            }
                            else
                            {
                                Interlocked.Exchange(ref _armStreak, 0);
                            }
                        }

                        if (++_visionFrameCount % 100 == 0)
                        {
                            var elapsed = Stopwatch.GetElapsedTime(_visionStart);
                            StartupLog.Write($"vision frames={_visionAnalyzed} in {elapsed.TotalSeconds:0.0}s rate={_visionAnalyzed / elapsed.TotalSeconds:0.0}/s last={_analyzer.LastDurationMs:0}ms seq={snap.FrameSequence} valid={snap.ValidCellCount} exit={snap.ExitOccupied} streak={_analyzer.SolvedStreak}");
                        }
                        if (snap.Solved && _phase == RacePhase.Running)
                        {
                            StartupLog.Write($"solved -> stop seq={snap.FrameSequence}");
                            DispatcherQueue.TryEnqueue(StopRace);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _visionError = ex.Message;
            }

            Thread.Sleep(VisionIntervalMs);
        }
    }

    // ---------- 计时流程 ----------

    private void StartRace()
    {
        if (_phase == RacePhase.Running) return;

        var snap = _snapshot;
        if (snap is null)
        {
            WarnInvalid("没有画面，先连接手机");
            return;
        }
        if (!snap.Calibrated)
        {
            WarnInvalid("没有空盘基准，空格和有块分不开。先摆空盘点「标定空盘」");
            return;
        }

        // 选题库：先出题，盘面按图摆好再自动开表（此时盘面通常还是空的，不做合规检查）。
        var level = _useLibrary ? _library.Get(_levelIndex) : null;
        if (level is not null)
        {
            _elapsed = TimeSpan.Zero;
            _armStreak = 0;
            _phase = RacePhase.Arming;
            PhaseText.Text = "摆盘";
            StartButton.Content = "手动开始";
            StartButton.IsEnabled = true;
            StartButton.Opacity = 0.9;
            PauseButton.IsEnabled = false;
            EndButton.IsEnabled = false;
            HintText.Text = $"第 {level.Index} 关：按左边的图摆好，识别到就自动开始；也可以再点一次「手动开始」";
            UpdateTimerText();
            return;
        }

        // 自由摆：摆错了不开表，用系统提示音提醒。
        if (snap.ValidCellCount < 18)
        {
            WarnInvalid($"只认出 {snap.ValidCellCount}/20 个格子，把手机镜头调稳，或重新标定空盘");
            return;
        }
        var check = BoardValidity.Check(snap.Cells);
        if (!check.Ok)
        {
            WarnInvalid(check.Reason);
            return;
        }

        BeginTiming();
    }

    /// <summary>真正开始走表。</summary>
    private void BeginTiming()
    {
        lock (_analyzerGate)
        {
            _analyzer.Reset();
        }

        _snapshot = null;
        _elapsed = TimeSpan.Zero;
        _startTimestamp = Stopwatch.GetTimestamp();
        _phase = RacePhase.Running;
        PhaseText.Text = "计时中";
        StartButton.Content = "开始计时";
        StartButton.IsEnabled = false;
        StartButton.Opacity = 0.5;
        PauseButton.Content = "暂停";
        PauseButton.IsEnabled = true;
        EndButton.IsEnabled = true;
        HintText.Text = _useLibrary && _library.Count > 0
            ? $"第 {_library.Get(_levelIndex)?.Index} 关 计时中"
            : "";
        UpdateTimerText();
    }

    /// <summary>开局不合规：响一声 + 在底部写原因，不启动计时。</summary>
    private void WarnInvalid(string reason)
    {
        HintText.Text = reason;
        PhaseText.Text = "未开始";
        try { MessageBeep(0x00000030); } catch { }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool MessageBeep(uint uType);

    private void StopRace()
    {
        if (_phase is not (RacePhase.Running or RacePhase.Paused)) return;
        FinishRace("已完成");
    }

    /// <summary>结算本关并写一条记录。</summary>
    private void FinishRace(string phaseLabel)
    {
        _elapsed = ElapsedNow();
        _phase = RacePhase.Stopped;
        PhaseText.Text = phaseLabel;
        StartButton.Content = "开始计时";
        StartButton.IsEnabled = true;
        StartButton.Opacity = 0.9;
        PauseButton.Content = "暂停";
        PauseButton.IsEnabled = false;
        EndButton.IsEnabled = false;
        HintText.Text = $"{FormatDuration(_elapsed)} 已记录";
        UpdateTimerText();

        _records.Add(new RaceRecord(_records.Count + 1, _elapsed, DateTime.Now));
        RebuildRecordList();
        SaveRecords();
    }

    /// <summary>暂停/继续。暂停的这段时间不计入成绩。</summary>
    private void TogglePause()
    {
        if (_phase == RacePhase.Running)
        {
            _elapsed = ElapsedNow();
            _phase = RacePhase.Paused;
            PhaseText.Text = "已暂停";
            PauseButton.Content = "继续";
            UpdateTimerText();
        }
        else if (_phase == RacePhase.Paused)
        {
            _startTimestamp = Stopwatch.GetTimestamp();
            _phase = RacePhase.Running;
            PhaseText.Text = "计时中";
            PauseButton.Content = "暂停";
            UpdateTimerText();
        }
    }

    /// <summary>「结束本关」：走表中则结算；还在等摆盘则直接回待机。</summary>
    private void EndRace()
    {
        if (_phase == RacePhase.Arming)
        {
            ResetRace();
            return;
        }

        if (_phase is not (RacePhase.Running or RacePhase.Paused)) return;
        FinishRace("已结束");
    }

    private void ResetRace()
    {
        _phase = RacePhase.Idle;
        _elapsed = TimeSpan.Zero;
        _armStreak = 0;
        PhaseText.Text = "待机";
        StartButton.Content = "开始计时";
        StartButton.IsEnabled = true;
        StartButton.Opacity = 0.9;
        PauseButton.Content = "暂停";
        PauseButton.IsEnabled = false;
        EndButton.IsEnabled = false;
        HintText.Text = "";

        lock (_analyzerGate)
        {
            _analyzer.Reset();
        }

        _snapshot = null;
        UpdateTimerText();
        UpdateBoardReadout();
    }

    /// <summary>盘面占用是否和当前题目一致（空格位置 + 曹操位置 + 所有格有无方块）。</summary>
    private bool LevelMatches(BoardSnapshot snap)
    {
        var level = _library.Get(_levelIndex);
        if (level is null) return false;
        if (!snap.Calibrated || snap.ValidCellCount < 18) return false;
        return LevelLibrary.OccupancyOf(snap.Cells) == LevelLibrary.OccupancyOf(level);
    }

    // ---------- 题库 ----------

    private void UpdateLevelUi()
    {
        var level = _library.Get(_levelIndex);
        bool show = _useLibrary && level is not null;

        LevelText.Text = show
            ? $"#{level!.Index} / {_library.Count}"
            : (_useLibrary ? "—" : "自由摆");
        LevelBadge.Text = show ? $"#{level!.Index}" : "";
        BoardPreview.Render(LevelGrid, show ? level!.Layout : null);
        PrevLevelButton.IsEnabled = show && _levelIndex > 0;
        NextLevelButton.IsEnabled = show && _levelIndex < _library.Count - 1;

        LevelHint.Text = !_useLibrary
            ? "自由摆：不比对题库，点「开始计时」直接走表"
            : show
                ? "点「开始计时」出题，按图摆好自动开表"
                : "题库未加载，按自由摆计时";
        LevelProgress.Text = show ? $"{_levelIndex + 1} / {_library.Count}" : "";
    }

    // ---------- 记录 ----------

    private void RebuildRecordList()
    {
        RecordHost.Children.Clear();

        var best = _records.Count > 0 ? _records.Min(r => r.Duration) : TimeSpan.Zero;
        BestText.Text = _records.Count > 0
            ? "PB " + FormatDuration(best)
            : "PB —";

        for (int i = _records.Count - 1; i >= 0; i--)
        {
            var rec = _records[i];

            var row = new Grid { Height = 28 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });

            var index = new TextBlock
            {
                Text = rec.Index.ToString(CultureInfo.InvariantCulture),
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                Opacity = 0.4,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(index, 0);

            var duration = new TextBlock
            {
                Text = FormatDuration(rec.Duration),
                FontFamily = new FontFamily("Consolas"),
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(duration, 1);

            var at = new TextBlock
            {
                Text = rec.At.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11,
                Opacity = 0.35,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(at, 2);

            row.Children.Add(index);
            row.Children.Add(duration);
            row.Children.Add(at);

            RecordHost.Children.Add(row);
        }
    }

    private static string RecordsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RaceLens", "records.csv");

    private void LoadRecords()
    {
        try
        {
            string path = RecordsPath;
            if (!File.Exists(path)) return;

            foreach (string line in File.ReadLines(path).Skip(1))
            {
                string[] parts = line.Split(',');
                if (parts.Length < 3) continue;
                if (!int.TryParse(parts[0], out int index)) continue;
                if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds)) continue;
                if (!DateTime.TryParse(parts[2], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime at)) continue;

                _records.Add(new RaceRecord(index, TimeSpan.FromSeconds(seconds), at));
            }

            _records.Sort((a, b) => a.At.CompareTo(b.At));
        }
        catch
        {
            // 读取失败就当没有历史
        }
    }

    private void SaveRecords()
    {
        try
        {
            string path = RecordsPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            var sb = new StringBuilder();
            sb.AppendLine("index,seconds,timestamp");
            foreach (var rec in _records)
            {
                sb.Append(rec.Index).Append(',')
                  .Append(rec.Duration.TotalSeconds.ToString("0.000", CultureInfo.InvariantCulture)).Append(',')
                  .AppendLine(rec.At.ToString("o", CultureInfo.InvariantCulture));
            }

            File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
        }
        catch
        {
            // 写盘失败不打断比赛
        }
    }

    // ---------- 事件 ----------

    private async void OnConnectClick(object sender, RoutedEventArgs e)
    {
        var addresses = _receiver.LocalAddresses;
        string url = addresses.Count > 0
            ? string.Join("\n", addresses.Select(a => $"https://{a}:{_receiver.Port}/"))
            : (string.IsNullOrEmpty(_serverUrl) ? "推流服务未启动" : _serverUrl);

        var dialog = new ContentDialog
        {
            Title = "连接手机",
            Content = new TextBlock
            {
                Text = url + "\n\n" +
                    "手机和电脑连同一个 Wi-Fi，在手机浏览器里打开上面任意一行。\n" +
                    "如果这里有两行，说明这台机器有两块网卡（有线 + 无线），挨个试，能打开的那行才是对的。\n\n" +
                    "首次打开会提示「您的连接不是私密连接」，点「高级」再点「继续前往」——这是本机自签名证书，不是网站故障。\n" +
                    "允许摄像头后点页面上的「开始推流」。\n\n" +
                    "手机打开页面后，主界面底部会显示「手机已打开页面」。\n" +
                    "如果一直没这行字，就是手机没连上这台机器：确认同一 Wi-Fi、地址没输错、Windows 防火墙放行了本程序。",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13,
            },
            CloseButtonText = "关闭",
            XamlRoot = Content.XamlRoot,
        };

        await dialog.ShowAsync();
    }

    private async void OnAboutClick(object sender, RoutedEventArgs e)
    {
        // 软件图标
        var iconHost = new Border
        {
            Width = 96,
            Height = 96,
            CornerRadius = new CornerRadius(20),
            Background = new SolidColorBrush(Color.FromArgb(0xFF, 0x16, 0x16, 0x18)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Child = new Image
            {
                Source = new BitmapImage(AssetUri("Square150x150Logo.png")),
                Stretch = Stretch.UniformToFill,
            },
        };

        var header = new Grid { ColumnSpacing = 22, Padding = new Thickness(28, 26, 28, 22) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var headerText = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        headerText.Children.Add(new TextBlock
        {
            Text = "华容镜 RaceLens",
            FontSize = 28,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        });
        headerText.Children.Add(new TextBlock
        {
            Text = "用手机当相机，给华容道竞速计时的桌面工具",
            FontSize = 14,
            Opacity = 0.62,
            TextWrapping = TextWrapping.Wrap,
        });
        Grid.SetColumn(headerText, 1);
        header.Children.Add(iconHost);
        header.Children.Add(headerText);

        // 开发者：头像 + 昵称，右侧是 B站 / GitHub 个人主页按钮
        var avatar = new Border
        {
            Width = 60,
            Height = 60,
            CornerRadius = new CornerRadius(30),
            Background = new ImageBrush
            {
                ImageSource = new BitmapImage(AssetUri("avatar.jpg")),
                Stretch = Stretch.UniformToFill,
            },
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
        };

        var devText = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        devText.Children.Add(new TextBlock
        {
            Text = "世一史蒂夫",
            FontSize = 18,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        });
        devText.Children.Add(new TextBlock
        {
            Text = "开发者",
            FontSize = 12,
            Opacity = 0.45,
        });

        var socialButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        socialButtons.Children.Add(AboutSocialButton("bilibili.svg", "B 站", "https://space.bilibili.com/619002007"));
        socialButtons.Children.Add(AboutSocialButton("github.svg", "GitHub", "https://github.com/WorldNo1Steve"));

        var devRow = new Grid { Padding = new Thickness(28, 8, 28, 16), ColumnSpacing = 14 };
        devRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        devRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        devRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(devText, 1);
        Grid.SetColumn(socialButtons, 2);
        devRow.Children.Add(avatar);
        devRow.Children.Add(devText);
        devRow.Children.Add(socialButtons);

        // 仓库：单独一行放在底下
        var repoButton = AboutRepoButton("creaversetech/racelens", "https://github.com/creaversetech/racelens");
        repoButton.Margin = new Thickness(20, 0, 20, 16);

        // 所有内容连成同一张卡片，不加分割线
        var card = new StackPanel();
        card.Children.Add(header);
        card.Children.Add(devRow);
        card.Children.Add(repoButton);

        var body = new Border
        {
            Width = 680,
            CornerRadius = new CornerRadius(16),
            Background = new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Child = card,
        };

        var dialog = new ContentDialog
        {
            Title = "关于",
            Content = body,
            CloseButtonText = "关闭",
            XamlRoot = Content.XamlRoot,
        };
        dialog.Resources["ContentDialogMaxWidth"] = 780d;
        dialog.Resources["ContentDialogMinWidth"] = 720d;

        await dialog.ShowAsync();
    }

    private static Uri AssetUri(string fileName) =>
        new(Path.Combine(AppContext.BaseDirectory, "Assets", fileName));

    private static Image SvgIcon(string fileName, double size) => new()
    {
        Source = new SvgImageSource(AssetUri(fileName)),
        Width = size,
        Height = size,
        Stretch = Stretch.Uniform,
    };

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // 打不开浏览器就只是个按钮，不影响关于页
        }
    }

    private static void StyleSoftButton(Button button)
    {
        var normal = new SolidColorBrush(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));
        var hover = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));
        var pressed = new SolidColorBrush(Color.FromArgb(0x3D, 0xFF, 0xFF, 0xFF));
        var border = new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF));
        var borderHover = new SolidColorBrush(Color.FromArgb(0x45, 0xFF, 0xFF, 0xFF));

        button.Background = normal;
        button.BorderBrush = border;
        button.BorderThickness = new Thickness(1);
        button.Resources["ButtonBackground"] = normal;
        button.Resources["ButtonBackgroundPointerOver"] = hover;
        button.Resources["ButtonBackgroundPressed"] = pressed;
        button.Resources["ButtonBorderBrush"] = border;
        button.Resources["ButtonBorderBrushPointerOver"] = borderHover;
        button.Resources["ButtonBorderBrushPressed"] = borderHover;
    }

    private static Button AboutSocialButton(string iconFile, string label, string url)
    {
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        content.Children.Add(SvgIcon(iconFile, 14));
        content.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var button = new Button
        {
            Content = content,
            Padding = new Thickness(12, 6, 12, 6),
            CornerRadius = new CornerRadius(8),
            VerticalAlignment = VerticalAlignment.Center,
        };
        StyleSoftButton(button);
        button.Click += (_, _) => OpenUrl(url);
        return button;
    }

    private static Button AboutRepoButton(string repo, string url)
    {
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = SvgIcon("repo.svg", 16);
        icon.Opacity = 0.8;
        icon.VerticalAlignment = VerticalAlignment.Center;
        var caption = new TextBlock
        {
            Text = "仓库",
            FontSize = 13,
            Opacity = 0.45,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var value = new TextBlock
        {
            Text = repo,
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var arrow = new FontIcon
        {
            Glyph = "\uE8A7",
            FontSize = 13,
            Opacity = 0.4,
            VerticalAlignment = VerticalAlignment.Center,
        };

        Grid.SetColumn(caption, 1);
        Grid.SetColumn(value, 2);
        Grid.SetColumn(arrow, 3);
        grid.Children.Add(icon);
        grid.Children.Add(caption);
        grid.Children.Add(value);
        grid.Children.Add(arrow);

        var button = new Button
        {
            Content = grid,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(16, 0, 14, 0),
            Height = 46,
            CornerRadius = new CornerRadius(10),
        };
        StyleSoftButton(button);
        button.Click += (_, _) => OpenUrl(url);
        return button;
    }

    private void OnStartClick(object sender, RoutedEventArgs e)
    {
        if (_phase == RacePhase.Running) return;
        StartRace();
    }

    private void OnResetClick(object sender, RoutedEventArgs e)
    {
        ResetRace();
    }

    private void OnPauseClick(object sender, RoutedEventArgs e) => TogglePause();

    private void OnEndClick(object sender, RoutedEventArgs e) => EndRace();

    private void OnPrevLevelClick(object sender, RoutedEventArgs e)
    {
        if (_levelIndex <= 0) return;
        _levelIndex--;
        UpdateLevelUi();
        ResetRace();
    }

    private void OnNextLevelClick(object sender, RoutedEventArgs e)
    {
        if (_levelIndex >= _library.Count - 1) return;
        _levelIndex++;
        UpdateLevelUi();
        ResetRace();
    }

    private void OnLibraryToggled(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch toggle) return;
        _useLibrary = toggle.IsOn;
        if (LevelText is null) return;
        UpdateLevelUi();
    }

    private void OnCalibrateClick(object sender, RoutedEventArgs e)
    {
        if (!_receiver.Frames.TryCopyLatest(_calibrationBuffer.AsSpan(), out var meta, ignoreConsumed: true))
        {
            HintText.Text = "没有画面，先连接手机";
            return;
        }

        bool ok;
        lock (_analyzerGate)
        {
            ok = _analyzer.CalibrateEmptyBoard(_calibrationBuffer.AsSpan(0, meta.ByteCount), meta);
        }

        HintText.Text = ok ? "空盘基准已记录，之后按亮度差异判空" : "标定失败";
        UpdateBoardReadout();
    }

    private void OnExportClick(object sender, RoutedEventArgs e)
    {
        if (_records.Count == 0)
        {
            HintText.Text = "还没有记录";
            return;
        }

        try
        {
            string path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                $"racelens-{DateTime.Now:yyyyMMdd-HHmmss}.csv");

            var sb = new StringBuilder();
            sb.AppendLine("index,seconds,timestamp");
            foreach (var rec in _records)
            {
                sb.Append(rec.Index).Append(',')
                  .Append(rec.Duration.TotalSeconds.ToString("0.000", CultureInfo.InvariantCulture)).Append(',')
                  .AppendLine(rec.At.ToString("o", CultureInfo.InvariantCulture));
            }

            File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
            HintText.Text = "已导出 " + path;
        }
        catch (Exception ex)
        {
            HintText.Text = "导出失败：" + ex.Message;
        }
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _uiTimer?.Stop();
        _visionCts?.Cancel();

        try { _receiver.Frames.StateChanged -= OnSourceStateChanged; } catch { }
        try { _analyzer.Dispose(); } catch { }

        _ = _receiver.DisposeAsync().AsTask();
    }
}
