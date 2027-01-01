namespace BlrClientUpdate.Protocol;

/// <summary>Decompresses LZO1X, the compression of the game's packages.</summary>
public static class Lzo
{
    /// <summary>Fills <paramref name="output"/> exactly. Throws <see cref="InvalidDataException"/> or an index exception for bad data.</summary>
    public static void Decompress(ReadOnlySpan<byte> input, Span<byte> output)
    {
        int ip = 0;
        int op = 0;
        int trailing = 0;
        bool afterLiterals = false;
        if (input[0] > 17)
        {
            int count = input[ip++] - 17;
            input.Slice(ip, count).CopyTo(output);
            ip += count;
            op += count;
            trailing = count < 4 ? count : 0;
            afterLiterals = count >= 4;
        }

        while (true)
        {
            int code = input[ip++];
            int length;
            int distance;
            int tail;
            if (code >= 64)
            {
                length = (code >> 5) + 1;
                distance = 1 + ((code >> 2) & 7) + (input[ip++] << 3);
                tail = code & 3;
            }
            else if (code >= 16)
            {
                int mask = code >= 32 ? 31 : 7;
                length = (code & mask) == 0 ? LongLength(input, ref ip, mask) + 2 : (code & mask) + 2;
                int word = input[ip] | (input[ip + 1] << 8);
                ip += 2;
                tail = word & 3;
                distance = (word >> 2) + (code >= 32 ? 1 : (code & 8) << 11);
                if (code < 32)
                {
                    if (distance == 0)
                    {
                        break;
                    }

                    distance += 0x4000;
                }
            }
            else if (trailing == 0 && !afterLiterals)
            {
                length = (code == 0 ? LongLength(input, ref ip, 15) : code) + 3;
                input.Slice(ip, length).CopyTo(output[op..]);
                ip += length;
                op += length;
                afterLiterals = true;
                continue;
            }
            else
            {
                length = afterLiterals ? 3 : 2;
                distance = (afterLiterals ? 0x801 : 1) + (code >> 2) + (input[ip++] << 2);
                tail = code & 3;
            }

            for (int end = op + length; op < end; op++)
            {
                output[op] = output[op - distance];
            }

            input.Slice(ip, tail).CopyTo(output[op..]);
            ip += tail;
            op += tail;
            trailing = tail;
            afterLiterals = false;
        }

        if (op != output.Length)
        {
            throw new InvalidDataException();
        }
    }

    private static int LongLength(ReadOnlySpan<byte> input, ref int ip, int length)
    {
        while (input[ip] == 0)
        {
            length += 255;
            ip++;
        }

        return length + input[ip++];
    }
}
