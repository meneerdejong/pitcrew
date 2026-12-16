//! GTK and its GLib loop run only in the renderer process. Resolve the 4.1
//! runtime at launch so a machine without WebKit can still run the dashboard.
use super::{emit, Boot, Command, Event, Placement, FAILED};
use libloading::Library;
use std::{
    cell::Cell,
    ffi::{c_char, c_int, c_ulong, c_void, CStr, CString},
    ptr::null_mut,
    sync::mpsc::{self, Receiver},
    time::Duration,
};

type Ptr = *mut c_void;
type Str = *const c_char;
const MISSING: &str = "ui.paintbooth.no_webkit";

macro_rules! api {
    ($name:ident { $($symbol:ident : ($($arg:ty),*) $(-> $out:ty)?),* $(,)? }) => {
        #[allow(non_snake_case)] // Native Xlib symbol names.
        struct $name { $($symbol:unsafe extern "C" fn($($arg),*) $(-> $out)?,)* }
        impl $name {
            unsafe fn load(lib:&Library)->Result<Self,String> {
                Ok(Self { $($symbol:*lib.get(concat!(stringify!($symbol),"\0").as_bytes()).map_err(|_|MISSING)?,)* })
            }
        }
    };
}

api! {Api {
    gtk_init_check:(Ptr,Ptr)->c_int,
    gtk_window_new:(c_int)->Ptr,
    gtk_window_set_title:(Ptr,Str),
    gtk_window_set_decorated:(Ptr,c_int),
    gtk_window_set_default_size:(Ptr,c_int,c_int),
    gtk_window_resize:(Ptr,c_int,c_int),
    gtk_window_present:(Ptr),
    gtk_container_add:(Ptr,Ptr),
    gtk_widget_realize:(Ptr),
    gtk_widget_show_all:(Ptr),
    gtk_widget_hide:(Ptr),
    gtk_widget_destroy:(Ptr),
    gtk_widget_get_window:(Ptr)->Ptr,
    gtk_widget_grab_focus:(Ptr),
    gtk_file_chooser_native_new:(Str,Ptr,c_int,Str,Str)->Ptr,
    gtk_file_chooser_set_current_name:(Ptr,Str),
    gtk_file_chooser_get_uri:(Ptr)->*mut c_char,
    gtk_native_dialog_run:(Ptr)->c_int,
    g_signal_connect_data:(Ptr,Str,Ptr,Ptr,Ptr,c_int)->c_ulong,
    g_main_context_iteration:(Ptr,c_int)->c_int,
    g_object_unref:(Ptr),
    g_free:(Ptr),
    webkit_web_view_new:()->Ptr,
    webkit_web_view_get_context:(Ptr)->Ptr,
    webkit_web_view_get_settings:(Ptr)->Ptr,
    webkit_settings_set_enable_webgl:(Ptr,c_int),
    webkit_settings_set_enable_developer_extras:(Ptr,c_int),
    webkit_web_view_load_uri:(Ptr,Str),
    webkit_web_view_get_title:(Ptr)->Str,
    webkit_web_view_run_javascript:(Ptr,Str,Ptr,Ptr,Ptr),
    webkit_navigation_policy_decision_get_navigation_action:(Ptr)->Ptr,
    webkit_navigation_action_get_request:(Ptr)->Ptr,
    webkit_uri_request_get_uri:(Ptr)->Str,
    webkit_policy_decision_ignore:(Ptr),
    webkit_download_get_request:(Ptr)->Ptr,
    webkit_download_set_destination:(Ptr,Str),
    webkit_download_cancel:(Ptr),
}}

api! {X11 {
    gdk_window_get_display:(Ptr)->Ptr,
    gdk_x11_display_get_xdisplay:(Ptr)->Ptr,
    gdk_x11_window_get_xid:(Ptr)->c_ulong,
    gdk_window_set_override_redirect:(Ptr,c_int),
    XDefaultRootWindow:(Ptr)->c_ulong,
    XReparentWindow:(Ptr,c_ulong,c_ulong,c_int,c_int)->c_int,
    XMoveResizeWindow:(Ptr,c_ulong,c_int,c_int,u32,u32)->c_int,
    XFlush:(Ptr)->c_int,
    XSetInputFocus:(Ptr,c_ulong,c_int,c_ulong)->c_int,
}}

struct Host {
    api: Api,
    boot: Boot,
    win: Ptr,
    web: Ptr,
    x: Option<X11>,
    placement: Cell<Placement>,
    docked: Cell<bool>,
    revision: Cell<u64>,
    flushed: Cell<bool>,
}

impl Host {
    unsafe fn connect(&self, widget: Ptr, signal: &CStr, callback: Ptr) -> bool {
        (self.api.g_signal_connect_data)(
            widget,
            signal.as_ptr(),
            callback,
            self as *const _ as Ptr,
            null_mut(),
            0,
        ) != 0
    }

    unsafe fn pause(&self, paused: bool) {
        let n = self.revision.get() + 1;
        self.revision.set(n);
        self.execute(&format!("window.__pitcrewFrameGate?.apply({n},{paused})"));
    }

