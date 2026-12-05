using System;
using System.IO;
using System.Text.Json;

namespace DynamicIsland;

// Все настройки программы. Новые настройки добавляются сюда со значением по умолчанию
public class AppSettings
{
    // Прятать системный индикатор громкости Windows (флажок в трее)
    public bool HideSystemVolumeOsd { get; set; } = true;

    // Прятать островок, когда видео, игра или презентация открыты на весь экран
    public bool HideInFullscreen { get; set; } = true;

    // Громкость внутри Spotify через Web API: Client ID своего приложения и токен входа
    public string SpotifyClientId { get; set; } = "";
    public string SpotifyRefreshToken { get; set; } = "";

    // Модель Claude в чате
    public string ChatModel { get; set; } = ChatService.DefaultModelId;
}

// Загружает и сохраняет настройки в %AppData%\DynamicIsland\settings.json
public static class SettingsService
{
    private static readonly string FolderPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DynamicIsland");

    private static readonly string FilePath = Path.Combine(FolderPath, "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new();
        }
        catch
        {
            // Файл повреждён или недоступен: начинаем с настроек по умолчанию
        }

        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(FolderPath);

            // Пишем во временный файл и подменяем: если программа упадёт посреди записи,
            // старые настройки не пропадут
            string tempPath = FilePath + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(settings, JsonOptions));
            File.Move(tempPath, FilePath, overwrite: true);
        }
        catch
        {
            // Не удалось сохранить — не страшно, программа продолжит работать
        }
    }
}
