using WPods.Audio.Dsp;

namespace WPods.Audio.Onnx;

internal sealed class NsNet2Stage : IMicStage
{
    private const string File48k = "nsnet2_48k.onnx";

    private const float MinGain = 1e-4f;
    private const float MinPower = 1e-12f;

    private readonly OnnxModel _model;
    private readonly Stft _stft;
    private readonly FrameFifo _fifo;
    private readonly float[] _block;
    private readonly float[] _spectrum;

    public NsNet2Stage()
    {
        _model = new OnnxModel(File48k);
        _stft = new Stft(1024, 512, StftWindow.SqrtHann, 960);
        if (_model.Input.Length != _stft.Bins || _model.Output.Length != _stft.Bins)
        {
            _model.Dispose();
            throw new InvalidOperationException($"{File48k}: gain tensors are not {_stft.Bins} bins.");
        }
        _block = new float[_stft.Hop];
        _spectrum = new float[2 * _stft.Bins];
        _fifo = new FrameFifo(Denoiser.FrameSize, _stft.Hop);
    }

    public void Process(Span<float> frame)
    {
        _fifo.PushInput(frame);
        float[] feature = _model.Input;
        while (_fifo.PopBlock(_block))
        {
            _stft.Analyze(_block, _spectrum);
            for (int k = 0; k < feature.Length; k++)
            {
                float re = _spectrum[2 * k];
                float im = _spectrum[2 * k + 1];
                feature[k] = MathF.Log10(MathF.Max(re * re + im * im, MinPower));
            }
            _model.Run();
            float[] gain = _model.Output;
            for (int k = 0; k < gain.Length; k++)
            {
                float g = MathF.Max(gain[k], MinGain);
                _spectrum[2 * k] *= g;
                _spectrum[2 * k + 1] *= g;
            }
            _stft.Synthesize(_spectrum, _block);
            _fifo.PushBlock(_block);
        }
        _fifo.PopOutput(frame);
    }

    public void Dispose() => _model.Dispose();
}
