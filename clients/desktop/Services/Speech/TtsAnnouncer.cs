using System;
using uniffi.aura_core;

namespace Aura.Desktop.Services.Speech;

/// <summary>
/// Spoken wording. The production one is aura-core's <c>TtsFormatter</c>, the
/// same code the macOS client uses, so links and join/leave lines sound the
/// same on every platform.
/// </summary>
public interface ITtsText
{
    string Sanitize(string text);
    string FormatJoin(string name);
    string FormatLeave(string name);
}

/// <summary>
/// aura-core's formatter, or plain text if the native library will not load.
/// Created on first use: the view model owning this is built before
/// <c>NativeLibraryLoader.Initialize()</c> has run.
/// </summary>
public sealed class CoreTtsText : ITtsText
{
    private readonly Lazy<TtsFormatter?> _formatter = new(() =>
    {
        try
        {
            return new TtsFormatter();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[TTS] aura-core formatter unavailable: {ex.Message}");
            return null;
        }
    });

    public string Sanitize(string text) => _formatter.Value?.Sanitize(text) ?? text;
    public string FormatJoin(string name) => _formatter.Value?.FormatJoin(name) ?? $"{name} joined the channel";
    public string FormatLeave(string name) => _formatter.Value?.FormatLeave(name) ?? $"{name} left the channel";
}

/// <summary>
/// Decides what gets read aloud and hands it to the speech engine. A port of
/// the macOS <c>TtsManager</c>: other people's chat in the channel you are
/// viewing, read as "name says: text", and joins and leaves there. It speaks
/// whether or not the window has focus, as on macOS.
///
/// The engine is created on first use, so nothing starts SAPI or looks for
/// speech-dispatcher until someone turns text-to-speech on.
/// </summary>
public sealed class TtsAnnouncer : IDisposable
{
    public const string TestPhrase = "Text-to-speech is on.";

    private readonly Lazy<ISpeechBackend> _backend;
    private readonly ITtsText _text;

    public TtsAnnouncer(Func<ISpeechBackend> createBackend, ITtsText text)
    {
        _backend = new Lazy<ISpeechBackend>(createBackend);
        _text = text;
    }

    public bool Enabled { get; set; }
    public bool SpeakChat { get; set; } = true;
    public bool SpeakJoinLeave { get; set; } = true;

    /// <summary>0…1, 0.5 normal. Same scale as macOS.</summary>
    public float Rate { get; set; } = 0.5f;

    /// <summary>0…1.</summary>
    public float Volume { get; set; } = 0.8f;

    public bool IsAvailable => _backend.Value.IsAvailable;

    /// <summary>A chat message arrived. Spoken if it is someone else's, in the channel being viewed.</summary>
    public void AnnounceMessage(string sender, string content, string channelId, string? viewedChannelId, bool isOwn)
    {
        if (!Enabled || !SpeakChat || isOwn) return;
        if (channelId != viewedChannelId || string.IsNullOrWhiteSpace(content)) return;
        Speak($"{sender} says: {content}");
    }

    /// <summary>Someone joined the channel being viewed.</summary>
    public void AnnounceJoin(string name)
    {
        if (!Enabled || !SpeakJoinLeave) return;
        Speak(_text.FormatJoin(name));
    }

    /// <summary>Someone left the channel being viewed.</summary>
    public void AnnounceLeave(string name)
    {
        if (!Enabled || !SpeakJoinLeave) return;
        Speak(_text.FormatLeave(name));
    }

    /// <summary>The settings Test button. Speaks even while text-to-speech is off.</summary>
    public void SpeakTest() => _backend.Value.Speak(TestPhrase, Rate, Volume);

    /// <summary>Drop anything queued, such as the backlog of a channel just left.</summary>
    public void Stop()
    {
        if (_backend.IsValueCreated) _backend.Value.Stop();
    }

    public void Dispose()
    {
        if (_backend.IsValueCreated) _backend.Value.Dispose();
    }

    private void Speak(string text) => _backend.Value.Speak(_text.Sanitize(text), Rate, Volume);
}
