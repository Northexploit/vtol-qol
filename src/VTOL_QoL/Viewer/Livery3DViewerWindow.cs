using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using Microsoft.Win32;
using ImageBrush = System.Windows.Media.ImageBrush;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

// =========================================================================
// === 3D-ПРОСМОТРЩИК ЛИВРЕЙ (нативный WPF Viewport3D) =====================
// =========================================================================
// Раньше это было WinForms-окно с ElementHost, внутри которого жил WPF-вьюпорт.
// ElementHost из проекта убирается (§14 AGENTS.md), поэтому окно целиком стало
// WPF: шапка ChromeWindow, сцена — прямое содержимое окна. Сам 3D-конвейер
// (облака, дождь, огни, орбитальная камера) перенесён без изменений.
public class Livery3DViewerWindow : VtolQol.Ui.ChromeWindow
{
    // Стартовое положение орбитальной камеры. Раньше значения были продублированы
    // числами: «Сбросить вид» ставил зум 3.2 против стартового 4.0, и камера после
    // сброса оказывалась ближе, чем при открытии окна (находка 7 аудита).
    private const double DefaultOrbitYaw = 45;
    private const double DefaultOrbitPitch = 20;
    private const double DefaultZoom = 4;
    // Модель нормализуется до габарита 2.0 (см. NormalizeToUnitCube), т.е. половина
    // габарита — 1.0: камера ближе 1.6 оказывается внутри корпуса, и пользователь
    // видит изнанку/чёрные полигоны (находка 8 аудита).
    private const double MinZoom = 1.6;

    // Сцена (фон + вьюпорт + передний план) — содержимое окна.
    private Grid sceneGrid;
    private System.Windows.Controls.Viewport3D viewport;
    private System.Windows.Media.Media3D.PerspectiveCamera camera;
    private System.Windows.Media.Media3D.GeometryModel3D model;
    private System.Windows.Media.ImageBrush textureBrush;
    private LiveryEntry entry;
    private System.Windows.Point lastMouse;
    private bool dragging = false;
    private double orbitYaw = DefaultOrbitYaw, orbitPitch = DefaultOrbitPitch, zoomDist = DefaultZoom;

    private VtolQol.Ui.UiDropDown cmbModelSelect;
    private System.Windows.Controls.TextBlock lblMissingModel;
    private System.Windows.Media.Media3D.ModelVisual3D modelVisual;
    private System.Windows.Media.Media3D.ModelVisual3D cloudsVisual;
    private System.Windows.Media.Media3D.ModelVisual3D rainVisual;
    private System.Windows.Media.Media3D.ModelVisual3D aircraftLightsVisual;
    private List<System.Windows.Media.SolidColorBrush> strobeBrushes = new List<System.Windows.Media.SolidColorBrush>();
    private List<System.Windows.Media.Media3D.PointLight> strobePointLights = new List<System.Windows.Media.Media3D.PointLight>();
    private DispatcherTimer navLightTimer;
    private int strobePhaseTick = 0;
    private bool navLightsEnabled = true;
    private bool strobeLightsEnabled = true;
    private bool landingLightEnabled = true;
    private System.Windows.Media.Media3D.TranslateTransform3D rainDropTransform;
    private System.Windows.Media.SolidColorBrush rainMatBrush;
    private System.Windows.Media.Media3D.Model3DGroup lightGroup;
    private System.Windows.Controls.Canvas bgCanvas;
    private System.Windows.Controls.Canvas fgCanvas;
    private int lightPreset = 0; // 0 = Студия, 1 = Солнце, 2 = Ночь

    // Борт ливреи не определён: в списке показан FA-26B как догадка, а не как выбор
    // пользователя (находка 6 аудита) — в объект ливреи его не записываем.
    private bool aircraftUnknown;
    // Предупреждение поверх сцены (сбой текстуры / неопределённый борт). Модальное
    // окно на каждое переключение UV-слоя только мешало бы (находки 4 и 6).
    private System.Windows.Controls.TextBlock lblSceneNote;
    private string sceneNoteTexture = "";
    private string sceneNoteAircraft = "";
    private string reportedBadTexture; // путь текстуры, о сбое чтения которой уже сказали
    // Своя текстура из «Открыть свою текстуру»: переживает перезагрузку модели,
    // иначе она пропадала при первом же переключении UV/Flip/борта (находка 3).
    private System.Windows.Media.ImageBrush customTextureBrush;
    // Декоративные слои фона (дымка, солнце, лучи, молнии): пересобираются каждый
    // кадр, в отличие от облачных контейнеров, которые только двигаются (находка 5).
    private List<System.Windows.UIElement> decorLayers = new List<System.Windows.UIElement>();
    private System.Windows.Controls.Canvas bgShaftsLayer; // слой солнечных лучей: создаётся один раз

    private class CloudBank3D
    {
        public double Yaw, Pitch, Dist, SpeedYaw, Scale;
        public System.Windows.Controls.Canvas Visual;
    }

    private class PassThroughCloud
    {
        public double Progress; // 0.0 -> 1.0 (пролёт мимо/сквозь самолёт)
        public double OffsetX, OffsetY, Speed, Scale;
        public System.Windows.Controls.Canvas Visual;
    }

    private List<CloudBank3D> activeCloudBanks = new List<CloudBank3D>();
    private List<PassThroughCloud> passClouds = new List<PassThroughCloud>();
    private DispatcherTimer cloudAnimTimer;

    // Поля для ночной грозы (lightPreset == 3)
    private System.Windows.Media.Media3D.DirectionalLight stormFlashLight;
    private double lightningFlashAlpha = 0.0; // 0.0 -> 1.0 (яркость текущей вспышки)
    private int lightningPulsesLeft = 0;
    private double lightningYaw = 215.0;
    private double lightningPitch = 8.0;
    private int lightningTicksUntilNext = 90;
    private int lightningSeed = 1337;
    private double rainPhase = 0.0;




    public Livery3DViewerWindow(LiveryEntry liveryEntry)
    {
        entry = liveryEntry;

        Title = "VTOL QoL — 3D просмотр ливреи: " + liveryEntry.Name;
        Caption = "3D-ПРОСМОТР ЛИВРЕИ";
        Width = 860;
        Height = 680;
        MinWidth = 700;
        MinHeight = 520;
        ShowMaximize = true;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        // Сцена: фон (Canvas с облаками/молнией), вьюпорт и передний план
        // (дождь/вспышки). Раньше всё это лежало в ElementHost, теперь — прямо
        // в содержимом окна.
        sceneGrid = new Grid();
        sceneGrid.Background = new SolidColorBrush(Color.FromRgb(26, 31, 35));

        bgCanvas = new Canvas();
        bgCanvas.IsHitTestVisible = false;
        sceneGrid.Children.Add(bgCanvas);

        viewport = new Viewport3D();
        viewport.IsHitTestVisible = false;
        sceneGrid.Children.Add(viewport);

        fgCanvas = new Canvas();
        fgCanvas.IsHitTestVisible = false;
        sceneGrid.Children.Add(fgCanvas);

        sceneGrid.SizeChanged += (s, e) => RenderBackgroundDecor();

        // Нижняя панель: две строки переключателей (в одну они не помещались —
        // §10.2 AGENTS.md). Координаты сохранены 1:1 с WinForms-версией.
        Canvas bottom = new Canvas();
        bottom.Height = 74;
        bottom.Background = VtolQol.Ui.UiTheme.GlassLoBrush;
        bottom.ClipToBounds = true;

        VtolQol.Ui.GlowButton btnTexture = MakeButton("Открыть свою текстуру", VtolQol.Ui.BtnKind.Ghost, VtolQol.Ui.UiTheme.Cyan, 10, 6, 175, 28);
        btnTexture.Click += delegate { OpenCustomTexture(); };
        bottom.Children.Add(btnTexture);

        VtolQol.Ui.GlowButton btnReset = MakeButton("Сбросить вид", VtolQol.Ui.BtnKind.Quiet, VtolQol.Ui.UiTheme.TextDim, 195, 6, 110, 28);
        // «Сброс» обязан вернуть ровно стартовое положение камеры: раньше здесь
        // стояло 45/20/3.2 против 45/20/4 в полях (находка 7 аудита).
        btnReset.Click += delegate { orbitYaw = DefaultOrbitYaw; orbitPitch = DefaultOrbitPitch; zoomDist = DefaultZoom; UpdateCamera(); };
        bottom.Children.Add(btnReset);

        TextBlock lblModel = new TextBlock();
        lblModel.Text = "Борт:";
        lblModel.FontSize = VtolQol.Ui.UiTheme.SmallSize;
        lblModel.Foreground = VtolQol.Ui.UiTheme.TextDimBrush;
        Canvas.SetLeft(lblModel, 315);
        // Подпись центрируем по строке поля борта (top=8, height=26): раньше она
        // стояла на 11 и сидела на 3.5 px выше центра (находка 17 аудита).
        Canvas.SetTop(lblModel, 8 + (26 - 13) / 2.0);
        bottom.Children.Add(lblModel);

        string[] planes = new string[] { "FA-26B", "F-45A", "AV-42C", "AH-94", "T-55", "EF-24G" };
        cmbModelSelect = new VtolQol.Ui.UiDropDown();
        cmbModelSelect.Width = 115;
        cmbModelSelect.Height = 26;
        Canvas.SetLeft(cmbModelSelect, 360);
        Canvas.SetTop(cmbModelSelect, 8);

        List<string> planeList = new List<string>();
        foreach (string pl in planes) planeList.Add(pl);
        int foundIdx = Array.IndexOf(planes, entry.Aircraft);
        // «Не определен» (его ставит LiveryParser.ParseFolder) не борт: в списке
        // окажется индекс 0 — FA-26B. Это догадка, и она показывается подсказкой и
        // строкой на сцене, но в объект ливреи не записывается (находка 6 аудита).
        aircraftUnknown = (foundIdx < 0);
        cmbModelSelect.SetItems(planeList, aircraftUnknown ? 0 : foundIdx);
        if (aircraftUnknown)
            cmbModelSelect.ToolTip = "Борт ливреи не определён — выбран FA-26B как догадка. Выберите борт в списке.";
        cmbModelSelect.SelectionChanged += delegate
        {
            // Реальный выбор пользователя: только теперь подменяем борт и пишем
            // маппинг; догадку в ливрею не записываем (находка 6 аудита).
            aircraftUnknown = false;
            cmbModelSelect.ToolTip = null;
            sceneNoteAircraft = "";
            RefreshSceneNote();
            entry.Aircraft = cmbModelSelect.SelectedText;
            LiveryParser.SaveUserAircraftMapping(entry.FolderPath, entry.Aircraft);
            LoadModelAndTexture();
        };
        bottom.Children.Add(cmbModelSelect);

        VtolQol.Ui.GlowButton btnUvLayer = MakeButton("UV слой", VtolQol.Ui.BtnKind.Ghost, VtolQol.Ui.UiTheme.Purple, 485, 6, 80, 28);
        btnUvLayer.Click += delegate
        {
            FbxLoader.UseSecondUV = !FbxLoader.UseSecondUV;
            RefreshUvButton(btnUvLayer);
            LoadModelAndTexture();
        };
        bottom.Children.Add(btnUvLayer);

        VtolQol.Ui.GlowButton btnFlipY = MakeButton("Flip Y", VtolQol.Ui.BtnKind.Ghost, VtolQol.Ui.UiTheme.Purple, 572, 6, 70, 28);
        btnFlipY.Click += delegate
        {
            FbxLoader.FlipUVY = !FbxLoader.FlipUVY;
            RefreshFlipButton(btnFlipY);
            LoadModelAndTexture();
        };
        bottom.Children.Add(btnFlipY);

        VtolQol.Ui.GlowButton btnLight = MakeButton("Свет", VtolQol.Ui.BtnKind.Ghost, VtolQol.Ui.UiTheme.Warn, 648, 6, 72, 28);
        btnLight.Click += delegate
        {
            lightPreset = (lightPreset + 1) % 4;
            RefreshLightButton(btnLight);
            ApplyLightingPreset();
        };
        bottom.Children.Add(btnLight);
        // Первая строка панели: раскладываем последовательно с адаптивными
        // зазорами. Фиксированные координаты при сужении окна давали наложение
        // и выход за панель (проба ловила OVERLAP 24 px и OUT_OF_PARENT 20 px).
        bottom.SizeChanged += delegate { LayoutBottomRow(bottom, btnTexture, btnReset, lblModel, cmbModelSelect, btnUvLayer, btnFlipY, btnLight); };
        // кнопка вылезала за панель на 20 px.

        // Начальное состояние показываем сразу: по умолчанию включены второй UV-слой
        // и Flip Y, а «Свет» стоит на пресете «Студия» (находка 10 аудита).
        RefreshUvButton(btnUvLayer);
        RefreshFlipButton(btnFlipY);
        RefreshLightButton(btnLight);

        VtolQol.Ui.GlowButton btnNavToggle = MakeButton("NAV", VtolQol.Ui.BtnKind.Glow, VtolQol.Ui.UiTheme.Accent, 10, 40, 46, 28);
        btnNavToggle.Click += delegate
        {
            navLightsEnabled = !navLightsEnabled;
            btnNavToggle.Kind = navLightsEnabled ? VtolQol.Ui.BtnKind.Glow : VtolQol.Ui.BtnKind.Quiet;
            btnNavToggle.AccentColor = navLightsEnabled ? VtolQol.Ui.UiTheme.Accent : VtolQol.Ui.UiTheme.TextMute;
            if (lastLoadedMeshData != null) BuildAircraftLights(lastLoadedMeshData);
        };
        bottom.Children.Add(btnNavToggle);

        VtolQol.Ui.GlowButton btnStrobeToggle = MakeButton("STRB", VtolQol.Ui.BtnKind.Glow, VtolQol.Ui.UiTheme.Accent, 64, 40, 50, 28);
        btnStrobeToggle.Click += delegate
        {
            strobeLightsEnabled = !strobeLightsEnabled;
            btnStrobeToggle.Kind = strobeLightsEnabled ? VtolQol.Ui.BtnKind.Glow : VtolQol.Ui.BtnKind.Quiet;
            btnStrobeToggle.AccentColor = strobeLightsEnabled ? VtolQol.Ui.UiTheme.Accent : VtolQol.Ui.UiTheme.TextMute;
            if (lastLoadedMeshData != null) BuildAircraftLights(lastLoadedMeshData);
        };
        bottom.Children.Add(btnStrobeToggle);

        VtolQol.Ui.GlowButton btnLandToggle = MakeButton("LAND", VtolQol.Ui.BtnKind.Glow, VtolQol.Ui.UiTheme.Accent, 122, 40, 52, 28);
        btnLandToggle.Click += delegate
        {
            landingLightEnabled = !landingLightEnabled;
            btnLandToggle.Kind = landingLightEnabled ? VtolQol.Ui.BtnKind.Glow : VtolQol.Ui.BtnKind.Quiet;
            btnLandToggle.AccentColor = landingLightEnabled ? VtolQol.Ui.UiTheme.Accent : VtolQol.Ui.UiTheme.TextMute;
            if (lastLoadedMeshData != null) BuildAircraftLights(lastLoadedMeshData);
        };
        bottom.Children.Add(btnLandToggle);

        TextBlock lblHint = new TextBlock();
        // Подсказка обещала «ПКМ — сдвиг», но правой кнопки в обработчиках нет вовсе:
        // подпись врала. Оставляем только то, что действительно работает.
        lblHint.Text = "ЛКМ — вращение, колесо — зум";
        lblHint.FontSize = VtolQol.Ui.UiTheme.SmallSize;
        lblHint.Foreground = VtolQol.Ui.UiTheme.TextMuteBrush;
        Canvas.SetLeft(lblHint, 186);
        // Центр по строке кнопок (top=40, height=28): раньше подпись стояла на 45 и
        // висела на 2.5 px выше центра кнопок (находка 17 аудита).
        Canvas.SetTop(lblHint, 40 + (28 - 13) / 2.0);
        bottom.Children.Add(lblHint);

        DockPanel root = new DockPanel();
        DockPanel.SetDock(bottom, Dock.Bottom);
        root.Children.Add(bottom);
        root.Children.Add(sceneGrid);
        Content = root;

        sceneGrid.MouseLeftButtonDown += delegate(object s, System.Windows.Input.MouseButtonEventArgs e)
        {
            dragging = true;
            lastMouse = e.GetPosition(sceneGrid);
            sceneGrid.CaptureMouse();
        };
        sceneGrid.MouseLeftButtonUp += delegate(object s, System.Windows.Input.MouseButtonEventArgs e)
        {
            dragging = false;
            sceneGrid.ReleaseMouseCapture();
        };
        // Потеря захвата (Alt+Tab, диалог поверх, другое окно перехватило мышь)
        // раньше оставляла dragging = true, и сцена крутилась от простого движения
        // курсора без нажатой кнопки (находка 9 аудита).
        sceneGrid.LostMouseCapture += delegate { dragging = false; };
        sceneGrid.MouseMove += delegate(object s, System.Windows.Input.MouseEventArgs e)
        {
            if (!dragging) return;
            Point pos = e.GetPosition(sceneGrid);
            orbitYaw -= (pos.X - lastMouse.X) * 0.45;
            orbitPitch += (pos.Y - lastMouse.Y) * 0.45;
            if (orbitPitch > 89) orbitPitch = 89;
            if (orbitPitch < -89) orbitPitch = -89;
            lastMouse = pos;
            UpdateCamera();
        };
        sceneGrid.MouseWheel += delegate(object s, System.Windows.Input.MouseWheelEventArgs e)
        {
            zoomDist -= e.Delta / 240.0;
            // Ближе 1.6 камера оказывалась ВНУТРИ корпуса (модель нормализована до
            // габарита 2.0), и пользователь видел изнанку/чёрные полигоны —
            // выглядело как «модель сломалась» (находка 8 аудита).
            if (zoomDist < MinZoom) zoomDist = MinZoom;
            if (zoomDist > 30) zoomDist = 30;
            UpdateCamera();
        };

        Closed += delegate
        {
            if (cloudAnimTimer != null) { cloudAnimTimer.Stop(); cloudAnimTimer = null; }
            if (navLightTimer != null) { navLightTimer.Stop(); navLightTimer = null; }
            // Сцену, разобранный меш и кэш разбора отпускаем сразу: иначе десятки
            // мегабайт геометрии и текстур висели до сборки мусора (находка 16).
            model = null;
            modelVisual = null;
            aircraftLightsVisual = null;
            textureBrush = null;
            customTextureBrush = null;
            lastLoadedMeshData = null;
            FbxLoader.ClearCache();
        };

        InitScene();
        // Для модели берём фактический выбор из списка, а не entry.Aircraft: у ливреи
        // с неопределённым бортом там «Не определен», и модель бы не нашлась
        // (находка 6 аудита). В объект ливреи догадка не пишется.
        LoadModelAndTexture();

        // §10.1 AGENTS.md: раскладку применяем и в конце конструктора, и на ресайз
        // (SizeChanged повешен выше). На минимальной ширине зазоры ужимаются до 4 px,
        // и строка не выходит за панель — это проверяет --ui-probe.
        LayoutBottomRow(bottom, btnTexture, btnReset, lblModel, cmbModelSelect, btnUvLayer, btnFlipY, btnLight);
    }

