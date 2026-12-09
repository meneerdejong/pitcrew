using System;
using System.Runtime.InteropServices;
using OVRSharp;
using Valve.VR;

namespace PitCrewSharp.Services
{
    /// <summary>
    /// Manages SteamVR overlays for PitCrew.
    /// Creates a world-locked overlay (fixed position in 3D space) and a dashboard overlay (tab in SteamVR menu).
    /// Uses SetOverlayRaw for texture submission (no DirectX dependency needed).
    /// </summary>
    public class VrOverlayService : IDisposable
    {
        private Application? _ovrApp;
        private Overlay? _hudOverlay;
        private Overlay? _dashOverlay;
        private bool _isInitialized;
        private bool _disposed;
        private bool _ownsOpenVrSession;
        private readonly object _lifecycleGate = new();
        private readonly string _overlayKeyPrefix = $"pitcrew.{Environment.ProcessId}.{Guid.NewGuid():N}";
        private readonly string _temporaryDirectory;
        private int _hudGeneration;
        private string? _hudKey;
        private ulong _ownedHudHandle, _ownedDashboardHandle, _ownedThumbnailHandle;
        // The ownership boundary is kept separate from rendering so failed/partial native
        // creation can be checked without opening a headset or adopting an existing key.
        private Func<string, string, (EVROverlayError Error, ulong Handle)> _createOverlay = (key, title) =>
        {
            ulong handle = 0;
            var error = OpenVR.Overlay.CreateOverlay(key, title, ref handle);
            return (error, handle);
        };
        private Func<string, string, (EVROverlayError Error, ulong Dashboard, ulong Thumbnail)> _createDashboard = (key, title) =>
        {
            ulong dashboard = 0, thumbnail = 0;
            var error = OpenVR.Overlay.CreateDashboardOverlay(key, title, ref dashboard, ref thumbnail);
            return (error, dashboard, thumbnail);
        };
        private Action<ulong> _destroyOverlay = handle => OpenVR.Overlay?.DestroyOverlay(handle);

        public VrOverlayService() : this(null) { }

