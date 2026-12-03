using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using System.Windows.Forms.Integration;

namespace VtolQol.Ui
{
    // =========================================================================
    // === РАЗБОР БОЯ: ОКНО ДЕБРИФИНГА НА WPF ====================================
    // =========================================================================
    // Порт DebriefRadarForm (3182 строки WinForms). Логика не переписывалась:
    // DebriefEngine.LoadSession, DebriefReport, AcmiExporter, DebriefSpeaker и
    // профилировщик перенесены как есть — заменены только типы контролов.
    //
    // Две готовые карты (RadarMapControl — 2D и Radar3DView — 3D) лежат в ОДНОМ
    // прямоугольнике и переключаются кнопкой, как в старой форме pnlRadar и
    // glRadar3D. Обёртка RadarLayers держит их визуальными детьми: обычный Grid
    // дал бы в пробе вёрстки ложное OVERLAP между картой и кнопкой линейки,
    // которые лежат друг на друге НАМЕРЕННО.
    public class DebriefWindow : ChromeWindow
    {
        // ------------------------------------------------------------- строки списков
        // Строка хронологии. Цвета считаются заранее: привязка к Brush в шаблоне
        // дешевле, чем конвертер, который дёргается на каждую строку.
        public sealed class EventRow
        {
            public TacticalEvent Event { get; set; }
            public string Head { get; set; }
            public string Sub { get; set; }
            public Brush HeadBrush { get; set; }
            public Brush AccentBrush { get; set; }
            public override string ToString() { return Head == null ? "" : Head; }
        }

        // Строка вкладки «ПУСКИ». В WinForms обе вкладки рисовались вручную
        // (DrawMode.OwnerDrawFixed), здесь это DataTemplate с двумя строками.
        public sealed class LaunchRow
        {
            public DebriefLaunch Launch { get; set; }
            public string Head { get; set; }
            public string Sub { get; set; }
            public Brush HeadBrush { get; set; }
            public Brush AccentBrush { get; set; }
            public override string ToString() { return Head == null ? "" : Head; }
        }

        // ------------------------------------------------------------- хост карт
        private sealed class RadarLayers : FrameworkElement
        {
            private readonly RadarMapControl map;
            private readonly FrameworkElement view;
            private readonly Action refresh3D;
            private readonly GlowButton ruler;
            private bool show3D = false;

            public RadarLayers(RadarMapControl map, FrameworkElement view, GlowButton ruler, Action refresh3D)
            {
                this.map = map;
                this.view = view;
                this.refresh3D = refresh3D;
                this.ruler = ruler;
                ClipToBounds = true;
                AddVisualChild(map);
                AddVisualChild(view);
                AddVisualChild(ruler);
                map.Visibility = Visibility.Visible;
                view.Visibility = Visibility.Collapsed;
            }

            public bool Show3D
            {
                get { return show3D; }
                set
                {
                    if (show3D == value) return;
                    show3D = value;
                    map.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
                    view.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
                    InvalidateMeasure();
                    InvalidateArrange();
                }
            }

            // «Перерисовать карту» после переноса означает два разных вызова:
            // карта перерисовывает себя сама (InvalidateVisual), а 3D-вид
            // пересобирает сцену (Refresh). Иначе на паузе переключение слоя
            // в 3D-режиме не видно.
            public void RefreshVisible()
            {
                if (show3D && refresh3D != null) refresh3D();
                else map.InvalidateVisual();
            }

            protected override int VisualChildrenCount { get { return 3; } }

            protected override Visual GetVisualChild(int index)
            {
                if (index == 0) return map;
                if (index == 1) return view;
                if (index == 2) return ruler;
                throw new ArgumentOutOfRangeException("index");
            }

            protected override Size MeasureOverride(Size availableSize)
            {
                double w = double.IsInfinity(availableSize.Width) ? 0.0 : availableSize.Width;
                double h = double.IsInfinity(availableSize.Height) ? 0.0 : availableSize.Height;
                Size full = new Size(w, h);
                if (show3D) view.Measure(full);
                else map.Measure(full);
                ruler.Measure(new Size(34.0, 26.0));
                return full;
            }

            protected override Size ArrangeOverride(Size finalSize)
            {
                double w = finalSize.Width;
                double h = finalSize.Height;
                if (show3D) view.Arrange(new Rect(0.0, 0.0, w, h));
                else map.Arrange(new Rect(0.0, 0.0, w, h));
                // Линейка — в правом верхнем углу карты (как было на панели).
                ruler.Arrange(new Rect(Math.Max(0.0, w - 44.0), 8.0, 34.0, 26.0));
                return finalSize;
            }
        }

        // ------------------------------------------------------------- таймлайн
        private sealed class TimelineBar : FrameworkElement
        {
            public Func<DebriefSession> GetSession;
            public Func<double> GetTime;
            public Action<double> Seek;

            private readonly Dictionary<string, Pen> pens = new Dictionary<string, Pen>();

            public TimelineBar()
            {
                ClipToBounds = true;
                Cursor = Cursors.Hand;
                // Подписка именованным методом: анонимный делегат нельзя снять
                // при выгрузке контрола, а событие палитры статическое — иначе
                // закрытые окна оставались бы в списке подписчиков.
                UiTheme.PaletteChanged += OnPaletteChanged;
                Unloaded += delegate { UiTheme.PaletteChanged -= OnPaletteChanged; };
            }

            private void OnPaletteChanged(object sender, EventArgs e)
            {
                InvalidateVisual();
            }

            // Перья кэшируем на кадр: создавать Pen на каждое событие — это
            // тысячи объектов в секунду при 60 FPS.
            private Pen PenFor(Color c, bool thick)
            {
                string key = string.Format("{0:X2}{1:X2}{2:X2}{3}", c.R, c.G, c.B, thick ? 1 : 0);
                Pen p;
                if (pens.TryGetValue(key, out p)) return p;
                p = UiTheme.P(c, thick ? 2.5 : 1.5);
                pens[key] = p;
                return p;
            }

            protected override void OnRender(DrawingContext dc)
            {
                double w = ActualWidth;
                double h = ActualHeight;
                if (w <= 1.0 || h <= 1.0) return;
                // Подложка обязательна, но ПРОЗРАЧНАЯ: элемент без заливки
                // ловит мышь только там, где что-то нарисовано, и перемотка
                // работала лишь по штрихам событий. Прозрачная кисть в WPF
                // участвует в hit-test, но не видна — углы рамки не страдают.
                dc.DrawRectangle(Brushes.Transparent, null, new Rect(0.0, 0.0, w, h));

                DebriefSession s = GetSession == null ? null : GetSession();
                if (s == null || s.Duration <= 0.1)
                {
                    dc.DrawText(UiTheme.TextOf("Нет загруженного вылета", UiTheme.MonoFace, UiTheme.SmallSize, UiTheme.TextMuteBrush, UiTheme.Dpi(this)),
                        new System.Windows.Point(8.0, Math.Max(0.0, h * 0.5 - 8.0)));
                    return;
                }

                pens.Clear();
                int count = s.Events == null ? 0 : s.Events.Count;
                for (int i = 0; i < count; i++)
                {
                    TacticalEvent ev = s.Events[i];
                    double x = (ev.Time / s.Duration) * w;
                    // Цвета категорий — те же, что в старом PnlTimeline_Paint.
                    Color c = UiTheme.TextMute;
                    bool thick = false;
                    // Ветка «Category == CRITICAL» не срабатывала никогда: Category
                    // бывает только THREAT/MISTAKE/SUCCESS/INFO, а критичность лежит
                    // в Severity (гибель борта, катапультирование, столкновение с
                    // рельефом). Поэтому критичную ошибку выделяем по Severity.
                    string cat = ev.Category == null ? "INFO" : ev.Category.ToUpperInvariant();
                    string sev = ev.Severity == null ? "INFO" : ev.Severity.ToUpperInvariant();
                    if (cat == "THREAT") { c = UiTheme.Danger; thick = true; }
                    else if (cat == "MISTAKE")
                    {
                        if (sev == "CRITICAL") { c = UiTheme.Purple; thick = true; }
                        else { c = UiTheme.Warn; }
                    }
                    else if (cat == "SUCCESS") { c = UiTheme.Cyan; }
                    dc.DrawLine(PenFor(c, thick), new System.Windows.Point(x, 4.0), new System.Windows.Point(x, h - 4.0));
                }

                double t = GetTime == null ? 0.0 : GetTime();
                double cx = Math.Max(0.0, Math.Min(w, (t / s.Duration) * w));
                dc.DrawLine(UiTheme.P(UiTheme.Text, 2.0), new System.Windows.Point(cx, 0.0), new System.Windows.Point(cx, h));
            }

            protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
            {
                base.OnMouseLeftButtonDown(e);
                if (Seek != null) Seek(e.GetPosition(this).X);
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                if (e.LeftButton == MouseButtonState.Pressed && Seek != null) Seek(e.GetPosition(this).X);
            }
        }

        // ------------------------------------------------------------- поля: панели
        private Canvas root;
        private Border pnlTop;
        private Border pnlRight;
        private Border pnlBottom;
        private Canvas topInner;
        private Canvas rightInner;
        private Canvas bottomInner;

        private TextBlock lblFile;
        private UiDropDown cmbReplays;
        private GlowButton btnBrowseFile;
        private GlowButton btnFitAll;
        private GlowButton btnToggle3D;
        private ThemeCheck chkFollowPlayer;
        private UiDropDown cmbFollowTarget;
        private ThemeCheck chkShowTerrain;
        private ThemeCheck chkShowBeams;
        private ThemeCheck chkShowAllies;
        private ThemeCheck chkShowTracers;
        // Единый выпадающий фильтр событий вместо четырёх кнопок «ВСЕ/УГРОЗЫ/ОШИБКИ/УСПЕХИ».
        private UiDropDown cmbFilter;
        private GlowButton btnMore;

        private RadarMapControl radarMap;
        private OpenGLRadarControl radar3D;
        private WindowsFormsHost host3D;
        private RadarLayers layers;
        private GlowButton btnRuler;

        private Border hudFrame;
        private TextBlock lblTelemetryHud;
        private Border summaryFrame;
        private TextBlock lblSummary;
        private GlowButton btnTabChrono;
        private GlowButton btnTabLaunches;
        private GlowButton btnTabDebrief;
        private GlowButton btnExportHtml;
        private GlowButton btnExportAcmi;
        private ListBox lstMistakes;
        private ListBox lstLaunches;
        private TextBlock lblAdvTitle;
        private UiTextArea txtCoachAdvice;
        private UiTextArea txtDebrief;

        private GlowButton btnPlayPause;
        private UiDropDown cmbSpeed;
        private TextBlock lblTimeHud;
        private ThemeCheck chkShowHeat;
        private Border timelineFrame;
        private TimelineBar timelineBar;

        // ------------------------------------------------------------- поля: состояние
        private DebriefSession session;
        private double currentTime = 0.0;
        private bool isPlaying = false;
        private double playSpeed = 2.0;
        private bool is3DMode = false;
        private bool launchesMode = false;
        private bool debriefMode = false;
        private string eventFilter = "ALL";
        private List<string> replayFiles = new List<string>();
        private List<DebriefLaunch> launchList = new List<DebriefLaunch>();
        private DispatcherTimer playTimer;
        private readonly Stopwatch frameSw = Stopwatch.StartNew();
        private double lastTickSec = 0.0;
        private bool autoLoadReplay = true;
        private bool applyingSession = false;
        // Загрузка повтора стоит в фоне очереди Dispatcher (см. QueueReplayLoad):
        // loadQueued не даёт накопить несколько загрузок, windowClosed отменяет
        // отложенный разбор, если окно закрыли раньше, чем он начался.
        private bool loadQueued = false;
        private bool windowClosed = false;

        private bool isPanning = false;
        private System.Windows.Point lastPanMouse = new System.Windows.Point(0.0, 0.0);
        // Точка нажатия на карте: по ней отличаем клик (выбор борта/точка линейки)
        // от перетаскивания. Раньше отличить было нечем, и клик по борту не
        // работал вовсе, а линейка ставила точку первым же движением мыши.
        private System.Windows.Point mapDownPos = new System.Windows.Point(0.0, 0.0);
        private bool mapDownValid = false;
        // Координаты мыши для GL-контрола: у него свои (WinForms) события.
        private int lastPanX = 0;
        private int lastPanY = 0;

        // Плавное наведение камеры удалено вместе с полями
        // hasSmoothCamTarget/targetCamX/targetCamY: их никто не выставлял в true
        // (это же было признано в комментарии), а мёртвая ветка исполнялась на
        // каждом тике таймера. Поведение камеры от удаления не меняется.

        private const double ZoomMin2D = 0.0008;
        private const double ZoomMax2D = 2.5;
        private const double ZoomMin3D = 0.0008;
        private const double ZoomMax3D = 2.5;

