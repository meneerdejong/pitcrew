use super::super::routing::Endpoint;
use miniaudio_sys as ma;
use std::ffi::{c_char, c_int, c_void, CStr};
use std::ptr;

/// The miniaudio calls of `native/audio_shim.c`. miniaudio-sys's pre-generated bindings describe miniaudio 0.10.24
/// while it compiles 0.10.29, so `ma_context`, `ma_device` and `ma_device_config` are never allocated, filled or
/// read in Rust: C does that against the real header and Rust holds opaque pointers. The enum values used here
/// (backends, formats) are the same in both versions.
pub(super) mod shim {
    use super::*;
    #[repr(C)]
    pub struct Context {
        _opaque: [u8; 0],
    }
    #[repr(C)]
    pub struct Device {
        _opaque: [u8; 0],
    }
    pub type Callback = unsafe extern "C" fn(*mut Device, *mut c_void, *const c_void, u32);
    extern "C" {
        pub fn pc_ma_context_open(backends: *const ma::ma_backend, count: u32) -> *mut Context;
        pub fn pc_ma_context_close(context: *mut Context);
        pub fn pc_ma_context_backend(context: *const Context) -> c_int;
        pub fn pc_ma_context_devices(context: *mut Context, outputs: *mut u32, inputs: *mut u32) -> c_int;
        pub fn pc_ma_device_name(context: *mut Context, capture: c_int, index: u32) -> *const c_char;
        pub fn pc_ma_device_id(
            context: *mut Context,
            capture: c_int,
            index: u32,
            id: *mut c_void,
            size: usize,
        ) -> c_int;
        pub fn pc_ma_device_id_size() -> usize;
        pub fn pc_ma_device_open(
            context: *mut Context,
            capture: c_int,
            format: c_int,
            channels: u32,
            rate: u32,
            id: *const c_void,
            callback: Callback,
            user_data: *mut c_void,
        ) -> *mut Device;
        pub fn pc_ma_device_close(device: *mut Device);
        pub fn pc_ma_device_user_data(device: *const Device) -> *mut c_void;
    }
}

/// A native endpoint id, exactly `sizeof(ma_device_id)` bytes as miniaudio 0.10.29 lays it out (a union whose
/// members all start at its first byte).
#[derive(Clone, Copy)]
pub(crate) struct NativeId([u8; 256]);

pub(crate) struct Context(*mut shim::Context);
// The context is used by one thread at a time (each stream's own worker), as miniaudio requires.
unsafe impl Send for Context {}
pub(super) type Devices = Vec<(Endpoint, NativeId)>;

impl Context {
    pub(crate) fn open() -> Result<Self, ()> {
        // Enumerate multimedia endpoints only. Do not initialize HID, joystick or other device APIs.
        #[cfg(windows)]
        let backends = [ma::ma_backend_wasapi];
        #[cfg(target_os = "linux")]
        let backends = [ma::ma_backend_pulseaudio, ma::ma_backend_alsa];
        #[cfg(not(any(windows, target_os = "linux")))]
        let backends = [ma::ma_backend_coreaudio];
        let context = unsafe { shim::pc_ma_context_open(backends.as_ptr(), backends.len() as u32) };
        if context.is_null() {
            return Err(());
        }
        Ok(Self(context))
    }
    pub(super) fn ptr(&mut self) -> *mut shim::Context {
        self.0
    }
    pub(crate) fn endpoints(&mut self) -> Result<(Devices, Devices), ()> {
        if unsafe { shim::pc_ma_device_id_size() } != std::mem::size_of::<NativeId>() {
            return Err(());
        }
        let (mut num_out, mut num_in) = (0, 0);
        if unsafe { shim::pc_ma_context_devices(self.0, &mut num_out, &mut num_in) } == 0 {
            return Err(());
        }
        let backend = unsafe { shim::pc_ma_context_backend(self.0) } as ma::ma_backend;
        let context = self.0;
        let list = |capture: c_int, count: u32| {
            (0..count)
                .filter_map(|i| {
                    let name = unsafe { shim::pc_ma_device_name(context, capture, i) };
                    if name.is_null() {
                        return None;
                    }
                    let name = unsafe { CStr::from_ptr(name) }.to_string_lossy().into_owned();
                    let mut native = NativeId([0; 256]);
                    let copied = unsafe {
                        shim::pc_ma_device_id(context, capture, i, native.0.as_mut_ptr().cast(), native.0.len())
                    };
                    if copied == 0 {
                        return None;
                    }
                    let id = device_id(backend, &native)?;
                    Some((Endpoint { id, name }, native))
                })
                .collect()
        };
        Ok((list(1, num_in), list(0, num_out)))
    }
}
fn device_id(backend: ma::ma_backend, id: &NativeId) -> Option<String> {
    // Only the active union member is read. Each backend guarantees a terminated native identifier.
    #[cfg(windows)]
    if backend == ma::ma_backend_wasapi {
        // wchar_t wasapi[64]: UTF-16 at the start of the union.
        let units: Vec<u16> = id.0[..128]
            .chunks_exact(2)
            .map(|b| u16::from_le_bytes([b[0], b[1]]))
            .take_while(|&u| u != 0)
            .collect();
        return Some(format!("wasapi:{}", String::from_utf16_lossy(&units)));
    }
    match backend {
        ma::ma_backend_pulseaudio | ma::ma_backend_alsa | ma::ma_backend_coreaudio => {}
        _ => return None,
    }
    let end = id.0.iter().position(|&b| b == 0)?;
    let name = String::from_utf8_lossy(&id.0[..end]);
    Some(format!("{backend}:{name}"))
}
impl Drop for Context {
    fn drop(&mut self) {
        unsafe { shim::pc_ma_context_close(self.0) };
        self.0 = ptr::null_mut();
    }
}

/// A preferred endpoint can disappear after enumeration but before opening it.
pub(super) fn select<T, U>(
    requested: Option<&Endpoint>,
    options: &[(Endpoint, U)],
    mut open: impl FnMut(Option<&U>) -> Option<T>,
) -> Option<T> {
    if let Some((_, native)) =
        requested.and_then(|selected| options.iter().find(|(e, _)| e.id == selected.id))
    {
        if let Some(stream) = open(Some(native)) {
            return Some(stream);
        }
    }
    open(None)
}

#[cfg(test)]
mod tests {
    use super::*;

    /// The structs C allocates are the ones miniaudio-sys compiles; the id buffer Rust keeps has their size.
    /// Nothing is opened: no context, no device.
    #[test]
    fn the_native_layer_agrees_on_the_id_size() {
        assert_eq!(unsafe { shim::pc_ma_device_id_size() }, std::mem::size_of::<NativeId>());
    }

    #[test]
    fn endpoint_ids_keep_their_saved_form() {
        let mut wasapi = NativeId([0; 256]);
        for (i, u) in "{0.0.0}".encode_utf16().enumerate() {
            wasapi.0[i * 2..i * 2 + 2].copy_from_slice(&u.to_le_bytes());
        }
        #[cfg(windows)]
        assert_eq!(device_id(ma::ma_backend_wasapi, &wasapi).as_deref(), Some("wasapi:{0.0.0}"));
        let mut pulse = NativeId([0; 256]);
        pulse.0[..4].copy_from_slice(b"sink");
        assert_eq!(device_id(ma::ma_backend_pulseaudio, &pulse).as_deref(), Some("7:sink"));
        assert_eq!(device_id(99, &pulse), None);
    }
}
