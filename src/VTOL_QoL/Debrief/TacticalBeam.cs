using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;


public class TacticalBeam
{
    public double StartTime;
    public double EndTime;
    public string Kind;       // "RADAR_SCAN", "AWACS_LINK", "PLAYER_LOCK", "RWR_SPIKE", "JAMMER"
    public string FromId;
    public string ToId;
    public string FromName;
    public string ToName;
    public double FromX;
    public double FromY;
    public double ToX;
    public double ToY;
    public double DirX;
    public double DirY;
    public double DirZ;
    public string JamMode = "";   // "NOISE", "DRFM", "SAS" — только для Kind == "JAMMER"
    public string JamBand = "";   // "Low", "Mid", "High" — только для Kind == "JAMMER"

    // Луч ВОССТАНОВЛЕН по косвенным фактам реплея (пуск ракеты + подтверждённое попадание),
    // а не взят из записи РЛС. Нужен только анализу отчёта (события СПО/УГРОЗЫ);
    // на картах 2D/3D такие пунктиры не рисуются — там показываем ТОЛЬКО реальные
    // захваты радара из customTracks (RadarLockReplayMetadata) и кадры РЭБ.
    public bool Derived;

    // Источник луча — ракета. Нужен картам, чтобы рисовать подпись «км · с» на лучах
    // ракет: раньше это определялось по префиксу «[АРЛ]» в имени, но теперь в префиксе
    // стоит ТИП НАВЕДЕНИЯ (ИК/ОПТ/ПРР/SARH/АРЛ/ГПС/…), а он у ракеты может быть любым.
    public bool IsMissileSource;
}

