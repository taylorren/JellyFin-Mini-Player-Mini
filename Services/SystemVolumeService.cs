using System;
using System.Diagnostics;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;

namespace RoundSoundMimic.Services;

public interface ISystemVolumeService
{
    Task<(int Volume, bool IsMuted)?> GetVolumeAsync();
    Task SetVolumeAsync(int volume, bool isMuted);
    (int Volume, bool IsMuted)? ToggleMute();
}

/// <summary>
/// Reads and updates the default Windows audio render endpoint via NAudio/COM.
/// Kept behind an interface so volume control can later be swapped to a
/// Jellyfin-only implementation without changing the view model.
/// </summary>
public sealed class SystemVolumeService : ISystemVolumeService
{
    public Task<(int Volume, bool IsMuted)?> GetVolumeAsync()
    {
        return Task.Run<(int Volume, bool IsMuted)?>(() =>
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                if (device is null)
                {
                    return null;
                }

                var volumeControl = device.AudioEndpointVolume;
                return ((int)(volumeControl.MasterVolumeLevelScalar * 100), volumeControl.Mute);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to get system volume: {ex.Message}");
                return null;
            }
        });
    }

    public Task SetVolumeAsync(int volume, bool isMuted)
    {
        return Task.Run(() =>
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                if (device is not null)
                {
                    var volumeControl = device.AudioEndpointVolume;
                    volumeControl.MasterVolumeLevelScalar = volume / 100.0f;
                    volumeControl.Mute = isMuted;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to set system volume: {ex.Message}");
            }
        });
    }

    public (int Volume, bool IsMuted)? ToggleMute()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            if (device is null)
            {
                return null;
            }

            var volumeControl = device.AudioEndpointVolume;
            volumeControl.Mute = !volumeControl.Mute;
            var isMuted = volumeControl.Mute;
            var volume = isMuted ? 0 : (int)(volumeControl.MasterVolumeLevelScalar * 100);
            return (volume, isMuted);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to toggle mute: {ex.Message}");
            return null;
        }
    }
}
