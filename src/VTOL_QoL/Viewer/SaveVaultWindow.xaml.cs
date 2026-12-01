using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows;

namespace VtolQol.Ui
{
    // Строка списка архивов. Раньше в список клали только имя папки, а вес снимка —
    // первое, на что смотрит человек, выбирая, что удалять, — не показывался вовсе.
    // Свой тип нужен и потому, что SelectedItem больше нельзя приводить к string.
    public class BackupRow : System.ComponentModel.INotifyPropertyChanged
    {
        public string Name { get; set; }
        public string FullPath { get; set; }

        private string display;

        // Размер досчитывается в фоне уже после показа списка — строка обновляется
        // через привязку, поэтому изменение обязано поднимать событие.
        public string Display
        {
            get { return display; }
            set
            {
                if (display == value) return;
                display = value;
                System.ComponentModel.PropertyChangedEventHandler h = PropertyChanged;
                if (h != null) h(this, new System.ComponentModel.PropertyChangedEventArgs("Display"));
            }
        }

        public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;
    }

    // =====================================================================
    // === ОКНО «РЕЗЕРВНЫЕ КОПИИ СОХРАНЕНИЙ» (порт SaveVaultForm) ===========
    // =====================================================================
    // Логика перенесена без изменений: архив — каталог Backups_* в
    // %LOCALAPPDATA%\VTOL_QoL\SaveBackups, снапшот копирует папку SaveData
    // игры целиком, восстановление перезаписывает прогресс (с подтверждением),
    // удаление сносит выбранный архив.
    public partial class SaveVaultWindow : ChromeWindow
    {
        // Идёт долгая операция (копирование/удаление): кнопки на это время гаснут,
        // иначе второе нажатие запускало параллельную копию поверх первой.
        private bool busy;

        // Номер текущего прохода досчёта размеров: результат устаревшего прохода не
        // должен перебивать данные свежего (список после «Обновить» не мигает старым).
        private int sizeToken;

        public SaveVaultWindow()
        {
            InitializeComponent();

            btnCreate.AccentColor = UiTheme.Accent;
            btnRestore.AccentColor = UiTheme.Warn;
            btnDelete.AccentColor = UiTheme.Danger;
            btnOpenDir.AccentColor = UiTheme.TextDim;
            btnClose.AccentColor = UiTheme.TextDim;

            btnCreate.Click += delegate { CreateSnapshot(); };
            btnRestore.Click += delegate { RestoreBackup(); };
            btnDelete.Click += delegate { DeleteBackup(); };
            btnOpenDir.Click += delegate { OpenBackupsDir(); };
            btnClose.Click += delegate { Close(); };

            // «Удалить архив» включается только вместе с выбором строки: раньше кнопка
            // была активна всегда и без выбора молча ничего не делала.
            lstBackups.SelectionChanged += delegate { UpdateButtons(); };

            RefreshBackups();
        }

        private static string GetSaveDataDir()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Boundless Dynamics, LLC", "VTOLVR", "SaveData");
        }

