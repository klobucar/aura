using System.Text.Json;
using Aura.Desktop.Services;
using Aura.Desktop.Services.Speech;
using Xunit;

namespace Aura.Desktop.Tests;

public class SpeechScaleTests
{
    [Theory]
    [InlineData(0f, -10)]
    [InlineData(0.5f, 0)]
    [InlineData(1f, 10)]
    [InlineData(-3f, -10)]
    [InlineData(7f, 10)]
    public void Sapi_rate_is_centred_on_normal(float rate, int expected) =>
        Assert.Equal(expected, SpeechScale.SapiRate(rate));

    [Theory]
    [InlineData(0f, 0)]
    [InlineData(0.8f, 80)]
    [InlineData(1f, 100)]
    public void Sapi_volume_is_a_percentage(float volume, int expected) =>
        Assert.Equal(expected, SpeechScale.SapiVolume(volume));

    [Theory]
    [InlineData(0f, -100)]
    [InlineData(0.5f, 0)]
    [InlineData(1f, 100)]
    public void Spd_rate_is_centred_on_normal(float rate, int expected) =>
        Assert.Equal(expected, SpeechScale.SpdRate(rate));

    [Theory]
    [InlineData(0f, -100)]
    [InlineData(0.5f, 0)]
    [InlineData(1f, 100)]
    public void Spd_volume_spans_its_range(float volume, int expected) =>
        Assert.Equal(expected, SpeechScale.SpdVolume(volume));

    [Theory]
    [InlineData(0f, 80)]
    [InlineData(0.5f, 175)]
    [InlineData(1f, 450)]
    public void Espeak_rate_hits_min_default_and_max(float rate, int expected) =>
        Assert.Equal(expected, SpeechScale.EspeakWordsPerMinute(rate));

    [Fact]
    public void NaN_rate_falls_back_to_normal()
    {
        Assert.Equal(0, SpeechScale.SapiRate(float.NaN));
        Assert.Equal(175, SpeechScale.EspeakWordsPerMinute(float.NaN));
    }
}

public class TtsAnnouncerTests
{
    private sealed class FakeBackend : ISpeechBackend
    {
        public List<(string Text, float Rate, float Volume)> Spoken { get; } = new();
        public int Stops { get; private set; }
        public bool Disposed { get; private set; }
        public bool IsAvailable => true;
        public void Speak(string text, float rate, float volume) => Spoken.Add((text, rate, volume));
        public void Stop() => Stops++;
        public void Dispose() => Disposed = true;
    }

    /// <summary>Marks sanitized text so tests can see the formatter ran.</summary>
    private sealed class MarkingText : ITtsText
    {
        public string Sanitize(string text) => $"[{text}]";
        public string FormatJoin(string name) => $"{name} arrived";
        public string FormatLeave(string name) => $"{name} departed";
    }

    private static (TtsAnnouncer Tts, FakeBackend Backend, Func<int> Created) Make(bool enabled = true)
    {
        var backend = new FakeBackend();
        var created = 0;
        var tts = new TtsAnnouncer(() => { created++; return backend; }, new MarkingText()) { Enabled = enabled };
        return (tts, backend, () => created);
    }

    [Fact]
    public void Speaks_other_peoples_messages_in_the_viewed_channel()
    {
        var (tts, backend, _) = Make();
        tts.Rate = 0.3f;
        tts.Volume = 0.6f;
        tts.AnnounceMessage("alice", "hi there", "c1", "c1", isOwn: false);
        Assert.Equal(new[] { ("[alice says: hi there]", 0.3f, 0.6f) }, backend.Spoken);
    }

    [Fact]
    public void Ignores_own_messages_other_channels_and_empty_text()
    {
        var (tts, backend, _) = Make();
        tts.AnnounceMessage("me", "hello", "c1", "c1", isOwn: true);
        tts.AnnounceMessage("bob", "elsewhere", "c2", "c1", isOwn: false);
        tts.AnnounceMessage("bob", "nothing viewed", "c2", null, isOwn: false);
        tts.AnnounceMessage("bob", "  ", "c1", "c1", isOwn: false);
        Assert.Empty(backend.Spoken);
    }

