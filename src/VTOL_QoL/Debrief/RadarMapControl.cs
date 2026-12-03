using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;


namespace VtolQol.Ui
{
    // =========================================================================
    // === ТАКТИЧЕСКАЯ 2D-КАРТА БОЯ НА WPF (порт PnlRadar_Paint) ===============
    // =========================================================================
    // Перенос отрисовки тактического планшета из WinForms (DebriefRadarForm.PnlRadar_Paint,
    // ~1536 строк GDI+) на DrawingContext. Перенесено 1:1 по смыслу: те же слои, тот же
    // порядок, те же коэффициенты, те же условия отсечения.
    //
    // ПОЧЕМУ ОТДЕЛЬНЫЙ КОНТРОЛ, А НЕ ПРАВКА СТАРОЙ ФОРМЫ: миграция UI идёт шагами, и
    // каждый шаг обязан оставлять сборку зелёной. Пока DebriefRadarForm работает как
    // раньше (её Paint никто не трогал), новый контрол живёт рядом; когда WPF-окно
    // дебрифинга будет готово, старый Paint просто перестанет вызываться.
    //
    // ЧЕГО ЗДЕСЬ СОЗНАТЕЛЬНО НЕТ:
    //   • профилирование (--perf-test: PerfRecordPaint/PerfRecordTick) — это замеры
    //     WinForms-формы, к картинке отношения не имеют;
    //   • обработка мыши/клавиш и таймер перемотки — это дело окна-хозяина, контрол
    //     только рисует; само окно двигает camCenterX/currentTime и просит перерисовку;
    //   • принудительных InvalidateVisual по статическому событию «кто-нибудь обнови» —
    //     такого механизма нет намеренно: перерисовку заказывает хозяин окна, а смену
    //     палитры ловит сам контрол (см. конструктор).
    //
    // ЧТО ПРИШЛОСЬ ЗАМЕНИТЬ ПО ХОДУ ПЕРЕНОСА (и почему) — подробности у мест замены:
    //   SmoothingMode.AntiAlias        → включено в WPF всегда, отдельного флага нет;
    //   InterpolationMode.Bilinear     → RenderOptions.SetBitmapScalingMode(Linear);
    //   Graphics.MeasureString         → FormattedText.Width/Height (метрики чуть теснее);
    //   new Font("Consolas", N, style) → Typeface + размер в DIP (пункты × 4/3);
    //   Color.FromArgb(r,g,b)          → Color.FromArgb(255, r, g, b): в WPF перегрузки
    //                                    с тремя аргументами нет, а GDI+ в ней считал
    //                                    альфу равной 255 — здесь она выписана явно;
    //   Bitmap в DrawImage             → BitmapSource через Imaging (кэш на bitmap).
    public class RadarMapControl : FrameworkElement
    {
        // ---------------- источники данных ----------------------------------
        // Тот же приём, что в OpenGLRadarControl: контрол не владеет моделью, её держит
        // окно дебрифинга (оно же грузит повторы и двигает время).
        public Func<DebriefSession> GetSession;
        public Func<double> GetCurrentTime;

        // Сессия и время кадра. В старой форме это были поля, которые читались десятки
        // раз на кадр; здесь — свойства с ТЕМИ ЖЕ именами поверх делегатов, чтобы
        // перенесённое тело читалось построчно так же, как оригинал.
        private DebriefSession session { get { if (GetSession == null) return null; return GetSession(); } }
        private double currentTime { get { if (GetCurrentTime == null) return 0.0; return GetCurrentTime(); } }

        // ---------------- камера и переключатели слоёв -----------------------
        // Были приватными полями формы; здесь публичные, потому что их двигает
        // окно-хозяин (панорамирование мышью, зум колесом, чекбоксы слоёв).
        public double camCenterX = 0.0;
        public double camCenterY = 0.0;
        public double pixelsPerMeter = 0.0085;
        public bool is3DMode = false;
        public double camYawDeg = 35.0;
        public double camPitchDeg = 38.0;
        public bool showTerrain = true;
        public bool showBeams = true;
        // Пушечный огонь (пули/снаряды). Разбирается из .vtr. Включён по умолчанию
        // (решение пользователя 01.12): трассы короткие и рисуются только «живыми»
        // в текущий момент, поэтому карта от них не тонет, а бой читается лучше.
        public bool showTracers = true;
        public bool showAllies = true;
        public bool showHeatmap = false;
        // Погодный слой: метеоплашка в углу планшета и решётка стрелок ветра.
        // Погода берётся из файла сценария (DebriefSession.WeatherKnown), в самом
        // повторе её нет; если сценария не нашли — слой показывает «нет данных».
        public bool showWeather = true;
        public bool followPlayer = false;
        public string followEntityId = "";

        // Нужен блоку РЭБ: вспышка помех и звук срабатывают только при проигрывании.
        public bool isPlaying = false;

        // Фаза штриха лучей; её двигает таймер окна (−30 ед/с, как в оригинале).
        public float beamDashPhase = 0f;

        // ---------------- линейка ------------------------------------------
        // В GDI-версии это были PointF в координатах панели; здесь то же самое в DIP,
        // потому что 1 DIP = 1 px панели при штатном DPI.
        public bool rulerActive = false;
        public bool rulerHasA = false;
        public bool rulerHasB = false;
        public Point rulerA = new Point(0, 0);
        public Point rulerB = new Point(0, 0);

        // ---------------- карта активности (heatmap) ------------------------
        // Кэш ровно как в оригинале: пересчёт только когда данные помечены устаревшими
        // (хозяин ставит heatmapDirty = true при переключении слоя/смене повтора).
        public bool heatmapDirty = true;
        public HeatmapData heatmapData = null;

        // ---------------- состояние плашек и РЭБ между кадрами --------------
        // Гистерезис размещения HUD-плашек: ключ объекта → последнее смещение.
        private Dictionary<string, Point> smoothBadgeOffsets = new Dictionary<string, Point>();
        // Вспышка «электронная атака» и удержание цели направленного луча.
        private double lastJamSurgeTime = -99.0;
        private string lastJamBannerActor = "";
        private HashSet<string> triggeredJamEvents = new HashSet<string>();
        private Dictionary<string, string> dirJamLock = new Dictionary<string, string>();

        // Ошибку отрисовки пишем в лог ОДИН раз: в старом коде catch был пустым, и
        // сломанный кадр исчезал бесследно. Молчание при отладке дороже одной строки.
        private static bool radarErrorLogged = false;

        // Счётчик проходов отрисовки и последняя ошибка кадра. Нужны пробе --ui-probe:
        // контрол глушит исключение, чтобы не уронить UI-поток, но факт сбоя должен
        // быть виден снаружи — иначе «problems=0» ничего не доказывает.
        public int RenderCount = 0;
        public Exception LastRenderError = null;

        // Сколько отрезков трассеров ушло в геометрию последнего кадра. Как и
        // RenderCount, это доказательство для пробы: слой включён по умолчанию,
        // и если трассеры активны, а отрезков нет — значит, слой не работает.
        public int TracerStrokes = 0;

        // ---------------- шрифты -------------------------------------------
        // GDI+ Consolas <размер в пунктах> с начертанием; в WPF это пара «Typeface +
        // размер в DIP». Пункты пересчитаны по 1 pt = 4/3 DIP, как в UiTheme.
        //
        // ВАЖНО: статические поля инициализируются В ПОРЯДКЕ ОБЪЯВЛЕНИЯ. MonoFace
        // объявлен первым намеренно: он используется ниже (GroundFont), и если
        // перенести его вниз, поле получит null Typeface — проба --ui-probe
        // radarmap-live падала с ArgumentNullException на первом же юните.
        private static readonly Typeface MonoFace = UiTheme.MonoFace;
        private static readonly Typeface MonoBold = new Typeface(UiTheme.MonoFamily, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
        private static readonly Typeface MonoItalic = new Typeface(UiTheme.MonoFamily, FontStyles.Italic, FontWeights.Normal, FontStretches.Normal);
        private static readonly Typeface MonoBoldItalic = new Typeface(UiTheme.MonoFamily, FontStyles.Italic, FontWeights.Bold, FontStretches.Normal);

        // Аналог System.Drawing.Font: гарнитура + размер одной парой.
        private sealed class BadgeFont
        {
            public readonly Typeface Face;
            public readonly double Size;

            public BadgeFont(Typeface face, double size)
            {
                Face = face;
                Size = size;
            }
        }

        private static readonly BadgeFont PoiFont = new BadgeFont(MonoBold, 10.0);            // Consolas 7.5 Bold
        private static readonly BadgeFont AfFont = new BadgeFont(MonoBold, 8.8);              // 6.6 Bold
        private static readonly BadgeFont ExplosionFont = new BadgeFont(MonoBold, 8.5333);    // 6.4 Bold
        private static readonly BadgeFont FlareFont = new BadgeFont(MonoBold, 8.0);           // 6.0 Bold
        private static readonly BadgeFont BeamTagFont = new BadgeFont(MonoBold, 8.8);         // 6.6 Bold
        private static readonly BadgeFont AcFont = new BadgeFont(MonoBold, 10.4);             // 7.8 Bold
        private static readonly BadgeFont WpnFont = new BadgeFont(MonoItalic, 9.0667);        // 6.8 Italic
        private static readonly BadgeFont WpnBoldFont = new BadgeFont(MonoBoldItalic, 9.0667); // 6.8 Bold|Italic
        private static readonly BadgeFont JamTagFont = new BadgeFont(MonoBold, 9.0667);       // 6.8 Bold
        private static readonly BadgeFont GroundFont = new BadgeFont(MonoFace, 9.3333);       // 7.0 Regular
        private static readonly BadgeFont HudTitleFont = new BadgeFont(MonoBold, 10.6667);    // 8.0 Bold
        private static readonly BadgeFont HudBodyFont = new BadgeFont(MonoFace, 10.4);        // 7.8 Regular
        private static readonly BadgeFont EvFont = new BadgeFont(MonoBold, 10.6667);          // 8.0 Bold
        private static readonly BadgeFont JamBannerFont = new BadgeFont(MonoBold, 11.7333);   // 8.8 Bold
        private static readonly BadgeFont RulerFont = new BadgeFont(MonoBold, 11.3333);       // 8.5 Bold
        private static readonly BadgeFont NoCoordsFont = new BadgeFont(MonoBold, 14.0);       // 10.5 Bold

        // ---------------- кэш текстуры рельефа ------------------------------
        // Кисти тепловой карты. Раньше они создавались на КАЖДУЮ ячейку кадра: сетка 48x48 —
        // это до 2304 новых SolidColorBrush за кадр, то есть поток мусора для сборщика при
        // 60 fps. Шкала смысловая (литералы не из темы), поэтому заранее готовим 32 ступени;
        // шаг 1/31 по t на глаз неотличим от непрерывной шкалы.
        private const int HeatLevels = 32;
        private static readonly Brush[] HeatBrushes = BuildHeatBrushes();

        // System.Drawing.Bitmap нарисовать напрямую в DrawingContext нельзя, поэтому
        // конвертируем в BitmapSource. Делаем это ОДИН раз на bitmap: конвертация
        // занимает миллисекунды, а кадров в секунду 60.
        private BitmapSource terrainSource = null;
        private DebriefSession terrainSession = null;
        private System.Drawing.Bitmap terrainBitmapRef = null;

        // Кэш «морского» цвета сессии. Цвет воды берётся из палитры, которой
        // строилась подложка (DebriefSession.WaterColor): бесконечный океан за
        // краем тайла обязан совпадать с водой на самой карте, иначе по границе
        // высотной карты виден шов — именно он и выглядел «обрезанной картой».
        private DebriefSession oceanSession = null;
        private Brush oceanBrush = null;
        private Color oceanColor = Color.FromArgb(255, 10, 25, 40);

        // Строки метеоплашки пересобираются только при смене сессии: карта
        // перерисовывается каждый кадр, а тексты погоды не меняются.
        private DebriefSession weatherSession = null;
        private string[] weatherLines = null;

        // CreateBitmapSourceFromHBitmap создаёт копию пикселей, но GDI-описатель
        // остаётся наш — его обязательно освобождать, иначе утечка GDI-объектов.
        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);

        public RadarMapControl()
        {
            // Аналог g.InterpolationMode = InterpolationMode.Bilinear: в WPF это
            // BitmapScalingMode.Linear, и он ставится на элемент, а не на вызов.
            RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.Linear);
            // Строки «g.SmoothingMode = SmoothingMode.AntiAlias» здесь нет осознанно:
            // в WPF сглаживание включено всегда и выключателя не имеет.

            // Смена палитры должна перерисовывать карту: кисти меняют цвет сами, но
            // собранные в кадре перья/заливки заново не пересчитываются.
            UiTheme.PaletteChanged += HandlePaletteChanged;
            // Отписка обязательна: иначе смена палитры дёргала бы контрол закрытого окна.
            Unloaded += HandleUnloaded;
        }

        private void HandlePaletteChanged(object sender, EventArgs e)
        {
            InvalidateVisual();
        }

        private void HandleUnloaded(object sender, RoutedEventArgs e)
        {
            UiTheme.PaletteChanged -= HandlePaletteChanged;
            ReleaseTerrainSource();
        }

        // Сброс кэша карты активности и плашек при смене повтора: без этого новая
        // сессия показывала бы плашки и тепловую карту прошлого боя.
        public void ResetFrameState()
        {
            smoothBadgeOffsets.Clear();
            triggeredJamEvents.Clear();
            dirJamLock.Clear();
            lastJamSurgeTime = -99.0;
            lastJamBannerActor = "";
            rulerHasA = false;
            rulerHasB = false;
            heatmapDirty = true;
            heatmapData = null;
            // Снимок рельефа держит ссылку на bitmap прошлой сессии. Окно при загрузке
            // нового вылета освобождает старый TerrainBitmap, поэтому кэш надо сбросить
            // здесь же: иначе он копил бы снимок 1024x1024 и мог показать освобождённый bitmap.
            ReleaseTerrainSource();
        }

        // Старая форма звала это перед перемоткой: сброс «уже прозвучавших» событий
        // РЭБ, чтобы звук и баннер сработали заново.
        public void ResetJamEvents()
        {
            triggeredJamEvents.Clear();
            dirJamLock.Clear();
        }

        // Порт FitCameraToBattle из старой формы: подгоняет камеру под границы боя.
        // Нужен и окну-хозяину (кнопка «весь бой»), и пробе — иначе живой кадр
        // рисовался бы с масштабом по умолчанию и ничего не было бы видно.
        public void FitCameraToBattle()
        {
            DebriefSession s = session;
            if (s == null) return;

            // Границы считаются «настоящими», только если хоть один объект их расширил.
            // У пустой сессии (и у файла без координат) там остаются sentinel-значения
            // MaxValue/MinValue: их «середина» равна 0,0, то есть камера уезжала за край
            // карты, и кнопка «🌐 Бой» показывала пустое место вместо карты.
            bool hasBounds = IsFinite(s.BoundsMinX) && IsFinite(s.BoundsMaxX) &&
                             IsFinite(s.BoundsMinY) && IsFinite(s.BoundsMaxY) &&
                             s.BoundsMinX <= s.BoundsMaxX && s.BoundsMinY <= s.BoundsMaxY;

            double centerX, centerY, spanX, spanY;
            if (hasBounds)
            {
                centerX = (s.BoundsMinX + s.BoundsMaxX) * 0.5;
                centerY = (s.BoundsMinY + s.BoundsMaxY) * 0.5;
                // Вырожденный размах (борт один, трек из одной точки) дал бы нулевой
                // знаменатель масштаба — ниже он поднимается до 15000 м минимумом.
                spanX = s.BoundsMaxX - s.BoundsMinX;
                spanY = s.BoundsMaxY - s.BoundsMinY;
            }
            else
            {
                // Подгоняем под тайл карты целиком: так пустая сессия всё равно показывает
                // рельеф/сетку в правильном месте, а не пустоту.
                bool hasMapTile = s.MapSizeMeters > 100.0 && IsFinite(s.MapMinX) && IsFinite(s.MapMinY);
                centerX = hasMapTile ? s.MapMinX + s.MapSizeMeters * 0.5 : 0.0;
                centerY = hasMapTile ? s.MapMinY + s.MapSizeMeters * 0.5 : 0.0;
                spanX = hasMapTile ? s.MapSizeMeters : 15000.0;
                spanY = spanX;
            }
            spanX = Math.Max(15000.0, spanX);
            spanY = Math.Max(15000.0, spanY);
            // Страховка от переполнения в крайних значениях: камера не должна получить NaN.
            camCenterX = IsFinite(centerX) ? centerX : 0.0;
            camCenterY = IsFinite(centerY) ? centerY : 0.0;
            double cw = ActualWidth > 10 ? ActualWidth : 810.0;
            double ch = ActualHeight > 10 ? ActualHeight : 565.0;
            double ppmX = (cw * 0.80) / spanX;
            double ppmY = (ch * 0.80) / spanY;
            pixelsPerMeter = Math.Max(0.00008, Math.Min(0.06, Math.Min(ppmX, ppmY)));
        }

