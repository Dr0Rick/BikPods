using WPods.Core;

namespace WPods.Tests;

/// <summary>Replays messages recorded on 2026-12-15 (AirPods Pro 2, iPhone 02:BB:BB:00:00:02, this PC 02:AA:AA:00:00:01).</summary>
public class AutoSwitchTrackerTests
{
    private const ulong Pc = 0x02AAAA000001, Phone = 0x02BBBB000002;

    private const string PcAlone = "040004002E0001000102AAAA0000010207";
    private const string PhoneGone = "040004002E0001020202BBBB000002000102AAAA0000010207";
    private const string PhoneJoins = "040004002E0001020202BBBB000002010102AAAA0000010207";
    private const string BothPcOwns = "040004002E0001020202BBBB000002021102AAAA0000010207";
    private const string BothPhoneOwns = "040004002E0001020202BBBB000002021702AAAA0000010201";
    private const string OwnerPhone = "0400040009000600000000";
    private const string OwnerPc = "0400040009000601000000";
    private const string Nobody = "040004000E0000000000000000";
    private const string PhonePlays = "040004000E00020000BBBB0202";
    private const string PhoneCall = "040004000E00020000BBBB0201";
    private const string PcPlays = "040004000E00010000AAAA0202";

    private readonly AutoSwitchTracker _tracker = new(Pc);
    private long _now = 100_000;

    private SwitchAction[] Feed(params string[] packets)
    {
        var actions = new List<SwitchAction>();
        foreach (string packet in packets)
        {
            _now += 50;
            actions.AddRange(_tracker.OnPacket(_now, Convert.FromHexString(packet)).Select(s => s.Action));
        }
        return [.. actions];
    }

    [Fact]
    public void The_iphone_takes_over_and_this_pc_takes_back()
    {
        Assert.Equal([SwitchAction.Introduce], Feed(PcAlone, PcPlays, PhoneJoins, BothPcOwns));
        // 15:39:53.948: ownership, then the source.
        Assert.Equal([SwitchAction.Pause, SwitchAction.LetGo], Feed(BothPhoneOwns, OwnerPhone, Nobody, PhonePlays));
        Assert.False(_tracker.Owns);
        Assert.Equal(Phone, _tracker.Other);
        // 15:40:20.154: sound here; the iPhone's last messages must not pause it.
        _tracker.Claim(_now);
        Assert.Empty(Feed(PhonePlays, BothPcOwns, OwnerPc, Nobody, PcPlays));
        Assert.True(_tracker.Owns);
        Assert.Null(_tracker.AfterClaim(_now + 2600));
        // And the iPhone can take over again.
        Assert.Equal([SwitchAction.LetGo], Feed(Nobody, PhonePlays));
    }

    [Fact]
    public void A_paused_iphone_still_owns_the_connection()
    {
        Feed(PhoneJoins, BothPcOwns, BothPhoneOwns, OwnerPhone, PhonePlays, Nobody);
        Assert.False(_tracker.OtherPlays);
        Assert.False(_tracker.Owns);
        // Its device stays the one to ask.
        Assert.Equal(Phone, _tracker.Other);
    }

    [Fact]
    public void An_iphone_that_is_gone_leaves_this_pc_as_owner()
    {
        Feed(PhoneJoins, BothPcOwns, OwnerPhone, PhonePlays, Nobody, PhoneGone);
        Assert.True(_tracker.Owns);
        Assert.Equal(0ul, _tracker.Other);
        // It is introduced again when it comes back.
        Assert.Equal([SwitchAction.Introduce], Feed(PhoneJoins, BothPcOwns));
    }

    [Fact]
    public void Listed_as_gone_is_not_connected()
    {
        Assert.Empty(Feed(PhoneGone));
        Assert.Equal(0ul, _tracker.Other);
    }

    [Fact]
    public void Sound_here_that_connects_the_airpods_takes_them_from_a_playing_iphone()
    {
        _tracker.Claim(_now);
        Assert.Equal([SwitchAction.Introduce, SwitchAction.TakeOver], Feed(BothPhoneOwns, PhonePlays));
    }

