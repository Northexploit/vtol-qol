using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

// =========================================================================
// === ЭКСПОРТ В TACVIEW ACMI ===============================================
// Превращает загруженный повтор (.vtr/.vtolrep) в файл .acmi, который
// открывается в Tacview. Мировые координаты (метры) пересчитываются в
// градусы вокруг условного начала (относительная геометрия сохраняется,
// карта подложки не совпадает — это нормально для локальных координат).
// =========================================================================
public static class AcmiExporter
{
    private const double MetersPerDegree = 111320.0;

    public static string BuildAcmi(DebriefSession s)
    {
        if (s == null || s.Entities == null || s.Entities.Count == 0) return "";

        StringBuilder sb = new StringBuilder(1024 * 1024);

        string refTime = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        try
        {
            if (!string.IsNullOrEmpty(s.SourceFile) && File.Exists(s.SourceFile))
                refTime = File.GetLastWriteTimeUtc(s.SourceFile).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        }
        catch { }

        sb.AppendLine("FileType=text/acmi/tacview");
        sb.AppendLine("FileVersion=2.1");
        sb.AppendLine("0,ReferenceTime=" + refTime);
        sb.AppendLine("0,Author=VTOL QoL");
        if (!string.IsNullOrEmpty(s.Title))
            sb.AppendLine("0,Title=" + Esc(s.Title));
        if (!string.IsNullOrEmpty(s.PilotName))
            sb.AppendLine("0,Briefing=Pilot " + Esc(s.PilotName));
        sb.AppendLine();

        // Стабильные числовые ID объектов (Tacview требует уникальные целые).
        Dictionary<DebriefEntity, int> entityToId = new Dictionary<DebriefEntity, int>();
        List<DebriefEntity> ents = new List<DebriefEntity>();
        int nextId = 1000;
        foreach (DebriefEntity e in s.Entities)
        {
            if (e.Track == null || e.Track.Count == 0) continue;
            entityToId[e] = nextId++;
            ents.Add(e);
        }
        if (ents.Count == 0) return "";

        // Объединяем все сэмплы в единый временной поток.
        List<KeyValuePair<double, DebriefEntity>> all = new List<KeyValuePair<double, DebriefEntity>>();
        foreach (DebriefEntity e in ents)
            foreach (DebriefSample smp in e.Track)
                all.Add(new KeyValuePair<double, DebriefEntity>(smp.Time, e));
        // Порядок в потоке — время, затем Id борта (компаратор в DebriefOrder):
        // у всех бортов общий шаг дискретизации, поэтому на каждом таймстемпе раньше
        // порядок задавал нестабильный List.Sort, и два прогона из одних исходников
        // давали ACMI с разным порядком строк внутри одного кадра.
        all.Sort(DebriefOrder.CompareTrackSamples);

        HashSet<DebriefEntity> defined = new HashSet<DebriefEntity>();
        double lastTime = double.MinValue;

        foreach (KeyValuePair<double, DebriefEntity> kv in all)
        {
            DebriefEntity e = kv.Value;
            DebriefSample smp = e.GetStateAt(kv.Key);
            if (smp == null) continue;

            if (kv.Key != lastTime)
            {
                sb.Append("#").AppendLine(F2(kv.Key));
                lastTime = kv.Key;
            }

            double lon = smp.X / MetersPerDegree;
            double lat = smp.Y / MetersPerDegree;

            sb.Append(entityToId[e]).Append(",T=")
              .Append(F6(lon)).Append('|')
              .Append(F6(lat)).Append('|')
              .Append(F1(smp.Alt)).Append('|')
              .Append(F1(smp.Roll)).Append('|')
              .Append(F1(smp.Pitch)).Append('|')
              .Append(F1(smp.Heading));

            if (!defined.Contains(e))
            {
                defined.Add(e);
                sb.Append(",Name=").Append(Esc(e.Name));
                sb.Append(",Color=").Append(ColorOf(e));
                sb.Append(",Coalition=").Append(CoalitionOf(e));
                sb.Append(",Type=").Append(TypeOf(e));
                // Пилот у ракет не нужен (это имя носителя или мусор), только у бортов.
                bool isAir = e.Class == "Air" || e.Class == "Chopper";
                if (isAir && !string.IsNullOrEmpty(e.Pilot) && !e.Pilot.StartsWith("MY_MISSILE:"))
                    sb.Append(",Pilot=").Append(Esc(e.Pilot));
            }
            sb.AppendLine();
        }

        return sb.ToString();
    }

    // Возвращает false, если в сессии нет 3D-треков (лог-формат .vtolrep):
    // вызывающая сторона должна сообщить об этом, а не молчать.
    public static bool Export(DebriefSession s, string outPath)
    {
        string text = BuildAcmi(s);
        if (string.IsNullOrEmpty(text)) return false;
        File.WriteAllText(outPath, text, new UTF8Encoding(false));
        return true;
    }

    private static string CoalitionOf(DebriefEntity e)
    {
        string c = e.Coalition ?? "";
        if (c == "Allies" || c == "Enemies") return c;
        return "Neutral";
    }

    private static string ColorOf(DebriefEntity e)
    {
        if (e.IsPlayer) return "Cyan";
        if (e.Type == "Missile") return "Yellow";
        if (e.Coalition == "Enemies") return "Red";
        if (e.Coalition == "Allies") return "Blue";
        return "Gray";
    }

    private static string TypeOf(DebriefEntity e)
    {
        string t = e.Type ?? "";
        string c = e.Class ?? "";
        if (t == "Missile" || c == "Missile") return "Weapon+Missile";
        if (c == "Sea" || t == "Sea") return "Sea+Ships";
        if (c == "Chopper") return "Air+Rotorcraft";
        if (t == "Ground" || c == "Ground") return "Ground+Static";
        if (t == "Base") return "Ground+Static";
        return "Air+FixedWing";
    }

    private static string Esc(string v)
    {
        if (v == null) return "";
        return v.Replace(',', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();
    }

    private static string F1(double v) { return v.ToString("0.0", CultureInfo.InvariantCulture); }
    private static string F2(double v) { return v.ToString("0.00", CultureInfo.InvariantCulture); }
    private static string F6(double v) { return v.ToString("0.0000000", CultureInfo.InvariantCulture); }
}