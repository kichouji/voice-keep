using System.Buffers.Binary;

namespace VoiceKeep.Infrastructure;

/// <summary>
/// Corrects Concentus.Oggfile 1.0.7's empty EOS packet and sets Opus delay/end trimming.
/// Keeps its encoding and page muxing; modifies only header metadata and checksums.
/// Memory usage is bounded by two Ogg pages, independent of recording duration.
/// </summary>
internal static class OggOpusFinalizer
{
    public static void Complete(Stream stream, long samplesAt16k, int preSkipAt48k)
    {
        stream.Position = 0;
        byte[] head = ReadPage(stream);
        int headPayload = 27 + head[26];
        if (head.Length - headPayload != 19 || !head.AsSpan(headPayload, 8).SequenceEqual("OpusHead"u8))
            throw new InvalidDataException("Opusヘッダーが不正です。");

        byte[]? previous = null;
        long previousOffset = 0;
        long previousGranule = 0;
        bool foundEnd = false;
        while (stream.Position < stream.Length)
        {
            long offset = stream.Position;
            byte[] page = ReadPage(stream);
            if ((page[5] & 4) != 0)
            {
                if (page.Length != 28 || page[26] != 1 || page[27] != 0 || previous is null || stream.Position != stream.Length)
                    throw new InvalidDataException("想定外のOgg終端です。ファイルを確定できません。");
                long endGranule = checked(samplesAt16k * 3 + preSkipAt48k);
                long encodedEnd = BinaryPrimitives.ReadInt64LittleEndian(previous.AsSpan(6));
                if (endGranule < previousGranule || endGranule > encodedEnd)
                    throw new InvalidDataException("Opus終端のサンプル位置が不正です。");
                previous[5] |= 4;
                BinaryPrimitives.WriteInt64LittleEndian(previous.AsSpan(6), endGranule);
                SetChecksum(previous);
                stream.Position = previousOffset;
                stream.Write(previous);
                stream.SetLength(previousOffset + previous.Length);
                foundEnd = true;
                break;
            }
            if (previous is not null) previousGranule = BinaryPrimitives.ReadInt64LittleEndian(previous.AsSpan(6));
            previous = page;
            previousOffset = offset;
        }
        if (!foundEnd) throw new InvalidDataException("Ogg終端が見つかりません。");

        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(headPayload + 10), checked((ushort)preSkipAt48k));
        SetChecksum(head);
        stream.Position = 0;
        stream.Write(head);
        stream.Position = stream.Length;
        stream.Flush();
    }

    private static byte[] ReadPage(Stream stream)
    {
        var header = new byte[27];
        stream.ReadExactly(header);
        if (!header.AsSpan(0, 4).SequenceEqual("OggS"u8) || header[4] != 0)
            throw new InvalidDataException("Oggページが不正です。");
        var lacing = new byte[header[26]];
        stream.ReadExactly(lacing);
        int payloadSize = 0;
        foreach (byte size in lacing) payloadSize += size;
        var page = new byte[27 + lacing.Length + payloadSize];
        header.CopyTo(page, 0);
        lacing.CopyTo(page, 27);
        stream.ReadExactly(page.AsSpan(27 + lacing.Length));
        return page;
    }

    private static void SetChecksum(byte[] page)
    {
        page.AsSpan(22, 4).Clear();
        uint crc = 0;
        foreach (byte value in page)
        {
            crc ^= (uint)value << 24;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc << 1) ^ ((crc & 0x80000000) != 0 ? 0x04c11db7u : 0u);
        }
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(22), crc);
    }
}
