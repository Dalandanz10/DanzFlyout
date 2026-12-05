using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using Rectangle = System.Drawing.Rectangle;
using System.Windows.Threading;
using DanzFlyout.Services.Windows;
namespace DanzFlyout
{
    public partial class TaskbarVisualizer : Window
    {
        private DispatcherTimer? _renderTimer;
        private DispatcherTimer? _fullscreenCheckTimer;

        private volatile bool _stopping = false;
        private Thread? _flyoutSuppressThread;
        private long _uiHeartbeatTicks = 0;
        private int _uiPingPending = 0;
        private long _lastUiWarn = 0;

        // Audio analysis service and render-side snapshot.
        private readonly AudioAnalyzer _audioAnalyzer = new();
        private readonly float[] _fftRenderBuffer = new float[512];
        private readonly AudioCaptureService _audioCaptureService;
        private Thread? _uiWatchdogThread;

        // Visualizer physics and WPF renderer.
        private readonly VisualizerPhysicsEngine _physics = new();
        private readonly VisualizerRenderer _renderer;

        // Visual Effects State
        private double _bassPumpScale = 1.0;
        private double _currentGlowBlur = 5.0;
        private DateTime _lastFrameTime = DateTime.UtcNow;
        private readonly Stopwatch _fpsStopwatch = Stopwatch.StartNew();
        private const double TargetFrameTimeMs = 1000.0 / 60.0; // Strictly cap at 60 FPS
        private int _silentFrames = 0;
        private LinearGradientBrush? _titleGradientBrush;
        private Storyboard? _titleColorWaveStoryboard;

        // 2-Color Adaptive Palette
        private AccentExtractor.Palette _adaptivePalette = new()
        {
            Primary = Color.FromRgb(56, 189, 248),
            Secondary = Color.FromRgb(94, 234, 212)
        };

        private string _lastTitle = string.Empty;
        private bool _isPlaying = false;
        private bool _isVisible = false;
        private volatile bool _isFullscreenBlocked = false;

        public TaskbarVisualizer()
        {
            InitializeComponent();

            _renderer = new VisualizerRenderer(
                BarsPanel,
                PeakCapsCanvas,
                FluidWaveCanvas,
                _physics);

            _audioCaptureService = new AudioCaptureService(
                _audioAnalyzer,
                () => _isFullscreenBlocked,
                AudioDebug);

            Loaded += TaskbarVisualizer_Loaded;
            Closed += (s, e) => StopAudio();
        }
        
        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            var hwnd = new WindowInteropHelper(this).Handle;

            TaskbarWindowService.ApplyNoActivateToolWindowStyle(hwnd);

            RebuildBars();
            ApplySettingsLayout();       
        }

        public void RebuildBars()
        {
            int requestedCount = SettingsConfig.Current.VisualizerBarCount;
            string style = SettingsConfig.Current.VisualizerStyle;

            _renderer.RebuildBars(requestedCount, style);
        }
  
