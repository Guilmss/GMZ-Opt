using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Navigation;
using System.Windows.Threading;
using GMZOpt.Helpers;
using GMZOpt.Services;
using GMZOpt.Models;
using GMZOpt.ViewModels;

namespace GMZOpt.Views;

public partial class MainWindow : Window
{
    private static readonly string[] BentoStoryboardKeys =
    {
        "HexChipPulseStoryboard",
        "Rj45LedsBlinkStoryboard",
        "CpuTracksPulseStoryboard",
        "GpuCoolerSpinStoryboard",
        "RamRgbFlowStoryboard"
    };

    private readonly MainViewModel _viewModel;
    private readonly SystemTrayManager _trayManager;
    private readonly List<Storyboard> _bentoStoryboards = new();
    private readonly DispatcherTimer _oscilloscopeTimer;
    private readonly double[] _oscSamples = new double[15];
    private readonly bool _startHiddenInTray;

    private double _oscPhase;
    private bool _storyboardsInitialized;
    private bool _animationsPaused;
    private bool _explicitExitRequested;

    public MainWindow()
    {
        InitializeComponent();

        _viewModel = new MainViewModel();
        DataContext = _viewModel;

        _trayManager = new SystemTrayManager(
            onOpenRequested: RestoreWindowFromTray,
            onToggleTurboRequested: () => _viewModel.ToggleTurboFromSystemTray(),
            onPurgeStandbyRequested: () => _viewModel.PurgeStandbyFromSystemTray(),
            onExitAndRestoreRequested: ExecuteExitAndRestoreFromTray);

        _viewModel.TrayVisibilityChanged += visible => _trayManager.SetVisible(visible);
        _viewModel.TurboSessionStateChanged += active => _trayManager.UpdateTurboMenuState(active);
        _viewModel.TrayNotificationRequested += (title, msg) => _trayManager.ShowBriefNotification(title, msg);
        _viewModel.UpdateShutdownRequested += ExecuteShutdownForUpdate;

        UserPreferences initialPrefs = _viewModel.PeekPreferencesBeforeShow();
        if (App.StartedWithMinimizedFlag)
        {
            if (initialPrefs.KeepInBackgroundTray)
            {
                _startHiddenInTray = true;
                ShowInTaskbar = false;
                WindowState = WindowState.Minimized;
                _trayManager.SetVisible(true);
            }
            else
            {
                WindowState = WindowState.Minimized;
            }
        }
        else if (initialPrefs.KeepInBackgroundTray)
        {
            _trayManager.SetVisible(true);
        }

        Loaded += MainWindow_Loaded;
        StateChanged += MainWindow_StateChanged;
        IsVisibleChanged += MainWindow_IsVisibleChanged;
        Closing += MainWindow_Closing;
        Closed += MainWindow_Closed;

        for (int i = 0; i < _oscSamples.Length; i++)
        {
            _oscSamples[i] = 35.0;
        }

        _oscilloscopeTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(110)
        };
        _oscilloscopeTimer.Tick += OscilloscopeTimer_Tick;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        InitializeBentoStoryboards();

        if (_startHiddenInTray)
        {
            Hide();
        }

