namespace CameraService.Host.Services;

using System.Runtime.InteropServices;

using CameraService.Core;
using CameraService.Host.Settings;

// The configured cameras, the timer runs the steps (open, close, retry, watchdog) of each camera and the idle release of its H.264 encoder
public sealed class CameraManager : IHostedService, IAsyncDisposable
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(500);

    private readonly ILogger<CameraManager> log;

    private readonly ICameraProvider provider;

    private readonly Camera[] cameras;

    private Timer? timer;

    private Task? enumerationTask;

    public IReadOnlyList<Camera> Cameras => cameras;

    public CameraManager(
        ILogger<CameraManager> log,
        ILoggerFactory loggerFactory,
        ICameraProvider provider,
        IJpegEncoderFactory encoderFactory,
        IJpegDecoderFactory decoderFactory,
        LocalTimeProvider timeProvider,
        CameraSetting cameraSetting,
        StreamSetting streamSetting,
        H264Setting h264Setting,
        StorageSetting storageSetting,
        IOptions<List<CameraDeviceSetting>> devices,
        IH264EncoderFactory? h264EncoderFactory = null)
    {
        this.log = log;
        this.provider = provider;
        var channelLog = loggerFactory.CreateLogger<CameraChannel>();
        var publisherLog = loggerFactory.CreateLogger<JpegPublisher>();
        var h264Log = loggerFactory.CreateLogger<H264Publisher>();
        var snapshotLog = loggerFactory.CreateLogger<SnapshotWriter>();
        cameras =
        [
            .. devices.Value.Select(x =>
            {
                var channel = new CameraChannel(channelLog, provider, x, cameraSetting);
                // A platform without an H.264 encoder and a camera of MJPEG have the live view in MJPEG only
                var h264 = h264Setting.Enable && (h264EncoderFactory is not null) && (x.Format != VideoPixelFormat.Mjpeg)
                    ? new H264Publisher(h264Log, channel, h264EncoderFactory, h264Setting)
                    : null;
                var folder = SnapshotStorage.GetCameraFolder(StorageSetting.BaseFolder, storageSetting.Path, x.Snapshot.Path, x.Id);
                var snapshot = x.Snapshot.Enable ? new SnapshotWriter(snapshotLog, channel, encoderFactory, decoderFactory, timeProvider, x.Snapshot, cameraSetting, folder) : null;
                return new Camera(x, channel, new JpegPublisher(publisherLog, channel, encoderFactory, streamSetting), h264, folder, snapshot);
            })
        ];
    }

    // Can be called more than once (the container disposes the singleton for each registration)
    public async ValueTask DisposeAsync()
    {
        if (timer is not null)
        {
            await timer.DisposeAsync().ConfigureAwait(false);
        }

        foreach (var camera in cameras)
        {
            await camera.DisposeAsync().ConfigureAwait(false);
        }
    }

    public Camera? Find(string id) => Array.Find(cameras, x => String.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));

    //--------------------------------------------------------------------------------
    // Hosted service
    //--------------------------------------------------------------------------------

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // The devices are written to the log for the settings (it takes a while, so the start does not wait)
        enumerationTask = LogDevicesAsync();
        timer = new Timer(OnTick, null, TickInterval, TickInterval);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var timerStop = timer is null ? Task.CompletedTask : timer.DisposeAsync().AsTask();
        var stops = cameras.Select(static camera => camera.Channel.StopAsync()).Append(timerStop);
        try
        {
            await Task.WhenAll(stops).WaitAsync(cancellationToken).ConfigureAwait(false);
            if (enumerationTask is not null)
            {
                await enumerationTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // A camera or a search for the devices that hangs does not keep the service from stopping
        }
    }

    private void OnTick(object? state)
    {
        foreach (var camera in cameras)
        {
            camera.Channel.Tick();
            camera.H264?.Tick();
        }
    }

    private async Task LogDevicesAsync()
    {
        try
        {
            var devices = await provider.GetDevicesAsync().ConfigureAwait(false);
            foreach (var device in devices)
            {
                log.InfoDeviceFound(device.Name, device.Id, String.Join(", ", device.Formats));
            }
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or IOException)
        {
            log.ErrorDeviceEnumerationFailed(ex);
        }
    }
}
