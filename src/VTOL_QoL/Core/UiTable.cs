using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace VtolQol.Ui
{
    // =====================================================================
    // === ТАБЛИЦА В СТИЛЕ ТЕМЫ (UiTable) ===================================
    // =====================================================================
    // Замена WinForms-паттерна «ListView + OwnerDraw» (ThemeListView). В WPF
    // таблица собирается из ListView + GridView, а внешний вид задаётся стилями
    // (UiStyles.xaml): тёмные заголовки, чередование строк, акцентный выбор,
    // свой скроллбар. Поэтому код заполнения остаётся простым: строки —
    // обычные объекты, колонки — привязки по имени свойства.
    //
    // Цвет текста строки: у объекта-строки есть свойство ForeColor (Brush),
    // контейнер берёт его через Binding. Так сохраняется смысловая раскраска
    // журнала (KILL — циан, KIA/EJECT — красный, SORTIE — зелёный).
    public class UiTable : ListView
    {
        // Двойной клик по строке = «активировать» (в WinForms это был RowActivated:
        // в «Треках» так запускается воспроизведение).
        public event EventHandler RowActivated;

        public UiTable()
        {
            View = new GridView();
            // AlternationCount=2 — чтобы стиль мог красить чётные/нечётные строки.
            AlternationCount = 2;
            Background = UiTheme.BgDeepBrush;
            Foreground = UiTheme.TextBrush;
            BorderBrush = UiTheme.BorderBrush;
            BorderThickness = new Thickness(1);
            FontFamily = UiTheme.MonoFamily;
            FontSize = UiTheme.UiSize;
            // Ctrl/Shift-выбор нужен для массового удаления треков (как в WinForms).
            SelectionMode = SelectionMode.Extended;

            MouseDoubleClick += delegate(object s, System.Windows.Input.MouseButtonEventArgs e)
            {
                // Двойной клик по шапке (в GridView это выравнивание колонки по
                // содержимому) раньше тоже активировал строку: в «Треках» он
                // запускал воспроизведение вместо подгонки ширины столбца.
                if (IsInsideColumnHeader(e == null ? null : e.OriginalSource)) return;
                if (SelectedItem == null) return;
                EventHandler h = RowActivated;
                if (h != null) h(this, EventArgs.Empty);
            };
        }

        private static bool IsInsideColumnHeader(object source)
        {
            DependencyObject d = source as DependencyObject;
            while (d != null)
            {
                if (d is GridViewColumnHeader) return true;
                Visual v = d as Visual;
                if (v == null) return false;
                d = VisualTreeHelper.GetParent(v);
            }
            return false;
        }

        public int RowCount { get { return Items.Count; } }

        // Выбранный объект-строка (у него есть ForeColor и прикладные поля).
        public object SelectedData { get { return SelectedItem; } }

        public List<object> SelectedDataList
        {
            get
            {
                List<object> list = new List<object>();
                foreach (object o in SelectedItems) list.Add(o);
                return list;
            }
        }

        public void SelectRowByIndex(int index)
        {
            if (index < 0 || index >= Items.Count) return;
            SelectedIndex = index;
            ScrollIntoView(Items[index]);
        }

        public void SelectAllRows()
        {
            SelectAll();
        }

        public void AddTextColumn(string header, string bindingPath, double width)
        {
            AddColumnCore(header, bindingPath, width);
        }

        // Колонка, занимающая остаток ширины: пересчитывается по размеру таблицы.
        public void AddFillerColumn(string header, string bindingPath, double minWidth)
        {
            AddColumnCore(header, bindingPath, minWidth);

            SizeChanged -= OnFillerResize;
            SizeChanged += OnFillerResize;
            fillerMin = minWidth;
        }

        private void AddColumnCore(string header, string bindingPath, double width)
        {
            GridView gv = View as GridView;
            if (gv == null) return;

            GridViewColumn col = new GridViewColumn();
            col.Header = header;
            col.Width = width;
            col.CellTemplate = MakeCell(bindingPath);
            gv.Columns.Add(col);
        }

        // Ячейка — свой TextBlock с отступами и МНОГОТОЧИЕМ на конце строки.
        // Простой DisplayMemberBinding давал голый TextBlock без отступа и без
        // обрезки: длинный текст налезал на соседнюю колонку (в WinForms там был
        // TextFormatFlags.EndEllipsis). Цвет берётся у строки-контейнера, поэтому
        // смысловая раскраска журнала (KILL/KIA/SORTIE) сохраняется.
        private static DataTemplate MakeCell(string bindingPath)
        {
            FrameworkElementFactory tb = new FrameworkElementFactory(typeof(TextBlock));
            tb.SetValue(TextBlock.MarginProperty, new Thickness(6, 0, 6, 0));
            tb.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
            tb.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            tb.SetBinding(TextBlock.TextProperty, new Binding(bindingPath));
            tb.SetBinding(TextBlock.ForegroundProperty, new Binding("Foreground")
            {
                RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(ListViewItem), 1)
            });
            // Подсказка с полным значением: в узкой колонке текст обрезается
            // многоточием, и до правки прочитать его было негде (в WinForms
            // подсказку давал ThemeList).
            tb.SetBinding(ToolTipService.ToolTipProperty, new Binding(bindingPath));

            DataTemplate dt = new DataTemplate();
            dt.VisualTree = tb;
            return dt;
        }

        private double fillerMin = 220;

        private void OnFillerResize(object sender, SizeChangedEventArgs e)
        {
            GridView gv = View as GridView;
            if (gv == null || gv.Columns.Count == 0) return;

            int last = gv.Columns.Count - 1;
            double fixedW = 0;
            for (int i = 0; i < last; i++) fixedW += gv.Columns[i].Width;
            double rem = ActualWidth - fixedW - 24;
            if (rem > fillerMin) gv.Columns[last].Width = rem;
        }

        public void ResetTable()
        {
            Items.Clear();
            ClearColumns();
        }

        // Очистка только колонок: нужно там, где вид таблицы меняет набор
        // столбцов (центр статистики: борт/оружие/карты/тренды/рекорды/история).
        public void ClearColumns()
        {
            GridView gv = View as GridView;
            if (gv != null) gv.Columns.Clear();
        }
    }
}