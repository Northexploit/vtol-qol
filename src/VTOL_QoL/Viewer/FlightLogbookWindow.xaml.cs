using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;

namespace VtolQol.Ui
{
    // Строка журнала. Свойства — обычные публичные поля-свойства: их читает
    // привязка колонок таблицы (GridViewColumn.DisplayMemberBinding).
    public class LogRow
    {
        public string Time { get; set; }
        public string Event { get; set; }
        public string Plane { get; set; }
        public string Callsign { get; set; }
        public string Duration { get; set; }
        public string Kills { get; set; }
        public string Note { get; set; }

        // Цвет строки по смыслу события — как раньше (item.ForeColor).
        public Brush ForeColor { get; set; }
    }

    // =====================================================================
    // === ОКНО «ЖУРНАЛ ВЫЛЕТОВ» (порт FlightLogbookForm) ==================
    // =====================================================================
    // Логика 1:1: журнал читается из flight_logbook.txt (строки «поле|поле…»,
    // перечисляются С КОНЦА, новые сверху), сводка считает вылеты/сбития/потери
    // и любимый борт, вторая строка — статистика оружия из weapon_stats.ini.
    // Очистка удаляет и журнал, и статистику оружия; экспорт копирует файл.
    public partial class FlightLogbookWindow : ChromeWindow
    {
        public FlightLogbookWindow()
        {
            InitializeComponent();

            btnRefresh.AccentColor = UiTheme.Cyan;
            btnExport.AccentColor = UiTheme.Warn;
            btnClear.AccentColor = UiTheme.Danger;
            btnClose.AccentColor = UiTheme.TextDim;

            btnRefresh.Click += delegate { LoadLog(); };
            btnExport.Click += delegate { ExportReport(); };
            btnClear.Click += delegate { ClearLog(); };
            btnClose.Click += delegate { Close(); };

            // Колонки — те же, что в WinForms-версии, с теми же ширинами;
            // последняя тянется по ширине окна (там был fitLastColumn).
            lvLog.AddTextColumn("Дата и время", "Time", 145);
            lvLog.AddTextColumn("Статус", "Event", 72);
            lvLog.AddTextColumn("Борт", "Plane", 195);
            // «Позывной» — не всегда позывной: в одиночной игре трекер пишет в это
            // поле «Одиночный вылет» / «В ангаре / Меню», а в мультиплеере — позывной
            // слота. Заголовок назван честно, фильтровать по нему всё равно нечего.
            lvLog.AddTextColumn("Сессия / Позывной", "Callsign", 145);
            lvLog.AddTextColumn("Налет", "Duration", 58);
            lvLog.AddTextColumn("Сбито", "Kills", 55);
            lvLog.AddFillerColumn("Детали события (цель, противник, оружие)", "Note", 220);

            LoadLog();
        }

        private static string GetLogFilePath()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VTOL_QoL", "flight_logbook.txt");
        }

