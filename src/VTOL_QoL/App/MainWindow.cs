using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

// =========================================================================
// === ГЛАВНОЕ ОКНО (WPF) ==================================================
// =========================================================================
// Порт MainForm. Экран тот же: 568 px ширины, без системной рамки, HUD-фон,
// зона перетаскивания, кнопки запуска и инструментов, панель индикаторов.
// Логика (Steam/VDF, загрузки yt-dlp, трекер, статус) перенесена без изменений.
//
// ПОЧЕМУ АБСОЛЮТНЫЕ КООРДИНАТЫ: экран нарисован по пикселям и проверен замерами
// (§13.6). Canvas сохраняет раскладку один в один, а не переизобретает её
// вёрсткой, где легко получить перекрытия.
public class MainWindow : VtolQol.Ui.ChromeWindow
{
    private VtolQol.Ui.UiTextBox txtPath;
    private VtolQol.Ui.GlowButton btnStopDownload;
    private VtolQol.Ui.GlowButton btnManageMusic;
    private Border pnlDropZone;
    private TextBlock lblDropText;
    private bool optShuffle;
    private bool optLoudNorm;
    private bool optDiscord;
    private bool optDucking;
    private bool optAudioSwitch;
    private bool optDiagnostics;
    private bool optKillSound;
    private VtolQol.Ui.GlowButton btnInstall;
    private TextBlock lblStatus;
    private VtolQol.Ui.SeekBar progressBar;
    private VtolQol.Ui.GlowButton btnLiveryManager;
    private VtolQol.Ui.GlowButton btnDebrief;
    private VtolQol.Ui.GlowButton btnServers;
    // «⚙ ОПЦИИ» и «📊 СТАТИСТИКА» раньше были локальными переменными конструктора,
    // поэтому SetControlsEnabled физически не мог их выключить: во время загрузки они
    // оставались активными и открывали окна поверх работающего потока.
    private VtolQol.Ui.GlowButton btnSettings;
    private VtolQol.Ui.GlowButton btnStats;
    private volatile Process currentWorkerProcess = null;
    private volatile bool isCancelRequested = false;
    private volatile bool isDownloadBusy = false;
    // Перезапуск Steam идёт в фоне (см. BtnInstall_Click). Пока он не закончился, окно
    // остаётся живым, поэтому второе нажатие «СТАРТ VTOL VR» надо гасить: иначе оно
    // снова убило бы steamwebhelper в середине запуска клиента.
    private volatile bool steamRestartBusy = false;
    private GameTracker tracker = new GameTracker();
    private TextBlock lblIndDiscord;
    private TextBlock lblIndMusic;
    private TextBlock lblIndAudio;
    private TextBlock lblIndPilot;
    private TextBlock lblIndSteam;
    private TextBlock lblIndNet;
    private volatile int netState = 0; // 0 = проверка, 1 = всё ок, 2 = частично, 3 = нет сети
    private volatile bool netYtOk = false;
    private volatile bool netDcOk = false;
    private volatile bool netStmOk = false;
    private volatile string netVpnName = "";
    private DispatcherTimer uiStatusTimer;
    private volatile bool bgDiscordRunning = false;
    private volatile bool bgSteamRunning = false;
    private volatile int bgTrackCount = -1;
    private volatile bool bgProbeBusy = false;
    private VtolQol.Ui.SettingsWindow openSettingsWindow = null;
    private VtolQol.Ui.ServerBrowserWindow openServersWindow = null;
    private VtolQol.Ui.MusicManagerWindow openMusicWindow = null;
    private LiveryManagerWindow openLiveryWindow = null;
    private VtolQol.Ui.DebriefWindow openDebriefWindow = null;
    private VtolQol.Ui.AudioSettingsWindow openAudioWindow = null;
    private VtolQol.Ui.LogDiagnosticsWindow openDiagWindow = null;
    private VtolQol.Ui.StatsCenterWindow openStatsWindow = null;

    // Путь к собственному exe: раньше это был ExePath() из
    // WinForms, теперь берём из процесса (WPF-аналога нет).
    private static string ExePath()
    {
        try { return Process.GetCurrentProcess().MainModule.FileName; }
        catch { return Assembly.GetExecutingAssembly().Location; }
    }

    public MainWindow()
    {
        // Title остаётся настоящим: по нему второй экземпляр программы ищет окно
        // (FindWindow в AppBootstrap). Подпись в шапке — отдельное свойство Caption.
        Title = "VTOL QoL";
        Caption = "/// VTOL QoL ///";
        Width = 568;
        Height = 456;                  // 420 содержимого + 34 шапки + 2 рамки (шаблон ChromeWindow)
        MinWidth = 568;
        MaxWidth = 568;
        MinHeight = 456;
        MaxHeight = 456;
        ResizeMode = ResizeMode.NoResize;
        ShowMaximize = false;
        Backdrop = VtolQol.Ui.BackdropMode.Hud;   // градиент, сетка, HUD-рамка и уголки
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        optShuffle = SettingsManager.GetBool("Shuffle", true);
        optLoudNorm = SettingsManager.GetBool("LoudNorm", true);
        optDiscord = SettingsManager.GetBool("Discord", true);
        optDucking = SettingsManager.GetBool("Ducking", true);
        optAudioSwitch = SettingsManager.GetBool("AudioSwitch", true);
        optDiagnostics = SettingsManager.GetBool("DiagnosticsEnabled", false);
        optKillSound = SettingsManager.GetBool("KillSoundEnabled", true);

        Canvas root = new Canvas();

        // Главное окно рисует фон и панели само (HUD, градиент, сетка), поэтому
        // на смену палитры оно должно перерисовать себя целиком. Без этой
        // подписки новая палитра применялась только при случайном наведении
        // на интерактивный элемент.
        VtolQol.Ui.UiTheme.PaletteChanged += delegate
        {
            try
            {
                InvalidateVisual();
                root.InvalidateVisual();
                VtolQol.Ui.UiTheme.RepaintOpenWindows();
            }
            catch { }
        };
        // 420, а не 428: шаблон окна отдаёт под содержимое Height − 2 px рамки −
        // UiTheme.ChromeHeight (34) = 420. С прежними 428 последние 8 px канвы были
        // недостижимы, и любой новый элемент ниже y=420 молча обрезался бы рамкой.
        root.Width = 568;
        root.Height = 420;
        root.Focusable = true;

        // Скрытое поле пути к RadioMusic: в старом окне оно тоже было невидимым,
        // но в него попадал путь из настроек и из диалога выбора папки.
        txtPath = new VtolQol.Ui.UiTextBox();
        txtPath.Visibility = Visibility.Collapsed;
        txtPath.Text = SettingsManager.Get("RadioMusicDir", FindVtolMusicDir());
        root.Children.Add(txtPath);

        // ---- зона перетаскивания ----
        pnlDropZone = new Border();
        pnlDropZone.Background = VtolQol.Ui.UiTheme.GlassLoBrush;
        pnlDropZone.BorderBrush = VtolQol.Ui.UiTheme.BorderBrush;
        pnlDropZone.BorderThickness = new Thickness(1);
        pnlDropZone.CornerRadius = new CornerRadius(6);
        pnlDropZone.Width = 520;
        pnlDropZone.Height = 86;
        Canvas.SetLeft(pnlDropZone, 24);
        Canvas.SetTop(pnlDropZone, 14);
        pnlDropZone.Cursor = Cursors.Hand;
        pnlDropZone.AllowDrop = true;
        pnlDropZone.DragEnter += PnlDropZone_DragEnter;
        pnlDropZone.DragLeave += PnlDropZone_DragLeave;
        pnlDropZone.Drop += PnlDropZone_DragDrop;
        // Клик по зоне во время загрузки раньше всё равно пытался вставить ссылку
        // (AllowDrop = false выключает только бросание файлов), то есть элемент вёл
        // себя как живой, отвечая статусом «Уже идёт загрузка/обработка».
        pnlDropZone.MouseLeftButtonUp += delegate { if (!isDownloadBusy) TryPasteLinkFromClipboard(true); };
        root.Children.Add(pnlDropZone);

        lblDropText = new TextBlock();
        lblDropText.Text = "[ ПЕРЕТАЩИТЕ ТРЕКИ, ПАПКИ ИЛИ ССЫЛКУ СЮДА ]\nНажмите Ctrl+V или кликните для вставки ссылки\n(MP3, FLAC, WAV, MP4, YouTube, SoundCloud, Радио)";
        lblDropText.TextAlignment = TextAlignment.Center;
        lblDropText.FontFamily = VtolQol.Ui.UiTheme.UiFamily;
        lblDropText.FontSize = VtolQol.Ui.UiTheme.UiSize;
        lblDropText.Foreground = VtolQol.Ui.UiTheme.TextBrush;
        lblDropText.VerticalAlignment = VerticalAlignment.Center;
        lblDropText.HorizontalAlignment = HorizontalAlignment.Center;
        lblDropText.IsHitTestVisible = false;
        pnlDropZone.Child = lblDropText;

        PreviewKeyDown += delegate(object s, KeyEventArgs e)
        {
            if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control)
            {
                TryPasteLinkFromClipboard(true);
                e.Handled = true;
            }
        };

        // ---- прогресс и «СТОП» (появляются только при загрузке) ----
        progressBar = new VtolQol.Ui.SeekBar();
        progressBar.Width = 430;
        progressBar.Height = 16;
        progressBar.ShowThumb = false;
        progressBar.IsHitTestVisible = false;
        progressBar.Max = 100;
        progressBar.Value = 0;
        progressBar.Visibility = Visibility.Collapsed;
        Canvas.SetLeft(progressBar, 24);
        Canvas.SetTop(progressBar, 108);
        root.Children.Add(progressBar);

        btnStopDownload = MakeButton("⏹ СТОП", VtolQol.Ui.BtnKind.Ghost, VtolQol.Ui.UiTheme.Danger, 460, 105, 84, 22, root);
        btnStopDownload.Visibility = Visibility.Collapsed;
        btnStopDownload.Click += BtnStopDownload_Click;

        lblStatus = new TextBlock();
        lblStatus.Text = "Готов к работе.";
        lblStatus.FontFamily = VtolQol.Ui.UiTheme.UiFamily;
        lblStatus.FontSize = VtolQol.Ui.UiTheme.UiSize;
        // Второстепенный текст берём из темы: прежний литерал «серебро» (192,192,192)
        // не следовал за палитрой и спорил с цветами остальных подписей.
        lblStatus.Foreground = VtolQol.Ui.UiTheme.TextDimBrush;
        lblStatus.Width = 520;
        // Длинный статус (полный путь, текст ошибки) раньше обрезался краем окна без
        // многоточия и подсказки — теперь обрезается явно, а полный текст в ToolTip.
        lblStatus.TextTrimming = TextTrimming.CharacterEllipsis;
        Canvas.SetLeft(lblStatus, 22);
        Canvas.SetTop(lblStatus, 130);
        root.Children.Add(lblStatus);

        // ---- главные кнопки ----
        btnInstall = MakeButton("▶ СТАРТ VTOL VR", VtolQol.Ui.BtnKind.Glow, VtolQol.Ui.UiTheme.Accent, 24, 158, 255, 42, root);
        // Кегль НЕ перебиваем: GlowButton рисует подпись сам, всегда шрифтом
        // UiTheme.UiBoldFace/UiSize (Core\UiControls.cs:360), а FontSize не читает
        // вовсе. Прежние 13.33 и 11.33 были мёртвыми присваиваниями и сбивали
        // представление о том, что ряд кнопок набран одним кеглем.
        btnInstall.FontWeight = FontWeights.SemiBold;
        btnInstall.Click += BtnInstall_Click;

        btnLiveryManager = MakeButton("✈ МЕНЕДЖЕР ЛИВРЕЙ", VtolQol.Ui.BtnKind.Glow, VtolQol.Ui.UiTheme.Purple, 290, 158, 254, 42, root);
        btnLiveryManager.Click += BtnLiveryManager_Click;

        btnManageMusic = MakeButton("♫ ТРЕКИ", VtolQol.Ui.BtnKind.Glow, VtolQol.Ui.UiTheme.Cyan, 24, 208, 124, 38, root);
        btnManageMusic.Click += BtnManageMusic_Click;

