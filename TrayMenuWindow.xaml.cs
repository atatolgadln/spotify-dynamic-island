using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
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

        // Hotkey capture mode state.
        private bool _isCapturingHotkey;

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
            RefreshHotkeyRow();
            RefreshPillSizeRow();
            RefreshPillOpacityRow();
            RefreshNetEaseFallbackRow();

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

                // Keep WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW so opening the menu never steals
                // foreground focus from Windows 11's hidden-icons tray overflow flyout.
                WindowInterop.ApplyNoActivateToolWindow(this);

                UpdateLayout();

                PositionWithinWorkArea(cursorPx, screen);

                InstallOutsideClickHook();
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

            // Align the menu's bottom-right corner to the top-left of the cursor.
            double cardLeft = cursorX - cardWidth - 4;
            double cardTop = cursorY - cardHeight - 4;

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

        private void RefreshHotkeyRow()
        {
            if (_isCapturingHotkey)
            {
                HotkeyText.Text = Strings.HotkeyPressKeys;
                HotkeyBadge.Text = string.Empty;
                return;
            }

            string current = _settings.Hotkey;
            HotkeyText.Text = current;
            HotkeyBadge.Text = string.Empty;

            // Validate the current hotkey; show a small hint when it cannot be parsed.
            if (!HotkeyParser.TryParse(current, out _, out _, out _))
            {
                HotkeyBadge.Text = Strings.HotkeyInvalid;
            }
        }

        private void RefreshPillSizeRow()
        {
            string sizeLabel = _settings.PillScale switch
            {
                <= 0.85 => Strings.PillSizeSmall,
                >= 1.15 => Strings.PillSizeLarge,
                _ => Strings.PillSizeNormal,
            };

            PillSizeText.Text = $"{Strings.PillSize}: {sizeLabel}";
            PillSizeBadge.Text = sizeLabel;
        }

        private void RefreshPillOpacityRow()
        {
            int percent = (int)Math.Round(_settings.PillOpacity * 100.0);
            percent = Math.Clamp(percent, 70, 100);

            PillOpacityText.Text = $"{Strings.PillOpacityLabel}: {Strings.PillOpacityPercent(percent)}";
            PillOpacityBadge.Text = Strings.PillOpacityPercent(percent);
        }

        private void RefreshNetEaseFallbackRow()
        {
            NetEaseFallbackText.Text = Strings.UseNetEaseFallback;
            NetEaseFallbackCheck.Visibility = _settings.UseNetEaseFallback ? Visibility.Visible : Visibility.Collapsed;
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

        private void OnHotkeyClick(object sender, RoutedEventArgs e)
        {
            // Toggle capture mode: the row shows "Press keys..." and the next modifier+key
            // combination is captured. Esc cancels. Clicking outside still dismisses the menu.
            _isCapturingHotkey = !_isCapturingHotkey;
            RefreshHotkeyRow();
        }

        private void OnPillSizeClick(object sender, RoutedEventArgs e)
        {
            double next = _settings.PillScale switch
            {
                <= 0.85 => 1.0,
                >= 1.15 => 0.85,
                _ => 1.15,
            };

            _settings.PillScale = next;
            _settingsService.Save(_settings);
            _refreshMainWindow();
            RefreshPillSizeRow();
        }

        private void OnPillOpacityClick(object sender, RoutedEventArgs e)
        {
            int percent = (int)Math.Round(_settings.PillOpacity * 100.0);
            percent = Math.Clamp(percent, 70, 100);

            int next = percent switch
            {
                100 => 90,
                90 => 80,
                80 => 70,
                _ => 100,
            };

            _settings.PillOpacity = next / 100.0;
            _settingsService.Save(_settings);
            _refreshMainWindow();
            RefreshPillOpacityRow();
        }

        private void OnNetEaseFallbackClick(object sender, RoutedEventArgs e)
        {
            _settings.UseNetEaseFallback = !_settings.UseNetEaseFallback;
            _settingsService.Save(_settings);
            _refreshMainWindow();
            RefreshNetEaseFallbackRow();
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

        private void OnOpenLogFolderClick(object sender, RoutedEventArgs e)
        {
            CloseSafe();
            try
            {
                Directory.CreateDirectory(Log.LogDirectory);
                Process.Start("explorer.exe", Log.LogDirectory);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // ------------------------------------------------------------------
        //  Dismissal & Win32 foreground helper
        // ------------------------------------------------------------------

        private void OnWindowDeactivated(object? sender, EventArgs e)
        {
            if (_isCapturingHotkey)
            {
                // Keep the menu open while the user is capturing a hotkey combination.
                return;
            }

            if (!_isPositioning)
            {
                CloseSafe();
            }
        }

        private void OnWindowClosed(object? sender, EventArgs e)
        {
            UninstallOutsideClickHook();
            _isCapturingHotkey = false;
            _updateService.StateChanged -= OnUpdateServiceStateChanged;
            Closed -= OnWindowClosed;
        }

        private void OnWindowKeyDown(object sender, KeyEventArgs e)
        {
            if (_isCapturingHotkey)
            {
                e.Handled = true;

                if (e.Key == Key.Escape)
                {
                    _isCapturingHotkey = false;
                    RefreshHotkeyRow();
                    CloseSafe();
                    return;
                }

                string? captured = BuildHotkeyString(e);
                if (captured is not null &&
                    HotkeyParser.TryParse(captured, out uint modifiers, out uint vk, out string normalized))
                {
                    _settings.Hotkey = normalized;
                    _settingsService.Save(_settings);
                    _refreshMainWindow(); // Reloads settings and re-registers the hotkey live.
                    _isCapturingHotkey = false;
                    RefreshHotkeyRow();
                    CloseSafe();
                }

                return;
            }

            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CloseSafe();
            }
        }

        private static string? BuildHotkeyString(KeyEventArgs e)
        {
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;

            var modifiers = new List<string>();
            if ((Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt)
            {
                modifiers.Add("Alt");
            }

            if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                modifiers.Add("Ctrl");
            }

            if ((Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift)
            {
                modifiers.Add("Shift");
            }

            if ((Keyboard.Modifiers & ModifierKeys.Windows) == ModifierKeys.Windows)
            {
                modifiers.Add("Win");
            }

            string? keyToken = KeyToToken(key);
            if (string.IsNullOrEmpty(keyToken))
            {
                return null; // Waiting for a real (non-modifier) key.
            }

            modifiers.Add(keyToken);
            return string.Join("+", modifiers);
        }

        private static string? KeyToToken(Key key)
        {
            return key switch
            {
                Key.Escape => "Esc",
                Key.Return or Key.Enter => "Enter",
                Key.Tab => "Tab",
                Key.Back => "Backspace",
                Key.Delete => "Delete",
                Key.Insert => "Insert",
                Key.Home => "Home",
                Key.End => "End",
                Key.PageUp => "PageUp",
                Key.PageDown => "PageDown",
                Key.Left => "Left",
                Key.Right => "Right",
                Key.Up => "Up",
                Key.Down => "Down",
                Key.Space => "Space",
                >= Key.A and <= Key.Z => key.ToString(),
                >= Key.D0 and <= Key.D9 => key.ToString().Substring(1),
                >= Key.F1 and <= Key.F24 => key.ToString(),
                _ => null,
            };
        }

        private void CloseSafe()
        {
            if (_isClosing)
            {
                return;
            }

            _isClosing = true;
            UninstallOutsideClickHook();
            try
            {
                Close();
            }
            catch
            {
                // Window may already be closing or closed.
            }
        }

        // ------------------------------------------------------------------
        //  Outside-click dismissal hook (non-activating popup)
        // ------------------------------------------------------------------

        private const int WH_MOUSE_LL = 14;
        private const int WM_LBUTTONDOWN = 0x0201;
        private const int WM_RBUTTONDOWN = 0x0204;
        private const int WM_MBUTTONDOWN = 0x0207;

        private nint _mouseHookHandle;
        private LowLevelMouseProc? _mouseHookProc;

        private void InstallOutsideClickHook()
        {
            if (_mouseHookHandle != IntPtr.Zero || _isClosing)
            {
                return;
            }

            _mouseHookProc = MouseHookCallback;
            _mouseHookHandle = SetWindowsHookEx(WH_MOUSE_LL, _mouseHookProc, IntPtr.Zero, 0);
        }

        private void UninstallOutsideClickHook()
        {
            nint hook = _mouseHookHandle;
            _mouseHookHandle = IntPtr.Zero;
            _mouseHookProc = null;

            if (hook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(hook);
            }
        }

        private nint MouseHookCallback(int nCode, nint wParam, nint lParam)
        {
            if (nCode >= 0 && !_isClosing)
            {
                int msg = (int)wParam;
                if (msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN)
                {
                    MSLLHOOKSTRUCT info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                    if (!IsPointInsideCard(info.pt.X, info.pt.Y))
                    {
                        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(CloseSafe));
                    }
                }
            }

            return CallNextHookEx(_mouseHookHandle, nCode, wParam, lParam);
        }

        private bool IsPointInsideCard(int screenX, int screenY)
        {
            try
            {
                nint hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out RECT rect))
                {
                    return false;
                }

                DpiScale dpi = VisualTreeHelper.GetDpi(this);
                double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
                double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

                int cardLeft = rect.Left + (int)Math.Round(ShadowMarginLeft * scaleX);
                int cardTop = rect.Top + (int)Math.Round(ShadowMarginTop * scaleY);
                int cardRight = rect.Right - (int)Math.Round(ShadowMarginRight * scaleX);
                int cardBottom = rect.Bottom - (int)Math.Round(ShadowMarginBottom * scaleY);

                return screenX >= cardLeft && screenX <= cardRight &&
                       screenY >= cardTop && screenY <= cardBottom;
            }
            catch
            {
                return false;
            }
        }

        private delegate nint LowLevelMouseProc(int nCode, nint wParam, nint lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSLLHOOKSTRUCT
        {
            public POINT pt;
            public uint mouseData;
            public uint flags;
            public uint time;
            public nuint dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern nint SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, nint hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWindowsHookEx(nint hhk);

        [DllImport("user32.dll")]
        private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);
    }
}
