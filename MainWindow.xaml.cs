using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using System.Windows.Input;
using Microsoft.Extensions.DependencyInjection;
using System.Windows.Media.Effects;

namespace RoundSoundMimic;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    private MainViewModel? _viewModel;
    private Services.IAudioProcessingService? _audioService;
    private Services.ITrayIconService? _trayService;
    private Services.VinylVisualizer? _visualizer;
    private Canvas? _drawingCanvas;
    private Canvas? _eqCanvas;
    private Popup? _configPopup;
    private Popup? _menuPopup;
    private Popup? _queuePopup;
    private AppConfig _config = new();
    private DispatcherTimer? _eqTimer;
    private DispatcherTimer? _vinylTimer;

    // The vinyl spin is advanced from code (rather than a XAML Storyboard) so it can
    // be frozen exactly where it is whenever playback stops or pauses. A wall-clock
    // Stopwatch is the time source so the rotation speed stays constant regardless of
    // DispatcherTimer jitter.
    private readonly System.Diagnostics.Stopwatch _vinylClock = System.Diagnostics.Stopwatch.StartNew();
    private TimeSpan _lastVinylTick;
    private double _vinylAngle;
    private bool _vinylSpinning;
    private const double VinylDegreesPerSecond = 360.0 / 15.0; // one revolution per 15 s

    // Lyrics pane geometry. The circle keeps its 720px column so opening the pane
    // extends the window to the right instead of moving the disc.
    private const double PlayerWidth = 720;
    private const double LyricsPaneWidth = 360;
    private bool _lyricsPaneVisible;

    // Parameterless constructor for WPF XAML loader
    public MainWindow()
    {
        // For design-time support and when created directly by WPF
        if (System.ComponentModel.DesignerProperties.GetIsInDesignMode(this))
        {
            InitializeComponent();
            return;
        }

        // At runtime, get services from the application's service provider
        var serviceProvider = ((App)Application.Current).ServiceProvider;
        _viewModel = serviceProvider.GetRequiredService<MainViewModel>();
        _audioService = serviceProvider.GetRequiredService<Services.IAudioProcessingService>();
        _trayService = serviceProvider.GetRequiredService<Services.ITrayIconService>();
        
        InitializeComponent();
        
        // Set the data context for binding
        DataContext = _viewModel;
        
        _drawingCanvas = FindName("DrawingCanvas") as Canvas;
        _eqCanvas = FindName("EqCanvas") as Canvas;
        _configPopup = FindName("ConfigPopup") as Popup;
        _menuPopup = FindName("MenuPopup") as Popup;
        _queuePopup = FindName("QueuePopup") as Popup;
        if (_menuPopup is not null)
        {
            _menuPopup.DataContext = _viewModel;
        }
        if (_queuePopup is not null)
        {
            _queuePopup.DataContext = _viewModel;
            _queuePopup.PlacementTarget = QueueButton;
        }

        // Initialize tray icon
        var iconImage = FindResource("AppIcon") as ImageSource;
        if (iconImage is not null)
        {
            _trayService.InitializeTrayIcon(iconImage);
        }

        // Route the vinyl/EQ rendering to a dedicated visualizer service so the
        // window class stays focused on interaction wiring rather than drawing.
        _visualizer = new Services.VinylVisualizer();
        var eqSpikeBrush = FindResource("EqSpikeBrush") as Brush;
        _visualizer.Bind(
            _eqCanvas,
            FindName("ProgressRing") as Ellipse,
            FindName("InnerCircle") as FrameworkElement,
            FindName("BandPath") as Path,
            FindName("EqGlowEffect") as DropShadowEffect,
            eqSpikeBrush,
            _audioService);

        // The vinyl spin is advanced from code-behind so it can be frozen whenever
        // playback stops or is paused (see UpdateVinylSpin / OnVinylTimerTick).
        _vinylTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(16) // ~60 FPS
        };
        _vinylTimer.Tick += OnVinylTimerTick;

        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        }
        if (_drawingCanvas is not null)
        {
            _drawingCanvas.Loaded += (_, _) => _visualizer?.OnCanvasLoaded();
            _drawingCanvas.SizeChanged += (_, _) => _visualizer?.OnCanvasSizeChanged();
        }

        if (FindName("InnerCircle") is FrameworkElement innerCircle)
        {
            innerCircle.SizeChanged += (_, _) => _visualizer?.OnInnerCircleSizeChanged();
        }

        // Subscribe to audio service events
        if (_audioService != null)
        {
            _audioService.EqValuesUpdated += OnEqValuesUpdated;
        }

        Loaded += OnLoaded;

        _eqTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(33) // ~30 FPS for smoother animation
        };
        _eqTimer.Tick += (_, _) => _audioService?.UpdateEqAnimation();
    }

    private void OnEqValuesUpdated(double[] eqValues)
    {
        // Update the equalizer visualization on the UI thread
        Dispatcher.Invoke(() =>
        {
            _visualizer?.OnEqValuesUpdated();
        });
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_viewModel != null && _audioService != null && _eqTimer != null)
        {
            await _viewModel.LoadConfigAsync();
            _visualizer?.OnCanvasLoaded();
            _audioService.StartCapture();
            _eqTimer.Start();
            _viewModel.OnLoaded();

            // Start the vinyl spin clock; the disc only advances while a track is
            // actually playing (see UpdateVinylSpin / OnVinylTimerTick).
            _lastVinylTick = _vinylClock.Elapsed;
            _vinylTimer?.Start();
            UpdateVinylSpin();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _trayService?.Dispose();
        _audioService?.StopCapture();
        _vinylTimer?.Stop();
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _viewModel?.OnClosed();
        base.OnClosed(e);
    }




    private void Window_OnMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_menuPopup is null)
        {
            return;
        }

        _menuPopup.IsOpen = true;
        e.Handled = true;
    }

    private void OpenConfigButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (_configPopup is null)
        {
            return;
        }

        _configPopup.IsOpen = true;
    }

    private void ExitButton_OnClick(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void MinimizeButton_OnClick(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
        Hide();
    }

    private void QueueButton_OnClick(object sender, RoutedEventArgs e)
    {
        ToggleQueuePopup();
    }

    /// <summary>Opens or closes the queue popup (Queue button and Q hotkey).</summary>
    private void ToggleQueuePopup()
    {
        if (_queuePopup is null)
        {
            return;
        }

        _queuePopup.IsOpen = !_queuePopup.IsOpen;
    }

    private void LyricsTabButton_OnClick(object sender, RoutedEventArgs e)
    {
        _viewModel?.ToggleLyricsPane();
    }

    private void LyricsMenuButton_OnClick(object sender, RoutedEventArgs e)
    {
        _viewModel?.ToggleLyricsPane();
        if (_menuPopup is not null)
        {
            _menuPopup.IsOpen = false;
        }
    }

    /// <summary>
    /// Grows or shrinks the window for the lyrics pane. The size change itself is
    /// instant: animating Width on a window with AllowsTransparency forces a layered
    /// window recomposition on every frame and hitches. Only the pane content fades in.
    /// </summary>
    private void ApplyLyricsPaneState()
    {
        var open = _viewModel?.IsLyricsPaneOpen == true;
        if (open == _lyricsPaneVisible)
        {
            return;
        }

        _lyricsPaneVisible = open;

        if (open)
        {
            LyricsPane.BeginAnimation(OpacityProperty, null);
            LyricsPane.Visibility = Visibility.Visible;
            LyricsPaneColumn.Width = new GridLength(LyricsPaneWidth);
            Width = PlayerWidth + LyricsPaneWidth;
            ClampLyricsPaneToWorkArea();
            LyricsPane.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(
                0, 1, TimeSpan.FromMilliseconds(160)));
        }
        else
        {
            // Drop any fade still running so a quick close cannot leave a half-faded
            // pane on screen after the column is gone.
            LyricsPane.BeginAnimation(OpacityProperty, null);
            LyricsPane.Visibility = Visibility.Collapsed;
            LyricsPaneColumn.Width = new GridLength(0);
            Width = PlayerWidth;
        }
    }

    /// <summary>
    /// Keeps the expanded window inside the current monitor's work area. A mini player
    /// is usually parked in a corner, so growing it to the right would otherwise put
    /// the new pane off screen; shifting the window left is the least surprising fix.
    /// </summary>
    private void ClampLyricsPaneToWorkArea()
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        var screen = Forms.Screen.FromHandle(handle);
        var dpi = VisualTreeHelper.GetDpi(this);
        var work = screen.WorkingArea;
        var left = work.Left / dpi.DpiScaleX;
        var right = work.Right / dpi.DpiScaleX;

        if (Left + Width > right)
        {
            Left = Math.Max(left, right - Width);
        }
    }

    /// <summary>
    /// Fades the new line in when the highlight moves. A hard cut every few seconds
    /// reads as a glitch; a short fade reads as the lyric arriving with the music.
    /// </summary>
    private void FadeInLyricLine()
    {
        if (!_lyricsPaneVisible)
        {
            return;
        }

        LyricsThreeLines.BeginAnimation(OpacityProperty, null);
        LyricsThreeLines.Opacity = 1;
        LyricsThreeLines.BeginAnimation(
            OpacityProperty,
            new System.Windows.Media.Animation.DoubleAnimation(0.25, 1, TimeSpan.FromMilliseconds(190))
            {
                EasingFunction = new System.Windows.Media.Animation.QuadraticEase
                {
                    EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut
                }
            });
    }

    private void QueuePopup_OnOpened(object? sender, EventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        _viewModel.IsQueueOpen = true;
        _ = _viewModel.RefreshQueueAsync();
        ScrollQueueToCurrent();
    }

    private void QueuePopup_OnClosed(object? sender, EventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.IsQueueOpen = false;
        }
    }

    private void QueuePopup_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _queuePopup is not null)
        {
            _queuePopup.IsOpen = false;
            e.Handled = true;
        }
    }

    private void Window_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed)
        {
            return;
        }

        if (e.OriginalSource is DependencyObject source && IsInteractiveElement(source))
        {
            return;
        }

        try
        {
            DragMove();
        }
        catch
        {
        }
    }

    private static bool IsInteractiveElement(DependencyObject source)
    {
        var current = source;
        while (current is not null)
        {
            if (current is ButtonBase or TextBoxBase or Popup or Slider)
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }








    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsPlaying))
        {
            UpdateVinylSpin();
        }
        else if (e.PropertyName == nameof(MainViewModel.QueueItems) && _queuePopup?.IsOpen == true)
        {
            // The binding has not necessarily generated the new containers yet,
            // so scroll once the layout pass has run.
            Dispatcher.BeginInvoke(new Action(ScrollQueueToCurrent), DispatcherPriority.Loaded);
        }
        else if (e.PropertyName == nameof(MainViewModel.IsLyricsPaneOpen))
        {
            ApplyLyricsPaneState();
        }
        else if (e.PropertyName == nameof(MainViewModel.CurrentLyricText))
        {
            FadeInLyricLine();
        }
    }

    /// <summary>
    /// Centers the playing queue entry in the popup. The first open used to start at
    /// the top of a long queue, which forced the user to scroll down to find the
    /// current track.
    /// </summary>
    private void ScrollQueueToCurrent()
    {
        if (_viewModel is null || _queuePopup?.IsOpen != true || QueueScrollViewer is null || QueueItemsControl is null)
        {
            return;
        }

        var current = _viewModel.QueueItems.FirstOrDefault(item => item.IsCurrent);
        if (current is null)
        {
            return;
        }

        QueueItemsControl.UpdateLayout();
        if (QueueItemsControl.ItemContainerGenerator.ContainerFromItem(current) is not FrameworkElement container)
        {
            return;
        }

        try
        {
            var position = container.TransformToAncestor(QueueScrollViewer).Transform(new Point(0, 0));
            var centered = QueueScrollViewer.VerticalOffset + position.Y -
                           (QueueScrollViewer.ViewportHeight - container.ActualHeight) / 2;
            QueueScrollViewer.ScrollToVerticalOffset(Math.Clamp(centered, 0, QueueScrollViewer.ScrollableHeight));
        }
        catch
        {
            container.BringIntoView();
        }
    }

    /// <summary>
    /// Enables or freezes the vinyl spin to match playback. The current angle is kept
    /// when the spin stops so the disc resumes from the same position instead of
    /// snapping back to the top.
    /// </summary>
    private void UpdateVinylSpin()
    {
        _vinylSpinning = _viewModel?.IsPlaying == true;

        // Reset the delta baseline so the time spent paused is not applied to the
        // angle in one jump when the spin resumes.
        _lastVinylTick = _vinylClock.Elapsed;
    }

    /// <summary>
    /// Advances the album-art / groove rotation by the time elapsed since the last
    /// tick, but only while playback is running. The delta is clamped so a stalled UI
    /// thread (artwork decode, system sleep) cannot make the cover visibly jump.
    /// The play state is also re-read here as a safety net: the spin must never stay
    /// frozen (or keep turning) just because a change notification was missed.
    /// </summary>
    private void OnVinylTimerTick(object? sender, EventArgs e)
    {
        var now = _vinylClock.Elapsed;
        var delta = now - _lastVinylTick;
        _lastVinylTick = now;

        var isPlaying = _viewModel?.IsPlaying == true;
        if (isPlaying != _vinylSpinning)
        {
            // State changed without a notification: adopt it and start from a fresh
            // delta on the next tick so the missed interval is not applied at once.
            _vinylSpinning = isPlaying;
            return;
        }

        if (!_vinylSpinning || delta <= TimeSpan.Zero)
        {
            return;
        }

        var seconds = Math.Min(delta.TotalSeconds, 0.1);
        _vinylAngle = (_vinylAngle + VinylDegreesPerSecond * seconds) % 360.0;
        AlbumArtRotate.Angle = _vinylAngle;
        VinylGrooveRotate.Angle = _vinylAngle;
    }

    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        // Never steal keys from the config popup (its text boxes need Space, etc.).
        // The same applies while the queue popup is open: Space on a focused queue
        // button must activate that button, not toggle playback.
        if (_configPopup?.IsOpen == true || _queuePopup?.IsOpen == true || Keyboard.FocusedElement is TextBoxBase)
        {
            // The queue popup swallows the plain hotkeys, but Escape and Q still
            // close it (Q is documented as a toggle, so it must work both ways).
            if (_configPopup?.IsOpen != true
                && _queuePopup?.IsOpen == true
                && (e.Key == Key.Escape || e.Key == Key.Q))
            {
                _queuePopup.IsOpen = false;
                e.Handled = true;
            }
            return;
        }

        switch (e.Key)
        {
            case Key.Space:
                _viewModel.PlayPauseExecute();
                e.Handled = true;
                break;
            case Key.Left:
                _viewModel.SeekRelativeExecute(-10);
                e.Handled = true;
                break;
            case Key.Right:
                _viewModel.SeekRelativeExecute(10);
                e.Handled = true;
                break;
            case Key.Up:
                _viewModel.AdjustVolumeExecute(5);
                e.Handled = true;
                break;
            case Key.Down:
                _viewModel.AdjustVolumeExecute(-5);
                e.Handled = true;
                break;
            case Key.PageUp:
                _viewModel.PrevExecute();
                e.Handled = true;
                break;
            case Key.PageDown:
                _viewModel.NextExecute();
                e.Handled = true;
                break;
            case Key.F:
                _viewModel.ToggleFavoriteExecute();
                e.Handled = true;
                break;
            case Key.L:
                _viewModel.ToggleLyricsPane();
                e.Handled = true;
                break;
            case Key.Q:
                ToggleQueuePopup();
                e.Handled = true;
                break;
        }
    }
    private void CloseButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (_configPopup is not null)
        {
            _configPopup.IsOpen = false;
        }
    }
}
