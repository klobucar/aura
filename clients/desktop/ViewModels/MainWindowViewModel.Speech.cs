using System;
using Aura.Desktop.Services.Speech;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Aura.Desktop.ViewModels;

/// <summary>Text-to-speech: settings and the announcer they drive.</summary>
public partial class MainWindowViewModel
{
    private readonly TtsAnnouncer _tts = new(() => SpeechBackend.Create(), new CoreTtsText());

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTtsUnavailable))]
    private bool _ttsEnabled;

    [ObservableProperty] private bool _ttsSpeakChat = true;
    [ObservableProperty] private bool _ttsSpeakJoinLeave = true;

    /// <summary>Slider position, 0–100. Stored as 0…1 like macOS.</summary>
    [ObservableProperty] private int _ttsRate = 50;

    /// <summary>Slider position, 0–100. Stored as 0…1 like macOS.</summary>
    [ObservableProperty] private int _ttsVolume = 80;

    /// <summary>
    /// Shown under the switch once it is on and no engine was found. Checking
    /// creates the engine, so this is only asked while TTS is on.
    /// </summary>
    public bool ShowTtsUnavailable => TtsEnabled && !_tts.IsAvailable;

    public string TtsUnavailableText => OperatingSystem.IsLinux()
        ? "No speech engine found. Install speech-dispatcher or espeak-ng."
        : "Text-to-speech isn't available on this system.";

    partial void OnTtsEnabledChanged(bool value)
    {
        _tts.Enabled = value;
        if (!value) _tts.Stop();
        SaveSettings();
    }

    partial void OnTtsSpeakChatChanged(bool value)
    {
        _tts.SpeakChat = value;
        SaveSettings();
    }

    partial void OnTtsSpeakJoinLeaveChanged(bool value)
    {
        _tts.SpeakJoinLeave = value;
        SaveSettings();
    }

    partial void OnTtsRateChanged(int value)
    {
        _tts.Rate = Math.Clamp(value, 0, 100) / 100f;
        SaveSettings();
    }

    partial void OnTtsVolumeChanged(int value)
    {
        _tts.Volume = Math.Clamp(value, 0, 100) / 100f;
        SaveSettings();
    }

    [RelayCommand]
    private void TestTts() => _tts.SpeakTest();

    private void LoadTtsSettings(Services.AppSettings s)
    {
        TtsEnabled = s.TtsEnabled;
        TtsSpeakChat = s.TtsSpeakChat;
        TtsSpeakJoinLeave = s.TtsSpeakJoinLeave;
        TtsRate = ToSlider(s.TtsRate);
        TtsVolume = ToSlider(s.TtsVolume);
    }

    private void SaveTtsSettings(Services.AppSettings s)
    {
        s.TtsEnabled = TtsEnabled;
        s.TtsSpeakChat = TtsSpeakChat;
        s.TtsSpeakJoinLeave = TtsSpeakJoinLeave;
        s.TtsRate = TtsRate / 100f;
        s.TtsVolume = TtsVolume / 100f;
    }

    private static int ToSlider(float value) =>
        float.IsNaN(value) ? 50 : (int)Math.Round(Math.Clamp(value, 0f, 1f) * 100f);
}
