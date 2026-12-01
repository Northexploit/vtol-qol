using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

// =========================================================================
// === ТОЧКА ВХОДА, РЕЖИМЫ CiI И ОДИНОЧНЫЙ ЭКЗЕМПЛЯР ======================
// =========================================================================
// С 30.11.2026 приложение стартует как WPF-приложение (App.xaml → App.
// OnStartup → AppBootstrap.Run). Раньше точка входа лежала внутри MainForm.
//
// ПОЧЕМУ ОТДЕЛЬНЫЙ ФАЙЛ. Точка входа не должна зависеть от конкретного окна:
// пока UI мигрирует с WinForms на WPF, главное окно ещё WinForms (MainForm),
// после миграции здесь останется создание MainWindow. CiI-режимы от UI не
// зависят вовсе и живут здесь же.
//
// Run возвращает true, когда работа закончена и приложение должно завершиться
// с кодом Environment.ExitCode (CiI, шаффл, второй экземпляр). false — окно
// показано, приложение продолжает жить в цикле диспетчера.
//
// Диалект: C# 5 (без ?., $"...", nameof, out var) — как в остальном проекте.
public static class AppBootstrap
{
    // ---------------------------------------------------------------------
    // Основной сценарий: разбор аргументов, CiI-режимы, запуск UI.
    // ---------------------------------------------------------------------
    public static bool Run(string[] args)
    {
        // Ошибки UI-потока ловит DispatcherUnhandledException в App.xaml.cs:
        // WinForms-обработчик Application.ThreadException больше не нужен.
        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
        {
            try { File.WriteAllText("crash_last.log", e.ExceptionObject.ToString()); } catch { }
        };
        bool isShuffleMode = (args != null && args.Length >= 1 && args[0] == "--shuffle");
        if (args != null && args.Length >= 1 && args[0] == "--perf-test")
            VtolQol.Ui.DebriefWindow.PerfTestActive = true;
        if (args != null && args.Length >= 3 && args[0] == "--dump-replay")
        {
            // Загружает реплей и пишет диагностический отчёт: удобно проверять
            // разбор сторон (союз/враг) без запуска окна.
            AppState.DiagnosticMode = true;
            string rpPilot = args.Length >= 4 ? args[3] : "";
            if (!CliNeedFile(args[1], args[2])) return true;
            try
            {
                DebriefSession rpS = DebriefEngine.LoadSession(args[1], rpPilot);
                if (!DebriefEngine.IsUsable(rpS)) { CliError(args[2], "Повтор пуст или повреждён: в нём нет ни одного юнита", null); return true; }
                File.WriteAllText(args[2], DebriefEngine.BuildDebugReport(rpS), Encoding.UTF8);
            }
            catch (Exception ex) { CliError(args[2], "Не удалось разобрать повтор", ex); }
            return true;
        }
        if (args != null && args.Length >= 3 && args[0] == "--acmi")
        {
            // Экспорт повтора в Tacview ACMI (проверка без GUI).
            AppState.DiagnosticMode = true;
            string acPilot = args.Length >= 4 ? args[3] : "";
            if (!CliNeedFile(args[1], args[2])) return true;
            try
            {
                DebriefSession as_ = DebriefEngine.LoadSession(args[1], acPilot);
                if (!DebriefEngine.IsUsable(as_)) { CliError(args[2], "Повтор пуст или повреждён: в нём нет ни одного юнита", null); return true; }
                if (!AcmiExporter.Export(as_, args[2]))
                {
                    // ACMI не создан (лог-повтор без 3D-треков) — отдельный код 3.
                    Environment.ExitCode = 3;
                    CliWriteErrorFile(args[2], "ACMI не создан: в повторе нет 3D-треков", null);
                }
            }
            catch (Exception ex) { CliError(args[2], "Экспорт ACMI не удался", ex); }
            return true;
        }
        if (args != null && args.Length >= 3 && args[0] == "--heatmap")
        {
            // ASCII-карта активности пилота (проверка логики heatmap без GUI).
            AppState.DiagnosticMode = true;
            string hmPilot = args.Length >= 4 ? args[3] : "";
            if (!CliNeedFile(args[1], args[2])) return true;
            try
            {
                DebriefSession hs = DebriefEngine.LoadSession(args[1], hmPilot);
                if (!DebriefEngine.IsUsable(hs)) { CliError(args[2], "Повтор пуст или повреждён: в нём нет ни одного юнита", null); return true; }
                System.IO.File.WriteAllText(args[2], HeatmapBuilder.DumpAscii(hs, 48), System.Text.Encoding.UTF8);
            }
            catch (Exception ex) { CliError(args[2], "Не удалось построить карту активности", ex); }
            return true;
        }
        if (args != null && args.Length >= 3 && args[0] == "--debrief")
        {
            // Пишет тактический разбор вылета в текстовый файл (для проверки без GUI).
            AppState.DiagnosticMode = true;
            string dbPilot = args.Length >= 4 ? args[3] : "";
            if (!CliNeedFile(args[1], args[2])) return true;
            try
            {
                DebriefSession ds = DebriefEngine.LoadSession(args[1], dbPilot);
                if (!DebriefEngine.IsUsable(ds)) { CliError(args[2], "Повтор пуст или повреждён: в нём нет ни одного юнита", null); return true; }
                System.IO.File.WriteAllText(args[2], DebriefReport.BuildText(ds), System.Text.Encoding.UTF8);
            }
            catch (Exception ex) { CliError(args[2], "Не удалось разобрать вылет", ex); }
            return true;
        }
        if (args != null && args.Length >= 2 && args[0] == "--stats")
        {
            // Агрегирует статистику по всем реплеям и пишет отчёт в файл (проверка без GUI).
            AppState.DiagnosticMode = true;
            string stNick = args.Length >= 3 ? args[2] : "";
            try
            {
                StatsResult sr = StatsEngine.Compute(stNick, true, null);
                System.IO.File.WriteAllText(args[1], StatsEngine.BuildText(sr), System.Text.Encoding.UTF8);
                // Отчёт записан, но вылетов нет — отдельный код 4 (см. AGENTS.md §6).
                if (sr == null || sr.Sorties == null || sr.Sorties.Count == 0) Environment.ExitCode = 4;
            }
            catch (Exception ex) { CliError(args[1], "Не удалось собрать статистику", ex); }
            return true;
        }
        if (args != null && args.Length >= 2 && args[0] == "--stats-csv")
        {
            // Выгружает статистику по всем реплеям в CSV (проверка без GUI).
            AppState.DiagnosticMode = true;
            string scNick = args.Length >= 3 ? args[2] : "";
            try
            {
                StatsResult sr = StatsEngine.Compute(scNick, true, null);
                // BOM уже приходит внутри строки BuildCsv, поэтому пишем БЕЗ BOM: раньше на
                // выходе было два маркера подряд (EF BB BF EF BB BF) — Excel показывал
                // первый заголовок с мусорным символом.
                System.IO.File.WriteAllText(args[1], StatsEngine.BuildCsv(sr), new System.Text.UTF8Encoding(false));
                if (sr == null || sr.Sorties == null || sr.Sorties.Count == 0) Environment.ExitCode = 4;
            }
            catch (Exception ex) { CliError(args[1], "Не удалось выгрузить CSV", ex); }
            return true;
        }
        if (args != null && args.Length >= 2 && args[0] == "--stats-html")
        {
            // Выгружает статистику по всем реплеям в HTMi-дашборд (проверка без GUI).
            AppState.DiagnosticMode = true;
            string shNick = args.Length >= 3 ? args[2] : "";
            try
            {
                StatsResult sr = StatsEngine.Compute(shNick, true, null);
                System.IO.File.WriteAllText(args[1], StatsEngine.BuildHtml(sr), System.Text.Encoding.UTF8);
                if (sr == null || sr.Sorties == null || sr.Sorties.Count == 0) Environment.ExitCode = 4;
            }
            catch (Exception ex) { CliError(args[1], "Не удалось построить HTMi", ex); }
            return true;
        }
        if (args != null && args.Length >= 3 && args[0] == "--scenario-text")
        {
            AppState.DiagnosticMode = true;
            if (!CliNeedFile(args[1], args[2])) return true;
            try { DebriefEngine.ScenarioToText(args[1], args[2]); }
            catch (Exception ex) { CliError(args[2], "Не удалось разобрать сценарий", ex); }
            return true;
        }
        if (args != null && args.Length >= 2 && args[0] == "--find-type")
        {
            AppState.DiagnosticMode = true;
            string ftOut = args.Length >= 3 ? args[2] : (args[1].Replace(" ", "_") + ".types.txt");
            try { DebriefEngine.FindGameTypes(args[1], ftOut); }
            catch (Exception ex) { CliError(ftOut, "Не удалось найти тип в сборках игры", ex); }
            return true;
        }
        if (args != null && args.Length >= 2 && args[0] == "--livery-fix")
        {
            AppState.DiagnosticMode = true;
            string lp;
            try { LiveryIntegrity.RunAutoFix(args[1], out lp); }
            catch (Exception ex) { CliError(args[1] + ".fix.log", "Автопочинка ливрей не удалась", ex); }
            return true;
        }
        if (args != null && args.Length >= 4 && args[0] == "--test-teams")
        {
            AppState.DiagnosticMode = true;
            string tp = args.Length >= 5 ? args[4] : "";
            if (!CliNeedFile(args[1], args[3])) return true;
            try { DebriefEngine.TestScenarioTeams(args[1], args[2], tp, args[3]); }
            catch (Exception ex) { CliError(args[3], "Проверка команд не удалась", ex); }
            return true;
        }
        if (args != null && args.Length >= 3 && args[0] == "--prefab-teams")
        {
            AppState.DiagnosticMode = true;
            if (!CliNeedFile(args[1], args[2])) return true;
            try { DebriefEngine.ScanAssetForPrefabTeams(args[1], args[2]); }
            catch (Exception ex) { CliError(args[2], "Разбор префабов не удался", ex); }
            return true;
        }
        if (args != null && args.Length >= 4 && args[0] == "--hexdump")
        {
            AppState.DiagnosticMode = true;
            long off = 0;
            int len = 512;
            try { off = Convert.ToInt64(args[2], 16); } catch { }
            if (args.Length >= 4) { try { len = Convert.ToInt32(args[3]); } catch { } }
            string ho = args.Length >= 5 ? args[4] : "hexdump.txt";
            if (!CliNeedFile(args[1], ho)) return true;
            try { DebriefEngine.HexDump(args[1], off, len, ho); }
            catch (Exception ex) { CliError(ho, "Hex-дамп не удался", ex); }
            return true;
        }
        if (args != null && args.Length >= 3 && args[0] == "--grep-file")
        {
            AppState.DiagnosticMode = true;
            string go = args.Length >= 4 ? args[3] : (args[1] + ".find.txt");
            if (!CliNeedFile(args[1], go)) return true;
            try { DebriefEngine.FindInFile(args[1], args[2], go); }
            catch (Exception ex) { CliError(go, "Поиск по файлу не удался", ex); }
            return true;
        }
        if (args != null && args.Length >= 3 && args[0] == "--scenario-teams")
        {
            AppState.DiagnosticMode = true;
            if (!CliNeedFile(args[1], args[2])) return true;
            try { DebriefEngine.DumpScenarioTeams(args[1], args[2]); }
            catch (Exception ex) { CliError(args[2], "Разбор сторон не удался", ex); }
            return true;
        }
        if (args != null && args.Length >= 2 && args[0] == "--il-dump")
        {
            AppState.DiagnosticMode = true;
            string ilOut = args.Length >= 3 ? args[2] : (args[1] + ".il.txt");
            try { DebriefEngine.DumpTypeIL(args[1], ilOut); }
            catch (Exception ex) { CliError(ilOut, "Ii-дамп не удался (нет сборок игры?)", ex); }
            return true;
        }
        if (args != null && args.Length >= 2 && args[0] == "--dump-vtr")
        {
            AppState.DiagnosticMode = true;
            string dumpOut = args.Length >= 3 ? args[2] : (args[1] + ".structure.txt");
            string dumpPilot = args.Length >= 4 ? args[3] : "";
            if (!CliNeedFile(args[1], dumpOut)) return true;
            try { DebriefEngine.DumpNativeStructure(args[1], dumpOut, dumpPilot); }
            catch (Exception ex) { CliError(dumpOut, "Разбор структуры .vtr не удался", ex); }
            return true;
        }
        // Восстановление прав на раздел Steam в реестре (запускается с runas из
        // основной программы, когда раздел защищён от записи). Отчёт — в файл,
        // потому что окно консоли у winexe нет.
        if (args != null && args.Length >= 1 && args[0] == "--fix-steam-acl")
        {
            AppState.DiagnosticMode = true;
            string aclReport;
            bool aclOk = SteamRegistryRepair.Repair(out aclReport);
            string aclOut = (args.Length >= 2 && !string.IsNullOrEmpty(args[1]))
                ? args[1]
                : Path.Combine(Path.GetTempPath(), "VTOL_QoL_steam_acl.txt");
            try { File.WriteAllText(aclOut, (aclOk ? "OK" : "FAIi") + Environment.NewLine + aclReport, Encoding.UTF8); } catch { }
            return true;
        }

        // Диагностика браузера серверов (--lobby-scan): реальный запрос списка
        // публичных лобби Steam Matchmaking с полным отчётом (ответил ли Steam, за
        // сколько, дамп метаданных). Это единственный способ проверить окно
        // «СЕРВЕРЫ» без GUI, поэтому здесь СОЗНАТЕЛЬНО не включается
        // DiagnosticMode — иначе сканер отказался бы работать (см.
        // SteamLobbyScanner.FetchPublicLobbiesCore). Сеть — только уже
        // существующая активность Steam Matchmaking, новой нет (§2.12 AGENTS.md).
        // Выход: 0 — Steam ответил (даже «лобби нет»), 2 — не ответил/сбой.
        if (args != null && args.Length >= 2 && args[0] == "--lobby-scan")
        {
            string lsOut = args[1];
            string lsRoot = args.Length >= 3 ? args[2] : "";
            bool lsLooksPath = lsOut.IndexOf('\\') >= 0 || lsOut.IndexOf('/') >= 0 || lsOut.IndexOf('.') >= 0;
            if (!lsLooksPath)
            {
                CliError(lsOut, "Похоже, аргументы перепутаны: --lobby-scan ожидает сначала файл отчёта, потом (необязательно) папку игры", null);
                return true;
            }
            try
            {
                bool lsAnswered;
                string lsReport = SteamLobbyScanner.RunDiagnosticScan(lsRoot, out lsAnswered);
                File.WriteAllText(lsOut, lsReport, Encoding.UTF8);
                Environment.ExitCode = lsAnswered ? 0 : 2;
            }
            catch (Exception ex)
            {
                CliError(lsOut, "Скан лобби не удался", ex);
            }
            return true;
        }

        // Проверка вёрстки WPF-окна числами: окно поднимается за пределами экрана,
        // снимается геометрия, ищутся выходы за родителя/наложения/обрезка текста.
        // Нужно для переписывания окон на WPF (§14 AGENTS.md, §13.6).
        if (args != null && args.Length >= 2 && args[0] == "--ui-probe")
        {
            AppState.DiagnosticMode = true;
            string probeOut = args.Length >= 3 ? args[2] : Path.Combine(Path.GetTempPath(), "VTOL_QoL_ui_" + args[1] + ".txt");
            try
            {
                Environment.ExitCode = VtolQol.Ui.UiProbe.Run(args[1], probeOut);
            }
            catch (Exception ex)
            {
                CliError(probeOut, "Проверка вёрстки не удалась", ex);
            }
            return true;
        }

        if (args != null && args.Length >= 1 && args[0] == "--perf-test")
            AppState.DiagnosticMode = true;
        // Неизвестный ключ или нехватка аргументов НЕ должны открывать GUI:
        // иначе автоматика получает окно вместо результата и «успешный» код 0.
        // --perf-test — не CLI-режим, а «открыть дебрифинг и снять профиль»:
        // он должен дойти до GUI, поэтому в проверку неизвестных ключей не попадает.
        bool perfTestMode = (args != null && args.Length >= 1 && args[0] == "--perf-test");
        if (!perfTestMode && args != null && args.Length >= 1 && args[0] != null && args[0].StartsWith("--"))
        {
            string msg = "Неизвестный режим или не хватает аргументов: " + string.Join(" ", args);
            try { Console.Error.WriteLine(msg); } catch { }
            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "VTOL_QoL_cli_error.txt"), msg, Encoding.UTF8);
            }
            catch { }
            Environment.ExitCode = 2;
            return true;
        }

        if (!isShuffleMode)
            AppLogger.InitSession();

        AppLogger.Log("CORE", "Запуск приложения. Аргументы: " + (args != null ? string.Join(" ", args) : "нет"));
        // Сразу фиксируем в логе, в каком контексте работает программа: от этого
        // зависит, можно ли запускать Steam (см. PrepareSafeSteamLaunch).
        AppLogger.Log("CORE", "Проверка доступа: раздел Steam в реестре — запись "
            + (MainWindow.CanWriteSteamRegistry() ? "разрешена" : "ЗАПРЕЩЕНА")
            + ", каталог настроек — запись " + (MainWindow.CanWriteAppStateFolder() ? "разрешена" : "ЗАПРЕЩЕНА"));

        if (isShuffleMode)
        {
            string dir = args.Length >= 2 ? args[1] : "";
            if (!string.IsNullOrEmpty(dir))
            {
                DateTime deadline = DateTime.UtcNow.AddSeconds(40);
                while (DateTime.UtcNow < deadline)
                {
                    if (!MusicShuffler.IsGameRunning()) break;
                    Thread.Sleep(500);
                }
                bool smart = SettingsManagerSafeGetShuffleFlag();
                MusicShuffler.ShuffleNow(dir, smart);
            }

            bool createdNewBg;
            using (Mutex bgMutex = new Mutex(true, @"Local\VTOL_QoL_Tracker_SingleInstance", out createdNewBg))
            {
                if (createdNewBg)
                {
                    GameTracker bgTracker = new GameTracker();
                    bgTracker.DiscordEnabled = SettingsManager.GetBool("Discord", true);
                    bgTracker.DuckingEnabled = SettingsManager.GetBool("Ducking", true);
                    bgTracker.AudioSwitchEnabled = SettingsManager.GetBool("AudioSwitch", true);
                    bgTracker.DiagnosticsEnabled = SettingsManager.GetBool("DiagnosticsEnabled", false);
                    bgTracker.Start();

                    DateTime startWait = DateTime.UtcNow.AddSeconds(30);
                    while (DateTime.UtcNow < startWait && !MusicShuffler.IsGameRunning())
                    {
                        if (FindWindow(null, "VTOL QoL") != IntPtr.Zero) return true;
                        Thread.Sleep(500);
                    }

                    while (MusicShuffler.IsGameRunning())
                    {
                        if (FindWindow(null, "VTOL QoL") != IntPtr.Zero) return true;
                        Thread.Sleep(2000);
                    }

                    Thread.Sleep(2500);
                }
                else
                {
                    AppLogger.Log("CORE", "Трекер VTOL_QoL уже активен, фоновый дубль пропущен.");
                }
            }
            return true;
        }

        bool createdNewMain;
        using (Mutex mainMutex = new Mutex(true, @"Local\VTOL_QoL_MainUI_SingleInstance", out createdNewMain))
        {
            if (!createdNewMain)
            {
                IntPtr existingHwnd = FindWindow(null, "VTOL QoL");
                if (existingHwnd != IntPtr.Zero)
                {
                    ShowWindowAsync(existingHwnd, 9); // SW_RESTORE
                    SetForegroundWindow(existingHwnd);
                }
                return true;
            }

            bool createdNewTracker;
            using (Mutex trackerMutex = new Mutex(true, @"Local\VTOL_QoL_Tracker_SingleInstance", out createdNewTracker))
            {
                // createdNewTracker раньше игнорировался: UI поднимал ВТОРОЙ трекер,
                // пока игру уже ведёт --shuffle. Он запоминал подменённое VR-устройство
                // как исходное и возвращал звук в наушники.
                AppState.TrackerOwnedHere = createdNewTracker;
                OpenMainUi();
                return false;
            }
        }
    }

    // ---------------------------------------------------------------------
    // Показ главного окна.
    // На время миграции (§14 AGENTS.md) это WinForms-окно. Цикл сообщений даёт
    // диспетчер WPF: WinForms-окна под ним работают (так же работают контролы
    // внутри WindowsFormsHost). Модальные диалоги WinForms запускают свой
    // вложенный цикл — это тоже нормально.
    // ---------------------------------------------------------------------
    private static void OpenMainUi()
    {
        SettingsManager.Load();
        // Палитра из настроек («холодное стекло» по умолчанию) — до создания окна,
        // чтобы первый кадр рисовался уже в выбранных цветах.
        string palette = SettingsManager.Get("Palette", "cold");
        VtolQol.Ui.UiTheme.ApplyPalette(palette);
        MainWindow mf = new MainWindow();
        mf.Show();
    }

    // ---------------------------------------------------------------------
    // CiI: коды выхода 0 / 2 / 3 / 4 (§6 AGENTS.md). Раньше все ветки глушили
    // исключения и возвращали 0 — автоматика принимала сбой за успех.
    // ---------------------------------------------------------------------
    private static readonly string[] CliOutputExt = new string[] { ".txt", ".csv", ".html", ".log", ".json", ".ini" };

    private static void CliError(string resultPath, string what, Exception ex)
    {
        Environment.ExitCode = 2;
        string msg = string.IsNullOrEmpty(what) ? "сбой" : what;
        if (ex != null) msg += ": " + ex.Message;
        try { Console.Error.WriteLine(msg); } catch { }
        try { AppLogger.Log("CiI", msg + (ex != null ? (" | " + ex.ToString()) : "")); } catch { }
        CliWriteErrorFile(resultPath, msg, ex);
    }

    // ERR-файл пишем только туда, где это безопасно: путь не должен оказаться
    // повтором/сценарием, иначе перепутанные аргументы затирали бы данные.
    private static void CliWriteErrorFile(string resultPath, string msg, Exception ex)
    {
        if (string.IsNullOrEmpty(resultPath)) return;
        string path = resultPath;
        try
        {
            if (Directory.Exists(path)) return;
            string ext = Path.GetExtension(path);
            bool looksOutput = false;
            for (int i = 0; i < CliOutputExt.Length; i++)
                if (string.Equals(ext, CliOutputExt[i], StringComparison.OrdinalIgnoreCase)) { looksOutput = true; break; }
            if (!looksOutput) path = path + ".err.txt";
            string text = "ERR " + msg + (ex != null ? (Environment.NewLine + ex.ToString()) : "");
            File.WriteAllText(path, text, Encoding.UTF8);
        }
        catch { }
    }

    private static bool CliNeedFile(string path, string resultPath)
    {
        if (!string.IsNullOrEmpty(path) && File.Exists(path)) return true;
        CliError(resultPath, "Файл не найден: " + (path == null ? "" : path), null);
        return false;
    }

    private static bool SettingsManagerSafeGetShuffleFlag()
    {
        try { SettingsManager.Load(); return SettingsManager.GetBool("Shuffle", true); } catch { return true; }
    }

    // Одиночный экземпляр: повторный запуск не открывает второе окно, а поднимает
    // уже существующее. Ищем по заголовку окна — поэтому WPF-окно (когда оно
    // появится) обязано держать Window.Title = "VTOL QoL".
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