        // Константа OneRowMinWidth удалена вместе с двухстрочным режимом верхней
        // панели: после переноса редких действий в меню «⋯» ряд всегда один, и
        // «⋯» не переезжает во вторую строку на минимальной ширине окна.

        // Одна формулировка пустого состояния на своё место. Раньше в окне было
        // четыре разных подсказки «загрузите вылет» (HUD, сводка, разбор момента,
        // вкладка разбора), и две из них подменяли друг друга по моменту вызова.
        private const string TelemetryEmptyText = "Телеметрия: —";
        private const string SummaryEmptyText = "Сводка: —";
        private const string CoachIntroText = "Выберите событие в хронологии, чтобы перейти к этому моменту боя на карте и увидеть разбор.";
        private const string DebriefEmptyText = "Загрузите вылет, чтобы получить тактический разбор.";
        private const string FilterEmptyHint = "В этой категории событий нет — выберите «Все события».";

        // Профилировщик 2D-отрисовки (--perf-test). Флаг статический, потому что
        // CLI выставляет его до создания окна — как и в старой форме.
        public static bool PerfTestActive = false;
        private static DateTime perfTestStartUtc = DateTime.MinValue;
        private static string perfTestLogPath = null;
        private long perfTicks = 0;
        private double perfTickSumMs = 0.0;
        private double perfTickMaxMs = 0.0;
        private int perfRenderBase = 0;
        private long perfRenderTotal = 0;
        private readonly Stopwatch perfFlushSw = Stopwatch.StartNew();

        // ------------------------------------------------------------- конструкторы
        public DebriefWindow() : this(true)
        {
        }

        public DebriefWindow(bool autoLoad)
        {
            autoLoadReplay = autoLoad;

            Title = "VTOL QoL — Тактический дебрифинг и 2D-карта боя";
            Caption = "РАЗБОР БОЯ";
            Width = 1240;
            Height = 745;
            MinWidth = 1020;
            // Минимум по высоте: в правой панели четыре блока (телеметрия, сводка,
            // вкладки, списки) плюс разбор момента. При 580 px списки
            // сжимались до нуля и наезжали на заголовок разбора.
            MinHeight = 660;
            ShowMaximize = true;
            ResizeMode = ResizeMode.CanResize;
            Backdrop = BackdropMode.Flat;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = UiTheme.BgBaseBrush;

            root = new Canvas();
            root.Background = UiTheme.BgBaseBrush;
            root.ClipToBounds = true;
            Content = root;

            BuildRadar();
            BuildTopBar();
            BuildRightPanel();
            BuildBottomBar();

            root.SizeChanged += delegate { ApplyLayout(); };
            Loaded += delegate { ApplyLayout(); };

            playTimer = new DispatcherTimer(DispatcherPriority.Render);
            playTimer.Interval = TimeSpan.FromMilliseconds(16);   // 60 FPS, как старый Timer
            playTimer.Tick += OnPlayTick;
            playTimer.Start();

            Closed += OnWindowClosed;

            ApplyLayout();

            // В WinForms присвоение SelectedIndex внутри RefreshReplayList
            // поднимало SelectedIndexChanged, и форма сразу открывала первый
            // повтор. В UiDropDown события нет — загрузку запускаем сами, но уже
            // не в конструкторе: QueueReplayLoad ставит её в фон очереди, чтобы
            // окно успело отрисоваться.
            RefreshReplayList();
        }

        // ------------------------------------------------------------- панели
        private void BuildPanels()
        {
            pnlTop = MakePanel(UiTheme.GlassLoBrush);
            pnlTop.Name = "pnlTop";
            topInner = new Canvas();
            pnlTop.Child = topInner;
            root.Children.Add(pnlTop);

            pnlRight = MakePanel(UiTheme.BgLiftBrush);
            pnlRight.Name = "pnlRight";
            rightInner = new Canvas();
            pnlRight.Child = rightInner;
            root.Children.Add(pnlRight);

            pnlBottom = MakePanel(UiTheme.GlassLoBrush);
            pnlBottom.Name = "pnlBottom";
            bottomInner = new Canvas();
            pnlBottom.Child = bottomInner;
            root.Children.Add(pnlBottom);
        }

        private static Border MakePanel(Brush background)
        {
            Border b = new Border();
            b.Background = background;
            b.BorderBrush = UiTheme.BorderBrush;
            b.BorderThickness = new Thickness(1);
            b.CornerRadius = new CornerRadius(0);   // в старой форме рамки были прямоугольные
            return b;
        }

        // Погодный слой 2D-карты: метеоплашка в углу и стрелки ветра (RadarMapControl).
        // Погодный слой 3D-вида живёт в этом флаге и уходит в GL-контрол делегатом.
        private bool showWeather3D = true;

        private void BuildRadar()
        {
            radarMap = new RadarMapControl();
            radarMap.Name = "radarMap";
            radarMap.GetSession = delegate { return session; };
            radarMap.GetCurrentTime = delegate { return currentTime; };

            // 3D-вид остаётся на OpenGL: WPF Viewport3D на этой сцене (рельеф
            // 197x197 км, сотни юнитов, лучи) заметно медленнее, поэтому по
            // просьбе пользователя вернули проверенный GL-контрол. Он живёт в
            // своём HWND внутри WindowsFormsHost, окно вокруг — по-прежнему WPF.
            radar3D = new OpenGLRadarControl();
            host3D = new WindowsFormsHost();
            host3D.Name = "host3D";
            radar3D.Dock = System.Windows.Forms.DockStyle.Fill;
            host3D.Child = radar3D;
            radar3D.GetSession = delegate { return session; };
            radar3D.GetCurrentTime = delegate { return currentTime; };
            radar3D.GetCamX = delegate { return radarMap.camCenterX; };
            radar3D.GetCamY = delegate { return radarMap.camCenterY; };
            radar3D.GetCamDist = delegate { return CamDistKm(); };
            radar3D.GetYaw = delegate { return radarMap.camYawDeg; };
            radar3D.GetPitch = delegate { return radarMap.camPitchDeg; };
            radar3D.GetRoll = delegate { return 0.0; };
            radar3D.GetShowTerrain = delegate { return radarMap.showTerrain; };
            radar3D.GetShowBeams = delegate { return radarMap.showBeams; };
             radar3D.GetShowTracers = delegate { return radarMap.showTracers; };
            radar3D.GetShowAllies = delegate { return radarMap.showAllies; };
            // Погодный слой 3D: штрихи ветра, осадки по пресету и метеоплашка.
            radar3D.GetShowWeather = delegate { return showWeather3D; };
            // «ТЕПЛО» действует и на 3D: плотность событий рисуется поверх рельефа.
            radar3D.GetShowHeat = delegate { return radarMap.showHeatmap; };
            radar3D.GetFollowId = delegate { return radarMap.followEntityId; };
            radar3D.GetCamAltM = delegate
            {
                bool on = follow3DCam && is3DMode && !string.IsNullOrEmpty(radarMap.followEntityId) && chaseAltInit;
                return on ? chaseAltM : double.NaN;
            };
            radar3D.GetIsPlaying = delegate { return radarMap.isPlaying; };

            btnRuler = MakeButton("📏", BtnKind.Quiet, UiTheme.TextDim, 34, 26);
            btnRuler.Name = "btnRuler";
            btnRuler.Click += delegate { SetRulerMode(!radarMap.rulerActive); };

            AttachMapMouse(radarMap);
            AttachGlMouse();

            layers = new RadarLayers(radarMap, host3D, btnRuler, delegate { if (radar3D != null) radar3D.Invalidate(); });
            layers.Name = "radarLayers";

            BuildPanels();
            root.Children.Add(layers);
        }

        private void BuildTopBar()
        {
            lblFile = MakeText("Вылет:", UiTheme.TextBrush, UiTheme.UiSize, false);
            lblFile.Name = "lblFile";
            topInner.Children.Add(lblFile);

            cmbReplays = new UiDropDown();
            cmbReplays.Name = "cmbReplays";
            cmbReplays.SelectionChanged += OnReplaysChanged;
            topInner.Children.Add(cmbReplays);

            btnBrowseFile = MakeButton("📂", BtnKind.Ghost, UiTheme.Cyan, 34, 26);
            btnBrowseFile.Name = "btnBrowseFile";
            btnBrowseFile.Click += BtnBrowseFile_Click;
            topInner.Children.Add(btnBrowseFile);

            btnFitAll = MakeButton("🌐 Бой", BtnKind.Ghost, UiTheme.TextDim, 62, 26);
            btnFitAll.Name = "btnFitAll";
            btnFitAll.Click += delegate
            {
                radarMap.followPlayer = false;
                chkFollowPlayer.IsChecked = false;
                radarMap.FitCameraToBattle();
                RefreshViews();
            };
            topInner.Children.Add(btnFitAll);

            btnToggle3D = MakeButton("3D", BtnKind.Ghost, UiTheme.Purple, 52, 26);
            btnToggle3D.Name = "btnToggle3D";
            btnToggle3D.Click += delegate { SetView3D(!is3DMode); };
            topInner.Children.Add(btnToggle3D);

            chkFollowPlayer = new ThemeCheck();
            chkFollowPlayer.Name = "chkFollowPlayer";
            chkFollowPlayer.Content = "Следить";
            chkFollowPlayer.IsChecked = false;
            chkFollowPlayer.Checked += OnFollowToggle;
            chkFollowPlayer.Unchecked += OnFollowToggle;
            topInner.Children.Add(chkFollowPlayer);

            cmbFollowTarget = new UiDropDown();
            cmbFollowTarget.Name = "cmbFollowTarget";
            cmbFollowTarget.SelectionChanged += delegate { OnFollowTargetChanged(); };
            topInner.Children.Add(cmbFollowTarget);

            chkShowTerrain = MakeLayerCheck("chkShowTerrain", "Рельеф", true);
            chkShowBeams = MakeLayerCheck("chkShowBeams", "Лучи", true);
            chkShowAllies = MakeLayerCheck("chkShowAllies", "Свои", true);
            // Трассеры включены по умолчанию (решение пользователя 01.12): пули/снаряды
            // рисуются только активными в текущий момент, а не всеми сразу.
            chkShowTracers = MakeLayerCheck("chkShowTracers", "Трассеры", true);
            // Минимализм: подпись «Вылет:», кнопка «Бой», «Следить» с выбором цели
            // и сами чекбоксы слоёв убраны из полосы — всё это в меню «⋯».
            // Контролы остаются живыми (на них завязана логика), но не видны.
            lblFile.Visibility = Visibility.Collapsed;
            btnFitAll.Visibility = Visibility.Collapsed;
            chkFollowPlayer.Visibility = Visibility.Collapsed;
            cmbFollowTarget.Visibility = Visibility.Collapsed;
            chkShowTerrain.Visibility = Visibility.Collapsed;
            chkShowBeams.Visibility = Visibility.Collapsed;
            chkShowAllies.Visibility = Visibility.Collapsed;
            chkShowTracers.Visibility = Visibility.Collapsed;

            // Редкие действия убраны из ряда: одна кнопка «⋯» открывает меню,
            // чтобы верхняя панель не выглядела как пульт с десятком кнопок.
            btnMore = MakeButton("⋯", BtnKind.Ghost, UiTheme.TextDim, 42, 26);
            btnMore.Name = "btnMore";
            ContextMenu moreMenu = new ContextMenu();

            // 1. Вид: масштаб, слежение, слои. Раньше это были отдельные кнопки и
            // чекбоксы в полосе — из-за них тулбар выглядел пультом.
            MenuItem fitItem = new MenuItem { Header = "Показать весь бой" };
            fitItem.Click += delegate
            {
                radarMap.followPlayer = false;
                radarMap.followEntityId = "";
                chkFollowPlayer.IsChecked = false;
                radarMap.FitCameraToBattle();
                RefreshViews();
            };
            moreMenu.Items.Add(fitItem);

            MenuItem followItem = new MenuItem { Header = "Следить за бортом" };
            followItem.SubmenuOpened += delegate { BuildFollowSubmenu(followItem); };
            moreMenu.Items.Add(followItem);

            MenuItem heatItem = new MenuItem { Header = "Карта активности", IsCheckable = true, IsChecked = false };
            heatItem.Click += delegate
            {
                chkShowHeat.IsChecked = heatItem.IsChecked;
            };
            moreMenu.Items.Add(heatItem);

            // Погодный слой: метеоплашка в углу карты и стрелки ветра. Данные берутся
            // из сценария, поэтому при его отсутствии плашка честно пишет «нет данных».
            MenuItem weatherItem = new MenuItem { Header = "Погода на карте", IsCheckable = true, IsChecked = true };
            weatherItem.Click += delegate
            {
                radarMap.showWeather = weatherItem.IsChecked;
                RefreshViews();
            };
            moreMenu.Items.Add(weatherItem);

            // Погода в 3D-виде: штрихи ветра над рельефом, осадки и метеоплашка.
            // Отдельный пункт, потому что слои 2D-карты и 3D-сцены включаются
            // независимо (как «Рельеф» и «Радиолокационные лучи»).
            MenuItem weather3dItem = new MenuItem { Header = "Погода в 3D-виде", IsCheckable = true, IsChecked = true };
            weather3dItem.Click += delegate
            {
                showWeather3D = weather3dItem.IsChecked;
                RefreshViews();
            };
            moreMenu.Items.Add(weather3dItem);

            moreMenu.Items.Add(new Separator());
            MenuItem terrainItem = new MenuItem { Header = "Рельеф", IsCheckable = true, IsChecked = true };
            terrainItem.Click += delegate { chkShowTerrain.IsChecked = terrainItem.IsChecked; };
            MenuItem beamsItem = new MenuItem { Header = "Радиолокационные лучи", IsCheckable = true, IsChecked = true };
            beamsItem.Click += delegate { chkShowBeams.IsChecked = beamsItem.IsChecked; };
            MenuItem alliesItem = new MenuItem { Header = "Свои борта", IsCheckable = true, IsChecked = true };
            alliesItem.Click += delegate { chkShowAllies.IsChecked = alliesItem.IsChecked; };
            MenuItem tracersItem = new MenuItem { Header = "Трассеры и пушечный огонь", IsCheckable = true, IsChecked = true };
            tracersItem.Click += delegate { chkShowTracers.IsChecked = tracersItem.IsChecked; };
            moreMenu.Items.Add(terrainItem);
            moreMenu.Items.Add(beamsItem);
            moreMenu.Items.Add(alliesItem);
            moreMenu.Items.Add(tracersItem);

            // 2. Отчёты. Кнопки «HTML» и «ACMI» занимали место в панели режимов;
            // здесь они названы словами, а не сокращениями.
            moreMenu.Items.Add(new Separator());
            MenuItem htmlItem = new MenuItem { Header = "Сохранить отчёт в HTML" };
            htmlItem.Click += ExportDebriefHtml;
            moreMenu.Items.Add(htmlItem);
            MenuItem acmiItem = new MenuItem { Header = "Экспорт в ACMI (TacView)" };
            acmiItem.Click += ExportAcmi;
            moreMenu.Items.Add(acmiItem);
            // Озвучка разбора: в панели кнопка «🔊» стояла скрытой, поэтому
            // DebriefSpeaker был недостижим из интерфейса. Здесь она на месте
            // редкого действия и не занимает ряд контролов.
            MenuItem speakItem = new MenuItem { Header = "🔊 Озвучить разбор" };
            speakItem.Click += SpeakDebrief;
            moreMenu.Items.Add(speakItem);

            // 3. Служебное.
            moreMenu.Items.Add(new Separator());
            MenuItem dumpItem = new MenuItem { Header = "💾 Инспектор данных" };
            dumpItem.Click += BtnInspector_Click;
            MenuItem cleanItem = new MenuItem { Header = "🧹 Удалить все свои повторы" };
            cleanItem.Click += BtnCleanOld_Click;
            MenuItem logItem = new MenuItem { Header = "📘 Открыть журнал вылетов" };
            logItem.Click += BtnLogbook_Click;
            moreMenu.Items.Add(dumpItem);
            moreMenu.Items.Add(cleanItem);
            moreMenu.Items.Add(logItem);
            // Меню «⋯» оформляется темой (стили — в Core\UiStyles.xaml). Системный
            // светлый ContextMenu выбивался из тёмного интерфейса и «не читался» на
            // фоне карты. Стили именованные: контекстные меню других окон не трогаем.
            Style menuStyle = TryFindResource("ThemedContextMenu") as Style;
            Style itemStyle = TryFindResource("ThemedMenuItem") as Style;
            Style sepStyle = TryFindResource("ThemedMenuSeparator") as Style;
            if (menuStyle != null) moreMenu.Style = menuStyle;
            foreach (object item in moreMenu.Items)
            {
                MenuItem mi = item as MenuItem;
                if (mi != null)
                {
                    // ItemContainerStyle — на случай, если подменю заполнится позже
                    // (так и происходит: «Следить за бортом» собирается при открытии).
                    if (itemStyle != null) { mi.Style = itemStyle; mi.ItemContainerStyle = itemStyle; }
                }
                else
                {
                    Separator sp = item as Separator;
                    if (sp != null && sepStyle != null) sp.Style = sepStyle;
                }
            }

            btnMore.ContextMenu = moreMenu;
            // ContextMenuService открывает меню только по ПРАВОЙ кнопке, а от кнопки «⋯»
            // ждут левого клика (так же ведёт себя UiDropDown). Без этой подписки меню
            // было недостижимо, а вместе с ним — инспектор данных, очистка старых
            // повторов и логбук: других путей к ним в окне нет.
            btnMore.Click += delegate
            {
                moreMenu.PlacementTarget = btnMore;
                moreMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
                moreMenu.IsOpen = true;
            };
            topInner.Children.Add(btnMore);
        }

