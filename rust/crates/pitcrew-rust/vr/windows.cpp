// OpenVR protocol v3 mirrors tools/linux-vr/host.cpp, with D3D11 transport on Windows.
#define NOMINMAX
#include <windows.h>
#include <tlhelp32.h>
#include <d3d11.h>
#include <dxgi.h>
#include <wrl/client.h>
#include <io.h>
#include <fcntl.h>
#include "openvr.h"
#include <array>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <stdexcept>
#include <string>
#include <vector>

using Microsoft::WRL::ComPtr;

#include <algorithm>
#include <chrono>
#include <iostream>
#include <utility>
constexpr uint32_t magic = 0x56524350, protocol_version = 3, maximum_frame = 16 * 1024 * 1024;
struct Failure : std::runtime_error { int code, native; Failure(int c, int n, const char *s) : std::runtime_error(s), code(c), native(n) {} };
struct Reader {
    const std::vector<uint8_t> &data; size_t at = 0;
    template<class T> T get() { if (sizeof(T) > data.size() - at) throw Failure(-106, 0, "Truncated VR command."); T result; std::memcpy(&result, data.data() + at, sizeof(T)); at += sizeof(T); return result; }
    void end() const { if (at != data.size()) throw Failure(-106, 0, "Unexpected trailing VR command bytes."); }
};
struct Writer {
    std::vector<uint8_t> data;
    template<class T> void add(T value) { auto p = reinterpret_cast<const uint8_t *>(&value); data.insert(data.end(), p, p + sizeof(T)); }
    void string(const std::string &s) { add<uint32_t>(static_cast<uint32_t>(s.size())); data.insert(data.end(), s.begin(), s.end()); }
};
struct Options {
    float width = .8f, distance = 2, height = -.3f, alpha = .8f, dashboard_width = 1.5f;
    uint32_t flags = 7;
    bool world() const { return flags & 1; } bool visible() const { return flags & 2; } bool dashboard() const { return flags & 4; }
    static Options read(Reader &reader) {
        Options o; o.width = reader.get<float>(); o.distance = reader.get<float>(); o.height = reader.get<float>(); o.alpha = reader.get<float>(); o.dashboard_width = reader.get<float>(); o.flags = reader.get<uint32_t>();
        if (!std::isfinite(o.width) || !std::isfinite(o.distance) || !std::isfinite(o.height) || !std::isfinite(o.alpha) || !std::isfinite(o.dashboard_width) || o.width < .1f || o.width > 5 || o.distance < .3f || o.distance > 5 || o.height < -2 || o.height > 2 || o.alpha < 0 || o.alpha > 1 || o.dashboard_width < .2f || o.dashboard_width > 5 || (o.flags & ~7u)) throw Failure(-106, 0, "Invalid finite VR options.");
        return o;
    }
};
static bool running_vr_server() {
    // Enumerate processes only, matching the desktop's SteamVR detection.
    HANDLE processes = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (processes == INVALID_HANDLE_VALUE) return false;
    PROCESSENTRY32W entry{};
    entry.dwSize = sizeof(entry);
    bool found = false;
    if (Process32FirstW(processes,&entry)) do {
        if (!_wcsicmp(entry.szExeFile,L"vrserver.exe")) { found = true; break; }
    } while (Process32NextW(processes,&entry));
    CloseHandle(processes);
    return found;
}


