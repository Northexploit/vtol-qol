using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace VtolQol.Ui
{
    // =====================================================================
    // === СТОЛБЧАТАЯ ДИАГРАММА (порт BarChartPanel) ========================
    // =====================================================================
    // Рисуется тем же способом, что и в WinForms-версии: сетка, оси, столбцы
    // с градиентом, подписи категорий (обрезаются до 12 символов) и значения
    // над столбцами. Отличие только в API рисования — DrawingContext вместо
    // Graphics.
    public class BarChartControl : FrameworkElement
    {
        private List<Tuple<string, double>> bars = new List<Tuple<string, double>>();
        private string title = "";

        public BarChartControl()
        {
            UiTheme.PaletteChanged += delegate { InvalidateVisual(); };
        }

        public void SetBars(List<Tuple<string, double>> data, string caption)
        {
            bars = data ?? new List<Tuple<string, double>>();
            title = caption ?? "";
            InvalidateVisual();
        }

        private static Color BarPalette(int i)
        {
            Color[] pal = new Color[]
            {
                UiTheme.Accent, UiTheme.Cyan, UiTheme.Purple, UiTheme.Warn,
                Color.FromArgb(255, 96, 196, 255), Color.FromArgb(255, 255, 120, 170),
                Color.FromArgb(255, 150, 220, 120), Color.FromArgb(255, 250, 200, 90)
            };
            return pal[Math.Abs(i) % pal.Length];
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w <= 0 || h <= 0) return;
            double dpi = UiTheme.Dpi(this);

            dc.DrawRectangle(UiTheme.BgDeepBrush, null, new Rect(0, 0, w, h));

            if (bars.Count == 0)
            {
                FormattedText empty = UiTheme.TextOf("Нет данных для диаграммы.", UiTheme.UiFace, UiTheme.UiSize,
                    UiTheme.TextMuteBrush, dpi);
                dc.DrawText(empty, new Point(12, 12));
                return;
            }

            double max = 0;
            foreach (Tuple<string, double> b in bars) if (b.Item2 > max) max = b.Item2;
            if (max <= 0) max = 1;

            double left = 50, right = 20, top = 30, bottom = 46;
            double plotW = Math.Max(10, w - left - right);
            double plotH = Math.Max(10, h - top - bottom);
            int n = bars.Count;
            double slot = plotW / n;
            // Ширину столбца ограничиваем: при 2-3 категориях она раздувалась
            // до сотен пикселей и график выглядел как горизонтальные полосы.
            double barW = Math.Max(6, Math.Min(72, slot * 0.6));

            FormattedText ft = UiTheme.TextOf(title, UiTheme.UiBoldFace, 12.0, UiTheme.AccentBrush, dpi);
            dc.DrawText(ft, new Point(12, 4));

            Pen grid = UiTheme.P(UiTheme.Alpha(UiTheme.Border, 90), 1);
            for (int k = 1; k <= 3; k++)
            {
                double gy = top + plotH - (plotH * k) / 4.0;
                dc.DrawLine(grid, new Point(left, gy), new Point(left + plotW, gy));
            }

            Pen axis = UiTheme.P(UiTheme.Border, 1);
            dc.DrawLine(axis, new Point(left, top), new Point(left, top + plotH));
            dc.DrawLine(axis, new Point(left, top + plotH), new Point(left + plotW, top + plotH));

            for (int i = 0; i < n; i++)
            {
                double val = bars[i].Item2;
                double bh = (val / max) * plotH;
                if (bh < 2) bh = 2;
                double x = left + (slot * i + (slot - barW) / 2.0);
                double y = top + plotH - bh;
                Rect rc = new Rect(x, y, barW, bh);

                Color barTop = BarPalette(i);
                Color barBottom = UiTheme.Blend(barTop, UiTheme.BgDeep, 0.45);
                dc.DrawRectangle(UiTheme.GradV(barTop, barBottom), null, rc);
                dc.DrawRectangle(null, UiTheme.P(UiTheme.Alpha(barTop, 150), 1), rc);

                string label = bars[i].Item1 ?? "";
                if (label.Length > 12) label = label.Substring(0, 12);

                FormattedText fl = UiTheme.TextOf(label, UiTheme.UiFace, 10.0, UiTheme.TextMuteBrush, dpi);
                dc.DrawText(fl, new Point(left + slot * i, top + plotH + 4));

                FormattedText fv = UiTheme.TextOf(((int)val).ToString(CultureInfo.InvariantCulture),
                    UiTheme.UiFace, 10.0, UiTheme.TextBrush, dpi);
                dc.DrawText(fv, new Point(x, y - 14));
            }
        }
    }
}