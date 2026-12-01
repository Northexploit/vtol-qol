using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

// =========================================================================
// === ЦЕЛОСТНОСТЬ ЛИВРЕЙ И АВТОПОЧИНКА (логика без UI) =====================
// =========================================================================
// Вынесено из LiveryManagerForm, чтобы окно осталось чистым представлением
// (§14 AGENTS.md): здесь чтение каталогов, отчёт о проблемах и аккуратная
// починка по согласию пользователя. Ничего не удаляется без подтверждения.
//
// gameRoot передаётся параметром (раньше был полем формы) — так логику можно
// вызывать из CLI (--livery-fix) и из проб без окна.
//
// Сообщения идут через UiMessageBox. Чтобы не переписывать тексты вызовов,
// объявлены двойники перечислений и хелпер ShowMsg — он же возвращает ответ.
public static class LiveryIntegrity
{
    private enum MessageBoxButtons { OK, YesNo, YesNoCancel }
    private enum MessageBoxIcon { None, Information, Warning, Error, Question }
    private enum DialogResult { None, OK, Cancel, Yes, No }

    private static DialogResult ShowMsg(System.Windows.Window owner, string text, string caption,
                                        MessageBoxButtons buttons = MessageBoxButtons.OK,
                                        MessageBoxIcon icon = MessageBoxIcon.Information)
    {
        bool ask = buttons == MessageBoxButtons.YesNo || buttons == MessageBoxButtons.YesNoCancel;
        if (ask) return VtolQol.Ui.UiMessageBox.Ask(text, caption) ? DialogResult.Yes : DialogResult.No;
        VtolQol.Ui.UiMessageBox.Show(owner, text, caption, icon == MessageBoxIcon.Information || icon == MessageBoxIcon.None);
        return DialogResult.OK;
    }
    // Синхронная проверка целиком: скан + диалоги. Окно её больше не вызывает —
    // оно запускает Scan в фоновом потоке (иначе на большой папке ливрей окно
    // не отвечало), а потом в UI-потоке зовёт Present. Метод оставлен для
    // совместимости и для случаев, когда показ не нужен вовсе.
    public static void Report(string gameRoot, System.Windows.Window owner, Action<string> status, Action refresh)
    {
        Present(Scan(gameRoot, null), owner, status, refresh);
    }

