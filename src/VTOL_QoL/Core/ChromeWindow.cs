using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Runtime.InteropServices;
using System.Windows.Shell;

namespace VtolQol.Ui
{
    // =====================================================================
    // === СВОЯ ШАПКА ОКНА НА WPF (без рамки Windows) =======================
    // =====================================================================
    // Замена Chrome.Attach / ResizeHook из WinForms-темы. Там перетаскивание и
    // изменение размера делались вручную (ReleaseCapture + WM_NCHITTEST).
    // В WPF это делает WindowChrome: CaptionHeight задаёт полосу перетаскивания
    // (заодно работает двойной клик на разворот), ResizeBorderThickness — края.
    // Никакого P/Invoke не нужно.
    //
    // Особенность, которую нельзя потерять: у окна остаётся НАСТОЯЩИЙ Title.
    // По нему ищет окно второй экземпляр программы (FindWindow в AppBootstrap),
    // поэтому подпись в шапке — отдельное свойство Caption, а не Title = "".
    // В WinForms-теме заголовок стирался (f.Text = ""), из-за чего поиск окна
    // работал только по совпадению.
    public class ChromeWindow : Window
    {
        public static readonly DependencyProperty CaptionProperty =
            DependencyProperty.Register("Caption", typeof(string), typeof(ChromeWindow),
                new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty ShowMinimizeProperty =
            DependencyProperty.Register("ShowMinimize", typeof(bool), typeof(ChromeWindow),
                new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty ShowMaximizeProperty =
            DependencyProperty.Register("ShowMaximize", typeof(bool), typeof(ChromeWindow),
                new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty ShowHudFrameProperty =
            DependencyProperty.Register("ShowHudFrame", typeof(bool), typeof(ChromeWindow),
                new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty BackdropProperty =
            DependencyProperty.Register("Backdrop", typeof(BackdropMode), typeof(ChromeWindow),
                new FrameworkPropertyMetadata(BackdropMode.Gradient, FrameworkPropertyMetadataOptions.AffectsRender));

        public ChromeWindow()
        {
            WindowStyle = WindowStyle.None;

            // Кисти темы для шаблонов (DynamicResource Theme...) кладём в ресурсы
            // ЭТОГО окна. В Application.Resources нельзя: WPF замораживает любой
            // Freezable из словаря ресурсов приложения, а замороженную кисть
            // нельзя перекрасить — из-за этого смена палитры раньше падала с
            // InvalidOperationException и окно оставалось в старых цветах.
            // Ресурсы окна не замораживаются, поэтому кисти остаются живыми и
            // перекрашиваются на лету.
            UiTheme.InstallResources(Resources);

            // Шаблон окна (шапка с кнопками «—/□/✕», фон, рамка) лежит в
            // UiStyles.xaml под ключом ChromeWindowStyle. Назначить его ЗДЕСЬ
            // обязательно: неявный стиль WPF ищет по точному типу экземпляра,
            // а окна проекта — наследники ChromeWindow (SettingsWindow и т.д.),
            // поэтому без явного присваивания шаблон не применяется вообще и
            // окно остаётся пустой рамкой без кнопок.
            Style chromeStyle = TryFindResource("ChromeWindowStyle") as Style;
            if (chromeStyle != null) Style = chromeStyle;
            AllowsTransparency = false;
            Background = UiTheme.BgBaseBrush;
            UseLayoutRounding = true;

            WindowChrome.SetWindowChrome(this, new WindowChrome
            {
                CaptionHeight = UiTheme.ChromeHeight,
                ResizeBorderThickness = new Thickness(8),
                GlassFrameThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0),
                UseAeroCaptionButtons = false
            });

            // Кнопка «развернуть» нужна только там, где окно реально тянется.
            ResizeMode = ResizeMode.CanResize;

            // Появление окна: 160 мс проявления + лёгкий подъём. Без анимации
            // окна «щёлкали» мгновенно, и интерфейс читался как резкий.
            // Прозрачность анимируем только при AllowsTransparency = false через
            // Opacity самого окна — это работает и для нашего WindowChrome.
            Opacity = 0.0;
            Loaded += OnChromeLoaded;

            // Окно без рамки Windows (WindowStyle=None) при развороте занимает
            // ВЕСЬ экран, включая область панели задач, — низ окна уезжает под
            // панель. WM_GETMINMAXINFO ограничивает максимальный размер рабочей
            // областью монитора.
            SourceInitialized += OnChromeSourceInitialized;
        }

        private void OnChromeLoaded(object sender, RoutedEventArgs e)
        {
            Loaded -= OnChromeLoaded;
            DoubleAnimation fade = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(160));
            fade.EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut };
            BeginAnimation(OpacityProperty, fade);
        }

        // -----------------------------------------------------------------
        // Разворот не должен уезжать под панель задач. У окна без рамки
        // (WindowStyle=None) максимизация занимает ВЕСЬ экран, включая полосу
        // панели задач, и низ окна становится недоступен. Ловим
        // WM_GETMINMAXINFO и ограничиваем максимальный размер рабочей областью.
        // -----------------------------------------------------------------
        private const int WM_GETMINMAXINFO = 0x0024;
        private const uint MONITOR_DEFAULTTONEAREST = 2;

        [StructLayout(LayoutKind.Sequential)]
        private struct NATIVE_RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITOR_INFO
        {
            public int cbSize;
            public NATIVE_RECT rcMonitor;
            public NATIVE_RECT rcWork;
            public int dwFlags;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

        [DllImport("user32.dll")]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITOR_INFO info);

        [StructLayout(LayoutKind.Sequential)]
        private struct MINMAX_POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MINMAX_INFO
        {
            public MINMAX_POINT ptReserved;
            public MINMAX_POINT ptMaxSize;
            public MINMAX_POINT ptMaxPosition;
            public MINMAX_POINT ptMinTrackSize;
            public MINMAX_POINT ptMaxTrackSize;
        }

        private IntPtr OnMinMaxInfo(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg != WM_GETMINMAXINFO) return IntPtr.Zero;
            try
            {
                // Рабочая область ТОГО монитора, на котором стоит окно (а не
                // первичного, как даёт SystemParameters.WorkArea).
                IntPtr mon = IntPtr.Zero;
                bool fromMonitor = false;
                int posX = 0, posY = 0, sizeX = 0, sizeY = 0;
                if (hwnd != IntPtr.Zero)
                {
                    mon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
                }
                if (mon != IntPtr.Zero)
                {
                    MONITOR_INFO mi = new MONITOR_INFO();
                    mi.cbSize = Marshal.SizeOf(typeof(MONITOR_INFO));
                    if (GetMonitorInfo(mon, ref mi))
                    {
                        // GetMonitorInfo отдаёт физические пиксели, поэтому
                        // пересчёт DIP→пиксель здесь не нужен.
                        //
                        // ВАЖНО: ptMaxPosition — это СМЕЩЕНИЕ рабочей области
                        // ОТНОСИТЕЛЬНО монитора, а НЕ абсолютная экранная
                        // координата. Раньше сюда писался абсолютный rcWork.Left
                        // (на втором мониторе = 1920): система трактовала его
                        // как «отступ от начала монитора», и окно уезжало на
                        // 1920+1920=3840 — за край виртуального экрана, то есть
                        // визуально «пропадало». Подтверждено Win32-пробой.
                        posX = mi.rcWork.Left - mi.rcMonitor.Left;
                        posY = mi.rcWork.Top - mi.rcMonitor.Top;
                        sizeX = mi.rcWork.Right - mi.rcWork.Left;
                        sizeY = mi.rcWork.Bottom - mi.rcWork.Top;
                        fromMonitor = sizeX > 0 && sizeY > 0;
                    }
                }

                if (!fromMonitor)
                {
                    // Запасной путь (окно ещё без HWND): как раньше — рабочая
                    // область первичного монитора с пересчётом DIP→пиксель.
                    // WorkArea.Left/Top здесь уже относительны (от начала
                    // первичного экрана), поэтому это корректный ptMaxPosition.
                    Rect work = SystemParameters.WorkArea;
                    double k = 1.0;
                    PresentationSource src = PresentationSource.FromVisual(this);
                    if (src != null && src.CompositionTarget != null) k = src.CompositionTarget.TransformToDevice.M11;
                    posX = (int)Math.Round(work.Left * k);
                    posY = (int)Math.Round(work.Top * k);
                    sizeX = (int)Math.Round(work.Width * k);
                    sizeY = (int)Math.Round(work.Height * k);
                }

                MINMAX_INFO mmi = (MINMAX_INFO)Marshal.PtrToStructure(lParam, typeof(MINMAX_INFO));
                mmi.ptMaxPosition.X = posX;
                mmi.ptMaxPosition.Y = posY;
                mmi.ptMaxSize.X = sizeX;
                mmi.ptMaxSize.Y = sizeY;
                mmi.ptMaxTrackSize.X = sizeX;
                mmi.ptMaxTrackSize.Y = sizeY;
                Marshal.StructureToPtr(mmi, lParam, true);
                handled = true;
            }
            catch (Exception ex)
            {
                AppLogger.Error("UI", "WM_GETMINMAXINFO: не удалось ограничить разворот", ex);
            }
            return IntPtr.Zero;
        }

