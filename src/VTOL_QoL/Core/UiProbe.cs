using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows.Media.Imaging;
using System.Windows.Forms.Integration;

namespace VtolQol.Ui
{
    // =====================================================================
    // === ПРОГРАММНАЯ ПРОВЕРКА ВЁРСТКИ WPF-ОКОН (режим --ui-probe) =========
    // =====================================================================
    // Зачем: модель не видит картинок, а «посмотреть глазами» при портировании
    // 14 окон не масштабируется. В WinForms-версии такие проверки делались
    // снаружи (_tv\audit.ps1: PrintWindow + измерения). Для WPF это излишне:
    // окно можно поднять в своём процессе, замерить элементы и получить числа.
    //
    // Что делает прогон:
    //   1) создаёт окно по имени, ставит его за пределами экрана, БЕЗ активации
    //      (ShowActivated = false) — человек за машиной не замечает прогон;
    //   2) ждёт раскладку (UpdateLayout) и снимает геометрию всех элементов;
    //   3) ищет OUT_OF_PARENT (элемент вылез за родителя) и OVERLAP (соседи
    //      перекрываются) и считает обрезанный текст;
    //   4) пишет отчёт в файл и закрывает окно.
    //
    // Код возврата: 0 — проблем нет, 2 — есть проблемы или неизвестное окно.
    // Это диагностический режим (AppState.DiagnosticMode), Steam и настройки
    // не трогает.
    public static class UiProbe
    {
        // Строка-пометка от Create() (например, подписи кнопок диалога):
        // печатается сразу после строки WINDOW, чтобы доказательство было
        // числом в отчёте, а не «посмотрел глазами».
        private static string probeNote = "";

        // База для снимков кадров: рядом с текстовым отчётом (--ui-probe <окно> <out>).
        // Снимок нужен и человеку («посмотреть глазами»), и проверке числами: по
        // нему видно, что за краем карты нарисован океан, а не пустой фон панели.
        private static string probeShotBase = "";

        public static int Run(string windowName, string outPath)
        {
            probeNote = "";
            probeShotBase = outPath == null ? "" : outPath;
            // Палитра как в реальном запуске: окно должно проверяться в тех же
            // цветах/шрифтах, что увидит человек.
            try
            {
                SettingsManager.Load();
                string palette = SettingsManager.Get("Palette", "cold");
                VtolQol.Ui.UiTheme.ApplyPalette(palette);
                // Проба больше не трогает WinForms-тему: её нет.
            }
            catch { }

            Window w = Create(windowName);
            if (w == null)
            {
                File.WriteAllText(outPath, "ERR неизвестное окно: " + windowName + Environment.NewLine +
                    "доступны: " + string.Join(", ", KnownWindows()), Encoding.UTF8);
                return 2;
            }

            StringBuilder sb = new StringBuilder();
            int problems = 0;
            try
            {
                w.ShowActivated = false;
                w.WindowStartupLocation = WindowStartupLocation.Manual;
                w.Left = -20000;
                w.Top = -20000;
                w.Show();
                w.UpdateLayout();
                // Второй проход: загрузка стилей/шрифтов иногда меняет метрики.
                w.UpdateLayout();

                sb.AppendLine("WINDOW " + windowName + " actual=" + Num(w.ActualWidth) + "x" + Num(w.ActualHeight) +
                              " min=" + Num(w.MinWidth) + "x" + Num(w.MinHeight));
                if (probeNote.Length > 0) sb.AppendLine(probeNote);

                problems += DumpTree(w, w, sb);

                // Главное окно: у «✈ МЕНЕДЖЕР ЛИВРЕЙ» жаловались на залипшую
                // подсветку. Проверяем не событие, а кадр: включили hover,
                // выключили — картинка обязана вернуться пиксель в пиксель.
                global::MainWindow mainProbe = w as global::MainWindow;
                if (mainProbe != null) problems += ProbeMainLivery(w, sb);

                // «ТРЕКИ»: кроме вёрстки проверяются два поведения, о которых
                // писал пользователь — «Пуск» без выбранного трека и клик по
                // полосе перемотки вне видимой дорожки.
                MusicManagerWindow mm = w as MusicManagerWindow;
                if (mm != null) problems += ProbeTracks(mm, sb);

                // Мгновенная смена палитры в ОПЦИЯХ. Отдельный режим, потому что
                // проверка переключает палитру и пишет settings.ini (в конце
                // возвращает исходное значение): обычный прогон «settings»
                // трогать настройки человека не должен.
                if (string.Equals(windowName, "palette", StringComparison.OrdinalIgnoreCase))
                {
                    SettingsWindow setWin = w as SettingsWindow;
                    if (setWin == null)
                    {
                        sb.AppendLine("    PALETTE_NO_WINDOW окно палитры не создалось");
                        problems++;
                    }
                    else problems += ProbePaletteLive(setWin, sb);
                }

                // Контрол с собственной отрисовкой (OnRender) проверяется отдельно:
                // геометрия говорит только о раскладке, а рисует ли он — нет.
                // Окно дебрифинга держит обе карты в одном прямоугольнике,
                // поэтому перед каждой пробой включаем нужный режим.
                DebriefWindow dbw = w as DebriefWindow;

                if (dbw != null) { dbw.ProbeSetView3D(false); w.UpdateLayout(); }
                problems += ProbeRadar(w, sb);

                // 3D-вид дебрифинга: раскладки мало, нужно доказать, что сцена
                // собирается и что её действительно видно в кадре.
                if (dbw != null) { dbw.ProbeSetView3D(true); w.UpdateLayout(); }
                problems += ProbeRadar3D(w, sb);
                if (dbw != null) { dbw.ProbeSetView3D(false); w.UpdateLayout(); }

                // Проверка на минимальном размере: тулбары не должны обрезаться.
                if (!double.IsNaN(w.MinWidth) && w.MinWidth > 0 && !double.IsNaN(w.MinHeight) && w.MinHeight > 0)
                {
                    double saveW = w.Width, saveH = w.Height;
                    w.Width = w.MinWidth;
                    w.Height = w.MinHeight;
                    w.UpdateLayout();
                    StringBuilder minSb = new StringBuilder();
                    int minProblems = DumpTree(w, w, minSb);
                    sb.AppendLine("MIN_SIZE actual=" + Num(w.ActualWidth) + "x" + Num(w.ActualHeight) +
                                  " problems=" + minProblems);
                    if (minProblems > 0)
                    {
                        sb.AppendLine("--- отчёт на минимальном размере ---");
                        sb.Append(minSb.ToString());
                    }
                    problems += minProblems;
                    w.Width = saveW;
                    w.Height = saveH;
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine("EXCEPTION " + ex.GetType().Name + ": " + ex.Message);
                problems++;
            }
            finally
            {
                try { w.Close(); } catch { }
            }

            sb.AppendLine("RESULT problems=" + problems);
            File.WriteAllText(outPath, sb.ToString(), Encoding.UTF8);
            return problems == 0 ? 0 : 2;
        }

        private static string[] KnownWindows()
        {
            return new string[] { "settings", "audio", "logdiag", "vault", "logbook", "tracks", "stats", "servers", "liveryfix", "viewer3d", "main", "livery", "radarmap", "debrief", "debrief-live", "msgbox", "palette" };
        }

        private static Window Create(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            string n = name.ToLowerInvariant();
            if (n == "settings" || n == "options") return new SettingsWindow();
            // «palette» — то же окно ОПЦИЙ, но прогон дополнительно меряет
            // перекраску после выбора палитры (см. ProbePaletteLive).
            if (n == "palette") return new SettingsWindow();
            if (n == "audio") return new AudioSettingsWindow();
            if (n == "logdiag") return new LogDiagnosticsWindow();
            if (n == "vault") return new SaveVaultWindow();
            if (n == "logbook") return new FlightLogbookWindow();
            if (n == "stats") return new StatsCenterWindow();
            if (n == "servers") return new ServerBrowserWindow("");
            if (n == "liveryfix")
            {
                // Для пробы достаточно двух фиктивных действий: проверяется
                // раскладка, а не содержимое списка.
                List<LiveryFixOption> opts = new List<LiveryFixOption>();
                LiveryFixOption a = new LiveryFixOption();
                a.Key = "probe-a"; a.Title = "Переименовать папки ливрей по префабу"; a.Count = 3; a.Checked = true;
                opts.Add(a);
                LiveryFixOption b = new LiveryFixOption();
                b.Key = "probe-b"; b.Title = "Убрать дубликаты описаний"; b.Count = 0; b.Checked = false;
                opts.Add(b);
                return new LiveryFixWindow(opts);
            }
            if (n == "main") return new MainWindow();
            if (n == "radarmap") return CreateRadarMap(false);
            if (n == "radarmap-live" || n == "radarmap_live") return CreateRadarMap(true);
            if (n == "debrief") return CreateDebrief(false);
            if (n == "debrief-live" || n == "debrief_live") return CreateDebrief(true);
            if (n == "livery") return new LiveryManagerWindow(Environment.CurrentDirectory);
            if (n == "viewer3d")
            {
                // 3D-просмотр: запись ливреи синтетическая, папки нет. Проверяется
                // раскладка окна и что сцена/панель строятся без исключений.
                LiveryEntry le = new LiveryEntry();
                le.FolderPath = Environment.CurrentDirectory;
                le.Name = "probe livery";
                le.Aircraft = "FA-26B";
                le.Source = "Local";
                return new Livery3DViewerWindow(le);
            }
            if (n == "tracks")
            {
                // Папка RadioMusic: из настроек, иначе текущий каталог (для пробы
                // важно только то, что окно строится и раскладывается).
                string dir = "";
                try { dir = SettingsManager.Get("RadioMusicDir", ""); } catch { }
                if (string.IsNullOrEmpty(dir) || !System.IO.Directory.Exists(dir))
                    dir = Environment.CurrentDirectory;
                MusicManagerWindow mm = new MusicManagerWindow(dir);
                // Три синтетические строки в памяти: иначе в прогоне на пустой
                // папке нельзя проверить ни «Пуск без выбора», ни перемотку.
                mm.ProbeLoadFakeTracks(3);
                return mm;
            }
            if (n == "msgbox")
            {
                // Диалог подтверждения («Удалить»/«Снять нумерацию» и т.п.):
                // окно собирается тем же кодом, что Ask(), и в отчёт попадают
                // подписи кнопок — три кнопки вместо двух видны сразу.
                string buttons;
                Window w = UiMessageBox.CreateAskWindow(
                    "Удалить выбранные треки (3)?\nФайлы будут удалены с диска.", "Удаление", out buttons);
                probeNote = "DIALOG_BUTTONS " + buttons;
                return w;
            }
            return null;
        }

        // Поведение «ТРЕКОВ», которого не видно в геометрии:
        //   • кнопка «Пуск» обязана быть доступна без ручного выбора трека
        //     (тогда играет первый трек списка);
        //   • полоса перемотки обязана принимать клик по всей своей высоте:
        //     в WPF клик попадал только в нарисованную дорожку 6 px, и
        //     перемотка «не работала». Проверяется точка в 2 px от верха.
        private static int ProbeTracks(MusicManagerWindow mm, StringBuilder sb)
        {
            int problems = 0;
            try
            {
                sb.AppendLine("PLAY rows=" + mm.ProbeRowCount + " selected=" + mm.ProbeSelectedIndex +
                              " enabled=" + mm.ProbePlayEnabled);
                if (mm.ProbeRowCount <= 0)
                {
                    sb.AppendLine("    PLAY_NO_ROWS список пуст — проверка «Пуск без выбора» не выполнена");
                    problems++;
                }
                if (mm.ProbeSelectedIndex >= 0)
                {
                    sb.AppendLine("    PLAY_AUTO_SELECT трек выбран без действия пользователя");
                    problems++;
                }
                if (!mm.ProbePlayEnabled && mm.ProbeRowCount > 0)
                {
                    sb.AppendLine("    PLAY_DISABLED кнопка «Пуск» выключена, хотя список не пуст");
                    problems++;
                }

                SeekBar bar = mm.ProbeSeekBar;
                if (bar == null)
                {
                    sb.AppendLine("    SEEK_MISSING полоса перемотки не найдена");
                    return problems + 1;
                }

                // Перед хит-тестом нужен настоящий кадр: до него OnRender мог
                // ещё не выполниться, и клик «не попадал» бы по вине пробы.
                RenderTargetBitmap warm = new RenderTargetBitmap(
                    Math.Max(16, (int)Math.Round(mm.ActualWidth)),
                    Math.Max(16, (int)Math.Round(mm.ActualHeight)), 96, 96, PixelFormats.Pbgra32);
                warm.Render(mm);
                mm.UpdateLayout();

                // y=2 — внутри контрола (22 px), но выше дорожки (6 px по центру).
                Point off = bar.TranslatePoint(new Point(Math.Max(4, bar.ActualWidth / 2), 2), mm);
                IInputElement hitOff = mm.InputHitTest(off);
                sb.AppendLine("SEEK_HIT off-track -> " + KindOf(hitOff));
                if (!ReferenceEquals(hitOff, bar))
                {
                    sb.AppendLine("    SEEK_DEAD клик вне дорожки не попадает в полосу перемотки");
                    problems++;
                }

                // Центр — контроль, что проба вообще видит дорожку.
                Point mid = bar.TranslatePoint(new Point(Math.Max(4, bar.ActualWidth / 2), bar.ActualHeight / 2), mm);
                IInputElement hitMid = mm.InputHitTest(mid);
                sb.AppendLine("SEEK_HIT center -> " + KindOf(hitMid));
                if (!ReferenceEquals(hitMid, bar))
                {
                    sb.AppendLine("    SEEK_DEAD_CENTER центр полосы не попадает в перемотку");
                    problems++;
                }

                // Подсветка кнопок не должна «залипать»: событие наведения без
                // настоящего курсора над кнопкой не имеет права включать
                // подсветку (жалоба была «Удалить постоянно горит красным»).
                GlowButton del = FindNamed<GlowButton>(mm, "btnDelete");
                if (del == null)
                {
                    sb.AppendLine("    HOVER_NO_BUTTON кнопка «Удалить» не найдена");
                    problems++;
                }
                else
                {
                    del.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseEnterEvent });
                    sb.AppendLine("HOVER btnDelete после синтетического enter -> active=" + del.ProbeHoverActive);
                    if (del.ProbeHoverActive)
                    {
                        sb.AppendLine("    HOVER_STUCK подсветка включилась без курсора над кнопкой");
                        problems++;
                    }

                    // Отрисовка Danger проверяется на СВЕЖИХ кнопках в отдельном окне: у них
                    // нет истории смены состояния, поэтому кадр не «опаздывает» (у
                    // реальной btnDelete снимок показывал уже устаревшее состояние).
                    int redOnFresh, redOffFresh;
                    DangerStyleProbe(out redOnFresh, out redOffFresh, sb);
                    if (redOnFresh < 40)
                    {
                        sb.AppendLine("    DANGER_NOT_RED активная Danger-кнопка перестала быть красной");
                        problems++;
                    }
                    if (redOffFresh > 40)
                    {
                        sb.AppendLine("    DANGER_RED_OFF выключенная Danger-кнопка всё ещё красная");
                        problems++;
                    }
                }

                // Отдельно: перерисовка по смене состояния (галка и подсветка),
                // без участия мыши — тот же класс жалоб, что и «Удалить» выше.
                problems += StateRepaintProbe(sb);
            }
            catch (Exception ex)
            {
                sb.AppendLine("EXCEPTION probe_tracks " + ex.GetType().Name + ": " + ex.Message);
                problems++;
            }
            return problems;
        }