        // Подменю «Следить за бортом» собирается ПРИ ОТКРЫТИИ: список бортов
        // зависит от загруженного повтора, поэтому статически его не заполнить.
        // Пункт «Не следить» — всегда первый.
        private void BuildFollowSubmenu(MenuItem owner)
        {
            owner.Items.Clear();

            MenuItem offItem = new MenuItem { Header = "Не следить" };
            offItem.IsCheckable = true;
            offItem.IsChecked = !radarMap.followPlayer && string.IsNullOrEmpty(radarMap.followEntityId);
            offItem.Click += delegate
            {
                radarMap.followPlayer = false;
                radarMap.followEntityId = "";
                if (chkFollowPlayer.IsChecked == true) chkFollowPlayer.IsChecked = false;
                UpdateFrame();
            };
            owner.Items.Add(offItem);

            if (session == null || session.Entities == null) return;

            int added = 0;
            foreach (DebriefEntity ent in session.Entities)
            {
                if (ent == null || ent.Type == null) continue;
                if (ent.Type.IndexOf("Air", StringComparison.OrdinalIgnoreCase) < 0) continue;
                DebriefEntity target = ent;
                MenuItem mi = new MenuItem { Header = target.Name == null ? target.Id : target.Name };
                mi.IsCheckable = true;
                mi.IsChecked = string.Equals(radarMap.followEntityId, target.Id, StringComparison.Ordinal);
                mi.Click += delegate
                {
                    radarMap.followEntityId = target.Id;
                    radarMap.followPlayer = false;
                    if (chkFollowPlayer.IsChecked == true) chkFollowPlayer.IsChecked = false;
                    UpdateFrame();
                };
                owner.Items.Add(mi);
                if (++added >= 40) break;
            }
        }

        private ThemeCheck MakeLayerCheck(string name, string text, bool initial)
        {
            ThemeCheck c = new ThemeCheck();
            c.Name = name;
            c.Content = text;
            c.IsChecked = initial;
            c.Checked += OnLayerToggle;
            c.Unchecked += OnLayerToggle;
            topInner.Children.Add(c);
            return c;
        }

        private void BuildRightPanel()
        {
            hudFrame = new Border();
            hudFrame.Name = "hudFrame";
            hudFrame.Background = UiTheme.GlassLoBrush;
            hudFrame.BorderBrush = UiTheme.BorderHiBrush;
            hudFrame.BorderThickness = new Thickness(1);
            hudFrame.CornerRadius = new CornerRadius(UiTheme.RSm);
            hudFrame.Padding = new Thickness(6);
            lblTelemetryHud = MakeText(TelemetryEmptyText, UiTheme.AccentBrush, UiTheme.SmallSize, true);
            lblTelemetryHud.Name = "lblTelemetryHud";
            lblTelemetryHud.TextWrapping = TextWrapping.NoWrap;
            hudFrame.Child = lblTelemetryHud;
            rightInner.Children.Add(hudFrame);

            summaryFrame = new Border();
            summaryFrame.Name = "summaryFrame";
            summaryFrame.Background = UiTheme.GlassBrush;
            summaryFrame.BorderBrush = UiTheme.BorderBrush;
            summaryFrame.BorderThickness = new Thickness(1);
            summaryFrame.CornerRadius = new CornerRadius(UiTheme.RSm);
            summaryFrame.Padding = new Thickness(6);
            lblSummary = MakeText(SummaryEmptyText, UiTheme.TextBrush, UiTheme.SmallSize, true);
            lblSummary.Name = "lblSummary";
            lblSummary.TextWrapping = TextWrapping.NoWrap;
            summaryFrame.Child = lblSummary;
            rightInner.Children.Add(summaryFrame);

            // Три состояния правой панели взаимоисключающие: «События» — хронология
            // (оба переключателя сняты), «Пуски» и «Разбор» — свои режимы. Раньше
            // «События» только снимала режим ПУСКИ, поэтому из режима «РАЗБОР» эта
            // вкладка не выводила: клик выглядел проигнорированным.
            btnTabChrono = MakeTab("btnTabChrono", "События", 84);
            btnTabChrono.Click += delegate { SetChronoMode(); };
            btnTabLaunches = MakeTab("btnTabLaunches", "Пуски", 62);
            btnTabLaunches.Click += delegate { SetLaunchesMode(true); };
            btnTabDebrief = MakeTab("btnTabDebrief", "Разбор", 66);
            btnTabDebrief.Click += delegate { SetDebriefMode(!debriefMode); };

            // Экспорт перенесён в меню «⋯»: в панели он занимал место и был
            // подписан сокращениями HTML/ACMI.
            btnExportHtml = MakeTab("btnExportHtml", "HTML", 44);
            btnExportHtml.Click += ExportDebriefHtml;
            btnExportHtml.Visibility = Visibility.Collapsed;
            btnExportAcmi = MakeTab("btnExportAcmi", "ACMI", 44);
            btnExportAcmi.Click += ExportAcmi;
            btnExportAcmi.Visibility = Visibility.Collapsed;
            // Кнопка озвучки «🔊» стояла здесь скрытой (Visibility.Collapsed), то
            // есть DebriefSpeaker был недостижим из интерфейса. Озвучка переехала
            // пунктом в меню «⋯», а кнопка удалена вместе с раскладкой.

            // Фильтр категорий — один выпадающий список. Четыре кнопки
            // «ВСЕ/УГРОЗЫ/ОШИБКИ/УСПЕХИ» вместе с их рамкой-панелью удалены:
            // они всё равно были скрыты (Visibility.Collapsed), служили только
            // подсветкой активного фильтра внутри себя, а пустая панель давала
            // ложное наложение в пробе вёрстки.
            cmbFilter = new UiDropDown();
            cmbFilter.Name = "cmbFilter";
            cmbFilter.SetItems(new List<string>(new string[]
            {
                "Все события", "Только угрозы", "Только ошибки", "Только успехи", "Только инфо"
            }), 0);
            cmbFilter.SelectionChanged += delegate
            {
                string[] keys = new string[] { "ALL", "THREAT", "MISTAKE", "SUCCESS", "INFO" };
                int idx = cmbFilter.SelectedIndex;
                if (idx < 0 || idx >= keys.Length) idx = 0;
                SetEventFilter(keys[idx]);
            };
            rightInner.Children.Add(cmbFilter);

            lstMistakes = new ListBox();
            lstMistakes.Name = "lstMistakes";
            lstMistakes.Background = UiTheme.GlassLoBrush;
            lstMistakes.ItemTemplate = MakeRowTemplate();
            lstMistakes.SelectionChanged += OnMistakesSelectionChanged;
            rightInner.Children.Add(lstMistakes);

            lstLaunches = new ListBox();
            lstLaunches.Name = "lstLaunches";
            lstLaunches.Background = UiTheme.GlassLoBrush;
            lstLaunches.ItemTemplate = MakeRowTemplate();
            lstLaunches.SelectionChanged += OnLaunchesSelectionChanged;
            lstLaunches.Visibility = Visibility.Collapsed;
            rightInner.Children.Add(lstLaunches);

            lblAdvTitle = MakeText("/// РАЗБОР МОМЕНТА ///", UiTheme.AccentBrush, UiTheme.UiSize, false);
            lblAdvTitle.Name = "lblAdvTitle";
            rightInner.Children.Add(lblAdvTitle);

            txtCoachAdvice = new UiTextArea();
            txtCoachAdvice.Name = "txtCoachAdvice";
            txtCoachAdvice.Text = CoachIntroText;
            rightInner.Children.Add(txtCoachAdvice);

            txtDebrief = new UiTextArea();
            txtDebrief.Name = "txtDebrief";
            txtDebrief.Text = DebriefEmptyText;
            txtDebrief.Visibility = Visibility.Collapsed;
            rightInner.Children.Add(txtDebrief);
        }

        private GlowButton MakeTab(string name, string text, double width)
        {
            GlowButton b = MakeButton(text, BtnKind.Ghost, UiTheme.Cyan, width, 21);
            b.Name = name;
            b.FontSize = UiTheme.SmallSize;   // 8.5pt Consolas, как в старой форме
            rightInner.Children.Add(b);
            return b;
        }

