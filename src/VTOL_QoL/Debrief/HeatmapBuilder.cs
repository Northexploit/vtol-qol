using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

// =========================================================================
// === КАРТА АКТИВНОСТИ (HEATMAP) ===========================================
// Плотность нахождения борта игрока по карте: сетка ячеек, в каждой —
// суммарное время пребывания. Используется оверлеем на 2D-карте.
// =========================================================================
public class HeatmapData
{
    public float[,] Grid;
    public double MinX;
    public double MinY;
    public double Span;
    public int Size;
    public float MaxValue;
}

public static class HeatmapBuilder
{
    public static HeatmapData Build(DebriefSession s, int grid)
    {
        // Защита от нулевой/отрицательной сетки: при grid = 0 Clamp(v, 0, -1)
        // возвращает -1, и первая же индексация Grid[gx, gy] падает с
        // IndexOutOfRange. Сейчас оба вызова передают 48, но параметр публичный.
        if (grid < 1) grid = 1;
        HeatmapData h = new HeatmapData();
        h.Size = grid;
        // Рельеф/границы: используем мировые границы карты из сессии.
        h.MinX = s.MapMinX;
        h.MinY = s.MapMinY;
        h.Span = s.MapSizeMeters > 100.0 ? s.MapSizeMeters : 60000.0;
        h.Grid = new float[grid, grid];

        foreach (DebriefEntity e in s.Entities)
        {
            if (!e.IsPlayer) continue;
            DebriefSample prev = null;
            foreach (DebriefSample smp in e.Track)
            {
                // Вес ячейки — время нахождения в ней (разница таймстампов соседних кадров).
                double dt = 0.5;
                if (prev != null)
                {
                    dt = smp.Time - prev.Time;
                    if (dt < 0.2) dt = 0.2;
                    if (dt > 5.0) dt = 5.0;
                }
                int gx = Clamp((int)((smp.X - h.MinX) / h.Span * grid), 0, grid - 1);
                int gy = Clamp((int)((smp.Y - h.MinY) / h.Span * grid), 0, grid - 1);
                h.Grid[gx, gy] += (float)dt;
                prev = smp;
            }
        }

        h.MaxValue = 0f;
        for (int i = 0; i < grid; i++)
            for (int j = 0; j < grid; j++)
                if (h.Grid[i, j] > h.MaxValue) h.MaxValue = h.Grid[i, j];
        return h;
    }

    private static int Clamp(int v, int lo, int hi) { return v < lo ? lo : (v > hi ? hi : v); }

    // ASCII-карта плотности для проверки через CLI.
    public static string DumpAscii(DebriefSession s, int grid)
    {
        if (grid < 1) grid = 1;   // то же ограничение, иначе заголовок и сетка разойдутся
        HeatmapData h = Build(s, grid);
        StringBuilder sb = new StringBuilder();
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "Heatmap {0}x{0} | Min=({1:F0},{2:F0}) Span={3:F0} Max={4:F1}с", grid, h.MinX, h.MinY, h.Span, h.MaxValue));
        string ramp = " .:-=+*#%@";
        for (int j = grid - 1; j >= 0; j--)
        {
            for (int i = 0; i < grid; i++)
            {
                float v = h.Grid[i, j];
                int idx = h.MaxValue > 0f ? (int)(v / h.MaxValue * (ramp.Length - 1) + 0.5) : 0;
                if (idx < 0) idx = 0; if (idx >= ramp.Length) idx = ramp.Length - 1;
                sb.Append(ramp[idx]);
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }
}