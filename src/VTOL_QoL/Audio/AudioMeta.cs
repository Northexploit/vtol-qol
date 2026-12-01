using System;
using System.IO;
using System.Text;

// =========================================================================
// === МЕТАДАННЫЕ АУДИОФАЙЛА (длительность, битрейт, VBR) ==================
// =========================================================================
// Нужны для колонок «Длит.» и «Итого» в окне треков. Обходимся без сторонних
// библиотек: читаем кадры MPEG-аудио (MP3), заголовок Xing/Info для VBR
// и ID3v2 (чтобы не считать обложку аудио-данными). WAV — по RIFF-заголовку.
public class AudioMeta
{
    public double Duration = 0.0;    // секунды, 0 = неизвестно
    public int BitrateKbps = 0;      // 0 = неизвестно
    public bool Vbr = false;
    public long SizeBytes = 0;
    public string Format = "";

    public static string FormatDuration(double seconds)
    {
        if (seconds <= 0.5) return "—";
        int total = (int)Math.Round(seconds);
        int h = total / 3600;
        int m = (total % 3600) / 60;
        int s = total % 60;
        if (h > 0) return string.Format("{0}:{1:00}:{2:00}", h, m, s);
        return string.Format("{0}:{1:00}", m, s);
    }

    public static AudioMeta Read(string path)
    {
        AudioMeta m = new AudioMeta();
        try
        {
            FileInfo fi = new FileInfo(path);
            if (!fi.Exists) return m;
            m.SizeBytes = fi.Length;
            string ext = Path.GetExtension(path).ToLowerInvariant();
            m.Format = ext.TrimStart('.').ToUpperInvariant();

            if (ext == ".mp3") ReadMp3(path, m);
            else if (ext == ".wav") ReadWav(path, m);
            else if (ext == ".flac")
            {
                // грубая оценка по среднему битрейту FLAC (~900 kbps)
                m.Duration = fi.Length * 8.0 / 900000.0;
                m.BitrateKbps = 900;
            }
            else if (ext == ".ogg" || ext == ".opus")
            {
                m.Duration = fi.Length * 8.0 / 128000.0;
                m.BitrateKbps = 128;
            }
        }
        catch { }
        return m;
    }

    // ---------- MP3 ----------
    private static readonly int[,] BitrateV1L3 = new int[,]
    {
        {0,32,40,48,56,64,80,96,112,128,160,192,224,256,320,0}
    };
    private static readonly int[,] BitrateV2L3 = new int[,]
    {
        {0,8,16,24,32,40,48,56,64,80,96,112,128,144,160,0}
    };
    private static readonly int[] RateV1 = new int[] { 44100, 48000, 32000, 0 };
    private static readonly int[] RateV2 = new int[] { 22050, 24000, 16000, 0 };
    private static readonly int[] RateV25 = new int[] { 11025, 12000, 8000, 0 };