    // Кнопка нижней панели с координатами WinForms-версии (лежат на Canvas,
    // поэтому позиции задаются явно — так сохраняется точная раскладка).
    // Раскладка первой строки нижней панели: слева направо с одинаковыми
    // зазорами. Если места не хватает, зазор ужимается до 6 px, а затем до 4 px —
    // так строка укладывается и на минимальной ширине окна без наложений.
    private void LayoutBottomRow(Canvas host, params FrameworkElement[] items)
    {
        if (host == null || items == null || items.Length == 0) return;
        double avail = host.ActualWidth;
        // До первой раскладки ActualWidth ещё 0: берём штатную ширину окна, чтобы
        // позиции были посчитаны уже в конструкторе (вызов в его конце).
        if (avail <= 1.0 && Width > 1.0 && !double.IsNaN(Width)) avail = Width;
        if (avail <= 1.0) return;

        double fixedW = 0.0;
        foreach (FrameworkElement el in items)
        {
            if (el == null) continue;
            fixedW += ItemWidth(el);
        }

        int gaps = items.Length - 1;
        double gap = gaps > 0 ? (avail - 10.0 - fixedW) / gaps : 0.0;
        if (gap > 14.0) gap = 14.0;
        if (gap < 4.0) gap = 4.0;

        double x = 10.0;
        foreach (FrameworkElement el in items)
        {
            if (el == null) continue;
            Canvas.SetLeft(el, x);
            x += ItemWidth(el) + gap;
        }
    }

    // Ширина элемента строки. До первой раскладки у подписи «Борт:» (она без явного
    // Width) ActualWidth = 0, и без собственного замера соседи съехали бы на её 28 px —
    // именно поэтому раскладку нельзя было считать в конструкторе окна.
    private static double ItemWidth(FrameworkElement el)
    {
        if (el == null) return 0.0;
        if (el.Width > 0 && !double.IsNaN(el.Width)) return el.Width;
        if (el.ActualWidth > 0) return el.ActualWidth;
        try
        {
            el.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            if (el.DesiredSize.Width > 0) return el.DesiredSize.Width;
        }
        catch { }
        return 0.0;
    }

    private static VtolQol.Ui.GlowButton MakeButton(string text, VtolQol.Ui.BtnKind kind, Color accent, double left, double top, double width, double height)
    {
        VtolQol.Ui.GlowButton b = new VtolQol.Ui.GlowButton();
        b.Content = text;
        b.Kind = kind;
        b.AccentColor = accent;
        b.Width = width;
        b.Height = height;
        Canvas.SetLeft(b, left);
        Canvas.SetTop(b, top);
        return b;
    }

    // Состояние тумблера показываем так же, как у NAV/STRB/LAND: включён — Glow с
    // цветным акцентом, выключен — Quiet с приглушённым. Раньше «UV слой», «Flip Y»
    // и «Свет» выглядели одинаково в любом положении, и понять, что включено, было
    // нельзя (находка 10 аудита). Подписи не удлиняем: на минимальной ширине 700 px
    // первая строка панели уже упирается в зазор 4 px, и «Свет: Гроза» не влезет.
    // Поэтому подробности (какой слой/пресет) — в подсказке кнопки.
    private static void RefreshToggleState(VtolQol.Ui.GlowButton btn, bool on, Color onColor, string tooltip)
    {
        if (btn == null) return;
        btn.Kind = on ? VtolQol.Ui.BtnKind.Glow : VtolQol.Ui.BtnKind.Quiet;
        btn.AccentColor = on ? onColor : VtolQol.Ui.UiTheme.TextMute;
        btn.ToolTip = tooltip;
    }

    private static void RefreshUvButton(VtolQol.Ui.GlowButton btn)
    {
        // «UV-слой» означает: включён ли ВТОРОЙ слой развёртки.
        RefreshToggleState(btn, FbxLoader.UseSecondUV, VtolQol.Ui.UiTheme.Purple,
            FbxLoader.UseSecondUV ? "UV-слой: второй (нажат — вернуть первый)" : "UV-слой: первый (нажат — взять второй)");
    }

    private static void RefreshFlipButton(VtolQol.Ui.GlowButton btn)
    {
        RefreshToggleState(btn, FbxLoader.FlipUVY, VtolQol.Ui.UiTheme.Purple,
            FbxLoader.FlipUVY ? "Flip Y: включён (текстура перевёрнута по Y)" : "Flip Y: выключен");
    }

    private void RefreshLightButton(VtolQol.Ui.GlowButton btn)
    {
        // Четыре пресета показываем цветом акцента и подсказкой: подпись кнопки
        // 72 px, название пресета в неё не влезает (находка 10 аудита).
        string[] names = new string[] { "Студия", "Солнце", "Ночь", "Гроза" };
        Color[] colors = new Color[] { VtolQol.Ui.UiTheme.TextDim, VtolQol.Ui.UiTheme.Warn, VtolQol.Ui.UiTheme.Cyan, VtolQol.Ui.UiTheme.Purple };
        int idx = (lightPreset < 0 || lightPreset >= names.Length) ? 0 : lightPreset;
        if (btn == null) return;
        btn.Kind = idx == 0 ? VtolQol.Ui.BtnKind.Ghost : VtolQol.Ui.BtnKind.Glow;
        btn.AccentColor = colors[idx];
        btn.ToolTip = "Свет: " + names[idx] + " (нажатие — следующий пресет)";
    }

    // Предупреждение поверх сцены вместо модального окна: модальный диалог на каждое
    // переключение UV-слоя только раздражал бы, а текстурный сбой и неопределённый
    // борт надо сказать один раз на причину (находки 4 и 6 аудита).
    private void RefreshSceneNote()
    {
        if (sceneGrid == null) return;
        string text = sceneNoteAircraft ?? "";
        if (!string.IsNullOrEmpty(sceneNoteTexture))
            text = string.IsNullOrEmpty(text) ? sceneNoteTexture : text + " " + sceneNoteTexture;
        if (text.Length == 0)
        {
            if (lblSceneNote != null) sceneGrid.Children.Remove(lblSceneNote);
            return;
        }
        if (lblSceneNote == null)
        {
            lblSceneNote = new System.Windows.Controls.TextBlock();
            lblSceneNote.FontSize = VtolQol.Ui.UiTheme.SmallSize;
            lblSceneNote.Foreground = VtolQol.Ui.UiTheme.WarnBrush;
            lblSceneNote.TextWrapping = System.Windows.TextWrapping.Wrap;
            lblSceneNote.Margin = new System.Windows.Thickness(16);
            lblSceneNote.VerticalAlignment = System.Windows.VerticalAlignment.Bottom;
            lblSceneNote.IsHitTestVisible = false;
        }
        lblSceneNote.Text = text;
        if (!sceneGrid.Children.Contains(lblSceneNote)) sceneGrid.Children.Add(lblSceneNote);
    }

