using System;
using System.Management;

namespace DynamicIsland;

public class BrightnessService : IDisposable
{
    private ManagementEventWatcher? _watcher;

    // Событие: яркость изменилась (в процентах, 0..100)
    public event Action<int>? BrightnessChanged;

    public void Start()
    {
        try
        {
            var scope = new ManagementScope(@"\\.\root\wmi");
            var query = new WqlEventQuery("SELECT * FROM WmiMonitorBrightnessEvent");

            _watcher = new ManagementEventWatcher(scope, query);
            _watcher.EventArrived += OnEventArrived;
            _watcher.Start();
        }
        catch (Exception ex)
        {
            // На ПК и внешних мониторах Windows часто не сообщает о яркости:
            // это нормально, просто не будет всплывашки яркости
            System.Diagnostics.Debug.WriteLine("Яркость недоступна: " + ex.Message);

            _watcher?.Dispose();
            _watcher = null;
        }
    }

    private void OnEventArrived(object sender, EventArrivedEventArgs e)
    {
        try
        {
            int percent = Convert.ToInt32(e.NewEvent["Brightness"]);
            BrightnessChanged?.Invoke(percent);
        }
        catch
        {
            // пропускаем неудачное событие
        }
    }

    // Текущая яркость встроенного экрана (0..100) или null, если её нельзя менять (ПК, внешний монитор)
    public static int? GetLevel()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\wmi", "SELECT CurrentBrightness FROM WmiMonitorBrightness");
            foreach (ManagementObject obj in searcher.Get())
                using (obj) return Convert.ToInt32(obj["CurrentBrightness"]);
        }
        catch { }
        return null;
    }

    // Установка яркости — медленный вызов WMI, поэтому делаем в фоне,
    // а при быстром перетаскивании ползунка применяем только последнее значение
    private static readonly object SetLock = new();
    private static int? _pendingLevel;
    private static bool _setting;

    public static void SetLevel(int percent)
    {
        lock (SetLock)
        {
            _pendingLevel = Math.Clamp(percent, 0, 100);
            if (_setting) return;
            _setting = true;
        }

        System.Threading.Tasks.Task.Run(() =>
        {
            while (true)
            {
                int level;
                lock (SetLock)
                {
                    if (_pendingLevel is not int next) { _setting = false; return; }
                    level = next;
                    _pendingLevel = null;
                }

                try
                {
                    using var searcher = new ManagementObjectSearcher(@"root\wmi", "SELECT * FROM WmiMonitorBrightnessMethods");
                    foreach (ManagementObject obj in searcher.Get())
                        using (obj) obj.InvokeMethod("WmiSetBrightness", new object[] { (uint)1, (byte)level });
                }
                catch { }
            }
        });
    }

    public void Dispose()
    {
        if (_watcher == null) return;

        try
        {
            _watcher.EventArrived -= OnEventArrived;
            _watcher.Stop();
        }
        catch { }

        _watcher.Dispose();
    }
}