using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

// =========================================================================
// === ЦЕНТР СТАТИСТИКИ ====================================================
// Агрегация всех сохранённых повторов в накопительную боевую статистику.
// Сканирует собственные .vtolrep/.acmi и (опционально) штатные .vtr игры.
// Чистый код без UI: используется формой и проверяется через CLI.
// =========================================================================

public class SortieRecord
{
    public string FilePath;
    public string SourceKind;    // "vtolrep" / "vtr" / "acmi"
    public DateTime Date;
    public string Pilot;
    public string Aircraft;
    public string Mission;
    public string Map;
    public double Duration;
    public int Kills;
    public int Deaths;
    public int Launches;
    public int Hits;
    public int Threats;
    public Dictionary<string, int> WeaponLaunches = new Dictionary<string, int>();
    public Dictionary<string, int> WeaponHits = new Dictionary<string, int>();
}

public class StatsRow
{
    public string Key;
    public int Flights;
    public double TotalSeconds;
    public int Kills;
    public int Deaths;
    public int Launches;
    public int Hits;
}

public class StatsResult
{
    public List<SortieRecord> Sorties = new List<SortieRecord>();
    public List<StatsRow> ByAircraft = new List<StatsRow>();
    public List<StatsRow> ByWeapon = new List<StatsRow>();
    public List<StatsRow> ByMap = new List<StatsRow>();
}

public static class StatsEngine
{
    public static StatsResult Compute(string pilotNick, bool includeNative, Action<int, int> progress)
    {
        StatsResult r = new StatsResult();
        List<string> files = new List<string>();

        string local = DebriefEngine.GetReplaysDir();
        if (!string.IsNullOrEmpty(local) && Directory.Exists(local))
        {
            // Ошибку перечисления не глотаем молча: при недоступном каталоге статистика
            // пустая, и без строки в логе это выглядит как «вылетов нет».
            try { files.AddRange(Directory.GetFiles(local, "*.vtolrep")); }
            catch (Exception ex) { AppLogger.Error("stats", "перечисление *.vtolrep в " + local, ex); }
            try { files.AddRange(Directory.GetFiles(local, "*.acmi")); }
            catch (Exception ex) { AppLogger.Error("stats", "перечисление *.acmi в " + local, ex); }
        }

        if (includeNative)
        {
            string nat = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Boundless Dynamics, LLC", "VTOLVR", "SaveData", "Replays");
            if (Directory.Exists(nat))
            {
                try
                {
                    foreach (string v in Directory.GetFiles(nat, "*.vtr", SearchOption.AllDirectories))
                        files.Add(v);
                }
                catch (Exception ex) { AppLogger.Error("stats", "перечисление *.vtr в " + nat, ex); }
            }
        }

        // Порядок Directory.GetFiles не специфицирован (на NTFS зависит от дерева
        // каталога), поэтому от файловой системы зависели и порядок строк «ИСТОРИИ
        // ВЫЛЕТОВ», и порядок накопления сумм: те же данные после копирования папки
        // давали другой отчёт. Сортируем входной список компаратором из DebriefOrder —
        // правило §11.11 действует и здесь, а не только на печати.
        files.Sort(DebriefOrder.CompareReplayFiles);

        int total = files.Count;
        for (int i = 0; i < total; i++)
        {
            if (progress != null) progress(i + 1, total);
            string f = files[i];
            try
            {
                DebriefSession s = DebriefEngine.LoadSession(f, pilotNick ?? "");
                // Пустая сессия (битый/пустой файл) не должна превращаться в
                // фантомный вылет: раньше проверялся только null, поэтому мусор
                // с именем файла вместо миссии попадал в статистику.
                if (!DebriefEngine.IsUsable(s)) continue;
                SortieRecord rec = BuildSortie(f, s);
                if (rec != null) r.Sorties.Add(rec);
            }
            catch (Exception ex)
            {
                // Битый повтор не должен ронять весь агрегат, но и пропадать молча ему
                // нельзя: без записи в логе «вылетов меньше, чем повторов» нечем объяснить.
                AppLogger.Error("stats", "разбор повтора " + f, ex);
            }
        }

        Aggregate(r);
        // Один и тот же порядок «ИСТОРИИ ВЫЛЕТОВ» во всех трёх форматах: текст и CSV
        // печатались в порядке сканирования каталога, а HTML сортировал по дате, поэтому
        // один блок одного движка выглядел по-разному. Свежие вылеты сверху — как в окне.
        r.Sorties.Sort(DebriefOrder.CompareSortiesNewestFirst);
        return r;
    }

