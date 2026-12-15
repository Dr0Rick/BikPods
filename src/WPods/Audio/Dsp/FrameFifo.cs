namespace WPods.Audio.Dsp;

internal sealed class FrameFifo
{
    private readonly float[] _input;
    private readonly float[] _output;
    private int _inputCount;
    private int _outputCount;

    public FrameFifo(int frameSize, int hop)
    {
        if (frameSize < 1 || hop < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(hop), hop, "Frame size and hop must be positive.");
        }
        FrameSize = frameSize;
        Hop = hop;
        LatencySamples = hop - Gcd(frameSize, hop);
        _input = new float[frameSize + hop];
        _output = new float[LatencySamples + frameSize + hop];
        _outputCount = LatencySamples;
    }

    public int FrameSize { get; }

    public int Hop { get; }

    public int LatencySamples { get; }

    public void PushInput(ReadOnlySpan<float> frame)
    {
        if (frame.Length != FrameSize)
        {
            throw new ArgumentException("PushInput takes FrameSize samples.", nameof(frame));
        }
        frame.CopyTo(_input.AsSpan(_inputCount));
        _inputCount += FrameSize;
    }

    public bool PopBlock(Span<float> block)
    {
        if (block.Length != Hop)
        {
            throw new ArgumentException("PopBlock writes Hop samples.", nameof(block));
        }
        if (_inputCount < Hop)
        {
            return false;
        }
        _input.AsSpan(0, Hop).CopyTo(block);
        _inputCount -= Hop;
        _input.AsSpan(Hop, _inputCount).CopyTo(_input);
        return true;
    }

    public void PushBlock(ReadOnlySpan<float> block)
    {
        if (block.Length != Hop)
        {
            throw new ArgumentException("PushBlock takes Hop samples.", nameof(block));
        }
        block.CopyTo(_output.AsSpan(_outputCount));
        _outputCount += Hop;
    }

    public void PopOutput(Span<float> frame)
    {
        if (frame.Length != FrameSize)
        {
            throw new ArgumentException("PopOutput writes FrameSize samples.", nameof(frame));
        }
        if (_outputCount < FrameSize)
        {
            throw new InvalidOperationException("PopOutput needs every available block processed first.");
        }
        _output.AsSpan(0, FrameSize).CopyTo(frame);
        _outputCount -= FrameSize;
        _output.AsSpan(FrameSize, _outputCount).CopyTo(_output);
    }

    private static int Gcd(int a, int b)
    {
        while (b != 0)
        {
            (a, b) = (b, a % b);
        }
        return a;
    }
}
