using WPods.Audio.Dsp;

namespace WPods.Audio.Onnx;

internal sealed class Spectrum16kStage : IMicStage
{
    public const string GtcrnFile = "gtcrn_simple.onnx";

    public static string VdSpecFile(string name) => $"fevd_{name}_spec.onnx";

    private const int FftSize = 512;
    private const int Hop = 256;

    private readonly OnnxModel _model;
    private readonly Stft _stft;
    private readonly FrameFifo _fifo;
    private readonly BandSplit16k _split;
    private readonly float[] _low = new float[BandSplit16k.Block];
    private readonly float[] _block;

    public Spectrum16kStage(string fileName, HighBand highBand = HighBand.GainTransfer)
    {
        _stft = new Stft(FftSize, Hop);
        _fifo = new FrameFifo(BandSplit16k.Block, Hop);
        _block = new float[Hop];
        _model = new OnnxModel(fileName);
        if (_model.Input.Length != 2 * _stft.Bins || _model.Output.Length != 2 * _stft.Bins)
        {
            _model.Dispose();
            throw new InvalidOperationException($"{fileName}: spectrum tensors are not {_stft.Bins} bins.");
        }
        _split = new BandSplit16k(_stft.LatencySamples + _fifo.LatencySamples, highBand);
    }

    public void Process(Span<float> frame)
    {
        _split.Split(frame, _low);
        _fifo.PushInput(_low);
        while (_fifo.PopBlock(_block))
        {
            _stft.Analyze(_block, _model.Input);
            _model.Run();
            _stft.Synthesize(_model.Output, _block);
            _fifo.PushBlock(_block);
        }
        _fifo.PopOutput(_low);
        _split.Merge(_low, frame);
    }

    public void Dispose() => _model.Dispose();
}
