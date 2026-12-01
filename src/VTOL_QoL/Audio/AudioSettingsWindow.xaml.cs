using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Input;

namespace VtolQol.Ui
{
    // =====================================================================
    // === ОКНО «АУДИО-УСТРОЙСТВА VR» (порт AudioSettingsForm) ==============
    // =====================================================================
    // Логика перенесена без изменений: список устройств из AudioInterop,
    // «(не переключать)» первым пунктом, выбор сохраняется по ИД устройства
    // (имя может меняться, ИД — нет), автоопределение VR ищет шлем по имени.
    public partial class AudioSettingsWindow : ChromeWindow
    {
        private List<AudioDeviceInfo> playbackDevices = new List<AudioDeviceInfo>();
        private List<AudioDeviceInfo> captureDevices = new List<AudioDeviceInfo>();

        // ИД устройств из settings.ini и признак «сейчас его в системе нет»,
        // плюс отметки «пользователь сам трогал список». Нужны, чтобы «Сохранить»
        // не стирал устройство, которого в этот момент нет в системе.
        private string savedPlaybackId = "";
        private string savedCaptureId = "";
        private bool savedPlaybackMissing;
        private bool savedCaptureMissing;
        private bool pbTouched;
        private bool cpTouched;

        public AudioSettingsWindow()
        {
            InitializeComponent();

            btnAuto.AccentColor = UiTheme.Cyan;
            btnSave.AccentColor = UiTheme.Accent;
            btnCancel.AccentColor = UiTheme.TextDim;

            btnAuto.Click += delegate { AutoDetect(); };
            btnSave.Click += delegate { SaveAndClose(); };
            btnCancel.Click += delegate { Close(); };

            // SetItems выбор выставляет напрямую, событие при этом не поднимается
            // (см. AGENTS §14.5 п.5), поэтому SelectionChanged здесь — именно
            // действие пользователя: по нему и решаем, можно ли обнулить ИД.
            cmbPlayback.SelectionChanged += delegate { pbTouched = true; };
            cmbCapture.SelectionChanged += delegate { cpTouched = true; };

            // Esc работает как «Отмена»: окно закрывается без записи настроек.
            PreviewKeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Escape) { e.Handled = true; Close(); }
            };

            chkRestore.IsChecked = SettingsManager.GetBool("RestoreAudioAfterExit", true);

            LoadDevices();
        }

        private void LoadDevices()
        {
            playbackDevices = AudioInterop.GetDevices(EDataFlow.eRender);
            captureDevices = AudioInterop.GetDevices(EDataFlow.eCapture);

            List<string> pb = new List<string>();
            pb.Add("(не переключать)");
            foreach (AudioDeviceInfo d in playbackDevices) pb.Add(d.Name);

            List<string> cp = new List<string>();
            cp.Add("(не переключать)");
            foreach (AudioDeviceInfo d in captureDevices) cp.Add(d.Name);

            string savedPlayback = SettingsManager.Get("VrPlaybackId", "");
            string savedCapture = SettingsManager.Get("VrCaptureId", "");
            savedPlaybackId = savedPlayback == null ? "" : savedPlayback;
            savedCaptureId = savedCapture == null ? "" : savedCapture;

            int pbIndex = 0, cpIndex = 0;
            bool pbFound = false, cpFound = false;
            for (int i = 0; i < playbackDevices.Count; i++)
                if (savedPlaybackId.Length > 0 && playbackDevices[i].Id == savedPlaybackId) { pbIndex = i + 1; pbFound = true; }
            for (int i = 0; i < captureDevices.Count; i++)
                if (savedCaptureId.Length > 0 && captureDevices[i].Id == savedCaptureId) { cpIndex = i + 1; cpFound = true; }

            // Пустой ИД раньше сравнивался с ИД устройств: устройство с пустым ИД
            // «находилось» и подставлялось первым. Теперь сравнение только при
            // непустом сохранённом ИД.
            savedPlaybackMissing = savedPlaybackId.Length > 0 && !pbFound;
            savedCaptureMissing = savedCaptureId.Length > 0 && !cpFound;

            cmbPlayback.SetItems(pb, pbIndex);
            cmbCapture.SetItems(cp, cpIndex);

            UpdateHint();
        }

        // Подсказка в нижней карточке раньше была неизменной и молчала о двух
        // важных случаях: сохранённого устройства нет в системе и устройств нет
        // вообще. Текст меняем в том же TextBlock — высота карточки не растёт,
        // вёрстка фиксированного окна не ломается.
        private void UpdateHint()
        {
            if (savedPlaybackMissing || savedCaptureMissing)
            {
                lblHint.Text = "Сохранённое устройство сейчас не найдено в системе — выбор останется в settings.ini, пока вы не выберете другое.";
                lblHint.Foreground = UiTheme.WarnBrush;
                return;
            }
            if (playbackDevices.Count == 0 && captureDevices.Count == 0)
            {
                lblHint.Text = "Устройств не найдено. Наденьте шлем и запустите VTOL VR: устройства VR появляются в системе только после старта игры.";
                lblHint.Foreground = UiTheme.WarnBrush;
                return;
            }
            lblHint.Text = "Если списки пусты — наденьте шлем и запустите VTOL VR: устройства VR появляются в системе только после старта игры.";
            lblHint.Foreground = UiTheme.TextMuteBrush;
        }

        private void AutoDetect()
        {
            AudioDeviceInfo? pb = AudioInterop.AutoDetectVr(playbackDevices);
            AudioDeviceInfo? cp = AudioInterop.AutoDetectVr(captureDevices);
            if (pb.HasValue)
            {
                for (int i = 0; i < playbackDevices.Count; i++)
                    if (playbackDevices[i].Id == pb.Value.Id) cmbPlayback.SelectedIndex = i + 1;
            }
            if (cp.HasValue)
            {
                for (int i = 0; i < captureDevices.Count; i++)
                    if (captureDevices[i].Id == cp.Value.Id) cmbCapture.SelectedIndex = i + 1;
            }
            if (!pb.HasValue && !cp.HasValue)
                UiMessageBox.Show(this, "VR-устройства не найдены автоматически. Выберите вручную из списка.", "Внимание", false);
        }

        private void SaveAndClose()
        {
            int pbSel = cmbPlayback.SelectedIndex;
            int cpSel = cmbCapture.SelectedIndex;
            // Два разных случая: «пользователь выбрал (не переключать)» — ИД
            // действительно очищаем; «сохранённого устройства сейчас нет в
            // системе» (шлем выключен) — прежний ИД сохраняем. Раньше эти случаи
            // не различались, и «Сохранить» без правок стирал настройку.
            string pbId = (pbSel > 0 && pbSel <= playbackDevices.Count)
                ? playbackDevices[pbSel - 1].Id
                : (pbTouched ? "" : savedPlaybackId);
            string cpId = (cpSel > 0 && cpSel <= captureDevices.Count)
                ? captureDevices[cpSel - 1].Id
                : (cpTouched ? "" : savedCaptureId);
            SettingsManager.Set("VrPlaybackId", pbId);
            SettingsManager.Set("VrCaptureId", cpId);
            SettingsManager.SetBool("RestoreAudioAfterExit", chkRestore.IsChecked == true);
            SettingsManager.Save();
            Close();
        }
    }
}