    // Подробные строки разбора (LIGHTS_NORM/LIGHT_SNAP) — только по настройке
    // VerboseFbx=1: раньше они синхронно писались в лог на каждый маркер огня при
    // каждом переключении UV/Flip/борта (находка 13 аудита).
    private static bool FbxVerbose()
    {
        return SettingsManager.Get("VerboseFbx", "0") == "1";
    }

    private void InitScene()
    {
        camera = new System.Windows.Media.Media3D.PerspectiveCamera();
        camera.FieldOfView = 45;
        viewport.Camera = camera;

        System.Windows.Media.Media3D.ModelVisual3D lightVisual = new System.Windows.Media.Media3D.ModelVisual3D();
        lightGroup = new System.Windows.Media.Media3D.Model3DGroup();
        lightVisual.Content = lightGroup;
        viewport.Children.Add(lightVisual);

        ApplyLightingPreset();
        UpdateCamera();
    }

    private void ApplyLightingPreset()
    {
        if (lightGroup == null) return;
        lightGroup.Children.Clear();
        if (fgCanvas != null) fgCanvas.Children.Clear();
        System.Windows.Controls.Grid grid = sceneGrid;

        if (lightPreset == 0)
        {
            System.Windows.Media.RadialGradientBrush rad = new System.Windows.Media.RadialGradientBrush(
                System.Windows.Media.Color.FromRgb(34, 42, 46),
                System.Windows.Media.Color.FromRgb(18, 22, 24));
            grid.Background = rad;

            lightGroup.Children.Add(new System.Windows.Media.Media3D.AmbientLight(System.Windows.Media.Color.FromRgb(95, 102, 110)));
            lightGroup.Children.Add(new System.Windows.Media.Media3D.DirectionalLight(
                System.Windows.Media.Color.FromRgb(255, 248, 235),
                new System.Windows.Media.Media3D.Vector3D(-1.2, -2.0, -1.5)));
            lightGroup.Children.Add(new System.Windows.Media.Media3D.DirectionalLight(
                System.Windows.Media.Color.FromRgb(150, 180, 220),
                new System.Windows.Media.Media3D.Vector3D(1.8, -0.5, 1.0)));
            lightGroup.Children.Add(new System.Windows.Media.Media3D.DirectionalLight(
                System.Windows.Media.Color.FromRgb(130, 145, 165),
                new System.Windows.Media.Media3D.Vector3D(0.3, 1.4, 1.8)));
        }
        else if (lightPreset == 1)
        {
            System.Windows.Media.LinearGradientBrush sky = new System.Windows.Media.LinearGradientBrush();
            sky.StartPoint = new System.Windows.Point(0.5, 0);
            sky.EndPoint = new System.Windows.Point(0.5, 1);
            sky.GradientStops.Add(new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(16, 44, 84), 0.0));
            sky.GradientStops.Add(new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(42, 92, 148), 0.52));
            sky.GradientStops.Add(new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(118, 162, 202), 0.85));
            sky.GradientStops.Add(new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(176, 198, 214), 1.0));
            grid.Background = sky;


            lightGroup.Children.Add(new System.Windows.Media.Media3D.AmbientLight(System.Windows.Media.Color.FromRgb(90, 105, 125)));
            lightGroup.Children.Add(new System.Windows.Media.Media3D.DirectionalLight(
                System.Windows.Media.Color.FromRgb(255, 244, 214),
                new System.Windows.Media.Media3D.Vector3D(1.5, -2.2, -1.2)));
            lightGroup.Children.Add(new System.Windows.Media.Media3D.DirectionalLight(
                System.Windows.Media.Color.FromRgb(125, 165, 215),
                new System.Windows.Media.Media3D.Vector3D(-1.2, -0.8, 1.4)));
            lightGroup.Children.Add(new System.Windows.Media.Media3D.DirectionalLight(
                System.Windows.Media.Color.FromRgb(105, 100, 90),
                new System.Windows.Media.Media3D.Vector3D(0.0, 2.0, 0.0)));
        }
        else if (lightPreset == 2)
        {
            System.Windows.Media.LinearGradientBrush night = new System.Windows.Media.LinearGradientBrush();
            night.StartPoint = new System.Windows.Point(0.5, 0);
            night.EndPoint = new System.Windows.Point(0.5, 1);
            night.GradientStops.Add(new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(7, 10, 18), 0.0));
            night.GradientStops.Add(new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(14, 22, 38), 1.0));
            grid.Background = night;

            lightGroup.Children.Add(new System.Windows.Media.Media3D.AmbientLight(System.Windows.Media.Color.FromRgb(42, 52, 68)));
            lightGroup.Children.Add(new System.Windows.Media.Media3D.DirectionalLight(
                System.Windows.Media.Color.FromRgb(195, 220, 255),
                new System.Windows.Media.Media3D.Vector3D(-1.2, -2.2, -1.0)));
            lightGroup.Children.Add(new System.Windows.Media.Media3D.DirectionalLight(
                System.Windows.Media.Color.FromRgb(70, 110, 160),
                new System.Windows.Media.Media3D.Vector3D(1.5, 0.5, 1.5)));
        }
        else
        {
            // 3: Ночная гроза (свинцовое небо + вспышки 3D-молний на самолёте)
            System.Windows.Media.LinearGradientBrush stormSky = new System.Windows.Media.LinearGradientBrush();
            stormSky.StartPoint = new System.Windows.Point(0.5, 0);
            stormSky.EndPoint = new System.Windows.Point(0.5, 1);
            stormSky.GradientStops.Add(new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(9, 12, 19), 0.0));
            stormSky.GradientStops.Add(new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(18, 25, 36), 0.65));
            stormSky.GradientStops.Add(new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(26, 35, 48), 1.0));
            grid.Background = stormSky;

            lightGroup.Children.Add(new System.Windows.Media.Media3D.AmbientLight(System.Windows.Media.Color.FromRgb(32, 40, 52)));
            lightGroup.Children.Add(new System.Windows.Media.Media3D.DirectionalLight(
                System.Windows.Media.Color.FromRgb(95, 125, 165),
                new System.Windows.Media.Media3D.Vector3D(-1.0, -2.0, -1.0)));
            lightGroup.Children.Add(new System.Windows.Media.Media3D.DirectionalLight(
                System.Windows.Media.Color.FromRgb(45, 65, 95),
                new System.Windows.Media.Media3D.Vector3D(1.5, 0.8, 1.2)));

            // Динамический источник света от вспышки молнии (в обычное время выключен = 0,0,0)
            stormFlashLight = new System.Windows.Media.Media3D.DirectionalLight(
                System.Windows.Media.Color.FromRgb(0, 0, 0),
                new System.Windows.Media.Media3D.Vector3D(0.5, -1.5, -1.0));
            lightGroup.Children.Add(stormFlashLight);
        }
        if (lastLoadedMeshData != null)
            BuildAircraftLights(lastLoadedMeshData);
        UpdateVolumetricClouds();
        RenderBackgroundDecor();

    }
    private System.Windows.Controls.Canvas BuildCumulusCloudElement(double scale, bool isPassThrough, bool isStorm = false)
    {
        System.Windows.Controls.Canvas cloud = new System.Windows.Controls.Canvas();
        cloud.Width = 960 * scale;
        cloud.Height = 380 * scale;
        cloud.IsHitTestVisible = false;

        // Широкий многослойный облачный фронт (28 пересекающихся клубов без резких границ "отдельных плюшек")
        double[,] puffs = new double[,]
        {
            // Нижняя плотная теневая основа (широкое основание гряды)
            { 160, 255, 190, 72, 1, 135 },
            { 310, 262, 220, 78, 1, 150 },
            { 480, 265, 240, 82, 1, 155 },
            { 650, 260, 215, 76, 1, 145 },
            { 800, 252, 185, 68, 1, 130 },
            { 240, 240, 210, 75, 1, 130 },
            { 400, 242, 230, 80, 1, 140 },
            { 570, 242, 225, 78, 1, 140 },
            { 730, 240, 195, 72, 1, 130 },

            // Широкая средняя облачная пелена (соединяет всё в единый массив)
            { 130, 215, 180, 95,  0, 175 },
            { 250, 195, 210, 115, 0, 205 },
            { 390, 180, 235, 130, 0, 225 },
            { 540, 182, 240, 132, 0, 225 },
            { 685, 195, 210, 115, 0, 205 },
            { 820, 215, 175, 92,  0, 170 },
            { 320, 205, 220, 118, 0, 210 },
            { 470, 202, 245, 125, 0, 220 },
            { 615, 205, 220, 118, 0, 210 },

            // Верхние пушистые кучевые гребни
            { 220, 155, 145, 95,  0, 205 },
            { 330, 130, 165, 112, 0, 230 },
            { 450, 112, 185, 125, 0, 242 },
            { 565, 122, 175, 118, 0, 235 },
            { 670, 148, 150, 98,  0, 210 },
            { 400, 145, 170, 108, 0, 225 },
            { 515, 142, 175, 110, 0, 228 },
            { 485, 88,  130, 92,  0, 225 },
            { 375, 102, 120, 86,  0, 210 },
            { 595, 100, 125, 88,  0, 212 }
        };

        double alphaMul = isPassThrough ? 0.58 : 1.0;

        for (int i = 0; i < puffs.GetLength(0); i++)
        {
            double cx = puffs[i, 0] * scale;
            double cy = puffs[i, 1] * scale;
            double rx = puffs[i, 2] * scale;
            double ry = puffs[i, 3] * scale;
            bool isShadow = (puffs[i, 4] > 0.5);
            byte maxAlpha = (byte)(puffs[i, 5] * alphaMul);

            byte r = isStorm ? (isShadow ? (byte)16 : (byte)36) : (isShadow ? (byte)138 : (byte)255);
            byte g = isStorm ? (isShadow ? (byte)21 : (byte)45) : (isShadow ? (byte)162 : (byte)254);
            byte b = isStorm ? (isShadow ? (byte)30 : (byte)62) : (isShadow ? (byte)192 : (byte)252);


            System.Windows.Media.RadialGradientBrush rg = new System.Windows.Media.RadialGradientBrush();
            rg.GradientOrigin = new System.Windows.Point(0.45, 0.35);
            rg.Center = new System.Windows.Point(0.5, 0.5);
            rg.GradientStops.Add(new System.Windows.Media.GradientStop(
                System.Windows.Media.Color.FromArgb(maxAlpha, r, g, b), 0.0));
            rg.GradientStops.Add(new System.Windows.Media.GradientStop(
                System.Windows.Media.Color.FromArgb((byte)(maxAlpha * 0.58), r, g, b), 0.45));
            rg.GradientStops.Add(new System.Windows.Media.GradientStop(
                System.Windows.Media.Color.FromArgb((byte)(maxAlpha * 0.16), r, g, b), 0.76));
            rg.GradientStops.Add(new System.Windows.Media.GradientStop(
                System.Windows.Media.Color.FromArgb(0, r, g, b), 1.0));
            rg.Freeze();

            System.Windows.Shapes.Ellipse el = new System.Windows.Shapes.Ellipse()
            {
                Width = rx * 2.0,
                Height = ry * 2.0,
                Fill = rg
            };
            System.Windows.Controls.Canvas.SetLeft(el, cx - rx);
            System.Windows.Controls.Canvas.SetTop(el, cy - ry);
            cloud.Children.Add(el);
        }

        return cloud;
    }

    private void UpdateVolumetricClouds()
    {
        if (cloudAnimTimer != null)
        {
            cloudAnimTimer.Stop();
            cloudAnimTimer = null;
        }
        // Облачные контейнеры живут в фоне между кадрами (их не пересоздаём каждый
        // кадр, см. PlaceCloud), поэтому при смене пресета их надо снять с фона явно —
        // иначе небо предыдущего пресета останется висеть под новым.
        if (bgCanvas != null)
        {
            for (int i = 0; i < activeCloudBanks.Count; i++)
                if (activeCloudBanks[i].Visual != null) bgCanvas.Children.Remove(activeCloudBanks[i].Visual);
        }
        activeCloudBanks.Clear();
        passClouds.Clear();
        if (fgCanvas != null) fgCanvas.Children.Clear();

        if (viewport != null && cloudsVisual != null)
        {
            viewport.Children.Remove(cloudsVisual);
            cloudsVisual = null;
        }
        if (viewport != null && rainVisual != null)
        {
            viewport.Children.Remove(rainVisual);
            rainVisual = null;
            rainDropTransform = null;
            rainMatBrush = null;
        }

        if (lightPreset != 1 && lightPreset != 3) return;
        bool isStorm = (lightPreset == 3);

        if (isStorm && viewport != null)
            Build3DRainVolume();


        // Сплошные перекрывающиеся облачные гряды по всему небу (от горизонта -4° до зенита +62°)
        double[,] presets = new double[,]
        {
            // Нижний сплошной облачный горизонт (перекрываются каждые ~30°)
            {   0.0, -3.5, 1.35, 0.035, 1.0 },
            {  32.0, -2.0, 1.45, 0.038, 1.0 },
            {  65.0, -4.0, 1.40, 0.032, 1.0 },
            {  98.0, -1.5, 1.50, 0.040, 1.0 },
            { 130.0, -3.5, 1.35, 0.034, 1.0 },
            { 162.0, -2.0, 1.45, 0.036, 1.0 },
            { 195.0, -4.2, 1.55, 0.030, 1.0 },
            { 228.0, -1.8, 1.40, 0.038, 1.0 },
            { 260.0, -3.5, 1.45, 0.033, 1.0 },
            { 292.0, -2.2, 1.50, 0.037, 1.0 },
            { 325.0, -3.8, 1.40, 0.035, 1.0 },

            // Средний ярус облачных полей (12°..26° высоты)
            {  18.0, 14.0, 1.25, 0.052, 1.1 },
            {  75.0, 19.0, 1.30, 0.055, 1.1 },
            { 135.0, 13.0, 1.25, 0.050, 1.1 },
            { 195.0, 21.0, 1.35, 0.058, 1.1 },
            { 255.0, 15.0, 1.25, 0.052, 1.1 },
            { 312.0, 20.0, 1.30, 0.055, 1.1 },

            // Верхний ярус над головой (36°..62° высоты — плотное небо при взгляде снизу вверх)
            {  25.0, 38.0, 1.20, 0.068, 1.2 },
            {  95.0, 46.0, 1.25, 0.072, 1.2 },
            { 165.0, 36.0, 1.20, 0.066, 1.2 },
            { 235.0, 52.0, 1.30, 0.075, 1.2 },
            { 305.0, 42.0, 1.22, 0.070, 1.2 },
            { 120.0, 62.0, 1.35, 0.080, 1.3 }
        };

        for (int i = 0; i < presets.GetLength(0); i++)
        {
            double sc = presets[i, 2];
            activeCloudBanks.Add(new CloudBank3D
            {
                Yaw = presets[i, 0],
                Pitch = presets[i, 1],
                Scale = sc,
                SpeedYaw = presets[i, 3],
                Dist = presets[i, 4],
                Visual = BuildCumulusCloudElement(sc, false, isStorm)
            });
        }

        if (!isStorm)
        {
            passClouds.Add(new PassThroughCloud
            {
                Progress = -1.2,
                OffsetX = 65,
                OffsetY = -25,
                Speed = 0.0022,
                Scale = 1.05,
                Visual = BuildCumulusCloudElement(1.05, true, false)
            });
        }



        cloudAnimTimer = new DispatcherTimer();
        cloudAnimTimer.Interval = TimeSpan.FromMilliseconds(33);
        cloudAnimTimer.Tick += delegate { SortAndSyncClouds(true); };
        cloudAnimTimer.Start();
    }

    private void SortAndSyncClouds(bool advanceMovement)
    {
        if (lightPreset != 1 && lightPreset != 3)
        {
            if (fgCanvas != null && fgCanvas.Children.Count > 0) fgCanvas.Children.Clear();
            return;
        }

        for (int i = 0; i < activeCloudBanks.Count; i++)
        {
            if (advanceMovement)
                activeCloudBanks[i].Yaw = (activeCloudBanks[i].Yaw + activeCloudBanks[i].SpeedYaw * (lightPreset == 3 ? 1.6 : 1.0)) % 360.0;
        }

        if (lightPreset == 3 && advanceMovement)
        {
            rainPhase = (rainPhase + 22.0) % 1000.0;
            if (lightningFlashAlpha > 0.0)
            {
                lightningFlashAlpha -= 0.16;
                if (lightningFlashAlpha <= 0.25 && lightningPulsesLeft > 0)
                {
                    lightningPulsesLeft--;
                    lightningFlashAlpha = 0.88; // однократный повторный импульс без зацикливания
                }
                if (lightningFlashAlpha < 0.0) lightningFlashAlpha = 0.0;
            }
            else
            {
                lightningTicksUntilNext--;
                if (lightningTicksUntilNext <= 0)
                {
                    Random rnd = new Random(Environment.TickCount);
                    lightningFlashAlpha = 1.0;
                    lightningPulsesLeft = rnd.Next(0, 2); // 0 или 1 повторная вспышка
                    lightningSeed = rnd.Next(1, 99999);
                    lightningYaw = (orbitYaw + 180.0 + (rnd.NextDouble() * 140.0 - 70.0) + 360.0) % 360.0;
                    lightningPitch = 6.0 + rnd.NextDouble() * 22.0;
                    lightningTicksUntilNext = 90 + rnd.Next(130);
                }
            }


            if (stormFlashLight != null)
            {
                byte flashVal = (byte)(lightningFlashAlpha * 235);
                byte flashBlue = (byte)(lightningFlashAlpha * 255);
                stormFlashLight.Color = System.Windows.Media.Color.FromRgb(flashVal, (byte)(flashVal * 0.96), flashBlue);
                double rad = lightningYaw * Math.PI / 180.0;
                stormFlashLight.Direction = new System.Windows.Media.Media3D.Vector3D(-Math.Sin(rad), -1.2, -Math.Cos(rad));
            }
        }

        if (advanceMovement)
        {
            RenderBackgroundDecor();
            if (lightPreset == 1) RenderPassThroughClouds();
            else if (lightPreset == 3) Step3DRain();
        }

    }

    private void RenderPassThroughClouds()
    {
        if (fgCanvas == null) return;
        fgCanvas.Children.Clear();
        if (lightPreset != 1 || passClouds.Count == 0) return;

        double w = fgCanvas.ActualWidth > 0 ? fgCanvas.ActualWidth : 840;
        double h = fgCanvas.ActualHeight > 0 ? fgCanvas.ActualHeight : 600;

        for (int i = 0; i < passClouds.Count; i++)
        {
            PassThroughCloud pc = passClouds[i];
            pc.Progress += pc.Speed;
            if (pc.Progress > 1.0)
            {
                // Случайная пауза ~20-40 секунд до следующего пролёта
                pc.Progress = -1.4 - ((DateTime.UtcNow.Ticks % 150) / 100.0);
                pc.OffsetX = ((DateTime.UtcNow.Millisecond % 180) - 90);
                pc.OffsetY = ((DateTime.UtcNow.Second % 90) - 45);
                continue;
            }
            if (pc.Progress < 0.0) continue;

            double t = pc.Progress;
            double perspScale = 0.65 + t * 0.95;

            // Лёгкая, ненавязчивая полупрозрачность (0.38 вместо 0.85), чтобы самолёт всегда хорошо читался
            double opacity = Math.Sin(t * Math.PI);
            opacity = Math.Pow(Math.Max(0, opacity), 0.85) * 0.38;


            double cx = w * 0.5 + pc.OffsetX + (0.5 - t) * (w * 0.65);
            double cy = h * 0.5 + pc.OffsetY + (t - 0.5) * (h * 0.35);

            pc.Visual.Opacity = opacity;
            pc.Visual.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
            pc.Visual.RenderTransform = new System.Windows.Media.ScaleTransform(perspScale, perspScale);

            System.Windows.Controls.Canvas.SetLeft(pc.Visual, cx - pc.Visual.Width * 0.5);
            System.Windows.Controls.Canvas.SetTop(pc.Visual, cy - pc.Visual.Height * 0.5);
            fgCanvas.Children.Add(pc.Visual);
        }
    }

    private double WrapAngle180(double deg)
    {
        deg = (deg + 180.0) % 360.0;
        if (deg < 0) deg += 360.0;
        return deg - 180.0;
    }

    private bool ProjectSkyObject(double objYaw, double objPitch, double w, double h, out double sx, out double sy)
    {
        double camLookYaw = orbitYaw + 180.0;
        double camLookPitch = -orbitPitch;

        double dYaw = WrapAngle180(objYaw - camLookYaw);
        double dPitch = objPitch - camLookPitch;

        double pxPerDeg = h / 52.0;
        sx = w * 0.5 - dYaw * pxPerDeg;
        sy = h * 0.5 - dPitch * pxPerDeg;

        return (sx > -750 && sx < w + 750 && sy > -550 && sy < h + 550);
    }


    // Декоративные слои фона (дымка, солнце, лучи, молнии, звёзды) пересобираются
    // каждый кадр — они зависят от положения камеры. Облачные контейнеры, наоборот,
    // создаются один раз в UpdateVolumetricClouds и в кадре только двигаются:
    // раньше кадр делал bgCanvas.Children.Clear() и заново парентил до 24 Canvas по
    // 28 эллипсов 30 раз в секунду (находка 5 аудита). Порядок слоёв задаётся
    // ZIndex, потому что облака остаются в коллекции между кадрами.
    private void RemoveBackgroundDecor()
    {
        if (bgCanvas == null) return;
        for (int i = 0; i < decorLayers.Count; i++) bgCanvas.Children.Remove(decorLayers[i]);
        decorLayers.Clear();
    }

    private void AddBackgroundDecor(System.Windows.UIElement el, int z)
    {
        if (el == null || bgCanvas == null) return;
        System.Windows.Controls.Panel.SetZIndex(el, z);
        bgCanvas.Children.Add(el);
        decorLayers.Add(el);
    }

    private void PlaceCloud(System.Windows.Controls.Canvas visual, double cx, double cy)
    {
        if (visual == null || bgCanvas == null) return;
        System.Windows.Controls.Canvas.SetLeft(visual, cx - visual.Width * 0.5);
        System.Windows.Controls.Canvas.SetTop(visual, cy - visual.Height * 0.5);
        visual.Visibility = System.Windows.Visibility.Visible;
        if (visual.Parent == null)
        {
            System.Windows.Controls.Panel.SetZIndex(visual, 0);
            bgCanvas.Children.Add(visual);
        }
    }

    // Облако ушло за край проекции (или камера отвернулась) — прячем его, но не
    // выбрасываем из дерева: пере-парентинг дороже, чем смена Visibility.
    private static void HideCloud(System.Windows.Controls.Canvas visual)
    {
        if (visual == null) return;
        visual.Visibility = System.Windows.Visibility.Collapsed;
    }

    // Слой солнечных лучей и его размытие создаются один раз: новый BlurEffect на слой
    // размером с окно в каждом кадре был одной из причин 30-кратной перестройки неба
    // (находка 5 аудита). Содержимое слоя (сами лучи) пересобирается в кадре — оно
    // зависит от положения солнца и контуров облаков.
    private System.Windows.Controls.Canvas GetShaftsLayer(double w, double h)
    {
        if (bgShaftsLayer == null)
        {
            bgShaftsLayer = new System.Windows.Controls.Canvas();
            bgShaftsLayer.IsHitTestVisible = false;
            System.Windows.Media.Effects.BlurEffect blur = new System.Windows.Media.Effects.BlurEffect();
            blur.Radius = 28.0;
            bgShaftsLayer.Effect = blur;
        }
        bgShaftsLayer.Width = w;
        bgShaftsLayer.Height = h;
        return bgShaftsLayer;
    }

    private void RenderBackgroundDecor()
    {
        if (bgCanvas == null) return;
        RemoveBackgroundDecor();
        double w = bgCanvas.ActualWidth > 0 ? bgCanvas.ActualWidth : 840;
        double h = bgCanvas.ActualHeight > 0 ? bgCanvas.ActualHeight : 600;

        if (lightPreset == 0)
        {
            System.Windows.Media.Brush gridBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(24, 0, 255, 140));
            double step = 48.0;
            double offX = ((orbitYaw * 4.5) % step + step) % step;
            double offY = ((orbitPitch * 4.5) % step + step) % step;


            for (double x = offX; x < w; x += step)
            {
                System.Windows.Shapes.Line ln = new System.Windows.Shapes.Line() { X1 = x, Y1 = 0, X2 = x, Y2 = h, Stroke = gridBrush, StrokeThickness = 1 };
                AddBackgroundDecor(ln, -10);
            }
            for (double y = offY; y < h; y += step)
            {
                System.Windows.Shapes.Line ln = new System.Windows.Shapes.Line() { X1 = 0, Y1 = y, X2 = w, Y2 = y, Stroke = gridBrush, StrokeThickness = 1 };
                AddBackgroundDecor(ln, -10);
            }

            double cx = w / 2.0 + WrapAngle180(-orbitYaw) * 0.35;
            double cy = h / 2.0 + orbitPitch * 0.35;
            System.Windows.Media.Brush ringBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(38, 0, 255, 140));
            double[] radii = new double[] { 145, 245 };
            foreach (double r in radii)
            {
                System.Windows.Shapes.Ellipse el = new System.Windows.Shapes.Ellipse()
                {
                    Width = r * 2,
                    Height = r * 2,
                    Stroke = ringBrush,
                    StrokeThickness = 1
                };
                System.Windows.Controls.Canvas.SetLeft(el, cx - r);
                System.Windows.Controls.Canvas.SetTop(el, cy - r);
                AddBackgroundDecor(el, -10);
            }
        }
        else if (lightPreset == 1)
        {
            // 1. Атмосферная дымка и нижняя облачная/морская пелена ниже линии горизонта
            double hx, hy;
            ProjectSkyObject(orbitYaw + 180.0, -3.0, w, h, out hx, out hy);
            if (hy < h + 120)
            {
                double deckTop = Math.Max(-100, hy);
                System.Windows.Media.LinearGradientBrush haze = new System.Windows.Media.LinearGradientBrush();
                haze.StartPoint = new System.Windows.Point(0.5, 0);
                haze.EndPoint = new System.Windows.Point(0.5, 1);
                haze.GradientStops.Add(new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromArgb(0, 195, 215, 230), 0.0));
                haze.GradientStops.Add(new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromArgb(145, 185, 206, 222), 0.25));
                haze.GradientStops.Add(new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromArgb(215, 130, 158, 184), 1.0));

                System.Windows.Shapes.Rectangle groundDeck = new System.Windows.Shapes.Rectangle()
                {
                    Width = w + 4,
                    Height = Math.Max(0, h - deckTop + 100),
                    Fill = haze
                };
                System.Windows.Controls.Canvas.SetLeft(groundDeck, -2);
                System.Windows.Controls.Canvas.SetTop(groundDeck, deckTop);
                AddBackgroundDecor(groundDeck, -40);
            }

            // 2. Всегда считаем экранную проекцию солнца (210°, 14°) без жёсткой обрезки по краям окна
            double sx, sy;
            ProjectSkyObject(210.0, 14.0, w, h, out sx, out sy);
            double sunAngleFromView = Math.Abs(WrapAngle180(210.0 - (orbitYaw + 180.0)));
            double sunVisibility = Math.Max(0.0, Math.Min(1.0, (140.0 - sunAngleFromView) / 45.0));

            double sunOcclusion = 0.0;
            for (int i = 0; i < activeCloudBanks.Count; i++)
            {
                CloudBank3D cb = activeCloudBanks[i];
                double dy = WrapAngle180(cb.Yaw - 210.0);
                double dp = cb.Pitch - 14.0;
                double d = Math.Sqrt(dy * dy + dp * dp);
                if (d < 22.0)
                    sunOcclusion = Math.Max(sunOcclusion, 1.0 - (d / 22.0));
            }

            if (sunVisibility > 0.01 && sx > -1200 && sx < w + 1200 && sy > -1200 && sy < h + 1200)
            {
                byte atmoAlpha = (byte)((140 + sunOcclusion * 55) * sunVisibility);
                System.Windows.Media.RadialGradientBrush atmoGlow = new System.Windows.Media.RadialGradientBrush();
                atmoGlow.GradientStops.Add(new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromArgb(atmoAlpha, 255, 246, 225), 0.0));
                atmoGlow.GradientStops.Add(new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromArgb((byte)((60 + sunOcclusion * 45) * sunVisibility), 255, 232, 190), 0.35));
                atmoGlow.GradientStops.Add(new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromArgb((byte)(18 * sunVisibility), 220, 235, 255), 0.70));
                atmoGlow.GradientStops.Add(new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromArgb(0, 220, 235, 255), 1.0));

                System.Windows.Shapes.Ellipse bigGlow = new System.Windows.Shapes.Ellipse() { Width = 640, Height = 640, Fill = atmoGlow };
                System.Windows.Controls.Canvas.SetLeft(bigGlow, sx - 320);
                System.Windows.Controls.Canvas.SetTop(bigGlow, sy - 320);
                AddBackgroundDecor(bigGlow, -30);

                byte coreAlpha = (byte)((255 - sunOcclusion * 90) * sunVisibility);
                System.Windows.Media.RadialGradientBrush coreBrush = new System.Windows.Media.RadialGradientBrush();
                coreBrush.GradientStops.Add(new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromArgb(coreAlpha, 255, 255, 255), 0.0));
                coreBrush.GradientStops.Add(new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromArgb((byte)(coreAlpha * 0.85), 255, 252, 238), 0.35));
                coreBrush.GradientStops.Add(new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromArgb(0, 255, 245, 210), 1.0));

                System.Windows.Shapes.Ellipse sunCore = new System.Windows.Shapes.Ellipse() { Width = 58, Height = 58, Fill = coreBrush };
                System.Windows.Controls.Canvas.SetLeft(sunCore, sx - 29);
                System.Windows.Controls.Canvas.SetTop(sunCore, sy - 29);
                AddBackgroundDecor(sunCore, -29);
            }

            // 3. Облака + подповерхностное рассеивание (Silver Lining)
            List<System.Windows.Rect> cloudScreenBounds = new List<System.Windows.Rect>();

            for (int i = 0; i < activeCloudBanks.Count; i++)
            {
                CloudBank3D cb = activeCloudBanks[i];
                double cx, cy;
                if (ProjectSkyObject(cb.Yaw, cb.Pitch, w, h, out cx, out cy))
                {
                    // Сохраняем экранный контур плотного ядра облака для расчёта щелей
                    double coreW = cb.Visual.Width * 0.56;
                    double coreH = cb.Visual.Height * 0.44;
                    cloudScreenBounds.Add(new System.Windows.Rect(cx - coreW * 0.5, cy - coreH * 0.5, coreW, coreH));

                    double dYawSun = WrapAngle180(cb.Yaw - 210.0);
                    double dPitchSun = cb.Pitch - 14.0;
                    double angDist = Math.Sqrt(dYawSun * dYawSun + dPitchSun * dPitchSun);

                    if (angDist < 65.0)
                    {
                        double scatter = 1.0 - (angDist / 65.0);
                        byte glowAlpha = (byte)(scatter * scatter * 155);

                        System.Windows.Media.RadialGradientBrush scatterBrush = new System.Windows.Media.RadialGradientBrush();
                        scatterBrush.GradientStops.Add(new System.Windows.Media.GradientStop(
                            System.Windows.Media.Color.FromArgb(glowAlpha, 255, 249, 226), 0.0));
                        scatterBrush.GradientStops.Add(new System.Windows.Media.GradientStop(
                            System.Windows.Media.Color.FromArgb((byte)(glowAlpha * 0.55), 255, 236, 185), 0.50));
                        scatterBrush.GradientStops.Add(new System.Windows.Media.GradientStop(
                            System.Windows.Media.Color.FromArgb(0, 255, 236, 185), 1.0));

                        double sw = cb.Visual.Width * 1.18;
                        double sh = cb.Visual.Height * 1.18;
                        System.Windows.Shapes.Ellipse scatterGlow = new System.Windows.Shapes.Ellipse()
                        {
                            Width = sw,
                            Height = sh,
                            Fill = scatterBrush
                        };
                        System.Windows.Controls.Canvas.SetLeft(scatterGlow, cx - sw * 0.5);
                        System.Windows.Controls.Canvas.SetTop(scatterGlow, cy - sh * 0.5);
                        AddBackgroundDecor(scatterGlow, -10);
                    }

                    PlaceCloud(cb.Visual, cx, cy);
                }
                else
                {
                    HideCloud(cb.Visual);
                }
            }

            // 4. Плавные переливающиеся саншафты (мягкие световые конусы с рассеиванием вдоль и поперёк луча)
            if (sunVisibility > 0.02 && cloudScreenBounds.Count > 0)
            {
                System.Windows.Controls.Canvas shaftsLayer = GetShaftsLayer(w, h);
                shaftsLayer.Children.Clear();

                int numRays = 72;
                double maxRayLen = Math.Sqrt(w * w + h * h) * 1.25;

                for (int r = 0; r < numRays; r++)
                {
                    double theta = (2.0 * Math.PI * r) / numRays;
                    double dirX = Math.Cos(theta);
                    double dirY = Math.Sin(theta);

                    double blockScore = 0.0;
                    double edgeProximity = 0.0;

                    for (int step = 1; step <= 7; step++)
                    {
                        double dist = step * 55.0;
                        double px = sx + dirX * dist;
                        double py = sy + dirY * dist;

                        for (int c = 0; c < cloudScreenBounds.Count; c++)
                        {
                            System.Windows.Rect rect = cloudScreenBounds[c];
                            double rcx = rect.X + rect.Width * 0.5;
                            double rcy = rect.Y + rect.Height * 0.5;
                            double nx = (px - rcx) / (rect.Width * 0.5);
                            double ny = (py - rcy) / (rect.Height * 0.5);
                            double normDist = Math.Sqrt(nx * nx + ny * ny);

                            if (normDist < 0.72)
                            {
                                blockScore += (0.72 - normDist) * 1.6;
                            }
                            else if (normDist >= 0.72 && normDist < 1.45)
                            {
                                double edgeFactor = 1.0 - Math.Abs(normDist - 1.02) / 0.45;
                                if (edgeFactor > 0) edgeProximity = Math.Max(edgeProximity, edgeFactor);
                            }
                        }
                    }

                    double intensity = edgeProximity * Math.Max(0.0, 1.0 - blockScore) * sunVisibility;
                    if (intensity > 0.14)
                    {
                        double angleDeg = theta * 180.0 / Math.PI;
                        double beamLen = maxRayLen * (0.78 + 0.22 * intensity);
                        double beamHeight = 76.0 + intensity * 115.0;

                        System.Windows.Media.RadialGradientBrush softBeamBrush = new System.Windows.Media.RadialGradientBrush();
                        softBeamBrush.GradientOrigin = new System.Windows.Point(0.04, 0.5);
                        softBeamBrush.Center = new System.Windows.Point(0.18, 0.5);
                        softBeamBrush.RadiusX = 0.85;
                        softBeamBrush.RadiusY = 0.50;

                        byte aCore = (byte)Math.Min(46, intensity * 44);
                        byte aMid = (byte)(aCore * 0.48);
                        byte aEdge = (byte)(aCore * 0.16);

                        softBeamBrush.GradientStops.Add(new System.Windows.Media.GradientStop(
                            System.Windows.Media.Color.FromArgb(aCore, 255, 250, 226), 0.0));
                        softBeamBrush.GradientStops.Add(new System.Windows.Media.GradientStop(
                            System.Windows.Media.Color.FromArgb(aMid, 255, 243, 204), 0.38));
                        softBeamBrush.GradientStops.Add(new System.Windows.Media.GradientStop(
                            System.Windows.Media.Color.FromArgb(aEdge, 240, 244, 255), 0.72));
                        softBeamBrush.GradientStops.Add(new System.Windows.Media.GradientStop(
                            System.Windows.Media.Color.FromArgb(0, 240, 244, 255), 1.0));

                        System.Windows.Shapes.Ellipse beamEllipse = new System.Windows.Shapes.Ellipse()
                        {
                            Width = beamLen,
                            Height = beamHeight,
                            Fill = softBeamBrush,
                            RenderTransformOrigin = new System.Windows.Point(0.0, 0.5),
                            RenderTransform = new System.Windows.Media.RotateTransform(angleDeg)
                        };

                        System.Windows.Controls.Canvas.SetLeft(beamEllipse, sx);
                        System.Windows.Controls.Canvas.SetTop(beamEllipse, sy - beamHeight * 0.5);
                        shaftsLayer.Children.Add(beamEllipse);
                    }
                }

                if (shaftsLayer.Children.Count > 0)
                    AddBackgroundDecor(shaftsLayer, 20);
            }
        }

        else if (lightPreset == 2)
        {
            Random rnd = new Random(42667);

            for (int i = 0; i < 260; i++)
            {
                double starYaw = rnd.NextDouble() * 360.0;
                double starPitch = (rnd.NextDouble() * 170.0) - 85.0;
                double sz = (i % 9 == 0) ? 2.7 : ((i % 3 == 0) ? 1.8 : 1.1);
                byte alpha = (byte)(120 + rnd.Next(135));
                byte blueTint = (byte)(i % 4 == 0 ? 255 : 225);

                double sx, sy;
                if (ProjectSkyObject(starYaw, starPitch, w, h, out sx, out sy))
                {
                    System.Windows.Shapes.Ellipse star = new System.Windows.Shapes.Ellipse()
                    {
                        Width = sz,
                        Height = sz,
                        Fill = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(alpha, 225, 235, blueTint))
                    };
                    System.Windows.Controls.Canvas.SetLeft(star, sx);
                    System.Windows.Controls.Canvas.SetTop(star, sy);
                    AddBackgroundDecor(star, -22);
                }
            }

            double mx, my;
            if (ProjectSkyObject(242.0, 15.0, w, h, out mx, out my))
            {
                System.Windows.Media.RadialGradientBrush moonGlow = new System.Windows.Media.RadialGradientBrush();
                moonGlow.GradientStops.Add(new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromArgb(95, 170, 205, 255), 0.0));
                moonGlow.GradientStops.Add(new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromArgb(0, 170, 205, 255), 1.0));
                System.Windows.Shapes.Ellipse glow = new System.Windows.Shapes.Ellipse() { Width = 170, Height = 170, Fill = moonGlow };
                System.Windows.Controls.Canvas.SetLeft(glow, mx - 85);
                System.Windows.Controls.Canvas.SetTop(glow, my - 85);
                AddBackgroundDecor(glow, -20);

                System.Windows.Shapes.Ellipse moon = new System.Windows.Shapes.Ellipse()
                {
                    Width = 44,
                    Height = 44,
                    Fill = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(220, 232, 250))
                };
                System.Windows.Controls.Canvas.SetLeft(moon, mx - 22);
                System.Windows.Controls.Canvas.SetTop(moon, my - 22);
                AddBackgroundDecor(moon, -19);
            }
        }
        else
        {
            double lx = 0, ly = 0;
            bool flashVisible = (lightningFlashAlpha > 0.02) && ProjectSkyObject(lightningYaw, lightningPitch, w, h, out lx, out ly);

            // 1. Глубокое сине-фиолетовое свечение внутри туч (как на фотореференсе)
            if (flashVisible)
            {
                System.Windows.Media.RadialGradientBrush deepBlueGlow = new System.Windows.Media.RadialGradientBrush();
                deepBlueGlow.GradientStops.Add(new System.Windows.Media.GradientStop(
                    System.Windows.Media.Color.FromArgb((byte)(lightningFlashAlpha * 235), 165, 195, 255), 0.0));
                deepBlueGlow.GradientStops.Add(new System.Windows.Media.GradientStop(
                    System.Windows.Media.Color.FromArgb((byte)(lightningFlashAlpha * 185), 55, 105, 245), 0.30));
                deepBlueGlow.GradientStops.Add(new System.Windows.Media.GradientStop(
                    System.Windows.Media.Color.FromArgb((byte)(lightningFlashAlpha * 95), 25, 55, 175), 0.65));
                deepBlueGlow.GradientStops.Add(new System.Windows.Media.GradientStop(
                    System.Windows.Media.Color.FromArgb(0, 15, 30, 110), 1.0));

                System.Windows.Shapes.Ellipse flashHalo = new System.Windows.Shapes.Ellipse() { Width = 1150, Height = 820, Fill = deepBlueGlow };
                System.Windows.Controls.Canvas.SetLeft(flashHalo, lx - 575);
                System.Windows.Controls.Canvas.SetTop(flashHalo, ly - 380);
                AddBackgroundDecor(flashHalo, -20);
            }

            // 2. Грозовые тучи
            for (int i = 0; i < activeCloudBanks.Count; i++)
            {
                CloudBank3D cb = activeCloudBanks[i];
                double cx, cy;
                if (ProjectSkyObject(cb.Yaw, cb.Pitch, w, h, out cx, out cy))
                {
                    PlaceCloud(cb.Visual, cx, cy);
                }
                else
                {
                    HideCloud(cb.Visual);
                }
            }

            // 3. Тонкий, дёрганый микро-сегментный канал молнии + подсвеченное облачное ядро
            if (flashVisible)
            {
                // Яркое локальное пятно пробоя в облаке
                System.Windows.Media.RadialGradientBrush breakGlow = new System.Windows.Media.RadialGradientBrush();
                breakGlow.GradientStops.Add(new System.Windows.Media.GradientStop(
                    System.Windows.Media.Color.FromArgb((byte)(lightningFlashAlpha * 210), 190, 215, 255), 0.0));
                breakGlow.GradientStops.Add(new System.Windows.Media.GradientStop(
                    System.Windows.Media.Color.FromArgb((byte)(lightningFlashAlpha * 110), 65, 115, 250), 0.45));
                breakGlow.GradientStops.Add(new System.Windows.Media.GradientStop(
                    System.Windows.Media.Color.FromArgb(0, 30, 60, 180), 1.0));

                System.Windows.Shapes.Ellipse cloudBreak = new System.Windows.Shapes.Ellipse() { Width = 460, Height = 340, Fill = breakGlow };
                System.Windows.Controls.Canvas.SetLeft(cloudBreak, lx - 230);
                System.Windows.Controls.Canvas.SetTop(cloudBreak, ly - 150);
                AddBackgroundDecor(cloudBreak, 10);

                Random boltRnd = new Random(lightningSeed);
                System.Windows.Media.PointCollection mainPts = new System.Windows.Media.PointCollection();
                double curX = lx, curY = Math.Max(-10, ly - 75);
                mainPts.Add(new System.Windows.Point(curX, curY));

                double drift = (boltRnd.NextDouble() - 0.5) * 3.5;
                int segments = 46;
                for (int s = 0; s < segments; s++)
                {
                    curX += drift + (boltRnd.NextDouble() - 0.5) * 18.0;
                    curY += 8.0 + boltRnd.NextDouble() * 8.5;
                    mainPts.Add(new System.Windows.Point(curX, curY));

                    // Тонкие капиллярные ответвления
                    if (s == 9 || s == 19 || s == 31)
                    {
                        System.Windows.Media.PointCollection branchPts = new System.Windows.Media.PointCollection();
                        double bx = curX, by = curY;
                        branchPts.Add(new System.Windows.Point(bx, by));
                        double side = (s % 2 == 1) ? -1.0 : 1.0;
                        for (int b = 0; b < 14; b++)
                        {
                            bx += side * (4.0 + boltRnd.NextDouble() * 9.0) + (boltRnd.NextDouble() - 0.5) * 8.0;
                            by += 5.0 + boltRnd.NextDouble() * 7.0;
                            branchPts.Add(new System.Windows.Point(bx, by));
                        }

                        System.Windows.Shapes.Polyline branchGlow = new System.Windows.Shapes.Polyline()
                        {
                            Points = branchPts,
                            Stroke = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb((byte)(lightningFlashAlpha * 110), 80, 130, 255)),
                            StrokeThickness = 2.4
                        };
                        AddBackgroundDecor(branchGlow, 30);

                        System.Windows.Shapes.Polyline branchCore = new System.Windows.Shapes.Polyline()
                        {
                            Points = branchPts,
                            Stroke = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb((byte)(lightningFlashAlpha * 215), 225, 238, 255)),
                            StrokeThickness = 0.85
                        };
                        AddBackgroundDecor(branchCore, 31);
                    }
                }

                // Сине-фиолетовый электрический ореол
                System.Windows.Shapes.Polyline outerGlow = new System.Windows.Shapes.Polyline()
                {
                    Points = mainPts,
                    Stroke = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb((byte)(lightningFlashAlpha * 125), 65, 115, 255)),
                    StrokeThickness = 6.5,
                    StrokeLineJoin = System.Windows.Media.PenLineJoin.Round
                };
                AddBackgroundDecor(outerGlow, 30);

                // Тонкое ослепительно-белое ядро молнии (1.5 px)
                System.Windows.Shapes.Polyline coreBolt = new System.Windows.Shapes.Polyline()
                {
                    Points = mainPts,
                    Stroke = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb((byte)(lightningFlashAlpha * 255), 248, 252, 255)),
                    StrokeThickness = 1.5,
                    StrokeLineJoin = System.Windows.Media.PenLineJoin.Round
                };
                AddBackgroundDecor(coreBolt, 31);
            }
        }
    }

    private void Build3DRainVolume()
    {
        System.Windows.Media.Media3D.MeshGeometry3D mesh = new System.Windows.Media.Media3D.MeshGeometry3D();
        double spanY = 7.0;

        for (int copy = 0; copy < 2; copy++)
        {
            double baseOffsetY = copy * spanY;
            Random layerRnd = new Random(8842);

            for (int i = 0; i < 110; i++)
            {
                double x = (layerRnd.NextDouble() - 0.5) * 9.0;
                double y = (layerRnd.NextDouble() - 0.5) * spanY + baseOffsetY;
                double z = (layerRnd.NextDouble() - 0.5) * 9.0;

                if (x * x + y * y + z * z < 1.2) continue;

                double len = 0.28 + layerRnd.NextDouble() * 0.24;
                double tiltX = -0.055;
                double r = 0.0032;

                int idx = mesh.Positions.Count;
                mesh.Positions.Add(new System.Windows.Media.Media3D.Point3D(x - r, y, z));
                mesh.Positions.Add(new System.Windows.Media.Media3D.Point3D(x + r, y, z));
                mesh.Positions.Add(new System.Windows.Media.Media3D.Point3D(x - tiltX, y + len, z));

                mesh.Positions.Add(new System.Windows.Media.Media3D.Point3D(x, y, z - r));
                mesh.Positions.Add(new System.Windows.Media.Media3D.Point3D(x, y, z + r));
                mesh.Positions.Add(new System.Windows.Media.Media3D.Point3D(x - tiltX, y + len, z));

                mesh.TriangleIndices.Add(idx);
                mesh.TriangleIndices.Add(idx + 1);
                mesh.TriangleIndices.Add(idx + 2);

                mesh.TriangleIndices.Add(idx + 3);
                mesh.TriangleIndices.Add(idx + 4);
                mesh.TriangleIndices.Add(idx + 5);
            }
        }
        mesh.Freeze();

        rainMatBrush = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromArgb(65, 175, 205, 240));
        System.Windows.Media.Media3D.EmissiveMaterial rainMat = new System.Windows.Media.Media3D.EmissiveMaterial(rainMatBrush);

        System.Windows.Media.Media3D.GeometryModel3D rainModel = new System.Windows.Media.Media3D.GeometryModel3D(mesh, rainMat);
        rainModel.BackMaterial = rainMat;

        rainDropTransform = new System.Windows.Media.Media3D.TranslateTransform3D(0, 0, 0);
        rainModel.Transform = rainDropTransform;

        rainVisual = new System.Windows.Media.Media3D.ModelVisual3D();
        rainVisual.Content = rainModel;
        viewport.Children.Add(rainVisual);
    }

    private void Step3DRain()
    {
        if (rainDropTransform == null || rainMatBrush == null || lightPreset != 3) return;
        double spanY = 7.0;
        double offset = (rainPhase * 0.018) % spanY;
        rainDropTransform.OffsetY = -offset;
        rainDropTransform.OffsetX = -offset * 0.14;


        byte alpha = (byte)Math.Min(195, 58 + lightningFlashAlpha * 115);
        rainMatBrush.Color = System.Windows.Media.Color.FromArgb(alpha, 185, 212, 248);
    }


    private void UpdateCamera()


    {
        double yawRad = orbitYaw * Math.PI / 180.0;
        double pitchRad = orbitPitch * Math.PI / 180.0;
        double x = zoomDist * Math.Cos(pitchRad) * Math.Sin(yawRad);
        double y = zoomDist * Math.Sin(pitchRad);
        double z = zoomDist * Math.Cos(pitchRad) * Math.Cos(yawRad);
        camera.Position = new System.Windows.Media.Media3D.Point3D(x, y, z);
        System.Windows.Media.Media3D.Vector3D look = new System.Windows.Media.Media3D.Vector3D(-x, -y, -z);
        look.Normalize();
        camera.LookDirection = look;
        camera.UpDirection = new System.Windows.Media.Media3D.Vector3D(0, 1, 0);
        // В анимированных пресетах («Солнце», «Гроза») фон и так пересобирается
        // таймером 30 раз в секунду, и вызывать его ещё и на каждое событие движения
        // мыши — двойная работа (находка 5 аудита). У «Студии» и «Ночи» таймера нет.
        if (lightPreset == 0 || lightPreset == 2)
        {
            SortAndSyncClouds(false);
            RenderBackgroundDecor();
        }
    }


