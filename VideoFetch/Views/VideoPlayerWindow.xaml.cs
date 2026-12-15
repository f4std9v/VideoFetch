using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using VideoFetch.Models;
using VideoFetch.Services;

namespace VideoFetch.Views;

public partial class VideoPlayerWindow : Window
{
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _volumeSaveTimer;

    /// <summary>
    /// 设置对象的引用（与主窗口共用同一个实例），音量变化直接写回去。
    /// 为 null 时表示"没人管持久化"（例如单独 new 一个窗口），此时绝不落盘，
    /// 免得拿一份默认设置把用户的配置文件覆盖掉。
    /// </summary>
    private AppSettings? _settings;

    private bool _isSeeking;
    private bool _isMediaUpdating;

    private enum PlaybackState { Idle, WaitingForWindow, Opening, Starting, Playing, Paused, Ended, Failed, Closed }
    private PlaybackState _state;
    private string? _filePath;
    private bool _rendered;
    private bool _opened;
    private bool _nudged;
    private bool _reopened;
    private TimeSpan _startPosition;
    private TimeSpan _resumeAt;
    private readonly System.Diagnostics.Stopwatch _startup = new();

    /// <summary>
    /// 播放/暂停图标由模板 DataTrigger 绑定此属性驱动，
    /// 不再用代码改模板元素（窗口未显示时模板还没应用，找不到元素）。
    /// </summary>
    public bool IsPlaying
    {
        get => (bool)GetValue(IsPlayingProperty);
        set => SetValue(IsPlayingProperty, value);
    }

    public static readonly DependencyProperty IsPlayingProperty =
        DependencyProperty.Register(nameof(IsPlaying), typeof(bool), typeof(VideoPlayerWindow),
            new PropertyMetadata(false));

    public VideoPlayerWindow() : this(null) { }

    /// <param name="settings">
    /// 主窗口的设置实例；传入后音量会读写 <see cref="AppSettings.PlayerVolume"/>。
    /// </param>
    public VideoPlayerWindow(AppSettings? settings)
    {
        InitializeComponent();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) => UpdateTimeDisplay();

        _volumeSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _volumeSaveTimer.Tick += (_, _) => { _volumeSaveTimer.Stop(); PersistVolume(); };

        // 恢复上次的音量。这一步必须在拿到 _settings 之前做 ——
        // 否则赋值会触发 ValueChanged，白白写一次盘。
        var volume = Math.Clamp(settings?.PlayerVolume ?? 1.0, 0, 1);
        Media.Volume = volume;
        VolumeSlider.Value = volume * 100;
        _settings = settings;

        // 进度条 seek：按下 → 标记拖动；拖动 → 实时刷新时间标签；松开 → 提交跳转。
        // 不能依赖 Thumb.DragStarted/DragCompleted：IsMoveToPointEnabled 下点击轨道拖动
        // 不触发 Thumb 事件，定时器会把滑条值拽回播放位置（表现为"拖不动"）。
        TimeSlider.PreviewMouseLeftButtonDown += (_, _) => _isSeeking = true;
        TimeSlider.PreviewMouseLeftButtonUp += (_, _) => CommitSeek();
        TimeSlider.LostMouseCapture += (_, _) => CommitSeek();
        TimeSlider.ValueChanged += TimeSlider_ValueChanged;