    private static void ReadMp3(string path, AudioMeta m)
    {
        using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            long len = fs.Length;
            long audioStart = 0;

            // ID3v2: "ID3" + версия(2) + флаги(1) + размер(4, syncsafe)
            byte[] head = new byte[10];
            if (fs.Read(head, 0, 10) == 10 && head[0] == 0x49 && head[1] == 0x44 && head[2] == 0x33)
            {
                int size = ((head[6] & 0x7F) << 21) | ((head[7] & 0x7F) << 14) | ((head[8] & 0x7F) << 7) | (head[9] & 0x7F);
                audioStart = 10 + size;
                if (head[5] != 0) audioStart += 10; // footer
                if (audioStart > len) audioStart = 0;
            }

            // ищем первый валидный кадр
            fs.Position = audioStart;
            long framePos = -1;
            int framesChecked = 0;
            byte[] buf = new byte[4];
            while (fs.Position < len - 4 && framesChecked < 4096)
            {
                if (fs.Read(buf, 0, 4) < 4) break;
                framesChecked++;
                if (buf[0] == 0xFF && (buf[1] & 0xE0) == 0xE0)
                {
                    int verBits = (buf[1] >> 3) & 0x03;   // 3=MPEG1, 2=MPEG2, 0=MPEG2.5
                    int layerBits = (buf[1] >> 1) & 0x03; // 1 = Layer III
                    if (verBits != 1 && layerBits == 1)
                    {
                        framePos = fs.Position - 4;
                        break;
                    }
                }
                fs.Position -= 3;
            }

            if (framePos < 0) return; // не MP3 или повреждён

            fs.Position = framePos;
            byte[] fh = new byte[4];
            if (fs.Read(fh, 0, 4) < 4) return;

            // повторно разбираем заголовок кадра
            byte b1 = fh[1], b2 = fh[2];
            int version = (b1 >> 3) & 0x03;
            int bitrateIdx = (b2 >> 4) & 0x0F;
            int rateIdx = (b2 >> 2) & 0x03;
            int padding = (b2 >> 1) & 0x01;
            int channelMode = (fh[3] >> 6) & 0x03;

            int bitrate;
            int sampleRate;
            int samplesPerFrame;

            if (version == 3) // MPEG1
            {
                bitrate = BitrateV1L3[0, bitrateIdx] * 1000;
                sampleRate = RateV1[rateIdx];
                samplesPerFrame = 1152;
            }
            else if (version == 2) // MPEG2
            {
                bitrate = BitrateV2L3[0, bitrateIdx] * 1000;
                sampleRate = RateV2[rateIdx];
                samplesPerFrame = 576;
            }
            else // MPEG2.5
            {
                bitrate = BitrateV2L3[0, bitrateIdx] * 1000;
                sampleRate = RateV25[rateIdx];
                samplesPerFrame = 576;
            }

            if (bitrate <= 0 || sampleRate <= 0) return;
            m.BitrateKbps = bitrate / 1000;

            // Xing/Info: смещение зависит от версии и каналов (side info)
            int sideInfo = version == 3 ? ((channelMode == 3) ? 17 : 32) : ((channelMode == 3) ? 9 : 17);
            long xingPos = framePos + 4 + sideInfo;
            byte[] xbuf = new byte[8];
            if (xingPos + 8 <= len)
            {
                fs.Position = xingPos;
                if (fs.Read(xbuf, 0, 8) == 8)
                {
                    string tag = Encoding.ASCII.GetString(xbuf, 0, 4);
                    if (tag == "Xing" || tag == "Info")
                    {
                        m.Vbr = (tag == "Xing");
                        int flags = BE32(xbuf, 4);
                        if ((flags & 0x01) != 0)
                        {
                            byte[] cb = new byte[4];
                            if (fs.Read(cb, 0, 4) == 4)
                            {
                                long frames = BE32(cb, 0);
                                if (frames > 0)
                                {
                                    m.Duration = frames * (double)samplesPerFrame / sampleRate;
                                    // Для VBR первый кадр ничего не говорит о среднем битрейте —
                                    // считаем его из размера файла и полученной длительности.
                                    if (m.Duration > 0.5)
                                    {
                                        double kbps = (audioBytesFor(fs, len, framePos) * 8.0 / m.Duration) / 1000.0;
                                        if (kbps > 4 && kbps < 640) m.BitrateKbps = (int)Math.Round(kbps);
                                    }
                                    return;
                                }
                            }
                        }
                    }
                }
            }

            // CBR-оценка: (размер аудио) * 8 / битрейт. Точность ±несколько секунд,
            // но для CBR-файлов практически совпадает.
            long audioBytes = len - framePos;
            m.Duration = audioBytes * 8.0 / bitrate;
        }
    }

    private static int BE32(byte[] b, int off)
    {
        return (b[off] << 24) | (b[off + 1] << 16) | (b[off + 2] << 8) | b[off + 3];
    }

    // Объём собственно аудио: от первого кадра до конца файла.
    private static long audioBytesFor(FileStream fs, long len, long framePos)
    {
        return Math.Max(0, len - framePos);
    }

    // ---------- WAV ----------
    private static void ReadWav(string path, AudioMeta m)
    {
        using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (BinaryReader br = new BinaryReader(fs))
        {
            if (fs.Length < 44) return;
            if (new string(br.ReadChars(4)) != "RIFF") return;
            br.ReadInt32();
            if (new string(br.ReadChars(4)) != "WAVE") return;

            int byteRate = 0;
            long dataSize = 0;
            while (fs.Position + 8 <= fs.Length)
            {
                string id = new string(br.ReadChars(4));
                int size = br.ReadInt32();
                if (id == "fmt ")
                {
                    br.ReadInt16();                 // format
                    br.ReadInt16();                 // channels
                    br.ReadInt32();                 // sample rate
                    byteRate = br.ReadInt32();
                    // format/channels/sampleRate/byteRate — это уже 12 байт. Раньше
                    // остаток считался как size-16, и для стандартного PCM (size=16)
                    // ничего не пропускалось: следующий чанк читался со сдвигом на 4
                    // байта, «data» не находился и длительность любого WAV была 0.
                    // Math.Min оставлен: битый size не должен уводить чтение за файл.
                    if (size > 12) br.ReadBytes(Math.Min(size - 12, 4096));
                }
                else if (id == "data")
                {
                    dataSize = size > 0 ? size : Math.Max(0, fs.Length - fs.Position);
                    break;
                }
                else
                {
                    if (size <= 0) break;
                    ramsafe_skip(br, size);
                }
            }
            if (byteRate > 0 && dataSize > 0)
            {
                m.Duration = dataSize / (double)byteRate;
                m.BitrateKbps = (int)Math.Round(byteRate * 8.0 / 1000.0);
            }
        }
    }

    private static void ramsafe_skip(BinaryReader br, int bytes)
    {
        try
        {
            long pos = br.BaseStream.Position + bytes;
            if (pos < br.BaseStream.Length) br.BaseStream.Position = pos;
            else br.BaseStream.Position = br.BaseStream.Length;
        }
        catch { }
    }
}