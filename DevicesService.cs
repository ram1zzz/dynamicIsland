using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;

namespace DynamicIsland;

// Подключённое Bluetooth-устройство
public record BtDevice(
    string Name,
    string Icon,       // символ шрифта Segoe MDL2 Assets
    int? Battery);     // заряд 0..100 или null, если устройство его не сообщает

// Список подключённых Bluetooth-устройств и их заряд.
// Источник тот же, что у «Параметры → Bluetooth и устройства»
public class DevicesService : IDisposable
{
    // Свойства Windows (PnP)
    private const string BatteryKey = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2"; // DEVPKEY_Bluetooth_Battery
    private const string NodeConnectedKey = "{83DA6326-97A6-4088-9453-A1923F573B29} 15";
    private const string ContainerKey = "System.Devices.ContainerId";

    private const string AepConnected = "System.Devices.Aep.IsConnected";
    private const string AepContainer = "System.Devices.Aep.ContainerId";
    private const string AepCategory = "System.Devices.Aep.Category";

    private static readonly string[] AepProperties = { AepConnected, AepContainer, AepCategory };

    // Селекторы сопряжённых устройств: отвечают мгновенно, без поиска устройств поблизости
    private static readonly string ClassicSelector = BluetoothDevice.GetDeviceSelectorFromPairingState(true);
    private static readonly string LeSelector = BluetoothLEDevice.GetDeviceSelectorFromPairingState(true);

    private readonly List<DeviceWatcher> _watchers = new();

    // Событие: устройство подключилось или отключилось. Приходит из фонового потока!
    public event Action? Changed;

    // Следим за подключением и отключением устройств
    public void Start()
    {
        foreach (var selector in new[] { ClassicSelector, LeSelector })
        {
            try
            {
                var watcher = DeviceInformation.CreateWatcher(
                    selector, AepProperties, DeviceInformationKind.AssociationEndpoint);

                bool ready = false; // первичный перебор устройств — не «изменение»
                watcher.EnumerationCompleted += (_, _) => ready = true;
                watcher.Added += (_, _) => { if (ready) Changed?.Invoke(); };
                watcher.Removed += (_, _) => { if (ready) Changed?.Invoke(); };
                watcher.Updated += (_, update) =>
                {
                    if (ready && update.Properties.ContainsKey(AepConnected)) Changed?.Invoke();
                };

                watcher.Start();
                _watchers.Add(watcher);
            }
            catch
            {
                // нет Bluetooth-адаптера — просто не будет уведомлений
            }
        }
    }

    // Подключённые сейчас устройства с зарядом
    public async Task<List<BtDevice>> GetConnectedAsync()
    {
        // Одно физическое устройство может быть видно и как Classic, и как LE
        // (например, iPhone). Объединяем записи по ContainerId
        var byContainer = new Dictionary<Guid, Entry>();

        foreach (var (selector, isClassic) in new[] { (ClassicSelector, true), (LeSelector, false) })
        {
            DeviceInformationCollection list;
            try
            {
                list = await DeviceInformation.FindAllAsync(
                    selector, AepProperties, DeviceInformationKind.AssociationEndpoint);
            }
            catch
            {
                continue; // нет Bluetooth
            }

            foreach (var d in list)
            {
                if (!(d.Properties.TryGetValue(AepContainer, out var ct) && ct is Guid container)) continue;

                bool connected = d.Properties.TryGetValue(AepConnected, out var c) && c is true;
                string icon = IconFor(d.Properties.TryGetValue(AepCategory, out var cat) ? cat : null);

                if (!byContainer.TryGetValue(container, out var entry))
                {
                    entry = new Entry();
                    byContainer[container] = entry;
                }

                // Хоть одна запись подключена → всё устройство подключено
                // (у iPhone Classic-запись бывает «отключена», а LE — «подключена»)
                entry.Connected |= connected;

                // Имя из Classic-записи обычно «человеческое» (у iPhone по LE бывает просто «4»)
                if (!string.IsNullOrWhiteSpace(d.Name) && (entry.Name == null || (isClassic && !entry.NameIsClassic)))
                {
                    entry.Name = d.Name.Trim();
                    entry.NameIsClassic = isClassic;
                }

                if (entry.Icon == Icons.Generic) entry.Icon = icon;
            }
        }

        var pending = byContainer
            .Where(kv => kv.Value.Connected && kv.Value.Name != null)
            .Select(async kv => new BtDevice(
                kv.Value.Name!,
                kv.Value.Icon,
                await ReadBatteryAsync(kv.Key)))
            .ToList();

        var result = await Task.WhenAll(pending);
        return result.OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    // Сведения об одном физическом устройстве, собранные из его записей
    private class Entry
    {
        public string? Name;
        public bool NameIsClassic;
        public string Icon = Icons.Generic;
        public bool Connected;
    }

    // Заряд хранится в узлах устройства (например, «Hands-Free» у наушников).
    // Windows помнит последнее значение и для отключённых устройств,
    // поэтому читаем только у подключённых, а подключённым узлам отдаём приоритет
    private static async Task<int?> ReadBatteryAsync(Guid container)
    {
        try
        {
            var nodes = await DeviceInformation.FindAllAsync(
                $"{ContainerKey}:=\"{{{container}}}\"",
                new[] { BatteryKey, NodeConnectedKey },
                DeviceInformationKind.Device);

            int? fallback = null;
            foreach (var node in nodes)
            {
                if (!node.Properties.TryGetValue(BatteryKey, out var b) || b is not byte battery) continue;

                bool nodeConnected = node.Properties.TryGetValue(NodeConnectedKey, out var c) && c is true;
                if (nodeConnected) return Math.Clamp((int)battery, 0, 100);
                fallback ??= Math.Clamp((int)battery, 0, 100);
            }

            return fallback;
        }
        catch
        {
            return null;
        }
    }

    // Значки Segoe MDL2 Assets
    private static class Icons
    {
        public const string Headphones = "";
        public const string Speaker = "";
        public const string Phone = "";
        public const string Mouse = "";
        public const string Keyboard = "";
        public const string Gamepad = "";
        public const string Generic = ""; // значок Bluetooth
    }

    // Категория от Windows выглядит как «Communication.Headset.Bluetooth», «Input.Mouse» и т. п.
    private static string IconFor(object? category)
    {
        string text = category switch
        {
            string[] list => string.Join(",", list),
            string s => s,
            _ => ""
        };

        if (Has("Headset") || Has("Headphone") || Has("Earbud")) return Icons.Headphones;
        if (Has("Speaker") || Has("Audio")) return Icons.Speaker;
        if (Has("Phone")) return Icons.Phone;
        if (Has("Mouse") || Has("Pointing")) return Icons.Mouse;
        if (Has("Keyboard")) return Icons.Keyboard;
        if (Has("Gaming") || Has("Gamepad") || Has("Joystick")) return Icons.Gamepad;
        return Icons.Generic;

        bool Has(string word) => text.Contains(word, StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        foreach (var watcher in _watchers)
        {
            try
            {
                if (watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                    watcher.Stop();
            }
            catch { }
        }
        _watchers.Clear();
    }
}
