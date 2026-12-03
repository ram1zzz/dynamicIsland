using System;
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

    // Подключаемся к менеджеру медиа-сессий Windows (делается один раз)
    public async Task InitAsync()
    {
        _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
    }

    // Ищем сессию Spotify. Если её нет, берём любой текущий плеер
    private GlobalSystemMediaTransportControlsSession? GetSession()
    {
        if (_manager == null) return null;

        var spotify = _manager.GetSessions().FirstOrDefault(s =>
            s.SourceAppUserModelId.Contains("Spotify", StringComparison.OrdinalIgnoreCase));

        return spotify ?? _manager.GetCurrentSession();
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
    public async Task<BitmapImage?> GetCoverAsync()
    {
        var session = GetSession();
        if (session == null) return null;

        try
        {
            var props = await session.TryGetMediaPropertiesAsync();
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