    unsafe fn execute(&self, script: &str) {
        let Ok(script) = CString::new(script) else {
            return;
        };
        (self.api.webkit_web_view_run_javascript)(
            self.web,
            script.as_ptr(),
            null_mut(),
            null_mut(),
            null_mut(),
        );
    }

    // Only the GTK top-level is moved between the dashboard and the X root.
    // WebKit retains its entire document, input history, layers and WebGL canvas.
    unsafe fn place(&self, next: Placement) {
        let a = &self.api;
        let old = self.placement.replace(next);
        if next == old {
            return;
        }
        let hidden = next == Placement::Hidden;
        if old == Placement::Hidden || hidden {
            self.pause(hidden);
        }
        if hidden {
            (a.gtk_widget_hide)(self.win);
            return;
        }
        let dock = matches!(next, Placement::Dock { .. });
        let moved = dock != self.docked.replace(dock);
        if moved {
            (a.gtk_widget_hide)(self.win);
            (a.gtk_window_set_decorated)(self.win, (!dock) as i32);
        }
        if let Some(x11) = &self.x {
            let gdk = (a.gtk_widget_get_window)(self.win);
            let d = (x11.gdk_x11_display_get_xdisplay)((x11.gdk_window_get_display)(gdk));
            let w = (x11.gdk_x11_window_get_xid)(gdk);
            if moved {
                (x11.gdk_window_set_override_redirect)(gdk, dock as i32);
                let parent = if dock {
                    self.boot.parent as c_ulong
                } else {
                    (x11.XDefaultRootWindow)(d)
                };
                (x11.XReparentWindow)(d, w, parent, 0, 0);
            }
            if let Placement::Dock {
                x,
                y,
                width,
                height,
            } = next
            {
                (a.gtk_window_resize)(self.win, width, height);
                (a.gtk_widget_show_all)(self.win);
                (x11.XMoveResizeWindow)(d, w, x, y, width as u32, height as u32);
                (x11.XFlush)(d);
                return;
            }
        }
        (a.gtk_window_resize)(self.win, 1160, 740);
        (a.gtk_widget_show_all)(self.win);
        (a.gtk_window_present)(self.win);
    }

    unsafe fn start(&self) -> Result<(), String> {
        let a = &self.api;
        let title = CString::new(self.boot.title.as_str()).map_err(|_| FAILED)?;
        let url = CString::new(self.boot.url.as_str()).map_err(|_| FAILED)?;
        (a.gtk_window_set_title)(self.win, title.as_ptr());
        (a.gtk_window_set_default_size)(self.win, 960, 600);
        (a.gtk_container_add)(self.win, self.web);
        let settings = (a.webkit_web_view_get_settings)(self.web);
        (a.webkit_settings_set_enable_webgl)(settings, 1);
        (a.webkit_settings_set_enable_developer_extras)(settings, 0);
        if !self.connect(self.win, c"delete-event", close as Ptr)
            || !self.connect(self.web, c"decide-policy", policy as Ptr)
            || !self.connect(self.web, c"notify::title", title_changed as Ptr)
            || !self.connect(self.web, c"web-process-terminated", terminated as Ptr)
            || !self.connect(self.web, c"button-press-event", focus as Ptr)
            || !self.connect(
                (a.webkit_web_view_get_context)(self.web),
                c"download-started",
                download as Ptr,
            )
        {
            return Err(FAILED.into());
        }
        (a.gtk_widget_realize)(self.win);
        self.place(self.boot.placement);
        (a.webkit_web_view_load_uri)(self.web, url.as_ptr());
        Ok(())
    }

    unsafe fn event_loop(&self, commands: Receiver<Command>) {
        let mut closing: Option<std::time::Instant> = None;
        loop {
            // Bound GLib dispatch between command checks even while painting.
            for _ in 0..64 {
                if (self.api.g_main_context_iteration)(null_mut(), 0) == 0 {
                    break;
                }
            }
            if let Some(started) = closing {
                if self.flushed.get() || started.elapsed() > Duration::from_secs(6) {
                    break;
                }
                std::thread::sleep(Duration::from_millis(5));
                continue;
            }
            match commands.recv_timeout(Duration::from_millis(5)) {
                Ok(Command::Place(p)) => self.place(p),
                Ok(Command::Reload) => self.execute(super::RELOAD),
                Ok(Command::Quit) | Err(mpsc::RecvTimeoutError::Disconnected) => {
                    self.place(Placement::Hidden);
                    self.execute(super::FLUSH);
                    closing = Some(std::time::Instant::now());
                }
                Err(mpsc::RecvTimeoutError::Timeout) => (),
            }
        }
    }
}

