namespace CameraService.Host.Services;

using System.Globalization;

using CameraService.Host.Testing;

public sealed class CameraManagerTests
{
    private const string SecondCameraId = "second";

    [Fact]
    public Task StopClosesCamerasInParallelUntilCanceled() =>
        ServiceTestServer.RunAsync(
            new Dictionary<string, string?>
            {
                ["Cameras:1:Id"] = SecondCameraId,
                ["Cameras:1:Device"] = TestCameraProvider.SecondDeviceName,
                ["Cameras:1:Width"] = TestCameraProvider.Width.ToString(CultureInfo.InvariantCulture),
                ["Cameras:1:Height"] = TestCameraProvider.Height.ToString(CultureInfo.InvariantCulture)
            },
            static async (server, cancellationToken) =>
            {
                // Arrange (closing the cameras hangs)
                var first = server.Channel;
                var second = server.Manager.Find(SecondCameraId)!.Channel;
                using var firstLease = first.Acquire();
                using var secondLease = second.Acquire();
                await ServiceTestServer.WaitUntilAsync(() => (first.State == CameraState.Open) && (second.State == CameraState.Open), cancellationToken).ConfigureAwait(true);
                var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var captures = server.Camera.Captures.ToArray();
                foreach (var capture in captures)
                {
                    capture.DisposeHold = hold.Task;
                }

                // Act (one camera after the other would take 15 seconds for the first)
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                var stopping = server.Manager.StopAsync(deadline.Token);
                await ServiceTestServer.WaitUntilAsync(() => captures.All(static x => x.DisposeStarted), deadline.Token).ConfigureAwait(true);
                await deadline.CancelAsync().ConfigureAwait(true);
                await stopping.WaitAsync(cancellationToken).ConfigureAwait(true);
                var disposed = captures.Count(static x => x.IsDisposed);
                hold.SetResult();

                // Assert
                Assert.Equal(2, captures.Length);
                Assert.Equal(0, disposed);
            });
}
