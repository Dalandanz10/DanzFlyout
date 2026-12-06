using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media.Control;
using Windows.Storage.Streams;
using Application = System.Windows.Application;
using Button = System.Windows.Controls.Button;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace DanzFlyout
{
    public partial class MainWindow : Window
    {
        private GlobalSystemMediaTransportControlsSessionManager? _sessionManager;
        private GlobalSystemMediaTransportControlsSession? _currentSession;
        private DispatcherTimer? _hideTimer;
        private DispatcherTimer? _sessionRecoveryTimer;
        private bool _isMouseOver = false;
        private string _lastTrackId = string.Empty;
        private bool _isCardVisible = false;

        // Media-session synchronization is intentionally serialized and queued so
        // Windows media events never block the WPF UI thread.
        private readonly SemaphoreSlim _sessionSyncGate = new(1, 1);
        private int _sessionSyncQueued;
        private int _mediaRefreshVersion;
        private bool _isClosing;

        public bool UseAdaptiveAlbumColor { get; set; } = true;

        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int WS_EX_TOOLWINDOW = 0x00000080;

        private const int DWMWA_NCRENDERING_POLICY = 2;
        private const int DWMNCRP_DISABLED = 1;

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOACTIVATE = 0x0010;

        public MainWindow()
        {
            InitializeComponent();
            SetupHideTimer();
            Loaded += MainWindow_Loaded;
            SizeChanged += (s, e) => ApplyPlacementSettings();
        }

        private void SetupHideTimer()
        {
            double durationSec = SettingsConfig.Current?.MediaFlyoutDuration ?? 3.8;
            _hideTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(Math.Max(1.0, durationSec))
            };
            _hideTimer.Tick += (s, e) =>
            {
                _hideTimer.Stop();
                if (!_isMouseOver)
                {
                    AnimateOut();
                }
            };
        }

        public void UpdateDurationFromSettings()
        {
            if (_hideTimer != null)
            {
                double durationSec = SettingsConfig.Current?.MediaFlyoutDuration ?? 3.8;
                _hideTimer.Interval = TimeSpan.FromSeconds(Math.Max(1.0, durationSec));
            }
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);

            var hwnd = new WindowInteropHelper(this).Handle;
            int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);

            // Eliminate rectangular DWM desktop shadow bleeding
            int renderingPolicy = DWMNCRP_DISABLED;
            DwmSetWindowAttribute(hwnd, DWMWA_NCRENDERING_POLICY, ref renderingPolicy, sizeof(int));

            ApplyPlacementSettings();
        }

        public void ApplyPlacementSettings()
        {
            try
            {
                var screens = Screen.AllScreens;
                if (screens.Length == 0) return;

                int targetIndex = Math.Clamp(SettingsConfig.Current.MediaFlyoutMonitorIndex, 0, screens.Length - 1);
                var targetScreen = screens[targetIndex];

                var source = PresentationSource.FromVisual(this);
                double dpiX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
                double dpiY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;

                double workLeft = targetScreen.WorkingArea.Left / dpiX;
                double workTop = targetScreen.WorkingArea.Top / dpiY;
                double workWidth = targetScreen.WorkingArea.Width / dpiX;
                double workHeight = targetScreen.WorkingArea.Height / dpiY;

                double workRight = workLeft + workWidth;
                double workBottom = workTop + workHeight;

                double w = (ActualWidth > 0) ? ActualWidth : Width;
                double h = (ActualHeight > 0) ? ActualHeight : Height;
                if (double.IsNaN(w) || w <= 0) w = 315;
                if (double.IsNaN(h) || h <= 0) h = 96;

                const double margin = 20.0;

                switch (SettingsConfig.Current.MediaFlyoutPlacement)
                {
                    case 1: Left = workLeft + margin; Top = workBottom - h - margin; break;
                    case 2: Left = workRight - w - margin; Top = workTop + margin; break;
                    case 3: Left = workLeft + margin; Top = workTop + margin; break;
                    case 4: Left = workLeft + (workWidth - w) / 2.0; Top = workTop + margin; break;
                    case 5: Left = workLeft + (workWidth - w) / 2.0; Top = workBottom - h - margin; break;
                    case 6: Left = workLeft + margin; Top = workTop + (workHeight - h) / 2.0; break;
                    case 7: Left = workRight - w - margin; Top = workTop + (workHeight - h) / 2.0; break;
                    default: Left = workRight - w - margin; Top = workBottom - h - margin; break;
                }
            }
            catch
            {
                var workArea = SystemParameters.WorkArea;
                Left = workArea.Right - (ActualWidth > 0 ? ActualWidth : 315) - 20;
                Top = workArea.Bottom - (ActualHeight > 0 ? ActualHeight : 96) - 20;
            }
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
{
    try
    {
        _sessionManager =
            await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();

        if (_sessionManager == null)
            return;

        _sessionManager.CurrentSessionChanged +=
            (s, args) => QueueSessionSync();

        _sessionManager.SessionsChanged +=
            (s, args) => QueueSessionSync();

        // Periodically recover if Windows misses a media-session event.
        if (_sessionRecoveryTimer == null)
        {
            _sessionRecoveryTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(15)
            };

            _sessionRecoveryTimer.Tick += (s, args) =>
            {
                QueueSessionSync();
            };

            _sessionRecoveryTimer.Start();
        }

        QueueSessionSync();
    }
    catch (Exception ex)
    {
        var titleBlock = FindName("TrackTitle") as TextBlock;
        var artistBlock = FindName("TrackArtist") as TextBlock;

        if (titleBlock != null)
            titleBlock.Text = "SMTC Error";

        if (artistBlock != null)
            artistBlock.Text = ex.Message;
    }
}
        private void QueueSessionSync()
        {
            if (_isClosing)
                return;

            // Collapse a burst of Windows media events into one UI operation.
            if (Interlocked.Exchange(ref _sessionSyncQueued, 1) != 0)
                return;

            Dispatcher.BeginInvoke(
                DispatcherPriority.Background,
                new Action(async () =>
                {
                    Interlocked.Exchange(ref _sessionSyncQueued, 0);
                    await SyncSessionAsync();
                }));
        }


        private async Task SyncSessionAsync()
        {
            if (_isClosing || _sessionManager == null)
                return;

            // Never allow two session scans to run at the same time.
            if (!await _sessionSyncGate.WaitAsync(0))
                return;

            try
            {
                var manager = _sessionManager;

                var sessions = await Task.Run(() => manager.GetSessions());

                GlobalSystemMediaTransportControlsSession? bestSession = null;
                GlobalSystemMediaTransportControlsSession? fallbackSession = null;

                foreach (var session in sessions)
                {
                    if (_isClosing)
                        return;

                    // Only approved music sessions are considered.
                    if (!await IsApprovedMusicSessionAsync(session))
                        continue;

                    fallbackSession ??= session;

                    var playbackInfo =
                        await Task.Run(() => session.GetPlaybackInfo());

                    if (playbackInfo?.PlaybackStatus ==
                        GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                    {
                        bestSession = session;
                        break;
                    }
                }

                // Never fall back to an unrestricted Windows media session.
                var selectedSession = bestSession ?? fallbackSession;

                if (_isClosing)
                    return;

                if (!ReferenceEquals(_currentSession, selectedSession))
                {
                    if (_currentSession != null)
                    {
                        try
                        {
                            _currentSession.MediaPropertiesChanged -=
                                OnMediaPropertiesChanged;

                            _currentSession.PlaybackInfoChanged -=
                                OnPlaybackInfoChanged;
                        }
                        catch
                        {
                        }
                    }

                    _currentSession = selectedSession;

                    if (_currentSession != null)
                    {
                        _currentSession.MediaPropertiesChanged +=
                            OnMediaPropertiesChanged;

                        _currentSession.PlaybackInfoChanged +=
                            OnPlaybackInfoChanged;
                    }
                }

                if (_currentSession != null)
                {
                    var session = _currentSession;

                    await RefreshMediaInfoAsync(
                        session,
                        showFlyout: true);
                }
                else
                {
                    // No approved music session remains.
                    Interlocked.Increment(ref _mediaRefreshVersion);

                    App.VisualizerInstance?.UpdateMedia(
                        string.Empty,
                        null,
                        false);
                }
            }
            catch
            {
                // Media sessions can disappear while Windows changes applications.
                // Keep transient SMTC errors from affecting the application.
            }
            finally
            {
                _sessionSyncGate.Release();
            }
        }

        private void OnMediaPropertiesChanged(
            GlobalSystemMediaTransportControlsSession sender,
            MediaPropertiesChangedEventArgs args)
        {
            if (_isClosing)
                return;

            int version =
                Interlocked.Increment(ref _mediaRefreshVersion);

            Dispatcher.BeginInvoke(
                DispatcherPriority.Background,
                new Action(async () =>
                {
                    if (_isClosing)
                        return;

                    if (version != Volatile.Read(ref _mediaRefreshVersion))
                        return;

                    await RefreshMediaInfoAsync(sender, showFlyout: true);
                }));
        }

        private void OnPlaybackInfoChanged(
            GlobalSystemMediaTransportControlsSession sender,
            PlaybackInfoChangedEventArgs args)
        {
            if (_isClosing)
                return;

            Dispatcher.BeginInvoke(
                DispatcherPriority.Background,
                new Action(async () =>
                {
                    if (_isClosing || !ReferenceEquals(sender, _currentSession))
                        return;

                    try
                    {
                        var info =
                            await Task.Run(() => sender.GetPlaybackInfo());

                        if (_isClosing || !ReferenceEquals(sender, _currentSession))
                            return;

                        UpdatePlaybackState(info);
                        SyncVisualizerVisibility(
                            info != null &&
                            info.PlaybackStatus ==
                            GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing);
                    }
                    catch
                    {
                    }
                }));
        }

        private static bool IsDedicatedMusicApp(string appId)
        {
            return appId.Contains("spotify") ||
                appId.Contains("applemusic") ||
                appId.Contains("tidal") ||
                appId.Contains("deezer") ||
                appId.Contains("musicbee") ||
                appId.Contains("foobar2000") ||
                appId.Contains("foobar") ||
                appId.Contains("aimp") ||
                appId.Contains("winamp") ||
                appId.Contains("musicplayer");
        }

        private static bool IsSupportedBrowser(string appId)
        {
            return appId.Contains("chrome") ||
                appId.Contains("msedge") ||
                appId.Contains("brave") ||
                appId.Contains("firefox");
        }

        private static bool IsRejectedMediaTitle(string title)
        {
            string value = title.ToLowerInvariant();

            return value.Contains("instagram reel") ||
                value.Contains("facebook reel") ||
                value.Contains("facebook stories") ||
                value.Contains("instagram stories") ||
                value.Contains("youtube shorts") ||
                value.Contains("shorts") ||
                value.Contains("reels") ||
                value.Contains("netflix");
        }

        private async Task<bool> IsApprovedMusicSessionAsync(
            GlobalSystemMediaTransportControlsSession session)
        {
            try
            {
                string appId =
                    session.SourceAppUserModelId.ToLowerInvariant();

                // Explicitly reject video streaming applications.
                if (appId.Contains("netflix"))
                    return false;

                // Dedicated music players are trusted.
                if (IsDedicatedMusicApp(appId))
                    return true;

                // Only supported browsers are considered for web music.
                if (!IsSupportedBrowser(appId))
                    return false;

                var props = await session.TryGetMediaPropertiesAsync();

                if (props == null)
                    return false;

                string title = props.Title?.Trim() ?? "";
                string artist = props.Artist?.Trim() ?? "";

                // Browser sessions must provide meaningful track metadata.
                if (string.IsNullOrWhiteSpace(title) ||
                    string.IsNullOrWhiteSpace(artist))
                    return false;

                if (IsRejectedMediaTitle(title))
                    return false;

                // Reject clips with negligible known durations.
                var timeline = await Task.Run(
                    () => session.GetTimelineProperties());

                if (timeline != null)
                {
                    TimeSpan duration =
                        timeline.EndTime - timeline.StartTime;

                    if (duration > TimeSpan.Zero &&
                        duration < TimeSpan.FromSeconds(30))
                    {
                        return false;
                    }
                }

                return true;
            }
            catch
            {
                return false;
            }
        }
        private void SyncVisualizerVisibility(bool isPlaying)
        {
            if (_currentSession == null)
            {
                App.VisualizerInstance?.UpdateMedia(
                    string.Empty,
                    null,
                    false);
                return;
            }

            var titleBlock = FindName("TrackTitle") as TextBlock;
            var albumCover = FindName("AlbumCover") as Image;

            App.VisualizerInstance?.UpdateMedia(
                titleBlock?.Text ?? string.Empty,
                albumCover?.Source as BitmapSource,
                isPlaying);
        }

        public async Task TaskbarSkipPreviousAsync()
        {
            var session = _currentSession;
            if (session != null)
                await session.TrySkipPreviousAsync();
        }

        public async Task TaskbarTogglePlayPauseAsync()
        {
            var session = _currentSession;
            if (session != null)
                await session.TryTogglePlayPauseAsync();
        }

        public async Task TaskbarSkipNextAsync()
        {
            var session = _currentSession;
            if (session != null)
                await session.TrySkipNextAsync();
        }

        private void UpdatePlaybackState(
            GlobalSystemMediaTransportControlsSessionPlaybackInfo? info = null)
        {
            if (_currentSession == null)
                return;

            try
            {
                var playPauseIcon =
                    FindName("PlayPauseIcon") as System.Windows.Shapes.Path;
                var btnPrev = FindName("BtnPrev") as Button;
                var btnNext = FindName("BtnNext") as Button;

                info ??= _currentSession.GetPlaybackInfo();

                if (info == null)
                    return;

                bool isPlaying =
                    info.PlaybackStatus ==
                    GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

                if (playPauseIcon != null)
                {
                    playPauseIcon.Data = Geometry.Parse(
                        isPlaying
                            ? "M 3,3 L 6,3 L 6,15 L 3,15 Z M 10,3 L 13,3 L 13,15 L 10,15 Z"
                            : "M 4,4 L 14,9 L 4,14 Z");
                }

                var controls = info.Controls;
                App.VisualizerInstance?.SetTaskbarMediaControlsState(
                    isPlaying,
                    controls?.IsPreviousEnabled ?? false,
                    controls?.IsNextEnabled ?? false);
                if (btnPrev != null && controls != null)
                {
                    btnPrev.IsEnabled = controls.IsPreviousEnabled;
                    btnPrev.Opacity = controls.IsPreviousEnabled ? 1.0 : 0.35;
                }

                if (btnNext != null && controls != null)
                {
                    btnNext.IsEnabled = controls.IsNextEnabled;
                    btnNext.Opacity = controls.IsNextEnabled ? 1.0 : 0.35;
                }
            }
            catch
            {
            }
        }


        private async Task RefreshMediaInfoAsync(
            GlobalSystemMediaTransportControlsSession session,
            bool showFlyout = false)
        {
            if (_isClosing || !ReferenceEquals(session, _currentSession))
                return;

            try
            {
                // Revalidate the session every time its media information changes.
                if (!await IsApprovedMusicSessionAsync(session))
                {
                    if (!ReferenceEquals(session, _currentSession))
                        return;

                    // Detach events from the rejected session.
                    try
                    {
                        session.MediaPropertiesChanged -= OnMediaPropertiesChanged;
                        session.PlaybackInfoChanged -= OnPlaybackInfoChanged;
                    }
                    catch
                    {
                    }

                    _currentSession = null;
                    _lastTrackId = string.Empty;

                    // Clear the media flyout content.
                    var titleBlock = FindName("TrackTitle") as TextBlock;
                    var artistBlock = FindName("TrackArtist") as TextBlock;
                    var albumCover = FindName("AlbumCover") as Image;

                    if (titleBlock != null)
                    {
                        titleBlock.BeginAnimation(Canvas.LeftProperty, null);
                        titleBlock.Text = string.Empty;
                    }

                    if (artistBlock != null)
                    {
                        artistBlock.BeginAnimation(Canvas.LeftProperty, null);
                        artistBlock.Text = string.Empty;
                    }

                    if (albumCover != null)
                        albumCover.Source = null;

                    ResetGlassColor();

                    _hideTimer?.Stop();
                    AnimateOut();

                    // Stop the visualizer from displaying rejected media.
                    App.VisualizerInstance?.UpdateMedia(
                        string.Empty,
                        null,
                        false);

                    // Search for another approved music session.
                    QueueSessionSync();

                    return;
                }

                var props = await session.TryGetMediaPropertiesAsync();

                if (_isClosing || !ReferenceEquals(session, _currentSession))
                    return;

                if (props == null)
                    return;

                var info = await Task.Run(() => session.GetPlaybackInfo());

                bool isPlaying =
                    info != null &&
                    info.PlaybackStatus ==
                    GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

                string newTrackId = $"{props.Title}_{props.Artist}";

                bool isNewSong = newTrackId != _lastTrackId;

                _lastTrackId = newTrackId;

                string title =
                    string.IsNullOrWhiteSpace(props.Title)
                        ? "Unknown Title"
                        : props.Title;

                string artist =
                    string.IsNullOrWhiteSpace(props.Artist)
                        ? "Unknown Artist"
                        : props.Artist;

                BitmapImage? img = null;

                if (props.Thumbnail != null)
                {
                    using IRandomAccessStreamWithContentType stream =
                        await props.Thumbnail.OpenReadAsync();

                    img = new BitmapImage();
                    img.BeginInit();
                    img.CacheOption = BitmapCacheOption.OnLoad;
                    img.StreamSource = stream.AsStreamForRead();
                    img.EndInit();
                    img.Freeze();
                }

                if (_isClosing || !ReferenceEquals(session, _currentSession))
                    return;

                if (_isCardVisible && isNewSong)
                {
                    ExecuteMeltingTransition(() =>
                    {
                        ApplyTrackContent(
                            title,
                            artist,
                            img,
                            isPlaying);
                    });
                }
                else
                {
                    ApplyTrackContent(
                        title,
                        artist,
                        img,
                        isPlaying);
                }

                UpdatePlaybackState(info);

                SyncVisualizerVisibility(isPlaying);

                if (showFlyout && isNewSong)
                    ShowAndTriggerTimer();
            }
            catch
            {
                // Media metadata/thumbnail calls can fail when a media app
                // closes or changes sessions. Ignore transient failures.
            }
        }



    private void ApplyTrackContent(string title, string artist, BitmapImage? img, bool isPlaying)
    {
            var titleBlock = FindName("TrackTitle") as TextBlock;
            var artistBlock = FindName("TrackArtist") as TextBlock;
            var titleCanvas = FindName("TitleCanvas") as Canvas;
            var artistCanvas = FindName("ArtistCanvas") as Canvas;
            var albumCover = FindName("AlbumCover") as Image;

            if (titleBlock != null) titleBlock.Text = title;
            if (artistBlock != null) artistBlock.Text = artist;

            if (titleBlock != null && titleCanvas != null)
                SetupMarquee(titleBlock, titleCanvas);

            if (artistBlock != null && artistCanvas != null)
                SetupMarquee(artistBlock, artistCanvas);

            if (img != null && albumCover != null)
            {
                albumCover.Source = img;

                if (UseAdaptiveAlbumColor)
                    ApplyAdaptiveGlass(img);

                App.VisualizerInstance?.UpdateMedia(title, img, isPlaying);
            }
            else
{
            if (albumCover != null)
                albumCover.Source = null;

            ResetGlassColor();
            App.VisualizerInstance?.UpdateMedia(title, null, isPlaying);
        }
        }


        private void ExecuteMeltingTransition(Action onMidpointSwap)
        {
            var albumCover = FindName("AlbumCover") as Image;
            var albumScale = FindName("AlbumCoverTrackScale") as ScaleTransform;
            var title = FindName("TrackTitle") as TextBlock;
            var titleTranslate = FindName("TitleTrackTranslate") as TranslateTransform;
            var artist = FindName("TrackArtist") as TextBlock;
            var artistTranslate = FindName("ArtistTranslate") as TranslateTransform;

            // If the per-element animation targets are unavailable, keep the
            // track change functional rather than blocking the media update.
            if (albumCover == null || albumScale == null ||
                title == null || titleTranslate == null ||
                artist == null || artistTranslate == null)
            {
                onMidpointSwap();
                return;
            }

            var exitDuration = TimeSpan.FromMilliseconds(145);
            var enterDuration = TimeSpan.FromMilliseconds(230);
            bool swapped = false;

            // Album artwork: subtle shrink + fade.
            var albumFadeOut = new DoubleAnimation(0.0, exitDuration)
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            };
            var albumScaleOut = new DoubleAnimation(0.88, exitDuration)
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
            };

            // Title: vertical slide, deliberately different from the artist.
            var titleFadeOut = new DoubleAnimation(0.0, exitDuration)
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
            };
            var titleSlideOut = new DoubleAnimation(-9.0, exitDuration)
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            };

            // Artist: horizontal drift, smaller and softer than the title.
            var artistFadeOut = new DoubleAnimation(0.0, exitDuration)
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
            };
            var artistSlideOut = new DoubleAnimation(13.0, exitDuration)
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            };

            titleFadeOut.Completed += (s, e) =>
            {
                if (swapped) return;
                swapped = true;

                onMidpointSwap();

                // Reset all three elements for their individual entrances.
                albumCover.Opacity = 0.0;
                albumScale.ScaleX = 0.88;
                albumScale.ScaleY = 0.88;

                title.Opacity = 0.0;
                titleTranslate.X = 0.0;
                titleTranslate.Y = 10.0;

                artist.Opacity = 0.0;
                artistTranslate.X = -11.0;
                artistTranslate.Y = 0.0;

                var albumFadeIn = new DoubleAnimation(1.0, enterDuration)
                {
                    EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
                };
                var albumScaleIn = new DoubleAnimation(1.0, enterDuration)
                {
                    EasingFunction = new BackEase { Amplitude = 0.18, EasingMode = EasingMode.EaseOut }
                };

                var titleFadeIn = new DoubleAnimation(1.0, enterDuration)
                {
                    EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
                };
                var titleSlideIn = new DoubleAnimation(0.0, enterDuration)
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };

                var artistFadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(205))
                {
                    BeginTime = TimeSpan.FromMilliseconds(35),
                    EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
                };
                var artistSlideIn = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(205))
                {
                    BeginTime = TimeSpan.FromMilliseconds(35),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };

                albumCover.BeginAnimation(OpacityProperty, albumFadeIn);
                albumScale.BeginAnimation(ScaleTransform.ScaleXProperty, albumScaleIn);
                albumScale.BeginAnimation(ScaleTransform.ScaleYProperty, albumScaleIn.Clone());

                title.BeginAnimation(OpacityProperty, titleFadeIn);
                titleTranslate.BeginAnimation(TranslateTransform.YProperty, titleSlideIn);

                artist.BeginAnimation(OpacityProperty, artistFadeIn);
                artistTranslate.BeginAnimation(TranslateTransform.XProperty, artistSlideIn);
            };

            albumCover.BeginAnimation(OpacityProperty, albumFadeOut);
            albumScale.BeginAnimation(ScaleTransform.ScaleXProperty, albumScaleOut);
            albumScale.BeginAnimation(ScaleTransform.ScaleYProperty, albumScaleOut.Clone());

            title.BeginAnimation(OpacityProperty, titleFadeOut);
            titleTranslate.BeginAnimation(TranslateTransform.YProperty, titleSlideOut);

            artist.BeginAnimation(OpacityProperty, artistFadeOut);
            artistTranslate.BeginAnimation(TranslateTransform.XProperty, artistSlideOut);
        }


        private void SetupMarquee(TextBlock textBlock, Canvas parentCanvas)
        {
            // Stop any previous marquee animation.
            textBlock.BeginAnimation(Canvas.LeftProperty, null);
            Canvas.SetLeft(textBlock, 0);

            Dispatcher.BeginInvoke(
                DispatcherPriority.Loaded,
                new Action(() =>
                {
                    parentCanvas.UpdateLayout();

                    double canvasWidth = parentCanvas.ActualWidth;

                    if (canvasWidth <= 0)
                        return;

                    // Measure the complete text without the Canvas width constraint.
                    textBlock.Measure(new Size(
                        double.PositiveInfinity,
                        double.PositiveInfinity));

                    double textWidth = textBlock.DesiredSize.Width;

                    if (textWidth <= 0)
                        return;

                    if (textWidth > canvasWidth)
                    {
                        double scrollDistance = textWidth - canvasWidth + 12;

                        var animation = new DoubleAnimation
                        {
                            From = 0,
                            To = -scrollDistance,

                            // Approximately 20 pixels per second.
                            Duration = TimeSpan.FromSeconds(
                                Math.Max(2.0, scrollDistance / 20.0)),

                            // Short pause before scrolling starts.
                            BeginTime = TimeSpan.FromMilliseconds(200),

                            AutoReverse = true,
                            RepeatBehavior = RepeatBehavior.Forever,

                            EasingFunction = new CubicEase
                            {
                                EasingMode = EasingMode.EaseInOut
                            }
                        };

                        textBlock.BeginAnimation(
                            Canvas.LeftProperty,
                            animation);
                    }
                    else
                    {
                        // Center short text instead of leaving it left-aligned.
                        Canvas.SetLeft(
                            textBlock,
                            Math.Max(0, (canvasWidth - textWidth) / 2.0));
                    }
                }));
        }


        private void ApplyAdaptiveGlass(BitmapSource bitmap)
        {
            var overlay = FindName("AccentOverlayBorder") as Border;
            if (overlay == null) return;

            Color accent = AccentExtractor.ExtractDominantColor(bitmap);

            var brush = new LinearGradientBrush
            {
                StartPoint = new System.Windows.Point(0, 0),
                EndPoint = new System.Windows.Point(1, 1)
            };

            brush.GradientStops.Add(
                new GradientStop(
                    Color.FromArgb(85, accent.R, accent.G, accent.B), 0.0));

            brush.GradientStops.Add(
                new GradientStop(
                    Color.FromArgb(
                        25,
                        (byte)(accent.R / 2),
                        (byte)(accent.G / 2),
                        (byte)(accent.B / 2)), 1.0));

            overlay.Background = brush;

            var fadeIn = new DoubleAnimation(
                1.0,
                TimeSpan.FromMilliseconds(300));

            overlay.BeginAnimation(OpacityProperty, fadeIn);

            // Only Adaptive visualizer mode follows album artwork.
            if (SettingsConfig.Current.VisualizerTheme == "Adaptive")
            {
                App.VisualizerInstance?.SetVisualizerColor(accent);
            }
        }

        private void ResetGlassColor()
        {
            var overlay = FindName("AccentOverlayBorder") as Border;
            if (overlay == null) return;

            var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(200));
            overlay.BeginAnimation(OpacityProperty, fadeOut);
        }

        #region Media Controls Click Handlers

        private async void BtnPrev_Click(object sender, RoutedEventArgs e)
        {
            _hideTimer?.Stop();
            _hideTimer?.Start();
            if (_currentSession != null)
            {
                await _currentSession.TrySkipPreviousAsync();
            }
        }

        private async void BtnPlayPause_Click(object sender, RoutedEventArgs e)
        {
            _hideTimer?.Stop();
            _hideTimer?.Start();
            if (_currentSession != null)
            {
                await _currentSession.TryTogglePlayPauseAsync();
            }
        }

        private async void BtnNext_Click(object sender, RoutedEventArgs e)
        {
            _hideTimer?.Stop();
            _hideTimer?.Start();
            if (_currentSession != null)
            {
                await _currentSession.TrySkipNextAsync();
            }
        }

        #endregion

        #region Animations & Mouse Events

       public void ShowAndTriggerTimer()
{
    // Do not show the Media Flyout when disabled.
    if (!SettingsConfig.Current.EnableMediaFlyout)
    {
        _hideTimer?.Stop();
        AnimateOut();
        return;
    }

    // Do not show the Media Flyout during games or fullscreen apps.
    if (FullscreenHelper.IsGameOrFullscreenActive())
    {
        return;
    }

    AnimateIn();
    UpdateDurationFromSettings();
    _hideTimer?.Stop();
    _hideTimer?.Start();
}
        private void AnimateIn()
{
    _isCardVisible = true;
    ApplyPlacementSettings();

    try
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
    }
    catch { }

    var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(240))
    {
        EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
    };

    var slideUp = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(280))
    {
        EasingFunction = new CircleEase { EasingMode = EasingMode.EaseOut }
    };

    BeginAnimation(OpacityProperty, fadeIn);
    CardTranslate.BeginAnimation(TranslateTransform.YProperty, slideUp);
}
        private void AnimateOut()
        {
            _isCardVisible = false;
            var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(250))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
            };

            var slideDown = new DoubleAnimation(15.0, TimeSpan.FromMilliseconds(250))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
            };

            BeginAnimation(OpacityProperty, fadeOut);
            CardTranslate.BeginAnimation(TranslateTransform.YProperty, slideDown);
        }

        private void Window_MouseEnter(object sender, MouseEventArgs e)
        {
            _isMouseOver = true;
            _hideTimer?.Stop();
        }

        private void Window_MouseLeave(object sender, MouseEventArgs e)
        {
            _isMouseOver = false;
            _hideTimer?.Start();
        }

        private void Window_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            Application.Current.Shutdown();
        }

        #endregion
        protected override void OnClosed(EventArgs e)
        {
            _isClosing = true;
            _hideTimer?.Stop();

            _sessionRecoveryTimer?.Stop();
            _sessionRecoveryTimer = null;

            if (_currentSession != null)
            {
                try
                {
                    _currentSession.MediaPropertiesChanged -=
                        OnMediaPropertiesChanged;
                    _currentSession.PlaybackInfoChanged -=
                        OnPlaybackInfoChanged;
                }
                catch
                {
                }
            }

            _currentSession = null;
            _sessionManager = null;

            try
            {
                _sessionSyncGate.Dispose();
            }
            catch
            {
            }

            base.OnClosed(e);
        }

    }
}



