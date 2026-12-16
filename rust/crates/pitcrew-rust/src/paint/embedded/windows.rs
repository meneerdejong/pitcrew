//! One WebView2 controller on a private STA. The HUD is layered, so dock the
//! webview in an owned popup over the editor area, as the WPF client does.
//! Detaching changes only this window's frame and owner, preserving WebGL.
use super::{emit, own_blob, Boot, Command, Event, Placement, FAILED, FLUSH, RELOAD};
use ::windows::{
    core::{w, Error, Interface, Result as WinResult, HSTRING, PWSTR},
    Win32::{
        Foundation::{BOOL, E_FAIL, E_POINTER, HWND, LPARAM, LRESULT, POINT, RECT, WPARAM},
        Graphics::Gdi::{
            ClientToScreen, GetMonitorInfoW, MonitorFromWindow, MONITORINFO,
            MONITOR_DEFAULTTONEAREST,
        },
        System::{
            Com::{CoInitializeEx, CoUninitialize, COINIT_APARTMENTTHREADED},
            LibraryLoader::GetModuleHandleW,
            WinRT::EventRegistrationToken,
        },
        UI::{
            HiDpi::{SetProcessDpiAwarenessContext, DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2},
            WindowsAndMessaging::*,
        },
    },
};
use std::{
    cell::{Cell, RefCell},
    sync::mpsc::{self, Receiver, TryRecvError},
    time::{Duration, Instant},
};
use webview2_com::{Microsoft::Web::WebView2::Win32::*, *};

const NO_WEBVIEW: &str = "ui.paintbooth.no_webview";

// Window callbacks can run inside the OS's modal resize loop. Clone the
// interface before any COM call, which can re-enter the window procedure.
thread_local! {
    static VIEW: RefCell<Option<ICoreWebView2Controller>> = const { RefCell::new(None) };
    static CLOSE: Cell<bool> = const { Cell::new(false) };
    static FLUSHED: Cell<bool> = const { Cell::new(false) };
}

unsafe extern "system" fn window_proc(hwnd: HWND, message: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    match message {
        WM_CLOSE => {
            CLOSE.set(true);
            return LRESULT(0);
        }
        WM_SIZE | WM_MOVE => {
            if let Some(view) = VIEW.with(|current| current.borrow().clone()) {
                if message == WM_MOVE {
                    let _ = view.NotifyParentWindowPositionChanged();
                } else if !IsIconic(hwnd).as_bool() {
                    let mut bounds = RECT::default();
                    if GetClientRect(hwnd, &mut bounds).is_ok() {
                        let _ = view.SetBounds(bounds);
                    }
                }
            }
        }
        _ => {}
    }
    DefWindowProcW(hwnd, message, w, l)
}

struct Window {
    hwnd: HWND,
    parent: HWND,
    detached: bool,
}

impl Drop for Window {
    fn drop(&mut self) {
        // Remove the callback's reference before Close, which can send WM_SIZE.
        let view = VIEW.with(|current| current.take());
        unsafe {
            if let Some(view) = view {
                let _ = view.Close();
            }
            let _ = DestroyWindow(self.hwnd);
        }
    }
}

impl Window {
    unsafe fn create(boot: &Boot) -> WinResult<Self> {
        let parent = HWND(boot.parent as _);
        if boot.parent != 0 && !IsWindow(parent).as_bool() {
            return Err(E_FAIL.into());
        }
        let class = WNDCLASSW {
            hInstance: GetModuleHandleW(None)?.into(),
            lpfnWndProc: Some(window_proc),
            lpszClassName: w!("PitCrewRustPaintBooth"),
            hCursor: LoadCursorW(None, IDC_ARROW)?,
            ..Default::default()
        };
        if RegisterClassW(&class) == 0 {
            return Err(Error::from_win32());
        }
        let hwnd = CreateWindowExW(
            WS_EX_TOOLWINDOW,
            class.lpszClassName,
            &HSTRING::from(&boot.title),
            WS_POPUP | WS_CLIPCHILDREN,
            0,
            0,
            960,
            640,
            parent,
            None,
            class.hInstance,
            None,
        )?;
        Ok(Self {
            hwnd,
            parent,
            detached: false,
        })
    }

