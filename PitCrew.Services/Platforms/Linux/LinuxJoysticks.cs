#if !WINDOWS
using System.Security.Cryptography;
using System.Text;

namespace PitCrewSharp.Services;

internal sealed class LinuxJoystick : IDisposable
{
    private IntPtr _handle;
    internal Guid Id { get; }
    internal string Name { get; }
    internal int ButtonCount { get; }
    internal int InstanceId { get; }
    internal bool Attached => _handle != IntPtr.Zero && SdlNative.SDL_JoystickGetAttached(_handle) != 0;

    internal LinuxJoystick(int index)
    {
        _handle = SdlNative.SDL_JoystickOpen(index);
        if (_handle == IntPtr.Zero) throw SdlNative.Error("Cannot open controller (check evdev permissions)");
        try
        {
            Name = SdlNative.Text(SdlNative.SDL_JoystickName(_handle));
            ButtonCount = Math.Max(0, SdlNative.SDL_JoystickNumButtons(_handle));
            InstanceId = SdlNative.SDL_JoystickInstanceID(_handle);
            var hardware = SdlNative.SDL_JoystickGetGUID(_handle);
            string serial = SdlNative.Text(SdlNative.SDL_JoystickGetSerial(_handle));
            Id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"{hardware.First:x16}{hardware.Second:x16}:{Name}:{serial}"))[..16]);
        }
        catch { Dispose(); throw; }
    }

    internal bool[] Buttons()
    {
        var result = new bool[ButtonCount];
        if (!Attached) return result;
        for (int i = 0; i < result.Length; i++) result[i] = SdlNative.SDL_JoystickGetButton(_handle, i) != 0;
        return result;
    }

    internal static List<LinuxJoystick> OpenAll()
    {
        SdlNative.EnsureJoysticks();
        var result = new List<LinuxJoystick>();
        lock (SdlNative.Gate)
        {
            SdlNative.SDL_JoystickUpdate();
            for (int i = 0; i < SdlNative.SDL_NumJoysticks(); i++)
            {
                try
                {
                    var joystick = new LinuxJoystick(i);
                    if (joystick.ButtonCount == 0) joystick.Dispose(); else result.Add(joystick);
                }
                catch (InvalidOperationException ex) { AppLog.Sync.Append($"Controller: {ex.Message}{Environment.NewLine}"); }
            }
        }
        return result;
    }

    public void Dispose()
    {
        if (_handle == IntPtr.Zero) return;
        SdlNative.SDL_JoystickClose(_handle); _handle = IntPtr.Zero;
    }
}
#endif
