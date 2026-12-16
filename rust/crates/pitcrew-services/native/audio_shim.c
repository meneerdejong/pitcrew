/*
 * The few miniaudio calls PitCrew RUST makes, done in C against the real header.
 *
 * miniaudio-sys 2.6.2 compiles miniaudio 0.10.29 but its pre-generated Rust bindings describe 0.10.24: in those
 * bindings ma_context is 448 bytes where the C code writes 536, and ma_device and ma_device_config have other
 * layouts too. Allocating those structs in Rust made every opened sound device write past its buffer (heap
 * corruption, 0xc0000374, the crash at the coaches' first line on 10 December 2026). Here every struct whose layout
 * changed is allocated, filled and read by C; Rust only holds opaque pointers.
 *
 * native/miniaudio.h is the header of miniaudio-sys 2.6.2 itself (miniaudio 0.10.29, public domain or MIT-0).
 * No MINIAUDIO_IMPLEMENTATION here: the implementation is the one miniaudio-sys builds, with the same defines (none).
 */
#include <stdlib.h>
#include <string.h>
#include "miniaudio.h"

#if MA_VERSION_MAJOR != 0 || MA_VERSION_MINOR != 10 || MA_VERSION_REVISION != 29
#error "native/miniaudio.h must be the header miniaudio-sys compiles (0.10.29)"
#endif

ma_context* pc_ma_context_open(const ma_backend* backends, ma_uint32 count)
{
    ma_context* context = (ma_context*)calloc(1, sizeof(ma_context));
    if (context == NULL) return NULL;
    if (ma_context_init(backends, count, NULL, context) != MA_SUCCESS) {
        free(context);
        return NULL;
    }
    return context;
}

void pc_ma_context_close(ma_context* context)
{
    if (context == NULL) return;
    ma_context_uninit(context);
    free(context);
}

int pc_ma_context_backend(const ma_context* context)
{
    return (int)context->backend;
}

/* Enumerates; the lists stay owned by the context until the next enumeration or its destruction. */
int pc_ma_context_devices(ma_context* context, ma_uint32* outputs, ma_uint32* inputs)
{
    ma_device_info* out = NULL;
    ma_device_info* in = NULL;
    ma_uint32 nout = 0, nin = 0;
    if (ma_context_get_devices(context, &out, &nout, &in, &nin) != MA_SUCCESS) return 0;
    *outputs = nout;
    *inputs = nin;
    return 1;
}

static ma_device_info* pc_info(ma_context* context, int capture, ma_uint32 index)
{
    ma_device_info* out = NULL;
    ma_device_info* in = NULL;
    ma_uint32 nout = 0, nin = 0;
    /* ma_context_get_devices enumerates again; the caller asks right after pc_ma_context_devices. */
    if (ma_context_get_devices(context, &out, &nout, &in, &nin) != MA_SUCCESS) return NULL;
    if (capture) return index < nin ? &in[index] : NULL;
    return index < nout ? &out[index] : NULL;
}

const char* pc_ma_device_name(ma_context* context, int capture, ma_uint32 index)
{
    ma_device_info* info = pc_info(context, capture, index);
    return info == NULL ? NULL : info->name;
}

/* Copies the device id (sizeof(ma_device_id) bytes) into id; 0 when there is no such device. */
int pc_ma_device_id(ma_context* context, int capture, ma_uint32 index, void* id, size_t size)
{
    ma_device_info* info = pc_info(context, capture, index);
    if (info == NULL || size != sizeof(ma_device_id)) return 0;
    memcpy(id, &info->id, sizeof(ma_device_id));
    return 1;
}

size_t pc_ma_device_id_size(void)
{
    return sizeof(ma_device_id);
}

/* Opens and starts a shared-mode stream; NULL when it cannot be opened. */
ma_device* pc_ma_device_open(ma_context* context, int capture, int format, ma_uint32 channels, ma_uint32 rate,
                             const void* id, ma_device_callback_proc callback, void* user_data)
{
    ma_device_config config = ma_device_config_init(capture ? ma_device_type_capture : ma_device_type_playback);
    ma_device* device;
    config.sampleRate = rate;
    config.periodSizeInMilliseconds = 20;
    config.periods = 2;
    if (capture) {
        config.capture.channels = channels;
        config.capture.format = (ma_format)format;
        config.capture.pDeviceID = (const ma_device_id*)id;
    } else {
        config.playback.channels = channels;
        config.playback.format = (ma_format)format;
        config.playback.pDeviceID = (const ma_device_id*)id;
    }
    config.pUserData = user_data;
    config.dataCallback = callback;
    device = (ma_device*)calloc(1, sizeof(ma_device));
    if (device == NULL) return NULL;
    if (ma_device_init(context, &config, device) != MA_SUCCESS) {
        free(device);
        return NULL;
    }
    if (ma_device_start(device) != MA_SUCCESS) {
        ma_device_uninit(device);
        free(device);
        return NULL;
    }
    return device;
}

void pc_ma_device_close(ma_device* device)
{
    if (device == NULL) return;
    ma_device_uninit(device);
    free(device);
}

void* pc_ma_device_user_data(const ma_device* device)
{
    return device == NULL ? NULL : device->pUserData;
}
