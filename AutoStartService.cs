using System;
using Microsoft.Win32;

namespace DynamicIsland;

// Автозапуск вместе с Windows через раздел реестра текущего пользователя.
// Права администратора не нужны; программа видна в Диспетчере задач → «Автозагрузка»
public static class AutoStartService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    // Сюда Windows записывает, если автозапуск отключили в Диспетчере задач или Параметрах
    private const string ApprovedKeyPath =
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    private const string ValueName = "DynamicIsland";

    // Путь к запущенному exe в кавычках (в пути могут быть пробелы, например «Dynamic island»)
    private static string Command => $"\"{Environment.ProcessPath}\"";

    // Включён ли автозапуск на самом деле
    public static bool IsEnabled
    {
        get
        {
            try
            {
                using var run = Registry.CurrentUser.OpenSubKey(RunKeyPath);
                if (run?.GetValue(ValueName) is not string) return false;

                // Первый байт записи StartupApproved: чётный = включено, нечётный = отключено
                using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKeyPath);
                if (approved?.GetValue(ValueName) is byte[] { Length: > 0 } data)
                    return (data[0] & 1) == 0;

                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    // Включить или выключить. Возвращает false, если записать в реестр не удалось
    public static bool SetEnabled(bool enabled)
    {
        try
        {
            using var run = Registry.CurrentUser.CreateSubKey(RunKeyPath);

            if (enabled)
            {
                run.SetValue(ValueName, Command);

                // Снимаем отметку «отключено», если её поставили в Диспетчере задач
                using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKeyPath, writable: true);
                approved?.DeleteValue(ValueName, throwOnMissingValue: false);
            }
            else
            {
                run.DeleteValue(ValueName, throwOnMissingValue: false);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }
}