    unsafe fn switch_frame(&mut self, standalone: bool) -> WinResult<()> {
        if self.detached == standalone {
            return Ok(());
        }
        let hwnd = self.hwnd;
        if IsZoomed(hwnd).as_bool() || IsIconic(hwnd).as_bool() {
            let _ = ShowWindow(hwnd, SW_RESTORE);
        }
        let _ = ShowWindow(hwnd, SW_HIDE);
        let (style, ex, owner) = if standalone {
            (WS_OVERLAPPEDWINDOW, WS_EX_APPWINDOW, HWND::default())
        } else {
            (WS_POPUP, WS_EX_TOOLWINDOW, self.parent)
        };
        SetWindowLongPtrW(hwnd, GWLP_HWNDPARENT, owner.0 as isize);
        SetWindowLongW(hwnd, GWL_STYLE, (style | WS_CLIPCHILDREN).0 as i32);
        SetWindowLongW(hwnd, GWL_EXSTYLE, ex.0 as i32);
        if standalone {
            let mut monitor = MONITORINFO {
                cbSize: size_of::<MONITORINFO>() as u32,
                ..Default::default()
            };
            GetMonitorInfoW(
                MonitorFromWindow(self.parent, MONITOR_DEFAULTTONEAREST),
                &mut monitor,
            )
            .ok()?;
            let work = monitor.rcWork;
            let width = (work.right - work.left - 60).clamp(320, 1500);
            let height = (work.bottom - work.top - 60).clamp(240, 950);
            SetWindowPos(
                hwnd,
                HWND_NOTOPMOST,
                work.left + (work.right - work.left - width) / 2,
                work.top + (work.bottom - work.top - height) / 2,
                width,
                height,
                SWP_FRAMECHANGED | SWP_SHOWWINDOW,
            )?;
            let _ = SetForegroundWindow(hwnd);
        } else {
            SetWindowPos(
                hwnd,
                None,
                0,
                0,
                0,
                0,
                SWP_FRAMECHANGED | SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE,
            )?;
        }
        self.detached = standalone;
        Ok(())
    }

    // Follow movements even when the parent doesn't repaint (e.g. dragging
    // the whole HUD between monitors). Coordinates are physical client pixels.
    unsafe fn place(&mut self, placement: Placement) -> WinResult<bool> {
        let hwnd = self.hwnd;
        if matches!(placement, Placement::Window) {
            self.switch_frame(true)?;
            if !IsWindowVisible(hwnd).as_bool() {
                let _ = ShowWindow(hwnd, SW_SHOW);
            }
            return Ok(!IsIconic(hwnd).as_bool());
        }
        if let Placement::Dock {
            x,
            y,
            width,
            height,
        } = placement
        {
            self.switch_frame(false)?;
            let mut at = POINT { x, y };
            if width > 0
                && height > 0
                && IsWindowVisible(self.parent).as_bool()
                && !IsIconic(self.parent).as_bool()
                && ClientToScreen(self.parent, &mut at).as_bool()
            {
                let mut old = RECT::default();
                GetWindowRect(hwnd, &mut old)?;
                let top = GetWindowLongW(self.parent, GWL_EXSTYLE) & WS_EX_TOPMOST.0 as i32 != 0;
                let was_top = GetWindowLongW(hwnd, GWL_EXSTYLE) & WS_EX_TOPMOST.0 as i32 != 0;
                if !IsWindowVisible(hwnd).as_bool()
                    || top != was_top
                    || (
                        old.left,
                        old.top,
                        old.right - old.left,
                        old.bottom - old.top,
                    ) != (at.x, at.y, width, height)
                {
                    let z = if top { HWND_TOPMOST } else { HWND_NOTOPMOST };
                    let mut flags = SWP_SHOWWINDOW | SWP_NOACTIVATE | SWP_NOOWNERZORDER;
                    if top == was_top {
                        flags |= SWP_NOZORDER;
                    }
                    SetWindowPos(hwnd, z, at.x, at.y, width, height, flags)?;
                }
                return Ok(true);
            }
        }
        if IsWindowVisible(hwnd).as_bool() {
            let _ = ShowWindow(hwnd, SW_HIDE);
        }
        Ok(false)
    }
}

