using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace VtolQol.Ui
{
    public enum BtnKind { Glow, Ghost, Danger, Quiet }

    public enum GlyphKind { None, Close, Minimize, Expand, Play, Pause, Prev, Next, Stop, Shuffle }

    // =====================================================================
    // === ГЕОМЕТРИЧЕСКИЕ ГЛИФЫ ============================================
    // =====================================================================
    // Раньше это был GDI-код в Theme.cs: символьные глифы ("✕", "—") в части
    // шрифтов заменяются многоточием или квадратом, поэтому шапка и плеер
    // рисуют значки линиями и треугольниками. Логика точек сохранена 1:1.
    internal static class Glyphs
    {
        public static void Draw(DrawingContext dc, GlyphKind kind, Color color, Size sz)
        {
            if (kind == GlyphKind.None) return;
            double cx = sz.Width / 2, cy = sz.Height / 2;
            double s = Math.Max(4, Math.Min(6, Math.Min(sz.Width, sz.Height) / 4));
            Pen p = UiTheme.P(color, 1.8);
            p.StartLineCap = PenLineCap.Round;
            p.EndLineCap = PenLineCap.Round;

            if (kind == GlyphKind.Close)
            {
                dc.DrawLine(p, new Point(cx - s, cy - s), new Point(cx + s, cy + s));
                dc.DrawLine(p, new Point(cx - s, cy + s), new Point(cx + s, cy - s));
            }
            else if (kind == GlyphKind.Minimize)
            {
                dc.DrawLine(p, new Point(cx - s, cy + s / 2), new Point(cx + s, cy + s / 2));
            }
            else if (kind == GlyphKind.Expand)
            {
                dc.DrawRectangle(null, p, new Rect(cx - s, cy - s, s * 2, s * 2));
            }
            else if (kind == GlyphKind.Play)
            {
                StreamGeometry g = new StreamGeometry();
                using (StreamGeometryContext ctx = g.Open())
                {
                    ctx.BeginFigure(new Point(cx - s + 1, cy - s - 1), true, true);
                    ctx.LineTo(new Point(cx - s + 1, cy + s + 1), true, false);
                    ctx.LineTo(new Point(cx + s + 2, cy), true, false);
                }
                g.Freeze();
                dc.DrawGeometry(UiTheme.B(color), null, g);
            }
            else if (kind == GlyphKind.Pause)
            {
                SolidColorBrush b = UiTheme.B(color);
                dc.DrawRectangle(b, null, new Rect(cx - s, cy - s, Math.Max(2, s - 1), s * 2));
                dc.DrawRectangle(b, null, new Rect(cx + 2, cy - s, Math.Max(2, s - 1), s * 2));
            }
            else if (kind == GlyphKind.Prev || kind == GlyphKind.Next)
            {
                int d = (kind == GlyphKind.Next) ? 1 : -1;
                double x0 = cx - s * d;
                StreamGeometry g = new StreamGeometry();
                using (StreamGeometryContext ctx = g.Open())
                {
                    for (int k = 0; k < 2; k++)
                    {
                        double bx = x0 + k * s * d;
                        ctx.BeginFigure(new Point(bx, cy - s), true, true);
                        ctx.LineTo(new Point(bx, cy + s), true, false);
                        ctx.LineTo(new Point(bx + s * d, cy), true, false);
                    }
                }
                g.Freeze();
                dc.DrawGeometry(UiTheme.B(color), null, g);
            }
            else if (kind == GlyphKind.Stop)
            {
                dc.DrawRectangle(UiTheme.B(color), null, new Rect(cx - s + 1, cy - s + 1, Math.Max(3, (s - 1) * 2), Math.Max(3, (s - 1) * 2)));
            }
            else if (kind == GlyphKind.Shuffle)
            {
                dc.DrawLine(p, new Point(cx - s, cy - s / 2), new Point(cx + s - 2, cy + s / 2));
                dc.DrawLine(p, new Point(cx - s, cy + s / 2), new Point(cx + s - 2, cy - s / 2));
                dc.DrawLine(p, new Point(cx + s - 4, cy + s / 2), new Point(cx + s, cy + s / 2));
                dc.DrawLine(p, new Point(cx + s - 4, cy - s / 2), new Point(cx + s, cy - s / 2));
            }
        }
    }

    // =====================================================================
    // === ПОСЛЕДНИЙ ВВОД: МЫШЬ ИЛИ КЛАВИАТУРА ==============================
    // =====================================================================
    // Штатный фокус-визуал WPF показывает рамку только при навигации с
    // клавиатуры. Своя отрисовка GlowButton этого не знала: после клика мышью
    // кнопка получала фокус и оставалась с акцентным контуром — со стороны это
    // выглядело как «выделение, которое не снимается». PreProcessInput —
    // единственный публичный канал, различающий мышь и клавиатуру (внутренний
    // ShowKeyboardCues у KeyboardNavigation недоступен).
    public static class UiInputMode
    {
        private static bool keyboard;
        private static bool hooked;

        public static bool KeyboardCues
        {
            get
            {
                Hook();
                return keyboard;
            }
        }

        private static void Hook()
        {
            if (hooked) return;
            hooked = true;
            try
            {
                InputManager.Current.PreProcessInput += delegate(object sender, PreProcessInputEventArgs e)
                {
                    if (e.StagingItem == null) return;
                    InputEventArgs args = e.StagingItem.Input;
                    if (args is KeyboardEventArgs) keyboard = true;
                    else if (args is MouseEventArgs) keyboard = false;
                };
            }
            catch { }
        }
    }

    // =====================================================================
    // === КНОПКА В СТИЛЕ ТЕМЫ (Glow / Ghost / Danger / Quiet) ==============
    // =====================================================================
    // Порт GlowButton из Theme.cs. Кнопка рисует себя сама (рамка, градиент,
    // блик, глиф, подпись), поэтому её шаблон в UiStyles.xaml ПУСТОЙ: иначе
    // поверх сработал бы стандартный вид WPF. Текст берётся из Content.
    public class GlowButton : Button
    {
        private BtnKind kind = BtnKind.Glow;
        private GlyphKind vectorGlyph = GlyphKind.None;
        private string glyph = "";
        private Color accent;
        // Акцент назначен снаружи (Danger у «крестика», Warn у «Бэкапа»):
        // при смене палитры его нельзя перетирать общим акцентом темы.
        // Вычисляется в сеттере AccentColor: совпадение с ТЕКУЩИМ акцентом темы
        // означает просьбу «как акцент темы» (так задают основные кнопки
        // почти все окна), а не «закрепи этот цвет». Без этого после правки
        // «крестика» кнопки «Готово»/«Создать» переставали перекрашиваться:
        // в окне «Опции» (там палитру и меняют) они оставались синими, пока
        // галочки уже стали янтарными.
        private bool accentExplicit;

        public GlowButton()
        {
            accent = UiTheme.Accent;
            Focusable = true;
            SnapsToDevicePixels = true;
            Cursor = Cursors.Hand;
            UiTheme.PaletteChanged += delegate
            {
                if (!accentExplicit) accent = UiTheme.Accent;
                InvalidateVisual();
            };
            IsEnabledChanged += OnEnabledChanged;
            // Окно кнопки нужно, чтобы погасить подсветку при его деактивации
            // (поверх открылся «Менеджер ливрей» или другое окно). Loaded, а не
            // конструктор: до подключения к дереву Window.GetWindow даёт null.
            Loaded += delegate { HookHostWindow(); };
            Unloaded += delegate { ApplyHover(false); UnhookHostWindow(); };
            IsVisibleChanged += delegate(object s, DependencyPropertyChangedEventArgs e)
            {
                if (!IsVisible) ApplyHover(false);
            };

            // Единственный надёжный канал смены «мышь над кнопкой»: WPF сам
            // уведомляет об изменении IsMouseOver, тогда как routed-события
            // MouseEnter/MouseLeave теряются (кнопка выключилась под курсором,
            // поверх открылся модальный диалог, курсор ушёл из окна). Без этого
            // подсветка оставалась включённой навсегда — жалоба на «Удалить» в ТРЕКАХ.
            System.ComponentModel.DependencyPropertyDescriptor
                .FromProperty(IsMouseOverProperty, typeof(GlowButton))
                .AddValueChanged(this, delegate { SetHover(IsMouseOver); });
        }

        public BtnKind Kind
        {
            get { return kind; }
            set { kind = value; InvalidateVisual(); }
        }

        public GlyphKind VectorGlyph
        {
            get { return vectorGlyph; }
            set { vectorGlyph = value; InvalidateVisual(); }
        }

        public string Glyph
        {
            get { return glyph; }
            set { glyph = value == null ? "" : value; InvalidateVisual(); }
        }

        public Color AccentColor
        {
            get { return accent; }
            set
            {
                // Равенство текущему акценту темы = «хочу акцент темы» (такие
                // кнопки перекрашиваются вместе с палитрой). Любой другой цвет
                // (Danger, Warn, Cyan, Purple, TextDim) — смысловой, он
                // закрепляется и сменой палитры не перетирается.
                accentExplicit = value != UiTheme.Accent;
                accent = value;
                InvalidateVisual();
            }
        }

        // ------------------------------------------------------------- размер
        // Шаблон кнопки пустой (всю отрисовку делает OnRender), поэтому базовый
        // замер даёт 0×0: кнопка без явных Width/Height в Auto-колонке Grid или в
        // StackPanel не занимала места и просто не рисовалась (OnRender выходит
        // по w<=0). Считаем размер от подписи, как это делала WinForms-кнопка.
        // Явные Width/Height по-прежнему главнее — их применяет MeasureCore уже
        // после MeasureOverride, поэтому существующая вёрстка окон не меняется.
        protected override Size MeasureOverride(Size availableSize)
        {
            base.MeasureOverride(availableSize);
            double w;
            double h = 30;
            if (vectorGlyph != GlyphKind.None)
            {
                w = 24;
            }
            else
            {
                string caption = textOf();
                if (caption.Length == 0)
                {
                    w = 24;
                }
                else
                {
                    FormattedText ft = UiTheme.TextOf(caption, UiTheme.UiBoldFace, UiTheme.UiSize, UiTheme.TextBrush, UiTheme.Dpi(this));
                    w = Math.Ceiling(ft.Width) + 16;
                }
            }
            if (!double.IsInfinity(availableSize.Width)) w = Math.Min(w, Math.Max(0, availableSize.Width));
            if (!double.IsInfinity(availableSize.Height)) h = Math.Min(h, Math.Max(18, availableSize.Height));
            return new Size(w, h);
        }

        // ------------------------------------------------------------- наведение
        // Подсветка управляется СВОИМ флагом, а не только IsMouseOver: в WPF
        // признак «мышь над элементом» иногда не сбрасывается (кнопка была
        // выключена под курсором, поверх окна открывался модальный диалог), и
        // подсветка оставалась навсегда — жаловались на «Удалить», который
        // постоянно горит красным. Поэтому, пока кнопка считает себя
        // подсвеченной, состояние сверяется с реальным положением курсора.
        private bool hoverOn;
        private DispatcherTimer hoverTimer;
        private Window hostWindow;

        // Служебно для --ui-probe: доказать, что подсветка не включается
        // без настоящего курсора над кнопкой.
        internal bool ProbeHoverActive { get { return hoverOn; } }

        // Служебно для --ui-probe: включить/погасить подсветку напрямую (курсора
        // над кнопкой в пробе нет) и тем самым проверить, что смена hover
        // ДЕЙСТВИТЕЛЬНО вызывает перерисовку, а не только меняет поле.
        internal void ProbeSetHover(bool on) { ApplyHover(on); }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out NativePoint p);

        // Реальное положение курсора на экране. Раньше здесь был
        // Mouse.GetPosition(this): он тоже берётся из последнего сообщения мыши,
        // а оно после быстрого ухода за пределы окна остаётся «внутри кнопки».
        // В паре с таким же залипшим IsMouseOver сторож считал, что курсор всё
        // ещё над кнопкой, и подсветка не гасла НИКОГДА — жалоба на
        // «МЕНЕДЖЕР ЛИВРЕЙ» 02.12. GetCursorPos читает систему, а не кэш WPF.
        private bool CursorOver()
        {
            try
            {
                if (!IsVisible || !IsEnabled || ActualWidth <= 0 || ActualHeight <= 0) return false;
                NativePoint p;
                if (!GetCursorPos(out p)) return false;
                // PointToScreen возвращает физические пиксели экрана — та же
                // система координат, что у GetCursorPos (важно при DPI ≠ 100%).
                Point tl = PointToScreen(new Point(0, 0));
                Point br = PointToScreen(new Point(ActualWidth, ActualHeight));
                return p.X >= tl.X - 1 && p.X <= br.X + 1 && p.Y >= tl.Y - 1 && p.Y <= br.Y + 1;
            }
            catch { return false; }
        }

        private void ApplyHover(bool on)
        {
            if (on && !IsEnabled) on = false;
            if (on == hoverOn)
            {
                if (on) StartHoverWatch();
                return;
            }
            hoverOn = on;
            if (on) StartHoverWatch();
            else StopHoverWatch();
            InvalidateVisual();
        }

        private void SetHover(bool on)
        {
            // Включить подсветку можно, только если курсор действительно над
            // кнопкой: событие наведения может прийти и без реального курсора.
            ApplyHover(on && CursorOver());
        }

        // Пока поверх открыто «Менеджер ливрей» (или любое другое окно), main
        // неактивен; подсветка под курсором должна погаснуть сразу, а не ждать,
        // когда WPF соизволит обновить IsMouseOver.
        private void HookHostWindow()
        {
            Window w = Window.GetWindow(this);
            if (ReferenceEquals(w, hostWindow)) return;
            if (hostWindow != null)
            {
                hostWindow.Deactivated -= OnHostDeactivated;
                hostWindow.Activated -= OnHostActivated;
            }
            hostWindow = w;
            if (hostWindow != null)
            {
                hostWindow.Deactivated += OnHostDeactivated;
                hostWindow.Activated += OnHostActivated;
            }
        }

        private void OnHostDeactivated(object sender, EventArgs e)
        {
            ApplyHover(false);
        }

        private void UnhookHostWindow()
        {
            if (hostWindow == null) return;
            hostWindow.Deactivated -= OnHostDeactivated;
            hostWindow.Activated -= OnHostActivated;
            hostWindow = null;
        }

        // При возврате к окну подсветку надо пересчитать по фактическому
        // курсору: IsMouseOver мог остаться true с момента клика, а курсор
        // давно ушёл (или наоборот).
        private void OnHostActivated(object sender, EventArgs e)
        {
            SetHover(IsMouseOver);
        }

        private void StartHoverWatch()
        {
            if (hoverTimer == null)
            {
                // Приоритет Input, а не Background: на Background-очереди тик
                // голодал, пока окно активно перерисовывался (списки, таймер
                // плеера), и сторож не успевал погасить подсветку — курсор уже
                // ушёл, а кнопка оставалась «гореть».
                hoverTimer = new DispatcherTimer(DispatcherPriority.Input);
                hoverTimer.Interval = TimeSpan.FromMilliseconds(120);
                hoverTimer.Tick += delegate
                {
                    // MouseLeave мог не прийти (модальный диалог, окно стало
                    // неактивным, кнопка выключилась под курсором) — гасим
                    // подсветку сами, как только курсор вышел за кнопку.
                    bool should = IsVisible && IsEnabled && IsMouseOver && CursorOver();
                    if (should == hoverOn)
                    {
                        if (!should) StopHoverWatch();
                        return;
                    }
                    ApplyHover(should);
                };
            }
            if (!hoverTimer.IsEnabled) hoverTimer.Start();
        }

        private void StopHoverWatch()
        {
            if (hoverTimer != null) hoverTimer.Stop();
        }

        protected override void OnMouseEnter(MouseEventArgs e) { base.OnMouseEnter(e); SetHover(true); }
        protected override void OnMouseLeave(MouseEventArgs e) { base.OnMouseLeave(e); ApplyHover(false); }

        // Выключенная кнопка не должна светиться, а включённая под курсором —
        // должна (иначе приходится выводить мышь и вводить снова).
        private void OnEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (!IsEnabled) ApplyHover(false);
            else SetHover(IsMouseOver);
            // Перерисовка обязательна ВСЕГДА, а не только при смене подсветки:
            // цвет неактивной кнопки отличается от активной, а ApplyHover при
            // неизменном hoverOn выходит молча — кнопка оставалась «активной»
            // по цвету после выключения под курсором.
            InvalidateVisual();
        }

        protected override void OnMouseDown(MouseButtonEventArgs e) { base.OnMouseDown(e); InvalidateVisual(); }
        protected override void OnMouseUp(MouseButtonEventArgs e) { base.OnMouseUp(e); InvalidateVisual(); }

        // Смена фокуса не помечена AffectsRender (своя отрисовка), поэтому
        // контур появлялся/исчезал только при случайной перерисовке.
        protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
        {
            base.OnGotKeyboardFocus(e);
            InvalidateVisual();
        }

        protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
        {
            base.OnLostKeyboardFocus(e);
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            // Полностью своя отрисовка: base.OnRender не нужен (шаблон пустой).
            double w = ActualWidth, h = ActualHeight;
            if (w <= 0 || h <= 0) return;
            Rect r = new Rect(0, 0, Math.Max(1, w - 1), Math.Max(1, h - 1));
            bool hover = hoverOn;
            bool press = IsPressed;
            bool enabled = IsEnabled;
            Color acc = accent;

            Color top, bottom, textColor;
            switch (kind)
            {
                case BtnKind.Glow:
                    top = UiTheme.Blend(UiTheme.GlassHi, acc, press ? 0.14 : 0.26);
                    bottom = UiTheme.Blend(UiTheme.Glass, acc, press ? 0.08 : 0.16);
                    textColor = UiTheme.Text;
                    break;
                case BtnKind.Danger:
                    // hover у Danger обязан быть различим и ОБРАТИМ: раньше заливка
                    // зависела только от нажатия, поэтому «подсветка загорелась и не
                    // погасла» выглядела как залипший красный.
                    top = UiTheme.Blend(UiTheme.Danger, UiTheme.BgDeep, press ? 0.38 : (hover ? 0.12 : 0.26));
                    bottom = UiTheme.Blend(UiTheme.Danger, UiTheme.BgDeep, press ? 0.58 : (hover ? 0.32 : 0.46));
                    textColor = UiTheme.Text;
                    break;
                case BtnKind.Quiet:
                    top = hover ? UiTheme.GlassHi : UiTheme.Glass;
                    bottom = hover ? UiTheme.Glass : UiTheme.GlassLo;
                    textColor = UiTheme.TextDim;
                    break;
                default:
                    top = hover ? UiTheme.GlassHi : UiTheme.Glass;
                    bottom = hover ? UiTheme.Glass : UiTheme.GlassLo;
                    textColor = UiTheme.Text;
                    break;
            }

            if (!enabled)
            {
                top = UiTheme.Alpha(UiTheme.GlassLo, 140);
                bottom = UiTheme.Alpha(UiTheme.GlassLo, 110);
                textColor = UiTheme.TextMute;
            }

            UiTheme.FillRoundV(dc, r, UiTheme.RSm, top, bottom);

            // Выключенная кнопка больше не «светит» акцентом: раньше у Danger
            // («Удалить») рамка и верхний блик рисовались красным даже в
            // неактивном состоянии, и кнопка читалась как постоянно зажжённая.
            if (!enabled)
            {
                UiTheme.StrokeRound(dc, r, UiTheme.RSm, UiTheme.P(UiTheme.Alpha(UiTheme.Border, 170), 1));
                DrawContent(dc, w, h, textColor);
                return;
            }

            if (kind == BtnKind.Glow || kind == BtnKind.Danger)
                UiTheme.StrokeRound(dc, r, UiTheme.RSm, UiTheme.P(UiTheme.Alpha(acc, hover ? 200 : 150), 1));
            else
                UiTheme.StrokeRound(dc, r, UiTheme.RSm, UiTheme.P(UiTheme.Alpha(hover ? UiTheme.BorderHi : UiTheme.Border, kind == BtnKind.Quiet ? 150 : 220), 1));

            // Мягкий блик сверху (1 px) — вместо рамки.
            Rect hi = new Rect(UiTheme.RSm / 2 + 1, 1, Math.Max(1, r.Width - UiTheme.RSm), 1);
            dc.DrawRectangle(UiTheme.GradH(UiTheme.Alpha(acc, hover ? 90 : 55), UiTheme.Alpha(acc, 0)), null, hi);

            // Клавиатурный фокус: у пустого шаблона штатной рамки фокуса нет,
            // и при обходе Tab не видно, на какой кнопке стоит фокус. Рисуем
            // тонкий акцентный контур внутри плашки (Enter/Space работают и так).
            // Только при вводе с клавиатуры: после клика мышью фокус тоже
            // ставится, но контур не должен оставаться «выделением» навсегда.
            if (IsKeyboardFocused && UiInputMode.KeyboardCues)
                UiTheme.StrokeRound(dc, new Rect(3, 3, Math.Max(1, r.Width - 5), Math.Max(1, r.Height - 5)),
                    UiTheme.RSm - 1, UiTheme.P(UiTheme.Alpha(acc, 220), 1));

            DrawContent(dc, w, h, textColor);
        }

        // Глиф или подпись поверх плашки.
        private void DrawContent(DrawingContext dc, double w, double h, Color textColor)
        {
            if (vectorGlyph != GlyphKind.None)
            {
                Glyphs.Draw(dc, vectorGlyph, textColor, new Size(w, h));
                return;
            }

            string caption = textOf();
            if (caption.Length == 0) return;
            double dpi = UiTheme.Dpi(this);
            FormattedText ft = UiTheme.TextOf(caption, UiTheme.UiBoldFace, UiTheme.UiSize, UiTheme.B(textColor), dpi);
            ft.MaxTextWidth = Math.Max(1, w - 16);
            ft.Trimming = TextTrimming.CharacterEllipsis;
            dc.DrawText(ft, new Point((w - Math.Min(ft.Width, ft.MaxTextWidth)) / 2, (h - ft.Height) / 2));
        }

        private string textOf()
        {
            string body = Content as string;
            if (body == null)
            {
                TextBlock tb = Content as TextBlock;
                if (tb != null) body = tb.Text;
            }
            if (body == null) body = "";
            if (glyph.Length == 0) return body;
            if (body.Length == 0) return glyph;
            return glyph + "  " + body;
        }
    }

    // =====================================================================
    // === СТЕКЛЯННАЯ КАРТОЧКА ============================================
    // =====================================================================
    public class GlassCard : ContentControl
    {
        private bool hover;
        private Color accent;
        private string sectionTitle = "";
        private bool drawTitle;

        public GlassCard()
        {
            accent = UiTheme.Accent;
            Padding = new Thickness(UiTheme.Pad);
            UiTheme.PaletteChanged += delegate { accent = UiTheme.Accent; InvalidateVisual(); };
        }

        public Color AccentColor
        {
            get { return accent; }
            set { accent = value; InvalidateVisual(); }
        }

        public bool DrawTitle
        {
            get { return drawTitle; }
            set { drawTitle = value; InvalidateVisual(); }
        }

        public string SectionTitle
        {
            get { return sectionTitle; }
            set { sectionTitle = value == null ? "" : value; InvalidateVisual(); }
        }

        protected override void OnMouseEnter(MouseEventArgs e) { base.OnMouseEnter(e); hover = true; InvalidateVisual(); }
        protected override void OnMouseLeave(MouseEventArgs e) { base.OnMouseLeave(e); hover = false; InvalidateVisual(); }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w <= 2 || h <= 2) return;
            Rect r = new Rect(2, 2, Math.Max(1, w - 5), Math.Max(1, h - 5));
            UiTheme.CardFill(dc, r, hover, UiTheme.R);
            UiTheme.Card(dc, r, hover, accent, UiTheme.R);
            if (drawTitle && sectionTitle.Length > 0)
                UiTheme.DrawSectionTitle(dc, sectionTitle, r.X + UiTheme.Pad, r.Y + UiTheme.Pad - 4, accent, UiTheme.Dpi(this), r.Right - UiTheme.Pad);
        }
    }

    // =====================================================================
    // === ЧЕКБОКС В СТИЛЕ ТЕМЫ ===========================================
    // =====================================================================
    public class ThemeCheck : CheckBox
    {
        private bool hover;
        private Color accent;

        public ThemeCheck()
        {
            accent = UiTheme.Accent;
            Cursor = Cursors.Hand;
            // Шаблон чекбокса ПУСТОЙ (всё рисует OnRender), поэтому размер задаётся
            // замером. MeasureOverride ниже считает ширину от подписи, но родитель
            // может отдать нулевую ширину (Auto-колонка, Canvas, узкая ячейка) —
            // тогда контрол схлопывался в 0×0, OnRender выходил по w<=0, и галочка
            // просто НЕ РИСОВАЛАСЬ. MinWidth — жёсткая нижняя граница на такой
            // случай: 28 = 18 под галочку + 8 отступ + 2.
            // Почему 28, а не 140: MinWidth в WPF СИЛЬНЕЕ явного Width (проверено
            // отдельным опытом: Width=120 + MinWidth=140 → ActualWidth=140).
            // Широкая граница растянула бы чекбокс «нативные .vtr» в «Статистике»
            // (там Width=120) и сдвинула тулбар — визуальный вид галочки не меняем.
            // Галочка рисуется в OnRender по IsChecked, но IsChecked НЕ помечен
            // AffectsRender (у штатного CheckBox вид меняют триггеры шаблона, а
            // шаблон здесь пустой). Без принудительной перерисовки первый клик
            // менял состояние молча, и галка появлялась только когда что-то
            // вызывало InvalidateVisual — обычно следующее наведение мыши.
            System.ComponentModel.DependencyPropertyDescriptor
                .FromProperty(IsCheckedProperty, typeof(ThemeCheck))
                .AddValueChanged(this, delegate { InvalidateVisual(); });
            System.ComponentModel.DependencyPropertyDescriptor
                .FromProperty(IsMouseOverProperty, typeof(ThemeCheck))
                .AddValueChanged(this, delegate
                {
                    // Поле hover синхронизируется с IsMouseOver, а не только с
                    // OnMouseEnter/OnMouseLeave: routed-события теряются так же,
                    // как и у кнопок, и рамка оставалась подсвеченной.
                    hover = IsMouseOver;
                    InvalidateVisual();
                });
            IsEnabledChanged += delegate { InvalidateVisual(); };

            MinWidth = 28;
            UiTheme.PaletteChanged += delegate { accent = UiTheme.Accent; InvalidateVisual(); };
        }

        public Color AccentColor
        {
            get { return accent; }
            set { accent = value; InvalidateVisual(); }
        }

        protected override void OnMouseEnter(MouseEventArgs e) { base.OnMouseEnter(e); hover = true; InvalidateVisual(); }
        protected override void OnMouseLeave(MouseEventArgs e) { base.OnMouseLeave(e); hover = false; InvalidateVisual(); }

        // Тот же корень, что и у GlowButton: шаблон в UiStyles.xaml пустой (весь
        // вид рисует OnRender), поэтому базовый замер возвращает 0×0. В settings
        // у чекбоксов стоит явный Width, и это скрывало проблему, а в Auto-колонке
        // (браузер серверов, chkHideFull) чекбокс получал ширину 0, OnRender
        // выходил по w<=0 — галочка с подписью не рисовалась вообще (в эталоне
        // _audit\base\probe_servers.txt строки ThemeCheck нет, хотя остальные
        // элементы этой сетки есть). Считаем ширину сами: 18 под галочку + 8 зазор
        // + подпись. Явные Width/Height, как и у кнопки, остаются главнее.
        protected override Size MeasureOverride(Size availableSize)
        {
            base.MeasureOverride(availableSize);
            double textW = 0;
            string caption = Content as string;
            if (!string.IsNullOrEmpty(caption))
            {
                FormattedText ft = UiTheme.TextOf(caption, UiTheme.UiFace, UiTheme.UiSize, UiTheme.TextBrush, UiTheme.Dpi(this));
                textW = ft.Width;
            }
            double w = Math.Ceiling(26 + textW) + 2;
            double h = 24;
            if (!double.IsInfinity(availableSize.Width)) w = Math.Min(w, Math.Max(0, availableSize.Width));
            if (!double.IsInfinity(availableSize.Height)) h = Math.Min(h, Math.Max(18, availableSize.Height));
            return new Size(w, h);
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w <= 0 || h <= 0) return;
            double dpi = UiTheme.Dpi(this);

            // Прозрачная подложка на всю площадь: шаблон пустой, поэтому без неё
            // WPF hit-test попадает только в нарисованные квадратик и подпись, а клик
            // в зазоре между ними или в остатке ширины уходил родителю (тот же урок,
            // что с таймлайном и SeekBar). Невидимая кисть участвует в hit-test.
            dc.DrawRectangle(System.Windows.Media.Brushes.Transparent, null, new Rect(0, 0, w, h));

            Rect box = new Rect(0, Math.Max(0, (h - 18) / 2), 18, 18);
            bool on = IsChecked == true;
            UiTheme.FillRound(dc, box, 5, UiTheme.B(on ? UiTheme.Alpha(accent, 210) : UiTheme.Glass));
            Color edge = on ? accent : (hover ? UiTheme.BorderHi : UiTheme.Border);
            UiTheme.StrokeRound(dc, box, 5, UiTheme.P(edge, 1.2));

            if (on)
            {
                Pen p = UiTheme.P(UiTheme.BgDeep, 2.2);
                p.StartLineCap = PenLineCap.Round;
                p.EndLineCap = PenLineCap.Round;
                dc.DrawLine(p, new Point(box.X + 4.5, box.Y + 9.5), new Point(box.X + 7.5, box.Y + 12.5));
                dc.DrawLine(p, new Point(box.X + 7.5, box.Y + 12.5), new Point(box.X + 13.5, box.Y + 5.5));
            }

            string caption = Content as string;
            if (string.IsNullOrEmpty(caption)) return;
            FormattedText ft = UiTheme.TextOf(caption, UiTheme.UiFace, UiTheme.UiSize,
                UiTheme.B(IsEnabled ? UiTheme.Text : UiTheme.TextMute), dpi);
            ft.MaxTextWidth = Math.Max(10, w - 28);
            ft.Trimming = TextTrimming.CharacterEllipsis;
            dc.DrawText(ft, new Point(26, (h - ft.Height) / 2));
        }
    }

    // =====================================================================
    // === ПОЛЕ ВВОДА В СТИЛЕ ТЕМЫ =========================================
    // =====================================================================
    // Порт GlassTextBox: рамка темы, акцент при фокусе, подсказка вместо
    // пустого поля. В отличие от WinForms-версии это настоящий TextBox (с
    // выделением, контекстным меню и т.п.), а оформление задано шаблоном в
    // UiStyles.xaml — так не приходится дублировать логику ввода.
    public class UiTextBox : TextBox
    {
        public static readonly DependencyProperty PlaceholderProperty =
            DependencyProperty.Register("Placeholder", typeof(string), typeof(UiTextBox),
                new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));

        public UiTextBox()
        {
            SnapsToDevicePixels = true;
            Background = UiTheme.GlassBrush;
            Foreground = UiTheme.TextBrush;
            CaretBrush = UiTheme.TextBrush;
            SelectionBrush = UiTheme.AccentBrush;
        }

        public string Placeholder
        {
            get { return (string)GetValue(PlaceholderProperty); }
            set { SetValue(PlaceholderProperty, value); }
        }
    }

    // =====================================================================
    // === МНОГОСТРОЧНОЕ ПОЛЕ (журнал, лог, диагностика) ====================
    // =====================================================================
    // Отдельный тип от UiTextBox: там содержимое центрируется по вертикали
    // (одна строка), а здесь нужен обычный прокручиваемый textarea с тёмным
    // фоном. Оформление — шаблон в UiStyles.xaml.
    public class UiTextArea : TextBox
    {
        public UiTextArea()
        {
            SnapsToDevicePixels = true;
            AcceptsReturn = true;
            AcceptsTab = false;
            IsReadOnly = true;
            TextWrapping = TextWrapping.NoWrap;
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            VerticalContentAlignment = VerticalAlignment.Top;
            Background = UiTheme.GlassLoBrush;
            Foreground = UiTheme.TextBrush;
            CaretBrush = UiTheme.TextBrush;
            SelectionBrush = UiTheme.AccentBrush;
            FontFamily = UiTheme.MonoFamily;
            FontSize = 11.33;
        }
    }

    // =====================================================================
    // === ПОЛОСА ПЕРЕМОТКИ / ПРОГРЕССА ====================================
    // =====================================================================
    public class SeekBar : Control
    {
        private double max = 1.0;
        private double val = 0.0;
        private bool showThumb = true;
        private bool dragging;
        private bool hover;
        private Color accent;

        public event EventHandler ValueChanged;

        // Начало и конец перетаскивания ползунка. Вызывающему коду они нужны,
        // чтобы на время проводки поставить трек на паузу и потом продолжить
        // с новой позиции (MCI командой seek останавливает воспроизведение).
        public event EventHandler DragStarted;
        public event EventHandler DragCompleted;

        public SeekBar()
        {
            accent = UiTheme.Accent;
            Height = 22;
            Cursor = Cursors.Hand;
            UiTheme.PaletteChanged += delegate { accent = UiTheme.Accent; InvalidateVisual(); };
        }

        public double Max
        {
            get { return max; }
            set
            {
                // NaN и отрицательная длина — не «пусть будет»: при max = NaN
                // перетаскивание записывало в Value NaN, а оттуда он уходил в
                // MCI-seek плеера. Приводим к 0 («длины нет»), отрисовка это
                // уже понимает (`max > 0 ? ... : 0`).
                max = (double.IsNaN(value) || value < 0) ? 0 : value;
                if (val > max) val = max;
                InvalidateVisual();
            }
        }

        public double Value
        {
            get { return val; }
            set { val = value; InvalidateVisual(); }
        }

        public bool ShowThumb
        {
            get { return showThumb; }
            set { showThumb = value; InvalidateVisual(); }
        }

        // Идёт ли сейчас перетаскивание ползунка. Нужно вызывающему коду:
        // таймер плеера не должен затирать позицию, пока пользователь ведёт
        // полосу (в WinForms-версии это делал флаг seekDragging).
        public bool IsDragging
        {
            get { return dragging; }
        }

        public Color AccentColor
        {
            get { return accent; }
            set { accent = value; InvalidateVisual(); }
        }

        private double RatioFromX(double x)
        {
            double pad = 8;
            double span = Math.Max(1, ActualWidth - pad * 2);
            double t = (x - pad) / span;
            if (t < 0) t = 0;
            if (t > 1) t = 1;
            return t;
        }

        protected override void OnMouseDown(MouseButtonEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.ChangedButton != MouseButton.Left) return;
            dragging = true;
            CaptureMouse();
            // Сначала сообщаем «начали перетаскивание» (плеер ставит трек на
            // паузу), только потом меняем значение — иначе первый же сдвиг
            // шёл бы ещё при играющем звуке.
            EventHandler start = DragStarted;
            if (start != null) start(this, EventArgs.Empty);
            val = RatioFromX(e.GetPosition(this).X) * max;
            InvalidateVisual();
            RaiseChanged();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            hover = true;
            if (dragging)
            {
                val = RatioFromX(e.GetPosition(this).X) * max;
                RaiseChanged();
            }
            InvalidateVisual();
        }

        protected override void OnMouseLeave(MouseEventArgs e) { base.OnMouseLeave(e); hover = false; InvalidateVisual(); }

        protected override void OnMouseUp(MouseButtonEventArgs e)
        {
            base.OnMouseUp(e);
            bool wasDragging = dragging;
            dragging = false;
            ReleaseMouseCapture();
            InvalidateVisual();
            if (!wasDragging) return;
            EventHandler done = DragCompleted;
            if (done != null) done(this, EventArgs.Empty);
        }

        // Захват мыши может пропасть без MouseUp: Alt+Tab, открытие модального
        // диалога, отключение второго монитора. Раньше в этом случае dragging
        // оставался true и DragCompleted не приходил НИКОГДА — плеер ставил трек
        // на паузу перед перемоткой и больше его не возобновлял. Завершаем
        // перетаскивание сами (в OnMouseUp dragging уже сброшен, поэтому
        // повторного события не будет).
        protected override void OnLostMouseCapture(MouseEventArgs e)
        {
            base.OnLostMouseCapture(e);
            if (!dragging) return;
            dragging = false;
            InvalidateVisual();
            EventHandler done = DragCompleted;
            if (done != null) done(this, EventArgs.Empty);
        }

        private void RaiseChanged()
        {
            EventHandler h = ValueChanged;
            if (h != null) h(this, EventArgs.Empty);
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w <= 2 || h <= 2) return;

            // Прозрачная заливка на всю площадь контрола. В WPF клик попадает
            // только в реально нарисованную геометрию: у полосы высотой 22 px
            // видна лишь дорожка 6 px, и клик мимо неё уходил родителю —
            // перемотка не срабатывала вообще (в WinForms-версии хит-тест
            // покрывал весь контрол). Transparent-заливка возвращает это
            // поведение, ничего не перекрашивая.
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));

            double pad = 8, trackH = 6;
            double y = (h - trackH) / 2;
            Rect track = new Rect(pad, y, Math.Max(2, w - pad * 2), trackH);

            UiTheme.FillRound(dc, track, trackH / 2, UiTheme.B(UiTheme.Glass));
            UiTheme.StrokeRound(dc, track, trackH / 2, UiTheme.P(UiTheme.Border, 1));

            double ratio = max > 0 ? Math.Max(0, Math.Min(1, val / max)) : 0;
            double fillW = track.Width * ratio;
            if (fillW > 2)
            {
                Rect fill = new Rect(track.X, track.Y, fillW, trackH);
                UiTheme.FillRoundV(dc, fill, trackH / 2, UiTheme.Alpha(accent, 230), UiTheme.Alpha(accent, 150));
                UiTheme.FillRound(dc, new Rect(fill.X, fill.Y, Math.Min(3, fill.Width), fill.Height), trackH / 2, UiTheme.B(UiTheme.Alpha(accent, 255)));
            }

            if (!showThumb) return;
            double cx = track.X + fillW, cy = track.Y + trackH / 2;
            double rr = dragging ? 7 : (hover ? 6 : 5);
            dc.DrawEllipse(UiTheme.B(UiTheme.Alpha(accent, 60)), null, new Point(cx, cy), rr + 2, rr + 2);
            dc.DrawEllipse(UiTheme.B(UiTheme.Text), null, new Point(cx, cy), rr, rr);
        }
    }

    // =====================================================================
    // === ФОН ОКНА (плоский / градиент / градиент с сеткой и HUD-рамкой) ===
    // =====================================================================
    // Тот же «чертёжный» фон, что главное окно рисовало в PaintHudBackground.
    // Живёт в шапке ChromeWindow, поэтому любое окно получает его бесплатно.
    // Режим важен для точности переноса: у диалогов в WinForms-версии фон был
    // плоским (BgBase), сетка и HUD-рамка — только у главного окна.
    public enum BackdropMode { Flat, Gradient, Hud }

    public class UiBackdrop : FrameworkElement
    {
        public static readonly DependencyProperty ShowHudFrameProperty =
            DependencyProperty.Register("ShowHudFrame", typeof(bool), typeof(UiBackdrop),
                new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty ModeProperty =
            DependencyProperty.Register("Mode", typeof(BackdropMode), typeof(UiBackdrop),
                new FrameworkPropertyMetadata(BackdropMode.Flat, FrameworkPropertyMetadataOptions.AffectsRender));

        public bool ShowHudFrame
        {
            get { return (bool)GetValue(ShowHudFrameProperty); }
            set { SetValue(ShowHudFrameProperty, value); }
        }

        public BackdropMode Mode
        {
            get { return (BackdropMode)GetValue(ModeProperty); }
            set { SetValue(ModeProperty, value); }
        }

        public UiBackdrop()
        {
            UiTheme.PaletteChanged += delegate { InvalidateVisual(); };
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w <= 0 || h <= 0) return;
            Rect rc = new Rect(0, 0, w, h);

            // Фон всех окон — мягкий градиент «стекла» с виньеткой и редкой
            // сеткой. Плоский вариант оставлен только для окон-служебных
            // (инспектор данных), где нужен максимально нейтральный фон под
            // длинным текстом.
            if (Mode == BackdropMode.Flat)
            {
                dc.DrawRectangle(UiTheme.BgBaseBrush, null, rc);
                return;
            }

            dc.DrawRectangle(UiTheme.GradV(UiTheme.BgLift, UiTheme.BgDeep), null, rc);
            UiTheme.DrawGrid(dc, rc, 0, 0);

            // Виньетка по краям: чуть затемняет периметр и «собирает» окно,
            // из-за чего панели читаются как лежащие НА фоне, а не в нём.
            double edge = Math.Max(24.0, Math.Min(w, h) * 0.22);
            RadialGradientBrush vignette = new RadialGradientBrush();
            vignette.GradientOrigin = new Point(0.5, 0.45);
            vignette.Center = new Point(0.5, 0.45);
            vignette.RadiusX = 0.75;
            vignette.RadiusY = 0.75;
            vignette.GradientStops.Add(new GradientStop(UiTheme.Alpha(UiTheme.BgDeep, 0), 0.55));
            vignette.GradientStops.Add(new GradientStop(UiTheme.Alpha(UiTheme.BgDeep, 120), 1.0));
            vignette.Freeze();
            dc.DrawRectangle(vignette, null, rc);

            // Верхняя световая полоса: имитация блика на «стекле».
            Rect glare = new Rect(0, 0, w, Math.Min(edge, 90));
            dc.DrawRectangle(UiTheme.GradV(UiTheme.Alpha(UiTheme.Accent, 16), UiTheme.Alpha(UiTheme.Accent, 0)), null, glare);

            if (!ShowHudFrame || Mode != BackdropMode.Hud || w < 40 || h < 30) return;

            // HUD-рамка и уголки: те же отступы, что в главном окне WinForms.
            Pen hud = UiTheme.P(UiTheme.Blend(UiTheme.Border, UiTheme.Accent, 0.22), 1);
            dc.DrawRectangle(null, hud, new Rect(10.5, 8.5, w - 21, h - 17));

            Pen corner = UiTheme.P(UiTheme.Blend(UiTheme.Accent, UiTheme.BgDeep, 0.12), 2);
            double l = 10, t = 8, r = w - 11, b = h - 9, len = 14;
            dc.DrawLine(corner, new Point(l, t), new Point(l + len, t));
            dc.DrawLine(corner, new Point(l, t), new Point(l, t + len));
            dc.DrawLine(corner, new Point(r, t), new Point(r - len, t));
            dc.DrawLine(corner, new Point(r, t), new Point(r, t + len));
            dc.DrawLine(corner, new Point(l, b), new Point(l + len, b));
            dc.DrawLine(corner, new Point(l, b), new Point(l, b - len));
            dc.DrawLine(corner, new Point(r, b), new Point(r - len, b));
            dc.DrawLine(corner, new Point(r, b), new Point(r, b - len));
        }
    }
}