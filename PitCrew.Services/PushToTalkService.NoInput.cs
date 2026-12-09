#if !WINDOWS
namespace PitCrewSharp.Services
{
    /// <summary>
    /// The Linux implementation uses real SDL2 controllers, X11 keys and focused Wayland frontend input.
    /// Its implementation is in Platforms/Linux/LinuxPushToTalk.cs; this file retains the platform selection.
    /// </summary>
    public sealed partial class PushToTalkService { }
}
#endif
