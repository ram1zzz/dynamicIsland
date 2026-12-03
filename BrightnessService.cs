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
            // Временная диагностика: показываем, почему не получилось подписаться
            System.Windows.MessageBox.Show("Яркость: " + ex.Message);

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