        public void ApplySettingsLayout()
        {
            try
            {
                var screens = Screen.AllScreens;

                if (screens.Length == 0)
                    return;

                int targetIndex = Math.Clamp(
                    SettingsConfig.Current.VisualizerMonitorIndex,
                    0,
                    screens.Length - 1);

                var targetScreen = screens[targetIndex];

                var anchor = VisualizerPositioning.Resolve(targetScreen);
                var anchorBounds = anchor.Bounds;

                IntPtr hwnd = new WindowInteropHelper(this).Handle;

                if (hwnd == IntPtr.Zero)
                    return;

                const double visualizerHeight = 40.0;

                Height = visualizerHeight;

                var visualizerContainer =
                    FindName("VisualizerContainer") as Grid;

                var fluidCanvas =
                    FindName("FluidWaveCanvas") as Canvas;

                if (visualizerContainer != null)
                    visualizerContainer.Height = 26.0;

                if (fluidCanvas != null)
                    fluidCanvas.Height = 26.0;

                // Move onto the selected monitor first.
                // Per-Monitor V2 handles the DPI transition.
                if (!TaskbarWindowService.TryMoveWindow(
                    hwnd,
                    anchorBounds.Left,
                    anchorBounds.Top))
                {
                    return;
                }

                // Measure the actual window dimensions in physical pixels.
                if (!TaskbarWindowService.TryGetWindowBounds(
                    hwnd,
                    out Rectangle windowBounds))
                {
                    return;
                }

                double windowWidth = windowBounds.Width;
                double windowHeight = windowBounds.Height;

                // Retrieve the DPI of the monitor now hosting this window.
                double dpiScale = TaskbarWindowService.GetDpiScale(hwnd);

                // Convert the configured DIP offset into physical pixels.
                double offsetPixels =
                    SettingsConfig.Current.VisualizerOffset * dpiScale;

                // Center horizontally, then apply the configured offset.
                double requestedLeft =
                    anchorBounds.Left +
                    (anchorBounds.Width - windowWidth) / 2.0 +
                    offsetPixels;

                // Keep the complete window inside the selected anchor.
                double minLeft = anchorBounds.Left;
                double maxLeft = anchorBounds.Right - windowWidth;

                int finalLeft = maxLeft >= minLeft
                    ? (int)Math.Round(Math.Clamp(
                        requestedLeft,
                        minLeft,
                        maxLeft))
                    : anchorBounds.Left;

                // Center vertically within the selected anchor.
                int finalTop = (int)Math.Round(
                    anchorBounds.Top +
                    (anchorBounds.Height - windowHeight) / 2.0);

                // Apply final physical screen coordinates.
                TaskbarWindowService.TryMoveWindow(
                    hwnd,
                    finalLeft,
                    finalTop);

                var titleCanvas = FindName("TitleCanvas") as Canvas;

                if (titleCanvas != null)
                {
                    titleCanvas.Margin = new Thickness(
                        0,
                        0,
                        Math.Max(
                            8,
                            SettingsConfig.Current.VisualizerTitleSpacing),
                        0);
                }

                ApplyCurrentTheme();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[DanzFlyout Positioning] Layout failed: {ex.Message}");
            }
        }

        public void ApplyCurrentTheme()
        {
            _renderer.ApplyCurrentTheme();
        }

        private static Color EnsureTaskbarVibrancy(Color c)
        {
            AccentExtractor.RgbToHsv(c.R, c.G, c.B, out float h, out float s, out float v);

            // Preserve the album's real hue AND saturation.
            // Never force low-saturation colors to become colorful:
            // white/gray/black artwork must stay neutral instead of
            // turning into artificial reds/oranges.
            //
            // Only lift brightness when the color is too dark to be
            // visible against the taskbar.
            if (v < 0.82f)
                v = 0.85f;

            return AccentExtractor.HsvToRgb(h, s, v);
        }

        private void TaskbarVisualizer_Loaded(object sender, RoutedEventArgs e)
        {
            ApplySettingsLayout();
            RefreshTaskbarMediaControlsVisibility();

            StartAudio();

            _lastFrameTime = DateTime.UtcNow;

            _renderTimer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(16)
            };

            _renderTimer.Tick += RenderFrame;
            _renderTimer.Start();

