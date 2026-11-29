using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.Json;
using Aura.Desktop.Services;
using Xunit;

namespace Aura.Desktop.Tests;

/// <summary>
/// The app's files moved from reflection-based System.Text.Json to source
/// generation (so a trimmed build can read them). These check the generated
/// serializers write exactly what the reflection serializer wrote, so files
/// from earlier versions still load.
/// </summary>
public class JsonFormatTests
{
    private static readonly JsonSerializerOptions Reflection = new() { WriteIndented = true };

    private static AppSettings PopulatedSettings() => new()
    {
        RnnoiseEnabled = false,
        AecEnabled = false,
        WebrtcNsEnabled = true,
        AgcEnabled = false,
        DredDuration = 20,
        JitterBufferMs = 60,
        MasterVolume = 80,
        OpusBitrateKbps = 96,
        PresenceStatus = "dnd",
        CustomStatus = "In a meeting \"quoted\" ünïcode",
        VoiceSoundCues = false,
        AudioInputDevice = "Mic",
        AudioOutputDevice = "Speakers",
        LayoutMode = LayoutMode.VoiceFocus,
        Theme = "dusk",
        Appearance = "light",
        TransmissionMode = "vad",
        VadSensitivity = 0.25,
        LastServerHost = "example.test",
        LastServerPort = 9443,
        NotifyLevel = "all",
        NotifyKeywords = "aura, release",
        NotifyShowText = false,
        NotifyBadge = false,
        NotifyJoinLeave = true,
        TtsEnabled = true,
        TtsVolume = 0.35f,
        TtsRate = 0.7f,
        TtsSpeakChat = false,
        TtsSpeakJoinLeave = false,
        IdentityBackedUpAt = new DateTimeOffset(2026, 11, 29, 12, 30, 0, TimeSpan.FromHours(-8)),
        LocalVolumes = new() { ["U_alice"] = 0.5f, ["U_bob"] = 1.25f },
        LocallyMutedUsers = new() { "U_carol" },
        VerifiedKeys = new() { ["abcd"] = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero) },
        BlockedKeys = new() { ["ef01"] = new DateTimeOffset(2026, 6, 7, 8, 9, 10, TimeSpan.Zero) },
        KnownUserKeys = new() { ["U_alice"] = "abcd" },
        KeyChangedAt = new() { ["U_bob"] = new DateTimeOffset(2026, 3, 3, 3, 3, 3, TimeSpan.Zero) },
    };

    [Fact]
    public void Settings_match_the_reflection_serializer()
    {
        var settings = PopulatedSettings();
        var generated = JsonSerializer.Serialize(settings, AuraJsonContext.Default.AppSettings);

        Assert.Equal(JsonSerializer.Serialize(settings, Reflection), generated);
        Assert.Contains("\"AuraLayoutMode\": \"voice_focus\"", generated);

        var back = JsonSerializer.Deserialize(generated, AuraJsonContext.Default.AppSettings)!;
        Assert.Equal(generated, JsonSerializer.Serialize(back, AuraJsonContext.Default.AppSettings));
    }

    [Fact]
    public void Settings_written_by_an_earlier_version_still_load()
    {
        // As the reflection serializer wrote them, with keys out of order and
        // missing ones left at their defaults.
        const string old = """
            {
              "AuraLayoutMode": "chat_first",
              "AuraOpusBitrateKbps": 128,
              "MasterVolume": 42,
              "AuraLocalVolumes": { "U_x": 0.75 },
              "AuraIdentityBackedUpAt": "2026-11-01T10:00:00+00:00"
            }
            """;
        var s = JsonSerializer.Deserialize(old, AuraJsonContext.Default.AppSettings)!;
        Assert.Equal(LayoutMode.ChatFirst, s.LayoutMode);
        Assert.Equal(128, s.OpusBitrateKbps);
        Assert.Equal(42, s.MasterVolume);
        Assert.Equal(0.75f, s.LocalVolumes["U_x"]);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.Zero), s.IdentityBackedUpAt);
        Assert.Equal("zenith", s.Theme);
    }

    [Fact]
    public void Bookmarks_and_known_servers_match_the_reflection_serializer()
    {
        var bookmarks = new List<ServerBookmark>
        {
            new() { Name = "Home", Host = "home.example", Port = 8443 },
            new() { Name = "Work", Host = "10.0.0.5", Port = 9443 },
        };
        Assert.Equal(
            JsonSerializer.Serialize(bookmarks, Reflection),
            JsonSerializer.Serialize(bookmarks, AuraJsonContext.Default.ListServerBookmark));

        var fingerprints = new ConcurrentDictionary<string, string>();
        fingerprints["home.example:8443"] = "AB:CD";
        fingerprints["10.0.0.5:9443"] = "EF:01";
        var generated = JsonSerializer.Serialize(fingerprints, AuraJsonContext.Default.ConcurrentDictionaryStringString);
        Assert.Equal(JsonSerializer.Serialize(fingerprints, Reflection), generated);
        Assert.Equal("EF:01",
            JsonSerializer.Deserialize(generated, AuraJsonContext.Default.ConcurrentDictionaryStringString)!["10.0.0.5:9443"]);
    }
}
