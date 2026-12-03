using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows.Media;

namespace VtolQol.Ui
{
    // Строка таблицы статистики: набор ячеек по порядку колонок. Привязка
    // колонки — «Cells[0]», «Cells[1]»… поэтому вид таблицы можно менять на лету
    // (борт / оружие / карты / тренды / рекорды / история).
    public class StatsTableRow
    {
        public string[] Cells { get; set; }
        public Brush ForeColor { get; set; }
    }

    // =====================================================================
    // === ОКНО «ЦЕНТР СТАТИСТИКИ» (порт StatsCenterForm) ===================
    // =====================================================================
    // Пересчёт идёт в фоновом потоке (как и раньше), результат приходит в UI
    // через Dispatcher. Шесть видов таблицы и диаграмма — по прежней логике.
    public partial class StatsCenterWindow : ChromeWindow
    {
        private StatsResult result = new StatsResult();
        private bool recalcQueued = false;

        public StatsCenterWindow()
        {
            InitializeComponent();

            btnRecalc.AccentColor = UiTheme.Accent;
            btnCopy.AccentColor = UiTheme.Cyan;
            chkNative.IsChecked = true;
            // Раньше чекбокс «нативные .vtr» не был подписан на переключение:
            // галочка менялась, но статистика пересчитывалась только по кнопке
            // «Пересчитать». Теперь смена галочки сразу запускает пересчёт.
            chkNative.Checked += delegate { StartRecalc(); };
            chkNative.Unchecked += delegate { StartRecalc(); };

            List<string> views = new List<string>();
            views.Add("ПО БОРТУ");
            views.Add("ПО ОРУЖИЮ");
            views.Add("ПО КАРТАМ");
            views.Add("ТРЕНДЫ");
            views.Add("РЕКОРДЫ");
            views.Add("ИСТОРИЯ ВЫЛЕТОВ");
            cmbView.SetItems(views, 0);

            btnRecalc.Click += delegate { StartRecalc(); };
            cmbView.SelectionChanged += delegate { PopulateView(); };
            btnCopy.Click += delegate { CopyToClipboard(); };
            btnCsv.Click += delegate { ExportCsv(); };
            btnHtml.Click += delegate { ExportHtml(); };

            _ = Dispatcher.BeginInvoke(new Action(delegate { StartRecalc(); }));
        }

        private void CopyToClipboard()
        {
            try { System.Windows.Clipboard.SetText(StatsEngine.BuildText(result)); } catch { }
        }