// GObject invokes these on this process's GTK thread. The boxed host and
// dynamically loaded symbols stay alive until the process exits.
unsafe extern "C" fn policy(_: Ptr, decision: Ptr, kind: i32, host: &Host) -> i32 {
    if kind != 0 && kind != 1 {
        return 0;
    }
    let a = &host.api;
    if kind == 0 {
        let action = (a.webkit_navigation_policy_decision_get_navigation_action)(decision);
        if !action.is_null() {
            let request = (a.webkit_navigation_action_get_request)(action);
            if !request.is_null() {
                let uri = (a.webkit_uri_request_get_uri)(request);
                if !uri.is_null()
                    && CStr::from_ptr(uri)
                        .to_str()
                        .is_ok_and(|s| host.boot.allows(s) || super::own_blob(&host.boot, s))
                {
                    return 0;
                }
            }
        }
    }
    (a.webkit_policy_decision_ignore)(decision);
    1
}

unsafe extern "C" fn title_changed(web: Ptr, _: Ptr, host: &Host) {
    let title = (host.api.webkit_web_view_get_title)(web);
    if title.is_null() {
        return;
    }
    match CStr::from_ptr(title).to_bytes() {
        b"PitCrew:Flushed" => host.flushed.set(true),
        b"PitCrew:Ready" => {
            host.pause(host.placement.get() == Placement::Hidden);
            emit(Event::Ready);
        }
        b"PitCrew:WebGL-unavailable" => emit(Event::Failed("ui.paintbooth.no_webgl".into())),
        b"PitCrew:Load-failed" => emit(Event::Failed(FAILED.into())),
        _ => (),
    }
}

unsafe extern "C" fn terminated(_: Ptr, _: i32, _: &Host) {
    emit(Event::Failed(FAILED.into()));
}

unsafe extern "C" fn close(_: Ptr, _: Ptr, host: &Host) -> i32 {
    host.place(Placement::Hidden);
    emit(Event::Dock);
    1
}

unsafe extern "C" fn focus(_: Ptr, _: Ptr, host: &Host) -> i32 {
    if let Some(x) = host.x.as_ref().filter(|_| host.docked.get()) {
        let g = (host.api.gtk_widget_get_window)(host.win);
        let d = (x.gdk_x11_display_get_xdisplay)((x.gdk_window_get_display)(g));
        (x.XSetInputFocus)(d, (x.gdk_x11_window_get_xid)(g), 2, 0);
        (host.api.gtk_widget_grab_focus)(host.web);
    }
    0
}

unsafe extern "C" fn download(_: Ptr, dl: Ptr, host: &Host) {
    let request = (host.api.webkit_download_get_request)(dl);
    let allowed = !request.is_null() && {
        let uri = (host.api.webkit_uri_request_get_uri)(request);
        !uri.is_null()
            && CStr::from_ptr(uri)
                .to_str()
                .is_ok_and(|s| super::own_blob(&host.boot, s))
    };
    if !allowed || !host.connect(dl, c"decide-destination", destination as Ptr) {
        (host.api.webkit_download_cancel)(dl);
    }
}

unsafe extern "C" fn destination(dl: Ptr, name: Str, host: &Host) -> i32 {
    // Let the driver pick the file. WebKit never silently replaces an existing one.
    let a = &host.api;
    let dialog = (a.gtk_file_chooser_native_new)(null_mut(), host.win, 1, null_mut(), null_mut());
    let mut accepted = false;
    if !dialog.is_null() {
        if !name.is_null() {
            (a.gtk_file_chooser_set_current_name)(dialog, name);
        }
        if (a.gtk_native_dialog_run)(dialog) == -3 {
            let uri = (a.gtk_file_chooser_get_uri)(dialog);
            if !uri.is_null() {
                if CStr::from_ptr(uri).to_bytes().starts_with(b"file://") {
                    (a.webkit_download_set_destination)(dl, uri);
                    accepted = true;
                }
                (a.g_free)(uri.cast());
            }
        }
        (a.g_object_unref)(dialog);
    }
    if !accepted {
        (a.webkit_download_cancel)(dl);
    }
    1
}

pub(super) fn run(boot: Boot, commands: Receiver<Command>) -> Result<(), String> {
    // UI runtime is optional. No GTK symbols or native handles enter the HUD.
    unsafe {
        // WebKit and GTK register process-wide exit handlers and cannot be unloaded safely.
        let lib = Box::leak(Box::new(
            Library::new("libwebkit2gtk-4.1.so.0").map_err(|_| MISSING)?,
        ));
        let api = Api::load(lib)?;
        let x = if boot.parent != 0 {
            Some(X11::load(lib)?)
        } else {
            None
        };
        if (api.gtk_init_check)(null_mut(), null_mut()) == 0 {
            return Err(FAILED.into());
        }
        let win = (api.gtk_window_new)(0);
        let web = (api.webkit_web_view_new)();
        if win.is_null() || web.is_null() {
            return Err(MISSING.into());
        }
        let host = Box::leak(Box::new(Host {
            api,
            boot,
            x,
            win,
            web,
            placement: Cell::new(Placement::Hidden),
            docked: Cell::new(false),
            revision: Cell::new(0),
            flushed: Cell::new(false),
        }));
        host.start()?;
        host.event_loop(commands);
        (host.api.gtk_widget_destroy)(win);
    }
    Ok(())
}
