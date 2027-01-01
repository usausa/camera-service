namespace CameraService.Core;

// Cameras of the platform
public interface ICameraProvider
{
    bool SupportsMjpeg { get; }

    Task<IReadOnlyList<VideoDevice>> GetDevicesAsync();

    IVideoCapture CreateCapture(string deviceId);
}
