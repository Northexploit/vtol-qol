using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

// =========================================================================
// === МЕНЕДЖЕР ЛИВРЕЙ (WPF) ===============================================
// =========================================================================
// Порт LiveryManagerForm. Два режима: свои ливреи (Local + Steam Workshop)
// и каталог Workshop. Слева список, справа превью и колонка действий.
// Проверка целостности и автопочинка живут отдельно — LiveryIntegrity.cs.
//
// Раскладка считается в ApplyLayout() из фактического размера окна, как и в
// WinForms-версии: у окна тянущиеся карточки, а координаты внутри них
// фиксированные. Поэтому вместо вёрстки-«сетки» здесь Canvas: числа те же,
// что были в старой форме (проверены замерами §13.6).
public class LiveryManagerWindow : VtolQol.Ui.ChromeWindow
{
    // Строка списка: в WinForms цвет и префикс «✔ » задавались в DrawItem,
    // здесь это обычный объект и шаблон строки.
    //
    // INotifyPropertyChanged нужен не для красоты: строка меняется ПОСЛЕ скачивания
    // («✔ … [УСТАНОВЛЕНО]»). Раньше её подменяли в Items[selIdx] новым/тем же
    // объектом — WPF пересоздаёт контейнер, ListBox теряет выделение, и
    // SelectionChanged вызывает UpdatePreview() уже без выбранного элемента:
    // карточка «ПРЕВЬЮ» очищалась, а строка выглядела «пропавшей». С уведомлениями
    // достаточно изменить поля существующей строки — выделение и превью остаются.
    public class LiveryRow : System.ComponentModel.INotifyPropertyChanged
    {
        private string text = "";
        private bool installed;

        public string Text
        {
            get { return text; }
            set
            {
                string next = value ?? "";
                if (text == next) return;
                text = next;
                OnPropertyChanged("Text");
            }
        }

        public bool Installed
        {
            get { return installed; }
            set
            {
                if (installed == value) return;
                installed = value;
                OnPropertyChanged("Installed");
            }
        }

        public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;

        private void OnPropertyChanged(string name)
        {
            System.ComponentModel.PropertyChangedEventHandler handler = PropertyChanged;
            if (handler != null) handler(this, new System.ComponentModel.PropertyChangedEventArgs(name));
        }

        public override string ToString() { return text; }
    }

    private string gameRoot;
    private bool isCatalogMode = false;
    private int catalogPage = 1;

    private VtolQol.Ui.GlowButton btnTabMy;
    private VtolQol.Ui.GlowButton btnTabCatalog;
    private VtolQol.Ui.UiDropDown cmbAircraft;
    private VtolQol.Ui.UiTextBox txtSearch;
    private VtolQol.Ui.GlowButton btnSearchOrRefresh;
    private VtolQol.Ui.ThemeCheck chkWorkshop;
    private VtolQol.Ui.GlowButton btnLiveryInt;
    private VtolQol.Ui.GlowButton btnPrevPage;
    private VtolQol.Ui.GlowButton btnNextPage;
    private TextBlock lblPage;

    private ListBox lstLiveries;
    private Border picPreviewFrame;
    private Image picPreview;
    private TextBlock lblPreviewInfo;
    private TextBlock lblPrevTitle;
    private TextBlock lblStatus;

    private VtolQol.Ui.GlowButton btn3D;
    private VtolQol.Ui.GlowButton btnDownloadWs;
    private VtolQol.Ui.GlowButton btnDeleteWs;
    private VtolQol.Ui.GlowButton btnInstallFolder;
    private VtolQol.Ui.GlowButton btnInstallZip;
    private VtolQol.Ui.GlowButton btnDelete;
    private VtolQol.Ui.GlowButton btnOpenDir;
    private VtolQol.Ui.GlowButton btnOpenItemDir;

    private List<LiveryEntry> currentEntries = new List<LiveryEntry>();
    private List<LiveryEntry> filteredEntries = new List<LiveryEntry>();
    private List<WorkshopCatalogItem> catalogItems = new List<WorkshopCatalogItem>();
    private readonly string[] aircrafts = new string[] { "Все самолеты", "Не определен", "FA-26B", "F-45A", "AV-42C", "AH-94", "T-55", "EF-24G" };

    private Canvas root;
    private VtolQol.Ui.GlassCard cardHeader, cardList, cardPreview, cardActions;

