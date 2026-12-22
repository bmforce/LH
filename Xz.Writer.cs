using System.Buffers.Binary;

namespace PythonTarFile.Compression;

internal static partial class Xz
{
    internal sealed class Writer : EncoderStream
    {
        private readonly Stream output;
        private readonly byte[] chunk = new byte[65536];
        private readonly List<(long Unpadded, long Uncompressed)> blocks = [];
        private int buffered;

        internal Writer(Stream output)
        {
            this.output = output;
            output.Write(Magic);
            WriteChecked([0, 4]);
        }

        protected override void Encode(ReadOnlySpan<byte> data)
        {
            while (!data.IsEmpty)
            {
                int count = Math.Min(data.Length, chunk.Length - buffered);
                data[..count].CopyTo(chunk.AsSpan(buffered));
                buffered += count;
                data = data[count..];
                if (buffered == chunk.Length)
                    WriteBlock();
            }
        }

        private void WriteBlock()
        {
            if (buffered == 0)
                return;
            var data = chunk.AsSpan(0, buffered);
            var compressed = LzmaEncoder.Encode(data);
            WriteChecked([2, 0, 0x21, 1, 8, 0, 0, 0]);
            Span<byte> header = stackalloc byte[6];
            BinaryPrimitives.WriteUInt16BigEndian(header[1..3], (ushort)(buffered - 1));
            int payload;
            if (compressed.Length + 3 < buffered)
            {
                header[0] = 0xe0;
                BinaryPrimitives.WriteUInt16BigEndian(header[3..5], (ushort)(compressed.Length - 1));
                header[5] = LzmaEncoder.Properties;
                output.Write(header);
                output.Write(compressed);
                payload = 6 + compressed.Length;
            }
            else
            {
                header[0] = 1;
                output.Write(header[..3]);
                output.Write(data);
                payload = 3 + buffered;
            }
            output.WriteByte(0);
            payload++;
            TarHeaders.Zeros(output, Padding(payload));
            Span<byte> checksum = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(checksum, ~Update64(ulong.MaxValue, data));
            output.Write(checksum);
            blocks.Add((12 + payload + 8, buffered));
            buffered = 0;
        }

        private void WriteChecked(ReadOnlySpan<byte> data)
        {
            output.Write(data);
            WriteUInt32(output, Crc32(data));
        }

        public override void Flush()
        {
            WriteBlock();
            output.Flush();
        }

        protected override void Finish()
        {
            WriteBlock();
            using var index = new MemoryStream();
            index.WriteByte(0);
            WriteVli(index, blocks.Count);
            foreach (var (unpadded, uncompressed) in blocks)
            {
                WriteVli(index, unpadded);
                WriteVli(index, uncompressed);
            }
            TarHeaders.Zeros(index, Padding(index.Length));
            WriteChecked(index.GetBuffer().AsSpan(0, (int)index.Length));

            Span<byte> footer = stackalloc byte[6];
            BinaryPrimitives.WriteUInt32LittleEndian(footer, checked((uint)(index.Length / 4)));
            footer[4] = 0;
            footer[5] = 4;
            WriteUInt32(output, Crc32(footer));
            output.Write(footer);
            output.Write("YZ"u8);
            output.Flush();
        }
    }
}
