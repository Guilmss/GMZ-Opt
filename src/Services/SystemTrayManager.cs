using System.IO;
using System.Windows;
using System.Windows.Resources;
using DrawingColor = System.Drawing.Color;
using DrawingIcon = System.Drawing.Icon;
using DrawingSystemIcons = System.Drawing.SystemIcons;
using WinForms = System.Windows.Forms;

using GMZOpt.Helpers;

namespace GMZOpt.Services;

/// <summary>
/// Gerencia o ícone na bandeja do sistema (System Tray / NotifyIcon) para operação discreta em segundo plano,
/// oferecendo menu de contexto rápido: Abrir GMZ Opt, Alternar Modo Turbo, Limpar Standby List e Sair e Restaurar.
/// </summary>
public sealed class SystemTrayManager : IDisposable
{
    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly WinForms.ContextMenuStrip _contextMenu;
    private readonly WinForms.ToolStripMenuItem _toggleTurboItem;
    private readonly DrawingIcon _trayIcon;

    private bool _balloonShownOnce;
    private bool _disposed;

    public SystemTrayManager(
        Action onOpenRequested,
        Action onToggleTurboRequested,
        Action onPurgeStandbyRequested,
        Action onExitAndRestoreRequested)
    {
        _trayIcon = LoadOfficialIcon();

        _contextMenu = new WinForms.ContextMenuStrip
        {
            BackColor = DrawingColor.FromArgb(13, 13, 18),
            ForeColor = DrawingColor.FromArgb(244, 242, 248),
            ShowImageMargin = false
        };

        var openItem = new WinForms.ToolStripMenuItem("Abrir GMZ Opt")
        {
            ForeColor = DrawingColor.FromArgb(244, 242, 248)
        };
        openItem.Click += (_, _) => InvokeOnWpfDispatcher(onOpenRequested);

        _toggleTurboItem = new WinForms.ToolStripMenuItem("Alternar Modo Turbo")
        {
            ForeColor = DrawingColor.FromArgb(157, 78, 221)
        };
        _toggleTurboItem.Click += (_, _) => InvokeOnWpfDispatcher(onToggleTurboRequested);

        var purgeRamItem = new WinForms.ToolStripMenuItem("Limpar Standby List")
        {
            ForeColor = DrawingColor.FromArgb(0, 212, 255)
        };
        purgeRamItem.Click += (_, _) => InvokeOnWpfDispatcher(onPurgeStandbyRequested);

        var exitRestoreItem = new WinForms.ToolStripMenuItem("Sair e Restaurar")
        {
            ForeColor = DrawingColor.FromArgb(255, 145, 0)
        };
        exitRestoreItem.Click += (_, _) => InvokeOnWpfDispatcher(onExitAndRestoreRequested);

        _contextMenu.Items.Add(openItem);
        _contextMenu.Items.Add(new WinForms.ToolStripSeparator());
        _contextMenu.Items.Add(_toggleTurboItem);
        _contextMenu.Items.Add(purgeRamItem);
        _contextMenu.Items.Add(new WinForms.ToolStripSeparator());
        _contextMenu.Items.Add(exitRestoreItem);

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _trayIcon,
            Text = "GMZ Opt — Otimizador User-Mode",
            ContextMenuStrip = _contextMenu,
            Visible = false
        };

        _notifyIcon.DoubleClick += (_, _) => InvokeOnWpfDispatcher(onOpenRequested);
    }

    public void SetVisible(bool visible, bool showMinimizedNotification = false)
    {
        if (_disposed) return;

        _notifyIcon.Visible = visible;
        if (visible && showMinimizedNotification && !_balloonShownOnce)
        {
            _balloonShownOnce = true;
            _notifyIcon.ShowBalloonTip(
                2500,
                "GMZ Opt em Segundo Plano",
                "O aplicativo continua ativo na bandeja do sistema. Clique duas vezes no ícone para reabrir.",
                WinForms.ToolTipIcon.Info);
        }
    }

    public void UpdateTurboMenuState(bool isTurboActive)
    {
        if (_disposed) return;
        _toggleTurboItem.Text = isTurboActive
            ? "✓ Modo Turbo Ativo (Clique p/ Desativar)"
            : "Alternar Modo Turbo";
    }

    public void ShowBriefNotification(string title, string message)
    {
        if (_disposed || !_notifyIcon.Visible) return;
        _notifyIcon.ShowBalloonTip(2200, title, message, WinForms.ToolTipIcon.None);
    }

    private static void InvokeOnWpfDispatcher(Action callback)
    {
        Application? app = Application.Current;
        if (app is not null)
        {
            app.Dispatcher.InvokeAsync(callback);
        }
        else
        {
            callback();
        }
    }

    private static DrawingIcon LoadOfficialIcon()
    {
        try
        {
            StreamResourceInfo? res = Application.GetResourceStream(new Uri("pack://application:,,,/Resources/gmzopt.ico"));
            if (res?.Stream is not null)
            {
                using Stream s = res.Stream;
                return new DrawingIcon(s);
            }
        }
        catch
        {
            // Tenta extrair do próprio executável
        }

        try
        {
            string? exePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
            {
                DrawingIcon? associated = DrawingIcon.ExtractAssociatedIcon(exePath);
                if (associated is not null)
                {
                    return associated;
                }
            }
        }
        catch
        {
            // Fallback para ícone padrão
        }

        return (DrawingIcon)DrawingSystemIcons.Shield.Clone();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _contextMenu.Dispose();
            _trayIcon.Dispose();
        }
        catch
        {
            // Ignora cleanup
        }
    }
}
