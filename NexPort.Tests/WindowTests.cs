using Xunit;

namespace NexPort.Tests;

public class WindowTests
{
    sealed class TestWindow(string folder) : MainWindow
    {
        public string? Result { get; private set; }
        protected override string DemoDirectory() => folder;
        protected override string OutputDirectory() => folder;
        protected override bool Authorize(Review plan) => plan.Logins.SequenceEqual(["demo_compartido"]);
        protected override void ShowResult(string message) => Result = message;
    }

    [Fact]
    public async Task DemoButtonsPrepareTwoFiles()
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var temp = Directory.CreateTempSubdirectory("NexPort-UI-");
                using var form = new TestWindow(temp.FullName) { ShowInTaskbar = false, Opacity = 0 };
                form.Shown += async (_, _) =>
                {
                    try
                    {
                        var panel = Assert.IsType<TableLayoutPanel>(form.Controls[0]);
                        var buttons = panel.Controls.OfType<FlowLayoutPanel>().SelectMany(p => p.Controls.OfType<Button>()).ToList();
                        var prepare = buttons.Single(b => b.Text.Contains("Preparar"));
                        Assert.False(prepare.Enabled);
                        buttons.Single(b => b.Text == "Datos ficticios").PerformClick();
                        while (!form.Enabled) await Task.Delay(30);
                        Assert.Equal(2, panel.Controls.OfType<DataGridView>().Single().Rows.Count);
                        Assert.True(prepare.Enabled);
                        prepare.PerformClick();
                        while (!form.Enabled) await Task.Delay(30);
                        Assert.Contains("2 originales intactos", form.Result);
                        Assert.Single(temp.GetDirectories(LocalProfile.Current.Database + "-*"));
                    }
                    catch (Exception ex) { finished.TrySetException(ex); }
                    finally { form.Close(); }
                };
                Application.Run(form);
                temp.Delete(true);
                finished.TrySetResult();
            }
            catch (Exception e) { finished.TrySetException(e); }
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }
}
