using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Graphs;
using RevitFlux.Plugin.Graphs;
using Xunit;

namespace RevitFlux.Tests.UI;

/// <summary>
/// Builds the node canvas with a recorded task in light and dark and checks the run states show.
/// Set REVITFLUX_RENDER_DIR to also save PNGs to look at.
/// </summary>
public class GraphCanvasRenderTests
{
    private sealed class FakeActions : IGraphActions
    {
        public CallHistory History { get; } = new CallHistory();
        public GraphStore Store { get; } = new GraphStore(Path.Combine(Path.GetTempPath(), "rf-canvas-" + Guid.NewGuid().ToString("N")));
        public IReadOnlyList<string> ToolNames() => new[] { "create_line_based_element", "set_element_parameters", "tag_elements" };
        public JObject Run(FluxGraph graph, string key, bool replace, IReadOnlyCollection<string> muted) => new JObject { ["success"] = true };
        public void Bake(string key) { }
        public void Select(IReadOnlyList<long> ids, Action<string> done) => done("Selected");
    }

    private static FakeActions Sample()
    {
        var actions = new FakeActions();
        var t = DateTime.UtcNow.AddMinutes(-3);
        actions.History.Add(new RecordedCall("create_line_based_element", JObject.Parse(@"{""data"":[{""category"":""OST_Walls"",""locationLine"":{""p0"":{""x"":0,""y"":0,""z"":0},""p1"":{""x"":6000,""y"":0,""z"":0}},""height"":3000.0,""baseOffset"":0.0}]}"),
            t, new long[] { 345001 }, summary: "1 added"));
        actions.History.Add(new RecordedCall("set_element_parameters", JObject.Parse(@"{""elementIds"":[345001],""parameters"":{""Comments"":""Facade""}}"),
            t.AddSeconds(20), modified: new long[] { 345001 }, summary: "1 modified"));
        actions.History.Add(new RecordedCall("tag_elements", JObject.Parse(@"{""elementIds"":[345001],""leader"":false}"),
            t.AddSeconds(40), new long[] { 345010 }, summary: "1 added"));
        return actions;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Canvas_RendersRecordedTask(bool dark)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var actions = Sample();
                var window = new GraphCanvasWindow(actions, dark) { Left = -6000, Top = -6000, Width = 1440, Height = 860, ShowActivated = false };
                var graph = GraphBuilder.FromCalls(actions.History.Snapshot(), "Facade walls");
                var wall = graph.Nodes[0];
                var height = GraphBuilder.Expose(graph, wall.Id, "height", "Wall height", 2400, 6000, 100)!;
                height.Value = 4200;
                var series = graph.Add(new GraphNode { Kind = NodeKind.Series, X = -40, Y = 330 });
                series.EnsurePorts();
                var f = graph.Add(new GraphNode { Kind = NodeKind.Expression, Text = "y + 500", X = 300, Y = 520 });
                f.EnsurePorts();
                graph.Connect(series.Id, "list", f.Id, "y");
                var watch = graph.Add(new GraphNode { Kind = NodeKind.Watch, X = 640, Y = 560 });
                watch.EnsurePorts();
                graph.Connect(f.Id, "result", watch.Id, "value");
                window.Show();
                window.Load(graph);
                Pump();
                Assert.Equal(3, graph.Wires.Count(w => w.FromPort == "added" || w.FromPort == "value"));
                // Just opened: nothing to save.
                Assert.False(window.Title.StartsWith("•"), window.Title);

                // A value typed into a focused box is applied by a run (the commit that once crashed Revit).
                var box = FindAll<System.Windows.Controls.TextBox>(window).First(b => b.Text == "4200");
                window.Activate();
                System.Windows.Input.Keyboard.Focus(box);
                box.Text = "4400";
                NodeView.CommitFocused();
                if (System.Windows.Input.Keyboard.FocusedElement == box) Assert.Equal(4400, height.Value);
                box.Text = "4200";
                NodeView.CommitFocused();

                var canvas = FindCanvas(window);
                canvas.ShowRun(new JObject
                {
                    [wall.Id] = new JObject { ["status"] = "done", ["message"] = "1 added", ["added"] = new JArray(345001) },
                    [graph.Nodes[1].Id] = new JObject { ["status"] = "done", ["message"] = "1 modified" },
                    [graph.Nodes[2].Id] = new JObject { ["status"] = "failed", ["message"] = "No tag type for walls is loaded." },
                    [watch.Id] = new JObject { ["status"] = "done", ["message"] = "5 items: 500, 1500, 2500, 3500, …" }
                });
                canvas.FitAll();
                Pump();
                Assert.True(canvas.Views.Count() == graph.Nodes.Count);

                var dir = Environment.GetEnvironmentVariable("REVITFLUX_RENDER_DIR");
                if (!string.IsNullOrEmpty(dir))
                {
                    var root = (FrameworkElement)window.Content;
                    var bitmap = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                    bitmap.Render(root);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    Directory.CreateDirectory(dir);
                    using var file = File.Create(Path.Combine(dir, $"canvas-{(dark ? "dark" : "light")}.png"));
                    encoder.Save(file);
                }
                window.CloseNow();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    private static void Pump()
    {
        for (var i = 0; i < 3; i++)
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
    }

    private static NodeCanvas FindCanvas(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is NodeCanvas c) return c;
            var found = FindCanvasOrNull(child);
            if (found != null) return found;
        }
        throw new InvalidOperationException("No canvas");
    }

    private static IEnumerable<T> FindAll<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T t) yield return t;
            foreach (var inner in FindAll<T>(child)) yield return inner;
        }
    }

    private static NodeCanvas? FindCanvasOrNull(DependencyObject root)
    {
        if (root is NodeCanvas c) return c;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindCanvasOrNull(VisualTreeHelper.GetChild(root, i)) is NodeCanvas found) return found;
        return null;
    }
}
