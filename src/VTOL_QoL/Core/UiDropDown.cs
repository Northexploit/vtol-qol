using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace VtolQol.Ui
{
    // =====================================================================
    // === ВЫПАДАЮЩИЙ СПИСОК В СТИЛЕ ТЕМЫ (UiDropDown) ======================
    // =====================================================================
    // Замена WinForms-паттерна «ComboBox + Theme.StyleCombo». Системный список
    // WPF рисует светлую плашку и свою рамку; чтобы не переписывать шаблон
    // ComboBox целиком (там ToggleButton, ItemsPresenter, ScrollViewer и
    // десяток состояний), список открывается в Popup, как это уже сделано
    // для выбора палитры. Поведение для вызывающего кода простое:
    // Items, SelectedIndex, SelectedText, SelectionChanged.
    //
    // Отличие от системного ComboBox: список НЕ раскрывается вниз поверх окна
    // за его пределами при нехватке места (Popup сам выбирает сторону), и в
    // нём нет прокрутки — для наших списков (устройства аудио, 4 палитры)
    // это не нужно; если понадобится длинный список, добавлять ScrollViewer.
    public class UiDropDown : Button
    {
        private readonly List<string> items = new List<string>();
        private int selectedIndex = -1;

        public event EventHandler SelectionChanged;

        public UiDropDown()
        {
            Cursor = Cursors.Hand;
            Height = 30;
            Focusable = false;
        }

        public List<string> Items { get { return items; } }

        public int SelectedIndex
        {
            get { return selectedIndex; }
            set
            {
                if (items.Count == 0) { selectedIndex = -1; InvalidateVisual(); return; }
                int v = Math.Max(0, Math.Min(items.Count - 1, value));
                if (v == selectedIndex) return;
                selectedIndex = v;
                InvalidateVisual();
            }
        }

        public string SelectedText
        {
            get { return (selectedIndex >= 0 && selectedIndex < items.Count) ? items[selectedIndex] : ""; }
        }

        // Присвоение без вызова события: так заполняются списки при открытии окна.
        public void SetItems(IEnumerable<string> values, int index)
        {
            items.Clear();
            if (values != null) items.AddRange(values);
            selectedIndex = items.Count == 0 ? -1 : Math.Max(0, Math.Min(items.Count - 1, index));
            InvalidateVisual();
        }

        protected override void OnMouseEnter(MouseEventArgs e) { base.OnMouseEnter(e); InvalidateVisual(); }
        protected override void OnMouseLeave(MouseEventArgs e) { base.OnMouseLeave(e); InvalidateVisual(); }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w <= 1 || h <= 1) return;
            bool hover = IsMouseOver;
            Rect r = new Rect(0, 0, w - 1, h - 1);

            UiTheme.FillRoundV(dc, r, UiTheme.RSm, hover ? UiTheme.GlassHi : UiTheme.Glass, UiTheme.GlassLo);
            UiTheme.StrokeRound(dc, r, UiTheme.RSm, UiTheme.P(hover ? UiTheme.BorderHi : UiTheme.Border, 1));

            string text = SelectedText;
            if (text.Length == 0) text = "";
            FormattedText ft = UiTheme.TextOf(text, UiTheme.UiFace, UiTheme.UiSize, UiTheme.TextBrush, UiTheme.Dpi(this));
            ft.MaxTextWidth = Math.Max(10, w - 34);
            ft.Trimming = TextTrimming.CharacterEllipsis;
            dc.DrawText(ft, new Point(10, (h - ft.Height) / 2));

            double ax = w - 16, ay = h / 2 - 1;
            Pen p = UiTheme.P(UiTheme.TextDim, 1.6);
            p.StartLineCap = PenLineCap.Round;
            p.EndLineCap = PenLineCap.Round;
            dc.DrawLine(p, new Point(ax - 4, ay), new Point(ax, ay + 4));
            dc.DrawLine(p, new Point(ax, ay + 4), new Point(ax + 4, ay));
        }

        protected override void OnClick()
        {
            base.OnClick();
            if (items.Count == 0) return;
            OpenList();
        }

        private void OpenList()
        {
            Popup pop = new Popup();
            pop.PlacementTarget = this;
            pop.Placement = PlacementMode.Bottom;
            pop.StaysOpen = false;
            pop.AllowsTransparency = true;

            Border frame = new Border();
            frame.Background = UiTheme.GlassLoBrush;
            frame.BorderBrush = UiTheme.BorderHiBrush;
            frame.BorderThickness = new Thickness(1);
            frame.CornerRadius = new CornerRadius(UiTheme.RSm);
            frame.Padding = new Thickness(4);

            StackPanel list = new StackPanel();
            // Ширина пунктов: не уже самого поля и не меньше 240 px — иначе
            // длинные подписи (устройства VR-аудио, названия треков) ужимались
            // до многоточия в узком Popup'е.
            list.MinWidth = Math.Max(240, ActualWidth - 8);
            frame.Child = list;

            for (int i = 0; i < items.Count; i++)
            {
                int idx = i;
                GlowButton b = new GlowButton();
                b.Kind = (i == selectedIndex) ? BtnKind.Glow : BtnKind.Ghost;
                b.Content = items[i];
                b.Height = 30;
                b.MinWidth = list.MinWidth - 8;
                b.Margin = new Thickness(0, 2, 0, 2);
                b.Click += delegate
                {
                    pop.IsOpen = false;
                    if (idx == selectedIndex) return;
                    selectedIndex = idx;
                    InvalidateVisual();
                    EventHandler h = SelectionChanged;
                    if (h != null) h(this, EventArgs.Empty);
                };
                list.Children.Add(b);
            }

            pop.Child = frame;

            // Esc закрывает список, как системный ComboBox. Popup сам Esc не
            // ловит, а само поле Focusable=false — поэтому подписка на окно,
            // пока список открыт, и снятие её при закрытии (иначе подписки
            // копились на каждом открытии списка).
            Window owner = Window.GetWindow(this);
            KeyEventHandler escHandler = null;
            if (owner != null)
            {
                escHandler = delegate(object s, KeyEventArgs ke)
                {
                    if (ke.Key != Key.Escape) return;
                    pop.IsOpen = false;
                    ke.Handled = true;
                };
                owner.PreviewKeyDown += escHandler;
            }
            if (escHandler != null)
            {
                KeyEventHandler handler = escHandler;
                pop.Closed += delegate { owner.PreviewKeyDown -= handler; };
            }

            pop.IsOpen = true;
        }
    }
}