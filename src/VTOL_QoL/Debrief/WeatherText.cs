using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;


// =========================================================================
// === ТЕКСТЫ ПОГОДЫ (общие для карты, сводки и отчёта) ====================
// =========================================================================
// Погода вылета берётся из файла сценария (DebriefEngine.ParseScenarioWeather),
// а показывается в трёх местах: метеоплашка на 2D-карте, строка сводки в правой
// панели дебрифинга и шапка текстового/HTML-отчёта. Форматирование собрано
// здесь, чтобы «159° (ЮЮВ) · 1,6 м/с» не расходилось по трём реализациям.
//
// ПРИНЦИП: показываем только то, что реально записано в сценарии. Встроенный
// пресет погоды игра пишет в файл одним числовым id, БЕЗ названия, поэтому по
// нему не угадывается «ясно/гроза»: неверная подпись хуже её отсутствия.
// Название показывается, только если сценарий задал пресет сам (тогда в файле
// есть и имя, и параметры).
public static class WeatherText
{
    // Русская роза ветров (16 румбов): в сценарии направление задано углом,
    // а человеку привычнее «ЮЮВ».
    public static string CompassPoint(double dirDeg)
    {
        string[] names = new string[]
        {
            "С", "ССВ", "СВ", "ВСВ", "В", "ВЮВ", "ЮВ", "ЮЮВ",
            "Ю", "ЮЮЗ", "ЮЗ", "ЗЮЗ", "З", "ЗСЗ", "СЗ", "ССЗ"
        };
        int k = (int)Math.Round((((dirDeg % 360.0) + 360.0) % 360.0) / 22.5) % 16;
        return names[k];
    }

    // Часы от полуночи (customTimeOfDay) в «ЧЧ:ММ». Значение может быть дробным:
    // 11.5 — это 11:30.
    public static string TimeText(double hours)
    {
        if (hours < 0.0) return "";
        int totalMin = (int)Math.Round(Math.Max(0.0, Math.Min(23.99, hours)) * 60.0);
        return string.Format("{0:00}:{1:00}", totalMin / 60, totalMin % 60);
    }

    // envName из сценария (day/morning/evening/night) по-русски.
    public static string EnvRu(string env)
    {
        if (string.IsNullOrEmpty(env)) return "";
        string n = env.Trim().ToLowerInvariant();
        if (n == "day") return "день";
        if (n == "morning") return "утро";
        if (n == "evening") return "вечер";
        if (n == "night") return "ночь";
        return env.Trim();
    }

    // Строки метеоплашки на карте: [0] — заголовок, дальше — тело.
    public static string[] PlateLines(DebriefSession s)
    {
        if (s == null) return new string[] { "ПОГОДА", "нет данных" };
        if (!s.WeatherKnown) return new string[] { "ПОГОДА", "нет данных: файл сценария не найден" };

        List<string> lines = new List<string>();
        lines.Add(Clip(string.Format("ПОГОДА · ВЕТЕР {0:000}° {1} · {2:F1} м/с",
            s.WindDirDeg, CompassPoint(s.WindDirDeg), s.WindSpeedMs), PlateMaxChars));

        string second = string.Format("Порывы {0:F1} м/с", s.WindGustMs);
        if (s.WindVariationMs > 0.001) second += string.Format(" · вариация {0:F1}", s.WindVariationMs);
        string tod = TimeText(s.TimeOfDayHour);
        if (tod.Length > 0) second += " · " + tod;
        lines.Add(Clip(second, PlateMaxChars));

        string third = "";
        if (!string.IsNullOrEmpty(s.WeatherPresetName)) third = "Пресет: " + s.WeatherPresetName;
        if (!string.IsNullOrEmpty(s.ScenarioStamp))
            third = third.Length > 0 ? third + " · " + s.ScenarioStamp : s.ScenarioStamp;
        string env = EnvRu(s.EnvName);
        if (env.Length > 0) third = third.Length > 0 ? third + " · " + env : env;
        if (third.Length > 0) lines.Add(Clip(third, PlateMaxChars));
        return lines.ToArray();
    }

    // Плашка на карте рисуется через DrawingContext, а он не умеет многоточие:
    // слишком длинную строку (например, имя пресета из сценария) режем сами.
    // Ширина плашки ограничена 340 DIP, это примерно 44 знака моношрифта.
    private const int PlateMaxChars = 44;

