# SIPSorcery 6.2.4 in PitCrew

PitCrew's voice chat (WebRTC: ICE, DTLS/SRTP, SCTP) uses SIPSorcery. This folder is the library's source as PitCrew builds it.

## Why it is here as source

- **Origin:** `https://github.com/sipsorcery-org/sipsorcery`, tag `v6.2.4`, commit `a92c57441b8fb9aa5add38f58f71232c35ec3284`
  (24 April 2024). The folders `app`, `core`, `media`, `net` and `sys` are the tag's `src` folder unchanged, apart from the
  fixes listed below. `LICENSE.md` is the tag's licence, unchanged.
- **Licence:** 6.2.4 is the last release under the plain BSD-3-Clause licence (with the Apache-2.0 notice for the parts
  derived from jitsi-srtp). Later releases (10.x) add a use restriction to their licence. PitCrew is licensed under
  GPL-3.0, which does not allow further restrictions on top of it, so PitCrew cannot use those releases.
- **Security:** two advisories were fixed upstream only in releases that carry that restriction. PitCrew fixes them here
  with its own code, written from the advisories' descriptions, not copied from the restricted releases.
- **Left out:** the sample music (`media/Macroform_-_Simplicity.raw`) and test pattern (`media/testpattern.i420`) that the
  upstream package embeds; PitCrew does not use the sources that play them. The RTSP files stay excluded, as upstream.
- **Build:** `SIPSorcery.csproj` is PitCrew's own: net8.0 (used by the net10.0 projects), C# 12 (newer language versions
  bind some of this code's `Reverse()` calls differently), the upstream package references, assembly version 6.2.4.1.

## PitCrew's fixes (9 December 2026)

Every change is marked `PitCrew fix` in the code.

**GHSA-28gm-jrmw-xx93** (upstream fixed in 10.0.9): a small malformed UDP packet on the RTP/ICE port ended the media session.
- `net/RTP/RTPChannel.cs`, `UdpReceiver.DeliverPacket`: a packet whose handling throws (anything but a socket error) is
  logged and dropped; before, the receiver's catch-all closed the channel.
- `net/ICE/RtpIceChannel.cs`, `OnRTPPacketReceived`: packets shorter than an RTP header (12 bytes) are dropped before the
  second byte is read; a TURN data indication without data or peer address, and a STUN packet that does not parse, are
  dropped.
- `net/STUN/STUNAttributes/STUNAttribute.cs`, `ParseMessageAttributes`: stops when fewer than four bytes are left for an
  attribute header; skips an attribute shorter than its type needs (`MinimumValueLength`: 8 for addresses, 4 for change
  request, error code and connection id).
- `net/STUN/STUNAttributes/STUNErrorCodeAttribute.cs`: reads the class and number as single bytes (a four-byte error code
  without a reason phrase threw).
- `net/STUN/STUNMessage.cs`, `ParseSTUNMessage`: a buffer shorter than the 20-byte header is not a STUN message; a null
  attribute list no longer replaces the empty one.

**GHSA-jwjp-4649-v8jp** (upstream fixed in 10.0.14): an SCTP SACK chunk whose gap-block and duplicate-TSN counts point past
its end was read out of bounds, which ended the SCTP association and every data channel on it.
- `net/SCTP/Chunks/SctpSackChunk.cs`, `ParseChunk`: refuses a chunk shorter than its fixed parameters, and one whose counts
  need more bytes than the chunk declares or the buffer holds (`ApplicationException`, which the receive loop treats as one
  bad packet).
- `net/WebRTC/RTCSctpTransport.cs`, `DoReceive`: a parse error that still escapes (index, argument, cast, null) drops the
  packet instead of ending the receive loop.

## Tests

`tools/sipsorcery-fix-test` (in `tools/run-checks.ps1`): short and malformed STUN attributes, five hostile packets sent to a
live RTP/ICE channel on 127.0.0.1 followed by a real RTP packet that must still arrive, and SACK chunks with counts that do
not fit. Run against the unpatched 6.2.4 package the same test fails (and crashes on the error code). The two-peer WebRTC
test is `tools/linux-platform-test/WebRtcLoopbackTest` (Linux only).

## Updating

Do not move to SIPSorcery 7 or later without reading its licence: from some release on it carries the use restriction.
New advisories for 6.x need their own fix here.
