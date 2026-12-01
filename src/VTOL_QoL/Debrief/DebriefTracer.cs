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


// =========================================================================
// === ТРАССЕР (ПУЛЯ / СНАРЯД) ИЗ ШТАТНОГО ПОВТОРА ==========================
// =========================================================================
// В .vtr есть ПОЛНЫЕ траектории пушечного огня, которые прежний парсер
// выбрасывал. Два источника:
//   * customTracks  PooledProjectileMetadata + PooledProjectileKeyframe
//                    (active, globalPos, velocity) — многоточечные дорожки;
//   * eventTrack    BulletEventKeyframe (fp, velocity, mass, bId, lifeTime) —
//                    одиночный кадр рождения пули, по которому строится
//                    прямолинейный след до конца жизни.
// Оба заворачиваются в DebriefTracer: список точек «время + позиция»,
// который 2D- и 3D-карта рисуют как короткие яркие отрезки.
public class DebriefTracer
{
    public string Id;
    public string Kind;        // "BULLET" (пуля) / "SHELL" (снаряд/трассер)
    public string Owner;       // имя носителя, если удалось привязать (пусто = неизвестно)
    public string Coalition;   // "Allies" / "Enemies" / "Neutral"
    public double FirstTime = double.MaxValue;
    public double LastTime = double.MinValue;
    public List<DebriefSample> Track = new List<DebriefSample>();

    public void AddPoint(double t, double x, double y, double alt)
    {
        if (t < FirstTime) FirstTime = t;
        if (t > LastTime) LastTime = t;
        Track.Add(new DebriefSample { Time = t, X = x, Y = y, Alt = alt });
    }
}
