using WPods.Nearby;
using WPods.Ui;

namespace WPods.Tests;

public class CaseLidTests
{
    private static int Openings(CaseLid lid, ref long now, string adverts, int every = 200)
    {
        int openings = 0;
        foreach (char advert in adverts)
        {
            now += every;
            lid.Settle(now);
            openings += lid.Report(char.ToUpperInvariant(advert) == 'O', char.IsUpper(advert), now) ? 1 : 0;
        }
        return openings;
    }

    [Theory]
    [InlineData("O", 1)]
    [InlineData("o", 0)]
    [InlineData("COOO", 1)]
    [InlineData("Cooo", 1)]
    [InlineData("COooOO", 1)]
    [InlineData("ooccooOO", 0)]
    [InlineData("COCOCCOCCOCOCO", 1)]
    [InlineData("COCCCCCCCCCO", 2)]
    public void CountsOpenings(string adverts, int expected)
    {
        long now = 0;
        Assert.Equal(expected, Openings(new CaseLid(), ref now, adverts));
    }

    [Fact]
    public void RecordedFlickerShowsNothingTwice()
    {
        var lid = new CaseLid();
        long now = 0;
        Assert.Equal(1, Openings(lid, ref now, "CO"));
        (int At, bool Open)[] recorded =
        [
            (26456, false), (26562, true), (26678, false), (27045, true), (27157, false), (27735, true), (27755, false),
            (28485, true), (29160, false), (29751, true), (29888, false), (30118, true), (30231, false), (30473, true),
        ];
        lid.Report(open: true, budInCase: true, 26300);
        foreach ((int at, bool open) in recorded)
        {
            Assert.False(lid.Settle(at));
            Assert.False(lid.Report(open, budInCase: true, at));
            Assert.True(lid.Open);
        }
    }

    [Fact]
    public void OpeningAfterSilenceCountsWithBothBudsOut()
    {
        var lid = new CaseLid();
        long now = 0;
        Openings(lid, ref now, "OCCCCCCCCCC");
        Assert.False(lid.Open);
        lid.Gone();
        Assert.True(lid.Report(open: true, budInCase: false, now + 1_000_000));
        Assert.False(lid.Report(open: true, budInCase: false, now + 1_000_200));
    }

    [Fact]
    public void SilenceWhileInUseIsNoOpening()
    {
        var lid = new CaseLid();
        long now = 0;
        Openings(lid, ref now, "COooo");
        lid.Gone();
        Assert.False(lid.Report(open: true, budInCase: false, now + 60_000));
    }

    [Fact]
    public void ClosesOnceNoAdvertSaysOpen()
    {
        var lid = new CaseLid();
        lid.Report(open: true, budInCase: true, now: 1000);
        lid.Report(open: false, budInCase: true, now: 1300);
        Assert.True(lid.Open);
        Assert.Equal(2500, lid.ClosesAt);
        Assert.False(lid.Settle(2499));
        Assert.True(lid.Settle(2500));
        Assert.False(lid.Open);
        Assert.False(lid.Settle(3000));
        Assert.True(lid.Report(open: true, budInCase: true, now: 4000));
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
