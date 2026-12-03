using System.Threading;
using System.Windows;

namespace DynamicIsland;

public partial class App : Application
{
    // Именованный мьютекс виден всем процессам пользователя:
    // если он уже занят, значит островок уже запущен
    private const string MutexName = @"Local\DynamicIsland.SingleInstance";
    private Mutex? _mutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        _mutex = new Mutex(true, MutexName, out bool isFirst);

        if (!isFirst)
        {
            // Вторая копия: тихо выходим, иначе копии начнут спорить за клавиши громкости
            _mutex.Dispose();
            _mutex = null;
            Shutdown();
            return;
        }

        base.OnStartup(e);

        MainWindow = new MainWindow();
        MainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_mutex != null)
        {
            _mutex.ReleaseMutex();
            _mutex.Dispose();
        }

        base.OnExit(e);
    }
}