        // 首帧渲染前不绑定 Source，避免媒体管线在视频表面就绪前开始工作。
        ContentRendered += (_, _) =>
        {
            _rendered = true;
            if (_state == PlaybackState.WaitingForWindow) OpenMedia();
        };
        Closed += (_, _) =>
        {
            _state = PlaybackState.Closed;
            _timer.Stop();
            _volumeSaveTimer.Stop();
            PersistVolume();
            Media.Close();
        };
    }

    public void Play(string filePath)
    {
        if (_state == PlaybackState.Closed) return;
        _filePath = Path.GetFullPath(filePath);
        Title = "VideoFetch Player — " + Path.GetFileName(_filePath);
        _reopened = false;
        _resumeAt = TimeSpan.Zero;
        _state = PlaybackState.WaitingForWindow;
        IsPlaying = false;
        if (_rendered) OpenMedia();
    }

    private void OpenMedia()
    {
        if (_filePath == null || _state == PlaybackState.Closed) return;
        _state = PlaybackState.Opening;
        _opened = _nudged = _isSeeking = IsPlaying = false;
        FailurePanel.Visibility = Visibility.Collapsed;
        BtnPlayPause.IsEnabled = true;
        TimeSlider.IsEnabled = false;
        TimeLabel.Text = LanguageService.GetString("Player_Loading");
        _isMediaUpdating = true;
        try
        {
            Media.Close();
            TimeSlider.Value = 0;
            if (!File.Exists(_filePath))
            {
                FailPlayback("File not found");
                return;
            }
            // Manual 模式由 Play 触发打开。解码耗时不占用开播后的检测时间。
            Media.Source = new Uri(_filePath, UriKind.Absolute);
            _startup.Restart();
            _timer.Start();
            Media.Play();
        }
        catch (Exception ex) { FailPlayback(ex.Message); }
        finally { _isMediaUpdating = false; }
    }

    private void StartTracking()
    {
        _state = PlaybackState.Starting;
        _startPosition = Media.Position;
        _startup.Restart();
        _nudged = false;
        _timer.Start();
    }

    private void TogglePlay()
    {
        if (_state is PlaybackState.Playing or PlaybackState.Starting or PlaybackState.Opening)
        {
            _state = PlaybackState.Paused;
            _timer.Stop();
            Media.Pause();
            IsPlaying = false;
            UpdateTimeDisplay();
        }
        else if (_state is PlaybackState.Paused or PlaybackState.Ended)
        {
            if (_opened) StartTracking();
            else
            {
                _state = PlaybackState.Opening;
                _startup.Restart();
                _timer.Start();
            }
            Media.Play();
        }
    }

    private void Media_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (_state is not (PlaybackState.Opening or PlaybackState.Paused)) return;
        _opened = true;
        if (Media.NaturalDuration.HasTimeSpan)
        {
            TimeSlider.Maximum = Media.NaturalDuration.TimeSpan.TotalMilliseconds;
            TimeSlider.IsEnabled = true;
        }
        if (_resumeAt > TimeSpan.Zero && (!Media.NaturalDuration.HasTimeSpan || _resumeAt < Media.NaturalDuration.TimeSpan))
            Media.Position = _resumeAt;
        _resumeAt = TimeSpan.Zero;
        if (_state == PlaybackState.Opening) StartTracking();
        UpdateTimeDisplay();
    }

    private void Media_MediaEnded(object sender, RoutedEventArgs e)
    {
        if (_state is PlaybackState.Closed or PlaybackState.Failed) return;
        _state = PlaybackState.Ended;
        _timer.Stop();
        IsPlaying = false;
        Media.Stop();
        UpdateTimeDisplay();
    }

    private void Media_MediaFailed(object sender, ExceptionRoutedEventArgs e)
        => FailPlayback(e.ErrorException?.Message ?? "MediaFailed");

    private void FailPlayback(string reason)
    {
        if (_state is PlaybackState.Closed or PlaybackState.Failed) return;
        AppLog.Warn($"播放器：播放失败（{Path.GetExtension(_filePath)}）{reason}");
        _state = PlaybackState.Failed;
        _timer.Stop();
        IsPlaying = false;
        Media.Close();
        BtnPlayPause.IsEnabled = TimeSlider.IsEnabled = false;
        TimeLabel.Text = "––:––";
        FailurePanel.Visibility = Visibility.Visible;
    }

    private void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (_filePath != null) Play(_filePath);
    }

    private void External_Click(object sender, RoutedEventArgs e)
    {
        if (_filePath == null) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_filePath) { UseShellExecute = true });
            Close();
        }
        catch (Exception ex)
        {
            AppLog.Error("启动系统播放器失败", ex);
            MessageBox.Show(this, LanguageService.GetString("Queue_PlayError"), Title);
        }
    }

    private void RecoverStartup()
    {
        if (_reopened)
        {
            FailPlayback("Playback startup timed out");
            return;
        }
        _reopened = true;
        _resumeAt = _opened ? Media.Position : TimeSpan.Zero;
        AppLog.Warn($"播放器：播放超时，在 {_resumeAt.TotalSeconds:0.0}s 重新打开媒体");
        OpenMedia();
    }

    private void UpdateTimeDisplay()
    {
        if (_state == PlaybackState.Opening)
        {
            if (_startup.Elapsed.TotalSeconds >= 10) RecoverStartup();
            return;
        }
        if (!_opened || _isSeeking || _state is PlaybackState.Closed or PlaybackState.Failed) return;
        // 播放中或跳转后也可能停在同一帧。暂停、拖动和正常结束不参与恢复。
        if (_state == PlaybackState.Playing)
        {
            if (Media.Position != _startPosition)
            {
                _startPosition = Media.Position;
                _startup.Restart();
            }
            else if (_startup.Elapsed.TotalSeconds >= 3)
            {
                AppLog.Warn($"播放器：进度停在 {_startPosition.TotalSeconds:0.0}s，尝试恢复");
                IsPlaying = false;
                StartTracking();
            }
        }
        if (_state == PlaybackState.Starting)
        {
            if (Media.Position > _startPosition + TimeSpan.FromMilliseconds(30))
            {
                _state = PlaybackState.Playing;
                IsPlaying = true;
                _startPosition = Media.Position;
                _startup.Restart();
            }
            else if (_startup.Elapsed.TotalSeconds >= 4)
            {
                RecoverStartup();
                return;
            }
            else if (!_nudged && _startup.Elapsed.TotalSeconds >= 1)
            {
                // 相同的 Play 请求可能被合并。显式改变状态并定位，重新启动媒体时钟。
                _nudged = true;
                Media.Pause();
                _startPosition = Media.Position + TimeSpan.FromMilliseconds(1);
                Media.Position = _startPosition;
                Media.Play();
                AppLog.Info("播放器：进度停滞，重新定位并播放");
            }
        }
        if (!Media.NaturalDuration.HasTimeSpan) return;

        var pos = Media.Position;
        var len = Media.NaturalDuration.TimeSpan;
        TimeLabel.Text = $@"{pos:mm\:ss} / {len:mm\:ss}";
        _isMediaUpdating = true;
        try { TimeSlider.Value = pos.TotalMilliseconds; }
        finally { _isMediaUpdating = false; }
    }

    /// <summary>
    /// 用户拖动进度条（轨道点击或 Thumb 拖拽都会走到这里）：
    /// 拖动期间只刷新时间标签，不与定时器回写打架。
    /// </summary>
    private void TimeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isMediaUpdating) return;
        _isSeeking = true;

        if (Media.Source != null && Media.NaturalDuration.HasTimeSpan)
            TimeLabel.Text = $@"{TimeSpan.FromMilliseconds(e.NewValue):mm\:ss} / {Media.NaturalDuration.TimeSpan:mm\:ss}";
    }

    /// <summary>
    /// 松开鼠标后把滑条位置真正应用到播放器（暂停时也能看到画面跳转，依赖 ScrubbingEnabled）。
    /// </summary>
    private void CommitSeek()
    {
        if (!_isSeeking) return;
        _isSeeking = false;

        if (Media.Source == null || !Media.NaturalDuration.HasTimeSpan) return;
        Media.Position = TimeSpan.FromMilliseconds(TimeSlider.Value);
        if (_state == PlaybackState.Starting) StartTracking();
    }

    private void BtnPlayPause_Click(object sender, RoutedEventArgs e)
        => TogglePlay();

    private void BtnVolumeMute_Click(object sender, RoutedEventArgs e)
    {
        if (Media.Volume > 0) SetVolume(0);
        else SetVolume(1.0);
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (Media is null) return;
        Media.Volume = VolumeSlider.Value / 100.0;

        // 先把新音量记进设置对象（与主窗口共用），稍后再落盘
        if (_settings is not null)
        {
            _settings.PlayerVolume = Media.Volume;
            ScheduleVolumeSave();
        }
    }

    /// <summary>
    /// 拖音量条会连续触发 ValueChanged（一次拖动几十次），
    /// 用 600ms 防抖合并成一次写盘。
    /// </summary>
    private void ScheduleVolumeSave()
    {
        if (_volumeSaveTimer is null) return;   // InitializeComponent 期间还没建出来
        _volumeSaveTimer.Stop();
        _volumeSaveTimer.Start();
    }

    private void PersistVolume()
    {
        if (_settings is null) return;
        try { new SettingsService().Save(_settings); }
        catch { /* 音量存不下来不该影响播放 */ }
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape or Key.Q: Close(); break;
            case Key.Space: TogglePlay(); e.Handled = true; break;
            case Key.Left or Key.Right when TimeSlider.IsEnabled:
                var target = Media.Position.TotalMilliseconds + (e.Key == Key.Left ? -10000 : 10000);
                Media.Position = TimeSpan.FromMilliseconds(Math.Clamp(target, 0, TimeSlider.Maximum));
                if (_state == PlaybackState.Starting) StartTracking();
                UpdateTimeDisplay();
                e.Handled = true;
                break;
            case Key.Up: SetVolume(Media.Volume + 0.1); break;
            case Key.Down: SetVolume(Media.Volume - 0.1); break;
            case Key.M: BtnVolumeMute_Click(sender, e); break;
        }
    }

    private void SetVolume(double v)
    {
        v = Math.Clamp(v, 0, 1);
        Media.Volume = v;
        VolumeSlider.Value = v * 100;   // 顺带触发 ValueChanged → 记进设置
    }
}