        // Выбор борта кликом по карте. Окну нужен экранный примитив, а не
        // собственный дубликат проекции — иначе выбор разъедется с отрисовкой.
        // Берём ближайший борт в радиусе (DIP) и только из тех, кто есть в
        // списке «Следить»: список ведёт воздушные борта, и выбор на карте
        // не должен ему противоречить.
        public DebriefEntity PickFollowable(double sx, double sy, double radiusDip)
        {
            DebriefSession s = session;
            if (s == null || s.Entities == null) return null;
            // В 3D-режиме проекция другая (перспектива/наклон) — там выбор не делаем.
            if (is3DMode) return null;
            double w = ActualWidth;
            double h = ActualHeight;
            if (w < 4.0 || h < 4.0) return null;

            DebriefEntity best = null;
            double bestD2 = radiusDip * radiusDip;
            foreach (DebriefEntity ent in s.Entities)
            {
                if (ent == null || ent.Type == null) continue;
                if (ent.Type.IndexOf("Air", StringComparison.OrdinalIgnoreCase) < 0) continue;
                DebriefSample st = ent.GetStateAt(currentTime);
                if (st == null) continue;
                Point pt = WorldToScreen3D(st.X, st.Y, st.Alt, w, h);
                double dx = pt.X - sx;
                double dy = pt.Y - sy;
                double d2 = dx * dx + dy * dy;
                if (d2 <= bestD2)
                {
                    bestD2 = d2;
                    best = ent;
                }
            }
            return best;
        }

        // ---------------- кэш текстуры рельефа ------------------------------

        private void ReleaseTerrainSource()
        {
            terrainSource = null;
            terrainSession = null;
            terrainBitmapRef = null;
        }

