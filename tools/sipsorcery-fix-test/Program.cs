// PitCrew's own fixes in vendor/SIPSorcery (SIPSorcery 6.2.4, 9 December 2026), checked against what the two advisories
// describe, without the network beyond 127.0.0.1:
//   GHSA-28gm-jrmw-xx93  a short or malformed packet on the RTP/ICE port ended the media session;
//   GHSA-jwjp-4649-v8jp  an SCTP SACK chunk whose counts point past its end was read out of bounds.
//   dotnet run --project tools/sipsorcery-fix-test
using System.Net;
using System.Net.Sockets;
using SIPSorcery.Net;

int failed = 0, passed = 0;
void Check(bool ok, string what)
{
    if (ok) passed++; else failed++;
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}");
}
bool Throws<T>(Action a) where T : Exception
{
    try { a(); return false; }
    catch (T) { return true; }
}

byte[] Stun(ushort type, params (ushort Type, byte[] Value)[] attributes)
{
    var body = new List<byte>();
    foreach (var (t, v) in attributes)
    {
        body.Add((byte)(t >> 8)); body.Add((byte)t);
        body.Add((byte)(v.Length >> 8)); body.Add((byte)v.Length);
        body.AddRange(v);
        while (body.Count % 4 != 0) body.Add(0);
    }
    var msg = new List<byte> { (byte)(type >> 8), (byte)type, (byte)(body.Count >> 8), (byte)body.Count, 0x21, 0x12, 0xA4, 0x42 };
    msg.AddRange(Enumerable.Range(1, 12).Select(i => (byte)i));
    msg.AddRange(body);
    return msg.ToArray();
}

// ── STUN parsing ──
const ushort XorMappedAddress = 0x0020, ErrorCode = 0x0009, Username = 0x0006;
for (int len = 0; len < 8; len++)
{
    var buffer = Stun(0x0101, (XorMappedAddress, new byte[len]), (Username, "pitcrew"u8.ToArray()));
    STUNMessage? parsed = null;
    bool threw = false;
    try { parsed = STUNMessage.ParseSTUNMessage(buffer, buffer.Length); } catch (Exception) { threw = true; }
    Check(!threw && parsed != null && parsed.Attributes.All(a => a.AttributeType != STUNAttributeTypesEnum.XORMappedAddress)
          && parsed.Attributes.Any(a => a.AttributeType == STUNAttributeTypesEnum.Username),
        $"an XOR-MAPPED-ADDRESS of {len} bytes is skipped, the attributes after it are still read");
}
{
    var ok = Stun(0x0101, (XorMappedAddress, new byte[] { 0, 1, 0x31, 0x2B, 0xE1, 0xBA, 0xA5, 0x43 }));
    var parsed = STUNMessage.ParseSTUNMessage(ok, ok.Length);
    Check(parsed?.Attributes.OfType<STUNXORAddressAttribute>().SingleOrDefault() is { Port: 4153 },
        "a proper XOR-MAPPED-ADDRESS still parses (port 4153)");
    var err = Stun(0x0111, (ErrorCode, new byte[] { 0, 0, 4, 1 }));
    var errMsg = STUNMessage.ParseSTUNMessage(err, err.Length);
    Check(errMsg?.Attributes.OfType<STUNErrorCodeAttribute>().SingleOrDefault() is { ErrorClass: 4, ErrorNumber: 1 },
        "a four-byte error code without a reason phrase parses (401)");
    var cut = Stun(0x0101, (Username, "pitcrew"u8.ToArray()));
    cut[3] += 4;   // the header claims an attribute more than the buffer has room for
    var cutBuffer = cut.Concat(new byte[] { 0x00, 0x20 }).ToArray();
    Check(!Throws<Exception>(() => STUNMessage.ParseSTUNMessage(cutBuffer, cutBuffer.Length)),
        "two bytes left after the last attribute (no room for a header) end the parsing without an exception");
    Check(STUNMessage.ParseSTUNMessage(new byte[] { 0, 1, 0, 0, 0x21, 0x12, 0xA4, 0x42, 1, 2, 3, 4 }, 12) == null,
        "a 12-byte packet is too short for a STUN message: null, not an exception");
}