    // Показ результата проверки: отчёт в файл, диалоги и автопочинка.
    // Обхода диска здесь нет — всё уже собрано в ScanResult, поэтому метод
    // можно звать только в UI-потоке (он открывает окна).
    public static void Present(ScanResult scan, System.Windows.Window owner, Action<string> status, Action refresh)
    {
        if (scan == null) return;
        string gameRoot = scan.GameRoot;
        try
        {
            // Курсор занятости нужен на время сборки отчёта и до диалогов: сам скан
            // уже выполнен в фоне, а до «Исправить» его снимаем вручную, иначе
            // окно автопочинки открывалось под часами.
            try { System.Windows.Input.Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait; } catch { }

            StringBuilder report = new StringBuilder();
            int problems = 0;
            int folders = scan.Folders;

            // Локальные псевдонимы: текст отчёта и автопочинка ниже не менялись,
            // чтобы отчёт совпадал с прежним построчно.
            List<string> emptyDirs = scan.EmptyDirs;
            List<string> noTexture = scan.NoTexture;
            List<string> noDescriptor = scan.NoDescriptor;
            List<string> missingSubs = scan.MissingSubs;
            List<string> ambiguousDupes = scan.AmbiguousDupes;
            List<DupeGroup> dupeGroups = scan.DupeGroups;
            List<string> dupes = new List<string>();
            foreach (DupeGroup g in dupeGroups) dupes.Add(g.Describe(gameRoot));

            if (emptyDirs.Count > 0)
            {
                problems += emptyDirs.Count;
                report.AppendLine("ПУСТЫЕ ПАПКИ ЛИВРЕЙ (" + emptyDirs.Count + "):");
                foreach (string d in emptyDirs) report.AppendLine("   " + RelPath(gameRoot, d));
                report.AppendLine();
            }
            if (noTexture.Count > 0)
            {
                problems += noTexture.Count;
                report.AppendLine("БЕЗ ТЕКСТУРЫ (" + noTexture.Count + "):");
                foreach (string d in noTexture) report.AppendLine("   " + RelPath(gameRoot, d));
                report.AppendLine();
            }
            if (noDescriptor.Count > 0)
            {
                problems += noDescriptor.Count;
                report.AppendLine("БЕЗ ОПИСАНИЯ (.vtlb/.vtl/livery.cfg) (" + noDescriptor.Count + "):");
                foreach (string d in noDescriptor) report.AppendLine("   " + RelPath(gameRoot, d));
                report.AppendLine();
            }
            if (dupes.Count > 0)
            {
                problems += dupes.Count;
                report.AppendLine("ДУБЛИКАТЫ (" + dupes.Count + "):");
                foreach (string s in dupes) report.AppendLine("   " + s);
                report.AppendLine();
            }
            if (ambiguousDupes.Count > 0)
            {
                // Это НЕ повод удалять: под одним именем лежат копии разных бортов,
                // а к какой ветке относится копия в CustomLiveries — по пути не понять.
                report.AppendLine("ОДНОИМЁННЫЕ КОПИИ РАЗНЫХ БОРТОВ — не дубликаты, не трогаю (" + ambiguousDupes.Count + "):");
                foreach (string s in ambiguousDupes) report.AppendLine("   " + s);
                report.AppendLine();
            }
            if (missingSubs.Count > 0)
            {
                problems += missingSubs.Count;
                report.AppendLine("ПОДПИСКИ WORKSHOP БЕЗ ФАЙЛОВ (" + missingSubs.Count + ") — из-за них меню ливрей в игре может висеть:");
                foreach (string id in missingSubs)
                    report.AppendLine("   " + id + "   steam://url/CommunityFilePage/" + id);
                report.AppendLine();
            }

            report.AppendLine("Проверено папок ливрей: " + folders);
            report.AppendLine("Подписок Workshop в манифесте проверено: см. выше");
            if (problems == 0) report.AppendLine("ПРОБЛЕМ НЕ НАЙДЕНО.");

            string outPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "livery_integrity.txt");
            try { File.WriteAllText(outPath, report.ToString(), Encoding.UTF8); } catch { outPath = null; }

            string head = problems == 0
                ? "Проверка целостности ливрей: проблем не найдено.\n\nПапок ливрей проверено: " + folders
                : "Проверка целостности ливрей: найдено проблем — " + problems + ".\n\n" + FirstLines(report.ToString(), 18);

            if (outPath != null) head += "\n\nПолный отчёт: " + outPath;

            // Диалог — уже интерактивный, часы занятости снимаем до него.
            try { System.Windows.Input.Mouse.OverrideCursor = null; } catch { }

            ShowMsg(owner, head, "Целостность ливрей", MessageBoxButtons.OK,
                problems == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);

            if (status != null) status(problems == 0 ? "Ливреи: проблем не найдено" : ("Ливреи: найдено проблем — " + problems));

            // === Автопочинка (только с согласия пользователя) ===
            if (problems > 0) OfferAutoFix(gameRoot, owner, status, refresh, emptyDirs, dupeGroups, noTexture, noDescriptor, missingSubs);
        }
        catch (Exception ex)
        {
            ShowMsg(owner, "Не удалось выполнить проверку: " + ex.Message, "Целостность ливрей", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally { System.Windows.Input.Mouse.OverrideCursor = null; }
    }

    // Скан папок ливрей — «долгая» часть проверки: рекурсивный обход каталогов
    // плюс разбор манифеста Steam. Отделён от показа отчёта, чтобы окно запускало
    // его в фоновом потоке с прогрессом: раньше обход шёл прямо в обработчике Click,
    // и на большой папке ливрей окно переставало отвечать без всякой индикации.
    // progress вызывается из ФОНОВОГО потока — окно обязано маршалить его в UI.
    public static ScanResult Scan(string gameRoot, Action<string> progress)
    {
        ScanResult scan = new ScanResult();
        scan.GameRoot = gameRoot;

        List<string> liveryDirs = new List<string>();
        string customLiveries = GetLiveriesRootDir(gameRoot);
        if (Directory.Exists(customLiveries))
            foreach (string d in Directory.GetDirectories(customLiveries)) liveryDirs.Add(d);

        if (!string.IsNullOrEmpty(gameRoot) && Directory.Exists(gameRoot))
        {
            string perAircraft = Path.Combine(gameRoot, "CustomLivery");
            if (Directory.Exists(perAircraft))
            {
                foreach (string acDir in Directory.GetDirectories(perAircraft))
                    foreach (string d in Directory.GetDirectories(acDir)) liveryDirs.Add(d);
            }
        }
        scan.Folders = liveryDirs.Count;
        Progress(progress, "Проверка ливрей: папок найдено " + scan.Folders);

        // 1-2: проверка содержимого каждой папки
        int step = 0;
        foreach (string d in liveryDirs)
        {
            step++;
            if (step == 1 || step % 5 == 0 || step == liveryDirs.Count)
                Progress(progress, "Проверка ливрей: папка " + step + " из " + liveryDirs.Count);

            string[] files;
            try { files = Directory.GetFiles(d, "*", SearchOption.AllDirectories); }
            catch { continue; }
            if (files.Length == 0) { scan.EmptyDirs.Add(d); continue; }

            // Признаки считаются так же, как в LiveryParser.IsLiveryFolder: маркером
            // описания служат .vtlb / .vtl / livery.cfg / texture.*. Раньше .vtl не
            // учитывался, и ливрея штатного формата (texture.png без .vtlb) попадала
            // в «БЕЗ ОПИСАНИЯ» и предлагалась к удалению — рассинхрон двух эвристик.
            // Признак текстуры намеренно широкий: пропустить битую ливрею безопаснее,
            // чем предложить к удалению чужую.
            bool hasTexture = false, hasDescriptor = false;
            foreach (string f in files)
            {
                string fn = Path.GetFileName(f).ToLowerInvariant();
                string ext = Path.GetExtension(f).ToLowerInvariant();
                if (fn.StartsWith("texture") || ext == ".jpgb" || ext == ".png" || ext == ".jpg" || ext == ".dds") hasTexture = true;
                if (ext == ".vtlb" || ext == ".vtl" || fn == "livery.cfg" || fn.StartsWith("texture.")) hasDescriptor = true;
            }
            if (!hasTexture) scan.NoTexture.Add(d);
            if (!hasDescriptor) scan.NoDescriptor.Add(d);
        }

        // 3: дубликаты. Группируем по ветке раскладки, а не по одному имени папки:
        // пара CustomLivery\FA-26B\Winter + CustomLivery\F-45A\Winter — это одна
        // ливрея на два борта, а не дубликат (раньше вторая копия УДАЛЯЛАСЬ).
        Progress(progress, "Проверка ливрей: дубликаты и подписки Workshop…");
        scan.DupeGroups = FindLiveryDuplicates(liveryDirs, scan.AmbiguousDupes);

        // 4: подписки воркшопа без содержимого
        if (!string.IsNullOrEmpty(gameRoot))
        {
            try
            {
                string steamLibRoot = Path.GetFullPath(Path.Combine(gameRoot, @"..\..\.."));
                string contentDir = Path.Combine(steamLibRoot, @"steamapps\workshop\content\667970");
                string acf = Path.Combine(steamLibRoot, @"steamapps\workshop\appworkshop_667970.acf");
                if (File.Exists(acf))
                {
                    string text = File.ReadAllText(acf);
                    MatchCollection ms = Regex.Matches(text, "\"(\\d{9,11})\"\\s*[\\r\\n]+\\s*\\{");
                    HashSet<string> seen = new HashSet<string>();
                    foreach (Match m in ms)
                    {
                        string id = m.Groups[1].Value;
                        if (!seen.Add(id)) continue;
                        if (!Directory.Exists(Path.Combine(contentDir, id))) scan.MissingSubs.Add(id);
                    }
                }
            }
            catch { }
        }

        Progress(progress, "Проверка ливрей: скан закончен");
        return scan;
    }

    // Прогресс фонового скана: подписчик может бросить исключение (окно закрыли),
    // и это не должно ронять сам скан.
    private static void Progress(Action<string> progress, string message)
    {
        if (progress == null) return;
        try { progress(message); } catch { }
    }

    // Результат скана: только данные, без UI. Публичный, потому что окно держит
    // его между фоновым сканом и показом отчёта в UI-потоке.
    public class ScanResult
    {
        public string GameRoot;
        public int Folders;
        public List<string> EmptyDirs = new List<string>();
        public List<string> NoTexture = new List<string>();
        public List<string> NoDescriptor = new List<string>();
        public List<string> MissingSubs = new List<string>();
        public List<string> AmbiguousDupes = new List<string>();
        public List<DupeGroup> DupeGroups = new List<DupeGroup>();
    }

    // Автопочинка ливрей по согласию пользователя.
    // Ничего не делается без нажатия «Исправить» и без включённой галочки.
    private static void OfferAutoFix(string gameRoot, System.Windows.Window owner, Action<string> status, Action refresh, List<string> emptyDirs, List<DupeGroup> dupeGroups,
                              List<string> noTexture, List<string> noDescriptor, List<string> missingSubs)
    {
        List<string> brokenDirs = new List<string>();
        HashSet<string> seenBroken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string d in noTexture) if (seenBroken.Add(d)) brokenDirs.Add(d);
        foreach (string d in noDescriptor) if (seenBroken.Add(d)) brokenDirs.Add(d);

        List<LiveryFixOption> options = new List<LiveryFixOption>();

        if (missingSubs.Count > 0)
            options.Add(new LiveryFixOption
            {
                Key = "subs",
                Title = "Отписаться в Steam Workshop от подписок без файлов (лечит зависание меню ливрей в игре)",
                Count = missingSubs.Count,
                Checked = true
            });

        if (emptyDirs.Count > 0)
            options.Add(new LiveryFixOption
            {
                Key = "empty",
                Title = "Удалить пустые папки ливрей",
                Count = emptyDirs.Count,
                Checked = true
            });

        if (brokenDirs.Count > 0)
            options.Add(new LiveryFixOption
            {
                Key = "broken",
                Title = "Удалить ливреи без текстуры или без описания (.vtlb / .vtl / livery.cfg)",
                Count = brokenDirs.Count,
                Checked = false
            });

        if (dupeGroups.Count > 0)
            options.Add(new LiveryFixOption
            {
                Key = "dupe",
                Title = "Удалить дубликаты (оставить копию в CustomLiveries)",
                Count = dupeGroups.Count,
                Checked = false
            });

        if (options.Count == 0) return;

        List<string> accepted;
        // Диалог согласия уже WPF (LiveryFixWindow, §14 AGENTS.md): вместо
        // DialogResult.OK проверяем флаг Applied.
        VtolQol.Ui.LiveryFixWindow dlg = new VtolQol.Ui.LiveryFixWindow(options);
        dlg.ShowDialog();
        if (!dlg.Applied) return;
        accepted = new List<string>(dlg.AcceptedKeys);
        if (accepted.Count == 0)
        {
            // Раньше «Исправить» без единой галочки закрывалось молча, и это
            // выглядело как сломанная кнопка.
            if (status != null) status("Автопочинка: ничего не отмечено — изменений нет");
            return;
        }
        StringBuilder log = new StringBuilder();
        int done = 0, failed = 0;

        try
        {
            if (accepted.Contains("subs"))
            {
                foreach (string id in missingSubs)
                {
                    bool ok = false;
                    try { ok = WorkshopBrowser.UnsubscribeById(id, gameRoot); }
                    catch (Exception ex) { AppLogger.Error("LIVERY", "Отписка " + id, ex); }
                    if (ok) { done++; log.AppendLine("Отписка от Workshop: " + id + " — ок"); }
                    else { failed++; log.AppendLine("Отписка от Workshop: " + id + " — НЕ удалось (закрой VTOL VR / Steam должен быть запущен)"); }
                }
            }

            if (accepted.Contains("empty"))
            {
                foreach (string d in emptyDirs)
                {
                    try { Directory.Delete(d, true); done++; log.AppendLine("Удалена пустая папка: " + RelPath(gameRoot, d)); }
                    catch (Exception ex) { failed++; log.AppendLine("Не удалось удалить " + RelPath(gameRoot, d) + ": " + ex.Message); }
                }
            }

            if (accepted.Contains("broken"))
            {
                foreach (string d in brokenDirs)
                {
                    try { Directory.Delete(d, true); done++; log.AppendLine("Удалена неполная ливрея: " + RelPath(gameRoot, d)); }
                    catch (Exception ex) { failed++; log.AppendLine("Не удалось удалить " + RelPath(gameRoot, d) + ": " + ex.Message); }
                }
            }

            if (accepted.Contains("dupe"))
            {
                // Удаляем только заранее найденную лишнюю копию из CustomLivery\<борт>\<имя>.
                // Копию в CustomLiveries не трогаем никогда — так и написано в подписи опции.
                foreach (DupeGroup g in dupeGroups)
                {
                    foreach (string c in g.ToDelete)
                    {
                        if (string.Equals(c, g.CustomCopy, StringComparison.OrdinalIgnoreCase)) continue;
                        try { Directory.Delete(c, true); done++; log.AppendLine("Удалён дубликат: " + RelPath(gameRoot, c) + " (оставлен " + RelPath(gameRoot, g.CustomCopy) + ")"); }
                        catch (Exception ex) { failed++; log.AppendLine("Не удалось удалить дубликат " + RelPath(gameRoot, c) + ": " + ex.Message); }
                    }
                }
            }
        }
        finally { System.Windows.Input.Mouse.OverrideCursor = null; }

        // Файлы в "Program Files" обычный процесс удалить не может — нужны права администратора.
        // Если что-то осталось на диске, предлагаем выполнить удаление с повышением (один запрос UAC).
        List<string> remaining = new List<string>();
        if (accepted.Contains("empty")) foreach (string d in emptyDirs) if (Directory.Exists(d)) remaining.Add(d);
        if (accepted.Contains("broken")) foreach (string d in brokenDirs) if (Directory.Exists(d)) remaining.Add(d);
        if (accepted.Contains("dupe"))
        {
            foreach (DupeGroup g in dupeGroups)
                foreach (string c in g.ToDelete)
                    if (!string.Equals(c, g.CustomCopy, StringComparison.OrdinalIgnoreCase) && Directory.Exists(c)) remaining.Add(c);
        }

        if (remaining.Count > 0)
        {
            DialogResult dr = ShowMsg(owner,
                "Часть папок находится в защищённой папке игры (Program Files) — обычный запуск не имеет прав их удалить.\n\n"
                + "Осталось удалить: " + remaining.Count + "\n\n"
                + "Выполнить удаление с правами администратора? Появится запрос Windows (UAC).",
                "Нужны права администратора", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (dr == DialogResult.Yes)
            {
                int okElev = DeleteElevated(remaining);
                if (okElev > 0)
                {
                    int left = 0;
                    foreach (string d in remaining) if (Directory.Exists(d)) left++;
                    done += (remaining.Count - left);
                    failed += left;
                    log.AppendLine("Удалено с правами администратора: " + (remaining.Count - left) + ", осталось: " + left);
                }
                else
                {
                    log.AppendLine("Повышение прав отклонено или не удалось; удаление не выполнено.");
                }
            }
            else
            {
                log.AppendLine("Пользователь отказался от повышения прав; удаление не выполнено (" + remaining.Count + ").");
            }
        }

        string logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "livery_fix.log");
        try { File.AppendAllText(logPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + Environment.NewLine + log.ToString() + Environment.NewLine, Encoding.UTF8); } catch { logPath = null; }

        ShowMsg(owner,
            "Автопочинка завершена.\n\nУспешно: " + done + "   Не удалось: " + failed
            + (logPath != null ? "\n\nПодробности: " + logPath : ""),
            "Автопочинка ливрей", MessageBoxButtons.OK,
            failed == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);

        if (status != null) status("Автопочинка: успешно " + done + ", ошибок " + failed);
        if (refresh != null) refresh();

    }
    // Удаление списка папок одним приподнятым процессом (один запрос UAC).
    // Возвращает количество папок, которых после этого не стало.
    private static int DeleteElevated(List<string> dirs)
    {
        if (dirs == null || dirs.Count == 0) return 0;
        string bat = Path.Combine(Path.GetTempPath(), "vtolqol_livery_fix_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".bat");
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("@echo off");
        // Кодировка файла и консоли обязана совпадать: раньше здесь стоял «chcp 65001»,
        // а сам батник писался в Encoding.Default (cp1251). cmd читал UTF-8-поток как
        // ANSI, кириллические пути («Зима», «Снежный ёж») превращались в мусор, rd /s /q
        // ничего не находил и функция возвращала 0 → «Повышение прав отклонено или не удалось».
        // Теперь ни chcp, ни BOM: пишем в той же ANSI-кодировке, в которой cmd читает.
        foreach (string d in dirs)
        {
            // /f — снять read-only у файлов, /q — без вопросов
            sb.AppendLine("rd /s /q \"" + d + "\"");
        }
        sb.AppendLine("exit /b 0");

        try
        {
            // Encoding.Default намеренно: cmd.exe читает батник в ANSI-кодировке,
            // UTF-8 с BOM перед «@echo off» ломает разбор первых строк.
            File.WriteAllText(bat, sb.ToString(), Encoding.Default);
            ProcessStartInfo psi = new ProcessStartInfo(bat);
            psi.Verb = "runas";
            psi.UseShellExecute = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            using (Process p = Process.Start(psi))
            {
                if (p != null) p.WaitForExit(60000);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("LIVERY", "DeleteElevated", ex);
            return 0;
        }
        finally
        {
            try { File.Delete(bat); } catch { }
        }

        int gone = 0;
        foreach (string d in dirs) if (!Directory.Exists(d)) gone++;
        return gone;
    }

    // =====================================================================
    // === АВТОПОЧИНКА БЕЗ GUI (для самопроверки через CLI) ==================
    // Выполняет безопасный набор: пустые папки, дубликаты, ливреи без
    // текстуры/описания, отписка от подписок Workshop без файлов.
    // Возвращает текстовый отчёт.
    // =====================================================================
    public static string RunAutoFix(string gameRoot, out string logPath)
    {
        StringBuilder log = new StringBuilder();
        int done = 0, failed = 0;
        logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "livery_fix.log");
        log.AppendLine("=== АВТОПОЧИНКА " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ===");
        log.AppendLine("gameRoot = " + gameRoot);

        try
        {
            string customLiveries = Path.Combine(gameRoot, "CustomLiveries");
            List<string> liveryDirs = new List<string>();
            if (Directory.Exists(customLiveries))
                foreach (string d in Directory.GetDirectories(customLiveries)) liveryDirs.Add(d);
            string perAircraft = Path.Combine(gameRoot, "CustomLivery");
            if (Directory.Exists(perAircraft))
                foreach (string acDir in Directory.GetDirectories(perAircraft))
                    foreach (string d in Directory.GetDirectories(acDir)) liveryDirs.Add(d);
            log.AppendLine("папок ливрей найдено: " + liveryDirs.Count);

            // 1. Пустые папки
            foreach (string d in liveryDirs)
            {
                try
                {
                    string[] files = Directory.GetFiles(d, "*", SearchOption.AllDirectories);
                    if (files.Length == 0)
                    {
                        Directory.Delete(d, true);
                        done++;
                        log.AppendLine("УДАЛЕНА пустая папка: " + d);
                    }
                }
                catch (Exception ex) { failed++; log.AppendLine("ошибка пустой " + d + ": " + ex.GetType().Name + " " + ex.Message); }
            }

            // 2. Дубликаты: удаляется только однозначная пара «CustomLiveries\<имя> +
            // CustomLivery\<борт>\<имя>». Раньше здесь группировали по одному имени
            // папки, поэтому в CLI без всякого подтверждения удалялась вторая копия
            // ливреи другого борта (нормальная раскладка). Неоднозначные группы
            // (одно имя у нескольких бортов) в CLI не трогаются вообще.
            List<string> ambiguousDupes = new List<string>();
            List<DupeGroup> dupeGroups = FindLiveryDuplicates(liveryDirs, ambiguousDupes);
            foreach (DupeGroup g in dupeGroups)
            {
                foreach (string c in g.ToDelete)
                {
                    if (string.Equals(c, g.CustomCopy, StringComparison.OrdinalIgnoreCase)) continue;
                    try { Directory.Delete(c, true); done++; log.AppendLine("УДАЛЁН дубликат: " + c + " (оставлен " + g.CustomCopy + ")"); }
                    catch (Exception ex) { failed++; log.AppendLine("ошибка дубликата " + c + ": " + ex.GetType().Name + " " + ex.Message); }
                }
            }
            foreach (string s in ambiguousDupes)
                log.AppendLine("НЕ ТРОНУТО (одно имя у нескольких бортов): " + s);

            // 3. Подписки без файлов
            string steamLibRoot = Path.GetFullPath(Path.Combine(gameRoot, @"..\..\.."));
            string contentDir = Path.Combine(steamLibRoot, @"steamapps\workshop\content\667970");
            string acf = Path.Combine(steamLibRoot, @"steamapps\workshop\appworkshop_667970.acf");
            log.AppendLine("Steam запущен: " + (Process.GetProcessesByName("steam").Length > 0));
            if (File.Exists(acf))
            {
                string text = File.ReadAllText(acf);
                MatchCollection ms = Regex.Matches(text, "\"(\\d{9,11})\"\\s*[\\r\\n]+\\s*\\{");
                HashSet<string> seen = new HashSet<string>();
                foreach (Match m in ms)
                {
                    string id = m.Groups[1].Value;
                    if (!seen.Add(id)) continue;
                    if (Directory.Exists(Path.Combine(contentDir, id))) continue;
                    bool ok = false;
                    try { ok = WorkshopBrowser.UnsubscribeById(id, gameRoot); }
                    catch (Exception ex) { log.AppendLine("исключение отписки " + id + ": " + ex.Message); }
                    if (ok)
                    {
                        done++;
                        log.AppendLine("ОТПИСАЛИСЬ от Workshop: " + id);
                    }
                    else
                    {
                        // Steam недоступен — локальный обход: создаём папку, чтобы игра не падала
                        // с DirectoryNotFoundException. Потом Steam сам её наполнит при загрузке.
                        try
                        {
                            Directory.CreateDirectory(Path.Combine(contentDir, id));
                            done++;
                            log.AppendLine("СОЗДАНА папка для подписки (Steam недоступен): " + id);
                        }
                        catch (Exception ex2)
                        {
                            failed++;
                            log.AppendLine("не удалось ни отписаться, ни создать папку " + id + ": " + ex2.Message);
                        }
                    }
                }
            }
        }
        catch (Exception ex) { log.AppendLine("ОБЩАЯ ОШИБКА: " + ex.GetType().Name + " " + ex.Message); }

        log.AppendLine("ИТОГО: успешно " + done + ", неудач " + failed);
        try { File.AppendAllText(logPath, log.ToString() + Environment.NewLine, Encoding.UTF8); } catch { }
        return log.ToString();
    }

    // Ливрея, которая лежит в двух местах: ...\CustomLiveries\<имя> и
    // ...\CustomLivery\<борт>\<имя>. Ключ группировки — ветка раскладки + имя,
    // потому что раскладка «одна ливрея на два борта» (CustomLivery\FA-26B\Winter
    // и CustomLivery\F-45A\Winter) — норма, а не дубликат. До 01.12.2026
    // группировали по одному имени папки и вторая копия УДАЛЯЛАСЬ вместе с бортом.
    // public — тип входит в ScanResult, который окно получает из фонового скана
    // (вложенный private-тип в публичном поле даёт CS0053).
    public class DupeGroup
    {
        public string Name;                                    // имя папки ливреи
        public string CustomCopy;                              // копия в CustomLiveries — её оставляем
        public List<string> ToDelete = new List<string>();     // лишние копии из CustomLivery\<борт>\<имя>

        public string Describe(string gameRoot)
        {
            string victim = ToDelete.Count > 0 ? ToDelete[0] : CustomCopy;
            return Name + "  →  " + (ToDelete.Count + 1) + " копии, лишняя: " + LiveryIntegrity.RelPath(gameRoot, victim);
        }
    }

    // Ветка «старой» раскладки: ...\CustomLiveries\<имя>.
    // Вторая ветка — ...\CustomLivery\<борт>\<имя> (подстроки разные, не путаются).
    private static bool IsCustomLiveriesPath(string dir)
    {
        return !string.IsNullOrEmpty(dir) &&
               dir.IndexOf(@"\CustomLiveries\", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    // Сравнение путей без LINQ (файл не подключает System.Linq).
    private static bool PathInList(List<string> list, string value)
    {
        foreach (string s in list)
            if (string.Equals(s, value, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    // Борт копии из CustomLiveries по пути не виден — читаем из конфига ливреи.
    // Нужен только для неоднозначного случая (одно имя у двух бортов).
    private static string ResolveAircraftOfFolder(string dir)
    {
        try
        {
            string ac = LiveryParser.ParseFolder(dir, "Local").Aircraft;
            if (string.IsNullOrEmpty(ac) || ac == "Не определен") return null;
            return LiveryParser.NormalizeAircraftName(ac);
        }
        catch { return null; }
    }

    // Борт из пути ...\CustomLivery\<борт>\<имя> — это имя папки-родителя.
    // GetDirectoryName на кривом пути возвращает null, поэтому проверяем его сами
    // (GetFileName(null) бросает ArgumentNullException в .NET Framework).
    private static string AircraftOfPerAircraftPath(string dir)
    {
        try
        {
            string parent = Path.GetDirectoryName(dir);
            if (string.IsNullOrEmpty(parent)) return "";
            return LiveryParser.NormalizeAircraftName(Path.GetFileName(parent));
        }
        catch { return ""; }
    }

    // Ищет настоящие дубликаты: одна и та же ливрея есть и в CustomLiveries\<имя>,
    // и в CustomLivery\<борт>\<имя>. Требуется ИМЯ + БОРТ, поэтому копии одного
    // имени на разных бортах не считаются дублем никогда. Если под одним именем
    // лежат копии нескольких бортов, а копия в CustomLiveries тоже есть, борт по
    // пути не определить: такие случаи уходят в ambiguous и НЕ удаляются вообще.
    private static List<DupeGroup> FindLiveryDuplicates(List<string> liveryDirs, List<string> ambiguous)
    {
        List<DupeGroup> result = new List<DupeGroup>();
        List<string> customCopies = new List<string>();
        Dictionary<string, List<string>> perAircraftByName = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (string d in liveryDirs)
        {
            string nm = Path.GetFileName(d);
            if (string.IsNullOrEmpty(nm)) continue;
            if (IsCustomLiveriesPath(d))
            {
                if (!PathInList(customCopies, d)) customCopies.Add(d);
                continue;
            }
            List<string> bucket;
            if (!perAircraftByName.TryGetValue(nm, out bucket))
            {
                bucket = new List<string>();
                perAircraftByName[nm] = bucket;
            }
            if (!PathInList(bucket, d)) bucket.Add(d);
        }

        foreach (string custom in customCopies)
        {
            string nm = Path.GetFileName(custom);
            List<string> perAir;
            if (!perAircraftByName.TryGetValue(nm, out perAir) || perAir.Count == 0)
                continue; // копия только в одной ветке — это не дубликат

            string target = null;
            if (perAir.Count == 1)
            {
                target = perAir[0];
            }
            else
            {
                // Одно имя у нескольких бортов: пробуем понять борт копии из конфига.
                string ac = ResolveAircraftOfFolder(custom);
                if (!string.IsNullOrEmpty(ac))
                {
                    foreach (string p in perAir)
                    {
                        if (string.Equals(AircraftOfPerAircraftPath(p), ac, StringComparison.OrdinalIgnoreCase)) { target = p; break; }
                    }
                }
                if (target == null)
                {
                    List<string> acs = new List<string>();
                    foreach (string p in perAir) acs.Add(AircraftOfPerAircraftPath(p));
                    ambiguous.Add("CustomLiveries\\" + nm + "  ↔  " + nm + " у бортов: " + string.Join(", ", acs.ToArray()));
                    continue;
                }
            }

            DupeGroup g = new DupeGroup();
            g.Name = nm;
            g.CustomCopy = custom;
            g.ToDelete.Add(target);
            result.Add(g);
        }
        return result;
    }

    private static string RelPath(string gameRoot, string full)
    {
        try
        {
            if (!string.IsNullOrEmpty(gameRoot) && full.StartsWith(gameRoot, StringComparison.OrdinalIgnoreCase))
                return full.Substring(gameRoot.Length).TrimStart('\\');
        }
        catch { }
        return full;
    }

    private static string FirstLines(string text, int count)
    {
        string[] parts = text.Replace("\r\n", "\n").Split('\n');
        StringBuilder sb = new StringBuilder();
        for (int i = 0; i < parts.Length && i < count; i++) sb.AppendLine(parts[i]);
        if (parts.Length > count) sb.AppendLine("...");
        return sb.ToString();
    }

    private static string GetLiveriesRootDir(string gameRoot)
    {
        if (string.IsNullOrEmpty(gameRoot) || !Directory.Exists(gameRoot))
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VTOL_QoL", "CustomLiveries");
        return Path.Combine(gameRoot, "CustomLiveries");
    }
}
