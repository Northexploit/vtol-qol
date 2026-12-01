using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace VtolQol.Ui
{
    // =====================================================================
    // === ОКНО «ОПЦИИ» (порт SettingsDialogForm) ===========================
    // =====================================================================
    // Поведение сохранено 1:1: флаги читаются из settings.ini при открытии,
    // запись настроек выполняет вызывающий код после закрытия окна (так было
    // и раньше — MainForm перечитывал флаги в FormClosed). Палитра применяется
    // сразу, из самого селектора.
    public partial class SettingsWindow : ChromeWindow
    {
        public SettingsWindow()
        {
            InitializeComponent();

            // Обработчики — как в WinForms-версии (там это Click на GlowButton).
            btnClose.Click += delegate { Close(); };
            btnBackup.Click += delegate { OpenVault(); };
            btnClose.AccentColor = UiTheme.Accent;
            btnBackup.AccentColor = UiTheme.Warn;

            chkShuffle.IsChecked = SettingsManager.GetBool("Shuffle", true);
            chkLoudNorm.IsChecked = SettingsManager.GetBool("LoudNorm", true);
            chkDiscord.IsChecked = SettingsManager.GetBool("Discord", true);
            chkDucking.IsChecked = SettingsManager.GetBool("Ducking", true);
            chkAudioSwitch.IsChecked = SettingsManager.GetBool("AudioSwitch", true);
            chkDiagnostics.IsChecked = SettingsManager.GetBool("DiagnosticsEnabled", false);
            chkKillSound.IsChecked = SettingsManager.GetBool("KillSoundEnabled", true);

            // Неизвестное значение «Palette» в settings.ini (опечатка, ключ из старой
            // версии) применялось как «Холодное стекло»: цвета холодные, а в списке
            // не подсвечен ни один пункт. UiTheme.ApplyPalette уже сам приводит такой
            // ключ к cold (и пишет в лог), но файл настроек лечим и здесь: иначе
            // мусорный ключ остаётся в settings.ini и переживает перезапуск.
            string storedPalette = SettingsManager.Get("Palette", "");
            if (!string.IsNullOrEmpty(storedPalette) && Array.IndexOf(UiTheme.PaletteKeys, storedPalette) < 0)
            {
                SettingsManager.Set("Palette", UiTheme.Palette);
                SettingsManager.Save();
                AppLogger.Log("SETTINGS", "Неизвестная палитра «" + storedPalette + "» в settings.ini приведена к " + UiTheme.Palette);
            }

            // Esc — как «Готово»: главное окно читает флаги после закрытия, поэтому
            // закрытие любым способом сохраняет выбор (раньше окно закрывалось
            // только кнопкой или крестиком — Esc в диалоге не работал вообще).
            PreviewKeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Escape) { e.Handled = true; Close(); }
            };
        }

        // Публичные свойства вместо полей CheckBox: вызывающая сторона в
        // MainForm читает их так же, как раньше (dlg.ChkShuffle.Checked).
        public ThemeCheck ChkShuffle { get { return chkShuffle; } }
        public ThemeCheck ChkLoudNorm { get { return chkLoudNorm; } }
        public ThemeCheck ChkDiscord { get { return chkDiscord; } }
        public ThemeCheck ChkDucking { get { return chkDucking; } }
        public ThemeCheck ChkAudioSwitch { get { return chkAudioSwitch; } }
        public ThemeCheck ChkDiagnostics { get { return chkDiagnostics; } }
        public ThemeCheck ChkKillSound { get { return chkKillSound; } }

        // Окно бэкапа сохранений — тоже WPF (SaveVaultWindow). Открывается
        // немодально, как и раньше: оно не блокирует «Опции».
        private SaveVaultWindow openVault;

        private void OpenVault()
        {
            if (openVault != null)
            {
                openVault.Activate();
                return;
            }
            openVault = new SaveVaultWindow();
            // «Опции» открыты модально (ShowDialog), а окно бэкапа немодальное.
            // Без Owner оно могло оказаться под модальным диалогом, и казалось,
            // что кнопка «Бэкап сохранений» ничего не делает.
            openVault.Owner = this;
            openVault.Closed += delegate { openVault = null; };
            openVault.Show();
        }
    }
}