using System.Numerics;

namespace PythonTarFile.Compression;

internal static partial class BZip2
{
    internal sealed class Writer : EncoderStream
    {
        private readonly Stream output;
        private readonly BitWriter writer;
        private readonly byte[] block = new byte[900000];
        private int length, run;
        private byte previous;
        private uint crc = uint.MaxValue;
        private uint combinedCrc;

        internal Writer(Stream output)
        {
            this.output = output;
            writer = new BitWriter(output);
            output.Write("BZh9"u8);
        }

        protected override void Encode(ReadOnlySpan<byte> data)
        {
            foreach (byte value in data)
            {
                if (run != 0 && (value != previous || run == 255))
                    FlushRun();
                previous = value;
                run++;
            }
        }

        private void FlushRun()
        {
            int encoded = run >= 4 ? 5 : run;
            if (length + encoded > block.Length)
                WriteBlock();

            block.AsSpan(length, Math.Min(run, 4)).Fill(previous);
            if (run >= 4)
                block[length + 4] = (byte)(run - 4);
            length += encoded;
            for (int i = 0; i < run; i++)
                crc = UpdateCrc(crc, previous);
            run = 0;
        }

        public override void Flush()
        {
            FlushRun();
            WriteBlock();
            output.Flush();
        }

        protected override void Finish()
        {
            FlushRun();
            WriteBlock();
            writer.Write(24, EndMagic1);
            writer.Write(24, EndMagic2);
            writer.Write(32, combinedCrc);
            writer.Align();
            output.Flush();
        }

        private void WriteBlock()
        {
            if (length == 0)
                return;
            var rotations = SortRotations(block.AsSpan(0, length));
            int origin = Array.IndexOf(rotations, 0);
            Span<int> alphabet = stackalloc int[256];
            Span<int> order = stackalloc int[256];
            Span<bool> used = stackalloc bool[256];
            used.Clear();
            for (int i = 0; i < length; i++)
                used[block[i]] = true;

            int symbols = 0;
            for (int value = 0; value < 256; value++)
                if (used[value])
                {
                    alphabet[value] = symbols;
                    order[symbols++] = value;
                }

            var codes = new List<int>(length + 1);
            int repeat = 0;
            foreach (int rotation in rotations)
            {
                int value = block[rotation == 0 ? length - 1 : rotation - 1];
                int position = alphabet[value];
                if (position == 0)
                {
                    repeat++;
                    continue;
                }
                AddRun(codes, repeat);
                repeat = 0;
                codes.Add(position + 1);
                for (int i = position; i > 0; i--)
                {
                    int moved = order[i - 1];
                    order[i] = moved;
                    alphabet[moved] = i;
                }
                order[0] = value;
                alphabet[value] = 0;
            }
            AddRun(codes, repeat);
            codes.Add(symbols + 1);

            var lengths = BuildLengths(codes, symbols + 2);
            var huffman = new Huffman(lengths);
            writer.Write(24, BlockMagic1);
            writer.Write(24, BlockMagic2);
            writer.Write(32, ~crc);
            writer.Write(1, 0);
            writer.Write(24, (uint)origin);
            WriteAlphabet(used);
            writer.Write(3, 2);
            int selectors = (codes.Count + GroupSize - 1) / GroupSize;
            writer.Write(15, (uint)selectors);
            for (int i = 0; i < selectors; i++)
                writer.Write(1, 0);
            WriteLengths(lengths);
            WriteLengths(lengths);
            foreach (int code in codes)
                writer.Write(lengths[code], (uint)huffman.Codes[code]);

            combinedCrc = BitOperations.RotateLeft(combinedCrc, 1) ^ ~crc;
            crc = uint.MaxValue;
            length = 0;
        }

        private void WriteLengths(int[] lengths)
        {
            int length = lengths[0];
            writer.Write(5, (uint)length);
            foreach (int nextLength in lengths)
            {
                while (length < nextLength)
                {
                    writer.Write(2, 2);
                    length++;
                }
                while (length > nextLength)
                {
                    writer.Write(2, 3);
                    length--;
                }
                writer.Write(1, 0);
            }
        }

