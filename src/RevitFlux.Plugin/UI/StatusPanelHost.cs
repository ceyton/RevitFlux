using System;
using System.Threading;
using System.Windows.Threading;
using RevitFlux.Core.Session;

namespace RevitFlux.Plugin.UI;

/// <summary>
/// Runs the <see cref="StatusPanel"/> on its own UI thread. Revit's thread is busy for the whole
/// of a tool call, so a panel on it would freeze exactly when there is something to show.
/// All members are safe to call from any thread.
/// </summary>
internal sealed class StatusPanelHost
{
    private readonly ActivityLog _log;
    private readonly IStatusActions _actions;
    private readonly IntPtr _revitWindow;
    private readonly bool _dark;
    private readonly object _lock = new object();
    private StatusPanel? _panel;
    private Dispatcher? _dispatcher;
    private bool _running;
    private int _port;

    public StatusPanelHost(ActivityLog log, IStatusActions actions, IntPtr revitWindow, bool dark)
    {
        _log = log;
        _actions = actions;
        _revitWindow = revitWindow;
        _dark = dark;
    }

    /// <summary>Shows the panel, starting its thread the first time.</summary>
    public void Show()
    {
        lock (_lock)
        {
            if (_dispatcher != null)
            {
                _dispatcher.BeginInvoke(new Action(() => _panel?.ShowPanel()));
                return;
            }

            // Not disposed: after a timeout the thread may still set it.
            var ready = new ManualResetEventSlim();
            var thread = new Thread(() =>
            {
                try
                {
                    // An error on this thread must never take Revit down.
                    Dispatcher.CurrentDispatcher.UnhandledException += (_, e) =>
                    {
                        System.Diagnostics.Trace.WriteLine($"[RevitFlux] Status panel error: {e.Exception}");
                        e.Handled = true;
                    };
                    _panel = new StatusPanel(_log, _actions, _revitWindow, _dark);
                    _panel.SetService(_running, _port);
                    _dispatcher = Dispatcher.CurrentDispatcher;
                    _panel.Show();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.WriteLine($"[RevitFlux] Status panel failed: {ex}");
                    _panel = null;
                }
                finally
                {
                    ready.Set();
                }
                if (_panel != null) Dispatcher.Run();
            })
            {
                IsBackground = true,
                Name = "RevitFlux status panel"
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            ready.Wait(TimeSpan.FromSeconds(5));
        }
    }

    public void SetService(bool running, int port)
    {
        lock (_lock)
        {
            _running = running;
            _port = port;
            _dispatcher?.BeginInvoke(new Action(() => _panel?.SetService(running, port)));
        }
    }

    /// <summary>Redraws the panel (Auto mode changed or approved something).</summary>
    public void Refresh()
    {
        lock (_lock) _dispatcher?.BeginInvoke(new Action(() => _panel?.Refresh()));
    }

    public void Shutdown()
    {
        lock (_lock)
        {
            var dispatcher = _dispatcher;
            _dispatcher = null;
            if (dispatcher == null) return;
            dispatcher.BeginInvoke(new Action(() =>
            {
                _panel?.Shutdown();
                dispatcher.InvokeShutdown();
            }));
        }
    }
}
