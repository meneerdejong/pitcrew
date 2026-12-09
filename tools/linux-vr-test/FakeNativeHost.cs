using System.Buffers.Binary;
using System.Text;

// Explicit protocol simulator for an actual owned child process, not OpenVR/SteamVR.
internal static class FakeNativeHost
{
    public static async Task<int> Run(string mode)
    {
        File.WriteAllText("owned-child.pid", Environment.ProcessId.ToString());
        using var input = Console.OpenStandardInput(); using var output = Console.OpenStandardOutput();
        long generation = 1;
        while (true)
        {
            byte[] header = new byte[24];
            try { await input.ReadExactlyAsync(header); } catch (EndOfStreamException) { return 0; }
            uint command = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8));
            int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(12));
            if (length < 0 || length > 17 * 1024 * 1024) return 2;
            byte[] payload = new byte[length]; await input.ReadExactlyAsync(payload);
            if (mode == "hang-poll" && command == 7) { await Task.Delay(Timeout.Infinite); return 3; }
            if (mode == "stderr-flood" && command == 1) await Console.Error.WriteAsync(new string('x', 180000));
            byte[] body = [];
            int error = 0, nativeError = 0;
            byte[] message = [];
            if (command == 1)
            {
                if (length != 32) return 4;
                generation = BinaryPrimitives.ReadInt64LittleEndian(payload);
                if (mode == "native-error") { error = -101; nativeError = 108; message = Encoding.UTF8.GetBytes("controlled missing headset"); }
            }
            else if (command == 4)
            {
                generation = BinaryPrimitives.ReadInt64LittleEndian(payload);
                body = new byte[8]; BinaryPrimitives.WriteInt64LittleEndian(body, mode == "old-clear-ack" ? generation - 1 : generation);
            }
            else if (command is 5 or 6) File.WriteAllBytes("last-frame-payload.bin", payload);
            else if (command == 10) File.WriteAllBytes("last-keyboard-cancel.bin", payload);
            else if (command == 7)
            {
                body = new byte[mode == "trailing-poll" ? 9 : 8];
                BinaryPrimitives.WriteUInt32LittleEndian(body, 7);
                BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(4), mode == "oversized-event-count" ? 129u : 0u);
                if (mode is "keyboard-event" or "leave-event" or "malformed-utf8")
                {
                    using var stream = new MemoryStream(); using var writer = new BinaryWriter(stream, Encoding.UTF8);
                    writer.Write(7u); writer.Write(1u); writer.Write(mode == "leave-event" ? 5u : 10u); writer.Write(generation); writer.Write(777L);
                    writer.Write(0f); writer.Write(0f); writer.Write(0f); writer.Write(0); writer.Write(0);
                    byte[] text = mode == "malformed-utf8" ? [0xc0, 0xaf] : mode == "keyboard-event" ? Encoding.UTF8.GetBytes("fixture keyboard") : []; writer.Write(text.Length); writer.Write(text);
                    body = stream.ToArray();
                }
            }
            byte[] response = new byte[12 + message.Length + body.Length];
            BinaryPrimitives.WriteInt32LittleEndian(response, error); BinaryPrimitives.WriteInt32LittleEndian(response.AsSpan(4), nativeError);
            BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(8), (uint)message.Length); message.CopyTo(response, 12); body.CopyTo(response, 12 + message.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(header, mode == "bad-magic" && command == 1 ? 0u : 0x56524350u);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), 3);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), command | 0x80000000u);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), mode == "oversized-reply" && command == 1 ? uint.MaxValue : (uint)response.Length);
            if (mode == "wrong-sequence" && command == 1) BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(16), BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(16)) + 1);
            if (mode == "half-header" && command == 7)
            {
                await output.WriteAsync(header.AsMemory(0, 8)); await output.FlushAsync();
                await Task.Delay(Timeout.Infinite); return 5;
            }
            await output.WriteAsync(header); await output.WriteAsync(response); await output.FlushAsync();
            if (command == 9) return 0;
        }
    }
}
