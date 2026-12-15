namespace WPods.Audio.Dsp;

internal enum StftWindow
{
    SqrtHann,

    Vorbis,
}

internal sealed class Stft
{
    private readonly RealFft _fft;
    private readonly float[] _analysisWindow;
    private readonly float[] _synthesisWindow;
    private readonly float[] _input;
    private readonly float[] _frame;
    private readonly float[] _overlap;

    public Stft(int fftSize, int hop, StftWindow window = StftWindow.SqrtHann, int windowSize = 0)
    {
        if (windowSize == 0)
        {
            windowSize = fftSize;
        }
        if (windowSize < 1 || windowSize > fftSize)
        {
            throw new ArgumentOutOfRangeException(nameof(windowSize), windowSize, "Window size must be 1..fftSize.");
        }
        if (hop < 1 || hop > windowSize)
        {
            throw new ArgumentOutOfRangeException(nameof(hop), hop, "Hop must be 1..windowSize.");
        }
        _fft = new RealFft(fftSize);
        Hop = hop;
        WindowSize = windowSize;

        _analysisWindow = new float[windowSize];
        for (int n = 0; n < windowSize; n++)
        {
            double hann = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * n / windowSize);
            double sine = Math.Sin(Math.PI * (n + 0.5) / windowSize);
            _analysisWindow[n] = (float)(window switch
            {
                StftWindow.SqrtHann => Math.Sqrt(hann),
                _ => Math.Sin(0.5 * Math.PI * sine * sine),
            });
        }

        _synthesisWindow = new float[windowSize];
        for (int n = 0; n < windowSize; n++)
        {
            double sum = 0;
            for (int j = n % hop; j < windowSize; j += hop)
            {
                sum += (double)_analysisWindow[j] * _analysisWindow[j];
            }
            if (sum <= 1e-9)
            {
                throw new ArgumentException("Window and hop do not overlap-add to a usable sum.", nameof(hop));
            }
            _synthesisWindow[n] = (float)(_analysisWindow[n] / sum);
        }

        _input = new float[windowSize];
        _frame = new float[fftSize];
        _overlap = new float[windowSize];
    }

    public int Hop { get; }

    public int WindowSize { get; }

    public int Bins => _fft.Bins;

    public int LatencySamples => WindowSize - Hop;

    public void Analyze(ReadOnlySpan<float> input, Span<float> spectrum)
    {
        if (input.Length != Hop)
        {
            throw new ArgumentException("Analyze needs Hop input samples.", nameof(input));
        }
        int keep = WindowSize - Hop;
        _input.AsSpan(Hop).CopyTo(_input);
        input.CopyTo(_input.AsSpan(keep));
        for (int n = 0; n < WindowSize; n++)
        {
            _frame[n] = _input[n] * _analysisWindow[n];
        }
        _frame.AsSpan(WindowSize).Clear();
        _fft.Forward(_frame, spectrum);
    }

    public void Synthesize(ReadOnlySpan<float> spectrum, Span<float> output)
    {
        if (output.Length != Hop)
        {
            throw new ArgumentException("Synthesize writes Hop output samples.", nameof(output));
        }
        _fft.Inverse(spectrum, _frame);
        for (int n = 0; n < WindowSize; n++)
        {
            _overlap[n] += _frame[n] * _synthesisWindow[n];
        }
        _overlap.AsSpan(0, Hop).CopyTo(output);
        _overlap.AsSpan(Hop).CopyTo(_overlap);
        _overlap.AsSpan(WindowSize - Hop).Clear();
    }
}
