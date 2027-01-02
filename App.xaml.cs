using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using SpotifyDynamicIsland.Models;
using SpotifyDynamicIsland.Services;
using Velopack;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace SpotifyDynamicIsland
{
    /// <summary>
    /// Application entry point: enforces single-instance, owns the tray icon
    /// (drawn entirely in code — no .ico files) and wires the WinUI 3 tray
    /// popup menu to <see cref="SettingsService"/>, <see cref="MediaService"/>
    /// and <see cref="MainWindow"/>.
    /// </summary>
    public partial class App : System.Windows.Application
    {
        private const string MutexName = "SpotifyDynamicIsland_SingleInstance_Mutex";
        private const string AppDisplayName = "Spotify Dynamic Island";

        private Mutex? _singleInstanceMutex;
        private bool _ownsMutex;
        private WinForms.NotifyIcon? _notifyIcon;
        private TrayMenuWindow? _trayMenuWindow;
        private Drawing.Icon? _trayIcon;
        private MainWindow? _mainWindow;
        private MediaService? _mediaService;
        private LyricsService? _lyricsService;
        private SettingsService? _settingsService;
        private UpdateService? _updateService;
        private AppSettings? _settings;
        private bool _isExiting;

        /// <summary>
        /// Custom entry point. Velopack's <see cref="VelopackApp"/> MUST run before any
        /// WPF initialization so install/update/uninstall hooks are processed correctly.
        /// </summary>
        [STAThread]
        public static void Main(string[] args)
        {
            VelopackApp.Build()
                .OnBeforeUninstallFastCallback(_ => new SettingsService().ApplyStartupSetting(false))
                .Run();

            var app = new App();
            app.InitializeComponent();
            app.Run();
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            // WPF and WinForms share this thread; make sure WinForms never
            // installs its own synchronization context or message loop.
            WinForms.Application.EnableVisualStyles();

            var version = Assembly.GetExecutingAssembly().GetName().Version;
            Log.Info($"Spotify Dynamic Island v{version} starting");

            DispatcherUnhandledException += OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

            if (!AcquireSingleInstance())
            {
                Shutdown();
                return;
            }

            try
            {
                _settingsService = new SettingsService();
                _settings = _settingsService.Load();

                // Velopack updates install each version into its own app-x.y.z folder, so the Run
                // registry entry still points at the previous version's executable. Re-apply the
                // startup setting on every launch to refresh it to the current process path.
                if (_settings.StartWithWindows)
                {
                    _settingsService.ApplyStartupSetting(true);
                }

                _mediaService = new MediaService();
                _mediaService.SetSpotifyOnly(_settings.SpotifyOnly);
                _lyricsService = new LyricsService();

                _updateService = new UpdateService();
                _updateService.StartBackgroundPolling();

                _mainWindow = new MainWindow(_mediaService, _lyricsService, _settingsService);
                _mainWindow.Show();

                // Register the global show/hide hotkey from the loaded settings. The
                // registration mechanics live on MainWindow (it owns the HWND hook);
                // App re-registers live whenever the hotkey changes.
                ReRegisterHotkey();

                CreateTrayIcon();

                // Initialize asynchronously: failures must never take the app down.
                _ = InitializeMediaAsync(_mediaService);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
                ExitApplication();
            }
        }

        // ------------------------------------------------------------------
        //  Single instance
        // ------------------------------------------------------------------

        private bool AcquireSingleInstance()
        {
            try
            {
                _singleInstanceMutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
                _ownsMutex = createdNew;
                if (!createdNew)
                {
                    // Never release a mutex owned by another process; just drop our handle.
                    _singleInstanceMutex.Dispose();
                    _singleInstanceMutex = null;
                    _ownsMutex = false;
                }

                return createdNew;
            }
            catch (AbandonedMutexException)
            {
                // Previous instance crashed without releasing the mutex; we own it now.
                _ownsMutex = true;
                return true;
            }
            catch (Exception ex)
            {
                // If the mutex cannot be created at all, prefer running over a silent no-op.
                System.Diagnostics.Debug.WriteLine(ex);
                _ownsMutex = false;
                return true;
            }
        }

        // ------------------------------------------------------------------
        //  Media initialization
        // ------------------------------------------------------------------

        private static async Task InitializeMediaAsync(MediaService mediaService)
        {
            try
            {
                await mediaService.InitializeAsync();
            }
            catch (Exception ex)
            {
                // No active media session (or API unavailable): the island simply idles.
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // ------------------------------------------------------------------
        //  Tray icon (drawn procedurally — zero external .ico files)
        // ------------------------------------------------------------------

        private void CreateTrayIcon()
        {
            _trayIcon = CreateTrayIconBitmap();

            _notifyIcon = new WinForms.NotifyIcon
            {
                Icon = _trayIcon,
                Text = AppDisplayName,
                Visible = true,
            };
            _notifyIcon.MouseClick += OnTrayMouseClick;
        }

        /// <summary>
        /// (Re)registers the global show/hide hotkey from <see cref="_settings"/>.Hotkey
        /// via <see cref="HotkeyParser.TryParse"/> and <see cref="WindowInterop.RegisterToggleHotkey"/>.
        /// Invoked at startup and exposed so the hotkey can be re-registered live when it changes.
        /// On conflict <see cref="Log"/> warns and the previous working hotkey is restored
        /// (handled by <see cref="MainWindow.RegisterOrUpdateHotkey"/>).
        /// </summary>
        public void ReRegisterHotkey()
        {
            _mainWindow?.RegisterOrUpdateHotkey();
        }

        /// <summary>
        /// Draws the 32×32 tray icon procedurally: an obsidian pill with a glowing
        /// Spotify-green accent ring. The icon is cloned from its HICON so the icon
        /// owns its handle, and the temporary GDI handle is destroyed immediately.
        /// </summary>
        private static Drawing.Icon CreateTrayIconBitmap()
        {
            const int size = 32;

            using var bitmap = new Drawing.Bitmap(size, size, Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = Drawing.Graphics.FromImage(bitmap))
            {
                g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.PixelOffsetMode = Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                g.CompositingQuality = Drawing.Drawing2D.CompositingQuality.HighQuality;
                g.Clear(Drawing.Color.Transparent);

                var bounds = new Drawing.Rectangle(1, 6, size - 2, size - 12);

                // Obsidian pill body.
                using (var bodyPath = CreateRoundedRectangle(bounds, bounds.Height / 2f))
                using (var bodyBrush = new Drawing.Drawing2D.LinearGradientBrush(
                    new Drawing.PointF(0, bounds.Top),
                    new Drawing.PointF(0, bounds.Bottom),
                    Drawing.Color.FromArgb(255, 40, 43, 52),
                    Drawing.Color.FromArgb(255, 9, 10, 13)))
                {
                    g.FillPath(bodyBrush, bodyPath);
                }

                // Subtle glassy rim highlight.
                var highlightRect = new Drawing.Rectangle(bounds.X + 2, bounds.Y + 1, bounds.Width - 4, bounds.Height - 2);
                using (var highlightPath = CreateRoundedRectangle(highlightRect, highlightRect.Height / 2f))
                using (var highlightPen = new Drawing.Pen(Drawing.Color.FromArgb(64, 255, 255, 255), 1f))
                {
                    g.DrawPath(highlightPen, highlightPath);
                }

                // Spotify-green accent ring with a soft outer glow.
                const int inset = 3;
                var ringRect = new Drawing.Rectangle(
                    bounds.X + inset,
                    bounds.Y + inset,
                    bounds.Width - inset * 2,
                    bounds.Height - inset * 2);

                using (var glowPen = new Drawing.Pen(Drawing.Color.FromArgb(72, 29, 185, 84), 4f))
                {
                    g.DrawEllipse(glowPen, ringRect);
                }

                using (var ringPen = new Drawing.Pen(Drawing.Color.FromArgb(255, 30, 215, 96), 2.2f))
                {
                    g.DrawEllipse(ringPen, ringRect);
                }

                // Small green centre dot.
                using (var dotBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 30, 215, 96)))
                {
                    g.FillEllipse(dotBrush, size / 2f - 2.25f, size / 2f - 2.25f, 4.5f, 4.5f);
                }
            }

            IntPtr hIcon = bitmap.GetHicon();
            try
            {
                using Drawing.Icon temp = Drawing.Icon.FromHandle(hIcon);
                return (Drawing.Icon)temp.Clone();
            }
            finally
            {
                DestroyIcon(hIcon);
            }
        }

        private static Drawing.Drawing2D.GraphicsPath CreateRoundedRectangle(Drawing.Rectangle rect, float radius)
        {
            var path = new Drawing.Drawing2D.GraphicsPath();
            float diameter = Math.Min(radius * 2f, Math.Min(rect.Width, rect.Height));

            if (diameter <= 0f)
            {
                path.AddRectangle(rect);
                return path;
            }

            path.AddArc(rect.X, rect.Y, diameter, diameter, 180f, 90f);
            path.AddArc(rect.Right - diameter, rect.Y, diameter, diameter, 270f, 90f);
            path.AddArc(rect.Right - diameter, rect.Bottom - diameter, diameter, diameter, 0f, 90f);
            path.AddArc(rect.X, rect.Bottom - diameter, diameter, diameter, 90f, 90f);
            path.CloseFigure();
            return path;
        }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        // ------------------------------------------------------------------
        //  Tray interaction & window visibility
        // ------------------------------------------------------------------

        private void OnTrayMouseClick(object? sender, WinForms.MouseEventArgs e)
        {
            if (e.Button == WinForms.MouseButtons.Left)
            {
                ToggleWindowVisibility();
            }
            else if (e.Button == WinForms.MouseButtons.Right)
            {
                // Defer by one input tick so Windows 11's tray overflow flyout finishes
                // handling WM_RBUTTONUP before our popup takes foreground focus.
                Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(ShowTrayMenu));
            }
        }

        private void ShowTrayMenu()
        {
            if (_isExiting || _settings is null || _settingsService is null || _mediaService is null || _updateService is null)
            {
                return;
            }

            CloseTrayMenu();

            // Reload settings so the tray menu never overwrites PinExpanded / ShowLyricsInExpanded
            // saved by MainWindow with stale startup settings captured at app launch.
            _settings = _settingsService.Load();

            var menu = new TrayMenuWindow(
                _settings,
                _settingsService,
                _mediaService,
                _updateService,
                isMainWindowVisible: () => _mainWindow?.IsDockedVisible == true,
                toggleMainWindow: ToggleWindowVisibility,
                refreshMainWindow: () => _mainWindow?.RefreshFromSettings(),
                exitApplication: ExitApplication,
                applyUpdateAndRestart: ApplyPendingUpdateAndRestart);

            menu.Closed += (_, _) =>
            {
                if (ReferenceEquals(_trayMenuWindow, menu))
                {
                    _trayMenuWindow = null;
                }
            };

            _trayMenuWindow = menu;
            menu.ShowNearCursor();
        }

        private void CloseTrayMenu()
        {
            TrayMenuWindow? menu = _trayMenuWindow;
            _trayMenuWindow = null;
            if (menu is null)
            {
                return;
            }

            try
            {
                menu.Close();
            }
            catch
            {
                // Window may already be closed.
            }
        }

        private void ToggleWindowVisibility()
        {
            if (_mainWindow is null)
            {
                return;
            }

            try
            {
                _mainWindow.ToggleDockVisibility();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        // ------------------------------------------------------------------
        //  Shutdown
        // ------------------------------------------------------------------

        private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            // A tray utility must survive transient UI / COM failures.
            Log.Error("Dispatcher unhandled exception", e.Exception);
            System.Diagnostics.Debug.WriteLine(e.Exception);
            e.Handled = true;
        }

        private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            Log.Error("Unhandled exception", e.ExceptionObject as Exception);
        }

        private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            Log.Error("Unobserved task exception", e.Exception);
        }

        private void DisposeTrayResources()
        {
            try
            {
                if (_notifyIcon is not null)
                {
                    _notifyIcon.Visible = false;
                    _notifyIcon.MouseClick -= OnTrayMouseClick;
                    _notifyIcon.Dispose();
                    _notifyIcon = null;
                }

                CloseTrayMenu();

                _trayIcon?.Dispose();
                _trayIcon = null;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        /// <summary>
        /// Applies a downloaded Velopack update and restarts the app, tearing down our own
        /// UI/tray resources and releasing the single-instance mutex first so the relaunched
        /// process acquires it immediately without conflict.
        /// </summary>
        private void ApplyPendingUpdateAndRestart()
        {
            UpdateService? updateService = _updateService;
            if (updateService is null)
            {
                return;
            }

            if (!updateService.ApplyUpdateAndRestart(ReleaseForRestart))
            {
                return;
            }

            // Velopack will terminate this process once the update is staged for restart.
            _isExiting = true;
        }

        /// <summary>
        /// Tears down tray/window resources and releases the single-instance mutex synchronously.
        /// Invoked by <see cref="UpdateService.ApplyUpdateAndRestart"/> right before the update
        /// is applied and the process restarts.
        /// </summary>
        private void ReleaseForRestart()
        {
            DisposeTrayResources();

            try
            {
                MainWindow? window = _mainWindow;
                _mainWindow = null;
                window?.PrepareForExit();
                window?.Close();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }

            try
            {
                MediaService? media = _mediaService;
                _mediaService = null;
                media?.Dispose();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }

            ReleaseSingleInstanceMutex();
        }

        private void ReleaseSingleInstanceMutex()
        {
            if (_singleInstanceMutex is null)
            {
                return;
            }

            try
            {
                if (_ownsMutex)
                {
                    _singleInstanceMutex.ReleaseMutex();
                }
            }
            catch
            {
                // The mutex may already have been released / abandoned.
            }
            finally
            {
                _singleInstanceMutex.Dispose();
                _singleInstanceMutex = null;
            }
        }

        private void ExitApplication()
        {
            if (_isExiting)
            {
                return;
            }

            _isExiting = true;

            DisposeTrayResources();

            try
            {
                UpdateService? updateService = _updateService;
                _updateService = null;
                updateService?.Dispose();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }

            try
            {
                MainWindow? window = _mainWindow;
                _mainWindow = null;
                window?.PrepareForExit();
                window?.Close();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }

            try
            {
                MediaService? media = _mediaService;
                _mediaService = null;
                media?.Dispose();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }

            Shutdown();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            Log.Info("Spotify Dynamic Island shutting down");

            DispatcherUnhandledException -= OnDispatcherUnhandledException;

            DisposeTrayResources();

            try
            {
                UpdateService? updateService = _updateService;
                _updateService = null;
                updateService?.Dispose();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }

            try
            {
                MainWindow? window = _mainWindow;
                _mainWindow = null;
                window?.PrepareForExit();
                window?.Close();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }

            try
            {
                MediaService? media = _mediaService;
                _mediaService = null;
                media?.Dispose();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }

            ReleaseSingleInstanceMutex();

            base.OnExit(e);
        }
    }
}
