// Native process boundary: official OpenVR C++ ABI and real GLX textures never cross into managed memory layouts.
#define GL_GLEXT_PROTOTYPES
#include "openvr.h"
#include <X11/Xlib.h>
#include <GL/gl.h>
#include <GL/glx.h>
#include <GL/glext.h>
#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <dirent.h>
#include <dlfcn.h>
#include <fcntl.h>
#include <fstream>
#include <iostream>
#include <limits>
#include <stdexcept>
#include <string>
#include <thread>
#include <vector>
#include <signal.h>
#include <sys/stat.h>
#include <unistd.h>

static_assert(__BYTE_ORDER__ == __ORDER_LITTLE_ENDIAN__, "The packaged wire protocol targets Linux little-endian x86_64.");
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
static int x_error = 0;
static int on_x_error(Display *, XErrorEvent *event) { x_error = event->error_code; return 0; }
static int on_x_io_error(Display *) { _exit(72); }

class Graphics {
    Display *display = nullptr; GLXContext context = nullptr; GLXPbuffer surface = 0;
public:
    int maximum_texture = 0;
    ~Graphics() { close(); }
    void open() {
        if (display) return;
        if (!std::getenv("DISPLAY") || !*std::getenv("DISPLAY")) throw Failure(-102, 0, "VR OpenGL requires an X11/XWayland DISPLAY.");
        XSetErrorHandler(on_x_error); XSetIOErrorHandler(on_x_io_error);
        display = XOpenDisplay(nullptr);
        if (!display) throw Failure(-102, 0, "Cannot connect to the VR X11/XWayland display.");
        int attributes[] = { GLX_X_RENDERABLE, True, GLX_DRAWABLE_TYPE, GLX_PBUFFER_BIT, GLX_RENDER_TYPE, GLX_RGBA_BIT,
            GLX_RED_SIZE, 8, GLX_GREEN_SIZE, 8, GLX_BLUE_SIZE, 8, GLX_ALPHA_SIZE, 8, GLX_DOUBLEBUFFER, False, None };
        int count = 0;
        GLXFBConfig *configs = glXChooseFBConfig(display, DefaultScreen(display), attributes, &count);
        if (!configs || count == 0) { if (configs) XFree(configs); throw Failure(-102, 0, "No GLX RGBA pbuffer configuration."); }
        context = glXCreateNewContext(display, configs[0], GLX_RGBA_TYPE, nullptr, True);
        int size[] = { GLX_PBUFFER_WIDTH, 4, GLX_PBUFFER_HEIGHT, 4, None };
        surface = glXCreatePbuffer(display, configs[0], size); XFree(configs); XSync(display, False);
        if (!context || !surface || x_error || !glXMakeContextCurrent(display, surface, surface, context)) throw Failure(-102, x_error, "Cannot create the private GLX context.");
        const char *version = reinterpret_cast<const char *>(glGetString(GL_VERSION));
        int major = 0, minor = 0;
        if (!version || std::sscanf(version, "%d.%d", &major, &minor) != 2 || major < 3 || (major == 3 && minor < 3)) throw Failure(-105, 0, "VR transport requires OpenGL 3.3 or newer.");
        glGetIntegerv(GL_MAX_TEXTURE_SIZE, &maximum_texture);
        glPixelStorei(GL_UNPACK_ALIGNMENT, 1); glPixelStorei(GL_UNPACK_ROW_LENGTH, 0);
    }
    void close() noexcept {
        if (display) {
            if (context) { glXMakeContextCurrent(display, None, None, nullptr); glXDestroyContext(display, context); }
            if (surface) glXDestroyPbuffer(display, surface);
            XCloseDisplay(display);
        }
        display = nullptr; context = nullptr; surface = 0;
    }
};