            _fullscreenCheckTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(350)
            };

            _fullscreenCheckTimer.Tick += CheckFullscreenState;
            _fullscreenCheckTimer.Start();

            // Keep Spotify/media integration enabled while suppressing only
            // the Windows 10 native black media/volume flyout.
            // IMPORTANT: This runs on its own background thread.
            _flyoutSuppressThread = new Thread(() =>
            {
                bool lastAppliedState = false;

                while (!_stopping)
                {
                    try
                    {
                        bool shouldHide = SettingsConfig.Current.HideWindowsMediaFlyout;

                        if (shouldHide)
                        {
                            HideWindowsNativeMediaFlyout();
                            lastAppliedState = true;
                        }
                        else if (lastAppliedState)
                        {
                            RestoreWindowsNativeMediaFlyout();
                            lastAppliedState = false;
                        }
                    }
                    catch { }

                    Thread.Sleep(250);
                }

                if (lastAppliedState)
                {
                    RestoreWindowsNativeMediaFlyout();
                }
            })
            {
                IsBackground = true,
                Name = "DanzFlyout.FlyoutSuppress"
            };
            _flyoutSuppressThread.Start();

            // Audio watchdog (background thread, never touches the UI thread).
            _uiHeartbeatTicks = Environment.TickCount64;

            _uiWatchdogThread = new Thread(UiResponsivenessWatchdogLoop)
            {
                IsBackground = true,
                Name = "DanzFlyout.UIWatchdog"
            };

            _uiWatchdogThread.Start();
        }

        // Clicking the taskbar (e.g. the volume icon to change output device) raises the taskbar above
        // our topmost window, hiding the visualizer behind it. Detect that and put it back on top.
 
        private void KeepAboveTaskbar()
        {
            if (!_isVisible || _isFullscreenBlocked)
                return;

            IntPtr hwnd = new WindowInteropHelper(this).Handle;

            TaskbarWindowService.KeepAboveTaskbar(hwnd);
        }

        private void UiResponsivenessWatchdogLoop()
        {
            while (!_stopping)
            {
                Thread.Sleep(1000);

                try
                {
                    long tick = Environment.TickCount64;

                    if (Interlocked.Exchange(ref _uiPingPending, 1) == 0)
                    {
                        Dispatcher.BeginInvoke(
                            DispatcherPriority.Normal,
                            new Action(() =>
                            {
                                Interlocked.Exchange(
                                    ref _uiHeartbeatTicks,
                                    Environment.TickCount64);

                                Interlocked.Exchange(ref _uiPingPending, 0);
                            }));
                    }

                    long uiAge =
                        tick - Interlocked.Read(ref _uiHeartbeatTicks);

                    if (uiAge > 3000 && tick - _lastUiWarn > 5000)
                    {
                        _lastUiWarn = tick;
                        AudioDebug(
                            $"UI thread unresponsive for {uiAge} ms.");
                    }
                }
                catch
                {
                }
            }
        }

        private void CheckFullscreenState(object? sender, EventArgs e)
        {
            KeepAboveTaskbar();

            bool isGameCovering = IsGameCoveringVisualizerMonitor();

            if (isGameCovering && !_isFullscreenBlocked)
            {
                _isFullscreenBlocked = true;
                if (_isVisible) FadeOut();
            }
            else if (!isGameCovering && _isFullscreenBlocked)
            {
                _isFullscreenBlocked = false;
                if (_isPlaying && !_isVisible) FadeIn();
            }
        }

        private bool IsGameCoveringVisualizerMonitor()
        {
            var screens = Screen.AllScreens;

            if (screens.Length == 0)
                return false;

            int targetIndex = Math.Clamp(
                SettingsConfig.Current.VisualizerMonitorIndex,
                0,
                screens.Length - 1);

            return FullscreenHelper.IsGameCoveringMonitor(
                screens[targetIndex]);
        }    

        private void HideWindowsNativeMediaFlyout()
        {
            NativeFlyoutService.Hide();
        }

        private void RestoreWindowsNativeMediaFlyout()
        {
            NativeFlyoutService.Restore();
        }  
        private static Color MakeTitleColor(Color source)
        {
            AccentExtractor.RgbToHsv(source.R, source.G, source.B, out float h, out float sat, out float value);
            value = Math.Max(value, 0.94f);
            sat = Math.Min(sat, 0.88f);
            Color boosted = AccentExtractor.HsvToRgb(h, sat, value);

            double luminance = (0.2126 * boosted.R + 0.7152 * boosted.G + 0.0722 * boosted.B) / 255.0;
            if (luminance < 0.58)
            {
                double mix = Math.Clamp((0.58 - luminance) / 0.30, 0.0, 0.42);
                boosted = Color.FromRgb(
                    (byte)(boosted.R + (255 - boosted.R) * mix),
                    (byte)(boosted.G + (255 - boosted.G) * mix),
                    (byte)(boosted.B + (255 - boosted.B) * mix));
            }
            return boosted;
        }

        // Called from Settings when the "Album-colored Track Title" toggle changes
        public void RefreshTitleStyle()
        {
            Dispatcher.Invoke(ApplyAlbumTitleGradient);
        }

        private void ApplyAlbumTitleGradient()
{
    var titleText = FindName("MiniTrackTitle") as TextBlock;
    if (titleText == null) return;

    StopTitleColorWave();

    if (!SettingsConfig.Current.AdaptiveTitleColor)
    {
        ResetAlbumTitleStyle();
        return;
    }

    Color left = MakeTitleColor(_adaptivePalette.Primary);
    Color right = MakeTitleColor(_adaptivePalette.Secondary);

    // Create a smooth album-color gradient.
    var brush = new LinearGradientBrush
    {
        StartPoint = new Point(-1.0, 0.5),
        EndPoint = new Point(1.0, 0.5)
    };

    brush.GradientStops.Add(new GradientStop(left, 0.0));
    brush.GradientStops.Add(new GradientStop(left, 0.35));
    brush.GradientStops.Add(new GradientStop(right, 0.50));
    brush.GradientStops.Add(new GradientStop(left, 0.65));
    brush.GradientStops.Add(new GradientStop(right, 1.0));

    _titleGradientBrush = brush;
    titleText.Foreground = brush;

    titleText.Effect = new DropShadowEffect
    {
        Color = Colors.Black,
        BlurRadius = 2.5,
        ShadowDepth = 0,
        Opacity = 0.88
    };

    StartTitleColorWave();
}
    private void StartTitleColorWave()
{
    if (_titleGradientBrush == null)
        return;

    StopTitleColorWave();

    var startAnimation = new PointAnimation
    {
        From = new Point(-1.5, 0.5),
        To = new Point(1.5, 0.5),
        Duration = new Duration(TimeSpan.FromSeconds(5.0)),
        AutoReverse = true,
        RepeatBehavior = RepeatBehavior.Forever,
        EasingFunction = new SineEase
        {
            EasingMode = EasingMode.EaseInOut
        }
    };

    var endAnimation = new PointAnimation
    {
        From = new Point(-0.5, 0.5),
        To = new Point(2.5, 0.5),
        Duration = new Duration(TimeSpan.FromSeconds(5.0)),
        AutoReverse = true,
        RepeatBehavior = RepeatBehavior.Forever,
        EasingFunction = new SineEase
        {
            EasingMode = EasingMode.EaseInOut
        }
    };

    Storyboard.SetTarget(startAnimation, _titleGradientBrush);
    Storyboard.SetTargetProperty(
        startAnimation,
        new PropertyPath(LinearGradientBrush.StartPointProperty));

    Storyboard.SetTarget(endAnimation, _titleGradientBrush);
    Storyboard.SetTargetProperty(
        endAnimation,
        new PropertyPath(LinearGradientBrush.EndPointProperty));

    _titleColorWaveStoryboard = new Storyboard();

    _titleColorWaveStoryboard.Children.Add(startAnimation);
    _titleColorWaveStoryboard.Children.Add(endAnimation);

    _titleColorWaveStoryboard.Begin();
}

