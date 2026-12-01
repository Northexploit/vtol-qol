using System;
using System.IO;
using System.Windows;
using System.Windows.Threading;

// =========================================================================
// === WPF-ПРИЛОЖЕНИЕ (точка сборки и общая обработка сбоев) ===============
// =========================================================================
// Main генерируется компилятором XAML из App.xaml — поэтому атрибут
// [STAThread] и создание Application здесь писать не нужно.
//
// Вся прикладная логика запуска (аргументы, CLI, одиночный экземпляр) осталась
// в AppBootstrap.Run: она не зависит от того, на чём нарисован интерфейс, и
// поэтому переживёт окончание миграции на WPF.
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Ошибки UI-потока: пишем в crash_last.log рядом с exe, как это делал
        // WinForms-обработчик Application.ThreadException. Файл — тот же, чтобы
        // привычный порядок поиска (§7 AGENTS.md) не менялся.
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        bool finished = AppBootstrap.Run(e.Args);
        if (finished)
        {
            // CLI-режимы и второй экземпляр: код возврата уже выставлен в
            // Environment.ExitCode (0 / 2 / 3 / 4), окна не создавали.
            Shutdown(Environment.ExitCode);
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try { File.WriteAllText("crash_last.log", e.Exception.ToString()); } catch { }
        // Как и раньше в WinForms, одно исключение в обработчике не убивает
        // приложение: обработчик залогировал сбой и работа продолжается.
        e.Handled = true;
    }
}