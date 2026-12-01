using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace VtolQol.Ui
{
    // =====================================================================
    // === СООБЩЕНИЕ В СТИЛЕ ТЕМЫ (вместо MsgBox / MessageBox) ==============
    // =====================================================================
    // WinForms-версия (ThemeMsg.cs) рисовала своё окно через GDI+, потому что
    // системный MessageBox светлый. Здесь то же самое средствами WPF — и уже
    // с шапкой ChromeWindow, так что окно перетаскивается и закрывается как
    // остальные. Пока ThemeMsg жив (он обслуживает ещё WinForms-окна), новые
    // WPF-окна используют UiMessageBox.
    public static class UiMessageBox
    {
        // Одно окно за раз: вложенные сообщения из обработчиков — редкость,
        // а модальность проще, чем очередь.
        public static void Show(string text)
        {
            Show(null, text, "", false);
        }

        public static void Show(string text, string caption)
        {
            Show(null, text, caption, false);
        }

        public static void Show(Window owner, string text, string caption, bool success)
        {
            InfoWindow w = new InfoWindow(text, caption, success ? UiTheme.Accent : UiTheme.Warn);
            if (owner != null && owner.IsLoaded) w.Owner = owner;
            w.ShowDialog();
        }

        // Вопрос «да/нет»: возвращает true, если пользователь выбрал «Да».
        public static bool Ask(string text, string caption)
        {
            InfoWindow w = new InfoWindow(text, caption, UiTheme.Cyan);
            w.AddCancel();
            w.ShowDialog();
            return w.AnsweredYes;
        }

        // Служебно для --ui-probe msgbox: собрать окно вопроса «да/нет» и вернуть
        // подписи кнопок в порядке слева направо. Нужно, чтобы регресс «в диалоге
        // три кнопки» (Да/ОК/Отмена) ловился числом, а не глазами.
        internal static Window CreateAskWindow(string text, string caption, out string buttons)
        {
            InfoWindow w = new InfoWindow(text, caption, UiTheme.Cyan);
            w.AddCancel();
            buttons = w.DescribeButtons();
            return w;
        }

        // Окно сообщения: шапка темы, текст с переносами и одна кнопка.
        private class InfoWindow : ChromeWindow
        {
            public bool AnsweredYes;
            private readonly Color accent;

            public InfoWindow(string text, string caption, Color accent)
            {
                this.accent = accent;
                Caption = string.IsNullOrEmpty(caption) ? "СООБЩЕНИЕ" : caption.ToUpperInvariant();
                Width = 460;
                MinWidth = 360;
                MinHeight = 180;
                SizeToContent = SizeToContent.Height;
                ShowMaximize = false;
                // В диалоге сообщения кнопка «свернуть» бессмысленна (окно
                // модальное): раньше она висела в шапке рядом с «✕».
                ShowMinimize = false;
                ResizeMode = ResizeMode.NoResize;
                WindowStartupLocation = WindowStartupLocation.CenterOwner;

                GlassCard card = new GlassCard();
                card.Margin = new Thickness(12, 6, 12, 0);
                card.Padding = new Thickness(14);

                DockPanel dock = new DockPanel();

                StackPanel row = new StackPanel();
                row.Orientation = Orientation.Horizontal;
                row.HorizontalAlignment = HorizontalAlignment.Right;
                row.Margin = new Thickness(0, 12, 0, 0);
                DockPanel.SetDock(row, Dock.Bottom);
                dock.Children.Add(row);

                TextBlock tb = new TextBlock();
                tb.Text = text ?? "";
                tb.TextWrapping = TextWrapping.Wrap;
                tb.Foreground = UiTheme.TextBrush;
                tb.FontSize = UiTheme.UiSize;
                tb.Margin = new Thickness(0);
                // Длинный текст (путь, стек исключения, многострочная ошибка)
                // раньше растягивал окно по SizeToContent.Height хоть на два
                // экрана. Теперь текст прокручивается внутри карточки: предел
                // высоты — у ScrollViewer (если ограничить TextBlock, текст
                // просто обрежется без полосы прокрутки).
                ScrollViewer scroll = new ScrollViewer();
                scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
                scroll.MaxHeight = 420;
                scroll.Content = tb;
                dock.Children.Add(scroll);

                GlowButton ok = new GlowButton();
                ok.Content = "ОК";
                ok.Kind = BtnKind.Glow;
                ok.AccentColor = accent;
                ok.Width = 110;
                ok.Height = 30;
                // Enter и Esc закрывают сообщение: из пустого шаблона кнопки
                // штатной обработки клавиш нет, и раньше клавиатура не работала.
                ok.IsDefault = true;
                ok.IsCancel = true;
                ok.Click += delegate { Close(); };
                row.Children.Add(ok);

                card.Content = dock;
                Content = card;
            }

            public void AddCancel()
            {
                // Content — это GlassCard, а DockPanel лежит внутри неё. Раньше
                // здесь брали `Content as DockPanel`, получали null и оставляли
                // окно только с кнопкой «ОК»: Ask() всегда возвращал false, поэтому
                // удаление ливрей и треков никогда не доходило до действия.
                StackPanel row = ButtonRow();
                if (row == null) return;

                // Вопрос «да/нет»: кнопка «ОК» из конструктора здесь лишняя.
                // Она только закрывает окно (то есть работает как «Отмена»),
                // но в паре с «Да/Отмена» получалось три кнопки сразу — и
                // «ОК», нажатый по привычке, молча отменял действие. Убираем
                // её, оставляя функциональную пару «Да/Отмена».
                for (int i = row.Children.Count - 1; i >= 0; i--)
                {
                    GlowButton existing = row.Children[i] as GlowButton;
                    if (existing != null && string.Equals(existing.Content as string, "ОК", StringComparison.Ordinal))
                    {
                        row.Children.RemoveAt(i);
                        break;
                    }
                }

                GlowButton yes = new GlowButton();
                yes.Content = "Да";
                yes.Kind = BtnKind.Glow;
                yes.AccentColor = accent;
                yes.Width = 100;
                yes.Height = 30;
                yes.Margin = new Thickness(0, 0, 8, 0);
                yes.Click += delegate { AnsweredYes = true; Close(); };
                row.Children.Insert(0, yes);

                GlowButton no = new GlowButton();
                no.Content = "Отмена";
                no.Kind = BtnKind.Quiet;
                no.Width = 100;
                no.Height = 30;
                no.Margin = new Thickness(8, 0, 0, 0);
                // Enter нажимает «Отмену» (а Esc закрывает окно с тем же
                // результатом): для подтверждения удаления безопасное действие
                // по умолчанию важнее «Да» — случайный Enter не должен стирать
                // файлы.
                no.IsDefault = true;
                no.IsCancel = true;
                no.Click += delegate { Close(); };
                row.Children.Add(no);
            }

            // Строка кнопок окна (нижний DockPanel с горизонтальным StackPanel).
            private StackPanel ButtonRow()
            {
                GlassCard card = Content as GlassCard;
                DockPanel dock = card != null ? card.Content as DockPanel : Content as DockPanel;
                if (dock == null) return null;
                foreach (UIElement el in dock.Children)
                {
                    StackPanel sp = el as StackPanel;
                    if (sp != null && sp.Orientation == Orientation.Horizontal) return sp;
                }
                return null;
            }

            // Подписи кнопок в порядке слева направо (для --ui-probe msgbox).
            public string DescribeButtons()
            {
                List<string> parts = new List<string>();
                StackPanel row = ButtonRow();
                if (row != null)
                {
                    foreach (UIElement el in row.Children)
                    {
                        GlowButton b = el as GlowButton;
                        if (b != null) parts.Add((b.Content as string) ?? "");
                    }
                }
                return string.Join(" | ", parts.ToArray());
            }
        }
    }
}