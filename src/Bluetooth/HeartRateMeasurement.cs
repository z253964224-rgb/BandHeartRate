using System.Buffers.Binary;

namespace BandHeartRate.Bluetooth;

internal static class HeartRateMeasurement
{
    // 0x2A37: flags, heart rate, optional energy expended and RR intervals.
    // Only the mandatory prefix is needed. Ignore extra fields, never read a partial rate.
    public static bool TryParse(ReadOnlySpan<byte> value, out ushort bpm)
    {
        bpm = 0;
        if (value.Length < 2) return false;
        if ((value[0] & 0x01) == 0)
        {
            bpm = value[1];
            return true;
        }
        if (value.Length < 3) return false;
        bpm = BinaryPrimitives.ReadUInt16LittleEndian(value[1..]);
        return true;
    }
}