    [Fact]
    public void Master_switch_off_speaks_nothing_and_never_starts_the_engine()
    {
        var (tts, backend, created) = Make(enabled: false);
        tts.AnnounceMessage("alice", "hi", "c1", "c1", isOwn: false);
        tts.AnnounceJoin("bob");
        tts.AnnounceLeave("bob");
        tts.Stop();
        tts.Dispose();
        Assert.Empty(backend.Spoken);
        Assert.Equal(0, created());
    }

    [Fact]
    public void Chat_toggle_only_silences_chat()
    {
        var (tts, backend, _) = Make();
        tts.SpeakChat = false;
        tts.AnnounceMessage("alice", "hi", "c1", "c1", isOwn: false);
        tts.AnnounceJoin("bob");
        Assert.Equal(new[] { "[bob arrived]" }, backend.Spoken.Select(s => s.Text));
    }

    [Fact]
    public void Join_leave_toggle_only_silences_presence()
    {
        var (tts, backend, _) = Make();
        tts.SpeakJoinLeave = false;
        tts.AnnounceJoin("bob");
        tts.AnnounceLeave("bob");
        tts.AnnounceMessage("alice", "hi", "c1", "c1", isOwn: false);
        Assert.Equal(new[] { "[alice says: hi]" }, backend.Spoken.Select(s => s.Text));
    }

    [Fact]
    public void Join_and_leave_use_the_formatter_wording()
    {
        var (tts, backend, _) = Make();
        tts.AnnounceJoin("bob");
        tts.AnnounceLeave("carol");
        Assert.Equal(new[] { "[bob arrived]", "[carol departed]" }, backend.Spoken.Select(s => s.Text));
    }

    [Fact]
    public void Test_phrase_plays_even_when_switched_off()
    {
        var (tts, backend, _) = Make(enabled: false);
        tts.SpeakTest();
        Assert.Equal(new[] { TtsAnnouncer.TestPhrase }, backend.Spoken.Select(s => s.Text));
    }

    [Fact]
    public void Stop_and_dispose_reach_the_engine_once_it_exists()
    {
        var (tts, backend, _) = Make();
        tts.AnnounceJoin("bob");
        tts.Stop();
        tts.Dispose();
        Assert.Equal(1, backend.Stops);
        Assert.True(backend.Disposed);
    }
}

public class ProcessSpeechBackendTests
{
    [Fact]
    public void Spd_say_gets_the_text_on_stdin_never_as_an_argument()
    {
        var cmd = ProcessSpeechBackend.SpdSay("/usr/bin/spd-say", "-C oops\nsecond line", 0.5f, 1f);
        Assert.Equal("/usr/bin/spd-say", cmd.Executable);
        Assert.Equal(new[] { "-N", "Aura", "-w", "-r", "0", "-i", "100", "-e" }, cmd.Arguments);
        Assert.Equal("-C oops second line", cmd.Input);
    }

    [Fact]
    public void Espeak_gets_the_text_on_stdin()
    {
        var cmd = ProcessSpeechBackend.EspeakNg("/usr/bin/espeak-ng", "--help", 1f, 0.8f);
        Assert.Equal(new[] { "-s", "450", "-a", "80", "--stdin" }, cmd.Arguments);
        Assert.Equal("--help", cmd.Input);
    }

    [Fact]
    public void Linux_prefers_speech_dispatcher_then_espeak()
    {
        static ProcessSpeechBackend? With(params string[] installed) =>
            ProcessSpeechBackend.ForLinux(name => installed.Contains(name) ? $"/usr/bin/{name}" : null);

        Assert.Null(With());
        Assert.NotNull(With("espeak-ng"));
        Assert.NotNull(With("spd-say", "espeak-ng"));
    }

    [Fact]
    public void No_engine_on_path_means_unavailable()
    {
        if (OperatingSystem.IsWindows()) return; // SAPI does not come from PATH.
        using var backend = SpeechBackend.Create(_ => null);
        Assert.False(backend.IsAvailable);
    }