// Start the two asynchronous COM requests without a nested blocking wait.
// The message pump can still observe Quit and a closed input pipe at startup.
unsafe fn begin(
    hwnd: HWND,
    boot: &Boot,
) -> WinResult<Receiver<WinResult<ICoreWebView2Controller>>> {
    let (tx, rx) = mpsc::channel();
    let callback =
        CreateCoreWebView2EnvironmentCompletedHandler::create(Box::new(move |hr, env| {
            let reply = tx.clone();
            let ready =
                CreateCoreWebView2ControllerCompletedHandler::create(Box::new(move |hr, view| {
                    let _ = reply.send(hr.and_then(|_| view.ok_or_else(|| E_POINTER.into())));
                    Ok(())
                }));
            let started = hr
                .and_then(|_| env.ok_or_else(|| Error::from(E_POINTER)))
                .and_then(|env| env.CreateCoreWebView2Controller(hwnd, &ready));
            if let Err(e) = started {
                let _ = tx.send(Err(e));
            }
            Ok(())
        }));
    CreateCoreWebView2EnvironmentWithOptions(
        None,
        &HSTRING::from(boot.data.as_os_str()),
        None,
        &callback,
    )?;
    Ok(rx)
}

unsafe fn configure(view: &ICoreWebView2, boot: &Boot) -> WinResult<()> {
    let settings = view.Settings()?;
    settings.SetAreDevToolsEnabled(false)?;
    settings.SetAreDefaultContextMenusEnabled(false)?;
    settings.SetAreHostObjectsAllowed(false)?;
    settings.SetIsWebMessageEnabled(false)?;
    settings.SetIsZoomControlEnabled(false)?;
    settings.SetIsStatusBarEnabled(false)?;
    settings.SetIsBuiltInErrorPageEnabled(false)?;
    settings
        .cast::<ICoreWebView2Settings3>()?
        .SetAreBrowserAcceleratorKeysEnabled(false)?;

    // No handler captures the COM view. Close releases all registrations.
    let mut token = EventRegistrationToken::default();
    let page = boot.clone();
    // Navigation cancellation protects the document. Independently intercept
    // HTTP requests so even speculative resources cannot contact another host.
    let environment = view.cast::<ICoreWebView2_2>()?.Environment()?;
    for filter in [w!("http://*"), w!("https://*")] {
        view.AddWebResourceRequestedFilter(filter, COREWEBVIEW2_WEB_RESOURCE_CONTEXT_ALL)?;
    }
    view.add_WebResourceRequested(
        &WebResourceRequestedEventHandler::create(Box::new(move |_, args| {
            if let Some(args) = args {
                let mut raw = PWSTR::null();
                let url = args
                    .Request()
                    .and_then(|request| request.Uri(&mut raw))
                    .map(|_| take_pwstr(raw))
                    .unwrap_or_default();
                if !page.allows(&url) {
                    let blocked = environment.CreateWebResourceResponse(
                        None,
                        403,
                        w!("Forbidden"),
                        w!("Cache-Control: no-store"),
                    )?;
                    args.SetResponse(&blocked)?;
                }
            }
            Ok(())
        })),
        &mut token,
    )?;
    let page = boot.clone();
    view.add_NavigationStarting(
        &NavigationStartingEventHandler::create(Box::new(move |_, args| {
            if let Some(args) = args {
                let mut raw = PWSTR::null();
                let url = args
                    .Uri(&mut raw)
                    .map(|_| take_pwstr(raw))
                    .unwrap_or_default();
                if !page.allows(&url) && !own_blob(&page, &url) {
                    args.SetCancel(true)?;
                }
            }
            Ok(())
        })),
        &mut token,
    )?;
    view.add_FrameNavigationStarting(
        &NavigationStartingEventHandler::create(Box::new(|_, args| {
            if let Some(args) = args {
                args.SetCancel(true)?;
            }
            Ok(())
        })),
        &mut token,
    )?;
    view.add_NewWindowRequested(
        &NewWindowRequestedEventHandler::create(Box::new(|_, args| {
            if let Some(args) = args {
                args.SetHandled(true)?;
            }
            Ok(())
        })),
        &mut token,
    )?;
    view.add_PermissionRequested(
        &PermissionRequestedEventHandler::create(Box::new(|_, args| {
            if let Some(args) = args {
                args.SetState(COREWEBVIEW2_PERMISSION_STATE_DENY)?;
            }
            Ok(())
        })),
        &mut token,
    )?;

    // The bundled editor creates Blob downloads for its PNG, DDS and project
    // exports. Leave destination prompts and file handling to WebView2.
    let page = boot.clone();
    view.cast::<ICoreWebView2_4>()?.add_DownloadStarting(
        &DownloadStartingEventHandler::create(Box::new(move |_, args| {
            if let Some(args) = args {
                let mut raw = PWSTR::null();
                let url = args
                    .DownloadOperation()
                    .and_then(|op| op.Uri(&mut raw))
                    .map(|_| take_pwstr(raw))
                    .unwrap_or_default();
                if !own_blob(&page, &url) {
                    args.SetCancel(true)?;
                }
            }
            Ok(())
        })),
        &mut token,
    )?;

    // Successful HTTP navigation can still leave an unusable WebGL canvas.
    let page = boot.clone();
    view.add_DocumentTitleChanged(
        &DocumentTitleChangedEventHandler::create(Box::new(move |sender, _| {
            if let Some(sender) = sender {
                let mut source = PWSTR::null();
                sender.Source(&mut source)?;
                if page.allows(&take_pwstr(source)) {
                    let mut title = PWSTR::null();
                    sender.DocumentTitle(&mut title)?;
                    match take_pwstr(title).as_str() {
                        "PitCrew:Ready" => emit(Event::Ready),
                        "PitCrew:Flushed" => FLUSHED.set(true),
                        "PitCrew:Load-failed" => emit(Event::Failed(FAILED.into())),
                        "PitCrew:WebGL-unavailable" => {
                            emit(Event::Failed("ui.paintbooth.no_webgl".into()))
                        }
                        _ => {}
                    }
                }
            }
            Ok(())
        })),
        &mut token,
    )?;
    view.add_NavigationCompleted(
        &NavigationCompletedEventHandler::create(Box::new(|_, args| {
            if let Some(args) = args {
                let mut status = COREWEBVIEW2_WEB_ERROR_STATUS::default();
                let mut ok = BOOL::default();
                args.IsSuccess(&mut ok)?;
                if !ok.as_bool() {
                    args.WebErrorStatus(&mut status)?;
                    if status != COREWEBVIEW2_WEB_ERROR_STATUS_OPERATION_CANCELED {
                        emit(Event::Failed(FAILED.into()));
                    }
                }
            }
            Ok(())
        })),
        &mut token,
    )?;
    view.add_ProcessFailed(
        &ProcessFailedEventHandler::create(Box::new(|_, args| {
            if let Some(args) = args {
                let mut kind = COREWEBVIEW2_PROCESS_FAILED_KIND::default();
                args.ProcessFailedKind(&mut kind)?;
                if matches!(
                    kind,
                    COREWEBVIEW2_PROCESS_FAILED_KIND_BROWSER_PROCESS_EXITED
                        | COREWEBVIEW2_PROCESS_FAILED_KIND_RENDER_PROCESS_EXITED
                ) {
                    emit(Event::Failed(FAILED.into()));
                }
            }
            Ok(())
        })),
        &mut token,
    )?;
    view.Navigate(&HSTRING::from(&boot.url))
}

