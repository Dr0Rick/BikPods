using WPods.Core;

namespace WPods.Tests;

public class AutoSwitchPolicyTests
{
    private const float Loud = 0.2f;
    private const float KeepAliveTone = 1f / 32768;
    private static readonly AutoSwitchSituation Elsewhere = new(Connected: false, OtherPlaying: false, OtherInCall: false, InEar: true);

    // Feeds samples every 50 ms for the given time and returns every action other than None.
    private static List<AutoSwitchAction> Run(AutoSwitchPolicy policy, ref long now, float peak, int ms, AutoSwitchSituation situation, bool media = false)
    {
        var actions = new List<AutoSwitchAction>();
        for (long end = now + ms; now < end; now += 50)
        {
            if (policy.Sample(now, peak, () => media, situation) is var action and not AutoSwitchAction.None)
            {
                actions.Add(action);
            }
        }
        return actions;
    }

    private static AutoSwitchPolicy Quiet(out long now, AutoSwitchSituation situation)
    {
        var policy = new AutoSwitchPolicy();
        now = 1_000_000;
        Assert.Empty(Run(policy, ref now, 0, 3000, situation));
        return policy;
    }

    [Fact]
    public void Music_on_windows_connects_once()
    {
        AutoSwitchPolicy policy = Quiet(out long now, Elsewhere);
        Assert.Equal([AutoSwitchAction.Connect], Run(policy, ref now, Loud, 60_000, Elsewhere));
    }

    [Fact]
    public void A_notification_sound_does_not_connect()
    {
        AutoSwitchPolicy policy = Quiet(out long now, Elsewhere);
        Assert.Empty(Run(policy, ref now, Loud, 1000, Elsewhere));
        Assert.Empty(Run(policy, ref now, 0, 5000, Elsewhere));
    }

    [Fact]
    public void Separate_dings_do_not_add_up()
    {
        AutoSwitchPolicy policy = Quiet(out long now, Elsewhere);
        for (int i = 0; i < 6; i++)
        {
            Assert.Empty(Run(policy, ref now, Loud, 500, Elsewhere));
            Assert.Empty(Run(policy, ref now, 0, 1250, Elsewhere));
        }
    }

    [Fact]
    public void Short_pauses_in_speech_still_count_as_playing()
    {
        AutoSwitchPolicy policy = Quiet(out long now, Elsewhere);
        var actions = new List<AutoSwitchAction>();
        for (int i = 0; i < 4; i++)
        {
            actions.AddRange(Run(policy, ref now, Loud, 500, Elsewhere));
            actions.AddRange(Run(policy, ref now, 0, 250, Elsewhere));
        }
        Assert.Equal([AutoSwitchAction.Connect], actions);
    }

    [Fact]
    public void The_low_latency_tone_is_not_playing()
    {
        AutoSwitchPolicy policy = Quiet(out long now, Elsewhere);
        Assert.Empty(Run(policy, ref now, KeepAliveTone, 10_000, Elsewhere));
    }

    [Fact]
    public void Sound_already_playing_when_switched_on_does_not_connect()
    {
        var policy = new AutoSwitchPolicy();
        long now = 1_000_000;
        Assert.Empty(Run(policy, ref now, Loud, 10_000, Elsewhere));
    }

    [Fact]
    public void After_the_iphone_took_over_only_a_new_start_brings_them_back()
    {
        var here = new AutoSwitchSituation(Connected: true, OtherPlaying: false, OtherInCall: false, InEar: true);
        AutoSwitchPolicy policy = Quiet(out long now, here);
        Assert.Empty(Run(policy, ref now, Loud, 5000, here));
        // The iPhone takes them while Windows still plays: no tug of war.
        Assert.Empty(Run(policy, ref now, Loud, 10_000, Elsewhere));
        Assert.Empty(Run(policy, ref now, 0, 3000, Elsewhere));
        Assert.Equal([AutoSwitchAction.Connect], Run(policy, ref now, Loud, 3000, Elsewhere));
    }

    [Fact]
    public void Both_connected_takes_over_only_from_a_playing_device()
    {
        var idle = new AutoSwitchSituation(Connected: true, OtherPlaying: false, OtherInCall: false, InEar: true);
        AutoSwitchPolicy policy = Quiet(out long now, idle);
        Assert.Empty(Run(policy, ref now, Loud, 5000, idle));

        AutoSwitchSituation playing = idle with { OtherPlaying = true };
        policy = Quiet(out now, playing);
        Assert.Equal([AutoSwitchAction.TakeOver], Run(policy, ref now, Loud, 5000, playing));
    }

    [Fact]
    public void Never_during_a_call_or_out_of_the_ear()
    {
        AutoSwitchSituation call = Elsewhere with { OtherInCall = true };
        AutoSwitchPolicy policy = Quiet(out long now, call);
        Assert.Empty(Run(policy, ref now, Loud, 10_000, call));

        AutoSwitchSituation callConnected = new(Connected: true, OtherPlaying: true, OtherInCall: true, InEar: true);
        policy = Quiet(out now, callConnected);
        Assert.Empty(Run(policy, ref now, Loud, 10_000, callConnected));

        AutoSwitchSituation inCase = Elsewhere with { InEar = false };
        policy = Quiet(out now, inCase);
        Assert.Empty(Run(policy, ref now, Loud, 10_000, inCase));
    }

    [Fact]
    public void A_video_or_music_connects_almost_at_once()
    {
        AutoSwitchPolicy policy = Quiet(out long now, Elsewhere);
        Assert.Equal([AutoSwitchAction.Connect], Run(policy, ref now, Loud, 300, Elsewhere, media: true));
    }

    [Fact]
    public void Playing_again_right_after_the_iphone_took_over_counts_without_quiet()
    {
        var here = new AutoSwitchSituation(Connected: true, OtherPlaying: true, OtherInCall: false, InEar: true);
        AutoSwitchPolicy policy = Quiet(out long now, here with { OtherPlaying = false });
        Assert.Empty(Run(policy, ref now, Loud, 3000, here with { OtherPlaying = false }, media: true));
        policy.Arm();
        Assert.Empty(Run(policy, ref now, 0, 300, here));
        Assert.Equal([AutoSwitchAction.TakeOver], Run(policy, ref now, Loud, 400, here, media: true));
    }

    [Fact]
    public void A_game_gets_its_sound_back_once_the_iphone_stopped()
    {
        var other = new AutoSwitchSituation(Connected: true, OtherPlaying: true, OtherInCall: false, InEar: true);
        AutoSwitchPolicy policy = Quiet(out long now, other with { OtherPlaying = false });
        Assert.Empty(Run(policy, ref now, Loud, 5000, other with { OtherPlaying = false }));
        // The iPhone plays and the game goes on: no tug of war, however long.
        Assert.Empty(Run(policy, ref now, Loud, 60_000, other));
        // The iPhone stopped: once, not again and again while the AirPods answer.
        Assert.Equal([AutoSwitchAction.TakeOver], Run(policy, ref now, Loud, 4000, other with { OtherStopped = true }));
    }
}
