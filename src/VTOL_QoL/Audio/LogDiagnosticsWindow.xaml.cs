using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Input;

namespace VtolQol.Ui
{
    // =====================================================================
    // === ОКНО «ДИАГНОСТИКА PLAYER.LOG» (порт LogDiagnosticsForm) ==========
    // =====================================================================
    // Логика та же: показать log_diagnostics.txt, дать открыть
    // log_patterns.ini в блокноте, очистить файл и сохранить флаг включения
    // диагностики в settings.ini. Текст пишет сам трекер, окно только читает.
    public partial class LogDiagnosticsWindow : ChromeWindow
    {
        // Сколько хвоста лога показывать: хватает, чтобы увидеть последние полёты,
        // и достаточно мало, чтобы окно открывалось мгновенно при любом размере файла.
        private const int TailBytes = 256 * 1024;

        // Номер последнего запуска чтения: «Обновить» можно нажать несколько раз,
        // и устаревший результат не должен затирать свежий текст в поле.
        private int loadSeq;

        public LogDiagnosticsWindow()
        {
            InitializeComponent();

            btnRefresh.AccentColor = UiTheme.Cyan;
            btnOpenPatterns.AccentColor = UiTheme.TextDim;
            btnClear.AccentColor = UiTheme.Danger;
            btnSave.AccentColor = UiTheme.Accent;

            btnRefresh.Click += delegate { LoadDiag(); };
            btnOpenPatterns.Click += delegate { OpenPatterns(); };
            btnClear.Click += delegate { ClearLog(); };
            btnSave.Click += delegate { SaveFlag(); };

            // Esc закрывает окно: раньше окно можно было закрыть только крестиком.
            PreviewKeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Escape) { e.Handled = true; Close(); }
            };

            chkEnabled.IsChecked = SettingsManager.GetBool("DiagnosticsEnabled", false);

