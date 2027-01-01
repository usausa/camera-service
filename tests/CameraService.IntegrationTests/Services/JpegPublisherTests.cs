namespace CameraService.Host.Services;

using CameraService.Core;
using CameraService.Host.Settings;
using CameraService.Host.Testing;

using Microsoft.Extensions.Logging;

// The publisher on a camera of its own. The waiting client keeps the camera open, so a close does not clear the failure.
public sealed class JpegPublisherTests : IAsyncDisposable
{
    private const int TestTimeout = 30_000;

    private readonly TestJpegEncoderFactory factory = new();

    private readonly TestLoggerProvider logs = new();

    private readonly CameraChannel channel = TestChannel.Create(new TestCameraProvider());

    public async ValueTask DisposeAsync()
    {
        await channel.DisposeAsync().ConfigureAwait(true);
        logs.Dispose();
    }

    [Fact(Timeout = TestTimeout)]
    public async Task EncoderIsTriedAgainAfterFailure()
    {
        // Arrange
        factory.Failures = 1;
        using var publisher = CreatePublisher(TimeSpan.FromMilliseconds(100));
        using var lease = channel.Acquire();
        using var client = publisher.Hub.Subscribe(TestContext.Current.CancellationToken);

        // Act
        var frame = await client.WaitAsync().ConfigureAwait(true);
        frame.Release();

        // Assert (with a new encoder)
        Assert.Equal(2, factory.Encoders.Count);
        Assert.True(factory.Encoders[0].IsDisposed);
        Assert.Single(logs.Entries, static x => (x.Level == LogLevel.Error) && x.Message.StartsWith("Encode failed.", StringComparison.Ordinal));
    }

    [Fact(Timeout = TestTimeout)]
    public async Task EncoderIsNotTriedAgainWithinInterval()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        factory.Failures = 1;
        using var publisher = CreatePublisher(TimeSpan.FromMinutes(1));
        using var lease = channel.Acquire();
        using var client = publisher.Hub.Subscribe(cancellationToken);

        // Act (the camera sends about 30 frames per second)
        await ServiceTestServer.WaitUntilAsync(() => logs.Entries.Count > 0, cancellationToken).ConfigureAwait(true);
        await Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken).ConfigureAwait(true);

        // Assert
        Assert.Single(factory.Encoders);
        Assert.Single(logs.Entries);
        Assert.Equal(0, publisher.EncodedFrames);
    }

    [Fact(Timeout = TestTimeout)]
    public async Task DisposeWaitsForFrame()
    {
        // Arrange (a frame is being encoded)
        var cancellationToken = TestContext.Current.CancellationToken;
        using var hold = new ManualResetEventSlim();
        factory.EncodeHold = hold;
        using var publisher = CreatePublisher(TimeSpan.FromMinutes(1));
        using var lease = channel.Acquire();
        using var client = publisher.Hub.Subscribe(cancellationToken);
        await ServiceTestServer.WaitUntilAsync(() => factory.Encoders is [{ IsEncoding: true }], cancellationToken).ConfigureAwait(true);
        var encoder = factory.Encoders[0];

        // Act
        var disposing = Task.Run(publisher.Dispose, cancellationToken);
        await Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken).ConfigureAwait(true);
        var waited = !disposing.IsCompleted;
        var disposedWhileEncoding = encoder.IsDisposed;
        hold.Set();
        await disposing.ConfigureAwait(true);

        // Assert
        Assert.True(waited);
        Assert.False(disposedWhileEncoding);
        Assert.True(encoder.IsDisposed);
    }

    // The JPEG of the camera is sent as it is
    [Fact(Timeout = TestTimeout)]
    public async Task MjpegIsNotEncoded()
    {
        // Arrange
        var mjpegChannel = TestChannel.Create(new TestCameraProvider(), VideoPixelFormat.Mjpeg);
        await using (mjpegChannel.ConfigureAwait(true))
        {
            using var publisher = CreatePublisher(mjpegChannel, TimeSpan.FromMinutes(1));
            using var lease = mjpegChannel.Acquire();
            using var client = publisher.Hub.Subscribe(TestContext.Current.CancellationToken);

            // Act
            var frame = await client.WaitAsync().ConfigureAwait(true);
            var data = frame.Data.ToArray();
            frame.Release();

            // Assert
            Assert.Equal(TestCapture.JpegFrame, data);
            Assert.Empty(factory.Encoders);
        }
    }

    private JpegPublisher CreatePublisher(TimeSpan retryInterval) => CreatePublisher(channel, retryInterval);

    private JpegPublisher CreatePublisher(CameraChannel camera, TimeSpan retryInterval) =>
        new(logs.CreateLogger(nameof(JpegPublisher)), camera, factory, new StreamSetting { Fps = TestCameraProvider.FrameRate }, retryInterval);
}