    public LiveryManagerWindow(string rootDir)
    {
        gameRoot = rootDir;

        Title = "VTOL QoL — Менеджер ливрей, 3D-просмотр и Steam Workshop";
        Caption = "МЕНЕДЖЕР ЛИВРЕЙ";
        Width = 920;
        Height = 613;                     // 585 содержимого + 28 полосы шапки
        MinWidth = 860;
        MinHeight = 560;
        ShowMaximize = true;
        ResizeMode = ResizeMode.CanResize;
        Backdrop = VtolQol.Ui.BackdropMode.Flat;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        root = new Canvas();
        root.Background = VtolQol.Ui.UiTheme.BgBaseBrush;
        root.ClipToBounds = true;

        // ---- карточки-подложки ----
        cardHeader = MakeCard("ФИЛЬТР");
        cardList = MakeCard("ЛИВРЕИ");
        cardPreview = MakeCard("ПРЕВЬЮ");
        cardActions = MakeCard("ДЕЙСТВИЯ");
        root.Children.Add(cardHeader);
        root.Children.Add(cardList);
        root.Children.Add(cardPreview);
        root.Children.Add(cardActions);

        // ---- вкладки ----
        btnTabMy = MakeButton("📂 МОИ ЛИВРЕИ (LOCAL / STEAM)", VtolQol.Ui.BtnKind.Glow, VtolQol.Ui.UiTheme.Accent, 226, 30);
        // Размер — из темы, а не литералом: при смене палитры/масштаба подписи
        // вкладок не должны разъезжаться с остальными надписями окна.
        btnTabMy.FontSize = VtolQol.Ui.UiTheme.SmallSize;
        btnTabMy.Click += delegate { SwitchMode(false); };
        root.Children.Add(btnTabMy);

        btnTabCatalog = MakeButton("🌐 КАТАЛОГ STEAM WORKSHOP", VtolQol.Ui.BtnKind.Ghost, VtolQol.Ui.UiTheme.Cyan, 226, 30);
        btnTabCatalog.FontSize = VtolQol.Ui.UiTheme.SmallSize;
        btnTabCatalog.Click += delegate { SwitchMode(true); };
        root.Children.Add(btnTabCatalog);

        // ---- строка поиска ----
        cmbAircraft = new VtolQol.Ui.UiDropDown();
        cmbAircraft.Width = 176;
        cmbAircraft.Height = 26;
        List<string> acList = new List<string>();
        foreach (string ac in aircrafts) acList.Add(ac);
        cmbAircraft.SetItems(acList, 0);
        cmbAircraft.SelectionChanged += delegate
        {
            if (isCatalogMode) { catalogPage = 1; SearchCatalogAsync(); }
            else LoadLiveries();
        };
        root.Children.Add(cmbAircraft);

        txtSearch = new VtolQol.Ui.UiTextBox();
        txtSearch.Width = 190;
        txtSearch.Height = 26;
        txtSearch.Placeholder = "поиск по названию…";
        txtSearch.PreviewKeyDown += delegate(object s, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            if (isCatalogMode) { catalogPage = 1; SearchCatalogAsync(); }
            else LoadLiveries();
        };
        root.Children.Add(txtSearch);

        btnSearchOrRefresh = MakeButton("Поиск / Обн.", VtolQol.Ui.BtnKind.Ghost, VtolQol.Ui.UiTheme.Cyan, 108, 26);
        btnSearchOrRefresh.Click += delegate
        {
            if (isCatalogMode) { catalogPage = 1; SearchCatalogAsync(); }
            else LoadLiveries();
        };
        root.Children.Add(btnSearchOrRefresh);

        btnLiveryInt = MakeButton("Проверить ливреи", VtolQol.Ui.BtnKind.Ghost, VtolQol.Ui.UiTheme.Warn, 168, 26);
        btnLiveryInt.Click += BtnLiveryIntegrity_Click;
        root.Children.Add(btnLiveryInt);

        chkWorkshop = new VtolQol.Ui.ThemeCheck();
        chkWorkshop.Content = "Показывать скачанный Workshop";
        chkWorkshop.Height = 22;
        chkWorkshop.IsChecked = true;
        chkWorkshop.Checked += delegate { LoadLiveries(); };
        chkWorkshop.Unchecked += delegate { LoadLiveries(); };
        root.Children.Add(chkWorkshop);

        // ---- пагинация каталога ----
        btnPrevPage = MakeButton("< Пред.", VtolQol.Ui.BtnKind.Ghost, VtolQol.Ui.UiTheme.Cyan, 72, 24);
        btnPrevPage.Click += delegate { if (catalogPage > 1) { catalogPage--; SearchCatalogAsync(); } };
        root.Children.Add(btnPrevPage);

        // Подпись страницы — в стилистике программы: «волна» (как волна целей),
        // а не канцелярское «Стр. 1». Ширина 76 — чтобы «ВОЛНА 12» не обрезалось.
        lblPage = MakeLabel(PageCaption(1), VtolQol.Ui.UiTheme.AccentBrush, 76, 18);
        root.Children.Add(lblPage);

        btnNextPage = MakeButton("След. >", VtolQol.Ui.BtnKind.Ghost, VtolQol.Ui.UiTheme.Cyan, 72, 24);
        btnNextPage.Click += delegate { catalogPage++; SearchCatalogAsync(); };
        root.Children.Add(btnNextPage);

        // ---- список ливрей ----
        lstLiveries = new ListBox();
        lstLiveries.ItemTemplate = MakeRowTemplate();
        lstLiveries.SelectionChanged += delegate { UpdatePreview(); };
        lstLiveries.PreviewMouseRightButtonDown += OnListRightButtonDown;
        root.Children.Add(lstLiveries);

        ContextMenu ctx = new ContextMenu();
        MenuItem item3D = new MenuItem();
        item3D.Header = "🎮 Открыть в 3D-просмотре";
        item3D.Click += Btn3D_Click;
        ctx.Items.Add(item3D);

        MenuItem itemAssign = new MenuItem();
        itemAssign.Header = "✈ Назначить борт вручную";
        string[] assignPlanes = new string[] { "FA-26B", "F-45A", "AV-42C", "AH-94", "T-55", "EF-24G" };
        foreach (string pl in assignPlanes)
        {
            string targetPlane = pl;
            MenuItem sub = new MenuItem();
            sub.Header = targetPlane;
            sub.Click += delegate
            {
                if (isCatalogMode) return;
                LiveryEntry entry = GetSelectedEntry();
                if (entry == null) return;
                entry.Aircraft = targetPlane;
                LiveryParser.SaveUserAircraftMapping(entry.FolderPath, entry.Aircraft);
                int idx = lstLiveries.SelectedIndex;
                if (idx >= 0 && idx < filteredEntries.Count && idx < lstLiveries.Items.Count)
                {
                    // Замена строки сбрасывает выделение WPF ListBox; вернуть его,
                    // иначе после назначения борта «ПРЕВЬЮ» очищается.
                    lstLiveries.Items[idx] = RowFor(entry);
                    lstLiveries.SelectedIndex = idx;
                    UpdatePreview();
                }
            };
            itemAssign.Items.Add(sub);
        }
        ctx.Items.Add(itemAssign);

        MenuItem itemFolder = new MenuItem();
        itemFolder.Header = "📁 Открыть папку мода";
        itemFolder.Click += delegate
        {
            LiveryEntry entry = GetSelectedEntry();
            if (entry != null && Directory.Exists(entry.FolderPath)) Process.Start("explorer.exe", entry.FolderPath);
        };
        ctx.Items.Add(itemFolder);
        listMenu = ctx;
        lstLiveries.ContextMenu = listMenu;

        // ---- превью ----
        lblPrevTitle = MakeLabel("ПРЕВЬЮ ЛИВРЕИ:", VtolQol.Ui.UiTheme.TextDimBrush, 200, 16);
        lblPrevTitle.FontSize = VtolQol.Ui.UiTheme.SmallSize;
        root.Children.Add(lblPrevTitle);

        picPreviewFrame = new Border();
        picPreviewFrame.Background = VtolQol.Ui.UiTheme.BgDeepBrush;
        picPreviewFrame.BorderBrush = VtolQol.Ui.UiTheme.BorderBrush;
        picPreviewFrame.BorderThickness = new Thickness(1);
        picPreviewFrame.CornerRadius = new CornerRadius(VtolQol.Ui.UiTheme.RSm);
        root.Children.Add(picPreviewFrame);

        picPreview = new Image();
        picPreview.Stretch = Stretch.Uniform;
        picPreviewFrame.Child = picPreview;

        lblPreviewInfo = MakeLabel("Выберите ливрею из списка", VtolQol.Ui.UiTheme.CyanBrush, 200, 18);
        root.Children.Add(lblPreviewInfo);

        // ---- колонка действий ----
        btn3D = MakeButton("🎮 3D-просмотр", VtolQol.Ui.BtnKind.Ghost, VtolQol.Ui.UiTheme.Purple, 190, 34);
        btn3D.Click += Btn3D_Click;
        root.Children.Add(btn3D);

        btnInstallFolder = MakeButton("+ Добавить скин", VtolQol.Ui.BtnKind.Ghost, VtolQol.Ui.UiTheme.Cyan, 190, 34);
        btnInstallFolder.Click += BtnInstallFolder_Click;
        root.Children.Add(btnInstallFolder);

        btnInstallZip = MakeButton("+ Установить .zip", VtolQol.Ui.BtnKind.Ghost, VtolQol.Ui.UiTheme.Accent, 190, 34);
        btnInstallZip.Click += BtnInstallZip_Click;
        root.Children.Add(btnInstallZip);

        btnDownloadWs = MakeButton("⬇ Скачать ливрею", VtolQol.Ui.BtnKind.Glow, VtolQol.Ui.UiTheme.Accent, 190, 34);
        btnDownloadWs.Click += BtnDownloadWs_Click;
        btnDownloadWs.Visibility = Visibility.Collapsed;
        root.Children.Add(btnDownloadWs);

        btnDelete = MakeButton("Удалить ливрею", VtolQol.Ui.BtnKind.Danger, VtolQol.Ui.UiTheme.Danger, 190, 34);
        btnDelete.Click += BtnDelete_Click;
        root.Children.Add(btnDelete);

        btnDeleteWs = MakeButton("🗑 Удалить установленную", VtolQol.Ui.BtnKind.Danger, VtolQol.Ui.UiTheme.Danger, 190, 34);
        btnDeleteWs.Click += BtnDeleteWs_Click;
        btnDeleteWs.Visibility = Visibility.Collapsed;
        root.Children.Add(btnDeleteWs);

        btnOpenDir = MakeButton("Папка CustomLiveries", VtolQol.Ui.BtnKind.Ghost, VtolQol.Ui.UiTheme.TextDim, 190, 34);
        btnOpenDir.Click += delegate
        {
            string dir = GetLiveriesRootDir();
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            Process.Start("explorer.exe", dir);
        };
        root.Children.Add(btnOpenDir);

        btnOpenItemDir = MakeButton("Открыть папку мода", VtolQol.Ui.BtnKind.Ghost, VtolQol.Ui.UiTheme.TextDim, 190, 34);
        btnOpenItemDir.Click += delegate
        {
            LiveryEntry entry = GetSelectedEntry();
            if (entry != null && Directory.Exists(entry.FolderPath)) Process.Start("explorer.exe", entry.FolderPath);
        };
        root.Children.Add(btnOpenItemDir);

        // ---- строка статуса ----
        // Цвет — из палитры темы (TextDim). Раньше здесь стоял литерал (192,192,192)
        // через лишний хелпер silverColor(): цвет не следовал за сменой темы.
        lblStatus = MakeLabel("", VtolQol.Ui.UiTheme.TextDimBrush, 200, 18);
        root.Children.Add(lblStatus);

        Content = root;

        // Окно собрано из GlassCard/GlowButton и собственной отрисовки, поэтому
        // при смене палитры перерисовываем всё дерево, а не ждём hover.
        VtolQol.Ui.UiTheme.PaletteChanged += delegate
        {
            try { VtolQol.Ui.UiTheme.RepaintOpenWindows(); } catch { }
        };

        root.SizeChanged += delegate { ApplyLayout(); };
        Loaded += delegate { ApplyLayout(); };

        LoadLiveries();
        ApplyLayout();
    }