private void LoadModelAndTexture()
        {
            System.Windows.Controls.Grid grid = sceneGrid;
            if (lblMissingModel != null) { grid.Children.Remove(lblMissingModel); lblMissingModel = null; }
            if (modelVisual != null) { viewport.Children.Remove(modelVisual); modelVisual = null; }
            // model обнуляем вместе с modelVisual: раньше поле продолжало указывать на
            // модель, которой уже нет в сцене, и «Открыть свою текстуру» ставила
            // материал «в пустоту» молча (находка 3 аудита).
            model = null;
            textureBrush = null;
            sceneNoteTexture = "";

            // Борт берём из фактического выбора в списке: у ливреи с неопределённым
            // бортом в entry.Aircraft лежит «Не определен», и модель бы не нашлась,
            // хотя пользователю показан FA-26B (находка 6 аудита).
            string aircraft = (cmbModelSelect != null && !string.IsNullOrEmpty(cmbModelSelect.SelectedText))
                ? cmbModelSelect.SelectedText : entry.Aircraft;

            string fbxPath = FindReferenceModel(aircraft);
            if (string.IsNullOrEmpty(fbxPath) || !File.Exists(fbxPath))
            {
                lblMissingModel = new System.Windows.Controls.TextBlock();
                lblMissingModel.Text = "Референс-модель для борта \"" + aircraft + "\" не найдена.\n" +
                          "Ожидаемый путь: %LOCALAPPDATA%\\VTOL_QoL\\models\\" + aircraft + ".fbx\n" +
                          "Положите туда экспортированную модель самолета (FBX), чтобы включить 3D-просмотр.";
                // Цвет и кегль — из темы: раньше это было единственное место в окне с
                // сырыми OrangeRed и 16 вместо палитры и TitleSize (находка 12 аудита).
                lblMissingModel.Foreground = VtolQol.Ui.UiTheme.WarnBrush;
                lblMissingModel.FontSize = VtolQol.Ui.UiTheme.TitleSize;
                lblMissingModel.TextWrapping = System.Windows.TextWrapping.Wrap;
                lblMissingModel.Margin = new System.Windows.Thickness(20);
                grid.Children.Add(lblMissingModel);
                sceneNoteAircraft = "";
                RefreshSceneNote();
                return;
            }

        FbxMeshData meshData = FbxLoader.Load(fbxPath);
        if (meshData == null)
        {
            VtolQol.Ui.UiMessageBox.Show(this, "Не удалось прочитать FBX-файл модели: " + fbxPath, "Ошибка 3D-просмотра", false);
            return;
        }

        NormalizeToUnitCube(meshData);

        System.Windows.Media.Brush matBrush;
        string texPath = !string.IsNullOrEmpty(entry.TexturePath) && File.Exists(entry.TexturePath) ? entry.TexturePath : null;
        if (customTextureBrush != null)
        {
            // Своя текстура главнее текстуры ливреи и переживает перезагрузку модели
            // (UV-слой/Flip Y/смена борта): раньше материал каждый раз собирался из
            // entry.TexturePath, и своя текстура пропадала без предупреждения
            // (находка 3 аудита).
            matBrush = customTextureBrush;
        }
        else if (texPath != null)
        {
            try
            {
                System.Windows.Media.Imaging.BitmapImage bmp = LiveryParser.LoadTextureBitmap(texPath);
                textureBrush = new System.Windows.Media.ImageBrush(bmp);
                textureBrush.ViewportUnits = System.Windows.Media.BrushMappingMode.Absolute;
                textureBrush.Viewport = new System.Windows.Rect(0, 0, 1, 1);
                textureBrush.TileMode = System.Windows.Media.TileMode.Tile;
                matBrush = textureBrush;
            }
            catch (Exception ex)
            {
                // Текстуры ливрей у VTOL VR бывают обфусцированы, и LiveryParser
                // бросает «Формат .png зашифрован». Раньше это молча давало серую
                // модель — выглядело как «3D-просмотр не работает» (находка 4).
                // В лог пишем один раз на путь, а строку на сцене держим всегда: она
                // объясняет, почему корпус без текстуры.
                if (reportedBadTexture != texPath)
                {
                    reportedBadTexture = texPath;
                    AppLogger.Error("VIEWER3D", texPath, ex);
                }
                matBrush = VtolQol.Ui.UiTheme.GlassLoBrush;
                sceneNoteTexture = "Текстура ливреи не прочитана (зашифрована или повреждена) — показан корпус без текстуры.";
            }
        }
        else
        {
            // Текстуры нет вовсе: корпус без текстуры, но кистью темы, а не сырым
            // Brushes.LightGray (находка 12 аудита).
            matBrush = VtolQol.Ui.UiTheme.GlassLoBrush;
        }

        System.Windows.Media.Media3D.Model3DGroup group = new System.Windows.Media.Media3D.Model3DGroup();

        System.Windows.Media.Media3D.MeshGeometry3D bodyGeom = BuildWpfMesh(meshData.Body);
        System.Windows.Media.Media3D.MaterialGroup bodyMatGroup = new System.Windows.Media.Media3D.MaterialGroup();
        bodyMatGroup.Children.Add(new System.Windows.Media.Media3D.DiffuseMaterial(matBrush));
        bodyMatGroup.Children.Add(new System.Windows.Media.Media3D.SpecularMaterial(
            new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(65, 70, 75)), 22));
        model = new System.Windows.Media.Media3D.GeometryModel3D(bodyGeom, bodyMatGroup);
        model.BackMaterial = bodyMatGroup;
        group.Children.Add(model);


        if (meshData.Details.Vertices.Count > 0)
        {
            System.Windows.Media.Media3D.MeshGeometry3D detailsGeom = BuildWpfMesh(meshData.Details);
            System.Windows.Media.Media3D.MaterialGroup detailsMat = new System.Windows.Media.Media3D.MaterialGroup();
            detailsMat.Children.Add(new System.Windows.Media.Media3D.DiffuseMaterial(
                new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(42, 46, 51))));
            detailsMat.Children.Add(new System.Windows.Media.Media3D.SpecularMaterial(
                new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(90, 95, 100)), 25));
            group.Children.Add(new System.Windows.Media.Media3D.GeometryModel3D(detailsGeom, detailsMat));
        }

        if (meshData.Glass.Vertices.Count > 0)
        {
            System.Windows.Media.Media3D.MeshGeometry3D glassGeom = BuildWpfMesh(meshData.Glass);
            System.Windows.Media.Media3D.MaterialGroup glassMat = new System.Windows.Media.Media3D.MaterialGroup();
            glassMat.Children.Add(new System.Windows.Media.Media3D.DiffuseMaterial(
                new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(115, 35, 65, 85))));
            glassMat.Children.Add(new System.Windows.Media.Media3D.SpecularMaterial(
                System.Windows.Media.Brushes.White, 60));
            group.Children.Add(new System.Windows.Media.Media3D.GeometryModel3D(glassGeom, glassMat));
        }

        modelVisual = new System.Windows.Media.Media3D.ModelVisual3D();
        modelVisual.Content = group;
        viewport.Children.Add(modelVisual);

        BuildAircraftLights(meshData);

        // От разобранного FBX после сборки сцены нужны только вершины корпуса
        // (к ним привязываются лампы) и список маркеров огней — всё остальное
        // (детали, стекло, индексы, UV) висело второй копией геометрии до закрытия
        // окна (находка 16 аудита).
        FbxMeshData slim = new FbxMeshData();
        slim.Body.Vertices = meshData.Body.Vertices;
        slim.Lights = meshData.Lights;
        lastLoadedMeshData = slim;

        // Борт не определён — говорим об этом честно: показан FA-26B, но в ливрею
        // это не записано, и после перезапуска менеджер снова покажет «Не определен»
        // (находка 6 аудита).
        sceneNoteAircraft = aircraftUnknown
            ? "Борт ливреи не определён — показан FA-26B. Выберите настоящий борт в списке «Борт:»."
            : "";
        RefreshSceneNote();
    }

    private FbxMeshData lastLoadedMeshData;


    private void BuildAircraftLights(FbxMeshData meshData)
    {
        lastLoadedMeshData = meshData;
        if (navLightTimer != null)
        {
            navLightTimer.Stop();
            navLightTimer = null;
        }
        strobeBrushes.Clear();
        strobePointLights.Clear();

        if (viewport == null) return;
        if (aircraftLightsVisual != null)
        {
            viewport.Children.Remove(aircraftLightsVisual);
            aircraftLightsVisual = null;
        }

        if (meshData == null || meshData.Lights.Count == 0) return;

        bool isNightOrStorm = (lightPreset == 2 || lightPreset == 3);
        bool isDay = (lightPreset == 1);

        System.Windows.Media.Media3D.Model3DGroup lightsGroup = new System.Windows.Media.Media3D.Model3DGroup();
        System.Windows.Media.Media3D.MeshGeometry3D bulbMesh = BuildLightSphereMesh(10, 8);

        for (int i = 0; i < meshData.Lights.Count; i++)
        {
            FbxLightMarker lm = meshData.Lights[i];
            System.Windows.Media.Media3D.Point3D rawPos = lm.Position;
            System.Windows.Media.Media3D.Point3D pos = SnapToWingSurface(meshData.Body.Vertices, rawPos, lm.Kind);
            if (FbxVerbose())
                AppLogger.Log("LIGHT_SNAP", string.Format("[{0}] {1}: Raw=({2:F3},{3:F3},{4:F3}) -> Snapped=({5:F3},{6:F3},{7:F3})",
                    entry != null ? entry.Aircraft : "?", lm.Kind,
                    rawPos.X, rawPos.Y, rawPos.Z, pos.X, pos.Y, pos.Z));



            if ((lm.Kind == "NavRed" || lm.Kind == "NavGreen" || lm.Kind == "NavWhite") && navLightsEnabled)
            {
                System.Windows.Media.Color coreCol = lm.Kind == "NavRed"
                    ? System.Windows.Media.Color.FromRgb(255, 35, 35)
                    : (lm.Kind == "NavGreen"
                        ? System.Windows.Media.Color.FromRgb(30, 255, 95)
                        : System.Windows.Media.Color.FromRgb(255, 248, 230));

                byte haloAlpha = isNightOrStorm ? (byte)115 : (isDay ? (byte)35 : (byte)75);
                System.Windows.Media.Color haloCol = System.Windows.Media.Color.FromArgb(haloAlpha, coreCol.R, coreCol.G, coreCol.B);

                AddLightBulb(lightsGroup, bulbMesh, pos, 0.013, coreCol);
                AddLightBulb(lightsGroup, bulbMesh, pos, isNightOrStorm ? 0.042 : 0.026, haloCol);

                if (isNightOrStorm)
                {
                    System.Windows.Media.Color ptCol = lm.Kind == "NavRed"
                        ? System.Windows.Media.Color.FromRgb(160, 20, 20)
                        : (lm.Kind == "NavGreen"
                            ? System.Windows.Media.Color.FromRgb(20, 160, 55)
                            : System.Windows.Media.Color.FromRgb(140, 135, 120));
                    System.Windows.Media.Media3D.PointLight pt = new System.Windows.Media.Media3D.PointLight(ptCol, pos);
                    pt.Range = 0.65;
                    pt.ConstantAttenuation = 0.6;
                    pt.LinearAttenuation = 2.2;
                    lightsGroup.Children.Add(pt);
                }
            }
            else if ((lm.Kind == "Strobe" || lm.Kind == "RedStrobe") && strobeLightsEnabled)
            {
                bool isRed = (lm.Kind == "RedStrobe");
                System.Windows.Media.Media3D.Point3D stPos = pos;

                // Если строб на крыле — ставим его строго по середине торца законцовки относительно БАНО этого крыла
                if (!isRed && Math.Abs(pos.X) > 0.35)
                {
                    for (int n = 0; n < meshData.Lights.Count; n++)
                    {
                        FbxLightMarker nav = meshData.Lights[n];
                        if ((nav.Kind == "NavRed" || nav.Kind == "NavGreen") && Math.Sign(nav.Position.X) == Math.Sign(pos.X))
                        {
                            System.Windows.Media.Media3D.Point3D navSnapped = SnapToWingSurface(meshData.Body.Vertices, nav.Position, nav.Kind);
                            stPos = new System.Windows.Media.Media3D.Point3D(navSnapped.X, navSnapped.Y, navSnapped.Z - 0.028);
                            break;
                        }
                    }
                }



                System.Windows.Media.SolidColorBrush coreBr = new System.Windows.Media.SolidColorBrush(
                    isRed ? System.Windows.Media.Color.FromArgb(0, 255, 45, 45) : System.Windows.Media.Color.FromArgb(0, 255, 255, 255));
                System.Windows.Media.SolidColorBrush haloBr = new System.Windows.Media.SolidColorBrush(
                    isRed ? System.Windows.Media.Color.FromArgb(0, 255, 30, 30) : System.Windows.Media.Color.FromArgb(0, 200, 230, 255));

                strobeBrushes.Add(coreBr);
                strobeBrushes.Add(haloBr);

                AddLightBulbBrush(lightsGroup, bulbMesh, stPos, 0.011, coreBr);
                AddLightBulbBrush(lightsGroup, bulbMesh, stPos, 0.036, haloBr);

                System.Windows.Media.Media3D.Point3D lightOrigin = new System.Windows.Media.Media3D.Point3D(
                    stPos.X * 0.92, stPos.Y + 0.04, stPos.Z);
                System.Windows.Media.Media3D.PointLight stPt = new System.Windows.Media.Media3D.PointLight(
                    System.Windows.Media.Color.FromRgb(0, 0, 0), lightOrigin);
                stPt.Range = 0.85;
                stPt.ConstantAttenuation = 0.6;
                stPt.LinearAttenuation = 2.0;
                lightsGroup.Children.Add(stPt);
                strobePointLights.Add(stPt);
            }
            else if (lm.Kind == "Landing" && landingLightEnabled)
            {
                // Днём фара тоже рисуется, только слабым ореолом (45): раньше весь
                // блок был завёрнут в if (!isDay), и в пресете «Солнце» кнопка LAND
                // не меняла на сцене ничего — она переключалась, а сцена нет
                // (находка 11 аудита).
                System.Windows.Media.Color lampCol = System.Windows.Media.Color.FromRgb(255, 250, 232);
                AddLightBulb(lightsGroup, bulbMesh, pos, 0.014, lampCol);
                AddLightBulb(lightsGroup, bulbMesh, pos, 0.034,
                    System.Windows.Media.Color.FromArgb(isNightOrStorm ? (byte)95 : (byte)45, 255, 244, 205));

                if (isNightOrStorm)
                {
                    System.Windows.Media.Media3D.PointLight nosePt = new System.Windows.Media.Media3D.PointLight(
                        System.Windows.Media.Color.FromRgb(210, 198, 165),
                        new System.Windows.Media.Media3D.Point3D(pos.X, pos.Y - 0.04, pos.Z + 0.12));
                    nosePt.Range = 0.85;
                    nosePt.ConstantAttenuation = 0.5;
                    nosePt.LinearAttenuation = 1.8;
                    lightsGroup.Children.Add(nosePt);
                }
            }
        }


        aircraftLightsVisual = new System.Windows.Media.Media3D.ModelVisual3D();
        aircraftLightsVisual.Content = lightsGroup;
        viewport.Children.Add(aircraftLightsVisual);

        if (strobeBrushes.Count > 0)
        {
            navLightTimer = new DispatcherTimer();
            navLightTimer.Interval = TimeSpan.FromMilliseconds(40);
            navLightTimer.Tick += delegate { StepAircraftLights(); };
            navLightTimer.Start();
        }
    }

    private System.Windows.Media.Media3D.Point3D SnapToWingSurface(
        List<System.Windows.Media.Media3D.Point3D> verts,
        System.Windows.Media.Media3D.Point3D pt,
        string kind)
    {
        if (verts == null || verts.Count == 0 || kind == "Landing") return pt;
        if (Math.Abs(pt.X) < 0.25) return pt;

        double bestDistSq = double.MaxValue;
        System.Windows.Media.Media3D.Point3D bestVert = pt;

        for (int i = 0; i < verts.Count; i++)
        {
            System.Windows.Media.Media3D.Point3D v = verts[i];
            double dx = v.X - pt.X;
            double dy = v.Y - pt.Y;
            double dz = v.Z - pt.Z;
            double dSq = dx * dx + dy * dy + dz * dz;
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                bestVert = v;
            }
        }

        if (bestDistSq < 0.032)
        {
            double outOffset = pt.X > 0 ? 0.006 : -0.006;
            return new System.Windows.Media.Media3D.Point3D(bestVert.X + outOffset, bestVert.Y, bestVert.Z);
        }
        return pt;
    }

    private void StepAircraftLights()
    {
        if (strobeBrushes.Count == 0) return;
        strobePhaseTick = (strobePhaseTick + 1) % 38;

        bool isFlashOn = (strobePhaseTick == 0 || strobePhaseTick == 1 || strobePhaseTick == 4 || strobePhaseTick == 5);
        byte coreA = isFlashOn ? (byte)255 : (byte)0;
        byte haloA = isFlashOn ? (byte)(lightPreset == 1 ? 75 : 155) : (byte)0;

    for (int i = 0; i < strobeBrushes.Count; i += 2)
    {
        System.Windows.Media.Color baseC = strobeBrushes[i].Color;
        bool isRed = (baseC.G < 100);
        strobeBrushes[i].Color = isRed
            ? System.Windows.Media.Color.FromArgb(coreA, 255, 45, 45)
            : System.Windows.Media.Color.FromArgb(coreA, 255, 255, 255);
        if (i + 1 < strobeBrushes.Count)
        {
            strobeBrushes[i + 1].Color = isRed
                ? System.Windows.Media.Color.FromArgb(haloA, 255, 30, 30)
                : System.Windows.Media.Color.FromArgb(haloA, 200, 230, 255);
        }

        int ptIdx = i / 2;
        if (ptIdx < strobePointLights.Count)
        {
            byte ptVal = (isFlashOn && (lightPreset == 2 || lightPreset == 3)) ? (byte)210 : (byte)0;
            strobePointLights[ptIdx].Color = isRed
                ? System.Windows.Media.Color.FromRgb(ptVal, (byte)(ptVal * 0.12), (byte)(ptVal * 0.12))
                : System.Windows.Media.Color.FromRgb(ptVal, ptVal, (byte)Math.Min(255, ptVal + 25));
        }
    }
}