class Graphics {
public:
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    const int maximum_texture = 4096;
    void open(vr::IVRSystem *system) {
        int32_t id=-1;system->GetDXGIOutputInfo(&id);
        ComPtr<IDXGIFactory1> factory; ComPtr<IDXGIAdapter1> adapter;
        if (id>=0 && SUCCEEDED(CreateDXGIFactory1(IID_PPV_ARGS(&factory))))
            factory->EnumAdapters1(static_cast<UINT>(id),&adapter);
        if (FAILED(D3D11CreateDevice(adapter.Get(),adapter ? D3D_DRIVER_TYPE_UNKNOWN : D3D_DRIVER_TYPE_HARDWARE,
            nullptr,0,nullptr,0,D3D11_SDK_VERSION,&device,nullptr,&context))) throw Failure(-102,0,"VR D3D11 device unavailable.");
    }
    void close() noexcept { context.Reset();device.Reset(); }
};
struct Image {
    ComPtr<ID3D11Texture2D> texture;
    uint32_t width=0,height=0,input_width=0,input_height=0;
    float cursor_x=0,cursor_y=0;
    bool has_content=false,has_cursor=false,left_down=false;
    void clear() noexcept { *this=Image{}; }
    ID3D11Texture2D *upload(Graphics &g,uint32_t w,uint32_t h,const uint8_t *rgba){
        if(!texture || w!=width || h!=height){
            D3D11_TEXTURE2D_DESC desc{};
            desc.Width=w;desc.Height=h;desc.MipLevels=desc.ArraySize=1;desc.Format=DXGI_FORMAT_R8G8B8A8_UNORM;
            desc.SampleDesc.Count=1;desc.Usage=D3D11_USAGE_DEFAULT;desc.BindFlags=D3D11_BIND_SHADER_RESOURCE;
            texture.Reset();
            if(FAILED(g.device->CreateTexture2D(&desc,nullptr,&texture)))throw Failure(-105,0,"VR texture allocation failed.");
            width=w;height=h;
        }
        g.context->UpdateSubresource(texture.Get(),0,nullptr,rgba,w*4,0);g.context->Flush();
        return texture.Get();
    }
};
static vr::HmdMatrix34_t relative_transform(const Options &o) {
    vr::HmdMatrix34_t result{}; result.m[0][0] = result.m[1][1] = result.m[2][2] = 1;
    result.m[1][3] = o.height; result.m[2][3] = -o.distance; return result;
}
static bool world_transform(const vr::TrackedDevicePose_t &pose, const Options &o, vr::HmdMatrix34_t &result) {
    if (!pose.bDeviceIsConnected || !pose.bPoseIsValid) return false;
    const auto &h = pose.mDeviceToAbsoluteTracking;
    for (const auto &row : h.m) for (float value : row) if (!std::isfinite(value)) return false;
    float x = h.m[0][3] + h.m[0][1] * o.height - h.m[0][2] * o.distance;
    float y = h.m[1][3] + h.m[1][1] * o.height - h.m[1][2] * o.distance;
    float z = h.m[2][3] + h.m[2][1] * o.height - h.m[2][2] * o.distance;
    float facing_x = h.m[0][3] - x, facing_z = h.m[2][3] - z;
    float length = std::sqrt(facing_x * facing_x + facing_z * facing_z);
    if (!std::isfinite(length) || length < .001f) return false;
    facing_x /= length; facing_z /= length;
    result = {}; result.m[0][0] = facing_z; result.m[0][2] = facing_x;
    result.m[1][1] = 1; result.m[2][0] = -facing_x; result.m[2][2] = facing_z;
    result.m[0][3] = x; result.m[1][3] = y; result.m[2][3] = z; return true;
}
static void overlay_ok(vr::EVROverlayError error, const char *operation) { if (error != vr::VROverlayError_None) throw Failure(-104, static_cast<int>(error), operation); }
struct Event { uint32_t kind; int64_t generation; float x = 0, y = 0, scroll = 0; std::string text; uint32_t width = 0, height = 0; int64_t request = 0; };

