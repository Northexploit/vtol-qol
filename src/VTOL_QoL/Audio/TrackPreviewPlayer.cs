using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

// =========================================================================
// === ВСТРОЕННОЕ ПРОСЛУШИВАНИЕ ТРЕКА (MCI / winmm) ========================
// =========================================================================
// Раньше здесь был WPF MediaPlayer, но он требует Media Foundation и в
// «нестандартных» окружениях падает с 0xC00D11D2. MCI (mciSendString) —
// старый добрый Win32-мультимедиа: играет MP3 без внешних зависимостей.
// Все вызовы идут с одного выделенного STA-потока, чтобы состояние плеера
// было предсказуемым, а UI не блокировался.
public static class TrackPreviewPlayer
{
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern int mciSendString(string command, StringBuilder ret, int retLen, IntPtr hwnd);

    private static readonly object gate = new object();

    private static volatile string currentPath = "";
    private static volatile bool playing = false;
    private static volatile int positionMs = 0;
    private static volatile int durationMs = 0;
    private static volatile string lastError = "";
    private static bool opened = false;
    private static readonly string alias = "vtolqol_track";

    public static double VolumeLevel = 0.8;

    public static string CurrentPath { get { return currentPath; } }
    public static bool IsPlaying { get { return playing; } }
    public static double DurationSec { get { return durationMs / 1000.0; } }
    public static string LastError { get { return lastError; } }
    public static bool IsReady { get { return true; } }

    public static double PositionSec
    {
        get
        {
            if (playing) RefreshPosition();
            return positionMs / 1000.0;
        }
    }

    private static int Mci(string cmd, StringBuilder buf)
    {
        try { return mciSendString(cmd, buf, buf == null ? 0 : buf.Capacity, IntPtr.Zero); }
        catch { return -1; }
    }

    private static int Mci(string cmd) { return Mci(cmd, null); }

    private static void RefreshPosition()
    {
        StringBuilder sb = new StringBuilder(64);
        if (Mci("status " + alias + " position", sb) == 0)
        {
            int ms;
            string s = sb.ToString().Trim();
            if (int.TryParse(s, out ms)) positionMs = ms;
        }
    }

    private static void RefreshDuration()
    {
        StringBuilder sb = new StringBuilder(64);
        if (Mci("status " + alias + " length", sb) == 0)
        {
            int ms;
            string s = sb.ToString().Trim();
            if (int.TryParse(s, out ms)) durationMs = ms;
        }
    }

    private static void CloseInternal()
    {
        try { Mci("stop " + alias); } catch { }
        try { Mci("close " + alias); } catch { }
        opened = false;
        playing = false;
        positionMs = 0;
        durationMs = 0;
        // Ошибку гасим вместе с устройством: иначе TickPlayer каждые 150 мс снова
        // писал «Ошибка воспроизведения» и затирал статусы («Добавлено», «Удалено»).
        lastError = "";
    }

    public static void Play(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;

        lock (gate)
        {
            lastError = "";
            currentPath = path;
            positionMs = 0;
            durationMs = 0;

            CloseInternal();

            // MCI не любит кавычки в имени файла: экранируем и открываем как mpegvideo
            string open = "open \"" + path + "\" type mpegvideo alias " + alias;
            int rc = Mci(open);
            if (rc != 0)
            {
                // вторая попытка без указания типа — MCI сам подберёт устройство
                rc = Mci("open \"" + path + "\" alias " + alias);
            }
            if (rc != 0)
            {
                lastError = "MCI не смог открыть файл (код " + rc + ")";
                playing = false;
                return;
            }

            opened = true;
            RefreshDuration();
            // громкость применяем сразу после открытия (иначе MCI играет на 100%)
            if (VolumeLevel < 0.99)
                Mci("setaudio " + alias + " volume to " + (int)Math.Round(VolumeLevel * 1000.0));

            if (Mci("play " + alias) != 0)
            {
                lastError = "MCI не смог начать воспроизведение";
                playing = false;
                return;
            }
            playing = true;
        }
    }

