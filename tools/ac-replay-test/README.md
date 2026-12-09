# AC-family replay checks

```powershell
dotnet run --project tools\ac-replay-test -c Debug
```

The offline suite maps the actual AC and EVO byte layouts, verifies focused GUID coordinates, distinguishes ACC graphics
from AC's incompatible layout, and exercises ACC protocol-4 datagrams plus a real local UDP registration exchange. It does
not launch a game or contact production. Its temporary configuration and fake passwords belong only to the loopback test.

AC supplies a native replay multiplier and picture coordinates, but no identity for the camera car or named race field.
EVO supplies a focused GUID and world coordinates, but no named/classified opponents. Their shared-memory player physics
has not been qualified as replay-camera physics, so technical replay capabilities are deliberately false.

ACC's optional broadcaster uses an **already enabled**
`Documents\Assetto Corsa Competizione\Config\broadcasting.json` (`updListenerPort` and `connectionPassword`). PitCrew reads
it without changing it, registers without the command password and sends only entry-list/track-data requests. With this
source it obtains actual replay time, focus, track length and named/ranked cars. Without it, the shared-memory fallback
still recognises replay and supplies anonymous positions; unused native fields do not become a replay clock or track length.

Native references: Kunos Shared Memory v1.8.12, available from the
[official ACC documentation thread](https://www.assettocorsa.net/forum/index.php?threads/acc-shared-memory-documentation.59965/),
and Kunos Broadcasting SDK protocol 4 (`sdk/broadcasting` in the game; reviewed through the
[SDK mirror](https://github.com/framf0rt/ACCBroadcastingTool-Modified/tree/master/ksBroadcastingNetwork)).
The official PDF is also preserved in the
[PyAccSharedMemory mirror](https://github.com/rrennoir/PyAccSharedMemory/blob/master/ACCSharedMemoryDocumentationV1.8.12.pdf).
Offsets and protocol fixtures are verified; real replay export behaviour still needs in-game qualification.
