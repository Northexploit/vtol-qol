using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace VtolQol.Ui
{
    // =====================================================================
    // === ОКНО «ТРЕКИ RADIOMUSIC» (порт MusicManagerForm) ==================
    // =====================================================================
    // Возможности сохранены 1:1: таблица № / название / длит. / размер / дата,
    // поиск по названию, сортировка по четырём полям и направлению, встроенный
    // плеер (MCI) с перемоткой и таймером, drag&drop файлов в окно, шаффл с
    // нумерацией, снятие нумерации, удаление с подтверждением, горячие клавиши
    // (Space, Delete, F5, Ctrl+F, Ctrl+A).
    public partial class MusicManagerWindow : ChromeWindow
    {
        // Строка таблицы: те же колонки, что были в ThemeList, плюс сам трек.
        public class TrackRow
        {
            public string Num { get; set; }
            public string Name { get; set; }
            public string Duration { get; set; }
            public string Size { get; set; }
            public string Date { get; set; }
            public Brush ForeColor { get; set; }
            public MusicManagerWindow.Track Item;
        }

        public class Track
        {
            public string Path = "";
            public string Name = "";
            public double Duration;
            public long Size;
            public DateTime Modified = DateTime.MinValue;
            public int PrefixNum;
        }

        private readonly string musicDir;
        private readonly List<Track> tracks = new List<Track>();
        private readonly DispatcherTimer uiTimer;

        private bool sortAsc = true;
        private int sortMode = 0;
        private bool metaBusy = false;
        // Список перечитали, пока читались теги: снимок устарел, нужно повторить.
        private bool metaReloadPending = false;
        // Играл ли трек до начала перетаскивания полосы перемотки: после
        // отпускания продолжаем с новой позиции только в этом случае.
        private bool seekResumeAfterDrag = false;

        public MusicManagerWindow(string dir)
        {
            musicDir = dir;

            InitializeComponent();

            Title = "ТРЕКИ RADIOMUSIC";
            lblPath.Text = musicDir;
            lblDropHint.Visibility = Visibility.Collapsed;

            btnAsc.AccentColor = UiTheme.TextDim;
            btnAdd.AccentColor = UiTheme.Accent;
            btnRefresh.AccentColor = UiTheme.Cyan;
            btnPlay.AccentColor = UiTheme.Accent;
            btnPrev.AccentColor = UiTheme.TextDim;
            btnNext.AccentColor = UiTheme.TextDim;
            btnStop.AccentColor = UiTheme.TextDim;
            btnShuffle.AccentColor = UiTheme.Purple;
            btnStrip.AccentColor = UiTheme.Cyan;
            btnDelete.AccentColor = UiTheme.Danger;

            btnAdd.Click += delegate { AddFilesFromDialog(); };
            btnRefresh.Click += delegate { LoadTracks(); ApplyFilter(); };
            btnPlay.Click += delegate { PlaySelected(); };
            btnPrev.Click += delegate { Step(-1); };
            btnNext.Click += delegate { Step(1); };
            btnStop.Click += delegate { TrackPreviewPlayer.Stop(); UpdatePlayGlyph(); };
            btnShuffle.Click += delegate { DoShuffle(); };
            btnStrip.Click += delegate { DoStripNumbers(); };
            btnDelete.Click += delegate { DoDelete(); };
            btnAsc.Click += delegate
            {
                sortAsc = !sortAsc;
                btnAsc.Content = sortAsc ? "A→Z" : "Z→A";
                ApplyFilter();
            };

            // Громкость плеера: 0..1, по умолчанию как в TrackPreviewPlayer.
            seekVolume.Max = 1.0;
            seekVolume.Value = Math.Max(0.0, Math.Min(1.0, TrackPreviewPlayer.VolumeLevel));
            lblVolume.Text = ((int)Math.Round(seekVolume.Value * 100)) + "%";
            seekVolume.ValueChanged += delegate
            {
                double v = Math.Max(0.0, Math.Min(1.0, seekVolume.Value));
                TrackPreviewPlayer.SetVolume(v);
                lblVolume.Text = ((int)Math.Round(v * 100)) + "%";
            };

            txtSearch.TextChanged += delegate { ApplyFilter(); };
            seek.ValueChanged += delegate { OnSeek(); };
            // Перемотка. MCI командой seek ОСТАНАВЛИВАЕТ воспроизведение
            // (проверено: mode=playing -> seek -> mode=stopped), поэтому на время
            // проводки ползунка ставим трек на паузу, а на отпускании продолжаем
            // с новой позиции. Без этого полоса «отматывала» тишину.
            seek.DragStarted += delegate
            {
                seekResumeAfterDrag = TrackPreviewPlayer.IsPlaying;
                if (seekResumeAfterDrag) TrackPreviewPlayer.Pause();
            };
            seek.DragCompleted += delegate
            {
                if (!seekResumeAfterDrag) return;
                seekResumeAfterDrag = false;
                TrackPreviewPlayer.PlayFrom(seek.Value);
            };
            list.SelectionChanged += delegate { UpdateButtons(); };
            list.RowActivated += delegate { PlaySelected(); };

            List<string> sortItems = new List<string>();
            sortItems.Add("По имени");
            sortItems.Add("По длительности");
            sortItems.Add("По размеру");
            sortItems.Add("По дате");
            sortSel.SetItems(sortItems, 0);
            sortSel.SelectionChanged += delegate { sortMode = sortSel.SelectedIndex; ApplyFilter(); };

            // Колонки — те же, что в WinForms-версии (44/300/70/84/130).
            list.AddTextColumn("№", "Num", 44);
            list.AddTextColumn("НАЗВАНИЕ", "Name", 300);
            list.AddTextColumn("ДЛИТ.", "Duration", 70);
            list.AddTextColumn("РАЗМЕР", "Size", 84);
            list.AddFillerColumn("ДАТА", "Date", 130);

            // Drag&drop в окно = добавление файлов (как AllowDrop на форме).
            AllowDrop = true;
            DragEnter += OnDragEnter;
            Drop += OnDrop;
            PreviewKeyDown += OnKeyDown;

            // Таймер обновления полосы/времени/глифа: в WinForms был
            // System.Windows.Forms.Timer с интервалом 150 мс.
            uiTimer = new DispatcherTimer();
            uiTimer.Interval = TimeSpan.FromMilliseconds(150);
            uiTimer.Tick += delegate { TickPlayer(); };
            uiTimer.Start();

            Closed += delegate
            {
                try
                {
                    uiTimer.Stop();
                    TrackPreviewPlayer.Stop();
                }
                catch { }
            };

            LoadTracks();
            ApplyFilter();
        }

        // ------------------------------------------------------------------ data
        private void LoadTracks()
        {
            tracks.Clear();
            if (!Directory.Exists(musicDir))
            {
                SetStatus("Папка RadioMusic не найдена: " + musicDir, UiTheme.Warn);
                return;
            }

            string[] files;
            try { files = Directory.GetFiles(musicDir, "*.mp3", SearchOption.TopDirectoryOnly); }
            catch (Exception ex)
            {
                SetStatus("Не удалось прочитать папку: " + ex.Message, UiTheme.Danger);
                return;
            }

            foreach (string f in files)
            {
                Track t = new Track();
                t.Path = f;
                t.Name = Path.GetFileNameWithoutExtension(f);
                try
                {
                    FileInfo fi = new FileInfo(f);
                    t.Size = fi.Length;
                    t.Modified = fi.LastWriteTime;
                }
                catch { }

                Match m = Regex.Match(Path.GetFileName(f), @"^(\d{1,4})_");
                if (m.Success)
                {
                    int n;
                    if (int.TryParse(m.Groups[1].Value, out n)) t.PrefixNum = n;
                }
                tracks.Add(t);
            }

            ReadMetadataAsync();
        }

        // Длительность читается в фоне (AudioMeta: заголовок MP3), потому что на
        // паре тысяч файлов это заметно. Пока идёт чтение, таблица уже показана.
        private void ReadMetadataAsync()
        {
            if (metaBusy) { metaReloadPending = true; return; }
            metaBusy = true;
            List<Track> snapshot = new List<Track>(tracks);

            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    foreach (Track t in snapshot)
                    {
                        try
                        {
                            AudioMeta meta = AudioMeta.Read(t.Path);
                            t.Duration = meta.Duration;
                        }
                        catch { }
                    }
                }
                finally
                {
                    // Флаг повторного чтения читаем и сбрасываем на UI-потоке: раньше
                    // это делалось в рабочем потоке, и UI-действие («Обновить», шаффл)
                    // могло выставить флаг ровно между чтением и сбросом — повтор тогда
                    // не запускался, а у новых строк длительность оставалась «—».
                    metaBusy = false;
                    try
                    {
                        Dispatcher.BeginInvoke(new Action(delegate
                        {
                            bool reloadPending = metaReloadPending;
                            metaReloadPending = false;
                            ApplyFilter();
                            // Пока читались теги, список перечитывали («Обновить», шаффл,
                            // удаление файлов): результат ушёл в отброшенные объекты.
                            // Повторяем чтение на UI-потоке, чтобы tracks не гонялся между
                            // потоками.
                            if (reloadPending) ReadMetadataAsync();
                        }));
                    }
                    catch { }
                }
            });
        }

        private void ApplyFilter()
        {
            string q = txtSearch == null ? "" : (txtSearch.Text ?? "").Trim();

            List<Track> filtered = new List<Track>();
            foreach (Track t in tracks)
            {
                if (q.Length > 0 && t.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0) continue;
                filtered.Add(t);
            }
            filtered.Sort(CompareTracks);
            if (!sortAsc) filtered.Reverse();

            // Выбранный трек запоминаем, чтобы не сбивать выбор при обновлении.
            Track before = SelectedTrack();

            list.Items.Clear();
            int n = 1;
            foreach (Track t in filtered)
            {
                TrackRow row = new TrackRow();
                row.Num = n.ToString("00");
                row.Name = t.Name;
                row.Duration = AudioMeta.FormatDuration(t.Duration);
                row.Size = FormatSize(t.Size);
                row.Date = t.Modified == DateTime.MinValue ? "—" : t.Modified.ToString("dd.MM.yyyy HH:mm");
                row.Item = t;
                // Нумерованные файлы (после шаффла) — фиолетовым, как раньше.
                row.ForeColor = t.PrefixNum > 0 ? UiTheme.B(PurpleAccent()) : UiTheme.TextDimBrush;
                list.Items.Add(row);
                n++;
            }

            if (before != null)
            {
                for (int i = 0; i < list.Items.Count; i++)
                {
                    TrackRow r = list.Items[i] as TrackRow;
                    if (r != null && ReferenceEquals(r.Item, before)) { list.SelectedIndex = i; break; }
                }
            }

            UpdateCounters(filtered);
            UpdateButtons();
        }

        // Склонение счётчика: в отчёте пробы было «3 треков». 1 трек, 3 трека, 5 треков.
        private static string TracksWord(int n)
        {
            int m10 = n % 10, m100 = n % 100;
            if (m10 == 1 && m100 != 11) return "трек";
            if (m10 >= 2 && m10 <= 4 && (m100 < 12 || m100 > 14)) return "трека";
            return "треков";
        }

        private static Color PurpleAccent()
        {
            return UiTheme.Alpha(UiTheme.Purple, 200);
        }

        private int CompareTracks(Track a, Track b)
        {
            int c = CompareTracksCore(a, b);
            // List<T>.Sort нестабильна: при равных ключах порядок произвольный, а до
            // чтения тегов ВСЕ длительности равны нулю — сортировка перемешивала
            // список заново на каждый ApplyFilter. Порядок доопределяем (§11 AGENTS.md).
            if (c != 0) return c;
            c = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            if (c != 0) return c;
            return string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
        }

        private int CompareTracksCore(Track a, Track b)
        {
            switch (sortMode)
            {
                case 1: return a.Duration.CompareTo(b.Duration);
                case 2: return a.Size.CompareTo(b.Size);
                case 3: return a.Modified.CompareTo(b.Modified);
                default: return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            }
        }

        private void UpdateCounters(List<Track> shown)
        {
            double total = 0;
            long bytes = 0;
            int numbered = 0;
            foreach (Track t in tracks)
            {
                total += Math.Max(0, t.Duration);
                bytes += t.Size;
                if (t.PrefixNum > 0) numbered++;
            }
            string shownPart = (shown != null && shown.Count != tracks.Count) ? ("  ·  показано " + shown.Count) : "";
            lblCounters.Text = string.Format("{0} {1}{2}   ·   {3}   ·   {4}{5}",
                tracks.Count, TracksWord(tracks.Count), shownPart, AudioMeta.FormatDuration(total), FormatSize(bytes),
                numbered > 0 ? ("   ·   нумеровано " + numbered) : "");
            lblCounters.Foreground = tracks.Count == 0 ? UiTheme.WarnBrush : UiTheme.AccentBrush;
        }

        private static string FormatSize(long bytes)
        {
            if (bytes <= 0) return "—";
            double mb = bytes / (1024.0 * 1024.0);
            if (mb >= 1024) return (mb / 1024.0).ToString("0.0") + " ГБ";
            if (mb >= 1) return mb.ToString("0.0") + " МБ";
            return (bytes / 1024.0).ToString("0") + " КБ";
        }

        private void UpdateButtons()
        {
            int sel = list == null ? 0 : list.SelectedDataList.Count;
            btnDelete.IsEnabled = sel > 0;
            // Плей должен работать и без выбранного трека: тогда играет первый
            // трек текущего списка. Гаснет только при пустом списке.
            btnPlay.IsEnabled = list != null && list.RowCount > 0;
            btnStrip.IsEnabled = HasNumbered();
            lblDropHint.Visibility = tracks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private bool HasNumbered()
        {
            foreach (Track t in tracks) if (t.PrefixNum > 0) return true;
            return false;
        }

        // ---------------------------------------------------------- проба вёрстки
        // Служебные точки для --ui-probe (тот же приём, что ProbeLoadLive у
        // DebriefWindow): в диагностическом прогоне папка RadioMusic может быть
        // пустой, а проверить «Пуск без выбора» и хит-тест перемотки всё равно
        // нужно. Поэтому строки подкладываются в память, файлы не трогаются.
        public void ProbeLoadFakeTracks(int count)
        {
            tracks.Clear();
            for (int i = 0; i < count; i++)
            {
                Track t = new Track();
                t.Name = "probe-" + (i + 1).ToString("00");
                t.Duration = 60.0 + i * 5.0;
                t.Size = 1024L * 1024L;
                t.Modified = DateTime.Now;
                tracks.Add(t);
            }
            ApplyFilter();
        }

        public bool ProbePlayEnabled { get { return btnPlay.IsEnabled; } }
        public int ProbeRowCount { get { return list == null ? 0 : list.RowCount; } }
        public int ProbeSelectedIndex { get { return list == null ? -1 : list.SelectedIndex; } }
        public SeekBar ProbeSeekBar { get { return seek; } }

        private void SetStatus(string text, Color color)
        {
            lblStatus.Text = text ?? "";
            lblStatus.Foreground = UiTheme.B(color);
        }

        // ----------------------------------------------------------------- player
        private Track SelectedTrack()
        {
            if (list == null) return null;
            TrackRow row = list.SelectedData as TrackRow;
            return row == null ? null : row.Item;
        }

        private void PlaySelected()
        {
            Track t = SelectedTrack();
            if (t == null)
            {
                // Трек не выбран вручную: играем первый трек текущего
                // (отфильтрованного и отсортированного) списка. Раньше кнопка
                // просто гасла, и «Пуск» ничего не делал.
                if (list != null && list.RowCount > 0)
                {
                    list.SelectRowByIndex(0);
                    t = SelectedTrack();
                }
                if (t == null)
                {
                    SetStatus("Список треков пуст.", UiTheme.TextMute);
                    return;
                }
            }
            PlayTrack(t);
        }

        private void PlayTrack(Track t)
        {
            if (t == null || !File.Exists(t.Path))
            {
                SetStatus("Файл не найден.", UiTheme.Danger);
                return;
            }

            string cur = TrackPreviewPlayer.CurrentPath;
            if (string.Equals(cur, t.Path, StringComparison.OrdinalIgnoreCase))
            {
                if (TrackPreviewPlayer.IsPlaying) { TrackPreviewPlayer.Pause(); UpdatePlayGlyph(); return; }
                if (TrackPreviewPlayer.PositionSec > 0.3) { TrackPreviewPlayer.Resume(); UpdatePlayGlyph(); return; }
            }

            TrackPreviewPlayer.Play(t.Path);
            // Длительность берём из тега, а если его нет — из MCI (Play уже
            // прочитал её). Раньше в этом случае Max оставался 1.0, и клик по
            // полосе перемотки уводил трек в первую же секунду.
            double dur = t.Duration > 0 ? t.Duration : TrackPreviewPlayer.DurationSec;
            seek.Max = Math.Max(1.0, dur);
            SetStatus("Играет: " + t.Name, UiTheme.Accent);
            UpdatePlayGlyph();
        }

        private void Step(int dir)
        {
            if (list == null || list.RowCount == 0) return;
            int idx = list.SelectedIndex;
            if (idx < 0) idx = 0;
            idx += dir;
            if (idx < 0) idx = list.RowCount - 1;
            if (idx >= list.RowCount) idx = 0;
            list.SelectRowByIndex(idx);
            Track t = SelectedTrack();
            if (t != null) PlayTrack(t);
        }

        // Перемотка: полоса уже выставила Value, здесь только сообщаем позицию
        // плееру. Флаг «идёт перетаскивание» держит сам SeekBar (IsDragging),
        // иначе таймер ниже затирал новую позицию обратно старой.
        private void OnSeek()
        {
            TrackPreviewPlayer.Seek(seek.Value);
        }

        private void TickPlayer()
        {
            double pos = TrackPreviewPlayer.PositionSec;
            Track cur = SelectedTrack();
            double dur = (cur != null && cur.Duration > 0) ? cur.Duration : TrackPreviewPlayer.DurationSec;

            // Конец трека: MCI уходит в stopped сам, а флаг и глиф оставались «играет».
            // Без этой ветки «Пуск» после конца только ставил на паузу, и трек нельзя
            // было запустить заново. Stop() освобождает устройство и обнуляет
            // CurrentPath, поэтому следующий «Пуск» начнёт трек с начала.
            if (TrackPreviewPlayer.HasFinished())
            {
                // Имя берём у реально игравшего файла, а не у выделенной строки:
                // выделить другой трек во время воспроизведения можно, и тогда
                // cur.Name назвал бы в статусе не тот трек.
                string played = Path.GetFileNameWithoutExtension(TrackPreviewPlayer.CurrentPath);
                TrackPreviewPlayer.Stop();
                seek.Value = 0;
                lblTime.Text = AudioMeta.FormatDuration(0) + " / " + AudioMeta.FormatDuration(dur);
                SetStatus("Трек закончился" + (played.Length > 0 ? (": " + played) : ""), UiTheme.TextMute);
                UpdatePlayGlyph();
                return;
            }

            if (dur > 0 && Math.Abs(seek.Max - dur) > 0.5) seek.Max = dur;
            if (!seek.IsDragging) seek.Value = Math.Min(seek.Max, pos);

            lblTime.Text = AudioMeta.FormatDuration(pos) + " / " + AudioMeta.FormatDuration(dur);

            UpdatePlayGlyph();

            string err = TrackPreviewPlayer.LastError;
            if (!string.IsNullOrEmpty(err))
            {
                SetStatus("Ошибка воспроизведения: " + err, UiTheme.Danger);
                TrackPreviewPlayer.Stop();
            }
        }

        private void UpdatePlayGlyph()
        {
            btnPlay.VectorGlyph = TrackPreviewPlayer.IsPlaying ? GlyphKind.Pause : GlyphKind.Play;
        }

        // --------------------------------------------------------------- actions
        private void DoShuffle()
        {
            if (MusicShuffler.IsGameRunning())
            {
                UiMessageBox.Show(this, "Закройте VTOL VR перед перемешиванием: игра читает папку при запуске.", "Игра запущена", false);
                return;
            }
            if (tracks.Count == 0)
            {
                SetStatus("Нечего перемешивать.", UiTheme.TextMute);
                return;
            }

            TrackPreviewPlayer.Stop();
            if (MusicShuffler.ShuffleNow(musicDir, true))
            {
                LoadTracks();
                ApplyFilter();
                SetStatus("Плейлист перемешан и перенумерован.", UiTheme.Accent);
            }
            else SetStatus("Не удалось перемешать плейлист.", UiTheme.Danger);
        }

        private void DoStripNumbers()
        {
            if (MusicShuffler.IsGameRunning())
            {
                UiMessageBox.Show(this, "Закройте VTOL VR перед переименованием файлов.", "Игра запущена", false);
                return;
            }

            int willRename = 0;
            foreach (Track t in tracks) if (t.PrefixNum > 0) willRename++;
            if (willRename == 0)
            {
                SetStatus("Нумерованных файлов нет.", UiTheme.TextMute);
                return;
            }

            if (!UiMessageBox.Ask("Снять нумерацию шаффла с " + willRename + " файлов?", "Снять нумерацию")) return;

            TrackPreviewPlayer.Stop();
            int done = 0, failed = 0, busy = 0;
            foreach (Track t in tracks)
            {
                if (t.PrefixNum <= 0) continue;
                try
                {
                    string clean = Regex.Replace(Path.GetFileName(t.Path), @"^\d{1,4}_", "");
                    string target = Path.Combine(musicDir, clean);
                    // Занятое имя — не отказ файловой системы: файл остаётся с номером.
                    // Раньше такие случаи попадали в «ошибок: N», и пользователь не мог
                    // отличить занятое имя от сбоя записи. Считаем их отдельно.
                    if (File.Exists(target)) { busy++; continue; }
                    File.Move(t.Path, target);
                    done++;
                }
                catch { failed++; }
            }

            LoadTracks();
            ApplyFilter();
            SetStatus("Нумерация снята: " + done
                + (busy > 0 ? (", имя занято: " + busy + " (номер не снят)") : "")
                + (failed > 0 ? (", ошибок: " + failed) : ""),
                (busy > 0 || failed > 0) ? UiTheme.Warn : UiTheme.Accent);
        }

        private void DoDelete()
        {
            List<object> sel = list.SelectedDataList;
            if (sel.Count == 0) return;

            if (!UiMessageBox.Ask("Удалить выбранные треки (" + sel.Count + ")?\nФайлы будут удалены с диска.", "Удаление")) return;

            TrackPreviewPlayer.Stop();
            int done = 0, failed = 0;
            foreach (object o in sel)
            {
                TrackRow row = o as TrackRow;
                if (row == null) continue;
                try { File.Delete(row.Item.Path); done++; }
                catch { failed++; }
            }
            LoadTracks();
            ApplyFilter();
            SetStatus("Удалено: " + done + (failed > 0 ? (", ошибок: " + failed) : ""),
                failed > 0 ? UiTheme.Warn : UiTheme.Accent);
        }

        private void AddFilesFromDialog()
        {
            Microsoft.Win32.OpenFileDialog ofd = new Microsoft.Win32.OpenFileDialog();
            ofd.Title = "Добавить треки в RadioMusic";
            ofd.Filter = "Треки MP3 (*.mp3)|*.mp3|Все файлы (*.*)|*.*";
            ofd.Multiselect = true;
            if (Directory.Exists(musicDir)) ofd.InitialDirectory = musicDir;
            if (ofd.ShowDialog(this) == true) CopyInTracks(ofd.FileNames);
        }

        private void CopyInTracks(string[] files)
        {
            if (files == null || files.Length == 0) return;
            int added = 0, skipped = 0;
            foreach (string src in files)
            {
                try
                {
                    if (!File.Exists(src)) { skipped++; continue; }
                    // Список и шаффл читают только *.mp3 (LoadTracks, MusicShuffler):
                    // раньше диалог принимал wav/flac/ogg, файл копировался, статус
                    // рапортовал «Добавлено: 1», а в таблице трек не появлялся вовсе.
                    if (!string.Equals(Path.GetExtension(src), ".mp3", StringComparison.OrdinalIgnoreCase)) { skipped++; continue; }
                    string target = Path.Combine(musicDir, Path.GetFileName(src));
                    if (string.Equals(Path.GetFullPath(src), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase)) { skipped++; continue; }

                    int counter = 2;
                    while (File.Exists(target))
                    {
                        target = Path.Combine(musicDir,
                            Path.GetFileNameWithoutExtension(src) + " (" + counter + ")" + Path.GetExtension(src));
                        counter++;
                    }
                    File.Copy(src, target, false);
                    added++;
                }
                catch { skipped++; }
            }

            LoadTracks();
            ApplyFilter();
            SetStatus("Добавлено: " + added + (skipped > 0 ? (", пропущено: " + skipped) : ""),
                added > 0 ? UiTheme.Accent : UiTheme.Warn);
        }

        private void OnDragEnter(object sender, DragEventArgs e)
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private void OnDrop(object sender, DragEventArgs e)
        {
            string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
            CopyInTracks(files);
            e.Handled = true;
        }

        // Горячие клавиши как в WinForms-версии. Пробел в поле поиска остаётся
        // пробелом: клавиши обрабатываются, только если фокус не в поле ввода.
        private void OnKeyDown(object sender, KeyEventArgs e)
        {
            bool inSearch = txtSearch != null && txtSearch.IsKeyboardFocused;

            if (e.Key == Key.Space && !inSearch) { PlaySelected(); e.Handled = true; }
            else if (e.Key == Key.Delete && !inSearch) { DoDelete(); e.Handled = true; }
            else if (e.Key == Key.F5) { LoadTracks(); ApplyFilter(); e.Handled = true; }
            else if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control) { txtSearch.Focus(); e.Handled = true; }
            else if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control && !inSearch) { list.SelectAllRows(); e.Handled = true; }
        }
    }
}