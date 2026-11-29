using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Aura.Desktop.Services.Speech;

/// <summary>One run of a speech command: the program, its arguments, and the text for its stdin.</summary>
public sealed record SpeechCommand(string Executable, IReadOnlyList<string> Arguments, string Input);

/// <summary>
/// Speech through a command-line engine: speech-dispatcher's <c>spd-say</c>,
/// or <c>espeak-ng</c> where speech-dispatcher is not installed.
///
/// The message text goes to the program's stdin and never onto its command
/// line, so a message that starts with <c>-</c> cannot be read as a flag, and
/// other local users cannot see it in <c>ps</c>. Commands run one at a time,
/// each waiting until its text has been spoken, so messages come out in order
/// instead of over each other.
/// </summary>
public sealed class ProcessSpeechBackend : ISpeechBackend
{
    /// <summary>
    /// Pending messages beyond this are dropped, oldest first, so a busy
    /// channel cannot build a backlog that keeps talking for minutes.
    /// </summary>
    public const int MaxPending = 20;

    private readonly Func<string, float, float, SpeechCommand> _build;
    private readonly Func<SpeechCommand, CancellationToken, Task> _run;
    private readonly LinkedList<SpeechCommand> _pending = new();
    private readonly object _gate = new();
    private CancellationTokenSource _current = new();
    private bool _running;
    private bool _disposed;

    public ProcessSpeechBackend(
        Func<string, float, float, SpeechCommand> build,
        Func<SpeechCommand, CancellationToken, Task>? run = null)
    {
        _build = build;
        _run = run ?? RunProcessAsync;
    }

    /// <summary>speech-dispatcher if <c>spd-say</c> is on PATH, else espeak-ng, else null.</summary>
    public static ProcessSpeechBackend? ForLinux(Func<string, string?> findOnPath)
    {
        if (findOnPath("spd-say") is { } spd)
            return new ProcessSpeechBackend((text, rate, volume) => SpdSay(spd, text, rate, volume));
        if (findOnPath("espeak-ng") is { } espeak)
            return new ProcessSpeechBackend((text, rate, volume) => EspeakNg(espeak, text, rate, volume));
        return null;
    }

    /// <summary>
    /// <c>spd-say -e</c> reads the text from stdin; <c>-w</c> holds the process
    /// until the text has been spoken, which is what keeps the queue in order.
    /// </summary>
    public static SpeechCommand SpdSay(string exe, string text, float rate, float volume) => new(
        exe,
        new[]
        {
            "-N", "Aura",
            "-w",
            "-r", SpeechScale.SpdRate(rate).ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-i", SpeechScale.SpdVolume(volume).ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-e",
        },
        OneLine(text));

    /// <summary><c>espeak-ng --stdin</c> speaks stdin and exits when it is done.</summary>
    public static SpeechCommand EspeakNg(string exe, string text, float rate, float volume) => new(
        exe,
        new[]
        {
            "-s", SpeechScale.EspeakWordsPerMinute(rate).ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-a", SpeechScale.EspeakAmplitude(volume).ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--stdin",
        },
        OneLine(text));

    /// <summary>
    /// spd-say's pipe mode speaks each input line as its own message; a
    /// multi-line chat message should be one.
    /// </summary>
    private static string OneLine(string text) =>
        string.Join(' ', text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    public bool IsAvailable => true;

    public void Speak(string text, float rate, float volume)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var command = _build(text, rate, volume);
        lock (_gate)
        {
            if (_disposed) return;
            _pending.AddLast(command);
            while (_pending.Count > MaxPending) _pending.RemoveFirst();
            if (_running) return;
            _running = true;
        }
        _ = Task.Run(DrainAsync);
    }

    /// <summary>
    /// Clears the queue and ends the running command. espeak-ng stops at once.
    /// speech-dispatcher may finish the sentence it already has: its own cancel
    /// commands act on every client, and would silence a screen reader too.
    /// </summary>
    public void Stop()
    {
        CancellationTokenSource old;
        lock (_gate)
        {
            _pending.Clear();
            old = _current;
            _current = new CancellationTokenSource();
        }
        old.Cancel();
        old.Dispose();
    }

    public void Dispose()
    {
        lock (_gate) _disposed = true;
        Stop();
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            SpeechCommand command;
            CancellationToken token;
            lock (_gate)
            {
                if (_disposed || _pending.First is not { } first)
                {
                    _running = false;
                    return;
                }
                command = first.Value;
                _pending.RemoveFirst();
                token = _current.Token;
            }

            try
            {
                await _run(command, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Stop() ended it.
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[TTS] {command.Executable} failed: {ex.Message}");
            }
        }
    }

    private static async Task RunProcessAsync(SpeechCommand command, CancellationToken token)
    {
        var psi = new ProcessStartInfo(command.Executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            // spd-say -e echoes its input to stdout; nothing here is wanted.
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in command.Arguments) psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi);
        if (process == null) return;
        var drainOut = process.StandardOutput.ReadToEndAsync(token);
        var drainErr = process.StandardError.ReadToEndAsync(token);
        try
        {
            await process.StandardInput.WriteLineAsync(command.Input.AsMemory(), token).ConfigureAwait(false);
            process.StandardInput.Close();
            await process.WaitForExitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }
        finally
        {
            try { await Task.WhenAll(drainOut, drainErr).ConfigureAwait(false); } catch { }
        }
    }
}