class Session {
    Graphics graphics;
    vr::IVRSystem *system = nullptr;
    vr::IVROverlay *overlay = nullptr;
    vr::VROverlayHandle_t hud = 0, dashboard = 0, thumbnail = 0;
    Image hud_image, dashboard_image, thumbnail_image;
    Options options;
    int64_t generation = 0;
    bool initialized = false, anchored = false, quit = false, keyboard_pending = false, keyboard_owned = false;
    uint64_t serial = 0, keyboard_cookie = 0;
    int64_t keyboard_generation = 0;
    int64_t keyboard_request = 0;
    std::vector<Event> deferred;
    std::string owner;
    std::string dashboard_key;
    vr::HmdMatrix34_t anchor{};
    void configure(vr::VROverlayHandle_t handle) {
        // Direct3D and the input RGBA bitmap both store the top row first.
        vr::VRTextureBounds_t bounds{0, 0, 1, 1};
        overlay_ok(overlay->SetOverlayTextureBounds(handle, &bounds), "Cannot configure overlay texture orientation.");
        overlay_ok(overlay->SetOverlayFlag(handle, vr::VROverlayFlags_IsPremultiplied, false), "Cannot configure straight alpha.");
        overlay_ok(overlay->SetOverlayTextureColorSpace(handle, vr::ColorSpace_Gamma), "Cannot configure overlay colour space.");
    }
    void destroy(vr::VROverlayHandle_t &handle, bool strict = false) {
        if (handle && overlay) {
            overlay->HideOverlay(handle);
            bool has_content = handle == hud ? hud_image.has_content : handle == dashboard ? dashboard_image.has_content : thumbnail_image.has_content;
            if (has_content) {
                auto cleared = overlay->ClearOverlayTexture(handle);
                if (strict && cleared != vr::VROverlayError_InvalidHandle) overlay_ok(cleared, "Native VR privacy clear failed.");
            }
            auto destroyed = overlay->DestroyOverlay(handle);
            if (strict && destroyed != vr::VROverlayError_InvalidHandle) overlay_ok(destroyed, "Native VR owned overlay retirement failed.");
        }
        handle = 0;
    }
    void close_keyboard() noexcept { if (keyboard_owned && overlay) overlay->HideKeyboard(); keyboard_pending = keyboard_owned = false; keyboard_cookie++; }
    bool cancel_owned_keyboard(int64_t incoming, int64_t request) noexcept {
        if (!keyboard_owned || incoming != generation || incoming != keyboard_generation || request != keyboard_request
            || !keyboard_cookie || (request > 0 && keyboard_cookie != static_cast<uint64_t>(request))) return false;
        close_keyboard(); return true;
    }
    void destroy_overlays(bool strict = false) {
        close_keyboard(); destroy(thumbnail, strict); destroy(dashboard, strict); destroy(hud, strict);
        hud_image.clear(); dashboard_image.clear(); thumbnail_image.clear(); deferred.clear(); anchored = false; dashboard_key.clear();
    }
    void create_dashboard() {
        if (dashboard || !options.dashboard()) return;
        std::string key = owner + ".dash." + std::to_string(++serial);
        vr::VROverlayHandle_t main_handle = 0, thumb_handle = 0;
        overlay_ok(overlay->CreateDashboardOverlay(key.c_str(), "PitCrew", &main_handle, &thumb_handle), "Cannot create the owned SteamVR dashboard.");
        dashboard = main_handle; thumbnail = thumb_handle;
        dashboard_key = key;
        configure(dashboard); configure(thumbnail);
        overlay_ok(overlay->SetOverlayWidthInMeters(dashboard, options.dashboard_width), "Cannot set dashboard size.");
        overlay_ok(overlay->SetOverlayInputMethod(dashboard, vr::VROverlayInputMethod_Mouse), "Cannot enable dashboard pointer input.");
        overlay_ok(overlay->SetOverlayFlag(dashboard, vr::VROverlayFlags_SendVRDiscreteScrollEvents, true), "Cannot enable dashboard scroll events.");
        const uint8_t red[] = { 230,57,70,255, 230,57,70,255, 230,57,70,255, 230,57,70,255 };
        auto *texture = thumbnail_image.upload(graphics, 2, 2, red);
        vr::Texture_t submitted{texture, vr::TextureType_DirectX, vr::ColorSpace_Gamma};
        overlay_ok(overlay->SetOverlayTexture(thumbnail, &submitted), "Cannot submit the dashboard icon.");
        thumbnail_image.has_content = true;
    }
    void create_overlays(bool recenter = true) {
        std::string key = owner + ".hud." + std::to_string(++serial);
        vr::VROverlayHandle_t created = 0;
        overlay_ok(overlay->CreateOverlay(key.c_str(), "PitCrew HUD", &created), "Cannot create the owned VR HUD.");
        hud = created;
        configure(hud); create_dashboard(); apply_geometry(recenter);
    }
    void apply_geometry(bool recenter) {
        if (!hud) return;
        overlay_ok(overlay->SetOverlayWidthInMeters(hud, options.width), "Cannot set HUD width.");
        overlay_ok(overlay->SetOverlayAlpha(hud, options.alpha), "Cannot set HUD alpha.");
        if (!options.world() || recenter || !anchored) {
            auto transform = relative_transform(options);
            anchored = false;
            if (options.world()) {
                vr::TrackedDevicePose_t pose{};
                system->GetDeviceToAbsoluteTrackingPose(vr::TrackingUniverseStanding, 0, &pose, 1);
                if (world_transform(pose, options, transform)) {
                    overlay_ok(overlay->SetOverlayTransformAbsolute(hud, vr::TrackingUniverseStanding, &transform), "Cannot anchor HUD in world space.");
                    anchor = transform;
                    anchored = true;
                }
            }
            if (!anchored) overlay_ok(overlay->SetOverlayTransformTrackedDeviceRelative(hud, vr::k_unTrackedDeviceIndex_Hmd, &transform), "Cannot place the HMD-relative HUD.");
        } else overlay_ok(overlay->SetOverlayTransformAbsolute(hud, vr::TrackingUniverseStanding, &anchor), "Cannot preserve the owned HUD anchor.");
        if (options.visible() && hud_image.has_content) overlay_ok(overlay->ShowOverlay(hud), "Cannot show the owned HUD.");
        else overlay->HideOverlay(hud);
        if (dashboard) overlay_ok(overlay->SetOverlayWidthInMeters(dashboard, options.dashboard_width), "Cannot resize the dashboard.");
    }
    void append_critical(std::vector<Event> &events, Event event) {
        if (events.size() >= 128) {
            auto disposable = std::find_if(events.begin(), events.end(), [](const Event &item) { return item.kind <= 5; });
            if (disposable == events.end()) throw Failure(-106, 0, "VR critical event queue exceeded its bound.");
            events.erase(disposable);
        }
        events.push_back(std::move(event));
    }
    Event pointer_record(uint32_t kind, float x, float y, float scroll = 0) const {
        Event result{kind, generation, x, y, scroll, {}};
        result.width = dashboard_image.input_width; result.height = dashboard_image.input_height; return result;
    }
    void keyboard_event(const vr::VREvent_t &event, std::vector<Event> &events) {
        if (event.eventType != vr::VREvent_KeyboardDone && event.eventType != vr::VREvent_KeyboardClosed && event.eventType != vr::VREvent_KeyboardClosed_Global) return;
        if (!keyboard_owned || event.data.keyboard.uUserValue != keyboard_cookie || event.data.keyboard.overlayHandle != dashboard) return;
        if (event.eventType == vr::VREvent_KeyboardDone && keyboard_pending) {
            std::array<char, 32769> text{};
            uint32_t count = overlay->GetKeyboardText(text.data(), static_cast<uint32_t>(text.size()));
            if (count > text.size()) { close_keyboard(); throw Failure(-106, 0, "VR keyboard exceeded its bounded result."); }
            Event result{10, keyboard_generation, 0, 0, 0, std::string(text.data(), strnlen(text.data(), text.size()))}; result.request = keyboard_request; append_critical(events, std::move(result));
            std::fill(text.begin(), text.end(), 0); keyboard_pending = false;
        } else if (event.eventType == vr::VREvent_KeyboardClosed || event.eventType == vr::VREvent_KeyboardClosed_Global) {
            if (keyboard_pending) { Event result{11, keyboard_generation, 0, 0, 0, {}}; result.request = keyboard_request; append_critical(events, std::move(result)); }
            keyboard_pending = keyboard_owned = false;
        }
    }
    void cancel_keyboard(std::vector<Event> &events) {
        if (keyboard_pending) { Event result{11, keyboard_generation, 0, 0, 0, {}}; result.request = keyboard_request; append_critical(events, std::move(result)); }
        close_keyboard();
    }
    void pointer_leave(std::vector<Event> &events) {
        if (dashboard_image.has_cursor || dashboard_image.left_down) append_critical(events, pointer_record(5, dashboard_image.cursor_x, dashboard_image.cursor_y));
        dashboard_image.has_cursor = dashboard_image.left_down = false;
    }
public:
    ~Session() { stop(); }
    // Exercises the actual cancellation predicate/state transition without initializing OpenVR or calling an SDK keyboard.
    static int probe_keyboard_owner() {
        Session session; session.generation = session.keyboard_generation = 11;
        session.keyboard_request = 101; session.keyboard_cookie = 101;
        session.keyboard_pending = session.keyboard_owned = true;
        bool current = session.cancel_owned_keyboard(11, 101) && !session.keyboard_owned && !session.keyboard_pending;
        session.keyboard_request = 102; session.keyboard_cookie = 102;
        session.keyboard_pending = session.keyboard_owned = true;
        bool newer = !session.cancel_owned_keyboard(11, 101) && session.keyboard_owned && session.keyboard_cookie == 102;
        bool generation = !session.cancel_owned_keyboard(10, 102) && session.keyboard_owned;
        session.keyboard_cookie = 103;
        bool cookie = !session.cancel_owned_keyboard(11, 102) && session.keyboard_owned;
        session.keyboard_cookie = 102; session.keyboard_owned = false;
        bool foreign = !session.cancel_owned_keyboard(11, 102) && !session.keyboard_owned;
        session.keyboard_owned = true; session.keyboard_pending = false;
        bool completed = session.cancel_owned_keyboard(11, 102) && !session.keyboard_owned;
        std::cout << "{\"probe\":\"native_keyboard_owner_state\",\"current_request_canceled\":" << (current ? "true" : "false")
            << ",\"newer_request_preserved\":" << (newer ? "true" : "false") << ",\"stale_generation_ignored\":" << (generation ? "true" : "false")
            << ",\"cookie_mismatch_ignored\":" << (cookie ? "true" : "false") << ",\"unowned_keyboard_untouched\":" << (foreign ? "true" : "false")
            << ",\"completed_owned_dialog_closed\":" << (completed ? "true" : "false") << ",\"sdk_keyboard_called\":false,\"compositor_tested\":false}\n";
        return current && newer && generation && cookie && foreign && completed ? 0 : 1;
    }
    bool active() const { return initialized && hud; }
    bool quit_requested() const { return quit; }
    void start(Reader &reader) {
        stop(); generation = reader.get<int64_t>(); options = Options::read(reader); reader.end();
        if (generation < 1) throw Failure(-106, 0, "Invalid content generation.");
        if (!vr::VR_IsRuntimeInstalled() || !running_vr_server()) throw Failure(-100, 0, "SteamVR is not running or its runtime is not registered.");
        if (!vr::VR_IsHmdPresent()) throw Failure(-101, 0, "SteamVR reports no connected headset.");

        vr::EVRInitError error = vr::VRInitError_None;
        // A background connection is a non-launching preflight. Only attach as Overlay to an already running server.
        system = vr::VR_Init(&error, vr::VRApplication_Background);
        if (error != vr::VRInitError_None || !system) throw Failure(-100, static_cast<int>(error), "SteamVR background connection is unavailable.");
        vr::VR_Shutdown(); system = nullptr;
        if (!running_vr_server()) throw Failure(-100, 0, "SteamVR stopped before overlay attachment.");
        error = vr::VRInitError_None;
        system = vr::VR_Init(&error, vr::VRApplication_Overlay);
        if (error != vr::VRInitError_None || !system) throw Failure(-103, static_cast<int>(error), "OpenVR overlay initialization failed.");
        initialized = true; overlay = vr::VROverlay();
        if (!overlay || !vr::VRCompositor()) throw Failure(-103, 0, "The OpenVR overlay/compositor interface is unavailable.");
        graphics.open(system);
        owner = "pitcrew.rust." + std::to_string(GetCurrentProcessId()) + "." + std::to_string(std::chrono::steady_clock::now().time_since_epoch().count());
        quit = false; create_overlays();
    }
    void stop() noexcept {
        if (initialized) { destroy_overlays(); vr::VR_Shutdown(); }
        initialized = false; system = nullptr; overlay = nullptr; graphics.close();
    }
    void require() const { if (!initialized || !overlay) throw Failure(-103, 0, "OpenVR session is not active."); }
    void apply(Reader &reader) {
        require(); Options updated = Options::read(reader); reader.end();
        bool recenter = updated.world() != options.world() || updated.distance != options.distance || updated.height != options.height;
        options = updated;
        if (!options.dashboard()) { close_keyboard(); destroy(thumbnail); destroy(dashboard); dashboard_image.clear(); thumbnail_image.clear(); deferred.clear(); }
        else create_dashboard();
        apply_geometry(recenter);
    }
    void recenter(Reader &reader) { require(); reader.end(); apply_geometry(true); }
    int64_t clear(Reader &reader) {
        require(); int64_t next_generation = reader.get<int64_t>(); reader.end();
        if (next_generation < 1) throw Failure(-106, 0, "Invalid clear generation.");
        generation = std::max(generation, next_generation);
        // Replacing our handles also retires old controller events, not just old texture bytes.
        bool restore_dashboard = dashboard && overlay->IsActiveDashboardOverlay(dashboard);
        bool preserve_anchor = anchored; auto previous_anchor = anchor;
        destroy_overlays(true); anchored = preserve_anchor; anchor = previous_anchor; create_overlays(false);
        if (restore_dashboard && dashboard && overlay->IsDashboardVisible()) overlay->ShowDashboard(dashboard_key.c_str());
        return generation;
    }
    void frame(bool is_dashboard, Reader &reader) {
        require(); int64_t incoming = reader.get<int64_t>(); uint32_t width = reader.get<uint32_t>(), height = reader.get<uint32_t>();
        uint64_t bytes = static_cast<uint64_t>(width) * height * 4;
        if (!width || !height || width > 4096 || height > 4096 || width > static_cast<uint32_t>(graphics.maximum_texture) || height > static_cast<uint32_t>(graphics.maximum_texture) || bytes > maximum_frame || bytes != reader.data.size() - reader.at) throw Failure(-106, 0, "Invalid bounded RGBA texture dimensions.");
        if (incoming != generation) throw Failure(-107, 0, "Stale VR frame ignored.");
        auto handle = is_dashboard ? dashboard : hud;
        if (!handle) throw Failure(-107, 0, "VR overlay is not available for this frame.");
        Image &image = is_dashboard ? dashboard_image : hud_image;
        auto *texture = image.upload(graphics, width, height, reader.data.data() + reader.at);
        if (!texture) throw Failure(-105, 0, "The overlay texture was not created.");
        if (is_dashboard && (image.input_width != width || image.input_height != height)) {
            vr::VREvent_t ignored{};
            for (int n = 0; n < 256 && overlay->PollNextOverlayEvent(dashboard, &ignored, sizeof(ignored)); n++) {
                if (ignored.eventType == vr::VREvent_OverlayHidden) cancel_keyboard(deferred);
                keyboard_event(ignored, deferred);
            }
            pointer_leave(deferred);
            vr::HmdVector2_t scale{{static_cast<float>(width), static_cast<float>(height)}};
            overlay_ok(overlay->SetOverlayMouseScale(dashboard, &scale), "Cannot set dashboard input pixel scale.");
            image.input_width = width; image.input_height = height;
        }
        vr::Texture_t submitted{texture, vr::TextureType_DirectX, vr::ColorSpace_Gamma};
        overlay_ok(overlay->SetOverlayTexture(handle, &submitted), "OpenVR rejected the Direct3D overlay texture.");
        image.has_content = true;
        if (!is_dashboard && options.visible()) overlay_ok(overlay->ShowOverlay(hud), "Cannot display the submitted HUD.");
    }
    void keyboard(Reader &reader) {
        require(); int64_t incoming = reader.get<int64_t>(), request = reader.get<int64_t>(); uint32_t flags = reader.get<uint32_t>(), maximum = reader.get<uint32_t>(), length = reader.get<uint32_t>();
        if (length > 32768 || length != reader.data.size() - reader.at || maximum < 1 || maximum > 8192 || (flags & ~3u)) throw Failure(-106, 0, "Invalid bounded VR keyboard request.");
        if (incoming != generation || !dashboard || request < 0) throw Failure(-107, 0, "Stale VR keyboard request ignored.");
        if (request > 0 && request < keyboard_request && keyboard_generation == generation) throw Failure(-107, 0, "Older VR keyboard request ignored.");
        std::string initial(reinterpret_cast<const char *>(reader.data.data() + reader.at), length);
        if (initial.find('\0') != std::string::npos) throw Failure(-106, 0, "VR keyboard input contains a null terminator.");
        close_keyboard(); keyboard_cookie = request ? static_cast<uint64_t>(request) : (0x8000000000000000ull | ++serial); keyboard_generation = generation; keyboard_request = request;
        auto error = overlay->ShowKeyboardForOverlay(dashboard, (flags & 1) ? vr::k_EGamepadTextInputModePassword : vr::k_EGamepadTextInputModeNormal,
            (flags & 2) ? vr::k_EGamepadTextInputLineModeMultipleLines : vr::k_EGamepadTextInputLineModeSingleLine,
            vr::KeyboardFlag_Modal, "PitCrew", maximum, initial.c_str(), keyboard_cookie);
        std::fill(initial.begin(), initial.end(), '\0');
        overlay_ok(error, "Cannot open the native SteamVR keyboard."); keyboard_pending = keyboard_owned = true;
    }
    void cancel_keyboard_request(Reader &reader) {
        require(); int64_t incoming = reader.get<int64_t>(), request = reader.get<int64_t>(); reader.end();
        if (incoming < 1 || request < 0) throw Failure(-106, 0, "Invalid VR keyboard cancellation identity.");
        cancel_owned_keyboard(incoming, request);
    }
    Writer poll(Reader &reader) {
        require(); reader.end(); std::vector<Event> events = std::move(deferred); deferred.clear();
        vr::VREvent_t event{};
        for (int n = 0; n < 256 && system->PollNextEvent(&event, sizeof(event)); n++) {
            if (event.eventType == vr::VREvent_Quit) { system->AcknowledgeQuit_Exiting(); quit = true; }
            if (event.eventType == vr::VREvent_DashboardDeactivated) { cancel_keyboard(events); pointer_leave(events); }
            keyboard_event(event, events);
        }
        for (auto handle : {hud, dashboard, thumbnail}) {
            if (!handle) continue;
            for (int n = 0; n < 256 && overlay->PollNextOverlayEvent(handle, &event, sizeof(event)); n++) {
                if (event.eventType == vr::VREvent_Quit) { system->AcknowledgeQuit_Exiting(); quit = true; }
                if (handle != dashboard) continue;
                if (event.eventType == vr::VREvent_OverlayHidden) { cancel_keyboard(events); pointer_leave(events); }
                keyboard_event(event, events);
                if (dashboard_image.input_height == 0) continue;
                if (event.eventType == vr::VREvent_FocusLeave) { pointer_leave(events); continue; }
                if (event.eventType == vr::VREvent_ScrollDiscrete || event.eventType == vr::VREvent_ScrollSmooth) {
                    if (events.size() < 96 && dashboard_image.has_cursor && std::isfinite(event.data.scroll.ydelta)) events.push_back(pointer_record(4, dashboard_image.cursor_x, dashboard_image.cursor_y, event.data.scroll.ydelta));
                    continue;
                }
                if (event.eventType != vr::VREvent_MouseMove && event.eventType != vr::VREvent_MouseButtonDown && event.eventType != vr::VREvent_MouseButtonUp) continue;
                float x = event.data.mouse.x, y = dashboard_image.input_height - event.data.mouse.y;
                if (!std::isfinite(x) || !std::isfinite(y)) continue;
                x = std::clamp(x, 0.f, static_cast<float>(dashboard_image.input_width)); y = std::clamp(y, 0.f, static_cast<float>(dashboard_image.input_height));
                dashboard_image.cursor_x = x; dashboard_image.cursor_y = y; dashboard_image.has_cursor = true;
                if (event.eventType == vr::VREvent_MouseMove && events.size() < 96) events.push_back(pointer_record(1, x, y));
                else if (event.eventType == vr::VREvent_MouseButtonDown && event.data.mouse.button == vr::VRMouseButton_Left) { dashboard_image.left_down = true; append_critical(events, pointer_record(2, x, y)); }
                else if (event.eventType == vr::VREvent_MouseButtonUp && event.data.mouse.button == vr::VRMouseButton_Left) { dashboard_image.left_down = false; append_critical(events, pointer_record(3, x, y)); }
            }
        }
        if (options.world() && !anchored && !quit) apply_geometry(false);
        uint32_t flags = (hud ? 1u : 0u) | (dashboard ? 2u : 0u) | (dashboard && overlay->IsActiveDashboardOverlay(dashboard) ? 4u : 0u) | (quit ? 8u : 0u);
        Writer result; result.add(flags); result.add<uint32_t>(static_cast<uint32_t>(events.size()));
        for (const auto &item : events) { result.add(item.kind); result.add(item.generation); result.add(item.request); result.add(item.x); result.add(item.y); result.add(item.scroll); result.add(item.width); result.add(item.height); result.string(item.text); }
        if (quit) stop();
        return result;
    }
};