        UpdateAnimationsPlaybackState();
        await _viewModel.InitializeAsync(this, silentTrayStart: _startHiddenInTray);
    }

    private void InitializeBentoStoryboards()
    {
        if (_storyboardsInitialized)
        {
            return;
        }

        _bentoStoryboards.Clear();
        foreach (string key in BentoStoryboardKeys)
        {
            if (TryFindResource(key) is Storyboard sb)
            {
                sb.Begin(this, isControllable: true);
                _bentoStoryboards.Add(sb);
            }
        }

        _storyboardsInitialized = true;
        _animationsPaused = false;
    }

    private void MainWindow_StateChanged(object? sender, EventArgs e)
    {
        UpdateAnimationsPlaybackState();
    }

    private void MainWindow_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        UpdateAnimationsPlaybackState();
    }

    /// <summary>
    /// Pausa automaticamente o PeriodicTimer de monitoramento de hardware, todos os Storyboards vetoriais
    /// e o osciloscópio quando a janela estiver minimizada ou oculta no System Tray, retomando imediatamente ao reabrir.
    /// </summary>
    private void UpdateAnimationsPlaybackState()
    {
        bool shouldPause = !IsVisible || WindowState == WindowState.Minimized;
        _viewModel.SetMonitoringPaused(shouldPause);

        if (!_storyboardsInitialized)
        {
            return;
        }

        if (shouldPause)
        {
            if (!_animationsPaused)
            {
                foreach (Storyboard sb in _bentoStoryboards)
                {
                    sb.Pause(this);
                }

                _animationsPaused = true;
            }

            if (_oscilloscopeTimer.IsEnabled)
            {
                _oscilloscopeTimer.Stop();
            }
        }
        else
        {
            if (_animationsPaused)
            {
                foreach (Storyboard sb in _bentoStoryboards)
                {
                    sb.Resume(this);
                }

                _animationsPaused = false;
            }

            if (!_oscilloscopeTimer.IsEnabled)
            {
                _oscilloscopeTimer.Start();
            }
        }
    }

    private void OscilloscopeTimer_Tick(object? sender, EventArgs e)
    {
        if (!IsVisible || WindowState == WindowState.Minimized)
        {
            _oscilloscopeTimer.Stop();
            return;
        }

        // Evita redesenho quando o usuário está navegando em outra aba
        if (!string.Equals(_viewModel.CurrentSection, "Dashboard", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _oscPhase += 0.55;

        // Onda ultra-estável quando Timer está travado em 0.5ms vs oscilação maior no timer padrão de 15.625ms
        bool lowJitter = _viewModel.IsLowLatencyTimerActive;
        double amplitude = lowJitter ? 2.2 : 11.5;
        double secondaryRipple = lowJitter ? 0.6 : 4.8;

        for (int i = 0; i < _oscSamples.Length - 1; i++)
        {
            _oscSamples[i] = _oscSamples[i + 1];
        }

        double nextY = 35.0
                       + (Math.Sin(_oscPhase) * amplitude)
                       + (Math.Cos(_oscPhase * 2.3) * secondaryRipple);
        _oscSamples[^1] = Math.Clamp(nextY, 8.0, 62.0);

        var points = new PointCollection(_oscSamples.Length);
        for (int i = 0; i < _oscSamples.Length; i++)
        {
            points.Add(new Point(i * 20.0, _oscSamples[i]));
        }

        TimerOscilloscopeLine.Points = points;
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        // Se o watchdog do ciclo "Zero Processo 24h" assumiu o controle ou o usuário clicou em "Sair e Restaurar", fecha normalmente
        if (_explicitExitRequested || _viewModel.IsWatchdogRunning)
        {
            if (_viewModel.IsWatchdogRunning)
            {
                _trayManager.SetVisible(false);
            }
            return;
        }

        // Quando "Manter em segundo plano (System Tray ao fechar)" está ativo, oculta na bandeja em vez de encerrar
        if (_viewModel.KeepInBackgroundTray)
        {
            e.Cancel = true;
            ShowInTaskbar = false;
            Hide();
            _trayManager.SetVisible(true, showMinimizedNotification: true);
        }
    }

    private void MainWindow_Closed(object? sender, EventArgs e)
    {
        _oscilloscopeTimer.Stop();
        if (_storyboardsInitialized)
        {
            foreach (Storyboard sb in _bentoStoryboards)
            {
                sb.Stop(this);
            }
        }

        if (!_viewModel.IsWatchdogRunning)
        {
            _trayManager.Dispose();
        }

        _viewModel.Dispose();
    }

    private void RestoreWindowFromTray()
    {
        ShowInTaskbar = true;
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
    }

    private void ExecuteExitAndRestoreFromTray()
    {
        _explicitExitRequested = true;
        _viewModel.RollbackActiveSessionBeforeExit();
        _trayManager.Dispose();
        Application.Current.Shutdown();
    }

    private void ExecuteShutdownForUpdate()
    {
        _explicitExitRequested = true;
        _trayManager.Dispose();
        Application.Current.Shutdown();
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void MaximizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void AuthorGitHubLink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }
}