        private void BuildBottomBar()
        {
            btnPlayPause = MakeButton("▶ ПУСК", BtnKind.Glow, UiTheme.Accent, 92, 32);
            btnPlayPause.Name = "btnPlayPause";
            btnPlayPause.Click += delegate { TogglePlay(); };
            bottomInner.Children.Add(btnPlayPause);

            cmbSpeed = new UiDropDown();
            cmbSpeed.Name = "cmbSpeed";
            cmbSpeed.SetItems(new List<string>(new string[] { "0.25x", "0.5x", "1x", "2x", "5x", "10x", "20x" }), 3);
            cmbSpeed.SelectionChanged += delegate
            {
                string sVal = (cmbSpeed.SelectedText == null ? "" : cmbSpeed.SelectedText).Replace("x", "");
                double sp;
                if (double.TryParse(sVal, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out sp)) playSpeed = sp;
            };
            bottomInner.Children.Add(cmbSpeed);

            lblTimeHud = MakeText("00:00 / 00:00", UiTheme.CyanBrush, UiTheme.SubtitleSize, true);
            lblTimeHud.Name = "lblTimeHud";
            bottomInner.Children.Add(lblTimeHud);

            chkShowHeat = new ThemeCheck();
            chkShowHeat.Name = "chkShowHeat";
            chkShowHeat.Content = "🔥 ТЕПЛО";
            chkShowHeat.IsChecked = false;
            chkShowHeat.Checked += OnHeatToggle;
            chkShowHeat.Unchecked += OnHeatToggle;
            // «ТЕПЛО» переехало в меню «⋯» (пункт «Карта активности»).
            chkShowHeat.Visibility = Visibility.Collapsed;
            bottomInner.Children.Add(chkShowHeat);

            timelineBar = new TimelineBar();
            timelineBar.Name = "timelineBar";
            timelineBar.GetSession = delegate { return session; };
            timelineBar.GetTime = delegate { return currentTime; };
            timelineBar.Seek = SeekTimelineByX;

            timelineFrame = new Border();
            timelineFrame.Name = "timelineFrame";
            timelineFrame.Background = UiTheme.GlassLoBrush;
            timelineFrame.BorderBrush = UiTheme.BorderHiBrush;
            timelineFrame.BorderThickness = new Thickness(1);
            timelineFrame.CornerRadius = new CornerRadius(UiTheme.RSm);
            timelineFrame.Child = timelineBar;
            bottomInner.Children.Add(timelineFrame);
        }

        // ------------------------------------------------------------- раскладка
        private void ApplyLayout()
        {
            double W = root.ActualWidth;
            double H = root.ActualHeight;
            if (W < 400.0 || H < 300.0) return;

            double panelW = W - 28.0;                 // 14 слева + 14 справа
            double innerTopW = panelW - 2.0;
            // Верхняя полоса ВСЕГДА одна строка: из неё убраны кнопки «Бой»,
            // «Следить», выбор цели и чекбоксы слоёв — они ушли в меню «⋯».
            double topH = 38.0;
            double topY = 10.0;

            SetRect(pnlTop, 14.0, topY, panelW, topH);

            // Слева: выбор вылета и кнопка файла. Справа: режим карты и меню.
            double utilityW = 42.0;    // кнопка «⋯»
            double modeW = 52.0;       // «3D» / «2D»
            double fileW = 34.0;       // 📂
            double comboW = innerTopW - 10.0 - fileW - 6.0 - modeW - 6.0 - 10.0 - utilityW - 10.0;
            if (comboW < 160.0) comboW = 160.0;
            if (comboW > 420.0) comboW = 420.0;

            double x = 10.0;
            SetRect(cmbReplays, x, 6.0, comboW, 26.0); x += comboW + 6.0;
            SetRect(btnBrowseFile, x, 6.0, fileW, 26.0); x += fileW + 6.0;
            SetRect(btnToggle3D, x, 6.0, modeW, 26.0);

            double ux = innerTopW - 10.0 - utilityW;
            SetRect(btnMore, ux, 6.0, utilityW, 26.0);

            // Центр, право и низ.
            double rightW = 378.0;
            double rightX = W - 14.0 - rightW;
            double radarY = topY + topH + 8.0;
            double bottomY = H - 77.0;
            double panelH = bottomY - 8.0 - radarY;
            if (panelH < 120.0) panelH = 120.0;

            SetRect(layers, 14.0, radarY, rightX - 8.0 - 14.0, panelH);
            SetRect(pnlRight, rightX, radarY, rightW, panelH);
            SetRect(pnlBottom, 14.0, bottomY, panelW, 64.0);

            // Правая панель (внутренняя ширина 376 при рамке 1 px).
            SetRect(hudFrame, 10.0, 8.0, 356.0, 68.0);
            // Сводка выросла на строку погоды (было 62) — ниже всё сдвинуто на 16 px,
            // а списки отдают эти 16 px из своей высоты (см. listH).
            SetRect(summaryFrame, 10.0, 84.0, 356.0, 78.0);

            double tabsY = 168.0;
            SetRect(btnTabChrono, 8.0, tabsY, 84.0, 22.0);
            SetRect(btnTabLaunches, 96.0, tabsY, 62.0, 22.0);
            SetRect(btnTabDebrief, 162.0, tabsY, 66.0, 22.0);
            // Экспорт ушёл в меню «⋯», поэтому справа место отдано подписи
            // «ВЫЛЕТ»/счётчикам.
            SetRect(btnExportHtml, 234.0, tabsY, 44.0, 21.0);
            SetRect(btnExportAcmi, 282.0, tabsY, 44.0, 21.0);

            // Один выпадающий фильтр на месте четырёх кнопок и их панели.
            SetRect(cmbFilter, 10.0, 194.0, 200.0, 24.0);

            double listH = panelH - 397.0;
            if (listH < 8.0) listH = 8.0;
            SetRect(lstMistakes, 10.0, 224.0, 356.0, listH);
            SetRect(lstLaunches, 10.0, 224.0, 356.0, listH);

            SetRect(lblAdvTitle, 10.0, panelH - 169.0, 240.0, 16.0);
            SetRect(txtCoachAdvice, 10.0, panelH - 150.0, 356.0, 140.0);

            double debriefH = panelH - 207.0;
            if (debriefH < 60.0) debriefH = 60.0;
            SetRect(txtDebrief, 10.0, 194.0, 356.0, debriefH);

            // Нижняя панель плеера.
            SetRect(btnPlayPause, 10.0, 16.0, 92.0, 32.0);
            SetRect(cmbSpeed, 110.0, 19.0, 68.0, 26.0);
            SetRect(lblTimeHud, 186.0, 22.0, 128.0, 20.0);
            // «ТЕПЛО» ушло в меню «⋯» — таймлайн начинается сразу после времени.
            double tlX = 324.0;
            double tlW = (panelW - 2.0) - tlX - 14.0;
            if (tlW < 120.0) tlW = 120.0;
            SetRect(timelineFrame, tlX, 12.0, tlW, 40.0);
        }

        private static void SetRect(FrameworkElement el, double left, double top, double width, double height)
        {
            if (el == null) return;
            el.Width = Math.Max(1.0, width);
            el.Height = Math.Max(1.0, height);
            Canvas.SetLeft(el, left);
            Canvas.SetTop(el, top);
        }

        // ------------------------------------------------------------- помощники
        private static GlowButton MakeButton(string text, BtnKind kind, Color accent, double width, double height)
        {
            GlowButton b = new GlowButton();
            b.Content = text;
            b.Kind = kind;
            b.AccentColor = accent;
            b.Width = width;
            b.Height = height;
            return b;
        }

        private static TextBlock MakeText(string text, Brush brush, double size, bool mono)
        {
            TextBlock tb = new TextBlock();
            tb.Text = text;
            tb.Foreground = brush;
            tb.FontSize = size;
            tb.FontFamily = mono ? UiTheme.MonoFamily : UiTheme.UiFamily;
            tb.TextTrimming = TextTrimming.CharacterEllipsis;
            tb.VerticalAlignment = VerticalAlignment.Center;
            return tb;
        }

        // Строка списка: слева цветная полоска категории, справа две строки
        // текста — так же, как рисовал owner-draw в старой форме. Обрезка
        // многоточием осознанная: проба её не считает дефектом.
        private static DataTemplate MakeRowTemplate()
        {
            FrameworkElementFactory dock = new FrameworkElementFactory(typeof(DockPanel));
            dock.SetValue(FrameworkElement.MinHeightProperty, 30.0);

            FrameworkElementFactory bar = new FrameworkElementFactory(typeof(Border));
            bar.SetValue(FrameworkElement.WidthProperty, 3.0);
            bar.SetValue(FrameworkElement.MarginProperty, new Thickness(0.0, 0.0, 8.0, 0.0));
            bar.SetValue(Border.CornerRadiusProperty, new CornerRadius(1.5));
            bar.SetBinding(Border.BackgroundProperty, new Binding("AccentBrush"));
            bar.SetValue(DockPanel.DockProperty, Dock.Left);
            dock.AppendChild(bar);

            FrameworkElementFactory stack = new FrameworkElementFactory(typeof(StackPanel));
            FrameworkElementFactory head = new FrameworkElementFactory(typeof(TextBlock));
            head.SetValue(TextBlock.FontFamilyProperty, UiTheme.MonoFamily);
            head.SetValue(TextBlock.FontSizeProperty, 11.33);
            head.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            head.SetValue(FrameworkElement.MarginProperty, new Thickness(0.0, 1.0, 0.0, 1.0));
            head.SetBinding(TextBlock.TextProperty, new Binding("Head"));
            head.SetBinding(TextBlock.ForegroundProperty, new Binding("HeadBrush"));
            stack.AppendChild(head);

            FrameworkElementFactory sub = new FrameworkElementFactory(typeof(TextBlock));
            sub.SetValue(TextBlock.FontFamilyProperty, UiTheme.MonoFamily);
            sub.SetValue(TextBlock.FontSizeProperty, 10.0);
            sub.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            // Кисть подписи — по ключу ресурса, а не прямой ссылкой: шаблон строки
            // замораживает попавшие в него Freezable, и прямая ссылка на общую
            // кисть темы лишала её возможности перекрашиваться при смене палитры
            // (ApplyPalette падала на замороженной кисти).
            sub.SetResourceReference(TextBlock.ForegroundProperty, UiTheme.ResTextDim);
            sub.SetBinding(TextBlock.TextProperty, new Binding("Sub"));
            stack.AppendChild(sub);

            dock.AppendChild(stack);

            DataTemplate dt = new DataTemplate();
            dt.VisualTree = dock;
            return dt;
        }

        private void RefreshViews()
        {
            if (layers == null) return;
            layers.RefreshVisible();
        }

        // ------------------------------------------------------------- сообщения
        // В диагностическом режиме (--ui-probe, CLI) диалоги не показываем:
        // модальное окно заблокировало бы процесс без человека. В лог пишем
        // всегда, иначе сбой загрузки повтора исчезал бы бесследно.
        private void Say(string text, string caption, bool success)
        {
            AppLogger.Log("debrief", caption + " · " + text);
            if (AppState.DiagnosticMode) return;
            UiMessageBox.Show(this, text, caption, success);
        }

        private bool AskYesNo(string text, string caption)
        {
            AppLogger.Log("debrief", caption + " · " + text);
            if (AppState.DiagnosticMode) return false;
            return UiMessageBox.Ask(text, caption);
        }

        private void Warn(string text, string caption)
        {
            Say(text, caption, false);
        }

        // ------------------------------------------------------------- таймер
        private void OnPlayTick(object sender, EventArgs e)
        {
            Stopwatch tickSw = PerfTestActive ? Stopwatch.StartNew() : null;
            if (PerfTestActive) DrivePerfTest();

            double nowSec = frameSw.Elapsed.TotalSeconds;
            double dt = nowSec - lastTickSec;
            lastTickSec = nowSec;
            if (dt <= 0.0 || dt > 0.25) dt = 0.016;   // первый тик и подвисания — фиксированный шаг

            if (!isPlaying || session == null) return;

            currentTime += dt * playSpeed;
            radarMap.beamDashPhase = (radarMap.beamDashPhase - (float)(dt * 30.0) + 100f) % 100f;

            if (currentTime >= session.Duration)
            {
                currentTime = session.Duration;
                SetPlaying(false);
            }

            UpdateFrame();

            if (tickSw != null)
            {
                tickSw.Stop();
                PerfRecordTick(tickSw.Elapsed.TotalMilliseconds);
                PerfFlushIfDue();
            }
        }