    // Карточка с заголовком секции: GlassCard сам рисует акцентную полосу и
    // линию под заголовком, поэтому окно перестаёт выглядеть «четырьмя
    // прямоугольниками без подписей». Высота заголовка учтена в ApplyLayout.
    private const double CardTitleH = 26.0;

    private VtolQol.Ui.GlassCard MakeCard(string title)
    {
        VtolQol.Ui.GlassCard c = new VtolQol.Ui.GlassCard();
        c.DrawTitle = true;
        c.SectionTitle = title;
        return c;
    }

    private VtolQol.Ui.GlowButton MakeButton(string text, VtolQol.Ui.BtnKind kind, Color accent, double width, double height)
    {
        VtolQol.Ui.GlowButton b = new VtolQol.Ui.GlowButton();
        b.Content = text;
        b.Kind = kind;
        b.AccentColor = accent;
        b.Width = width;
        b.Height = height;
        return b;
    }

    private TextBlock MakeLabel(string text, Brush brush, double width, double height)
    {
        TextBlock tb = new TextBlock();
        tb.Text = text;
        tb.Foreground = brush;
        tb.Width = width;
        tb.Height = height;
        tb.FontFamily = VtolQol.Ui.UiTheme.UiFamily;
        tb.FontSize = VtolQol.Ui.UiTheme.UiSize;
        tb.TextTrimming = TextTrimming.CharacterEllipsis;
        tb.VerticalAlignment = VerticalAlignment.Center;
        return tb;
    }

    // Шаблон строки списка: установленные ливреи — акцентом, остальные — обычным.
    private DataTemplate MakeRowTemplate()
    {
        System.Windows.FrameworkElementFactory tb = new System.Windows.FrameworkElementFactory(typeof(TextBlock));
        tb.SetValue(TextBlock.MarginProperty, new Thickness(6, 3, 6, 3));
        tb.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Text"));
        tb.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        tb.SetBinding(TextBlock.ForegroundProperty, new System.Windows.Data.Binding("Installed")
        {
            Converter = new InstalledToBrushConverter()
        });
        DataTemplate dt = new DataTemplate();
        dt.VisualTree = tb;
        return dt;
    }

