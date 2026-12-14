using System;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using RevitFlux.Core.Graphs;

namespace RevitFlux.Plugin.Graphs;

/// <summary>
/// Runs the canvas window on its own UI thread, so it stays responsive while Revit's thread runs
/// a graph. One window, kept hidden when closed. Safe to call from any thread.
/// </summary>
internal sealed class GraphCanvasHost : IGraphCanvas
{
    private readonly IGraphActions _actions;
    private readonly Func<bool> _dark;
    private readonly object _lock = new object();
    private GraphCanvasWindow? _window;
    private Dispatcher? _dispatcher;

    public GraphCanvasHost(IGraphActions actions, Func<bool> dark)
    {
        _actions = actions;
        _dark = dark;
    }

    /// <summary>Shows the canvas; with a graph, opens it (asking first about unsaved changes).</summary>
    public void Show(FluxGraph? graph)
    {
        lock (_lock)
        {
            if (_dispatcher == null) Start();
            _dispatcher?.BeginInvoke(new Action(() =>
            {
                if (_window == null) return;
                if (!_window.IsVisible) _window.Show();
                if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
                _window.Activate();
                if (graph != null) _window.Load(graph);
            }));
        }
    }

    private void Start()
    {
        var dark = _dark();
        var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            try
            {
                _dispatcher = Dispatcher.CurrentDispatcher;
                // An error on this thread must never take Revit down: report it in the window and go on.
                _dispatcher.UnhandledException += (_, e) =>
                {
                    System.Diagnostics.Trace.WriteLine($"[RevitFlux] Canvas error: {e.Exception}");
                    e.Handled = true;
                    try { _window?.ShowError(e.Exception); } catch { }
                };
                _window = new GraphCanvasWindow(_actions, dark);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.WriteLine($"[RevitFlux] Canvas failed: {ex}");
                _window = null;
                _dispatcher = null;
            }
            finally
            {
                ready.Set();
            }
            if (_window != null) Dispatcher.Run();
        })
        {
            IsBackground = true,
            Name = "RevitFlux canvas"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait(TimeSpan.FromSeconds(10));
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
                _window?.CloseNow();
                dispatcher.InvokeShutdown();
            }));
        }
    }
}
