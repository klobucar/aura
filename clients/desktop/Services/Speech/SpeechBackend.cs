using System;

namespace Aura.Desktop.Services.Speech;

/// <summary>
/// A platform text-to-speech engine. Implementations queue: a second
/// <see cref="Speak"/> waits for the first to finish rather than talking over it.
/// </summary>
public interface ISpeechBackend : IDisposable
{
    /// <summary>False when this machine has no usable speech engine.</summary>
    bool IsAvailable { get; }

    /// <summary>Queue <paramref name="text"/>. Never blocks the caller.</summary>
    /// <param name="rate">0…1, where 0.5 is the engine's normal speed (the macOS scale).</param>
    /// <param name="volume">0…1, where 1 is the engine's full volume.</param>
    void Speak(string text, float rate, float volume);

    /// <summary>Drop everything queued and cut off what is playing, where the engine allows it.</summary>
    void Stop();
}

/// <summary>Used when no engine is installed. Speaks nothing.</summary>
public sealed class NullSpeechBackend : ISpeechBackend
{
    public bool IsAvailable => false;
    public void Speak(string text, float rate, float volume) { }
    public void Stop() { }
    public void Dispose() { }
}

public static class SpeechBackend
{
    /// <summary>
    /// The engine for this platform: SAPI on Windows; speech-dispatcher, then
    /// espeak-ng, on Linux. Anything else, or a missing engine, gets
    /// <see cref="NullSpeechBackend"/>.
    /// </summary>
    public static ISpeechBackend Create(Func<string, string?>? findOnPath = null)
    {
        findOnPath ??= DesktopNotifier.FindOnPath;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var sapi = new SapiSpeechBackend();
                if (sapi.IsAvailable) return sapi;
                sapi.Dispose();
            }
            else if (OperatingSystem.IsLinux())
            {
                if (ProcessSpeechBackend.ForLinux(findOnPath) is { } linux) return linux;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[TTS] No speech engine: {ex.Message}");
        }
        return new NullSpeechBackend();
    }
}

/// <summary>
/// Converts the 0…1 rate and volume that the settings store (the macOS
/// <c>AVSpeechUtterance</c> scale, where rate 0.5 is normal speed) into each
/// engine's own units.
/// </summary>
public static class SpeechScale
{
    /// <summary>SAPI <c>Rate</c>: −10…10, where 0 is normal.</summary>
    public static int SapiRate(float rate) =>
        (int)Math.Round(Math.Clamp((Clamp01(rate) - 0.5f) * 20f, -10f, 10f));

    /// <summary>SAPI <c>Volume</c>: 0…100.</summary>
    public static int SapiVolume(float volume) => (int)Math.Round(Clamp01(volume) * 100f);

    /// <summary>spd-say <c>-r</c>: −100…100, where 0 is normal.</summary>
    public static int SpdRate(float rate) => (int)Math.Round((Clamp01(rate) - 0.5f) * 200f);

    /// <summary>spd-say <c>-i</c>: −100…100, where 100 is loudest.</summary>
    public static int SpdVolume(float volume) => (int)Math.Round(Clamp01(volume) * 200f - 100f);

    /// <summary>
    /// espeak-ng <c>-s</c> in words per minute: 80 (its minimum) at 0, 175 (its
    /// default) at 0.5 and 450 (its maximum) at 1.
    /// </summary>
    public static int EspeakWordsPerMinute(float rate)
    {
        var r = Clamp01(rate);
        return (int)Math.Round(r <= 0.5f
            ? 80f + r / 0.5f * (175f - 80f)
            : 175f + (r - 0.5f) / 0.5f * (450f - 175f));
    }

    /// <summary>espeak-ng <c>-a</c>: 0…200, where 100 is its default. Full volume maps to the default.</summary>
    public static int EspeakAmplitude(float volume) => (int)Math.Round(Clamp01(volume) * 100f);

    private static float Clamp01(float value) => float.IsNaN(value) ? 0.5f : Math.Clamp(value, 0f, 1f);
}