        private void OnWindowClosed(object sender, EventArgs e)
        {
            windowClosed = true;
            if (playTimer != null)
            {
                playTimer.Stop();
                playTimer.Tick -= OnPlayTick;
            }
            // Растровый тайл рельефа — единственный крупный GDI-объект сессии;
            // в старой форме его освобождали в FormClosing.
            if (session != null && session.TerrainBitmap != null)
            {
                try { session.TerrainBitmap.Dispose(); } catch { }
                session.TerrainBitmap = null;
            }
            if (radar3D != null) radar3D.StopJamContinuous();
            DebriefSoundPlayer.StopContinuousLoop();
        }

        // ------------------------------------------------------------- воспроизведение
        // isPlaying живёт в двух местах: окно управляет таймером, карта читает
        // флаг для вспышек РЭБ. Держать их синхронно обязан один помощник —
        // иначе после остановки в конце вылета карта продолжала бы «играть».
        private void SetPlaying(bool on)
        {
            isPlaying = on;
            if (radarMap != null) radarMap.isPlaying = on;
            if (btnPlayPause != null) btnPlayPause.Content = on ? "⏸ ПАУЗА" : "▶ ПУСК";
            if (radar3D != null)
            {
                if (on) radar3D.ResumeJamContinuous();
                else radar3D.PauseJamContinuous();
            }
        }

        private void TogglePlay()
        {
            if (session == null) return;
            if (currentTime >= session.Duration) currentTime = 0.0;
            SetPlaying(!isPlaying);
        }

        private void ResetJamEvents()
        {
            if (radarMap != null) radarMap.ResetJamEvents();
            if (radar3D != null) radar3D.ResetJamTriggers();
        }

        // Пробел/стрелки перематывают вылет, поэтому метки РЭБ надо сбросить:
        // иначе после перемотки назад вспышки не повторятся.
        private void SeekTo(double t)
        {
            if (session == null) return;
            ResetJamEvents();
            currentTime = Math.Max(0.0, Math.Min(session.Duration, t));
            UpdateFrame();
        }

        private void SeekTimelineByX(double x)
        {
            if (session == null || timelineBar == null) return;
            double w = timelineBar.ActualWidth;
            if (w <= 4.0) return;
            double ratio = x / w;
            if (ratio < 0.0) ratio = 0.0;
            if (ratio > 1.0) ratio = 1.0;
            SeekTo(ratio * session.Duration);
        }

        private void JumpToEvent(int direction)
        {
            if (session == null || session.Events == null || session.Events.Count == 0) return;
            double target = -1.0;
            if (direction > 0)
            {
                foreach (TacticalEvent ev in session.Events)
                {
                    if (ev.Time > currentTime + 0.35) { target = ev.Time; break; }
                }
            }
            else
            {
                for (int i = session.Events.Count - 1; i >= 0; i--)
                {
                    TacticalEvent ev = session.Events[i];
                    if (ev.Time < currentTime - 0.35) { target = ev.Time; break; }
                }
            }
            if (target >= 0.0) SeekTo(target);
        }

        // ------------------------------------------------------------- режимы вида
        private void SetRulerMode(bool on)
        {
            radarMap.rulerActive = on;
            if (!on)
            {
                radarMap.rulerHasA = false;
                radarMap.rulerHasB = false;
            }
            if (btnRuler != null)
            {
                btnRuler.Kind = on ? BtnKind.Glow : BtnKind.Quiet;
                btnRuler.AccentColor = on ? UiTheme.Accent : UiTheme.TextDim;
            }
            RefreshViews();
        }

        private void SetView3D(bool on)
        {
            is3DMode = on;
            radarMap.is3DMode = on;
            if (layers != null) layers.Show3D = on;
            if (btnToggle3D != null)
            {
                btnToggle3D.Content = on ? "2D" : "3D";
                btnToggle3D.Kind = on ? BtnKind.Glow : BtnKind.Ghost;
                btnToggle3D.AccentColor = on ? UiTheme.Cyan : UiTheme.Purple;
            }
            if (on)
            {
                if (radar3D != null) radar3D.Invalidate();
            }
            else if (radarMap != null)
            {
                radarMap.InvalidateVisual();
            }
        }

        // Публичный вход для пробы вёрстки: переключать режим без нажатия кнопки.
        public void ProbeSetView3D(bool on)
        {
            SetView3D(on);
        }

        // Хронология — режим по умолчанию: снимаются оба переключателя, иначе
        // вкладка «События» не выводила из режима «Разбор».
        private void SetChronoMode()
        {
            debriefMode = false;
            launchesMode = false;
            UpdateRightPanelVisibility();
        }

        private void SetLaunchesMode(bool on)
        {
            launchesMode = on;
            if (on) debriefMode = false;
            UpdateRightPanelVisibility();
            if (on) RefreshLaunchList();
        }

        private void SetDebriefMode(bool on)
        {
            debriefMode = on;
            // Вкладки взаимно исключающие: SetLaunchesMode(true) гасит «РАЗБОР», и
            // обратное правило тоже нужно. Без него после «ПУСКИ» → «РАЗБОР» список
            // пусков оставался видимым в том же прямоугольнике (208..208+h) и его
            // накрывал txtDebrief (178..178+h): на экране смешивались две вкладки,
            // а подсветка показывала активными обе.
            if (on) launchesMode = false;
            UpdateRightPanelVisibility();
        }

        private void UpdateRightPanelVisibility()
        {
            if (lstLaunches == null) return;

            Visibility chrono = launchesMode ? Visibility.Collapsed : Visibility.Visible;
            lstMistakes.Visibility = debriefMode ? Visibility.Collapsed : chrono;
            lstLaunches.Visibility = launchesMode ? Visibility.Visible : Visibility.Collapsed;
            // Фильтр событий — один выпадающий список (прежние четыре кнопки и их
            // панель удалены как мёртвый код).
            if (cmbFilter != null)
                cmbFilter.Visibility = (launchesMode || debriefMode) ? Visibility.Collapsed : Visibility.Visible;
            txtCoachAdvice.Visibility = debriefMode ? Visibility.Collapsed : Visibility.Visible;
            lblAdvTitle.Visibility = debriefMode ? Visibility.Collapsed : Visibility.Visible;
            txtDebrief.Visibility = debriefMode ? Visibility.Visible : Visibility.Collapsed;

            // Подсветка активной вкладки: раньше это был BackColor, теперь Kind.
            btnTabChrono.Kind = (!launchesMode && !debriefMode) ? BtnKind.Glow : BtnKind.Ghost;
            btnTabLaunches.Kind = launchesMode ? BtnKind.Glow : BtnKind.Ghost;
            btnTabDebrief.Kind = debriefMode ? BtnKind.Glow : BtnKind.Ghost;

            ApplyLayout();
        }

        // ------------------------------------------------------------- экспорт
        private void ExportDebriefHtml(object sender, EventArgs e)
        {
            if (session == null)
            {
                Warn("Сначала загрузите вылет.", "Нет данных");
                return;
            }
            // Времени старта вылета в сессии нет, поэтому имя файла — по текущему
            // времени. Пустая переменная stamp удалена: её значение всё равно
            // перекрывалось тернарником в этой же строке.
            SaveFileDialog sfd = new SaveFileDialog();
            sfd.Title = "Сохранить разбор боя в HTML";
            sfd.Filter = "HTML (*.html)|*.html";
            sfd.FileName = "debrief_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", System.Globalization.CultureInfo.InvariantCulture) + ".html";
            if (sfd.ShowDialog(this) != true) return;

            try
            {
                File.WriteAllText(sfd.FileName, DebriefReport.BuildHtml(session), Encoding.UTF8);
                Say("HTML-разбор сохранён: " + sfd.FileName, "Готово", true);
                if (AppState.DiagnosticMode) return;
                Process.Start(new ProcessStartInfo(sfd.FileName) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                AppLogger.Error("debrief", "ExportDebriefHtml", ex);
                Warn("Не удалось сохранить HTML: " + ex.Message, "Ошибка");
            }
        }

        private void ExportAcmi(object sender, EventArgs e)
        {
            if (session == null)
            {
                Warn("Сначала загрузите вылет.", "Нет данных");
                return;
            }
            SaveFileDialog sfd = new SaveFileDialog();
            sfd.Title = "Сохранить вылет в ACMI (TacView)";
            sfd.Filter = "ACMI (*.acmi)|*.acmi";
            sfd.FileName = "debrief_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", System.Globalization.CultureInfo.InvariantCulture) + ".acmi";
            if (sfd.ShowDialog(this) != true) return;

            try
            {
                bool ok = AcmiExporter.Export(session, sfd.FileName);
                if (ok)
                {
                    Say("ACMI сохранён: " + sfd.FileName, "Готово", true);
                    if (!AppState.DiagnosticMode && AskYesNo("ACMI создан. Открыть папку с файлом?", "Готово"))
                        Process.Start("explorer.exe", "/select,\"" + sfd.FileName + "\"");
                }
                else
                {
                    Warn("ACMI не создан: в этом повторе нет 3D-треков движения.", "Нет данных");
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error("debrief", "ExportAcmi", ex);
                Warn("Не удалось создать ACMI: " + ex.Message, "Ошибка");
            }
        }

        // ------------------------------------------------------------- озвучка
        // Озвучка разбора раньше висела на кнопке «🔊» в панели режимов, но кнопка
        // была скрыта (Visibility.Collapsed) — DebriefSpeaker из интерфейса был
        // недостижим. Пункт меню «⋯» возвращает её без лишнего контрола в ряду.
        private void SpeakDebrief(object sender, EventArgs e)
        {
            if (session == null)
            {
                Warn("Сначала загрузите вылет.", "Нет данных");
                return;
            }
            try
            {
                DebriefSpeaker.SpeakAsync(DebriefReport.BuildSpeechText(session));
                AppLogger.Log("debrief", "Озвучка разбора запущена");
            }
            catch (Exception ex)
            {
                AppLogger.Error("debrief", "SpeakDebrief", ex);
                Warn("Не удалось запустить озвучку: " + ex.Message, "Ошибка");
            }
        }

        // ------------------------------------------------------------- камера
        private double CamDistKm()
        {
            double ppm = radarMap.pixelsPerMeter;
            if (ppm <= 0.000001) return 40.0;
            double h = Math.Max(300.0, radarMap.ActualHeight > 10.0 ? radarMap.ActualHeight : 565.0);
            return (h * 0.85) / (ppm * 1000.0);
        }

        private void FitCameraToBattle()
        {
            radarMap.FitCameraToBattle();
        }

        // ------------------------------------------------------------- мышь по карте
        // Панорама/наклон/зум общие для обоих режимов — как в старой форме, где
        // обработчики висели на pnlRadar и на glRadar3D с одинаковой логикой.
        private void AttachMapMouse(FrameworkElement el)
        {
            if (el == null) return;
            el.MouseDown += delegate(object s, MouseButtonEventArgs e)
            {
                el.Focus();
                isPanning = true;
                lastPanMouse = e.GetPosition(el);
                mapDownPos = lastPanMouse;
                mapDownValid = true;
                e.Handled = true;
            };
            el.MouseUp += delegate(object s, MouseButtonEventArgs e)
            {
                isPanning = false;
                // Клик — это нажатие и отпускание почти в одной точке. Иначе
                // (тащили) работает только панорама, и выбор борта не срабатывает.
                System.Windows.Point up = e.GetPosition(el);
                double mvx = up.X - mapDownPos.X;
                double mvy = up.Y - mapDownPos.Y;
                bool isClick = mapDownValid && (mvx * mvx + mvy * mvy) <= 16.0;
                mapDownValid = false;
                if (!isClick) return;
                if (radarMap == null || radarMap.is3DMode) return;
                if (radarMap.rulerActive) OnRulerClick(up);
                else SelectEntityAt(up);
            };
            el.MouseMove += delegate(object s, MouseEventArgs e) { OnMapMouseMove(el, e); };
            el.MouseWheel += delegate(object s, MouseWheelEventArgs e)
            {
                ZoomBy(e.Delta > 0);
                e.Handled = true;
            };
            el.Cursor = Cursors.Hand;
        }