        // Акцент из темы, а не литералом: сырой (96,150,255) не перекрашивался
        // при смене палитры, хотя все соседние кнопки следуют за темой.
        btnServers = MakeButton("🌐 СЕРВЕРЫ", VtolQol.Ui.BtnKind.Glow, VtolQol.Ui.UiTheme.Cyan, 156, 208, 124, 38, root);
        btnServers.Click += BtnServers_Click;

        btnDebrief = MakeButton("🎯 РАЗБОР БОЯ", VtolQol.Ui.BtnKind.Glow, VtolQol.Ui.UiTheme.Warn, 288, 208, 124, 38, root);
        btnDebrief.Click += BtnDebrief_Click;

        btnSettings = MakeButton("⚙ ОПЦИИ", VtolQol.Ui.BtnKind.Ghost, VtolQol.Ui.UiTheme.TextDim, 420, 208, 124, 38, root);
        btnSettings.Click += delegate { OpenSettingsDialog(); };

        btnStats = MakeButton("📊 СТАТИСТИКА", VtolQol.Ui.BtnKind.Glow, VtolQol.Ui.UiTheme.Accent, 24, 254, 520, 34, root);
        btnStats.Click += BtnStats_Click;

        // ---- панель индикаторов ----
        Border pnlIndicators = new Border();
        pnlIndicators.Background = VtolQol.Ui.UiTheme.GlassLoBrush;
        pnlIndicators.BorderBrush = VtolQol.Ui.UiTheme.BorderBrush;
        pnlIndicators.BorderThickness = new Thickness(1);
        pnlIndicators.CornerRadius = new CornerRadius(6);
        pnlIndicators.Width = 520;
        pnlIndicators.Height = 62;
        Canvas.SetLeft(pnlIndicators, 24);
        Canvas.SetTop(pnlIndicators, 296);
        root.Children.Add(pnlIndicators);

        Canvas ind = new Canvas();
        pnlIndicators.Child = ind;

        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += delegate { netState = 0; TriggerNetworkCheck(true); };
        System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged += delegate { netState = 0; TriggerNetworkCheck(true); };

        lblIndDiscord = MakeIndicator("● Discord: проверка...", 8, 5, 245, ind);
        lblIndDiscord.FontWeight = FontWeights.SemiBold;
        lblIndDiscord.MouseLeftButtonUp += delegate { OnDiscordIndicatorClick(); };

        lblIndMusic = MakeIndicator("● Треки: проверка... ⚙", 260, 5, 250, ind);
        lblIndMusic.Cursor = Cursors.Hand;
        lblIndMusic.MouseLeftButtonUp += BtnBrowse_Click;
        lblIndMusic.MouseEnter += delegate { lblIndMusic.FontWeight = FontWeights.SemiBold; };
        lblIndMusic.MouseLeave += delegate { lblIndMusic.FontWeight = FontWeights.Normal; };
        ToolTipService.SetToolTip(lblIndMusic, "Нажмите, чтобы изменить путь к папке RadioMusic");

        lblIndAudio = MakeIndicator("● VR Аудио: проверка... ⚙", 8, 23, 245, ind);
        lblIndAudio.Cursor = Cursors.Hand;
        lblIndAudio.MouseLeftButtonUp += BtnAudioSettings_Click;
        lblIndAudio.MouseEnter += delegate { lblIndAudio.FontWeight = FontWeights.SemiBold; };
        lblIndAudio.MouseLeave += delegate { lblIndAudio.FontWeight = FontWeights.Normal; };
        ToolTipService.SetToolTip(lblIndAudio, "Нажмите, чтобы выбрать наушники и микрофон VR-шлема");

        lblIndPilot = MakeIndicator("● Пилот: —", 260, 23, 250, ind);
        lblIndPilot.Foreground = VtolQol.Ui.UiTheme.CyanBrush;

        lblIndSteam = MakeIndicator("● Steam: проверка... ⚙", 8, 41, 245, ind);
        lblIndSteam.Cursor = Cursors.Hand;
        lblIndSteam.MouseLeftButtonUp += delegate { OnSteamIndicatorClick(); };
        lblIndSteam.MouseEnter += delegate { lblIndSteam.FontWeight = FontWeights.SemiBold; };
        lblIndSteam.MouseLeave += delegate { lblIndSteam.FontWeight = FontWeights.Normal; };
        ToolTipService.SetToolTip(lblIndSteam, "Нажмите, чтобы проверить интеграцию со Steam");

        lblIndNet = MakeIndicator("● Сеть: проверка... ↻", 260, 41, 250, ind);
        lblIndNet.Cursor = Cursors.Hand;
        lblIndNet.MouseLeftButtonUp += delegate
        {
            netState = 0;
            RefreshStatusIndicators();
            TriggerNetworkCheck(true);
        };
        lblIndNet.MouseEnter += delegate { lblIndNet.FontWeight = FontWeights.SemiBold; };
        lblIndNet.MouseLeave += delegate { lblIndNet.FontWeight = FontWeights.Normal; };
        ToolTipService.SetToolTip(lblIndNet, "Проверка доступа к YouTube, Discord и Steam (нажмите для повтора)");

        // ---- подвал: ссылки на логи и подпись ----
        TextBlock lblAppLog = MakeLink("🐞 лог проги", 22, 363, root);
        lblAppLog.MouseLeftButtonUp += delegate { try { Process.Start("notepad.exe", AppLogger.GetLogPath()); } catch { } };

        TextBlock lblGameLog = MakeLink("🔧 лог игры", 122, 363, root);
        lblGameLog.MouseLeftButtonUp += BtnDiagnostics_Click;

        TextBlock lblAuthor = new TextBlock();
        lblAuthor.Text = "by L.Shutze";
        lblAuthor.FontFamily = VtolQol.Ui.UiTheme.UiFamily;
        lblAuthor.FontSize = VtolQol.Ui.UiTheme.SmallSize;
        lblAuthor.Foreground = VtolQol.Ui.UiTheme.TextDimBrush;
        Canvas.SetLeft(lblAuthor, 468);
        Canvas.SetTop(lblAuthor, 363);
        root.Children.Add(lblAuthor);

        Content = root;

        uiStatusTimer = new DispatcherTimer();
        uiStatusTimer.Interval = TimeSpan.FromMilliseconds(1500);
        uiStatusTimer.Tick += delegate { RefreshStatusIndicators(); };
        uiStatusTimer.Start();

