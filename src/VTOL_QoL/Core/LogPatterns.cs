using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;


// =========================================================================
// === ПАТТЕРНЫ РАСПОЗНАВАНИЯ ЛОГА (log_patterns.ini) =====================
// =========================================================================
public class LogPatterns
{
    public Dictionary<string, List<string>> Aircraft = new Dictionary<string, List<string>>();
    public List<string> CallsignPatterns = new List<string>();
    public List<string> KillTemplates = new List<string>();
    public List<string> EjectTemplates = new List<string>();
    public List<string> DiagnosticKeywords = new List<string>();

    public static string GetPath()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VTOL_QoL");
        try { Directory.CreateDirectory(dir); } catch { }
        return Path.Combine(dir, "log_patterns.ini");
    }

    // Версия формата шаблонов. Если в файле версии нет/она старее — файл перезаписывается
    // актуальными дефолтами (со бэкапом), иначе старая копия с нерабочими шаблонами
    // (${NICK}$ и "was killed by") молча ломает распознавание смертей/киллов.
    // Version=3: из дефолта убраны секции [Kill] и [Callsign] — они парсились, но ни
    // один потребитель их не читал (сбития распознаются жёсткими регэкспами в GameTracker,
    // позывной берётся из строки слота). Файл при этом обещал настройку, которая ни на что
    // не влияла; при подъёме версии он перезаписывается, старая копия уходит в «.old».
    public const int PatternsVersion = 3;

    public void LoadOrCreateDefault()
    {
        string filePath = GetPath();
        bool needWrite = !File.Exists(filePath);
        if (!needWrite)
        {
            try
            {
                string head = File.ReadAllText(filePath, Encoding.UTF8);
                int at = head.IndexOf("Version=", StringComparison.Ordinal);
                int ver = -1;
                if (at >= 0)
                {
                    int eol = head.IndexOfAny(new char[] { '\r', '\n' }, at);
                    string num = head.Substring(at + 8, (eol < 0 ? head.Length : eol) - at - 8).Trim();
                    int.TryParse(num, out ver);
                }
                if (ver < PatternsVersion) needWrite = true;
            }
            catch { }
        }

        if (needWrite)
        {
            try
            {
                if (File.Exists(filePath))
                {
                    try { File.Copy(filePath, filePath + ".old", true); } catch { }
                }
                File.WriteAllText(filePath, DefaultContent(), Encoding.UTF8);
            }
            catch { }
        }

        try { Parse(File.ReadAllLines(filePath, Encoding.UTF8)); }
        catch { ParseDefaultFallback(); }
        // Проверяем только рабочие секции. Раньше условие включало KillTemplates, и файл
        // без [Kill] вызывал повторный разбор ДЕФОЛТОВ поверх пользовательского файла —
        // в том числе затирал свои же шаблоны [Eject] (Parse теперь очищает коллекции).
        if (EjectTemplates.Count == 0) ParseDefaultFallback();
    }

    private void ParseDefaultFallback()
    {
        Parse(DefaultContent().Replace("\r\n", "\n").Split('\n'));
    }

    private string DefaultContent()
    {
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("; Паттерны распознавания строк Player.log. Можно редактировать вручную.");
        sb.AppendLine("; Используйте {NICK} как заполнитель позывного пилота.");
        sb.AppendLine("; Рабочие секции: [Aircraft:<борт>], [Eject], [Diagnostics].");
        sb.AppendLine("; Секции [Kill] и [Callsign] убраны: сбития и позывной определяются");
        sb.AppendLine("; автоматически по строкам лога, шаблоны этих секций ни на что не влияли.");
        sb.AppendLine("; Version=3");
        sb.AppendLine("[Aircraft:FA-26B]");
        sb.AppendLine("Pattern=FA-26B|FA26B|F/A-26B|F/A26B");
        sb.AppendLine("[Aircraft:F-45A]");
        sb.AppendLine("Pattern=F-45A|F45A");
        sb.AppendLine("[Aircraft:AV-42C]");
        sb.AppendLine("Pattern=AV-42C|AV42C|VTOL4");
        sb.AppendLine("[Aircraft:AH-94]");
        sb.AppendLine("Pattern=AH-94|AH94");
        sb.AppendLine("[Aircraft:T-55]");
        sb.AppendLine("Pattern=T-55|T55");
        sb.AppendLine("[Aircraft:EF-24G]");
        sb.AppendLine("Pattern=EF-24G|EF24G");
        sb.AppendLine("[Eject]");
        // Игра пишет: "FlightLogger: F/A-26B (shutze) was killed." и "... (shutze) ejected"
        sb.AppendLine(@"Pattern1=\({NICK}\)\s+ejected");
        sb.AppendLine(@"Pattern2=\({NICK}\)\s+was killed");
        sb.AppendLine(@"Pattern3=\b{NICK}\s+ejected");
        sb.AppendLine(@"Pattern4=\b{NICK}\s+was killed");
        sb.AppendLine("[Diagnostics]");
        sb.AppendLine("Keyword1=spawn");
        sb.AppendLine("Keyword2=vehicle");
        sb.AppendLine("Keyword3=callsign");
        sb.AppendLine("Keyword4=ejected");
        sb.AppendLine("Keyword5=killed");
        return sb.ToString();
    }

    private void Parse(string[] lines)
    {
        // Разбор всегда начинается с чистого листа. Раньше коллекции только дополнялись,
        // и повторный разбор (ParseDefaultFallback после неполного ini) дублировал
        // шаблоны — каждый лишний раз по файлу лога.
        Aircraft.Clear();
        CallsignPatterns.Clear();
        KillTemplates.Clear();
        EjectTemplates.Clear();
        DiagnosticKeywords.Clear();

        string section = "";
        foreach (string raw in lines)
        {
            string l = raw.Trim();
            if (l.Length == 0 || l.StartsWith(";")) continue;
            if (l.StartsWith("[") && l.EndsWith("]"))
            {
                section = l.Substring(1, l.Length - 2);
                continue;
            }
            int idx = l.IndexOf('=');
            if (idx < 0) continue;
            string val = l.Substring(idx + 1).Trim();
            if (section.StartsWith("Aircraft:"))
            {
                string plane = section.Substring("Aircraft:".Length);
                string[] alts = val.Split('|');
                List<string> list;
                if (!Aircraft.TryGetValue(plane, out list)) { list = new List<string>(); Aircraft[plane] = list; }
                list.AddRange(alts);
            }
            // Секции ниже — наследие старых версий ini: они разбираются, чтобы чужой
            // файл не считался битым, но потребителей у этих коллекций нет (в дефолтном
            // файле секций больше нет, см. PatternsVersion=3).
            else if (section == "Callsign") CallsignPatterns.Add(val);
            else if (section == "Kill") KillTemplates.Add(NormalizeTemplate(val));
            else if (section == "Eject") EjectTemplates.Add(NormalizeTemplate(val));
            else if (section == "Diagnostics") DiagnosticKeywords.Add(val);
        }
    }

    // В старых ini использовалась запись "${NICK}$" — после подстановки ника получался
    // регэксп вида "$shutze$", где "$" работает как якорь конца строки, поэтому шаблон
    // не совпадал НИКОГДА. Приводим к нормальному виду.
    private static string NormalizeTemplate(string tpl)
    {
        if (string.IsNullOrEmpty(tpl)) return tpl;
        string t = tpl.Replace("${NICK}$", "{NICK}");
        t = t.Replace("\\${NICK}\\$", "{NICK}");
        return t;
    }

    public string NormalizeAircraft(string raw)
    {
        foreach (KeyValuePair<string, List<string>> kv in Aircraft)
            foreach (string alt in kv.Value)
                if (string.Equals(raw, alt, StringComparison.OrdinalIgnoreCase)) return kv.Key;
        return raw;
    }

    public string BuildAircraftRegex()
    {
        List<string> allAlts = new List<string>();
        foreach (KeyValuePair<string, List<string>> kv in Aircraft) allAlts.AddRange(kv.Value);
        for (int i = 0; i < allAlts.Count; i++) allAlts[i] = Regex.Escape(allAlts[i]);
        return "(" + string.Join("|", allAlts.ToArray()) + ")";
    }
}