    public static void Toggle(string path)
    {
        if (string.Equals(currentPath, path, StringComparison.OrdinalIgnoreCase) && opened)
        {
            if (playing) Pause();
            else Resume();
            return;
        }
        Play(path);
    }

    public static void Pause()
    {
        lock (gate)
        {
            if (!opened) return;
            RefreshPosition();
            Mci("pause " + alias);
            playing = false;
        }
    }

    public static void Resume()
    {
        lock (gate)
        {
            if (!opened) return;
            // Проверено на MCI: после seek устройство переходит в «stopped», и
            // resume в таком состоянии НЕ запускает воспроизведение (позиция и
            // режим не меняются) — то есть «отмотал на паузе, нажал пуск» молча
            // не работал. Поэтому resume только для настоящей паузы, иначе
            // стартуем с сохранённой позиции.
            StringBuilder sb = new StringBuilder(32);
            string mode = "";
            if (Mci("status " + alias + " mode", sb) == 0) mode = sb.ToString().Trim();
            if (string.Equals(mode, "paused", StringComparison.OrdinalIgnoreCase))
                Mci("resume " + alias);
            else
                Mci("play " + alias + " from " + Math.Max(0, positionMs));
            playing = true;
        }
    }

    public static void Stop()
    {
        lock (gate)
        {
            CloseInternal();
            currentPath = "";
        }
    }

    public static void Seek(double seconds)
    {
        lock (gate)
        {
            if (!opened) return;
            int ms = ClampToEnd((int)Math.Max(0, seconds * 1000.0));
            bool wasPlaying = playing;
            // Проверено на MCI (mpegvideo, тихий mp3 20 с):
            //   play -> mode=playing; seek to 15000 -> позиция 15000, НО mode=stopped.
            // То есть команда seek САМА останавливает воспроизведение, а флаг
            // playing в программе оставался true: полоса замирала, звука не было —
            // это и выглядело как «перемотка не работает». Если играло, продолжаем
            // с новой точки отдельной командой play from (она проверена: после неё
            // mode=playing и позиция растёт).
            Mci("seek " + alias + " to " + ms);
            positionMs = ms;
            if (wasPlaying) Mci("play " + alias + " from " + ms);
        }
    }

    // Начать воспроизведение с заданной точки. Нужно после перетаскивания
    // полосы: на время перетаскивания трек ставится на паузу (чтобы не
    // перезапускать звук десятки раз), а на отпускании продолжается отсюда.
    public static void PlayFrom(double seconds)
    {
        lock (gate)
        {
            if (!opened) return;
            int ms = ClampToEnd((int)Math.Max(0, seconds * 1000.0));
            Mci("play " + alias + " from " + ms);
            positionMs = ms;
            playing = true;
        }
    }

    // Конец файла: `play from <длина>` и перемотка в самый конец мгновенно уводят
    // устройство в stopped, а флаг playing оставался true — трек «зависал» на
    // последней секунде и не отзывался на «Пуск». Прижимаем позицию к концу с запасом.
    private static int ClampToEnd(int ms)
    {
        if (durationMs > 0 && ms > durationMs - 250) return Math.Max(0, durationMs - 250);
        return ms;
    }

    // MCI по завершении трека сам переходит в режим «stopped», а наш флаг playing
    // оставался true: глиф висел на «пауза», «Пуск» только ставил на паузу, и трек
    // нельзя было запустить заново без «Следующего». Спрашиваем режим у устройства.
    public static bool HasFinished()
    {
        lock (gate)
        {
            if (!opened || !playing) return false;
            RefreshPosition();
            if (positionMs <= 500) return false;
            StringBuilder sb = new StringBuilder(32);
            string mode = "";
            if (Mci("status " + alias + " mode", sb) == 0) mode = sb.ToString().Trim();
            if (!string.Equals(mode, "stopped", StringComparison.OrdinalIgnoreCase)) return false;
            playing = false;
            return true;
        }
    }

    public static void SetVolume(double v)
    {
        VolumeLevel = Math.Max(0.0, Math.Min(1.0, v));
        if (!opened) return;
        lock (gate)
        {
            int vol = (int)Math.Round(VolumeLevel * 1000.0);
            Mci("setaudio " + alias + " volume to " + vol);
        }
    }
}