    // Ливрея, скачанная из Steam Workshop (Installed=true), — акцентным цветом темы.
    // В «МОИХ ЛИВРЕЯХ» флаг раньше стоял жёстко false, поэтому акцент в этой вкладке
    // не появлялся никогда, хотя в каталоге означал «уже установлена». Теперь смысл
    // один и тот же в обеих вкладках: пришла из Workshop — акцент.
    private class InstalledToBrushConverter : System.Windows.Data.IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        {
            bool installed = value is bool && (bool)value;
            return installed ? VtolQol.Ui.UiTheme.AccentBrush : VtolQol.Ui.UiTheme.TextBrush;
        }

        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        {
            return null;
        }
    }

    // Подпись страницы каталога в стилистике программы: «волна» — как волна
    // целей на HUD, а не канцелярское «Стр. 1».
    private static string PageCaption(int page)
    {
        return "ВОЛНА " + PageNumber(page);
    }

    // Номер волны двумя знаками (01, 02 …): односимвольный номер «прыгал» по
    // ширине и подпись дёргалась при смене страницы.
    private static string PageNumber(int page)
    {
        if (page < 1) page = 1;
        return page.ToString("00");
    }

    private static LiveryRow RowFor(LiveryEntry e)
    {
        LiveryRow row = new LiveryRow();
        string mark = e.Valid ? "" : " [!невалидна]";
        row.Text = string.Format("[{0}] {1}  ({2}){3}", e.Source, e.Name, e.Aircraft, mark);
        row.Installed = e.Source == "Workshop";
        return row;
    }

    // Строка каталога Workshop. Вынесена отдельно, чтобы обновление строки после
    // скачивания/удаления не собирало тот же текст вручную: формат «✔ [WS #id] …»
    // должен совпадать с тем, что строит SearchCatalogAsync, иначе строка после
    // замены выглядит иначе, чем остальные.
    private static LiveryRow CatalogRowFor(WorkshopCatalogItem it, bool installed)
    {
        LiveryRow row = new LiveryRow();
        row.Installed = installed;
        row.Text = string.Format("{0}[WS #{1}] {2}{3}",
            installed ? "✔ " : "",
            it.PublishedFileId, it.Title,
            installed ? "  [УСТАНОВЛЕНО]" : "");
        return row;
    }

    private void OnListRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        // ПКМ должна сначала выбрать строку под курсором, как было в WinForms.
        DependencyObject src = e.OriginalSource as DependencyObject;
        while (src != null && !(src is ListBoxItem)) src = VisualTreeHelper.GetParent(src);
        ListBoxItem item = src as ListBoxItem;
        if (item != null) { item.IsSelected = true; }
    }

    // ---------------------------------------------------------------- layout
    private void ApplyLayout()
    {
        double W = root.ActualWidth;
        double H = root.ActualHeight;
        if (W < 400 || H < 300) return;

        // Шапка карточек: 112 px (три ряда: вкладки, поиск, чекбокс + пагинация),
        // дальше тело до строки статуса. Ряд пагинации добавился в шапку, когда
        // её убрали из правого верхнего угла — теперь она под «Проверить ливреи».
        double headerBody = 112;
        SetRect(cardHeader, 12, 8, W - 24, headerBody + CardTitleH);
        double top = 8 + headerBody + CardTitleH + 8;
        double footerH = 26;
        double bodyH = Math.Max(120, H - top - footerH - 12);
        double gap = 10;

        // Список «ЛИВРЕИ» — вдвое уже прежнего (было 0.62 ширины тела): панель
        // «ДЕЙСТВИЯ» ушла из правой колонки под превью, и освободившуюся ширину
        // забирает превью.
        double listW = Math.Max(200, (W - 24 - gap) * 0.31);
        double rightW = Math.Max(240, W - 24 - gap - listW);
        double rightX = 12 + listW + gap;
        double actionsH = Math.Max(90, Math.Min(150, bodyH - 130));
        double previewH = Math.Max(80, bodyH - actionsH - gap);

        SetRect(cardList, 12, top, listW, bodyH);
        SetRect(cardPreview, rightX, top, rightW, previewH);
        SetRect(cardActions, rightX, top + previewH + gap, rightW, actionsH);

        // --- вкладки ---
        SetPos(btnTabMy, 12 + 10, 8 + CardTitleH + 8);
        SetPos(btnTabCatalog, 12 + 244, 8 + CardTitleH + 8);

        // --- поиск ---
        double row2 = 8 + CardTitleH + 46;
        SetPos(cmbAircraft, 12 + 10, row2);
        SetPos(txtSearch, 12 + 194, row2);
        SetPos(btnSearchOrRefresh, 12 + 392, row2);
        SetPos(btnLiveryInt, 12 + 508, row2);

        // --- третий ряд шапки: чекбокс слева, пагинация каталога справа ---
        double row3 = 8 + CardTitleH + 76;
        SetPos(chkWorkshop, 12 + 10, row3);

        // Пагинация встала ровно под «Проверить ливреи» (её левый край 12 + 508,
        // ширина 168): раньше она висела в правом верхнем углу отдельно от всего.
        double pagX = 12 + 508;
        SetPos(btnPrevPage, pagX, row3);
        SetPos(lblPage, pagX + 80, row3 + 3);
        SetPos(btnNextPage, pagX + 80 + 76 + 8, row3);

        // --- список ---
        SetRect(lstLiveries, 12 + 8, top + 8 + CardTitleH, listW - 16, Math.Max(60, bodyH - 16 - CardTitleH));

        // --- превью ---
        SetPos(lblPrevTitle, rightX + 10, top + 6 + CardTitleH);
        double imgH = Math.Max(40, previewH - 82 - CardTitleH);
        SetRect(picPreviewFrame, rightX + 10, top + 26 + CardTitleH, rightW - 20, imgH);
        SetPos(lblPreviewInfo, rightX + 10, top + previewH - 48);

        // --- действия: под превью, в две колонки ---
        // Кнопок в «МОИХ ЛИВРЕЯХ» шесть, столбиком они требовали бы ~250 px
        // высоты; пара колонок держит панель в ~150 px и оставляет превью живое.
        double bx = rightX + 10;
        double colGap = 10;
        double bw = Math.Max(120, (rightW - 20 - colGap) / 2);
        double by = top + previewH + gap + 8 + CardTitleH;
        VtolQol.Ui.GlowButton[] acts = new VtolQol.Ui.GlowButton[]
        {
            btn3D, btnDownloadWs, btnDeleteWs, btnInstallFolder, btnInstallZip, btnDelete, btnOpenDir, btnOpenItemDir
        };
        int slot = 0;
        foreach (VtolQol.Ui.GlowButton b in acts)
        {
            if (b == null) continue;
            if (b.Visibility == Visibility.Collapsed) continue;
            b.Width = bw;
            b.Height = 30;
            Canvas.SetLeft(b, bx + (slot % 2) * (bw + colGap));
            Canvas.SetTop(b, by + (slot / 2) * 34);
            slot++;
        }

        // --- футер ---
        lblStatus.Width = W - 28;
        SetPos(lblStatus, 14, H - footerH - 8);

        // --- полоса прогресса скачивания ---
        // Живёт внизу карточки «ДЕЙСТВИЯ» и пересчитывается вместе с раскладкой,
        // поэтому при ресайзе не уезжает за край. При удалении снимается из Canvas
        // (см. конец BtnDownloadWs_Click), а здесь только позиционируется.
        if (progressBar != null && root.Children.IndexOf(progressBar) >= 0)
        {
            progressBar.Width = Math.Max(60, rightW - 20);
            Canvas.SetLeft(progressBar, bx);
            Canvas.SetTop(progressBar, top + previewH + gap + actionsH - 28);
        }
    }

    private static void SetPos(FrameworkElement el, double left, double top)
    {
        if (el == null) return;
        Canvas.SetLeft(el, left);
        Canvas.SetTop(el, top);
    }

    private static void SetRect(FrameworkElement el, double left, double top, double width, double height)
    {
        if (el == null) return;
        el.Width = Math.Max(1, width);
        el.Height = Math.Max(1, height);
        Canvas.SetLeft(el, left);
        Canvas.SetTop(el, top);
    }

    // ----------------------------------------------------------------- mode
    private ContextMenu listMenu;

    private void SwitchMode(bool catalog)
    {
        ShowCatalogLoader(false);
        isCatalogMode = catalog;

        btnTabMy.Kind = !catalog ? VtolQol.Ui.BtnKind.Glow : VtolQol.Ui.BtnKind.Ghost;
        btnTabMy.AccentColor = VtolQol.Ui.UiTheme.Accent;
        btnTabCatalog.Kind = catalog ? VtolQol.Ui.BtnKind.Glow : VtolQol.Ui.BtnKind.Ghost;
        btnTabCatalog.AccentColor = VtolQol.Ui.UiTheme.Cyan;

        Visibility myMode = !catalog ? Visibility.Visible : Visibility.Collapsed;
        Visibility catalogMode = catalog ? Visibility.Visible : Visibility.Collapsed;

        chkWorkshop.Visibility = myMode;
        btnLiveryInt.Visibility = myMode;
        btnPrevPage.Visibility = catalogMode;
        lblPage.Visibility = catalogMode;
        btnNextPage.Visibility = catalogMode;

        btn3D.Visibility = myMode;
        btnInstallFolder.Visibility = myMode;
        btnInstallZip.Visibility = myMode;
        btnDelete.Visibility = myMode;
        btnOpenDir.Visibility = myMode;
        btnOpenItemDir.Visibility = myMode;
        btnDownloadWs.Visibility = catalogMode;
        btnDeleteWs.Visibility = Visibility.Collapsed;

        // В каталоге ПКМ-меню не нужно и опасно: его обработчики читают filteredEntries
        // (список ЛОКАЛЬНЫХ ливрей), поэтому из каталога открывалась совсем другая ливрея.
        lstLiveries.ContextMenu = catalog ? null : listMenu;

        ApplyLayout();

        if (catalog) { catalogPage = 1; SearchCatalogAsync(); }
        else LoadLiveries();
    }

    private Border pnlCatalogLoader = null;
    private TextBlock lblCatalogLoader = null;
    private DispatcherTimer catalogAnimTimer = null;
    private int catalogSearchGen = 0;

    // Плашка «загрузка каталога»: раньше это был Panel с ProgressBar в стиле
    // Marquee. В WPF достаточно текста с таймером секунд — полоса-«бегунок»
    // требует своего стиля, а смысл сообщения не меняется.
    private void ShowCatalogLoader(bool show)
    {
        if (catalogAnimTimer != null)
        {
            catalogAnimTimer.Stop();
            catalogAnimTimer = null;
        }
        if (pnlCatalogLoader != null)
        {
            root.Children.Remove(pnlCatalogLoader);
            pnlCatalogLoader = null;
            lblCatalogLoader = null;
        }
        if (!show) return;

        // Плашка центрируется над списком, поэтому её ширина не может быть больше
        // самого списка: после сужения колонки «ЛИВРЕИ» фиксированные 340 px
        // вылезали бы на превью.
        double loaderW = Math.Max(200, Math.Min(340, lstLiveries.Width - 12));
        pnlCatalogLoader = new Border();
        pnlCatalogLoader.Width = loaderW;
        pnlCatalogLoader.Height = 78;
        pnlCatalogLoader.Background = VtolQol.Ui.UiTheme.GlassHiBrush;
        pnlCatalogLoader.BorderBrush = VtolQol.Ui.UiTheme.BorderHiBrush;
        pnlCatalogLoader.BorderThickness = new Thickness(1);
        pnlCatalogLoader.CornerRadius = new CornerRadius(VtolQol.Ui.UiTheme.RSm);

        lblCatalogLoader = new TextBlock();
        lblCatalogLoader.Text = "⏳ Загрузка каталога Steam Workshop...";
        lblCatalogLoader.Foreground = VtolQol.Ui.UiTheme.CyanBrush;
        lblCatalogLoader.FontFamily = VtolQol.Ui.UiTheme.MonoFamily;
        lblCatalogLoader.FontWeight = FontWeights.SemiBold;
        lblCatalogLoader.TextAlignment = TextAlignment.Center;
        lblCatalogLoader.VerticalAlignment = VerticalAlignment.Center;
        pnlCatalogLoader.Child = lblCatalogLoader;

        root.Children.Add(pnlCatalogLoader);
        Canvas.SetZIndex(pnlCatalogLoader, 100);
        Canvas.SetLeft(pnlCatalogLoader, Canvas.GetLeft(lstLiveries) + (lstLiveries.Width - loaderW) / 2);
        Canvas.SetTop(pnlCatalogLoader, Canvas.GetTop(lstLiveries) + (lstLiveries.Height - 78) / 2);

        int elapsedSec = 0;
        catalogAnimTimer = new DispatcherTimer();
        catalogAnimTimer.Interval = TimeSpan.FromSeconds(1);
        catalogAnimTimer.Tick += delegate
        {
            elapsedSec++;
            if (lblCatalogLoader != null)
                lblCatalogLoader.Text = string.Format("⏳ Загрузка Steam Workshop... ({0} сек)", elapsedSec);
        };
        catalogAnimTimer.Start();
    }

    private void SearchCatalogAsync()
    {
        int currentGen = ++catalogSearchGen;
        lstLiveries.Items.Clear();
        catalogItems.Clear();
        picPreview.Source = null;
        lblPage.Text = PageCaption(catalogPage);
        string ac = cmbAircraft.SelectedText.Length > 0 ? cmbAircraft.SelectedText : "Все самолеты";
        string q = (txtSearch.Text ?? "").Trim();
        lblStatus.Text = "Загрузка каталога Steam Workshop...";
        ShowCatalogLoader(true);

        ThreadPool.QueueUserWorkItem(delegate
        {
            try
            {
                List<WorkshopCatalogItem> found = WorkshopBrowser.SearchLiveries(q, ac, catalogPage);
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (currentGen != catalogSearchGen || !isCatalogMode) return;
                    ShowCatalogLoader(false);
                    catalogItems = found;
                    lstLiveries.Items.Clear();
                    string wsContentDir = !string.IsNullOrEmpty(gameRoot)
                        ? Path.Combine(Path.GetFullPath(Path.Combine(gameRoot, @"..\..\..")), @"steamapps\workshop\content\667970")
                        : "";

                    foreach (WorkshopCatalogItem it in catalogItems)
                    {
                        bool alreadyInstalled = !string.IsNullOrEmpty(wsContentDir) && Directory.Exists(Path.Combine(wsContentDir, it.PublishedFileId));
                        lstLiveries.Items.Add(CatalogRowFor(it, alreadyInstalled));
                    }
                    // Верхняя граница пагинации: пустая страница не должна становиться «текущей»,
                    // а «След.» раньше наращивал номер бесконечно.
                    if (catalogItems.Count == 0 && catalogPage > 1)
                    {
                        catalogPage--;
                        lblStatus.Text = "Больше волн нет: волна " + PageNumber(catalogPage + 1) + " пуста.";
                    }
                    else if (!string.IsNullOrEmpty(WorkshopBrowser.LastSearchError))
                    {
                        // Сбой метаданных Steam раньше выглядел как «ничего не найдено».
                        lblStatus.Text = "Не удалось получить данные Steam: " + WorkshopBrowser.LastSearchError;
                    }
                    else
                    {
                        lblStatus.Text = "Найдено в Steam Workshop в волне " + PageNumber(catalogPage) + ": " + catalogItems.Count;
                    }
                    btnNextPage.IsEnabled = catalogItems.Count > 0;
                    btnPrevPage.IsEnabled = catalogPage > 1;
                }));
            }
            catch (Exception ex)
            {
                AppLogger.Error("WORKSHOP", "SearchCatalogAsync", ex);
                try
                {
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        if (currentGen != catalogSearchGen) return;
                        ShowCatalogLoader(false);
                        lblStatus.Text = "Ошибка загрузки каталога: " + ex.Message;
                    }));
                }
                catch { }
            }
        });
    }

    private bool isWaitingDownload = false;
    private VtolQol.Ui.SeekBar progressBar = null;

    private void BtnDownloadWs_Click(object sender, EventArgs e)
    {
        if (isWaitingDownload)
        {
            WorkshopBrowser.CancelWait = true;
            return;
        }

        if (lstLiveries.SelectedIndex < 0 || lstLiveries.SelectedIndex >= catalogItems.Count)
        {
            VtolQol.Ui.UiMessageBox.Show(this, "Выберите ливрею из каталога.", "Внимание", false);
            return;
        }

        WorkshopCatalogItem item = catalogItems[lstLiveries.SelectedIndex];
        string existingFolder = GetWorkshopItemFolder(item.PublishedFileId);
        if (!string.IsNullOrEmpty(existingFolder) && Directory.Exists(existingFolder))
        {
            OpenCatalogItemIn3D(item, existingFolder);
            return;
        }

        isWaitingDownload = true;
        btnDownloadWs.Content = "⏳ Подписка... (нажмите для отмены)";

        progressBar = new VtolQol.Ui.SeekBar();
        progressBar.Max = 100;
        progressBar.Value = 5;
        progressBar.ShowThumb = false;
        progressBar.IsHitTestVisible = false;
        // Координаты считает ApplyLayout (см. блок «полоса прогресса скачивания»).
        // Раньше они были литералами (500/396): на минимуме 860x560 полоса 390 px
        // выходила за окно и обрезалась, а в штатном размере накрывала превью и
        // колонку действий, то есть рисовалась поверх кнопок.
        root.Children.Add(progressBar);
        ApplyLayout();

        ThreadPool.QueueUserWorkItem(delegate
        {
            bool downloaded = false;
            string errMsg = null;
            try
            {
                downloaded = WorkshopBrowser.SubscribeAndDownloadWorkshop(item, gameRoot, delegate(int pct, string msg)
                {
                    try
                    {
                        Dispatcher.BeginInvoke(new Action(delegate
                        {
                            if (!isWaitingDownload) return;
                            if (progressBar != null) progressBar.Value = Math.Max(0, Math.Min(100, pct));
                            lblStatus.Text = msg;
                            btnDownloadWs.Content = "⏳ " + msg;
                        }));
                    }
                    catch { }
                });
            }
            catch (Exception ex)
            {
                errMsg = ex.Message;
                AppLogger.Error("WORKSHOP", "BtnDownloadWs_Click", ex);
            }

            try
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    isWaitingDownload = false;
                    if (progressBar != null)
                    {
                        root.Children.Remove(progressBar);
                        progressBar = null;
                    }
                    btnDownloadWs.Content = "⬇ Скачать ливрею";

                    if (downloaded)
                    {
                        lblStatus.Text = "✔ Ливрея \"" + item.Title + "\" скачана и установлена!";
                        // Ищем строку скачанной ливреи по ID, а не по текущему
                        // SelectedIndex: за время загрузки каталог могли обновить.
                        int downloadedIdx = -1;
                        int rows = Math.Min(catalogItems.Count, lstLiveries.Items.Count);
                        for (int i = 0; i < rows; i++)
                        {
                            if (catalogItems[i].PublishedFileId == item.PublishedFileId) { downloadedIdx = i; break; }
                        }
                        if (downloadedIdx >= 0)
                        {
                            // Меняем существующую строку на месте (LiveryRow теперь
                            // уведомляет об изменениях). Подмена элемента в
                            // Items[selIdx] пересоздавала контейнер и сбрасывала
                            // выделение — отсюда очищенное «ПРЕВЬЮ» после скачивания.
                            LiveryRow row = lstLiveries.Items[downloadedIdx] as LiveryRow;
                            if (row != null)
                            {
                                LiveryRow fresh = CatalogRowFor(item, true);
                                row.Installed = fresh.Installed;
                                row.Text = fresh.Text;
                            }
                        }
                        // Кнопки действий относятся к ВЫБРАННОЙ строке. Если после
                        // завершения выбрана она же (обычный случай) — переводим
                        // пару «Скачать/3D» в режим установленной ливреи.
                        if (downloadedIdx >= 0 && lstLiveries.SelectedIndex == downloadedIdx)
                        {
                            SetCatalogPrimaryButtonMode(true);
                            btnDeleteWs.Visibility = Visibility.Visible;
                        }
                        ApplyLayout();
                    }
                    else if (!string.IsNullOrEmpty(errMsg))
                    {
                        lblStatus.Text = "Ошибка: " + errMsg;
                    }
                    else
                    {
                        lblStatus.Text = "Загрузка отменена или превышено время ожидания.";
                    }
                }));
            }
            catch { }
        });
    }

    private TextBlock lblPreviewLoader = null;
    private int previewLoadGen = 0;

    private void SetPreviewLoaderText(string text)
    {
        if (lblPreviewLoader == null)
        {
            lblPreviewLoader = new TextBlock();
            lblPreviewLoader.Background = VtolQol.Ui.UiTheme.GlassLoBrush;
            lblPreviewLoader.Foreground = VtolQol.Ui.UiTheme.CyanBrush;
            lblPreviewLoader.FontFamily = VtolQol.Ui.UiTheme.MonoFamily;
            lblPreviewLoader.FontWeight = FontWeights.SemiBold;
            lblPreviewLoader.TextAlignment = TextAlignment.Center;
            lblPreviewLoader.VerticalAlignment = VerticalAlignment.Center;
            lblPreviewLoader.Visibility = Visibility.Collapsed;
            root.Children.Add(lblPreviewLoader);
            Canvas.SetZIndex(lblPreviewLoader, 50);
        }

        if (string.IsNullOrEmpty(text))
        {
            lblPreviewLoader.Visibility = Visibility.Collapsed;
        }
        else
        {
            lblPreviewLoader.Text = text;
            lblPreviewLoader.Width = Math.Max(40, picPreviewFrame.Width - 20);
            lblPreviewLoader.Height = 32;
            Canvas.SetLeft(lblPreviewLoader, Canvas.GetLeft(picPreviewFrame) + 10);
            Canvas.SetTop(lblPreviewLoader, Canvas.GetTop(picPreviewFrame) + (picPreviewFrame.Height - 32) / 2);
            lblPreviewLoader.Visibility = Visibility.Visible;
        }
    }

    private string GetWorkshopItemFolder(string publishedFileId)
    {
        if (string.IsNullOrEmpty(gameRoot) || string.IsNullOrEmpty(publishedFileId)) return "";
        string steamLibRoot = Path.GetFullPath(Path.Combine(gameRoot, @"..\..\.."));
        return Path.Combine(steamLibRoot, @"steamapps\workshop\content\667970", publishedFileId);
    }

    private void BtnDeleteWs_Click(object sender, EventArgs e)
    {
        if (!isCatalogMode || lstLiveries.SelectedIndex < 0 || lstLiveries.SelectedIndex >= catalogItems.Count) return;
        WorkshopCatalogItem item = catalogItems[lstLiveries.SelectedIndex];
        string folderPath = GetWorkshopItemFolder(item.PublishedFileId);

        if (string.IsNullOrEmpty(folderPath) || !Directory.Exists(folderPath))
        {
            btnDeleteWs.Visibility = Visibility.Collapsed;
            ApplyLayout();
            return;
        }

        if (VtolQol.Ui.UiMessageBox.Ask("Отписаться и удалить Workshop-ливрею \"" + item.Title + "\"?", "Подтверждение удаления"))
        {
            try
            {
                bool unsubscribed;
                bool deleted = WorkshopBrowser.UnsubscribeAndDeleteWorkshop(folderPath, gameRoot, out unsubscribed);
                if (deleted)
                {
                    int selIdx = lstLiveries.SelectedIndex;
                    if (selIdx >= 0 && selIdx < lstLiveries.Items.Count)
                    {
                        // Та же ловушка, что при скачивании: подмена элементы
                        // сбрасывает выделение. Обновляем строку на месте.
                        LiveryRow row = lstLiveries.Items[selIdx] as LiveryRow;
                        if (row != null)
                        {
                            LiveryRow fresh = CatalogRowFor(item, false);
                            row.Installed = fresh.Installed;
                            row.Text = fresh.Text;
                        }
                    }
                    SetCatalogPrimaryButtonMode(false);
                    btnDeleteWs.Visibility = Visibility.Collapsed;
                    ApplyLayout();
                }
                // Раньше результат отписки не проверялся: папка удалялась, подписка
                // оставалась живой, и Steam скачивал ливрею заново — при сообщении «удалена».
                lblStatus.Text = deleted
                    ? ("Ливрея \"" + item.Title + "\" удалена" + (unsubscribed
                        ? " из Steam Workshop."
                        : ", но отписка не удалась — закройте VTOL VR и повторите."))
                    : ("Папка не удалена (отписка " + (unsubscribed ? "выполнена" : "не удалась") + ").");
            }
            catch (Exception ex)
            {
                VtolQol.Ui.UiMessageBox.Show(this, "Ошибка удаления: " + ex.Message, "Ошибка", false);
            }
        }
    }

    private void SetCatalogPrimaryButtonMode(bool isInstalled)
    {
        if (isInstalled)
        {
            btnDownloadWs.Content = "🎮 3D-просмотр";
            btnDownloadWs.Kind = VtolQol.Ui.BtnKind.Ghost;
            btnDownloadWs.AccentColor = VtolQol.Ui.UiTheme.Purple;
        }
        else
        {
            btnDownloadWs.Content = "⬇ Скачать ливрею";
            btnDownloadWs.Kind = VtolQol.Ui.BtnKind.Glow;
            btnDownloadWs.AccentColor = VtolQol.Ui.UiTheme.Accent;
        }
    }

    private void OpenCatalogItemIn3D(WorkshopCatalogItem item, string folderPath)
    {
        try
        {
            LiveryEntry parsed = LiveryParser.ParseFolder(folderPath, "Workshop");
            if (string.IsNullOrEmpty(parsed.Name) || parsed.Name == item.PublishedFileId)
                parsed.Name = item.Title;
            if (parsed.Aircraft == "Не определен" && !string.IsNullOrEmpty(item.AircraftTag) && item.AircraftTag != "Не определен")
                parsed.Aircraft = item.AircraftTag;

            Livery3DViewerWindow viewer = new Livery3DViewerWindow(parsed);
            viewer.ShowDialog();
        }
        catch (Exception ex)
        {
            VtolQol.Ui.UiMessageBox.Show(this, "Ошибка открытия 3D-просмотра: " + ex.Message, "Ошибка", false);
        }
    }

    private void UpdatePreview()
    {
        int currentPrevGen = ++previewLoadGen;
        if (isWaitingDownload) WorkshopBrowser.CancelWait = true;
        picPreview.Source = null;
        SetPreviewLoaderText(null);

        if (isCatalogMode)
        {
            if (lstLiveries.SelectedIndex < 0 || lstLiveries.SelectedIndex >= catalogItems.Count)
            {
                lblPreviewInfo.Text = "Выберите скин из каталога";
                SetCatalogPrimaryButtonMode(false);
                btnDeleteWs.Visibility = Visibility.Collapsed;
                ApplyLayout();
                return;
            }
            WorkshopCatalogItem item = catalogItems[lstLiveries.SelectedIndex];
            lblPreviewInfo.Text = item.Title + " (ID: " + item.PublishedFileId + ")";

            string wsFolder = GetWorkshopItemFolder(item.PublishedFileId);
            bool isInstalled = (!string.IsNullOrEmpty(wsFolder) && Directory.Exists(wsFolder));
            SetCatalogPrimaryButtonMode(isInstalled);
            btnDeleteWs.Visibility = isInstalled ? Visibility.Visible : Visibility.Collapsed;
            ApplyLayout();

            if (string.IsNullOrEmpty(item.PreviewUrl))
            {
                SetPreviewLoaderText("Превью отсутствует");
                return;
            }

            SetPreviewLoaderText("⏳ Загрузка превью...");
            string url = item.PreviewUrl;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    WorkshopBrowser.EnableTls12();
                    using (System.Net.WebClient wc = new System.Net.WebClient())
                    {
                        byte[] data = wc.DownloadData(url);
                        Dispatcher.BeginInvoke(new Action(delegate
                        {
                            if (currentPrevGen != previewLoadGen || !isCatalogMode) return;
                            // Разбор картинки — внутри отложенного делегата, поэтому catch
                            // вокруг DownloadData его не ловит. Любой ответ не-картинкой
                            // (HTML-страница ошибки Steam, битый PNG) раньше давал
                            // необработанное исключение в UI-потоке.
                            try
                            {
                                SetPreviewLoaderText(null);
                                picPreview.Source = BitmapFromBytes(data);
                            }
                            catch
                            {
                                picPreview.Source = null;
                                SetPreviewLoaderText("Не удалось загрузить превью");
                            }
                        }));
                    }
                }
                catch
                {
                    try
                    {
                        Dispatcher.BeginInvoke(new Action(delegate
                        {
                            if (currentPrevGen == previewLoadGen && isCatalogMode)
                                SetPreviewLoaderText("Не удалось загрузить превью");
                        }));
                    }
                    catch { }
                }
            });
            return;
        }

        LiveryEntry entry = GetSelectedEntry();
        if (entry == null)
        {
            lblPreviewInfo.Text = "Выберите ливрею (ПКМ — назначить борт)";
            return;
        }

        lblPreviewInfo.Text = entry.Name + " (" + entry.Aircraft + ")";
        if (!string.IsNullOrEmpty(entry.PreviewPath) && File.Exists(entry.PreviewPath))
        {
            try
            {
                // Штатный декриптор текстур проекта: у игровых .pngb/.jpgb заголовок
                // стоит не с нуля и пиксели XOR-зашифрованы. Раньше байты подавались
                // прямо в BitmapImage, и такая ливрея показывала «Ошибка чтения превью».
                picPreview.Source = LiveryParser.LoadTextureBitmap(entry.PreviewPath);
            }
            catch { SetPreviewLoaderText("Ошибка чтения превью"); }
        }
        else
        {
            SetPreviewLoaderText("Превью отсутствует");
        }
    }

    // Загрузка картинки из байтов: CacheOption=OnLoad, чтобы файл не держался.
    private static BitmapImage BitmapFromBytes(byte[] data)
    {
        BitmapImage bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.StreamSource = new MemoryStream(data);
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    // =====================================================================
    // Проверка целостности ливрей — логика вынесена в LiveryIntegrity.
    // =====================================================================
    private void BtnLiveryIntegrity_Click(object sender, EventArgs e)
    {
        // Скан рекурсивный и на большой папке ливрей заметно занимал UI-поток:
        // обработчик Click не возвращался, окно «замерзало» без всякого признака
        // занятости. Теперь обход диска идёт в фоне с прогрессом в строке статуса,
        // а диалоги показывает LiveryIntegrity.Present уже в UI-потоке.
        if (btnLiveryInt.IsEnabled == false) return;
        btnLiveryInt.IsEnabled = false;
        SetStatus("Проверка ливрей: начинаю скан…");
        string root = gameRoot;

        ThreadPool.QueueUserWorkItem(delegate
        {
            LiveryIntegrity.ScanResult scan = null;
            string err = null;
            try
            {
                scan = LiveryIntegrity.Scan(root, delegate(string msg)
                {
                    // Прогресс приходит из фонового потока — в UI только через Dispatcher.
                    try { Dispatcher.BeginInvoke(new Action(delegate { SetStatus(msg); })); } catch { }
                });
            }
            catch (Exception ex)
            {
                err = ex.Message;
                AppLogger.Error("LIVERY", "Проверка целостности ливрей", ex);
            }

            try
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    btnLiveryInt.IsEnabled = true;
                    if (scan == null)
                    {
                        SetStatus("Проверка ливрей не удалась: " + err + " (подробности в логе)");
                        return;
                    }
                    LiveryIntegrity.Present(scan, this, SetStatus, delegate { LoadLiveries(); });
                }));
            }
            catch { }
        });
    }

    private string GetLiveriesRootDir()
    {
        if (string.IsNullOrEmpty(gameRoot) || !Directory.Exists(gameRoot))
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VTOL_QoL", "CustomLiveries");
        return Path.Combine(gameRoot, "CustomLiveries");
    }

    private void SetStatus(string text)
    {
        if (lblStatus != null) lblStatus.Text = text ?? "";
    }

    // Автопочинка через CLI (--livery-fix) — делегируем в LiveryIntegrity.
    public static string RunAutoFix(string gameRoot, out string logPath)
    {
        return LiveryIntegrity.RunAutoFix(gameRoot, out logPath);
    }

    private void LoadLiveries()
    {
        lstLiveries.Items.Clear();
        currentEntries.Clear();
        string dir = GetLiveriesRootDir();
        string filterAc = cmbAircraft.SelectedText.Length > 0 ? cmbAircraft.SelectedText : "Все самолеты";
        string searchQ = txtSearch != null ? (txtSearch.Text ?? "").Trim() : "";

        List<LiveryEntry> local = LiveryParser.ScanLocal(dir);
        currentEntries.AddRange(local);

        if (chkWorkshop.IsChecked == true && !string.IsNullOrEmpty(gameRoot))
        {
            string steamLibRoot = Path.GetFullPath(Path.Combine(gameRoot, @"..\..\.."));
            List<LiveryEntry> ws = LiveryParser.ScanWorkshop(steamLibRoot);
            currentEntries.AddRange(ws);
        }

        filteredEntries.Clear();
        foreach (LiveryEntry e in currentEntries)
        {
            bool matchAc = (filterAc == "Все самолеты" || e.Aircraft.Equals(filterAc, StringComparison.OrdinalIgnoreCase));
            bool matchText = (string.IsNullOrEmpty(searchQ) || e.Name.IndexOf(searchQ, StringComparison.OrdinalIgnoreCase) >= 0);
            if (matchAc && matchText)
            {
                filteredEntries.Add(e);
                lstLiveries.Items.Add(RowFor(e));
            }
        }
        lblStatus.Text = string.Format("Путь: {0} | Найдено: {1}", dir, lstLiveries.Items.Count);
        UpdatePreview();
    }

    private LiveryEntry GetSelectedEntry()
    {
        if (lstLiveries.SelectedIndex < 0 || lstLiveries.SelectedIndex >= filteredEntries.Count) return null;
        return filteredEntries[lstLiveries.SelectedIndex];
    }

    private void Btn3D_Click(object sender, EventArgs e)
    {
        LiveryEntry entry = GetSelectedEntry();
        if (entry == null)
        {
            VtolQol.Ui.UiMessageBox.Show(this, "Выберите ливрею для просмотра.", "Внимание", false);
            return;
        }
        try
        {
            Livery3DViewerWindow viewer = new Livery3DViewerWindow(entry);
            viewer.ShowDialog();
            int idx = lstLiveries.SelectedIndex;
            if (idx >= 0 && idx < filteredEntries.Count)
            {
                lstLiveries.Items[idx] = RowFor(entry);
                UpdatePreview();
            }
        }
        catch (Exception ex)
        {
            VtolQol.Ui.UiMessageBox.Show(this, "Ошибка открытия 3D-просмотра: " + ex.Message, "Ошибка", false);
        }
    }

    private void BtnInstallFolder_Click(object sender, EventArgs e)
    {
        // Выбор папки — своё WPF-окно: FolderBrowserDialog тянет WinForms.
        string src = VtolQol.Ui.UiFolderPicker.Pick(this, "");
        if (src == null) return;

        string folderName = Path.GetFileName(src);
        string dst = Path.Combine(GetLiveriesRootDir(), folderName);
        try
        {
            Directory.CreateDirectory(dst);
            foreach (string f in Directory.GetFiles(src, "*.*", SearchOption.AllDirectories))
            {
                string rel = f.Substring(src.Length).TrimStart('\\', '/');
                string target = Path.Combine(dst, rel);
                string parent = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                File.Copy(f, target, true);
            }
            LoadLiveries();
            VtolQol.Ui.UiMessageBox.Show(this, "Ливрея \"" + folderName + "\" добавлена!", "Готово", true);
        }
        catch (Exception ex)
        {
            VtolQol.Ui.UiMessageBox.Show(this, "Ошибка установки скина: " + ex.Message, "Ошибка", false);
        }
    }

    private void BtnInstallZip_Click(object sender, EventArgs e)
    {
        Microsoft.Win32.OpenFileDialog ofd = new Microsoft.Win32.OpenFileDialog();
        ofd.Filter = "ZIP-архив (*.zip)|*.zip";
        if (ofd.ShowDialog(this) != true) return;

        string installed;
        if (LiveryParser.InstallZip(ofd.FileName, GetLiveriesRootDir(), out installed))
        {
            LoadLiveries();
            // Показываем фактическую папку: при занятом имени InstallZip добавляет
            // суффикс _2.._99 вместо тихого удаления прежней ливреи.
            VtolQol.Ui.UiMessageBox.Show(this, "Архив распакован: "
                + (string.IsNullOrEmpty(installed) ? "(папка не сообщена)" : Path.GetFileName(installed)),
                "Готово", true);
        }
        else
        {
            VtolQol.Ui.UiMessageBox.Show(this, "Не удалось распаковать архив.", "Ошибка", false);
        }
    }

    private void BtnDelete_Click(object sender, EventArgs e)
    {
        LiveryEntry entry = GetSelectedEntry();
        if (entry == null)
        {
            VtolQol.Ui.UiMessageBox.Show(this, "Выберите ливрею для удаления.", "Внимание", false);
            return;
        }

        string msg = entry.Source == "Workshop"
            ? "Отписаться и удалить Workshop-ливрею \"" + entry.Name + "\"?"
            : "Удалить камуфляж \"" + entry.Name + "\"?";

        if (!VtolQol.Ui.UiMessageBox.Ask(msg, "Подтверждение удаления")) return;

        try
        {
            if (entry.Source == "Workshop")
            {
                // Результат отписки раньше не проверялся: папка удалялась, подписка
                // оставалась живой, Steam скачивал ливрею заново — при сообщении
                // «удалена». Теперь статус говорит, что именно произошло.
                bool unsubscribed;
                bool deleted = WorkshopBrowser.UnsubscribeAndDeleteWorkshop(entry.FolderPath, gameRoot, out unsubscribed);
                LoadLiveries();
                lblStatus.Text = deleted
                    ? ("Ливрея \"" + entry.Name + "\" удалена" + (unsubscribed
                        ? " из Steam Workshop."
                        : ", но отписка не удалась — закройте VTOL VR и повторите."))
                    : ("Папка не удалена (отписка " + (unsubscribed ? "выполнена" : "не удалась") + ").");
                return;
            }

            if (Directory.Exists(entry.FolderPath))
                Directory.Delete(entry.FolderPath, true);

            LoadLiveries();
            lblStatus.Text = "Ливрея \"" + entry.Name + "\" удалена.";
        }
        catch (Exception ex)
        {
            VtolQol.Ui.UiMessageBox.Show(this, "Ошибка удаления: " + ex.Message, "Ошибка", false);
        }
    }
}
