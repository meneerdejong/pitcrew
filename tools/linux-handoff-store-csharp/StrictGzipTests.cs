using System.IO.Compression;
using PitCrewSharp.Services.Desktop;

internal static class StrictGzipTests
{
    internal static int Run()
    {
        int count = 0;
        foreach (int length in new[] { 0, 1, 100, 81919, 81920, 81921, 163871 })
        foreach (int chunk in new[] { 7, 81920 })
        {
            var bytes = new byte[length]; new Random(length).NextBytes(bytes);
            using var compressed = new MemoryStream();
            using (var writer = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true)) writer.Write(bytes);
            var wire = length == 0 ? Convert.FromHexString("1F8B080000000000000303000000000000000000") : compressed.ToArray();
            using var source = new ShortReadStream(wire, chunk);
            using var decoder = new LinuxStrictGzipStream(source);
            using var actual = new MemoryStream(); var buffer = new byte[37]; int read, iterations = 0;
            while ((read = decoder.Read(buffer)) != 0)
            {
                actual.Write(buffer, 0, read);
                if (length == 81921 && chunk == 81920 && ++iterations % 200 == 0)
                    GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            }
            if (!actual.ToArray().SequenceEqual(bytes)) throw new Exception("Strict gzip changed data at buffer boundary");
            Console.WriteLine($"PASS strict gzip roundtrip {length} bytes with {chunk}-byte input chunks"); count++;
        }
        var broken = ArchiveHeaderTests.Deflate("data"u8.ToArray()); broken[^8] ^= 1;
        using (var decoder = new LinuxStrictGzipStream(new MemoryStream(broken)))
        {
            try { decoder.CopyTo(Stream.Null); throw new Exception("Corrupt gzip succeeded"); }
            catch (InvalidDataException) { }
            try { decoder.ReadByte(); throw new Exception("Failed gzip decoder accepted a retry"); }
            catch (InvalidDataException) { Console.WriteLine("PASS gzip failure remains sticky on retry"); count++; }
        }
        return count;
    }
    private sealed class ShortReadStream(byte[] bytes, int chunk) : Stream
    {
        private readonly MemoryStream source = new(bytes, writable: false);
        public override int Read(byte[] buffer, int offset, int count) => source.Read(buffer, offset, Math.Min(count, chunk));
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { } public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException(); public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }
}