// ── The RTP/ICE port: malformed packets are dropped, the session stays up ──
{
    var channel = new RtpIceChannel(IPAddress.Loopback, RTCIceComponent.rtp);
    int delivered = 0;
    channel.OnRTPDataReceived += (_, _, packet) => Interlocked.Increment(ref delivered);
    string? closedFor = null;
    channel.OnClosed += reason => closedFor = reason;
    channel.Start();
    using var sender = new UdpClient(AddressFamily.InterNetwork);
    var target = new IPEndPoint(IPAddress.Loopback, channel.RTPPort);
    var hostile = new List<byte[]>
    {
        new byte[] { 0x00 },                                      // 1 byte: the advisory's packet
        new byte[] { 0x00, 0x17 },                                // a TURN data indication cut to 2 bytes
        Stun(0x0017),                                             // a data indication without data or peer address
        Stun(0x0001, (XorMappedAddress, new byte[3])),            // a binding request with a 3-byte address
        new byte[] { 0x01, 0x01, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, // 14 bytes that look like STUN
    };
    foreach (var packet in hostile) sender.Send(packet, packet.Length, target);
    var rtp = new byte[] { 0x80, 0x60, 0, 1, 0, 0, 0, 1, 0, 0, 0, 7, 0xAA };   // a real-looking RTP packet after them
    Thread.Sleep(300);
    sender.Send(rtp, rtp.Length, target);
    for (int i = 0; i < 40 && Volatile.Read(ref delivered) == 0; i++) Thread.Sleep(50);
    Check(!channel.IsClosed && closedFor == null, $"five malformed packets did not close the channel{(closedFor != null ? $" (closed: {closedFor})" : "")}");
    Check(Volatile.Read(ref delivered) == 1, $"the RTP packet after them still arrives (delivered {delivered})");
    channel.Close("test done");
}

// ── SCTP SACK chunks ──
byte[] Sack(ushort declaredLength, ushort gaps, ushort duplicates, int bodyBytes)
{
    var chunk = new List<byte> { 3, 0, (byte)(declaredLength >> 8), (byte)declaredLength, 0, 0, 0, 9, 0, 1, 0, 0,
        (byte)(gaps >> 8), (byte)gaps, (byte)(duplicates >> 8), (byte)duplicates };
    chunk.AddRange(Enumerable.Range(0, bodyBytes).Select(i => (byte)(i % 7)));
    return chunk.ToArray();
}
{
    var receiveBuffer = new byte[262144];
    var hostile = Sack(16, 0xFFFF, 0, 0);
    Buffer.BlockCopy(hostile, 0, receiveBuffer, 0, hostile.Length);
    Check(Throws<ApplicationException>(() => SctpSackChunk.ParseChunk(receiveBuffer, 0)),
        "a 16-byte SACK claiming 65535 gap blocks is refused as one bad packet (ApplicationException), not read past its end");
    var stale = Sack(16, 2, 1, 0);
    Buffer.BlockCopy(stale, 0, receiveBuffer, 0, stale.Length);
    Check(Throws<ApplicationException>(() => SctpSackChunk.ParseChunk(receiveBuffer, 0)),
        "small counts that do not fit the chunk are refused too (they read stale bytes of an earlier packet)");
    var tooShort = Sack(12, 0, 0, 0);
    Check(Throws<ApplicationException>(() => SctpSackChunk.ParseChunk(tooShort, 0)),
        "a SACK shorter than its fixed parameters is refused");
    var good = Sack(16 + 2 * 4 + 4, 2, 1, 2 * 4 + 4);
    var parsed = SctpSackChunk.ParseChunk(good, 0);
    Check(parsed.GapAckBlocks.Count == 2 && parsed.DuplicateTSN.Count == 1, "a SACK whose counts fit still parses: 2 gap blocks, 1 duplicate");
}

Console.WriteLine($"{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;