        private static string GetBackupsDir()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VTOL_QoL", "SaveBackups");
        }

        private void RefreshBackups()
        {
            string sDir = GetSaveDataDir();
            lblSaveStatus.Text = Directory.Exists(sDir)
                ? "Папка сохранений: " + sDir
                : "Папка сохранений игры пока не создана.";

            // Имена — сразу (это дешёвый перечень каталогов), вес снимка — в фоне:
            // подсчёт обходит все файлы, а на большой истории это сотни мегабайт и
            // замороженное окно (AGENTS.md §9: долгие операции не в UI-потоке).
            lstBackups.Items.Clear();
            List<BackupRow> added = new List<BackupRow>();
            string bDir = GetBackupsDir();
            if (Directory.Exists(bDir))
            {
                try
                {
                    string[] dirs = Directory.GetDirectories(bDir);
                    Array.Sort(dirs);
                    Array.Reverse(dirs);
                    foreach (string d in dirs)
                    {
                        string name = Path.GetFileName(d);
                        // Недокопированный снимок лежит под именем «*.partial» и
                        // полноценным бэкапом не считается.
                        if (name.EndsWith(".partial", StringComparison.OrdinalIgnoreCase)) continue;

                        BackupRow row = new BackupRow();
                        row.Name = name;
                        row.FullPath = d;
                        row.Display = name;
                        lstBackups.Items.Add(row);
                        added.Add(row);
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Error("VAULT", "чтение списка бэкапов", ex);
                }
            }
            UpdateButtons();

            if (added.Count == 0) return;
            int token = ++sizeToken;
            ThreadPool.QueueUserWorkItem(delegate
            {
                foreach (BackupRow row in added)
                {
                    string text = DescribeBackup(row.FullPath);
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        if (token != sizeToken) return;
                        row.Display = text;
                    }));
                }
            });
        }

        // «Backup_2026-11-23_14-36-12 — 2,9 МБ, файлов: 24». Дата уже есть в имени,
        // а размер по нему не понять, хотя именно его сравнивают перед удалением.
        private static string DescribeBackup(string dir)
        {
            long bytes = 0;
            int files = 0;
            try
            {
                foreach (string f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                {
                    files++;
                    try { bytes += new FileInfo(f).Length; }
                    catch { }
                }
            }
            catch { }

            return Path.GetFileName(dir) + "  —  " + FormatSize(bytes) + ", файлов: " + files.ToString();
        }

        private static string FormatSize(long bytes)
        {
            if (bytes >= 1024L * 1024L * 1024L)
                return (bytes / (1024.0 * 1024.0 * 1024.0)).ToString("0.0", CultureInfo.CurrentCulture) + " ГБ";
            if (bytes >= 1024L * 1024L)
                return (bytes / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.CurrentCulture) + " МБ";
            if (bytes >= 1024L)
                return (bytes / 1024.0).ToString("0", CultureInfo.CurrentCulture) + " КБ";
            return bytes.ToString(CultureInfo.CurrentCulture) + " Б";
        }

        // Состояние кнопок: без выбранного снимка восстанавливать и удалять нечего.
        private void UpdateButtons()
        {
            bool has = lstBackups.Items.Count > 0;
            bool selected = lstBackups.SelectedItem is BackupRow;
            btnCreate.IsEnabled = !busy;
            btnOpenDir.IsEnabled = !busy;
            btnRestore.IsEnabled = has && !busy;
            btnDelete.IsEnabled = has && selected && !busy;
        }

        private void SetBusy(bool value)
        {
            busy = value;
            UpdateButtons();
        }

        private string SelectedBackup()
        {
            BackupRow sel = lstBackups.SelectedItem as BackupRow;
            return sel == null ? null : sel.FullPath;
        }

        private void CreateSnapshot()
        {
            if (busy) return;

            string sDir = GetSaveDataDir();
            if (!Directory.Exists(sDir))
            {
                UiMessageBox.Show(this, "Папка сохранений не найдена:\n" + sDir, "Ошибка", false);
                return;
            }

            // Копия идёт в «*.partial» и получает настоящее имя только после того, как
            // все файлы скопированы. Раньше папка создавалась сразу финальным именем,
            // и обрубок при ошибке выглядел в списке как полноценный бэкап.
            string stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
            string finalDir = Path.Combine(GetBackupsDir(), "Backup_" + stamp);
            // Два снимка в одну секунду: добавляем номер, но чужой уже существующий
            // бэкап НЕ удаляем (раньше на этом месте можно было потерять архив).
            int suffix = 2;
            while (Directory.Exists(finalDir) || File.Exists(finalDir))
            {
                finalDir = Path.Combine(GetBackupsDir(), "Backup_" + stamp + "_" + suffix.ToString());
                suffix++;
            }
            string partialDir = finalDir + ".partial";

            SetBusy(true);
            ThreadPool.QueueUserWorkItem(delegate
            {
                string error = null;
                try
                {
                    if (Directory.Exists(partialDir)) Directory.Delete(partialDir, true);
                    CopyTree(sDir, partialDir);
                    Directory.Move(partialDir, finalDir);
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    try { if (Directory.Exists(partialDir)) Directory.Delete(partialDir, true); } catch { }
                }

                Dispatcher.BeginInvoke(new Action(delegate
                {
                    // Окно могли закрыть, пока шла копия: показывать сообщение с
                    // закрытым владельцем нельзя, а обновлять список уже некому.
                    if (!IsLoaded) return;
                    SetBusy(false);
                    RefreshBackups();
                    if (error == null)
                        UiMessageBox.Show(this, "Бэкап создан: " + Path.GetFileName(finalDir), "Успех", true);
                    else
                        UiMessageBox.Show(this, "Ошибка: " + error, "Ошибка", false);
                }));
            });
        }

        // Копирование дерева каталогов: и при создании снимка, и при восстановлении.
        // Относительный путь сохраняет раскладку SaveData в подпапках.
        private static void CopyTree(string srcDir, string dstDir)
        {
            Directory.CreateDirectory(dstDir);
            foreach (string f in Directory.GetFiles(srcDir, "*.*", SearchOption.AllDirectories))
            {
                string rel = f.Substring(srcDir.Length).TrimStart('\\', '/');
                string dst = Path.Combine(dstDir, rel);
                string parent = Path.GetDirectoryName(dst);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                File.Copy(f, dst, true);
            }
        }

        private void RestoreBackup()
        {
            if (busy) return;

            string source = SelectedBackup();
            if (source == null)
            {
                UiMessageBox.Show(this, "Выберите бэкап.", "Внимание", false);
                return;
            }

            string sDir = GetSaveDataDir();
            // Одно подтверждение вместо двух подряд: в тексте сразу и то, что будет
            // сделано, и то, что НЕ удаляется (файлы, которых в снимке нет).
            if (!UiMessageBox.Ask("Восстановить сохранения из «" + Path.GetFileName(source) + "»?\n\n"
                + "Сначала будет создан страховочный снимок текущего состояния, затем файлы снимка перезапишут прогресс.\n"
                + "Файлы, которых в снимке нет, останутся на месте.", "Восстановление"))
                return;

            SetBusy(true);
            ThreadPool.QueueUserWorkItem(delegate
            {
                string safety = null;
                bool safetyOk = false;
                string error = null;
                bool restored = false;

                // Страховка обязательна: без неё ошибочное восстановление нечем отменить
                // (AGENTS.md §8 «опасные места»). Не удалось снять копию — не начинаем.
                try
                {
                    if (Directory.Exists(sDir))
                    {
                        safety = Path.Combine(GetBackupsDir(), "Backup_before_restore_" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss"));
                        CopyTree(sDir, safety);
                        safetyOk = true;
                    }
                }
                catch (Exception exSafe)
                {
                    error = "Не удалось сохранить текущее состояние: " + exSafe.Message;
                    // Обрубок страховки удаляем: откатываться из него нельзя, и в списке
                    // он выглядел бы как настоящий бэкап.
                    try { if (!string.IsNullOrEmpty(safety) && Directory.Exists(safety)) Directory.Delete(safety, true); } catch { }
                    safety = null;
                }

                if (error == null)
                {
                    try
                    {
                        Directory.CreateDirectory(sDir);
                        CopyTree(source, sDir);
                        restored = true;
                    }
                    catch (Exception ex)
                    {
                        error = ex.Message;
                    }
                }

                Dispatcher.BeginInvoke(new Action(delegate
                {
                    // Окно могли закрыть во время восстановления — см. CreateSnapshot().
                    if (!IsLoaded) return;
                    SetBusy(false);
                    RefreshBackups();

                    if (restored)
                    {
                        UiMessageBox.Show(this, "Сохранения восстановлены!"
                            + (safetyOk ? ("\n\nПрежнее состояние сохранено в: " + Path.GetFileName(safety)) : ""),
                            "Готово", true);
                    }
                    else
                    {
                        // Ошибку не выдаём за успех: сообщаем, что не так, и из какого
                        // снимка можно вернуть прогресс.
                        UiMessageBox.Show(this, "Ошибка восстановления: " + error
                            + (safetyOk ? ("\n\nПрежнее состояние сохранено в: " + Path.GetFileName(safety) + " — из него можно откатиться.") : ""),
                            "Ошибка", false);
                    }
                }));
            });
        }

        private void DeleteBackup()
        {
            if (busy) return;

            string target = SelectedBackup();
            if (target == null)
            {
                // Раньше кнопка молча ничего не делала: непонятно, сломалось или нужен выбор.
                UiMessageBox.Show(this, "Выберите бэкап в списке.", "Внимание", false);
                return;
            }
            // Имя в подтверждении обязательно: при двух снимках иначе легко удалить не тот.
            if (!UiMessageBox.Ask("Удалить бэкап «" + Path.GetFileName(target) + "»? Отменить это будет нельзя.", "Подтверждение"))
                return;

            SetBusy(true);
            ThreadPool.QueueUserWorkItem(delegate
            {
                string error = null;
                try
                {
                    if (Directory.Exists(target)) Directory.Delete(target, true);
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }

                Dispatcher.BeginInvoke(new Action(delegate
                {
                    // Окно могли закрыть во время удаления — см. CreateSnapshot().
                    if (!IsLoaded) return;
                    SetBusy(false);
                    RefreshBackups();
                    if (error != null) UiMessageBox.Show(this, "Ошибка: " + error, "Ошибка", false);
                }));
            });
        }

        private void OpenBackupsDir()
        {
            string dir = GetBackupsDir();
            try
            {
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                Process.Start("explorer.exe", dir);
            }
            catch (Exception ex)
            {
                // Раньше здесь стоял пустой catch: если explorer не запускался, пользователь
                // ничего не узнавал и повторял нажатие.
                UiMessageBox.Show(this, "Не удалось открыть папку бэкапов: " + ex.Message, "Ошибка", false);
            }
        }
    }
}