        Closed += MainWindow_Closed;
        Loaded += MainWindow_Shown;
    }

    private VtolQol.Ui.GlowButton MakeButton(string text, VtolQol.Ui.BtnKind kind, Color accent, double left, double top, double width, double height, Canvas host)
    {
        VtolQol.Ui.GlowButton b = new VtolQol.Ui.GlowButton();
        b.Content = text;
        b.Kind = kind;
        b.AccentColor = accent;
        b.Width = width;
        b.Height = height;
        b.FontFamily = VtolQol.Ui.UiTheme.UiFamily;
        b.FontSize = VtolQol.Ui.UiTheme.UiSize;
        b.FontWeight = FontWeights.SemiBold;
        Canvas.SetLeft(b, left);
        Canvas.SetTop(b, top);
        host.Children.Add(b);
        return b;
    }

    private TextBlock MakeIndicator(string text, double left, double top, double width, Canvas host)
    {
        TextBlock tb = new TextBlock();
        tb.Text = text;
        tb.FontFamily = VtolQol.Ui.UiTheme.MonoFamily;
        tb.FontSize = 11.33;                        // 8.5 pt
        tb.Foreground = VtolQol.Ui.UiTheme.TextDimBrush;
        tb.Width = width;
        // Обрезка многоточием — страховка от «расползания» статуса на соседа:
        // строка статуса меняется в рантайме, и однажды длинный вариант уже
        // наехал на правый индикатор (проба поймала OVERLAP на 51 px).
        tb.TextTrimming = TextTrimming.CharacterEllipsis;
        Canvas.SetLeft(tb, left);
        Canvas.SetTop(tb, top);
        host.Children.Add(tb);
        return tb;
    }

    private TextBlock MakeLink(string text, double left, double top, Canvas host)
    {
        TextBlock tb = new TextBlock();
        tb.Text = text;
        tb.FontFamily = VtolQol.Ui.UiTheme.MonoFamily;
        tb.FontSize = VtolQol.Ui.UiTheme.SmallSize;
        tb.Foreground = VtolQol.Ui.UiTheme.TextDimBrush;
        tb.Cursor = Cursors.Hand;
        tb.MouseEnter += delegate { tb.Foreground = VtolQol.Ui.UiTheme.AccentBrush; };
        tb.MouseLeave += delegate { tb.Foreground = VtolQol.Ui.UiTheme.TextDimBrush; };
        Canvas.SetLeft(tb, left);
        Canvas.SetTop(tb, top);
        host.Children.Add(tb);
        return tb;
    }

    private void OpenSettingsDialog()
    {
        // Окно «Опции» уже переписано на WPF (SettingsWindow). Пока главное окно
        // остаётся WinForms, диалог открывается модально — WPF-окно под циклом
        // диспетчера работает так же, как WinForms-форма.
        if (openSettingsWindow != null)
        {
            openSettingsWindow.Activate();
            return;
        }

        VtolQol.Ui.SettingsWindow dlg = new VtolQol.Ui.SettingsWindow();
        openSettingsWindow = dlg;
        try
        {
            dlg.ShowDialog();
        }
        finally
        {
            openSettingsWindow = null;
        }

        // Флаги читаются после закрытия — как было с SettingsDialogForm.
        optShuffle = dlg.ChkShuffle.IsChecked == true;
        optLoudNorm = dlg.ChkLoudNorm.IsChecked == true;
        optDiscord = dlg.ChkDiscord.IsChecked == true;
        optDucking = dlg.ChkDucking.IsChecked == true;
        optAudioSwitch = dlg.ChkAudioSwitch.IsChecked == true;
        optDiagnostics = dlg.ChkDiagnostics.IsChecked == true;
        optKillSound = dlg.ChkKillSound.IsChecked == true;

        tracker.DiscordEnabled = optDiscord;
        tracker.DuckingEnabled = optDucking;
        tracker.AudioSwitchEnabled = optAudioSwitch;
        tracker.DiagnosticsEnabled = optDiagnostics;
        SaveCheckboxSettings();
        RefreshStatusIndicators();
    }
    private void MainWindow_Shown(object sender, RoutedEventArgs e)
    {
        // Диагностические режимы окно не показывают вовсе, но окно поднимает и
        // проба вёрстки (--ui-probe main). В ней нельзя запускать трекер и
        // синхронизацию со Steam: это фон, сеть и чужие конфиги.
        if (AppState.DiagnosticMode)
        {
            RefreshStatusIndicators();
            return;
        }

        if (VtolQol.Ui.DebriefWindow.PerfTestActive)
        {
            // Режим автотеста производительности 2D: сразу открываем разбор боя,
            // он сам загрузит повтор, снимет с паузы и прогонит цикл зума с логированием.
            BtnDebrief_Click(null, null);
        }
        ThreadPool.QueueUserWorkItem(delegate { SilentSync(true); });
        TriggerNetworkCheck();
        tracker.DiscordEnabled = optDiscord;
        tracker.DuckingEnabled = optDucking;
        tracker.AudioSwitchEnabled = optAudioSwitch;
        tracker.DiagnosticsEnabled = optDiagnostics;
        // Трекер поднимаем только когда мьютекс наш: если игру уже ведёт --shuffle,
        // второй трекер запомнит подменённые VR-устройства как исходные и вернёт
        // звук не туда (см. AppState.TrackerOwnedHere).
        if (AppState.TrackerOwnedHere) tracker.Start();
        RefreshStatusIndicators();
    }

    private DateTime lastNetCheckUtc = DateTime.MinValue;
    private int netCheckBusyFlag = 0;

    private void TriggerNetworkCheck(bool force = false)
    {
        if (force)
        {
            Interlocked.Exchange(ref netCheckBusyFlag, 1);
        }
        else if (Interlocked.CompareExchange(ref netCheckBusyFlag, 1, 0) != 0)
        {
            return;
        }
        lastNetCheckUtc = DateTime.UtcNow;

        ThreadPool.QueueUserWorkItem(delegate {
            try
            {
                netVpnName = SteamLobbyScanner.DetectActiveVpnOrTunnel();
                bool hasInet = System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable();
                if (!hasInet)
                {
                    netYtOk = false; netDcOk = false; netStmOk = false;
                    netState = 3;
                }
                else
                {
                    // Проверяем YouTube, Discord и Steam параллельно с жёстким таймаутом 2 сек
                    Func<string, bool> probe = delegate(string url) { try { return CheckHostReachable(url); } catch { return false; } };
                    Task<bool>[] probes = new Task<bool>[]
                    {
                        Task.Run(delegate { return probe("https://youtube.com"); }),
                        Task.Run(delegate { return probe("https://discord.com"); }),
                        Task.Run(delegate { return probe("https://steamcommunity.com"); })
                    };
                    try { Task.WaitAll(probes, 2000); } catch { }

                    bool yt = probes[0].Status == TaskStatus.RanToCompletion && probes[0].Result;
                    bool dc = probes[1].Status == TaskStatus.RanToCompletion && probes[1].Result;
                    bool stm = probes[2].Status == TaskStatus.RanToCompletion && probes[2].Result;

                    netYtOk = yt;
                    netDcOk = dc;
                    netStmOk = stm;

                    if (netYtOk && netDcOk && netStmOk) netState = 1;
                    else if (!netYtOk && !netDcOk && !netStmOk) netState = 3;
                    else netState = 2;
                }

                try { this.Dispatcher.BeginInvoke(new Action(RefreshStatusIndicators)); } catch { }
            }
            catch
            {
                netState = 3;
            }
            finally
            {
                Interlocked.Exchange(ref netCheckBusyFlag, 0);
            }
        });
    }

    private bool CheckHostReachable(string url)
    {
        try
        {
            WorkshopBrowser.EnableTls12();
            System.Net.HttpWebRequest req = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(url);
            req.Method = "GET";
            req.KeepAlive = false;
            req.ServicePoint.ConnectionLeaseTimeout = 0;
            req.ServicePoint.MaxIdleTime = 0;
            req.Timeout = 1800;
            req.ReadWriteTimeout = 1800;
            req.AllowAutoRedirect = true;
            req.UserAgent = "Mozilla/5.0";
            using (System.Net.HttpWebResponse resp = (System.Net.HttpWebResponse)req.GetResponse())
                return ((int)resp.StatusCode >= 200 && (int)resp.StatusCode < 500);
        }
        catch (System.Net.WebException wex)
        {
            if (wex.Response != null)
            {
                try { wex.Response.Close(); } catch { }
                return true;
            }
            return false;
        }
        catch { return false; }
    }

    private void ProbeEnvironmentAsync()
    {
        if (bgProbeBusy) return;
        bgProbeBusy = true;
        string mDir = "";
        try { mDir = txtPath.Text.Trim('"'); } catch { }

        ThreadPool.QueueUserWorkItem(delegate {
            try
            {
                Process[] dc = Process.GetProcessesByName("Discord");
                bgDiscordRunning = dc.Length > 0;
                foreach (Process p in dc) p.Dispose();

                bgSteamRunning = IsSteamRunning();

                if (!string.IsNullOrEmpty(mDir) && Directory.Exists(mDir))
                {
                    int cnt = 0;
                    foreach (string f in Directory.EnumerateFiles(mDir, "*.mp3", SearchOption.TopDirectoryOnly))
                        cnt++;
                    bgTrackCount = cnt;
                }
                else
                {
                    bgTrackCount = -1;
                }
            }
            catch { }
            finally { bgProbeBusy = false; }
        });
    }

    private void RefreshStatusIndicators()
    {
        if (lblIndDiscord == null) return;

        if ((DateTime.UtcNow - lastNetCheckUtc).TotalSeconds >= 6)
            TriggerNetworkCheck();

        ProbeEnvironmentAsync();
        bool discordProcRunning = bgDiscordRunning;

        if (!optDiscord)
        {
            lblIndDiscord.Text = "● Discord: выключен";
            lblIndDiscord.Foreground = VtolQol.Ui.UiTheme.TextMuteBrush;
            lblIndDiscord.Cursor = Cursors.Arrow;
        }
        else if (tracker.IsDiscordAccessDenied)
        {
            lblIndDiscord.Text = "● Discord: права админа ⚙";
            lblIndDiscord.Foreground = VtolQol.Ui.UiTheme.B(Color.FromRgb(255, 69, 0));
            lblIndDiscord.Cursor = Cursors.Hand;
        }
        else if (!discordProcRunning)
        {
            lblIndDiscord.Text = "● Discord: не запущен ⚙";
            lblIndDiscord.Foreground = VtolQol.Ui.UiTheme.B(Color.FromRgb(255, 69, 0));
            lblIndDiscord.Cursor = Cursors.Hand;
        }
        else if (tracker.IsDiscordConnected && tracker.IsDiscordLoggedIn)
        {
            string u = !string.IsNullOrEmpty(tracker.DiscordUsername) ? (" (" + tracker.DiscordUsername + ")") : "";
            lblIndDiscord.Text = tracker.IsGameActive ? ("● Discord: активен" + u) : ("● Discord: вход выполнен" + u);
            lblIndDiscord.Foreground = VtolQol.Ui.UiTheme.AccentBrush;
            lblIndDiscord.Cursor = Cursors.Arrow;
        }
        else if (tracker.IsDiscordConnected && !tracker.IsDiscordLoggedIn)
        {
            lblIndDiscord.Text = "● Discord: не выполнен вход";
            lblIndDiscord.Foreground = VtolQol.Ui.UiTheme.B(Color.FromRgb(255, 215, 0));
            lblIndDiscord.Cursor = Cursors.Arrow;
        }
        else
        {
            lblIndDiscord.Text = "● Discord: запущен (вход/ожидание)";
            lblIndDiscord.Foreground = VtolQol.Ui.UiTheme.TextDimBrush;
            lblIndDiscord.Cursor = Cursors.Arrow;
        }

        string mDir = txtPath.Text.Trim('"');
        if (!string.IsNullOrEmpty(mDir) && Directory.Exists(mDir))
        {
            int count = Math.Max(0, bgTrackCount);
            lblIndMusic.Text = "● RadioMusic: " + count + " тр. ⚙";
            lblIndMusic.Foreground = count > 0 ? VtolQol.Ui.UiTheme.AccentBrush : VtolQol.Ui.UiTheme.WarnBrush;
        }
        else
        {
            lblIndMusic.Text = "● RadioMusic: задать путь ⚙";
            lblIndMusic.Foreground = VtolQol.Ui.UiTheme.B(Color.FromRgb(255, 69, 0));
        }

        string vrPb = SettingsManager.Get("VrPlaybackId", "");
        string vrCp = SettingsManager.Get("VrCaptureId", "");
        if (!optAudioSwitch)
        {
            lblIndAudio.Text = "● VR Аудио: выключено ⚙";
            lblIndAudio.Foreground = VtolQol.Ui.UiTheme.TextMuteBrush;
        }
        else if (!string.IsNullOrEmpty(vrPb) || !string.IsNullOrEmpty(vrCp))
        {
            lblIndAudio.Text = "● VR Аудио: настроено ⚙";
            lblIndAudio.Foreground = VtolQol.Ui.UiTheme.AccentBrush;
        }
        else
        {
            lblIndAudio.Text = "● VR Аудио: не выбрано ⚙";
            lblIndAudio.Foreground = VtolQol.Ui.UiTheme.B(Color.FromRgb(255, 215, 0));
        }

        string pilot = tracker.ActivePilotName;
        if (tracker.IsGameActive)
        {
            lblIndPilot.Text = "● " + (pilot != "—" ? pilot + ": " : "") + tracker.ActiveFlightSummary;
            lblIndPilot.Foreground = VtolQol.Ui.UiTheme.B(Color.FromRgb(0, 255, 255));
        }
        else
        {
            lblIndPilot.Text = "● Игра: не запущена";
            lblIndPilot.Foreground = VtolQol.Ui.UiTheme.TextDimBrush;
        }

        if (lblIndSteam != null)
        {
            bool steamRunning = bgSteamRunning;
            // Автозапуск пишет SilentSync: основной путь — рядом с exe, а в AppData только
            // если папка программы недоступна на запись. Раньше индикатор смотрел ТОЛЬКО
            // на AppData-файл: на чистой машине его не было никогда (вечное «настроить
            // автозапуск»), а здесь зелёный «✔» держался на файле от 28.11, который
            // запускал старую копию программы из AppData.
            string batNearExe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Shuffle.bat");
            string batFallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VTOL_QoL", "Shuffle.bat");
            bool batReady = File.Exists(batNearExe) || File.Exists(batFallback);
            // Программа в ограниченном режиме: сама запустить Steam она не может —
            // клиент унаследует ограничения и покажет ошибку реестра. Подсказываем заранее.
            bool steamLaunchRestricted = !CanWriteSteamRegistry();

            if (steamLaunchRestricted && !steamRunning)
            {
                lblIndSteam.Text = "● Steam: огран. доступ ⚙";   // длинный вариант не влезал в колонку 245 px
                lblIndSteam.Foreground = VtolQol.Ui.UiTheme.B(Color.FromRgb(255, 215, 0));
            }
            else if (steamRunning && batReady)
            {
                lblIndSteam.Text = "● Steam: подключён ✔";
                lblIndSteam.Foreground = VtolQol.Ui.UiTheme.AccentBrush;
            }
            else if (steamRunning && !batReady)
            {
                lblIndSteam.Text = "● Steam: настроить автозапуск ⚙";
                lblIndSteam.Foreground = VtolQol.Ui.UiTheme.B(Color.FromRgb(255, 215, 0));
            }
            else
            {
                lblIndSteam.Text = "● Steam: не запущен ⚙";
                lblIndSteam.Foreground = VtolQol.Ui.UiTheme.B(Color.FromRgb(255, 69, 0));
            }
        }

        if (lblIndNet != null)
        {
            bool hasVpn = !string.IsNullOrEmpty(netVpnName);

            if (netState == 0)
            {
                lblIndNet.Text = "● Сеть: проверка... ↻";
                lblIndNet.Foreground = VtolQol.Ui.UiTheme.TextDimBrush;
            }
            else if (netState == 3)
            {
                lblIndNet.Text = "● Сеть: нет интернета ✖";
                lblIndNet.Foreground = VtolQol.Ui.UiTheme.B(Color.FromRgb(255, 69, 0));
            }
            else if (hasVpn)
            {
                // При включённом VPN всегда показываем состояние каждого сервиса (YT, DC, STM)
                lblIndNet.Text = string.Format("● VPN: YT{0} DC{1} STM{2}",
                    netYtOk ? "✔" : "✖", netDcOk ? "✔" : "✖", netStmOk ? "✔" : "✖");
                lblIndNet.Foreground = (netState == 1) ? VtolQol.Ui.UiTheme.B(Color.FromRgb(0, 255, 255)) : VtolQol.Ui.UiTheme.B(Color.FromRgb(255, 215, 0));
            }
            else if (netState == 1)
            {
                lblIndNet.Text = "● Сеть: Прямое соединение ✔";
                lblIndNet.Foreground = VtolQol.Ui.UiTheme.AccentBrush;
            }
            else
            {
                lblIndNet.Text = string.Format("● Прямое: YT{0} DC{1} STM{2}",
                    netYtOk ? "✔" : "✖", netDcOk ? "✔" : "✖", netStmOk ? "✔" : "✖");
                lblIndNet.Foreground = VtolQol.Ui.UiTheme.B(Color.FromRgb(255, 215, 0));
            }

            // Подсказка индикатора сети: в WPF это присоединённое свойство
            // ToolTipService, поэтому выставляем её на каждом обновлении.
            string tipText = string.Format(
                "Маршрут: {0}\nYouTube: {1} | Discord: {2} | Steam: {3}\n(Нажмите для принудительной проверки)",
                hasVpn ? ("VPN / туннель (" + netVpnName + ")") : "Прямое подключение (без VPN)",
                netYtOk ? "доступен" : "недоступен",
                netDcOk ? "доступен" : "недоступен",
                netStmOk ? "доступен" : "недоступен");
            ToolTipService.SetToolTip(lblIndNet, tipText);
        }
    }

    private void SaveCheckboxSettings()

    {
        SettingsManager.SetBool("Shuffle", optShuffle);
        SettingsManager.SetBool("LoudNorm", optLoudNorm);
        SettingsManager.SetBool("Discord", optDiscord);
        SettingsManager.SetBool("Ducking", optDucking);
        SettingsManager.SetBool("AudioSwitch", optAudioSwitch);
        SettingsManager.SetBool("DiagnosticsEnabled", optDiagnostics);
        SettingsManager.SetBool("KillSoundEnabled", optKillSound);
        SettingsManager.Set("RadioMusicDir", txtPath.Text);
        SettingsManager.Save();
    }


    private void BtnBrowse_Click(object sender, EventArgs e)
    {
        // Выбор папки — своё WPF-окно (UiFolderPicker): FolderBrowserDialog из
        // WinForms больше не используется (§14 AGENTS.md).
        string picked = VtolQol.Ui.UiFolderPicker.Pick(this, txtPath.Text);
        if (picked != null)
        {
            txtPath.Text = picked;
            SaveCheckboxSettings();
            RefreshStatusIndicators();
        }
    }

    private void BtnInstall_Click(object sender, EventArgs e)
    {
        // Перезапуск Steam выполняется в фоне, окно при этом живое: второе нажатие
        // не должно убивать steamwebhelper повторно, оно только сообщает о ходе дела.
        if (steamRestartBusy)
        {
            UpdateStatus("Перезапускаю Steam — дождитесь завершения...", 40);
            return;
        }

        SaveCheckboxSettings();
        // Синхронизацию делаем в фоне, чтобы не подвешивать окно на время работы с файлами.
        ThreadPool.QueueUserWorkItem(delegate { SilentSync(false); });

        bool steamRunning = IsSteamRunning();
        bool elevated = IsRunningAsAdmin();
        bool steamWritable = CanWriteSteamRegistry();
        AppLogger.Log("STEAM", "Кнопка СТАРТ VTOL VR: Steam запущен=" + steamRunning
            + ", программа под админом=" + elevated
            + ", раздел Steam в реестре доступен для записи=" + steamWritable);

        // Сначала приводим Steam в известное состояние: клиент либо рабочий, либо его нет.
        // Бывает, что steam.exe запущен, но так и не записал свои данные в реестр —
        // такой клиент команд не обрабатывает, а пользователю показывает ошибку
        // «Путь к разделу Steam в реестре недоступен для записи».
        if (steamRunning && !CheckRunningSteamIsUsable())
        {
            UpdateStatus("Запустите Steam обычным ярлыком и нажмите кнопку снова.", 0);
            return;
        }
        steamRunning = IsSteamRunning();   // клиент мог быть закрыт при перезапуске

        // Опасно только ЗАПУСКАТЬ Steam из админского процесса: тогда Steam стартует
        // с повышенными правами и теряет доступ к своему реестру.
        // Если Steam уже работает — просьба «запусти игру» ему безвредна:
        // новый процесс не создаётся, права никуда не наследуются.
        if (!steamRunning && elevated)
        {
            UpdateStatus("Запустите Steam обычным ярлыком (не от имени администратора).", 0);
            VtolQol.Ui.UiMessageBox.Show(this,
                "Steam не запущен, а программа работает от имени администратора.\n\n"
                + "Сначала запустите Steam обычным ярлыком (меню «Пуск», не от имени администратора). "
                + "После этого кнопка будет запускать игру нормально.",
                "Сначала запустите Steam", false);
            return;
        }

        // Второй случай того же вреда: у нашего процесса нет права записи в раздел
        // Steam в реестре. Причины две — урезанный токен (песочница, AppContainer,
        // низкий уровень целостности) или испорченные права самого раздела.
        // Steam, запущенный из такого процесса, наследует ограничение и показывает
        // «Путь к разделу Steam в реестре недоступен для записи»; игра не стартует.
        if (!steamRunning && !steamWritable && !PrepareSafeSteamLaunch())
        {
            UpdateStatus("Steam запустите вручную и нажмите кнопку снова.", 0);
            return;
        }

        // Steam бывает «полузапущенным»: steam.exe есть, а steamwebhelper нет.
        // В таком состоянии клиент не обрабатывает команды — игра просто не стартует,
        // и со стороны это выглядит как «кнопка ничего не делает».
        if (steamRunning && Process.GetProcessesByName("steamwebhelper").Length == 0)
        {
            AppLogger.Log("STEAM", "Steam в некорректном состоянии: steam.exe есть, steamwebhelper нет");
            if (elevated)
            {
                UpdateStatus("Steam работает некорректно. Перезапустите его вручную.", 0);
                VtolQol.Ui.UiMessageBox.Show(this,
                    "Steam запущен некорректно (нет процесса steamwebhelper), поэтому команда запуска игры до него не доходит.\n\n"
                    + "Перезапустите Steam вручную: закройте его и откройте обычным ярлыком.",
                    "Steam работает некорректно", false);
                return;
            }

            bool fix = VtolQol.Ui.UiMessageBox.Ask(
                "Steam запущен некорректно (нет процесса steamwebhelper), поэтому команда запуска игры до него не доходит.\n\n"
                + "Перезапустить Steam автоматически? Он будет закрыт и открыт заново обычным способом.",
                "Steam работает некорректно");
            if (!fix)
            {
                UpdateStatus("Перезапустите Steam вручную и нажмите кнопку снова.", 0);
                return;
            }

            UpdateStatus("Перезапускаю Steam...", 40);
            // Закрытие и повторный запуск Steam (Thread.Sleep(3000) и ожидание
            // steamwebhelper до 60 с) уводим в фон: в UI-потоке окно не перерисовывалось
            // до ~63 секунд, Windows показывал «Не отвечает», статус «Перезапускаю Steam...»
            // физически не успевал отрисоваться, а человек закрывал программу ровно
            // в середине перезапуска клиента.
            steamRestartBusy = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { RestartSteamBlocking(); }
                finally { steamRestartBusy = false; }
                // Пуск игры продолжаем в UI-потоке: дальше работают UpdateStatus
                // и модальные диалоги.
                try { Dispatcher.BeginInvoke(new Action(delegate { LaunchGameViaSteam(steamRunning); })); } catch { }
            });
            return;
        }

        LaunchGameViaSteam(steamRunning);
    }

    // Запуск игры через Steam и проверка, что процесс игры действительно появился.
    // Вынесено из обработчика кнопки: после фонового перезапуска Steam этот шаг
    // продолжается из колбэка, то есть тоже в UI-потоке (модальные диалоги ниже).
    private void LaunchGameViaSteam(bool steamRunning)
    {
        UpdateStatus(steamRunning ? "Запускаю VTOL VR через Steam..." : "Запускаю Steam и VTOL VR...", 60);

        try
        {
            Process.Start(new ProcessStartInfo("steam://rungameid/667970") { UseShellExecute = true });
        }
        catch (Exception exStart)
        {
            AppLogger.Error("STEAM", "Запуск steam://rungameid/667970", exStart);
            UpdateStatus("Не удалось запустить игру: " + exStart.Message, 0);
            VtolQol.Ui.UiMessageBox.Show(this, "Не удалось запустить VTOL VR:\n" + exStart.Message,
                "Ошибка запуска", false);
            return;
        }

        // Проверяем по факту: появился ли процесс игры. Иначе говорим прямо, что не сработало.
        // 90 секунд, а не 20: холодный старт Steam + SteamVR (vrmonitor, шлем) занимает
        // заметно больше, и раньше программа успевала объявить «игра не запустилась»,
        // хотя клиент в этот момент как раз поднимал VR.
        ThreadPool.QueueUserWorkItem(delegate
        {
            for (int i = 0; i < 90; i++)
            {
                Thread.Sleep(1000);
                if (Process.GetProcessesByName("VTOLVR").Length > 0)
                {
                    AppLogger.Log("STEAM", "VTOL VR запустился (через " + (i + 1) + " c)");
                    UpdateStatus("VTOL VR запускается...", 100);
                    return;
                }
                // Игра может стартовать под именем процесса, которое Steam задал сам:
                // проверяем ещё и окно SteamVR-сессии, чтобы не ругаться преждевременно.
                if (i == 30 && Process.GetProcessesByName("steam").Length == 0
                    && Process.GetProcessesByName("steamwebhelper").Length == 0)
                {
                    AppLogger.Log("STEAM", "Через 30 секунд после steam://rungameid клиент Steam так и не поднялся");
                    UpdateStatus("Steam не отвечает. Запустите его вручную и нажмите кнопку снова.", 0);
                    return;
                }
            }
            AppLogger.Log("STEAM", "VTOL VR не появился за 90 секунд после steam://rungameid");
            UpdateStatus("Игра не запустилась. Проверьте Steam.", 0);
        });
    }

    // Перезапуск Steam из некорректного состояния (steam.exe есть, steamwebhelper нет).
    // Внутри Thread.Sleep и ожидание до 60 секунд, поэтому вызывать ТОЛЬКО из фона:
    // в UI-потоке это и давало окно «Не отвечает» (см. BtnInstall_Click).
    private void RestartSteamBlocking()
    {
        try
        {
            foreach (Process sp in Process.GetProcessesByName("steam")) { try { sp.Kill(); } catch { } sp.Dispose(); }
            foreach (Process sp in Process.GetProcessesByName("steamwebhelper")) { try { sp.Kill(); } catch { } sp.Dispose(); }
            Thread.Sleep(3000);
            Process.Start(new ProcessStartInfo("steam://open/main") { UseShellExecute = true });

            for (int i = 0; i < 60; i++)
            {
                Thread.Sleep(1000);
                if (Process.GetProcessesByName("steamwebhelper").Length > 0) break;
            }
            AppLogger.Log("STEAM", "После перезапуска: steam=" + Process.GetProcessesByName("steam").Length
                + " webhelper=" + Process.GetProcessesByName("steamwebhelper").Length);
        }
        catch (Exception exRestart) { AppLogger.Error("STEAM", "Перезапуск Steam", exRestart); }
    }

    private void BtnServers_Click(object sender, EventArgs e)
    {
        // Браузер серверов уже WPF (ServerBrowserWindow, §14 AGENTS.md).
        if (openServersWindow != null)
        {
            openServersWindow.Activate();
            return;
        }
        string dir = txtPath.Text.Trim('"');
        string gameRoot = Directory.Exists(dir) ? Path.GetFullPath(Path.Combine(dir, "..")) : "";
        VtolQol.Ui.ServerBrowserWindow w = new VtolQol.Ui.ServerBrowserWindow(gameRoot);
        openServersWindow = w;
        w.Closed += delegate { openServersWindow = null; };
        w.Show();
    }

    private void BtnManageMusic_Click(object sender, EventArgs e)
    {
        // Окно «Треки» уже WPF (MusicManagerWindow, §14 AGENTS.md).
        if (openMusicWindow != null)
        {
            openMusicWindow.Activate();
            return;
        }
        string dir = txtPath.Text.Trim('"');
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
        {
            VtolQol.Ui.UiMessageBox.Show(this, "Сначала укажите корректную папку RadioMusic!", "Внимание", false);
            return;
        }
        VtolQol.Ui.MusicManagerWindow w = new VtolQol.Ui.MusicManagerWindow(dir);
        openMusicWindow = w;
        w.Closed += delegate { openMusicWindow = null; };
        w.Show();
    }

    private void BtnLiveryManager_Click(object sender, EventArgs e)
    {
        if (openLiveryWindow != null) { openLiveryWindow.Activate(); return; }
        string dir = txtPath.Text.Trim('"');
        string gameRoot = Directory.Exists(dir) ? Path.GetFullPath(Path.Combine(dir, "..")) : "";
        LiveryManagerWindow lw = new LiveryManagerWindow(gameRoot);
        // Ссылка раньше НЕ сохранялась, поэтому проверка openLiveryWindow выше была
        // мертва и каждое нажатие открывало новое окно (и новый скан ливрей).
        openLiveryWindow = lw;
        lw.Closed += delegate { openLiveryWindow = null; };
        lw.Show();
    }

    private void BtnDebrief_Click(object sender, EventArgs e)
    {
        if (openDebriefWindow != null) { openDebriefWindow.Activate(); return; }
        VtolQol.Ui.DebriefWindow dw = new VtolQol.Ui.DebriefWindow();
        openDebriefWindow = dw;
        dw.Closed += delegate { openDebriefWindow = null; };
        dw.Show();
    }

    private void BtnStats_Click(object sender, EventArgs e)
    {
        if (openStatsWindow != null)
        {
            openStatsWindow.Activate();
            return;
        }
        // Окно статистики уже WPF (StatsCenterWindow, §14 AGENTS.md).
        VtolQol.Ui.StatsCenterWindow sw = new VtolQol.Ui.StatsCenterWindow();
        openStatsWindow = sw;
        sw.Closed += delegate { openStatsWindow = null; };
        sw.Show();
    }

    private void BtnAudioSettings_Click(object sender, EventArgs e)
    {
        // Окно переписано на WPF (AudioSettingsWindow). Открывается немодально,
        // как и раньше; поле очищаем по событию Closed.
        if (openAudioWindow != null)
        {
            openAudioWindow.Activate();
            return;
        }
        VtolQol.Ui.AudioSettingsWindow w = new VtolQol.Ui.AudioSettingsWindow();
        openAudioWindow = w;
        w.Closed += delegate { openAudioWindow = null; };
        w.Show();
    }

    private void BtnDiagnostics_Click(object sender, EventArgs e)
    {
        if (openDiagWindow != null)
        {
            openDiagWindow.Activate();
            return;
        }
        VtolQol.Ui.LogDiagnosticsWindow w = new VtolQol.Ui.LogDiagnosticsWindow();
        openDiagWindow = w;
        w.Closed += delegate
        {
            openDiagWindow = null;
            // Флаг мог быть сохранён внутри окна — подхватываем, как раньше.
            optDiagnostics = SettingsManager.GetBool("DiagnosticsEnabled", false);
            tracker.DiagnosticsEnabled = optDiagnostics;
        };
        w.Show();
    }

    private void MainWindow_Closed(object sender, EventArgs e)
    {
        SaveCheckboxSettings();
        // Гасим дочерний процесс загрузки/записи (ffmpeg/yt-dlp), чтобы не оставлять его осиротевшим.
        try
        {
            isCancelRequested = true;
            if (currentWorkerProcess != null && !currentWorkerProcess.HasExited)
                currentWorkerProcess.Kill();
        }
        catch { }
        if (uiStatusTimer != null)
        {
            uiStatusTimer.Stop();
        }

        // Жёсткий выход из процесса сохранён с прежних времён (см. §8 AGENTS.md):
        // так гарантированно не остаются незакрытые файлы и дочерние процессы.
        // Но в диагностическом режиме процесс завершает сам вызывающий код —
        // иначе проба вёрстки умирает до записи отчёта.
        if (!AppState.DiagnosticMode) Environment.Exit(0);
    }

    private string FindVtolMusicDir()
    {
        string steamPath = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", "") as string;
        if (steamPath == null) steamPath = "";
        steamPath = steamPath.Replace('/', '\\');

        List<string> searchDirs = new List<string>();
        if (!string.IsNullOrEmpty(steamPath))
        {
            searchDirs.Add(Path.Combine(steamPath, @"steamapps\common\VTOL VR\RadioMusic"));
            string libVdf = Path.Combine(steamPath, @"steamapps\libraryfolders.vdf");
            if (File.Exists(libVdf))
            {
                string libText = File.ReadAllText(libVdf, Encoding.UTF8);
                foreach (Match m in Regex.Matches(libText, "\"path\"\\s+\"([^\"]+)\""))
                {
                    string libPath = m.Groups[1].Value.Replace("\\\\", "\\");
                    searchDirs.Add(Path.Combine(libPath, @"steamapps\common\VTOL VR\RadioMusic"));
                }
            }
        }

        foreach (char drive in "CDEFGH")
        {
            searchDirs.Add(drive + @":\SteamLibrary\steamapps\common\VTOL VR\RadioMusic");
            searchDirs.Add(drive + @":\Steam\steamapps\common\VTOL VR\RadioMusic");
            searchDirs.Add(drive + @":\Games\Steam\steamapps\common\VTOL VR\RadioMusic");
        }

        foreach (string dir in searchDirs) if (Directory.Exists(dir)) return dir;
        return "";
    }

    private static readonly object extractLock = new object();

    private void ExtractResource(string resName, string targetPath, bool forceOverwrite = false)
    {
        lock (extractLock)
        {
            if (!forceOverwrite && File.Exists(targetPath) && new FileInfo(targetPath).Length > 1024)
                return;

            using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resName))
            {
                if (stream == null) return;
                string tmpPath = targetPath + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
                try
                {
                    using (FileStream fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
                        stream.CopyTo(fs);

                    if (File.Exists(targetPath))
                    {
                        try { File.Delete(targetPath); }
                        catch { File.Delete(tmpPath); return; }
                    }
                    File.Move(tmpPath, targetPath);
                }
                catch
                {
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                }
            }
        }
    }

    private void EnsureLatestTools(string toolsDir, out string ffmpegPath, out string ytdlpPath)
    {
        ffmpegPath = Path.Combine(toolsDir, "ffmpeg.exe");
        ytdlpPath = Path.Combine(toolsDir, "yt-dlp.exe");
        ExtractResource("ffmpeg.exe", ffmpegPath, false);

        string curVer = Assembly.GetExecutingAssembly().GetName().Version.ToString();
        string savedVer = SettingsManager.Get("BundledToolsVersion", "");
        bool versionChanged = !string.Equals(curVer, savedVer, StringComparison.OrdinalIgnoreCase);
        ExtractResource("yt-dlp.exe", ytdlpPath, versionChanged);
        if (versionChanged && File.Exists(ytdlpPath))
        {
            SettingsManager.Set("BundledToolsVersion", curVer);
            SettingsManager.Save();
        }

        string lastUpdateStr = SettingsManager.Get("LastYtDlpSelfUpdate", "");
        DateTime lastUpd;
        if (File.Exists(ytdlpPath) && (!DateTime.TryParse(lastUpdateStr, out lastUpd) || (DateTime.UtcNow - lastUpd).TotalDays >= 7))
        {
            try
            {
                Process pUpd = Process.Start(new ProcessStartInfo(ytdlpPath, "-U") { WindowStyle = ProcessWindowStyle.Hidden, CreateNoWindow = true });
                if (pUpd != null)
                {
                    if (!pUpd.WaitForExit(15000))
                    {
                        // Не оставляем осиротевший yt-dlp, перезаписывающий свой же exe.
                        try { pUpd.Kill(); pUpd.WaitForExit(3000); } catch { }
                    }
                    pUpd.Dispose();
                }
                SettingsManager.Set("LastYtDlpSelfUpdate", DateTime.UtcNow.ToString("o"));
                SettingsManager.Save();
            }
            catch { }
        }
    }

    private string SanitizeHttpUrl(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string trimmed = raw.Trim().Trim('"', '\'', '<', '>');
        if (trimmed.IndexOfAny(new char[] { '"', '\r', '\n', '\0', '|', '&', ';', '`' }) >= 0)
            return null;

        Uri uri;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out uri)) return null;
        if (!uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
            !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            return null;

        return uri.AbsoluteUri;
    }

    private string GetUniqueOutputPath(string dir, string baseName, string ext, string sourcePath)
    {
        string cleanBase = Regex.Replace(baseName, @"^\d{4}_", "");
        if (string.IsNullOrWhiteSpace(cleanBase)) cleanBase = "Track";
        string candidate = Path.Combine(dir, cleanBase + ext);

        if (!string.IsNullOrEmpty(sourcePath) &&
            string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(candidate), StringComparison.OrdinalIgnoreCase))
        {
            return Path.Combine(dir, "__reencode_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ext);
        }

        int counter = 2;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(dir, string.Format("{0} ({1}){2}", cleanBase, counter, ext));
            counter++;
        }
        return candidate;
    }

    private void UpdateStatus(string text, int progress)
    {
        if (!Dispatcher.CheckAccess()) { try { Dispatcher.Invoke(new Action<string, int>(UpdateStatus), text, progress); } catch { } return; }
        lblStatus.Text = text;
        // Полный текст всегда доступен в подсказке: на узком окне строка обрезается.
        lblStatus.ToolTip = text;
        if (progress >= 0 && progress <= 100) progressBar.Value = progress;
    }

    // Ожидание в UI-потоке без заморозки окна. Thread.Sleep в обработчике кнопки
    // останавливает перерисовку: Windows решает, что программа «Не отвечает», и человек
    // видит последний кадр вместо только что выставленного статуса. Здесь очередь
    // диспетчера прокачивается, поэтому окно продолжает рисоваться и не седеет.
    // Таймаут тот же, что был у Thread.Sleep/WaitForExit — меняется только поведение окна.
    private static void PumpWait(int milliseconds)
    {
        if (milliseconds <= 0) return;
        DispatcherFrame frame = new DispatcherFrame();
        DispatcherTimer timer = new DispatcherTimer(DispatcherPriority.Background);
        timer.Interval = TimeSpan.FromMilliseconds(milliseconds);
        timer.Tick += delegate
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private void SetControlsEnabled(bool enabled)
    {
        if (!Dispatcher.CheckAccess()) { try { Dispatcher.Invoke(new Action<bool>(SetControlsEnabled), enabled); } catch { } return; }
        btnInstall.IsEnabled = enabled;
        btnManageMusic.IsEnabled = enabled;
        btnLiveryManager.IsEnabled = enabled;
        btnDebrief.IsEnabled = enabled;
        btnServers.IsEnabled = enabled;
        // Двух кнопок в этом перечислении не было (а «ОПЦИИ» вообще жила в локальной
        // переменной конструктора), поэтому во время загрузки они продолжали открывать
        // свои окна — в том числе модальные, поверх работающего потока.
        btnSettings.IsEnabled = enabled;
        btnStats.IsEnabled = enabled;
        pnlDropZone.AllowDrop = enabled;
        // Курсор зоны гасим вместе с приёмом файлов: иначе зона выглядит кликабельной,
        // хотя клик во время загрузки ничего не делает (см. обработчик MouseLeftButtonUp).
        pnlDropZone.Cursor = enabled ? Cursors.Hand : Cursors.Arrow;
        btnStopDownload.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        btnStopDownload.IsEnabled = !enabled;
        progressBar.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        if (enabled) { progressBar.Value = 0; currentWorkerProcess = null; }
    }

    private void BtnStopDownload_Click(object sender, EventArgs e)
    {
        isCancelRequested = true;
        try { if (currentWorkerProcess != null && !currentWorkerProcess.HasExited) currentWorkerProcess.Kill(); } catch { }
        UpdateStatus("Остановка процесса...", 0);
    }

    private void TryPasteLinkFromClipboard(bool notifyIfEmpty)
    {
        try
        {
            if (Clipboard.ContainsText())
            {
                string safeUrl = SanitizeHttpUrl(Clipboard.GetText());
                if (!string.IsNullOrEmpty(safeUrl))
                {
                    StartUrlDownload(safeUrl);
                    return;
                }
            }
            if (notifyIfEmpty)
                UpdateStatus("Скопируйте корректную ссылку (http/https) или перетащите файлы.", 0);
        }
        catch { }
    }

    private void PnlDropZone_DragEnter(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(DataFormats.UnicodeText) || e.Data.GetDataPresent(DataFormats.Text))
        {
            e.Effects = DragDropEffects.Copy;
            pnlDropZone.Background = VtolQol.Ui.UiTheme.B(VtolQol.Ui.UiTheme.Blend(VtolQol.Ui.UiTheme.Glass, VtolQol.Ui.UiTheme.Accent, 0.20));
        }
    }

    private void PnlDropZone_DragLeave(object sender, EventArgs e) { pnlDropZone.Background = VtolQol.Ui.UiTheme.GlassLoBrush; }

    private void PnlDropZone_DragDrop(object sender, DragEventArgs e)
    {
        pnlDropZone.Background = VtolQol.Ui.UiTheme.GlassLoBrush;

        if (!e.Data.GetDataPresent(DataFormats.FileDrop) && (e.Data.GetDataPresent(DataFormats.UnicodeText) || e.Data.GetDataPresent(DataFormats.Text)))
        {
            string rawDrop = e.Data.GetData(DataFormats.UnicodeText) as string ?? e.Data.GetData(DataFormats.Text) as string ?? "";
            string safeUrl = SanitizeHttpUrl(rawDrop);
            if (!string.IsNullOrEmpty(safeUrl))
            {
                StartUrlDownload(safeUrl);
                return;
            }
        }

        string gameDir = txtPath.Text.Trim('"');
        if (string.IsNullOrEmpty(gameDir) || !Directory.Exists(gameDir))
        {
            // Владелец обязателен: без него CenterOwner вырождается в центр экрана,
            // и сообщение не связано с главным окном ни позицией, ни z-порядком.
            VtolQol.Ui.UiMessageBox.Show(this, "Сначала укажите папку RadioMusic!", "Ошибка", false);
            return;
        }

        string[] droppedItems = (string[])e.Data.GetData(DataFormats.FileDrop);
        if (droppedItems == null || droppedItems.Length == 0) return;

        if (isDownloadBusy)
        {
            UpdateStatus("Уже идёт загрузка/обработка. Дождитесь завершения.", 0);
            return;
        }
        isDownloadBusy = true;
        // Тот же сброс, что и в StartUrlDownload: ДО показа «СТОП», иначе нажатая
        // в начале отмена затиралась внутри рабочего потока (после распаковки
        // ffmpeg и рекурсивного обхода перетащенных папок).
        isCancelRequested = false;

        SetControlsEnabled(false);
        ThreadPool.QueueUserWorkItem(delegate {
            try
            {
                string toolsDir = GetToolsDir();
                string ffmpegPath = Path.Combine(toolsDir, "ffmpeg.exe");
                ExtractResource("ffmpeg.exe", ffmpegPath, false);

                List<string> filesToProcess = new List<string>();
                string validExts = ".mp3.flac.wav.ogg.m4a.opus.aac.wma.mp4.mkv.webm.avi";

                foreach (string item in droppedItems)
                {
                    if (Directory.Exists(item))
                    {
                        foreach (string f in Directory.GetFiles(item, "*.*", SearchOption.AllDirectories))
                            if (validExts.Contains(Path.GetExtension(f).ToLower())) filesToProcess.Add(f);
                    }
                    else if (File.Exists(item) && validExts.Contains(Path.GetExtension(item).ToLower()))
                        filesToProcess.Add(item);
                }

                if (filesToProcess.Count == 0) { UpdateStatus("Не найдено поддерживаемых файлов.", 0); return; }

                for (int i = 0; i < filesToProcess.Count; i++)
                {
                    if (isCancelRequested) { UpdateStatus("Обработка отменена.", 0); return; }
                    string src = filesToProcess[i];
                    string baseName = Path.GetFileNameWithoutExtension(src);
                    bool isSameDir = string.Equals(Path.GetFullPath(Path.GetDirectoryName(src)), Path.GetFullPath(gameDir), StringComparison.OrdinalIgnoreCase);

                    if (isSameDir && Path.GetExtension(src).Equals(".mp3", StringComparison.OrdinalIgnoreCase) && !optLoudNorm)
                        continue;

                    string outMp3 = GetUniqueOutputPath(gameDir, baseName, ".mp3", src);
                    bool isInPlaceReencode = Path.GetFileName(outMp3).StartsWith("__reencode_");
                    int pct = (int)(((i + 1) / (double)filesToProcess.Count) * 100);
                    UpdateStatus(string.Format("Обработка [{0}/{1}]: {2}...", i + 1, filesToProcess.Count, baseName), pct);

                    if (File.Exists(ffmpegPath))
                    {
                        string afFilter = optLoudNorm ? "-af loudnorm=I=-14:TP=-1.5:LRA=11 " : "";
                        string args = string.Format("-y -i \"{0}\" -vn {1}-codec:a libmp3lame -qscale:a 2 \"{2}\"", src, afFilter, outMp3);
                        Process p = Process.Start(new ProcessStartInfo(ffmpegPath, args) { WindowStyle = ProcessWindowStyle.Hidden, CreateNoWindow = true });
                        currentWorkerProcess = p;
                        if (p != null) { p.WaitForExit(); p.Dispose(); }

                        if (isInPlaceReencode)
                        {
                            if (!isCancelRequested && File.Exists(outMp3) && new FileInfo(outMp3).Length > 1024)
                            {
                                File.Delete(src);
                                File.Move(outMp3, src);
                            }
                            else
                            {
                                try { if (File.Exists(outMp3)) File.Delete(outMp3); } catch { }
                            }
                        }
                    }
                    else if (!isSameDir)
                    {
                        File.Copy(src, outMp3, false);
                    }
                }

                if (!isCancelRequested) UpdateStatus(string.Format("Готово! Обработано треков: {0}", filesToProcess.Count), 100);
            }
            catch (Exception ex) { UpdateStatus("Ошибка: " + ex.Message, 0); }
            finally { isDownloadBusy = false; SetControlsEnabled(true); }
        });
    }


    private bool IsDirectAudioStreamUrl(string url)
    {
        Uri u;
        if (!Uri.TryCreate(url, UriKind.Absolute, out u)) return false;
        string host = u.Host.ToLowerInvariant();
        if (host.Contains("youtube.com") || host.Contains("youtu.be") ||
            host.Contains("soundcloud.com") || host.Contains("twitch.tv") ||
            host.Contains("bandcamp.com") || host.Contains("vimeo.com"))
            return false;

        string path = u.AbsolutePath.ToLowerInvariant();
        return path.EndsWith(".m3u8") || path.EndsWith(".pls") || path.EndsWith(".aac") ||
               path.EndsWith(".ogg") || path.EndsWith(".mp3") || path.EndsWith(".opus") ||
               path.Contains("/stream") || path.Contains("/radio") || path.Contains("/live");
    }

    private void StartUrlDownload(string rawUrl)
    {
        string url = SanitizeHttpUrl(rawUrl);
        string gameDir = txtPath.Text.Trim('"');
        if (string.IsNullOrEmpty(url))
        {
            UpdateStatus("Некорректная или небезопасная ссылка.", 0);
            return;
        }
        if (string.IsNullOrEmpty(gameDir) || !Directory.Exists(gameDir))
        {
            // Тот же владелец, что и у остальных сообщений этого файла (см. стр. выше).
            VtolQol.Ui.UiMessageBox.Show(this, "Сначала укажите папку RadioMusic!", "Ошибка", false);
            return;
        }

        if (isDownloadBusy)
        {
            UpdateStatus("Уже идёт загрузка/обработка. Дождитесь завершения.", 0);
            return;
        }
        isDownloadBusy = true;
        // Флаг отмены сбрасываем ЗДЕСЬ, в UI-потоке, ДО показа кнопки «СТОП».
        // Раньше он обнулялся внутри рабочего потока (после EnsureLatestTools, до 15 с),
        // поэтому нажатый в начале СТОП затирался и загрузка шла до конца, хотя
        // программа уже написала «Остановка процесса...».
        isCancelRequested = false;

        SetControlsEnabled(false);
        UpdateStatus("Подготовка загрузчика...", 20);

        ThreadPool.QueueUserWorkItem(delegate {
            try
            {
                string toolsDir = GetToolsDir();
                string ffmpegPath, ytdlpPath;
                EnsureLatestTools(toolsDir, out ffmpegPath, out ytdlpPath);

                string appDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VTOL_QoL");
                Directory.CreateDirectory(appDataDir);
                File.AppendAllText(Path.Combine(appDataDir, "links.txt"), url + "\r\n", Encoding.UTF8);
                bool isLiveStream = IsDirectAudioStreamUrl(url);

                // Отмену проверяем ПЕРЕД запуском процесса: СТОП мог быть нажат во время
                // подготовки загрузчика, когда currentWorkerProcess ещё null и убивать
                // нечего (см. сброс флага в StartUrlDownload).
                if (isCancelRequested) { UpdateStatus("Загрузка отменена.", 0); return; }
                if (isLiveStream && File.Exists(ffmpegPath))
                {
                    UpdateStatus("Запись прямого радиоэфира (15 мин)...", 60);
                    string outRadio = Path.Combine(gameDir, "RadioStream_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".mp3");
                    string afFilter = optLoudNorm ? "-af loudnorm=I=-14:TP=-1.5:LRA=11 " : "";
                    string args = string.Format("-y -i \"{0}\" -t 900 {1}-codec:a libmp3lame -qscale:a 2 \"{2}\"", url, afFilter, outRadio);
                    Process p = Process.Start(new ProcessStartInfo(ffmpegPath, args) { WindowStyle = ProcessWindowStyle.Hidden, CreateNoWindow = true });
                    currentWorkerProcess = p;
                    if (p != null) { p.WaitForExit(); p.Dispose(); }
                }
                else if (File.Exists(ytdlpPath))
                {
                    UpdateStatus("yt-dlp: скачивание (СТОП для отмены)...", 60);
                    string archiveFile = Path.Combine(appDataDir, "downloaded.txt");
                    string legacyArchive = Path.Combine(gameDir, "downloaded.txt");
                    if (!File.Exists(archiveFile) && File.Exists(legacyArchive))
                    {
                        try { File.Move(legacyArchive, archiveFile); } catch { }
                    }
                    string postArgs = optLoudNorm ? "--postprocessor-args \"ffmpeg:-af loudnorm=I=-14:TP=-1.5:LRA=11\"" : "";
                    string args = string.Format("--no-exec -x --audio-format mp3 --ffmpeg-location \"{0}\" {1} --download-archive \"{2}\" -o \"{3}\\%(title)s.%(ext)s\" -- \"{4}\"", toolsDir, postArgs, archiveFile, gameDir, url);
                    Process p = Process.Start(new ProcessStartInfo(ytdlpPath, args) { WindowStyle = ProcessWindowStyle.Hidden, CreateNoWindow = true });
                    currentWorkerProcess = p;
                    if (p != null) { p.WaitForExit(); p.Dispose(); }
                }

                if (isCancelRequested) UpdateStatus("Загрузка отменена.", 0);
                else UpdateStatus("Загрузка завершена!", 100);
            }
            catch (Exception ex) { UpdateStatus("Ошибка загрузки: " + ex.Message, 0); }
            finally { isDownloadBusy = false; SetControlsEnabled(true); }
        });
    }
    private string GetToolsDir()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VTOL_QoL", "tools");
        try { Directory.CreateDirectory(dir); } catch { }
        return dir;
    }

    private void SilentSync(bool firstRun)
    {
        string gameDir = "";
        try { Dispatcher.Invoke(new Action(delegate { gameDir = txtPath.Text.Trim('"'); })); } catch { }
        if (string.IsNullOrEmpty(gameDir) || !Directory.Exists(gameDir)) { UpdateStatus("Укажите папку RadioMusic через Обзор...", 0); return; }

        string step = "подготовка";
        try
        {
            UpdateStatus("Синхронизация модулей VTOL QoL...", 30);
            string toolsDir = GetToolsDir();
            step = "извлечение ffmpeg/yt-dlp";
            ExtractResource("ffmpeg.exe", Path.Combine(toolsDir, "ffmpeg.exe"), false);
            ExtractResource("yt-dlp.exe", Path.Combine(toolsDir, "yt-dlp.exe"), false);

            step = "папка приложения";
            string appFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VTOL_QoL");
            Directory.CreateDirectory(appFolder);
            step = "определение путей";
            string currentExe = Process.GetCurrentProcess().MainModule.FileName;
            // ВАЖНО: больше НЕ копируем exe в AppData и НЕ запускаем оттуда.
            // Раньше Shuffle.bat (автозапуск из Steam) указывал на копию в AppData, и она
            // навсегда оставалась СТАРОЙ сборкой: именно она самоповышалась до администратора
            // и ломала Steam, а обновить её мешала блокировка запущенного файла.
            // Теперь bat всегда указывает на реально запущенный exe.
            string targetExeForBat = currentExe;
            step = "подготовка пути";

            string legacyBat = Path.Combine(gameDir, "Shuffle.bat");
            if (File.Exists(legacyBat))
            {
                try { File.Delete(legacyBat); } catch { }
            }

            // Та же уборка своей прежней порчи, но в AppData: тот bat указывал на КОПИЮ
            // exe в AppData, которой больше нет, а индикатор Steam считал этот файл
            // признаком настроенного автозапуска (зелёный «✔» при неверной настройке).
            // Удаление безопасно и повторяемо: файл наш, чужих данных в нём нет.
            string legacyAppBat = Path.Combine(appFolder, "Shuffle.bat");
            if (File.Exists(legacyAppBat))
            {
                try { File.Delete(legacyAppBat); } catch { }
            }

            step = "запись Shuffle.bat";
            string batBody = "@echo off\r\nstart \"\" /b \"" + targetExeForBat + "\" --shuffle \"" + gameDir + "\"\r\n";
            // Пишем bat РЯДОМ С EXE (папка программы обычно доступна на запись),
            // а не в AppData: там запись может быть запрещена, и раньше это давало
            // «Ошибка синхронизации: Отказано в доступе по пути».
            string batPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Shuffle.bat");
            try
            {
                File.WriteAllText(batPath, batBody, Encoding.ASCII);
            }
            catch (Exception exBat)
            {
                AppLogger.Error("SYNC", "Запись Shuffle.bat рядом с exe", exBat);
                batPath = Path.Combine(appFolder, "Shuffle.bat");
                File.WriteAllText(batPath, batBody, Encoding.ASCII);
            }

            // Ошибки интеграции со Steam не должны валить всю синхронизацию:
            // показываем понятный текст вместо сырого «Отказано в доступе по пути».
            // Steam: только ТИХОЕ лечение уже испорченного конфига. Свои параметры
            // запуска больше не пишем вообще (шафл делает фоновый трекер), диалогов нет.
            try
            {
                RepairSteamConfig();
            }
            catch (UnauthorizedAccessException)
            {
                AppLogger.Log("STEAM", "Нет прав на запись в папку Steam (userdata/localconfig.vdf)");
            }
            catch (Exception exSteam)
            {
                AppLogger.Error("STEAM", "RepairSteamConfig", exSteam);
            }

            UpdateStatus("VTOL QoL готов к работе.", 100);
        }
        catch (Exception ex)
        {
            AppLogger.Error("SYNC", "SilentSync, этап: " + step, ex);
            // Гарантированный лог рядом с exe: app_debug.log по какой-то причине может не писаться,
            // а этот файл всегда доступен (папка программы).
            try
            {
                File.AppendAllText(
                    Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sync_error.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " | этап: " + step + " | " +
                    ex.GetType().Name + ": " + ex.Message + Environment.NewLine + ex.StackTrace + Environment.NewLine + Environment.NewLine,
                    Encoding.UTF8);
            }
            catch { }
            UpdateStatus("Ошибка синхронизации (" + step + "): " + ex.Message, 0);
        }
    }

    // Здесь были MergeLaunchOptions, UnescapeVdfString, EscapeVdfString и FindVdfBlockBounds.
    // Они нужны были только записи своих LaunchOptions (ConfigureSteam) и стали мёртвыми
    // после её удаления: политика запрещает писать параметры запуска, поэтому и разбор
    // блока приложения в localconfig.vdf держать незачем — осталась только уборка своей
    // прежней порчи (CleanVdfCorruption), её вызывает RepairSteamConfig.

    // Определяем кодировку localconfig.vdf. Файл Steam часто НЕ utf-8 (ANSI/cp1251).
    // Читать его как UTF-8 и записывать обратно в UTF-8 нельзя: русский текст
    // перекодируется, файл раздувается и Steam его ломает.
    private static System.Text.Encoding DetectVdfEncoding(string path)
    {
        try
        {
            byte[] head = new byte[Math.Min(65536, (int)new FileInfo(path).Length)];
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                fs.Read(head, 0, head.Length);

            if (head.Length >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF)
                return new System.Text.UTF8Encoding(true);

            try
            {
                System.Text.UTF8Encoding strict = new System.Text.UTF8Encoding(false, true);
                strict.GetString(head);
                return new System.Text.UTF8Encoding(false);   // валидный UTF-8 без BOM
            }
            catch { }
        }
        catch { }
        return System.Text.Encoding.Default;              // ANSI (cp1251 на русской системе)
    }

    // Убирает порчу, которую оставляли прежние версии: мусорный ключ "\" со значением
    // параметров запуска, оборванные строки с путём к Shuffle.bat и "%command%".
    private static string CleanVdfCorruption(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;

        string[] lines = Regex.Split(text, "\r\n|\n|\r");
        StringBuilder sb = new StringBuilder(text.Length);
        bool changed = false;

        foreach (string line in lines)
        {
            string t = line.Trim();
            bool junk = false;

            if (Regex.IsMatch(t, @"^""\\\\""\s+""")) junk = true;                                  // ключ "\"
            else if (Regex.IsMatch(t, @"^""[^""]*Shuffle\.bat""\s+""&\s*$", RegexOptions.IgnoreCase)) junk = true;
            else if (Regex.IsMatch(t, @"^""%command%""\s+""\s*$", RegexOptions.IgnoreCase)) junk = true;
            else if (Regex.IsMatch(t, @"^""LaunchOptions""\s+""[^""]*Shuffle\.bat", RegexOptions.IgnoreCase)) junk = true;

            if (junk) { changed = true; continue; }
            sb.Append(line).Append("\r\n");
        }

        return changed ? sb.ToString() : text;
    }

    private static void CreateVersionedBackup(string vdfPath)
    {
        try
        {
            string bakPath = vdfPath + ".bak_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
            File.Copy(vdfPath, bakPath, true);
            string dir = Path.GetDirectoryName(vdfPath);
            string basePattern = Path.GetFileName(vdfPath) + ".bak_*";
            string[] allBaks = Directory.GetFiles(dir, basePattern);
            if (allBaks.Length > 5)
            {
                Array.Sort(allBaks);
                for (int i = 0; i < allBaks.Length - 5; i++)
                    try { File.Delete(allBaks[i]); } catch { }
            }
        }
        catch { }
    }

    // =====================================================================
    // === ЛЕЧЕНИЕ КОНФИГА STEAM (без записи своих параметров) ==============
    // Программа больше НЕ добавляет ничего в Steam: только убирает свою
    // прежнюю порчу (мусорный ключ "\", оборванные строки, LaunchOptions
    // со ссылкой на удалённый Shuffle.bat). Никаких диалогов.
    // Вызывается тихо; шафл работает через фоновый трекер.
    // =====================================================================
    private static void RepairSteamConfig()
    {
        try
        {
            string steamPath = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", "") as string;
            if (string.IsNullOrEmpty(steamPath)) return;
            steamPath = steamPath.Replace('/', '\\');
            string userdata = Path.Combine(steamPath, "userdata");
            if (!Directory.Exists(userdata)) return;

            foreach (string vdf in Directory.GetFiles(userdata, "localconfig.vdf", SearchOption.AllDirectories))
            {
                try
                {
                    System.Text.Encoding enc = DetectVdfEncoding(vdf);
                    string text = File.ReadAllText(vdf, enc);
                    string cleaned = CleanVdfCorruption(text);
                    if (string.Equals(cleaned, text, StringComparison.Ordinal)) continue;

                    // Санитарная проверка: структура должна остаться целой.
                    int bo = Regex.Matches(cleaned, "\\{").Count, bc = Regex.Matches(cleaned, "\\}").Count;
                    if (bo != bc || cleaned.IndexOf("\"667970\"") < 0)
                    {
                        AppLogger.Log("STEAM", "Починка VDF отменена проверкой структуры: " + vdf);
                        continue;
                    }

                    CreateVersionedBackup(vdf);
                    WriteVdfAtomic(vdf, cleaned, enc);
                    AppLogger.Log("STEAM", "Конфиг Steam вычищен от старых параметров автозапуска: " + vdf);
                }
                catch (Exception exOne) { AppLogger.Error("STEAM", "RepairSteamConfig: " + vdf, exOne); }
            }
        }
        catch (Exception ex) { AppLogger.Error("STEAM", "RepairSteamConfig", ex); }
    }

    // Здесь был мёртвый ConfigureSteam: диалог «Добавить параметры автозапуска VTOL QoL
    // к игре VTOL VR в Steam?» и запись своих LaunchOptions. Метод не вызывался ни
    // разу, обещал ровно то, что политика проекта запрещает (свои параметры запуска
    // больше не пишем вообще: шафл делает фоновый трекер), и своим именем звал к
    // вызову, хотя конфиг Steam лечит RepairSteamConfig — уборкой своей прежней порчи.

    // =====================================================================
    // === ДОСТУП К РАЗДЕЛУ STEAM В РЕЕСТРЕ =================================
    // Steam пишет свои данные в HKCU\Software\Valve\Steam и без этого не
    // работает. Запущенный из программы клиент наследует её токен, поэтому
    // проверять доступ нужно ДО запуска: если запись запрещена, Steam потом
    // покажет «Путь к разделу Steam в реестре недоступен для записи».
    // =====================================================================
    private static bool? steamRegistryWritableCache = null;

    internal static bool CanWriteSteamRegistry()
    {
        if (steamRegistryWritableCache.HasValue) return steamRegistryWritableCache.Value;
        string err;
        bool ok = SteamRegistryRepair.CanWrite(out err);
        if (!ok) AppLogger.Log("STEAM", "Раздел Steam в реестре недоступен для записи: " + err);
        steamRegistryWritableCache = ok;
        return ok;
    }

    // Steam бывает запущен «вхолостую»: процесс есть, но клиент так и не записал
    // свои данные в реестр (обычно потому, что его запустила программа с урезанными
    // правами). Такой клиент не обрабатывает команды запуска, а пользователю
    // показывает ошибку «Путь к разделу Steam в реестре недоступен для записи».
    // Возвращает false, если запущенный Steam нерабочий (при согласии — закрывает его).
    private bool CheckRunningSteamIsUsable()
    {
        int pid = 0;
        try
        {
            object pidObj = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam\ActiveProcess", "pid", 0);
            if (pidObj is int) pid = (int)pidObj;
        }
        catch { return true; }   // нет доступа к чтению — не мешаем

        // Клиент записал свой PID и процесс жив — считаем, что Steam рабочий.
        if (pid > 0)
        {
            try
            {
                using (Process live = Process.GetProcessById(pid))
                {
                    if (!live.HasExited) return true;
                }
            }
            catch { }
        }

        // pid пуст или ссылается на мёртвый процесс. Совсем свежий запуск не трогаем:
        // клиент мог просто не успеть записать себя (до ~25 секунд).
        DateTime oldest = DateTime.MaxValue;
        foreach (string name in new string[] { "steam", "steamwebhelper" })
        {
            Process[] arr = Process.GetProcessesByName(name);
            foreach (Process p in arr)
            {
                try { if (p.StartTime < oldest) oldest = p.StartTime; } catch { }
                p.Dispose();
            }
        }
        if (oldest == DateTime.MaxValue) return true;                    // процессов нет
        if ((DateTime.Now - oldest).TotalSeconds < 25) return true;      // ещё стартует

        AppLogger.Log("STEAM", "Запущенный Steam не записал свои данные в реестр (работает "
            + (int)(DateTime.Now - oldest).TotalSeconds + " c, pid в реестре=" + pid + ")");

        bool res = VtolQol.Ui.UiMessageBox.Ask(
            "Steam сейчас запущен, но так и не записал свои данные в реестр — значит, клиент стартовал "
            + "с урезанными правами и сам не работает. Именно поэтому появляется ошибка про раздел Steam в реестре.\n\n"
            + "Закрыть этот Steam и запустить его заново обычным способом?",
            "Steam запущен неправильно");
        if (!res) return false;

        UpdateStatus("Перезапускаю Steam...", 30);
        string[] names = new string[] { "steam", "steamwebhelper", "steamerrorreporter64", "steamerrorreporter", "vrdashboard", "vrmonitor", "vrserver", "vrcompositor" };
        foreach (string name in names)
        {
            foreach (Process p in Process.GetProcessesByName(name))
            {
                try { p.Kill(); } catch { }
                p.Dispose();
            }
        }
        // Пауза с прокачкой очереди диспетчера, а не Thread.Sleep: иначе окно
        // замирает на 4 секунды (Windows показывает «Не отвечает»), хотя статус
        // «Перезапускаю Steam...» уже выставлен и должен быть виден.
        PumpWait(4000);
        AppLogger.Log("STEAM", "Нерабочий Steam закрыт, PID в реестре сброшен");
        return true;
    }

    // Может ли программа писать в свой каталог настроек. Если нет — процесс
    // запущен с урезанным токеном (песочница, AppContainer, низкий уровень
    // целостности), и это же ограничение унаследует любой запущенный Steam.
    internal static bool CanWriteAppStateFolder()
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VTOL_QoL");
            Directory.CreateDirectory(dir);
            string probe = Path.Combine(dir, "qol_probe_" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".tmp");
            File.WriteAllText(probe, "1");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Log("SETTINGS", "Каталог настроек недоступен для записи: " + ex.GetType().Name);
            return false;
        }
    }

    // Можно ли безопасно запускать Steam из этой программы. false — запускать
    // нельзя (объяснение и, при испорченных правах, ремонт уже выполнены).
    private bool PrepareSafeSteamLaunch()
    {
        // Случай 1: урезанный токен. Права в реестре целы, чинить нечего —
        // так работает защита, поэтому просто честно объясняем, что делать.
        if (!CanWriteAppStateFolder())
        {
            AppLogger.Log("STEAM", "Ограниченный режим: нет записи ни в раздел Steam в реестре, ни в свой каталог настроек");
            VtolQol.Ui.UiMessageBox.Show(this,
                "Программа запущена с урезанными правами: у процесса нет доступа на запись ни к разделу Steam в реестре, "
                + "ни к своей папке настроек.\n\n"
                + "Обычно так бывает, когда VTOL_QoL.exe лежит в папке, из которой Windows запускает программы "
                + "с пониженными правами (рабочая папка агента/песочницы). Любой Steam, запущенный оттуда, "
                + "получает те же ограничения и показывает ошибку «Путь к разделу Steam в реестре недоступен для записи».\n\n"
                + "Что сделать:\n"
                + "1) скопируйте папку с программой в обычное место (например, «Документы» или отдельную папку на диске C) "
                + "и запускайте VTOL_QoL.exe оттуда — права будут в порядке;\n"
                + "2) или сначала запустите Steam обычным ярлыком, а уже потом нажмите эту кнопку.\n\n"
                + "Сам раздел реестра при этом не испорчен: игре и клиенту Steam ничего не грозит.",
                "Ограниченный режим", false);
            return false;
        }

        // Случай 2: раздела Steam в реестре нет вообще — клиент не установлен
        // или не запускался ни разу. Права тут чинить нечего.
        using (RegistryKey steamKeyProbe = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
        {
            if (steamKeyProbe == null)
            {
                AppLogger.Log("STEAM", "Раздел HKCU\\Software\\Valve\\Steam отсутствует: Steam не установлен");
                VtolQol.Ui.UiMessageBox.Show(this,
                    "В реестре нет раздела Steam (HKCU\\Software\\Valve\\Steam) — клиент Steam не установлен или ещё ни разу не запускался.\n\n"
                    + "Установите Steam и один раз запустите его обычным ярлыком — после этого кнопка СТАРТ VTOL VR заработает.",
                    "Steam не найден", false);
                return false;
            }
        }

        // Случай 3: права раздела Steam действительно испорчены (запреты,
        // снятое наследование). Предлагаем восстановить.
        AppLogger.Log("STEAM", "Раздел Steam в реестре защищён от записи, предлагаю восстановление прав");
        bool fix = VtolQol.Ui.UiMessageBox.Ask(
            "Раздел Steam в реестре защищён от записи — из-за этого Steam при запуске показывает ошибку.\n\n"
            + "Восстановить стандартные права на раздел HKCU\\Software\\Valve\\Steam?\n"
            + "Потребуется подтверждение администратора (UAC). Настройки и значения Steam не меняются.",
            "Права на раздел Steam");
        if (!fix) return false;

        UpdateStatus("Восстанавливаю права на раздел Steam в реестре...", 30);
        string reportPath = Path.Combine(Path.GetTempPath(), "VTOL_QoL_steam_acl.txt");
        try { if (File.Exists(reportPath)) File.Delete(reportPath); } catch { }
        try
        {
            ProcessStartInfo psi = new ProcessStartInfo(ExePath(), "--fix-steam-acl \"" + reportPath + "\"");
            psi.Verb = "runas";
            psi.UseShellExecute = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            using (Process fixProc = Process.Start(psi))
            {
                // WaitForExit блокировал UI-поток до 60 с, пока человек ищет кнопку
                // в диалоге UAC. Ждём с прокачкой очереди: таймаут тот же, окно живое.
                if (fixProc != null)
                {
                    for (int i = 0; i < 600 && !fixProc.HasExited; i++) PumpWait(100);
                }
            }
        }
        catch (Exception exFix)
        {
            AppLogger.Error("STEAM", "Запуск восстановления прав раздела Steam", exFix);
        }

        steamRegistryWritableCache = null;
        string errNow;
        if (SteamRegistryRepair.CanWrite(out errNow))
        {
            AppLogger.Log("STEAM", "Права на раздел Steam восстановлены");
            UpdateStatus("Права на раздел Steam восстановлены.", 40);
            return true;
        }

        AppLogger.Log("STEAM", "Восстановить права на раздел Steam не удалось: " + errNow);
        string report = "";
        try { if (File.Exists(reportPath)) report = File.ReadAllText(reportPath).Trim(); } catch { }
        VtolQol.Ui.UiMessageBox.Show(this,
            "Не удалось восстановить права на раздел Steam в реестре.\n\n"
            + (errNow ?? "")
            + (string.IsNullOrEmpty(report) ? "" : "\n\n" + report)
            + "\n\nЧто можно сделать вручную: запустите Steam обычным ярлыком (тогда кнопка работает с уже "
            + "запущенным клиентом) или запустите VTOL QoL другим способом — не из песочницы и не от администратора.",
            "Не удалось исправить", false);
        return false;
    }

    // Надёжное определение того, запущен ли Steam.
    // Одного процесса "steam" мало: клиент может держать только steamwebhelper,
    // окно может быть свёрнуто в трей, а имя процесса зависит от версии клиента.
    private static bool IsSteamRunning()
    {
        try
        {
            foreach (string name in new string[] { "steam", "steamwebhelper", "steamservice", "steamerrorreporter" })
            {
                Process[] arr = Process.GetProcessesByName(name);
                if (arr != null && arr.Length > 0)
                {
                    foreach (Process p in arr) p.Dispose();
                    return true;
                }
            }
            // Окно Steam (в т.ч. свёрнутое в трей — заголовок всё равно существует)
            if (FindWindow(null, "Steam") != IntPtr.Zero) return true;
            // SteamPID из реестра, если процесс ещё жив
            object pidObj = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "SteamPID", 0);
            if (pidObj is int && (int)pidObj > 0)
            {
                try
                {
                    using (Process p = Process.GetProcessById((int)pidObj))
                        if (!p.HasExited) return true;
                }
                catch { }
            }
        }
        catch { }
        return false;
    }

    // Запущена ли программа с повышенными правами.
    private static bool IsRunningAsAdmin()
    {
        try
        {
            using (System.Security.Principal.WindowsIdentity id = System.Security.Principal.WindowsIdentity.GetCurrent())
                return new System.Security.Principal.WindowsPrincipal(id)
                    .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    // Атомарная запись конфигурации Steam: сначала во временный файл рядом, затем замена.
    // Обрыв/падение в середине записи не может оставить localconfig.vdf обрезанным.
    private static void WriteVdfAtomic(string path, string text, System.Text.Encoding enc)
    {
        if (enc == null) enc = System.Text.Encoding.Default;
        string dir = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(dir)) dir = ".";
        string tmp = Path.Combine(dir, Path.GetFileName(path) + ".tmp_" + Guid.NewGuid().ToString("N").Substring(0, 8));
        try
        {
            using (FileStream fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (StreamWriter sw = new StreamWriter(fs, enc))
            {
                sw.Write(text);
                sw.Flush();
                fs.Flush(true);
            }
            if (File.Exists(path))
            {
                try { File.Replace(tmp, path, null); }
                catch
                {
                    // ФС без поддержки Replace (сеть, некоторый антивирус) — аккуратная перезапись.
                    File.Copy(tmp, path, true);
                    File.Delete(tmp);
                }
            }
            else
            {
                File.Move(tmp, path);
            }
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

    // SetForegroundWindow здесь не объявляем: подъём окна второго экземпляра делает
    // AppBootstrap (свой P/Invoke), а мёртвый импорт создавал ложное впечатление,
    // что главное окно тоже поднимает чужие окна на передний план.

    // =====================================================================
    // Индикаторы Discord и Steam: клик по подписи делает то же, что раньше
    // делал обработчик в конструкторе WinForms-окна.
    // =====================================================================
    private void OnDiscordIndicatorClick()
    {
        // Интеграция выключена — индикатор только показывает состояние («● Discord:
        // выключен», курсор-стрелка). Без этой проверки клик по серой надписи запускал
        // клиент Discord через Discord\Update.exe, то есть выключенная функция работала.
        if (!optDiscord) return;

        if (tracker.IsDiscordAccessDenied)
        {
            if (VtolQol.Ui.UiMessageBox.Ask("Discord запущен от имени администратора.\nПерезапустить VTOL QoL с правами администратора для подключения?", "Требуются права администратора"))
            {
                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo(ExePath());
                    psi.Verb = "runas";
                    psi.UseShellExecute = true;
                    Process.Start(psi);
                    Environment.Exit(0);
                }
                catch { }
            }
        }
        else if (Process.GetProcessesByName("Discord").Length == 0)
        {
            try
            {
                string dcUpd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Discord\Update.exe");
                if (File.Exists(dcUpd))
                {
                    lblIndDiscord.Text = "● Discord: запуск...";
                    lblIndDiscord.Foreground = VtolQol.Ui.UiTheme.B(Color.FromRgb(255, 215, 0));
                    Process.Start(dcUpd, "--processStart Discord.exe");
                }
            }
            catch { }
        }
    }

    private void OnSteamIndicatorClick()
    {
        RefreshStatusIndicators();
        if (IsSteamRunning())
        {
            // Steam работает, но подпись «● Steam: настроить автозапуск ⚙» обещает действие;
            // раньше клик лишь обновлял индикатор, то есть обещание не выполнялось никогда.
            // Автозапуск пишет SilentSync — если Shuffle.bat нет ни рядом с exe, ни в AppData,
            // повторяем тихую синхронизацию в фоне (UI-поток не блокируем).
            string batNearExe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Shuffle.bat");
            string batFallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VTOL_QoL", "Shuffle.bat");
            if (!File.Exists(batNearExe) && !File.Exists(batFallback))
            {
                UpdateStatus("Настраиваю автозапуск...", 30);
                ThreadPool.QueueUserWorkItem(delegate { SilentSync(false); });
            }
            return;   // Steam уже работает — просто обновили индикатор
        }

        // Запускать Steam из админского процесса нельзя: Steam унаследует
        // повышенные права и потеряет доступ к своему разделу реестра.
        if (IsRunningAsAdmin())
        {
            VtolQol.Ui.UiMessageBox.Show(this,
                "VTOL QoL запущен от имени администратора.\n\nЗапустите Steam вручную обычным ярлыком (меню «Пуск»). Если запустить его из программы с правами администратора, Steam теряет доступ к своим настройкам и реестру.",
                "Запустите Steam вручную", false);
            return;
        }

        // Обычный режим: запускаем Steam так же, как ярлык — через оболочку Windows.
        // Но только если процесс вообще имеет право писать в раздел Steam.
        if (!CanWriteSteamRegistry() && !PrepareSafeSteamLaunch()) return;

        try
        {
            lblIndSteam.Text = "● Steam: запуск клиента...";
            lblIndSteam.Foreground = VtolQol.Ui.UiTheme.B(Color.FromRgb(255, 215, 0));
            Process.Start(new ProcessStartInfo("steam://open/main") { UseShellExecute = true });
        }
        catch
        {
            lblIndSteam.Text = "● Steam: запустите вручную ⚙";
            lblIndSteam.Foreground = VtolQol.Ui.UiTheme.B(Color.FromRgb(255, 215, 0));
        }
    }
}