struct Image {
    std::array<GLuint, 3> textures{};
    std::array<GLsync, 3> fences{};
    std::array<uint32_t, 3> widths{}, heights{};
    size_t next = 0;
    uint32_t input_width = 0, input_height = 0;
    float cursor_x = 0, cursor_y = 0;
    bool has_cursor = false, left_down = false;
    bool has_content = false;
    void clear() noexcept {
        for (auto fence : fences) if (fence) glDeleteSync(fence);
        glDeleteTextures(3, textures.data()); textures.fill(0); fences.fill(nullptr); widths.fill(0); heights.fill(0);
        next = 0; input_width = input_height = 0; has_content = has_cursor = left_down = false; cursor_x = cursor_y = 0;
    }
    GLuint upload(uint32_t width, uint32_t height, const uint8_t *pixels) {
        size_t index = next++ % textures.size();
        if (fences[index]) {
            GLenum ready = glClientWaitSync(fences[index], GL_SYNC_FLUSH_COMMANDS_BIT, 100000000);
            if (ready == GL_TIMEOUT_EXPIRED) throw Failure(-108, 0, "The overlay GPU upload is still busy.");
            if (ready != GL_ALREADY_SIGNALED && ready != GL_CONDITION_SATISFIED) throw Failure(-105, 0, "The overlay GPU fence failed.");
            glDeleteSync(fences[index]); fences[index] = nullptr;
        }
        if (!textures[index]) {
            glGenTextures(1, &textures[index]); glBindTexture(GL_TEXTURE_2D, textures[index]);
            glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR); glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
            glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE); glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
            glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_BASE_LEVEL, 0); glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAX_LEVEL, 0);
        } else glBindTexture(GL_TEXTURE_2D, textures[index]);
        glPixelStorei(GL_UNPACK_ALIGNMENT, 1); glPixelStorei(GL_UNPACK_ROW_LENGTH, 0);
        if (widths[index] != width || heights[index] != height) {
            glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA8, static_cast<GLsizei>(width), static_cast<GLsizei>(height), 0, GL_RGBA, GL_UNSIGNED_BYTE, pixels);
            widths[index] = width; heights[index] = height;
        } else glTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, static_cast<GLsizei>(width), static_cast<GLsizei>(height), GL_RGBA, GL_UNSIGNED_BYTE, pixels);
        if (glGetError() != GL_NO_ERROR) throw Failure(-105, 0, "OpenGL texture upload failed.");
        fences[index] = glFenceSync(GL_SYNC_GPU_COMMANDS_COMPLETE, 0); glFlush();
        return textures[index];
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
static bool running_vr_server() {
    DIR *directory = opendir("/proc"); if (!directory) return false;
    bool found = false;
    while (dirent *entry = readdir(directory)) {
        if (entry->d_name[0] < '0' || entry->d_name[0] > '9') continue;
        std::string process = std::string("/proc/") + entry->d_name;
        struct stat information{};
        if (stat(process.c_str(), &information) != 0 || information.st_uid != geteuid()) continue;
        std::ifstream file(process + "/comm"); std::string name;
        if (std::getline(file, name) && name == "vrserver") { found = true; break; }
    }
    closedir(directory); return found;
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
        // The wire format is straight RGBA, with row zero at the top. GL stores that row at t=0.
        vr::VRTextureBounds_t bounds{0, 1, 1, 0};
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
        GLuint texture = thumbnail_image.upload(2, 2, red);
        vr::Texture_t submitted{reinterpret_cast<void *>(static_cast<uintptr_t>(texture)), vr::TextureType_OpenGL, vr::ColorSpace_Gamma};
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
        graphics.open();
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
        owner = "pitcrew.linux." + std::to_string(getpid()) + "." + std::to_string(std::chrono::steady_clock::now().time_since_epoch().count());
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
        GLuint texture = image.upload(width, height, reader.data.data() + reader.at);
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
        vr::Texture_t submitted{reinterpret_cast<void *>(static_cast<uintptr_t>(texture)), vr::TextureType_OpenGL, vr::ColorSpace_Gamma};
        overlay_ok(overlay->SetOverlayTexture(handle, &submitted), "OpenVR rejected the OpenGL overlay texture.");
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

static bool read_exact(int descriptor, void *destination, size_t length) {
    auto p = static_cast<uint8_t *>(destination);
    while (length) { ssize_t n = read(descriptor, p, length); if (n < 0 && errno == EINTR) continue; if (n <= 0) return false; p += n; length -= static_cast<size_t>(n); }
    return true;
}
static bool write_exact(int descriptor, const void *source, size_t length) {
    auto p = static_cast<const uint8_t *>(source);
    while (length) { ssize_t n = write(descriptor, p, length); if (n < 0 && errno == EINTR) continue; if (n <= 0) return false; p += n; length -= static_cast<size_t>(n); }
    return true;
}
static int stdio_host() {
    // Libraries/subprocesses get /dev/null, not our private frame or keyboard streams.
    int input = fcntl(0, F_DUPFD_CLOEXEC, 3), output = fcntl(1, F_DUPFD_CLOEXEC, 3);
    int null = open("/dev/null", O_RDWR | O_CLOEXEC);
    if (input < 0 || output < 0 || null < 0) return 70;
    dup2(null, 0); dup2(null, 1); dup2(null, 2); close(null); signal(SIGPIPE, SIG_IGN);
    const pid_t parent = getppid();
    std::atomic<bool> finished{false};
    std::thread watchdog([&] { while (!finished.load()) { if (getppid() != parent) _exit(73); std::this_thread::sleep_for(std::chrono::milliseconds(100)); } });
    {
        Session session;
        for (;;) {
            std::vector<uint8_t> header(24);
            if (!read_exact(input, header.data(), header.size())) break;
            Reader packet{header}; uint32_t received_magic = packet.get<uint32_t>(), version = packet.get<uint32_t>(), command = packet.get<uint32_t>(), length = packet.get<uint32_t>(); uint64_t sequence = packet.get<uint64_t>();
            if (received_magic != magic || version != protocol_version || command < 1 || command > 10 || length > maximum_frame + 32) break;
            std::vector<uint8_t> payload(length);
            if (!read_exact(input, payload.data(), payload.size())) break;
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
            if (!write_exact(output, reply.data.data(), reply.data.size()) || !write_exact(output, response.data.data(), response.data.size()) || command == 9 || session.quit_requested()) break;
        }
    }
    finished = true; watchdog.join(); close(input); close(output); return 0;
}

static int probe_gl() {
    Graphics graphics; graphics.open(); Image image;
    const std::array<uint8_t, 16> pixels{{255,0,0,128, 0,255,0,255, 0,0,255,255, 255,255,255,64}};
    bool readback = true, sampling = true;
    for (int frame = 0; frame < 12; frame++) {
        GLuint texture = image.upload(2, 2, pixels.data()); if (!texture) throw Failure(-105, 0, "GL probe fence did not become ready.");
        glBindTexture(GL_TEXTURE_2D, texture); std::array<uint8_t, 16> returned{};
        glGetTexImage(GL_TEXTURE_2D, 0, GL_RGBA, GL_UNSIGNED_BYTE, returned.data()); readback &= returned == pixels;
        glViewport(0, 0, 2, 2); glDisable(GL_BLEND); glDisable(GL_DITHER); glEnable(GL_TEXTURE_2D);
        glTexEnvi(GL_TEXTURE_ENV, GL_TEXTURE_ENV_MODE, GL_REPLACE); glMatrixMode(GL_PROJECTION); glLoadIdentity(); glMatrixMode(GL_MODELVIEW); glLoadIdentity();
        glBegin(GL_QUADS); glTexCoord2f(0,0); glVertex2f(-1,-1); glTexCoord2f(1,0); glVertex2f(1,-1); glTexCoord2f(1,1); glVertex2f(1,1); glTexCoord2f(0,1); glVertex2f(-1,1); glEnd();
        glFinish(); returned.fill(0); glReadPixels(0, 0, 2, 2, GL_RGBA, GL_UNSIGNED_BYTE, returned.data()); sampling &= returned == pixels;
    }
    std::cout << "{\"probe\":\"real_glx_texture\",\"upload_readback\":" << (readback ? "true" : "false") << ",\"texture_sampling\":" << (sampling ? "true" : "false") << ",\"ring_frames\":12,\"top_left_wire\":true,\"bounds\":[0,1,1,0],\"compositor_tested\":false,\"renderer\":\"" << glGetString(GL_RENDERER) << "\"}\n";
    image.clear(); return readback && sampling && glGetError() == GL_NO_ERROR ? 0 : 1;
}
static int probe_abi() {
    Options options; vr::TrackedDevicePose_t pose{}; pose.bDeviceIsConnected = pose.bPoseIsValid = true;
    pose.mDeviceToAbsoluteTracking.m[0][0] = pose.mDeviceToAbsoluteTracking.m[1][1] = pose.mDeviceToAbsoluteTracking.m[2][2] = 1; pose.mDeviceToAbsoluteTracking.m[1][3] = 1.7f;
    vr::HmdMatrix34_t result{}; bool placement = world_transform(pose, options, result) && std::abs(result.m[0][3]) < .001f && std::abs(result.m[1][3] - 1.4f) < .001f && std::abs(result.m[2][3] + 2) < .001f && result.m[2][2] == 1;
    pose.bPoseIsValid = false; bool rejected = !world_transform(pose, options, result);
    Writer packet; packet.add<uint32_t>(magic); packet.add<uint32_t>(protocol_version); packet.add<uint32_t>(9); packet.add<uint32_t>(0); packet.add<uint64_t>(123);
    std::cout << "{\"probe\":\"official_header_and_wire\",\"sdk\":\"v2.5.1\",\"system\":\"" << vr::IVRSystem_Version << "\",\"overlay\":\"" << vr::IVROverlay_Version << "\",\"event_bytes\":" << sizeof(vr::VREvent_t) << ",\"pose_bytes\":" << sizeof(vr::TrackedDevicePose_t) << ",\"wire_header_bytes\":" << packet.data.size() << ",\"world_placement\":" << (placement ? "true" : "false") << ",\"invalid_pose_rejected\":" << (rejected ? "true" : "false") << ",\"compositor_tested\":false}\n";
    return placement && rejected && packet.data.size() == 24 ? 0 : 1;
}
int main(int argc, char **argv) {
    try {
        if (argc != 2) return 64;
        std::string mode = argv[1];
        if (mode == "--stdio") return stdio_host();
        if (mode == "--probe-gl") return probe_gl();
        if (mode == "--probe-abi") return probe_abi();
        if (mode == "--probe-keyboard-owner") return Session::probe_keyboard_owner();
        if (mode == "--probe-client") {
            Dl_info client{}; dladdr(reinterpret_cast<void *>(&vr::VR_InitInternal2), &client);
            std::cout << "{\"probe\":\"official_client_load\",\"runtime_registered\":" << (vr::VR_IsRuntimeInstalled() ? "true" : "false") << ",\"hmd_present\":" << (vr::VR_IsHmdPresent() ? "true" : "false") << ",\"client\":\"" << (client.dli_fname ? client.dli_fname : "") << "\",\"runtime_initialized\":false,\"compositor_tested\":false}\n"; return 0;
        }
        return 64;
    } catch (const Failure &error) { std::cerr << "VR probe failed code=" << error.code << " native=" << error.native << ": " << error.what() << '\n'; return 1; }
    catch (...) { std::cerr << "VR probe failed.\n"; return 1; }
}