        private void WriteAlphabet(ReadOnlySpan<bool> used)
        {
            Span<uint> pages = stackalloc uint[16];
            pages.Clear();
            uint mask = 0;
            for (int i = 0; i < 256; i++)
            {
                if (!used[i])
                    continue;
                pages[i / 16] |= 0x8000u >> (i % 16);
                mask |= 0x8000u >> (i / 16);
            }
            writer.Write(16, mask);
            foreach (uint page in pages)
                if (page != 0)
                    writer.Write(16, page);
        }

        private static void AddRun(List<int> codes, int count)
        {
            while (count > 0)
            {
                count--;
                codes.Add(count & 1);
                count >>= 1;
            }
        }

        private static int[] SortRotations(ReadOnlySpan<byte> bytes)
        {
            int length = bytes.Length;
            var order = new int[length];
            var ranks = new int[length];
            var newRanks = new int[length];
            var shifted = new int[length];
            var counts = new int[Math.Max(256, length)];
            for (int i = 0; i < length; i++)
                counts[bytes[i]]++;
            for (int i = 1; i < 256; i++)
                counts[i] += counts[i - 1];
            for (int i = length - 1; i >= 0; i--)
                order[--counts[bytes[i]]] = i;
            int classes = 1;
            for (int i = 1; i < length; i++)
            {
                if (bytes[order[i]] != bytes[order[i - 1]])
                    classes++;
                ranks[order[i]] = classes - 1;
            }

            for (int step = 1; step < length && classes < length; step <<= 1)
            {
                Array.Clear(counts, 0, classes);
                for (int i = 0; i < length; i++)
                {
                    int start = order[i] - step;
                    if (start < 0)
                        start += length;
                    shifted[i] = start;
                    counts[ranks[start]]++;
                }
                for (int i = 1; i < classes; i++)
                    counts[i] += counts[i - 1];
                for (int i = length - 1; i >= 0; i--)
                    order[--counts[ranks[shifted[i]]]] = shifted[i];
                classes = 1;
                newRanks[order[0]] = 0;
                for (int i = 1; i < length; i++)
                {
                    int current = order[i], previous = order[i - 1];
                    int currentSecond = current + step, previousSecond = previous + step;
                    if (currentSecond >= length)
                        currentSecond -= length;
                    if (previousSecond >= length)
                        previousSecond -= length;
                    if (ranks[current] != ranks[previous] || ranks[currentSecond] != ranks[previousSecond])
                        classes++;
                    newRanks[current] = classes - 1;
                }
                (ranks, newRanks) = (newRanks, ranks);
            }
            return order;
        }

        private static int[] BuildLengths(List<int> codes, int symbols)
        {
            var weights = Enumerable.Repeat(1, symbols).ToArray();
            foreach (int code in codes)
                weights[code]++;
            var lengths = new int[symbols];
            var parent = new int[2 * symbols - 1];
            while (true)
            {
                var queue = new PriorityQueue<int, int>();
                for (int i = 0; i < symbols; i++)
                    queue.Enqueue(i, weights[i]);
                for (int id = symbols; id < parent.Length; id++)
                {
                    queue.TryDequeue(out int left, out int leftWeight);
                    queue.TryDequeue(out int right, out int rightWeight);
                    parent[left] = parent[right] = id;
                    queue.Enqueue(id, leftWeight + rightWeight);
                }
                for (int i = 0; i < symbols; i++)
                {
                    int depth = 0;
                    for (int id = i; id != parent.Length - 1; id = parent[id])
                        depth++;
                    lengths[i] = depth;
                }
                if (lengths.Max() <= 20)
                    return lengths;

                for (int i = 0; i < weights.Length; i++)
                    weights[i] = (weights[i] + 1) / 2;
            }
        }
    }
}
