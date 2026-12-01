using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace VtolQol.Ui
{
    // =====================================================================
    // === ЕДИНЫЙ ДИЗАЙН-ЯЗЫК ПРОГРАММЫ (WPF-версия) =======================
    // =====================================================================
    // Это перенос Core\Theme.cs на WPF. Задача — не «новый дизайн», а тот же
    // самый: те же цвета, те же радиусы, та же логика «стекла», чтобы при
    // переписывании окон ничего не поехало.
    //
    // ПОЧЕМУ ЗДЕСЬ, А НЕ В СЛОВАРЕ РЕСУРСОВ: цвета должны меняться на лету
    // (палитры cold/green/warm/mono). Общие кисти (AccentBrush и т.д.) созданы
    // один раз и при смене палитры только меняют свой Color — этого достаточно,
    // чтобы перекрасились и стили XAML (они ссылаются на те же объекты через
    // x:Static), и кастомная отрисовка. Проверено на пробной сборке: слитый
    // ResourceDictionary не видит ключи родителя, поэтому «много словарей» —
    // тупик, а один статический класс — нет.
    //
    // Для кастомной отрисовки (OnRender) кисти брать ОТСЮДА: UiTheme.AccentBrush
    // и т.п. Литералов цвета в окнах быть не должно.
    public static class UiTheme
    {
        // ---------------- палитра (значения — как в WinForms-теме) --------
        public static Color BgDeep;
        public static Color BgBase;
        public static Color BgLift;
        public static Color Glass;
        public static Color GlassHi;
        public static Color GlassLo;
        public static Color Border;
        public static Color BorderHi;
        public static Color Accent;
        public static Color AccentDim;
        public static Color AccentSoft;
        public static Color Cyan;
        public static Color Warn;
        public static Color Danger;
        public static Color Purple;
        public static Color Text;
        public static Color TextDim;
        public static Color TextMute;

        // ---------------- общие кисти для XAML (мутируются) ---------------
        // ПОЧЕМУ НЕ readonly: WPF замораживает Freezable, попавший внутрь
        // ControlTemplate/DataTemplate (шаблон создаётся один раз и кэшируется,
        // поэтому его содержимое обязано быть неизменяемым). Замороженную кисть
        // перекрасить нельзя: `Color = ...` бросает InvalidOperationException
        // «объект находится в состоянии только чтения». Именно так ломался
        // переход палитры: шаблон ChromeWindowStyle содержал GlassHiBrush,
        // BorderBrush, AccentBrush и TextBrush, они замораживались при первом
        // же окне, и ApplyPalette падала на первой из них — до перерисовки и до
        // сохранения настроек. Внешне это выглядело как «палитра не меняется».
        // Теперь такие поля можно ПОДМЕНИТЬ новой кистью (см. RepaintBrush), а
        // шаблоны берут цвет по ключу DynamicResource (см. Res* ниже).
        public static SolidColorBrush BgDeepBrush = NewBrush();
        public static SolidColorBrush BgBaseBrush = NewBrush();
        public static SolidColorBrush BgLiftBrush = NewBrush();
        public static SolidColorBrush GlassBrush = NewBrush();
        public static SolidColorBrush GlassHiBrush = NewBrush();
        public static SolidColorBrush GlassLoBrush = NewBrush();
        public static SolidColorBrush BorderBrush = NewBrush();
        public static SolidColorBrush BorderHiBrush = NewBrush();
        public static SolidColorBrush AccentBrush = NewBrush();
        public static SolidColorBrush AccentDimBrush = NewBrush();
        public static SolidColorBrush AccentSoftBrush = NewBrush();
        public static SolidColorBrush CyanBrush = NewBrush();
        public static SolidColorBrush WarnBrush = NewBrush();
        public static SolidColorBrush DangerBrush = NewBrush();
        public static SolidColorBrush PurpleBrush = NewBrush();
        public static SolidColorBrush TextBrush = NewBrush();
        public static SolidColorBrush TextDimBrush = NewBrush();
        public static SolidColorBrush TextMuteBrush = NewBrush();

        private static SolidColorBrush NewBrush()
        {
            // Не замораживаем: Color меняется при смене палитры, и это должно
            // доходить до всех, кто уже использует кисть.
            return new SolidColorBrush(Colors.Transparent);
        }

        // ---------------- ключи ресурсов для XAML (SetResourceReference) --------
        // В ШАБЛОНАХ (ControlTemplate/DataTemplate) нельзя ни x:Static, ни
        // DynamicResource: содержимое шаблона замораживает Freezable, поэтому
        // общая кисть темы переставала перекрашиваться. Шаблоны берут цвет
        // живым Binding-ом к одиночке Theme (см. ниже), а эти ключи нужны для
        // SetResourceReference в коде (DebriefWindow) и как запасной словарь.
        public const string ResBgDeep = "ThemeBgDeep";
        public const string ResBgBase = "ThemeBgBase";
        public const string ResBgLift = "ThemeBgLift";
        public const string ResGlass = "ThemeGlass";
        public const string ResGlassHi = "ThemeGlassHi";
        public const string ResGlassLo = "ThemeGlassLo";
        public const string ResBorder = "ThemeBorder";
        public const string ResBorderHi = "ThemeBorderHi";
        public const string ResAccent = "ThemeAccent";
        public const string ResAccentDim = "ThemeAccentDim";
        public const string ResAccentSoft = "ThemeAccentSoft";
        public const string ResCyan = "ThemeCyan";
        public const string ResWarn = "ThemeWarn";
        public const string ResDanger = "ThemeDanger";
        public const string ResPurple = "ThemePurple";
        public const string ResText = "ThemeText";
        public const string ResTextDim = "ThemeTextDim";
        public const string ResTextMute = "ThemeTextMute";

        // Разложить кисти по ресурсам всех открытых окон. Вызывается после
        // смены палитры: если какую-то кисть пришлось подменить (она оказалась
        // замороженной), шаблоны с DynamicResource должны увидеть новый объект.
        public static void InstallResourcesToOpenWindows()
        {
            Application app = null;
            try { app = Application.Current; } catch { }
            if (app == null) return;

            // Сначала собираем окна в список: изменение ресурсов может тронуть
            // коллекцию, а перечисление «на живую» падало бы.
            List<Window> wins = new List<Window>();
            try
            {
                foreach (Window w in app.Windows) if (w != null) wins.Add(w);
            }
            catch { }

            foreach (Window w in wins)
            {
                try { InstallResources(w.Resources); } catch { }
            }
        }

        // Кладём текущие кисти в указанный словарь ресурсов (на практике — в ресурсы
        // ОКНА, а не приложения: Application.Resources замораживает Freezable).
        // Вызывается в конструкторе ChromeWindow и после каждой смены палитры.
        public static void InstallResources(ResourceDictionary rd)
        {
            if (rd == null) return;
            rd[ResBgDeep] = BgDeepBrush;
            rd[ResBgBase] = BgBaseBrush;
            rd[ResBgLift] = BgLiftBrush;
            rd[ResGlass] = GlassBrush;
            rd[ResGlassHi] = GlassHiBrush;
            rd[ResGlassLo] = GlassLoBrush;
            rd[ResBorder] = BorderBrush;
            rd[ResBorderHi] = BorderHiBrush;
            rd[ResAccent] = AccentBrush;
            rd[ResAccentDim] = AccentDimBrush;
            rd[ResAccentSoft] = AccentSoftBrush;
            rd[ResCyan] = CyanBrush;
            rd[ResWarn] = WarnBrush;
            rd[ResDanger] = DangerBrush;
            rd[ResPurple] = PurpleBrush;
            rd[ResText] = TextBrush;
            rd[ResTextDim] = TextDimBrush;
            rd[ResTextMute] = TextMuteBrush;
        }

        // Перекраска одной кисти. Пока кисть не заморожена (а мы следим за этим:
        // в шаблонах кисти берутся Binding-ом к Theme, см. ниже), хватает мутации:
        // все, кто кисть уже использует, перерисовываются сами, включая свойства,
        // которым кисть присвоили в коде при сборке окна.
        // Если кисть всё-таки заморожена, мутация бросила бы
        // InvalidOperationException и палитра не применилась бы вовсе — тогда
        // создаём новую кисть; обход окон ниже положит её в ресурсы заново.
        private static void RepaintBrush(ref SolidColorBrush brush, Color color)
        {
            if (brush == null || brush.IsFrozen) brush = new SolidColorBrush(color);
            else brush.Color = color;
        }

        // ---------------- метрики (1:1 с WinForms-темой) ------------------
        public const int R = 10;         // радиус карточек
        public const int RSm = 7;        // радиус кнопок/полей
        public const int Pad = 14;       // внутренний отступ карточки
        public const int Gap = 10;       // зазор между блоками
        public const int RowH = 30;      // высота строки списка
        public const int HeadH = 26;     // высота заголовка таблицы
        public const int ChromeHeight = 34;  // высота своей шапки окна

        // ---------------- шрифты ------------------------------------------
        // WinForms задаёт пункты (1/72 дюйма), WPF — DIP (1/96): 9 pt → 12 DIP.
        // Пересчёт сохраняет те же физические размеры текста, что и раньше.
        public static readonly FontFamily UiFamily = new FontFamily("Segoe UI");
        public static readonly FontFamily MonoFamily = new FontFamily("Consolas");
        public static readonly Typeface UiFace = new Typeface(UiFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        public static readonly Typeface UiBoldFace = new Typeface(UiFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        public static readonly Typeface MonoFace = new Typeface(MonoFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

        public const double TitleSize = 16.67;     // 12.5 pt
        public const double SubtitleSize = 12.67;  // 9.5 pt
        public const double UiSize = 12.0;         // 9 pt
        public const double SmallSize = 10.67;     // 8 pt

        // ---------------- палитры -----------------------------------------
        public static string Palette = "cold";
        public static readonly string[] PaletteKeys = new string[] { "cold", "green", "warm", "mono" };

        // Палитра по умолчанию. Ею же помечается выбор, если записанный ключ
        // неизвестен: опечатка в settings.ini или ключ из старой версии.
        public const string DefaultPaletteKey = "cold";

        // Приведение ключа палитры к известному. ПОЧЕМУ ЗДЕСЬ, А НЕ В ОКНЕ
        // «ОПЦИИ»: раньше неизвестный ключ применялся как холодное стекло, но
        // в Palette оставалась сама строка-мусор — селектор палитры не
        // подсвечивал НИ ОДНОГО пункта, а сохранённое значение продолжало жить
        // в настройках. Ради этого в SettingsWindow стоял отдельный обходной
        // путь; теперь нормализует общий слой, поэтому известный ключ получает
        // любой вызов: AppBootstrap при старте, проба вёрстки, селектор.
        public static string NormalizePalette(string key)
        {
            if (string.IsNullOrEmpty(key)) return DefaultPaletteKey;
            if (Array.IndexOf(PaletteKeys, key) >= 0) return key;
            return DefaultPaletteKey;
        }

        public static string PaletteTitle(string key)
        {
            if (key == "green") return "Зелёная (исходная)";
            if (key == "warm") return "Тёплый янтарь";
            if (key == "mono") return "Монохром (чёрно-серо-белая)";
            return "Холодное стекло (синяя)";
        }

        public static event EventHandler PaletteChanged;

        // -----------------------------------------------------------------
        // Одиночка для Binding из шаблонов. В ControlTemplate/DataTemplate
        // кисти замораживаются (шаблон один и кэшируется), если брать их через
        // x:Static или DynamicResource — замороженную кисть перекрасить нельзя,
        // и палитра «не менялась». Binding к обычному CLR-свойству WPF не
        // замораживает: значение назначает движок привязки, а не фабрика
        // шаблона, и при PropertyChanged цель перекрашивается на лету.
        // -----------------------------------------------------------------
        private static readonly ThemeSource themeSource = new ThemeSource();

        public static ThemeSource Theme { get { return themeSource; } }

        public sealed class ThemeSource : INotifyPropertyChanged
        {
            public event PropertyChangedEventHandler PropertyChanged;

            internal void NotifyAll()
            {
                PropertyChangedEventHandler h = PropertyChanged;
                if (h == null) return;
                // Перечисляем все свойства кистей: привязки шаблонов слушают
                // конкретные имена, поэтому уведомить нужно каждое.
                h(this, new PropertyChangedEventArgs("BgDeepBrush"));
                h(this, new PropertyChangedEventArgs("BgBaseBrush"));
                h(this, new PropertyChangedEventArgs("BgLiftBrush"));
                h(this, new PropertyChangedEventArgs("GlassBrush"));
                h(this, new PropertyChangedEventArgs("GlassHiBrush"));
                h(this, new PropertyChangedEventArgs("GlassLoBrush"));
                h(this, new PropertyChangedEventArgs("BorderBrush"));
                h(this, new PropertyChangedEventArgs("BorderHiBrush"));
                h(this, new PropertyChangedEventArgs("AccentBrush"));
                h(this, new PropertyChangedEventArgs("AccentDimBrush"));
                h(this, new PropertyChangedEventArgs("AccentSoftBrush"));
                h(this, new PropertyChangedEventArgs("CyanBrush"));
                h(this, new PropertyChangedEventArgs("WarnBrush"));
                h(this, new PropertyChangedEventArgs("DangerBrush"));
                h(this, new PropertyChangedEventArgs("PurpleBrush"));
                h(this, new PropertyChangedEventArgs("TextBrush"));
                h(this, new PropertyChangedEventArgs("TextDimBrush"));
                h(this, new PropertyChangedEventArgs("TextMuteBrush"));
            }

            public SolidColorBrush BgDeepBrush { get { return UiTheme.BgDeepBrush; } }
            public SolidColorBrush BgBaseBrush { get { return UiTheme.BgBaseBrush; } }
            public SolidColorBrush BgLiftBrush { get { return UiTheme.BgLiftBrush; } }
            public SolidColorBrush GlassBrush { get { return UiTheme.GlassBrush; } }
            public SolidColorBrush GlassHiBrush { get { return UiTheme.GlassHiBrush; } }
            public SolidColorBrush GlassLoBrush { get { return UiTheme.GlassLoBrush; } }
            public SolidColorBrush BorderBrush { get { return UiTheme.BorderBrush; } }
            public SolidColorBrush BorderHiBrush { get { return UiTheme.BorderHiBrush; } }
            public SolidColorBrush AccentBrush { get { return UiTheme.AccentBrush; } }
            public SolidColorBrush AccentDimBrush { get { return UiTheme.AccentDimBrush; } }
            public SolidColorBrush AccentSoftBrush { get { return UiTheme.AccentSoftBrush; } }
            public SolidColorBrush CyanBrush { get { return UiTheme.CyanBrush; } }
            public SolidColorBrush WarnBrush { get { return UiTheme.WarnBrush; } }
            public SolidColorBrush DangerBrush { get { return UiTheme.DangerBrush; } }
            public SolidColorBrush PurpleBrush { get { return UiTheme.PurpleBrush; } }
            public SolidColorBrush TextBrush { get { return UiTheme.TextBrush; } }
            public SolidColorBrush TextDimBrush { get { return UiTheme.TextDimBrush; } }
            public SolidColorBrush TextMuteBrush { get { return UiTheme.TextMuteBrush; } }
        }

        // Перерисовка всех открытых WPF-окон после смены палитры: кисти меняются
        // сами, но элементы с собственной отрисовкой (OnRender) кэшируют не всё —
        // им нужен InvalidateVisual.
        public static void RepaintOpenWindows()
        {
            if (Application.Current == null) return;

            // Собираем окна в список ДО обхода: перерисовка может изменить
            // коллекцию, и перечисление «на живую» падало бы.
            List<Window> wins = new List<Window>();
            try
            {
                foreach (Window w in Application.Current.Windows)
                    if (w != null) wins.Add(w);
            }
            catch { }

            foreach (Window w in wins)
            {
                // Каждое окно — отдельно: сбой на одном не должен оставлять
                // остальные окна в старой палитре (именно так палитра раньше
                // применялась «только при наведении на кнопку»).
                try { ForceRedraw(w); } catch { }
                try { w.InvalidateVisual(); } catch { }
            }
        }

        private static void ForceRedraw(DependencyObject node)
        {
            if (node == null) return;

            // Перерисовка на каждом узле — с собственным перехватом: обход
            // визуального дерева во время анимации/перестройки шаблона может
            // бросить исключение на одном элементе, и тогда без локального
            // catch вся перерисовка прекращалась.
            try
            {
                UIElement ui = node as UIElement;
                if (ui != null) ui.InvalidateVisual();
            }
            catch { }

            int n = 0;
            try { n = VisualTreeHelper.GetChildrenCount(node); } catch { return; }

            for (int i = 0; i < n; i++)
            {
                DependencyObject child = null;
                try { child = VisualTreeHelper.GetChild(node, i); } catch { }
                if (child != null) ForceRedraw(child);
            }
        }

        public static void ApplyPalette(string key)
        {
            // Неизвестный ключ (мусор из settings.ini) приводим к известному
            // ЗДЕСЬ, один раз, для всех вызовов: иначе в Palette оставалась
            // строка-мусор, и селектор палитры не подсвечивал ни одного пункта
            // (обходной путь ради этого раньше жил в окне «Опции»).
            string wanted = key;
            key = NormalizePalette(key);
            if (!string.IsNullOrEmpty(wanted) && !string.Equals(wanted, key, StringComparison.Ordinal))
            {
                AppLogger.Log("UI", "Ключ палитры «" + wanted + "» неизвестен — применена палитра " + key);
            }
            Palette = key;

            if (key == "green")
            {
                BgDeep = C(9, 13, 12); BgBase = C(14, 20, 18); BgLift = C(20, 28, 25);
                Glass = C(30, 42, 38); GlassHi = C(40, 56, 50); GlassLo = C(22, 31, 28);
                Border = C(52, 70, 63); BorderHi = C(90, 118, 106);
                Accent = C(46, 229, 138); AccentDim = C(28, 150, 92); AccentSoft = C(24, 58, 46);
                Cyan = C(86, 200, 240); Warn = C(255, 176, 32);
                Danger = C(255, 92, 92); Purple = C(160, 130, 240);
                Text = C(230, 242, 236); TextDim = C(166, 184, 176); TextMute = C(112, 128, 122);
            }
            else if (key == "warm")
            {
                BgDeep = C(14, 11, 8); BgBase = C(20, 16, 12); BgLift = C(27, 22, 17);
                Glass = C(38, 31, 24); GlassHi = C(50, 41, 31); GlassLo = C(29, 24, 18);
                Border = C(62, 52, 40); BorderHi = C(110, 92, 70);
                Accent = C(255, 176, 48); AccentDim = C(190, 124, 28); AccentSoft = C(58, 42, 20);
                Cyan = C(120, 200, 220); Warn = C(255, 210, 120);
                Danger = C(255, 120, 96); Purple = C(196, 150, 235);
                Text = C(246, 238, 226); TextDim = C(190, 176, 158); TextMute = C(134, 122, 106);
            }
            else if (key == "mono")
            {
                // Монохром: иерархия держится на яркости и границах, а не на цвете.
                BgDeep = C(8, 8, 9); BgBase = C(13, 13, 15); BgLift = C(19, 19, 22);
                Glass = C(27, 27, 30); GlassHi = C(37, 37, 41); GlassLo = C(21, 21, 24);
                Border = C(58, 58, 63); BorderHi = C(108, 108, 116);
                Accent = C(236, 236, 241); AccentDim = C(150, 150, 158); AccentSoft = C(42, 42, 47);
                Cyan = C(198, 198, 208); Warn = C(228, 194, 124);
                Danger = C(224, 96, 96); Purple = C(186, 186, 200);
                Text = C(245, 245, 248); TextDim = C(176, 176, 184); TextMute = C(120, 120, 128);
            }
            else
            {
                BgDeep = C(7, 11, 18); BgBase = C(11, 17, 26); BgLift = C(16, 25, 36);
                Glass = C(29, 41, 57); GlassHi = C(40, 55, 74); GlassLo = C(21, 31, 44);
                Border = C(54, 72, 95); BorderHi = C(104, 138, 175);
                Accent = C(84, 196, 255); AccentDim = C(44, 128, 190); AccentSoft = C(22, 48, 70);
                Cyan = C(128, 220, 248); Warn = C(255, 190, 72);
                Danger = C(255, 116, 116); Purple = C(174, 156, 248);
                Text = C(236, 244, 253); TextDim = C(184, 200, 219); TextMute = C(138, 154, 175);
            }

            RepaintBrush(ref BgDeepBrush, BgDeep);
            RepaintBrush(ref BgBaseBrush, BgBase);
            RepaintBrush(ref BgLiftBrush, BgLift);
            RepaintBrush(ref GlassBrush, Glass);
            RepaintBrush(ref GlassHiBrush, GlassHi);
            RepaintBrush(ref GlassLoBrush, GlassLo);
            RepaintBrush(ref BorderBrush, Border);
            RepaintBrush(ref BorderHiBrush, BorderHi);
            RepaintBrush(ref AccentBrush, Accent);
            RepaintBrush(ref AccentDimBrush, AccentDim);
            RepaintBrush(ref AccentSoftBrush, AccentSoft);
            RepaintBrush(ref CyanBrush, Cyan);
            RepaintBrush(ref WarnBrush, Warn);
            RepaintBrush(ref DangerBrush, Danger);
            RepaintBrush(ref PurpleBrush, Purple);
            RepaintBrush(ref TextBrush, Text);
            RepaintBrush(ref TextDimBrush, TextDim);
            RepaintBrush(ref TextMuteBrush, TextMute);

            // Таблица ключей для шаблонов — в ресурсы КАЖДОГО открытого окна,
            // а не в Application.Resources: WPF замораживает любой Freezable,
            // положенный в словарь ресурсов приложения, а замороженную кисть
            // перекрасить нельзя (из-за этого палитра раньше и не менялась).
            // Ресурсы окна не замораживаются — кисти остаются живыми.
            InstallResourcesToOpenWindows();

            // Привязки шаблонов (Binding к Theme) узнают о новых кистях.
            try { themeSource.NotifyAll(); } catch { }

            RepaintOpenWindows();
            EventHandler h = PaletteChanged;
            if (h != null) { try { h(null, EventArgs.Empty); } catch { } }
        }

        // Стартовые цвета: пока ApplyPalette не вызван (например, в дизайнере),
        // всё равно есть осмысленная палитра.
        static UiTheme()
        {
            ApplyPalette("cold");
        }

        // ---------------- цветовые утилиты --------------------------------
        private static Color C(int r, int g, int b)
        {
            return Color.FromArgb(255, (byte)r, (byte)g, (byte)b);
        }

        public static Color Alpha(Color c, int a)
        {
            if (a < 0) a = 0;
            if (a > 255) a = 255;
            return Color.FromArgb((byte)a, c.R, c.G, c.B);
        }

        public static Color Blend(Color a, Color b, double t)
        {
            if (t < 0) t = 0;
            if (t > 1) t = 1;
            return Color.FromArgb(
                (byte)(a.A + (b.A - a.A) * t),
                (byte)(a.R + (b.R - a.R) * t),
                (byte)(a.G + (b.G - a.G) * t),
                (byte)(a.B + (b.B - a.B) * t));
        }

        public static SolidColorBrush B(Color c)
        {
            SolidColorBrush br = new SolidColorBrush(c);
            br.Freeze();
            return br;
        }

        public static Pen P(Color c, double width)
        {
            // НЕ замораживаем: глифы и обводки задают StartLineCap/EndLineCap уже
            // после создания пера, а у замороженного объекта свойства менять
            // нельзя (InvalidOperationException — ловилось пробой --ui-probe).
            return new Pen(B(c), width);
        }

        // Вертикальный градиент (аналог LinearGradientBrush с углом 90°).
        public static LinearGradientBrush GradV(Color top, Color bottom)
        {
            LinearGradientBrush g = new LinearGradientBrush(top, bottom, new Point(0.5, 0), new Point(0.5, 1));
            g.Freeze();
            return g;
        }

        // Горизонтальный градиент (для блика сверху в карточках/кнопках).
        public static LinearGradientBrush GradH(Color left, Color right)
        {
            LinearGradientBrush g = new LinearGradientBrush(left, right, new Point(0, 0.5), new Point(1, 0.5));
            g.Freeze();
            return g;
        }

        // ---------------- примитивы отрисовки ----------------------------
        // Прямые аналоги Theme.FillRound / FillRoundV / StrokeRound / Shadow /
        // Card / CardFill, но на DrawingContext.
        public static void FillRound(DrawingContext dc, Rect r, double rad, Brush b)
        {
            if (r.Width <= 0 || r.Height <= 0 || b == null) return;
            dc.DrawRoundedRectangle(b, null, r, ClampRad(r, rad), ClampRad(r, rad));
        }

        public static void StrokeRound(DrawingContext dc, Rect r, double rad, Pen p)
        {
            if (r.Width <= 0 || r.Height <= 0 || p == null) return;
            Rect rr = new Rect(r.X + 0.5, r.Y + 0.5, Math.Max(1, r.Width - 1), Math.Max(1, r.Height - 1));
            dc.DrawRoundedRectangle(null, p, rr, ClampRad(rr, rad), ClampRad(rr, rad));
        }

        public static void FillRoundV(DrawingContext dc, Rect r, double rad, Color top, Color bottom)
        {
            FillRound(dc, r, rad, GradV(top, bottom));
        }

        private static double ClampRad(Rect r, double rad)
        {
            double d = Math.Max(1, Math.Min(rad, Math.Min(r.Width, r.Height) / 2));
            return d;
        }

        // Мягкая тень: несколько полупрозрачных контуров вместо GDI-версии.
        public static void Shadow(DrawingContext dc, Rect r, double rad, int spread)
        {
            for (int i = spread; i >= 1; i--)
            {
                int a = (int)(26.0 * (spread - i + 1) / spread);
                Rect rr = new Rect(r.X - i, r.Y - i + 1, r.Width + i * 2, r.Height + i * 2);
                FillRound(dc, rr, rad + i, B(Color.FromArgb((byte)a, 0, 0, 0)));
            }
        }

        // Заполнение «под контролом» настоящим фоном окна — иначе в углах
        // скруглений виден прямоугольник (та же беда была в WinForms-версии).
        public static void BackdropFill(DrawingContext dc, Rect r, double phaseX, double phaseY, Size host)
        {
            FillRound(dc, r, 0, GradV(BgLift, BgDeep));
            DrawGrid(dc, new Rect(0, 0, Math.Max(1, host.Width), Math.Max(1, host.Height)), phaseX, phaseY);
        }

        public static void DrawGrid(DrawingContext dc, Rect area, double phaseX, double phaseY)
        {
            Pen grid = P(Color.FromArgb(170, 16, 24, 21), 1);
            for (double x = 24 - phaseX % 28; x < area.Right; x += 28)
            {
                if (x < area.Left) continue;
                dc.DrawLine(grid, new Point(x, area.Top), new Point(x, area.Bottom));
            }
            for (double y = 24 - phaseY % 28; y < area.Bottom; y += 28)
            {
                if (y < area.Top) continue;
                dc.DrawLine(grid, new Point(area.Left, y), new Point(area.Right, y));
            }
        }

        // Стеклянная карточка: обводка, блик сверху, заливка градиентом, тень.
        public static void CardFill(DrawingContext dc, Rect r, bool hover, double rad)
        {
            // Тень глубже, а градиент заметнее: на плоском фоне карточки читались
            // как «серые прямоугольники» и интерфейс выглядел бедно.
            Shadow(dc, r, rad, hover ? 8 : 6);
            FillRoundV(dc, r, rad,
                hover ? Blend(GlassHi, Accent, 0.05) : Blend(GlassHi, BgBase, 0.06),
                hover ? Blend(Glass, BgBase, 0.24) : Blend(GlassLo, BgDeep, 0.18));
        }

        public static void Card(DrawingContext dc, Rect r, bool hover, Color accent, double rad)
        {
            // Двойной контур: снаружи мягкий акцент, внутри — тонкая светлая
            // линия по верху. Это даёт «стеклянный» объём вместо плоской рамки.
            StrokeRound(dc, r, rad, P(Alpha(hover ? Blend(BorderHi, accent, 0.35) : Blend(Border, accent, 0.18), hover ? 235 : 170), 1));
            Rect hi = new Rect(r.X + rad / 2, r.Y + 1.5, Math.Max(1, r.Width - rad), 1.5);
            dc.DrawRectangle(GradH(Alpha(Blend(accent, Text, 0.45), hover ? 150 : 105), Alpha(accent, 0)), null, hi);
            Rect glow = new Rect(r.X + rad, r.Y + rad + 2, Math.Max(1, r.Width - rad * 2), 10);
            dc.DrawRectangle(GradV(Alpha(accent, hover ? 26 : 16), Alpha(accent, 0)), null, glow);
        }

        // Заголовок секции: акцентная черта + подпись капсом.
        // rightEdge — правая граница блока, до которой тянется линия-продолжение.
        // Раньше функция пыталась рисовать линию при условии `lineX < x`, но
        // lineX = x + 11 + ширина текста + 10 всегда больше x, поэтому линия
        // не рисовалась НИ РАЗУ, и заголовок повисал отдельной строкой.
        public static double DrawSectionTitle(DrawingContext dc, string text, double x, double y, Color accent, double pixelsPerDip, double rightEdge)
        {
            dc.DrawRectangle(GradV(accent, Alpha(accent, 40)), null, new Rect(x, y, 3, 14));
            FormattedText ft = TextOf(text, UiBoldFace, 11.33, B(Blend(Text, accent, 0.35)), pixelsPerDip);
            dc.DrawText(ft, new Point(x + 11, y - 1));

            // Раньше справа от подписи тянулась тонкая линия «до края карточки».
            // На глаз это читалось как случайный штрих, торчащий из текста
            // (замечание пользователя). Теперь под всей подписью идёт короткая
            // аккуратная черта с затуханием — она подчёркивает заголовок, а не
            // спорит с ним.
            double underW = Math.Min(ft.Width + 26.0, Math.Max(40.0, rightEdge - x - 11));
            double underY = y + 17;
            dc.DrawRectangle(GradH(Alpha(accent, 170), Alpha(accent, 0)),
                             null, new Rect(x + 11, underY, underW, 1.0));
            return y + 24;
        }

        // ---------------- текст ------------------------------------------
        public static FormattedText TextOf(string text, Typeface face, double size, Brush brush, double pixelsPerDip)
        {
            if (text == null) text = "";
            return new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, size, brush, pixelsPerDip);
        }

        public static double Dpi(Visual v)
        {
            try { return VisualTreeHelper.GetDpi(v).PixelsPerDip; } catch { return 1.0; }
        }

        // Глифы-символы для кнопок (без внешних ресурсов) — как в WinForms-теме.
        public static string GlyphPlay { get { return "\u25B6"; } }
        public static string GlyphPause { get { return "\u2016"; } }
        public static string GlyphStop { get { return "\u25A0"; } }
        public static string GlyphShuffle { get { return "\u21C4"; } }
        public static string GlyphTrash { get { return "\u2715"; } }
        public static string GlyphRefresh { get { return "\u21BB"; } }
    }
}