        // Мышь GL-контрола: это WinForms-события со своими типами, поэтому
        // подписка отдельная, а вся математика панорамы/наклона — в одном
        // месте (ApplyPanDelta), чтобы 2D и 3D вели себя одинаково.
        private void AttachGlMouse()
        {
            if (radar3D == null) return;
            radar3D.MouseDown += delegate(object s, System.Windows.Forms.MouseEventArgs e)
            {
                radar3D.Focus();
                isPanning = true;
                lastPanX = e.X;
                lastPanY = e.Y;
                glDownX = e.X;
                glDownY = e.Y;
            };
            radar3D.MouseUp += delegate(object s, System.Windows.Forms.MouseEventArgs e)
            {
                isPanning = false;
                // Одиночный клик ЛКМ (без перетаскивания) по юниту — выбрать его и
                // включить слежение камеры; перетаскивание по-прежнему вращает вид.
                if (e.Button != System.Windows.Forms.MouseButtons.Left) return;
                if (Math.Abs(e.X - glDownX) > 4 || Math.Abs(e.Y - glDownY) > 4) return;
                DebriefEntity picked = radar3D.PickEntityAt(e.X, e.Y, 16f);
                if (picked == null) return;
                radarMap.followEntityId = picked.Id;
radarMap.followPlayer = false;
                follow3DCam = true;
                // Новая цель: камера встаёт сзади по курсу, на невысокий угол.
                chaseAltInit = false;
                chaseYawOffset = 0.0;
                radarMap.camPitchDeg = Math.Min(radarMap.camPitchDeg, 22.0);
                if (chkFollowPlayer.IsChecked == true) chkFollowPlayer.IsChecked = false;
                SyncFollowCombo(picked.Id);
                UpdateFrame();
            };
            radar3D.MouseMove += delegate(object s, System.Windows.Forms.MouseEventArgs e)
            {
                double dx = e.X - lastPanX;
                double dy = e.Y - lastPanY;
                lastPanX = e.X;
                lastPanY = e.Y;
                if (!isPanning) return;
                bool left = (e.Button & System.Windows.Forms.MouseButtons.Left) == System.Windows.Forms.MouseButtons.Left;
                bool right = (e.Button & System.Windows.Forms.MouseButtons.Right) == System.Windows.Forms.MouseButtons.Right;
                ApplyPanDelta(dx, dy, left, right);
            };
            radar3D.MouseWheel += delegate(object s, System.Windows.Forms.MouseEventArgs e)
            {
                ZoomBy(e.Delta > 0);
            };
            radar3D.Cursor = System.Windows.Forms.Cursors.Hand;
        }

        // Слежение камеры 3D за выбранным кликом юнитом. Сбрасывается ручным сдвигом
        // (ПКМ), снятием цели и переключением в 2D-режим не мешает: там своё «Следить».
        private bool follow3DCam = false;
        // Камера «как в GTA»: летит за юнитом, встаёт сзади по его курсу и берёт его высоту.
        // Курс и высота сглаживаются, а ручное вращение хранится как смещение курса,
        // поэтому ЛКМ-вращение работает и в режиме слежения.
        private bool chaseAltInit = false;
        private double chaseAltM = 0.0;
        private double chaseHdg = 0.0;
        private double chaseYawOffset = 0.0;
        private int glDownX = 0, glDownY = 0;

        private void ApplyPanDelta(double dx, double dy, bool left, bool right)
        {
            if (right) follow3DCam = false;
            if (left)
            {
                if (is3DMode)
                {
                    radarMap.camYawDeg = (radarMap.camYawDeg + dx * 0.45 + 360.0) % 360.0;
                    radarMap.camPitchDeg = Math.Max(3.0, Math.Min(89.0, radarMap.camPitchDeg + dy * 0.40));
                    if (follow3DCam) chaseYawOffset = (chaseYawOffset + dx * 0.45 + 360.0) % 360.0;
                }
                // Линейка живёт только на 2D-карте и ставится кликом (см. MouseUp
                // у AttachMapMouse). Здесь раньше стояла ветка, передававшая dx/dy
                // как АБСОЛЮТНУЮ точку — точки А/Б уезжали в (0,0).
            }
            else if (right)
            {
                if (radarMap.followPlayer)
                {
                    radarMap.followPlayer = false;
                    if (chkFollowPlayer.IsChecked == true) chkFollowPlayer.IsChecked = false;
                }
                if (is3DMode)
                {
                    double yawRad = radarMap.camYawDeg * Math.PI / 180.0;
                    double distKm = CamDistKm();
                    double h = Math.Max(300.0, host3D.ActualHeight > 10.0 ? host3D.ActualHeight : 565.0);
                    double metersPerPx = (distKm * 1000.0) / (h * 0.85);
                    double sinP = Math.Max(0.32, Math.Sin(radarMap.camPitchDeg * Math.PI / 180.0));
                    double wdx = (dx * Math.Cos(yawRad) - (dy / sinP) * Math.Sin(yawRad)) * metersPerPx;
                    double wdy = (dx * Math.Sin(yawRad) + (dy / sinP) * Math.Cos(yawRad)) * metersPerPx;
                    radarMap.camCenterX -= wdx;
                    radarMap.camCenterY += wdy;
                }
                else
                {
                    double ppm = Math.Max(0.000001, radarMap.pixelsPerMeter);
                    radarMap.camCenterX -= dx / ppm;
                    radarMap.camCenterY += dy / ppm;
                }
            }
            RefreshViews();
        }

        private void OnMapMouseMove(FrameworkElement el, MouseEventArgs e)
        {
            System.Windows.Point pt = e.GetPosition(el);
            if (!isPanning)
            {
                lastPanMouse = pt;
                return;
            }
            double dx = pt.X - lastPanMouse.X;
            double dy = pt.Y - lastPanMouse.Y;
            if (e.LeftButton == MouseButtonState.Pressed)
            {
                if (is3DMode)
                {
                    radarMap.camYawDeg = (radarMap.camYawDeg + dx * 0.45 + 360.0) % 360.0;
                    radarMap.camPitchDeg = Math.Max(3.0, Math.Min(89.0, radarMap.camPitchDeg + dy * 0.40));
                }
                // На 2D-карте левое перетаскивание панораму не двигает (панорама —
                // правая кнопка), а точка линейки ставится кликом в MouseUp:
                // раньше она ставилась первым же движением, и точка А терялась.
            }
            else if (e.RightButton == MouseButtonState.Pressed)
            {
                if (radarMap.followPlayer)
                {
                    radarMap.followPlayer = false;
                    if (chkFollowPlayer.IsChecked == true) chkFollowPlayer.IsChecked = false;
                }
                if (is3DMode)
                {
                    double yawRad = radarMap.camYawDeg * Math.PI / 180.0;
                    double distKm = CamDistKm();
                    double h = Math.Max(300.0, host3D.ActualHeight > 10.0 ? host3D.ActualHeight : 565.0);
                    double metersPerPx = (distKm * 1000.0) / (h * 0.85);
                    double sinP = Math.Max(0.32, Math.Sin(radarMap.camPitchDeg * Math.PI / 180.0));
                    double wdx = (dx * Math.Cos(yawRad) - (dy / sinP) * Math.Sin(yawRad)) * metersPerPx;
                    double wdy = (dx * Math.Sin(yawRad) + (dy / sinP) * Math.Cos(yawRad)) * metersPerPx;
                    radarMap.camCenterX -= wdx;
                    radarMap.camCenterY += wdy;
                }
                else
                {
                    double ppm = Math.Max(0.000001, radarMap.pixelsPerMeter);
                    radarMap.camCenterX -= dx / ppm;
                    radarMap.camCenterY += dy / ppm;
                }
            }
            lastPanMouse = pt;
            RefreshViews();
        }

        // Клик по борту на 2D-карте выбирает его как «Следить». Раньше карта на
        // клик не реагировала вовсе: борт можно было сменить только выпадающим
        // списком, хотя подпись рядом обещала «Следить».
        private void SelectEntityAt(System.Windows.Point pt)
        {
            if (radarMap == null) return;
            DebriefEntity picked = radarMap.PickFollowable(pt.X, pt.Y, 12.0);
            if (picked == null) return;

            radarMap.followEntityId = picked.Id;
            radarMap.followPlayer = false;
            if (chkFollowPlayer.IsChecked == true) chkFollowPlayer.IsChecked = false;
            SyncFollowCombo(picked.Id);
            UpdateFrame();
        }

        // Список целей хранит строки вида «имя [Id]»: находим строку по Id, чтобы
        // выбор на карте и в списке показывали одно и то же. Присваивание
        // SelectedIndex не поднимает SelectionChanged (см. UiDropDown), рекурсии нет.
        private void SyncFollowCombo(string id)
        {
            if (cmbFollowTarget == null || string.IsNullOrEmpty(id)) return;
            string suffix = "[" + id + "]";
            List<string> items = cmbFollowTarget.Items;
            if (items == null) return;
            for (int i = 0; i < items.Count; i++)
            {
                string s = items[i];
                if (s == null) continue;
                if (s.EndsWith(suffix, StringComparison.Ordinal))
                {
                    cmbFollowTarget.SelectedIndex = i;
                    return;
                }
            }
        }

        private void OnRulerClick(System.Windows.Point pt)
        {
            if (!radarMap.rulerHasA)
            {
                radarMap.rulerA = pt;
                radarMap.rulerHasA = true;
            }
            else if (!radarMap.rulerHasB)
            {
                radarMap.rulerB = pt;
                radarMap.rulerHasB = true;
            }
            else
            {
                radarMap.rulerA = pt;
                radarMap.rulerHasA = true;
                radarMap.rulerHasB = false;
            }
            RefreshViews();
        }

        private void ZoomBy(bool inZoom)
        {
            double factor = is3DMode ? (inZoom ? 1.28 : 0.78) : (inZoom ? 1.25 : 0.80);
            double lo = is3DMode ? ZoomMin3D : ZoomMin2D;
            double hi = is3DMode ? ZoomMax3D : ZoomMax2D;
            radarMap.pixelsPerMeter = Math.Max(lo, Math.Min(hi, radarMap.pixelsPerMeter * factor));
            RefreshViews();
        }

        // ------------------------------------------------------------- переключатели
        private void OnFollowToggle(object sender, RoutedEventArgs e)
        {
            radarMap.followPlayer = chkFollowPlayer.IsChecked == true;
            UpdateFrame();
        }

        private void OnFollowTargetChanged()
        {
            string sel = cmbFollowTarget.SelectedText;
            if (cmbFollowTarget.SelectedIndex <= 0)
            {
                radarMap.followEntityId = "";
                follow3DCam = false;
            }
            else if (!string.IsNullOrEmpty(sel))
            {
                int idxBr = sel.LastIndexOf('[');
                if (idxBr >= 0 && sel.EndsWith("]"))
                {
                    radarMap.followEntityId = sel.Substring(idxBr + 1, sel.Length - idxBr - 2);
                    follow3DCam = true;
                    chaseAltInit = false;
                    chaseYawOffset = 0.0;
                }
            }
            UpdateFrame();
        }

        private void OnLayerToggle(object sender, RoutedEventArgs e)
        {
            radarMap.showTerrain = chkShowTerrain.IsChecked == true;
            radarMap.showBeams = chkShowBeams.IsChecked == true;
            radarMap.showAllies = chkShowAllies.IsChecked == true;
            RefreshViews();
        }

        private void OnHeatToggle(object sender, RoutedEventArgs e)
        {
            radarMap.showHeatmap = chkShowHeat.IsChecked == true;
            radarMap.heatmapDirty = true;
            RefreshViews();
        }

        // ------------------------------------------------------------- фильтры
        private void SetEventFilter(string filter)
        {
            // Активный фильтр виден в самом выпадающем списке: скрытых кнопок,
            // которые раньше подсвечивались здесь, больше нет.
            eventFilter = filter;
            ApplyEventFilter();
        }

        private void ApplyEventFilter()
        {
            if (session == null || session.Events == null) return;
            List<EventRow> rows = new List<EventRow>();
            foreach (TacticalEvent ev in session.Events)
            {
                string cat = ev.Category == null ? "INFO" : ev.Category.ToUpperInvariant();
                if (eventFilter != "ALL" && cat != eventFilter) continue;
                rows.Add(BuildEventRow(ev));
            }
            lstMistakes.ItemsSource = rows;
            // Пустой список без объяснения читался как поломка: сводка над ним
            // считает ВСЕ события и показывает «Событий: 107». Подсказка выводится
            // только когда события есть, но не в этой категории, и снимается,
            // как только события в списке появились снова.
            if (rows.Count == 0 && session.Events.Count > 0) txtCoachAdvice.Text = FilterEmptyHint;
            else if (txtCoachAdvice.Text == FilterEmptyHint) txtCoachAdvice.Text = CoachIntroText;
        }

        private EventRow BuildEventRow(TacticalEvent ev)
        {
            EventRow row = new EventRow();
            row.Event = ev;
            string cat = ev.Category == null ? "INFO" : ev.Category.ToUpperInvariant();
            // «Category = CRITICAL» не бывает (значения: THREAT/MISTAKE/SUCCESS/INFO),
            // поэтому прежняя ветка не срабатывала никогда. Критичность события
            // лежит в Severity — по ней и выделяем гибель борта в хронологии.
            string sev = ev.Severity == null ? "INFO" : ev.Severity.ToUpperInvariant();
            string badge = "·";
            Color accent = UiTheme.TextMute;
            if (cat == "THREAT") { badge = "УГРОЗА"; accent = UiTheme.Danger; }
            else if (cat == "MISTAKE")
            {
                if (sev == "CRITICAL") { badge = "КРИТИЧНО"; accent = UiTheme.Purple; }
                else { badge = "ОШИБКА"; accent = UiTheme.Warn; }
            }
            else if (cat == "SUCCESS") { badge = "УСПЕХ"; accent = UiTheme.Accent; }

            row.Head = string.Format("{0}  [{1}]  {2}", FormatSec(ev.Time), badge, ev.Title == null ? "" : ev.Title);
            StringBuilder sub = new StringBuilder();
            if (ev.Description != null && ev.Description.Length > 0) sub.Append(ev.Description);
            if (ev.Advice != null && ev.Advice.Length > 0)
            {
                if (sub.Length > 0) sub.Append("  ·  ");
                sub.Append(ev.Advice);
            }
            row.Sub = sub.ToString();
            row.AccentBrush = UiTheme.B(accent);
            row.HeadBrush = UiTheme.TextBrush;
            return row;
        }