        // ---------------------------------------------------------------------
        // Мгновенная смена палитры (режим --ui-probe palette).
        // Проверяется то, на что жаловался пользователь: после выбора палитры
        // окно ОПЦИЙ должно перекраситься СРАЗУ — без наведения мыши, без
        // перезапуска. Доказательство — средний цвет кадра окна до и после
        // переключения (палитры различаются и фоном, и карточками).
        // В конце исходная палитра возвращается: проба не имеет права оставлять
        // человеку чужую настройку в settings.ini.
        // ---------------------------------------------------------------------
        private static int ProbePaletteLive(SettingsWindow sw, StringBuilder sb)
        {
            int problems = 0;
            string original = UiTheme.Palette;
            PaletteSelector pick = null;
            try
            {
                pick = FindNamed<PaletteSelector>(sw, "PalettePick");
                if (pick == null)
                {
                    sb.AppendLine("    PALETTE_NO_SELECTOR селектор палитры не найден в окне ОПЦИЙ");
                    return problems + 1;
                }

                // Окно появляется анимацией прозрачности (160 мс, ChromeWindow).
                // Пока она идёт, кадр полупрозрачный и средний цвет «плавает» —
                // это давало ложное «цвет не вернулся». Гасим анимацию и ставим
                // полную непрозрачность: проба меряет цвета, а не появление.
                sw.BeginAnimation(UIElement.OpacityProperty, null);
                sw.Opacity = 1.0;
                FlushRender(sw);

                // Исходное состояние приводим к известному: проба не должна
                // зависеть от того, что записано в settings.ini на машине.
                string from = "cold";
                string to = "warm";
                sb.AppendLine("PALETTE_BRUSHES " + FrozenReport());
                // Замороженная кисть темы — дефект: её нельзя перекрасить, и
                // палитра перестаёт меняться. Строка выше служит стражем.
                UiTheme.ApplyPalette(from);
                FlushRender(sw);
                Color before = MeanColor(ShotWindow(sw));

                // Ровно тот путь, что и клик по пункту выпадающего списка.
                pick.ProbeSelectPalette(to);
                FlushRender(sw);
                Color after = MeanColor(ShotWindow(sw));

                int delta = Math.Abs(after.R - before.R) + Math.Abs(after.G - before.G) + Math.Abs(after.B - before.B);
                sb.AppendLine("PALETTE_LIVE " + from + " -> " + to +
                              " before=" + RgbOf(before) + " after=" + RgbOf(after) + " delta=" + delta);

                // Перекраска должна быть видимой: холодное стекло синее, тёплый
                // янтарь — краснее. Эти два направления и проверяются, чтобы
                // «delta» не проходила за счёт, например, смены одного заголовка.
                if (delta < 10)
                {
                    sb.AppendLine("    PALETTE_STALE окно не перекрасилось сразу после смены палитры");
                    problems++;
                }
                if (!(before.B > before.R))
                {
                    sb.AppendLine("    PALETTE_BAD_BEFORE холодная палитра не синяя (R=" + before.R + " B=" + before.B + ")");
                    problems++;
                }
                if (!(after.R > after.B))
                {
                    sb.AppendLine("    PALETTE_BAD_AFTER тёплая палитра не краснее (R=" + after.R + " B=" + after.B + ")");
                    problems++;
                }

                // Обратный переход: перекраска обязана работать в обе стороны,
                // а не «один раз за жизнь окна».
                pick.ProbeSelectPalette(from);
                FlushRender(sw);
                Color back = MeanColor(ShotWindow(sw));
                int backDelta = Math.Abs(back.B - before.B) + Math.Abs(back.R - before.R);
                sb.AppendLine("PALETTE_LIVE " + to + " -> " + from + " back=" + RgbOf(back) + " delta=" + backDelta);
                if (backDelta > 10)
                {
                    sb.AppendLine("    PALETTE_NO_BACK возврат к исходной палитре не вернул цвета");
                    problems++;
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine("EXCEPTION probe_palette " + ex.GetType().Name + ": " + ex.Message);
                problems++;
            }
            finally
            {
                // Возвращаем ту палитру, с которой проба началась (и то, что
                // сохранено в settings.ini): пользователь не должен заметить
                // прогон ни по цветам, ни по настройкам.
                try
                {
                    if (pick != null) pick.ProbeSelectPalette(original);
                    else UiTheme.ApplyPalette(original);
                    SettingsManager.Set("Palette", original);
                    SettingsManager.Save();
                }
                catch { }
            }
            return problems;
        }

        // Средний цвет кадра окна: палитра меняет фон, карточки и текст, поэтому
        // сдвиг среднего по каналам виден числами. Шаг 2 по обеим осям — для
        // «изменилось/не изменилось» плотности хватает.
        private static Color MeanColor(RenderTargetBitmap bmp)
        {
            int pw = bmp.PixelWidth, ph = bmp.PixelHeight;
            if (pw <= 0 || ph <= 0) return Colors.Black;
            int stride = pw * 4;
            byte[] px = new byte[stride * ph];
            bmp.CopyPixels(px, stride, 0);
            long r = 0, g = 0, b = 0, n = 0;
            for (int y = 0; y < ph; y += 2)
            {
                for (int x = 0; x < pw; x += 2)
                {
                    int i = y * stride + x * 4;
                    if (px[i + 3] == 0) continue;
                    b += px[i]; g += px[i + 1]; r += px[i + 2]; n++;
                }
            }
            if (n == 0) return Colors.Black;
            return Color.FromRgb((byte)(r / n), (byte)(g / n), (byte)(b / n));
        }

        // Кадр всего окна (шапка + фон + содержимое). RenderTargetBitmap рисует
        // окно целиком, включая UiBackdrop из шаблона ChromeWindow.
        private static RenderTargetBitmap ShotWindow(Window w)
        {
            int bw = Math.Max(16, (int)Math.Round(w.ActualWidth));
            int bh = Math.Max(16, (int)Math.Round(w.ActualHeight));
            RenderTargetBitmap bmp = new RenderTargetBitmap(bw, bh, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(w);
            return bmp;
        }

        private static string RgbOf(Color c)
        {
            return c.R + "," + c.G + "," + c.B;
        }

        // Диагностика: какие общие кисти темы уже заморожены. Замороженную кисть
        // нельзя перекрасить — ApplyPalette на ней падает, и палитра «не меняется».
        private static string FrozenReport()
        {
            StringBuilder sb = new StringBuilder("frozen=");
            int n = 0;
            object[][] all = new object[][]
            {
                new object[] { "BgDeep", UiTheme.BgDeepBrush }, new object[] { "BgBase", UiTheme.BgBaseBrush },
                new object[] { "BgLift", UiTheme.BgLiftBrush }, new object[] { "Glass", UiTheme.GlassBrush },
                new object[] { "GlassHi", UiTheme.GlassHiBrush }, new object[] { "GlassLo", UiTheme.GlassLoBrush },
                new object[] { "Border", UiTheme.BorderBrush }, new object[] { "BorderHi", UiTheme.BorderHiBrush },
                new object[] { "Accent", UiTheme.AccentBrush }, new object[] { "AccentDim", UiTheme.AccentDimBrush },
                new object[] { "AccentSoft", UiTheme.AccentSoftBrush }, new object[] { "Cyan", UiTheme.CyanBrush },
                new object[] { "Warn", UiTheme.WarnBrush }, new object[] { "Danger", UiTheme.DangerBrush },
                new object[] { "Purple", UiTheme.PurpleBrush }, new object[] { "Text", UiTheme.TextBrush },
                new object[] { "TextDim", UiTheme.TextDimBrush }, new object[] { "TextMute", UiTheme.TextMuteBrush }
            };
            foreach (object[] item in all)
            {
                SolidColorBrush br = item[1] as SolidColorBrush;
                if (br == null || !br.IsFrozen) continue;
                if (n > 0) sb.Append(',');
                sb.Append((string)item[0]);
                n++;
            }
            if (n == 0) sb.Append("нет");
            return sb.ToString();
        }

        // Дождаться настоящего кадра. RenderTargetBitmap снимает уже подготовленное
        // содержимое, а изменённое состояние кнопки (выключили/включили) попадает
        // в него только после прохода рендера — без этого снимок «опаздывает».
        private static void FlushRender(Window w)
        {
            w.UpdateLayout();
            w.Dispatcher.Invoke(new Action(delegate { }), DispatcherPriority.Render);
        }

        // Снимок ИМЕННО контрола: VisualBrush рисует его содержимое в собственной
        // системе координат, поэтому не нужно угадывать смещение окна
        // (снимок всего окна давал не те пиксели).
        private static RenderTargetBitmap ShotOf(FrameworkElement fe)
        {
            int bw = Math.Max(1, (int)Math.Round(fe.ActualWidth));
            int bh = Math.Max(1, (int)Math.Round(fe.ActualHeight));
            RenderTargetBitmap bmp = new RenderTargetBitmap(bw, bh, 96, 96, PixelFormats.Pbgra32);
            DrawingVisual dv = new DrawingVisual();
            using (DrawingContext dc = dv.RenderOpen())
                dc.DrawRectangle(new VisualBrush(fe), null, new Rect(0, 0, bw, bh));
            bmp.Render(dv);
            return bmp;
        }

        // Проверка отрисовки кнопки Danger на двух СВЕЖИХ экземплярах (активной и
        // выключенной) в отдельном окне за пределами экрана: смысловой красный у
        // активной обязан остаться, у выключенной — исчезнуть вместе с подсветкой.
        private static void DangerStyleProbe(out int redOn, out int redOff, StringBuilder sb)
        {
            redOn = 0;
            redOff = 0;
            Window tw = new Window();
            tw.ShowActivated = false;
            tw.WindowStartupLocation = WindowStartupLocation.Manual;
            tw.Left = -20000;
            tw.Top = -20000;
            tw.Width = 200;
            tw.Height = 100;
            try
            {
                Canvas cv = new Canvas();
                GlowButton on = new GlowButton();
                on.Kind = BtnKind.Danger;
                on.Content = "Удалить";
                on.Width = 160;
                on.Height = 30;
                Canvas.SetLeft(on, 10);
                Canvas.SetTop(on, 10);

                GlowButton off = new GlowButton();
                off.Kind = BtnKind.Danger;
                off.Content = "Удалить";
                off.Width = 160;
                off.Height = 30;
                off.IsEnabled = false;
                Canvas.SetLeft(off, 10);
                Canvas.SetTop(off, 55);

                cv.Children.Add(on);
                cv.Children.Add(off);
                tw.Content = cv;
                tw.Show();
                FlushRender(tw);

                RenderTargetBitmap bi = ShotOf(on);
                RenderTargetBitmap bd = ShotOf(off);
                redOn = MaxRedness(bi, new Rect(0, 0, bi.PixelWidth, bi.PixelHeight));
                redOff = MaxRedness(bd, new Rect(0, 0, bd.PixelWidth, bd.PixelHeight));
                sb.AppendLine("DANGER_STYLE enabled_red=" + redOn + " disabled_red=" + redOff);
            }
            catch (Exception ex)
            {
                sb.AppendLine("EXCEPTION danger_style " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                try { tw.Close(); } catch { }
            }
        }

        // Кнопка «✈ МЕНЕДЖЕР ЛИВРЕЙ» главного окна: подсветка должна не только
        // включаться, но и ГАСНУТЬ, возвращая кадр к исходному. Проба снимает
        // контрол через VisualBrush в трёх состояниях и сравнивает пиксели.
        private static int ProbeMainLivery(Window w, StringBuilder sb)
        {
            int problems = 0;
            GlowButton b = FindGlowButton(w, "МЕНЕДЖЕР ЛИВРЕЙ");
            if (b == null)
            {
                sb.AppendLine("MAIN_LIVERY кнопка не найдена");
                return 1;
            }
            try
            {
                sb.AppendLine("MAIN_LIVERY found=True mouseOver=" + b.IsMouseOver +
                              " hover=" + b.ProbeHoverActive + " enabled=" + b.IsEnabled +
                              " focus=" + b.IsKeyboardFocused);
                Point scrTl = b.PointToScreen(new Point(0, 0));
                Point scrBr = b.PointToScreen(new Point(b.ActualWidth, b.ActualHeight));
                sb.AppendLine("MAIN_LIVERY_SCREEN tl=" + Num(scrTl.X) + "," + Num(scrTl.Y) +
                              " br=" + Num(scrBr.X) + "," + Num(scrBr.Y) +
                              " size=" + Num(scrBr.X - scrTl.X) + "x" + Num(scrBr.Y - scrTl.Y));
                RenderTargetBitmap rest = ShotOf(b);
                SaveShot(rest, "main_livery_rest");

                b.ProbeSetHover(true);
                FlushRender(w);
                RenderTargetBitmap hot = ShotOf(b);
                SaveShot(hot, "main_livery_hover");

                b.ProbeSetHover(false);
                FlushRender(w);
                RenderTargetBitmap back = ShotOf(b);
                SaveShot(back, "main_livery_after");

                int onDiff = CountPixelDiff(rest, hot);
                int offDiff = CountPixelDiff(rest, back);
                sb.AppendLine("MAIN_LIVERY_HOVER on_diff=" + onDiff + " off_diff=" + offDiff);
                if (onDiff < 20)
                {
                    sb.AppendLine("    HOVER_INVISIBLE подсветка кнопки не видна на кадре");
                    problems++;
                }
                if (offDiff > 20)
                {
                    sb.AppendLine("    HOVER_STUCK_OFF подсветка не погасла: кадр не вернулся");
                    problems++;
                }

                // Сторож обязан погасить подсветку сам, даже если её включили
                // принудительно и MouseLeave не придёт: курсор пробы заведомо
                // вне кнопки (окно за пределами экрана).
                b.ProbeSetHover(true);
                DateTime until = DateTime.Now.AddMilliseconds(320);
                while (DateTime.Now < until)
                {
                    w.Dispatcher.Invoke(new Action(delegate { }), DispatcherPriority.Background);
                    Thread.Sleep(20);
                }
                sb.AppendLine("MAIN_LIVERY_WATCH hoverAfterWait=" + b.ProbeHoverActive);
                if (b.ProbeHoverActive)
                {
                    sb.AppendLine("    HOVER_WATCH_FAIL сторож не погасил подсветку");
                    problems++;
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine("EXCEPTION main_livery " + ex.GetType().Name + ": " + ex.Message);
                problems++;
            }
            return problems;
        }

        // Поиск кнопки по подписи в визуальном дереве окна (для пробы главного окна).
        private static GlowButton FindGlowButton(DependencyObject root, string needle)
        {
            int n = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < n; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, i);
                GlowButton gb = child as GlowButton;
                if (gb != null)
                {
                    string text = gb.Content as string;
                    if (text != null && text.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0) return gb;
                }
                GlowButton deep = FindGlowButton(child, needle);
                if (deep != null) return deep;
            }
            return null;
        }

        // ---------------------------------------------------------------------
        // Перерисовка СОБСТВЕННОГО вида контрола при смене его состояния.
        // Жалоба человека: «галка не ставится, пока повторно не наведёшь курсор»
        // и «кнопка меняет цвет при наведении, а при уходе курсора — не
        // возвращается». Причина у обеих одна: ThemeCheck/GlowButton рисуют себя
        // в OnRender, а IsChecked и hover-флаги не помечены AffectsRender, поэтому
        // смена состояния сама по себе кадр НЕ обновляла — помогал только следующий
        // MouseEnter/MouseLeave. Проверяется числом: кадр до, кадр после смены
        // состояния БЕЗ всякой мыши.
        // ---------------------------------------------------------------------
        private static int StateRepaintProbe(StringBuilder sb)
        {
            int problems = 0;
            Window tw = new Window();
            tw.ShowActivated = false;
            tw.WindowStartupLocation = WindowStartupLocation.Manual;
            tw.Left = -20000;
            tw.Top = -20000;
            tw.Width = 240;
            tw.Height = 160;
            try
            {
                Canvas cv = new Canvas();

                ThemeCheck ck = new ThemeCheck();
                ck.Content = "Галка";
                ck.Width = 120;
                ck.Height = 22;
                Canvas.SetLeft(ck, 10);
                Canvas.SetTop(ck, 10);

                GlowButton gb = new GlowButton();
                gb.Kind = BtnKind.Danger;
                gb.Content = "Удалить";
                gb.Width = 160;
                gb.Height = 30;
                Canvas.SetLeft(gb, 10);
                Canvas.SetTop(gb, 60);

                cv.Children.Add(ck);
                cv.Children.Add(gb);
                tw.Content = cv;
                tw.Show();
                FlushRender(tw);

                RenderTargetBitmap ckA = ShotOf(ck);
                ck.IsChecked = true;
                FlushRender(tw);
                RenderTargetBitmap ckB = ShotOf(ck);
                int ckDiff = CountPixelDiff(ckA, ckB);
                sb.AppendLine("CHECK_REDRAW diff=" + ckDiff);
                if (ckDiff < 20)
                {
                    sb.AppendLine("    CHECK_STUCK галка не перерисовалась без наведения мыши");
                    problems++;
                }

                RenderTargetBitmap gbA = ShotOf(gb);
                gb.ProbeSetHover(true);
                FlushRender(tw);
                RenderTargetBitmap gbB = ShotOf(gb);
                gb.ProbeSetHover(false);
                FlushRender(tw);
                RenderTargetBitmap gbC = ShotOf(gb);
                int onDiff = CountPixelDiff(gbA, gbB);
                int offDiff = CountPixelDiff(gbA, gbC);
                sb.AppendLine("HOVER_REDRAW on_diff=" + onDiff + " reverted_diff=" + offDiff);
                if (onDiff < 20)
                {
                    sb.AppendLine("    HOVER_INVISIBLE подсветка Danger-кнопки не видна на кадре");
                    problems++;
                }
                if (offDiff > 20)
                {
                    sb.AppendLine("    HOVER_STUCK_OFF подсветка не погасла: цвет не вернулся");
                    problems++;
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine("EXCEPTION state_repaint " + ex.GetType().Name + ": " + ex.Message);
                problems++;
            }
            finally
            {
                try { tw.Close(); } catch { }
            }
            return problems;
        }

        private static string KindOf(object o)
        {
            return o == null ? "нет" : o.GetType().Name;
        }

        // Максимальный «перевес красного» (R - max(G,B)) в прямоугольнике кадра.
        // Нужен, чтобы отличить нейтральную рамку выключенной кнопки от красной.
        private static int MaxRedness(RenderTargetBitmap bmp, Rect rc)
        {
            if (rc.IsEmpty) return 0;
            int x0 = Math.Max(0, (int)Math.Round(rc.Left));
            int y0 = Math.Max(0, (int)Math.Round(rc.Top));
            int x1 = Math.Min(bmp.PixelWidth - 1, (int)Math.Round(rc.Right));
            int y1 = Math.Min(bmp.PixelHeight - 1, (int)Math.Round(rc.Bottom));
            if (x1 <= x0 || y1 <= y0) return 0;

            int stride = bmp.PixelWidth * 4;
            byte[] px = new byte[stride * bmp.PixelHeight];
            bmp.CopyPixels(px, stride, 0);
            int max = 0;
            for (int y = y0; y <= y1; y += 2)
            {
                for (int x = x0; x <= x1; x += 2)
                {
                    int i = y * stride + x * 4;
                    int b = px[i], g = px[i + 1], r = px[i + 2];
                    int red = r - Math.Max(g, b);
                    if (red > max) max = red;
                }
            }
            return max;
        }

        // Проверка контрола с собственной отрисовкой: принудительно прогоняем кадр
        // в RenderTargetBitmap и считаем закрашенные пиксели. Без этого прогона
        // OnRender вообще не вызывается, и «problems=0» доказывает только раскладку.
        // Считаем проблемой: сбой кадра и пустой bitmap (значит, ничего не нарисовано).
        private static int ProbeRadar(Window w, StringBuilder sb)
        {
            RadarMapControl map = w.Content as RadarMapControl;
            // В отдельной пробе карта лежит прямо в Content, в окне дебрифинга — внутри
            // панелей. Ищем потомка, иначе проба молча ничего не проверит.
            if (map == null) map = FindChild<RadarMapControl>(w);
            if (map == null) return 0;

            int problems = 0;
            int rendersBefore = map.RenderCount;
            try
            {
                // Камеру подгоняем под границы боя и просим перерисовку: иначе живой
                // кадр рисовался бы с масштабом по умолчанию (весь бой в точку).
                DebriefSession s = map.GetSession != null ? map.GetSession() : null;
                map.FitCameraToBattle();
                map.InvalidateVisual();
                w.UpdateLayout();

                int pw = Math.Max(16, (int)Math.Round(w.ActualWidth));
                int ph = Math.Max(16, (int)Math.Round(w.ActualHeight));
                RenderTargetBitmap rtb = new RenderTargetBitmap(pw, ph, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(w);

                int drawn = CountDrawnPixels(rtb);
                // Снимок самой карты (без панелей окна): по нему проверяются числами
                // цвет океана за краем тайла и мягкость кромки.
                SaveShot(ShotOf(map), "radar");
                // passes — только справка: WPF к этому моменту уже построил и закэшировал
                // содержимое (OnRender вызван на первом проходе после Show), поэтому
                // RenderTargetBitmap.Render может его не увеличить. Признак успеха —
                // ненулевое число закрашенных пикселей и отсутствие ошибки кадра.
                sb.AppendLine("RENDER size=" + rtb.PixelWidth + "x" + rtb.PixelHeight +
                              " session=" + (s == null ? "нет (только сетка)" : s.MapTitle + " t=" + Num(map.GetCurrentTime != null ? map.GetCurrentTime() : 0.0)) +
                              " passes=" + (map.RenderCount - rendersBefore) +
                              " total=" + map.RenderCount +
                              " drawn=" + drawn +
                              " error=" + (map.LastRenderError == null ? "нет" : map.LastRenderError.GetType().Name + ": " + map.LastRenderError.Message));
                if (map.LastRenderError != null)
                {
                    sb.AppendLine("    RENDER_FAILED кадр сорвался с исключением");
                    problems++;
                }
                else if (drawn <= 0)
                {
                    sb.AppendLine("    RENDER_EMPTY в кадре нет ни одного непрозрачного пикселя");
                    problems++;
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine("EXCEPTION render " + ex.GetType().Name + ": " + ex.Message);
                problems++;
            }

            // Отдалённый кадр: при отдалении видно край тайла карты и воду вокруг него.
            // Раньше именно здесь бросался в глаза «обрез» карты, поэтому кадр
            // сохраняется рядом с отчётом — и для проверки числами, и для глаз.
            if (map.GetSession != null && map.GetSession() != null)
            {
                try
                {
                    DebriefSession sess = map.GetSession();
                    double keepPpm = map.pixelsPerMeter;
                    double keepX = map.camCenterX;
                    double keepY = map.camCenterY;

                    // Кадр строим по границам РЕЛЬЕФА, а не по MapSizeMeters: у нативных
                    // повторов карта бывает вдвое больше heightmap (координаты боя выходят
                    // за тайл), и «карта целиком» тогда кадрировалась мимо подложки.
                    double tSize = sess.TerrainSizeMeters > 100.0 ? sess.TerrainSizeMeters : sess.MapSizeMeters;
                    double tMinX = sess.TerrainSizeMeters > 100.0 ? sess.TerrainMinX : sess.MapMinX;
                    double tMinY = sess.TerrainSizeMeters > 100.0 ? sess.TerrainMinY : sess.MapMinY;
                    if (tSize < 1000.0) tSize = sess.MapSizeMeters;
                    map.camCenterX = tMinX + tSize * 0.5;
                    map.camCenterY = tMinY + tSize * 0.5;
                    // Тайл занимает 80 % меньшей стороны: тогда видны и он, и вода вокруг.
                    map.pixelsPerMeter = Math.Max(0.00016, (Math.Min(map.ActualWidth, map.ActualHeight) * 0.80) / tSize);
                    map.InvalidateVisual();
                    w.UpdateLayout();

                    RenderTargetBitmap zoom = ShotOf(map);
                    SaveShot(zoom, "radar-zoomout");
                    sb.AppendLine("RENDER_ZOOMOUT ppm=" + map.pixelsPerMeter.ToString("0.000000", CultureInfo.InvariantCulture) +
                                  " tile=" + tSize.ToString("F0", CultureInfo.InvariantCulture) +
                                  " size=" + zoom.PixelWidth + "x" + zoom.PixelHeight +
                                  " drawn=" + CountDrawnPixels(zoom) +
                                  " error=" + (map.LastRenderError == null ? "нет" : map.LastRenderError.GetType().Name));
                    sb.AppendLine(WeatherPlateEvidence(zoom, sess));

                    map.pixelsPerMeter = keepPpm;
                    map.camCenterX = keepX;
                    map.camCenterY = keepY;
                    map.InvalidateVisual();
                    w.UpdateLayout();
                }
                catch (Exception ex)
                {
                    sb.AppendLine("EXCEPTION render_zoomout " + ex.GetType().Name + ": " + ex.Message);
                    problems++;
                }
            }

            // Кадр с погодным слоем и без него: разница доказывает, что плашка/стрелки
            // ветра действительно рисуются. Если слой не меняет картинку — это дефект.
            if (map.showWeather && map.GetSession != null && map.GetSession() != null)
            {
                try
                {
                    RenderTargetBitmap on = ShotOf(map);
                    map.showWeather = false;
                    map.InvalidateVisual();
                    // Тот же принцип, что у трассеров: выкачиваем очередь рендера,
                    // иначе кадр «off» может быть снят из кэша и слой не заметно.
                    FlushRender(w);
                    RenderTargetBitmap off = ShotOf(map);
                    int diff = CountPixelDiff(on, off);
                    sb.AppendLine("WEATHER_LAYER diff=" + diff);
                    if (diff < 200)
                    {
                        sb.AppendLine("    WEATHER_LAYER_EMPTY слой не изменил кадр");
                        problems++;
                    }
                    SaveShot(on, "radar-weather-on");
                    SaveShot(off, "radar-weather-off");
                    map.showWeather = true;
                    map.InvalidateVisual();
                    FlushRender(w);
                }
                catch (Exception ex)
                {
                    sb.AppendLine("EXCEPTION weather_layer " + ex.GetType().Name + ": " + ex.Message);
                    problems++;
                }
            }

            // Трассеры и пушечный огонь. По умолчанию слой теперь ВКЛЮЧЁН, поэтому проба
            // проверяет и геометрию, и пиксели. Важно про масштаб: на общем виде боя
            // линия трассера (сотни метров) КОРОЧЕ иконки стреляющего юнита и целиком
            // спрятана под ней — поэтому пиксельная проверка делается «в упор»:
            // камера подводится к активной трассе, и там слой обязан быть виден.
            if (map.GetSession != null)
            {
                try
                {
                    DebriefSession trSess = map.GetSession();
                    if (trSess != null && trSess.Tracers != null && trSess.Tracers.Count > 0)
                    {
                        double tNow = map.GetCurrentTime != null ? map.GetCurrentTime() : 0.0;
                        int active = 0;
                        DebriefSample trA = null, trB = null;
                        foreach (DebriefTracer tr in trSess.Tracers)
                        {
                            if (tr == null || tr.Track == null || tr.Track.Count < 2) continue;
                            if (tNow >= tr.FirstTime && tNow <= tr.LastTime + 0.35)
                            {
                                active++;
                                if (trA == null)
                                {
                                    trA = tr.Track[0];
                                    trB = tr.Track[tr.Track.Count - 1];
                                }
                            }
                        }
                        bool keepTr = map.showTracers;
                        double keepPpm = map.pixelsPerMeter;
                        double keepCx = map.camCenterX;
                        double keepCy = map.camCenterY;
                        int strokesOn = map.TracerStrokes;
                        int trDiff = 0;
                        RenderTargetBitmap trOn = null, trOff = null;
                        if (trA != null && trB != null)
                        {
                            // «В упор»: трасса занимает ~260 px, камера в её середине.
                            double spanM = Math.Max(300.0,
                                Math.Max(Math.Abs(trB.X - trA.X), Math.Abs(trB.Y - trA.Y)) + 800.0);
                            map.camCenterX = (trA.X + trB.X) * 0.5;
                            map.camCenterY = (trA.Y + trB.Y) * 0.5;
                            map.pixelsPerMeter = Math.Max(0.002, Math.Min(0.2, 260.0 / spanM));
                            map.InvalidateVisual();
                            FlushRender(w);

                            trOn = ShotOf(map);
                            map.showTracers = false;
                            map.InvalidateVisual();
                            FlushRender(w);
                            trOff = ShotOf(map);
                            trDiff = CountPixelDiff(trOn, trOff);
                        }
                        map.pixelsPerMeter = keepPpm;
                        map.camCenterX = keepCx;
                        map.camCenterY = keepCy;
                        map.showTracers = keepTr;
                        map.InvalidateVisual();
                        FlushRender(w);
                        if (trOn != null && trOff != null)
                        {
                            SaveShot(trOn, "radar-tracers-on");
                            SaveShot(trOff, "radar-tracers-off");
                        }
                        sb.AppendLine("TRACERS total=" + trSess.Tracers.Count + " active=" + active +
                                      " strokes=" + strokesOn + " diff=" + trDiff + " enabled=" + keepTr);
                        if (!keepTr)
                        {
                            sb.AppendLine("    TRACERS_DEFAULT_OFF слой выключен по умолчанию");
                            problems++;
                        }
                        if (active > 0 && strokesOn <= 0)
                        {
                            sb.AppendLine("    TRACERS_LAYER_EMPTY есть активные трассы, а отрезков в геометрии нет");
                            problems++;
                        }
                        if (active > 0 && trDiff <= 0)
                        {
                            sb.AppendLine("    TRACERS_INVISIBLE в упор к трассе слой не меняет кадр");
                            problems++;
                        }
                    }
                }
                catch (Exception ex)
                {
                    sb.AppendLine("EXCEPTION tracers_layer " + ex.GetType().Name + ": " + ex.Message);
                    problems++;
                }
            }

            // Третий кадр — 3D-режим карты: там другой рельеф (каркас гор по
            // GetGroundAltitudeAt, 130x130 полигонов) и другие ветки отрисовки юнитов.
            // Для пустой сессии блок пропускаем: он ничего не добавит.
            DebriefSession s3d = map.GetSession != null ? map.GetSession() : null;
            if (s3d != null)
            {
                try
                {
                    map.is3DMode = true;
                    map.InvalidateVisual();
                    w.UpdateLayout();
                    RenderTargetBitmap rtb3 = new RenderTargetBitmap(
                        Math.Max(16, (int)Math.Round(w.ActualWidth)),
                        Math.Max(16, (int)Math.Round(w.ActualHeight)), 96, 96, PixelFormats.Pbgra32);
                    rtb3.Render(w);
                    int drawn3 = CountDrawnPixels(rtb3);
                    sb.AppendLine("RENDER_3D size=" + rtb3.PixelWidth + "x" + rtb3.PixelHeight +
                                  " drawn=" + drawn3 +
                                  " error=" + (map.LastRenderError == null ? "нет" : map.LastRenderError.GetType().Name + ": " + map.LastRenderError.Message));
                    if (map.LastRenderError != null || drawn3 <= 0)
                    {
                        sb.AppendLine("    RENDER_3D_FAILED кадр 3D не нарисован");
                        problems++;
                    }
                    map.is3DMode = false;
                    map.InvalidateVisual();
                    w.UpdateLayout();
                }
                catch (Exception ex)
                {
                    sb.AppendLine("EXCEPTION render_3d " + ex.GetType().Name + ": " + ex.Message);
                    problems++;
                }
            }

            // На минимальном размере кадр тоже должен строиться.
            try
            {
                if (!double.IsNaN(w.MinWidth) && w.MinWidth > 0)
                {
                    double saveW = w.Width, saveH = w.Height;
                    w.Width = w.MinWidth;
                    w.Height = w.MinHeight;
                    w.UpdateLayout();
                    RenderTargetBitmap rtb2 = new RenderTargetBitmap(
                        Math.Max(16, (int)Math.Round(w.ActualWidth)),
                        Math.Max(16, (int)Math.Round(w.ActualHeight)), 96, 96, PixelFormats.Pbgra32);
                    rtb2.Render(w);
                    sb.AppendLine("RENDER_MIN size=" + rtb2.PixelWidth + "x" + rtb2.PixelHeight +
                                  " drawn=" + CountDrawnPixels(rtb2) +
                                  " error=" + (map.LastRenderError == null ? "нет" : map.LastRenderError.GetType().Name));
                    if (map.LastRenderError != null) problems++;
                    w.Width = saveW;
                    w.Height = saveH;
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine("EXCEPTION render_min " + ex.GetType().Name + ": " + ex.Message);
                problems++;
            }
            return problems;
        }

        // Сохранение кадра рядом с отчётом. Ошибки записи не считаются проблемой
        // вёрстки: снимок — вспомогательный артефакт, а не проверка.
        private static void SaveShot(RenderTargetBitmap bmp, string suffix)
        {
            if (bmp == null || string.IsNullOrEmpty(probeShotBase)) return;
            try
            {
                string path = Path.ChangeExtension(probeShotBase, null) + "." + suffix + ".png";
                PngBitmapEncoder enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(bmp));
                using (FileStream fs = new FileStream(path, FileMode.Create, FileAccess.Write))
                    enc.Save(fs);
            }
            catch { }
        }

        // Число пикселей, различающихся в двух кадрах (шаг 2, как в CountDrawnPixels).
        private static int CountPixelDiff(RenderTargetBitmap a, RenderTargetBitmap b)
        {
            if (a == null || b == null) return 0;
            if (a.PixelWidth != b.PixelWidth || a.PixelHeight != b.PixelHeight) return int.MaxValue;
            int pw = a.PixelWidth, ph = a.PixelHeight;
            int stride = pw * 4;
            byte[] pa = new byte[stride * ph];
            byte[] pb = new byte[stride * ph];
            a.CopyPixels(pa, stride, 0);
            b.CopyPixels(pb, stride, 0);
            int diff = 0;
            for (int y = 0; y < ph; y += 2)
            {
                for (int x = 0; x < pw; x += 2)
                {
                    int i = y * stride + x * 4;
                    if (Math.Abs(pa[i] - pb[i]) > 3 || Math.Abs(pa[i + 1] - pb[i + 1]) > 3 ||
                        Math.Abs(pa[i + 2] - pb[i + 2]) > 3 || Math.Abs(pa[i + 3] - pb[i + 3]) > 3)
                        diff++;
                }
            }
            return diff;
        }

        // Числовое доказательство метеослоя и океана на снятом кадре карты:
        //   WATER — доля пикселей ровно цвета воды сессии: значит, за краем тайла
        //           нарисована вода, а не фон панели (раньше там был фон);
        //   CYAN  — пиксели роза ветров/рамка метеоплашки в правом нижнем углу:
        //           плашка действительно нарисована, а не «задумана».
        // Проверка справочная (проблем не начисляет): у сессии без сценария
        // cyan-пикселей нет по построению, и это не дефект вёрстки.
        private static string WeatherPlateEvidence(RenderTargetBitmap bmp, DebriefSession s)
        {
            if (bmp == null) return "WEATHER_SCAN нет кадра";
            int pw = bmp.PixelWidth, ph = bmp.PixelHeight;
            if (pw <= 0 || ph <= 0) return "WEATHER_SCAN нет кадра";
            int stride = pw * 4;
            byte[] px = new byte[stride * ph];
            bmp.CopyPixels(px, stride, 0);

            System.Drawing.Color wc = s == null ? System.Drawing.Color.Empty : s.WaterColor;
            int water = 0, cyan = 0, total = 0;
            for (int y = 0; y < ph; y += 2)
            {
                for (int x = 0; x < pw; x += 2)
                {
                    int i = y * stride + x * 4;
                    int b = px[i], g = px[i + 1], r = px[i + 2];
                    total++;
                    // Цвет воды сравниваем с палитрой подложки (допуск на сглаживание).
                    if (Math.Abs(r - wc.R) <= 3 && Math.Abs(g - wc.G) <= 3 && Math.Abs(b - wc.B) <= 3) water++;
                    // Метеоплашка живёт в правом нижнем углу: там ищем «циановые» пиксели.
                    if (x > pw - 360 && y > ph - 140 && b > 70 && g > 70 && b > r + 25 && g > r + 25) cyan++;
                }
            }
            double frac = total <= 0 ? 0.0 : (double)water / total;
            double cyanFrac = total <= 0 ? 0.0 : (double)cyan / total;
            return "WEATHER_SCAN water=" + frac.ToString("0.000", CultureInfo.InvariantCulture) +
                   " cyan=" + cyan +
                   " cyanFrac=" + cyanFrac.ToString("0.0000", CultureInfo.InvariantCulture);
        }

        // Проверка 3D-вида дебрифинга (Radar3DView на Viewport3D). Здесь нельзя
        // ограничиться геометрией: сцена собирается в модели, а видно ли её —
        // вопрос отдельный. Поэтому кадр снимается в RenderTargetBitmap и
        // считается число закрашенных пикселей, как у 2D-карты.
        //
        // Заодно проверяется то, что в OpenGL-версии проверялось только руками:
        //   • смена камеры действительно пересобирает сцену;
        //   • повторный Refresh с ТЕМИ ЖЕ входами сцену НЕ пересобирает (кэш);
        //   • четыре метода звука РЭБ существуют и не падают.
        // 3D-вид дебрифинга — WinForms-контрол с OpenGL. Его содержимое нельзя
        // снять через RenderTargetBitmap (airspace), поэтому проверяем то, что
        // действительно важно: контекст создан и кадры реально рисуются.
        private static int ProbeRadar3D(Window w, StringBuilder sb)
        {
            OpenGLRadarControl gl = FindGlControl(w);
            if (gl == null) return 0;

            int problems = 0;
            try
            {
                DebriefSession s = gl.GetSession != null ? gl.GetSession() : null;
                sb.AppendLine("GL size=" + gl.Width + "x" + gl.Height +
                              " session=" + (s == null ? "нет" : s.Title));

                int before = gl.FrameCount;
                gl.Refresh();
                System.Windows.Forms.Application.DoEvents();
                sb.AppendLine("RENDER_GL frames=" + (gl.FrameCount - before) +
                              " total=" + gl.FrameCount + " error=" + (gl.LastPaintError == null ? "нет" : gl.LastPaintError.GetType().Name));
                if (gl.FrameCount <= before)
                {
                    sb.AppendLine("    GL_NOFRAME 3D-слой не отрисовал ни одного кадра");
                    problems++;
                }
                if (gl.LastPaintError != null) problems++;

                // Слои: выключение рельефа и возврат не должны ломать кадр.
                Func<bool> keepTerrain = gl.GetShowTerrain;
                gl.GetShowTerrain = delegate { return false; };
                before = gl.FrameCount;
                gl.Refresh();
                System.Windows.Forms.Application.DoEvents();
                sb.AppendLine("RENDER_GL_NOTERRAIN frames=" + (gl.FrameCount - before) +
                              " error=" + (gl.LastPaintError == null ? "нет" : gl.LastPaintError.GetType().Name));
                if (gl.FrameCount <= before || gl.LastPaintError != null) problems++;
                gl.GetShowTerrain = keepTerrain;

                // Смена камеры: кадр обязан пройти без исключения.
                Func<double> keepYaw = gl.GetYaw;
                Func<double> keepPitch = gl.GetPitch;
                Func<double> keepDist = gl.GetCamDist;
                gl.GetYaw = delegate { return 95.0; };
                gl.GetPitch = delegate { return 22.0; };
                gl.GetCamDist = delegate { return 14.0; };
                before = gl.FrameCount;
                gl.Refresh();
                System.Windows.Forms.Application.DoEvents();
                sb.AppendLine("RENDER_GL_CAM frames=" + (gl.FrameCount - before) +
                              " error=" + (gl.LastPaintError == null ? "нет" : gl.LastPaintError.GetType().Name));
                if (gl.FrameCount <= before || gl.LastPaintError != null) problems++;
                gl.GetYaw = keepYaw;
                gl.GetPitch = keepPitch;
                gl.GetCamDist = keepDist;

                // Погода в 3D: штрихи ветра считаются кадром (RenderTargetBitmap содержимое
            // WinForms-контрола не снимает). Если у сессии есть ветер — слой обязан
            // рисовать штрихи, а выключенный переключатель обязан их гасить.
            try
            {
                DebriefSession sw = gl.GetSession != null ? gl.GetSession() : null;
                Func<bool> keepWeather = gl.GetShowWeather;
                int strokesOn = gl.WeatherStrokes;
                gl.GetShowWeather = delegate { return false; };
                before = gl.FrameCount;
                gl.Refresh();
                System.Windows.Forms.Application.DoEvents();
                int strokesOff = gl.WeatherStrokes;
                sb.AppendLine("WEATHER_GL on=" + strokesOn + " off=" + strokesOff);
                if (sw != null && sw.WeatherKnown && sw.WindSpeedMs >= 0.4 && strokesOn <= 0)
                {
                    sb.AppendLine("    WEATHER_GL_EMPTY ветер есть, а штрихи не нарисованы");
                    problems++;
                }
                if (strokesOff != 0)
                {
                    sb.AppendLine("    WEATHER_GL_STUCK слой не отключается");
                    problems++;
                }
                gl.GetShowWeather = keepWeather;
                gl.Refresh();
                System.Windows.Forms.Application.DoEvents();
            }
            catch (Exception ex)
            {
                sb.AppendLine("EXCEPTION weather_gl " + ex.GetType().Name + ": " + ex.Message);
                problems++;
            }

            // Контракт звука РЭБ: форма дёргает эти методы при перемотке.
                try
                {
                    gl.PauseJamContinuous();
                    gl.ResumeJamContinuous();
                    gl.ResetJamTriggers();
                    gl.StopJamContinuous();
                    sb.AppendLine("SOUND jam=ok");
                }
                catch (Exception ex)
                {
                    sb.AppendLine("    SOUND_FAILED " + ex.GetType().Name + ": " + ex.Message);
                    problems++;
                }

                // Минимальный размер окна: 3D-слой обязан рисовать и там.
                if (!double.IsNaN(w.MinWidth) && w.MinWidth > 0)
                {
                    double saveW = w.Width, saveH = w.Height;
                    w.Width = w.MinWidth;
                    w.Height = w.MinHeight;
                    w.UpdateLayout();
                    before = gl.FrameCount;
                    gl.Refresh();
                    System.Windows.Forms.Application.DoEvents();
                    sb.AppendLine("RENDER_GL_MIN frames=" + (gl.FrameCount - before) +
                                  " size=" + gl.Width + "x" + gl.Height);
                    if (gl.FrameCount <= before) problems++;
                    w.Width = saveW;
                    w.Height = saveH;
                    w.UpdateLayout();
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine("EXCEPTION render3d " + ex.GetType().Name + ": " + ex.Message);
                problems++;
            }
            return problems;
        }

        // GL-контрол лежит внутри WindowsFormsHost: ищем хост и берём его Child.
        private static OpenGLRadarControl FindGlControl(DependencyObject node)
        {
            if (node == null) return null;
            WindowsFormsHost host = node as WindowsFormsHost;
            if (host != null)
            {
                OpenGLRadarControl hit = host.Child as OpenGLRadarControl;
                if (hit != null) return hit;
            }
            int n = VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < n; i++)
            {
                OpenGLRadarControl found = FindGlControl(VisualTreeHelper.GetChild(node, i));
                if (found != null) return found;
            }
            return null;
        }

        // Сколько пикселей отличается от фона панели (Theme.BgDeep). Для карты без
        // сессии ненулевое значение означает, что сетка и подсказка реально нарисованы.
        private static int CountDrawnPixels(RenderTargetBitmap bmp)
        {
            int pw = bmp.PixelWidth, ph = bmp.PixelHeight;
            if (pw <= 0 || ph <= 0) return 0;
            int stride = pw * 4;
            byte[] px = new byte[stride * ph];
            bmp.CopyPixels(px, stride, 0);

            Color bg = UiTheme.BgDeep;
            int drawn = 0;
            // Шаг 2 по обеим осям: для проверки «что-то нарисовано» плотности хватает,
            // а полный перебор 630 тыс. пикселей на пробе не нужен.
            for (int y = 0; y < ph; y += 2)
            {
                for (int x = 0; x < pw; x += 2)
                {
                    int i = y * stride + x * 4;
                    int b = px[i], g = px[i + 1], r = px[i + 2], a = px[i + 3];
                    if (a == 0) continue;
                    if (Math.Abs(b - bg.B) > 8 || Math.Abs(g - bg.G) > 8 || Math.Abs(r - bg.R) > 8) drawn++;
                }
            }
            return drawn;
        }

        private static Window CreateRadarMap(bool live)
        {
            // Карта боя. Без сессии рисуется только сетка и подсказка внизу — это
            // проверяет, что контрол строится, раскладывается и рисует. В «живом»
            // варианте грузится настоящий повтор из фикстур: только так исполняются
            // тяжёлые ветки (рельеф, лучи, юниты, HUD), которых без сессии нет.
            DebriefSession s = null;
            double t0 = 0.0;
            if (live)
            {
                try
                {
                    string path = Path.Combine(Environment.CurrentDirectory, "_tv\\A1\\replay.vtr");
                    s = DebriefEngine.LoadSession(path, "shutze");
                }
                catch { s = null; }
                if (s != null && s.Duration > 0.1) t0 = s.Duration * 0.5;
            }

            RadarMapControl map = new RadarMapControl();
            map.Name = live ? "radarMapLive" : "radarMap";
            map.GetSession = delegate { return s; };
            map.GetCurrentTime = delegate { return t0; };
            if (live)
            {
                // Тепловая карта включена намеренно: это отдельная ветка отрисовки
                // (HeatmapBuilder.Build + свои цвета).
                map.showHeatmap = true;
                map.isPlaying = true;
            }

            ChromeWindow win = new ChromeWindow();
            win.Title = live ? "VTOL QoL — проба карты боя (живой кадр)" : "VTOL QoL — проба карты боя";
            win.Caption = live ? "КАРТА БОЯ (ЖИВОЙ КАДР)" : "КАРТА БОЯ (ПРОБА)";
            win.Width = 900;
            win.Height = 700;
            win.MinWidth = 660;
            win.MinHeight = 520;
            win.Content = map;
            return win;
        }

        // Поиск контрола по имени (x:Name) — нужен, например, для проверки
        // конкретной кнопки («Удалить»), а не первой попавшейся её типа.
        private static T FindNamed<T>(DependencyObject node, string name) where T : FrameworkElement
        {
            if (node == null) return null;
            T fe = node as T;
            if (fe != null && string.Equals(fe.Name, name, StringComparison.Ordinal)) return fe;
            int n = VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < n; i++)
            {
                T found = FindNamed<T>(VisualTreeHelper.GetChild(node, i), name);
                if (found != null) return found;
            }
            return null;
        }

        // Поиск контрола внутри окна: в составных окнах карты лежат не в Content,
        // а в панелях — без этого проба молча пропускала бы их.
        private static T FindChild<T>(DependencyObject node) where T : DependencyObject
        {
            if (node == null) return null;
            T hit = node as T;
            if (hit != null) return hit;
            int n = VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < n; i++)
            {
                T found = FindChild<T>(VisualTreeHelper.GetChild(node, i));
                if (found != null) return found;
            }
            return null;
        }

        private static Window CreateDebrief(bool live)
        {
            // Окно дебрифинга целиком: без сессии проверяются вёрстка и пустые
            // состояния панелей, в «живом» варианте грузится фикстура — только
            // так исполняются разбор, хронология, пуски и телеметрия.
            DebriefWindow w = new DebriefWindow(false);
            if (live) w.ProbeLoadLive(Path.Combine(Environment.CurrentDirectory, "_tv\\A1\\replay.vtr"), "shutze");
            return w;
        }

        private static string Num(double v)
        {
            return v.ToString("0.#", CultureInfo.InvariantCulture);
        }

        // Обход дерева. Возвращает число найденных проблем.
        // Внутренности полосы прокрутки не проверяем: там Track/RepeatButton
        // нулевой толщины, и они «вылезают» из своих родителей по определению
        // шаблона. Иначе проба даёт ложные OUT_OF_PARENT на любом списке.
        //
        // А ВОТ содержимое ScrollViewer проверять обязательно (см. гейт ниже):
        // в него заворачивают длинный текст (UiMessageBox), и раньше обход
        // останавливался на шаблоне ScrollViewer — текст вопроса исчезал из отчёта.
        //
        // СПИСКИ И ТАБЛИЦЫ (UiTable = ListView + GridView, а также ListBox:
        // «Ливреи», списки разбора/пусков дебрифа, бэкапы) — отдельное исключение
        // (см. InsideItemsList). Обход обрывался уже на шаблоне самого списка
        // (Border с TemplatedParent = список), поэтому ни строк, ни ячеек, ни
        // шапки в отчёте НЕ БЫЛО: «problems=0» по окнам со таблицами («Серверы»,
        // «Треки», «Журнал», «Статистика») и списками («Ливреи») вёрстку самих
        // списков не проверял вообще. Теперь строка (ListBoxItem/ListViewItem),
        // её шаблон (Border → GridViewRowPresenter), текст ячеек из DataTemplate
        // и заголовки колонок измеряются как обычные элементы. Проверено отдельным
        // опытом на живом WPF (без сборки проекта): до правки список давал 0 строк
        // отчёта, после — строки, ячейки и шапку.
        private static int DumpTree(Window w, DependencyObject node, StringBuilder sb)
        {
            // Внутренности шаблонов контролов (UiTextBox, ComboBox и т.п.) тоже
            // не проверяем: рамка, содержимое и подсказка лежат друг на друге
            // НАМЕРЕННО. Проверять надо сам контрол, а не его начинку.
            // Исключение из этого правила ровно одно — СПИСОК (UiTable/ListView и ListBox):
            // его шаблон (Border → ScrollViewer → ItemsPresenter → строки) и строки
            // с ячейками — это и есть содержимое, которое надо мерить. Без него
            // обход умирал на шаблоне самого списка и строк в отчёте не было
            // (см. InsideItemsList и комментарий к DumpTree).
            FrameworkElement nodeFe = node as FrameworkElement;
            if (nodeFe != null && nodeFe.TemplatedParent != null && !(nodeFe.TemplatedParent is ChromeWindow) && !(node is ContentPresenter) && !InsideItemsList(node))
            {
                if (InsideScrollBar(node)) return 0;
                if (!(nodeFe.TemplatedParent is ScrollViewer)) return 0;
            }

            int problems = 0;
            FrameworkElement fe = node as FrameworkElement;
            if (fe != null && ShouldReport(fe))
            {
                Rect rc = RectOf(fe, w);
                string label = "  " + Kind(fe) + " " + NameOf(fe) + " at " +
                               Num(rc.X) + "," + Num(rc.Y) + " size " + Num(rc.Width) + "x" + Num(rc.Height);
                string text = TextOf(fe);
                if (text.Length > 0) label += " text=[" + text + "]";
                sb.AppendLine(label);

                // 1) Элемент вылез за родителя.
                FrameworkElement parent = VisualTreeHelper.GetParent(fe) as FrameworkElement;
                if (parent != null)
                {
                    Rect pr = RectOf(parent, w);
                    // ВНУТРИ СТРОКИ СПИСКА «вылез за родителя» не проверяем вообще.
                    // Геометрию строки целиком задаёт панель элементов, а не наш
                    // прямоугольник: обе стороны строки — это scroll extent. Строка
                    // шире вьюпорта (сумма колонок GridView больше видимой области),
                    // последняя строка обрезана нижней кромкой, а виртуализующая
                    // панель вообще реализует лишнюю строку ниже панели — всё это
                    // ШТАТНО. Замеры на живом WPF (tmp_probe_vertical.ps1): строгое
                    // сравнение права давало по строке на каждую видимую строку
                    // (на сборке debrief-live 214, logbook 24, servers 2), строгое
                    // сравнение низа/начала — 1–2 ложных на КАЖДОМ списке с
                    // частично видимой последней строкой (строка 17 px в панели
                    // 159 px). Сверять с extent панели нельзя: VirtualizingStackPanel
                    // при ScrollUnit=Item меряет extent в элементах, а не в пикселях.
                    // Сами строки при этом остаются в отчёте (координаты видны),
                    // а обрезка текста по-прежнему ловится правилом TEXT_CLIPPED.
                    if (!InsideRow(fe))
                    {
                        bool outside = rc.Left < pr.Left - 1 || rc.Top < pr.Top - 1 ||
                                       rc.Right > pr.Right + 1 || rc.Bottom > pr.Bottom + 1;
                        if (outside)
                        {
                            sb.AppendLine("    OUT_OF_PARENT parent=" + Kind(parent) + " " + NameOf(parent) +
                                          " bounds " + Num(pr.X) + "," + Num(pr.Y) + " " + Num(pr.Width) + "x" + Num(pr.Height));
                            problems++;
                        }
                    }

                    // 2) Соседи перекрываются больше чем на 2 px.
                    Panel panel = parent as Panel;
                    if (panel != null)
                    {
                        for (int i = 0; i < panel.Children.Count; i++)
                        {
                            FrameworkElement other = panel.Children[i] as FrameworkElement;
                            if (other == null || ReferenceEquals(other, fe) || !ShouldReport(other)) continue;
                            Rect orc = RectOf(other, w);
                            Rect inter = Rect.Intersect(rc, orc);
                            if (inter.IsEmpty || inter.Width <= 2 || inter.Height <= 2) continue;
                            sb.AppendLine("    OVERLAP with " + Kind(other) + " " + NameOf(other) +
                                          " by " + Num(inter.Width) + "x" + Num(inter.Height));
                            problems++;
                        }
                    }
                }

                // 3) Текст не влезает в элемент.
                if (fe is TextBlock)
                {
                    TextBlock tb = (TextBlock)fe;
                    // Многоточие в конце — ОСОЗНАННАЯ обрезка (ячейки таблицы, как
                    // TextFormatFlags.EndEllipsis в WinForms), это не дефект.
                    if (tb.ActualWidth > 0 && tb.TextWrapping == TextWrapping.NoWrap &&
                        tb.TextTrimming == TextTrimming.None)
                    {
                        FormattedText ft = UiTheme.TextOf(tb.Text, FaceOf(tb), tb.FontSize, tb.Foreground, UiTheme.Dpi(fe));
                        // Допуск 2 px, а не 1: у АВТОРАЗМЕРНОГО TextBlock ширину
                        // посчитал сам WPF по реальным глифам, а FormattedText в
                        // пробе меряет чуть иначе — расхождение в доли пикселя
                        // (замер на сборке: «Название сервера» 99 против 100.6,
                        // «Дата и время» 72 против 73.2). Это НЕ обрезка: колонки
                        // там втрое шире текста. Настоящая обрезка отличается на
                        // целые пиксели и на слова, поэтому +2 px её не маскирует.
                        if (ft.Width > tb.ActualWidth + 2)
                        {
                            sb.AppendLine("    TEXT_CLIPPED need " + Num(ft.Width) + " have " + Num(tb.ActualWidth));
                            problems++;
                        }
                    }
                }
                else if (fe is GlowButton || fe is ThemeCheck)
                {
                    FormattedText ft = UiTheme.TextOf(TextOf(fe), UiTheme.UiFace, UiTheme.UiSize,
                        UiTheme.TextBrush, UiTheme.Dpi(fe));
                    if (ft.Width > fe.ActualWidth - 8)
                    {
                        sb.AppendLine("    TEXT_CLIPPED need " + Num(ft.Width) + " have " + Num(fe.ActualWidth));
                        problems++;
                    }
                }
            }

            int n = VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < n; i++) problems += DumpTree(w, VisualTreeHelper.GetChild(node, i), sb);
            return problems;
        }

        private static bool ShouldReport(FrameworkElement fe)
        {
            if (fe is UiBackdrop) return false;
            // Карточка-подложка (GlassCard) рисует общий фон секции, а её
            // содержимое лежит НАД ней как сосед по Canvas — это норма, а не
            // наложение. В паре «карточка ↔ контрол» проверяем только контрол,
            // иначе каждый элемент на подложке даёт ложный OVERLAP.
            if (fe is GlassCard) return false;
            if (fe.ActualWidth <= 0 || fe.ActualHeight <= 0) return false;
            if (!string.IsNullOrEmpty(fe.Name)) return true;
            // Строка списка/таблицы и её содержимое: без этих типов шапка и строки
            // в отчёт не попадали (см. комментарий к DumpTree). ListBoxItem —
            // базовый тип для ListViewItem, поэтому покрывает и таблицы, и
            // обычные списки. Заголовок колонки репортим без захода внутрь его
            // шаблона — этого хватает, чтобы проверить числами, что шапка вообще
            // есть и какой высоты.
            return fe is GlowButton || fe is ThemeCheck || fe is SeekBar || fe is PaletteSelector ||
                   fe is UiDropDown || fe is UiTextBox || fe is UiTextArea ||
                   fe is TextBlock || fe is GlassCard || fe is Button ||
                   fe is ListBoxItem || fe is GridViewRowPresenter || fe is GridViewColumnHeader;
        }

        // Элемент находится внутри полосы прокрутки: её шаблон (Track/RepeatButton
        // нулевой толщины) — не наш UI, и он «вылезает» из родителей по определению.
        private static bool InsideScrollBar(DependencyObject node)
        {
            DependencyObject cur = node;
            while (cur != null)
            {
                if (cur is ScrollBar) return true;
                if (cur is Window) return false;
                cur = VisualTreeHelper.GetParent(cur);
            }
            return false;
        }

        // Элемент находится внутри списка с контейнерами (UiTable = ListView+GridView,
        // а также ListBox: «Ливреи», списки разбора/пусков дебрифа, бэкапы).
        // Нужно, чтобы гейт «не заходим в шаблоны» пропускал список целиком: сначала
        // его шаблон (Border → ScrollViewer → ItemsPresenter), потом виртуальную
        // панель, строки (ListViewItem/ListBoxItem), шаблон строки
        // (Border → GridViewRowPresenter) и текст ячеек из DataTemplate.
        // ListView наследуется от ListBox, поэтому одной проверки достаточно.
        // Проверено отдельным опытом на живом WPF: с исключением «только строка»
        // отчёт всё равно пуст — обрыв происходит выше, на Border шаблона списка
        // (TemplatedParent = сам список), поэтому исключение должно быть по всему
        // списку. Полоса прокрутки из обхода исключена: её Track/Thumb нулевой
        // толщины и «вылезают» по определению шаблона.
        private static bool InsideItemsList(DependencyObject node)
        {
            DependencyObject cur = node;
            while (cur != null)
            {
                // Внутренности полосы прокрутки не проверяем ни при каких условиях:
                // поэтому здесь ВОЗВРАЩАЕМ false — такой узел дальше отсечёт
                // обычная проверка InsideScrollBar.
                if (cur is ScrollBar) return false;
                if (cur is ListBox) return true;
                if (cur is Window) return false;
                cur = VisualTreeHelper.GetParent(cur);
            }
            return false;
        }

        // Элемент принадлежит строке списка (контейнер ListBoxItem/ListViewItem или
        // что-либо внутри его шаблона/DataTemplate). Для таких элементов проверка
        // «вылез за родителя» не имеет смысла: положение и размер строки задаёт
        // панель элементов, а переполнение в любую сторону — это прокрутка
        // (см. комментарий в DumpTree). ListViewItem наследуется от ListBoxItem,
        // поэтому одна проверка покрывает и таблицы, и обычные списки.
        private static bool InsideRow(DependencyObject node)
        {
            DependencyObject cur = node;
            while (cur != null)
            {
                if (cur is ScrollBar) return false;
                if (cur is ListBoxItem) return true;
                if (cur is Window) return false;
                cur = VisualTreeHelper.GetParent(cur);
            }
            return false;
        }

        // Гарнитура элемента: текст надо мерить тем шрифтом, которым он нарисован
        // (в таблице это Consolas, и она шире Segoe UI — иначе обрезка считается
        // неверно).
        private static Typeface FaceOf(TextBlock tb)
        {
            FontFamily ff = tb.FontFamily;
            bool mono = false;
            try { mono = ff != null && ff.Source != null && ff.Source.IndexOf("Consolas", StringComparison.OrdinalIgnoreCase) >= 0; }
            catch { }
            if (mono) return UiTheme.MonoFace;
            return tb.FontWeight == FontWeights.SemiBold || tb.FontWeight == FontWeights.Bold
                ? UiTheme.UiBoldFace
                : UiTheme.UiFace;
        }

        private static string Kind(FrameworkElement fe)
        {
            return fe.GetType().Name;
        }

        private static string NameOf(FrameworkElement fe)
        {
            return string.IsNullOrEmpty(fe.Name) ? "-" : fe.Name;
        }

        private static string TextOf(FrameworkElement fe)
        {
            TextBlock tb = fe as TextBlock;
            if (tb != null) return tb.Text ?? "";
            ContentControl cc = fe as ContentControl;
            if (cc != null) return (cc.Content as string) ?? "";
            return "";
        }

        // Абсолютные координаты элемента в системе координат окна.
        private static Rect RectOf(FrameworkElement fe, Window w)
        {
            try
            {
                Point p = fe.TranslatePoint(new Point(0, 0), w);
                return new Rect(p.X, p.Y, fe.ActualWidth, fe.ActualHeight);
            }
            catch
            {
                return Rect.Empty;
            }
        }
    }
}
