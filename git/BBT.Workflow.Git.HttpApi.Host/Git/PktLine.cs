using System.Text;

namespace BBT.Workflow.Git;

/// <summary>
/// The pkt-line framing of the git wire protocol: four hex digits of length (including themselves)
/// followed by the payload; <c>0000</c> is a flush.
/// </summary>
public static class PktLine
{
    /// <summary>The flush packet.</summary>
    public static readonly byte[] Flush = "0000"u8.ToArray();

    /// <summary>Largest payload of one packet.</summary>
    public const int MaxPayload = 65516;

    /// <summary>Frames <paramref name="payload"/> as one packet.</summary>
    public static byte[] Encode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxPayload)
            throw new ArgumentException("pkt-line payload too large.", nameof(payload));

        var packet = new byte[payload.Length + 4];
        Encoding.ASCII.GetBytes((payload.Length + 4).ToString("x4"), packet);
        payload.CopyTo(packet.AsSpan(4));
        return packet;
    }

    /// <summary>Frames <paramref name="text"/> (UTF-8) as one packet.</summary>
    public static byte[] Encode(string text) => Encode(Encoding.UTF8.GetBytes(text));

    /// <summary>Frames <paramref name="payload"/> for a side-band channel (1 data, 2 progress, 3 error).</summary>
    public static byte[] EncodeSideBand(byte band, ReadOnlySpan<byte> payload)
    {
        var framed = new byte[payload.Length + 1];
        framed[0] = band;
        payload.CopyTo(framed.AsSpan(1));
        return Encode(framed);
    }

    /// <summary>
    /// Reads packets from the start of <paramref name="data"/> up to and including the first flush.
    /// </summary>
    /// <returns>The payloads read and the offset of the first byte after the flush.</returns>
    /// <exception cref="FormatException">The data is not pkt-line framed or has no flush.</exception>
    public static (List<byte[]> Lines, int Consumed) ReadUntilFlush(ReadOnlySpan<byte> data)
    {
        var lines = new List<byte[]>();
        var offset = 0;
        while (true)
        {
            if (data.Length - offset < 4)
                throw new FormatException("Truncated pkt-line stream.");

            var header = Encoding.ASCII.GetString(data.Slice(offset, 4));
            if (!int.TryParse(header, System.Globalization.NumberStyles.HexNumber, null, out var length))
                throw new FormatException("Malformed pkt-line length.");

            if (length == 0)
                return (lines, offset + 4);

            if (length < 4 || offset + length > data.Length)
                throw new FormatException("Malformed pkt-line.");

            lines.Add(data.Slice(offset + 4, length - 4).ToArray());
            offset += length;
        }
    }
}