        // ------------------------------------------------------------- пуски
        private void RefreshLaunchList()
        {
            List<LaunchRow> rows = new List<LaunchRow>();
            if (session != null)
            {
                launchList = new List<DebriefLaunch>(session.Launches == null ? new List<DebriefLaunch>() : session.Launches);
                foreach (DebriefLaunch dl in launchList)
                {
                    LaunchRow row = new LaunchRow();
                    row.Launch = dl;
                    row.Head = string.Format("{0}  🚀 {1}", FormatSec(dl.Time), dl.MissileName == null ? "ракета" : dl.MissileName);
                    row.Sub = string.Format("{0}  ·  {1}  ·  {2}  ·  цель: {3}",
                        dl.Launcher == null ? "пуск: —" : "пуск: " + dl.Launcher,
                        string.IsNullOrEmpty(dl.Side) ? "—" : dl.Side,
                        string.IsNullOrEmpty(dl.Result) ? "—" : dl.Result,
                        dl.TargetName == null ? "—" : dl.TargetName);
                    // Сторона и результат лежали в модели (DebriefLaunch.Side/Result),
                    // но в строку не попадали: пуски обеих сторон шли одной кучей, и
                    // промах было не отличить от попадания. Полоска слева теперь
                    // показывает сторону, а не «всегда Warn».
                    row.AccentBrush = UiTheme.B(dl.Side == "МОЙ" ? UiTheme.Cyan
                        : (dl.Side == "ВРАГ" ? UiTheme.Danger : UiTheme.Warn));
                    row.HeadBrush = UiTheme.TextBrush;
                    rows.Add(row);
                }
            }
            lstLaunches.ItemsSource = rows;
        }

        private void OnLaunchesSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            LaunchRow row = lstLaunches.SelectedItem as LaunchRow;
            if (row == null || row.Launch == null || session == null) return;
            SeekTo(row.Launch.Time);
        }

