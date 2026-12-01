using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace VtolQol.Ui
{
    // =====================================================================
    // === ВЫБОР ПАЛИТРЫ (свой выпадающий список вместо ComboBox) ===========
    // =====================================================================
    // Порт PaletteSelector + PaletteList из SettingsDialogForm. Системный
    // ComboBox даже с тёмным фоном рисует белый список — в WinForms-версии
    // поэтому был свой контрол с отдельным безрамочным окном. В WPF вместо
    // второго окна используется Popup: он не крадёт фокус у приложения и не
    // требует позиционирования по экранным координатам.
    //
    // Смена палитры применяется сразу (как и раньше): сохраняем в settings.ini,
    // перекрашиваем WinForms-тему (пока она жива) и WPF-тему.
    public class PaletteSelector : Button
    {
        public PaletteSelector()
        {
            Cursor = Cursors.Hand;
            Height = 34;
            Focusable = false;
        }

        public event EventHandler PaletteChanged;

        protected override void OnMouseEnter(MouseEventArgs e) { base.OnMouseEnter(e); InvalidateVisual(); }
        protected override void OnMouseLeave(MouseEventArgs e) { base.OnMouseLeave(e); InvalidateVisual(); }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w <= 1 || h <= 1) return;
            bool hover = IsMouseOver;
            Rect r = new Rect(0, 0, w - 1, h - 1);

            // Наведение раньше не читалось: обе ветки тернарника были одинаковыми
            // (`hover ? GlassHi : GlassHi`), поэтому подсветки не было вовсе —
            // в отличие от UiDropDown, где она есть. Ниже — реальные ветки.
            UiTheme.FillRoundV(dc, r, UiTheme.RSm, hover ? UiTheme.GlassHi : UiTheme.Glass, UiTheme.Glass);
            UiTheme.StrokeRound(dc, r, UiTheme.RSm, UiTheme.P(hover ? UiTheme.BorderHi : UiTheme.Border, 1));

            FormattedText ft = UiTheme.TextOf(UiTheme.PaletteTitle(UiTheme.Palette), UiTheme.UiFace, UiTheme.UiSize,
                UiTheme.TextBrush, UiTheme.Dpi(this));
            ft.MaxTextWidth = Math.Max(10, w - 40);
            ft.Trimming = TextTrimming.CharacterEllipsis;
            dc.DrawText(ft, new Point(12, (h - ft.Height) / 2));

            // Стрелка «вниз» линиями (символ ▾ в части шрифтов даёт квадрат).
            double ax = w - 18, ay = h / 2 - 2;
            Pen p = UiTheme.P(UiTheme.TextDim, 1.6);
            p.StartLineCap = PenLineCap.Round;
            p.EndLineCap = PenLineCap.Round;
            dc.DrawLine(p, new Point(ax - 4, ay), new Point(ax, ay + 4));
            dc.DrawLine(p, new Point(ax, ay + 4), new Point(ax + 4, ay));
        }

        protected override void OnClick()
        {
            base.OnClick();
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
            frame.Child = list;

            for (int i = 0; i < UiTheme.PaletteKeys.Length; i++)
            {
                string key = UiTheme.PaletteKeys[i];
                GlowButton b = new GlowButton();
                b.Kind = (key == UiTheme.Palette) ? BtnKind.Glow : BtnKind.Ghost;
                b.Content = UiTheme.PaletteTitle(key);
                b.Height = 28;
                b.MinWidth = 236;
                b.Margin = new Thickness(0, 2, 0, 2);
                b.Click += delegate
                {
                    pop.IsOpen = false;
                    ApplyPalette(key);
                };
                list.Children.Add(b);
            }

            pop.Child = frame;
            pop.IsOpen = true;
        }

        // Для пробы вёрстки (--ui-probe palette): выбирает палитру ровно тем же
        // путём, что и клик по пункту списка. Нужен потому, что ApplyPalette
        // приватный, а подделывать клик по пункту Popup в пробе нельзя.
        internal void ProbeSelectPalette(string key)
        {
            ApplyPalette(key);
        }

        private void ApplyPalette(string key)
        {
            // WinForms-тема удалена вместе с последним WinForms-окном, поэтому
            // здесь раньше стоял пустой try/catch «перекрасить WinForms-тему»:
            // он ничего не делал, но выглядел как работа. Перекрашивать надо
            // ровно одно — общую тему (все открытые WPF-окна обойдёт сама).
            VtolQol.Ui.UiTheme.ApplyPalette(key);

            try
            {
                SettingsManager.Set("Palette", key);
                SettingsManager.Save();
            }
            catch { }

            InvalidateVisual();
            EventHandler h = PaletteChanged;
            if (h != null) h(this, EventArgs.Empty);
        }
    }
}
