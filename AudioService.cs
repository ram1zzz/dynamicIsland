using System;
using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace DynamicIsland;

public class AudioService : IDisposable, IMMNotificationClient
{
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly object _lock = new();   // защита от одновременного доступа из разных потоков
    private MMDevice? _device;               // для поиска Spotify
    private MMDevice? _masterDevice;         // для общей громкости
    private AudioSessionControl? _spotifySession;
    private SimpleAudioVolume? _spotifyVolume;

    // Событие: общая громкость изменилась (громкость 0..1, выключен ли звук)
    public event Action<float, bool>? MasterVolumeChanged;

    // ---------- Общая громкость ----------

    public void StartMasterWatch()
    {
        AttachMasterDevice();

        // Просим Windows сообщать, когда устройство вывода по умолчанию меняется
        try { _enumerator.RegisterEndpointNotificationCallback(this); }
        catch { }
    }

    private void AttachMasterDevice()
    {
        lock (_lock)
        {
            DetachMasterDevice();

            try
            {
                _masterDevice = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                _masterDevice.AudioEndpointVolume.OnVolumeNotification += OnMasterVolumeNotification;
            }
            catch
            {
                // нет звукового устройства
            }
        }
    }

    private void DetachMasterDevice()
    {
        if (_masterDevice == null) return;

        try { _masterDevice.AudioEndpointVolume.OnVolumeNotification -= OnMasterVolumeNotification; }
        catch { }
        try { _masterDevice.Dispose(); }
        catch { }

        _masterDevice = null;
    }

    private AudioEndpointVolume? GetEndpointVolume()
    {
        lock (_lock)
        {
            try { return _masterDevice?.AudioEndpointVolume; }
            catch { return null; }
        }
    }

    private void OnMasterVolumeNotification(AudioVolumeNotificationData data)
    {
        MasterVolumeChanged?.Invoke(data.MasterVolume, data.Muted);
    }

    public float GetMasterVolume()
    {
        try { return GetEndpointVolume()?.MasterVolumeLevelScalar ?? 0f; }
        catch { return 0f; }
    }

    public bool IsMasterMuted()
    {
        try { return GetEndpointVolume()?.Mute ?? false; }
        catch { return false; }
    }

    // Изменить общую громкость на delta (например, +0.02 = на 2% громче)
    public void ChangeMasterVolume(float delta)
    {
        try
        {
            var volume = GetEndpointVolume();
            if (volume == null) return;

            // Как в Windows: «громче» при выключенном звуке сначала включает звук
            if (volume.Mute && delta > 0) volume.Mute = false;

            volume.MasterVolumeLevelScalar =
                Math.Clamp(volume.MasterVolumeLevelScalar + delta, 0f, 1f);
        }
        catch { }
    }

    public void SetMasterVolume(float level)
    {
        try
        {
            var volume = GetEndpointVolume();
            if (volume == null) return;
            if (volume.Mute && level > 0) volume.Mute = false;
            volume.MasterVolumeLevelScalar = Math.Clamp(level, 0f, 1f);
        }
        catch { }
    }

    public void ToggleMasterMute()
    {
        try
        {
            var volume = GetEndpointVolume();
            if (volume != null) volume.Mute = !volume.Mute;
        }
        catch { }
    }

    // ---------- Громкость Spotify ----------

    public bool HasSession
    {
        get
        {
            lock (_lock) { return _spotifyVolume != null; }
        }
    }

    public bool Refresh()
    {
        lock (_lock)
        {
            DetachSpotifySession();

            try
            {
                _device = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);

                var sessions = _device.AudioSessionManager.Sessions;
                for (int i = 0; i < sessions.Count; i++)
                {
                    var session = sessions[i];
                    int pid = (int)session.GetProcessID;
                    if (pid == 0)
                    {
                        session.Dispose(); // системные звуки Windows
                        continue;
                    }

                    bool matched = false;
                    try
                    {
                        using var process = Process.GetProcessById(pid);
                        if (process.ProcessName.Contains("Spotify", StringComparison.OrdinalIgnoreCase))
                        {
                            _spotifySession = session;
                            _spotifyVolume = session.SimpleAudioVolume;
                            matched = true;
                        }
                    }
                    catch
                    {
                        // процесс мог закрыться, пока мы его проверяли: пропускаем
                    }

                    if (!matched) session.Dispose();
                    else break;
                }
            }
            catch
            {
                // нет звукового устройства или другая проблема
            }

            return _spotifyVolume != null;
        }
    }

    private void DetachSpotifySession()
    {
        try { _spotifyVolume?.Dispose(); }
        catch { }
        try { _spotifySession?.Dispose(); }
        catch { }
        try { _device?.Dispose(); }
        catch { }

        _spotifyVolume = null;
        _spotifySession = null;
        _device = null;
    }

    public float? GetSpotifyVolume()
    {
        lock (_lock)
        {
            try { return _spotifyVolume?.Volume; }
            catch { return null; }
        }
    }

    public void SetSpotifyVolume(float volume)
    {
        lock (_lock)
        {
            if (_spotifyVolume == null) return;
            try { _spotifyVolume.Volume = Math.Clamp(volume, 0f, 1f); }
            catch { }
        }
    }

    // ---------- Уведомления Windows об устройствах ----------

    // Вызывается, когда Windows сменила устройство вывода по умолчанию (например, подключили наушники)
    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (flow == DataFlow.Render && role == Role.Multimedia)
            AttachMasterDevice();
    }

    // Остальные уведомления нам не нужны, но интерфейс требует их наличия
    public void OnDeviceStateChanged(string deviceId, DeviceState newState) { }
    public void OnDeviceAdded(string pwstrDeviceId) { }
    public void OnDeviceRemoved(string deviceId) { }
    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

    public void Dispose()
    {
        try { _enumerator.UnregisterEndpointNotificationCallback(this); }
        catch { }

        lock (_lock)
        {
            DetachMasterDevice();
            DetachSpotifySession();
        }

        _enumerator.Dispose();
    }
}