    private static string FirstNonEmpty(string a, string b)
    {
        if (!string.IsNullOrEmpty(a)) return a;
        return string.IsNullOrEmpty(b) ? "—" : b;
    }

    private static string NormalizeAircraft(string nm)
    {
        if (string.IsNullOrEmpty(nm)) return "";
        string u = nm.ToUpperInvariant();
        if (u.IndexOf("FA-26") >= 0 || u.IndexOf("F/A-26") >= 0) return "FA-26B";
        if (u.IndexOf("F-45") >= 0) return "F-45A";
        if (u.IndexOf("EF-24") >= 0) return "EF-24G";
        if (u.IndexOf("AV-42") >= 0) return "AV-42C";
        if (u.IndexOf("AH-94") >= 0) return "AH-94";
        if (u.IndexOf("T-55") >= 0) return "T-55";
        return nm;
    }

    private static string ExtractAircraft(DebriefSession s)
    {
        foreach (DebriefEntity e in s.Entities)
        {
            if (!e.IsPlayer) continue;
            string norm = NormalizeAircraft(e.Name ?? "");
            if (norm.Length > 0) return norm;
        }
        return "";
    }

    private static SortieRecord BuildSortie(string path, DebriefSession s)
    {
        SortieRecord rec = new SortieRecord();
        rec.FilePath = path;
        if (path.EndsWith(".vtr", StringComparison.OrdinalIgnoreCase)) rec.SourceKind = "vtr";
        else if (path.EndsWith(".acmi", StringComparison.OrdinalIgnoreCase)) rec.SourceKind = "acmi";
        else rec.SourceKind = "vtolrep";

        try { rec.Date = File.GetLastWriteTime(path); } catch { rec.Date = DateTime.MinValue; }

        rec.Pilot = s.PilotName ?? "";
        rec.Aircraft = ExtractAircraft(s);
        rec.Mission = s.Title ?? "";
        string mapTitle = s.MapTitle ?? "";
        if (mapTitle.Length == 0 || mapTitle.StartsWith("Только лог", StringComparison.OrdinalIgnoreCase))
            mapTitle = s.Title ?? "";
        rec.Map = mapTitle;
        rec.Duration = s.Duration;
        rec.Kills = s.PlayerKills;
        rec.Threats = s.ThreatMissilesCount;

        foreach (TacticalEvent ev in s.Events)
            if (ev.Kind == "KIA" && ev.Severity == "CRITICAL") rec.Deaths++;

        foreach (DebriefLaunch dl in s.Launches)
        {
            if (dl.Side != "МОЙ") continue;
            rec.Launches++;
            string weapon = string.IsNullOrEmpty(dl.MissileName) ? "?" : dl.MissileName;
            int l, h;
            rec.WeaponLaunches.TryGetValue(weapon, out l);
            rec.WeaponHits.TryGetValue(weapon, out h);
            rec.WeaponLaunches[weapon] = l + 1;
            if (dl.Result == "ПОПАДАНИЕ")
            {
                rec.Hits++;
                rec.WeaponHits[weapon] = h + 1;
            }
            else
            {
                rec.WeaponHits[weapon] = h;
            }
        }

        return rec;
    }

    private static void Accumulate(Dictionary<string, StatsRow> d, string key, SortieRecord s)
    {
        StatsRow row;
        if (!d.TryGetValue(key, out row)) { row = new StatsRow { Key = key }; d[key] = row; }
        row.Flights++;
        row.TotalSeconds += s.Duration;
        row.Kills += s.Kills;
        row.Deaths += s.Deaths;
        row.Launches += s.Launches;
        row.Hits += s.Hits;
    }

    private static void Aggregate(StatsResult r)
    {
        Dictionary<string, StatsRow> ac = new Dictionary<string, StatsRow>();
        Dictionary<string, StatsRow> wep = new Dictionary<string, StatsRow>();
        Dictionary<string, StatsRow> map = new Dictionary<string, StatsRow>();

        foreach (SortieRecord s in r.Sorties)
        {
            Accumulate(ac, FirstNonEmpty(s.Aircraft, "—"), s);
            Accumulate(map, FirstNonEmpty(s.Map, s.Mission), s);

            HashSet<string> usedWeapons = new HashSet<string>();
            foreach (KeyValuePair<string, int> kv in s.WeaponLaunches)
            {
                string w = FirstNonEmpty(kv.Key, "?");
                if (!usedWeapons.Add(w)) continue;
                StatsRow row;
                if (!wep.TryGetValue(w, out row)) { row = new StatsRow { Key = w }; wep[w] = row; }
                row.Flights++;
                row.Launches += kv.Value;
                int h;
                s.WeaponHits.TryGetValue(w, out h);
                row.Hits += h;
            }
        }

        r.ByAircraft = SortRows(ac, false);
        r.ByWeapon = SortRows(wep, true);
        r.ByMap = SortRows(map, false);
    }

