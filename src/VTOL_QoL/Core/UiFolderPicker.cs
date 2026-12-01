using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace VtolQol.Ui
{
    // =====================================================================
    // === ВЫБОР ПАПКИ (WPF, без WinForms FolderBrowserDialog) ===============
    // =====================================================================
    // В .NET Framework 4.8 у WPF нет своего диалога выбора папки, а
    // FolderBrowserDialog тянет WinForms — от которого мы уходим (§14 AGENTS.md).
    // Поэтому здесь маленькое своё окно: дерево дисков и папок + поле пути.
    // Задача узкая — выбрать папку RadioMusic, поэтому без наворотов.
    public static class UiFolderPicker
    {
        // null — пользователь отменил выбор.
        public static string Pick(Window owner, string initialPath)
        {
            FolderWindow w = new FolderWindow(initialPath);
            if (owner != null && owner.IsLoaded) w.Owner = owner;
            if (w.ShowDialog() == true) return w.SelectedPath;
            return null;
        }

        private class FolderWindow : ChromeWindow
        {
            public string SelectedPath;

            private readonly TextBox pathBox;
            private readonly TreeView tree;
            private readonly StackPanel children;
            private string current;

            public FolderWindow(string initialPath)
            {
                Caption = "ВЫБОР ПАПКИ";
                Width = 620;
                Height = 480;
                MinWidth = 480;
                MinHeight = 360;
                ShowMaximize = false;
                WindowStartupLocation = WindowStartupLocation.CenterOwner;

                Grid root = new Grid();
                root.Margin = new Thickness(12, 8, 12, 12);
                root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                TextBlock hint = new TextBlock();
                hint.Text = "Выберите папку RadioMusic в директории VTOL VR:";
                hint.Foreground = UiTheme.TextDimBrush;
                hint.Margin = new Thickness(0, 0, 0, 6);
                Grid.SetRow(hint, 0);
                root.Children.Add(hint);

                // Дерево дисков и папок.
                tree = new TreeView();
                tree.Background = UiTheme.GlassLoBrush;
                tree.Foreground = UiTheme.TextBrush;
                tree.BorderBrush = UiTheme.BorderBrush;
                tree.BorderThickness = new Thickness(1);
                tree.FontFamily = UiTheme.MonoFamily;
                tree.Margin = new Thickness(0, 0, 0, 8);
                Grid.SetRow(tree, 1);
                root.Children.Add(tree);

                foreach (DriveInfo d in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (!d.IsReady) continue;
                    }
                    catch { continue; }

                    TreeViewItem node = new TreeViewItem();
                    node.Header = d.RootDirectory.FullName;
                    node.Tag = d.RootDirectory.FullName;
                    // Ленивое раскрытие: подпапки добавляются при первом раскрытии,
                    // иначе на большом диске дерево строится минуты.
                    node.Items.Add(new TreeViewItem());
                    node.Expanded += OnNodeExpanded;
                    tree.Items.Add(node);
                }

                tree.SelectedItemChanged += delegate(object s, RoutedPropertyChangedEventArgs<object> e)
                {
                    TreeViewItem it = e.NewValue as TreeViewItem;
                    if (it == null || it.Tag == null) return;
                    current = it.Tag.ToString();
                    pathBox.Text = current;
                };

                // Кнопки.
                children = new StackPanel();
                children.Orientation = Orientation.Horizontal;
                children.HorizontalAlignment = HorizontalAlignment.Right;
                Grid.SetRow(children, 2);

                pathBox = new TextBox();
                pathBox.Background = UiTheme.GlassBrush;
                pathBox.Foreground = UiTheme.TextBrush;
                pathBox.BorderBrush = UiTheme.BorderBrush;
                pathBox.BorderThickness = new Thickness(1);
                pathBox.Margin = new Thickness(0, 0, 0, 8);
                pathBox.FontFamily = UiTheme.MonoFamily;
                pathBox.Text = initialPath ?? "";
                pathBox.SetValue(Grid.RowProperty, 2);

                GlowButton ok = new GlowButton();
                ok.Content = "Выбрать";
                ok.Kind = BtnKind.Glow;
                ok.AccentColor = UiTheme.Accent;
                ok.Width = 120;
                ok.Height = 30;
                // Enter подтверждает выбор, Esc закрывает окно без выбора:
                // раньше клавиатура в диалоге не работала вообще.
                ok.IsDefault = true;
                ok.Click += delegate
                {
                    string p = (pathBox.Text ?? "").Trim().Trim('"');
                    if (string.IsNullOrEmpty(p) || !Directory.Exists(p)) return;
                    SelectedPath = p;
                    DialogResult = true;
                    Close();
                };
                children.Children.Add(ok);

                GlowButton cancel = new GlowButton();
                cancel.Content = "Отмена";
                cancel.Kind = BtnKind.Quiet;
                cancel.AccentColor = UiTheme.TextDim;
                cancel.Width = 120;
                cancel.Height = 30;
                cancel.Margin = new Thickness(10, 0, 0, 0);
                cancel.IsCancel = true;
                cancel.Click += delegate { Close(); };
                children.Children.Add(cancel);

                // Поле пути и кнопки кладём в одну нижнюю панель.
                DockPanel bottom = new DockPanel();
                DockPanel.SetDock(children, Dock.Bottom);
                bottom.Children.Add(children);
                bottom.Children.Add(pathBox);
                bottom.Margin = new Thickness(0, 0, 0, 0);
                Grid.SetRow(bottom, 2);
                root.Children.Remove(children);
                root.Children.Add(bottom);

                Content = root;
            }

            private void OnNodeExpanded(object sender, RoutedEventArgs e)
            {
                TreeViewItem node = sender as TreeViewItem;
                if (node == null || node.Tag == null) return;
                // Заглушка-ребёнок означает «ещё не раскрывали».
                if (node.Items.Count != 1) return;
                TreeViewItem only = node.Items[0] as TreeViewItem;
                if (only == null || only.Tag != null) return;

                node.Items.Clear();
                string dir = node.Tag.ToString();
                string[] subdirs;
                try { subdirs = Directory.GetDirectories(dir); }
                catch { return; }

                foreach (string sub in subdirs)
                {
                    TreeViewItem child = new TreeViewItem();
                    child.Header = Path.GetFileName(sub);
                    child.Tag = sub;
                    child.Items.Add(new TreeViewItem());
                    child.Expanded += OnNodeExpanded;
                    node.Items.Add(child);
                }
            }
        }
    }
}