        private void OnChromeSourceInitialized(object sender, EventArgs e)
        {
            SourceInitialized -= OnChromeSourceInitialized;
            try
            {
                HwndSource source = PresentationSource.FromVisual(this) as HwndSource;
                if (source != null) source.AddHook(OnMinMaxInfo);
            }
            catch (Exception ex)
            {
                AppLogger.Error("UI", "не удалось подключить хук разворота", ex);
            }
        }

        public string Caption
        {
            get { return (string)GetValue(CaptionProperty); }
            set { SetValue(CaptionProperty, value); }
        }

        public bool ShowMinimize
        {
            get { return (bool)GetValue(ShowMinimizeProperty); }
            set { SetValue(ShowMinimizeProperty, value); }
        }

        public bool ShowMaximize
        {
            get { return (bool)GetValue(ShowMaximizeProperty); }
            set { SetValue(ShowMaximizeProperty, value); }
        }

        public bool ShowHudFrame
        {
            get { return (bool)GetValue(ShowHudFrameProperty); }
            set { SetValue(ShowHudFrameProperty, value); }
        }

        public BackdropMode Backdrop
        {
            get { return (BackdropMode)GetValue(BackdropProperty); }
            set { SetValue(BackdropProperty, value); }
        }

        public override void OnApplyTemplate()
        {
            base.OnApplyTemplate();

            if (string.IsNullOrEmpty(Title)) Title = Caption;

            GlowButton bMin = GetTemplateChild("PART_Minimize") as GlowButton;
            GlowButton bMax = GetTemplateChild("PART_Maximize") as GlowButton;
            GlowButton bClose = GetTemplateChild("PART_Close") as GlowButton;

            // Кнопки не «гасим», а прячем: приглушённая неактивная кнопка в
            // шапке читается как «кнопки нет» (жалоба после перехода на WPF).
            //
            // ВАЖНО: OnApplyTemplate вызывается заново при каждой смене шаблона
            // (смена палитры/стиля окна), поэтому подписка идёт через «снять и
            // навесить»: иначе на одно нажатие приходилось два-три обработчика
            // (окно закрывалось несколько раз, сворачивание удваивалось), а
            // StateChanged накапливал подписки на закрытых окнах.
            if (bMin != null)
            {
                bMin.Visibility = ShowMinimize ? Visibility.Visible : Visibility.Collapsed;
                bMin.Click -= OnMinimizeClick;
                bMin.Click += OnMinimizeClick;
            }
            if (bMax != null)
            {
                bMax.Visibility = ShowMaximize ? Visibility.Visible : Visibility.Collapsed;
                bMax.Click -= OnMaximizeClick;
                bMax.Click += OnMaximizeClick;
            }
            if (bClose != null)
            {
                // Закрытие — единственное действие, которое стоит помечать цветом:
                // красный акцент на наведении, чтобы кнопку было видно сразу.
                bClose.AccentColor = UiTheme.Danger;
                bClose.Click -= OnCloseClick;
                bClose.Click += OnCloseClick;
            }

            StateChanged -= OnChromeStateChanged;
            StateChanged += OnChromeStateChanged;
            RefreshMaxGlyph();
        }

        private void OnMinimizeClick(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        private void OnMaximizeClick(object sender, RoutedEventArgs e)
        {
            WindowState = (WindowState == WindowState.Maximized) ? WindowState.Normal : WindowState.Maximized;
        }

        private void OnCloseClick(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void OnChromeStateChanged(object sender, EventArgs e)
        {
            RefreshMaxGlyph();
        }

        // Кнопка разворота показывает состояние: «развернуть» ↔ «восстановить».
        private void RefreshMaxGlyph()
        {
            GlowButton bMax = GetTemplateChild("PART_Maximize") as GlowButton;
            if (bMax == null) return;
            bMax.VectorGlyph = (WindowState == WindowState.Maximized) ? GlyphKind.Minimize : GlyphKind.Expand;
        }
    }
}
