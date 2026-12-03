using System;
using System.Collections.Generic;
using Microsoft.Win32;

namespace DynamicIsland;

// Ночной свет Windows. Официального API нет: состояние хранится в реестре в двоичном виде.
// Формат (проверен на Windows 11):
//   [8..9]   = 2A 06, [10..14] = время изменения (unix-секунды, varint)
//   [15..17] = 2A 2B 0E, [18] = длина блока: 0x13 — выключен, 0x15 — включён
//   [19..22] = 43 42 01 00, при включении сразу после них стоят байты 10 00
public static class NightLightService
{
    private const string KeyPath =
        @"Software\Microsoft\Windows\CurrentVersion\CloudStore\Store\DefaultAccount\Current\" +
        @"default$windows.data.bluelightreduction.bluelightreductionstate\" +
        @"windows.data.bluelightreduction.bluelightreductionstate";

    private static byte[]? Read()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
            return key?.GetValue("Data") as byte[];
        }
        catch { return null; }
    }

    // Формат такой, какой мы умеем менять?
    private static bool IsKnownFormat(byte[] d) =>
        d.Length >= 25 && d[8] == 0x2A && d[9] == 0x06 &&
        d[15] == 0x2A && d[16] == 0x2B && d[17] == 0x0E &&
        (d[18] == 0x13 || d[18] == 0x15) &&
        d[19] == 0x43 && d[20] == 0x42 && d[21] == 0x01 && d[22] == 0x00;

    // null — состояние неизвестно (другой формат или нет записи)
    public static bool? IsEnabled()
    {
        var d = Read();
        return d != null && IsKnownFormat(d) ? d[18] == 0x15 : null;
    }

    // Пытается переключить. Возвращает исходные данные (для отката) или null, если формат незнакомый
    public static byte[]? TryToggle()
    {
        var original = Read();
        if (original == null || !IsKnownFormat(original)) return null;

        bool enable = original[18] == 0x13;
        var data = new List<byte>(original);

        if (enable)
        {
            data[18] = 0x15;
            data.InsertRange(23, new byte[] { 0x10, 0x00 });
        }
        else
        {
            if (data[23] != 0x10 || data[24] != 0x00) return null;
            data[18] = 0x13;
            data.RemoveRange(23, 2);
        }

        // Новое время изменения — по нему Windows понимает, что состояние надо применить
        ulong now = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        for (int i = 0; i < 5; i++)
        {
            data[10 + i] = (byte)((now & 0x7F) | (i < 4 ? 0x80UL : 0));
            now >>= 7;
        }

        if (!Write(data.ToArray())) return null;
        return original;
    }

    public static bool Write(byte[] data)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: true);
            if (key == null) return false;
            key.SetValue("Data", data, RegistryValueKind.Binary);
            return true;
        }
        catch { return false; }
    }
}