        private static string GetWeaponStatsPath()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VTOL_QoL", "weapon_stats.ini");
        }

        private void LoadLog()
        {
            // Вызывать ResetTable() здесь нельзя: он гасит и строки, И КОЛОНКИ, а колонки
            // добавляются один раз в конструкторе. В итоге таблица оставалась без единого
            // столбца — пользователь видел пустой список вместо журнала.
            lvLog.Items.Clear();

            string path = GetLogFilePath();
            int totalKills = 0, totalSorties = 0, totalLosses = 0;
            // Налёт: строка SORTIE всегда пишется с «00:00» (трекер ставит её на старте
            // вылета), реальная длительность есть только в завершающих событиях —
            // LANDED, KIA, EJECT. Поэтому сумму набираем по ним, а не по «Налет» всех строк.
            int totalSeconds = 0;
            Dictionary<string, int> planeUsage = new Dictionary<string, int>();

            if (File.Exists(path))
            {
                string[] lines = null;
                try { lines = File.ReadAllLines(path, Encoding.UTF8); }
                catch { lines = null; }

                if (lines == null)
                {
                    lblSummary.Text = "Не удалось прочитать журнал (файл занят или недоступен).";
                    lblSubStats.Text = "";
                    UpdateActionState();
                    return;
                }

                // Новые записи сверху: файл дописывается в конец, поэтому читаем
                // его с конца (так же, как это делала WinForms-версия).
                for (int i = lines.Length - 1; i >= 0; i--)
                {
                    string line = lines[i];
                    if (string.IsNullOrEmpty(line.Trim())) continue;
                    string[] p = line.Split('|');

                    LogRow row = new LogRow();
                    row.Time = p.Length > 0 ? p[0] : "";
                    row.Event = p.Length > 1 ? p[1] : "";
                    row.Plane = p.Length > 2 ? p[2] : "";
                    row.Callsign = p.Length > 3 ? p[3] : "";
                    row.Duration = p.Length > 4 ? p[4] : "—";
                    row.Kills = p.Length > 5 ? p[5] : "0";
                    // Поле «заметка» само содержит разделитель «  |  Оружие: …», поэтому
                    // брать только p[6] нельзя: оружие терялось. Склеиваем остаток.
                    row.Note = p.Length > 6 ? string.Join(" | ", p, 6, p.Length - 6).Trim() : "";

                    if (row.Event == "KILL") { row.ForeColor = UiTheme.CyanBrush; totalKills++; }
                    else if (row.Event == "EJECT" || row.Event == "KIA") { row.ForeColor = UiTheme.DangerBrush; totalLosses++; }
                    else if (row.Event == "SORTIE")
                    {
                        row.ForeColor = UiTheme.AccentBrush;
                        totalSorties++;
                        if (!string.IsNullOrEmpty(row.Plane) &&
                            row.Plane.IndexOf("ангар", StringComparison.OrdinalIgnoreCase) < 0)
                        {
                            if (!planeUsage.ContainsKey(row.Plane)) planeUsage[row.Plane] = 0;
                            planeUsage[row.Plane]++;
                        }
                    }
                    else row.ForeColor = UiTheme.TextDimBrush;

                    // Длительность вылета есть только в завершающем событии; KILL в том
                    // же вылете пишет нарастающую длительность, поэтому его не суммируем.
                    if (row.Event == "LANDED" || row.Event == "KIA" || row.Event == "EJECT")
                        totalSeconds += ParseDurationSeconds(row.Duration);

                    lvLog.Items.Add(row);
                }
            }

            string favPlane = "Нет данных";
            int maxCount = 0;
            foreach (KeyValuePair<string, int> kv in planeUsage)
                if (kv.Value > maxCount) { maxCount = kv.Value; favPlane = kv.Key; }

            // K/D при нулевых потерях не число сбитий: это бесконечность (или «—», если
            // сбитий тоже нет). Раньше подставлялся счётчик сбитий, и «K/D: 7»
            // читалось как боевой рейтинг.
            string kd = totalLosses > 0
                ? Math.Round((double)totalKills / totalLosses, 2).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)
                : (totalKills > 0 ? "∞" : "—");
            // Ник пилота трекер в журнал не пишет (в поле «позывной» лежит тип сессии),
            // поэтому берём его из settings.ini и честно называем «последний».
            string pilot = SettingsManager.Get("LastPilotNick", "");
            if (string.IsNullOrEmpty(pilot)) pilot = "—";

            lblSummary.Text = string.Format("ВЫЛЕТОВ: {0}  |  СБИТО: {1}  |  ПОТЕРЬ: {2}  |  K/D: {3}  |  НАЛЁТ: {4}  |  ПИЛОТ (последний): {5}",
                totalSorties, totalKills, totalLosses, kd, FormatFlightTime(totalSeconds), pilot);
            lblSubStats.Text = string.Format("Борт: {0} ({1})  |  {2}", favPlane, maxCount, LoadWeaponStatsSummary());

            UpdateActionState();
        }

        // Состояние кнопок и подсказка пустого журнала. Раньше «Экспорт отчета» и
        // «Очистить журнал» были активны всегда: экспортировать было нечего, а очистка
        // спрашивала подтверждение и молча ничего не удаляла.
        private void UpdateActionState()
        {
            int rows = lvLog.Items.Count;
            btnExport.IsEnabled = rows > 0;
            btnClear.IsEnabled = File.Exists(GetLogFilePath());
            lblEmpty.Visibility = rows > 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        // Длительность трекер пишет как «{минуты}:{секунды}» строкой GetDurStr
        // (минуты могут перейти за 59). Битые значения не должны ломать сводку.
        private static int ParseDurationSeconds(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            string[] p = text.Split(':');
            int min, sec;
            if (p.Length == 2 && int.TryParse(p[0], out min) && int.TryParse(p[1], out sec))
                return (min * 60) + sec;
            int h;
            if (p.Length == 3 && int.TryParse(p[0], out h) && int.TryParse(p[1], out min) && int.TryParse(p[2], out sec))
                return (h * 3600) + (min * 60) + sec;
            return 0;
        }

        private static string FormatFlightTime(int totalSeconds)
        {
            if (totalSeconds <= 0) return "—";
            int hours = totalSeconds / 3600;
            int minutes = (totalSeconds % 3600) / 60;
            return hours > 0 ? string.Format("{0}ч {1}м", hours, minutes) : string.Format("{0}м", minutes);
        }

        private static string LoadWeaponStatsSummary()
        {
            try
            {
                string path = GetWeaponStatsPath();
                if (!File.Exists(path)) return "Статистика оружия: ожидание пусков";

                List<string> parts = new List<string>();
                foreach (string line in File.ReadAllLines(path, Encoding.UTF8))
                {
                    string[] p = line.Split('|');
                    if (p.Length < 3) continue;

                    int fired, hits;
                    int.TryParse(p[1], out fired);
                    int.TryParse(p[2], out hits);
                    if (fired > 0)
                    {
                        int acc = Math.Min(100, (int)Math.Round((hits * 100.0) / fired));
                        parts.Add(string.Format("{0}: {1}/{2} ({3}%)", p[0], hits, fired, acc));
                    }
                    else if (hits > 0)
                    {
                        parts.Add(string.Format("{0}: {1} сбито", p[0], hits));
                    }
                }
                return parts.Count > 0 ? ("Оружие: " + string.Join(" | ", parts.ToArray())) : "Статистика оружия: пусто";
            }
            catch (Exception ex)
            {
                // Раньше здесь стояло «catch { return ""; }»: при битом weapon_stats.ini
                // вторая строка сводки просто исчезала, без объяснения причины.
                AppLogger.Error("LOGBOOK", "статистика оружия", ex);
                return "Статистика оружия: файл повреждён (" + ex.Message + ")";
            }
        }

        private void ClearLog()
        {
            if (!UiMessageBox.Ask("Очистить историю вылетов и статистику оружия?", "Подтверждение")) return;
            try
            {
                string path = GetLogFilePath();
                if (File.Exists(path)) File.Delete(path);

                string weapPath = GetWeaponStatsPath();
                if (File.Exists(weapPath)) File.Delete(weapPath);

                LoadLog();
            }
            catch (Exception ex)
            {
                UiMessageBox.Show(this, "Ошибка: " + ex.Message, "Ошибка", false);
            }
        }

        private void ExportReport()
        {
            Microsoft.Win32.SaveFileDialog sfd = new Microsoft.Win32.SaveFileDialog();
            sfd.Filter = "Текстовый отчет (*.txt)|*.txt";
            sfd.FileName = "VTOL_Flight_Report.txt";
            if (sfd.ShowDialog(this) != true) return;

            try
            {
                string path = GetLogFilePath();
                // Раньше окно рапортовало «Отчет сохранен», даже когда журнала нет и
                // копировать было нечего: пользователь получал подтверждение и ноль байт.
                if (!File.Exists(path))
                {
                    UiMessageBox.Show(this, "Журнал вылетов пуст — сохранять нечего.", "Экспорт", false);
                    return;
                }
                File.Copy(path, sfd.FileName, true);
                UiMessageBox.Show(this, "Отчет сохранен: " + sfd.FileName, "Экспорт завершен", true);
            }
            catch (Exception ex)
            {
                UiMessageBox.Show(this, "Ошибка: " + ex.Message, "Ошибка", false);
            }
        }
    }
}