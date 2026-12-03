using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Windows.Media.Control;
using System.IO;
using System.Windows.Media.Imaging;

namespace DynamicIsland;

// Простая «коробочка» с данными о песне
public record MediaInfo(
    string Title,
    string Artist,
    bool IsPlaying,
    TimeSpan Position,
    TimeSpan Duration);

public class MediaService
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;

    private readonly object _lock = new();

    // Плееры, на события которых мы подписаны
    private readonly List<GlobalSystemMediaTransportControlsSession> _watched = new();

    // Событие: что-то изменилось (песня, пауза/игра, открылся или закрылся плеер).
    // Приходит из фонового потока!
    public event Action? Changed;

    // Подключаемся к менеджеру медиа-сессий Windows (делается один раз)
    public async Task InitAsync()
    {
        _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();

        // Плееры открываются и закрываются: каждый раз переподписываемся на всех
        _manager.SessionsChanged += (_, _) =>
        {
            WatchAllSessions();
            Changed?.Invoke();
        };
        _manager.CurrentSessionChanged += (_, _) => Changed?.Invoke();
        WatchAllSessions();
    }

    // Следим за всеми плеерами сразу: какой показывать, зависит от того, какой играет
    private void WatchAllSessions()
    {
        lock (_lock)
        {
            foreach (var old in _watched)
            {
                try
                {
                    old.PlaybackInfoChanged -= OnPlaybackInfoChanged;
                    old.MediaPropertiesChanged -= OnMediaPropertiesChanged;
                }
                catch { }
            }
            _watched.Clear();

            if (_manager == null) return;

            try
            {
                foreach (var session in _manager.GetSessions())
                {
                    session.PlaybackInfoChanged += OnPlaybackInfoChanged;
                    session.MediaPropertiesChanged += OnMediaPropertiesChanged;
                    _watched.Add(session);
                }
            }
            catch
            {
                // плеер закрылся прямо во время подписки — следующее событие всё поправит
            }
        }
    }

    private void OnPlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender,
        PlaybackInfoChangedEventArgs args) => Changed?.Invoke();

    private void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender,
        MediaPropertiesChangedEventArgs args) => Changed?.Invoke();

    // Какой плеер показывать. Приоритет:
    // 1) играющий Spotify, 2) любой играющий плеер, 3) Spotify на паузе, 4) текущий плеер Windows
    private GlobalSystemMediaTransportControlsSession? GetSession()
    {
        if (_manager == null) return null;

        var sessions = _manager.GetSessions();

        static bool IsSpotify(GlobalSystemMediaTransportControlsSession s) =>
            s.SourceAppUserModelId.Contains("Spotify", StringComparison.OrdinalIgnoreCase);

        static bool IsPlaying(GlobalSystemMediaTransportControlsSession s)
        {
            try
            {
                return s.GetPlaybackInfo().PlaybackStatus ==
                       GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            }
            catch { return false; }
        }

        return sessions.FirstOrDefault(s => IsSpotify(s) && IsPlaying(s))
            ?? sessions.FirstOrDefault(IsPlaying)
            ?? sessions.FirstOrDefault(IsSpotify)
            ?? _manager.GetCurrentSession();
    }

    // Собираем всю информацию о текущей песне
    public async Task<MediaInfo?> GetInfoAsync()
    {
        var session = GetSession();
        if (session == null) return null;

        var props = await session.TryGetMediaPropertiesAsync();
        var playback = session.GetPlaybackInfo();
        var timeline = session.GetTimelineProperties();

        bool isPlaying = playback.PlaybackStatus ==
            GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

        var duration = timeline.EndTime - timeline.StartTime;
        var position = timeline.Position - timeline.StartTime;

        // Windows обновляет позицию не каждую секунду, поэтому
        // дорисовываем время, прошедшее с последнего обновления
        if (isPlaying)
            position += DateTimeOffset.Now - timeline.LastUpdatedTime;

        if (position > duration) position = duration;
        if (position < TimeSpan.Zero) position = TimeSpan.Zero;

        return new MediaInfo(props.Title, props.Artist, isPlaying, position, duration);
    }

    // Кнопки управления
    public async Task PlayPauseAsync()
    {
        var s = GetSession();
        if (s != null) await s.TryTogglePlayPauseAsync();
    }

    // Загружаем обложку текущей песни (или null, если её нет)
    public async Task<BitmapImage?> GetCoverAsync(string? expectedTitle = null, string? expectedArtist = null)
    {
        var session = GetSession();
        if (session == null) return null;

        try
        {
            var props = await session.TryGetMediaPropertiesAsync();
            if (expectedTitle != null && (props.Title != expectedTitle || props.Artist != expectedArtist))
                return null;

            var thumbnail = props.Thumbnail;
            if (thumbnail == null) return null;

            using var winrtStream = await thumbnail.OpenReadAsync();
            using var stream = winrtStream.AsStreamForRead(); // обычный .NET-поток

            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad; // прочитать всё сразу, поток потом можно закрыть
            bitmap.DecodePixelWidth = 176;                 // уменьшаем, чтобы не занимать память
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();                               // делает картинку безопасной для интерфейса
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    public async Task NextAsync()
    {
        var s = GetSession();
        if (s != null) await s.TrySkipNextAsync();
    }

    public async Task PreviousAsync()
    {
        var s = GetSession();
        if (s != null) await s.TrySkipPreviousAsync();
    }
}