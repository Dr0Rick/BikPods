using System.Globalization;
using WPods.Audio.Dsp;

namespace WPods.Audio.Onnx;

internal sealed class DpdfNetStage : IMicStage
{
    public const string Dpdf2File = "dpdfnet2_48khz_hr.onnx";
    public const string Dpdf8File = "dpdfnet8_48khz_hr.onnx";

    private readonly OnnxModel _model;
    private readonly Stft _stft;

    public DpdfNetStage(string fileName, int intraOpThreads = 1)
    {
        _model = new OnnxModel(fileName, intraOpThreads);
        try
        {
            int rate = int.Parse(_model.Metadata("sample_rate") ?? "48000", CultureInfo.InvariantCulture);
            if (rate != 48000)
            {
                throw new InvalidOperationException($"{fileName}: unsupported sample rate {rate}.");
            }
            _stft = new Stft(2 * Denoiser.FrameSize, Denoiser.FrameSize, StftWindow.Vorbis);
            if (_model.Input.Length != 2 * _stft.Bins)
            {
                throw new InvalidOperationException($"{fileName}: spectrum input has {_model.Input.Length} floats, expected {2 * _stft.Bins}.");
            }
            float[] state = _model.State(1);
            int offset = Fill(state, 0, _model.Metadata("erb_norm_init"));
            Fill(state, offset, _model.Metadata("spec_norm_init"));
        }
        catch
        {
            _model.Dispose();
            throw;
        }
    }

    public void Process(Span<float> frame)
    {
        _stft.Analyze(frame, _model.Input);
        _model.Run();
        _stft.Synthesize(_model.Output, frame);
    }

    public void Dispose() => _model.Dispose();

    private static int Fill(float[] state, int offset, string? values)
    {
        if (values is null)
        {
            throw new InvalidOperationException("DPDFNet model lacks its state initialization metadata.");
        }
        foreach (Range part in values.AsSpan().Split(','))
        {
            state[offset++] = float.Parse(values.AsSpan()[part], CultureInfo.InvariantCulture);
        }
        return offset;
    }
}
