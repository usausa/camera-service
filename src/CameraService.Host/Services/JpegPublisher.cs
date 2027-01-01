namespace CameraService.Host.Services;

using System.Diagnostics;

using CameraService.Core;
using CameraService.Host.Settings;

// Encodes the frames of a camera to JPEG while clients wait (MJPEG and snapshots), at most Stream:Fps frames per second.
// Encoded on the capture thread into one work buffer and copied into a frame of the encoded size,
// so that a frame does not keep a buffer of the largest size. The frames of an MJPEG camera are copied as they are.
// Everything is released when the camera closes.
public sealed class JpegPublisher : IDisposable
{
    // The waiting clients keep the camera open, so a close does not clear a failure
    private static readonly TimeSpan DefaultRetryInterval = TimeSpan.FromSeconds(10);

    private readonly ILogger log;

    private readonly CameraChannel channel;

    private readonly IJpegEncoderFactory encoderFactory;

    private readonly int quality;

    private readonly TimeSpan interval;

    private readonly TimeSpan retryInterval;

    private readonly FramePool pool = new();

    private readonly Lock encoderSync = new();

    private bool disposed;

    private IJpegEncoder? encoder;

    private Nv12Planes? planes;

    private byte[] work = [];

    private long index;

    private bool encoded;

    private TimeSpan lastCaptureTime;

    // Stopwatch timestamp of the last failure, 0 while the encoder works
    private long failedTimestamp;

    private long encodedFrames;

    private long encodedBytes;

    public FrameHub Hub { get; } = new();

    public long EncodedFrames => Interlocked.Read(ref encodedFrames);

    public long EncodedBytes => Interlocked.Read(ref encodedBytes);

    public JpegPublisher(ILogger log, CameraChannel channel, IJpegEncoderFactory encoderFactory, StreamSetting setting)
        : this(log, channel, encoderFactory, setting, DefaultRetryInterval)
    {
    }

    internal JpegPublisher(ILogger log, CameraChannel channel, IJpegEncoderFactory encoderFactory, StreamSetting setting, TimeSpan retryInterval)
    {
        this.log = log;
        this.channel = channel;
        this.encoderFactory = encoderFactory;
        this.retryInterval = retryInterval;
        quality = setting.Quality;
        // A little shorter, so that the frames of the camera are not thinned out more than needed (30 fps to 10 fps is every third)
        interval = TimeSpan.FromSeconds(0.9 / setting.Fps);
        channel.FrameCaptured += OnFrameCaptured;
        channel.Closed += OnClosed;
    }

    public void Dispose()
    {
        channel.FrameCaptured -= OnFrameCaptured;
        channel.Closed -= OnClosed;
        lock (encoderSync)
        {
            disposed = true;
            Release();
        }
    }

    // Capture thread
    private void OnFrameCaptured(object? sender, FrameCapturedEventArgs e)
    {
        lock (encoderSync)
        {
            if (!disposed)
            {
                EncodeFrame(e);
            }
        }
    }

    private void EncodeFrame(FrameCapturedEventArgs e)
    {
        if (!Hub.HasClients || ((failedTimestamp != 0) && (Stopwatch.GetElapsedTime(failedTimestamp) < retryInterval)))
        {
            return;
        }

        var frame = e.Frame;
        if (encoded && (frame.CaptureTime - lastCaptureTime < interval))
        {
            return;
        }

        var jpeg = pool.Rent();
        try
        {
            // 0 for a frame that is not sent (not supported, or not a JPEG)
            var written = frame.PixelFormat == VideoPixelFormat.Mjpeg ? Copy(in frame, jpeg) : Encode(in frame, jpeg);
            if (written == 0)
            {
                jpeg.Release();
                return;
            }

            encoded = true;
            failedTimestamp = 0;
            lastCaptureTime = frame.CaptureTime;
            jpeg.Commit(++index, written);
            Interlocked.Increment(ref encodedFrames);
            Interlocked.Add(ref encodedBytes, written);
            Hub.Publish(jpeg);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Unexpected buffer layout or encoder error, tried again with a new encoder after the interval
            jpeg.Release();
            encoder?.Dispose();
            encoder = null;
            failedTimestamp = Stopwatch.GetTimestamp();
            log.ErrorEncodeFailed(ex, channel.Id);
        }
    }

    // The JPEG of the frame of an MJPEG camera (with the standard Huffman tables when it has none)
    private static int Copy(in FrameBuffer frame, EncodedFrame jpeg)
    {
        var data = frame.Span;
        return MjpegFrame.CopyAsJpeg(data, jpeg.GetBuffer(data.Length + MjpegFrame.MaxAddedLength));
    }

    private int Encode(in FrameBuffer frame, EncodedFrame jpeg)
    {
        planes ??= new Nv12Planes();
        if (!planes.TryGet(in frame, out var y, out var yStride, out var uv, out var uvStride))
        {
            return 0;
        }

        encoder ??= encoderFactory.Create(quality);
        var maxLength = encoder.GetMaxLength(frame.Width, frame.Height);
        if (work.Length < maxLength)
        {
            work = GC.AllocateUninitializedArray<byte>(maxLength);
        }

        if (!encoder.TryEncodeNv12(y, yStride, uv, uvStride, frame.Width, frame.Height, work, out var written))
        {
            return 0;
        }

        work.AsSpan(0, written).CopyTo(jpeg.GetBuffer(written));
        return written;
    }

    // After the capture is released (no frame handler runs)
    private void OnClosed(object? sender, EventArgs e)
    {
        lock (encoderSync)
        {
            Release();
        }
    }

    private void Release()
    {
        encoder?.Dispose();
        encoder = null;
        planes = null;
        work = [];
        encoded = false;
        failedTimestamp = 0;
        Hub.Clear();
        pool.Clear();
    }
}
