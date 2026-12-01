using System;
using System.Collections.Generic;
using System.Globalization;
using System.Speech.Synthesis;
using System.Threading;

// =========================================================================
// === ГОЛОСОВОЙ ДИКТОР РАЗБОРА =============================================
// Озвучивает краткую сводку вылета через встроенный синтезатор речи Windows
// (System.Speech). Работает в фоне, не блокирует интерфейс.
// =========================================================================
public static class DebriefSpeaker
{
    private static volatile bool speaking = false;

    public static bool IsSpeaking() { return speaking; }

    public static void SpeakAsync(string text)
    {
        if (string.IsNullOrEmpty(text) || speaking) return;
        speaking = true;
        ThreadPool.QueueUserWorkItem(delegate
        {
            try
            {
                using (SpeechSynthesizer synth = new SpeechSynthesizer())
                {
                    synth.SetOutputToDefaultAudioDevice();
                    // Предпочитаем русский голос, если он установлен в системе.
                    try
                    {
                        foreach (InstalledVoice v in synth.GetInstalledVoices())
                        {
                            if (v == null || v.VoiceInfo == null || v.VoiceInfo.Culture == null) continue;
                            if (v.VoiceInfo.Culture.TwoLetterISOLanguageName.Equals("ru", StringComparison.OrdinalIgnoreCase))
                            {
                                synth.SelectVoice(v.VoiceInfo.Name);
                                break;
                            }
                        }
                    }
                    catch { }
                    synth.Rate = 0;
                    synth.Volume = 100;
                    synth.Speak(text);
                }
            }
            catch { }
            finally { speaking = false; }
        });
    }
}