            LoadDiag();
        }

        private static string GetDiagPath()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VTOL_QoL", "log_diagnostics.txt");
        }

        // Чтение — в фоне: окно открывается на каждый клик диагностики, а лог
        // дописывается трекером и не ротируется. Пока чтение шло в UI-потоке,
        // окно замирало и на работе с файлом, и на переразметке текста.
        private void LoadDiag()
        {
            string path = GetDiagPath();
            // Номер запуска: повторные клики «Обновить» дают несколько чтений, и
            // применяется только последнее — устаревший текст не затрёт свежий.
            int seq = ++loadSeq;
            ShowStatus("Чтение лога…");
            ThreadPool.QueueUserWorkItem(delegate { LoadDiagWorker(path, seq); });
        }

        // Фоновый шаг: с файлом работает пул потоков, UI-поток только присваивает
        // готовую строку — так окно не замирает на мегабайтном логе.
        private void LoadDiagWorker(string path, int seq)
        {
            string text;
            string status;
            try
            {
                if (!File.Exists(path))
                {
                    text = "(пусто — включите диагностику и полетайте)";
                    status = "Файла лога ещё нет.";
                }
                else
                {
                    // Лог растёт на мегабайты: читаем только хвост и честно пишем
                    // об этом в первой строке.
                    bool cut;
                    string tail = ReadTail(path, out cut);
                    text = cut
                        ? "(показаны последние " + (TailBytes / 1024) + " КБ лога — файл больше; «Обновить» перечитает хвост)" + Environment.NewLine + tail
                        : tail;
                    status = cut ? "Показан хвост лога: последние " + (TailBytes / 1024) + " КБ." : "Лог прочитан.";
                }
            }
            catch (Exception ex)
            {
                // Раньше здесь стоял пустой catch: нечитаемый/занятый файл выглядел
                // как «лог пустой», и понять причину было нельзя.
                AppLogger.Error("LOGDIAG", "LoadDiag (" + path + ")", ex);
                text = "Не удалось прочитать лог:" + Environment.NewLine + ex.Message + Environment.NewLine + path;
                status = "Ошибка чтения лога.";
            }

            try
            {
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, (Action)delegate
                {
                    // Более свежий запуск уже отправил свой текст — этот устарел.
                    if (seq != loadSeq) return;
                    try
                    {
                        txtLog.Text = text;
                        ShowStatus(status);
                    }
                    catch { return; }

                    // ScrollToEnd до прохода раскладки ничего не делает (экстент ещё
                    // ноль), поэтому авто-прокрутку откладываем ещё на один шаг.
                    Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, (Action)delegate
                    {
                        try { txtLog.ScrollToEnd(); } catch { }
                    });
                });
            }
            catch { }
        }

        // Чтение хвоста файла. Раньше поток открывался и читался с нулевой позиции,
        // хотя подпись обещала «последние N КБ»: в поле попадало НАЧАЛО лога.
        // Теперь смещаемся к хвосту явно.
        // FileShare.ReadWrite|Delete — трекер пишет этот файл одновременно с нами.
        private static string ReadTail(string path, out bool cut)
        {
            string tail;
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                long len = fs.Length;
                cut = len > TailBytes;
                long from = cut ? len - TailBytes : 0;
                if (from > 0) fs.Seek(from, SeekOrigin.Begin);
                byte[] buf = new byte[(int)(len - from)];
                int read = 0;
                while (read < buf.Length)
                {
                    int n = fs.Read(buf, read, buf.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
                tail = Encoding.UTF8.GetString(buf, 0, read);
            }
            if (cut)
            {
                // Сдвигаемся к началу строки: иначе первая строка — обрывок,
                // да ещё и с разрезанным многобайтным символом UTF-8.
                int nl = tail.IndexOf('\n');
                tail = (nl >= 0 && nl + 1 < tail.Length) ? tail.Substring(nl + 1) : tail;
            }
            return tail;
        }

        private void OpenPatterns()
        {
            try
            {
                string path = LogPatterns.GetPath();
                // Файл шаблонов создаёт трекер при старте. Если игра ещё ни разу не
                // запускалась, блокнот открывал несуществующий путь и показывал
                // «не удаётся найти файл» — кнопка выглядела сломанной.
                if (!File.Exists(path)) new LogPatterns().LoadOrCreateDefault();
                // Путь содержит пробелы/кириллицу — без кавычек блокнот его не откроет.
                Process.Start("notepad.exe", "\"" + path + "\"");
            }
            catch (Exception ex)
            {
                AppLogger.Error("LOGDIAG", "OpenPatterns", ex);
                UiMessageBox.Show(this, "Не удалось открыть log_patterns.ini: " + ex.Message, "Ошибка", false);
            }
        }

        private void ClearLog()
        {
            string path = GetDiagPath();
            if (!File.Exists(path))
            {
                txtLog.Text = "(лог пуст — чистить нечего)";
                ShowStatus("Чистить нечего: файла лога ещё нет.");
                return;
            }
            // Кнопка «Очистить» красная и удаляет собранную диагностику безвозвратно —
            // спрашиваем подтверждение (раньше удалялось сразу, по одному клику).
            if (!UiMessageBox.Ask("Удалить файл диагностики?" + Environment.NewLine + path, "Очистка лога"))
                return;

            // Удаление — файловая операция, а трекер в этот момент может дописывать
            // файл: работаем в пуле потоков, чтобы окно не подвисало на попытке,
            // и результат показываем уже в UI-потоке.
            int seq = ++loadSeq;   // уже запущенные чтения устарели: файла не будет
            ShowStatus("Удаление лога…");
            ThreadPool.QueueUserWorkItem(delegate
            {
                string error = null;
                try { File.Delete(path); }
                catch (Exception ex)
                {
                    // Трекер дописывает этот файл, поэтому удаление может быть занято.
                    // Раньше ошибка глушилась пустым catch и кнопка «молчала».
                    AppLogger.Error("LOGDIAG", "Clear (" + path + ")", ex);
                    error = ex.Message;
                }

                try
                {
                    Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, (Action)delegate
                    {
                        if (seq != loadSeq) return;
                        if (error == null)
                        {
                            // Файла больше нет — перечитывать нечего, итог известен.
                            txtLog.Text = "(пусто — включите диагностику и полетайте)";
                            ShowStatus("Лог очищен.");
                        }
                        else
                        {
                            ShowStatus("Не удалось удалить лог: " + error);
                            UiMessageBox.Show(this, "Не удалось очистить лог:" + Environment.NewLine + error, "Ошибка", false);
                        }
                    });
                }
                catch { }
            });
        }

        // Короткий статус в панели кнопок: раньше ни «Сохранить», ни «Очистить»
        // никак не подтверждали, что действие вообще произошло.
        private void ShowStatus(string text)
        {
            try { lblStatus.Text = text; } catch { }
        }

        private void SaveFlag()
        {
            bool on = chkEnabled.IsChecked == true;
            SettingsManager.SetBool("DiagnosticsEnabled", on);
            SettingsManager.Save();
            // Трекер перечитывает флаг из settings.ini сразу, поэтому подсказка
            // говорит «сейчас же», а не «после перезапуска».
            ShowStatus(on ? "Сохранено: запись диагностики включена." : "Сохранено: запись диагностики выключена.");
        }
    }
}