using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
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
        public void ToggleService() { }
        public void OpenSettings() { }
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
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void Panel_RendersWithSampleCalls(bool dark, bool running)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var panel = new StatusPanel(running ? Sample() : new ActivityLog(), new NoActions(), IntPtr.Zero, dark)
                {
                    Left = -5000, Top = -5000
                };
                panel.SetService(running, 8090);
                panel.Show();
                panel.UpdateLayout();
                Assert.True(panel.ActualHeight > 200);

                var dir = Environment.GetEnvironmentVariable("REVITFLUX_RENDER_DIR");
                if (!string.IsNullOrEmpty(dir))
                {
                    var bitmap = new RenderTargetBitmap((int)(panel.ActualWidth * 2), (int)(panel.ActualHeight * 2), 192, 192, PixelFormats.Pbgra32);
                    bitmap.Render(panel);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    Directory.CreateDirectory(dir);
                    using var file = File.Create(Path.Combine(dir, $"status-{(dark ? "dark" : "light")}-{(running ? "on" : "off")}.png"));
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
