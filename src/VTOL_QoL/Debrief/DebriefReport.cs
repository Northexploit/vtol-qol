using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

// =========================================================================
// === ТАКТИЧЕСКИЙ РАЗБОР ВЫЛЕТА ============================================
// Генератор текстового отчёта и HTML-отчёта по загруженному повтору.
// Потребляет уже готовый DebriefSession (тот же, что рисует 2D/3D карта),
// поэтому разбор всегда согласован с тем, что видно на карте.
// =========================================================================
public static class DebriefReport
{
    public static string FormatTime(double sec)
    {
        if (sec < 0) sec = 0;
        int total = (int)Math.Round(sec);
        int m = total / 60, s = total % 60;
        return string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}", m, s);
    }

    private static string PlayerAircraft(DebriefSession s)
    {
        foreach (DebriefEntity e in s.Entities)
        {
            if (!e.IsPlayer) continue;
            string norm = NormalizeAircraft(e.Name ?? "");
            if (norm.Length > 0) return norm;
        }
        return "";
    }

    // Канонические имена бортов как в остальном приложении (FA-26B без слэша).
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

    private static string ReplayDate(DebriefSession s)
    {
        try
        {
            if (!string.IsNullOrEmpty(s.SourceFile) && File.Exists(s.SourceFile))
                return File.GetLastWriteTime(s.SourceFile).ToString("dd.MM.yyyy HH:mm");
        }
        catch { }
        return "—";
    }

    // Ваши пуски из аналитики (Side = "МОЙ").
    private static List<DebriefLaunch> MyLaunches(DebriefSession s)
    {
        List<DebriefLaunch> list = new List<DebriefLaunch>();
        foreach (DebriefLaunch dl in s.Launches)
            if (dl.Side == "МОЙ") list.Add(dl);
        return list;
    }

    private static string Esc(string s)
    {
        if (s == null) return "";
        return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
    }

    // Краткая сводка для голосового диктора (короткая, чтобы не читать 10 минут).
    public static string BuildSpeechText(DebriefSession s)
    {
        if (s == null) return "";
        List<DebriefLaunch> mine = MyLaunches(s);
        int hits = 0;
        foreach (DebriefLaunch dl in mine) if (dl.Result == "ПОПАДАНИЕ") hits++;
        int deaths = 0;
        foreach (TacticalEvent ev in s.Events) if (ev.Kind == "KIA" && ev.Severity == "CRITICAL") deaths++;

        StringBuilder sb = new StringBuilder();
        sb.Append("Разбор вылета. ");
        if (!string.IsNullOrEmpty(s.Title)) sb.Append("Миссия ").Append(s.Title).Append(". ");
        sb.Append("Сбито вами ").Append(s.PlayerKills).Append(". Потерь ").Append(deaths).Append(". ");
        sb.Append("Пусков ").Append(mine.Count).Append(", попаданий ").Append(hits).Append(". ");
        sb.Append("Угроз по вам ").Append(s.ThreatMissilesCount).Append(".");
        if (s.Mistakes != null && s.Mistakes.Count > 0)
        {
            string adv = s.Mistakes[s.Mistakes.Count - 1].Advice;
            if (!string.IsNullOrEmpty(adv)) { sb.Append(" Совет: ").Append(adv); }
        }
        return sb.ToString();
    }

    // =====================================================================
    // === СКОРБОРД СЕССИИ ==================================================
    // =====================================================================
    private class ScoreboardEntry
    {
        public string Nick = "";
        public string Aircraft = "";
        public double FlightSeconds;
        public int Spawns;
        public int Kills;
        public int Deaths;
    }

    // Ник из строки вида «Z1-7 F/A-26B (shutze)» или «A1-2 T-55 (Rean [3487])».
    private static string ExtractNick(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        string t = s.Trim();
        int open = t.LastIndexOf('(');
        int close = t.LastIndexOf(')');
        if (open >= 0 && close > open)
        {
            string inside = t.Substring(open + 1, close - open - 1).Trim();
            int bracket = inside.IndexOf('[');
            if (bracket > 0) inside = inside.Substring(0, bracket).Trim();
            if (inside.Length > 0) return inside;
        }
        if (t.IndexOf(' ') < 0 && t.IndexOf('/') < 0) return t;
        return "";
    }

    private static List<ScoreboardEntry> BuildScoreboard(DebriefSession s)
    {
        Dictionary<string, ScoreboardEntry> map = new Dictionary<string, ScoreboardEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (DebriefEntity e in s.Entities)
        {
            if (e.Class != "Air" && e.Class != "Chopper") continue;
            string nick = ExtractNick(e.Name ?? "");
            if (nick.Length == 0) continue;
            ScoreboardEntry entry;
            if (!map.TryGetValue(nick, out entry)) { entry = new ScoreboardEntry { Nick = nick }; map[nick] = entry; }
            entry.Spawns++;
            if (entry.Aircraft.Length == 0) entry.Aircraft = NormalizeAircraft(e.Name ?? "");
            if (e.LastTime > e.FirstTime) entry.FlightSeconds += (e.LastTime - e.FirstTime);
        }

        foreach (DebriefLaunch dl in s.Launches)
        {
            if (dl.Result != "ПОПАДАНИЕ") continue;
            string killer = dl.Side == "МОЙ" ? (s.PilotName ?? "") : ExtractNick(dl.Launcher ?? "");
            string victim = ExtractNick(dl.TargetName ?? "");
            if (killer.Length > 0)
            {
                ScoreboardEntry ke;
                if (map.TryGetValue(killer, out ke)) ke.Kills++;
            }
            if (victim.Length > 0)
            {
                ScoreboardEntry ve;
                if (map.TryGetValue(victim, out ve)) ve.Deaths++;
            }
        }

        List<ScoreboardEntry> list = new List<ScoreboardEntry>(map.Values);
        // Второй и третий ключи (ник, борт) доопределяют порядок: раньше при
        // равенстве сбитых/потерь строки шли в порядке перечисления словаря,
        // то есть произвольно (см. DebriefOrder.cs).
        list.Sort(delegate(ScoreboardEntry a, ScoreboardEntry b)
        {
            int c = b.Kills.CompareTo(a.Kills);
            if (c != 0) return c;
            c = a.Deaths.CompareTo(b.Deaths);
            if (c != 0) return c;
            c = DebriefOrder.CmpText(a.Nick, b.Nick);
            if (c != 0) return c;
            return DebriefOrder.CmpText(a.Aircraft, b.Aircraft);
        });
        return list;
    }

    private static string FormatFlight(double sec)
    {
        int total = (int)Math.Round(sec);
        int m = total / 60, ss = total % 60;
        return string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}", m, ss);
    }

    private static string ScoreboardText(DebriefSession s)
    {
        List<ScoreboardEntry> list = BuildScoreboard(s);
        StringBuilder sb = new StringBuilder();
        if (list.Count == 0) { sb.AppendLine("Данных о пилотах нет."); return sb.ToString(); }
        sb.AppendLine(string.Format("  {0,-16} {1,-8} {2,8} {3,6} {4,6} {5,6}", "ПИЛОТ", "БОРТ", "НАЛЁТ", "СБИТО", "ПОТЕРЬ", "K/D"));
        foreach (ScoreboardEntry e in list)
        {
            string kd = e.Deaths > 0 ? (e.Kills / (double)e.Deaths).ToString("F2", CultureInfo.InvariantCulture) : (e.Kills > 0 ? "∞" : "—");
            string ac = string.IsNullOrEmpty(e.Aircraft) ? "—" : e.Aircraft;
            sb.AppendLine(string.Format("  {0,-16} {1,-8} {2,8} {3,6} {4,6} {5,6}",
                e.Nick, ac, FormatFlight(e.FlightSeconds), e.Kills, e.Deaths, kd));
        }
        return sb.ToString();
    }

    private static string ScoreboardHtml(DebriefSession s)
    {
        List<ScoreboardEntry> list = BuildScoreboard(s);
        if (list.Count == 0) return "<div class=\"mut\">Данных о пилотах нет.</div>";
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("<table><tr><th>Пилот</th><th>Борт</th><th>Налёт</th><th>Сбито</th><th>Потерь</th><th>K/D</th></tr>");
        foreach (ScoreboardEntry e in list)
        {
            string kd = e.Deaths > 0 ? (e.Kills / (double)e.Deaths).ToString("F2", CultureInfo.InvariantCulture) : (e.Kills > 0 ? "∞" : "—");
            string ac = string.IsNullOrEmpty(e.Aircraft) ? "—" : Esc(e.Aircraft);
            sb.AppendLine(string.Format("<tr><td>{0}</td><td>{1}</td><td>{2}</td><td class=\"good\">{3}</td><td class=\"bad\">{4}</td><td>{5}</td></tr>",
                Esc(e.Nick), ac, FormatFlight(e.FlightSeconds), e.Kills, e.Deaths, kd));
        }
        sb.AppendLine("</table>");
        return sb.ToString();
    }

    // =====================================================================
    // === КОМАНДЫ И ЭФФЕКТИВНОСТЬ ОРУЖИЯ ===================================
    // =====================================================================
    private static void TeamSummary(DebriefSession s, out int allies, out int enemies, out int allyKills, out int enemyKills, out int allyDeaths, out int enemyDeaths)
    {
        allies = 0; enemies = 0;
        foreach (DebriefEntity e in s.Entities)
        {
            if (e.Class != "Air" && e.Class != "Chopper") continue;
            if (e.Coalition == "Allies") allies++;
            else if (e.Coalition == "Enemies") enemies++;
        }
        int playerDeaths = 0;
        allyDeaths = 0;
        foreach (TacticalEvent ev in s.Events)
        {
            if (ev.Kind != "KIA") continue;
            if (ev.Severity == "CRITICAL") playerDeaths++;
            else allyDeaths++;
        }
        allyKills = s.AlliedKills;
        enemyKills = playerDeaths + allyDeaths;
        enemyDeaths = s.PlayerKills + s.AlliedKills;
    }

    private static string TeamSummaryText(DebriefSession s)
    {
        int a, e, ak, ek, ad, ed;
        TeamSummary(s, out a, out e, out ak, out ek, out ad, out ed);
        StringBuilder sb = new StringBuilder();
        sb.AppendLine(string.Format("  Союзники : {0} бортов | сбито {1} | потеряно {2}", a, ak, ad));
        sb.AppendLine(string.Format("  Противник: {0} бортов | сбито {1} | потеряно {2}", e, ek, ed));
        return sb.ToString();
    }

    private static string TeamSummaryHtml(DebriefSession s)
    {
        int a, e, ak, ek, ad, ed;
        TeamSummary(s, out a, out e, out ak, out ek, out ad, out ed);
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("<div class=\"kpi\">Союзники: " + a + " бортов · сбито <b class=\"good\">" + ak + "</b> · потеряно <b class=\"bad\">" + ad + "</b></div>");
        sb.AppendLine("<div class=\"kpi\">Противник: " + e + " бортов · сбито <b class=\"bad\">" + ek + "</b> · потеряно <b class=\"good\">" + ed + "</b></div>");
        return sb.ToString();
    }

    private static string WeaponSummaryText(DebriefSession s)
    {
        Dictionary<string, int> launches = new Dictionary<string, int>();
        Dictionary<string, int> hits = new Dictionary<string, int>();
        foreach (DebriefLaunch dl in s.Launches)
        {
            if (dl.Side != "МОЙ") continue;
            string w = string.IsNullOrEmpty(dl.MissileName) ? "?" : dl.MissileName;
            int l; launches.TryGetValue(w, out l); launches[w] = l + 1;
            int h; hits.TryGetValue(w, out h);
            if (dl.Result == "ПОПАДАНИЕ") hits[w] = h + 1; else hits[w] = h;
        }
        if (launches.Count == 0) return "Пусков не зафиксировано.\r\n";
        StringBuilder sb = new StringBuilder();
        sb.AppendLine(string.Format("  {0,-10} {1,6} {2,8} {3,9}", "ОРУЖИЕ", "ПУСКИ", "ПОПАД.", "ТОЧНОСТЬ"));
        List<string> keys = new List<string>(launches.Keys);
        keys.Sort(delegate(string x, string y) { return DebriefOrder.CompareCountDesc(x, y, launches[x], launches[y]); });
        foreach (string w in keys)
        {
            int h; hits.TryGetValue(w, out h);
            string acc = launches[w] > 0 ? (h * 100.0 / launches[w]).ToString("F0", CultureInfo.InvariantCulture) + "%" : "—";
            sb.AppendLine(string.Format("  {0,-10} {1,6} {2,8} {3,9}", w, launches[w], h, acc));
        }
        return sb.ToString();
    }

    private static string WeaponSummaryHtml(DebriefSession s)
    {
        Dictionary<string, int> launches = new Dictionary<string, int>();
        Dictionary<string, int> hits = new Dictionary<string, int>();
        foreach (DebriefLaunch dl in s.Launches)
        {
            if (dl.Side != "МОЙ") continue;
            string w = string.IsNullOrEmpty(dl.MissileName) ? "?" : dl.MissileName;
            int l; launches.TryGetValue(w, out l); launches[w] = l + 1;
            int h; hits.TryGetValue(w, out h);
            if (dl.Result == "ПОПАДАНИЕ") hits[w] = h + 1; else hits[w] = h;
        }
        if (launches.Count == 0) return "<div class=\"mut\">Пусков не зафиксировано.</div>";
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("<table><tr><th>Оружие</th><th>Пуски</th><th>Попаданий</th><th>Точность</th></tr>");
        List<string> keys = new List<string>(launches.Keys);
        keys.Sort(delegate(string x, string y) { return DebriefOrder.CompareCountDesc(x, y, launches[x], launches[y]); });
        foreach (string w in keys)
        {
            int h; hits.TryGetValue(w, out h);
            string acc = launches[w] > 0 ? (h * 100.0 / launches[w]).ToString("F0", CultureInfo.InvariantCulture) + "%" : "—";
            sb.AppendLine(string.Format("<tr><td>{0}</td><td>{1}</td><td class=\"good\">{2}</td><td>{3}</td></tr>",
                Esc(w), launches[w], h, acc));
        }
        sb.AppendLine("</table>");
        return sb.ToString();
    }

    private static string KillFeedText(DebriefSession s)
    {
        List<DebriefLaunch> hits = new List<DebriefLaunch>();
        foreach (DebriefLaunch dl in s.Launches) if (dl.Result == "ПОПАДАНИЕ") hits.Add(dl);
        hits.Sort(DebriefOrder.CompareLaunches);
        StringBuilder sb = new StringBuilder();
        if (hits.Count == 0) { sb.AppendLine("Подтверждённых сбитий не зафиксировано."); return sb.ToString(); }
        foreach (DebriefLaunch dl in hits)
        {
            string killer = dl.Side == "МОЙ" ? "ВЫ" : ExtractNick(dl.Launcher ?? "");
            if (killer.Length == 0) killer = "?";
            string victim = ExtractNick(dl.TargetName ?? "");
            if (victim.Length == 0) victim = (dl.TargetName ?? "?");
            sb.AppendLine(string.Format("  {0}  {1,-14} → {2,-14} ({3})", FormatTime(dl.Time), killer, victim, dl.MissileName));
        }
        return sb.ToString();
    }

    private static string KillFeedHtml(DebriefSession s)
    {
        List<DebriefLaunch> hits = new List<DebriefLaunch>();
        foreach (DebriefLaunch dl in s.Launches) if (dl.Result == "ПОПАДАНИЕ") hits.Add(dl);
        hits.Sort(DebriefOrder.CompareLaunches);
        if (hits.Count == 0) return "<div class=\"mut\">Подтверждённых сбитий не зафиксировано.</div>";
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("<table><tr><th>Время</th><th>Кто</th><th>Кого</th><th>Чем</th></tr>");
        foreach (DebriefLaunch dl in hits)
        {
            string killer = dl.Side == "МОЙ" ? "<b class=\"good\">ВЫ</b>" : Esc(ExtractNick(dl.Launcher ?? ""));
            if (killer.Length == 0) killer = "?";
            string victim = Esc(ExtractNick(dl.TargetName ?? ""));
            if (victim.Length == 0) victim = Esc(dl.TargetName ?? "?");
            sb.AppendLine(string.Format("<tr><td>{0}</td><td>{1}</td><td>{2}</td><td>{3}</td></tr>",
                FormatTime(dl.Time), killer, victim, Esc(dl.MissileName)));
        }
        sb.AppendLine("</table>");
        return sb.ToString();
    }

    private static double WarningLead(DebriefSession s, double deathTime)
    {
        double lastWarn = double.MinValue;
        foreach (TacticalEvent ev in s.Events)
        {
            if (ev.Time >= deathTime || ev.Time < deathTime - 60.0) continue;
            if (ev.Kind == "THREAT" || ev.Kind == "RWR") lastWarn = ev.Time;
        }
        return lastWarn <= double.MinValue ? -1.0 : (deathTime - lastWarn);
    }

    private static string AssessmentText(DebriefSession s)
    {
        List<string> good = new List<string>();
        List<string> bad = new List<string>();

        int deaths = 0;
        foreach (TacticalEvent ev in s.Events) if (ev.Kind == "KIA" && ev.Severity == "CRITICAL") deaths++;

        if (s.PlayerKills > 0) good.Add(string.Format("воздушных побед: {0}", s.PlayerKills));
        else bad.Add("нет сбитых целей");

        if (deaths == 0) good.Add("борт уцелел");
        else bad.Add(string.Format("потеря борта: {0}", deaths));

        List<DebriefLaunch> mine = MyLaunches(s);
        if (mine.Count >= 3)
        {
            int hits = 0;
            foreach (DebriefLaunch dl in mine) if (dl.Result == "ПОПАДАНИЕ") hits++;
            double acc = hits * 100.0 / mine.Count;
            if (acc >= 50.0) good.Add(string.Format(CultureInfo.InvariantCulture, "точность пусков {0:F0}%", acc));
            else bad.Add(string.Format(CultureInfo.InvariantCulture, "низкая точность пусков {0:F0}%", acc));
        }

        if (s.PlayerMaxG >= 10.0) bad.Add(string.Format(CultureInfo.InvariantCulture, "критическая перегрузка {0:F1} G", s.PlayerMaxG));
        else if (s.PlayerMaxG >= 5.0) good.Add(string.Format(CultureInfo.InvariantCulture, "уверенное маневрирование ({0:F1} G)", s.PlayerMaxG));

        foreach (TacticalEvent ev in s.Events)
        {
            if (ev.Kind != "KIA" || ev.Severity != "CRITICAL") continue;
            double lead = WarningLead(s, ev.Time);
            if (lead >= 0.0 && lead < 5.0) bad.Add(string.Format(CultureInfo.InvariantCulture, "мало времени на реакцию перед гибелью ({0:F1} с)", lead));
            break;
        }

        foreach (TacticalEvent ev in s.Events)
            if (ev.Kind == "CFIT") { bad.Add("столкновение с землёй (CFIT)"); break; }

        StringBuilder sb = new StringBuilder();
        if (good.Count > 0)
        {
            sb.AppendLine("  Сильные стороны:");
            foreach (string g in good) sb.AppendLine("    ✓ " + g);
        }
        if (bad.Count > 0)
        {
            sb.AppendLine("  Слабые стороны:");
            foreach (string b in bad) sb.AppendLine("    ✗ " + b);
        }
        return sb.ToString();
    }

    private static string AssessmentHtml(DebriefSession s)
    {
        List<string> good = new List<string>();
        List<string> bad = new List<string>();

        int deaths = 0;
        foreach (TacticalEvent ev in s.Events) if (ev.Kind == "KIA" && ev.Severity == "CRITICAL") deaths++;

        if (s.PlayerKills > 0) good.Add(string.Format("воздушных побед: {0}", s.PlayerKills));
        else bad.Add("нет сбитых целей");

        if (deaths == 0) good.Add("борт уцелел");
        else bad.Add(string.Format("потеря борта: {0}", deaths));

        List<DebriefLaunch> mine = MyLaunches(s);
        if (mine.Count >= 3)
        {
            int hits = 0;
            foreach (DebriefLaunch dl in mine) if (dl.Result == "ПОПАДАНИЕ") hits++;
            double acc = hits * 100.0 / mine.Count;
            if (acc >= 50.0) good.Add(string.Format(CultureInfo.InvariantCulture, "точность пусков {0:F0}%", acc));
            else bad.Add(string.Format(CultureInfo.InvariantCulture, "низкая точность пусков {0:F0}%", acc));
        }

        if (s.PlayerMaxG >= 10.0) bad.Add(string.Format(CultureInfo.InvariantCulture, "критическая перегрузка {0:F1} G", s.PlayerMaxG));
        else if (s.PlayerMaxG >= 5.0) good.Add(string.Format(CultureInfo.InvariantCulture, "уверенное маневрирование ({0:F1} G)", s.PlayerMaxG));

        foreach (TacticalEvent ev in s.Events)
        {
            if (ev.Kind != "KIA" || ev.Severity != "CRITICAL") continue;
            double lead = WarningLead(s, ev.Time);
            if (lead >= 0.0 && lead < 5.0) bad.Add(string.Format(CultureInfo.InvariantCulture, "мало времени на реакцию перед гибелью ({0:F1} с)", lead));
            break;
        }

        foreach (TacticalEvent ev in s.Events)
            if (ev.Kind == "CFIT") { bad.Add("столкновение с землёй (CFIT)"); break; }

        StringBuilder sb = new StringBuilder();
        if (good.Count > 0)
        {
            sb.AppendLine("<div class=\"good\">Сильные стороны:</div>");
            foreach (string g in good) sb.AppendLine("<div class=\"mut\">✓ " + Esc(g) + "</div>");
        }
        if (bad.Count > 0)
        {
            sb.AppendLine("<div class=\"bad\">Слабые стороны:</div>");
            foreach (string b in bad) sb.AppendLine("<div class=\"mut\">✗ " + Esc(b) + "</div>");
        }
        return sb.ToString();
    }

    // =====================================================================
    // === ЧТО МЕНЯ УБИЛО (детальный разбор гибели) =========================
    // =====================================================================
    // Игрок, живший в момент t (при респавне сущностей несколько).
    private static DebriefEntity PlayerEntityAt(DebriefSession s, double time)
    {
        DebriefEntity fallback = null;
        double bestLast = double.MinValue;
        foreach (DebriefEntity e in s.Entities)
        {
            if (!e.IsPlayer) continue;
            if (time >= e.FirstTime - 0.5 && time <= e.LastTime + 0.5) return e;
            if (e.LastTime > bestLast) { bestLast = e.LastTime; fallback = e; }
        }
        return fallback;
    }

    // Время предупреждения перед гибелью: последнее СПО/угроза в пределах 60 с до смерти.
    private static string ReactionLine(DebriefSession s, TacticalEvent death)
    {
        double lastWarn = double.MinValue;
        foreach (TacticalEvent ev in s.Events)
        {
            if (ev.Time >= death.Time || ev.Time < death.Time - 60.0) continue;
            if (ev.Kind == "THREAT" || ev.Kind == "RWR") lastWarn = ev.Time;
        }
        if (lastWarn <= double.MinValue) return "";
        return string.Format(CultureInfo.InvariantCulture, "предупреждение за {0:F1} с до гибели", death.Time - lastWarn);
    }

    private static string ThreatSectorsText(DebriefSession s)
    {
        int[] sectors = new int[8];
        string[] names = new string[] { "С", "СВ", "В", "ЮВ", "Ю", "ЮЗ", "З", "СЗ" };
        foreach (TacticalEvent ev in s.Events)
        {
            if (ev.Kind != "THREAT") continue;
            if (Math.Abs(ev.WorldX) < 1.0 && Math.Abs(ev.WorldY) < 1.0) continue;
            DebriefEntity player = PlayerEntityAt(s, ev.Time);
            if (player == null) continue;
            DebriefSample st = player.GetStateAt(ev.Time);
            if (st == null) continue;
            double dx = ev.WorldX - st.X;
            double dy = ev.WorldY - st.Y;
            double bearing = Math.Atan2(dx, dy) * 180.0 / Math.PI;
            if (bearing < 0) bearing += 360.0;
            int idx = ((int)Math.Floor((bearing + 22.5) / 45.0)) % 8;
            sectors[idx]++;
        }
        bool any = false;
        StringBuilder sb = new StringBuilder();
        for (int i = 0; i < 8; i++)
        {
            if (sectors[i] <= 0) continue;
            if (any) sb.Append("  ");
            sb.Append(names[i]).Append(":").Append(sectors[i]);
            any = true;
        }
        if (!any) return "Зафиксированных угроз с координатами нет.\r\n";
        return sb.ToString() + "\r\n";
    }

    private static string ThreatSectorsHtml(DebriefSession s)
    {
        int[] sectors = new int[8];
        string[] names = new string[] { "С", "СВ", "В", "ЮВ", "Ю", "ЮЗ", "З", "СЗ" };
        foreach (TacticalEvent ev in s.Events)
        {
            if (ev.Kind != "THREAT") continue;
            if (Math.Abs(ev.WorldX) < 1.0 && Math.Abs(ev.WorldY) < 1.0) continue;
            DebriefEntity player = PlayerEntityAt(s, ev.Time);
            if (player == null) continue;
            DebriefSample st = player.GetStateAt(ev.Time);
            if (st == null) continue;
            double dx = ev.WorldX - st.X;
            double dy = ev.WorldY - st.Y;
            double bearing = Math.Atan2(dx, dy) * 180.0 / Math.PI;
            if (bearing < 0) bearing += 360.0;
            int idx = ((int)Math.Floor((bearing + 22.5) / 45.0)) % 8;
            sectors[idx]++;
        }
        StringBuilder sb = new StringBuilder();
        for (int i = 0; i < 8; i++)
        {
            if (sectors[i] <= 0) continue;
            sb.Append("<span class=\"kpi\">").Append(names[i]).Append(" <b class=\"warn\">").Append(sectors[i]).Append("</b></span>");
        }
        if (sb.Length == 0) return "<div class=\"mut\">Зафиксированных угроз с координатами нет.</div>";
        return sb.ToString();
    }

    private static string KillCamText(DebriefSession s)
    {
        StringBuilder sb = new StringBuilder();
        List<TacticalEvent> deaths = new List<TacticalEvent>();
        foreach (TacticalEvent ev in s.Events)
            if (ev.Kind == "KIA" && ev.Severity == "CRITICAL") deaths.Add(ev);
        if (deaths.Count == 0) { sb.AppendLine("Потерь борта не зафиксировано."); return sb.ToString(); }

        string me = s.PilotName ?? "";

        foreach (TacticalEvent death in deaths)
        {
            sb.AppendLine(FormatTime(death.Time) + "  " + death.Title);
            foreach (DebriefLaunch dl in s.Launches)
            {
                if (dl.Result != "ПОПАДАНИЕ") continue;
                string v = ExtractNick(dl.TargetName ?? "");
                if (v.Length == 0 || !v.Equals(me, StringComparison.OrdinalIgnoreCase)) continue;
                double hitT = dl.Time + dl.FlightTime;
                if (Math.Abs(hitT - death.Time) > 3.0) continue;
                string killer = ExtractNick(dl.Launcher ?? "");
                if (killer.Length == 0) killer = "?";
                string dist = double.IsNaN(dl.LaunchDist) ? "" : string.Format(CultureInfo.InvariantCulture, " (дистанция пуска {0:F0} м)", dl.LaunchDist);
                // InvariantCulture обязательна: без неё на русской локали здесь выходило
                // «полёт 13,1 с», а в соседней строке «предупреждение за 13.1 с» — один
                // и тот же отчёт различался на разных машинах одной запятой.
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "      пуск {0}: {1} от {2}, полёт {3:F1} с{4}",
                    FormatTime(dl.Time), dl.MissileName, killer, dl.FlightTime, dist));
            }
            string react = ReactionLine(s, death);
            if (react.Length > 0) sb.AppendLine("      " + react);
            DebriefEntity player = PlayerEntityAt(s, death.Time);
            if (player != null)
            {
                DebriefSample st = player.GetStateAt(death.Time);
                if (st != null)
                    sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "      в момент гибели: {0:F0} км/ч, высота {1:F0} м", st.Speed * 3.6, st.Alt));
            }
            if (!string.IsNullOrEmpty(death.Advice)) sb.AppendLine("      Совет: " + death.Advice);
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static string KillCamHtml(DebriefSession s)
    {
        StringBuilder sb = new StringBuilder();
        List<TacticalEvent> deaths = new List<TacticalEvent>();
        foreach (TacticalEvent ev in s.Events)
            if (ev.Kind == "KIA" && ev.Severity == "CRITICAL") deaths.Add(ev);
        if (deaths.Count == 0) { sb.AppendLine("<div class=\"mut\">Потерь борта не зафиксировано.</div>"); return sb.ToString(); }

        string me = s.PilotName ?? "";

        foreach (TacticalEvent death in deaths)
        {
            sb.AppendLine("<div class=\"bad\">" + FormatTime(death.Time) + "  " + Esc(death.Title) + "</div>");
            foreach (DebriefLaunch dl in s.Launches)
            {
                if (dl.Result != "ПОПАДАНИЕ") continue;
                string v = ExtractNick(dl.TargetName ?? "");
                if (v.Length == 0 || !v.Equals(me, StringComparison.OrdinalIgnoreCase)) continue;
                double hitT = dl.Time + dl.FlightTime;
                if (Math.Abs(hitT - death.Time) > 3.0) continue;
                string killer = ExtractNick(dl.Launcher ?? "");
                if (killer.Length == 0) killer = "?";
                string dist = double.IsNaN(dl.LaunchDist) ? "" : string.Format(CultureInfo.InvariantCulture, " (дистанция пуска {0:F0} м)", dl.LaunchDist);
                // InvariantCulture обязателен: без него на русской локали время полёта
                // выходило с запятой (13,1) рядом с точкой в соседних строках (13.1).
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "<div class=\"mut\">&nbsp;&nbsp;пуск {0}: {1} от {2}, полёт {3:F1} с{4}</div>",
                    FormatTime(dl.Time), Esc(dl.MissileName), Esc(killer), dl.FlightTime, dist));
            }
            {
                string react = ReactionLine(s, death);
                if (react.Length > 0)
                    sb.AppendLine("<div class=\"mut\">&nbsp;&nbsp;" + Esc(react) + "</div>");
            }
            DebriefEntity player = PlayerEntityAt(s, death.Time);
            if (player != null)
            {
                DebriefSample st = player.GetStateAt(death.Time);
                if (st != null)
                    sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "<div class=\"mut\">&nbsp;&nbsp;в момент гибели: {0:F0} км/ч, высота {1:F0} м</div>", st.Speed * 3.6, st.Alt));
            }
            if (!string.IsNullOrEmpty(death.Advice)) sb.AppendLine("<div class=\"mut\">&nbsp;&nbsp;Совет: " + Esc(death.Advice) + "</div>");
        }
        return sb.ToString();
    }

    public static string BuildText(DebriefSession s)
    {
        if (s == null) return "Сессия не загружена.";
        StringBuilder sb = new StringBuilder();

        string aircraft = PlayerAircraft(s);
        List<DebriefLaunch> mine = MyLaunches(s);
        int myHits = 0, myMisses = 0;
        foreach (DebriefLaunch dl in mine)
            if (dl.Result == "ПОПАДАНИЕ") myHits++; else myMisses++;

        int myDeaths = 0, allyLosses = 0, teamKills = 0;
        foreach (TacticalEvent ev in s.Events)
        {
            if (ev.Kind == "KIA" && ev.Severity == "CRITICAL") myDeaths++;
            else if (ev.Kind == "KIA") allyLosses++;
            else if (ev.Kind == "KILL") teamKills++;
        }

        sb.AppendLine("══════════════ ТАКТИЧЕСКИЙ РАЗБОР ВЫЛЕТА ══════════════");
        sb.AppendLine("Миссия    : " + (string.IsNullOrEmpty(s.Title) ? "—" : s.Title));
        sb.AppendLine("Карта     : " + (string.IsNullOrEmpty(s.MapTitle) ? "—" : s.MapTitle));
        sb.AppendLine("Пилот     : " + (string.IsNullOrEmpty(s.PilotName) ? "—" : s.PilotName));
        sb.AppendLine("Борт      : " + (aircraft.Length == 0 ? "—" : aircraft));
        sb.AppendLine("Дата      : " + ReplayDate(s));
        // Погода — из файла сценария: в повторе её нет, при отсутствии сценария
        // строка честно говорит «нет данных», а не печатает нулевой ветер.
        sb.AppendLine("Погода    : " + WeatherText.ReportLine(s));
        sb.AppendLine("Налёт     : " + FormatTime(s.Duration) + "  (" + s.Duration.ToString("F0", CultureInfo.InvariantCulture) + " с)");
        sb.AppendLine();

        sb.AppendLine("── БОЕВОЙ ИТОГ ──");
        sb.AppendLine(string.Format("Сбито вами        : {0}", s.PlayerKills));
        sb.AppendLine(string.Format("Сбито командой    : {0}", s.AlliedKills));
        sb.AppendLine(string.Format("Ваши пуски        : {0}", mine.Count));
        sb.AppendLine(string.Format("  из них попаданий: {0}", myHits));
        sb.AppendLine(string.Format("  из них промахов : {0}", myMisses));
        sb.AppendLine(string.Format("Потерь борта      : {0}", myDeaths));
        sb.AppendLine(string.Format("Потерь союзников  : {0}", allyLosses));
        sb.AppendLine(string.Format("Угроз по вам      : {0}", s.ThreatMissilesCount));
        sb.AppendLine(string.Format("Облучений СПО     : {0}", s.RwrSpikesCount));
        sb.AppendLine();

        sb.AppendLine("── СКОРБОРД ──");
        sb.Append(ScoreboardText(s));
        sb.AppendLine();

        sb.AppendLine("── КОМАНДЫ ──");
        sb.Append(TeamSummaryText(s));
        sb.AppendLine();

        sb.AppendLine("── ПОКАЗАТЕЛИ ПОЛЁТА ──");
        if (s.PlayerMaxG > 0) sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "Макс. перегрузка   : {0:F1} G", s.PlayerMaxG));
        if (s.PlayerMaxSpeed > 0) sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "Макс. скорость     : {0:F0} км/ч", s.PlayerMaxSpeed * 3.6));
        if (s.PlayerMinAlt < 100000) sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "Мин. высота        : {0:F0} м", s.PlayerMinAlt));
        sb.AppendLine();

        // Что меня убило
        sb.AppendLine("── ЧТО МЕНЯ УБИЛО ──");
        sb.Append(KillCamText(s));
        sb.AppendLine();

        // Ваши пуски
        sb.AppendLine("── ВАШИ ПУСКИ ──");
        if (mine.Count == 0)
            sb.AppendLine("Пусков не зафиксировано.");
        else
        {
            foreach (DebriefLaunch dl in mine)
            {
                string tgt = string.IsNullOrEmpty(dl.TargetName) ? "—" : dl.TargetName;
                string dist = double.IsNaN(dl.LaunchDist) ? "" : string.Format(CultureInfo.InvariantCulture, "  ({0:F0} м)", dl.LaunchDist);
                sb.AppendLine(string.Format("{0}  {1,-10} {2,-9} → {3}{4}",
                    FormatTime(dl.Time), dl.MissileName, dl.Result, tgt, dist));
            }
        }
        sb.AppendLine();

        sb.AppendLine("── ЭФФЕКТИВНОСТЬ ОРУЖИЯ ──");
        sb.Append(WeaponSummaryText(s));
        sb.AppendLine();

        sb.AppendLine("── ХРОНОЛОГИЯ СБИТИЙ ──");
        sb.Append(KillFeedText(s));
        sb.AppendLine();

        // Угрозы по вам
        sb.AppendLine("── УГРОЗЫ ПО ВАМ ──");
        bool anyThreat = false;
        foreach (TacticalEvent ev in s.Events)
        {
            if (ev.Kind != "THREAT" && ev.Kind != "RWR") continue;
            anyThreat = true;
            string mark = ev.Kind == "THREAT" ? "⚠" : "▸";
            sb.AppendLine(string.Format("{0} {1} {2}", FormatTime(ev.Time), mark, ev.Title));
            if (!string.IsNullOrEmpty(ev.Description)) sb.AppendLine("      " + ev.Description);
        }
        if (!anyThreat) sb.AppendLine("Зафиксированных угроз нет.");
        sb.AppendLine();

        // Ошибки и советы
        sb.AppendLine("── ОШИБКИ И РЕКОМЕНДАЦИИ ──");
        if (s.Mistakes != null && s.Mistakes.Count > 0)
        {
            foreach (TacticalEvent ev in s.Mistakes)
            {
                sb.AppendLine(string.Format("{0} {1}", FormatTime(ev.Time), ev.Title));
                if (!string.IsNullOrEmpty(ev.Advice)) sb.AppendLine("      Совет: " + ev.Advice);
            }
        }
        else
        {
            sb.AppendLine("Грубых ошибок не выявлено.");
        }
        sb.AppendLine();

        sb.AppendLine("── АНАЛИЗ ВЫЛЕТА ──");
        sb.Append(AssessmentText(s));
        sb.AppendLine();

        // Повреждения
        sb.AppendLine("── ПОВРЕЖДЕНИЯ БОРТА ──");
        bool anyDmg = false;
        foreach (TacticalEvent ev in s.Events)
        {
            if (ev.Kind != "DAMAGE") continue;
            anyDmg = true;
            sb.AppendLine(string.Format("{0} {1}", FormatTime(ev.Time), ev.Title));
        }
        if (!anyDmg) sb.AppendLine("Повреждений не зафиксировано.");
        sb.AppendLine();

        sb.AppendLine("═══════════════════════════════════════════════════");
        return sb.ToString();
    }

    public static string BuildHtml(DebriefSession s)
    {
        if (s == null) return "<html><body>Сессия не загружена.</body></html>";
        StringBuilder sb = new StringBuilder();

        string aircraft = PlayerAircraft(s);
        List<DebriefLaunch> mine = MyLaunches(s);
        int myHits = 0, myMisses = 0;
        foreach (DebriefLaunch dl in mine)
            if (dl.Result == "ПОПАДАНИЕ") myHits++; else myMisses++;

        int myDeaths = 0, allyLosses = 0;
        foreach (TacticalEvent ev in s.Events)
        {
            if (ev.Kind == "KIA" && ev.Severity == "CRITICAL") myDeaths++;
            else if (ev.Kind == "KIA") allyLosses++;
        }

        sb.AppendLine("<!DOCTYPE html><html><head><meta charset=\"utf-8\">");
        sb.AppendLine("<title>Тактический разбор — " + Esc(s.Title) + "</title>");
        sb.AppendLine("<style>");
        sb.AppendLine("body{background:#10151a;color:#d7e2dc;font-family:Consolas,'Courier New',monospace;font-size:13px;margin:0;padding:24px;}");
        sb.AppendLine("h1{color:#0ff;font-size:20px;margin:0 0 4px 0;}");
        sb.AppendLine("h2{color:#ffd000;font-size:15px;border-bottom:1px solid #2a3a34;padding-bottom:4px;margin:22px 0 8px 0;}");
        sb.AppendLine(".meta{color:#8fa39a;margin:2px 0;}");
        sb.AppendLine(".good{color:#6fe8a6;}.bad{color:#ff6b6b;}.warn{color:#ffb347;}.mut{color:#9fb8ad;}");
        sb.AppendLine("table{border-collapse:collapse;width:100%;margin:6px 0;}");
        sb.AppendLine("td,th{padding:3px 8px;text-align:left;vertical-align:top;}");
        sb.AppendLine("th{color:#8fa39a;font-weight:normal;}");
        sb.AppendLine("tr:nth-child(even){background:#141c20;}");
        sb.AppendLine(".kpi{display:inline-block;min-width:150px;margin:3px 10px 3px 0;}");
        sb.AppendLine(".kpi b{color:#e8fff2;font-size:18px;}");
        sb.AppendLine("</style></head><body>");

        sb.AppendLine("<h1>ТАКТИЧЕСКИЙ РАЗБОР ВЫЛЕТА</h1>");
        sb.AppendLine("<div class=\"meta\">Миссия: <b>" + Esc(s.Title ?? "—") + "</b></div>");
        sb.AppendLine("<div class=\"meta\">Карта: " + Esc(s.MapTitle ?? "—") + " &nbsp;·&nbsp; Пилот: " + Esc(s.PilotName ?? "—") + " &nbsp;·&nbsp; Борт: " + Esc(aircraft) + "</div>");
        sb.AppendLine("<div class=\"meta\">Дата: " + ReplayDate(s) + " &nbsp;·&nbsp; Налёт: " + FormatTime(s.Duration) + "</div>");
        sb.AppendLine("<div class=\"meta\">Погода: " + Esc(WeatherText.ReportLine(s)) + "</div>");

        sb.AppendLine("<h2>БОЕВОЙ ИТОГ</h2>");
        sb.AppendLine("<div><span class=\"kpi\">Сбито вами <b class=\"good\">" + s.PlayerKills + "</b></span>");
        sb.AppendLine("<span class=\"kpi\">Сбито командой <b>" + s.AlliedKills + "</b></span>");
        sb.AppendLine("<span class=\"kpi\">Ваши пуски <b>" + mine.Count + "</b></span>");
        sb.AppendLine("<span class=\"kpi\">Попаданий <b class=\"good\">" + myHits + "</b></span>");
        sb.AppendLine("<span class=\"kpi\">Промахов <b class=\"mut\">" + myMisses + "</b></span>");
        sb.AppendLine("<span class=\"kpi\">Потерь борта <b class=\"bad\">" + myDeaths + "</b></span>");
        sb.AppendLine("<span class=\"kpi\">Угроз по вам <b class=\"warn\">" + s.ThreatMissilesCount + "</b></span></div>");

        sb.AppendLine("<h2>СКОРБОРД</h2>");
        sb.Append(ScoreboardHtml(s));

        sb.AppendLine("<h2>КОМАНДЫ</h2>");
        sb.Append(TeamSummaryHtml(s));

        if (s.PlayerMaxG > 0 || s.PlayerMaxSpeed > 0 || s.PlayerMinAlt < 100000)
        {
            sb.AppendLine("<h2>ПОКАЗАТЕЛИ ПОЛЁТА</h2><div>");
            if (s.PlayerMaxG > 0) sb.AppendLine("<span class=\"kpi\">Перегрузка <b>" + s.PlayerMaxG.ToString("F1", CultureInfo.InvariantCulture) + " G</b></span>");
            if (s.PlayerMaxSpeed > 0) sb.AppendLine("<span class=\"kpi\">Скорость <b>" + (s.PlayerMaxSpeed * 3.6).ToString("F0", CultureInfo.InvariantCulture) + " км/ч</b></span>");
            if (s.PlayerMinAlt < 100000) sb.AppendLine("<span class=\"kpi\">Мин. высота <b>" + s.PlayerMinAlt.ToString("F0", CultureInfo.InvariantCulture) + " м</b></span>");
            sb.AppendLine("</div>");
        }

        sb.AppendLine("<h2>ЧТО МЕНЯ УБИЛО</h2>");
        sb.Append(KillCamHtml(s));

        sb.AppendLine("<h2>ВАШИ ПУСКИ</h2>");
        if (mine.Count == 0) sb.AppendLine("<div class=\"mut\">Пусков не зафиксировано.</div>");
        else
        {
            sb.AppendLine("<table><tr><th>Время</th><th>Ракета</th><th>Результат</th><th>Цель</th><th>Дистанция</th></tr>");
            foreach (DebriefLaunch dl in mine)
            {
                string res = dl.Result == "ПОПАДАНИЕ" ? "<span class=\"good\">ПОПАДАНИЕ</span>" : "<span class=\"mut\">ПРОМАХ</span>";
                string dist = double.IsNaN(dl.LaunchDist) ? "—" : string.Format(CultureInfo.InvariantCulture, "{0:F0} м", dl.LaunchDist);
                sb.AppendLine(string.Format("<tr><td>{0}</td><td>{1}</td><td>{2}</td><td>{3}</td><td>{4}</td></tr>",
                    FormatTime(dl.Time), Esc(dl.MissileName), res, Esc(dl.TargetName ?? "—"), dist));
            }
            sb.AppendLine("</table>");
        }

        sb.AppendLine("<h2>ЭФФЕКТИВНОСТЬ ОРУЖИЯ</h2>");
        sb.Append(WeaponSummaryHtml(s));

        sb.AppendLine("<h2>ХРОНОЛОГИЯ СБИТИЙ</h2>");
        sb.Append(KillFeedHtml(s));

        sb.AppendLine("<h2>УГРОЗЫ ПО ВАМ</h2>");
        bool anyThreat = false;
        foreach (TacticalEvent ev in s.Events)
        {
            if (ev.Kind != "THREAT" && ev.Kind != "RWR") continue;
            anyThreat = true;
            string cls = ev.Kind == "THREAT" ? "warn" : "mut";
            sb.AppendLine(string.Format("<div><span class=\"{0}\">{1}</span> {2}</div>", cls, FormatTime(ev.Time), Esc(ev.Title)));
            if (!string.IsNullOrEmpty(ev.Description)) sb.AppendLine("<div class=\"mut\">" + Esc(ev.Description) + "</div>");
        }
        if (!anyThreat) sb.AppendLine("<div class=\"mut\">Зафиксированных угроз нет.</div>");

        sb.AppendLine("<h2>ОШИБКИ И РЕКОМЕНДАЦИИ</h2>");
        if (s.Mistakes != null && s.Mistakes.Count > 0)
        {
            foreach (TacticalEvent ev in s.Mistakes)
            {
                sb.AppendLine(string.Format("<div><span class=\"bad\">{0}</span> {1}</div>", FormatTime(ev.Time), Esc(ev.Title)));
                if (!string.IsNullOrEmpty(ev.Advice)) sb.AppendLine("<div class=\"mut\">Совет: " + Esc(ev.Advice) + "</div>");
            }
        }
        else sb.AppendLine("<div class=\"mut\">Грубых ошибок не выявлено.</div>");

        sb.AppendLine("<h2>АНАЛИЗ ВЫЛЕТА</h2>");
        sb.Append(AssessmentHtml(s));

        sb.AppendLine("</body></html>");
        return sb.ToString();
    }
}
