using WPods.Audio.Dsp;

namespace WPods.Audio.Onnx;

internal sealed class FastEnhancerStage : IMicStage
{
    public const string T48kFile = "fastenhancer48k_t.onnx";
    public const string B48kFile = "fastenhancer48k_b.onnx";
    public const string S48kFile = "fastenhancer48k_s.onnx";
    public const string M48kFile = "fastenhancer48k_m.onnx";
    public const string L48kFile = "fastenhancer48k_l.onnx";

    private readonly OnnxModel _model;
    private readonly FrameFifo _fifo;
    private readonly float[] _block;

    public FastEnhancerStage(string fileName)
    {
        _model = new OnnxModel(fileName);
        _block = new float[_model.Output.Length];
        _fifo = new FrameFifo(Denoiser.FrameSize, _block.Length);
    }

    public void Process(Span<float> frame)
    {
        _fifo.PushInput(frame);
        float[] input = _model.Input;
        int hop = _block.Length;
        while (_fifo.PopBlock(_block))
        {
            input.AsSpan(hop).CopyTo(input);
            _block.CopyTo(input.AsSpan(input.Length - hop));
            _model.Run();
            _fifo.PushBlock(_model.Output);
        }
        _fifo.PopOutput(frame);
    }

    public void Dispose() => _model.Dispose();
}
