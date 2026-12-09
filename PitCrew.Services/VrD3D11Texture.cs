using System;
using System.Runtime.InteropServices;

namespace PitCrewSharp.Services
{
    /// <summary>
    /// GPU textures for the VR HUD overlay (Direct3D 11, called through the COM vtables so no DirectX package is needed).
    /// SetOverlayRaw and SetOverlayFromFile are meant for overlays that rarely change: while a game renders, SteamVR
    /// refused every raw frame (RequestFailed, 8 October) and the HUD froze, and every update flickered. A texture handed
    /// over with SetOverlayTexture is how live overlays are meant to work. Two textures in turn, so the one SteamVR is
    /// showing is never written to.
    /// </summary>
    internal sealed class VrD3D11Texture : IDisposable
    {
        [DllImport("d3d11.dll")]
        private static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags,
            IntPtr featureLevels, uint numFeatureLevels, uint sdkVersion, out IntPtr device, out int featureLevel, out IntPtr context);

        [StructLayout(LayoutKind.Sequential)]
        private struct Texture2DDesc
        {
            public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CpuAccessFlags, MiscFlags;
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CreateTexture2DFn(IntPtr device, ref Texture2DDesc desc, IntPtr initialData, out IntPtr texture);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void UpdateSubresourceFn(IntPtr context, IntPtr resource, uint subresource, IntPtr box, IntPtr data, uint rowPitch, uint depthPitch);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void FlushFn(IntPtr context);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate uint ReleaseFn(IntPtr unknown);

        // vtable slots: ID3D11Device::CreateTexture2D = 5; ID3D11DeviceContext::UpdateSubresource = 48, Flush = 111;
        // IUnknown::Release = 2.
        private const int SlotCreateTexture2D = 5, SlotUpdateSubresource = 48, SlotFlush = 111, SlotRelease = 2;
        private const int DriverTypeHardware = 1;
        private const uint CreateBgraSupport = 0x20, SdkVersion = 7;
        private const uint FormatB8G8R8A8 = 87, BindShaderResource = 0x8, MiscShared = 0x2;

        private IntPtr _device, _context;
        private readonly IntPtr[] _textures = new IntPtr[2];
        private int _width, _height, _next;

        public static VrD3D11Texture? TryCreate(out string error)
        {
            int hr = D3D11CreateDevice(IntPtr.Zero, DriverTypeHardware, IntPtr.Zero, CreateBgraSupport, IntPtr.Zero, 0, SdkVersion,
                out var device, out _, out var context);
            if (hr < 0 || device == IntPtr.Zero)
            {
                error = $"D3D11CreateDevice 0x{hr:X8}";
                return null;
            }
            error = "";
            return new VrD3D11Texture { _device = device, _context = context };
        }

        private static T Slot<T>(IntPtr comObject, int slot) where T : Delegate
        {
            IntPtr vtable = Marshal.ReadIntPtr(comObject);
            return Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(vtable, slot * IntPtr.Size));
        }

        private static void Release(ref IntPtr comObject)
        {
            if (comObject == IntPtr.Zero) return;
            Slot<ReleaseFn>(comObject, SlotRelease)(comObject);
            comObject = IntPtr.Zero;
        }

        /// <summary>
        /// Copy BGRA (premultiplied) pixels into the next texture and return it for SetOverlayTexture, or IntPtr.Zero when
        /// a texture could not be made.
        /// </summary>
        public IntPtr Upload(byte[] bgraPixels, int width, int height, out string error)
        {
            error = "";
            if (width != _width || height != _height)
            {
                for (int i = 0; i < _textures.Length; i++) Release(ref _textures[i]);
                var desc = new Texture2DDesc
                {
                    Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1, Format = FormatB8G8R8A8,
                    SampleCount = 1, SampleQuality = 0, Usage = 0, BindFlags = BindShaderResource, CpuAccessFlags = 0, MiscFlags = MiscShared,
                };
                var create = Slot<CreateTexture2DFn>(_device, SlotCreateTexture2D);
                for (int i = 0; i < _textures.Length; i++)
                {
                    int hr = create(_device, ref desc, IntPtr.Zero, out _textures[i]);
                    if (hr < 0)
                    {
                        error = $"CreateTexture2D 0x{hr:X8}";
                        for (int j = 0; j < _textures.Length; j++) Release(ref _textures[j]);
                        _width = _height = 0;
                        return IntPtr.Zero;
                    }
                }
                _width = width;
                _height = height;
            }

            IntPtr texture = _textures[_next];
            _next = (_next + 1) % _textures.Length;
            var pin = GCHandle.Alloc(bgraPixels, GCHandleType.Pinned);
            try
            {
                Slot<UpdateSubresourceFn>(_context, SlotUpdateSubresource)(_context, texture, 0, IntPtr.Zero, pin.AddrOfPinnedObject(), (uint)(width * 4), 0);
                Slot<FlushFn>(_context, SlotFlush)(_context);
            }
            finally { pin.Free(); }
            return texture;
        }

        public void Dispose()
        {
            for (int i = 0; i < _textures.Length; i++) Release(ref _textures[i]);
            Release(ref _context);
            Release(ref _device);
        }
    }
}
