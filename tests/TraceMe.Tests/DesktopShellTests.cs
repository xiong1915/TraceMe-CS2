using System.Drawing;
using System.Windows.Forms;
using TraceMe.Desktop;

public class DesktopShellTests
{
    [Fact]
    public async Task RestoresBoundsAndQuitsWithoutBlockingTheUi()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dir = Directory.CreateTempSubdirectory("desktop-");
            using var started = new ManualResetEventSlim();
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                DesktopMainForm Create() => new("http://localhost", () => { },
                    () => { started.Set(); release.Task.Wait(5000); }, () => dir.FullName);
                Rectangle expected;
                using (var first = Create())
                {
                    first.Bounds = new Rectangle(Screen.FromControl(first).WorkingArea.Location, new Size(981, 653));
                    expected = first.Bounds;
                    first.ForceExit();
                }
                using var next = Create();
                Assert.Equal(expected, next.Bounds);
                var menu = (ContextMenuStrip)typeof(DesktopMainForm).GetField("_trayMenu",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(next)!;
                var watch = System.Diagnostics.Stopwatch.StartNew();
                menu.Items[menu.Items.Count - 1].PerformClick();
                Assert.True(watch.ElapsedMilliseconds < 1000);
                Assert.True(started.Wait(2000));
                release.TrySetResult();
                next.ForceExit();
                done.SetResult();
            }
            catch (Exception ex) { done.TrySetException(ex); }
            finally { release.TrySetResult(); dir.Delete(true); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }
}
