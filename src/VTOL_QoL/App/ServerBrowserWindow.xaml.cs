using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace VtolQol.Ui
{
    // Строка таблицы серверов: колонки + цвет по состоянию лобби.
    public class LobbyRow
    {
        public string Name { get; set; }
        public string Mission { get; set; }
        public string State { get; set; }
        public string Players { get; set; }
        public string Hint { get; set; }
        public Brush ForeColor { get; set; }
        public VtolLobbyInfo Info;
    }

    // =====================================================================
    // === ОКНО «ПУБЛИЧНЫЕ СЕРВЕРЫ» (порт ServerBrowserForm) ===============
    // =====================================================================
    // Логика перенесена 1:1: список лобби Steam Matchmaking в фоне, фильтр по
    // названию/миссии, «скрыть полные», сводка и смысловая раскраска строк
    // (дебрифинг — красный, полный — оранжевый, предупреждение о доступности —
    // золотой, в миссии — циан, свободен — зелёный).
    public partial class ServerBrowserWindow : ChromeWindow
    {
        private readonly string gameRoot;
        private List<VtolLobbyInfo> allLobbies = new List<VtolLobbyInfo>();
        private List<VtolLobbyInfo> shownLobbies = new List<VtolLobbyInfo>();
        // Состояние таблицы: идёт ли скан, чем он закончился и как отсортированы строки.
        // Раньше всё это не хранилось, поэтому фильтр перерисовывал таблицу из старого
        // списка даже после ошибки сканирования (аудит, находки 5 и 13).
        private bool scanInProgress;
        private bool lastScanFailed;
        // Ответил ли Steam на запрос списка (факт ответа, а не размер списка):
        // без него «никто не играет» и «нет связи со Steam» выглядели одинаково.
        private bool steamAnsweredLast;
        private string sortKey = "Players";
        private bool sortAscending = false;

        public ServerBrowserWindow(string root)
        {
            gameRoot = root;

            InitializeComponent();

            // Акцент влияет только на Glow/Danger (у Ghost — лишь на блик сверху),
            // поэтому присваивания AccentColor двум Ghost-кнопкам были мёртвым кодом.
            btnRefresh.AccentColor = UiTheme.Cyan;

            btnRefresh.Click += delegate { LoadServersAsync(); };
            btnRelayTest.Click += delegate { RunRelayDiagnostics(); };
            btnClose.Click += delegate { Close(); };
            txtFilter.TextChanged += delegate { ApplyFilter(); };
            chkHideFull.Checked += delegate { ApplyFilter(); };
            chkHideFull.Unchecked += delegate { ApplyFilter(); };
            // Клик по заголовку сортирует таблицу: раньше порядок строк был тем, в
            // котором их отдал Steam, и по свободным местам список было не отсортировать.
            lvServers.AddHandler(GridViewColumnHeader.ClickEvent, new RoutedEventHandler(OnColumnHeaderClick));

            // Ширины подобраны так, чтобы на минимальной ширине окна (860) таблица
            // помещалась целиком: было 950 px столбцов в ~799 px области, и правая
            // колонка обрезалась (проба этого не видит — строки внутри шаблона).
            lvServers.AddTextColumn("Название сервера", "Name", 240);
            lvServers.AddTextColumn("Миссия / Сценарий", "Mission", 210);
            lvServers.AddTextColumn("Статус", "State", 120);
            lvServers.AddTextColumn("Игроки", "Players", 75);
            lvServers.AddFillerColumn("Совместимость / Сеть", "Hint", 150);

            // В списке серверов Ctrl/Shift-выбор ничего не даёт (это наследие «Треков»):
            // одиночное выделение, и оно не разрастается при кликах по строкам.
            lvServers.SelectionMode = SelectionMode.Single;

            // Начальная загрузка — после того, как окно построено (как Shown).
            _ = Dispatcher.BeginInvoke(new Action(delegate { LoadServersAsync(); }));
        }

        private void RunRelayDiagnostics()
        {
            // Раньше проверка шла в UI-потоке: HTTPS-запрос держал окно «не отвечает»
            // 2.5+ секунды. Теперь в фоне, с честным индикатором и блокировкой кнопки.
            btnRelayTest.IsEnabled = false;
            btnRelayTest.Content = "Проверка…";
            lblSummary.Text = "Проверка HTTPS-доступности...";

            ThreadPool.QueueUserWorkItem(delegate
            {
                string vpn = "";
                int ping = 0;
                bool ok = false;
                try
                {
                    vpn = SteamLobbyScanner.DetectActiveVpnOrTunnel();
                    ok = SteamLobbyScanner.CheckSteamWebReachable(out ping);
                }
                catch { }

                try
                {
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        btnRelayTest.Content = "Тест P2P / VPN";
                        btnRelayTest.IsEnabled = true;
                        lblSummary.Text = ok
                            ? ("HTTPS до steampowered.com: доступен (" + ping + " мс)")
                            : "HTTPS до steampowered.com: недоступен";
                        // Честная подпись: HTTPS-доступность сайта ничего не говорит о
                        // UDP-маршруте Valve P2P, а раньше это подавалось как «Steam SDR OK»
                        // (аудит, находка 2). Число — время ответа HTTPS, не пинг P2P.
                        string msg = string.Format(
                            "Активный VPN / туннельный адаптер: {0}\n" +
                            "Доступность HTTPS до steampowered.com: {1}\n\n" +
                            "Это проверка веб-доступа, а НЕ тест UDP-маршрута Valve P2P (Steam Datagram Relay):\n" +
                            "при доступном HTTPS и закрытом UDP лобби видны в списке, но вход в них зависает.\n\n" +
                            "Совет при ошибках подключения:\n" +
                            "• Если включён VPN или DPI-обход, добавьте VTOLVR.exe и steam.exe в исключения (Split Tunneling).\n" +
                            "• Проверьте, что файрвол пропускает UDP-трафик для VTOLVR.exe и steam.exe.",
                            string.IsNullOrEmpty(vpn) ? "Не обнаружен (прямой маршрут)" : vpn,
                            ok ? ("доступен, ответ за " + ping + " мс") : "недоступен (блокировка или нет сети)");
                        UiMessageBox.Show(this, msg, "Диагностика мультиплеера VTOL VR", ok);
                    }));
                }
                catch { }
            });
        }

        private void LoadServersAsync()
        {
            btnRefresh.IsEnabled = false;
            scanInProgress = true;
            lastScanFailed = false;
            steamAnsweredLast = false;
            lblSummary.Text = "Сканирование лобби Steam...";
            lvServers.Items.Clear();
            // Старый список сбрасываем сразу: иначе он «оживал» от любого нажатия в
            // фильтре и показывался как актуальный — с составом и состоянием
            // многочасовой давности, в том числе после неудачного сканирования.
            allLobbies = new List<VtolLobbyInfo>();
            shownLobbies.Clear();

            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    string diag;
                    bool answered;
                    List<VtolLobbyInfo> list = SteamLobbyScanner.FetchPublicLobbies(gameRoot, out diag, out answered);
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        lblNetBanner.Text = diag;
                        steamAnsweredLast = answered;
                        // «Плохо/хорошо» решается по смыслу строки, а не только по префиксу «⚠»:
                        // иначе «Прямое подключение | … ОШИБКА СВЯЗИ» красилось как норма
                        // (аудит, находка 12). Префикс «⚠» остаётся для VPN-ветки.
                        bool badDiag = diag != null &&
                            (diag.Contains("⚠") || diag.Contains("ОШИБКА") || diag.Contains("НЕДОСТУПЕН") || diag.Contains("не принял"));
                        lblNetBanner.Foreground = badDiag ? UiTheme.WarnBrush : UiTheme.CyanBrush;
                        allLobbies = list;
                        scanInProgress = false;
                        lastScanFailed = false;
                        ApplyFilter();
                        btnRefresh.IsEnabled = true;
                    }));
                }
                catch (Exception ex)
                {
                    try
                    {
                        Dispatcher.BeginInvoke(new Action(delegate
                        {
                            lblNetBanner.Text = "Ошибка сканирования: " + ex.Message;
                            lblNetBanner.Foreground = UiTheme.DangerBrush;
                            // Список обязательно очищаем: иначе старый результат «оживал»
                            // от любого нажатия в фильтре и выглядел как актуальный.
                            allLobbies = new List<VtolLobbyInfo>();
                            shownLobbies.Clear();
                            lvServers.Items.Clear();
                            scanInProgress = false;
                            lastScanFailed = true;
                            lblSummary.Text = "Серверов нет: сканирование не удалось";
                            btnRefresh.IsEnabled = true;
                        }));
                    }
                    catch { }
                }
            });
        }

        private void ApplyFilter()
        {
            lvServers.Items.Clear();
            shownLobbies.Clear();
            string q = (txtFilter.Text ?? "").Trim();
            bool hideFull = chkHideFull.IsChecked == true;
            int totalPlayers = 0;
            List<LobbyRow> rows = new List<LobbyRow>();

            foreach (VtolLobbyInfo l in allLobbies)
            {
                totalPlayers += l.Members;
                bool isFull = (l.MaxMembers > 0 && l.Members >= l.MaxMembers);
                if (hideFull && isFull) continue;
                if (!string.IsNullOrEmpty(q) &&
                    l.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0 &&
                    l.Mission.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0) continue;

                shownLobbies.Add(l);

                LobbyRow row = new LobbyRow();
                row.Name = l.HasPassword ? (l.Name + "  🔒") : l.Name;
                row.Mission = l.Mission;
                row.State = l.State;
                row.Players = l.MaxMembers > 0 ? (l.Members + " / " + l.MaxMembers) : l.Members.ToString();
                row.Hint = l.ConnectHint;
                row.Info = l;

                if (l.State == "Дебрифинг") row.ForeColor = UiTheme.DangerBrush;
                else if (isFull) row.ForeColor = UiTheme.WarnBrush;
                else if (l.IsReachableWarning) row.ForeColor = UiTheme.WarnBrush;
                else if (l.State == "В миссии") row.ForeColor = UiTheme.CyanBrush;
                else row.ForeColor = UiTheme.AccentBrush;

                rows.Add(row);
            }

            // Полный порядок задаёт компаратор, а не порядок добавления: List<T>.Sort
            // неустойчив, и при равных ключах строки иначе «плавали» между сборками.
            rows.Sort(CompareRows);
            foreach (LobbyRow r in rows) lvServers.Items.Add(r);

            if (scanInProgress && allLobbies.Count == 0)
            {
                lblSummary.Text = "Сканирование лобби Steam...";
            }
            else if (lastScanFailed && allLobbies.Count == 0)
            {
                // Сводка не должна противоречить красному баннеру об ошибке.
                lblSummary.Text = "Серверов нет: сканирование не удалось";
            }
            else if (shownLobbies.Count == 0)
            {
                // Пустое состояние обязано объяснять ПРИЧИНУ: раньше любой пустой
                // список рисовал «Серверов не найдено — проверьте Steam и игру», и
                // «никто не играет» нельзя было отличить от «Steam не ответил».
                if (allLobbies.Count > 0)
                    lblSummary.Text = "Под фильтр ничего не подходит (всего: " + allLobbies.Count + ")";
                else if (steamAnsweredLast)
                    lblSummary.Text = "Steam на связи — открытых публичных лобби сейчас нет";
                else
                    lblSummary.Text = "Серверов нет: Steam не ответил (проверьте сеть, VPN или подключение к Steam)";
            }
            else
            {
                lblSummary.Text = string.Format("Серверов: {0} (показано {1}) | Пилотов в сети: {2}",
                    allLobbies.Count, shownLobbies.Count, totalPlayers);
            }
        }

        // Клик по заголовку: сменить ключ сортировки, повторный клик — направление.
        private void OnColumnHeaderClick(object sender, RoutedEventArgs e)
        {
            GridViewColumnHeader h = FindColumnHeader(e.OriginalSource);
            if (h == null || h.Column == null) return;
            string key = SortKeyForHeader(h.Column.Header as string);
            if (key == null) return;
            if (key == sortKey) sortAscending = !sortAscending;
            else { sortKey = key; sortAscending = true; }
            ApplyFilter();
        }

        private static GridViewColumnHeader FindColumnHeader(object source)
        {
            DependencyObject d = source as DependencyObject;
            while (d != null)
            {
                GridViewColumnHeader h = d as GridViewColumnHeader;
                if (h != null) return h;
                Visual v = d as Visual;
                if (v == null) break;
                d = VisualTreeHelper.GetParent(v);
            }
            return null;
        }

        private static string SortKeyForHeader(string header)
        {
            if (header == "Название сервера") return "Name";
            if (header == "Миссия / Сценарий") return "Mission";
            if (header == "Статус") return "State";
            if (header == "Игроки") return "Players";
            if (header == "Совместимость / Сеть") return "Hint";
            return null;
        }

        // Сортировка строк. «Игроки» — по числу свободных мест (именно так ищут сервер,
        // куда ещё можно зайти), статус — по смыслу состояния, остальное — текстом.
        private int CompareRows(LobbyRow a, LobbyRow b)
        {
            int cmp;
            if (sortKey == "Players")
            {
                int freeA = (a.Info != null && a.Info.MaxMembers > 0) ? a.Info.MaxMembers - a.Info.Members : 0;
                int freeB = (b.Info != null && b.Info.MaxMembers > 0) ? b.Info.MaxMembers - b.Info.Members : 0;
                cmp = freeA.CompareTo(freeB);
            }
            else if (sortKey == "State")
            {
                cmp = StateRank(a.State).CompareTo(StateRank(b.State));
            }
            else if (sortKey == "Mission")
            {
                cmp = string.Compare(a.Mission, b.Mission, StringComparison.OrdinalIgnoreCase);
            }
            else if (sortKey == "Hint")
            {
                cmp = string.Compare(a.Hint, b.Hint, StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                cmp = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            }

            if (!sortAscending) cmp = -cmp;
            if (cmp != 0) return cmp;

            // Арбитр для равных ключей: без него порядок строк зависел от неустойчивой
            // сортировки (тот же приём, что в DebriefOrder для отчётов).
            cmp = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            if (cmp != 0) return cmp;
            return string.CompareOrdinal(a.Name ?? "", b.Name ?? "");
        }

        private static int StateRank(string state)
        {
            if (state == "В миссии") return 0;
            if (state == "Брифинг") return 1;
            if (state == "Дебрифинг") return 2;
            return 3;
        }
    }
}