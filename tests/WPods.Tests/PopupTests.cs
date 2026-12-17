using WPods.Nearby;
using WPods.Ui;

namespace WPods.Tests;

public class CaseLidTests
{
    private static readonly Dictionary<char, (byte Status, byte Lid)> Adverts = new()
    {
        ['O'] = (0x55, 0x31),
        ['C'] = (0x55, 0x39),
        ['o'] = (0x73, 0x31),
        ['c'] = (0x73, 0x39),
        ['e'] = (0x13, 0x11),
        ['-'] = (0x22, 0x13),
    };

    private static int Openings(CaseLid lid, ref long now, string adverts, int every = 200)
    {
        int openings = 0;
        foreach (char advert in adverts)
        {
            now += every;
            lid.Settle(now);
            (byte status, byte lidByte) = Adverts[advert];
            openings += lid.Report(status, lidByte, now) ? 1 : 0;
        }
        return openings;
    }

    [Theory]
    [InlineData("cececeeeecceececceeeceeeeeeeeeeeeeccccccccceeee")]
    [InlineData("eeeeeeeeeeeeeeecccccccccccccceeeeeeeeeeeeeeeeec")]
    public void OneBudWornWithTheCaseShutShowsNothing(string adverts)
    {
        var lid = new CaseLid();
        long now = 0;
        Assert.Equal(0, Openings(lid, ref now, adverts));
        Assert.False(lid.Open);
        Assert.Equal(1, Openings(lid, ref now, "oeoeoeoccccccccc"));
        Assert.Equal(0, Openings(lid, ref now, adverts, every: 1300));
        Assert.False(lid.Open);
    }

    [Theory]
    [InlineData("O", 1)]
    [InlineData("-", 0)]
    [InlineData("e", 0)]
    [InlineData("COOO", 1)]
    [InlineData("C---", 1)]
    [InlineData("Ce", 1)]
    [InlineData("Cece-", 1)]
    [InlineData("ce-", 0)]
    [InlineData("COoe--eoO", 1)]
    [InlineData("COCOCO", 1)]
    [InlineData("COCCCCCCCCCO", 2)]
    public void CountsOpenings(string adverts, int expected)
    {
        long now = 0;
        Assert.Equal(expected, Openings(new CaseLid(), ref now, adverts));
    }

    [Fact]
    public void OpeningAfterSilenceCountsWithBothBudsOut()
    {
        var lid = new CaseLid();
        long now = 0;
        Openings(lid, ref now, "OCCCCCCCCCC");
        Assert.False(lid.Open);
        lid.Gone();
        now += 1_000_000;
        Assert.Equal(1, Openings(lid, ref now, "---"));
    }

    [Fact]
    public void TheCaseFallingAsleepIsNoOpening()
    {
        var lid = new CaseLid();
        Assert.False(lid.Report(0x24, 0x38, 0));
        Assert.True(lid.Report(0x24, 0x31, 37_000));
        Assert.False(lid.Report(0x20, 0x11, 37_400));
        Assert.False(lid.Report(0x53, 0x31, 39_500));
        Assert.False(lid.Report(0x53, 0x39, 40_700));
        Assert.False(lid.Open);
        Assert.False(lid.Report(0x22, 0x11, 49_900));
        Assert.False(lid.Open);
    }

    [Fact]
    public void AnOpeningBeforeTheLinkIsOldNews()
    {
        var lid = new CaseLid();
        long now = 0;
        Openings(lid, ref now, "OCCCCCCCCCC");
        lid.Gone();
        lid.LinkUp();
        now += 10_000;
        Assert.Equal(0, Openings(lid, ref now, "---"));
        Assert.Equal(1, Openings(lid, ref now, "OOO"));
        Assert.Equal(1, Openings(lid, ref now, "CCCCCCCC---"));
    }

    [Fact]
    public void SilenceWhileInUseIsNoOpening()
    {
        var lid = new CaseLid();
        long now = 0;
        Openings(lid, ref now, "CO---");
        lid.Gone();
        now += 60_000;
        Assert.Equal(0, Openings(lid, ref now, "---"));
    }

    [Fact]
    public void ClosesOnceNoAdvertSaysOpen()
    {
        var lid = new CaseLid();
        long now = 800;
        Openings(lid, ref now, "OC");
        Assert.True(lid.Open);
        Assert.Equal(1000 + CaseLid.SettleMs, lid.ClosesAt);
        Assert.False(lid.Settle(lid.ClosesAt - 1));
        Assert.True(lid.Settle(lid.ClosesAt));
        Assert.False(lid.Open);
        Assert.False(lid.Settle(9000));
        now = 9000;
        Assert.Equal(1, Openings(lid, ref now, "O"));
    }
}

public class SlideMotionTests
{
    [Fact]
    public void LandsSoftlyWithoutGoingPastItsPlace()
    {
        var slide = new SlideMotion();
        slide.Start(enter: true, now: 10);
        double last = 1;
        for (double t = 0; slide.Step(10 + t); t += 1 / 60.0)
        {
            Assert.InRange(slide.Offset, 0, last);
            last = slide.Offset;
        }
        Assert.True(last < 1 / 450.0 * 2, $"last step {last}");
        Assert.Equal(0, slide.Offset);
        Assert.False(slide.Running);
    }

    [Fact]
    public void TurnsRoundFromWhereItIs()
    {
        var slide = new SlideMotion();
        slide.Start(enter: true, now: 0);
        slide.Step(0.1);
        double middle = slide.Offset;
        Assert.InRange(middle, 0.1, 0.9);
        slide.Start(enter: false, now: 0.1);
        slide.Step(0.1);
        Assert.Equal(middle, slide.Offset, 6);
        Assert.False(slide.Step(0.1 + SlideMotion.OutSeconds));
        Assert.Equal(1, slide.Offset);
    }
}
