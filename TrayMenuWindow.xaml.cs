using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using SpotifyDynamicIsland.Models;
using SpotifyDynamicIsland.Services;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace SpotifyDynamicIsland
{
    /// <summary>
    /// Frameless WinUI 3 Fluent Dark tray popup window replacing the legacy
    /// WinForms <see cref="WinForms.ContextMenuStrip"/>.
    /// </summary>
    public partial class TrayMenuWindow : Window
    {
        private static readonly int[] LyricOffsetOptions = { -500, -250, 0, 250, 500 };

        // Matches RootHost Margin="20,14,20,26" so the DropShadowEffect has room without clipping.
        private const double ShadowMarginLeft = 20;
        private const double ShadowMarginTop = 14;
        private const double ShadowMarginRight = 20;
        private const double ShadowMarginBottom = 26;
        private const double WorkAreaPadding = 8;

        private static readonly Brush NeutralBadgeBackground = CreateFrozenBrush(0x10, 0xFF, 0xFF, 0xFF);
        private static readonly Brush NeutralBadgeForeground = CreateFrozenBrush(0xFF, 0x9A, 0x9A, 0xA6);
        private static readonly Brush GreenBadgeBackground = CreateFrozenBrush(0x33, 0x1D, 0xB9, 0x54);
        private static readonly Brush GreenBadgeForeground = CreateFrozenBrush(0xFF, 0x1E, 0xD7, 0x60);

        private readonly AppSettings _settings;
        private readonly SettingsService _settingsService;
        private readonly MediaService _mediaService;
        private readonly UpdateService _updateService;
        private readonly Func<bool> _isMainWindowVisible;
        private readonly Action _toggleMainWindow;
        private readonly Action _refreshMainWindow;
        private readonly Action _exitApplication;
        private readonly Action _applyUpdateAndRestart;

        private readonly List<(int OffsetMs, Button Button)> _offsetButtons = new();
        private readonly List<(int MonitorIndex, Button Button)> _monitorButtons = new();

        private bool _isPositioning;
        private bool _isClosing;
        private bool _isUpdateRestarting;

        public TrayMenuWindow(
            AppSettings settings,
            SettingsService settingsService,
            MediaService mediaService,
            UpdateService updateService,
            Func<bool> isMainWindowVisible,
            Action toggleMainWindow,
            Action refreshMainWindow,
            Action exitApplication,
            Action applyUpdateAndRestart)
        {
            ArgumentNullException.ThrowIfNull(settings);
            ArgumentNullException.ThrowIfNull(settingsService);
            ArgumentNullException.ThrowIfNull(mediaService);
            ArgumentNullException.ThrowIfNull(updateService);
            ArgumentNullException.ThrowIfNull(isMainWindowVisible);
            ArgumentNullException.ThrowIfNull(toggleMainWindow);
            ArgumentNullException.ThrowIfNull(refreshMainWindow);
            ArgumentNullException.ThrowIfNull(exitApplication);
            ArgumentNullException.ThrowIfNull(applyUpdateAndRestart);

            _settings = settings;
            _settingsService = settingsService;
            _mediaService = mediaService;
            _updateService = updateService;
            _isMainWindowVisible = isMainWindowVisible;
            _toggleMainWindow = toggleMainWindow;
            _refreshMainWindow = refreshMainWindow;
            _exitApplication = exitApplication;
            _applyUpdateAndRestart = applyUpdateAndRestart;

            InitializeComponent();
            BuildOffsetPills();

            _updateService.StateChanged += OnUpdateServiceStateChanged;
            Closed += OnWindowClosed;
        }

        private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(a, r, g, b));
            brush.Freeze();
            return brush;
        }

        /// <summary>
        /// Refreshes live menu state, positions the popup cleanly near the cursor
        /// inside the target screen's <see cref="WinForms.Screen.WorkingArea"/>,
        /// focuses it for click-away / Escape dismissal, and plays the entrance animation.
        /// </summary>
        public void ShowNearCursor()
        {
            if (_isClosing)
            {
                return;
            }

            RefreshVisibilityItem();
            RefreshCheckmarks();
            RefreshOffsetPills();
            RebuildMonitorPills();
            RefreshUpdateRow();

            Drawing.Point cursorPx = WinForms.Cursor.Position;
            WinForms.Screen screen = WinForms.Screen.FromPoint(cursorPx);

            _isPositioning = true;
            try
            {
                CardBorder.BeginAnimation(OpacityProperty, null);
                CardSlide.BeginAnimation(TranslateTransform.YProperty, null);
                CardBorder.Opacity = 0;
                CardSlide.Y = 6;

                DpiScale initialDpi = VisualTreeHelper.GetDpi(this);
                double initScaleX = initialDpi.DpiScaleX > 0 ? initialDpi.DpiScaleX : 1.0;
                double initScaleY = initialDpi.DpiScaleY > 0 ? initialDpi.DpiScaleY : 1.0;

                Left = screen.WorkingArea.Left / initScaleX;
                Top = screen.WorkingArea.Top / initScaleY;

                if (!IsVisible)
                {
                    Show();
                }

                UpdateLayout();

                PositionWithinWorkArea(cursorPx, screen);

                nint hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd != IntPtr.Zero)
                {
                    SetForegroundWindow(hwnd);
                    // KB135788: force a message-queue cycle so the shell releases tray focus cleanly.
                    PostMessage(hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);
                }

                Activate();
                Focus();
            }
            finally
            {
                _isPositioning = false;
            }

            PlayEntranceAnimation();
        }

        private void PositionWithinWorkArea(Drawing.Point cursorPx, WinForms.Screen screen)
        {
            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
            double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

            double cursorX = cursorPx.X / scaleX;
            double cursorY = cursorPx.Y / scaleY;

            Drawing.Rectangle workPx = screen.WorkingArea;
            double workLeft = workPx.Left / scaleX;
            double workTop = workPx.Top / scaleY;
            double workRight = workPx.Right / scaleX;
            double workBottom = workPx.Bottom / scaleY;

            double cardWidth = Math.Max(0, ActualWidth - ShadowMarginLeft - ShadowMarginRight);
            double cardHeight = Math.Max(0, ActualHeight - ShadowMarginTop - ShadowMarginBottom);

            // Right-align slightly toward the tray icon and open upward above the taskbar.
            double cardLeft = cursorX - cardWidth + 16;
            double cardTop = cursorY - cardHeight - 10;

            // If invoked from inside Windows' hidden-icons tray overflow flyout, anchor
            // the menu just above the overflow window (when space permits) so the two popups
            // never overlap and moving onto the menu naturally dismisses the system flyout.
            if (TryGetVisibleTrayOverflowRect(out RECT overflowPx) &&
                cursorPx.X >= overflowPx.Left && cursorPx.X <= overflowPx.Right &&
                cursorPx.Y >= overflowPx.Top && cursorPx.Y <= overflowPx.Bottom)
            {
                double overflowTop = overflowPx.Top / scaleY;
                double overflowRight = overflowPx.Right / scaleX;
                double aboveOverflowTop = overflowTop - cardHeight - 6;

                if (aboveOverflowTop >= workTop + WorkAreaPadding)
                {
                    cardTop = aboveOverflowTop;
                    cardLeft = overflowRight - cardWidth;
                }
            }

            // If docked at top (cursor in upper half and no space above), open below the cursor.
            if (cardTop < workTop + WorkAreaPadding && cursorY < (workTop + workBottom) / 2.0)
            {
                cardTop = cursorY + 10;
            }

            double maxCardLeft = Math.Max(workLeft + WorkAreaPadding, workRight - WorkAreaPadding - cardWidth);
            double maxCardTop = Math.Max(workTop + WorkAreaPadding, workBottom - WorkAreaPadding - cardHeight);

            cardLeft = Math.Clamp(cardLeft, workLeft + WorkAreaPadding, maxCardLeft);
            cardTop = Math.Clamp(cardTop, workTop + WorkAreaPadding, maxCardTop);

            Left = Math.Round(cardLeft - ShadowMarginLeft);
            Top = Math.Round(cardTop - ShadowMarginTop);
        }

        private void PlayEntranceAnimation()
        {
            var duration = new Duration(TimeSpan.FromMilliseconds(110));
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

            var fadeIn = new DoubleAnimation(0.0, 1.0, duration)
            {
                EasingFunction = ease,
            };
            var slideUp = new DoubleAnimation(6.0, 0.0, duration)
            {
                EasingFunction = ease,
            };

            CardBorder.BeginAnimation(OpacityProperty, fadeIn);
            CardSlide.BeginAnimation(TranslateTransform.YProperty, slideUp);
        }

        // ------------------------------------------------------------------
        //  UI state builders & refreshers
        // ------------------------------------------------------------------

        private void BuildOffsetPills()
        {
            Style? pillStyle = TryFindResource("SegmentedPillButtonStyle") as Style;
            OffsetButtonsHost.Children.Clear();
            _offsetButtons.Clear();

            foreach (int offsetMs in LyricOffsetOptions)
            {
                int capturedOffset = offsetMs;
                string label = capturedOffset > 0 ? $"+{capturedOffset}" : capturedOffset.ToString();

                var button = new Button
                {
                    Content = label,
                    Style = pillStyle,
                };
                button.Click += (_, _) =>
                {
                    _settings.LyricsOffsetMs = capturedOffset;
                    _settingsService.Save(_settings);
                    _refreshMainWindow();
                    RefreshOffsetPills();
                };

                OffsetButtonsHost.Children.Add(button);
                _offsetButtons.Add((capturedOffset, button));
            }
        }

        private void RebuildMonitorPills()
        {
            WinForms.Screen[] screens = WinForms.Screen.AllScreens;
            MonitorButtonsHost.Children.Clear();
            _monitorButtons.Clear();

            if (screens.Length <= 1)
            {
                MonitorSection.Visibility = Visibility.Collapsed;
                return;
            }

            MonitorSection.Visibility = Visibility.Visible;
            MonitorButtonsHost.Columns = screens.Length <= 3 ? screens.Length : 2;

            Style? pillStyle = TryFindResource("SegmentedPillButtonStyle") as Style;
            int activeMonitor = Math.Clamp(_settings.MonitorIndex, 0, screens.Length - 1);

            for (int i = 0; i < screens.Length; i++)
            {
                int capturedIndex = i;
                var button = new Button
                {
                    Content = Strings.MonitorNumber(capturedIndex + 1),
                    Style = pillStyle,
                    Tag = capturedIndex == activeMonitor ? "Active" : null,
                };
                button.Click += (_, _) =>
                {
                    _settings.MonitorIndex = capturedIndex;
                    _settingsService.Save(_settings);
                    _refreshMainWindow();
                    RefreshMonitorPills();
                };

                MonitorButtonsHost.Children.Add(button);
                _monitorButtons.Add((capturedIndex, button));
            }
        }

        private void RefreshVisibilityItem()
        {
            bool isVisible = _isMainWindowVisible();
            ToggleVisibilityText.Text = isVisible ? Strings.Hide : Strings.Show;
            ToggleVisibilityIcon.Text = isVisible ? "\uED1A" : "\uE7B3";
        }

        private void RefreshCheckmarks()
        {
            SpotifyOnlyCheck.Visibility = _settings.SpotifyOnly ? Visibility.Visible : Visibility.Collapsed;
            LyricsCollapsedCheck.Visibility = _settings.ShowLyricsInCollapsed ? Visibility.Visible : Visibility.Collapsed;
            AutoHidePausedCheck.Visibility = _settings.AutoHideWhenPaused ? Visibility.Visible : Visibility.Collapsed;
            StartWithWindowsCheck.Visibility = _settings.StartWithWindows ? Visibility.Visible : Visibility.Collapsed;
        }

        private void RefreshOffsetPills()
        {
            foreach ((int offsetMs, Button button) in _offsetButtons)
            {
                button.Tag = offsetMs == _settings.LyricsOffsetMs ? "Active" : null;
            }
        }

        private void RefreshMonitorPills()
        {
            foreach ((int monitorIndex, Button button) in _monitorButtons)
            {
                button.Tag = monitorIndex == _settings.MonitorIndex ? "Active" : null;
            }
        }

        private void RefreshUpdateRow()
        {
            UpdateStatus status = _updateService.Status;
            string currentVersion = _updateService.CurrentVersion;
            string availableVersion = string.IsNullOrWhiteSpace(_updateService.AvailableVersion)
                ? currentVersion
                : _updateService.AvailableVersion!;

            bool isReady = status == UpdateStatus.ReadyToRestart;
            bool isBusy = status is UpdateStatus.Checking or UpdateStatus.Downloading;

            string text;
            string badgeVersion;

            switch (status)
            {
                case UpdateStatus.Checking:
                    text = Strings.CheckingUpdates;
                    badgeVersion = currentVersion;
                    break;
                case UpdateStatus.Downloading:
                    text = Strings.DownloadingUpdate(_updateService.DownloadProgress);
                    badgeVersion = availableVersion;
                    break;
                case UpdateStatus.ReadyToRestart:
                    text = Strings.UpdateAndRestart;
                    badgeVersion = availableVersion;
                    break;
                case UpdateStatus.UpToDate:
                    text = Strings.AppUpToDate;
                    badgeVersion = currentVersion;
                    break;
                case UpdateStatus.NotInstalled:
                    text = Strings.NotInstalledVersion;
                    badgeVersion = currentVersion;
                    break;
                case UpdateStatus.Error:
                    text = Strings.UpdateCheckFailed;
                    badgeVersion = currentVersion;
                    break;
                case UpdateStatus.Idle:
                default:
                    text = Strings.CheckForUpdates;
                    badgeVersion = currentVersion;
                    break;
            }

            UpdateText.Text = text;
            UpdateBadgeText.Text = "v" + badgeVersion;

            UpdateBadgeBorder.Background = isReady ? GreenBadgeBackground : NeutralBadgeBackground;
            UpdateBadgeText.Foreground = isReady ? GreenBadgeForeground : NeutralBadgeForeground;
            UpdateIcon.Foreground = isReady ? GreenBadgeForeground : (Brush)UpdateRowIconDefault;
            UpdateButton.IsEnabled = !isBusy;
        }

        private static readonly Brush UpdateRowIconDefault = CreateFrozenBrush(0xFF, 0xE4, 0xE4, 0xEC);

        // ------------------------------------------------------------------
        //  Menu item handlers
        // ------------------------------------------------------------------

        private void OnToggleVisibilityClick(object sender, RoutedEventArgs e)
        {
            CloseSafe();
            _toggleMainWindow();
        }

        private void OnSpotifyOnlyClick(object sender, RoutedEventArgs e)
        {
            _settings.SpotifyOnly = !_settings.SpotifyOnly;
            _settingsService.Save(_settings);
            _mediaService.SetSpotifyOnly(_settings.SpotifyOnly);
            RefreshCheckmarks();
        }

        private void OnLyricsCollapsedClick(object sender, RoutedEventArgs e)
        {
            _settings.ShowLyricsInCollapsed = !_settings.ShowLyricsInCollapsed;
            _settingsService.Save(_settings);
            _refreshMainWindow();
            RefreshCheckmarks();
        }

        private void OnAutoHidePausedClick(object sender, RoutedEventArgs e)
        {
            _settings.AutoHideWhenPaused = !_settings.AutoHideWhenPaused;
            _settingsService.Save(_settings);
            _refreshMainWindow();
            RefreshCheckmarks();
        }

        private void OnStartWithWindowsClick(object sender, RoutedEventArgs e)
        {
            _settings.StartWithWindows = !_settings.StartWithWindows;
            _settingsService.Save(_settings);
            _settingsService.ApplyStartupSetting(_settings.StartWithWindows);
            RefreshCheckmarks();
        }

        private void OnUpdateClick(object sender, RoutedEventArgs e)
        {
            UpdateStatus status = _updateService.Status;

            if (status is UpdateStatus.Checking or UpdateStatus.Downloading)
            {
                return;
            }

            if (status == UpdateStatus.ReadyToRestart)
            {
                if (_isUpdateRestarting)
                {
                    return;
                }

                _isUpdateRestarting = true;
                CloseSafe();
                _applyUpdateAndRestart();
                return;
            }

            _ = _updateService.CheckAndDownloadAsync(userInitiated: true);
        }

        private void OnUpdateServiceStateChanged()
        {
            if (_isClosing || Dispatcher is null)
            {
                return;
            }

            try
            {
                if (Dispatcher.CheckAccess())
                {
                    RefreshUpdateRow();
                }
                else
                {
                    _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(RefreshUpdateRow));
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        private void OnExitClick(object sender, RoutedEventArgs e)
        {
            CloseSafe();
            _exitApplication();
        }

        // ------------------------------------------------------------------
        //  Dismissal & Win32 foreground helper
        // ------------------------------------------------------------------

        private void OnWindowDeactivated(object? sender, EventArgs e)
        {
            if (!_isPositioning)
            {
                CloseSafe();
            }
        }

        private void OnWindowClosed(object? sender, EventArgs e)
        {
            _updateService.StateChanged -= OnUpdateServiceStateChanged;
            Closed -= OnWindowClosed;
        }

        private void OnWindowKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CloseSafe();
            }
        }

        private void CloseSafe()
        {
            if (_isClosing)
            {
                return;
            }

            _isClosing = true;
            try
            {
                Close();
            }
            catch
            {
                // Window may already be closing or closed.
            }
        }

        private const uint WM_NULL = 0x0000;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        private static bool TryGetVisibleTrayOverflowRect(out RECT rect)
        {
            // Windows 11 XAML overflow flyout first, then Windows 10 legacy overflow window.
            nint hwnd = FindWindow("TopLevelWindowForOverflowXamlIsland", null);
            if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd))
            {
                hwnd = FindWindow("NotifyIconOverflowWindow", null);
            }

            if (hwnd != IntPtr.Zero && IsWindowVisible(hwnd) && GetWindowRect(hwnd, out rect))
            {
                return (rect.Right - rect.Left) > 0 && (rect.Bottom - rect.Top) > 0;
            }

            rect = default;
            return false;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(nint hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessage(nint hWnd, uint msg, nint wParam, nint lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint FindWindow(string? lpClassName, string? lpWindowName);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowVisible(nint hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);
    }
}
