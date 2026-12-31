using System.Buffers.Binary;
using System.Security.Cryptography;

namespace ShadowsocksUriGenerator.Probing;

internal static class DnsMessage
{
    // RD, one question for NS IN at the root.
    public static byte[] Query()
    {
        byte[] query = [0, 0, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 2, 0, 1];
        RandomNumberGenerator.Fill(query.AsSpan(0, 2));
        return query;
    }

    public static bool IsReply(ReadOnlySpan<byte> query, ReadOnlySpan<byte> reply)
    {
        // QR must be set, the opcode and reserved bit clear. Any RCODE is fine.
        if (reply.Length < query.Length || !reply[..2].SequenceEqual(query[..2]) ||
            (reply[2] & 0xf8) != 0x80 || (reply[3] & 0x40) != 0 || Read(reply, 4) != 1 ||
            !reply.Slice(12, 5).SequenceEqual(query[12..]))
            return false;

        int offset = query.Length;
        int records = Read(reply, 6) + Read(reply, 8) + Read(reply, 10);
        for (int i = 0; i < records; i++)
        {
            if (!SkipName(reply, ref offset) || reply.Length - offset < 10)
                return false;
            int type = Read(reply, offset);
            int end = offset + 10 + Read(reply, offset + 8);
            if (end > reply.Length)
                return false;
            offset += 10;
            if (type == 2 && (!SkipName(reply[..end], ref offset) || offset != end))
                return false;
            offset = end;
        }
        return offset == reply.Length;
    }

    private static int Read(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16BigEndian(data[offset..]);

    private static bool SkipName(ReadOnlySpan<byte> data, ref int offset)
    {
        int cursor = offset, limit = data.Length, length = 0;
        bool compressed = false;
        while (cursor < limit)
        {
            int size = data[cursor++];
            if (size == 0)
            {
                if (!compressed)
                    offset = cursor;
                return true;
            }
            if (size >= 192)
            {
                if (cursor == limit)
                    return false;
                int pointer = (size & 63) << 8 | data[cursor];
                if (!compressed)
                    offset = cursor + 1;
                // A pointer must refer to a name ending before this pointer.
                limit = cursor - 1;
                if (pointer < 12 || pointer >= limit)
                    return false;
                cursor = pointer;
                compressed = true;
                continue;
            }
            length += size + 1;
            if (size > 63 || length >= 255)
                return false;
            cursor += size;
        }
        return false;
    }
}