        // ------------------------------------------------------------- хронология
        private void OnMistakesSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            EventRow row = lstMistakes.SelectedItem as EventRow;
            if (row == null || row.Event == null || session == null) return;
            SeekTo(row.Event.Time);
            // Разбор момента — тот же текст, что показывала старая форма.
            txtCoachAdvice.Text = string.Format("{0}  {1}{2}{3}",
                FormatSec(row.Event.Time),
                row.Event.Title == null ? "" : row.Event.Title,
                string.IsNullOrEmpty(row.Event.Description) ? "" : "\r\n" + row.Event.Description,
                string.IsNullOrEmpty(row.Event.Advice) ? "" : "\r\n\r\n" + row.Event.Advice);
        }

        // ------------------------------------------------------------- сводки
        private void UpdateSummary()
        {
            if (session == null)
            {
                lblSummary.Text = SummaryEmptyText;
                return;
            }
            StringBuilder sb = new StringBuilder();
            sb.AppendFormat("Событий: {0}  |  пусков: {1}\r\n", session.Events == null ? 0 : session.Events.Count, session.Launches == null ? 0 : session.Launches.Count);
            sb.AppendFormat("Сбито: {0}  |  потерь: {1}\r\n", session.PlayerKills, CountLosses());
            sb.AppendFormat("Макс. перегрузка: {0:F1} G  |  {1}", session.PlayerMaxG, session.Title == null ? "" : session.Title);
            // Погода — из файла сценария (в повторе её нет). Строка добавляется
            // последней: остальные три строки сводки — по вылету, эта — по миссии.
            sb.Append("\r\n");
            sb.Append(WeatherText.SummaryLine(session));
            lblSummary.Text = sb.ToString();
        }

        private int CountLosses()
        {
            if (session == null || session.Events == null) return 0;
            int n = 0;
            foreach (TacticalEvent ev in session.Events)
            {
                // Потеря борта определяется по факту из движка, а не по словам в
                // заголовке. Проверка подстроки «сбит»/«потер» не считала ни
                // «Катапультирование» (Kind EJECT), ни «Столкновение с рельефом»
                // (Kind CFIT): сводка показывала «потерь: 0» там, где борт потерян.
                // Потеря союзника приходит как KIA с важностью WARNING — это не
                // ошибка пилота и в потери своего борта не входит.
                string kind = ev.Kind == null ? "" : ev.Kind.ToUpperInvariant();
                string sev = ev.Severity == null ? "" : ev.Severity.ToUpperInvariant();
                if (sev != "CRITICAL") continue;
                if (kind == "KIA" || kind == "CFIT" || kind == "EJECT") n++;
            }
            return n;
        }

        private void UpdateCoachIntro()
        {
            if (session == null)
            {
                // Не переписываем интро другой формулировкой: пустых подсказок
                // «загрузите вылет» в окне должно быть по одной на место.
                txtCoachAdvice.Text = CoachIntroText;
                return;
            }
            txtCoachAdvice.Text = string.Format("Вылет: {0}\r\nВыберите событие в хронологии — карта перейдёт к этому моменту боя.",
                session.Title == null ? "без названия" : session.Title);
        }

        // ------------------------------------------------------------- кадр
        private void UpdateFrame()
        {
            if (session == null) return;

            lblTimeHud.Text = string.Format("{0} / {1}", FormatSec(currentTime), FormatSec(session.Duration));

            DebriefEntity tracked = null;
            if (!string.IsNullOrEmpty(radarMap.followEntityId)) tracked = FindEntity(radarMap.followEntityId);
            else if (radarMap.followPlayer) tracked = FindPlayerEntity();

            // Телеметрия не должна требовать ручного включения «Следить»: ApplySession
            // сбрасывает и цель, и флаг слежения, поэтому после загрузки повтора панель
            // навсегда показывала «Загрузите вылет для просмотра телеметрии...».
            // По умолчанию показываем телеметрию борта игрока (камеру это не двигает:
            // она следует только при включённом followPlayer).
            if (tracked == null) tracked = FindPlayerEntity();

            // Сначала прочерк, затем фактические числа: если борта нет в сессии или
            // для кадра нет отсчёта, HUD показывает «нет данных», а не цифры с
            // предыдущего кадра или чужого вылета.
            lblTelemetryHud.Text = TelemetryEmptyText;

            if (tracked != null)
            {
                DebriefSample st = tracked.GetStateAt(currentTime);
                if (st != null)
                {
                    bool followCam3D = follow3DCam && is3DMode && !string.IsNullOrEmpty(radarMap.followEntityId);
                    if (radarMap.followPlayer || followCam3D)
                    {
                        radarMap.camCenterX = st.X;
                        radarMap.camCenterY = st.Y;
                    }
                    if (followCam3D)
                    {
                        double tgtAlt = st.Alt;
                        if (tracked.Type == "Ground") tgtAlt = Math.Max(st.Alt, session.GetGroundAltitudeAt(st.X, st.Y));
                        if (!chaseAltInit) { chaseAltInit = true; chaseAltM = tgtAlt; chaseHdg = st.Heading; }
                        chaseAltM += (tgtAlt - chaseAltM) * 0.18;
                        double dh = ((st.Heading - chaseHdg + 540.0) % 360.0) - 180.0;
                        chaseHdg = (chaseHdg + dh * 0.07 + 360.0) % 360.0;
                        radarMap.camYawDeg = (chaseHdg + chaseYawOffset + 360.0) % 360.0;
                    }
                    // Перегрузки в DebriefSample нет вовсе (поля G не существует), поэтому
                    // прежний литерал 0.0 печатал «G 0.0» на любом кадре — то есть врал.
                    // Вместо выдуманной величины показываем курс, а скорость — в км/ч,
                    // как во всём остальном разборе.
                    lblTelemetryHud.Text = string.Format("{0}\r\nВЫС {1:F0} м  |  СКОР {2:F0} км/ч\r\nКУРС {3:F0}°  |  {4}",
                        tracked.Name == null ? tracked.Id : tracked.Name, st.Alt, st.Speed * 3.6, st.Heading, tracked.Coalition == null ? "" : tracked.Coalition);
                }
            }

            RefreshViews();
            if (timelineBar != null) timelineBar.InvalidateVisual();
        }

        private DebriefEntity FindEntity(string id)
        {
            if (session == null || session.Entities == null) return null;
            foreach (DebriefEntity ent in session.Entities)
            {
                if (ent.Id == id) return ent;
            }
            return null;
        }

        private DebriefEntity FindPlayerEntity()
        {
            if (session == null || session.Entities == null) return null;
            foreach (DebriefEntity ent in session.Entities)
            {
                if (ent.IsPlayer) return ent;
            }
            return null;
        }

        private string FormatSec(double sec)
        {
            int total = (int)Math.Max(0.0, sec);
            return string.Format("{0:00}:{1:00}", total / 60, total % 60);
        }

        // ------------------------------------------------------------- загрузка
        private void RefreshReplayList()
        {
            List<string> found = DebriefEngine.FindAvailableReplays();
            replayFiles = found == null ? new List<string>() : found;

            List<string> items = new List<string>();
            foreach (string f in replayFiles) items.Add(ReplayCaption(f));
            if (items.Count == 0) items.Add("(повторов не найдено)");
            cmbReplays.SetItems(items, 0);

            if (replayFiles.Count > 0 && autoLoadReplay)
            {
                // Разбор нативного .vtr — это мегабайты и запись <повтор>.debug.txt:
                // синхронный вызов из конструктора держал окно до первой отрисовки.
                // Откладываем на фон очереди Dispatcher и пишем строку состояния,
                // чтобы пустой кадр не выглядел зависанием (курсор «ждущий» не
                // перерисовывается, пока поток занят).
                QueueReplayLoad();
            }
            else
            {
                // Список пуст (например, повторы удалены кнопкой очистки): держать
                // на экране разбор файла, которого больше нет на диске, нельзя.
                ApplySession(null);
                RefreshViews();
            }
        }

        // Загрузка повтора откладывается на DispatcherPriority.Background: сначала
        // окно отрисовывается, потом идёт тяжёлый разбор. Повторные нажатия в списке
        // не копят загрузки — выполняется одна, с актуальным выбранным индексом.
        private void QueueReplayLoad()
        {
            if (loadQueued || windowClosed) return;
            loadQueued = true;
            lblTelemetryHud.Text = "Телеметрия: загрузка повтора…";
            Dispatcher.BeginInvoke(DispatcherPriority.Background, (Action)delegate
            {
                loadQueued = false;
                if (windowClosed) return;
                LoadSelectedReplay();
            });
        }

        // Имя повтора в списке: дата вылета + имя файла. Раньше в списке был
        // только `replay.vtr`, и по нему нельзя было понять, где какой вылет.
        private static string ReplayCaption(string path)
        {
            string name = System.IO.Path.GetFileName(path);
            // Штатные повторы VTOL VR лежат как <папка>\replay.vtr, поэтому одного имени
            // файла мало: в списке получалось семь одинаковых строк «replay.vtr».
            if (string.Equals(name, "replay.vtr", StringComparison.OrdinalIgnoreCase))
            {
                string folder = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(path));
                if (!string.IsNullOrEmpty(folder)) name = folder + "\\" + name;
            }
            try
            {
                DateTime when = System.IO.File.GetLastWriteTime(path);
                if (when.Year > 1990) return when.ToString("dd.MM.yyyy HH:mm", System.Globalization.CultureInfo.InvariantCulture) + "   ·   " + name;
            }
            catch { }
            return name;
        }

        private void OnReplaysChanged(object sender, EventArgs e)
        {
            // Смена повтора в списке — тоже разбор мегабайт: ставим в фон очереди,
            // а не замораживаем окно прямо в обработчике выбора.
            QueueReplayLoad();
        }

        private void BtnBrowseFile_Click(object sender, EventArgs e)
        {
            OpenFileDialog ofd = new OpenFileDialog();
            ofd.Title = "Выберите повтор";
            ofd.Filter = "Повторы (*.vtolrep;*.vtr;*.acmi)|*.vtolrep;*.vtr;*.acmi|Все файлы (*.*)|*.*";
            string dir = DebriefEngine.GetReplaysDir();
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) ofd.InitialDirectory = dir;
            if (ofd.ShowDialog(this) != true) return;

            int idx = replayFiles.IndexOf(ofd.FileName);
            if (idx < 0)
            {
                replayFiles.Insert(0, ofd.FileName);
                List<string> items = new List<string>();
                foreach (string f in replayFiles) items.Add(ReplayCaption(f));
                cmbReplays.SetItems(items, 0);
                QueueReplayLoad();
            }
            else
            {
                cmbReplays.SelectedIndex = idx;
                QueueReplayLoad();
            }
        }

        private void LoadSelectedReplay()
        {
            if (replayFiles == null || replayFiles.Count == 0) return;
            int idx = cmbReplays.SelectedIndex;
            if (idx < 0 || idx >= replayFiles.Count) return;

            string path = replayFiles[idx];
            try
            {
                Mouse.OverrideCursor = Cursors.Wait;
                DebriefSession loaded = DebriefEngine.LoadSession(path, SettingsManager.Get("LastPilotNick", ""));
                ApplySession(loaded);
            }
            catch (Exception ex)
            {
                AppLogger.Error("debrief", "LoadSelectedReplay", ex);
                Warn("Не удалось загрузить повтор: " + ex.Message, "Ошибка");
            }
            finally
            {
                Mouse.OverrideCursor = null;
            }
        }

        // Публичная загрузка для пробы: путь известен заранее и не зависит от
        // того, что лежит в папке Replays у пользователя.
        public void ProbeLoadLive(string path, string pilot)
        {
            try
            {
                DebriefSession loaded = DebriefEngine.LoadSession(path, pilot);
                ApplySession(loaded);
                if (session != null && session.Duration > 0.1) SeekTo(session.Duration * 0.5);
            }
            catch (Exception ex)
            {
                AppLogger.Error("debrief", "ProbeLoadLive", ex);
            }
        }

        private void ApplySession(DebriefSession loaded)
        {
            if (applyingSession) return;
            applyingSession = true;
            try
            {
                if (session != null && session.TerrainBitmap != null)
                {
                    try { session.TerrainBitmap.Dispose(); } catch { }
                    session.TerrainBitmap = null;
                }

                session = loaded;
                currentTime = 0.0;

                if (radarMap != null) radarMap.ResetFrameState();
                if (radar3D != null) radar3D.StopJamContinuous();

                radarMap.followEntityId = "";
                radarMap.followPlayer = false;
                radarMap.isPlaying = false;
                if (chkFollowPlayer.IsChecked == true) chkFollowPlayer.IsChecked = false;

                if (session == null)
                {
                    // Полный сброс: после удаления повторов вылета больше нет на
                    // диске, а его события, пуски и цифры сводки остались бы на
                    // экране — по ним можно было бы щёлкать, как по живым.
                    lblTelemetryHud.Text = TelemetryEmptyText;
                    lstMistakes.ItemsSource = null;
                    lstLaunches.ItemsSource = null;
                    txtDebrief.Text = DebriefEmptyText;
                    txtCoachAdvice.Text = CoachIntroText;
                    UpdateSummary();
                    RefreshViews();
                    return;
                }

                launchList = new List<DebriefLaunch>(session.Launches == null ? new List<DebriefLaunch>() : session.Launches);

                // Список целей для «Следить:» — только воздушные борта.
                List<string> targets = new List<string>();
                targets.Add("Мой борт (авто)");
                if (session.Entities != null)
                {
                    foreach (DebriefEntity ent in session.Entities)
                    {
                        if (ent.Type == null) continue;
                        if (ent.Type.IndexOf("Air", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        targets.Add(string.Format("{0} [{1}]", ent.Name == null ? ent.Id : ent.Name, ent.Id));
                    }
                }
                cmbFollowTarget.SetItems(targets, 0);

                FitCameraToBattle();

                debriefReportText = DebriefReport.BuildText(session);
                txtDebrief.Text = debriefReportText;

                SetEventFilter(eventFilter);
                RefreshLaunchList();
                SetLaunchesMode(false);
                SetDebriefMode(debriefMode);
                UpdateSummary();
                UpdateCoachIntro();
                UpdateFrame();
            }
            finally
            {
                applyingSession = false;
            }
        }

        private string debriefReportText = "";

        // ------------------------------------------------------------- дамп
        private void BtnInspector_Click(object sender, EventArgs e)
        {
            if (session == null)
            {
                Warn("Сначала загрузите вылет.", "Нет данных");
                return;
            }
            try
            {
                string dump = DebriefEngine.BuildDebugReport(session);
                DumpWindow win = new DumpWindow("Инспектор данных повтора — " + (session.Title == null ? "без названия" : session.Title), dump);
                win.Owner = this;
                win.Show();
            }
            catch (Exception ex)
            {
                AppLogger.Error("debrief", "BtnInspector_Click", ex);
                Warn("Не удалось построить дамп: " + ex.Message, "Ошибка");
            }
        }

        private void BtnCleanOld_Click(object sender, EventArgs e)
        {
            // Кнопка удаляет файлы без корзины — поэтому спрашиваем подтверждение.
            // Прежняя подпись обещала отбор «старых/дублирующих», а удалялось всё
            // содержимое папки: честнее назвать действие тем, что оно делает.
            if (!AskYesNo("Удалить ВСЕ свои повторы из папки Replays? Файлы удаляются без корзины.",
                "Удаление повторов")) return;
            try
            {
                string dir = DebriefEngine.GetReplaysDir();
                int removed = 0;
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                {
                    foreach (string f in Directory.GetFiles(dir, "*.vtolrep"))
                    {
                        try
                        {
                            File.Delete(f);
                            // Рядом с повтором движок оставляет побочный дамп
                            // (<повтор>.debug.txt, пишется при каждом открытии):
                            // без этого после очистки оставался мусор — 13 дампов
                            // при 12 повторах.
                            File.Delete(f + ".debug.txt");
                            removed++;
                        }
                        catch { }
                    }
                }
                // Сначала подтверждение, потом обновление списка: загрузка повтора
                // отложена на фон очереди, а модальное окно «Удалено повторов: N»
                // на время показа откачивает очередь Dispatcher — иначе разбор
                // начинался бы под открытым диалогом.
                Say(string.Format("Удалено повторов: {0}", removed), "Удаление повторов", true);
                RefreshReplayList();
            }
            catch (Exception ex)
            {
                AppLogger.Error("debrief", "BtnCleanOld_Click", ex);
                Warn("Ошибка удаления повторов: " + ex.Message, "Ошибка");
            }
        }

        private FlightLogbookWindow openLogbook = null;

        private void BtnLogbook_Click(object sender, EventArgs e)
        {
            if (openLogbook != null)
            {
                openLogbook.Activate();
                return;
            }
            FlightLogbookWindow win = new FlightLogbookWindow();
            openLogbook = win;
            win.Closed += delegate { openLogbook = null; };
            win.Owner = this;
            win.Show();
        }

        // ------------------------------------------------------------- горячие клавиши
        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            if (session == null)
            {
                base.OnPreviewKeyDown(e);
                return;
            }
            // Поля ввода забирают клавиши себе: иначе Пробел в тексте разбора
            // ставил бы паузу, а стрелки — перематывали вылет (в WinForms это
            // делал ActiveControl).
            if (FocusInTextInput())
            {
                base.OnPreviewKeyDown(e);
                return;
            }

            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
            switch (e.Key)
            {
                case Key.Space:
                    TogglePlay();
                    e.Handled = true;
                    return;
                case Key.Left:
                    SeekTo(currentTime - (shift ? 5.0 : 1.0));
                    e.Handled = true;
                    return;
                case Key.Right:
                    SeekTo(currentTime + (shift ? 5.0 : 1.0));
                    e.Handled = true;
                    return;
                case Key.Home:
                    SeekTo(0.0);
                    e.Handled = true;
                    return;
                case Key.End:
                    SeekTo(session.Duration);
                    e.Handled = true;
                    return;
                case Key.Escape:
                    SetRulerMode(false);
                    e.Handled = true;
                    return;
                case Key.N:
                    JumpToEvent(shift ? -1 : 1);
                    e.Handled = true;
                    return;
            }
            base.OnPreviewKeyDown(e);
        }

        private bool FocusInTextInput()
        {
            DependencyObject cur = Keyboard.FocusedElement as DependencyObject;
            while (cur != null)
            {
                if (cur is TextBox) return true;
                if (cur is UiDropDown) return true;
                FrameworkElement fe = cur as FrameworkElement;
                DependencyObject parent = null;
                if (fe != null && fe.Parent != null) parent = fe.Parent;
                else if (fe != null && fe.TemplatedParent != null) parent = fe.TemplatedParent;
                cur = parent;
            }
            return false;
        }

        // ------------------------------------------------------------- профилировщик
        private void PerfRecordTick(double ms)
        {
            perfTicks++;
            perfTickSumMs += ms;
            if (ms > perfTickMaxMs) perfTickMaxMs = ms;
        }

        private void PerfFlushIfDue()
        {
            if (perfFlushSw.Elapsed.TotalSeconds < 1.0) return;
            perfFlushSw.Restart();
            PerfFlush();
        }

        private void PerfFlush()
        {
            if (string.IsNullOrEmpty(perfTestLogPath)) return;
            double tickAvg = perfTicks > 0 ? perfTickSumMs / perfTicks : 0.0;
            // Метрики отрисовки считаем по счётчику кадров карты: в WPF отдельного
            // таймера отрисовки нет, поэтому время кадра даёт сам рендер.
            if (radarMap != null && radarMap.RenderCount != perfRenderBase)
            {
                perfRenderTotal += radarMap.RenderCount - perfRenderBase;
                perfRenderBase = radarMap.RenderCount;
            }
            string line = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0:HH:mm:ss.fff} | ppm={1:F5} | renders={2} | tick_avg={3:F2} tick_max={4:F2} | ev={5} | t={6:F0}s",
                DateTime.Now, radarMap == null ? 0.0 : radarMap.pixelsPerMeter, perfRenderTotal, tickAvg, perfTickMaxMs,
                session == null || session.Events == null ? 0 : session.Events.Count, currentTime);
            try { File.AppendAllText(perfTestLogPath, line + Environment.NewLine, Encoding.UTF8); } catch { }
            perfTicks = 0;
            perfTickSumMs = 0.0;
            perfTickMaxMs = 0.0;
        }

        private void DrivePerfTest()
        {
            if (perfTestStartUtc == DateTime.MinValue)
            {
                perfTestStartUtc = DateTime.UtcNow;
                perfTestLogPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "perf2d.log");
                try
                {
                    File.AppendAllText(perfTestLogPath,
                        string.Format("=== perf-test {0:yyyy-MM-dd HH:mm:ss} ===" + Environment.NewLine, DateTime.Now), Encoding.UTF8);
                }
                catch { }
            }

            // Сценарий: прогон по времени вперёд с шагом, затем смена ракурса.
            if (session != null)
            {
                if (!isPlaying) SetPlaying(true);
                if (currentTime >= session.Duration)
                {
                    currentTime = 0.0;
                    radarMap.camYawDeg = (radarMap.camYawDeg + 45.0) % 360.0;
                }
            }

            if ((DateTime.UtcNow - perfTestStartUtc).TotalSeconds > 30.0)
            {
                PerfFlush();
                PerfTestActive = false;
                if (playTimer != null) playTimer.Stop();
                Application.Current.Shutdown();
            }
        }

        // ------------------------------------------------------------- окно дампа
        private sealed class DumpWindow : ChromeWindow
        {
            public DumpWindow(string title, string dump)
            {
                Title = title;
                Caption = "ИНСПЕКТОР ДАННЫХ";
                Width = 880;
                Height = 620;
                MinWidth = 640;
                MinHeight = 400;
                ShowMaximize = true;
                ResizeMode = ResizeMode.CanResize;
                Backdrop = BackdropMode.Flat;
                WindowStartupLocation = WindowStartupLocation.CenterOwner;
                Background = UiTheme.BgBaseBrush;

                DockPanel dp = new DockPanel();
                dp.Margin = new Thickness(12.0);

                GlowButton copy = MakeButton("📋 Скопировать дамп в буфер обмена", BtnKind.Ghost, UiTheme.Cyan, 290.0, 28.0);
                copy.Name = "btnCopyDump";
                copy.HorizontalAlignment = HorizontalAlignment.Left;
                copy.VerticalAlignment = VerticalAlignment.Top;
                copy.Margin = new Thickness(0.0, 0.0, 0.0, 8.0);
                copy.Click += delegate
                {
                    try { System.Windows.Clipboard.SetText(dump == null ? "" : dump); }
                    catch (Exception ex) { AppLogger.Error("debrief", "copy dump", ex); }
                };
                DockPanel.SetDock(copy, Dock.Top);
                dp.Children.Add(copy);

                UiTextArea area = new UiTextArea();
                area.Name = "txtDump";
                area.Text = dump == null ? "" : dump;
                dp.Children.Add(area);

                Content = dp;
            }
        }
    }
}