        public VrOverlayService(string? temporaryDirectory)
        {
            _temporaryDirectory = System.IO.Path.Combine(temporaryDirectory ?? System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew", "vr_temp"), _overlayKeyPrefix);
        }

        private bool CreateHudHandle()
        {
            // A failed native destroy can leave our old key registered. A new generation
            // can recover without ever finding/adopting a pre-existing overlay.
            _hudKey = _overlayKeyPrefix + ".hud." + ++_hudGeneration;
            var result = _createOverlay(_hudKey, "PitCrew HUD");
            if (result.Error != EVROverlayError.None || result.Handle == 0)
            { VrLog($"CreateOverlay failed: {result.Error}"); return false; }
            _ownedHudHandle = result.Handle;
            return true;
        }
        private bool CreateDashboardHandles()
        {
            var result = _createDashboard(_overlayKeyPrefix + ".dashboard", "PitCrew");
            if (result.Error != EVROverlayError.None)
            { VrLog($"CreateDashboardOverlay failed: {result.Error}"); return false; }
            _ownedDashboardHandle = result.Dashboard;
            _ownedThumbnailHandle = result.Thumbnail;
            if (_ownedDashboardHandle != 0 && _ownedThumbnailHandle != 0) return true;
            DestroyOwnedOverlay(ref _ownedThumbnailHandle);
            DestroyOwnedOverlay(ref _ownedDashboardHandle);
            return false;
        }
        private void DestroyOwnedOverlay(ref ulong ownedHandle)
        {
            var handle = ownedHandle;
            ownedHandle = 0; // Even a native shutdown error must not cause a second destroy of a reused handle.
            if (handle == 0) return;
            try { _destroyOverlay(handle); } catch (Exception error) { VrLog($"DestroyOverlay failed: {error.Message}"); }
        }

        private static void VrLog(string msg)
        {
            var line = $"[{DateTime.Now:HH:mm:ss.fff}] VrOverlay: {msg}";
            System.Diagnostics.Debug.WriteLine(line);
            AppLog.Vr.Append(line + "\n");
        }

        // Overlay settings
        private float _hudWidthMeters = 0.8f;
        private float _hudDistance = 2.0f;
        private float _hudHeightOffset = -0.3f;
        private float _hudAlpha = 0.8f;

        // World-locked position (set after initial HMD-relative placement): _worldAnchor is where the HUD strip sits,
        // _worldTransform the overlay centre (the strip plus the drawers above and below it, SetHudLayout).
        private HmdMatrix34_t _worldAnchor;
        private HmdMatrix34_t _worldTransform;
        private float _contentOffsetRight, _contentOffsetUp;

        private EVROverlayError ApplyWorldTransform()
        {
            if (_hudOverlay == null) return EVROverlayError.InvalidHandle;
            var t = _worldAnchor;
            t.m3 += t.m0 * _contentOffsetRight + t.m1 * _contentOffsetUp;
            t.m7 += t.m4 * _contentOffsetRight + t.m5 * _contentOffsetUp;
            t.m11 += t.m8 * _contentOffsetRight + t.m9 * _contentOffsetUp;
            _worldTransform = t;
            return OpenVR.Overlay.SetOverlayTransformAbsolute(_hudOverlay.Handle, ETrackingUniverseOrigin.TrackingUniverseStanding, ref _worldTransform);
        }

        /// <summary>
        /// The overlay shows the whole PitCrew window: the HUD strip with the drawers above and below it (8 October: the
        /// drawers were missing in VR). The strip keeps its place and size: <paramref name="widthMeters"/> is the width of
        /// the whole image, the offsets move the overlay centre away from the strip (metres, right and up).
        /// </summary>
        public void SetHudLayout(float widthMeters, float offsetRight, float offsetUp)
        {
            if (_hudOverlay == null) return;
            bool moved = Math.Abs(offsetRight - _contentOffsetRight) > 0.001f || Math.Abs(offsetUp - _contentOffsetUp) > 0.001f;
            if (Math.Abs(widthMeters - _layoutWidthMeters) > 0.001f)
            {
                _layoutWidthMeters = widthMeters;
                OpenVR.Overlay.SetOverlayWidthInMeters(_hudOverlay.Handle, Math.Clamp(widthMeters, 0.1f, 5f));
            }
            if (!moved) return;
            _contentOffsetRight = offsetRight;
            _contentOffsetUp = offsetUp;
            if (_isWorldLocked) ApplyWorldTransform();
            else PlaceRelativeToHmd();
        }
        private float _layoutWidthMeters;

        /// <summary>The configured width of the HUD strip in metres (the whole image is wider or taller around it).</summary>
        public float HudStripWidthMeters => _hudWidthMeters;
        private bool _isWorldLocked;

        // Dashboard overlay settings
        private float _dashWidthMeters = 1.5f;

        public bool IsOverlayActive => _isInitialized && _hudOverlay != null;
        public bool IsDashboardActive => _isInitialized && _dashOverlay != null;
        public bool IsWorldLocked => _isWorldLocked;
        /// <summary>OpenVR is up, even while the HUD overlay is being created again.</summary>
        public bool IsSessionActive => _isInitialized;

        public float HudWidthMeters
        {
            get => _hudWidthMeters;
            set
            {
                _hudWidthMeters = Math.Clamp(value, 0.3f, 2.0f);
                if (_hudOverlay != null)
                    _layoutWidthMeters = 0;   // SetHudLayout sets the width of the whole image on the next frame
            }
        }

        public float HudDistance
        {
            get => _hudDistance;
            set
            {
                _hudDistance = Math.Clamp(value, 0.5f, 5.0f);
                // Re-anchor at current HMD position with new distance
                if (_isInitialized)
                    AnchorToHmd();
            }
        }

        public float HudHeightOffset
        {
            get => _hudHeightOffset;
            set
            {
                _hudHeightOffset = Math.Clamp(value, -1.5f, 1.5f);
                if (_isInitialized)
                    AnchorToHmd();
            }
        }

        public float HudAlpha
        {
            get => _hudAlpha;
            set
            {
                _hudAlpha = Math.Clamp(value, 0.1f, 1.0f);
                if (_hudOverlay != null)
                {
                    var error = OpenVR.Overlay.SetOverlayAlpha(_hudOverlay.Handle, _hudAlpha);
                    if (error != EVROverlayError.None)
                        System.Diagnostics.Debug.WriteLine($"VrOverlay: SetAlpha error: {error}");
                }
            }
        }

        /// <summary>Initialize OpenVR as overlay application and create overlays</summary>
        public bool InitializeOverlays()
        { lock (_lifecycleGate) return InitializeOverlaysCore(); }

        private bool InitializeOverlaysCore()
        {
            if (_disposed) return false;
            if (_isInitialized) return true;

            try
            {
                VrLog("Initializing OpenVR as Overlay application...");
                _ovrApp = new Application(Application.ApplicationType.Overlay);
                _ownsOpenVrSession = true;
                VrLog($"OpenVR Overlay init OK (IVROverlay version: {OpenVR.IVROverlay_Version})");

                // Create world HUD overlay
                if (!CreateHudOverlay()) { Shutdown(); return false; }

                // Create dashboard overlay
                if (!CreateDashboardOverlay()) VrLog("Dashboard unavailable; the HUD remains active.");

                _isInitialized = true;
                return true;
            }
            catch (Exception ex)
            {
                VrLog($"Init FAILED: {ex.Message}\n{ex.StackTrace}");
                Shutdown();
                return false;
            }
        }

        private bool CreateHudOverlay()
        {
            try
            {
                // Create overlay directly via OpenVR API for full control
                if (!CreateHudHandle()) return false;
                ulong handle = _ownedHudHandle;

                _hudOverlay = new Overlay(handle);
                VrLog($"HUD overlay handle={handle}");

                OpenVR.Overlay.SetOverlayWidthInMeters(handle, _layoutWidthMeters > 0 ? _layoutWidthMeters : _hudWidthMeters);
                OpenVR.Overlay.SetOverlayFlag(handle, VROverlayFlags.IsPremultiplied, true);   // WPF renders Pbgra32
                OpenVR.Overlay.SetOverlayAlpha(handle, _hudAlpha);

                // Attach relative to HMD
                PlaceRelativeToHmd();

                // Explicitly show and verify
                var showError = OpenVR.Overlay.ShowOverlay(handle);
                VrLog($"ShowOverlay result: {showError}");

                // Check visibility
                bool visible = OpenVR.Overlay.IsOverlayVisible(handle);
                VrLog($"IsOverlayVisible: {visible}");

                VrLog($"HUD overlay created ({_hudWidthMeters}m wide, HMD-relative)");
                return true;
            }
            catch (Exception ex)
            {
                VrLog($"CreateHudOverlay EXCEPTION: {ex.Message}\n{ex.StackTrace}");
                _hudOverlay = null;
                DestroyOwnedOverlay(ref _ownedHudHandle);
                return false;
            }
        }

        private bool CreateDashboardOverlay()
        {
            try
            {
                if (!CreateDashboardHandles()) return false;
                ulong dashHandle = _ownedDashboardHandle;

                OpenVR.Overlay.SetOverlayWidthInMeters(dashHandle, _dashWidthMeters);
                OpenVR.Overlay.SetOverlayAlpha(dashHandle, 1.0f);
                // The tab shows the PitCrew window and takes the controller laser as a mouse (VrDashboardInput).
                OpenVR.Overlay.SetOverlayInputMethod(dashHandle, VROverlayInputMethod.Mouse);
                OpenVR.Overlay.SetOverlayFlag(dashHandle, VROverlayFlags.SendVRDiscreteScrollEvents, true);

                _dashOverlay = new Overlay(dashHandle);
                VrLog($"Dashboard overlay created, handle={dashHandle}");
                return true;
            }
            catch (Exception ex)
            {
                VrLog($"CreateDashboardOverlay EXCEPTION: {ex.Message}");
                _dashOverlay = null;
                DestroyOwnedOverlay(ref _ownedThumbnailHandle);
                DestroyOwnedOverlay(ref _ownedDashboardHandle);
                return false;
            }
        }

        /// <summary>
        /// Initial placement: attach overlay relative to HMD so it's guaranteed visible.
        /// Call LockToWorld() shortly after to freeze it in world space.
        /// </summary>
        private void PlaceRelativeToHmd()
        {
            if (_hudOverlay == null) return;
            _isWorldLocked = false;

            try
            {
                // Build transform relative to HMD (device 0)
                // In HMD space: X=right, Y=up, Z=backward (toward face)
                // The front of an overlay is its +Z side: with the identity rotation an overlay at -Z faces
                // the HMD (the standard "2 m in front of the headset"). It used to be turned 180° here, so
                // the user looked at its back and saw nothing (DR2 in VR, 30-09).
                var transform = new HmdMatrix34_t();
                transform.m0 = 1;
                transform.m5 = 1;
                transform.m10 = 1;
                transform.m3 = _contentOffsetRight;                   // centered on the HUD strip
                transform.m7 = _hudHeightOffset + _contentOffsetUp;   // height offset
                transform.m11 = -_hudDistance;        // in front (negative Z = forward)

                var error = OpenVR.Overlay.SetOverlayTransformTrackedDeviceRelative(
                    _hudOverlay.Handle, 0, ref transform);

                if (error != EVROverlayError.None)
                    VrLog($"SetOverlayTransformTrackedDeviceRelative error: {error}");
                else
                    VrLog($"HUD placed HMD-relative (0, {_hudHeightOffset:F2}, {-_hudDistance:F2})");
            }
            catch (Exception ex)
            {
                VrLog($"PlaceRelativeToHmd error: {ex.Message}");
            }
        }

        /// <summary>
        /// Lock the overlay to its current world position.
        /// Reads the HMD pose, computes where the overlay currently is in world space,
        /// and switches to SetOverlayTransformAbsolute so it stays put.
        /// </summary>
        public void LockToWorld()
        {
            if (_hudOverlay == null || _isWorldLocked) return;

            try
            {
                var poses = new TrackedDevicePose_t[1];
                OpenVR.System.GetDeviceToAbsoluteTrackingPose(
                    ETrackingUniverseOrigin.TrackingUniverseStanding, 0f, poses);

                if (!poses[0].bPoseIsValid)
                {
                    VrLog("LockToWorld: HMD pose not valid, staying HMD-relative");
                    return;
                }

                var hmd = poses[0].mDeviceToAbsoluteTracking;

                // The overlay is currently at HMD-relative offset (0, heightOffset, -distance).
                // Transform that offset into world space using the HMD's world pose.
                float localX = 0;
                float localY = _hudHeightOffset;
                float localZ = -_hudDistance;

                // World position = HMD rotation * local offset + HMD position
                float worldX = hmd.m0 * localX + hmd.m1 * localY + hmd.m2 * localZ + hmd.m3;
                float worldY = hmd.m4 * localX + hmd.m5 * localY + hmd.m6 * localZ + hmd.m7;
                float worldZ = hmd.m8 * localX + hmd.m9 * localY + hmd.m10 * localZ + hmd.m11;

                _worldAnchor = FacingTransform(worldX, worldY, worldZ, hmd.m3, hmd.m11);
                var error = ApplyWorldTransform();

                if (error != EVROverlayError.None)
                {
                    VrLog($"LockToWorld: SetTransformAbsolute error: {error}");
                    if (error == EVROverlayError.InvalidHandle) RecreateHudOverlay();
                    return;
                }

                _isWorldLocked = true;

                // Re-show overlay after transform change — some OpenVR versions
                // hide the overlay when switching from device-relative to absolute.
                var showErr = OpenVR.Overlay.ShowOverlay(_hudOverlay.Handle);
                bool vis = OpenVR.Overlay.IsOverlayVisible(_hudOverlay.Handle);
                VrLog($"Locked to world at ({worldX:F2}, {worldY:F2}, {worldZ:F2}), ShowOverlay={showErr}, Visible={vis}");
            }
            catch (Exception ex)
            {
                VrLog($"LockToWorld error: {ex.Message}");
            }
        }

        /// <summary>
        /// An upright overlay at (x, y, z) that faces a viewer at (viewerX, _, viewerZ): its +Z axis (the front)
        /// points at the viewer, X = Y × Z so the matrix is a rotation. It used to take X = Z × Y, a mirror
        /// (determinant -1): the front turned away from the user and the overlay was not drawn.
        /// </summary>
        public static HmdMatrix34_t FacingTransform(float x, float y, float z, float viewerX, float viewerZ)
        {
            float dx = viewerX - x;
            float dz = viewerZ - z;
            float len = (float)Math.Sqrt(dx * dx + dz * dz);
            if (len < 0.001f) { dx = 0; dz = 1; len = 1; }
            dx /= len; dz /= len;

            var m = new HmdMatrix34_t();
            m.m0 = dz;  m.m1 = 0; m.m2 = dx;  m.m3 = x;    // columns: X = (dz, 0, -dx), Y = up, Z = (dx, 0, dz)
            m.m4 = 0;   m.m5 = 1; m.m6 = 0;   m.m7 = y;
            m.m8 = -dx; m.m9 = 0; m.m10 = dz; m.m11 = z;
            return m;
        }

        /// <summary>
        /// Re-anchor overlay to current HMD position (HMD-relative first, then world-lock).
        /// Called when distance/height settings change.
        /// </summary>
        public void AnchorToHmd()
        {
            _isWorldLocked = false;
            PlaceRelativeToHmd();
            // Will be locked to world on next LockToWorld() call
        }

        /// <summary>
        /// Poll OpenVR system events to keep the session alive.
        /// SteamVR disconnects overlay applications that don't poll (~10-15s timeout).
        /// Only polls system events — NOT overlay-specific events (draining those can cause flicker).
        /// </summary>
        public void PollEvents()
        {
            if (!_isInitialized) return;

            try
            {
                var evt = new VREvent_t();
                uint size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<VREvent_t>();
                while (OpenVR.System.PollNextEvent(ref evt, size))
                {
                    if ((EVREventType)evt.eventType == EVREventType.VREvent_Quit)
                    {
                        VrLog("Received VREvent_Quit");
                        OpenVR.System.AcknowledgeQuit_Exiting();
                        QuitRequested = true;
                    }
                }

                if (_dashOverlay != null && DashboardInput != null)
                {
                    while (OpenVR.Overlay.PollNextOverlayEvent(_dashOverlay.Handle, ref evt, size))
                    {
                        var type = (EVREventType)evt.eventType;
                        // Mouse co-ordinates are in GL space: (0,0) is the bottom left of the texture.
                        float x = evt.data.mouse.x, y = _dashMouseHeight - evt.data.mouse.y;
                        switch (type)
                        {
                            case EVREventType.VREvent_MouseMove:
                                DashboardInput(new VrDashboardInput(VrDashboardInputKind.Move, x, y, 0));
                                break;
                            case EVREventType.VREvent_MouseButtonDown:
                                DashboardInput(new VrDashboardInput(VrDashboardInputKind.Down, x, y, 0));
                                break;
                            case EVREventType.VREvent_MouseButtonUp:
                                DashboardInput(new VrDashboardInput(VrDashboardInputKind.Up, x, y, 0));
                                break;
                            case EVREventType.VREvent_ScrollDiscrete:
                            case EVREventType.VREvent_ScrollSmooth:
                                DashboardInput(new VrDashboardInput(VrDashboardInputKind.Scroll, 0, 0, evt.data.scroll.ydelta));
                                break;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (_eventPollErrorCount++ == 0)
                    VrLog($"PollEvents error: {ex.Message}");
            }
        }
        private int _eventPollErrorCount;

        /// <summary>Laser pointer input on the PitCrew tab of the SteamVR dashboard, in texture pixels from the top left.</summary>
        public Action<VrDashboardInput>? DashboardInput { get; set; }

        private float _dashMouseWidth, _dashMouseHeight;

        /// <summary>The PitCrew tab is open in the SteamVR dashboard.</summary>
        public bool IsDashboardShown
        {
            get
            {
                try { return _dashOverlay != null && _isInitialized && OpenVR.Overlay.IsActiveDashboardOverlay(_dashOverlay.Handle); }
                catch { return false; }
            }
        }

        /// <summary>
        /// SteamVR asked to quit: the app must let go now. It used to acknowledge and keep drawing for a minute or more
        /// (vr_debug.log 6 October), keeping SteamVR from closing.
        /// </summary>
        public bool QuitRequested { get; private set; }

        private int _hudTextureLogCount;
        private DateTime _lastHudRecreate = DateTime.MinValue;
        private bool _hudFileFlip;
        private byte[]? _lastHudPixels;
        private int _hudRecreateCount;

        /// <summary>
        /// The HUD handle stopped being valid: create the overlay again (at most every 3 s). When PitCrew connects while
        /// SteamVR is still starting (AMS2 had just launched it, 8 October), the handle it got back was rejected from the
        /// first frame on, so the HUD stayed invisible for the whole session while the voices played.
        /// </summary>
        private void RecreateHudOverlay()
        { lock (_lifecycleGate) { if (!_disposed && _isInitialized) RecreateHudOverlayCore(); } }

        private void RecreateHudOverlayCore()
        {
            if (DateTime.UtcNow - _lastHudRecreate < TimeSpan.FromSeconds(3)) return;
            _lastHudRecreate = DateTime.UtcNow;
            _hudRecreateCount++;
            if (_hudRecreateCount <= 10 || _hudRecreateCount % 20 == 0)
                VrLog($"HUD handle invalid: creating the overlay again (attempt {_hudRecreateCount})");
            _hudOverlay = null;
            DestroyOwnedOverlay(ref _ownedHudHandle);
            CreateHudOverlay();
            _isWorldLocked = false;
            _hudTextureLogCount = 0;
            _lastHudPixels = null;
        }
        private string? _vrTempFile;
        private bool _rawHudFailed;
        private bool _gpuHudFailed;
        private VrD3D11Texture? _gpu;
        private int _gpuLogCount;

        /// <summary>The HUD as a Direct3D 11 texture (VrD3D11Texture): the way SteamVR expects a live overlay.</summary>
        private bool SubmitHudTexture(byte[] bgraPixels, int width, int height)
        {
            if (_hudOverlay == null) return false;
            try
            {
                string error;
                if (_gpu == null)
                {
                    _gpu = VrD3D11Texture.TryCreate(out error);
                    if (_gpu == null) { GpuFailed(error); return false; }
                    VrLog("Direct3D 11 device for the HUD created");
                }
                IntPtr texture = _gpu.Upload(bgraPixels, width, height, out error);
                if (texture == IntPtr.Zero) { GpuFailed(error); return false; }

                var tex = new Texture_t { handle = texture, eType = ETextureType.DirectX, eColorSpace = EColorSpace.Auto };
                var result = OpenVR.Overlay.SetOverlayTexture(_hudOverlay.Handle, ref tex);
                _gpuLogCount++;
                if (result == EVROverlayError.None)
                {
                    if (_gpuLogCount <= 3 || _gpuLogCount % 2000 == 0) VrLog($"SetOverlayTexture OK (frame #{_gpuLogCount}, {width}x{height})");
                    _lastHudPixels ??= new byte[bgraPixels.Length];
                    if (_lastHudPixels.Length != bgraPixels.Length) _lastHudPixels = new byte[bgraPixels.Length];
                    Buffer.BlockCopy(bgraPixels, 0, _lastHudPixels, 0, bgraPixels.Length);
                    _hudTextureLogCount = Math.Max(_hudTextureLogCount, 1);
                    return true;
                }
                if (result == EVROverlayError.InvalidHandle) { RecreateHudOverlay(); return true; }
                GpuFailed($"SetOverlayTexture {result}");
                return false;
            }
            catch (Exception ex)
            {
                GpuFailed(ex.Message);
                return false;
            }
        }

        private void GpuFailed(string why)
        {
            VrLog($"GPU texture route failed ({why}): falling back to SetOverlayRaw");
            _gpuHudFailed = true;
            _gpu?.Dispose();
            _gpu = null;
        }
        private byte[]? _hudRgba;
        private int _hudRawLogCount;
        private bool _hudRawOk;
        private int _hudRawBusy;

        /// <summary>
        /// Pixels straight to SteamVR, as the dashboard does. The PNG route below makes SteamVR load a file later, and
        /// while driving (the input bars change every frame) the HUD flickered (8 October). Returns false when SetOverlayRaw
        /// does not work here; the PNG route is then used for the rest of the session.
        /// </summary>
        private bool SubmitHudRaw(byte[] bgraPixels, int width, int height)
        {
            if (_hudOverlay == null) return false;
            if (_hudRgba == null || _hudRgba.Length != bgraPixels.Length) _hudRgba = new byte[bgraPixels.Length];
            for (int i = 0; i < bgraPixels.Length; i += 4)
            {
                _hudRgba[i] = bgraPixels[i + 2];
                _hudRgba[i + 1] = bgraPixels[i + 1];
                _hudRgba[i + 2] = bgraPixels[i];
                _hudRgba[i + 3] = bgraPixels[i + 3];
            }
            var pin = GCHandle.Alloc(_hudRgba, GCHandleType.Pinned);
            EVROverlayError error;
            try
            {
                error = OpenVR.Overlay.SetOverlayRaw(_hudOverlay.Handle, pin.AddrOfPinnedObject(), (uint)width, (uint)height, 4);
            }
            finally { pin.Free(); }

            _hudRawLogCount++;
            if (error == EVROverlayError.None)
            {
                _hudRawOk = true;
                if (_hudRawLogCount <= 3 || _hudRawLogCount % 1000 == 0)
                    VrLog($"SetOverlayRaw OK (frame #{_hudRawLogCount}, {width}x{height})");
                _lastHudPixels ??= new byte[bgraPixels.Length];
                if (_lastHudPixels.Length != bgraPixels.Length) _lastHudPixels = new byte[bgraPixels.Length];
                Buffer.BlockCopy(bgraPixels, 0, _lastHudPixels, 0, bgraPixels.Length);
                _hudTextureLogCount = Math.Max(_hudTextureLogCount, 1);
                return true;
            }
            if (error == EVROverlayError.InvalidHandle)
            {
                if (_hudRawLogCount <= 10 || _hudRawLogCount % 100 == 0) VrLog($"SetOverlayRaw error: {error}");
                RecreateHudOverlay();
                return true;
            }
            if (error == EVROverlayError.RequestFailed && _hudRawOk)
            {
                // SteamVR has not taken the previous frame yet: skip this one, the overlay keeps showing the last.
                // This used to switch to the PNG route for good, and that flickers (8 October).
                if (++_hudRawBusy <= 3 || _hudRawBusy % 500 == 0) VrLog($"SetOverlayRaw busy (RequestFailed #{_hudRawBusy}): frame skipped");
                return true;
            }
            VrLog($"SetOverlayRaw error: {error}: back to the PNG route");
            _rawHudFailed = true;
            OpenVR.Overlay.SetOverlayFlag(_hudOverlay.Handle, VROverlayFlags.IsPremultiplied, false);   // PNG = straight alpha
            return false;
        }

        /// <summary>Submit pixels to the HUD overlay via temp PNG file.
        /// SetOverlayFromFile uses a different SteamVR code path than SetOverlayRaw
        /// and works reliably with old openvr_api.dll versions.</summary>
        public void UpdateHudTexture(byte[] rgbaPixels, int width, int height)
        {
            if (!_isInitialized) return;
            if (_hudOverlay == null)
            {
                RecreateHudOverlay();
                if (_hudOverlay == null) return;
            }

            // Unchanged frame: nothing to send (most of the time the HUD only changes a few times a second).
            if (_lastHudPixels != null && _lastHudPixels.Length == rgbaPixels.Length
                && rgbaPixels.AsSpan().SequenceEqual(_lastHudPixels) && _hudTextureLogCount > 0)
                return;

            if (!_gpuHudFailed && SubmitHudTexture(rgbaPixels, width, height)) return;
            if (!_rawHudFailed && SubmitHudRaw(rgbaPixels, width, height)) return;

            try
            {
                // Ensure temp file path exists
                if (_vrTempFile == null)
                {
                    var tempDir = _temporaryDirectory;
                    if (!System.IO.Directory.Exists(tempDir))
                        System.IO.Directory.CreateDirectory(tempDir);
                    _vrTempFile = System.IO.Path.Combine(tempDir, "hud_frame.png");
                }

                // Two files in turn: SteamVR reads the file after the call returns, so overwriting the one it is still
                // loading gave half or empty frames, a flickering HUD (8 October).
                _hudFileFlip = !_hudFileFlip;
                string frameFile = _hudFileFlip ? _vrTempFile : System.IO.Path.ChangeExtension(_vrTempFile, ".b.png");

                // Pixels arrive as Pbgra32 (WPF native) = BGRA byte order.
                // System.Drawing's Format32bppArgb is also BGRA in memory, so direct copy.
                using (var bmp = new System.Drawing.Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
                {
                    var bmpData = bmp.LockBits(
                        new System.Drawing.Rectangle(0, 0, width, height),
                        System.Drawing.Imaging.ImageLockMode.WriteOnly,
                        System.Drawing.Imaging.PixelFormat.Format32bppArgb);

                    Marshal.Copy(rgbaPixels, 0, bmpData.Scan0, rgbaPixels.Length);
                    bmp.UnlockBits(bmpData);
                    // No flip: the overlay faces the player since e60401c, so the image reads as it is. The flip
                    // belonged to the old 180° rotation and would now show the HUD mirrored.
                    bmp.Save(frameFile, System.Drawing.Imaging.ImageFormat.Png);
                }

                var error = OpenVR.Overlay.SetOverlayFromFile(_hudOverlay.Handle, frameFile);
                if (error == EVROverlayError.None)
                {
                    _lastHudPixels ??= new byte[rgbaPixels.Length];
                    if (_lastHudPixels.Length != rgbaPixels.Length) _lastHudPixels = new byte[rgbaPixels.Length];
                    Buffer.BlockCopy(rgbaPixels, 0, _lastHudPixels, 0, rgbaPixels.Length);
                }

                _hudTextureLogCount++;
                if (error != EVROverlayError.None)
                {
                    if (_hudTextureLogCount <= 10 || _hudTextureLogCount % 100 == 0)
                        VrLog($"SetOverlayFromFile error: {error} (frame #{_hudTextureLogCount})");
                    if (error == EVROverlayError.InvalidHandle) RecreateHudOverlay();
                }
                else if (_hudTextureLogCount <= 3 || _hudTextureLogCount % 200 == 0)
                {
                    VrLog($"SetOverlayFromFile OK (frame #{_hudTextureLogCount}, {width}x{height})");
                }
            }
            catch (Exception ex)
            {
                VrLog($"UpdateHudTexture EXCEPTION: {ex.Message}");
            }
        }

        /// <summary>Submit raw RGBA pixels to the dashboard overlay (called at ~2Hz)</summary>
        public void UpdateDashboardTexture(byte[] rgbaPixels, int width, int height)
        {
            if (_dashOverlay == null || !_isInitialized) return;

            if (width != _dashMouseWidth || height != _dashMouseHeight)
            {
                _dashMouseWidth = width;
                _dashMouseHeight = height;
                var scale = new HmdVector2_t { v0 = width, v1 = height };
                OpenVR.Overlay.SetOverlayMouseScale(_dashOverlay.Handle, ref scale);
                VrLog($"Dashboard texture {width}x{height}");
            }

            try
            {
                var handle = GCHandle.Alloc(rgbaPixels, GCHandleType.Pinned);
                try
                {
                    var error = OpenVR.Overlay.SetOverlayRaw(
                        _dashOverlay.Handle,
                        handle.AddrOfPinnedObject(),
                        (uint)width,
                        (uint)height,
                        4);

                    if (error != EVROverlayError.None)
                        System.Diagnostics.Debug.WriteLine($"VrOverlay: SetOverlayRaw Dashboard error: {error}");
                }
                finally
                {
                    handle.Free();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"VrOverlay: UpdateDashboardTexture error: {ex.Message}");
            }
        }

        /// <summary>Shutdown OpenVR and destroy overlays</summary>
        public void Shutdown()
        { lock (_lifecycleGate) ShutdownCore(); }

        private void ShutdownCore()
        {
            VrLog("Shutting down...");
            _isInitialized = false;
            _hudOverlay = null;
            _dashOverlay = null;
            try { _gpu?.Dispose(); } catch { }
            _gpu = null;
            DestroyOwnedOverlay(ref _ownedHudHandle);
            // Destroy the thumbnail first: destroying its dashboard can invalidate it.
            DestroyOwnedOverlay(ref _ownedThumbnailHandle);
            DestroyOwnedOverlay(ref _ownedDashboardHandle);

            try
            {
                if (_ownsOpenVrSession) { _ownsOpenVrSession = false; OpenVR.Shutdown(); }
            }
            catch { }
            _ovrApp = null;

            // SteamVR may release its last PNG a little after Shutdown. Retry only this
            // instance's two files, without sweeping folders belonging to other sessions.
            for (var attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    if (_vrTempFile != null)
                    {
                        System.IO.File.Delete(_vrTempFile);
                        System.IO.File.Delete(System.IO.Path.ChangeExtension(_vrTempFile, ".b.png"));
                    }
                    if (System.IO.Directory.Exists(_temporaryDirectory)) System.IO.Directory.Delete(_temporaryDirectory, false);
                    break;
                }
                catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException)
                {
                    if (attempt == 3) VrLog($"Temporary overlay frame cleanup failed: {error.Message}");
                    else System.Threading.Thread.Sleep(25);
                }
            }
            _vrTempFile = null;
            _lastHudPixels = null;

            _isInitialized = false;
            _isWorldLocked = false;
            System.Diagnostics.Debug.WriteLine("VrOverlay: Shutdown complete");
        }

        public void Dispose()
        {
            lock (_lifecycleGate)
            {
                if (_disposed) return;
                _disposed = true;
                ShutdownCore();
            }
        }
    }

    public enum VrDashboardInputKind { Move, Down, Up, Scroll }

    /// <summary>One laser pointer event on the PitCrew dashboard tab: position in texture pixels (top left = 0,0).</summary>
    public readonly record struct VrDashboardInput(VrDashboardInputKind Kind, float X, float Y, float ScrollDelta);
}
