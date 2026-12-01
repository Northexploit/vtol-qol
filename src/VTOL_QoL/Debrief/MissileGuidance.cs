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
// === ТИПЫ НАВЕДЕНИЯ РАКЕТ VTOL VR (справочник) ===========================
// =========================================================================
//
// ЗАЧЕМ. Раньше любой ракете в подписи луча ставилась метка «[АРЛ]», из-за
// чего ИК-ракета AGM-65 и оптическая AGM-145 назывались активными радиолока-
// ционными. Метка должна говорить, КАК ракета наводится, а не «это ракета».
//
// ОТКУДА ДАННЫЕ. Таблица не выдумана: типы сверены с официальной вики игры
// (vtolvr.wiki.gg — у каждой единицы оружия есть поле Guidance Type и есть
// категории Active/Semi-Active Radar, Anti-Radiation) и с описаниями самих
// единиц оружия в локализации игры (Localization\ru\VTOLVR_Strings_ru.csv,
// колонка английского описания). Для каждой строки источник указан в комментарии.
//
// ПРАВИЛА:
//   * название сравнивается ТОЧНО (без учёта регистра) после нормализации.
//     Подстрочный поиск запрещён: «AGM-65» не должен совпасть с «AGM-650»;
//   * если ракеты нет в таблице — метки НЕТ. Молчать честнее, чем соврать;
//   * в реплее имя ракеты — это TrackMetadata.label, то есть каталожное имя
//     единицы, поэтому ключи ниже взяты ровно в том виде, в каком они пишутся.

public static class MissileGuidance
{
    // Метки типов наведения. Короткие, чтобы не растягивать луч на карте.
    public const string IR = "ИК";        // инфракрасная (тепловая) ГСН
    public const string OPT = "ОПТ";      // оптическая / телевизионная ГСН
    public const string ARM = "ПРР";      // пассивная РЛ ГСН на излучение (противорадиолокационная)
    public const string SARH = "SARH";    // полуактивная РЛ ГСН (подсветка с носителя)
    public const string ARH = "АРЛ";      // активная РЛ ГСН
    public const string GPS = "ГПС";      // наведение по GPS/точке
    public const string SACLOS = "SACLOS"; // командное наведение по линии визирования
    public const string LASER = "ЛАЗ";    // лазерная ГСН

    // Имя ракеты (в верхнем регистре, как в реплее) -> тип наведения.
    private static readonly Dictionary<string, string> Table = Build();