private void AddLightBulb(System.Windows.Media.Media3D.Model3DGroup group, System.Windows.Media.Media3D.MeshGeometry3D sphere, System.Windows.Media.Media3D.Point3D pos, double radius, System.Windows.Media.Color color)
    {
        AddLightBulbBrush(group, sphere, pos, radius, new System.Windows.Media.SolidColorBrush(color));
    }

    private void AddLightBulbBrush(System.Windows.Media.Media3D.Model3DGroup group, System.Windows.Media.Media3D.MeshGeometry3D sphere, System.Windows.Media.Media3D.Point3D pos, double radius, System.Windows.Media.SolidColorBrush brush)
    {
        System.Windows.Media.Media3D.EmissiveMaterial mat = new System.Windows.Media.Media3D.EmissiveMaterial(brush);
        System.Windows.Media.Media3D.GeometryModel3D gm = new System.Windows.Media.Media3D.GeometryModel3D(sphere, mat);
        System.Windows.Media.Media3D.Transform3DGroup tg = new System.Windows.Media.Media3D.Transform3DGroup();
        tg.Children.Add(new System.Windows.Media.Media3D.ScaleTransform3D(radius, radius, radius));
        tg.Children.Add(new System.Windows.Media.Media3D.TranslateTransform3D(pos.X, pos.Y, pos.Z));
        gm.Transform = tg;
        group.Children.Add(gm);
    }

    private System.Windows.Media.Media3D.MeshGeometry3D BuildLightSphereMesh(int slices, int stacks)
    {
        System.Windows.Media.Media3D.MeshGeometry3D m = new System.Windows.Media.Media3D.MeshGeometry3D();
        for (int st = 0; st <= stacks; st++)
        {
            double phi = Math.PI * st / stacks;
            double y = Math.Cos(phi);
            double r = Math.Sin(phi);
            for (int sl = 0; sl <= slices; sl++)
            {
                double th = 2.0 * Math.PI * sl / slices;
                m.Positions.Add(new System.Windows.Media.Media3D.Point3D(r * Math.Cos(th), y, r * Math.Sin(th)));
            }
        }
        int stride = slices + 1;
        for (int st = 0; st < stacks; st++)
        {
            for (int sl = 0; sl < slices; sl++)
            {
                int a = st * stride + sl, b = a + stride, c = a + 1, d = b + 1;
                m.TriangleIndices.Add(a); m.TriangleIndices.Add(b); m.TriangleIndices.Add(c);
                m.TriangleIndices.Add(c); m.TriangleIndices.Add(b); m.TriangleIndices.Add(d);
            }
        }
        m.Freeze();
        return m;
    }

    private System.Windows.Media.Media3D.MeshGeometry3D BuildSpotlightConeMesh(System.Windows.Media.Media3D.Point3D origin, double r0, double r1, double length, int sides)
    {
        System.Windows.Media.Media3D.MeshGeometry3D m = new System.Windows.Media.Media3D.MeshGeometry3D();
        for (int i = 0; i <= sides; i++)
        {
            double a = 2.0 * Math.PI * i / sides;
            double ca = Math.Cos(a), sa = Math.Sin(a);
            m.Positions.Add(new System.Windows.Media.Media3D.Point3D(origin.X + r0 * ca, origin.Y + r0 * sa, origin.Z));
            m.Positions.Add(new System.Windows.Media.Media3D.Point3D(origin.X + r1 * ca, origin.Y + r1 * sa - 0.14, origin.Z + length));
        }
        for (int i = 0; i < sides; i++)
        {
            int b = i * 2;
            m.TriangleIndices.Add(b); m.TriangleIndices.Add(b + 1); m.TriangleIndices.Add(b + 2);
            m.TriangleIndices.Add(b + 2); m.TriangleIndices.Add(b + 1); m.TriangleIndices.Add(b + 3);
        }
        m.Freeze();
        return m;
    }

    private System.Windows.Media.Media3D.MeshGeometry3D BuildWpfMesh(FbxSubMesh sub)
    {
        System.Windows.Media.Media3D.MeshGeometry3D geom = new System.Windows.Media.Media3D.MeshGeometry3D();
        foreach (System.Windows.Media.Media3D.Point3D p in sub.Vertices) geom.Positions.Add(p);
        foreach (int idx in sub.Indices) geom.TriangleIndices.Add(idx);
        if (sub.UVs.Count == sub.Vertices.Count)
            foreach (System.Windows.Point uv in sub.UVs) geom.TextureCoordinates.Add(uv);
        return geom;
    }


    private void NormalizeToUnitCube(FbxMeshData mesh)
    {
        if (mesh.TotalVertices == 0) return;
        double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;

        FbxSubMesh[] subs = new FbxSubMesh[] { mesh.Body, mesh.Details, mesh.Glass };
        foreach (FbxSubMesh s in subs)
        {
            foreach (System.Windows.Media.Media3D.Point3D p in s.Vertices)
            {
                if (p.X < minX) minX = p.X; if (p.X > maxX) maxX = p.X;
                if (p.Y < minY) minY = p.Y; if (p.Y > maxY) maxY = p.Y;
                if (p.Z < minZ) minZ = p.Z; if (p.Z > maxZ) maxZ = p.Z;
            }
        }

        double cx = (minX + maxX) / 2.0, cy = (minY + maxY) / 2.0, cz = (minZ + maxZ) / 2.0;
        double sizeX = maxX - minX, sizeY = maxY - minY, sizeZ = maxZ - minZ;
        double maxSize = Math.Max(sizeX, Math.Max(sizeY, sizeZ));
        if (maxSize < 0.0001) maxSize = 1;
        double scale = 2.0 / maxSize;

        foreach (FbxSubMesh s in subs)
        {
            for (int i = 0; i < s.Vertices.Count; i++)
            {
                System.Windows.Media.Media3D.Point3D p = s.Vertices[i];
                s.Vertices[i] = new System.Windows.Media.Media3D.Point3D((p.X - cx) * scale, (p.Y - cy) * scale, (p.Z - cz) * scale);
            }
        }

        for (int i = 0; i < mesh.Lights.Count; i++)
        {
            System.Windows.Media.Media3D.Point3D p = mesh.Lights[i].Position;
            mesh.Lights[i].Position = new System.Windows.Media.Media3D.Point3D((p.X - cx) * scale, (p.Y - cy) * scale, (p.Z - cz) * scale);
            if (mesh.Lights[i].Kind == "NavAuto")
            {
                if (Math.Abs(mesh.Lights[i].Position.X) < 0.08) mesh.Lights[i].Kind = "NavWhite";
                else mesh.Lights[i].Kind = mesh.Lights[i].Position.X > 0 ? "NavRed" : "NavGreen";
            }
            if (FbxVerbose())
                AppLogger.Log("LIGHTS_NORM", string.Format("[{0}] Kind={1} -> Pos=({2:F3}, {3:F3}, {4:F3})",
                    entry != null ? entry.Aircraft : "?", mesh.Lights[i].Kind,
                    mesh.Lights[i].Position.X, mesh.Lights[i].Position.Y, mesh.Lights[i].Position.Z));
        }
    }

    private string FindReferenceModel(string aircraft)
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VTOL_QoL", "models");
        try { Directory.CreateDirectory(dir); } catch { }
        string candidate = Path.Combine(dir, aircraft + ".fbx");
        if (!File.Exists(candidate))
        {
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(aircraft + ".fbx"))
            {
                if (s != null)
                {
                    using (FileStream fs = new FileStream(candidate, FileMode.Create, FileAccess.Write))
                        s.CopyTo(fs);
                }
            }
        }
        if (File.Exists(candidate)) return candidate;
        return null;
    }

    private void OpenCustomTexture()
    {
        // Модель проверяем ДО диалога: раньше пользователь выбирал файл, и если
        // модель не загрузилась, не происходило ничего — ни сообщения, ни лога
        // (находка 3 аудита).
        if (model == null)
        {
            VtolQol.Ui.UiMessageBox.Show(this, "Сначала загрузите модель борта: текстура накладывается на корпус в сцене.", "3D-просмотр", false);
            return;
        }

        Microsoft.Win32.OpenFileDialog ofd = new Microsoft.Win32.OpenFileDialog();
        ofd.Filter = "Изображения (*.png;*.jpg;*.jpeg)|*.png;*.jpg;*.jpeg";
        {
            if (ofd.ShowDialog(this) == true)
            {
                try
                {
                    System.Windows.Media.Imaging.BitmapImage bmp = new System.Windows.Media.Imaging.BitmapImage();
                    bmp.BeginInit();
                    bmp.UriSource = new Uri(ofd.FileName, UriKind.Absolute);
                    bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                    bmp.EndInit();
                    System.Windows.Media.ImageBrush br = new System.Windows.Media.ImageBrush(bmp);
                    br.ViewportUnits = System.Windows.Media.BrushMappingMode.Absolute;
                    br.Viewport = new System.Windows.Rect(0, 0, 1, 1);
                    br.TileMode = System.Windows.Media.TileMode.Tile;
                    // Запоминаем свою текстуру в поле: иначе её стирает следующий же
                    // LoadModelAndTexture (UV-слой, Flip Y, смена борта) — находка 3.
                    customTextureBrush = br;
                    System.Windows.Media.Media3D.DiffuseMaterial mat = new System.Windows.Media.Media3D.DiffuseMaterial(br);
                    model.Material = mat;
                    model.BackMaterial = mat;
                }
                catch (Exception ex)
                {
                    VtolQol.Ui.UiMessageBox.Show(this, "Не удалось загрузить текстуру: " + ex.Message, "Ошибка", false);
                }
            }
        }
    }
}

