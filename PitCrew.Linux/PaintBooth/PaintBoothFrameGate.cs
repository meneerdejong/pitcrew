using System.Text.Json;

namespace PitCrewSharp.LinuxApp.PaintBooth;

/// <summary>Pause the demo's animation callbacks while its retained WebView is hidden.</summary>
internal static class PaintBoothFrameGate
{
    internal static string Script(Uri origin, bool paused, long revision)
    {
        var ownOrigin = JsonSerializer.Serialize(origin.GetLeftPart(UriPartial.Authority));
        return $$"""
            (() => {
              if (location.origin !== {{ownOrigin}}) return false;
              if (!window.__pitcrewFrameGate) {
                const nativeRequest = window.requestAnimationFrame.bind(window);
                const nativeCancel = window.cancelAnimationFrame.bind(window);
                const queued = new Map();
                let nextId = -1, stopped = false;
                function schedule(id, item) {
                  if (item.native !== null) return;
                  item.native = nativeRequest(time => {
                    item.native = null;
                    if (!queued.has(id) || stopped) return;
                    queued.delete(id);
                    item.callback(time);
                  });
                }
                window.requestAnimationFrame = callback => {
                  const id = nextId--;
                  const item = { callback, native: null };
                  queued.set(id, item);
                  if (!stopped) schedule(id, item);
                  return id;
                };
                window.cancelAnimationFrame = id => {
                  const item = queued.get(id);
                  if (!item) { nativeCancel(id); return; }
                  queued.delete(id);
                  if (item.native !== null) nativeCancel(item.native);
                };
                window.__pitcrewFrameGate = {
                  revision: -1,
                  apply(revision, pause) {
                    if (revision < this.revision) return;
                    this.revision = revision;
                    if (stopped === pause) return;
                    stopped = pause;
                    for (const [id, item] of queued) {
                      if (stopped) {
                        if (item.native !== null) nativeCancel(item.native);
                        item.native = null;
                      } else schedule(id, item);
                    }
                  }
                };
              }
              window.__pitcrewFrameGate.apply({{revision}}, {{(paused ? "true" : "false")}});
              return true;
            })()
            """;
    }
}
