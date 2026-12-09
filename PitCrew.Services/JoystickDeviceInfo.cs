namespace PitCrewSharp.Services
{
    /// <summary>A game controller with buttons, as push-to-talk lists them for binding.</summary>
    public class JoystickDeviceInfo
    {
        public Guid DeviceGuid { get; set; }
        public string Name { get; set; } = "";
        public int ButtonCount { get; set; }
    }
}
