using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;


// =========================================================================
// === ТРЕКЕР ИГРЫ: DISCORD RPC + АУДИО VR + DUCKING + ЛОГБУК (ЕДИНСТВЕННЫЙ) =
// =========================================================================
public class GameTracker
{
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile
    );

    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint OPEN_EXISTING = 3;

    // ВНИМАНИЕ: впишите сюда Application ID, созданный на https://discord.com
    // (кнопка "New Application" -> General Information -> Application ID).
    public const string DiscordClientId = "1573385169807872222";


    public volatile bool DiscordEnabled = true;
    public volatile bool DuckingEnabled = true;
    public volatile bool AudioSwitchEnabled = true;
    public volatile bool DiagnosticsEnabled = false;

    public volatile bool IsDiscordConnected = false;
    public volatile bool IsDiscordAccessDenied = false;
    public volatile bool IsDiscordLoggedIn = false;
    public volatile string DiscordUsername = "";
    public volatile bool IsGameActive = false;
    public volatile string ActivePilotName = "—";
    public volatile string ActiveFlightSummary = "В меню";


    private bool running = false;
    private string lastSentActivityKey = "";
    private DateTime lastActivitySentUtc = DateTime.MinValue;
    private LogPatterns patterns;

    private string originalPlaybackId = null;
    private string originalCaptureId = null;
    private bool switchedAudio = false;
    private int loopErrorCount = 0;
    private string lastFiredPlayerMissile = "";
    private Dictionary<string, string> targetIdToMissile = new Dictionary<string, string>();
    private string activeReplayFile = null;
    private DateTime activeReplayStartUtc = DateTime.UtcNow;

    private string activeCampaignId = "";
    private string activeScenarioId = "";
    private string activeVtsPath = "";

    private void StartReplayRecording(string pilot, string aircraft)
    {
        try
        {
            string dir = DebriefEngine.GetReplaysDir();
            activeReplayStartUtc = DateTime.UtcNow;
            string safeAc = Regex.Replace(aircraft ?? "VTOL", @"[^A-Za-z0-9\-]", "_");
            activeReplayFile = Path.Combine(dir, string.Format("Sortie_{0}_{1}.vtolrep", DateTime.Now.ToString("yyyyMMdd_HHmmss"), safeAc));
            StringBuilder hdr = new StringBuilder();
            hdr.AppendFormat("0.0|META|{0}|{1}\r\n", pilot ?? "Pilot", aircraft ?? "VTOL");
            if (!string.IsNullOrEmpty(activeVtsPath))
                hdr.AppendFormat("0.0|VTS|{0}|\r\n", activeVtsPath);
            if (!string.IsNullOrEmpty(activeCampaignId) || !string.IsNullOrEmpty(activeScenarioId))
                hdr.AppendFormat("0.0|SCENARIO|{0}|{1}\r\n", activeCampaignId, activeScenarioId);
            File.WriteAllText(activeReplayFile, hdr.ToString(), System.Text.Encoding.UTF8);
        }
        catch { activeReplayFile = null; }
    }

    private void RecordReplayEvent(string kind, string arg1, string arg2 = "")
    {
        if (string.IsNullOrEmpty(activeReplayFile)) return;
        try
        {
            double sec = Math.Max(0.0, (DateTime.UtcNow - activeReplayStartUtc).TotalSeconds);
            string clean1 = (arg1 ?? "").Replace("|", "/").Replace("\r", "").Replace("\n", " ");
            string clean2 = (arg2 ?? "").Replace("|", "/").Replace("\r", "").Replace("\n", " ");
            string line = string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:F1}|{1}|{2}|{3}\r\n", sec, kind, clean1, clean2);
            File.AppendAllText(activeReplayFile, line, System.Text.Encoding.UTF8);
        }
        catch { }
    }

    public void Start()
    {
        if (running) return;
        running = true;
        try
        {
            patterns = new LogPatterns();
            patterns.LoadOrCreateDefault();

            // Выход из процесса идёт мимо основного цикла: закрытие окна делает
            // Environment.Exit(0), а режим --shuffle возвращает true из Main.
            // Фоновый поток при этом убивается вместе с процессом, и аудио остаётся
            // в VR-режиме (наушники + приглушение VTOLVR на 0.25) до перезапуска.
            // Поэтому восстановление вешаем ещё и на завершение процесса.
            try { AppDomain.CurrentDomain.ProcessExit += OnProcessExit; } catch { }

            // Отдельный фоновый поток, а не пул: цикл живёт всё время работы программы
            // и не должен занимать поток ThreadPool (иначе работа пула голодает).
            Thread t = new Thread(Run);
            t.IsBackground = true;
            t.Name = "VTOL_QoL_GameTracker";
            t.Start();
        }
        catch (Exception ex)
        {
            // Раньше сбой загрузки шаблонов проглатывался, running оставался true,
            // и трекер «тихо» не работал до перезапуска программы.
            running = false;
            AppLogger.Error("TRACKER", "Start", ex);
        }
    }

    // Восстановление аудио при выходе из программы (см. Start). Повторный вызов
    // безопасен: switchedAudio сбрасывается, второй раз ничего не меняем.
    private void OnProcessExit(object sender, EventArgs e)
    {
        try
        {
            if (switchedAudio && SettingsManager.GetBool("RestoreAudioAfterExit", true))
            {
                bool okPlayback = true, okCapture = true;
                if (!string.IsNullOrEmpty(originalPlaybackId)) okPlayback = AudioInterop.SetDefaultDevice(originalPlaybackId);
                if (!string.IsNullOrEmpty(originalCaptureId)) okCapture = AudioInterop.SetDefaultDevice(originalCaptureId);
                // Строку «восстановлено» пишем только при успехе: раньше она появлялась
                // и тогда, когда устройство к моменту выхода уже исчезло, и по логу
                // нельзя было понять, почему звук остался на наушниках VR.
                if (okPlayback && okCapture)
                    AppLogger.Log("TRACKER", "Аудио восстановлено при выходе из программы.");
                else
                    AppLogger.Log("TRACKER", "Не удалось вернуть аудио-устройство при выходе из программы (playback=" + (originalPlaybackId ?? "-") + " ok=" + okPlayback + ", capture=" + (originalCaptureId ?? "-") + " ok=" + okCapture + ")");
            }
            switchedAudio = false;
            // Приглушение игры могло остаться на 0.25 — снимаем его тоже.
            AudioSessionDucking.SetDuck(false, "VTOLVR");
        }
        catch { }
    }

    private string JsonEscape(string s)
    {
        if (s == null) return "";
        StringBuilder sb = new StringBuilder();
        foreach (char c in s)
        {
            if (c == '\\') sb.Append("\\\\");
            else if (c == '"') sb.Append("\\\"");
            else if (c == '\n') sb.Append("\\n");
            else if (c == '\r') sb.Append("\\r");
            else if (c == '\t') sb.Append("\\t");
            else if (c < 0x20) sb.Append(string.Format("\\u{0:x4}", (int)c));
            else sb.Append(c);
        }
        return sb.ToString();
    }

    private void SendPacket(Stream pipe, int op, string json)
    {
        byte[] jb = Encoding.UTF8.GetBytes(json);
        byte[] header = new byte[8];
        BitConverter.GetBytes(op).CopyTo(header, 0);
        BitConverter.GetBytes(jb.Length).CopyTo(header, 4);
        pipe.Write(header, 0, 8);
        pipe.Write(jb, 0, jb.Length);
        pipe.Flush();
    }

    private byte[] ReadExact(Stream pipe, int n)
    {
        byte[] buf = new byte[n];
        int total = 0;
        try
        {
            while (total < n)
            {
                int r = pipe.Read(buf, total, n - total);
                if (r <= 0) return null;
                total += r;
            }
        }
        catch { return null; }
        return buf;
    }

    private bool ReadPacket(Stream pipe, out int op, out string body)
    {
        op = 0; body = "";
        byte[] header = ReadExact(pipe, 8);
        if (header == null) return false;
        op = BitConverter.ToInt32(header, 0);
        int len = BitConverter.ToInt32(header, 4);
        if (len < 0 || len > 5000000) return false;
        if (len == 0) { body = ""; return true; }
        byte[] data = ReadExact(pipe, len);
        if (data == null) return false;
        body = Encoding.UTF8.GetString(data);
        return true;
    }

    // Предел файла диагностики до ротации (1 МБ).
    private const long DiagnosticsMaxBytes = 1024 * 1024;

    // Каталог служебных файлов трекера (журнал вылетов, диагностика, статистика оружия).
    // Настройки умеют уходить в запасной %TEMP%\VTOL_QoL (SettingsManager.Load), а эти
    // три файла писались строго в %LOCALAPPDATA% и в ограниченном режиме терялись молча
    // (catch { }), хотя рядом настройки сохранялись нормально.
    private static readonly object dataDirLock = new object();
    private static string dataDirCache = null;
    private static bool flightLogErrorLogged = false;

    private static string GetDataDir()
    {
        lock (dataDirLock)
        {
            if (dataDirCache != null) return dataDirCache;
            string primary = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VTOL_QoL");
            string dir = primary;
            bool writable = false;
            try
            {
                Directory.CreateDirectory(primary);
                // Имя пробы своё, а не как у SettingsManager: иначе при одновременной
                // проверке один поток удалил бы файл пробы другого.
                string probe = Path.Combine(primary, "tracker_write_probe.tmp");
                File.WriteAllText(probe, "1");
                File.Delete(probe);
                writable = true;
            }
            catch { }
            if (!writable)
            {
                // Тот же запасной каталог, что выбирает SettingsManager.
                try
                {
                    string alt = Path.Combine(Path.GetTempPath(), "VTOL_QoL");
                    Directory.CreateDirectory(alt);
                    dir = alt;
                    // Без этой строки непонятно, почему журнал не виден в окнах
                    // «ЖУРНАЛ ВЫЛЕТОВ» и «ДИАГНОСТИКА ЛОГА» (они читают основной каталог).
                    AppLogger.Log("TRACKER", "Каталог " + primary + " недоступен, служебные файлы трекера пишутся в " + alt);
                }
                catch { }
            }
            dataDirCache = dir;
            return dir;
        }
    }

    // Ротация файла диагностики: больше 1 МБ — переименовываем в «...txt.1»
    // (прежний .1 затирается). Раньше файл рос без ограничения и никогда не чистился.
    private static void RotateLogIfTooBig(string path, long maxBytes)
    {
        try
        {
            FileInfo fi = new FileInfo(path);
            if (!fi.Exists || fi.Length <= maxBytes) return;
            string old = path + ".1";
            try { if (File.Exists(old)) File.Delete(old); } catch { }
            File.Move(path, old);
            AppLogger.Log("TRACKER", "Файл " + Path.GetFileName(path) + " больше " + (maxBytes / 1024) + " КБ — переименован в " + Path.GetFileName(old));
        }
        catch { }
    }

    private void WriteFlightLog(string action, string aircraft, string callsign, string dur, int kills, string note)
    {
        try
        {
            string dir = GetDataDir();
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "flight_logbook.txt");
            string ts = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            string entry = ts + "|" + action + "|" + aircraft + "|" + callsign + "|" + dur + "|" + kills + "|" + note;
            File.AppendAllText(path, entry + Environment.NewLine, Encoding.UTF8);
        }
        catch (Exception exLog)
        {
            // Раньше сбой записи журнала вылетов не оставлял в логе ни строки.
            if (!flightLogErrorLogged)
            {
                flightLogErrorLogged = true;
                AppLogger.Error("TRACKER", "Запись журнала вылетов (" + GetDataDir() + ")", exLog);
            }
        }
    }

    private void WriteDiagnostics(string line)
    {
        try
        {
            string dir = GetDataDir();
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "log_diagnostics.txt");
            RotateLogIfTooBig(path, DiagnosticsMaxBytes);
            File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss") + " | " + line + Environment.NewLine, Encoding.UTF8);
        }
        catch { }
    }

    private void Run()
    {
        string logPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), @"AppData\LocalLow\Boundless Dynamics, LLC\VTOLVR\Player.log");
        string pilotsFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Boundless Dynamics, LLC\VTOLVR\SaveData\pilots.cfg");

        string myNick = "";
        string myNickEsc = "";
        string currentAircraft = "В ангаре / Меню";
        string currentCallsign = "В ангаре / Меню";
        string currentMission = "";
        string currentCrewRole = "";
        int kills = 0;
        bool inSortie = false;
        DateTime sortieStart = DateTime.Now;
        long startEpoch = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
        long lastSeekPos = 0;
        // Недописанный хвост последней строки Player.log (см. ниже в блоке чтения).
        string pendingTail = "";
        bool wasRunning = false;
        // Один шафл на одну сессию игры (ставится при старте игры, срабатывает при выходе).
        bool shuffleOnExitPending = false;

        Stream pipe = null;
        string aircraftRegexStr = patterns.BuildAircraftRegex();

        while (true)
        {
            try
            {
                // Перечитываем ник на случай смены профиля пилота
                if (File.Exists(pilotsFile))
                {
                    try
                    {
                        Match m = Regex.Match(File.ReadAllText(pilotsFile, Encoding.UTF8), @"(?m)^[ \t]*(?:lastPilot|pilotName)\s*=\s*(.+)\s*$");
                        if (m.Success)
                        {
                            string nick = m.Groups[1].Value.Trim();
                            if (nick != myNick)
                            {
                                myNick = nick;
                                myNickEsc = Regex.Escape(myNick);
                            }
                        }
                    }
                    catch { }
                }

                bool[] procsExist = new bool[] { Process.GetProcessesByName("VTOLVR").Length > 0 };
                bool isRunning = procsExist[0];

                if (!isRunning)
                {
                    if (wasRunning)
                    {
                        // Игра только что закрылась — шлём CLEAR и восстанавливаем аудио
                        if (DiscordEnabled && pipe != null)
                        {
                            try
                            {
                                string clearJson = "{\"cmd\":\"SET_ACTIVITY\",\"args\":{\"pid\":" + Process.GetCurrentProcess().Id + ",\"activity\":null},\"nonce\":\"" + Guid.NewGuid() + "\"}";
                                SendPacket(pipe, 1, clearJson);
                                int op; string body;
                                ReadPacket(pipe, out op, out body);
                            }
                            catch { }
                        }
                        if (switchedAudio && SettingsManager.GetBool("RestoreAudioAfterExit", true))
                        {
                            // Результат вызова раньше игнорировался: если устройство к моменту
                            // выхода исчезло (VR отключили), система молча оставалась на нём,
                            // а в логе не было ни строки — жалобу «звук остался в наушниках»
                            // было нечем проверить.
                            bool okPlayback = true, okCapture = true;
                            if (!string.IsNullOrEmpty(originalPlaybackId)) okPlayback = AudioInterop.SetDefaultDevice(originalPlaybackId);
                            if (!string.IsNullOrEmpty(originalCaptureId)) okCapture = AudioInterop.SetDefaultDevice(originalCaptureId);
                            if (!okPlayback || !okCapture)
                                AppLogger.Log("TRACKER", "Не удалось вернуть аудио-устройство (playback=" + (originalPlaybackId ?? "-") + " ok=" + okPlayback + ", capture=" + (originalCaptureId ?? "-") + " ok=" + okCapture + ")");
                        }
                        switchedAudio = false;
                        if (inSortie)
                        {
                            WriteFlightLog("LANDED", currentAircraft, currentCallsign, GetDurStr(sortieStart), kills, "Завершение сессии / выход из игры");
                        }
                        AudioSessionDucking.SetDuck(false, "VTOLVR");
                    }

                    if (pipe != null) { try { pipe.Dispose(); } catch { } pipe = null; }
                    IsDiscordConnected = false;
                    IsDiscordLoggedIn = false;
                    DiscordUsername = "";
                    IsGameActive = false;
                    ActiveFlightSummary = "В меню";
                    currentAircraft = "В ангаре / Меню";
                    currentCallsign = "В ангаре / Меню";
                    kills = 0;
                    inSortie = false;
                    wasRunning = false;

                    // Шафл при выходе из игры. Заменяет прежний механизм через Shuffle.bat
                    // в параметрах запуска Steam (их сейчас нет вообще). Игра уже закрыта,
                    // поэтому гонки за файлы музыки нет, а следующий запуск получит новый порядок.
                    // ВАЖНО: строго один раз за сессию — этот блок выполняется каждую итерацию,
                    // поэтому без флага музыка перемешивалась бы каждые 1.5 секунды.
                    if (shuffleOnExitPending && SettingsManager.GetBool("Shuffle", true))
                    {
                        shuffleOnExitPending = false;
                        string musicDirExit = SettingsManager.Get("RadioMusicDir", "");
                        if (!string.IsNullOrEmpty(musicDirExit) && Directory.Exists(musicDirExit))
                        {
                            bool shuffledExit = MusicShuffler.ShuffleNow(musicDirExit, true, true);
                            AppLogger.Log("MUSIC", "Перемешивание треков после выхода из игры: " + shuffledExit);
                        }
                        else
                        {
                            AppLogger.Log("MUSIC", "Шафл при выходе: не задана/не найдена папка RadioMusic ('" + musicDirExit + "')");
                        }
                    }

                    Thread.Sleep(1500);
                    startEpoch = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
                    continue;
                }

                if (!wasRunning)
                {
                    // Игра только что запустилась
                    wasRunning = true;
                    shuffleOnExitPending = true;   // при выходе перемешаем треки один раз
                    AudioSessionDucking.SetDuck(false, "VTOLVR");
                    AppLogger.Log("TRACKER", "Обнаружен запуск VTOLVR.exe! Файл лога: " + logPath + " (существует: " + File.Exists(logPath) + ")");
                    if (File.Exists(logPath))
                    {
                        FileInfo fi = new FileInfo(logPath);
                        lastSeekPos = (DateTime.Now - fi.LastWriteTime).TotalSeconds < 15 ? 0 : fi.Length;
                    }
                    else
                    {
                        lastSeekPos = 0;
                    }
                    WriteFlightLog("SESSION", "В ангаре / Меню", "—", "00:00", 0, "Запуск VTOL VR");

                    if (AudioSwitchEnabled)
                    {
                        string vrPlayback = SettingsManager.Get("VrPlaybackId", "");
                        string vrCapture = SettingsManager.Get("VrCaptureId", "");
                        if (!string.IsNullOrEmpty(vrPlayback) || !string.IsNullOrEmpty(vrCapture))
                        {
                            originalPlaybackId = AudioInterop.GetDefaultDeviceId(EDataFlow.eRender, ERole.eMultimedia);
                            originalCaptureId = AudioInterop.GetDefaultDeviceId(EDataFlow.eCapture, ERole.eCommunications);
                            if (!string.IsNullOrEmpty(vrPlayback)) AudioInterop.SetDefaultDevice(vrPlayback);
                            if (!string.IsNullOrEmpty(vrCapture)) AudioInterop.SetDefaultDevice(vrCapture);
                            switchedAudio = true;
                        }
                    }
                }

                // Читаем новые строки Player.log
                if (File.Exists(logPath))
                {
                    using (FileStream fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        if (fs.Length < lastSeekPos) lastSeekPos = 0;
                        if (fs.Length > lastSeekPos)
                        {
                            fs.Seek(lastSeekPos, SeekOrigin.Begin);
                            using (StreamReader sr = new StreamReader(fs, Encoding.UTF8))
                            {
                                string chunk = pendingTail + sr.ReadToEnd();
                                lastSeekPos = fs.Position;
                                // Игра может сбросить в файл недописанную строку. Позицию чтения
                                // мы уже сдвинули, поэтому недописанный хвост пришёл бы отдельным
                                // куском и разбор его не узнал бы — событие терялось. Отрезаем
                                // хвост после последнего перевода строки и держим до следующего
                                // прохода. Если хвост подозрительно длинный (мусор без переводов
                                // строк), разбираем как есть, чтобы не копить его в памяти.
                                if (chunk.Length > 0 && chunk[chunk.Length - 1] != '\n' && chunk.Length < 8192)
                                {
                                    int nlTail = chunk.LastIndexOf('\n');
                                    pendingTail = nlTail >= 0 ? chunk.Substring(nlTail + 1) : chunk;
                                    chunk = nlTail >= 0 ? chunk.Substring(0, nlTail + 1) : "";
                                }
                                else
                                {
                                    pendingTail = "";
                                }

                                // Unity переносит длинные сообщения (~64 симв.) и ПОВТОРЯЕТ
                                // префикс «FlightLogger: » / «Lobby message from …: » на каждой
                                // строке-продолжении. Без склейки длинные киллы приходят
                                // обрывками и теряют хвост (Elo, причина гибели, «ejected»).
                                // Склеиваем ВНУТРИ порции: перенос через границу порции —
                                // редкий случай (порция это килобайты лога).
                                if (chunk.IndexOf("FlightLogger:", StringComparison.Ordinal) >= 0)
                                {
                                    string[] mergedArr = DebriefEngine.MergeWrappedLogLines(chunk.Replace("\r\n", "\n").Split('\n'));
                                    chunk = string.Join("\n", mergedArr);
                                }

                                if (DiagnosticsEnabled && chunk.Length > 0)
                                {
                                    string[] linesArr = chunk.Replace("\r\n", "\n").Split('\n');
                                    foreach (string ln in linesArr)
                                    {
                                        bool interesting = (!string.IsNullOrEmpty(myNick) && ln.IndexOf(myNick, StringComparison.OrdinalIgnoreCase) >= 0);
                                        if (!interesting)
                                            foreach (string kw in patterns.DiagnosticKeywords)
                                                if (ln.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0) { interesting = true; break; }
                                        if (interesting && ln.Trim().Length > 0) WriteDiagnostics(ln.Trim());
                                    }
                                }

                                // 0. Определяем актуальный ник пилота из строки "Set current pilot to shutze"
                                Match mPilot = Regex.Match(chunk, @"Set current pilot to\s+(?<val>[^\r\n]+)", RegexOptions.IgnoreCase);
                                if (mPilot.Success)
                                {
                                    string nick = mPilot.Groups["val"].Value.Trim();
                                    if (nick.Length > 0 && nick != myNick)
                                    {
                                        myNick = nick;
                                        myNickEsc = Regex.Escape(myNick);
                                        ActivePilotName = myNick;
                                        AppLogger.Log("TRACKER", "Активный пилот: " + myNick);
                                    }

                                }

                                // 1. Запоминаем выбранный самолёт ("Set current vehicle to F-45A"), но в статус пока не ставим
                                MatchCollection mVehMatches = Regex.Matches(chunk, @"Set current vehicle to\s+(?<val>[^\r\n]+)", RegexOptions.IgnoreCase);
                                foreach (Match mv in mVehMatches)
                                {
                                    string rawVeh = mv.Groups["val"].Value.Trim();
                                    if (rawVeh.Equals("none", StringComparison.OrdinalIgnoreCase))
                                    {
                                        if (inSortie || currentAircraft != "В ангаре / Меню")
                                        {
                                            if (inSortie)
                                                WriteFlightLog("LANDED", currentAircraft, currentCallsign, GetDurStr(sortieStart), kills, "Возврат в ангар / меню");
                                            currentAircraft = "В ангаре / Меню";
                                            currentCallsign = "В ангаре / Меню";
                                            inSortie = false;
                                            AppLogger.Log("TRACKER", "Сброс в ангар / меню (vehicle=none).");
                                        }
                                    }
                                    else
                                    {
                                        string normVeh = patterns.NormalizeAircraft(rawVeh);
                                        if (inSortie && currentAircraft != normVeh)
                                            currentAircraft = normVeh;
                                        SettingsManager.Set("LastSelectedVehicle", normVeh);
                                    }
                                }

                                // 1.5. Определяем загруженную кампанию, сценарий и путь к .vts файлу
                                Match mCamp = Regex.Match(chunk, @"LoadCampaign\((?<camp>[^,\)\r\n]+),\s*(?<scen>[^\)\r\n]+)\)", RegexOptions.IgnoreCase);
                                if (mCamp.Success)
                                {
                                    activeCampaignId = mCamp.Groups["camp"].Value.Trim();
                                    activeScenarioId = mCamp.Groups["scen"].Value.Trim();
                                    activeVtsPath = "";
                                    currentMission = activeCampaignId + " / " + activeScenarioId;
                                    AppLogger.Log("TRACKER", "Обнаружена кампания/миссия: " + currentMission);
                                }

                                Match mVts = Regex.Match(chunk, @"scenario\s+(?<path>[A-Za-z]:\\[^\r\n]+?\.vts)\b", RegexOptions.IgnoreCase);
                                if (mVts.Success)
                                {
                                    string pVts = mVts.Groups["path"].Value.Trim();
                                    if (File.Exists(pVts))
                                    {
                                        activeVtsPath = pVts;
                                        currentMission = Path.GetFileNameWithoutExtension(pVts);
                                        AppLogger.Log("TRACKER", "Обнаружен файл сценария .vts: " + activeVtsPath);
                                    }
                                }

                                Match mScen = Regex.Match(chunk, @"(?:Loading campaign mission|Loading workshop scenario|Starting mission|Selected scenario|Scenario name)[:\s]+(?<val>[^\r\n\(\[]+)", RegexOptions.IgnoreCase);
                                if (mScen.Success)
                                {
                                    string sc = mScen.Groups["val"].Value.Trim().Trim('"', '\'', '.', ' ');
                                    if (sc.Length > 2 && sc.Length < 60 &&
                                        !Regex.IsMatch(sc, @"^(?:none|async|true|false|null|scene|level)$", RegexOptions.IgnoreCase))
                                    {
                                        currentMission = sc;
                                        if (string.IsNullOrEmpty(activeScenarioId)) activeScenarioId = sc;
                                    }
                                }

                                // 2. Сброс при выходе из миссии (сингл или МП)
                                if (inSortie && Regex.IsMatch(chunk, @"(?:PlayerSpawn destroyed\.|selectedSlot\s*=>\s*-1)", RegexOptions.IgnoreCase))
                                {
                                    string acWithRole = FormatAircraftWithRole(currentAircraft, currentCrewRole);
                                    WriteFlightLog("LANDED", acWithRole, currentCallsign, GetDurStr(sortieStart), kills, "Завершение вылета / выход в брифинг");
                                    RecordReplayEvent("END", "Выход в брифинг");
                                    activeReplayFile = null;
                                    currentAircraft = "В ангаре / Меню";
                                    currentCallsign = "В ангаре / Меню";
                                    currentMission = "";
                                    currentCrewRole = "";
                                    inSortie = false;
                                    AppLogger.Log("TRACKER", "Вылет завершён (выход в брифинг / меню).");
                                }

                                // 3. Мультиплеер: занятие слота и определение роли в двухместном экипаже
                                if (!string.IsNullOrEmpty(myNickEsc))
                                {
                                    MatchCollection slotMatches = Regex.Matches(chunk, @"Setting up slot UI:(?<line>[^\r\n]*?\((?<val>[^)]+)\)[^\r\n]*?=\s*" + myNickEsc + @"\b[^\r\n]*)", RegexOptions.IgnoreCase);
                                    if (slotMatches.Count > 0)
                                    {
                                        Match lastSlot = slotMatches[slotMatches.Count - 1];
                                        string lastCs = lastSlot.Groups["val"].Value.Trim();
                                        string slotLine = lastSlot.Groups["line"].Value;
                                        SettingsManager.Set("LastSlotCallsign", lastCs);

                                        bool isSecondSeat = Regex.IsMatch(slotLine, @"\b(?:Gunner|Copilot|Co-Pilot|EWO|WSO|BackSeat|Rear|Seat\s*1|Seat\s*2|\[1\])\b", RegexOptions.IgnoreCase);
                                        SettingsManager.Set("LastSlotSecondSeat", isSecondSeat ? "true" : "false");

                                        if (inSortie)
                                        {
                                            currentCallsign = lastCs;
                                            currentCrewRole = ResolveCrewRole(currentAircraft, isSecondSeat);
                                        }
                                    }

                                    Match mSeat = Regex.Match(chunk, @"(?:Seat|SetOccupant|EnterVehicle)[^\r\n]*" + myNickEsc + @"[^\r\n]*?(?:seat(?:Idx)?\s*[=:]\s*(?<idx>\d+)|(?<role>Gunner|Copilot|EWO|WSO|BackSeat|Pilot))", RegexOptions.IgnoreCase);
                                    if (mSeat.Success)
                                    {
                                        bool isBack = false;
                                        if (mSeat.Groups["idx"].Success && mSeat.Groups["idx"].Value != "0") isBack = true;
                                        if (mSeat.Groups["role"].Success && !mSeat.Groups["role"].Value.Equals("Pilot", StringComparison.OrdinalIgnoreCase)) isBack = true;
                                        SettingsManager.Set("LastSlotSecondSeat", isBack ? "true" : "false");
                                        if (inSortie)
                                            currentCrewRole = ResolveCrewRole(currentAircraft, isBack);
                                    }
                                }

                                // 4. Старт реального вылета
                                bool mpSpawned = !string.IsNullOrEmpty(myNickEsc) && Regex.IsMatch(chunk, @"(?:FlightLogger:\s*)?" + myNickEsc + @"\s+has spawned", RegexOptions.IgnoreCase);
                                bool spSpawned = Regex.IsMatch(chunk, @"PlayerSpawn:OnSpawnUnit\(\)|Registering actor Player \[\d+\]", RegexOptions.IgnoreCase);

                                if (mpSpawned || spSpawned)
                                {
                                    string veh = SettingsManager.Get("LastSelectedVehicle", "В ангаре / Меню");
                                    if (!string.IsNullOrEmpty(myNickEsc))
                                    {
                                        Match mActorVeh = Regex.Match(chunk, @"(?<val>" + aircraftRegexStr + @")\s*\(" + myNickEsc + @"\)", RegexOptions.IgnoreCase);
                                        // Пустая строка шаблона (в ini нет секций [Aircraft:…]) давала регэксп
                                        // "()", он совпадал с пустым местом перед "(ник)" — борт записывался
                                        // пустым. Такой результат игнорируем.
                                        if (mActorVeh.Success && mActorVeh.Groups["val"].Value.Trim().Length > 0)
                                            veh = patterns.NormalizeAircraft(mActorVeh.Groups["val"].Value);
                                    }

                                    string cs = mpSpawned
                                        ? SettingsManager.Get("LastSlotCallsign", "В полёте")
                                        : "Одиночный вылет";

                                    bool isSecondSeat = mpSpawned && SettingsManager.GetBool("LastSlotSecondSeat", false);
                                    string role = ResolveCrewRole(veh, isSecondSeat);

                                    if (!inSortie || currentAircraft != veh || currentCallsign != cs || currentCrewRole != role)
                                    {
                                        currentAircraft = veh;
                                        currentCallsign = cs;
                                        currentCrewRole = role;
                                        inSortie = true;
                                        sortieStart = DateTime.Now;
                                        string acDisplay = FormatAircraftWithRole(currentAircraft, currentCrewRole);
                                        SettingsManager.Set("LastPilotNick", myNick);
                                        StartReplayRecording(myNick, acDisplay);
                                        AppLogger.Log("TRACKER", string.Format("Старт вылета ({0}): Борт={1}, Позывной={2}", mpSpawned ? "MP" : "SP", acDisplay, currentCallsign));
                                        WriteFlightLog("SORTIE", acDisplay, currentCallsign, "00:00", 0, mpSpawned ? "Вылет (мультиплеер)" : "Вылет (одиночная миссия)");
                                    }
                                }

                                // 5. ПОЛНАЯ БОЕВАЯ ТЕЛЕМЕТРИЯ ИЗ PLAYER.LOG (АКТОРЫ, РАДАРЫ, RWR, РАКЕТЫ, ПОВРЕЖДЕНИЯ, УБИЙСТВА)
                                if (!string.IsNullOrEmpty(myNickEsc))
                                {
                                    // 5.1 Взлёт / Посадка / Задачи миссии
                                    Match mTakeoff = Regex.Match(chunk, @"FlightLogger:\s*" + myNickEsc + @"\s+took off from\s+(?<base>[^\r\n\.]+)", RegexOptions.IgnoreCase);
                                    if (mTakeoff.Success)
                                        RecordReplayEvent("TAKEOFF", mTakeoff.Groups["base"].Value.Trim());

                                    Match mLanded = Regex.Match(chunk, @"FlightLogger:\s*" + myNickEsc + @"\s+landed at\s+(?<base>[^\r\n\.]+)", RegexOptions.IgnoreCase);
                                    if (mLanded.Success)
                                        RecordReplayEvent("LANDED", mLanded.Groups["base"].Value.Trim());

                                    foreach (Match mObj in Regex.Matches(chunk, @"FlightLogger:\s*(?<st>Completed|Failed)\s+objective:\s*(?<obj>[^\r\n]+)", RegexOptions.IgnoreCase))
                                        RecordReplayEvent("OBJECTIVE", mObj.Groups["st"].Value, mObj.Groups["obj"].Value.Trim());

                                    // 5.2 Регистрация всех юнитов (союзников, врагов, ДРЛО, танкеров, ЗРК) и их начальных векторов скорости
                                    foreach (Match mActor in Regex.Matches(chunk, @"Registering actor\s+(?<unit>[^\r\n\(\)]+?)\s*\((?<type>[^\r\n\(\)]+)\)", RegexOptions.IgnoreCase))
                                    {
                                        string uName = mActor.Groups["unit"].Value.Trim();
                                        string uType = mActor.Groups["type"].Value.Trim();
                                        if (uName.StartsWith("Player", StringComparison.OrdinalIgnoreCase) ||
                                            uName.IndexOf("Clone", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                            uName == "null" || uName.StartsWith("elevator", StringComparison.OrdinalIgnoreCase))
                                            continue;

                                        // Отсекаем ракеты — для них есть отдельный блок пусков
                                        if (Regex.IsMatch(uType, @"\b(?:AIM-|ASF-MRM|ASF-SRM|AIRS-T|AGM-|R-77|R-27|SA-|MIM-)\b", RegexOptions.IgnoreCase) ||
                                            uName.IndexOf("(" + myNick + ")", StringComparison.OrdinalIgnoreCase) >= 0)
                                            continue;

                                        RecordReplayEvent("ACTOR_REG", uName, uType);
                                    }

                                    foreach (Match mFly in Regex.Matches(chunk, @"(?<unit>[^\r\n\(\)]+?)\s*\([^\)]+\)\s*set rb vel from InitialFlyRoutine\s*\(\((?<vx>[-\d,]+),\s*(?<vy>[-\d,]+),\s*(?<vz>[-\d,]+)\)\)", RegexOptions.IgnoreCase))
                                    {
                                        string uName = mFly.Groups["unit"].Value.Trim();
                                        string vel = string.Format("{0};{1};{2}",
                                            mFly.Groups["vx"].Value.Replace(',', '.'),
                                            mFly.Groups["vy"].Value.Replace(',', '.'),
                                            mFly.Groups["vz"].Value.Replace(',', '.'));
                                        RecordReplayEvent("UNIT_SPAWN", uName, vel);
                                    }

                                    // 5.3 Радарная обстановка: обнаружения игроком, ДРЛО (AWACS), союзниками и облучение RWR (СПО)
                                    foreach (Match mDet in Regex.Matches(chunk, @"(?<observer>[^\r\n]+?)\s+detected\s+(?<target>[^\r\n]+?)\s+via radar\.", RegexOptions.IgnoreCase))
                                    {
                                        string obs = mDet.Groups["observer"].Value.Trim();
                                        string tgt = mDet.Groups["target"].Value.Trim();

                                        if (tgt.Equals(myNick, StringComparison.OrdinalIgnoreCase))
                                        {
                                            // Кто-то засветил игрока своим радаром (RWR!)
                                            RecordReplayEvent("RWR_DETECT", obs, "Радарное облучение");
                                        }
                                        else if (obs.Equals(myNick, StringComparison.OrdinalIgnoreCase))
                                        {
                                            // Игрок обнаружил цель на свой радар
                                            RecordReplayEvent("RADAR_DETECT", "PLAYER", tgt);
                                        }
                                        else if (obs.IndexOf("Overlord", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                 obs.IndexOf("AWACS", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                 obs.IndexOf("Magic", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                 obs.IndexOf("Wizard", StringComparison.OrdinalIgnoreCase) >= 0)
                                        {
                                            // ДРЛО / АВАКС передал контакт по даталинку
                                            RecordReplayEvent("RADAR_DETECT", obs, tgt);
                                        }
                                    }

                                    // 5.4 Захват цели игроком (TWS / STT) и управление режимами радара
                                    foreach (Match mSoft in Regex.Matches(chunk, @"SoftLockActor\((?<tgt>[^\r\n\)]+\))", RegexOptions.IgnoreCase))
                                        RecordReplayEvent("RADAR_LOCK", CleanUnitDisplayName(mSoft.Groups["tgt"].Value));

                                    foreach (Match mRdrPwr in Regex.Matches(chunk, @"MFDRadarUI\.SetPower\(\d+,\s*(?<st>True|False)\)", RegexOptions.IgnoreCase))
                                        RecordReplayEvent("RADAR_PWR", mRdrPwr.Groups["st"].Value);

                                    // 5.5 Все пуски ракет (игрока, союзных ботов и противников) и их захваты целей
                                    MatchCollection mcLaunch = Regex.Matches(
                                        chunk,
                                        @"Starting missile info for\s+(?<msl>[^\r\n\(\[]+)(?:\(\d+\))?\s+by\s+[^\r\n]*?\(" + myNickEsc + @"\)",
                                        RegexOptions.IgnoreCase
                                    );
                                    foreach (Match ml in mcLaunch)
                                    {
                                        string mslName = ml.Groups["msl"].Value.Trim();
                                        if (!string.IsNullOrEmpty(mslName))
                                        {
                                            lastFiredPlayerMissile = mslName;
                                            RecordWeaponStat(mslName, 1, 0);
                                            RecordReplayEvent("LAUNCH", mslName);
                                        }
                                    }

                                    // Все захваты ракет (любого стрелка по любой цели)
                                    MatchCollection mcAllMslLock = Regex.Matches(
                                        chunk,
                                        @"(?<msl>[A-Za-z0-9\-]+)\s*\((?<shooter>[^\)]+)\)\s+acquired\s+(?:radar\s+|optical\s+|heat\s+)?target:\s*(?<tfull>[^\r\n]+)",
                                        RegexOptions.IgnoreCase
                                    );
                                    foreach (Match mLock in mcAllMslLock)
                                    {
                                        string lockMsl = mLock.Groups["msl"].Value.Trim();
                                        string shooter = mLock.Groups["shooter"].Value.Trim();
                                        string targetFull = mLock.Groups["tfull"].Value.Trim();

                                        if (shooter.Equals(myNick, StringComparison.OrdinalIgnoreCase))
                                        {
                                            if (!string.IsNullOrEmpty(lastFiredPlayerMissile) &&
                                                lastFiredPlayerMissile.StartsWith(lockMsl, StringComparison.OrdinalIgnoreCase))
                                                lockMsl = lastFiredPlayerMissile;

                                            Match mTid = Regex.Match(targetFull, @"\[(?<tid>\d+)\]");
                                            if (mTid.Success)
                                                targetIdToMissile[mTid.Groups["tid"].Value] = lockMsl;

                                            RecordReplayEvent("MSL_ACTIVE", lockMsl, CleanUnitDisplayName(targetFull));
                                        }
                                        else if (targetFull.IndexOf("(" + myNick + ")", StringComparison.OrdinalIgnoreCase) >= 0)
                                        {
                                            // Ракета противника вышла на активное самонаведение по игроку!
                                            RecordReplayEvent("THREAT_LOCK", lockMsl, shooter);
                                        }
                                        else
                                        {
                                            // Пуск/наведение ракеты ИИ (союзника или врага) по другой цели
                                            RecordReplayEvent("AI_MSL_LOCK", lockMsl + " (" + shooter + ")", CleanUnitDisplayName(targetFull));
                                        }
                                    }
                                    // 5.6 Повреждения (отказы двигателей и отрыв пилонов/подвесок при попаданиях)
                                    foreach (Match mEng in Regex.Matches(chunk, @"Failed engine\s+(?<part>[^\r\n]+)", RegexOptions.IgnoreCase))
                                    {
                                        string part = mEng.Groups["part"].Value.Trim();
                                        // "Failed engine remotely ..." — отказ двигателя у ДРУГОГО борта по сети,
                                        // а не у игрока. Учитываем только собственный борт.
                                        if (part.StartsWith("remotely", StringComparison.OrdinalIgnoreCase)) continue;
                                        if (part.IndexOf("(Clone)", StringComparison.OrdinalIgnoreCase) >= 0)
                                            RecordReplayEvent("DAMAGE", "PLAYER", "Отказ двигателя: " + part);
                                        else
                                            RecordReplayEvent("DAMAGE", "UNIT", "Повреждён двигатель: " + part);
                                    }
                                    foreach (Match mJet in Regex.Matches(chunk, @"jettisoning by part destruction:\s*(?<item>[^\r\n]+)", RegexOptions.IgnoreCase))
                                    {
                                        RecordReplayEvent("PART_LOSS", mJet.Groups["item"].Value.Trim());
                                    }
                                    // 5.7 Все сбития и потери в миссии (игрока, союзников и врагов)
                                    int newKills = 0;
                                    string lastTarget = "Цель";
                                    string acDisplay = FormatAircraftWithRole(currentAircraft, currentCrewRole);
                                    MatchCollection mcAllKills = Regex.Matches(
                                    chunk,
                                    @"FlightLogger:\s*(?<target>[^\r\n]+?)\s+was killed by\s+(?<killer>[^\r\n.]+?)(?:\s+with\s+(?<weapon>[^\r\n.]+?))?(?=\s*(?:\.|$|\r|\n))",
                                    RegexOptions.IgnoreCase
                                    );
                                    foreach (Match mk in mcAllKills)
                                    {
                                        string rawTarget = mk.Groups["target"].Value.Trim();
                                        string rawKiller = mk.Groups["killer"].Value.Trim();
                                        // Гибель самого игрока обрабатывается в блоке 6
                                        if (rawTarget.IndexOf("(" + myNick + ")", StringComparison.OrdinalIgnoreCase) >= 0)
                                            continue;
                                        string targetName = CleanUnitDisplayName(rawTarget);
                                        string killerName = CleanUnitDisplayName(rawKiller);
                                        string weapon = mk.Groups["weapon"].Success ? CleanUnitDisplayName(mk.Groups["weapon"].Value) : "";
                                        bool isPlayerKill = rawKiller.IndexOf("(" + myNick + ")", StringComparison.OrdinalIgnoreCase) >= 0;
                                        if (isPlayerKill)
                                        {
                                            Match mTid = Regex.Match(rawTarget, @"(?<tid>\d+)");
                                            if (string.IsNullOrEmpty(weapon) && mTid.Success)
                                            {
                                                string mappedMsl;
                                                if (targetIdToMissile.TryGetValue(mTid.Groups["tid"].Value, out mappedMsl))
                                                {
                                                    weapon = mappedMsl;
                                                    targetIdToMissile.Remove(mTid.Groups["tid"].Value);
                                                }
                                            }
                                            if (!string.IsNullOrEmpty(weapon))
                                                RecordWeaponStat(weapon, 0, 1);
                                            else
                                                RecordWeaponStat("Пушка / Неупр. АСП", 0, 1);
                                            string killNote = string.IsNullOrEmpty(weapon)
                                            ? ("Уничтожен: " + targetName)
                                            : ("Уничтожен: " + targetName + "  |  Оружие: " + weapon);
                                            newKills++;
                                            lastTarget = targetName;
                                            kills++;
                                            WriteFlightLog("KILL", acDisplay, currentCallsign, GetDurStr(sortieStart), kills, killNote);
                                            RecordReplayEvent("KILL", targetName, weapon);
                                        }
                                        else
                                        {
                                            // Сбитие союзником, ЗРК или врагом (нужно для удаления цели с карты в нужный момент)
                                            RecordReplayEvent("WORLD_KILL", targetName, killerName);
                                        }
                                    }
                                    if (newKills > 0)
                                    {
                                        AppLogger.Log("TRACKER", string.Format("Подтверждено сбитие ({0}): всего за сессию = {1}", lastTarget, kills));
                                        if (SettingsManager.GetBool("KillSoundEnabled", true))
                                            KillSoundPlayer.RegisterKills(newKills);
                                    }
                                }
                                // 6. Катапультирование / гибель борта с точным определением причины (ракета, земля, перегрузка)
                                bool hit = false;
                                string deathEventType = "KIA";
                                string deathDetails = "Борт потерян";
                                string deathCauseCode = "UNKNOWN";
                                if (!string.IsNullOrEmpty(myNickEsc))
                                {
                                    Match mKilledBy = Regex.Match(
                                    chunk,
                                    @"FlightLogger:\s*[^\r\n]?\(" + myNickEsc + @"\)[^\r\n]?\bwas killed by\s+(?<killer>[^\r\n.]+?)(?:\s+with\s+(?<weapon>[^\r\n.]+?))?(?=\s*(?:\.|$|\r|\n))",
                                    RegexOptions.IgnoreCase
                                    );
                                    if (mKilledBy.Success)
                                    {
                                        hit = true;
                                        deathEventType = "KIA";
                                        string killer = CleanUnitDisplayName(mKilledBy.Groups["killer"].Value);
                                        string weap = mKilledBy.Groups["weapon"].Success ? CleanUnitDisplayName(mKilledBy.Groups["weapon"].Value) : "";
                                        // Признак «об землю» ищем в ТОЙ ЖЕ строке лога, а не во всём
                                        // куске (до 2 секунд записи, при первом чтении — мегабайты):
                                        // слово «TerrainCollider» в чужой строке превращало смерть
                                        // от ракеты в «Столкновение с землёй (CFIT)».
                                        string killedLine = GetLineAt(chunk, mKilledBy.Index);
                                        if (killer.Equals("Environment", StringComparison.OrdinalIgnoreCase) ||
                                        killedLine.IndexOf("TerrainCollider", StringComparison.OrdinalIgnoreCase) >= 0)
                                        {
                                            deathCauseCode = "CFIT";
                                            deathDetails = "Столкновение с землёй (CFIT)";
                                        }
                                        else
                                        {
                                            deathCauseCode = "ENEMY";
                                            deathDetails = string.IsNullOrEmpty(weap)
                                            ? ("Сбит: " + killer)
                                            : ("Сбит: " + killer + "  |  Оружие: " + weap);
                                        }
                                    }
                                    if (!hit && Regex.IsMatch(chunk, @"Died by instantaneous G-force\s*(?<g>[\d,]+)", RegexOptions.IgnoreCase))
                                    {
                                        Match mG = Regex.Match(chunk, @"Died by instantaneous G-force\s*(?<g>[\d,]+)", RegexOptions.IgnoreCase);
                                        hit = true;
                                        deathEventType = "KIA";
                                        deathCauseCode = "GFORCE";
                                        deathDetails = "Разрушение от перегрузки (" + mG.Groups["g"].Value + " G)";
                                    }
                                    if (!hit && Regex.IsMatch(chunk, @"(?:FlightLogger:\s*[^\r\n]?\(" + myNickEsc + @"\)|(?:$|\b)" + myNickEsc + @"$?)[^\r\n]?\bejected\b", RegexOptions.IgnoreCase))
                                    {
                                        hit = true;
                                        deathEventType = "EJECT";
                                        deathCauseCode = "EJECT";
                                        deathDetails = "Катапультирование пилота";
                                    }
                                    Match mCrash = Regex.Match(chunk, @"(?:FlightLogger:\s*[^\r\n]?\(" + myNickEsc + @"\)|(?:$|\b)" + myNickEsc + @"$?)[^\r\n]?\b(?:was killed|died|crashed)\b", RegexOptions.IgnoreCase);
                                    if (!hit && mCrash.Success)
                                    {
                                        hit = true;
                                        deathEventType = "KIA";
                                        // «crashed»/«terrain» — только по строке этого события. Раньше
                                        // смотрели весь кусок, и чужое «Forced Dog into terrain»
                                        // записывало смерть игрока как CFIT.
                                        string crashLine = GetLineAt(chunk, mCrash.Index);
                                        if (crashLine.IndexOf("crashed", StringComparison.OrdinalIgnoreCase) >= 0 || crashLine.IndexOf("terrain", StringComparison.OrdinalIgnoreCase) >= 0)
                                        {
                                            deathCauseCode = "CFIT";
                                            deathDetails = "Столкновение с землёй / крушение";
                                        }
                                        else
                                        {
                                            deathDetails = "Борт уничтожен (авария / столкновение)";
                                        }
                                    }
                                    if (!hit)
                                    {
                                        foreach (string ejTpl in patterns.EjectTemplates)
                                        {
                                            string pat = ejTpl.Replace("{NICK}", myNickEsc);
                                            if (Regex.IsMatch(chunk, pat, RegexOptions.IgnoreCase)) { hit = true; break; }
                                        }
                                    }
                                }
                                if (hit)
                                {
                                    KillSoundPlayer.ResetCombo();
                                    string acDisplay = FormatAircraftWithRole(currentAircraft, currentCrewRole);
                                    WriteFlightLog(deathEventType, acDisplay, currentCallsign, GetDurStr(sortieStart), kills, deathDetails);
                                    RecordReplayEvent(deathEventType, deathDetails, deathCauseCode);
                                    activeReplayFile = null;
                                    currentAircraft = "В ангаре / Меню";
                                    currentCallsign = "В ангаре / Меню";
                                    inSortie = false;
                                    AppLogger.Log("TRACKER", "Пилот " + myNick + " погиб/катапультировался (" + deathEventType + ": " + deathDetails + ").");
                                    if (SettingsManager.GetBool("Shuffle", true))
                                    {
                                        string mDir = SettingsManager.Get("RadioMusicDir", "");
                                        if (!string.IsNullOrEmpty(mDir) && Directory.Exists(mDir))
                                        {
                                            bool shuffled = MusicShuffler.ShuffleNow(mDir, true, true);
                                            AppLogger.Log("MUSIC", "Перемешивание треков после гибели/катапультирования: " + shuffled);
                                        }
                                    }
                                }
                            }
                        }
                    }
                }

                // Ducking
                if (DuckingEnabled)
                {
                    bool voiceActive = AudioSessionDucking.IsMicInUse();
                    AudioSessionDucking.SetDuck(voiceActive, "VTOLVR");
                }
                else
                {
                    AudioSessionDucking.SetDuck(false, "VTOLVR");
                }

                // Статус для главного окна не должен зависеть от Discord: раньше он
                // заполнялся только внутри блока DiscordEnabled, поэтому при выключенном
                // Discord индикатор «● Игра» навсегда оставался «не запущена».
                IsGameActive = true;
                string acFullDisplay = FormatAircraftWithRole(currentAircraft, currentCrewRole);
                ActiveFlightSummary = inSortie ? (acFullDisplay + " (" + currentCallsign + ")") : "В ангаре / Меню";
                if (!string.IsNullOrEmpty(myNick)) ActivePilotName = myNick;

                // Discord IPC (строго с соблюдением Rate Limit 15 сек и без конфликта нескольких окон)
                if (DiscordEnabled)
                {
                    if (pipe == null)
                    {
                        for (int i = 0; i < 10; i++)
                        {
                            string pipeName = @"\\.\pipe\discord-ipc-" + i;
                            Microsoft.Win32.SafeHandles.SafeFileHandle hPipe = CreateFile(
                                pipeName,
                                GENERIC_READ | GENERIC_WRITE,
                                0,
                                IntPtr.Zero,
                                OPEN_EXISTING,
                                0,
                                IntPtr.Zero
                            );

                            if (!hPipe.IsInvalid)
                            {
                                try
                                {
                                    FileStream fsPipe = new FileStream(hPipe, FileAccess.ReadWrite, 4096, false);
                                    // Таймаут на чтение/запись канала Discord: если Discord завис/занят,
                                    // ReadExact вернёт null (по таймауту), а не заблокирует весь трекер навсегда.
                                    try { fsPipe.ReadTimeout = 8000; fsPipe.WriteTimeout = 8000; } catch { }
                                    pipe = fsPipe;
                                    string hs = "{\"v\":1,\"client_id\":\"" + DiscordClientId + "\"}";
                                    SendPacket(pipe, 0, hs);
                                    int op; string body;
                                    bool ok = ReadPacket(pipe, out op, out body);
                                    AppLogger.Log("DISCORD", string.Format("Пайп discord-ipc-{0}: ok={1}, op={2}", i, ok, op));
                                    if (!ok)
                                    {
                                        pipe.Dispose();
                                        pipe = null;
                                        IsDiscordConnected = false;
                                    }
                                    else
                                    {
                                        IsDiscordConnected = true;
                                        IsDiscordAccessDenied = false;
                                        lastSentActivityKey = "";
                                        lastActivitySentUtc = DateTime.MinValue;
                                        Match mUser = Regex.Match(body, @"""username""\s*:\s*""(?<val>[^""]+)""");
                                        if (mUser.Success && !string.IsNullOrEmpty(mUser.Groups["val"].Value))
                                        {
                                            IsDiscordLoggedIn = true;
                                            DiscordUsername = mUser.Groups["val"].Value;
                                        }
                                        else
                                        {
                                            IsDiscordLoggedIn = false;
                                            DiscordUsername = "";
                                        }
                                        break;
                                    }
                                }
                                catch (Exception exPipe)
                                {
                                    AppLogger.Log("DISCORD", string.Format("Ошибка обмена на discord-ipc-{0}: [{1}] {2}", i, exPipe.GetType().Name, exPipe.Message));
                                    if (pipe != null) { try { pipe.Dispose(); } catch { } pipe = null; }
                                }
                            }
                            else
                            {
                                int err = Marshal.GetLastWin32Error();
                                hPipe.Dispose();
                                if (err != 2)
                                {
                                    // Код 5 = доступ к каналу Discord запрещён (Discord запущен от админа).
                                    // Раньше здесь был АВТОМАТИЧЕСКИЙ самоперезапуск программы с runas + Exit.
                                    // Это делало ВСЮ программу администраторской, и всё, что она запускала
                                    // (в т.ч. Steam), получало повышенные права — из-за чего у пользователей
                                    // ломался Steam («путь к разделу Steam в реестре недоступен для записи»).
                                    // Автоматический перезапуск убран: только помечаем состояние,
                                    // а решение об elevation принимает пользователь явно (кнопка Discord).
                                    if (err == 5) IsDiscordAccessDenied = true;
                                }
                            }
                        }
                    }

                    if (pipe != null)
                    {
                        string det = inSortie
                            ? ("Борт: " + acFullDisplay + (kills > 0 ? " | Сбито: " + kills : ""))
                            : "В ангаре / Меню";

                        string st = inSortie
                            ? ("Позывной: " + currentCallsign + (!string.IsNullOrEmpty(currentMission) ? " | " + currentMission : ""))
                            : (!string.IsNullOrEmpty(currentMission) ? "Брифинг: " + currentMission : "Ожидание вылета");

                        string activityKey = det + "|" + st + "|" + currentAircraft;
                        double secSinceLastSend = (DateTime.UtcNow - lastActivitySentUtc).TotalSeconds;

                        // Шлём SET_ACTIVITY только при изменении статуса или раз в 15 сек (защита от Rate Limit Discord!)
                        if (activityKey != lastSentActivityKey || secSinceLastSend >= 15.0)
                        {
                            int targetPid = Process.GetCurrentProcess().Id;
                            try
                            {
                                Process[] vProcs = Process.GetProcessesByName("VTOLVR");
                                if (vProcs.Length > 0)
                                {
                                    targetPid = vProcs[0].Id;
                                    for (int vp = 0; vp < vProcs.Length; vp++) vProcs[vp].Dispose();
                                }
                            }
                            catch { }

                            string acAssetKey = GetAircraftAssetKey(currentAircraft);
                            string assetsJson = string.IsNullOrEmpty(acAssetKey)
                                ? "\"large_image\":\"vtol_logo\",\"large_text\":\"VTOL QoL by L.Shutze\""
                                : "\"large_image\":\"vtol_logo\",\"large_text\":\"VTOL QoL by L.Shutze\",\"small_image\":\"" + acAssetKey + "\",\"small_text\":\"" + JsonEscape(currentAircraft) + "\"";

                            string json = "{\"cmd\":\"SET_ACTIVITY\",\"args\":{\"pid\":" + targetPid +
                                          ",\"activity\":{\"details\":\"" + JsonEscape(det) +
                                          "\",\"state\":\"" + JsonEscape(st) +
                                          "\",\"timestamps\":{\"start\":" + startEpoch +
                                          "},\"assets\":{" + assetsJson + "}}},\"nonce\":\"" + Guid.NewGuid() + "\"}";

                            try
                            {
                                SendPacket(pipe, 1, json);
                                int op; string body;
                                if (ReadPacket(pipe, out op, out body))
                                {
                                    if (op == 3)
                                    {
                                        AppLogger.Log("DISCORD", "Discord вернул ошибку SET_ACTIVITY: " + body);
                                        try { pipe.Dispose(); } catch { }
                                        pipe = null;
                                        IsDiscordConnected = false;
                                    }
                                    else
                                    {
                                        lastSentActivityKey = activityKey;
                                        lastActivitySentUtc = DateTime.UtcNow;
                                    }
                                }
                                else
                                {
                                    AppLogger.Log("DISCORD", "ReadPacket вернул false после SET_ACTIVITY");
                                    try { pipe.Dispose(); } catch { }
                                    pipe = null;
                                    IsDiscordConnected = false;
                                }
                            }
                            catch (Exception exSend)
                            {
                                AppLogger.Error("DISCORD", "SET_ACTIVITY", exSend);
                                try { pipe.Dispose(); } catch { }
                                pipe = null;
                                IsDiscordConnected = false;
                            }
                        }
                    }
                }
                else if (pipe != null)
                {
                    try { pipe.Dispose(); } catch { }
                    pipe = null;
                    IsDiscordConnected = false;
                }

            }
            catch (Exception exLoop)
            {
                // Раньше здесь был пустой catch: любое исключение в разборе Player.log
                // молча выключало трекер до перезапуска (в логе — ни строки, понять
                // причину было невозможно). Пишем первую ошибку, десятую и каждую сотую,
                // чтобы не залить лог одинаковыми строками каждые 2 секунды.
                loopErrorCount++;
                if (loopErrorCount == 1 || loopErrorCount == 10 || loopErrorCount % 100 == 0)
                    AppLogger.Error("TRACKER", "Основной цикл, ошибка №" + loopErrorCount, exLoop);
                if (pipe != null) { try { pipe.Dispose(); } catch { } pipe = null; }
            }
            Thread.Sleep(2000);
        }
    }
    private string ResolveCrewRole(string aircraft, bool isSecondSeat)
    {
        if (string.IsNullOrEmpty(aircraft)) return "";
        string ac = aircraft.ToUpperInvariant();
        if (ac == "AH-94") return isSecondSeat ? "Стрелок" : "Пилот";
        if (ac == "EF-24G") return isSecondSeat ? "Оператор РЭБ" : "Пилот";
        if (ac == "T-55") return isSecondSeat ? "Оператор Вооружения" : "Пилот";
        return "";
    }

    private string FormatAircraftWithRole(string aircraft, string role)
    {
        if (string.IsNullOrEmpty(aircraft) || string.IsNullOrEmpty(role)) return aircraft;
        return aircraft + " — " + role;
    }

    private string GetAircraftAssetKey(string aircraft)
    {
        if (string.IsNullOrEmpty(aircraft)) return "";
        switch (aircraft.ToUpperInvariant())
        {
            case "FA-26B": return "fa26b";
            case "F-45A": return "f45a";
            case "AV-42C": return "av42c";
            case "AH-94": return "ah94";
            case "T-55": return "t55";
            case "EF-24G": return "ef24g";
            default: return "";
        }
    }
    private string GetDurStr(DateTime start)
    {
        TimeSpan span = DateTime.Now - start;
        return string.Format("{0:D2}:{1:D2}", (int)span.TotalMinutes, span.Seconds);
    }

    private string CleanUnitDisplayName(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        string s = Regex.Replace(raw, @"\s*\[\d+\]\s*\([^)]+\)", "");
        s = Regex.Replace(s, @"\s*\[\d+\]", "");
        return s.Trim().Trim('.', ' ');
    }

    // Строка текста, в которой находится позиция index (символы перевода строки
    // отбрасываются). Нужна для проверки признаков по КОНКРЕТНОМУ событию, а не по
    // всему куску лога: граница события — перевод строки (длинные сообщения перед
    // разбором склеиваются в одну строку, поэтому это работает и для переносов).
    private static string GetLineAt(string text, int index)
    {
        if (string.IsNullOrEmpty(text) || index < 0 || index >= text.Length) return "";
        int start = text.LastIndexOf('\n', index);
        start = start < 0 ? 0 : start + 1;
        int end = text.IndexOf('\n', index);
        if (end < 0) end = text.Length;
        return text.Substring(start, end - start).Replace("\r", "");
    }

    private void RecordWeaponStat(string weaponName, int addFired, int addHits)
    {
        if (string.IsNullOrEmpty(weaponName)) return;
        try
        {
            // Тот же каталог, что у журнала вылетов: файл не должен теряться там,
            // где каталог настроек уже переехал в запасной (см. GetDataDir).
            string dir = GetDataDir();
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "weapon_stats.ini");

            Dictionary<string, int[]> stats = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(path))
            {
                foreach (string line in File.ReadAllLines(path, Encoding.UTF8))
                {
                    string[] p = line.Split('|');
                    if (p.Length >= 3)
                    {
                        int f, h;
                        int.TryParse(p[1], out f);
                        int.TryParse(p[2], out h);
                        stats[p[0]] = new int[] { f, h };
                    }
                }
            }

            int[] cur;
            if (!stats.TryGetValue(weaponName, out cur))
                cur = new int[] { 0, 0 };

            cur[0] += addFired;
            cur[1] += addHits;
            stats[weaponName] = cur;

            List<string> outLines = new List<string>();
            foreach (KeyValuePair<string, int[]> kv in stats)
                outLines.Add(kv.Key + "|" + kv.Value[0] + "|" + kv.Value[1]);
            File.WriteAllLines(path, outLines.ToArray(), Encoding.UTF8);
        }
        catch { }
    }
}