    [Fact]
    public void Connecting_without_sound_takes_nothing()
    {
        Assert.Equal([SwitchAction.Introduce, SwitchAction.LetGo], Feed(BothPhoneOwns, PhonePlays));
    }

    [Fact]
    public void The_iphone_playing_again_right_after_the_take_over_is_seen_at_the_check()
    {
        Feed(PhoneJoins, BothPcOwns, PhonePlays);
        _tracker.Claim(_now);
        Assert.Empty(Feed(OwnerPc, PcPlays, Nobody, PhonePlays));
        Assert.Equal(SwitchAction.LetGo, _tracker.AfterClaim(_now + 2600)!.Value.Action);
        Assert.False(_tracker.Owns);
    }

    [Fact]
    public void Silence_after_the_take_over_is_reported()
    {
        Feed(PhoneJoins, BothPcOwns, PhonePlays);
        _tracker.Claim(_now);
        Feed(OwnerPc, Nobody);
        Assert.Equal(SwitchAction.TakeOver, _tracker.AfterClaim(_now + 2600)!.Value.Action);
    }

    [Fact]
    public void A_newer_claim_is_not_ended_by_the_check_of_an_older_one()
    {
        _tracker.Claim(_now);
        _tracker.Claim(_now + 2000);
        Assert.Null(_tracker.AfterClaim(_now + 2600));
        _now += 2600;
        Assert.DoesNotContain(SwitchAction.LetGo, Feed(BothPhoneOwns, PhonePlays));
    }

    [Fact]
    public void The_source_of_a_gone_iphone_is_forgotten()
    {
        // It leaves without another audio source message: sound here must not be taken for a fight over the audio.
        Feed(PhoneJoins, BothPcOwns, PhonePlays, PhoneGone);
        Assert.False(_tracker.OtherPlays);
        _tracker.Claim(_now);
        Assert.NotEqual(SwitchAction.LetGo, _tracker.AfterClaim(_now + 2600)?.Action);
    }

    [Fact]
    public void An_iphone_connected_all_along_did_not_just_join()
    {
        // A short session that ends for another reason does not pause anything.
        Feed(BothPcOwns);
        Assert.False(_tracker.DroppedForOther(_now + 200));
    }

    [Fact]
    public void The_iphone_counts_as_stopped_after_three_quiet_seconds()
    {
        Feed(PhoneJoins, BothPcOwns, OwnerPhone, PhonePlays);
        Assert.False(_tracker.OtherStopped(_now + 60_000));
        Feed(Nobody);
        Assert.False(_tracker.OtherStopped(_now + 2000));
        Assert.True(_tracker.OtherStopped(_now + 3100));
        Feed(OwnerPc);
        Assert.False(_tracker.OtherStopped(_now + 3100));
    }

    [Fact]
    public void A_call_on_the_iphone_is_seen()
    {
        Feed(PhoneJoins, BothPcOwns, PhoneCall);
        Assert.True(_tracker.OtherInCall);
        Feed(Nobody);
        Assert.False(_tracker.OtherInCall);
    }

    [Fact]
    public void Dropped_for_a_joining_iphone_only_right_after_it_joined()
    {
        // 15:19:38.907: the iPhone joins, 0.2 s later the AirPods drop this PC.
        Feed(PcAlone, PhoneJoins);
        Assert.True(_tracker.DroppedForOther(_now + 200));
        Assert.False(_tracker.DroppedForOther(_now + 10_000));
        Assert.False(new AutoSwitchTracker(Pc).DroppedForOther(_now));
    }

    [Fact]
    public void Broken_packets_change_nothing()
    {
        Feed(PhoneJoins, BothPcOwns);
        for (int length = 0; length < PhonePlays.Length; length += 2)
        {
            Assert.Empty(Feed(PhonePlays[..length]));
        }
        Assert.True(_tracker.Owns);
        Assert.Equal(Phone, _tracker.Other);
    }
}