        private void StartRecalc()
        {
            // Переключение чекбокса во время хода скана раньше поднимало второй
            // фоновый пересчёт по тому же каталогу: результаты приходили вразнобой,
            // а статус «прыгал». Теперь второй заход откладывается до конца текущего.
            if (btnRecalc.IsEnabled == false)
            {
                recalcQueued = true;
                lblStatus.Text = "Жду окончания текущего пересчёта...";
                return;
            }
            btnRecalc.IsEnabled = false;
            lblStatus.Text = "Сканирую реплеи...";
            string nick = SettingsManager.Get("LastPilotNick", "");
            bool native = chkNative.IsChecked == true;

            ThreadPool.QueueUserWorkItem(delegate
            {
                // Необработанное исключение в потоке ThreadPool в .NET 4.x роняет
                // весь процесс, а кнопка «Пересчитать» так и осталась бы выключенной
                // (её включает только код ниже). Поэтому пересчёт целиком под try.
                StatsResult r = null;
                string err = null;
                try
                {
                    r = StatsEngine.Compute(nick, native, delegate(int done, int total)
                    {
                        try
                        {
                            Dispatcher.BeginInvoke(new Action(delegate
                            {
                                lblStatus.Text = "Сканирование: " + done + " / " + total;
                            }));
                        }
                        catch { }
                    });
                }
                catch (Exception ex) { err = ex.Message; }

                try
                {
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        // При сбое старую статистику не затираем — показываем ошибку.
                        if (r != null) result = r;
                        PopulateView();
                        btnRecalc.IsEnabled = true;
                        if (err != null)
                            lblStatus.Text = "Ошибка пересчёта: " + err;
                        else
                            lblStatus.Text = "Вылетов: " + result.Sorties.Count + " · Налёт: " +
                                TotalHours(result).ToString("F1", CultureInfo.InvariantCulture) + " ч";

                        // Если чекбокс щёлкали во время скана — пересчитываем ещё раз
                        // уже по актуальному состоянию галочки.
                        if (recalcQueued)
                        {
                            recalcQueued = false;
                            StartRecalc();
                        }
                    }));
                }
                catch { }
            });
        }

        private static double TotalHours(StatsResult r)
        {
            double h = 0;
            foreach (SortieRecord s in r.Sorties) h += s.Duration;
            return Math.Round(h / 3600.0, 1);
        }

        private void AddCol(string header, string binding, double width)
        {
            lv.AddTextColumn(header, binding, width);
        }

        private void AddRow(params string[] cells)
        {
            StatsTableRow row = new StatsTableRow();
            row.Cells = cells;
            row.ForeColor = UiTheme.TextDimBrush;
            lv.Items.Add(row);
        }

        private void PopulateView()
        {
            lv.Items.Clear();
            lv.ClearColumns();
            int view = cmbView.SelectedIndex;

            if (view == 0)
            {
                AddCol("Борт", "Cells[0]", 130); AddCol("Вылеты (шт)", "Cells[1]", 92);
                AddCol("Налёт (ч)", "Cells[2]", 86); AddCol("Сбито (шт)", "Cells[3]", 92);
                AddCol("Потерь (шт)", "Cells[4]", 96); AddCol("Пуски (шт)", "Cells[5]", 92);
                AddCol("Попаданий (шт)", "Cells[6]", 116);
                lv.AddFillerColumn("Точность", "Cells[7]", 85);
                foreach (StatsRow row in result.ByAircraft)
                {
                    AddRow(row.Key, row.Flights.ToString(),
                        (row.TotalSeconds / 3600.0).ToString("F1", CultureInfo.InvariantCulture),
                        row.Kills.ToString(), row.Deaths.ToString(), row.Launches.ToString(),
                        row.Hits.ToString(), StatsEngine.AccuracyText(row));
                }
                chart.SetBars(Bars(result.ByAircraft, delegate(StatsRow r) { return r.Kills; }), "Сбито по бортам");
            }
            else if (view == 1)
            {
                AddCol("Оружие", "Cells[0]", 160); AddCol("Пуски (шт)", "Cells[1]", 92);
                AddCol("Попаданий (шт)", "Cells[2]", 116);
                lv.AddFillerColumn("Точность", "Cells[3]", 90);
                foreach (StatsRow row in result.ByWeapon)
                    AddRow(row.Key, row.Launches.ToString(), row.Hits.ToString(), StatsEngine.AccuracyText(row));
                chart.SetBars(Bars(result.ByWeapon, delegate(StatsRow r) { return r.Launches; }), "Пуски по оружию");
            }
            else if (view == 2)
            {
                AddCol("Карта", "Cells[0]", 300); AddCol("Вылеты (шт)", "Cells[1]", 92);
                AddCol("Сбито (шт)", "Cells[2]", 92); AddCol("Потерь (шт)", "Cells[3]", 96);
                lv.AddFillerColumn("Налёт(ч)", "Cells[4]", 80);
                foreach (StatsRow row in result.ByMap)
                {
                    AddRow(row.Key, row.Flights.ToString(), row.Kills.ToString(), row.Deaths.ToString(),
                        (row.TotalSeconds / 3600.0).ToString("F1", CultureInfo.InvariantCulture));
                }
                chart.SetBars(Bars(result.ByMap, delegate(StatsRow r) { return r.Flights; }), "Вылетов по картам");
            }
            else if (view == 3)
            {
                AddCol("Дата", "Cells[0]", 120); AddCol("Вылеты (шт)", "Cells[1]", 92);
                AddCol("Налёт (ч)", "Cells[2]", 86); AddCol("Сбито (шт)", "Cells[3]", 92);
                AddCol("Потерь (шт)", "Cells[4]", 96); AddCol("Пуски (шт)", "Cells[5]", 92);
                lv.AddFillerColumn("Точность", "Cells[6]", 80);
                List<StatsRow> trends = StatsEngine.BuildTrends(result);
                foreach (StatsRow row in trends)
                {
                    AddRow(row.Key, row.Flights.ToString(),
                        (row.TotalSeconds / 3600.0).ToString("F1", CultureInfo.InvariantCulture),
                        row.Kills.ToString(), row.Deaths.ToString(), row.Launches.ToString(),
                        StatsEngine.AccuracyText(row));
                }
                chart.SetBars(Bars(trends, delegate(StatsRow r) { return r.Kills; }), "Сбито по дням");
            }
            else if (view == 4)
            {
                AddCol("Рекорд", "Cells[0]", 260); AddCol("Значение", "Cells[1]", 140);
                lv.AddFillerColumn("Вылет", "Cells[2]", 300);

                // Порядок доопределён заранее: рекорды берут ПЕРВЫЙ максимум, и при
                // равных значениях выбор строки зависел от порядка каталога повторов.
                List<SortieRecord> sr = new List<SortieRecord>(result.Sorties);
                sr.Sort(DebriefOrder.CompareSortiesNewestFirst);
                SortieRecord bestKills = null, longest = null, bestAcc = null, bestKd = null;
                foreach (SortieRecord s in sr)
                {
                    if (bestKills == null || s.Kills > bestKills.Kills) bestKills = s;
                    if (longest == null || s.Duration > longest.Duration) longest = s;
                    if (s.Launches >= 3)
                    {
                        double acc = s.Hits * 100.0 / s.Launches;
                        if (bestAcc == null || acc > (bestAcc.Hits * 100.0 / Math.Max(1, bestAcc.Launches))) bestAcc = s;
                    }
                    // Вылет без потерь имеет K/D = ∞ и обязан побеждать любой
                    // конечный рекорд. Раньше такие вылеты в рекорд не попадали
                    // (условие s.Deaths > 0), и «Лучший K/D» показывал, например,
                    // 5.00 при наличии вылета «5 сбитых, 0 потерь».
                    if (s.Deaths > 0 || s.Kills > 0)
                    {
                        double kd = s.Deaths > 0 ? s.Kills / (double)s.Deaths : double.PositiveInfinity;
                        double bkd = bestKd == null ? double.NegativeInfinity
                            : (bestKd.Deaths > 0 ? bestKd.Kills / (double)bestKd.Deaths : double.PositiveInfinity);
                        if (bestKd == null || kd > bkd) bestKd = s;
                    }
                }
                if (bestKills != null) AddRow("Больше всего сбито", bestKills.Kills.ToString(), SortieLabel(bestKills));
                if (longest != null) AddRow("Самый долгий вылет", DebriefReport.FormatTime(longest.Duration), SortieLabel(longest));
                // ∞ — как в текстовом отчёте (DebriefReport/StatsEngine), а не «—».
                if (bestKd != null) AddRow("Лучший K/D",
                    bestKd.Deaths > 0 ? (bestKd.Kills / (double)bestKd.Deaths).ToString("F2", CultureInfo.InvariantCulture) : "∞",
                    SortieLabel(bestKd));
                if (bestAcc != null) AddRow("Лучшая точность", (bestAcc.Hits * 100.0 / Math.Max(1, bestAcc.Launches)).ToString("F0", CultureInfo.InvariantCulture) + "%", SortieLabel(bestAcc));

                // Полный компаратор из DebriefOrder: при равном числе сбитых столбцы
                // диаграммы иначе шли в произвольном порядке (List.Sort не стабилен).
                List<SortieRecord> byKills = new List<SortieRecord>(sr);
                byKills.Sort(DebriefOrder.CompareSortiesByKills);
                int n = Math.Min(12, byKills.Count);
                List<Tuple<string, double>> bars = new List<Tuple<string, double>>();
                for (int i = 0; i < n; i++) bars.Add(Tuple.Create(byKills[i].Date.ToString("dd.MM"), (double)byKills[i].Kills));
                chart.SetBars(bars, "Топ вылетов по сбитым");
            }
            else
            {
                AddCol("Дата", "Cells[0]", 120); AddCol("Борт", "Cells[1]", 110);
                AddCol("Карта", "Cells[2]", 280); AddCol("Длит.", "Cells[3]", 70);
                AddCol("Сбито (шт)", "Cells[4]", 92);
                lv.AddFillerColumn("Потерь", "Cells[5]", 60);

                List<SortieRecord> sorties = new List<SortieRecord>(result.Sorties);
                // Сортировка через DebriefOrder: вылеты с одинаковой датой (частый случай
                // для пачки повторов, записанных одним прогоном) иначе шли произвольно.
                sorties.Sort(DebriefOrder.CompareSortiesNewestFirst);
                foreach (SortieRecord s in sorties)
                {
                    AddRow(s.Date.ToString("dd.MM.yyyy HH:mm"),
                        NonEmpty(s.Aircraft),
                        NonEmpty(s.Map, s.Mission),
                        DebriefReport.FormatTime(s.Duration),
                        s.Kills.ToString(), s.Deaths.ToString());
                }
                List<SortieRecord> recent = sorties.Count > 20 ? sorties.GetRange(0, 20) : sorties;
                recent.Reverse();
                List<Tuple<string, double>> bars = new List<Tuple<string, double>>();
                foreach (SortieRecord s in recent) bars.Add(Tuple.Create(s.Date.ToString("dd.MM HH:mm"), s.Duration));
                chart.SetBars(bars, "Длительность вылетов (с)");
            }
        }

        private static string NonEmpty(string a) { return string.IsNullOrEmpty(a) ? "—" : a; }
        private static string NonEmpty(string a, string b) { return string.IsNullOrEmpty(a) ? (string.IsNullOrEmpty(b) ? "—" : b) : a; }

        private static string SortieLabel(SortieRecord s)
        {
            return s.Date.ToString("dd.MM.yyyy HH:mm") + " | " + NonEmpty(s.Aircraft) + " | " + NonEmpty(s.Map, s.Mission);
        }

        private static List<Tuple<string, double>> Bars(List<StatsRow> rows, Func<StatsRow, int> val)
        {
            List<Tuple<string, double>> bars = new List<Tuple<string, double>>();
            int n = Math.Min(rows.Count, 12);
            for (int i = 0; i < n; i++) bars.Add(Tuple.Create(rows[i].Key, (double)val(rows[i])));
            return bars;
        }

        private void ExportCsv()
        {
            try
            {
                string dir = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                string path = Path.Combine(dir, "VTOL_QoL_stats.csv");
                // BOM уже стоит первым символом строки (его добавляет BuildCsv),
                // поэтому кодировщик преамбулу НЕ добавляет: иначе в начале файла
                // оказывались два BOM подряд (EF BB BF EF BB BF) и Excel показывал
                // невидимый символ перед словом «Дата».
                File.WriteAllText(path, StatsEngine.BuildCsv(result), new System.Text.UTF8Encoding(false));
                if (UiMessageBox.Ask("CSV сохранён:\n" + path + "\n\nОткрыть файл?", "Экспорт CSV"))
                {
                    try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
                }
            }
            catch (Exception ex)
            {
                UiMessageBox.Show(this, "Не удалось сохранить CSV:\n" + ex.Message, "Экспорт CSV", false);
            }
        }

        private void ExportHtml()
        {
            try
            {
                string dir = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                string path = Path.Combine(dir, "VTOL_QoL_stats.html");
                File.WriteAllText(path, StatsEngine.BuildHtml(result), System.Text.Encoding.UTF8);
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
            }
            catch (Exception ex)
            {
                UiMessageBox.Show(this, "Не удалось сохранить HTML:\n" + ex.Message, "Экспорт HTML", false);
            }
        }
    }
}