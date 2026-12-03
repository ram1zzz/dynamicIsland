using System;
using Forms = System.Windows.Forms;

namespace DynamicIsland;

// Данные о батарее
public record BatteryInfo(
    bool HasBattery,      // есть ли вообще батарея (на ПК её нет)
    int Percent,          // заряд 0..100
    bool IsPluggedIn,     // подключено ли зарядное устройство
    bool IsCharging,      // идёт ли зарядка
    TimeSpan? Remaining); // оставшееся время работы (если Windows его знает)

public static class BatteryService
{
    public static BatteryInfo Read()
    {
        var power = Forms.SystemInformation.PowerStatus;

        bool hasBattery = (power.BatteryChargeStatus & Forms.BatteryChargeStatus.NoSystemBattery) == 0;
        if (!hasBattery)
            return new BatteryInfo(false, 0, true, false, null);

        int percent = (int)Math.Round(Math.Clamp(power.BatteryLifePercent, 0f, 1f) * 100);
        bool pluggedIn = power.PowerLineStatus == Forms.PowerLineStatus.Online;
        bool charging = (power.BatteryChargeStatus & Forms.BatteryChargeStatus.Charging) != 0;

        // -1 означает «неизвестно» (например, когда ноутбук на зарядке)
        TimeSpan? remaining = power.BatteryLifeRemaining >= 0
            ? TimeSpan.FromSeconds(power.BatteryLifeRemaining)
            : null;

        return new BatteryInfo(true, percent, pluggedIn, charging, remaining);
    }
}