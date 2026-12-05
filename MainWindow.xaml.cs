using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace DynamicIsland;

public partial class MainWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_APPWINDOW = 0x00040000;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);

    private Forms.NotifyIcon? _tray;
    private Forms.ToolStripMenuItem? _osdMenuItem; // флажок «Скрывать системный индикатор»

    private readonly AppSettings _settings = SettingsService.Load();
    private SpotifyApiService _spotifyApi = null!;
    private bool _cleanedUp; // ресурсы уже освобождены (защита от повторного выхода)
    private bool _fullscreen; // на этом мониторе открыто полноэкранное окно — островок спрятан

    private readonly MediaService _media = new();
    private readonly AudioService _audio = new();
    private readonly BrightnessService _brightness = new();
    private readonly WifiService _wifi = new();
    private readonly DevicesService _devices = new();
    private bool _devicesRefreshing;
    private int _devicesTick; // заряд устройств меняется медленно: обновляем раз в 15 секунд
    private readonly ChatService _chat = new();
    private readonly VolumeKeyInterceptor _keys = new();

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromMilliseconds(1800) };

    private bool _mediaReady;
    private bool _isHovered;      // островок сейчас раскрыт (курсор на нём или идёт ввод в чате)
    private bool _toastVisible;   // сейчас показана какая-нибудь всплывашка
    private bool _chatBusy;       // ждём ответ от Claude
    private int _chatRequestId;   // номер текущего вопроса: устаревшие ответы не должны затирать новый чат
    private Popup? _modelMenu; // меню выбора модели
    private long _modelMenuClosedOnButtonTick;
    private Popup? _wifiMenu;  // меню выбора Wi-Fi сети
    private long _wifiMenuClosedOnTileTick;
    private bool _wifiBusy;
    private FrameworkElement? _activeToast; // какая именно (громкость/яркость или Wi-Fi)

    // Страницы раскрытого островка
    private readonly List<FrameworkElement> _pages = new();
    private int _pageIndex;       // номер текущей страницы: 0 = Spotify, 1 = Батарея, 2 = Чат, 3 = Управление
    private long _lastWheelTick;  // когда в последний раз крутили колёсико

    private string _lastTrackKey = "";
    private int _coverTries;
    private bool _coverLoaded;
    private Brush? _emptyCoverBrush;
    private Brush? _emptyCompactCoverBrush;

    // Обновление медиа может прийти одновременно от таймера, событий и кнопок:
    // выполняем по одному, а лишние запросы склеиваем в один повтор
    private bool _mediaRefreshing;
    private bool _mediaRefreshPending;

    // ---------- Живой свёрнутый вид ----------
    private const double CompactWidth = 176;      // спокойная «таблетка»: время, громкость и батарея
    private const double CompactMusicWidth = 220; // «таблетка» с обложкой и эквалайзером
    private bool _musicLive;     // в свёрнутом виде показываем музыку, а не надпись
    private bool _musicPlaying;  // музыка именно играет (не на паузе)
    private bool _eqRunning;     // полоски эквалайзера сейчас анимируются
    private readonly List<ScaleTransform> _eqBars = new();
    private readonly SolidColorBrush _eqBrush = new(Colors.White); // цвет полосок = цвет обложки

    // После паузы ещё немного показываем музыку, потом возвращаем время и батарею
    private readonly DispatcherTimer _pauseTimer = new() { Interval = TimeSpan.FromSeconds(5) };

    // Часы и заряд в спокойном виде. Тик раз в секунду дешёвый: текст меняется, только когда нужно
    private readonly DispatcherTimer _clockTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private int _batteryTick;   // заряд читаем не каждую секунду, а раз в 10 тиков
    private bool? _lastPluggedIn; // было ли подключено к сети при прошлой проверке (null = ещё не проверяли)
    private int _controlsTick;    // вкладка «Управление»: интернет обновляем раз в 3 секунды
    private bool _controlsRefreshing;
    private bool _controlsFullPending;
    private bool _spotifyVolumeRefreshing;

    // Цвета заполнения батареи
    private static readonly Brush ChargingBrush = new SolidColorBrush(Color.FromRgb(0x34, 0xC7, 0x59)); // зелёный
    private static readonly Brush LowBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0x45, 0x3A));      // красный

    public MainWindow()
    {
        InitializeComponent();
        _emptyCoverBrush = CoverBorder.Background;
        _emptyCompactCoverBrush = CompactCover.Background;
        Loaded += OnLoaded;
        BuildEqualizer();
        BuildClaudeLogo();
        AgyLogo.Content = ModelIcons.CreateAntigravityLogo(18);

        _chat.ModelId = ChatService.FindModel(_settings.ChatModel).Id;
        UpdateModelButton();

        _pauseTimer.Tick += (_, _) =>
        {
            _pauseTimer.Stop();
            SetMusicLive(false);
        };

        _clockTimer.Tick += (_, _) =>
        {
            RefreshCompactIdle();
            UpdateFullscreen();
        };
        RefreshCompactIdle(forceBattery: true);
        _clockTimer.Start();

        // Зарядку подключили или отключили — обновляем значок сразу, не дожидаясь таймера
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        // Список страниц: порядок = порядок переключения
        _pages.Add(SpotifyPage);
        _pages.Add(BatteryPage);
        _pages.Add(ChatPage);
        _pages.Add(ControlsPage);

        // Ползунки
        _spotifyApi = new SpotifyApiService(_settings);
        AttachSlider(VolumeHit, VolumeBar, v => _ = SetSpotifyVolumeAsync((float)v));
        AttachSlider(ControlVolumeHit, ControlVolumeBar, v =>
        {
            _audio.SetMasterVolume((float)v);
            ControlVolumeText.Text = ((int)Math.Round(v * 100)).ToString();
        });
        AttachSlider(ControlBrightnessHit, ControlBrightnessBar, v =>
        {
            int percent = (int)Math.Round(v * 100);
            BrightnessService.SetLevel(percent);
            ControlBrightnessText.Text = percent.ToString();
        });
        BuildDots();

        // Раз в секунду обновляем только ту страницу, которая сейчас на экране
        // (таймер работает лишь пока островок раскрыт)
        _timer.Tick += async (_, _) =>
        {
            if (_pageIndex == 0)
            {
                await RefreshMediaAsync();

                // Если Spotify ещё не нашёлся (пока ничего не играло), ищем снова
                if (!_audio.HasSession) _ = RefreshSpotifyVolumeAsync();
            }
            else if (_pageIndex == 1)
            {
                RefreshBattery();
                if (++_devicesTick >= 15) await RefreshDevicesAsync();
            }
            else if (_pageIndex == 3 && ++_controlsTick >= 3)
            {
                await RefreshControlsAsync(full: false);
            }
        };

        // Время показа всплывашки вышло: сворачиваем
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            HideToast();
        };

        // События приходят из других потоков, поэтому передаём работу в поток интерфейса
        _audio.MasterVolumeChanged += (volume, muted) =>
            Dispatcher.InvokeAsync(() => ShowVolumeToast(volume, muted));

        _brightness.BrightnessChanged += percent =>
            Dispatcher.InvokeAsync(() => ShowBrightnessToast(percent));

        _wifi.WifiChanged += name =>
            Dispatcher.InvokeAsync(() =>
            {
                ShowWifiToast(name);
                if (_isHovered && _pageIndex == 3) _ = RefreshControlsAsync(full: false);
            });

        // Устройство подключилось/отключилось: если страница устройств на экране, обновляем её
        _devices.Changed += () => Dispatcher.InvokeAsync(() =>
        {
            if (_isHovered && _pageIndex == 1) _ = RefreshDevicesAsync();
        });

        CreateTrayIcon();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // Не показываем прозрачное окно-оверлей в Alt+Tab
        var hwnd = new WindowInteropHelper(this).Handle;
        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, (exStyle | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW);
    }

    private void PositionAtTopCenter()
    {
        Left = (SystemParameters.PrimaryScreenWidth - Width) / 2;
        Top = 8;
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (_cleanedUp) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (!_cleanedUp) PositionAtTopCenter();
        });
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        PositionAtTopCenter();

        // Следим за общей громкостью, яркостью и сетью
        _audio.StartMasterWatch();
        MasterBar.Value = _audio.GetMasterVolume();
        CompactVolumeIcon.Text = GetVolumeIcon(_audio.GetMasterVolume(), _audio.IsMasterMuted());
        _brightness.Start();
        _wifi.Start();
        _devices.Start();

        // Перехват клавиш громкости: шаг 2%, как в Windows
        _keys.Attach(new WindowInteropHelper(this).Handle);
        _keys.VolumeStep += step => _audio.ChangeMasterVolume(step * 0.02f);
        _keys.MuteToggle += () => _audio.ToggleMasterMute();
        UpdateVolumeKeys();

        try
        {
            // Windows сама сообщает о смене песни и паузе: свёрнутый вид реагирует сразу
            _media.Changed += () => Dispatcher.InvokeAsync(() => _ = RefreshMediaAsync());
            await _media.InitAsync();
            _mediaReady = true;
            await RefreshMediaAsync(); // вдруг музыка уже играет
        }
        catch
        {
            // Если Windows не дала доступ к медиа, островок просто покажет «Ничего не играет»
        }
    }

    // ---------- Анимации ----------

    private void AnimateSize(double width, double height)
    {
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        var time = TimeSpan.FromMilliseconds(250);

        Island.BeginAnimation(WidthProperty,
            new DoubleAnimation(width, time) { EasingFunction = ease });
        Island.BeginAnimation(HeightProperty,
            new DoubleAnimation(height, time) { EasingFunction = ease });
    }

    private static void FadeTo(UIElement element, double opacity)
    {
        element.BeginAnimation(OpacityProperty,
            new DoubleAnimation(opacity, TimeSpan.FromMilliseconds(200)));
    }

    private async void Island_MouseEnter(object sender, MouseEventArgs e)
    {
        _isHovered = true;

        // Если шла всплывашка, убираем её: раскрытый вид важнее
        _toastTimer.Stop();
        _toastVisible = false;
        if (_activeToast != null) FadeTo(_activeToast, 0);
        _activeToast = null;

        AnimateSize(380, ExpandedHeight);
        HideCompact();
        FadeTo(ExpandedPanel, 1);
        ExpandedPanel.IsHitTestVisible = true;

        // При раскрытии один раз обновляем всё сразу
        _ = RefreshSpotifyVolumeAsync();
        RefreshBattery();
        if (_pageIndex == 1) _ = RefreshDevicesAsync();
        else if (_pageIndex == 3) _ = RefreshControlsAsync(full: true);
        await RefreshMediaAsync();

        if (_isHovered) _timer.Start(); // курсор мог уйти, пока мы ждали
    }

    // Высота раскрытого островка = высота текущей страницы (у чата она больше)
    private double ExpandedHeight => _pages[_pageIndex].Height;

    private void Island_MouseLeave(object sender, MouseEventArgs e)
    {
        // Открыто всплывающее меню: мышь ушла в него, а не с островка
        if (_modelMenu?.IsOpen == true || _wifiMenu?.IsOpen == true) return;

        // Пока вы печатаете в чате, островок не сворачиваем
        if (ChatInput.IsKeyboardFocused) return;

        Collapse();
    }

    // Свернуть островок
    private void Collapse()
    {
        _isHovered = false;
        _timer.Stop(); // свёрнуты: незачем тратить ресурсы на обновление
        ExpandedPanel.IsHitTestVisible = false;

        FadeTo(ExpandedPanel, 0);
        ShowCompact();
        ApplyIslandVisibility(); // если за это время открылся полноэкранный режим — прячемся
    }

    // ---------- Свёрнутый вид: надпись или музыка ----------

    // Свёрнутый вид сейчас на экране (не раскрыт и не показывает всплывашку)
    private bool IsCompactShown => !_isHovered && !_toastVisible;

    // Вернуться к свёрнутому виду: с музыкой, если она играет, иначе с надписью
    private void ShowCompact()
    {
        AnimateSize(_musicLive ? CompactMusicWidth : CompactWidth, 36);
        FadeTo(CompactIdle, _musicLive ? 0 : 1);
        FadeTo(CompactMusic, _musicLive ? 1 : 0);
        UpdateEqualizer();
    }

    // Убрать свёрнутый вид (островок раскрывается или показывает всплывашку)
    private void HideCompact()
    {
        FadeTo(CompactIdle, 0);
        FadeTo(CompactMusic, 0);
        UpdateEqualizer();
    }

    private void SetMusicLive(bool live)
    {
        if (live == _musicLive) return;
        _musicLive = live;

        if (IsCompactShown) ShowCompact(); // плавно меняем ширину и содержимое
        else UpdateEqualizer();
    }

    // Решаем по свежим данным плеера, показывать ли музыку в свёрнутом виде
    private void UpdateMusicLive(MediaInfo? info)
    {
        _musicPlaying = info?.IsPlaying == true;

        if (info == null)
        {
            // Плеер закрыли: сразу возвращаем надпись
            _pauseTimer.Stop();
            SetMusicLive(false);
        }
        else if (info.IsPlaying)
        {
            _pauseTimer.Stop();
            SetMusicLive(true);
        }
        else if (_musicLive && !_pauseTimer.IsEnabled)
        {
            // Пауза: полоски замирают, а через несколько секунд вид сворачивается в надпись
            _pauseTimer.Start();
        }

        UpdateEqualizer();
    }

    // ---------- Спокойный вид: часы и батарея ----------

    private void RefreshCompactIdle(bool forceBattery = false)
    {
        string time = DateTime.Now.ToString("H:mm");
        if (ClockText.Text != time) ClockText.Text = time;

        if (!forceBattery && ++_batteryTick < 10) return;
        _batteryTick = 0;

        var info = BatteryService.Read();

        // На ПК без батареи показываем только время
        CompactBattery.Visibility = info.HasBattery ? Visibility.Visible : Visibility.Collapsed;
        if (!info.HasBattery) return;

        CompactBatteryText.Text = $"{info.Percent}%";

        // Внутренняя ширина мини-батареи = 17 пикселей (22 минус рамка и отступы)
        CompactBatteryFill.Width = Math.Max(1.5, 17 * info.Percent / 100.0);
        CompactBatteryFill.Background = GetBatteryBrush(info);
        CompactBolt.Visibility = info.IsCharging ? Visibility.Visible : Visibility.Collapsed;

        // Зарядку подключили или отключили — показываем всплывашку
        // (при первом чтении после запуска только запоминаем состояние)
        if (_lastPluggedIn is bool was && was != info.IsPluggedIn)
            ShowChargingToast(info);
        _lastPluggedIn = info.IsPluggedIn;
    }

    private async void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (_cleanedUp || e.Mode != Microsoft.Win32.PowerModes.StatusChange) return;

        await Dispatcher.InvokeAsync(() =>
        {
            if (!_cleanedUp) RefreshCompactIdle(forceBattery: true);
        });

        // Windows иногда обновляет состояние питания чуть позже события — проверяем ещё раз
        await Task.Delay(1000);
        if (_cleanedUp) return;

        await Dispatcher.InvokeAsync(() =>
        {
            if (!_cleanedUp) RefreshCompactIdle(forceBattery: true);
        });
    }

    // Цвет заряда: зелёный при зарядке, красный при низком заряде, иначе белый
    private static Brush GetBatteryBrush(BatteryInfo info)
    {
        if (info.IsCharging) return ChargingBrush;
        if (info.HasBattery && info.Percent <= 15 && !info.IsPluggedIn) return LowBrush;
        return Brushes.White;
    }

    // ---------- Эквалайзер ----------

    private void BuildEqualizer()
    {
        Equalizer.Children.Clear();
        _eqBars.Clear();

        for (int i = 0; i < 4; i++)
        {
            var scale = new ScaleTransform(1, 0.25);
            var bar = new Rectangle
            {
                Width = 3,
                Height = 16,
                RadiusX = 1.5,
                RadiusY = 1.5,
                Margin = new Thickness(1.5, 0, 1.5, 0),
                Fill = _eqBrush,
                RenderTransformOrigin = new Point(0.5, 0.5), // растут от центра вверх и вниз
                RenderTransform = scale
            };

            Equalizer.Children.Add(bar);
            _eqBars.Add(scale);
        }
    }

    // Анимация нужна, только если полоски видны и музыка играет — иначе не тратим ресурсы
    private void UpdateEqualizer()
    {
        bool run = _musicLive && _musicPlaying && IsCompactShown && !_fullscreen &&
                   Visibility == Visibility.Visible;
        if (run == _eqRunning) return;
        _eqRunning = run;

        if (run) StartEqualizer();
        else StopEqualizer();
    }

    private void StartEqualizer()
    {
        // У каждой полоски свой «ритм» из случайных высот, чтобы не дёргались синхронно
        var random = new Random();

        for (int i = 0; i < _eqBars.Count; i++)
        {
            var animation = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
            var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
            double time = 0;
            double first = 0.3 + random.NextDouble() * 0.7;

            animation.KeyFrames.Add(new EasingDoubleKeyFrame(first, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            for (int k = 0; k < 6; k++)
            {
                time += 0.18 + random.NextDouble() * 0.17;
                double height = 0.2 + random.NextDouble() * 0.8;
                animation.KeyFrames.Add(new EasingDoubleKeyFrame(height,
                    KeyTime.FromTimeSpan(TimeSpan.FromSeconds(time)), ease));
            }
            // Возвращаемся к первой высоте, чтобы повтор был без рывка
            time += 0.25;
            animation.KeyFrames.Add(new EasingDoubleKeyFrame(first,
                KeyTime.FromTimeSpan(TimeSpan.FromSeconds(time)), ease));

            _eqBars[i].BeginAnimation(ScaleTransform.ScaleYProperty, animation);
        }
    }

    private void StopEqualizer()
    {
        // Плавно опускаем полоски в «спокойное» положение
        foreach (var scale in _eqBars)
            scale.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(0.25, TimeSpan.FromMilliseconds(250)));
    }

    // Основной цвет обложки: насыщенные пиксели весят больше, чтобы серый фон не «съедал» цвет
    private static Color GetAccentColor(BitmapSource cover)
    {
        try
        {
            var small = new TransformedBitmap(cover,
                new ScaleTransform(16.0 / cover.PixelWidth, 16.0 / cover.PixelHeight));
            var pixels32 = new FormatConvertedBitmap(small, PixelFormats.Bgra32, null, 0);

            int w = pixels32.PixelWidth, h = pixels32.PixelHeight;
            var px = new byte[w * h * 4];
            pixels32.CopyPixels(px, w * 4, 0);

            double r = 0, g = 0, b = 0, total = 0;
            for (int i = 0; i < px.Length; i += 4)
            {
                byte pb = px[i], pg = px[i + 1], pr = px[i + 2];
                int max = Math.Max(pr, Math.Max(pg, pb));
                int min = Math.Min(pr, Math.Min(pg, pb));

                double weight = 0.05 + (max - min) / 255.0;  // насыщенность
                if (max < 40) weight *= 0.2;                  // почти чёрные пиксели почти не учитываем

                r += pr * weight; g += pg * weight; b += pb * weight; total += weight;
            }

            r /= total; g /= total; b /= total;

            // Почти серый цвет — берём белый, иначе на чёрном фоне будет скучно
            double top = Math.Max(r, Math.Max(g, b));
            double bottom = Math.Min(r, Math.Min(g, b));
            if (top - bottom < 25) return Colors.White;

            // Осветляем, чтобы полоски были хорошо видны на чёрном
            double k = top < 210 ? 210 / Math.Max(top, 1) : 1;
            return Color.FromRgb(
                (byte)Math.Min(255, r * k),
                (byte)Math.Min(255, g * k),
                (byte)Math.Min(255, b * k));
        }
        catch
        {
            return Colors.White;
        }
    }

    // ---------- Страницы ----------

    // Колёсико мыши: вниз = следующая страница, вверх = предыдущая
    private void Island_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_isHovered) return;

        // Тачпад присылает много событий подряд: пропускаем лишние, чтобы страницы не «пролистывались»
        long now = Environment.TickCount64;
        if (now - _lastWheelTick < 350) return;
        _lastWheelTick = now;

        ShowPage(_pageIndex + (e.Delta < 0 ? 1 : -1));
        e.Handled = true;
    }

    // Колёсико над ответом чата: если текст длинный, прокручиваем его,
    // а если прокручивать нечего, передаём колёсико островку для смены страницы
    private void ChatScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (ChatScroll.ScrollableHeight > 0) return;

        e.Handled = true;
        Island_MouseWheel(sender, e);
    }

    private void ShowPage(int newIndex)
    {
        if (newIndex == _pageIndex || newIndex < 0 || newIndex >= _pages.Count) return;

        int direction = newIndex > _pageIndex ? 1 : -1; // 1 = вниз по списку, -1 = вверх
        var oldPage = _pages[_pageIndex];
        var newPage = _pages[newIndex];

        // Уходим со страницы чата: убираем курсор из поля ввода
        if (oldPage == ChatPage) Keyboard.ClearFocus();

        // Нажимать можно только на видимую страницу
        oldPage.IsHitTestVisible = false;
        newPage.IsHitTestVisible = true;

        // Старая страница уезжает вверх (или вниз) и исчезает,
        // новая приезжает с противоположной стороны
        Slide(oldPage, 0, -direction * 30, 0);
        Slide(newPage, direction * 30, 0, 1);

        _pageIndex = newIndex;
        AnimateSize(380, ExpandedHeight); // чат выше остальных страниц
        UpdateDots();

        // Сразу обновляем данные новой страницы
        if (newIndex == 0)
        {
            _ = RefreshSpotifyVolumeAsync();
            _ = RefreshMediaAsync();
        }
        else if (newIndex == 1)
        {
            RefreshBattery();
            _ = RefreshDevicesAsync();
        }
        else if (newIndex == 3)
        {
            _ = RefreshControlsAsync(full: true);
        }
    }

    // Сдвиг по вертикали + изменение прозрачности
    private static void Slide(FrameworkElement page, double fromY, double toY, double toOpacity)
    {
        var time = TimeSpan.FromMilliseconds(220);
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };

        if (page.RenderTransform is TranslateTransform shift)
        {
            shift.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(fromY, toY, time) { EasingFunction = ease });
        }

        page.BeginAnimation(OpacityProperty, new DoubleAnimation(toOpacity, time));
    }

    // Создаём по точке на каждую страницу; клик по точке открывает страницу
    private void BuildDots()
    {
        Dots.Children.Clear();

        for (int i = 0; i < _pages.Count; i++)
        {
            int index = i;
            var dot = new Ellipse
            {
                Width = 6,
                Height = 6,
                Margin = new Thickness(0, 4, 0, 4),
                Fill = Brushes.White,
                Cursor = Cursors.Hand
            };
            dot.MouseLeftButtonDown += (_, _) => ShowPage(index);
            Dots.Children.Add(dot);
        }

        UpdateDots();
    }

    // Текущая точка яркая, остальные бледные
    private void UpdateDots()
    {
        for (int i = 0; i < Dots.Children.Count; i++)
            Dots.Children[i].Opacity = i == _pageIndex ? 1 : 0.3;
    }

    // ---------- Чат с Claude ----------

    private async void ChatSend_Click(object sender, RoutedEventArgs e) => await SendChatAsync();

    private async void ChatInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await SendChatAsync();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Keyboard.ClearFocus(); // курсор уходит из поля, сработает сворачивание
        }
    }

    // Курсор ушёл из поля ввода: если мышь не на островке, сворачиваем его
    private void ChatInput_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_modelMenu?.IsOpen == true || _wifiMenu?.IsOpen == true) return; // фокус ушёл во всплывающее меню
        if (!Island.IsMouseOver) Collapse();
    }

    private async Task SendChatAsync()
    {
        if (_chatBusy) return; // предыдущий вопрос ещё обрабатывается

        string text = ChatInput.Text.Trim();
        if (text.Length == 0) return;

        _chatBusy = true;
        int requestId = ++_chatRequestId;
        ChatInput.Clear();
        ChatAnswer.Text = "Думаю…";
        ChatScroll.ScrollToTop();

        try
        {
            // Ответ приходит по кусочкам: показываем его по мере появления
            var (ok, reply) = await _chat.AskStreamingAsync(text, partial =>
            {
                if (requestId != _chatRequestId) return; // пока ждали, начали новый чат

                ChatAnswer.Text = partial.Length == 0 ? "Думаю…" : partial;
                ChatScroll.ScrollToEnd(); // следим за концом текста, пока он пишется
            });

            if (requestId != _chatRequestId) return;

            // Пустое сообщение = ответ прервали сами (например, нажали «Новый чат»)
            if (ok || reply.Length > 0) ChatAnswer.Text = reply;
            ChatScroll.ScrollToTop(); // готовый ответ читаем с начала
        }
        finally
        {
            if (requestId == _chatRequestId) _chatBusy = false;
        }
    }

    // Новый чат: прерываем ответ (если он пишется) и очищаем историю
    private void StartNewChat()
    {
        _chatRequestId++;
        _chatBusy = false;
        _chat.ResetConversation();
        ChatAnswer.Text = "Спросите что-нибудь…";
        ChatScroll.ScrollToTop();
    }

    private void NewChat_Click(object sender, RoutedEventArgs e) => StartNewChat();

    // ---------- Выбор модели ----------

    // Кнопка: маленький значок модели + название, и шапка активного провайдера
    private void UpdateModelButton()
    {
        var model = ChatService.FindModel(_chat.ModelId);

        bool isAgy = model.Provider == ChatProvider.Antigravity;
        ClaudeLogo.Visibility = isAgy ? Visibility.Collapsed : Visibility.Visible;
        AgyLogo.Visibility = isAgy ? Visibility.Visible : Visibility.Collapsed;
        ChatProviderTitle.Text = isAgy ? "Antigravity" : "Claude";

        var content = new StackPanel { Orientation = Orientation.Horizontal };
        var glyph = ModelIcons.CreateGlyph(model.Id, 11);
        glyph.Margin = new Thickness(0, 0, 5, 0);
        glyph.VerticalAlignment = VerticalAlignment.Center;
        content.Children.Add(glyph);
        content.Children.Add(new TextBlock
        {
            Text = model.Title,
            Foreground = Brushes.White, // иначе цвет наследуется от кнопки (чёрный по умолчанию)
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        });

        ModelButton.Content = content;
    }

    private const double ModelMenuWidth = 240;

    // Тёмное меню со скруглёнными углами: провайдеры, значок, название, подпись, галочка
    private void ModelButton_Click(object sender, RoutedEventArgs e)
    {
        if (_modelMenu?.IsOpen == true)
        {
            _modelMenu.IsOpen = false;
            return;
        }

        // При повторном клике по кнопке StaysOpen=False закрывает Popup на MouseDown: не открываем его снова
        if (Environment.TickCount64 - _modelMenuClosedOnButtonTick < 300)
        {
            _modelMenuClosedOnButtonTick = 0;
            return;
        }

        var list = new StackPanel();
        ChatProvider? lastProvider = null;

        foreach (var model in ChatService.Models)
        {
            if (lastProvider != model.Provider)
            {
                if (lastProvider != null)
                {
                    list.Children.Add(new Border
                    {
                        Height = 1,
                        Background = new SolidColorBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF)),
                        Margin = new Thickness(8, 4, 8, 4)
                    });
                }

                list.Children.Add(new TextBlock
                {
                    Text = model.Provider == ChatProvider.Antigravity
                        ? "Antigravity (локальный agy)"
                        : "Claude (Anthropic API)",
                    Foreground = new SolidColorBrush(Color.FromArgb(0x77, 0xFF, 0xFF, 0xFF)),
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(8, 4, 8, 2)
                });
                lastProvider = model.Provider;
            }

            list.Children.Add(BuildModelMenuItem(model));
        }

        _modelMenu = new Popup
        {
            PlacementTarget = ModelButton,
            Placement = PlacementMode.Bottom,
            // Правый край меню — под правым краем кнопки
            HorizontalOffset = ModelButton.ActualWidth - ModelMenuWidth,
            VerticalOffset = 6,
            AllowsTransparency = true, // иначе углы не будут прозрачными
            StaysOpen = false,         // щелчок мимо меню закрывает его
            PopupAnimation = PopupAnimation.Fade,
            Child = new Border
            {
                Width = ModelMenuWidth,
                Background = new SolidColorBrush(Color.FromRgb(0x1C, 0x1C, 0x1E)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(5),
                Margin = new Thickness(0, 0, 8, 8), // место для тени
                Effect = new System.Windows.Media.Effects.DropShadowEffect
                {
                    BlurRadius = 16, ShadowDepth = 3, Opacity = 0.5, Color = Colors.Black
                },
                Child = list
            }
        };

        // Меню закрылось, а мышь уже не на островке — сворачиваем
        _modelMenu.Closed += (_, _) =>
        {
            if (ModelButton.IsMouseOver)
                _modelMenuClosedOnButtonTick = Environment.TickCount64;
            if (!Island.IsMouseOver && !ChatInput.IsKeyboardFocused) Collapse();
        };

        _modelMenu.IsOpen = true;
    }

    private FrameworkElement BuildModelMenuItem(ChatModel model)
    {
        bool selected = model.Id == _chat.ModelId;
        var hoverBrush = new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));
        var selectedBrush = new SolidColorBrush(Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF));

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        row.Children.Add(ModelIcons.Create(model.Id, 30));

        var texts = new StackPanel { Margin = new Thickness(10, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(new TextBlock
        {
            Text = model.Title, Foreground = Brushes.White, FontSize = 12, FontWeight = FontWeights.SemiBold
        });
        texts.Children.Add(new TextBlock
        {
            Text = model.Hint,
            Foreground = new SolidColorBrush(Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF)),
            FontSize = 10.5
        });
        Grid.SetColumn(texts, 1);
        row.Children.Add(texts);

        if (selected)
        {
            var check = new TextBlock
            {
                Text = "", // галочка
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 12,
                Foreground = Brushes.White,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0)
            };
            Grid.SetColumn(check, 2);
            row.Children.Add(check);
        }

        var item = new Border
        {
            Child = row,
            Padding = new Thickness(7),
            CornerRadius = new CornerRadius(10),
            Background = selected ? selectedBrush : Brushes.Transparent,
            Cursor = Cursors.Hand
        };
        item.MouseEnter += (_, _) => item.Background = hoverBrush;
        item.MouseLeave += (_, _) => item.Background = selected ? selectedBrush : Brushes.Transparent;
        item.MouseLeftButtonUp += (_, _) =>
        {
            SelectModel(model.Id);
            if (_modelMenu != null) _modelMenu.IsOpen = false;
        };

        return item;
    }

    private void SelectModel(string modelId)
    {
        if (modelId == _chat.ModelId) return;

        _chat.ModelId = modelId;
        _settings.ChatModel = modelId;
        SettingsService.Save(_settings);
        UpdateModelButton();
        // История сохраняется: новая модель продолжит тот же диалог
    }

    // ---------- Логотип Claude ----------

    // Оранжевая «звёздочка» из лучей разной длины, как у логотипа Claude
    private void BuildClaudeLogo()
    {
        var brush = new SolidColorBrush(Color.FromRgb(0xD9, 0x77, 0x57));
        brush.Freeze();

        const double center = 9;
        double[] lengths = { 9, 7, 8.5, 6.5, 9, 7.5, 8, 6.5, 9, 7, 8.5, 7.5 }; // «живая» неровность лучей

        for (int i = 0; i < lengths.Length; i++)
        {
            double length = lengths[i];
            var ray = new Rectangle
            {
                Width = 2.2,
                Height = length,
                RadiusX = 1.1,
                RadiusY = 1.1,
                Fill = brush,
                // Луч растёт от центра наружу и поворачивается вокруг центра
                RenderTransformOrigin = new Point(0.5, 1),
                RenderTransform = new RotateTransform(i * 360.0 / lengths.Length)
            };
            Canvas.SetLeft(ray, center - ray.Width / 2);
            Canvas.SetTop(ray, center - length);
            ClaudeLogo.Children.Add(ray);
        }
    }

    // ---------- Вкладка «Управление» ----------

    // full: ещё и яркость с ночным светом (их читать дольше, поэтому выполняем в фоне при открытии вкладки)
    private async Task RefreshControlsAsync(bool full)
    {
        if (_controlsRefreshing)
        {
            if (full) _controlsFullPending = true;
            return;
        }

        _controlsRefreshing = true;
        try
        {
            do
            {
                bool doFull = full || _controlsFullPending;
                _controlsFullPending = false;
                full = false;
                _controlsTick = 0;

                UpdateControlVolume(_audio.GetMasterVolume(), _audio.IsMasterMuted());

                var netTask = Task.Run(WifiService.GetInternetStatus);
                Task<int?>? brightnessTask = doFull ? Task.Run(BrightnessService.GetLevel) : null;
                Task<bool?>? nightLightTask = doFull ? Task.Run(NightLightService.IsEnabled) : null;

                var net = await netTask;
                if (_cleanedUp) return;

                UpdateControlNetTile(net);

                if (doFull)
                {
                    int? brightness = await brightnessTask!;
                    bool? nightLight = await nightLightTask!;
                    if (_cleanedUp) return;

                    // Яркость: на ПК и внешних мониторах Windows её не даёт — показываем блёклый ползунок
                    ControlBrightnessRow.Opacity = brightness == null ? 0.35 : 1;
                    ControlBrightnessHit.IsHitTestVisible = brightness != null;
                    if (!ControlBrightnessHit.IsMouseCaptured)
                    {
                        ControlBrightnessBar.Value = (brightness ?? 0) / 100.0;
                        ControlBrightnessText.Text = brightness?.ToString() ?? "—";
                    }

                    UpdateNightLightTile(nightLight);
                }
            }
            while (_controlsFullPending);
        }
        finally
        {
            _controlsRefreshing = false;
        }
    }

    private void UpdateControlVolume(float volume, bool muted)
    {
        if (ControlVolumeHit.IsMouseCaptured) return; // ползунок сейчас тянут — не мешаем
        ControlVolumeBar.Value = muted ? 0 : volume;
        ControlVolumeText.Text = muted ? "0" : ((int)Math.Round(volume * 100)).ToString();
        ControlMuteButton.Content = GetVolumeIcon(volume, muted);
    }

    private void ControlMute_Click(object sender, RoutedEventArgs e) => _audio.ToggleMasterMute();

    // Общий ползунок: полоса + невидимая зона нажатия; можно щёлкнуть или тянуть
    private static void AttachSlider(Grid hit, ProgressBar bar, Action<double> onChange)
    {
        void Apply(MouseEventArgs e)
        {
            if (hit.ActualWidth <= 0) return;
            double ratio = Math.Clamp(e.GetPosition(hit).X / hit.ActualWidth, 0, 1);
            bar.Value = ratio;
            onChange(ratio);
        }

        hit.MouseLeftButtonDown += (_, e) => { hit.CaptureMouse(); Apply(e); };
        hit.MouseMove += (_, e) => { if (hit.IsMouseCaptured) Apply(e); };
        hit.MouseLeftButtonUp += (_, _) => hit.ReleaseMouseCapture();
    }

    // Плитка интернета: горит синим, когда подключён Wi-Fi
    private void UpdateControlNetTile(InternetStatus net)
    {
        ControlNetIcon.Text = net.Icon;
        ControlNetName.Text = net.Name;
        ControlNetStatus.Text = net.Status;
        ControlNetTile.Background = net.IsWifiConnected
            ? new SolidColorBrush(Color.FromArgb(0xCC, 0x0A, 0x84, 0xFF))
            : new SolidColorBrush(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));
        ControlNetStatus.Foreground = new SolidColorBrush(
            net.IsWifiConnected ? Color.FromArgb(0xDD, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF));
    }

    private const double WifiMenuWidth = 250;

    // Клик по плитке интернета: открываем/закрываем меню сетей Wi-Fi
    private void ControlNetTile_Click(object sender, MouseButtonEventArgs e)
    {
        if (_wifiMenu?.IsOpen == true)
        {
            _wifiMenu.IsOpen = false;
            return;
        }

        if (Environment.TickCount64 - _wifiMenuClosedOnTileTick < 300)
        {
            _wifiMenuClosedOnTileTick = 0;
            return;
        }

        ShowWifiMenu();
    }

    private void ShowWifiMenu()
    {
        var listPanel = new StackPanel();
        var scroll = new ScrollViewer
        {
            MaxHeight = 220,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            Content = listPanel
        };

        var statusText = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)),
            FontSize = 10.5,
            Margin = new Thickness(8, 4, 8, 2),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };

        // Панель ввода пароля для новой защищённой сети
        var passwordTitle = new TextBlock
        {
            Foreground = Brushes.White,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 0, 5)
        };
        var passwordBox = new PasswordBox
        {
            Background = new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)),
            Foreground = Brushes.White,
            CaretBrush = Brushes.White,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(8, 5, 8, 5),
            FontSize = 11.5
        };
        var connectBtn = CreateSmallMenuButton("Подкл.", isPrimary: true);
        var cancelBtn = CreateSmallMenuButton("Отмена", isPrimary: false);
        cancelBtn.Margin = new Thickness(6, 0, 0, 0);

        var passwordActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 6, 0, 0)
        };
        passwordActions.Children.Add(connectBtn);
        passwordActions.Children.Add(cancelBtn);

        var passwordStack = new StackPanel();
        passwordStack.Children.Add(passwordTitle);
        passwordStack.Children.Add(passwordBox);
        passwordStack.Children.Add(passwordActions);

        var passwordPanel = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF)),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8),
            Margin = new Thickness(4, 6, 4, 2),
            Visibility = Visibility.Collapsed,
            Child = passwordStack
        };

        WifiNetworkItem? pendingNetwork = null;

        // Шапка меню: заголовок + «Обновить» + «Список Windows»
        var header = new Grid { Margin = new Thickness(8, 4, 4, 4) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        header.Children.Add(new TextBlock
        {
            Text = "Сети Wi-Fi",
            Foreground = Brushes.White,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });

        var refreshBtn = new Button
        {
            Style = (Style)FindResource("IconButton"),
            Content = "\uE72C",
            FontSize = 11,
            Width = 24,
            Height = 24,
            Margin = new Thickness(0),
            Focusable = false,
            ToolTip = "Обновить список сетей"
        };
        Grid.SetColumn(refreshBtn, 1);
        header.Children.Add(refreshBtn);

        var systemWifiBtn = new Button
        {
            Style = (Style)FindResource("IconButton"),
            Content = "\uE8A7",
            FontSize = 11,
            Width = 24,
            Height = 24,
            Margin = new Thickness(2, 0, 0, 0),
            Focusable = false,
            ToolTip = "Системный список Wi-Fi Windows"
        };
        Grid.SetColumn(systemWifiBtn, 2);
        header.Children.Add(systemWifiBtn);

        var root = new StackPanel();
        root.Children.Add(header);
        root.Children.Add(scroll);
        root.Children.Add(passwordPanel);
        root.Children.Add(statusText);

        var popup = new Popup
        {
            PlacementTarget = ControlNetTile,
            Placement = PlacementMode.Bottom,
            HorizontalOffset = ControlNetTile.ActualWidth - WifiMenuWidth,
            VerticalOffset = 6,
            AllowsTransparency = true,
            StaysOpen = false,
            PopupAnimation = PopupAnimation.Fade,
            Child = new Border
            {
                Width = WifiMenuWidth,
                Background = new SolidColorBrush(Color.FromRgb(0x1C, 0x1C, 0x1E)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(5),
                Margin = new Thickness(0, 0, 8, 8),
                Effect = new System.Windows.Media.Effects.DropShadowEffect
                {
                    BlurRadius = 16, ShadowDepth = 3, Opacity = 0.5, Color = Colors.Black
                },
                Child = root
            }
        };

        void SetStatus(string? msg)
        {
            statusText.Text = msg ?? "";
            statusText.Visibility = string.IsNullOrWhiteSpace(msg) ? Visibility.Collapsed : Visibility.Visible;
        }

        async Task LoadNetworksAsync(bool triggerScan)
        {
            if (_cleanedUp || _wifiMenu != popup) return;

            if (listPanel.Children.Count == 0)
            {
                listPanel.Children.Add(new TextBlock
                {
                    Text = "Поиск сетей…",
                    Foreground = new SolidColorBrush(Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF)),
                    FontSize = 11.5,
                    Margin = new Thickness(8, 6, 8, 6)
                });
            }

            var (hasAdapter, networks) = await WlanService.GetNetworksAsync(triggerScan);
            if (_cleanedUp || _wifiMenu != popup || !popup.IsOpen) return;

            listPanel.Children.Clear();
            if (!hasAdapter)
            {
                listPanel.Children.Add(new TextBlock
                {
                    Text = "Wi-Fi адаптер не найден",
                    Foreground = new SolidColorBrush(Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF)),
                    FontSize = 11.5,
                    Margin = new Thickness(8, 6, 8, 6)
                });
                return;
            }

            if (networks.Count == 0)
            {
                listPanel.Children.Add(new TextBlock
                {
                    Text = "Сети не найдены",
                    Foreground = new SolidColorBrush(Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF)),
                    FontSize = 11.5,
                    Margin = new Thickness(8, 6, 8, 6)
                });
                return;
            }

            foreach (var net in networks)
                listPanel.Children.Add(BuildWifiMenuItem(net, () => _ = HandleNetworkClickAsync(net)));
        }

        async Task ConnectAndRefreshAsync(WifiNetworkItem net, string? password)
        {
            if (_wifiBusy) return;
            _wifiBusy = true;
            passwordPanel.Visibility = Visibility.Collapsed;
            pendingNetwork = null;
            SetStatus($"Подключение к {net.Ssid}…");

            try
            {
                var (ok, error) = await WlanService.ConnectAsync(net, password);
                if (_cleanedUp || _wifiMenu != popup) return;

                if (!ok)
                {
                    SetStatus(error ?? "Не удалось подключиться.");
                    return;
                }

                await Task.Delay(1200);
                if (_cleanedUp || _wifiMenu != popup) return;

                SetStatus(null);
                await LoadNetworksAsync(triggerScan: false);
                _ = RefreshControlsAsync(full: false);
            }
            finally
            {
                _wifiBusy = false;
            }
        }

        async Task HandleNetworkClickAsync(WifiNetworkItem net)
        {
            if (_wifiBusy) return;

            if (net.IsConnected)
            {
                _wifiBusy = true;
                SetStatus($"Отключение от {net.Ssid}…");
                try
                {
                    bool ok = await WlanService.DisconnectAsync();
                    await Task.Delay(500);
                    if (_cleanedUp || _wifiMenu != popup) return;

                    SetStatus(ok ? null : "Не удалось отключиться.");
                    await LoadNetworksAsync(triggerScan: false);
                    _ = RefreshControlsAsync(full: false);
                }
                finally
                {
                    _wifiBusy = false;
                }
                return;
            }

            if (!net.IsSaved && net.IsSecured)
            {
                pendingNetwork = net;
                passwordTitle.Text = $"Пароль для «{net.Ssid}»";
                passwordBox.Clear();
                passwordPanel.Visibility = Visibility.Visible;
                SetStatus(null);
                passwordBox.Focus();
                return;
            }

            await ConnectAndRefreshAsync(net, null);
        }

        connectBtn.Click += (_, _) =>
        {
            if (pendingNetwork != null)
                _ = ConnectAndRefreshAsync(pendingNetwork, passwordBox.Password);
        };
        cancelBtn.Click += (_, _) =>
        {
            pendingNetwork = null;
            passwordPanel.Visibility = Visibility.Collapsed;
        };
        passwordBox.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Enter && pendingNetwork != null)
            {
                args.Handled = true;
                _ = ConnectAndRefreshAsync(pendingNetwork, passwordBox.Password);
            }
            else if (args.Key == Key.Escape)
            {
                args.Handled = true;
                pendingNetwork = null;
                passwordPanel.Visibility = Visibility.Collapsed;
            }
        };

        refreshBtn.Click += (_, _) => _ = LoadNetworksAsync(triggerScan: true);
        systemWifiBtn.Click += (_, _) =>
        {
            popup.IsOpen = false;
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-availablenetworks:")
                {
                    UseShellExecute = true
                });
            }
            catch { }
        };

        popup.Closed += (_, _) =>
        {
            if (ControlNetTile.IsMouseOver)
                _wifiMenuClosedOnTileTick = Environment.TickCount64;
            if (!Island.IsMouseOver && !ChatInput.IsKeyboardFocused) Collapse();
        };

        _wifiMenu = popup;
        popup.IsOpen = true;
        _ = LoadNetworksAsync(triggerScan: true);

        // Через пару секунд после запуска скана подтягиваем найденные рядом сети
        _ = Task.Run(async () =>
        {
            await Task.Delay(1800);
            if (_cleanedUp) return;
            await Dispatcher.InvokeAsync(() =>
            {
                if (!_cleanedUp && _wifiMenu == popup && popup.IsOpen && !_wifiBusy)
                    _ = LoadNetworksAsync(triggerScan: false);
            });
        });
    }

    private FrameworkElement BuildWifiMenuItem(WifiNetworkItem net, Action onClick)
    {
        var hoverBrush = new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));
        var connectedBrush = new SolidColorBrush(Color.FromArgb(0x33, 0x0A, 0x84, 0xFF));

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new TextBlock
        {
            Text = GetWifiSignalGlyph(net.SignalQuality),
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 14,
            Foreground = net.IsConnected
                ? new SolidColorBrush(Color.FromRgb(0x64, 0xD2, 0xFF))
                : net.SignalQuality.HasValue
                    ? Brushes.White
                    : new SolidColorBrush(Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF)),
            Width = 18,
            VerticalAlignment = VerticalAlignment.Center
        };
        row.Children.Add(icon);

        string subtitle = net.IsConnected
            ? (net.SignalQuality is int cs ? $"Подключено · {cs}%" : "Подключено")
            : net.SignalQuality is int s
                ? (net.IsSaved ? $"Сохранённая · {s}%" : $"{s}% · {(net.IsSecured ? "Защищена" : "Открытая")}")
                : "Сохранённая сеть";

        var texts = new StackPanel { Margin = new Thickness(8, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(new TextBlock
        {
            Text = net.Ssid,
            Foreground = Brushes.White,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        texts.Children.Add(new TextBlock
        {
            Text = subtitle,
            Foreground = net.IsConnected
                ? new SolidColorBrush(Color.FromRgb(0x64, 0xD2, 0xFF))
                : new SolidColorBrush(Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF)),
            FontSize = 10,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        Grid.SetColumn(texts, 1);
        row.Children.Add(texts);

        if (net.IsConnected || (net.IsSecured && !net.IsSaved))
        {
            var badge = new TextBlock
            {
                Text = net.IsConnected ? "\uE73E" : "\uE72E",
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 11,
                Foreground = net.IsConnected
                    ? new SolidColorBrush(Color.FromRgb(0x64, 0xD2, 0xFF))
                    : new SolidColorBrush(Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF)),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 2, 0)
            };
            Grid.SetColumn(badge, 2);
            row.Children.Add(badge);
        }

        var item = new Border
        {
            Child = row,
            Padding = new Thickness(8, 6, 8, 6),
            CornerRadius = new CornerRadius(10),
            Background = net.IsConnected ? connectedBrush : Brushes.Transparent,
            Cursor = Cursors.Hand
        };
        item.MouseEnter += (_, _) => item.Background = hoverBrush;
        item.MouseLeave += (_, _) => item.Background = net.IsConnected ? connectedBrush : Brushes.Transparent;
        item.MouseLeftButtonUp += (_, _) => onClick();
        return item;
    }

    private static string GetWifiSignalGlyph(int? quality) => quality switch
    {
        null => "\uE701",
        >= 75 => "\uE701",
        >= 50 => "\uE874",
        >= 25 => "\uE873",
        _ => "\uE872"
    };

    private static Button CreateSmallMenuButton(string text, bool isPrimary)
    {
        var btn = new Button
        {
            Content = text,
            Foreground = Brushes.White,
            FontSize = 11,
            Cursor = Cursors.Hand,
            Focusable = false
        };
        var normalBg = isPrimary
            ? new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF))
            : new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));

        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, normalBg);
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        border.SetValue(Border.PaddingProperty, new Thickness(10, 4, 10, 4));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);

        btn.Template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        return btn;
    }

    // Плитка ночного света: тёплый оранжевый фон, когда включён
    private void UpdateNightLightTile(bool? enabled)
    {
        NightLightTile.Background = enabled == true
            ? new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0x9F, 0x0A))
            : new SolidColorBrush(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));
        NightLightStatus.Text = enabled switch
        {
            true => "Вкл.",
            false => "Выкл.",
            null => "Открыть настройки"
        };
    }

    private async void NightLight_Click(object sender, MouseButtonEventArgs e)
    {
        bool? before = NightLightService.IsEnabled();
        byte[]? original = before == null ? null : NightLightService.TryToggle();

        if (original != null)
        {
            UpdateNightLightTile(!before); // сразу показываем новое состояние

            // Проверяем, что Windows приняла изменение; иначе откатываем и открываем настройки
            await Task.Delay(1500);
            if (NightLightService.IsEnabled() == !before) return;
            NightLightService.Write(original);
        }

        UpdateNightLightTile(NightLightService.IsEnabled());
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:nightlight")
            {
                UseShellExecute = true
            });
        }
        catch { }
    }

    // ---------- Батарея ----------

    // «20 мин», «2 ч», «2 ч 15 мин» — без лишних нулей
    private static string FormatRemaining(TimeSpan left)
    {
        int hours = (int)left.TotalHours;
        int minutes = left.Minutes;

        if (hours == 0) return $"{minutes} мин";
        if (minutes == 0) return $"{hours} ч";
        return $"{hours} ч {minutes} мин";
    }

    // ---------- Bluetooth-устройства ----------

    private const int MaxDeviceRows = 3; // больше в 120 пикселей не помещается

    private async Task RefreshDevicesAsync()
    {
        if (_devicesRefreshing) return;
        _devicesRefreshing = true;
        _devicesTick = 0;

        try
        {
            var devices = await _devices.GetConnectedAsync();

            DevicesList.Children.Clear();
            DevicesPlaceholder.Visibility = devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            DevicesPlaceholder.Text = "Нет подключённых";

            int shown = devices.Count > MaxDeviceRows ? MaxDeviceRows - 1 : devices.Count;
            for (int i = 0; i < shown; i++)
                DevicesList.Children.Add(BuildDeviceRow(devices[i]));

            // Не влезли все — последней строкой пишем, сколько ещё
            if (devices.Count > shown)
            {
                DevicesList.Children.Add(new TextBlock
                {
                    Text = $"и ещё {devices.Count - shown}",
                    Foreground = new SolidColorBrush(Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF)),
                    FontSize = 11,
                    Margin = new Thickness(22, 2, 0, 0)
                });
            }
        }
        catch
        {
            DevicesPlaceholder.Text = "Нет данных";
            DevicesPlaceholder.Visibility = Visibility.Visible;
        }
        finally
        {
            _devicesRefreshing = false;
        }
    }

    // Строка: значок | имя | процент и мини-батарея
    private static FrameworkElement BuildDeviceRow(BtDevice device)
    {
        var row = new Grid { Height = 22 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new TextBlock
        {
            Text = device.Icon,
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 13,
            Foreground = Brushes.White,
            Width = 16,
            VerticalAlignment = VerticalAlignment.Center
        };

        var name = new TextBlock
        {
            Text = device.Name,
            FontSize = 12,
            Foreground = Brushes.White,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(6, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(name, 1);

        var battery = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(battery, 2);

        if (device.Battery is int percent)
        {
            bool low = percent <= 15;

            battery.Children.Add(new TextBlock
            {
                Text = $"{percent}%",
                FontSize = 11,
                Foreground = low ? LowBrush : new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 5, 0)
            });

            // Мини-батарея как в свёрнутом виде: внутренняя ширина 13 пикселей
            battery.Children.Add(new Border
            {
                Width = 18,
                Height = 9,
                CornerRadius = new CornerRadius(3),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0xBB, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(1.5),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new Border
                {
                    Width = Math.Max(1.5, 13 * percent / 100.0),
                    CornerRadius = new CornerRadius(1),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Background = low ? LowBrush : Brushes.White
                }
            });
        }
        else
        {
            // Устройство не сообщает заряд (так бывает у некоторых мышей и колонок)
            battery.Children.Add(new TextBlock
            {
                Text = "—",
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF)),
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        row.Children.Add(icon);
        row.Children.Add(name);
        row.Children.Add(battery);
        return row;
    }

    private void RefreshBattery()
    {
        var info = BatteryService.Read();

        BatteryPercentText.Text = info.HasBattery ? $"{info.Percent}%" : "—";

        string status;
        if (!info.HasBattery)
            status = "Батареи нет";
        else if (info.IsCharging)
            status = "Заряжается";
        else if (info.IsPluggedIn)
            status = "Подключено к сети";
        else if (info.Remaining is TimeSpan left)
            status = "Осталось " + FormatRemaining(left);
        else
            status = "Работает от батареи";
        BatteryStatusText.Text = status;

        // Внутренняя ширина рисунка батареи = 44 пикселя (52 минус рамка и отступы)
        double fillWidth = info.HasBattery ? 44 * info.Percent / 100.0 : 44;
        BatteryFill.BeginAnimation(WidthProperty,
            new DoubleAnimation(fillWidth, TimeSpan.FromMilliseconds(300)));

        BatteryFill.Background = GetBatteryBrush(info);
        BatteryBolt.Visibility = info.IsCharging ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------- Всплывашки (громкость, яркость, Wi-Fi) ----------

    private void ShowVolumeToast(float volume, bool muted)
    {
        double shown = muted ? 0 : volume;
        string icon = GetVolumeIcon(volume, muted);

        CompactVolumeIcon.Text = icon; // значок в спокойном виде тоже обновляем
        UpdateControlVolume(volume, muted);
        ShowToast(icon, shown, (int)Math.Round(shown * 100));
    }

    // Значок зависит от уровня громкости: перечёркнутый, без волн, 1, 2 или 3 волны
    private static string GetVolumeIcon(float volume, bool muted) => muted ? "\uE74F" : volume switch
    {
        <= 0f => "\uE992",
        < 0.34f => "\uE993",
        < 0.67f => "\uE994",
        _ => "\uE995"
    };

    private void ShowBrightnessToast(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        ShowToast("\uE706", percent / 100.0, percent); // E706 = значок солнца
    }

    // Общая всплывашка со значком, полосой и числом (громкость и яркость)
    // У панели остались имена VolumePanel / MasterBar, хотя она показывает и яркость
    private void ShowToast(string icon, double value, int percent)
    {
        if (_isHovered) return; // раскрытый островок не перебиваем

        VolumeIcon.Text = icon;
        VolumePercent.Text = percent.ToString();

        // Полоса плавно «доезжает» до нового значения
        MasterBar.BeginAnimation(RangeBase.ValueProperty,
            new DoubleAnimation(value, TimeSpan.FromMilliseconds(150)));

        ShowToastPanel(VolumePanel, 220);
    }

    // Всплывашка Wi-Fi: name = название сети, null = Wi-Fi отключён
    // Всплывашка зарядки: подключили — «Заряжается» (зелёная), отключили — «От батареи»
    private void ShowChargingToast(BatteryInfo info)
    {
        if (_isHovered) return;

        if (info.IsPluggedIn)
        {
            ChargingIcon.Text = ""; // молния
            ChargingIcon.Foreground = ChargingBrush;
            ChargingTitle.Text = info.Percent >= 100 && !info.IsCharging ? "Подключено к сети" : "Заряжается";
            ChargingPercent.Foreground = ChargingBrush;
        }
        else
        {
            // Значок батареи с уровнем заряда: E850 (пустая) … E859, E83F (полная)
            ChargingIcon.Text = info.Percent >= 100
                ? ""
                : ((char)(0xE850 + Math.Clamp(info.Percent / 10, 0, 9))).ToString();
            ChargingIcon.Foreground = Brushes.White;
            ChargingTitle.Text = "От батареи";
            ChargingPercent.Foreground = info.Percent <= 15 ? LowBrush : Brushes.White;
        }

        ChargingPercent.Text = $"{info.Percent}%";
        ShowToastPanel(ChargingPanel, 260);
    }

    private void ShowWifiToast(string? name)
    {
        if (_isHovered) return;
        if (_fullscreen) return; // смена сети не повод отвлекать от фильма или игры

        if (name != null)
        {
            WifiIcon.Opacity = 1;
            WifiTitle.Text = "Подключено к Wi-Fi";
            WifiName.Text = name;
        }
        else
        {
            WifiIcon.Opacity = 0.4;
            WifiTitle.Text = "Wi-Fi";
            WifiName.Text = "Нет подключения";
        }

        ShowToastPanel(WifiPanel, 300);
    }

    // Показать нужную панель-всплывашку и подогнать размер островка под неё
    private void ShowToastPanel(FrameworkElement panel, double width)
    {
        // Другая всплывашка уже на экране? Плавно подменяем одну на другую
        if (_activeToast != panel)
        {
            if (_activeToast != null) FadeTo(_activeToast, 0);
            _activeToast = panel;
            FadeTo(panel, 1);
        }

        if (!_toastVisible)
        {
            _toastVisible = true;
            HideCompact();
        }

        ApplyIslandVisibility(); // в полноэкранном режиме островок появляется только ради всплывашки
        AnimateSize(width, 44);

        // Каждое новое событие заново запускает отсчёт перед сворачиванием
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void HideToast()
    {
        if (!_toastVisible) return;
        _toastVisible = false;

        if (_isHovered) return; // если островок раскрыт, им управляет наведение

        if (_activeToast != null) FadeTo(_activeToast, 0);
        _activeToast = null;

        ShowCompact();
        ApplyIslandVisibility(); // в полноэкранном режиме снова прячемся
    }

    // ---------- Полноэкранный режим ----------

    // Вызывается раз в секунду: проверяем, не открыто ли что-то на весь экран
    private void UpdateFullscreen()
    {
        bool fullscreen = _settings.HideInFullscreen && Visibility == Visibility.Visible &&
                          FullscreenDetector.IsForegroundFullscreen(new WindowInteropHelper(this).Handle);
        if (fullscreen == _fullscreen) return;

        _fullscreen = fullscreen;
        ApplyIslandVisibility();
        UpdateEqualizer();
    }

    // Островок виден, если нет полноэкранного окна, или сейчас показывается всплывашка,
    // или он раскрыт (например, идёт ввод в чате)
    private void ApplyIslandVisibility()
    {
        bool visible = !_fullscreen || _toastVisible || _isHovered;

        Island.IsHitTestVisible = visible; // невидимый островок не должен раскрываться от мыши
        Island.BeginAnimation(OpacityProperty,
            new DoubleAnimation(visible ? 1 : 0, TimeSpan.FromMilliseconds(visible ? 150 : 300)));
    }

    // ---------- Перехват клавиш громкости ----------

    // Решает, нужно ли сейчас прятать системный индикатор:
    // да, если флажок в трее включён И островок виден
    private void UpdateVolumeKeys()
    {
        bool wanted = (_osdMenuItem?.Checked ?? true) && Visibility == Visibility.Visible;

        if (!wanted)
        {
            _keys.Disable(); // системный индикатор возвращается
            return;
        }

        if (!_keys.Enable() && _osdMenuItem != null)
        {
            // Клавиши заняла другая программа: снимаем флажок, чтобы он не врал.
            // В настройки это не записываем: в следующий раз клавиши могут оказаться свободны
            _osdMenuItem.CheckedChanged -= OsdMenuItem_CheckedChanged;
            _osdMenuItem.Checked = false;
            _osdMenuItem.CheckedChanged += OsdMenuItem_CheckedChanged;
        }
    }

    // ---------- Spotify ----------

    private async Task RefreshMediaAsync()
    {
        if (!_mediaReady) return;

        // Уже обновляемся? Просто отмечаем, что после этого нужно обновиться ещё раз
        if (_mediaRefreshing)
        {
            _mediaRefreshPending = true;
            return;
        }

        _mediaRefreshing = true;
        try
        {
            do
            {
                _mediaRefreshPending = false;
                await RefreshMediaOnceAsync();
            }
            while (_mediaRefreshPending);
        }
        finally
        {
            _mediaRefreshing = false;
        }
    }

    private async Task RefreshMediaOnceAsync()
    {
        try
        {
            var info = await _media.GetInfoAsync();

            if (info == null)
            {
                TitleText.Text = "Ничего не играет";
                ArtistText.Text = "";
                PositionText.Text = "0:00";
                DurationText.Text = "0:00";
                TimeBar.Value = 0;
                PlayPauseButton.Content = "\uE102";
                _lastTrackKey = "";
                SetCover(null);
                UpdateMusicLive(null);
                return;
            }

            TitleText.Text = string.IsNullOrWhiteSpace(info.Title) ? "Без названия" : info.Title;
            ArtistText.Text = info.Artist;
            PositionText.Text = FormatTime(info.Position);
            DurationText.Text = FormatTime(info.Duration);
            TimeBar.Value = info.Duration.TotalSeconds > 0
                ? info.Position.TotalSeconds / info.Duration.TotalSeconds
                : 0;
            PlayPauseButton.Content = info.IsPlaying ? "\uE103" : "\uE102";

            UpdateMusicLive(info);

            // Песня сменилась? Тогда начинаем загрузку обложки заново
            string key = info.Title + "|" + info.Artist;
            if (key != _lastTrackKey)
            {
                _lastTrackKey = key;
                _coverTries = 0;
                _coverLoaded = false;
            }

            // Плееры часто отдают обложку с опозданием, поэтому пробуем до 3 раз
            if (!_coverLoaded && _coverTries < 3)
            {
                _coverTries++;
                var cover = await _media.GetCoverAsync(info.Title, info.Artist);

                if (key == _lastTrackKey) // пока грузили, песня могла снова смениться
                {
                    SetCover(cover);
                    _coverLoaded = cover != null;

                    // Не вышло — пробуем ещё раз чуть позже (даже если островок свёрнут и таймер стоит)
                    if (!_coverLoaded && _coverTries < 3) _ = RetryCoverLaterAsync();
                }
            }
        }
        catch
        {
            // Одна неудачная попытка обновления не должна ронять программу
        }
    }

    private async Task RetryCoverLaterAsync()
    {
        await Task.Delay(1000);
        await RefreshMediaAsync();
    }

    private static string FormatTime(TimeSpan t) => $"{(int)t.TotalMinutes}:{t.Seconds:00}";

    private async void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        await _media.PlayPauseAsync();
        await Task.Delay(200);
        await RefreshMediaAsync();
    }

    private async void Next_Click(object sender, RoutedEventArgs e)
    {
        await _media.NextAsync();
        await Task.Delay(300);
        await RefreshMediaAsync();
    }

    private async void Prev_Click(object sender, RoutedEventArgs e)
    {
        await _media.PreviousAsync();
        await Task.Delay(300);
        await RefreshMediaAsync();
    }

    // Показать обложку (или заглушку, если cover == null)
    private void SetCover(BitmapImage? cover)
    {
        if (cover == null)
        {
            CoverBorder.Background = _emptyCoverBrush;
            CoverPlaceholder.Visibility = Visibility.Visible;
            CompactCover.Background = _emptyCompactCoverBrush;
            CompactCoverPlaceholder.Visibility = Visibility.Visible;
        }
        else
        {
            // Одну и ту же кисть можно использовать в двух местах
            var brush = new ImageBrush(cover) { Stretch = Stretch.UniformToFill };
            brush.Freeze();

            CoverBorder.Background = brush;
            CoverPlaceholder.Visibility = Visibility.Collapsed;
            CompactCover.Background = brush;
            CompactCoverPlaceholder.Visibility = Visibility.Collapsed;
        }

        // Полоски эквалайзера плавно перекрашиваются в цвет обложки
        var accent = cover != null ? GetAccentColor(cover) : Colors.White;
        _eqBrush.BeginAnimation(SolidColorBrush.ColorProperty,
            new ColorAnimation(accent, TimeSpan.FromMilliseconds(400)));
    }

    // ---------- Громкость Spotify (ползунок) ----------

    // Подключён Spotify API — меняем громкость внутри Spotify, иначе (или при ошибке) — в микшере Windows
    private async Task SetSpotifyVolumeAsync(float volume)
    {
        if (_spotifyApi.IsConnected && await _spotifyApi.SetVolumeAsync(volume)) return;
        _audio.SetSpotifyVolume(volume);
    }

    private async Task RefreshSpotifyVolumeAsync()
    {
        if (_spotifyVolumeRefreshing) return;
        _spotifyVolumeRefreshing = true;

        try
        {
            var (found, volume) = await Task.Run(() =>
            {
                bool ok = _audio.Refresh();
                return (ok, _audio.GetSpotifyVolume());
            });
            if (_cleanedUp) return;

            if (_spotifyApi.IsConnected)
            {
                float? apiVolume = await _spotifyApi.GetVolumeAsync();
                if (_cleanedUp) return;
                if (apiVolume != null) { volume = apiVolume; found = true; }
            }

            if (!VolumeHit.IsMouseCaptured)
                VolumeBar.Value = volume ?? 0;
            VolumeHit.Opacity = found ? 1 : 0.4; // блеклый, если Spotify пока не найден
        }
        finally
        {
            _spotifyVolumeRefreshing = false;
        }
    }

    // ---------- Трей и выход ----------

    private void CreateTrayIcon()
    {
        _osdMenuItem = new Forms.ToolStripMenuItem("Скрывать системный индикатор громкости")
        {
            Checked = _settings.HideSystemVolumeOsd,
            CheckOnClick = true
        };
        _osdMenuItem.CheckedChanged += OsdMenuItem_CheckedChanged;

        // Автозапуск: состояние берём из реестра, а не из settings.json,
        // чтобы галочка была верной и после изменений в Диспетчере задач
        var autoStartItem = new Forms.ToolStripMenuItem("Запускать вместе с Windows");
        autoStartItem.Click += (_, _) =>
        {
            AutoStartService.SetEnabled(!autoStartItem.Checked);
            autoStartItem.Checked = AutoStartService.IsEnabled; // показываем, что получилось на самом деле
        };

        var fullscreenItem = new Forms.ToolStripMenuItem("Скрывать в полноэкранном режиме")
        {
            Checked = _settings.HideInFullscreen,
            CheckOnClick = true
        };
        fullscreenItem.CheckedChanged += (_, _) =>
        {
            _settings.HideInFullscreen = fullscreenItem.Checked;
            SettingsService.Save(_settings);
            UpdateFullscreen();
        };

        var spotifyItem = new Forms.ToolStripMenuItem();
        spotifyItem.Click += async (_, _) => await ToggleSpotifyConnectionAsync();

        var menu = new Forms.ContextMenuStrip();
        menu.Opening += (_, _) =>
        {
            autoStartItem.Checked = AutoStartService.IsEnabled;
            spotifyItem.Text = _spotifyApi.IsConnected
                ? "Spotify: отключить громкость внутри Spotify"
                : "Spotify: подключить громкость внутри Spotify…";
        };
        menu.Items.Add("Показать / скрыть", null, (_, _) => ToggleVisible());
        menu.Items.Add("Новый диалог в чате", null, (_, _) => StartNewChat());
        menu.Items.Add(_osdMenuItem);
        menu.Items.Add(autoStartItem);
        menu.Items.Add(fullscreenItem);
        menu.Items.Add(spotifyItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => ExitApp());

        _tray = new Forms.NotifyIcon
        {
            Icon = LoadTrayIcon(),
            Text = "Dynamic Island",
            ContextMenuStrip = menu,
            Visible = true
        };
    }

    // Подключение / отключение Spotify Web API (громкость внутри самого Spotify)
    private async Task ToggleSpotifyConnectionAsync()
    {
        if (_spotifyApi.IsConnected)
        {
            _spotifyApi.Disconnect();
            return;
        }

        string? clientId = AskSpotifyClientId(_settings.SpotifyClientId);
        if (string.IsNullOrWhiteSpace(clientId)) return;
        _settings.SpotifyClientId = clientId.Trim();
        SettingsService.Save(_settings);

        string? error = await _spotifyApi.ConnectAsync();
        if (_cleanedUp) return;
        if (error != null)
        {
            Forms.MessageBox.Show("Не удалось подключить Spotify: " + error, "Dynamic Island");
            return;
        }

        Forms.MessageBox.Show("Spotify подключён. Теперь ползунок громкости меняет звук внутри Spotify.",
            "Dynamic Island");
        _ = RefreshSpotifyVolumeAsync();
    }

    private static string? AskSpotifyClientId(string current)
    {
        using var form = new Forms.Form
        {
            Text = "Подключение Spotify",
            StartPosition = Forms.FormStartPosition.CenterScreen,
            FormBorderStyle = Forms.FormBorderStyle.FixedDialog,
            MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = true, TopMost = true,
            ClientSize = new System.Drawing.Size(460, 250)
        };
        var info = new Forms.Label
        {
            Left = 12, Top = 10, Width = 436, Height = 150,
            Text = string.Join(Environment.NewLine,
                "1. Откройте developer.spotify.com/dashboard и нажмите Create app.",
                "2. В Redirect URIs добавьте точно такой адрес:",
                "    " + SpotifyApiService.RedirectUri,
                "3. Отметьте Web API и сохраните приложение.",
                "4. В Settings приложения скопируйте Client ID и вставьте ниже.",
                "5. Нажмите «Войти»: откроется браузер для разрешения доступа.")
        };
        var box = new Forms.TextBox { Left = 12, Top = 170, Width = 436, Text = current };
        var ok = new Forms.Button { Text = "Войти", Left = 262, Top = 205, Width = 90, DialogResult = Forms.DialogResult.OK };
        var cancel = new Forms.Button { Text = "Отмена", Left = 358, Top = 205, Width = 90, DialogResult = Forms.DialogResult.Cancel };
        form.Controls.AddRange(new Forms.Control[] { info, box, ok, cancel });
        form.AcceptButton = ok;
        form.CancelButton = cancel;
        return form.ShowDialog() == Forms.DialogResult.OK ? box.Text : null;
    }

    // Пользователь щёлкнул флажок в трее: запоминаем выбор и применяем
    private void OsdMenuItem_CheckedChanged(object? sender, EventArgs e)
    {
        _settings.HideSystemVolumeOsd = _osdMenuItem!.Checked;
        SettingsService.Save(_settings);
        UpdateVolumeKeys();
    }

    // Значок приложения нужного для трея размера (16 px при 100%, 20 при 125% и т. д.)
    private static System.Drawing.Icon LoadTrayIcon()
    {
        try
        {
            var info = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
            using var stream = info.Stream;
            return new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
        }
        catch
        {
            return System.Drawing.SystemIcons.Application;
        }
    }

    private void ToggleVisible()
    {
        Visibility = Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;

        // Островок скрыт: возвращаем системный индикатор, иначе громкость будет без обратной связи
        UpdateVolumeKeys();
        UpdateEqualizer(); // скрытому островку анимация не нужна
    }

    // «Выход» в трее просто закрывает окно, а уборка происходит в OnClosed —
    // так она сработает при любом способе закрытия (включая Alt+F4)
    private void ExitApp() => Close();

    protected override void OnClosed(EventArgs e)
    {
        CleanUp();
        base.OnClosed(e);
    }

    private void CleanUp()
    {
        if (_cleanedUp) return;
        _cleanedUp = true;

        _timer.Stop();
        _toastTimer.Stop();
        _pauseTimer.Stop();
        _clockTimer.Stop();
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        _keys.Dispose(); // первым делом возвращаем системный индикатор

        if (_tray != null)
        {
            _tray.Visible = false;
            _tray.Dispose();
        }

        _chat.Dispose();
        _wifi.Dispose();
        _devices.Dispose();
        _brightness.Dispose();
        _audio.Dispose();
        // Приложение завершится само: окно было последним
    }
}