    private static string Clip(string text, int max)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= max) return text;
        return text.Substring(0, Math.Max(0, max - 1)).TrimEnd() + "…";
    }

    // Одна строка для сводки в правой панели: там мало места, поэтому без даты
    // и без вариации — они есть на карте и в отчёте.
    public static string SummaryLine(DebriefSession s)
    {
        if (s == null) return "Погода: —";
        if (!s.WeatherKnown) return "Погода: нет данных (нет файла сценария)";
        string line = string.Format("Погода: ветер {0:000}° ({1}) {2:F1} м/с",
            s.WindDirDeg, CompassPoint(s.WindDirDeg), s.WindSpeedMs);
        string tod = TimeText(s.TimeOfDayHour);
        if (tod.Length > 0) line += " · " + tod;
        string env = EnvRu(s.EnvName);
        if (env.Length > 0) line += " · " + env;
        return line;
    }

    // Строка шапки отчёта: подробнее сводки, но без служебного пути к сценарию.
    public static string ReportLine(DebriefSession s)
    {
        if (s == null) return "—";
        if (!s.WeatherKnown) return "нет данных (файл сценария не найден)";
        StringBuilder sb = new StringBuilder();
        sb.AppendFormat("ветер {0:000}° ({1}), {2:F1} м/с", s.WindDirDeg, CompassPoint(s.WindDirDeg), s.WindSpeedMs);
        if (s.WindGustMs > 0.001) sb.AppendFormat(", порывы до {0:F1} м/с", s.WindGustMs);
        if (s.WindVariationMs > 0.001) sb.AppendFormat(", вариация {0:F1} м/с", s.WindVariationMs);
        string tod = TimeText(s.TimeOfDayHour);
        if (tod.Length > 0) sb.Append(" · " + tod);
        string env = EnvRu(s.EnvName);
        if (env.Length > 0) sb.Append(" · " + env);
        if (!string.IsNullOrEmpty(s.ScenarioStamp)) sb.Append(" · " + s.ScenarioStamp);
        if (!string.IsNullOrEmpty(s.WeatherPresetName)) sb.Append(" · пресет «" + s.WeatherPresetName + "»");
        return sb.ToString();
    }

    // Полное описание для инспектора данных (--dump-replay): здесь не жалко места,
    // поэтому выводится и числовой id пресета, и путь к файлу сценария — по ним
    // видно, откуда взялась погода и почему её может не быть.
    public static string DumpLine(DebriefSession s)
    {
        if (s == null) return "Погода: —";
        if (!s.WeatherKnown)
            return "Погода: нет данных (сценарий не найден по scenarioID из info.cfg)";
        StringBuilder sb = new StringBuilder();
        sb.AppendFormat("Погода: ветер {0:F1}° ({1}) {2:F2} м/с, порывы {3:F2}, вариация {4:F2}",
            s.WindDirDeg, CompassPoint(s.WindDirDeg), s.WindSpeedMs, s.WindGustMs, s.WindVariationMs);
        string tod = TimeText(s.TimeOfDayHour);
        if (tod.Length > 0) sb.Append(", время " + tod);
        if (!string.IsNullOrEmpty(s.EnvName)) sb.Append(", env " + s.EnvName);
        if (!string.IsNullOrEmpty(s.ScenarioStamp)) sb.Append(", дата " + s.ScenarioStamp);
        if (s.WeatherPresetId >= 0) sb.AppendFormat(", defaultWeather={0}", s.WeatherPresetId);
        if (!string.IsNullOrEmpty(s.WeatherPresetName)) sb.Append(", пресет «" + s.WeatherPresetName + "»");
        if (s.WeatherCloudiness >= 0.0) sb.AppendFormat(", облачность {0:F2}", s.WeatherCloudiness);
        if (s.WeatherPrecipitation >= 0.0) sb.AppendFormat(", осадки {0:F2}", s.WeatherPrecipitation);
        if (s.WeatherFogDensity >= 0.0) sb.AppendFormat(", туман {0:F2}", s.WeatherFogDensity);
        if (!string.IsNullOrEmpty(s.WeatherSource)) sb.Append(" | сценарий: " + s.WeatherSource);
        return sb.ToString();
    }
}