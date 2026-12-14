using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace RevitFlux.Plugin.Graphs;

/// <summary>
/// A themed slider drawn from plain shapes, so it follows light, dark and high contrast. Drag or
/// click the track; arrow keys move one step, Page keys ten. Values snap to the step.
/// </summary>
public sealed class FluxSlider : Grid
{
    private readonly Border _track;
    private readonly Border _fill;
    private readonly Ellipse _thumb;
    private double _min, _max = 10, _step = 1, _value;

    /// <summary>Raised while dragging (final: false) and when the drag or key press ends (final: true).</summary>
    public event Action<double, bool>? ValueChanged;

    public FluxSlider()
    {
        Height = 24;
        Background = Brushes.Transparent;
        Focusable = true;
        FocusVisualStyle = null;
        Cursor = Cursors.Hand;
        AutomationProperties.SetName(this, "Value");

        _track = new Border { Height = 4, CornerRadius = new CornerRadius(2), VerticalAlignment = VerticalAlignment.Center };
        _track.SetResourceReference(Border.BackgroundProperty, "ControlStroke");
        _fill = new Border { Height = 4, CornerRadius = new CornerRadius(2), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
        _fill.SetResourceReference(Border.BackgroundProperty, "Accent");
        _thumb = new Ellipse { Width = 14, Height = 14, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, StrokeThickness = 2 };
        _thumb.SetResourceReference(Shape.FillProperty, "Accent");
        _thumb.SetResourceReference(Shape.StrokeProperty, "CardBackground");
        Children.Add(_track);
        Children.Add(_fill);
        Children.Add(_thumb);
        SizeChanged += (_, _) => Place();
        GotKeyboardFocus += (_, _) => _thumb.SetResourceReference(Shape.StrokeProperty, "FocusStroke");
        LostKeyboardFocus += (_, _) => _thumb.SetResourceReference(Shape.StrokeProperty, "CardBackground");
    }

    public double Value => _value;

    public void Configure(double min, double max, double step, double value)
    {
        _min = min;
        _max = max > min ? max : min + 1;
        _step = step > 0 ? step : 0;
        _value = Snap(value);
        Place();
    }

    public void SetValue(double value)
    {
        _value = Snap(value);
        Place();
    }

    private double Snap(double v)
    {
        v = Math.Max(_min, Math.Min(_max, v));
        if (_step > 0) v = _min + Math.Round((v - _min) / _step) * _step;
        v = Math.Max(_min, Math.Min(_max, v));
        return Math.Round(v, 9);
    }

    private void Place()
    {
        var width = Math.Max(0, ActualWidth - _thumb.Width);
        var t = (_value - _min) / (_max - _min);
        if (double.IsNaN(t)) t = 0;
        var x = width * Math.Max(0, Math.Min(1, t));
        _thumb.Margin = new Thickness(x, 0, 0, 0);
        _fill.Width = x + _thumb.Width / 2;
        AutomationProperties.SetHelpText(this, _value.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private void SetFrom(double x, bool final)
    {
        var width = Math.Max(1, ActualWidth - _thumb.Width);
        var v = Snap(_min + (x - _thumb.Width / 2) / width * (_max - _min));
        var changed = v != _value;
        _value = v;
        Place();
        if (changed || final) ValueChanged?.Invoke(_value, final);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        CaptureMouse();
        SetFrom(e.GetPosition(this).X, false);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (IsMouseCaptured) SetFrom(e.GetPosition(this).X, false);
        e.Handled = IsMouseCaptured;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!IsMouseCaptured) return;
        ReleaseMouseCapture();
        ValueChanged?.Invoke(_value, true);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        var step = _step > 0 ? _step : (_max - _min) / 100;
        var delta = e.Key switch
        {
            Key.Left or Key.Down => -step,
            Key.Right or Key.Up => step,
            Key.PageDown => -step * 10,
            Key.PageUp => step * 10,
            _ => 0.0
        };
        if (e.Key == Key.Home) delta = _min - _value;
        if (e.Key == Key.End) delta = _max - _value;
        if (delta == 0) return;
        _value = Snap(_value + delta);
        Place();
        ValueChanged?.Invoke(_value, true);
        e.Handled = true;
    }
}