    private static Dictionary<string, string> Build()
    {
        Dictionary<string, string> t = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // ---- Активные РЛ ГСН (АРЛ) -------------------------------------
        // Вики: Guidance Type «Active Radar Homing»; категория Category:Active Radar Guidance.
        Add(t, ARH, "AIM-120", "AIM-120C", "AIM-120D", "AIM-54", "ASMRM-7", "PAC-3");
        // SAM Launcher: ASM-66LR — «Active radar-guided surface-to-air missile… can
        // reacquire targets on its own»; FLKM-100 — «long range active radar-guided».
        Add(t, ARH, "ASM-66", "ASM-66LR", "FLKM-100");
        // NMSS Cruiser: 8 длинных труб стреляют «Active Radar Homing missiles» (SuperKa300M).
        Add(t, ARH, "SUPERKA300M");

        // ---- Полуактивные РЛ ГСН (SARH) --------------------------------
        // Категория Category:Semi-Active Radar Guidance + SAM Launcher: BSM-66 «Standard
        // semi-active radar-guided surface-to-air missile», ASMRM-1 «semi-active radar».
        Add(t, SARH, "BSM-66", "BSM-66LR", "ASMRM-1", "AIM-7", "BACKSTOP", "BACKSTOP ER");
        // SAAW: «short-range radar guided missiles… use semi-active radar guidance,
        // requiring the vehicle to track the missile all the way to the target».
        Add(t, SARH, "9M311");

        // ---- Противорадиолокационные (ПРР) -----------------------------
        // Категория Category:Anti-Radiation = AGM-126, AGM-188, AGM-88, AGM-88S.
        // AGM-88: Guidance Type «Passive radar homing».
        Add(t, ARM, "AGM-88", "AGM-88S", "AGM-126", "AGM-188", "HARM");
        // Описания игры: AGM-126 — «anti-radiation missile based on the AIM-9x»,
        // AGM-188 — «medium range anti-radiation missile».

        // ---- Инфракрасные (ИК) -----------------------------------------
        // Weapon Guidance: AIM-9 «heat seeking»; локализация: AIM-9 и AIRS-T «heat seeking».
        Add(t, IR, "AIM-9", "AIM-9+", "AIM-9E", "AIM-9X", "AIRS-T");
        // Infantry MANPADS: ракета MANPADS — «Guidance Type: Infrared (All-Aspect)»;
        // FIM-92 — тот же Stinger (в вики семейство AIM-92).
        Add(t, IR, "FIM-92", "AIM-92");
        // IRMD Launcher: «Infrared-seeking missile defense launcher» — его ракета ИК.
        Add(t, IR, "RIM-118", "RIM-118A");
        // SLIR-1 — ракета MANPADS/SAAW, имя «Surface-Launched IR», у MANPADS ИК ГСН.
        Add(t, IR, "SLIR-1");

        // ---- Оптические (ОПТ) ------------------------------------------
        // Локализация игры: AGM-65 «optically guided», AGM-145 «advanced optics»,
        // CAGM-6 «optically guided», GBU-53 «optically guided small diameter bomb».
        // Weapon Guidance: AGM-145 и GBU-53 — двухрежимные Oптика/Лазер (по умолчанию оптика).
        Add(t, OPT, "AGM-65", "AGM-65E", "AGM-145", "CAGM-6", "GBU-53");

        // ---- Лазерные ------------------------------------------------
        // Weapon Guidance: GBU-12 и AGM-114 — лазерное наведение.
        Add(t, LASER, "GBU-12", "AGM-114");

        // ---- GPS / крылатые -------------------------------------------
        // Локализация: AGM-161 «follows a pre-programmed GPS course»;
        // Weapon Guidance: AGM-161/AGM-89 — ГПС + РЛ/ИК на конечном участке.
        Add(t, GPS, "AGM-161", "AGM-89");

        // ---- SACLOS (командное по линии визирования) -------------------
        // Weapon Guidance, раздел SACLOS: «primarily used in anti-tank missiles
        // such as the BGM-71 TOW» — это НЕ радиолокационное наведение.
        Add(t, SACLOS, "BGM-71", "BGM-71E", "BGM-71H");

        // SEA-900 и RIM-67B намеренно ОТСУТСТВУЮТ: страницы на вики нет, поиск даёт
        // ноль результатов, в локализации описания тоже нет. Тип не подтверждён —
        // значит метки не будет (см. правило «молчать честнее»).

        return t;
    }

    private static void Add(Dictionary<string, string> t, string tag, params string[] names)
    {
        foreach (string n in names) t[Norm(n)] = tag;
    }

    // Нормализация имени: убираем уже стоящую метку вида «[ИК] », лишние пробелы,
    // приводим к верхнему регистру. Само имя в реплее пишется латиницей.
    private static string Norm(string name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        string s = name.Trim();
        if (s.Length > 2 && s[0] == '[')
        {
            int close = s.IndexOf(']');
            if (close > 0 && close + 1 < s.Length) s = s.Substring(close + 1).Trim();
        }
        return s.ToUpperInvariant();
    }

    // Тип наведения ракеты по её имени. Пустая строка — тип не подтверждён.
    public static string TagOf(string missileName)
    {
        string key = Norm(missileName);
        if (key.Length == 0) return "";
        string tag;
        return Table.TryGetValue(key, out tag) ? tag : "";
    }

    // Готовая подпись источника луча: «[ИК] AGM-65», а если тип неизвестен — просто имя.
    public static string LabelFor(string missileName)
    {
        string tag = TagOf(missileName);
        return (tag.Length == 0 ? "" : "[" + tag + "] ") + missileName;
    }

    // Снять метку типа с подписи (нужно там, где тип по смыслу не важен —
    // например в тексте предупреждения СПО).
    public static string StripTag(string label)
    {
        if (string.IsNullOrEmpty(label)) return label;
        string s = label.Trim();
        if (s.Length > 2 && s[0] == '[')
        {
            int close = s.IndexOf(']');
            if (close > 0 && close + 1 < s.Length) return s.Substring(close + 1).Trim();
        }
        return label;
    }
}