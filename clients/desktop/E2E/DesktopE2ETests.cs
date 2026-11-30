using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using Aura.Desktop.Services;
using Aura.V1Alpha1;
using Xunit;

namespace Aura.Desktop.E2E;

public sealed class DesktopE2ETests
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    private static async Task<T> WaitForAsync<T>(
        TaskCompletionSource<T> tcs,
        string description,
        TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? DefaultTimeout);
        try
        {
            return await tcs.Task.WaitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException($"Timed out after {(timeout ?? DefaultTimeout).TotalSeconds:0.#}s waiting for: {description}");
        }
    }

    private static async Task PollUntilAsync(
        Func<bool> condition,
        string description,
        TimeSpan? timeout = null,
        int intervalMs = 25)
    {
        var deadline = DateTime.UtcNow + (timeout ?? DefaultTimeout);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(intervalMs);
        }
        Assert.True(condition(), $"Timed out waiting for: {description}");
    }

    private static Task WaitForSharedEpochAsync(AuraNetworkClient a, AuraNetworkClient b, string channelId) =>
        PollUntilAsync(() =>
        {
            var ea = a.CurrentTextEpoch(channelId);
            var eb = b.CurrentTextEpoch(channelId);
            return ea is >= 1 && ea == eb;
        }, $"both clients on the same MLS epoch >= 1 in {channelId}");

    private static short[] GenerateSineWaveFrame(int sampleCount = 960, double frequencyHz = 440.0, int sampleRate = 48000)
    {
        var pcm = new short[sampleCount];
        for (int i = 0; i < sampleCount; i++)
        {
            pcm[i] = (short)(Math.Sin(2.0 * Math.PI * frequencyHz * i / sampleRate) * 12000);
        }
        return pcm;
    }

    [Fact]
    public async Task Connect_And_Authenticate_Admin_And_RegularUser()
    {
        await using var fixture = new AuraServerFixture();
        await fixture.InitializeAsync();

        var snapshotTcs = new TaskCompletionSource<ServerState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (admin, _, _) = await fixture.ConnectClientAsync(
            fixture.AdminIdentity,
            configure: c => c.OnServerSnapshot += state => snapshotTcs.TrySetResult(state));
        await using var _a = admin;

        Assert.True(admin.IsAdmin);
        Assert.True(admin.UserId > 0);
        Assert.False(string.IsNullOrWhiteSpace(admin.UserUuid));

        var (alice, aliceId, _) = await fixture.CreateAndConnectUserAsync("Alice");
        await using var _b = alice;
        using var __b = aliceId;

        Assert.False(alice.IsAdmin);
        Assert.True(alice.UserId > 0);
        Assert.NotEqual(admin.UserId, alice.UserId);
        Assert.NotEqual(admin.UserUuid, alice.UserUuid);

        var snapshot = await WaitForAsync(snapshotTcs, "initial ServerSnapshot for admin");
        Assert.NotEmpty(snapshot.Channels);
    }

    [Fact]
    public async Task Channel_Crud_Lifecycle()
    {
        await using var fixture = new AuraServerFixture();
        await fixture.InitializeAsync();

        var createdTcs = new TaskCompletionSource<ChannelInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var updatedTcs = new TaskCompletionSource<ChannelInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deletedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        var (admin, _, _) = await fixture.ConnectClientAsync(fixture.AdminIdentity);
        await using var _a = admin;

        admin.OnServerSnapshot += state =>
        {
            var created = state.Channels.FirstOrDefault(c => c.Name == "e2e-room");
            if (created != null) createdTcs.TrySetResult(created);

            var updated = state.Channels.FirstOrDefault(c => c.Name == "e2e-room-renamed");
            if (updated != null) updatedTcs.TrySetResult(updated);
        };
        var goneFromSnapshotTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? deletingId = null;
        admin.OnServerSnapshot += state =>
        {
            if (deletingId != null && state.Channels.All(c => c.ChannelId != deletingId))
                goneFromSnapshotTcs.TrySetResult(true);
        };
        admin.OnChannelDeleted += removal => deletedTcs.TrySetResult(removal.ChannelId);

        await admin.CreateChannelAsync("e2e-room", "initial comment", "🔊");
        var ch = await WaitForAsync(createdTcs, "channel creation in ServerSnapshot");
        Assert.Equal("initial comment", ch.Comment);

        await admin.UpdateChannelAsync(ch.ChannelId, "e2e-room-renamed", "updated comment", "💬");
        var renamed = await WaitForAsync(updatedTcs, "channel update in ServerSnapshot");
        Assert.Equal(ch.ChannelId, renamed.ChannelId);
        Assert.Equal("updated comment", renamed.Comment);

        // The server sends ChannelDeleted only to the channel's occupants, so
        // the admin joins first; everyone else just gets a new snapshot.
        await admin.JoinChannelAsync(ch.ChannelId);
        await PollUntilAsync(() => admin.CurrentTextEpoch(ch.ChannelId) is not null,
            "admin's text group in the channel");

        deletingId = ch.ChannelId;
        await admin.DeleteChannelAsync(ch.ChannelId);
        var deletedId = await WaitForAsync(deletedTcs, "OnChannelDeleted");
        Assert.Equal(ch.ChannelId, deletedId);
        Assert.True(await WaitForAsync(goneFromSnapshotTcs, "channel gone from ServerSnapshot"));
    }

    [Fact]
    public async Task TwoClients_MlsText_RoundTrip()
    {
        await using var fixture = new AuraServerFixture();
        await fixture.InitializeAsync();

        var roomTcs = new TaskCompletionSource<ChannelInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var aliceReceivedTcs = new TaskCompletionSource<(string ChannelId, string Content)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bobReceivedTcs = new TaskCompletionSource<(string ChannelId, string Content)>(TaskCreationOptions.RunContinuationsAsynchronously);

        var (alice, _, _) = await fixture.ConnectClientAsync(fixture.AdminIdentity);
        await using var _a = alice;
        alice.OnServerSnapshot += state =>
        {
            var ch = state.Channels.FirstOrDefault(c => c.Name == "e2e-text");
            if (ch != null) roomTcs.TrySetResult(ch);
        };
        alice.OnTextMessage += (_, _, channelId, content, _) =>
        {
            if (content == "reply from bob")
                aliceReceivedTcs.TrySetResult((channelId, content));
        };

        await alice.CreateChannelAsync("e2e-text", "text test", null);
        var channel = await WaitForAsync(roomTcs, "e2e-text channel");
        await alice.JoinChannelAsync(channel.ChannelId);

        var (bob, bobId, _) = await fixture.CreateAndConnectUserAsync("Bob");
        await using var _b = bob;
        using var __b = bobId;
        bob.OnTextMessage += (_, _, channelId, content, _) =>
        {
            if (content == "hello from alice")
                bobReceivedTcs.TrySetResult((channelId, content));
        };

        await bob.JoinChannelAsync(channel.ChannelId);

        // JoinChannelAsync only sends the request; wait until the commit adding
        // Bob has landed on both sides so neither encrypts under a stale epoch.
        await WaitForSharedEpochAsync(alice, bob, channel.ChannelId);

        await alice.SendTextMessageAsync(channel.ChannelId, "hello from alice", Guid.NewGuid().ToString("N"));
        var msgToBob = await WaitForAsync(bobReceivedTcs, "Bob receiving Alice's MLS text message");
        Assert.Equal(channel.ChannelId, msgToBob.ChannelId);
        Assert.Equal("hello from alice", msgToBob.Content);

        await bob.SendTextMessageAsync(channel.ChannelId, "reply from bob", Guid.NewGuid().ToString("N"));
        var msgToAlice = await WaitForAsync(aliceReceivedTcs, "Alice receiving Bob's MLS text reply");
        Assert.Equal(channel.ChannelId, msgToAlice.ChannelId);
        Assert.Equal("reply from bob", msgToAlice.Content);
    }

    [Fact]
    public async Task TwoClients_MlsVoice_SyntheticPcm_RoundTrip()
    {
        await using var fixture = new AuraServerFixture();
        await fixture.InitializeAsync();

        var roomTcs = new TaskCompletionSource<ChannelInfo>(TaskCreationOptions.RunContinuationsAsynchronously);

        var (alice, _, audioAlice) = await fixture.ConnectClientAsync(fixture.AdminIdentity, attachAudio: true);
        await using var _a = alice;
        using var __aa = audioAlice;

        alice.OnServerSnapshot += state =>
        {
            var ch = state.Channels.FirstOrDefault(c => c.Name == "e2e-voice");
            if (ch != null) roomTcs.TrySetResult(ch);
        };

        await alice.CreateChannelAsync("e2e-voice", "voice test", null);
        var channel = await WaitForAsync(roomTcs, "e2e-voice channel");
        await alice.JoinChannelAsync(channel.ChannelId);

        var (bob, bobId, audioBob) = await fixture.CreateAndConnectUserAsync("BobVoice", attachAudio: true);
        await using var _b = bob;
        using var __bb = bobId;
        using var __ab = audioBob;

        await bob.JoinChannelAsync(channel.ChannelId);

        // JoinChannelAsync only sends the request. Wait until both sides hold a
        // voice key and share the post-join epoch before sending audio.
        await PollUntilAsync(() => audioAlice!.HasGroupKey && audioBob!.HasGroupKey,
            "Alice and Bob AudioManager.HasGroupKey");
        await WaitForSharedEpochAsync(alice, bob, channel.ChannelId);

        // Keep streaming until Bob decodes audio, so a voice-key install that lands
        // slightly after the text epoch can't swallow a fixed-size burst.
        var pcmFrame = GenerateSineWaveFrame();
        short[]? decoded = null;
        var deadline = DateTime.UtcNow + DefaultTimeout;
        while (decoded == null && DateTime.UtcNow < deadline)
        {
            await alice.SendAudioFrameAsync(pcmFrame);
            await Task.Delay(20);
            var mixed = audioBob!.PopMixed();
            if (mixed != null && mixed.Length > 0 && mixed.Any(s => s != 0))
                decoded = mixed;
        }

        Assert.True(decoded != null,
            "Timed out waiting for: Bob decoding non-silent PCM from Alice's encrypted Opus stream");
        Assert.NotEmpty(decoded!);
    }

    [Fact]
    public async Task Moderation_And_Profile_Flows()
    {
        await using var fixture = new AuraServerFixture();
        await fixture.InitializeAsync();

        var profileUpdatedTcs = new TaskCompletionSource<Aura.V1Alpha1.UserProfile>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bobBannedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var (admin, _, _) = await fixture.ConnectClientAsync(fixture.AdminIdentity);
        await using var _a = admin;

        var (bob, bobId, _) = await fixture.CreateAndConnectUserAsync("BobMod");
        await using var _b = bob;
        using var __b = bobId;

        // The server keeps the account's display name and ignores the one in
        // a profile update, so match Bob's update by id and bio.
        admin.OnProfileUpdated += profile =>
        {
            if (profile.UserId == bob.UserUuid && profile.Bio == "E2E test bio")
                profileUpdatedTcs.TrySetResult(profile);
        };
        bob.OnBanned += () => bobBannedTcs.TrySetResult(true);

        await bob.UpdateProfileAsync("Bob Renamed", "E2E test bio", null);
        var updatedProfile = await WaitForAsync(profileUpdatedTcs, "OnProfileUpdated for Bob");
        Assert.Equal("E2E test bio", updatedProfile.Bio);
        Assert.NotEqual("Bob Renamed", updatedProfile.DisplayName);

        var verifyResp = await admin.VerifyUserAsync(bob.UserUuid!);
        Assert.True(verifyResp.Success, verifyResp.ErrorMessage);

        var banResp = await admin.BanUserAsync(bob.UserUuid!, banned: true, reason: "e2e ban test");
        Assert.True(banResp.Success, banResp.ErrorMessage);
        Assert.True(await WaitForAsync(bobBannedTcs, "Bob receiving OnBanned"));

        // Banned user cannot re-authenticate.
        await Assert.ThrowsAnyAsync<AuthenticationException>(async () =>
        {
            var (retryClient, _, _) = await fixture.ConnectClientAsync(bobId);
            await retryClient.DisposeAsync();
        });
    }

    [Fact]
    public async Task Closing_The_Client_Leaves_At_Once_And_The_Group_Moves_On()
    {
        await using var fixture = new AuraServerFixture();
        await fixture.InitializeAsync();

        var roomTcs = new TaskCompletionSource<ChannelInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (alice, _, _) = await fixture.ConnectClientAsync(fixture.AdminIdentity);
        await using var _a = alice;
        alice.OnServerSnapshot += state =>
        {
            var ch = state.Channels.FirstOrDefault(c => c.Name == "e2e-quit");
            if (ch != null) roomTcs.TrySetResult(ch);
        };
        await alice.CreateChannelAsync("e2e-quit", "quit test", null);
        var channel = await WaitForAsync(roomTcs, "e2e-quit channel");
        await alice.JoinChannelAsync(channel.ChannelId);

        var (bob, bobId, _) = await fixture.CreateAndConnectUserAsync("BobQuit");
        using var __b = bobId;
        await bob.JoinChannelAsync(channel.ChannelId);
        await WaitForSharedEpochAsync(alice, bob, channel.ChannelId);

        var bobSession = bob.UserId;
        var epochWithBob = alice.CurrentTextEpoch(channel.ChannelId) ?? 0;
        var leftTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        alice.OnUserLeft += (channelId, sessionId) =>
        {
            if (channelId == channel.ChannelId && sessionId == bobSession)
                leftTcs.TrySetResult(true);
        };

        // What the app does on quit: close the connection.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await bob.DisposeAsync();

        // Seen as a leave straight away, not after the server's 20 s silence
        // limit or QUIC's 30 s idle timeout.
        Assert.True(await WaitForAsync(leftTcs, "Alice seeing Bob leave", TimeSpan.FromSeconds(5)));

        // And the group carries on: the server asks Alice (the founder) to
        // remove Bob, and her commit moves the text group to a new epoch.
        await PollUntilAsync(() => (alice.CurrentTextEpoch(channel.ChannelId) ?? 0) > epochWithBob,
            "Alice's text group past the epoch Bob was in", TimeSpan.FromSeconds(5));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"took {sw.Elapsed}");
    }
}