int main(int argc,char **argv){
    if(argc==2 && std::strcmp(argv[1],"--probe-keyboard-owner")==0)return Session::probe_keyboard_owner();
    if(argc!=2 || std::strcmp(argv[1],"--stdio")!=0)return 64;
    _setmode(_fileno(stdin),_O_BINARY);_setmode(_fileno(stdout),_O_BINARY);
    Session session;
    for(;;){
        std::vector<uint8_t> header(24);
        if(std::fread(header.data(),1,header.size(),stdin)!=header.size())break;
            Reader packet{header}; uint32_t received_magic = packet.get<uint32_t>(), version = packet.get<uint32_t>(), command = packet.get<uint32_t>(), length = packet.get<uint32_t>(); uint64_t sequence = packet.get<uint64_t>();
            if (received_magic != magic || version != protocol_version || command < 1 || command > 10 || length > maximum_frame + 32) break;
            std::vector<uint8_t> payload(length);
            if (length && std::fread(payload.data(),1,length,stdin)!=length) break;
            Writer data; int code = 0, native = 0; std::string message;
            try {
                Reader reader{payload};
                switch (command) {
                    case 1: session.start(reader); break;
                    case 2: session.apply(reader); break;
                    case 3: session.recenter(reader); break;
                    case 4: data.add<int64_t>(session.clear(reader)); break;
                    case 5: session.frame(false, reader); break;
                    case 6: session.frame(true, reader); break;
                    case 7: data = session.poll(reader); break;
                    case 8: session.keyboard(reader); break;
                    case 9: reader.end(); session.stop(); break;
                    case 10: session.cancel_keyboard_request(reader); break;
                }
            } catch (const Failure &error) { code = error.code; native = error.native; message = error.what(); }
            catch (...) { code = -106; message = "Native VR operation failed."; }
            if (command == 8) std::fill(payload.begin(), payload.end(), 0);
            Writer response; response.add<int32_t>(code); response.add<int32_t>(native); response.string(message); response.data.insert(response.data.end(), data.data.begin(), data.data.end());
            Writer reply; reply.add(magic); reply.add(protocol_version); reply.add(command | 0x80000000u); reply.add<uint32_t>(static_cast<uint32_t>(response.data.size())); reply.add(sequence);
            if (std::fwrite(reply.data.data(),1,reply.data.size(),stdout)!=reply.data.size() || std::fwrite(response.data.data(),1,response.data.size(),stdout)!=response.data.size() || std::fflush(stdout) || command == 9 || session.quit_requested()) break;
        }
    return 0;
}