    private static List<StatsRow> SortRows(Dictionary<string, StatsRow> d, bool byLaunches)
    {
        List<StatsRow> list = new List<StatsRow>(d.Values);
        // Ключ строки — второй ключ сортировки: иначе при равных числах порядок
        // брался из перечисления словаря и гулял от сборки к сборке (см. DebriefOrder.cs).
        if (byLaunches)
            list.Sort((a, b) => { int c = b.Launches.CompareTo(a.Launches); return c != 0 ? c : DebriefOrder.CmpText(a.Key, b.Key); });
        else
            list.Sort((a, b) => { int c = b.Flights.CompareTo(a.Flights); return c != 0 ? c : DebriefOrder.CmpText(a.Key, b.Key); });
        return list;
    }

    public static string AccuracyText(StatsRow r)
    {
        if (r.Launches <= 0) return "—";
        return (r.Hits * 100.0 / r.Launches).ToString("F0", CultureInfo.InvariantCulture) + "%";
    }

    public static string BuildText(StatsResult r)
    {
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("══════════════ ЦЕНТР СТАТИСТИКИ ══════════════");
        sb.AppendLine("Вылетов учтено: " + r.Sorties.Count);

        int kills = 0, deaths = 0, launches = 0, hits = 0;
        double hours = 0;
        foreach (SortieRecord s in r.Sorties)
        {
            kills += s.Kills;
            deaths += s.Deaths;
            launches += s.Launches;
            hits += s.Hits;
            hours += s.Duration;
        }
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
            "Сбито: {0} | Потери: {1} | K/D: {2} | Пуски: {3} | Попаданий: {4} | Налёт: {5:F1} ч",
            kills, deaths, deaths > 0 ? (kills / (double)deaths).ToString("F2", CultureInfo.InvariantCulture) : (kills > 0 ? "∞" : "—"),
            launches, hits, hours / 3600.0));
        sb.AppendLine();

        sb.AppendLine("── ПО БОРТУ ──");
        sb.AppendLine(string.Format("  {0,-10} {1,7} {2,6} {3,6} {4,7} {5,8} {6,9}",
            "БОРТ", "ВЫЛЕТЫ", "СБИТО", "ПОТЕРЬ", "ПУСКИ", "ПОПАД.", "ТОЧНОСТЬ"));
        foreach (StatsRow row in r.ByAircraft)
        {
            sb.AppendLine(string.Format("  {0,-10} {1,7} {2,6} {3,6} {4,7} {5,8} {6,9}",
                row.Key, row.Flights, row.Kills, row.Deaths, row.Launches, row.Hits, AccuracyText(row)));
        }
        sb.AppendLine();

        sb.AppendLine("── ПО ОРУЖИЮ ──");
        sb.AppendLine(string.Format("  {0,-10} {1,7} {2,8} {3,9}", "ОРУЖИЕ", "ПУСКИ", "ПОПАД.", "ТОЧНОСТЬ"));
        foreach (StatsRow row in r.ByWeapon)
        {
            sb.AppendLine(string.Format("  {0,-10} {1,7} {2,8} {3,9}",
                row.Key, row.Launches, row.Hits, AccuracyText(row)));
        }
        sb.AppendLine();

        sb.AppendLine("── ПО КАРТАМ ──");
        sb.AppendLine(string.Format("  {0,-28} {1,7} {2,6} {3,6}", "КАРТА", "ВЫЛЕТЫ", "СБИТО", "ПОТЕРЬ"));
        foreach (StatsRow row in r.ByMap)
        {
            sb.AppendLine(string.Format("  {0,-28} {1,7} {2,6} {3,6}",
                row.Key, row.Flights, row.Kills, row.Deaths));
        }
        sb.AppendLine();

        sb.AppendLine("── ИСТОРИЯ ВЫЛЕТОВ ──");
        foreach (SortieRecord s in r.Sorties)
        {
            sb.AppendLine(string.Format("  {0:dd.MM.yyyy HH:mm} | {1,-9} | {2,-22} | {3,4}с | сбито {4} | потерь {5}",
                s.Date, FirstNonEmpty(s.Aircraft, "—"), FirstNonEmpty(s.Map, s.Mission),
                // Округление, а не усечение: CSV печатает длительность через {3:F0},
                // то есть округляет, и один вылет выходил в тексте «1643с», а в CSV
                // «1644». AwayFromZero — ровно то, что делает формат F0 (банковское
                // округление Math.Round по умолчанию дало бы 1644 на .5 только по чётности).
                (int)Math.Round(s.Duration, MidpointRounding.AwayFromZero), s.Kills, s.Deaths));
        }
        sb.AppendLine();
        sb.AppendLine("── СОВЕТЫ ──");
        sb.Append(BuildAdviceText(r));
        sb.AppendLine("═══════════════════════════════════════════════");
        return sb.ToString();
    }

    // =====================================================================
    // === CSV и ТРЕНДЫ =====================================================
    // =====================================================================
    private static string Csv(string v)
    {
        if (v == null) return "";
        // Переводы строк в ячейке ломают построчное чтение простыми парсерами, а в
        // названиях карт/миссий смысла не несут — их по-прежнему схлопываем в пробел.
        string t = v.Replace('\r', ' ').Replace('\n', ' ').Trim();
        // Разделитель «;» и кавычка теперь экранируются кавычками (RFC 4180): раньше
        // «;» молча заменялась пробелом, и название карты «A;B» становилось «A B» —
        // неотличимо от исходного «A B», то есть данные портились без следа.
        if (t.IndexOf(';') < 0 && t.IndexOf('"') < 0) return t;
        return "\"" + t.Replace("\"", "\"\"") + "\"";
    }

    public static string BuildCsv(StatsResult r)
    {
        StringBuilder sb = new StringBuilder();
        sb.Append('\uFEFF');   // BOM — чтобы Excel корректно открыл UTF-8
        sb.AppendLine("Дата;Борт;Карта;Длительность_сек;Сбито;Потерь;Пуски;Попаданий;Угроз");
        foreach (SortieRecord s in r.Sorties)
        {
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "{0:yyyy-MM-dd HH:mm};{1};{2};{3:F0};{4};{5};{6};{7};{8}",
                s.Date, Csv(s.Aircraft), Csv(s.Map), s.Duration, s.Kills, s.Deaths, s.Launches, s.Hits, s.Threats));
        }
        return sb.ToString();
    }

    // Группировка вылетов по дням (для трендов).
    public static List<StatsRow> BuildTrends(StatsResult r)
    {
        Dictionary<string, StatsRow> byDay = new Dictionary<string, StatsRow>();
        foreach (SortieRecord s in r.Sorties)
        {
            string day = s.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            Accumulate(byDay, day, s);
        }
        List<StatsRow> list = new List<StatsRow>(byDay.Values);
        list.Sort(delegate(StatsRow a, StatsRow b) { return string.CompareOrdinal(a.Key, b.Key); });
        return list;
    }

    // =====================================================================
    // === СОВЕТЫ ПО СТАТИСТИКЕ ==============================================
    // =====================================================================
    public static string BuildAdviceText(StatsResult r)
    {
        List<string> tips = new List<string>();
        int kills = 0, deaths = 0;
        foreach (SortieRecord s in r.Sorties) { kills += s.Kills; deaths += s.Deaths; }

        if (deaths > 0 && kills < deaths)
            tips.Add("K/D меньше 1 — вы умираете чаще, чем сбиваете. Работайте над выживаемостью: при облучении ставьте ракету на траверз (Notch 90°) и не летите по прямой в зоне угроз.");
        else if (deaths == 0 && kills > 0)
            tips.Add("Отличная выживаемость — ни одного потерянного борта. Так держать.");

        StatsRow worstWep = null;
        foreach (StatsRow row in r.ByWeapon)
        {
            if (row.Launches < 5) continue;
            double acc = row.Hits * 100.0 / Math.Max(1, row.Launches);
            double worstAcc = worstWep != null ? (worstWep.Hits * 100.0 / Math.Max(1, worstWep.Launches)) : 999.0;
            if (acc < 40.0 && acc < worstAcc) worstWep = row;
        }
        if (worstWep != null)
            tips.Add(string.Format("Низкая точность «{0}» ({1}) — практикуйте уверенный захват цели и пуск в зоне гарантированного захвата.", worstWep.Key, AccuracyText(worstWep)));

        StatsRow deadlyMap = null;
        foreach (StatsRow row in r.ByMap)
        {
            if (row.Flights >= 2 && row.Deaths >= 2 && (deadlyMap == null || row.Deaths > deadlyMap.Deaths))
                deadlyMap = row;
        }
        if (deadlyMap != null)
            tips.Add(string.Format("На карте «{0}» вы теряете больше всего бортов ({1} потерь) — будьте особенно осторожны там.", deadlyMap.Key, deadlyMap.Deaths));

        if (tips.Count == 0)
            tips.Add("Недостаточно данных для советов — совершите больше вылетов.");

        StringBuilder sb = new StringBuilder();
        foreach (string t in tips) sb.AppendLine("  • " + t);
        return sb.ToString();
    }

    private static string H(string s)
    {
        if (s == null) return "";
        return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
    }

    // HTML-дашборд статистики (открывается браузером).
    public static string BuildHtml(StatsResult r)
    {
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>VTOL QoL — Статистика</title>");
        sb.AppendLine("<style>");
        sb.AppendLine("body{background:#10151a;color:#d7e2dc;font-family:Consolas,'Courier New',monospace;font-size:13px;margin:0;padding:24px;}");
        sb.AppendLine("h1{color:#0ff;font-size:20px;margin:0 0 12px 0;}");
        sb.AppendLine("h2{color:#ffd000;font-size:15px;border-bottom:1px solid #2a3a34;padding-bottom:4px;margin:22px 0 8px 0;}");
        sb.AppendLine("table{border-collapse:collapse;width:100%;margin:6px 0;}");
        sb.AppendLine("td,th{padding:3px 8px;text-align:left;}");
        sb.AppendLine("th{color:#8fa39a;font-weight:normal;}");
        sb.AppendLine("tr:nth-child(even){background:#141c20;}");
        sb.AppendLine(".kpi{display:inline-block;min-width:140px;margin:3px 10px 3px 0;}");
        sb.AppendLine(".kpi b{color:#e8fff2;font-size:18px;}");
        sb.AppendLine(".good{color:#6fe8a6;}.bad{color:#ff6b6b;}");
        sb.AppendLine("</style></head><body>");

        sb.AppendLine("<h1>ЦЕНТР СТАТИСТИКИ</h1>");
        int kills = 0, deaths = 0, launches = 0, hits = 0;
        double hours = 0;
        foreach (SortieRecord s in r.Sorties)
        {
            kills += s.Kills; deaths += s.Deaths; launches += s.Launches; hits += s.Hits; hours += s.Duration;
        }
        sb.AppendLine("<div>");
        sb.AppendLine("<span class=\"kpi\">Вылетов <b>" + r.Sorties.Count + "</b></span>");
        sb.AppendLine("<span class=\"kpi\">Сбито <b class=\"good\">" + kills + "</b></span>");
        sb.AppendLine("<span class=\"kpi\">Потерь <b class=\"bad\">" + deaths + "</b></span>");
        // K/D при нулевых потерях — «∞» (или «—», если сбитых тоже нет), как в текстовой
        // шапке BuildText: раньше HTML-плитка всегда печатала «—», и один агрегат был
        // описан по-разному в двух отчётах одного движка. Плитки «Пуски»/«Попаданий»
        // добавлены там же, где они есть в тексте, — состав KPI теперь одинаков.
        sb.AppendLine("<span class=\"kpi\">K/D <b>" + (deaths > 0 ? (kills / (double)deaths).ToString("F2", CultureInfo.InvariantCulture) : (kills > 0 ? "∞" : "—")) + "</b></span>");
        sb.AppendLine("<span class=\"kpi\">Пуски <b>" + launches + "</b></span>");
        sb.AppendLine("<span class=\"kpi\">Попаданий <b>" + hits + "</b></span>");
        sb.AppendLine("<span class=\"kpi\">Точность <b>" + (launches > 0 ? (hits * 100.0 / launches).ToString("F0", CultureInfo.InvariantCulture) + "%" : "—") + "</b></span>");
        sb.AppendLine("<span class=\"kpi\">Налёт <b>" + (hours / 3600.0).ToString("F1", CultureInfo.InvariantCulture) + " ч</b></span>");
        sb.AppendLine("</div>");

        sb.AppendLine("<h2>ПО БОРТУ</h2><table><tr><th>Борт</th><th>Вылеты</th><th>Налёт(ч)</th><th>Сбито</th><th>Потерь</th><th>Пуски</th><th>Попаданий</th><th>Точность</th></tr>");
        foreach (StatsRow row in r.ByAircraft)
            sb.AppendLine(string.Format("<tr><td>{0}</td><td>{1}</td><td>{2}</td><td class=\"good\">{3}</td><td class=\"bad\">{4}</td><td>{5}</td><td>{6}</td><td>{7}</td></tr>",
                H(row.Key), row.Flights, (row.TotalSeconds / 3600.0).ToString("F1", CultureInfo.InvariantCulture), row.Kills, row.Deaths, row.Launches, row.Hits, AccuracyText(row)));
        sb.AppendLine("</table>");

        sb.AppendLine("<h2>ПО ОРУЖИЮ</h2><table><tr><th>Оружие</th><th>Пуски</th><th>Попаданий</th><th>Точность</th></tr>");
        foreach (StatsRow row in r.ByWeapon)
            sb.AppendLine(string.Format("<tr><td>{0}</td><td>{1}</td><td class=\"good\">{2}</td><td>{3}</td></tr>",
                H(row.Key), row.Launches, row.Hits, AccuracyText(row)));
        sb.AppendLine("</table>");

        sb.AppendLine("<h2>ПО КАРТАМ</h2><table><tr><th>Карта</th><th>Вылеты</th><th>Сбито</th><th>Потерь</th><th>Налёт(ч)</th></tr>");
        foreach (StatsRow row in r.ByMap)
            sb.AppendLine(string.Format("<tr><td>{0}</td><td>{1}</td><td class=\"good\">{2}</td><td class=\"bad\">{3}</td><td>{4}</td></tr>",
                H(row.Key), row.Flights, row.Kills, row.Deaths, (row.TotalSeconds / 3600.0).ToString("F1", CultureInfo.InvariantCulture)));
        sb.AppendLine("</table>");

        sb.AppendLine("<h2>ТРЕНДЫ ПО ДНЯМ</h2><table><tr><th>Дата</th><th>Вылеты</th><th>Налёт(ч)</th><th>Сбито</th><th>Потерь</th><th>Пуски</th><th>Точность</th></tr>");
        foreach (StatsRow row in BuildTrends(r))
            sb.AppendLine(string.Format("<tr><td>{0}</td><td>{1}</td><td>{2}</td><td class=\"good\">{3}</td><td class=\"bad\">{4}</td><td>{5}</td><td>{6}</td></tr>",
                H(row.Key), row.Flights, (row.TotalSeconds / 3600.0).ToString("F1", CultureInfo.InvariantCulture), row.Kills, row.Deaths, row.Launches, AccuracyText(row)));
        sb.AppendLine("</table>");

        sb.AppendLine("<h2>ИСТОРИЯ ВЫЛЕТОВ</h2><table><tr><th>Дата</th><th>Борт</th><th>Карта</th><th>Длит.</th><th>Сбито</th><th>Потерь</th></tr>");
        List<SortieRecord> hist = new List<SortieRecord>(r.Sorties);
        // Полный компаратор из DebriefOrder: у прежнего делегата после даты/борта/карты не
        // было арбитра, поэтому одинаковые вылеты (частый случай — пачка повторов одного
        // прогона) менялись местами между прогонами, а r.Sorties уже упорядочен тем же
        // компаратором, так что HTML и текст показывают ровно один и тот же список.
        hist.Sort(DebriefOrder.CompareSortiesNewestFirst);
        foreach (SortieRecord s in hist)
            sb.AppendLine(string.Format("<tr><td>{0:dd.MM.yyyy HH:mm}</td><td>{1}</td><td>{2}</td><td>{3}</td><td class=\"good\">{4}</td><td class=\"bad\">{5}</td></tr>",
                s.Date, H(FirstNonEmpty(s.Aircraft, "—")), H(FirstNonEmpty(s.Map, s.Mission)), DebriefReport.FormatTime(s.Duration), s.Kills, s.Deaths));
        sb.AppendLine("</table>");

        sb.AppendLine("<h2>СОВЕТЫ</h2>");
        string[] advices = BuildAdviceText(r).Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (string a in advices)
        {
            string clean = a.Trim();
            if (clean.Length == 0) continue;
            sb.AppendLine("<div class=\"mut\">" + H(clean) + "</div>");
        }

        sb.AppendLine("</body></html>");
        return sb.ToString();
    }
}