private void StopTitleColorWave()
{
    if (_titleColorWaveStoryboard == null)
        return;

    try
    {
        _titleColorWaveStoryboard.Stop();
    }
    catch
    {
    }

    _titleColorWaveStoryboard = null;
}
        private void ResetAlbumTitleStyle()
{
    StopTitleColorWave();

    var titleText = FindName("MiniTrackTitle") as TextBlock;
    if (titleText == null) return;

    titleText.Foreground = new SolidColorBrush(
        Color.FromArgb(238, 255, 255, 255));

    titleText.Effect = new DropShadowEffect
    {
        Color = Colors.Black,
        BlurRadius = 2.5,
        ShadowDepth = 0,
        Opacity = 0.88
    };
}
        
        public void RefreshTaskbarMediaControlsVisibility()
        {
            Dispatcher.Invoke(() =>
            {
                if (FindName("TaskbarMediaControls") is FrameworkElement controls)
                {
                    controls.Visibility =
                        SettingsConfig.Current.ShowTaskbarMediaControls
                            ? Visibility.Visible
                            : Visibility.Hidden;
                }
            });
        }

        public void UpdateMedia(string title, BitmapSource? cover, bool isPlaying)
        {
            Dispatcher.Invoke(() =>
            {
                _isPlaying = isPlaying && !string.IsNullOrWhiteSpace(title) && SettingsConfig.Current.EnableTaskbarVisualizer;

                var titleText = FindName("MiniTrackTitle") as TextBlock;
                var coverImg = FindName("MiniAlbumCover") as Image;
                var titleCanvas = FindName("TitleCanvas") as Canvas;
                var coverScale = FindName("AlbumCoverScale") as ScaleTransform;
                var titleTranslate = FindName("TitleTranslate") as TranslateTransform;

                bool isNewTrack = !string.IsNullOrWhiteSpace(title) && title != _lastTitle;

                if (titleText != null && isNewTrack)
                {
                    _lastTitle = title;
                    titleText.Text = title;

                    if (titleTranslate != null)
                    {
                        var slideAnim = new DoubleAnimation(6.0, 0.0, TimeSpan.FromMilliseconds(220))
                        {
                            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
                        };
                        titleTranslate.BeginAnimation(TranslateTransform.YProperty, slideAnim);
                    }

                    if (titleCanvas != null)
                    {
                        SetupMarquee(titleText, titleCanvas);
                    }
                }

                if (coverImg != null && cover != null)
                {
                    coverImg.Source = cover;

                    if (isNewTrack && coverScale != null)
                    {
                        var scaleAnim = new DoubleAnimation(0.85, 1.0, TimeSpan.FromMilliseconds(240))
                        {
                            EasingFunction = new BackEase { Amplitude = 0.3, EasingMode = EasingMode.EaseOut }
                        };
                        coverScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
                        coverScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
                    }

                    _adaptivePalette = AccentExtractor.ExtractPalette(cover);

                    _renderer.SetAdaptivePalette(
                        _adaptivePalette.Primary,
                        _adaptivePalette.Secondary);

                    ApplyAlbumTitleGradient();
                    if (SettingsConfig.Current.VisualizerTheme == "Adaptive")
                    {
                        ApplyCurrentTheme();
                    }
                }
                else if (cover == null)
                {
                    ResetAlbumTitleStyle();
                }

                if (_isPlaying && !_isVisible && !_isFullscreenBlocked)
                {
                    FadeIn();
                }
                else if ((!_isPlaying || _isFullscreenBlocked) && _isVisible)
                {
                    FadeOut();
                }
            });
        }

        public void CheckEnabledState()
        {
            if (!SettingsConfig.Current.EnableTaskbarVisualizer && _isVisible)
            {
                FadeOut();
            }
            else if (SettingsConfig.Current.EnableTaskbarVisualizer && _isPlaying && !_isVisible && !_isFullscreenBlocked)
            {
                FadeIn();
            }
        }

        private void FadeIn()
        {
            _isVisible = true;
            ApplySettingsLayout();

            var hwnd = new WindowInteropHelper(this).Handle;

            TaskbarWindowService.KeepAboveTaskbar(hwnd);

            var anim = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(250))
            {
                EasingFunction = new QuadraticEase
                {
                    EasingMode = EasingMode.EaseOut
                }
            };

            BeginAnimation(OpacityProperty, anim);
        }

        private void FadeOut()
        {
            _isVisible = false;
            var anim = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(250))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
            };
            BeginAnimation(OpacityProperty, anim);
        }

        private void SetupMarquee(TextBlock textBlock, Canvas parentCanvas)
        {
            textBlock.BeginAnimation(Canvas.LeftProperty, null);
            Canvas.SetLeft(textBlock, 0);

            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                textBlock.Measure(new Size(double.PositiveInfinity, parentCanvas.ActualHeight));
                double textWidth = textBlock.DesiredSize.Width;
                double canvasWidth = parentCanvas.Width;

                if (textWidth > canvasWidth && canvasWidth > 0)
                {
                    double diff = textWidth - canvasWidth;
                    var anim = new DoubleAnimation
                    {
                        From = 0,
                        To = -diff - 8,
                        Duration = TimeSpan.FromSeconds(Math.Max(2.8, diff / 18.0)),
                        BeginTime = TimeSpan.FromSeconds(1.5),
                        AutoReverse = true,
                        RepeatBehavior = RepeatBehavior.Forever,
                        EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                    };
                    textBlock.BeginAnimation(Canvas.LeftProperty, anim);
                }
            }));
        }

        private static void AudioDebug(string message)
        {
            try
            {
                string line = $"[{DateTime.Now:HH:mm:ss.fff}] [DanzFlyout Audio] {message}";
                Debug.WriteLine(line);
                Trace.WriteLine(line);
                string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DanzFlyout");
                Directory.CreateDirectory(folder);
                File.AppendAllText(Path.Combine(folder, "audio-debug.txt"), line + Environment.NewLine);
            }
            catch { }
        }


        private void StartAudio()
        {
            _audioCaptureService.Start();
        }

        private async void TaskbarPreviousButton_Click(object sender, RoutedEventArgs e)
        {
            if (App.MediaWindowInstance is MainWindow mainWindow)
                await mainWindow.TaskbarSkipPreviousAsync();
        }

        private async void TaskbarPlayPauseButton_Click(object sender, RoutedEventArgs e)
        {
            if (App.MediaWindowInstance is MainWindow mainWindow)
                await mainWindow.TaskbarTogglePlayPauseAsync();
        }

        private async void TaskbarNextButton_Click(object sender, RoutedEventArgs e)
        {
            if (App.MediaWindowInstance is MainWindow mainWindow)
                await mainWindow.TaskbarSkipNextAsync();
        }

    
        public void SetTaskbarMediaControlsState(
            bool isPlaying,
            bool canPrev,
            bool canNext)
        {
            var playPauseIcon =
                FindName("TaskbarPlayPauseIcon") as System.Windows.Shapes.Path;

            var prevButton =
            FindName("TaskbarPreviousButton") as System.Windows.Controls.Button;

            var playPauseButton =
                FindName("TaskbarPlayPauseButton") as System.Windows.Controls.Button;

            var nextButton =
                FindName("TaskbarNextButton") as System.Windows.Controls.Button;

                // Update the play/pause icon.
                if (playPauseIcon != null)
                {
                    playPauseIcon.Data = Geometry.Parse(
                        isPlaying
                            ? "M 3,3 L 6,3 L 6,15 L 3,15 Z M 10,3 L 13,3 L 13,15 L 10,15 Z"
                            : "M 4,4 L 14,9 L 4,14 Z");
                }

                // Update Previous button availability.
                if (prevButton != null)
                {
                    prevButton.IsEnabled = canPrev;
                    prevButton.Opacity = canPrev ? 1.0 : 0.35;
                }

                // Update Play/Pause button availability.
                if (playPauseButton != null)
                {
                    playPauseButton.IsEnabled = true;
                    playPauseButton.Opacity = 1.0;
                }

                // Update Next button availability.
                if (nextButton != null)
                {
                    nextButton.IsEnabled = canNext;
                    nextButton.Opacity = canNext ? 1.0 : 0.35;
                }
            }
     
        private void RenderFrame(object? sender, EventArgs e)
        {
            if (!_isVisible || _isFullscreenBlocked)
                return;

            // 60 FPS Gate: Skip render if 16.6ms hasn't elapsed yet.
            if (_fpsStopwatch.Elapsed.TotalMilliseconds < TargetFrameTimeMs)
                return;

            _fpsStopwatch.Restart();

            var coverScale = FindName("AlbumCoverScale") as ScaleTransform;

            float[] barHeights = _physics.BarHeights;

            DateTime now = DateTime.UtcNow;
            float dt = Math.Clamp(
                (float)(now - _lastFrameTime).TotalSeconds,
                0.001f,
                0.033f);

            _lastFrameTime = now;

            // Take the latest completed FFT frame in a tiny lock,
            // then process it completely outside the lock.
            _audioAnalyzer.CopyLatestTo(_fftRenderBuffer);

            bool isAudioSilent = true;

            for (int k = 0; k < 64 && k < _fftRenderBuffer.Length; k++)
            {
                if (_fftRenderBuffer[k] > 0.0005f)
                {
                    isAudioSilent = false;
                    break;
                }
            }

            // Avoid unnecessary rendering when audio and visual effects are idle.
            bool canSkipRendering = isAudioSilent;

            if (canSkipRendering)
            {
                for (int i = 0; i < barHeights.Length; i++)
                {
                    if (barHeights[i] > 0.005f)
                    {
                        canSkipRendering = false;
                        break;
                    }
                }

                if (_physics.KickEnvelope >= 0.01f ||
                    _physics.SnareEnvelope >= 0.01f)
                {
                    canSkipRendering = false;
                }
            }

            if (canSkipRendering)
            {
                _silentFrames++;

                if (_silentFrames > 10)
                    return;
            }
            else
            {
                _silentFrames = 0;
            }

            // Update visualizer physics.
            _physics.Process(_fftRenderBuffer, dt);

            double sensitivity = SettingsConfig.Current.AudioSensitivity;

            // Tactile Subwoofer Kick Drum pop on album art.
            double targetScale = 1.0;
            double targetGlowBlur = 5.0;

            if (_physics.KickEnvelope > 0.40f)
            {
                double punch = (_physics.KickEnvelope - 0.40f) / 0.60f;

                targetScale = 1.0 + (punch * 0.13);
                targetGlowBlur = 5.0 + (punch * 7.0);
            }

            if (targetScale > _bassPumpScale)
                _bassPumpScale = targetScale;
            else
                _bassPumpScale = (_bassPumpScale * 0.60) + (1.0 * 0.40);

            if (targetGlowBlur > _currentGlowBlur)
                _currentGlowBlur = targetGlowBlur;
            else
                _currentGlowBlur = (_currentGlowBlur * 0.65) + (5.0 * 0.35);

            if (coverScale != null)
            {
                coverScale.ScaleX = _bassPumpScale;
                coverScale.ScaleY = _bassPumpScale;
            }

            // Delegate all WPF visualizer rendering to VisualizerRenderer.
            bool isDynamic =
                SettingsConfig.Current.VisualizerTheme == "Dynamic";

            bool isPeakCapsMode =
                SettingsConfig.Current.VisualizerMode == "PeakCaps";

            bool isFluidWave =
                SettingsConfig.Current.VisualizerStyle == "FluidWave";

            _renderer.Render(
                dt,
                sensitivity,
                _fftRenderBuffer,
                isFluidWave,
                isDynamic,
                isPeakCapsMode);
        }
        
             public void SetVisualizerColor(Color color)
    {
        _renderer.SetVisualizerColor(color);
    }

        private void StopAudio()
        {
            if (_stopping)
                return;

            _stopping = true;

            _renderTimer?.Stop();
            _fullscreenCheckTimer?.Stop();

            _audioCaptureService.Stop();
        }
    }
}