unsafe fn pump(boot: Boot, commands: Receiver<Command>) -> WinResult<()> {
    let mut window = Window::create(&boot)?;
    let started = Instant::now();
    let pending = begin(window.hwnd, &boot)?;
    let mut placement = boot.placement;
    let mut visible = None;
    let mut view: Option<ICoreWebView2Controller> = None;
    let mut revision = 0u64;
    let mut closing = None;
    let mut msg = MSG::default();
    loop {
        // Limit each batch so a busy renderer cannot starve the control pipe.
        for _ in 0..64 {
            if !PeekMessageW(&mut msg, None, 0, 0, PM_REMOVE).as_bool() {
                break;
            }
            if msg.message == WM_QUIT {
                return Ok(());
            }
            let _ = TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
        if boot.parent != 0 && !IsWindow(window.parent).as_bool() {
            return Ok(());
        }
        // Keep dispatching COM events until the IndexedDB transaction completes.
        // Do not process more commands (in particular, repeated EOF) while saving.
        if let Some(deadline) = closing {
            if FLUSHED.get() || Instant::now() >= deadline {
                return Ok(());
            }
            let _ = MsgWaitForMultipleObjectsEx(None, 20, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
            continue;
        }
        for _ in 0..32 {
            match commands.try_recv() {
                Ok(Command::Quit) | Err(TryRecvError::Disconnected) => {
                    let Some(controller) = &view else {
                        return Ok(());
                    };
                    FLUSHED.set(false);
                    closing = Some(Instant::now() + Duration::from_secs(6));
                    placement = Placement::Hidden;
                    controller
                        .CoreWebView2()?
                        .ExecuteScript(&HSTRING::from(FLUSH), None)?;
                    break;
                }
                Err(TryRecvError::Empty) => break,
                Ok(Command::Place(next)) => placement = next,
                Ok(Command::Reload) => {
                    if let Some(controller) = &view {
                        controller
                            .CoreWebView2()?
                            .ExecuteScript(&HSTRING::from(RELOAD), None)?;
                    }
                }
            }
        }
        if closing.is_none() && CLOSE.replace(false) && window.detached {
            placement = Placement::Hidden;
            emit(Event::Dock);
        }
        if view.is_none() {
            match pending.try_recv() {
                Ok(result) => {
                    let controller = result?;
                    VIEW.with(|current| current.replace(Some(controller.clone())));
                    let mut bounds = RECT::default();
                    GetClientRect(window.hwnd, &mut bounds)?;
                    controller.SetBounds(bounds)?;
                    configure(&controller.CoreWebView2()?, &boot)?;
                    view = Some(controller);
                }
                Err(TryRecvError::Empty) if started.elapsed() < Duration::from_secs(30) => {}
                _ => return Err(E_FAIL.into()),
            }
        }
        if let Some(controller) = &view {
            let show = window.place(placement)?;
            if visible != Some(show) {
                controller.SetIsVisible(show)?;
                revision += 1;
                let script = format!("window.__pitcrewFrameGate?.apply({revision},{})", !show);
                let _ = controller
                    .CoreWebView2()?
                    .ExecuteScript(&HSTRING::from(script), None);
                visible = Some(show);
            }
        }
        let delay = if matches!(placement, Placement::Dock { .. }) {
            16
        } else {
            60
        };
        let _ = MsgWaitForMultipleObjectsEx(None, delay, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
    }
}

pub(super) fn run(boot: Boot, commands: Receiver<Command>) -> std::result::Result<(), String> {
    if !boot.allows(&boot.url) {
        return Err(FAILED.into());
    }
    std::fs::create_dir_all(&boot.data).map_err(|_| FAILED.to_owned())?;
    // The helper has its own process and message thread. All interface pointers
    // and their callbacks are dropped on this thread before CoUninitialize.
    unsafe {
        let _ = SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        CoInitializeEx(None, COINIT_APARTMENTTHREADED)
            .ok()
            .map_err(|_| NO_WEBVIEW.to_owned())?;
        let result = pump(boot, commands).map_err(|_| NO_WEBVIEW.to_owned());
        CoUninitialize();
        result
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    // Bound the entire test, including WebView2 startup, to a single deadline.
    #[track_caller]
    unsafe fn wait<T>(rx: &Receiver<T>, deadline: Instant) -> T {
        while Instant::now() < deadline {
            match rx.try_recv() {
                Ok(result) => return result,
                Err(TryRecvError::Disconnected) => {
                    panic!("WebView2 callback did not return a result")
                }
                Err(TryRecvError::Empty) => (),
            }
            let mut msg = MSG::default();
            if PeekMessageW(&mut msg, None, 0, 0, PM_REMOVE).as_bool() {
                let _ = TranslateMessage(&msg);
                DispatchMessageW(&msg);
            } else {
                let _ = MsgWaitForMultipleObjectsEx(None, 20, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
            }
        }
        panic!("Timed out waiting for WebView2");
    }

    unsafe fn evaluate(web: &ICoreWebView2, js: &str, deadline: Instant) -> String {
        let (send, result) = mpsc::channel();
        web.ExecuteScript(
            &HSTRING::from(js),
            &ExecuteScriptCompletedHandler::create(Box::new(move |result, value| {
                result?;
                let _ = send.send(value);
                Ok(())
            })),
        )
        .unwrap();
        wait(&result, deadline)
    }

    #[test]
    #[ignore = "requires WebView2 and WebGL, uses a hidden window with a disposable profile"]
    fn hidden_webview2_loads_the_bundled_car_and_blocks_other_origins() {
        crate::resources::initialize_tool_language("en");
        let dir = tempfile::tempdir().unwrap();
        let demo = crate::paint::Painter::demo("en", dir.path()).unwrap();
        let boot = Boot {
            url: format!("{}&embedded=1", demo.url()),
            data: dir.path().join("browser"),
            title: "PaintBooth test".into(),
            parent: 0,
            placement: Placement::Hidden,
        };
        std::fs::create_dir_all(&boot.data).unwrap();
        let deadline = Instant::now() + Duration::from_secs(28);
        unsafe {
            CoInitializeEx(None, COINIT_APARTMENTTHREADED).ok().unwrap();
            let window = Window::create(&boot).unwrap();
            let controller = wait(&begin(window.hwnd, &boot).unwrap(), deadline).unwrap();
            VIEW.with(|current| current.replace(Some(controller.clone())));
            controller
                .SetBounds(RECT {
                    left: 0,
                    top: 0,
                    right: 960,
                    bottom: 640,
                })
                .unwrap();
            // The controller can render, but the native parent is never shown.
            controller.SetIsVisible(true).unwrap();
            let web = controller.CoreWebView2().unwrap();
            let mut token = EventRegistrationToken::default();
            let (send, titles) = mpsc::channel();
            web.add_DocumentTitleChanged(
                &DocumentTitleChangedEventHandler::create(Box::new(move |source, _| {
                    let mut raw = PWSTR::null();
                    let Some(source) = source else {
                        return Ok(());
                    };
                    source.DocumentTitle(&mut raw)?;
                    let title = take_pwstr(raw);
                    if matches!(
                        title.as_str(),
                        "PitCrew:Ready"
                            | "PitCrew:Flushed"
                            | "PitCrew:Load-failed"
                            | "PitCrew:WebGL-unavailable"
                    ) {
                        let _ = send.send(title);
                    }
                    Ok(())
                })),
                &mut token,
            )
            .unwrap();
            configure(&web, &boot).unwrap();
            assert_eq!(wait(&titles, deadline), "PitCrew:Ready");
            assert_eq!(evaluate(&web,
                "!!window.app?.car && window.paintBooth.currentCar()?.id === 'demo' && !!document.querySelector('#gl').getContext('webgl2')",
                deadline), "true");

            // Reload immediately, before the editor's debounced autosave. The
            // sentinel distinguishes a fresh document from a failed reload.
            let count = "document.querySelectorAll('#layerList .layer').length";
            let initial = evaluate(&web, count, deadline).parse::<usize>().unwrap();
            let layers = evaluate(
                &web,
                "(() => {
                window.beforeReload = true;
                document.querySelector('#addLayer').click();
                window.app.paint.active.name = 'Restored layer';
                return document.querySelectorAll('#layerList .layer').length;
            })()",
                deadline,
            );
            assert_eq!(layers.parse::<usize>().unwrap(), initial + 1);
            web.ExecuteScript(&HSTRING::from(RELOAD), None).unwrap();
            assert_eq!(wait(&titles, deadline), "PitCrew:Ready");
            assert_eq!(evaluate(&web, count, deadline), layers);
            assert_eq!(
                evaluate(
                    &web,
                    "!window.beforeReload && window.app.paint.active.name === 'Restored layer'",
                    deadline
                ),
                "true"
            );
            let other = std::net::TcpListener::bind(("127.0.0.1", 0)).unwrap();
            other.set_nonblocking(true).unwrap();
            let (send, denied) = mpsc::channel();
            web.add_NavigationStarting(
                &NavigationStartingEventHandler::create(Box::new(move |_, args| {
                    let mut cancel = BOOL::default();
                    if let Some(args) = args {
                        args.Cancel(&mut cancel)?;
                    }
                    let _ = send.send(cancel.as_bool());
                    Ok(())
                })),
                &mut token,
            )
            .unwrap();
            // A cancellation in NavigationStarting need not produce a
            // NavigationCompleted event. Verify the live document itself.
            web.Navigate(&HSTRING::from(format!(
                "http://{}/",
                other.local_addr().unwrap()
            )))
            .unwrap();
            assert!(wait(&denied, deadline));
            assert_eq!(evaluate(&web, count, deadline), layers);
            // Chromium can speculatively open TCP before NavigationStarting.
            // Verify cancellation kept the editor and no HTTP bytes were sent.
            let mut source = PWSTR::null();
            web.Source(&mut source).unwrap();
            assert!(boot.allows(&take_pwstr(source)));
            use std::io::{ErrorKind, Read};
            for _ in 0..8 {
                let (mut stream, _) = match other.accept() {
                    Ok(pair) => pair,
                    Err(e) if e.kind() == ErrorKind::WouldBlock => break,
                    Err(e) => panic!("Loopback accept failed: {e}"),
                };
                stream.set_nonblocking(false).unwrap();
                stream
                    .set_read_timeout(Some(Duration::from_millis(300)))
                    .unwrap();
                match stream.read(&mut [0u8; 1]) {
                    Ok(0) => (),
                    Err(e)
                        if matches!(
                            e.kind(),
                            ErrorKind::ConnectionReset
                                | ErrorKind::ConnectionAborted
                                | ErrorKind::TimedOut
                                | ErrorKind::WouldBlock
                        ) =>
                    {
                        ()
                    }
                    _ => panic!("Unexpected traffic to a blocked origin"),
                }
            }
            controller.SetIsVisible(false).unwrap();
            web.ExecuteScript(&HSTRING::from(FLUSH), None).unwrap();
            assert_eq!(wait(&titles, deadline), "PitCrew:Flushed");
            assert!(!IsWindowVisible(window.hwnd).as_bool());
            drop((web, controller, window));
            CoUninitialize();
        }
        crate::paint::close_viewer();
    }
}
