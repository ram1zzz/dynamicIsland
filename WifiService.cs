using System;
using System.Threading;
using System.Threading.Tasks;
using Windows.Networking.Connectivity;

namespace DynamicIsland;

public class WifiService : IDisposable
{
    private readonly object _lock = new();
    private CancellationTokenSource? _debounce; // для «антидребезга»
    private string? _lastName;                  // последнее известное имя сети (null = нет Wi-Fi)

    // Событие: имя сети изменилось (null означает «Wi-Fi не подключён»)
    public event Action<string?>? WifiChanged;

    public void Start()
    {
        // Запоминаем текущее состояние, чтобы не показывать всплывашку при запуске
        _lastName = ReadWifiName();
        NetworkInformation.NetworkStatusChanged += OnNetworkStatusChanged;
    }

    // Windows сообщила, что что-то изменилось в сети
    private void OnNetworkStatusChanged(object sender)
    {
        CancellationTokenSource cts;

        lock (_lock)
        {
            _debounce?.Cancel(); // отменяем предыдущую ожидающую проверку
            cts = new CancellationTokenSource();
            _debounce = cts;
        }

        _ = CheckAfterDelayAsync(cts.Token);
    }

    // Ждём, пока события «утихнут», и только потом проверяем итог
    private async Task CheckAfterDelayAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(1500, token);

            string? name = ReadWifiName();
            if (name == _lastName) return; // ничего не изменилось

            _lastName = name;
            WifiChanged?.Invoke(name);
        }
        catch (OperationCanceledException)
        {
            // пришло новое событие, эта проверка уже не нужна
        }
        catch
        {
            // ошибка чтения сети: пропускаем
        }
    }

    // Состояние интернета для вкладки «Управление»: значок, название сети, статус
    public static (string Icon, string Name, string Status) GetInternetStatus()
    {
        try
        {
            var profile = NetworkInformation.GetInternetConnectionProfile();
            if (profile == null) return ("", "Нет подключения", "Сеть не найдена");

            string status = profile.GetNetworkConnectivityLevel() switch
            {
                NetworkConnectivityLevel.InternetAccess => "Интернет есть",
                NetworkConnectivityLevel.ConstrainedInternetAccess => "Ограниченный доступ",
                _ => "Без интернета"
            };

            if (profile.IsWlanConnectionProfile)
                return ("", ReadWifiName() ?? profile.ProfileName, status);
            if (profile.IsWwanConnectionProfile)
                return ("", profile.ProfileName, status);
            return ("", "Ethernet", status);
        }
        catch
        {
            return ("", "Нет данных", "");
        }
    }

    // Возвращает имя подключённой Wi-Fi сети или null, если Wi-Fi не подключён
    private static string? ReadWifiName()
    {
        try
        {
            foreach (var profile in NetworkInformation.GetConnectionProfiles())
            {
                if (!profile.IsWlanConnectionProfile) continue;
                if (profile.GetNetworkConnectivityLevel() == NetworkConnectivityLevel.None) continue;

                // Пробуем получить настоящее имя сети (SSID)
                string? ssid = null;
                try { ssid = profile.WlanConnectionProfileDetails.GetConnectedSsid(); }
                catch { }

                // Если не вышло (например, нет доступа к расположению), берём имя профиля
                return string.IsNullOrWhiteSpace(ssid) ? profile.ProfileName : ssid;
            }
        }
        catch
        {
            // нет сетевых данных
        }

        return null;
    }

    public void Dispose()
    {
        try { NetworkInformation.NetworkStatusChanged -= OnNetworkStatusChanged; }
        catch { }

        lock (_lock) { _debounce?.Cancel(); }
    }
}