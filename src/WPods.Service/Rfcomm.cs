namespace WPods.Service;

internal static class Rfcomm
{
    public const byte Sabm = 0x2F;
    public const byte Ua = 0x63;
    public const byte Dm = 0x0F;
    public const byte Disc = 0x43;
    public const byte Uih = 0xEF;
    public const byte PnType = 0x20;
    private const byte PollFinal = 0x10;
    private const byte InitialCredits = 7;
    public const int MaxFrame = 127;

    public static byte[] Command(byte dlci, byte control) => Frame((byte)((dlci << 2) | 0x03), (byte)(control | PollFinal), [], fcsLength: 3);

    public static byte[] Response(byte dlci, byte control) => Frame((byte)((dlci << 2) | 0x01), (byte)(control | PollFinal), [], fcsLength: 3);

    public static byte[] Data(byte dlci, ReadOnlySpan<byte> info) => Frame((byte)((dlci << 2) | 0x03), Uih, info, fcsLength: 2);

    public static byte[] DataWithCredits(byte dlci, byte credits, ReadOnlySpan<byte> info)
    {
        byte[] plain = Frame((byte)((dlci << 2) | 0x03), Uih | PollFinal, info, fcsLength: 2);
        int header = plain.Length - info.Length - 1;
        var frame = new byte[plain.Length + 1];
        plain.AsSpan(0, header).CopyTo(frame);
        frame[header] = credits;
        info.CopyTo(frame.AsSpan(header + 1));
        frame[^1] = plain[^1];
        return frame;
    }

    public static byte Credits(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 4 || (frame[1] & ~PollFinal) != Uih || (frame[1] & PollFinal) == 0)
        {
            return 0;
        }
        return frame[(frame[2] & 1) != 0 ? 3 : 4];
    }

    public static byte[] ModemStatus(byte dlci) => Data(0, [0xE3, 0x05, (byte)((dlci << 2) | 0x03), 0x8D]);

    public static byte[] ParameterNegotiation(byte dlci) =>
        Data(0, [(PnType << 2) | 0x03, 0x11, dlci, 0xF0, 0x07, 0x00, MaxFrame, 0x00, 0x00, InitialCredits]);

    public static bool TryParse(ReadOnlySpan<byte> frame, out byte dlci, out byte control, out ReadOnlySpan<byte> info)
    {
        dlci = 0;
        control = 0;
        info = default;
        if (frame.Length < 4)
        {
            return false;
        }
        dlci = (byte)(frame[0] >> 2);
        control = (byte)(frame[1] & ~PollFinal);
        int length = frame[2] >> 1;
        int header = 3;
        if ((frame[2] & 1) == 0)
        {
            length |= frame[3] << 7;
            header = 4;
        }
        if (control == Uih && (frame[1] & PollFinal) != 0)
        {
            header++;
        }
        if (header + length + 1 > frame.Length)
        {
            return false;
        }
        info = frame.Slice(header, length);
        return true;
    }

    private static byte[] Frame(byte address, byte control, ReadOnlySpan<byte> info, int fcsLength)
    {
        int header = info.Length < 128 ? 3 : 4;
        var frame = new byte[header + info.Length + 1];
        frame[0] = address;
        frame[1] = control;
        if (header == 3)
        {
            frame[2] = (byte)((info.Length << 1) | 1);
        }
        else
        {
            frame[2] = (byte)(info.Length << 1);
            frame[3] = (byte)(info.Length >> 7);
        }
        info.CopyTo(frame.AsSpan(header));
        frame[^1] = Fcs(frame.AsSpan(0, fcsLength));
        return frame;
    }

    private static byte Fcs(ReadOnlySpan<byte> bytes)
    {
        int crc = 0xFF;
        foreach (byte b in bytes)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xE0 : crc >> 1;
            }
        }
        return (byte)(0xFF - crc);
    }
}