    [Fact]
    public async Task Real_processes_receive_the_text_on_stdin_in_order()
    {
        if (OperatingSystem.IsWindows()) return;
        var file = Path.Combine(Path.GetTempPath(), $"aura-tts-{Guid.NewGuid():N}.txt");
        try
        {
            using var backend = new ProcessSpeechBackend((text, _, _) =>
                new SpeechCommand("/bin/sh", new[] { "-c", "cat >> \"$0\"", file }, text));
            backend.Speak("-n first", 0.5f, 1f);
            backend.Speak("second line", 0.5f, 1f);

            for (var i = 0; i < 300 && !(File.Exists(file) && File.ReadAllText(file).Contains("line")); i++)
                await Task.Delay(10);
            Assert.Equal("-n first\nsecond line\n", File.ReadAllText(file));
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>A runner whose commands finish only when the test says so.</summary>
    private sealed class GatedRunner
    {
        private readonly object _lock = new();
        public List<string> Started { get; } = new();
        public List<string> Cancelled { get; } = new();
        private readonly Dictionary<string, TaskCompletionSource> _gates = new();

        public async Task Run(SpeechCommand cmd, CancellationToken token)
        {
            TaskCompletionSource gate;
            lock (_lock)
            {
                Started.Add(cmd.Input);
                gate = _gates[cmd.Input] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            using var reg = token.Register(() =>
            {
                lock (_lock) Cancelled.Add(cmd.Input);
                gate.TrySetCanceled();
            });
            await gate.Task;
        }

        public void Finish(string input)
        {
            lock (_lock) _gates[input].TrySetResult();
        }

        public async Task WaitForStarted(int count)
        {
            for (var i = 0; i < 200; i++)
            {
                lock (_lock) if (Started.Count >= count) return;
                await Task.Delay(10);
            }
            throw new TimeoutException($"expected {count} started, saw {Started.Count}");
        }
    }

    private static ProcessSpeechBackend Make(GatedRunner runner) =>
        new((text, _, _) => new SpeechCommand("say", Array.Empty<string>(), text), runner.Run);

    [Fact]
    public async Task Runs_one_command_at_a_time_in_order()
    {
        var runner = new GatedRunner();
        using var backend = Make(runner);
        backend.Speak("one", 0.5f, 1f);
        backend.Speak("two", 0.5f, 1f);
        backend.Speak("three", 0.5f, 1f);

        await runner.WaitForStarted(1);
        await Task.Delay(50);
        Assert.Equal(new[] { "one" }, runner.Started);

        runner.Finish("one");
        await runner.WaitForStarted(2);
        runner.Finish("two");
        await runner.WaitForStarted(3);
        Assert.Equal(new[] { "one", "two", "three" }, runner.Started);
    }

    [Fact]
    public async Task Stop_cancels_the_running_command_and_drops_the_queue()
    {
        var runner = new GatedRunner();
        using var backend = Make(runner);
        backend.Speak("one", 0.5f, 1f);
        backend.Speak("two", 0.5f, 1f);
        await runner.WaitForStarted(1);

        backend.Stop();
        await Task.Delay(50);
        Assert.Equal(new[] { "one" }, runner.Cancelled);
        Assert.Equal(new[] { "one" }, runner.Started);

        // Still usable afterwards.
        backend.Speak("three", 0.5f, 1f);
        await runner.WaitForStarted(2);
        Assert.Equal("three", runner.Started[1]);
    }

    [Fact]
    public async Task A_long_backlog_keeps_only_the_newest()
    {
        var runner = new GatedRunner();
        using var backend = Make(runner);
        backend.Speak("first", 0.5f, 1f);
        await runner.WaitForStarted(1);

        for (var i = 0; i < ProcessSpeechBackend.MaxPending + 5; i++) backend.Speak($"m{i}", 0.5f, 1f);

        runner.Finish("first");
        await runner.WaitForStarted(2);
        Assert.Equal("m5", runner.Started[1]);
    }
}

public class TtsSettingsTests
{
    [Fact]
    public void Uses_the_macOS_keys_and_defaults()
    {
        var json = JsonSerializer.Serialize(new AppSettings(), AuraJsonContext.Default.AppSettings);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.False(root.GetProperty("AuraTtsEnabled").GetBoolean());
        Assert.Equal(0.8f, root.GetProperty("AuraTtsVolume").GetSingle());
        Assert.Equal(0.5f, root.GetProperty("AuraTtsRate").GetSingle());
        Assert.True(root.GetProperty("AuraTtsSpeakChat").GetBoolean());
        Assert.True(root.GetProperty("AuraTtsSpeakJoinLeave").GetBoolean());
    }

    [Fact]
    public void Core_formatter_speaks_links_by_name()
    {
        NativeLibraryLoader.Initialize();
        var text = new CoreTtsText();
        Assert.Equal("see YouTube link", text.Sanitize("see https://youtube.com/watch?v=1"));
        Assert.Equal("bob joined the channel", text.FormatJoin("bob"));
    }
}
