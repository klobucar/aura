using System;
using System.Runtime.Versioning;
using System.Speech.Synthesis;

namespace Aura.Desktop.Services.Speech;

/// <summary>
/// Windows speech through SAPI (System.Speech), with the system's default
/// voice and output device. SAPI queues <c>SpeakAsync</c> calls itself.
///
/// System.Speech reaches SAPI over COM, which is why the project keeps
/// <c>BuiltInComInteropSupport</c> on in trimmed builds.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SapiSpeechBackend : ISpeechBackend
{
    private readonly SpeechSynthesizer? _synth;

    public SapiSpeechBackend()
    {
        try
        {
            var synth = new SpeechSynthesizer();
            synth.SetOutputToDefaultAudioDevice();
            // A Windows install with no voices (some Server and N editions)
            // constructs fine but cannot speak.
            if (synth.GetInstalledVoices().Count == 0)
            {
                synth.Dispose();
                return;
            }
            _synth = synth;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[TTS] SAPI unavailable: {ex.Message}");
        }
    }

    public bool IsAvailable => _synth != null;

    public void Speak(string text, float rate, float volume)
    {
        if (_synth == null || string.IsNullOrWhiteSpace(text)) return;
        try
        {
            _synth.Rate = SpeechScale.SapiRate(rate);
            _synth.Volume = SpeechScale.SapiVolume(volume);
            _synth.SpeakAsync(text);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[TTS] SAPI speak failed: {ex.Message}");
        }
    }

    public void Stop()
    {
        try
        {
            _synth?.SpeakAsyncCancelAll();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[TTS] SAPI stop failed: {ex.Message}");
        }
    }

    public void Dispose() => _synth?.Dispose();
}
