using System.Buffers.Binary;

namespace ScreenSync.Core;

public static class Ddp
{
    public const int Port = 4048;
    public const int LedsPerPacket = 480; // 1440 payload bytes, below typical Ethernet MTU.
    public static int WritePacket(Span<byte> destination, ReadOnlySpan<Rgb> colors, int firstLed, byte sequence, bool push)
    {
        if (colors.IsEmpty || colors.Length > LedsPerPacket || firstLed < 0) throw new ArgumentOutOfRangeException(nameof(colors));
        int length = colors.Length * 3;
        if (destination.Length < length + 10) throw new ArgumentException("Packet buffer is too small.");
        destination[0] = (byte)(0x40 | (push ? 1 : 0)); // Version 1; PUSH only on final packet.
        destination[1] = (byte)(sequence & 15);
        destination[2] = 1; // RGB24
        destination[3] = 1; // Default display
        BinaryPrimitives.WriteUInt32BigEndian(destination[4..8], checked((uint)firstLed * 3));
        BinaryPrimitives.WriteUInt16BigEndian(destination[8..10], (ushort)length);
        for (int i = 0; i < colors.Length; i++)
        { destination[10 + i * 3] = colors[i].R; destination[11 + i * 3] = colors[i].G; destination[12 + i * 3] = colors[i].B; }
        return length + 10;
    }
}
