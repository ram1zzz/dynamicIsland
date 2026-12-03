using System;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace DynamicIsland;

// Перехватывает клавиши громкости, чтобы Windows не показывала свой индикатор
public class VolumeKeyInterceptor : IDisposable
{
    private const int WM_HOTKEY = 0x0312;      // сообщение «нажата горячая клавиша»
    private const uint VK_VOLUME_MUTE = 0xAD;
    private const uint VK_VOLUME_DOWN = 0xAE;
    private const uint VK_VOLUME_UP = 0xAF;

    private const int IdMute = 9001;
    private const int IdDown = 9002;
    private const int IdUp = 9003;

    // Вызов функций Windows напрямую (P/Invoke)
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private IntPtr _hwnd = IntPtr.Zero;
    private HwndSource? _source;

    public bool IsActive { get; private set; }

    public event Action<int>? VolumeStep;  // +1 (громче) или -1 (тише)
    public event Action? MuteToggle;

    // Подключаемся к окну: нужен его «адрес» (handle), чтобы получать сообщения
    public void Attach(IntPtr hwnd)
    {
        _hwnd = hwnd;
        _source = HwndSource.FromHwnd(hwnd);
        _source?.AddHook(WndProc);
    }

    // Включить перехват. Возвращает false, если клавиши заняла другая программа
    public bool Enable()
    {
        if (IsActive) return true;
        if (_hwnd == IntPtr.Zero) return false;

        bool mute = RegisterHotKey(_hwnd, IdMute, 0, VK_VOLUME_MUTE);
        bool down = RegisterHotKey(_hwnd, IdDown, 0, VK_VOLUME_DOWN);
        bool up = RegisterHotKey(_hwnd, IdUp, 0, VK_VOLUME_UP);

        if (mute && down && up)
        {
            IsActive = true;
            return true;
        }

        // Не всё получилось: откатываем то, что успели занять
        UnregisterAll();
        return false;
    }

    // Выключить перехват: системный индикатор возвращается
    public void Disable()
    {
        UnregisterAll();
        IsActive = false;
    }

    private void UnregisterAll()
    {
        if (_hwnd == IntPtr.Zero) return;
        UnregisterHotKey(_hwnd, IdMute);
        UnregisterHotKey(_hwnd, IdDown);
        UnregisterHotKey(_hwnd, IdUp);
    }

    // Сюда приходят сообщения окна; нас интересуют только горячие клавиши
    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY)
        {
            switch (wParam.ToInt32())
            {
                case IdUp:
                    VolumeStep?.Invoke(+1);
                    handled = true;
                    break;
                case IdDown:
                    VolumeStep?.Invoke(-1);
                    handled = true;
                    break;
                case IdMute:
                    MuteToggle?.Invoke();
                    handled = true;
                    break;
            }
        }

        return IntPtr.Zero;
    }

    public void Dispose()
    {
        Disable();
        _source?.RemoveHook(WndProc);
    }
}