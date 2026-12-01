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
// === НАСТРОЙКИ (settings.ini в %LOCALAPPDATA%\VTOL_QoL) =================
// =========================================================================
public static class SettingsManager
{
    private static Dictionary<string, string> data = new Dictionary<string, string>();
    private static string filePath;
    // settings читает UI-поток (индикаторы главного окна) и пишет поток трекера
    // (LastSelectedVehicle, LastSlotCallsign, LastPilotNick). Dictionary не
    // потокобезопасен: чтение во время записи давало «Collection was modified»
    // и порчу таблицы, после чего настройки терялись уже целиком.
    private static readonly object dataLock = new object();

    public static void Load()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VTOL_QoL");
        // Основной каталог недоступен (ограниченный режим, песочница, чужой профиль) —
        // берём запасной, иначе каждая настройка терялась бы с ошибкой в лог.
        if (!TryPrepareDirectory(dir))
        {
            string alt = Path.Combine(Path.GetTempPath(), "VTOL_QoL");
            if (TryPrepareDirectory(alt))
            {
                AppLogger.Log("SETTINGS", "Каталог " + dir + " недоступен, настройки берутся из " + alt);
                dir = alt;
            }
        }
        filePath = Path.Combine(dir, "settings.ini");
        // Собираем новую таблицу и подменяем её целиком: так другой поток никогда
        // не увидит полупустой data посреди перечитывания.
        Dictionary<string, string> fresh = new Dictionary<string, string>();
        if (File.Exists(filePath))
        {
            try
            {
                foreach (string line in File.ReadAllLines(filePath, Encoding.UTF8))
                {
                    string l = line.Trim();
                    if (l.Length == 0 || l.StartsWith(";") || l.StartsWith("[")) continue;
                    int idx = l.IndexOf('=');
                    if (idx > 0)
                    {
                        string k = l.Substring(0, idx).Trim();
                        string v = l.Substring(idx + 1).Trim();
                        fresh[k] = v;
                    }
                }
            }
            catch { }
        }
        lock (dataLock) { data = fresh; }
    }

    // Каталог существует и в него действительно можно писать.
    private static bool TryPrepareDirectory(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            string probe = Path.Combine(dir, "write_probe.tmp");
            File.WriteAllText(probe, "1");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    }

    private static readonly object saveLock = new object();
    private static bool saveErrorLogged = false;

    public static void Save()
    {
        if (string.IsNullOrEmpty(filePath)) return;
        lock (saveLock)
        {
            string tmpPath = filePath + ".tmp";
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("; VTOL_QoL settings");
                // Снимок под dataLock: иначе перечисление падало с «Collection was modified»,
                // если трекер дописывал ключ во время сохранения.
                List<KeyValuePair<string, string>> snapshot;
                lock (dataLock) snapshot = new List<KeyValuePair<string, string>>(data);
                foreach (KeyValuePair<string, string> kv in snapshot)
                    sb.AppendLine(kv.Key + "=" + kv.Value);

                File.WriteAllText(tmpPath, sb.ToString(), Encoding.UTF8);
                if (File.Exists(filePath))
                    File.Replace(tmpPath, filePath, null);
                else
                    File.Move(tmpPath, filePath);
            }
            catch (Exception ex)
            {
                // File.Replace капризен на сетевых путях и на FAT: раньше в этом случае
                // tmp удалялся и настройки терялись полностью (в том числе только что
                // выбранный путь RadioMusic). Прямая запись не атомарна, но сохраняет данные.
                bool saved = false;
                try
                {
                    if (File.Exists(tmpPath)) { File.Copy(tmpPath, filePath, true); saved = true; }
                }
                catch { }
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                // Повторяющиеся ошибки в лог не сыплем: причина обычно одна и внешняя.
                if (!saveErrorLogged)
                {
                    saveErrorLogged = true;
                    AppLogger.Error("SETTINGS", "Save (" + filePath + ")" + (saved ? " — сохранено прямой записью" : ""), ex);
                }
            }
        }
    }

    public static string Get(string key, string def)
    {
        lock (dataLock)
        {
            string v;
            if (data.TryGetValue(key, out v)) return v;
            return def;
        }
    }

    public static bool GetBool(string key, bool def)
    {
        string v;
        lock (dataLock)
        {
            if (!data.TryGetValue(key, out v)) return def;
        }
        bool b;
        if (bool.TryParse(v, out b)) return b;
        return def;
    }

    public static void Set(string key, string val) { lock (dataLock) { data[key] = val; } }
    public static void SetBool(string key, bool val) { lock (dataLock) { data[key] = val.ToString(); } }
}