        private BitmapSource GetTerrainSource(DebriefSession s)
        {
            if (s == null) return null;
            System.Drawing.Bitmap bmp = s.TerrainBitmap;
            if (bmp == null) return null;

            // Кэш валиден, пока это та же сессия и тот же самый bitmap: сессию могут
            // выгрузить и загрузить другую с тем же объектом Bitmap.
            if (terrainSource != null && ReferenceEquals(terrainSession, s) && ReferenceEquals(terrainBitmapRef, bmp))
                return terrainSource;

            ReleaseTerrainSource();
            try
            {
                IntPtr h = bmp.GetHbitmap();
                try
                {
                    BitmapSource src = Imaging.CreateBitmapSourceFromHBitmap(h, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    // Freeze обязателен: снимок создаётся в UI-потоке, но замороженный
                    // объект безопасно переиспользовать и в других потоках рендера.
                    src.Freeze();
                    terrainSource = src;
                    terrainSession = s;
                    terrainBitmapRef = bmp;
                }
                finally
                {
                    // Пиксели к этому моменту уже скопированы в BitmapSource, поэтому
                    // GDI-описатель можно освобождать сразу (иначе утечка).
                    DeleteObject(h);
                }
            }
            catch
            {
                // Битый или уже освобождённый bitmap — просто не рисуем подложку.
                ReleaseTerrainSource();
                return null;
            }
            return terrainSource;
        }

        // ---------------- океан за краем карты -------------------------------
        // В игре карта окружена водой: за краем heightmap ничего нет, кроме моря.
        // В дебрифинге там был просто фон панели, поэтому карта читалась как
        // вырезанный прямоугольник. Здесь вокруг тайла рисуется вода ТОГО ЖЕ
        // оттенка, что и собственное море подложки (DebriefSession.WaterColor).

        private Brush OceanBrushFor(DebriefSession s)
        {
            if (s == null) return UiTheme.BgDeepBrush;
            if (ReferenceEquals(oceanSession, s) && oceanBrush != null) return oceanBrush;
            oceanSession = s;
            System.Drawing.Color wc = s.WaterColor;
            oceanColor = Color.FromArgb(255, wc.R, wc.G, wc.B);
            oceanBrush = UiTheme.B(oceanColor);
            return oceanBrush;
        }

        private Color OceanColorFor(DebriefSession s)
        {
            OceanBrushFor(s);
            return oceanColor;
        }

        // Полотно воды на весь планшет. Заливка плоская намеренно: любая
        // «глубина»/градиент за краем тайла дала бы шов на стыке с водой самой
        // карты, а этого мы и убираем.
        private void DrawOcean(DrawingContext dc, double w, double h, DebriefSession s)
        {
            dc.DrawRectangle(OceanBrushFor(s), null, new Rect(0, 0, w, h));
        }

        // Мягкая кромка подложки: узкая полоса вдоль края тайла гасит резкую
        // границу «суша/вода». Ширина в экранных DIP, поэтому кромка выглядит
        // одинаково на любом зуме и не растягивается вместе с картой.
        private void FadeTerrainEdges(DrawingContext dc, Rect tile, Color water)
        {
            double w = ActualWidth;
            double h = ActualHeight;
            if (w < 10.0 || h < 10.0 || tile.Width < 6.0 || tile.Height < 6.0) return;
            double band = Math.Min(26.0, Math.Min(tile.Width, tile.Height) * 0.05);
            if (band < 1.5) return;

            Color outer = UiTheme.Alpha(water, 255);
            Color inner = UiTheme.Alpha(water, 0);
            // Полосы обрезаем по видимой области: при сильном зуме тайл бывает
            // размером в сотни тысяч пикселей, и полоса на всю его высоту — это
            // лишняя растянутая растеризация.
            double top = Math.Max(tile.Top, -band);
            double bottom = Math.Min(tile.Bottom, h + band);
            double left = Math.Max(tile.Left, -band);
            double right = Math.Min(tile.Right, w + band);

            // Полоса рисуется только если сам край тайла виден на экране: иначе
            // она легла бы на кромку панели и затемнила всё полотно.
            if (tile.Left > -band && tile.Left < w + band && bottom > top)
            {
                LinearGradientBrush g = new LinearGradientBrush(outer, inner, new Point(0.0, 0.0), new Point(1.0, 0.0));
                g.Freeze();
                dc.DrawRectangle(g, null, new Rect(tile.Left, top, band, bottom - top));
            }
            if (tile.Right > -band && tile.Right < w + band && bottom > top)
            {
                LinearGradientBrush g = new LinearGradientBrush(inner, outer, new Point(0.0, 0.0), new Point(1.0, 0.0));
                g.Freeze();
                dc.DrawRectangle(g, null, new Rect(tile.Right - band, top, band, bottom - top));
            }
            if (tile.Top > -band && tile.Top < h + band && right > left)
            {
                LinearGradientBrush g = new LinearGradientBrush(outer, inner, new Point(0.0, 0.0), new Point(0.0, 1.0));
                g.Freeze();
                dc.DrawRectangle(g, null, new Rect(left, tile.Top, right - left, band));
            }
            if (tile.Bottom > -band && tile.Bottom < h + band && right > left)
            {
                LinearGradientBrush g = new LinearGradientBrush(inner, outer, new Point(0.0, 0.0), new Point(0.0, 1.0));
                g.Freeze();
                dc.DrawRectangle(g, null, new Rect(left, tile.Bottom - band, right - left, band));
            }
        }

        // ---------------- погода на карте ------------------------------------

        // Строки плашки собирает WeatherText (один формат для карты, сводки и
        // отчёта). Здесь только кэш: карта перерисовывается каждый кадр, а погода
        // в кадре не меняется и меняется лишь при смене загруженного повтора.
        private void EnsureWeatherLines(DebriefSession s)
        {
            if (ReferenceEquals(weatherSession, s) && weatherLines != null) return;
            weatherSession = s;
            weatherLines = WeatherText.PlateLines(s);
        }

        // Место плашки в правом нижнем углу, над строкой подсказки о сетке.
        // Прямоугольник считается по фактической ширине текста, поэтому длинные
        // строки не обрезаются, а короткие не растягивают пустую рамку.
        private Rect WeatherPlateRect(double plateW, double plateH, double w, double h)
        {
            double x = Math.Max(8.0, w - 12.0 - plateW);
            double y = Math.Max(8.0, h - 26.0 - plateH);
            return new Rect(x, y, plateW, plateH);
        }

        private void DrawWeatherPlate(DrawingContext dc, double w, double h, double dpi)
        {
            if (!showWeather) return;
            DebriefSession s = session;
            EnsureWeatherLines(s);
            string[] lines = weatherLines;
            if (lines == null || lines.Length == 0) return;

            bool known = s != null && s.WeatherKnown;
            Color headCol = UiTheme.Alpha(known ? UiTheme.Cyan : UiTheme.TextMute, 235);
            FormattedText head = UiTheme.TextOf(lines[0], HudTitleFont.Face, HudTitleFont.Size, UiTheme.B(headCol), dpi);
            FormattedText[] body = new FormattedText[Math.Max(0, lines.Length - 1)];
            double textW = head.Width;
            double textH = head.Height;
            for (int i = 0; i < body.Length; i++)
            {
                body[i] = UiTheme.TextOf(lines[i + 1], HudBodyFont.Face, HudBodyFont.Size,
                    UiTheme.B(UiTheme.Alpha(UiTheme.TextDim, 225)), dpi);
                if (body[i].Width > textW) textW = body[i].Width;
                textH += body[i].Height + 1.0;
            }

            // Слева — роза ветров, справа — текст. Ширина плашки по фактической
            // ширине самого длинного текста (FormattedText меряет точнее, чем
            // оценка «символы × ширина знака»).
            double roseW = known ? 40.0 : 0.0;
            double plateW = Math.Min(340.0, textW + roseW + 22.0);
            double plateH = Math.Max(46.0, textH + 14.0);
            Rect plate = WeatherPlateRect(plateW, plateH, w, h);

            dc.DrawRectangle(UiTheme.B(UiTheme.Alpha(UiTheme.BgDeep, 205)), null, plate);
            Pen border = UiTheme.P(UiTheme.Alpha(known ? UiTheme.Cyan : UiTheme.Border, 95), 1.0);
            dc.DrawRectangle(null, border, plate);
            dc.DrawRectangle(UiTheme.B(UiTheme.Alpha(known ? UiTheme.Cyan : UiTheme.Border, 210)), null,
                new Rect(plate.X, plate.Y, 2.5, plate.Height));

            double textX = plate.X + 10.0 + roseW;
            dc.DrawText(head, new Point(textX, plate.Y + 6.0));
            double ty = plate.Y + 6.0 + head.Height + 1.0;
            for (int i = 0; i < body.Length; i++)
            {
                dc.DrawText(body[i], new Point(textX, ty));
                ty += body[i].Height + 1.0;
            }

            if (!known) return;

            // Роза ветров: окружность с отметкой севера, стрелка показывает КУДА
            // дует (метеорологическое направление — это ОТКУДА).
            double cx = plate.X + 10.0 + 15.0;
            double cy = plate.Y + plate.Height * 0.5;
            double r = 15.0;
            Pen rosePen = UiTheme.P(UiTheme.Alpha(UiTheme.Cyan, 120), 1.0);
            dc.DrawEllipse(null, rosePen, new Point(cx, cy), r, r);
            Pen tickPen = UiTheme.P(UiTheme.Alpha(UiTheme.Cyan, 90), 1.0);
            dc.DrawLine(tickPen, new Point(cx, cy - r), new Point(cx, cy - r + 4.0));
            dc.DrawLine(tickPen, new Point(cx + r - 4.0, cy), new Point(cx + r, cy));
            dc.DrawLine(tickPen, new Point(cx - r, cy), new Point(cx - r + 4.0, cy));
            dc.DrawLine(tickPen, new Point(cx, cy + r - 4.0), new Point(cx, cy + r));

            double downwind = (s.WindDirDeg + 180.0) * Math.PI / 180.0;
            double dx = Math.Sin(downwind);
            double dy = -Math.Cos(downwind);
            Point tip = new Point(cx + dx * (r - 2.0), cy + dy * (r - 2.0));
            Point tail = new Point(cx - dx * (r - 6.0), cy - dy * (r - 6.0));
            Pen windPen = UiTheme.P(UiTheme.Alpha(UiTheme.Cyan, 235), 1.6);
            dc.DrawLine(windPen, tail, tip);
            double wing = 5.0;
            dc.DrawLine(windPen, tip, new Point(tip.X - dx * wing - dy * wing, tip.Y - dy * wing + dx * wing));
            dc.DrawLine(windPen, tip, new Point(tip.X - dx * wing + dy * wing, tip.Y - dy * wing - dx * wing));
        }

        // Ветер на самой карте: решётка коротких стрелок в сторону сноса. Ветер
        // в сценарии один на всю карту, поэтому стрелки одинаковые — это схема
        // направления, а не «направление на глаз». Рисуется под символами.
        private void DrawWindField(DrawingContext dc, double w, double h, DebriefSession s)
        {
            if (!showWeather || s == null || !s.WeatherKnown) return;
            if (s.WindSpeedMs < 0.4) return;   // штиль: стрелок нет, чтобы не рябить

            if (is3DMode || pixelsPerMeter <= 0.0) return;
            // Шаг решётки в МЕТРАХ (степень двойки от километра): стрелки стоят на мировых
            // узлах и едут вместе с картой при сдвиге; раньше шаг был в пикселях экрана
            // и стрелки оставались на месте, пока двигалась карта под ними.
            double stepM = 1000.0 * Math.Pow(2.0, Math.Round(Math.Log(190.0 / pixelsPerMeter / 1000.0, 2.0)));
            double step = stepM * pixelsPerMeter;
            double len = 18.0 + Math.Min(16.0, s.WindSpeedMs * 2.0);
            double downwind = (s.WindDirDeg + 180.0) * Math.PI / 180.0;
            double dx = Math.Sin(downwind);
            double dy = -Math.Cos(downwind);
            Pen pen = UiTheme.P(UiTheme.Alpha(UiTheme.Cyan, 34), 1.0);
            double minWx = camCenterX - (w * 0.5) / pixelsPerMeter;
            double maxWy = camCenterY + (h * 0.5) / pixelsPerMeter;
            double firstWx = (Math.Floor(minWx / stepM) + 0.5) * stepM;
            double firstWy = (Math.Ceiling(maxWy / stepM) - 0.5) * stepM;
            double x0 = w * 0.5 + (firstWx - camCenterX) * pixelsPerMeter;
            double y0 = h * 0.5 - (firstWy - camCenterY) * pixelsPerMeter;
            for (double y = y0; y < h + step; y += step)
            {
                for (double x = x0; x < w + step; x += step)
                {
                    Point a = new Point(x - dx * len * 0.5, y - dy * len * 0.5);
                    Point b = new Point(x + dx * len * 0.5, y + dy * len * 0.5);
                    dc.DrawLine(pen, a, b);
                    double wing = 5.0;
                    dc.DrawLine(pen, b, new Point(b.X - dx * wing - dy * wing, b.Y - dy * wing + dx * wing));
                    dc.DrawLine(pen, b, new Point(b.X - dx * wing + dy * wing, b.Y - dy * wing - dx * wing));
                }
            }
        }

        // ---------------- геометрические хелперы ----------------------------

        // Аналог Graphics.FillPolygon/DrawPolygon/DrawLines: одна геометрия на вершины.
        // close = true — замкнутый контур (Fill/DrawPolygon), false — ломаная (DrawLines).
        private static Geometry PolyGeometry(Point[] pts, bool close)
        {
            if (pts == null || pts.Length == 0) return null;
            StreamGeometry geo = new StreamGeometry();
            using (StreamGeometryContext ctx = geo.Open())
            {
                ctx.BeginFigure(pts[0], close, close);
                for (int i = 1; i < pts.Length; i++)
                    ctx.LineTo(pts[i], true, false);
            }
            geo.Freeze();
            return geo;
        }

        // Аналог Graphics.DrawArc: углы в градусах, отсчёт от оси +X по часовой стрелке
        // в экранных координатах (Y вниз) — ровно та же система, что в GDI+.
        private static void DrawArc(DrawingContext dc, Pen pen, double cx, double cy, double r, double startDeg, double sweepDeg)
        {
            double a0 = startDeg * Math.PI / 180.0;
            double a1 = (startDeg + sweepDeg) * Math.PI / 180.0;
            Point p0 = new Point(cx + r * Math.Cos(a0), cy + r * Math.Sin(a0));
            Point p1 = new Point(cx + r * Math.Cos(a1), cy + r * Math.Sin(a1));
            StreamGeometry geo = new StreamGeometry();
            using (StreamGeometryContext ctx = geo.Open())
            {
                ctx.BeginFigure(p0, false, false);
                ctx.ArcTo(p1, new Size(r, r), 0, Math.Abs(sweepDeg) > 180.0,
                    sweepDeg >= 0 ? SweepDirection.Clockwise : SweepDirection.Counterclockwise, true, false);
            }
            geo.Freeze();
            dc.DrawGeometry(null, pen, geo);
        }

        // ---------------- проекция мира в экран -----------------------------
        // Конечное ли число. NaN/бесконечности приходят из битых сэмплов повтора и из
        // масштаба камеры, поэтому проверяются в одном месте.
        private static bool IsFinite(double v)
        {
            return !double.IsNaN(v) && !double.IsInfinity(v);
        }

        // Куда уводить координату, которую посчитать не удалось. Клам ниже всё равно
        // ограничивает проекцию ±15000, поэтому любое большое число заведомо за панелью.
        private const double Offscreen = -100000.0;

        // Портировано без изменений: те же формулы, те же клампы ±15000.
        private Point WorldToScreen(double wx, double wy, double w, double h)
        {
            return WorldToScreen3D(wx, wy, 0.0, w, h);
        }

        private Point WorldToScreen3D(double wx, double wy, double alt, double w, double h)
        {
            double sx, sy;
            if (!is3DMode)
            {
                sx = w * 0.5 + (wx - camCenterX) * pixelsPerMeter;
                sy = h * 0.5 - (wy - camCenterY) * pixelsPerMeter;
            }
            else
            {
                double dx = wx - camCenterX;
                double dy = wy - camCenterY;
                double yawRad = camYawDeg * Math.PI / 180.0;
                double pitchRad = camPitchDeg * Math.PI / 180.0;

                double rx = dx * Math.Cos(yawRad) - dy * Math.Sin(yawRad);
                double ry = dx * Math.Sin(yawRad) + dy * Math.Cos(yawRad);

                double altScale = 1.0; // Строгие пропорции 1:1 (метры высоты == метры по горизонтали)
                sx = w * 0.5 + rx * pixelsPerMeter;
                sy = h * 0.52 - (ry * Math.Sin(pitchRad) + alt * altScale * Math.Cos(pitchRad)) * pixelsPerMeter;
            }

            // Не-конечную координату уводим за панель: раньше она заменялась на 0, и борт
            // с битым сэмплом «прилипал» в левый верхний угол карты вместе с подписью.
            if (!IsFinite(sx)) sx = Offscreen;
            if (!IsFinite(sy)) sy = Offscreen;
            double fx = Math.Max(-15000.0, Math.Min(15000.0, sx));
            double fy = Math.Max(-15000.0, Math.Min(15000.0, sy));
            return new Point(fx, fy);
        }

        // Детерминированный псевдослучайный шум 0..1 для визуализации помех.
        // Формула скопирована из DebriefRadarForm без изменений: штрихи шума в конусе
        // РЭБ должны стоять на тех же местах, что и раньше, иначе мерцание изменится.
        private static double Hash01(int k)
        {
            unchecked
            {
                uint x = (uint)(k * 747796405 + 2891336453);
                x ^= x >> 15;
                x *= 2246822519u;
                x ^= x >> 13;
                x *= 3266489917u;
                x ^= x >> 16;
                return (x & 0xFFFFFF) / 16777216.0;
            }
        }

        // Цвет тепловой карты: синий -> зелёный -> жёлтый -> красный по t 0..1.
        // Это смысловая шкала (как палитра тепла), поэтому цвета не из темы.
        private static void HeatColor(double t, out int r, out int g, out int b)
        {
            t = t < 0.0 ? 0.0 : (t > 1.0 ? 1.0 : t);
            if (t < 0.33)
            {
                double k = t / 0.33;
                r = 0; g = (int)(120 + 90 * k); b = (int)(220 - 120 * k);
            }
            else if (t < 0.66)
            {
                double k = (t - 0.33) / 0.33;
                r = (int)(240 * k); g = (int)(210 - 20 * k); b = 60;
            }
            else
            {
                double k = (t - 0.66) / 0.34;
                r = (int)(240 - 20 * k); g = (int)(190 - 140 * k); b = (int)(60 - 60 * k);
            }
        }

        // Готовим таблицу кистей тепловой карты один раз на процесс (см. HeatBrushes).
        // Ступень шкалы: 0 — холодные ячейки, HeatLevels-1 — максимум активности.
        private static Brush[] BuildHeatBrushes()
        {
            Brush[] table = new Brush[HeatLevels];
            for (int k = 0; k < HeatLevels; k++)
            {
                double t = (double)k / (HeatLevels - 1);
                int r, g, b;
                HeatColor(t, out r, out g, out b);
                table[k] = UiTheme.B(Color.FromArgb((byte)(50 + 95 * t), (byte)r, (byte)g, (byte)b));
            }
            return table;
        }

        // =====================================================================
        // === ОТРИСОВКА (порт PnlRadar_Paint) =================================
        // =====================================================================
        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth;
            double h = ActualHeight;
            // та же проверка, что в GDI-версии: без размера и с битым масштабом не рисуем.
            // ВАЖНО: сравнение «NaN <= 0» даёт false, поэтому битый масштаб проходил дальше
            // и превращал все координаты кадра в одну точку — проверяем конечность явно.
            if (w <= 10 || h <= 10 || !IsFinite(camCenterX) || !IsFinite(camCenterY) ||
                !(pixelsPerMeter > 0) || !IsFinite(pixelsPerMeter)) return;

            double dpi = UiTheme.Dpi(this);
            RenderCount++;

            // GDI+ всегда обрезает вывод по границам контрола; в WPF элемент по умолчанию
            // за свои границы может вылезти (зажимы ±15000 в проекции это позволяют).
            dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, h)));

            // Фон панели: в WinForms его заливал BackColor = Theme.BgDeep.
            dc.DrawRectangle(UiTheme.BgDeepBrush, null, new Rect(0, 0, w, h));

            try
            {
                RenderRadar(dc, w, h, dpi);
            }
            catch (Exception ex)
            {
                LastRenderError = ex;
                // В оригинале здесь стоял пустой catch (защита от OverflowException GDI+
                // при экстремальном зуме). В WPF такого исключения нет, но кадр всё
                // равно может сорваться на битых данных — тогда пишем один раз в лог.
                if (!radarErrorLogged)
                {
                    radarErrorLogged = true;
                    AppLogger.Log("RadarMap", "отрисовка 2D-карты прервана: " + ex.GetType().Name + ": " + ex.Message + Environment.NewLine + ex.StackTrace);
                }
            }
            finally
            {
                dc.Pop();
            }
        }

        private void RenderRadar(DrawingContext dc, double w, double h, double dpi)
        {
            // 0. Отрисовка 2D-карты рельефа или 3D-каркаса гор
            if (!is3DMode && session != null && showTerrain && session.TerrainBitmap != null && session.MapSizeMeters > 100)
            {
                // Бесконечный океан. В игре за краем heightmap только вода, поэтому
                // полотно заливается тем же оттенком, что и море на самой подложке:
                // карта перестаёт выглядеть вырезанным прямоугольником на пустом фоне.
                DrawOcean(dc, w, h, session);
                // Подложка рисуется в границах heightmap, а не всей карты
                double tMinX = session.TerrainSizeMeters > 100.0 ? session.TerrainMinX : session.MapMinX;
                double tMinY = session.TerrainSizeMeters > 100.0 ? session.TerrainMinY : session.MapMinY;
                double tSize = session.TerrainSizeMeters > 100.0 ? session.TerrainSizeMeters : session.MapSizeMeters;

                // Рисуем только видимый фрагмент тайла. При сильном зуме полный прямоугольник
                // растягивается до сотен тысяч пикселей, и растеризация такого масштаба
                // (в GDI+ это жёстко тормозило, в WPF — раздувает промежуточный буфер).
                double ppm = pixelsPerMeter;
                double visMinX = camCenterX - (w * 0.5) / ppm;
                double visMaxX = camCenterX + (w * 0.5) / ppm;
                double visMinY = camCenterY - (h * 0.5) / ppm;
                double visMaxY = camCenterY + (h * 0.5) / ppm;

                double cMinX = Math.Max(visMinX, tMinX);
                double cMaxX = Math.Min(visMaxX, tMinX + tSize);
                double cMinY = Math.Max(visMinY, tMinY);
                double cMaxY = Math.Min(visMaxY, tMinY + tSize);

                if (cMaxX > cMinX && cMaxY > cMinY)
                {
                    System.Drawing.Bitmap terrainBmp = session.TerrainBitmap;
                    BitmapSource terrainSrc = GetTerrainSource(session);
                    if (terrainSrc != null)
                    {
                        int bmpW = terrainBmp.Width;
                        int bmpH = terrainBmp.Height;
                        // Соответствие пикселей: колонка 0 = запад, строка 0 = север (как в полном DrawImage ниже).
                        int srcX = (int)Math.Floor((cMinX - tMinX) / tSize * bmpW);
                        int srcY = (int)Math.Floor((tMinY + tSize - cMaxY) / tSize * bmpH);
                        int srcW = Math.Max(1, (int)Math.Ceiling((cMaxX - cMinX) / tSize * bmpW));
                        int srcH = Math.Max(1, (int)Math.Ceiling((cMaxY - cMinY) / tSize * bmpH));
                        if (srcX < 0) srcX = 0;
                        if (srcY < 0) srcY = 0;
                        if (srcX + srcW > bmpW) srcW = bmpW - srcX;
                        if (srcY + srcH > bmpH) srcH = bmpH - srcY;
                        if (srcW > 0 && srcH > 0)
                        {
                            Point tl = WorldToScreen(cMinX, cMaxY, w, h);
                            Point br = WorldToScreen(cMaxX, cMinY, w, h);
                            double dstW = br.X - tl.X;
                            double dstH = br.Y - tl.Y;
                            if (dstW > 0.5 && dstH > 0.5)
                            {
                                // Аналог DrawImage с источником-прямоугольником: CroppedBitmap —
                                // это «вид» на уже готовый BitmapSource, пиксели не копируются.
                                CroppedBitmap crop = new CroppedBitmap(terrainSrc, new Int32Rect(srcX, srcY, srcW, srcH));
                                dc.DrawImage(crop, new Rect(tl.X, tl.Y, dstW, dstH));
                            }
                        }
                    }
                }

                // Рамка полного тайла карты (рисуем всегда, даже если центр за пределами тайла).
                // Вместо прежней акцентной рамки — МЯГКАЯ кромка: рамка подчёркивала
                // границу тайла, из-за чего карта и выглядела «обрезанной».
                Point topLeft = WorldToScreen(tMinX, tMinY + tSize, w, h);
                Point botRight = WorldToScreen(tMinX + tSize, tMinY, w, h);
                double mapW = botRight.X - topLeft.X;
                double mapH = botRight.Y - topLeft.Y;
                if (mapW > 10 && mapH > 10)
                    FadeTerrainEdges(dc, new Rect(topLeft.X, topLeft.Y, mapW, mapH), OceanColorFor(session));
            }
            else if (is3DMode && session != null && showTerrain && session.TerrainHeights != null && session.MapSizeMeters > 100)
            {
                // Высокодетальный 3D-ландшафт (130x130 полигонов по видимой области карты) с отсечением за границами экрана
                double viewSpan = Math.Min(session.MapSizeMeters, Math.Max(14000.0, Math.Max(w, h) * 1.35 / Math.Max(0.0008, pixelsPerMeter)));
                int meshN = 130;
                double stepM = viewSpan / meshN;
                double baseX = Math.Floor((camCenterX - viewSpan * 0.5) / stepM) * stepM;
                double baseY = Math.Floor((camCenterY - viewSpan * 0.5) / stepM) * stepM;

                Point[,] pts = new Point[meshN + 1, meshN + 1];
                double[,] alts = new double[meshN + 1, meshN + 1];
                for (int iy = 0; iy <= meshN; iy++)
                {
                    double wy = baseY + iy * stepM;
                    for (int ix = 0; ix <= meshN; ix++)
                    {
                        double wx = baseX + ix * stepM;
                        double gz = session.GetGroundAltitudeAt(wx, wy);
                        alts[ix, iy] = gz;
                        pts[ix, iy] = WorldToScreen3D(wx, wy, gz, w, h);
                    }
                }

                double yawRad = camYawDeg * Math.PI / 180.0;
                bool revX = Math.Sin(yawRad) < 0;
                bool revY = Math.Cos(yawRad) > 0;

                // Цвета рельефа (море у уровня 0, склоны по нормали, контурные полосы) —
                // это СМЫСЛОВАЯ раскраска высот, а не палитра интерфейса, поэтому литералы
                // оставлены как в GDI-версии.
                Pen contourPen = UiTheme.P(Color.FromArgb((byte)40, (byte)95, (byte)225, (byte)160), 1.0);

                for (int sy = 0; sy < meshN; sy++)
                {
                    int iy = revY ? (meshN - 1 - sy) : sy;
                    for (int sx = 0; sx < meshN; sx++)
                    {
                        int ix = revX ? (meshN - 1 - sx) : sx;

                        Point p00 = pts[ix, iy];
                        Point p10 = pts[ix + 1, iy];
                        Point p11 = pts[ix + 1, iy + 1];
                        Point p01 = pts[ix, iy + 1];

                        if ((p00.X < -60 && p10.X < -60 && p11.X < -60 && p01.X < -60) ||
                            (p00.X > w + 60 && p10.X > w + 60 && p11.X > w + 60 && p01.X > w + 60) ||
                            (p00.Y < -60 && p10.Y < -60 && p11.Y < -60 && p01.Y < -60) ||
                            (p00.Y > h + 60 && p10.Y > h + 60 && p11.Y > h + 60 && p01.Y > h + 60))
                            continue;

                        double h00 = alts[ix, iy];
                        double h10 = alts[ix + 1, iy];
                        double h11 = alts[ix + 1, iy + 1];
                        double h01 = alts[ix, iy + 1];
                        double hAvg = (h00 + h10 + h11 + h01) * 0.25;

                        Point[] quad = new Point[] { p00, p10, p11, p01 };

                        Color fillCol;
                        if (hAvg <= 2.0)
                        {
                            fillCol = Color.FromArgb((byte)245, (byte)11, (byte)25, (byte)39);
                        }
                        else
                        {
                            double slopeX = (h10 - h00) / stepM;
                            double slopeY = (h01 - h00) / stepM;
                            double shade = Math.Max(-0.42, Math.Min(0.55, (-slopeX * 0.72 + slopeY * 0.72) * 2.1));

                            double norm = Math.Min(1.0, hAvg / 2000.0);
                            int r = (int)((22 + norm * 86) * (1.0 + shade));
                            int gr = (int)((52 + norm * 88) * (1.0 + shade));
                            int b = (int)((34 + norm * 62) * (1.0 + shade));

                            if (hAvg < 38.0) { r += 10; gr += 24; b += 20; }
                            if (hAvg > 1450.0) { r += 26; gr += 26; b += 30; }

                            r = Math.Max(8, Math.Min(230, r));
                            gr = Math.Max(16, Math.Min(240, gr));
                            b = Math.Max(14, Math.Min(225, b));
                            fillCol = Color.FromArgb((byte)245, (byte)r, (byte)gr, (byte)b);
                        }

                        // GDI: FillPolygon + DrawPolygon тем же цветом. В WPF это одна
                        // геометрия с заливкой и пером — результат тот же (без щелей
                        // между треугольниками).
                        Geometry quadGeo = PolyGeometry(quad, true);
                        dc.DrawGeometry(UiTheme.B(fillCol), UiTheme.P(fillCol, 1.0), quadGeo);

                        int bandA = (int)(h00 / 250.0);
                        int bandB = (int)(h10 / 250.0);
                        int bandC = (int)(h01 / 250.0);
                        if (bandA != bandB) dc.DrawLine(contourPen, p00, p10);
                        if (bandA != bandC) dc.DrawLine(contourPen, p00, p01);
                    }
                }
            }


            // 0.5 Карта активности пилота (heatmap) — только в 2D-режиме
            if (!is3DMode && showHeatmap && session != null)
            {
                if (heatmapDirty || heatmapData == null)
                {
                    try { heatmapData = HeatmapBuilder.Build(session, 48); } catch { heatmapData = null; }
                    heatmapDirty = false;
                }
                if (heatmapData != null && heatmapData.MaxValue > 0f)
                {
                    int grid = heatmapData.Size;
                    double cell = heatmapData.Span / grid;
                    for (int i = 0; i < grid; i++)
                    {
                        for (int j = 0; j < grid; j++)
                        {
                            double v = heatmapData.Grid[i, j];
                            if (v <= 0.01) continue;
                            double t = v / heatmapData.MaxValue;
                            // Кисть берём из готовой таблицы ступеней — см. HeatBrushes.
                            int lvl = (int)(t * (HeatLevels - 1));
                            if (lvl < 0) lvl = 0;
                            else if (lvl >= HeatLevels) lvl = HeatLevels - 1;
                            Brush heatBr = HeatBrushes[lvl];
                            double wx0 = heatmapData.MinX + i * cell;
                            double wy0 = heatmapData.MinY + j * cell;
                            Point htl = WorldToScreen(wx0, wy0 + cell, w, h);
                            Point hbr = WorldToScreen(wx0 + cell, wy0, w, h);
                            double cw = hbr.X - htl.X;
                            double chh = hbr.Y - htl.Y;
                            if (cw > 0.5 && chh > 0.5)
                            {
                                dc.DrawRectangle(heatBr, null, new Rect(htl.X, htl.Y, cw, chh));
                            }
                        }
                    }
                }
            }

            // 1. Координатная сетка (уровень моря Z=0)
            double gridStepMeters = 10000.0;
            if (pixelsPerMeter > 0.04) gridStepMeters = 2000.0;
            else if (pixelsPerMeter < 0.004) gridStepMeters = 25000.0;
            double spanGrid = is3DMode ? Math.Max(w, h) * 1.1 / pixelsPerMeter : (w * 0.5) / pixelsPerMeter;
            double leftWorld = camCenterX - spanGrid;
            double rightWorld = camCenterX + spanGrid;
            double bottomWorld = camCenterY - spanGrid;
            double topWorld = camCenterY + spanGrid;
            double startX = Math.Floor(leftWorld / gridStepMeters) * gridStepMeters;
            double startY = Math.Floor(bottomWorld / gridStepMeters) * gridStepMeters;
            {
                // Сетка — интерфейсный элемент, поэтому её цвет из акцента темы
                // (в GDI-версии был литерал 0,220,120).
                Pen gridPen = UiTheme.P(UiTheme.Alpha(UiTheme.Accent, is3DMode ? 24 : 38), 1);
                Brush scaleBrush = UiTheme.B(UiTheme.Alpha(UiTheme.TextDim, 145));

                for (double gx = startX; gx <= rightWorld; gx += gridStepMeters)
                {
                    Point p1 = WorldToScreen3D(gx, bottomWorld, 0, w, h);
                    Point p2 = WorldToScreen3D(gx, topWorld, 0, w, h);
                    dc.DrawLine(gridPen, p1, p2);
                }
                for (double gy = startY; gy <= topWorld; gy += gridStepMeters)
                {
                    Point p1 = WorldToScreen3D(leftWorld, gy, 0, w, h);
                    Point p2 = WorldToScreen3D(rightWorld, gy, 0, w, h);
                    dc.DrawLine(gridPen, p1, p2);
                }
                string hint = is3DMode
                    ? string.Format("3D-РЕЖИМ (Yaw {0:F0}° / Pitch {1:F0}°) | ПКМ — вращение, ЛКМ — сдвиг | {2}", camYawDeg, camPitchDeg, session != null ? (session.MapTitle ?? "") : "")
                    : string.Format("Сетка: {0:F0} км | Колесо — зум, ЛКМ — сдвиг | {1}", gridStepMeters / 1000.0, session != null ? (session.MapTitle ?? "") : "");
                // В WinForms подсказка рисовалась шрифтом формы (по умолчанию Microsoft
                // Sans Serif 8.25 pt). Шрифты берутся из темы, поэтому здесь ближайшая
                // пара темы — UI-гарнитура штатного размера.
                FormattedText hintText = UiTheme.TextOf(hint, UiTheme.UiFace, UiTheme.UiSize, scaleBrush, dpi);
                dc.DrawText(hintText, new Point(10, h - 22));
            }
            if (session == null) return;
            if (!session.HasFullRadarCoords && !session.HasExactTelemetry)
            {
                string msg = "3D-КООРДИНАТЫ В ЭТОМ ФАЙЛЕ ОТСУТСТВУЮТ (ИМПОРТ ИЗ PLAYER.LOG)\n\n" +
                             "В текстовом логе игры нет координат юнитов (X, Y, Z).\n" +
                             "• Справа доступен полный разбор событий, пусков, RWR и ошибок пилота.\n" +
                             "• Для отображения 2D-карты загрузите файл Tacview (.acmi) или сохранённый в игре повтор (.vtr).";
                FormattedText warnText = UiTheme.TextOf(msg, NoCoordsFont.Face, NoCoordsFont.Size,
                    UiTheme.B(UiTheme.Alpha(UiTheme.Warn, 200)), dpi);
                dc.DrawText(warnText, new Point(36, h * 0.42));
                return;
            }
            // Ветер на карте — фоном, под символами: это не тактический знак, а
            // метеообстановка, поэтому рисуется раньше юнитов и лучей.
            DrawWindField(dc, w, h, session);
            // Единый кэш "entity id -> состояние в текущий момент" на кадр: считаем GetStateAt один раз,
            // чтобы не выполнять интерполяцию (и аллокацию) по 3-4 раза на каждый юнит в кадре.
            Dictionary<string, DebriefSample> liveById = new Dictionary<string, DebriefSample>();
            foreach (DebriefEntity ent in session.Entities)
            {
                DebriefSample st = ent.GetStateAt(currentTime);
                if (st != null) liveById[ent.Id] = st;
            }
            // Габариты техники на экране. Подпись не должна накрывать ни чужую плашку, ни
            // саму технику или вооружение: раньше «занятыми» считались только подписи и
            // HUD-панель, поэтому в тесной сцене плашка ложилась прямо на иконку соседа
            // (и на силуэт своего борта, когда тот доворачивал крылом под текст).
            // Список считается один раз на кадр и помечается ТЕМ ЖЕ ключом, что и плашка.
            List<KeyValuePair<string, Rect>> iconRects = new List<KeyValuePair<string, Rect>>();
            foreach (DebriefEntity iconEnt in session.Entities)
            {
                DebriefSample iconSt;
                if (!liveById.TryGetValue(iconEnt.Id, out iconSt)) continue;
                if (!showAllies && !iconEnt.IsPlayer && iconEnt.Coalition == "Allies") continue;

                string iconKey;
                double iconHalf;
                Point iconPt;
                if (iconEnt.Type == "Ground")
                {
                    iconKey = iconEnt.Id;
                    iconHalf = 10.0;
                    iconPt = WorldToScreen3D(iconSt.X, iconSt.Y,
                        Math.Max(iconSt.Alt, session.GetGroundAltitudeAt(iconSt.X, iconSt.Y)), w, h);
                }
                else if (iconEnt.Type == "Missile")
                {
                    iconKey = "msl_" + iconEnt.Id;
                    iconHalf = 9.0;
                    iconPt = WorldToScreen3D(iconSt.X, iconSt.Y, iconSt.Alt, w, h);
                }
                else
                {
                    iconKey = iconEnt.Id;
                    // Силуэт борта (~13 px от центра), вектор курса и уголковая рамка
                    // выбранного (16 px) — подпись ставится уже за этим габаритом.
                    iconHalf = 15.0;
                    iconPt = WorldToScreen3D(iconSt.X, iconSt.Y, iconSt.Alt, w, h);
                }
                if (iconPt.X < -60 || iconPt.X > w + 60 || iconPt.Y < -60 || iconPt.Y > h + 60) continue;
                iconRects.Add(new KeyValuePair<string, Rect>(iconKey,
                    new Rect(iconPt.X - iconHalf, iconPt.Y - iconHalf, iconHalf * 2.0, iconHalf * 2.0)));
            }

            // Плавное затухание (alpha) плашек и жёсткая привязка к слоту.
            List<Rect> occupiedRects = new List<Rect>();
            // Тактический HUD (12,12 … 327,~114) рисуется ПОСЛЕ плашек и закрашивает их,
            // поэтому его место сразу считается занятым: подписи бортов не должны уезжать
            // под панель, где текст становится нечитаемым.
            occupiedRects.Add(new Rect(8.0, 8.0, 335.0, 116.0));
            // Плашка погоды рисуется последней, поверх символов. Её место считается
            // занятым сразу (по максимальному размеру), иначе подписи бортов
            // уезжали бы под неё и становились нечитаемыми.
            if (showWeather)
                occupiedRects.Add(new Rect(Math.Max(8.0, w - 12.0 - 340.0), Math.Max(8.0, h - 26.0 - 88.0), 340.0, 88.0));
            Action<string, string, BadgeFont, Color, Color, double, double, bool, double, double> drawSmartBadge = (key, text, fnt, fgCol, borderCol, anchorX, anchorY, drawLeader, alphaFactor, anchorPad) =>
            {
                int aText = Math.Max(0, Math.Min(255, (int)(255 * alphaFactor)));
                int aBg = Math.Max(0, Math.Min(255, (int)(195 * alphaFactor)));
                int aBox = Math.Max(0, Math.Min(255, (int)(120 * alphaFactor)));
                if (aText < 12) return;

                // Аналог g.MeasureString: FormattedText даёт чуть более тесные метрики
                // (без GDI-паддинга), поэтому плашки выходят на пару пикселей компактнее.
                FormattedText measure = UiTheme.TextOf(text, fnt.Face, fnt.Size, UiTheme.B(fgCol), dpi);
                double szW = measure.Width;
                double szH = measure.Height;
                double padX = 5.0, padY = 2.0;
                double bw = szW + padX * 2.0;
                double bh = szH + padY * 2.0;

                // Подпись ставится ЗА габаритом собственной иконки (anchorPad): у крупного
                // силуэта, довернувшего крылом, текст больше не ложится на технику.
                double pad = Math.Max(10.0, anchorPad);

                // Компактные слоты вокруг объекта (справа, сверху, снизу, слева, по углам и
                // дальние сверху/снизу) — чтобы выносная линия всегда была короткой.
                double[] dxOffsets = new double[] { pad, -bw * 0.5, -bw * 0.5, -bw - pad, pad, pad, -bw - pad, -bw - pad, pad * 0.6, -bw - pad * 0.6, pad * 0.6, -bw - pad * 0.6 };
                double[] dyOffsets = new double[] { -bh * 0.5, -bh - pad, pad, -bh * 0.5, bh + pad * 0.5, -bh - pad * 0.5, bh + pad * 0.5, -bh - pad * 0.5, -bh - pad, -bh - pad, bh + pad * 0.5, bh + pad * 0.5 };

                double targetDx = pad;
                double targetDy = -bh * 0.5;

                // Сколько препятствий накрывает прямоугольник: чужая подпись — 1 очко,
                // техника — 2. Накрыть борт хуже, чем соседнюю надпись, поэтому слот
                // поверх иконки выбирается только когда свободных не осталось вовсе.
                // Доля перекрытия по площади (от меньшего прямоугольника). Пустяковое касание
                // краем даёт 1–3 %, и именно из-за него раньше плашка «дрожала»: сосед,
                // разъезжаясь на пару пикселей, каждый кадр то отбирал слот, то отдавал.
                Func<Rect, Rect, double> share = (a, b) =>
                {
                    double iw = Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left);
                    double ih = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top);
                    if (iw <= 0.0 || ih <= 0.0) return 0.0;
                    double minArea = Math.Min(a.Width * a.Height, b.Width * b.Height);
                    return minArea <= 0.0 ? 0.0 : (iw * ih) / minArea;
                };

                Func<Rect, int> countHits = (rect) =>
                {
                    int hits = 0;
                    for (int r = 0; r < occupiedRects.Count; r++)
                        if (share(rect, occupiedRects[r]) > 0.20) hits++;
                    for (int r = 0; r < iconRects.Count; r++)
                    {
                        if (iconRects[r].Key == key) continue;
                        Rect ex = iconRects[r].Value;
                        ex.Inflate(1.0, 1.0);
                        if (rect.IntersectsWith(ex)) hits += 2;
                    }
                    return hits;
                };

                // «Чисто ли»: заметное перекрытие с чужой подписью (>20 % площади) и любое
                // накрытие техники. Свой слот удерживается, пока условия выполняются, —
                // поэтому в плотной сцене подпись стоит на месте, а не перескакивает.
                Func<Rect, bool> isClear = (rect) =>
                {
                    for (int r = 0; r < occupiedRects.Count; r++)
                        if (share(rect, occupiedRects[r]) > 0.20) return false;
                    for (int r = 0; r < iconRects.Count; r++)
                    {
                        if (iconRects[r].Key == key) continue;
                        Rect ex = iconRects[r].Value;
                        // Габарит иконки взят с запасом, поэтому касание его края (1 px)
                        // накрытием техники не считается.
                        if (ex.Width > 4.0 && ex.Height > 4.0) ex.Inflate(-1.0, -1.0);
                        if (rect.IntersectsWith(ex)) return false;
                    }
                    return true;
                };

                // Сначала проверяем прошлое смещение объекта: пока слот «чист», он не меняется.
                Point prevOff;
                bool hasPrev = smoothBadgeOffsets.TryGetValue(key, out prevOff);
                bool prevValid = false;
                int prevHits = int.MaxValue;
                if (hasPrev)
                {
                    Rect prevRect = new Rect(anchorX + prevOff.X, anchorY + prevOff.Y, bw, bh);
                    if (prevRect.Left >= 4 && prevRect.Right <= w - 4 && prevRect.Top >= 4 && prevRect.Bottom <= h - 26)
                    {
                        prevHits = countHits(prevRect);
                        prevValid = isClear(prevRect);
                    }
                }

                if (prevValid)
                {
                    targetDx = prevOff.X;
                    targetDy = prevOff.Y;
                }
                else
                {
                    // Кандидатов двенадцать: если заняты ВСЕ (десятки бортов на маленькой
                    // панели), берём слот с наименьшим числом перекрытий — в тесноте текст
                    // остаётся читаемым, а не ложится один в один на чужую подпись.
                    int bestSlot = -1, bestHits = int.MaxValue;
                    for (int c = 0; c < dxOffsets.Length; c++)
                    {
                        Rect cand = new Rect(anchorX + dxOffsets[c], anchorY + dyOffsets[c], bw, bh);
                        if (cand.Left < 4 || cand.Right > w - 4 || cand.Top < 4 || cand.Bottom > h - 26) continue;
                        int hits = countHits(cand);
                        if (hits == 0)
                        {
                            bestSlot = c;
                            bestHits = 0;
                            break;
                        }
                        if (hits < bestHits)
                        {
                            bestHits = hits;
                            bestSlot = c;
                        }
                    }
                    if (bestSlot >= 0 && bestHits == 0)
                    {
                        targetDx = dxOffsets[bestSlot];
                        targetDy = dyOffsets[bestSlot];
                    }
                    else if (hasPrev && prevHits <= bestHits)
                    {
                        // Прошлый слот не хуже найденного — остаёмся в нём: иначе при двух
                        // равных по тесноте позициях плашка прыгала бы между ними каждый кадр.
                        targetDx = prevOff.X;
                        targetDy = prevOff.Y;
                    }
                    else if (bestSlot >= 0)
                    {
                        targetDx = dxOffsets[bestSlot];
                        targetDy = dyOffsets[bestSlot];
                    }
                    else if (hasPrev)
                    {
                        targetDx = prevOff.X;
                        targetDy = prevOff.Y;
                    }
                }

                // Смещение ставится на слот ДИСКРЕТНО, без интерполяции: плавность даёт
                // движение самой иконки, а «доезд» подписи между двумя слотами выглядел
                // как постоянное дрожание текста (мельтешение) в плотной сцене.
                smoothBadgeOffsets[key] = new Point(targetDx, targetDy);

                Rect chosen = new Rect(anchorX + targetDx, anchorY + targetDy, bw, bh);
                occupiedRects.Add(chosen);

                double distFromAnchor = Math.Abs((chosen.Left + chosen.Width * 0.5) - anchorX) + Math.Abs((chosen.Top + chosen.Height * 0.5) - anchorY);
                if (drawLeader || distFromAnchor > bw * 0.65 + 24.0)
                {
                    double targetX = chosen.Left > anchorX ? chosen.Left : chosen.Right;
                    double targetY = chosen.Top + chosen.Height * 0.5;
                    Pen leadPen = UiTheme.P(UiTheme.Alpha(borderCol, (int)(145 * alphaFactor)), 1.0);
                    dc.DrawLine(leadPen, new Point(anchorX, anchorY), new Point(targetX, targetY));
                }

                bool isWeaponTag = key.StartsWith("msl_");
                if (isWeaponTag)
                {
                    // Компактный лёгкий бейдж для вооружения (без рамки и акцентной полосы)
                    dc.DrawRectangle(UiTheme.B(UiTheme.Alpha(UiTheme.BgDeep, (int)(145 * alphaFactor))), null,
                        new Rect(chosen.X + 1.0, chosen.Y + 1.0, chosen.Width - 2.0, chosen.Height - 2.0));
                    FormattedText wtxt = UiTheme.TextOf(text, fnt.Face, fnt.Size, UiTheme.B(UiTheme.Alpha(fgCol, (int)(230 * alphaFactor))), dpi);
                    dc.DrawText(wtxt, new Point(chosen.X + padX, chosen.Y + padY));
                }
                else
                {
                    // Полная тактическая карточка для самолётов, ЗРК, кораблей и боевых событий
                    dc.DrawRectangle(UiTheme.B(UiTheme.Alpha(UiTheme.BgDeep, aBg)), null, chosen);
                    Pen boxPen = UiTheme.P(UiTheme.Alpha(borderCol, aBox), 1.0);
                    dc.DrawRectangle(null, boxPen, chosen);
                    dc.DrawRectangle(UiTheme.B(UiTheme.Alpha(borderCol, aText)), null,
                        new Rect(chosen.X, chosen.Y, 2.5, chosen.Height));
                    FormattedText txt = UiTheme.TextOf(text, fnt.Face, fnt.Size, UiTheme.B(UiTheme.Alpha(fgCol, aText)), dpi);
                    dc.DrawText(txt, new Point(chosen.X + padX, chosen.Y + padY));
                }
            };

            // 1.5 Базы, авианосцы, зоны ПВО и Bullseye
            {
                int poiIdx = 0;
                foreach (MapPoiMarker poi in session.MapMarkers)
                {
                    poiIdx++;
                    if (poi.RadiusMeters < 0 && currentTime > -poi.RadiusMeters) continue;
                    if (!showAllies && poi.Coalition == "Allies" && poi.Kind != "Base") continue;
                    double poiZ = is3DMode ? session.GetGroundAltitudeAt(poi.X, poi.Y) : 0.0;
                    Point pt = WorldToScreen3D(poi.X, poi.Y, poiZ, w, h);
                    if (poi.RadiusMeters > 100 && poi.Coalition == "Enemies")
                    {
                        // Зона ПВО врага: смысловой цвет угрозы (оранжевый), не из темы.
                        Pen zPen = UiTheme.P(Color.FromArgb((byte)75, (byte)255, (byte)155, (byte)35), 1.1);
                        zPen.DashStyle = DashStyles.Dot;
                        if (!is3DMode)
                        {
                            // World-space cull: кольцо видно, только если камера у самой окружности зоны.
                            // Экранный bounding-box с кламп-координатами (±15000) при большом зуме
                            // пропускал ВСЕ далёкие зоны ПВО и рисовал гигантские пунктирные полигоны.
                            double ddx = poi.X - camCenterX;
                            double ddy = poi.Y - camCenterY;
                            double distM = Math.Sqrt(ddx * ddx + ddy * ddy);
                            double viewRadiusM = (Math.Sqrt(w * w + h * h) * 0.5) / pixelsPerMeter;
                            if (Math.Abs(distM - poi.RadiusMeters) < viewRadiusM + 3000.0)
                            {
                                // Проецируем каждую точку кольца из мира (не рисуем через центр —
                                // иначе clamp центра при зуме сместит окружность).
                                int segs = 64;
                                Point[] ring = new Point[segs + 1];
                                for (int k = 0; k < segs; k++)
                                {
                                    double a = k * (Math.PI * 2.0 / segs);
                                    double rx = poi.X + Math.Cos(a) * poi.RadiusMeters;
                                    double ry = poi.Y + Math.Sin(a) * poi.RadiusMeters;
                                    ring[k] = WorldToScreen3D(rx, ry, 0.0, w, h);
                                }
                                ring[segs] = ring[0];
                                dc.DrawGeometry(null, zPen, PolyGeometry(ring, true));
                            }
                        }
                        else
                        {
                            Point[] ringPts = new Point[36];
                            for (int k = 0; k < 36; k++)
                            {
                                double ang = k * (Math.PI * 2.0 / 36.0);
                                double rx = poi.X + Math.Cos(ang) * poi.RadiusMeters;
                                double ry = poi.Y + Math.Sin(ang) * poi.RadiusMeters;
                                ringPts[k] = WorldToScreen3D(rx, ry, poiZ, w, h);
                            }
                            dc.DrawGeometry(null, zPen, PolyGeometry(ringPts, true));
                        }
                    }

                    if (pt.X < -60 || pt.X > w + 60 || pt.Y < -60 || pt.Y > h + 60) continue;

                    if (poi.Kind == "Bullseye")
                    {
                        Pen bPen = UiTheme.P(UiTheme.Alpha(Colors.Gold, 165), 1.4);
                        dc.DrawEllipse(null, bPen, pt, 8, 8);
                        dc.DrawLine(bPen, new Point(pt.X - 12, pt.Y), new Point(pt.X + 12, pt.Y));
                        dc.DrawLine(bPen, new Point(pt.X, pt.Y - 12), new Point(pt.X, pt.Y + 12));
                        drawSmartBadge("poi_" + poiIdx, poi.Label, PoiFont, Colors.Gold, Colors.Gold, pt.X, pt.Y, false, 1.0, 13.0);
                    }
                    else if (poi.Kind == "SAM")
                    {
                        Color sc = poi.Coalition == "Enemies" ? Color.FromArgb((byte)255, (byte)255, (byte)155, (byte)35) : Colors.DeepSkyBlue;
                        Pen sPen = UiTheme.P(sc, 1.5);
                        dc.DrawGeometry(null, sPen, PolyGeometry(new Point[] { new Point(pt.X, pt.Y - 6), new Point(pt.X - 6, pt.Y + 5), new Point(pt.X + 6, pt.Y + 5) }, true));
                        if (pixelsPerMeter > 0.015 && !poi.HasEntity)
                            drawSmartBadge("poi_" + poiIdx, poi.Label, PoiFont, UiTheme.Alpha(sc, 220), sc, pt.X, pt.Y, false, 1.0, 9.0);
                    }
                }

                // 0.9 Аэродромы: ВПП, осевая и пороги
                if (session.Airfields != null && session.Airfields.Count > 0)
                {
                    int afIdx = 0;
                    foreach (MapPoiMarker af in session.Airfields)
                    {
                        afIdx++;
                        Color afCol = af.Coalition == "Enemies" ? Color.FromArgb((byte)255, (byte)255, (byte)155, (byte)35)
                                    : (af.Coalition == "Allies" ? Colors.DeepSkyBlue : Color.FromArgb((byte)255, (byte)200, (byte)210, (byte)205));
                        double hdg = af.Heading * Math.PI / 180.0;
                        double fx = Math.Sin(hdg), fz = Math.Cos(hdg);
                        double rx = Math.Cos(hdg), rz = -Math.Sin(hdg);
                        double L = 2400.0, W = 70.0;
                        Func<double, double, Point> afPt = (along, side) =>
                            WorldToScreen3D(af.X + fx * along + rx * side, af.Y + fz * along + rz * side,
                                is3DMode ? session.GetGroundAltitudeAt(af.X + fx * along + rx * side, af.Y + fz * along + rz * side) : 0.0, w, h);
                        Point a0 = afPt(-L * 0.5, -W * 0.5), a1 = afPt(L * 0.5, -W * 0.5);
                        Point a2 = afPt(L * 0.5, W * 0.5), a3 = afPt(-L * 0.5, W * 0.5);
                        Point[] strip = new Point[] { a0, a1, a2, a3 };
                        // ВПП — серый бетон: смысловая заливка полосы, не палитра интерфейса.
                        Geometry stripGeo = PolyGeometry(strip, true);
                        dc.DrawGeometry(UiTheme.B(Color.FromArgb((byte)190, (byte)52, (byte)56, (byte)58)), null, stripGeo);
                        dc.DrawGeometry(null, UiTheme.P(UiTheme.Alpha(afCol, 190), 1.3), stripGeo);
                        // Осевая
                        Pen mid = UiTheme.P(UiTheme.Alpha(afCol, 150), 1.1);
                        mid.DashStyle = new DashStyle(new double[] { 6, 5 }, 0);
                        dc.DrawLine(mid, afPt(-L * 0.45, 0), afPt(L * 0.45, 0));
                        // Пороги
                        Pen thr = UiTheme.P(UiTheme.Alpha(afCol, 190), 1.6);
                        dc.DrawLine(thr, afPt(-L * 0.46, -W * 0.28), afPt(-L * 0.40, -W * 0.28));
                        dc.DrawLine(thr, afPt(-L * 0.46, W * 0.28), afPt(-L * 0.40, W * 0.28));
                        dc.DrawLine(thr, afPt(L * 0.40, -W * 0.28), afPt(L * 0.46, -W * 0.28));
                        dc.DrawLine(thr, afPt(L * 0.40, W * 0.28), afPt(L * 0.46, W * 0.28));
                        Point center = afPt(0, 0);
                        drawSmartBadge("af_" + afIdx, "🛫 " + af.Label, AfFont,
                            UiTheme.Alpha(afCol, 225), UiTheme.Alpha(afCol, 170), center.X, center.Y, false, 1.0, 10.0);
                    }
                }
            }

            // 1.75 Реальные взрывы из eventTrack реплея: короткая вспышка в момент t,
            // затем затухающий маркер, чтобы было видно, где именно сработало.
            if (session != null && session.Explosions != null && session.Explosions.Count > 0)
            {
                foreach (DebriefExplosion ex in session.Explosions)
                {
                    double age = currentTime - ex.Time;
                    if (age < 0.0 || age > 2.5) continue;

                    Point ep = WorldToScreen3D(ex.X, ex.Y, ex.Alt, w, h);
                    if (ep.X < -40 || ep.X > w + 40 || ep.Y < -40 || ep.Y > h + 40) continue;

                    double fade = Math.Max(0.0, 1.0 - age / 2.5);
                    int a = (int)(235 * fade);
                    if (a <= 4) continue;

                    double flashR = age <= 0.35
                        ? (4.0 + age * 60.0)
                        : (6.0 + Math.Min(4.0, age));

                    if (age <= 0.35)
                    {
                        dc.DrawEllipse(UiTheme.B(Color.FromArgb((byte)Math.Min(255, a + 20), (byte)255, (byte)240, (byte)180)), null,
                            ep, flashR * 0.45, flashR * 0.45);
                    }
                    Pen ring = UiTheme.P(Color.FromArgb((byte)a, (byte)255, (byte)165, (byte)40), age <= 0.35 ? 2.0 : 1.2);
                    dc.DrawEllipse(null, ring, ep, flashR, flashR);
                    Pen cross = UiTheme.P(Color.FromArgb((byte)a, (byte)255, (byte)120, (byte)30), 1.0);
                    dc.DrawLine(cross, new Point(ep.X - flashR * 0.55, ep.Y), new Point(ep.X + flashR * 0.55, ep.Y));
                    dc.DrawLine(cross, new Point(ep.X, ep.Y - flashR * 0.55), new Point(ep.X, ep.Y + flashR * 0.55));

                    if (age <= 0.8 && pixelsPerMeter > 0.008)
                    {
                        string lbl = "ВЗРЫВ " + ex.Time.ToString("F0") + "с";
                        FormattedText ls = UiTheme.TextOf(lbl, ExplosionFont.Face, ExplosionFont.Size, UiTheme.B(UiTheme.Alpha(UiTheme.Warn, a)), dpi);
                        dc.DrawRectangle(UiTheme.B(UiTheme.Alpha(UiTheme.BgDeep, (int)(170 * fade))), null,
                            new Rect(ep.X + flashR + 2.0, ep.Y - ls.Height * 0.5, ls.Width + 4.0, ls.Height));
                        dc.DrawText(ls, new Point(ep.X + flashR + 4.0, ep.Y - ls.Height * 0.5));
                    }
                }
            }

            // 1.76 Отстрел ЛТЦ/ДО из eventTrack (eventType 2 = Flare, 3 = Chaff).
            // В текущих реплеях VTOL VR таких кадров нет — блок молча ничего не рисует,
            // но готов, если игра начнёт писать их в файл.
            if (session != null && session.Flares != null && session.Flares.Count > 0)
            {
                foreach (DebriefFlare fl in session.Flares)
                {
                    double age = currentTime - fl.Time;
                    if (age < 0.0 || age > 4.0) continue;

                    Point fp = WorldToScreen3D(fl.X, fl.Y, fl.Alt, w, h);
                    if (fp.X < -30 || fp.X > w + 30 || fp.Y < -30 || fp.Y > h + 30) continue;

                    double fade = Math.Max(0.0, 1.0 - age / 4.0);
                    int a = (int)(220 * fade);
                    if (a <= 4) continue;

                    double r = 3.5 + age * 2.5;
                    // ЛТЦ (оранжевая) / ДО (белая) — смысловые цвета боевого события.
                    Color c = fl.IsChaff ? Color.FromArgb((byte)a, (byte)200, (byte)210, (byte)225) : Color.FromArgb((byte)a, (byte)255, (byte)120, (byte)60);
                    Pen p = UiTheme.P(c, 1.3);
                    dc.DrawEllipse(null, p, fp, r, r);
                    if (age <= 1.5)
                    {
                        string lbl = fl.IsChaff ? "ДО" : "ЛТЦ";
                        FormattedText fg = UiTheme.TextOf(lbl, FlareFont.Face, FlareFont.Size, UiTheme.B(c), dpi);
                        dc.DrawText(fg, new Point(fp.X + r + 2.0, fp.Y - 6.0));
                    }
                }
            }

            // 1.79 Трассы пушечного огня (пули/снаряды) из штатного повтора.
            // В .vtr это десятки тысяч коротких отрезков, поэтому вся пачка рисуется
            // ОДНОЙ геометрией: отдельный DrawLine на каждую пулю ронял кадр.
            TracerStrokes = 0;
            if (showTracers && session != null && session.Tracers != null && session.Tracers.Count > 0)
            {
                StreamGeometry shellGeo = new StreamGeometry();
                StreamGeometry bulletGeo = new StreamGeometry();
                using (StreamGeometryContext sc = shellGeo.Open())
                using (StreamGeometryContext bc = bulletGeo.Open())
                {
                    bool shellAny = false, bulletAny = false;
                    foreach (DebriefTracer tr in session.Tracers)
                    {
                        if (tr == null || tr.Track == null || tr.Track.Count < 2) continue;
                        // Показываем трассу, пока снаряд «жив» (плюс короткий хвост),
                        // а не весь вылет — иначе карта утонет в линиях.
                        if (currentTime < tr.FirstTime || currentTime > tr.LastTime + 0.35) continue;

                        StreamGeometryContext ctx = tr.Kind == "SHELL" ? sc : bc;
                        bool any = false;
                        DebriefSample prevP = null;
                        for (int i = 0; i < tr.Track.Count; i++)
                        {
                            DebriefSample p = tr.Track[i];
                            // Точки за текущим временем ещё не «пролетели» — не рисуем,
                            // чтобы след рос по мере воспроизведения.
                            if (p.Time > currentTime + 0.05)
                            {
                                // Точки трасса идут с шагом до секунды. Без достройки
                                // до текущего момента трассер «мигал»: активен, но в
                                // кадре видна одна точка, и отрезок не рисовался вовсе
                                // (поймано пробой: 10 активных трасс, diff=0).
                                if (any && prevP != null && p.Time > prevP.Time)
                                {
                                    double k = (currentTime - prevP.Time) / (p.Time - prevP.Time);
                                    if (k > 0.0 && k < 1.0)
                                    {
                                        double ix = prevP.X + (p.X - prevP.X) * k;
                                        double iy = prevP.Y + (p.Y - prevP.Y) * k;
                                        double ialt = prevP.Alt + (p.Alt - prevP.Alt) * k;
                                        ctx.LineTo(WorldToScreen3D(ix, iy, ialt, w, h), true, false);
                                        TracerStrokes++;
                                    }
                                }
                                break;
                            }
                            Point sp = WorldToScreen3D(p.X, p.Y, p.Alt, w, h);
                            if (!any)
                            {
                                ctx.BeginFigure(sp, false, false);
                                any = true;
                            }
                            else
                            {
                                ctx.LineTo(sp, true, false);
                                TracerStrokes++;
                            }
                            prevP = p;
                        }
                        if (!any) continue;
                        if (tr.Kind == "SHELL") shellAny = true; else bulletAny = true;
                    }
                    if (!shellAny) shellGeo = null;
                    if (!bulletAny) bulletGeo = null;
                }
                // Пули — тонкие жёлтые, снаряды (крупный калибр) — толще и ярче.
                if (bulletGeo != null) dc.DrawGeometry(null, UiTheme.P(Color.FromArgb((byte)170, (byte)255, (byte)214, (byte)120), 1.0), bulletGeo);
                if (shellGeo != null) dc.DrawGeometry(null, UiTheme.P(Color.FromArgb((byte)210, (byte)255, (byte)176, (byte)70), 1.7), shellGeo);
            }

            // 1.8 Анимированные лучи радаров, захватов АРЛ-ракет с индикатором дистанции (km) и подлётного времени (TTI)
            double pulse01 = 0.5 + 0.5 * Math.Sin(currentTime * 6.5);
            Dictionary<string, string> jammedTargets = new Dictionary<string, string>(); // EntityId -> уровень помех
            if (showBeams)
            {
                foreach (TacticalBeam bm in session.Beams)
                {
                    // Восстановленные лучи (пуск/попадание вместо записи РЛС) на карте не рисуем:
                    // пунктир должен означать РЕАЛЬНЫЙ захват радара, записанный в реплее.
                    if (bm.Derived) continue;
                    if (currentTime < bm.StartTime || currentTime > bm.EndTime) continue;

                    double fx = bm.FromX, fy = bm.FromY;
                    double tx = bm.ToX, ty = bm.ToY;
                    double dirTargetAlt = double.NaN;
                    // Ось NOISE-конуса и её разрешение (выставляются в блоке JAMMER)
                    double jamDirX = bm.DirX, jamDirY = bm.DirY, jamDirZ = bm.DirZ;
                    bool jamDirResolved = false;
                    double maxRay = 250000.0;              // предел поиска цели вдоль оси
                    double coneLenM = JammerModel.NoiseConeRangeM;

                    DebriefSample sFrom = null;
                    DebriefSample sTo = null;
                    if (!string.IsNullOrEmpty(bm.FromId) && liveById.TryGetValue(bm.FromId, out sFrom))
                    {
                        fx = sFrom.X;
                        fy = sFrom.Y;
                    }
                    else if (bm.Kind != "JAMMER" && !string.IsNullOrEmpty(bm.FromId))
                    {
                        // Источник луча уже мёртв — не рисуем пунктир в устаревшую точку.
                        continue;
                    }
                    if (bm.Kind == "JAMMER")
                    {
                        foreach (TacticalEvent ev in session.Events)
                        {
                            if (ev.Kind != "JAMMER") continue;
                            double evAge = currentTime - ev.Time;
                            string evId = ev.Time.ToString("F1") + "_" + ev.Title;
                            if (isPlaying && evAge >= 0.0 && evAge <= 0.6 && !triggeredJamEvents.Contains(evId))
                            {
                                triggeredJamEvents.Add(evId);
                                lastJamSurgeTime = currentTime;
                                lastJamBannerActor = ev.Title;
                                DebriefSoundPlayer.Play("JAMMER_ON");
                            }
                        }
                        double horizLen = Math.Sqrt(bm.DirX * bm.DirX + bm.DirY * bm.DirY);
                        double ux2d = horizLen > 1e-4 ? (bm.DirX / horizLen) : 0.0;
                        double uy2d = horizLen > 1e-4 ? (bm.DirY / horizLen) : 0.0;

                        // Дальность станции РЭБ большая — конус не обрезаем по карте
                        maxRay = 250000.0;

                        string jamModeName = bm.JamMode ?? "";
                        if (jamModeName.Length == 0) jamModeName = bm.ToName ?? "";
                        bool isDirMode = jamModeName.IndexOf("DRFM", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                         jamModeName.IndexOf("SAS", StringComparison.OrdinalIgnoreCase) >= 0;

                        string srcCoalition = "Allies";
                        foreach (DebriefEntity se in session.Entities)
                            if (se.Id == bm.FromId) { srcCoalition = se.Coalition; break; }

                        // Логика 0.7.0: DRFM/SAS работают по конкретной цели, поэтому луч обрезаем
                        // на первом радиолокационном юните в коридоре вдоль оси, а бейдж ставим только ему.
                        // NOISE — зона подавления: бейджи на юнитах не ставим (по решению пользователя).
                        Func<DebriefEntity, bool> hasRadarSystem = (ent) =>
                        {
                            if (ent.Class == "Air" || ent.Class == "Chopper") return true;
                            if (ent.Class != "Ground") return false;
                            string nm = ent.Name ?? "";
                            if (nm.IndexOf("MANPADS", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                nm.IndexOf("Infantry", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                nm.IndexOf("Artillery", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                nm.IndexOf("IFV", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                nm.IndexOf("Tank", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                nm.IndexOf("APC", StringComparison.OrdinalIgnoreCase) >= 0)
                                return false;
                            return ent.RoleTag == "SAM" ||
                                   nm.IndexOf("Radar", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   nm.IndexOf("Watchman", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   nm.IndexOf("SAM", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   nm.IndexOf("SAAW", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   nm.IndexOf("Ship", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   nm.IndexOf("Cruiser", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   nm.IndexOf("Carrier", StringComparison.OrdinalIgnoreCase) >= 0;
                        };

                        // Ось NOISE-конуса: в игре антенна наведена на подавляемую цель.
                        // Восстанавливаем цель по оси луча и удерживаем её, чтобы конус не «ехал» за бортом.
                        jamDirX = bm.DirX; jamDirY = bm.DirY; jamDirZ = bm.DirZ;
                        jamDirResolved = false;

                        if (isDirMode)
                        {
                            // Цель запоминается по ключу луча, чтобы пунктир не перескакивал
                            // между юнитами и не уходил с цели при её смещении.
                            string beamKey = (bm.FromId ?? "") + "|" + bm.StartTime.ToString("F1");
                            string hitEntityId = null;
                            string lockedId;
                            if (dirJamLock.TryGetValue(beamKey, out lockedId))
                            {
                                if (liveById.ContainsKey(lockedId)) hitEntityId = lockedId;
                                else dirJamLock.Remove(beamKey);
                            }
                            if (hitEntityId == null)
                            {
                                double bestProj = double.MaxValue;
                                foreach (DebriefEntity cand in session.Entities)
                                {
                                    if (cand.Id == bm.FromId || cand.Coalition == srcCoalition || !hasRadarSystem(cand)) continue;
                                    DebriefSample cs;
                                    if (!liveById.TryGetValue(cand.Id, out cs)) continue;

                                    double dx = cs.X - fx;
                                    double dy = cs.Y - fy;
                                    double proj = dx * ux2d + dy * uy2d;
                                    if (proj <= 500.0 || proj >= maxRay) continue;

                                    double perp = Math.Abs(dx * (-uy2d) + dy * ux2d);
                                    double hitRadius = Math.Max(2500.0, proj * 0.10);
                                    if (perp > hitRadius) continue;
                                    if (proj < bestProj) { bestProj = proj; hitEntityId = cand.Id; }
                                }
                                if (hitEntityId != null) dirJamLock[beamKey] = hitEntityId;
                            }
                            DebriefSample tgtSmp;
                            if (hitEntityId == null || !liveById.TryGetValue(hitEntityId, out tgtSmp))
                                continue;   // цель не найдена — луч DRFM/SAS «в никуда» не рисуем
                            tx = tgtSmp.X;
                            ty = tgtSmp.Y;
                            dirTargetAlt = tgtSmp.Alt;
                            jammedTargets[hitEntityId] = jamModeName.ToUpperInvariant();
                        }
                        else
                        {
                            // NOISE: одна цель на постановщик, пока она жива.
                            string noiseKey = (bm.FromId ?? "") + "|NOISE";
                            string noiseTargetId = null;
                            string lockedNoise;
                            if (dirJamLock.TryGetValue(noiseKey, out lockedNoise))
                            {
                                if (liveById.ContainsKey(lockedNoise)) noiseTargetId = lockedNoise;
                                else dirJamLock.Remove(noiseKey);
                            }
                            if (noiseTargetId == null)
                            {
                                double bestProj = double.MaxValue;
                                foreach (DebriefEntity cand in session.Entities)
                                {
                                    if (cand.Id == bm.FromId || cand.Coalition == srcCoalition || !hasRadarSystem(cand)) continue;
                                    DebriefSample cs;
                                    if (!liveById.TryGetValue(cand.Id, out cs)) continue;
                                    double dx = cs.X - fx;
                                    double dy = cs.Y - fy;
                                    double proj = dx * ux2d + dy * uy2d;
                                    if (proj <= 500.0 || proj >= maxRay) continue;
                                    double perp = Math.Abs(dx * (-uy2d) + dy * ux2d);
                                    double hitRadius = Math.Max(3500.0, proj * 0.12);
                                    if (perp > hitRadius) continue;
                                    if (proj < bestProj) { bestProj = proj; noiseTargetId = cand.Id; }
                                }
                                if (noiseTargetId != null) dirJamLock[noiseKey] = noiseTargetId;
                            }
                            DebriefSample nTgt;
                            if (noiseTargetId != null && liveById.TryGetValue(noiseTargetId, out nTgt))
                            {
                                double fz0 = sFrom != null ? sFrom.Alt : session.GetGroundAltitudeAt(fx, fy);
                                jamDirX = nTgt.X - fx;
                                jamDirY = nTgt.Y - fy;
                                jamDirZ = nTgt.Alt - fz0;
                                jamDirResolved = true;
                                double d3 = Math.Sqrt(jamDirX * jamDirX + jamDirY * jamDirY + jamDirZ * jamDirZ);
                                coneLenM = Math.Min(JammerModel.NoiseConeRangeM, Math.Max(8000.0, d3 * 1.25));
                                jammedTargets[noiseTargetId] = string.IsNullOrEmpty(bm.JamBand)
                                    ? "NOISE"
                                    : "NOISE (" + bm.JamBand + ")";
                            }
                            tx = fx + ux2d * coneLenM;
                            ty = fy + uy2d * coneLenM;
                        }
                    }
                    else if (!string.IsNullOrEmpty(bm.ToId) && liveById.TryGetValue(bm.ToId, out sTo))
                    {
                        tx = sTo.X;
                        ty = sTo.Y;
                    }
                    else if (bm.Kind != "JAMMER" && !string.IsNullOrEmpty(bm.ToId))
                    {
                        // Цель луча уже мёртва — не рисуем пунктир «в никуда».
                        continue;
                    }

                    double fz = sFrom != null ? sFrom.Alt : session.GetGroundAltitudeAt(fx, fy);
                    double tz = fz;
                    if (bm.Kind == "JAMMER")
                    {
                        if (!double.IsNaN(dirTargetAlt))
                        {
                            tz = dirTargetAlt;   // направленный режим: строго в цель
                        }
                        else if (jamDirResolved)
                        {
                            // NOISE: конец луча — вдоль направления на подавляемую цель
                            double dl = Math.Sqrt(jamDirX * jamDirX + jamDirY * jamDirY + jamDirZ * jamDirZ);
                            if (dl > 1e-6)
                            {
                                tx = fx + jamDirX / dl * coneLenM;
                                ty = fy + jamDirY / dl * coneLenM;
                                tz = fz + jamDirZ / dl * coneLenM;
                            }
                        }
                        else
                        {
                            double horizLen = Math.Sqrt(bm.DirX * bm.DirX + bm.DirY * bm.DirY);
                            double rayDist2d = Math.Sqrt(Math.Pow(tx - fx, 2) + Math.Pow(ty - fy, 2));
                            double ray3dLen = horizLen > 0.05 ? (rayDist2d / horizLen) : rayDist2d;
                            tz = Math.Max(session.GetGroundAltitudeAt(tx, ty), fz + bm.DirZ * ray3dLen);
                        }
                    }
                    else if (!string.IsNullOrEmpty(bm.ToId) && sTo != null)
                    {
                        tz = sTo.Alt;
                    }

                    Point p1 = WorldToScreen3D(fx, fy, fz, w, h);
                    Point p2 = WorldToScreen3D(tx, ty, tz, w, h);

                    // Screen-space cull: если весь луч (с кольцами/конусом) за экраном — не рисуем.
                    // При большом зуме отсекает подавляющее большинство из сотен активных лучей,
                    // у которых концы уходят на десятки тысяч пикселей за границы экрана.
                    {
                        double bMinX = Math.Min(p1.X, p2.X) - 140.0;
                        double bMaxX = Math.Max(p1.X, p2.X) + 140.0;
                        double bMinY = Math.Min(p1.Y, p2.Y) - 140.0;
                        double bMaxY = Math.Max(p1.Y, p2.Y) + 140.0;
                        if (bMaxX < 0 || bMinX > w || bMaxY < 0 || bMinY > h)
                            continue;
                    }

                    // В WPF у Color нет Empty (в GDI+ им помечали «цвет ещё не назначен»),
                    // поэтому роль «не назначен» играет отдельный флаг. Условие ниже
                    // проверяет то же самое, что раньше проверяло !tagColor.IsEmpty.
                    Color tagColor = Colors.Transparent;
                    bool hasTagColor = false;
                    if (bm.Kind == "RWR_SPIKE")
                    {
                        Pen rwrPen = UiTheme.P(Color.FromArgb((byte)215, (byte)255, (byte)50, (byte)50), 1.7);
                        rwrPen.DashStyle = new DashStyle(new double[] { 6, 4 }, beamDashPhase);
                        dc.DrawLine(rwrPen, p1, p2);
                        double ringR = 14.0 + pulse01 * 9.0;
                        int ringAlpha = (int)(220 - pulse01 * 90);
                        Pen ringPen = UiTheme.P(Color.FromArgb((byte)ringAlpha, (byte)255, (byte)50, (byte)50), 2);
                        dc.DrawEllipse(null, ringPen, p2, ringR, ringR);
                        tagColor = Color.FromArgb((byte)255, (byte)255, (byte)85, (byte)85);
                        hasTagColor = true;
                    }
                    else if (bm.Kind == "MY_LOCK" || bm.Kind == "PLAYER_LOCK")
                    {
                        Pen lockPen = UiTheme.P(Color.FromArgb((byte)220, (byte)55, (byte)255, (byte)85), 1.9);
                        lockPen.DashStyle = new DashStyle(new double[] { 8, 3 }, beamDashPhase);
                        dc.DrawLine(lockPen, p1, p2);
                        tagColor = Color.FromArgb((byte)255, (byte)75, (byte)255, (byte)105);
                        hasTagColor = true;
                    }
                    else if (bm.Kind == "ALLY_LOCK")
                    {
                        Pen allyPen = UiTheme.P(Color.FromArgb((byte)205, (byte)0, (byte)215, (byte)255), 1.7);
                        allyPen.DashStyle = new DashStyle(new double[] { 8, 3 }, beamDashPhase);
                        dc.DrawLine(allyPen, p1, p2);
                        tagColor = Color.FromArgb((byte)255, (byte)40, (byte)220, (byte)255);
                        hasTagColor = true;
                    }
                    else if (bm.Kind == "JAMMER")
                    {
                        double vx = p2.X - p1.X;
                        double vy = p2.Y - p1.Y;
                        double screenLen = Math.Sqrt(vx * vx + vy * vy);
                        if (screenLen > 10.0)
                        {
                            double ux = vx / screenLen;
                            double uy = vy / screenLen;
                            double px = -uy;
                            double py = ux;

                            string jamModeName = bm.JamMode ?? "";
                            if (jamModeName.Length == 0) jamModeName = bm.ToName ?? "";
                            bool isDrfm = jamModeName.IndexOf("DRFM", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                          jamModeName.IndexOf("SAS", StringComparison.OrdinalIgnoreCase) >= 0;

                            if (isDrfm)
                            {
                                Pen glowPen = UiTheme.P(Color.FromArgb((byte)55, (byte)215, (byte)100, (byte)255), 5.0);
                                dc.DrawLine(glowPen, p1, p2);
                                Pen corePen = UiTheme.P(Color.FromArgb((byte)230, (byte)225, (byte)130, (byte)255), 1.8);
                                corePen.DashStyle = new DashStyle(new double[] { 10, 4, 2, 4 }, beamDashPhase);
                                dc.DrawLine(corePen, p1, p2);
                            }
                            else
                            {
                                // Конус сильного подавления: узкий и длинный, как реальный лепесток РЭБ.
                                double tanCone = Math.Tan(JammerModel.NoiseConeHalfAngleDeg * Math.PI / 180.0);
                                double endHalfW = screenLen * tanCone;

                                double jamPulse = 0.5 + 0.5 * Math.Sin(currentTime * 1.6);
                                int fillAlpha = (int)(12 + 10 * jamPulse);
                                int edgeAlpha = (int)(70 + 30 * jamPulse);

                                Point apex = p1;
                                Point e1 = new Point(p2.X + px * endHalfW, p2.Y + py * endHalfW);
                                Point e2 = new Point(p2.X - px * endHalfW, p2.Y - py * endHalfW);
                                dc.DrawGeometry(UiTheme.B(Color.FromArgb((byte)fillAlpha, (byte)160, (byte)95, (byte)255)), null,
                                    PolyGeometry(new Point[] { apex, e1, e2 }, true));

                                // Шум внутри конуса: мерцающие штрихи помех.
                                // Плотность и яркость падают к кромке (cos(theta)^8) и вдаль.
                                {
                                    int aNear = Math.Min(225, (int)(45 + 95 * jamPulse));
                                    int aFar = Math.Min(150, (int)(22 + 55 * jamPulse));
                                    Pen nzNear = UiTheme.P(Color.FromArgb((byte)aNear, (byte)205, (byte)135, (byte)255), 1.1);
                                    Pen nzFar = UiTheme.P(Color.FromArgb((byte)aFar, (byte)180, (byte)110, (byte)240), 1.0);
                                    for (int ni = 0; ni < 90; ni++)
                                    {
                                        double nh1 = Hash01(ni * 3 + 11);
                                        double nh2 = Hash01(ni * 3 + 12);
                                        double nh3 = Hash01(ni * 3 + 13);

                                        double nt = (0.05 + 0.95 * nh1);
                                        double nlat = ((nh2 * 2.0 - 1.0) * nt);
                                        double nbx = apex.X + (p2.X - apex.X) * nt + px * nlat * endHalfW;
                                        double nby = apex.Y + (p2.Y - apex.Y) * nt + py * nlat * endHalfW;

                                        double ncos = (1.0 / Math.Sqrt(1.0 + nlat * nlat * tanCone * tanCone));
                                        double nsig = Math.Pow(ncos, 8.0) * (1.0 - 0.40 * nt);
                                        double nflick = (0.30 + 0.70 * (0.5 + 0.5 * Math.Sin(currentTime * 17.0 + nh2 * 40.0)));
                                        if (nsig * nflick < 0.05) continue;

                                        double nlen = 2.5 + 9.0 * nh3 * (0.4 + nt);
                                        Pen npen = nsig * nflick > 0.40 ? nzNear : nzFar;
                                        dc.DrawLine(npen,
                                            new Point(nbx - px * nlen * 0.5, nby - py * nlen * 0.5),
                                            new Point(nbx + px * nlen * 0.5, nby + py * nlen * 0.5));
                                    }
                                }

                                Pen coneEdge = UiTheme.P(Color.FromArgb((byte)edgeAlpha, (byte)205, (byte)130, (byte)255), 1.2);
                                dc.DrawLine(coneEdge, apex, e1);
                                dc.DrawLine(coneEdge, apex, e2);
                                dc.DrawLine(coneEdge, e1, e2);
                                Pen axisPen = UiTheme.P(Color.FromArgb((byte)(edgeAlpha / 2), (byte)225, (byte)150, (byte)255), 1.0);
                                axisPen.DashStyle = DashStyles.Dot;
                                dc.DrawLine(axisPen, apex, p2);
                            }
                        }
                    }
                    else if (bm.Kind == "AWACS_LINK")
                    {
                        Pen awPen = UiTheme.P(Color.FromArgb((byte)115, (byte)175, (byte)130, (byte)255), 1.1);
                        awPen.DashStyle = DashStyles.Dot;
                        dc.DrawLine(awPen, p1, p2);
                    }
                    else
                    {
                        // Обычный луч обзора РЛС — цвет акцента темы (был литерал 0,255,140).
                        Pen scPen = UiTheme.P(UiTheme.Alpha(UiTheme.Accent, 100), 1.1);
                        scPen.DashStyle = DashStyles.Dot;
                        dc.DrawLine(scPen, p1, p2);
                    }

                    // На лучах ракет рисуем компактный индикатор дистанции (km) и подлётного времени.
                    // Признак «источник — ракета» берём из поля луча, а не из префикса имени:
                    // теперь в префиксе стоит тип наведения (ИК/ОПТ/ПРР/SARH/АРЛ/ГПС), и он у
                    // ракеты может быть любым — проверка на «[АРЛ]» показывала бы не все ракеты.
                    if (hasTagColor && bm.IsMissileSource && pixelsPerMeter > 0.005)
                    {
                        double distMeters = Math.Sqrt(Math.Pow(tx - fx, 2) + Math.Pow(ty - fy, 2));
                        double distKm = distMeters / 1000.0;
                        // Время подлёта считаем по РЕАЛЬНОЙ скорости источника из реплея, а не по
                        // усреднённой константе: раньше здесь стояли «850 м/с», которых в данных нет.
                        // Если скорость не записана — показываем только дальность.
                        double srcSpeed = sFrom != null ? sFrom.Speed : 0.0;
                        string ttiLabel = srcSpeed > 5.0
                            ? string.Format(CultureInfo.InvariantCulture, "{0:F1}km · {1}s", distKm, Math.Max(1, (int)Math.Round(distMeters / srcSpeed)))
                            : string.Format(CultureInfo.InvariantCulture, "{0:F1}km", distKm);

                        double mx = (p1.X + p2.X) * 0.5;
                        double my = (p1.Y + p2.Y) * 0.5;
                        if (mx >= 10 && mx <= w - 10 && my >= 10 && my <= h - 25)
                        {
                            FormattedText tSz = UiTheme.TextOf(ttiLabel, BeamTagFont.Face, BeamTagFont.Size, UiTheme.B(tagColor), dpi);
                            Rect tRect = new Rect(mx - tSz.Width * 0.5 - 3.0, my - tSz.Height * 0.5 - 1.0, tSz.Width + 6.0, tSz.Height + 2.0);

                            dc.DrawRectangle(UiTheme.B(UiTheme.Alpha(UiTheme.BgDeep, 185)), null, tRect);
                            dc.DrawRectangle(null, UiTheme.P(UiTheme.Alpha(tagColor, 110), 1), tRect);
                            dc.DrawText(tSz, new Point(tRect.X + 3.0, tRect.Y + 1.0));
                        }
                    }
                }
            }


            // 2. Отрисовка траекторий, иконок, реального сектора БРЛС и одиночных непересекающихся плашек
            {
                Action<Point, string> drawJamBadge = (pt, mode) =>
                {
                    double pulse = 0.5 + 0.5 * Math.Sin(currentTime * 10.0);
                    int alpha = 185 + (int)(65 * pulse);
                    double ringR = 12.0 + pulse * 3.0;

                    Pen ringPen = UiTheme.P(Color.FromArgb((byte)alpha, (byte)210, (byte)110, (byte)255), 1.3);
                    ringPen.DashStyle = DashStyles.Dot;
                    dc.DrawEllipse(null, ringPen, pt, ringR, ringR);

                    string txt = "⚡ ПОДАВЛЕНИЕ · " + mode;
                    FormattedText sz = UiTheme.TextOf(txt, JamTagFont.Face, JamTagFont.Size, UiTheme.B(Color.FromArgb((byte)alpha, (byte)238, (byte)180, (byte)255)), dpi);
                    double bx = pt.X - sz.Width * 0.5;
                    double by = pt.Y - 26.0;
                    dc.DrawRectangle(UiTheme.B(Color.FromArgb((byte)195, (byte)22, (byte)10, (byte)36)), null,
                        new Rect(bx - 4.0, by - 1.0, sz.Width + 8.0, sz.Height + 2.0));
                    dc.DrawRectangle(UiTheme.B(Color.FromArgb((byte)alpha, (byte)215, (byte)115, (byte)255)), null,
                        new Rect(bx - 4.0, by - 1.0, 2.5, sz.Height + 2.0));
                    dc.DrawRectangle(null, UiTheme.P(Color.FromArgb((byte)(alpha / 2), (byte)215, (byte)115, (byte)255), 1),
                        new Rect(bx - 4.0, by - 1.0, sz.Width + 8.0, sz.Height + 2.0));
                    dc.DrawText(sz, new Point(bx, by));
                };

                foreach (DebriefEntity ent in session.Entities)
                {
                    if (!showAllies && !ent.IsPlayer && ent.Coalition == "Allies") continue;
                    DebriefSample cur;
                    if (!liveById.TryGetValue(ent.Id, out cur)) continue;
                    bool isMyMissile = (ent.Type == "Missile" && ent.Pilot != null && ent.Pilot.StartsWith("MY_MISSILE:"));
                    // Цвета сторон и ракет — смысловые (как в AGENTS.md §10.1): свой/союзник
                    // зелёный, враг оранжевый, союзная ракета голубая, нейтрал серый.
                    Color col = ent.IsPlayer || isMyMissile
                        ? Color.FromArgb((byte)255, (byte)55, (byte)255, (byte)85)
                        : (ent.Coalition == "Neutral"
                            ? Color.FromArgb((byte)255, (byte)185, (byte)185, (byte)185)
                            : (ent.Type == "Missile"
                                ? (ent.Coalition == "Enemies" ? Color.FromArgb((byte)255, (byte)255, (byte)175, (byte)50) : Color.FromArgb((byte)255, (byte)0, (byte)215, (byte)255))
                                : (ent.Coalition == "Enemies" ? Color.FromArgb((byte)255, (byte)255, (byte)155, (byte)35) : Colors.DeepSkyBlue)));

                    if (ent.Type == "Ground")
                    {
                        Point gp = WorldToScreen3D(cur.X, cur.Y,
                            Math.Max(cur.Alt, session.GetGroundAltitudeAt(cur.X, cur.Y)), w, h);
                        if (gp.X >= -30 && gp.X <= w + 30 && gp.Y >= -30 && gp.Y <= h + 30)
                        {
                            string uName = ent.Name ?? "";
                            bool isRadar = uName.IndexOf("Radar", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                           uName.IndexOf("Watchman", StringComparison.OrdinalIgnoreCase) >= 0;
                            bool isSam = !isRadar && (ent.RoleTag == "SAM" ||
                                         uName.IndexOf("SAM", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                         uName.IndexOf("SAAW", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                         uName.IndexOf("SLAM", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                         uName.IndexOf("SRAD", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                         uName.IndexOf("CIWS", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                         uName.IndexOf("Anti-Air", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                         uName.IndexOf("MANPADS", StringComparison.OrdinalIgnoreCase) >= 0);
                            bool isShip = ent.Class == "Sea" ||
                                          uName.IndexOf("Ship", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                          uName.IndexOf("Cruiser", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                          uName.IndexOf("Carrier", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                          uName.IndexOf("Boat", StringComparison.OrdinalIgnoreCase) >= 0;
                            bool isArmor = uName.IndexOf("IFV", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                           uName.IndexOf("Tank", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                           uName.IndexOf("APC", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                           uName.IndexOf("Truck", StringComparison.OrdinalIgnoreCase) >= 0;

                            // Подложка иконки наземной техники: тёмная плашка под цветом стороны.
                            Brush bgFill = UiTheme.B(UiTheme.Alpha(UiTheme.BgDeep, 180));
                            Brush mainBr = UiTheme.B(col);
                            Pen mainPen = UiTheme.P(col, 1.5);

                            if (isShip)
                            {
                                Point[] hull = new Point[]
                                {
                                    new Point(gp.X - 8.0, gp.Y - 1.0),
                                    new Point(gp.X + 8.0, gp.Y - 1.0),
                                    new Point(gp.X + 5.0, gp.Y + 4.0),
                                    new Point(gp.X - 5.0, gp.Y + 4.0)
                                };
                                Geometry hullGeo = PolyGeometry(hull, true);
                                dc.DrawGeometry(bgFill, null, hullGeo);
                                dc.DrawGeometry(null, mainPen, hullGeo);
                                dc.DrawRectangle(mainBr, null, new Rect(gp.X - 2.5, gp.Y - 4.5, 5.0, 3.5));
                            }
                            else if (isRadar)
                            {
                                DrawArc(dc, mainPen, gp.X, gp.Y, 6.0, 200.0, 140.0);
                                DrawArc(dc, mainPen, gp.X, gp.Y, 9.0, 215.0, 110.0);
                                dc.DrawEllipse(mainBr, null, new Point(gp.X, gp.Y + 1.5), 2.5, 2.5);
                            }
                            else if (isSam)
                            {
                                Point[] tri = new Point[]
                                {
                                    new Point(gp.X, gp.Y - 7.0),
                                    new Point(gp.X - 6.5, gp.Y + 5.0),
                                    new Point(gp.X + 6.5, gp.Y + 5.0)
                                };
                                Geometry triGeo = PolyGeometry(tri, true);
                                dc.DrawGeometry(bgFill, null, triGeo);
                                dc.DrawGeometry(null, mainPen, triGeo);
                                dc.DrawLine(mainPen, new Point(gp.X, gp.Y - 4.0), new Point(gp.X, gp.Y + 3.0));
                            }
                            else if (isArmor)
                            {
                                Rect ab = new Rect(gp.X - 6.0, gp.Y - 4.0, 12.0, 8.0);
                                dc.DrawRectangle(bgFill, null, ab);
                                dc.DrawRectangle(null, mainPen, ab);
                                dc.DrawEllipse(null, mainPen, new Point(gp.X, gp.Y), 3.0, 2.0);
                            }
                            else
                            {
                                Point[] dia = new Point[]
                                {
                                    new Point(gp.X, gp.Y - 5.5),
                                    new Point(gp.X + 5.5, gp.Y),
                                    new Point(gp.X, gp.Y + 5.5),
                                    new Point(gp.X - 5.5, gp.Y)
                                };
                                Geometry diaGeo = PolyGeometry(dia, true);
                                dc.DrawGeometry(bgFill, null, diaGeo);
                                dc.DrawGeometry(null, mainPen, diaGeo);
                            }

                            string jModeTag;
                            if (jammedTargets.TryGetValue(ent.Id, out jModeTag))
                                drawJamBadge(gp, jModeTag);

                            if (pixelsPerMeter > 0.012 && !isSam)
                            {
                                // Показное имя: у наземной техники с номером (#2), иначе
                                // одноимённых «SAM Battery» на карте не отличить.
                                drawSmartBadge(ent.Id, ent.GetDisplayName(), GroundFont, UiTheme.Alpha(col, 220), col, gp.X, gp.Y, false, 0.9, 11.0);
                            }
                        }
                        continue;
                    }

                    bool isSelectedUnit = (!string.IsNullOrEmpty(followEntityId) && ent.Id == followEntityId) ||
                          (string.IsNullOrEmpty(followEntityId) && ent.IsPlayer);
                    List<Point> trail = new List<Point>();
                    List<Point> hotTrail = new List<Point>();
                    double minTrailT = (isSelectedUnit || ent.IsPlayer || isMyMissile) ? ent.FirstTime : Math.Max(ent.FirstTime, currentTime - 65.0);
                    double hotWindow = ent.Type == "Missile" ? 4.0 : (isSelectedUnit ? 22.0 : 14.0);


                    // Бинарный поиск первого индекса трека >= minTrailT (трек отсортирован по времени),
                    // чтобы не перебирать весь трек целиком на каждом кадре.
                    int tLo = 0, tHi = ent.Track.Count - 1, startIdx = ent.Track.Count;
                    while (tLo <= tHi)
                    {
                        int mid = (tLo + tHi) >> 1;
                        if (ent.Track[mid].Time < minTrailT) tLo = mid + 1;
                        else { startIdx = mid; tHi = mid - 1; }
                    }
                    for (int i = startIdx; i < ent.Track.Count; i++)
                    {
                        DebriefSample s = ent.Track[i];
                        if (s.Time > currentTime) break;
                        Point pt = WorldToScreen3D(s.X, s.Y, s.Alt, w, h);
                        trail.Add(pt);
                        if (currentTime - s.Time <= hotWindow)
                            hotTrail.Add(pt);
                    }
                    Point curPt = WorldToScreen3D(cur.X, cur.Y, cur.Alt, w, h);


                    trail.Add(curPt);
                    hotTrail.Add(curPt);

                    if (trail.Count >= 2)
                    {
                        Pen trailPen = UiTheme.P(UiTheme.Alpha(col, ent.Type == "Missile" ? 95 : 110), ent.Type == "Missile" ? 1.2 : 1.7);
                        if (ent.Type == "Missile") trailPen.DashStyle = DashStyles.Dash;
                        dc.DrawGeometry(null, trailPen, PolyGeometry(trail.ToArray(), false));
                    }
                    if (hotTrail.Count >= 2)
                    {
                        Pen hotPen = UiTheme.P(UiTheme.Alpha(col, 225), ent.Type == "Missile" ? 1.9 : 2.5);
                        dc.DrawGeometry(null, hotPen, PolyGeometry(hotTrail.ToArray(), false));
                    }
                }

                for (int pass = 0; pass < 2; pass++)
                {
                    foreach (DebriefEntity ent in session.Entities)
                    {
                        if (ent.Type == "Ground") continue;
                        if (pass == 0 && ent.Type == "Missile") continue;
                        if (pass == 1 && ent.Type != "Missile") continue;
                        if (!showAllies && !ent.IsPlayer && ent.Coalition == "Allies") continue;

                        DebriefSample cur;
                        if (!liveById.TryGetValue(ent.Id, out cur)) continue;
                        Point pos = WorldToScreen3D(cur.X, cur.Y, cur.Alt, w, h);
                        if (pos.X < -40 || pos.X > w + 40 || pos.Y < -40 || pos.Y > h + 40) continue;

                        if (is3DMode)
                        {
                            Color stemCol = (ent.IsPlayer || (ent.Type == "Missile" && ent.Pilot != null && ent.Pilot.StartsWith("MY_MISSILE:")))
                                ? Color.FromArgb((byte)255, (byte)55, (byte)255, (byte)85)
                                : (ent.Coalition == "Enemies" ? Color.FromArgb((byte)255, (byte)255, (byte)155, (byte)35) : Colors.DeepSkyBlue);
                            double groundZ = session.GetGroundAltitudeAt(cur.X, cur.Y);
                            Point gndPt = WorldToScreen3D(cur.X, cur.Y, groundZ, w, h);
                            Pen dropPen = UiTheme.P(UiTheme.Alpha(stemCol, ent.Type == "Missile" ? 55 : 95), 1.0);
                            dropPen.DashStyle = DashStyles.Dot;
                            dc.DrawLine(dropPen, pos, gndPt);
                            dc.DrawEllipse(UiTheme.B(UiTheme.Alpha(stemCol, 130)), null, gndPt, 2, 2);
                        }

                        bool isMyMissile = (ent.Type == "Missile" && ent.Pilot != null && ent.Pilot.StartsWith("MY_MISSILE:"));
                        Color col = ent.IsPlayer || isMyMissile
                            ? Color.FromArgb((byte)255, (byte)55, (byte)255, (byte)85)
                            : (ent.Type == "Missile"
                                ? (ent.Coalition == "Enemies" ? Color.FromArgb((byte)255, (byte)255, (byte)175, (byte)50) : Color.FromArgb((byte)255, (byte)0, (byte)215, (byte)255))
                                : (ent.Coalition == "Enemies" ? Color.FromArgb((byte)255, (byte)255, (byte)155, (byte)35) : Colors.DeepSkyBlue));

                        if (ent.Type == "Missile")
                        {
                            dc.DrawEllipse(UiTheme.B(UiTheme.Alpha(col, 80)), null, pos, 6.5, 6.5);
                            dc.DrawEllipse(UiTheme.B(col), null, pos, 3.5, 3.5);
                            double tLeft = ent.LastTime - currentTime;
                            if (tLeft >= 0 && tLeft <= 2.5 && ent.LastTime < session.Duration - 1.5)
                            {
                                double rSize = 7.0 + (2.5 - tLeft) * 3.0;
                                Pen termPen = UiTheme.P(UiTheme.Alpha(col, 210), 1.4);
                                dc.DrawGeometry(null, termPen, PolyGeometry(new Point[]
                                {
                                    new Point(pos.X, pos.Y - rSize),
                                    new Point(pos.X + rSize, pos.Y),
                                    new Point(pos.X, pos.Y + rSize),
                                    new Point(pos.X - rSize, pos.Y)
                                }, true));
                            }
                            drawSmartBadge("msl_" + ent.Id, ent.Name, isMyMissile ? WpnBoldFont : WpnFont, col, col, pos.X, pos.Y, false, 1.0, 10.0);
                        }
                        else
                        {
                            bool isSelectedUnit = (!string.IsNullOrEmpty(followEntityId) && ent.Id == followEntityId) ||
                                                  (string.IsNullOrEmpty(followEntityId) && ent.IsPlayer);

                            double rad = cur.Heading * Math.PI / 180.0;
                            double dx = Math.Sin(rad);
                            double dy = -Math.Cos(rad);
                            if (is3DMode)
                            {
                                double aheadX = cur.X + Math.Sin(rad) * 600.0;
                                double aheadY = cur.Y + Math.Cos(rad) * 600.0;
                                Point pAhead = WorldToScreen3D(aheadX, aheadY, cur.Alt, w, h);
                                double vx = pAhead.X - pos.X;
                                double vy = pAhead.Y - pos.Y;
                                double vLen = Math.Sqrt(vx * vx + vy * vy);
                                if (vLen > 0.5)
                                {
                                    dx = vx / vLen;
                                    dy = vy / vLen;
                                }
                            }


                            if (isSelectedUnit)
                            {
                                // Строгая уголковая рамка фокуса выбранного борта (в стиле MFD / AWACS)
                                Color selCol = UiTheme.Alpha(UiTheme.Text, 220);
                                double box = 16.0;
                                double arm = 5.0;
                                Pen selPen = UiTheme.P(selCol, 1.4);

                                dc.DrawLine(selPen, new Point(pos.X - box, pos.Y - box), new Point(pos.X - box + arm, pos.Y - box));
                                dc.DrawLine(selPen, new Point(pos.X - box, pos.Y - box), new Point(pos.X - box, pos.Y - box + arm));

                                dc.DrawLine(selPen, new Point(pos.X + box, pos.Y - box), new Point(pos.X + box - arm, pos.Y - box));
                                dc.DrawLine(selPen, new Point(pos.X + box, pos.Y - box), new Point(pos.X + box, pos.Y - box + arm));

                                dc.DrawLine(selPen, new Point(pos.X - box, pos.Y + box), new Point(pos.X - box + arm, pos.Y + box));
                                dc.DrawLine(selPen, new Point(pos.X - box, pos.Y + box), new Point(pos.X - box, pos.Y + box - arm));

                                dc.DrawLine(selPen, new Point(pos.X + box, pos.Y + box), new Point(pos.X + box - arm, pos.Y + box));
                                dc.DrawLine(selPen, new Point(pos.X + box, pos.Y + box), new Point(pos.X + box, pos.Y + box - arm));
                            }

                            // Силуэт истребителя: нос, стреловидные крылья и хвостовое оперение
                            Func<double, double, Point> acPt = (f, r) =>
                                new Point(pos.X + dx * f - dy * r, pos.Y + dy * f + dx * r);
                            Point[] acSil = new Point[]
                            {
                                acPt(13.0, 0.0), acPt(-1.0, -3.5), acPt(-2.0, -9.0), acPt(-10.0, -4.0),
                                acPt(-8.0, 0.0), acPt(-10.0, 4.0), acPt(-2.0, 9.0), acPt(-1.0, 3.5)
                            };
                            Geometry acGeo = PolyGeometry(acSil, true);
                            dc.DrawGeometry(UiTheme.B(col), null, acGeo);
                            dc.DrawGeometry(null, UiTheme.P(UiTheme.Alpha(UiTheme.BgDeep, 210), 1), acGeo);
                            Pen vecPen = UiTheme.P(UiTheme.Alpha(col, 150), 1.2);
                            dc.DrawLine(vecPen, pos, new Point(pos.X + dx * 24, pos.Y + dy * 24));

                            string jModeTag;
                            if (jammedTargets.TryGetValue(ent.Id, out jModeTag))
                                drawJamBadge(pos, jModeTag);

                            string vsTag = "";
                            DebriefSample prevS = ent.GetStateAt(Math.Max(ent.FirstTime, currentTime - 1.0));
                            if (prevS != null && currentTime - prevS.Time > 0.2)
                            {
                                double vs = (cur.Alt - prevS.Alt) / (currentTime - prevS.Time);
                                if (vs > 15.0) vsTag = " ▲";
                                else if (vs < -15.0) vsTag = " ▼";
                            }

                            string unitTitle = !string.IsNullOrEmpty(ent.Pilot) && ent.Pilot != "AI Bandit" && ent.Pilot != ent.Name ? ent.Pilot : ent.Name;
                            string label = string.Format("{0}\n{1:F0}m{2} · {3:F0}km/h", unitTitle, cur.Alt, vsTag, cur.Speed * 3.6);
                            Color badgeBorder = isSelectedUnit ? UiTheme.Alpha(UiTheme.Text, 230) : col;
                            drawSmartBadge(ent.Id, label, AcFont, col, badgeBorder, pos.X, pos.Y, false, 1.0, 20.0);
                        }
                    }
                }
            }

            // 4. Живой тактический HUD-виджет в левом верхнем углу планшета
            int myActiveMsl = 0, allyActiveMsl = 0, enemyActiveMsl = 0;
            DebriefEntity activeTracked = null;
            DebriefSample activeTrackedSample = null;

            foreach (DebriefEntity ent in session.Entities)
            {
                DebriefSample st;
                if (!liveById.TryGetValue(ent.Id, out st)) continue;
                if (!string.IsNullOrEmpty(followEntityId) && ent.Id == followEntityId)
                {
                    activeTracked = ent;
                    activeTrackedSample = st;
                }
                else if (string.IsNullOrEmpty(followEntityId) && ent.IsPlayer)
                {
                    activeTracked = ent;
                    activeTrackedSample = st;
                }

                if (ent.Type == "Missile")
                {
                    bool isMine = ent.Pilot != null && ent.Pilot.StartsWith("MY_MISSILE:");
                    if (isMine) myActiveMsl++;
                    else if (ent.Coalition == "Allies") allyActiveMsl++;
                    else enemyActiveMsl++;
                }
            }

            int activeRwrLocks = 0;
            if (activeTracked != null)
            {
                foreach (TacticalBeam bm in session.Beams)
                {
                    // Считаем только те лучи, которые реально рисуются (настоящие захваты РЛС):
                    // иначе HUD показывал бы «захват» от восстановленного луча, которого нет на карте.
                    if (bm.Derived) continue;
                    if (currentTime >= bm.StartTime && currentTime <= bm.EndTime &&
                        bm.Kind == "RWR_SPIKE" && bm.ToName != null && bm.ToName.Equals(activeTracked.Name, StringComparison.OrdinalIgnoreCase))
                        activeRwrLocks++;
                }
            }

            {
                double hx = 12.0, hy = 12.0, hw = 315.0;
                double hh = activeTrackedSample != null ? (activeRwrLocks > 0 ? 102.0 : 86.0) : 52.0;

                dc.DrawRectangle(UiTheme.B(UiTheme.Alpha(UiTheme.BgDeep, 195)), null, new Rect(hx, hy, hw, hh));
                Color hudBorder = activeRwrLocks > 0 ? UiTheme.Alpha(UiTheme.Danger, 220) : UiTheme.Alpha(UiTheme.Accent, 110);
                Pen hudPen = UiTheme.P(hudBorder, activeRwrLocks > 0 ? 1.4 : 1.0);
                dc.DrawRectangle(null, hudPen, new Rect(hx, hy, hw, hh));
                dc.DrawRectangle(UiTheme.B(hudBorder), null, new Rect(hx, hy, 3.0, hh));

                double curY = hy + 7.0;
                if (activeRwrLocks > 0)
                {
                    FormattedText rwrText = UiTheme.TextOf(string.Format("⚠ ЗАХВАТ БОРТА ПО RWR: {0} ИСТОЧН.", activeRwrLocks),
                        HudTitleFont.Face, HudTitleFont.Size, UiTheme.B(UiTheme.Danger), dpi);
                    dc.DrawText(rwrText, new Point(hx + 10.0, curY));
                    curY += 17.0;
                }

                string mslSummary = string.Format("РАКЕТЫ В ВОЗДУХЕ: МОИ {0} · СОЮЗ {1} · ВРАГ {2}", myActiveMsl, allyActiveMsl, enemyActiveMsl);
                FormattedText hdrText = UiTheme.TextOf(mslSummary, HudTitleFont.Face, HudTitleFont.Size, UiTheme.B(UiTheme.Accent), dpi);
                dc.DrawText(hdrText, new Point(hx + 10.0, curY));
                curY += 19.0;

                if (activeTrackedSample != null)
                {
                    double mach = activeTrackedSample.Speed / 315.0;
                    string machStr = mach.ToString("F2", CultureInfo.InvariantCulture);
                    string roleTag = activeTracked.IsPlayer ? "[ВЫ]" : (activeTracked.Coalition == "Allies" ? "[СОЮЗ]" : (activeTracked.Coalition == "Enemies" ? "[ВРАГ]" : "[?]"));
                    string line1 = string.Format("БОРТ {0}: {1}", roleTag, activeTracked.Name);
                    string line2 = string.Format("HDG {0:000}° · ALT {1:F0}m · {2:F0}km/h (M{3})",
                        activeTrackedSample.Heading, activeTrackedSample.Alt, activeTrackedSample.Speed * 3.6, machStr);
                    FormattedText b1 = UiTheme.TextOf(line1, HudBodyFont.Face, HudBodyFont.Size, UiTheme.B(UiTheme.Text), dpi);
                    dc.DrawText(b1, new Point(hx + 10.0, curY));
                    FormattedText b2 = UiTheme.TextOf(line2, HudBodyFont.Face, HudBodyFont.Size, UiTheme.B(UiTheme.TextDim), dpi);
                    dc.DrawText(b2, new Point(hx + 10.0, curY + 17.0));
                    FormattedText b3 = UiTheme.TextOf("Пробел — пауза | Ctrl+ЛКМ — линейка", HudBodyFont.Face, HudBodyFont.Size, UiTheme.B(UiTheme.TextMute), dpi);
                    dc.DrawText(b3, new Point(hx + 10.0, curY + 35.0));
                }
                else
                {
                    FormattedText bOff = UiTheme.TextOf("ВЫБРАННЫЙ БОРТ ВНЕ ВОЗДУХА", HudBodyFont.Face, HudBodyFont.Size, UiTheme.B(UiTheme.TextMute), dpi);
                    dc.DrawText(bOff, new Point(hx + 10.0, curY));
                }
            }

            // 4.5 Метеоплашка: ветер, порывы и время суток из файла сценария.
            // В самом повторе погоды нет, поэтому при отсутствии сценария плашка
            // честно пишет «нет данных», а не рисует выдуманный ветер.
            DrawWeatherPlate(dc, w, h, dpi);



            // 3. Анимированные маркеры взрывов, сбитий и оповещения (с волной детонации и плавным затуханием)
            {
                int evIdx = 0;
                foreach (TacticalEvent ev in session.Events)
                {
                    evIdx++;
                    string evKey = "ev_" + evIdx + "_" + ev.Time.ToString("F1");
                    double age = currentTime - ev.Time;
                    if (ev.Kind == "GROUND_KILL" && currentTime > 1.5 && age >= 0.0 && age <= 5.0 && (Math.Abs(ev.WorldX) > 1.0 || Math.Abs(ev.WorldY) > 1.0))
                    {
                        Point gp = WorldToScreen(ev.WorldX, ev.WorldY, w, h);
                        if (gp.X >= -40 && gp.X <= w + 40 && gp.Y >= -40 && gp.Y <= h + 40)
                        {
                            double fade = age > 3.8 ? ((5.0 - age) / 1.2) : 1.0;
                            if (age < 1.4)
                            {
                                double blastR = 6.0 + age * 26.0;
                                int blastAlpha = Math.Max(0, (int)(220 * (1.0 - age / 1.4)));
                                Pen blastPen = UiTheme.P(Color.FromArgb((byte)blastAlpha, (byte)255, (byte)190, (byte)60), 2.2);
                                dc.DrawEllipse(null, blastPen, gp, blastR, blastR);
                            }
                            Pen kPen = UiTheme.P(Color.FromArgb((byte)(255 * fade), (byte)55, (byte)255, (byte)85), 2.2);
                            dc.DrawLine(kPen, new Point(gp.X - 8, gp.Y - 8), new Point(gp.X + 8, gp.Y + 8));
                            dc.DrawLine(kPen, new Point(gp.X + 8, gp.Y - 8), new Point(gp.X - 8, gp.Y + 8));
                            drawSmartBadge(evKey, "💥 " + ev.Title, EvFont, Color.FromArgb((byte)255, (byte)55, (byte)255, (byte)85), Color.FromArgb((byte)255, (byte)55, (byte)255, (byte)85), gp.X, gp.Y, true, fade, 12.0);
                        }
                        continue;
                    }
                    if (currentTime > 1.5 && age >= 0.0 && age <= 5.0 && (Math.Abs(ev.WorldX) > 1.0 || Math.Abs(ev.WorldY) > 1.0))
                    {
                        Point ep = WorldToScreen(ev.WorldX, ev.WorldY, w, h);
                        if (ep.X < -60 || ep.X > w + 60 || ep.Y < -60 || ep.Y > h + 60) continue;
                        double fade = age > 3.8 ? ((5.0 - age) / 1.2) : 1.0;
                        if (ev.Kind == "KILL")
                        {
                            if (age < 1.5)
                            {
                                double blastR = 8.0 + age * 28.0;
                                int blastAlpha = Math.Max(0, (int)(230 * (1.0 - age / 1.5)));
                                Pen blastPen = UiTheme.P(Color.FromArgb((byte)blastAlpha, (byte)55, (byte)255, (byte)85), 2.2);
                                dc.DrawEllipse(null, blastPen, ep, blastR, blastR);
                            }
                            Pen kPen = UiTheme.P(Color.FromArgb((byte)(255 * fade), (byte)55, (byte)255, (byte)85), 2.2);
                            dc.DrawLine(kPen, new Point(ep.X - 8, ep.Y - 8), new Point(ep.X + 8, ep.Y + 8));
                            dc.DrawLine(kPen, new Point(ep.X + 8, ep.Y - 8), new Point(ep.X - 8, ep.Y + 8));
                            drawSmartBadge(evKey, "★ " + ev.Title, EvFont, Color.FromArgb((byte)255, (byte)55, (byte)255, (byte)85), Color.FromArgb((byte)255, (byte)55, (byte)255, (byte)85), ep.X, ep.Y, true, fade, 12.0);
                        }
                        else if (ev.Kind == "DAMAGE")
                        {
                            Pen dPen = UiTheme.P(UiTheme.Alpha(Colors.Orange, (int)(255 * fade)), 1.8);
                            dc.DrawRectangle(null, dPen, new Rect(ep.X - 8, ep.Y - 8, 16, 16));
                            drawSmartBadge(evKey, "💥 " + ev.Title, EvFont, Colors.Orange, Colors.Orange, ep.X, ep.Y, true, fade, 11.0);
                        }
                        else if (ev.Kind == "MISTAKE" || ev.Kind == "KIA" || ev.Kind == "THREAT")
                        {
                            // CRITICAL — красный (смысловой цвет опасности), остальное — золото.
                            Color ec = ev.Severity == "CRITICAL" ? Color.FromArgb((byte)255, (byte)255, (byte)55, (byte)55) : Colors.Gold;
                            double waveR = 12.0 + ((age % 1.0) * 18.0);
                            int waveA = Math.Max(0, (int)(220 * (1.0 - (age % 1.0)) * fade));
                            Pen ringPen = UiTheme.P(UiTheme.Alpha(ec, waveA), 2);
                            dc.DrawEllipse(null, ringPen, ep, waveR, waveR);
                            drawSmartBadge(evKey, "⚠ " + ev.Title, EvFont, ec, ec, ep.X, ep.Y, true, fade, 15.0);
                        }
                    }
                }
                double surgeElapsed = currentTime - lastJamSurgeTime;
                if (surgeElapsed >= 0.0 && surgeElapsed <= 0.75)
                {
                    // Плавный синусоидальный импульс перепада напряжения (нарастает и мягко затухает без дёргания)
                    double wave = Math.Sin((surgeElapsed / 0.75) * Math.PI);
                    dc.DrawRectangle(UiTheme.B(Color.FromArgb((byte)(16 * wave), (byte)185, (byte)110, (byte)255)), null,
                        new Rect(0, 0, w, h));

                    // Мягкая виньетка по краям экрана и двойная неоновая рамка
                    int edgeAlpha = (int)(110 * wave);
                    Pen outerPen = UiTheme.P(Color.FromArgb((byte)edgeAlpha, (byte)210, (byte)120, (byte)255), 3f);
                    dc.DrawRectangle(null, outerPen, new Rect(1.5, 1.5, w - 4.0, h - 4.0));
                    Pen innerPen = UiTheme.P(Color.FromArgb((byte)(edgeAlpha / 2), (byte)160, (byte)90, (byte)255), 8f);
                    dc.DrawRectangle(null, innerPen, new Rect(5.0, 5.0, w - 11.0, h - 11.0));
                }

                // Информационное оповещение «Внимание: электронная атака!» в верхней центральной части экрана (3.5 сек)
                if (surgeElapsed >= 0.0 && surgeElapsed <= 3.5 && !string.IsNullOrEmpty(lastJamBannerActor))
                {
                    double bannerAlpha = surgeElapsed > 2.7 ? ((3.5 - surgeElapsed) / 0.8) : 1.0;
                    int aText = Math.Max(0, Math.Min(255, (int)(245 * bannerAlpha)));
                    int aBg = Math.Max(0, Math.Min(255, (int)(195 * bannerAlpha)));
                    int aBorder = Math.Max(0, Math.Min(255, (int)(170 * bannerAlpha)));

                    if (aText > 10)
                    {
                        string bannerText = "⚡ " + lastJamBannerActor.ToUpperInvariant();
                        FormattedText bSz = UiTheme.TextOf(bannerText, JamBannerFont.Face, JamBannerFont.Size,
                            UiTheme.B(Color.FromArgb((byte)aText, (byte)235, (byte)185, (byte)255)), dpi);
                        double bx = Math.Max(340.0, (w - bSz.Width) * 0.5);
                        double by = 14.0;
                        Rect bRect = new Rect(bx - 10.0, by, bSz.Width + 20.0, bSz.Height + 8.0);

                        dc.DrawRectangle(UiTheme.B(Color.FromArgb((byte)aBg, (byte)22, (byte)12, (byte)34)), null, bRect);
                        Pen bdPen = UiTheme.P(Color.FromArgb((byte)aBorder, (byte)210, (byte)120, (byte)255), 1.3);
                        dc.DrawRectangle(null, bdPen, bRect);
                        dc.DrawRectangle(UiTheme.B(Color.FromArgb((byte)aText, (byte)215, (byte)130, (byte)255)), null,
                            new Rect(bRect.X, bRect.Y, 3.0, bRect.Height));
                        dc.DrawText(bSz, new Point(bx, by + 4.0));
                    }
                }
                // Линейка: измерение расстояния и азимута по карте (рисуется поверх всех слоёв)
                if (rulerHasA)
                {
                    Point pa = rulerA;
                    Point pb = rulerHasB ? rulerB : pa;
                    if (rulerHasB)
                    {
                        // Линейка — интерфейсный инструмент, поэтому цвет из предупреждающего
                        // токена темы (в GDI-версии был литерал золотого).
                        Pen rp = UiTheme.P(UiTheme.Alpha(UiTheme.Warn, 230), 1.8);
                        rp.DashStyle = DashStyles.Dash;
                        dc.DrawLine(rp, pa, pb);
                    }
                    Brush dotBr = UiTheme.B(UiTheme.Alpha(UiTheme.Warn, 255));
                    dc.DrawEllipse(dotBr, null, pa, 4, 4);
                    if (rulerHasB) dc.DrawEllipse(dotBr, null, pb, 4, 4);
                    if (rulerHasB && pixelsPerMeter > 0)
                    {
                        double mdx = (pb.X - pa.X) / pixelsPerMeter;
                        double mdy = -(pb.Y - pa.Y) / pixelsPerMeter;
                        double distM = Math.Sqrt(mdx * mdx + mdy * mdy);
                        double az = (Math.Atan2(mdx, mdy) * 180.0 / Math.PI + 360.0) % 360.0;
                        string label = distM >= 1000.0
                            ? string.Format("{0:F1} км · {1:000}°", distM / 1000.0, az)
                            : string.Format("{0:F0} м · {1:000}°", distM, az);
                        FormattedText sz = UiTheme.TextOf(label, RulerFont.Face, RulerFont.Size, UiTheme.B(UiTheme.Alpha(UiTheme.Warn, 255)), dpi);
                        double lx = (pa.X + pb.X) * 0.5 - sz.Width * 0.5;
                        double ly = (pa.Y + pb.Y) * 0.5 - sz.Height - 4.0;
                        dc.DrawRectangle(UiTheme.B(UiTheme.Alpha(UiTheme.BgDeep, 210)), null,
                            new Rect(lx - 4.0, ly - 2.0, sz.Width + 8.0, sz.Height + 4.0));
                        dc.DrawText(sz, new Point(lx, ly));
                    }
                }
            }
        }
    }
}
