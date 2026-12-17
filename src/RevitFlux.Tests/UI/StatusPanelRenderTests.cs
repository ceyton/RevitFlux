using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Threading;
using RevitFlux.Plugin.UI;
using Xunit;

namespace RevitFlux.Tests.UI;

/// <summary>
/// Builds the status panel with sample calls in light and dark. Set REVITFLUX_RENDER_DIR to
/// also save PNGs to look at.
/// </summary>
public class StatusPanelRenderTests
{
    private sealed class NoActions : IStatusActions
    {
        public bool Auto;
        public void ToggleService() { }
        public void OpenSettings() { }
        public AutoApproveState AutoApprove => Auto ? new AutoApproveState(true, 4, DateTime.UtcNow) : default;
        public void StopAutoApprove() => Auto = false;
        public bool Delegated;
        public (string Title, string Detail)? Delegation => Delegated ? ("Allowed without asking: tags like the example", "12 of 200 elements · one view · until 14:30") : null;
        public void StopDelegation() => Delegated = false;
        public void SelectElements(IReadOnlyList<long> ids, bool zoom, string? document, Action<string> done) => done("Selected");
    }

    /// <summary>A delete that asked first, ran through the queue so the row has details.</summary>
    private static int AddDetailedCall(ActivityLog log)
    {
        var item = log.Begin("delete_element");
        var queue = new ToolRequestQueue();
        var session = new CortexSession(new SessionStore()) { ConfirmAction = (_, _, _) => true };
        ActivityLog.Ambient = item;
        try
        {
            queue.Enqueue(new Tool(() =>
            {
                session.RequestConfirmation("delete", 2);
                CallReport.Current!.AddChanges(new long[0], new long[] { 11 }, new long[] { 21, 22 });
                CallReport.Current.AddWarning("d", "Highlighted walls overlap.", new long[] { 11 });
                return CortexResult<object>.Ok(new JObject { ["modelChanges"] = new JObject { ["deleted"] = 2, ["modified"] = 1 } });
            }), new JObject { ["dryRun"] = false }, session);
        }
        finally { ActivityLog.Ambient = null; }
        queue.Drain();
        log.End(item, CortexResult<object>.Ok(new JObject { ["modelChanges"] = new JObject { ["deleted"] = 2, ["modified"] = 1 } }));
        return item.Id;
    }

    private sealed class Tool : RevitFlux.Core.Tools.ICortexTool
    {
        private readonly Func<CortexResult<object>> _run;
        public Tool(Func<CortexResult<object>> run) => _run = run;
        public string Name => "delete_element";
        public string Category => "Test";
        public bool RequiresDocument => false;
        public bool IsDynamic => false;
        public string Description => "";
        public CortexResult<object> Execute(JObject input, CortexSession session) => _run();
    }

    private static ActivityLog Sample()
    {
        var log = new ActivityLog();
        log.End(log.Begin("get_project_info"), CortexResult<object>.Ok(new JObject { ["name"] = "x" }));
        log.End(log.Begin("modify_element"), CortexResult<object>.Ok(new JObject
        {
            ["modelChanges"] = new JObject { ["modified"] = 3 },
            ["revitWarnings"] = new JArray(new JObject { ["text"] = "Walls overlap.", ["count"] = 1 })
        }));
        log.End(log.Begin("delete_element"),
            CortexResult<object>.Fail(CortexErrorCode.ElementNotFound, "Element 123 does not exist in this model."));
        log.End(log.Begin("create_detail_items"), CortexResult<object>.Ok(new JObject
        {
            ["modelChanges"] = new JObject { ["added"] = 12 }
        }));
        log.Begin("set_element_parameters");
        return log;
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public void Panel_RendersWithSampleCalls(bool dark, bool running, bool details)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var log = running ? Sample() : new ActivityLog();
                var open = details ? AddDetailedCall(log) : 0;
                var panel = new StatusPanel(log, new NoActions { Auto = details, Delegated = details }, IntPtr.Zero, dark)
                {
                    Left = -5000, Top = -5000
                };
                panel.SetService(running, 8090);
                if (details) panel.ShowDetails(open);
                panel.Show();
                panel.UpdateLayout();
                Assert.True(panel.ActualHeight > 200);
                var banner = (FrameworkElement)panel.FindName("DelegationBanner");
                Assert.Equal(details && running ? Visibility.Visible : Visibility.Collapsed, banner.Visibility);

                var dir = Environment.GetEnvironmentVariable("REVITFLUX_RENDER_DIR");
                if (!string.IsNullOrEmpty(dir))
                {
                    var bitmap = new RenderTargetBitmap((int)(panel.ActualWidth * 2), (int)(panel.ActualHeight * 2), 192, 192, PixelFormats.Pbgra32);
                    bitmap.Render(panel);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    Directory.CreateDirectory(dir);
                    using var file = File.Create(Path.Combine(dir, $"status-{(dark ? "dark" : "light")}-{(running ? "on" : "off")}{(details ? "-details" : "")}.png"));
                    encoder.Save(file);
                }
                panel.Shutdown();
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
}
