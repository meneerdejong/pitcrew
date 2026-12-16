use eframe::egui::{self, Event, Modifiers, PointerButton, Pos2, Rect, ViewportId};
use std::collections::VecDeque;
use std::io::{self, Read};
use std::time::{Duration, Instant};

fn invalid() -> io::Error {
    io::Error::other("Invalid SteamVR dashboard event")
}
pub(super) struct NativeEvent {
    pub kind: u32,
    pub generation: i64,
    pub request: i64,
    pub x: f32,
    pub y: f32,
    pub scroll: f32,
    pub width: u32,
    pub height: u32,
    pub text: String,
}
pub(super) fn poll(mut payload: &[u8]) -> io::Result<(u32, Vec<NativeEvent>)> {
    fn take<const N: usize>(r: &mut &[u8]) -> io::Result<[u8; N]> {
        let mut out = [0; N];
        r.read_exact(&mut out)?;
        Ok(out)
    }
    let flags = u32::from_le_bytes(take(&mut payload)?);
    let n = u32::from_le_bytes(take(&mut payload)?);
    if n > 256 || flags & !15 != 0 {
        return Err(invalid());
    }
    let mut result = Vec::with_capacity(n as usize);
    for _ in 0..n {
        let kind = u32::from_le_bytes(take(&mut payload)?);
        let generation = i64::from_le_bytes(take(&mut payload)?);
        let request = i64::from_le_bytes(take(&mut payload)?);
        let x = f32::from_le_bytes(take(&mut payload)?);
        let y = f32::from_le_bytes(take(&mut payload)?);
        let scroll = f32::from_le_bytes(take(&mut payload)?);
        let width = u32::from_le_bytes(take(&mut payload)?);
        let height = u32::from_le_bytes(take(&mut payload)?);
        let len = u32::from_le_bytes(take(&mut payload)?) as usize;
        if !matches!(kind, 1..=5 | 10 | 11)
            || len > 32768
            || len > payload.len()
            || !x.is_finite()
            || !y.is_finite()
            || !scroll.is_finite()
            || width > 4096
            || height > 4096
            || generation < 1
            || request < 0
        {
            return Err(invalid());
        }
        let text = std::str::from_utf8(&payload[..len])
            .map_err(|_| invalid())?
            .to_owned();
        payload = &payload[len..];
        if kind != 10 && !text.is_empty() {
            return Err(invalid());
        }
        result.push(NativeEvent {
            kind,
            generation,
            request,
            x,
            y,
            scroll,
            width,
            height,
            text,
        });
    }
    if !payload.is_empty() {
        return Err(invalid());
    }
    Ok((flags, result))
}

pub(super) struct Keyboard {
    pub show: bool,
    pub generation: i64,
    pub request: i64,
    pub masked: bool,
}
impl Keyboard {
    pub fn packet(&self) -> (u32, Vec<u8>) {
        let mut data = self.generation.to_le_bytes().to_vec();
        data.extend(self.request.to_le_bytes());
        if self.show {
            data.extend(u32::from(self.masked).to_le_bytes());
            data.extend(4096u32.to_le_bytes());
            data.extend(0u32.to_le_bytes());
        }
        (if self.show { 8 } else { 10 }, data)
    }
}
#[derive(Clone, Copy)]
struct Capture {
    generation: i64,
    rect: Rect,
}
pub(super) struct Mail {
    pub generation: i64,
    pub shown: bool,
    pub frame: Option<Vec<u8>>,
    pub keys: VecDeque<Keyboard>,
    events: VecDeque<NativeEvent>,
    lost: bool,
}
impl Default for Mail {
    fn default() -> Self {
        Self {
            generation: 1,
            shown: false,
            frame: None,
            keys: Default::default(),
            events: Default::default(),
            lost: false,
        }
    }
}
impl Mail {
    pub fn dismiss(&mut self, generation: i64, request: i64) {
        if generation == self.generation && self.shown && self.events.len() < 256 {
            self.events.push_back(NativeEvent {
                kind: 11,
                generation,
                request,
                x: 0.,
                y: 0.,
                scroll: 0.,
                width: 0,
                height: 0,
                text: String::new(),
            });
        }
    }
    pub fn clear(&mut self) {
        self.generation = self.generation.saturating_add(1);
        self.frame = None;
        self.events.clear();
        self.keys.clear();
        self.lost = true;
    }
    pub fn receive(&mut self, generation: i64, flags: u32, events: Vec<NativeEvent>) {
        if generation != self.generation {
            return;
        }
        let shown = flags & 6 == 6;
        if self.shown && !shown {
            self.events.clear();
            self.frame = None;
            self.lost = true;
        }
        self.shown = shown;
        if shown {
            if self.events.len() + events.len() > 256 {
                self.events.clear();
                self.lost = true;
                return;
            }
            self.events
                .extend(events.into_iter().filter(|e| e.generation == generation));
        }
    }
}

#[derive(Default)]
pub(super) struct Panel {
    frame: Option<(u32, u32, Rect)>,
    requested: Option<Instant>,
    last: Option<Instant>,
    pressed: Option<Pos2>,
    clicked: bool,
    field: Option<(egui::Id, i64)>,
    sequence: i64,
    cleared: bool,
}
impl Panel {
    fn leave(&mut self, raw: &mut egui::RawInput) {
        if self.pressed.take().is_some() {
            raw.events.push(Event::PointerGone);
            raw.events.push(Event::PointerButton {
                pos: Pos2::new(-10000., -10000.),
                button: PointerButton::Primary,
                pressed: false,
                modifiers: Modifiers::NONE,
            });
        }
        raw.events.push(Event::PointerGone);
        self.clicked = false;
    }
    pub fn close(&mut self) {
        self.cleared = true;
        self.frame = None;
        self.requested = None;
        self.field = None;
        self.clicked = false;
    }
    pub fn update(&mut self, ctx: &egui::Context, mail: &mut Mail) {
        if !mail.shown {
            return;
        }
        let now = Instant::now();
        if self
            .requested
            .is_none_or(|t| now.duration_since(t) > Duration::from_secs(2))
            && self
                .last
                .is_none_or(|t| now.duration_since(t) > Duration::from_millis(140))
        {
            let rect = ctx.screen_rect();
            if rect.is_finite() && rect.width() > 1. && rect.height() > 1. {
                ctx.send_viewport_cmd_to(
                    ViewportId::ROOT,
                    egui::ViewportCommand::Screenshot(egui::UserData::new(Capture {
                        generation: mail.generation,
                        rect,
                    })),
                );
                self.requested = Some(now);
                self.last = Some(now);
            }
        }
        ctx.request_repaint_after(Duration::from_millis(40));
    }
    pub fn keyboard(&mut self, ctx: &egui::Context, mail: &mut Mail) {
        let focus = ctx.memory(|m| m.focused());
        if self.field.is_some_and(|(id, _)| focus != Some(id)) || !mail.shown {
            if let Some((_, request)) = self.field.take() {
                mail.keys.push_back(Keyboard {
                    show: false,
                    generation: mail.generation,
                    request,
                    masked: false,
                });
            }
        }
        if std::mem::take(&mut self.clicked) && mail.shown && ctx.output(|o| o.ime.is_some()) {
            if let Some(id) = focus {
                if self.field.is_some_and(|(same, _)| same == id) {
                    return;
                }
                self.sequence = self.sequence.saturating_add(1);
                self.field = Some((id, self.sequence));
                // No existing field content is ever sent to the process or to SteamVR.
                let masked =
                    ctx.data(|d| d.get_temp::<bool>(id.with("vr-masked")).unwrap_or(false));
                mail.keys.push_back(Keyboard {
                    show: true,
                    generation: mail.generation,
                    request: self.sequence,
                    masked,
                });
            }
        }
        if mail.keys.len() > 16 {
            mail.clear();
            self.close();
        }
    }
    pub fn raw(&mut self, ctx: &egui::Context, raw: &mut egui::RawInput, mail: Option<&mut Mail>) {
        if raw.viewport_id != ViewportId::ROOT {
            return;
        }
        if self.cleared {
            self.leave(raw);
            self.cleared = false;
        }
        let Some(mail) = mail else { return };
        if std::mem::take(&mut mail.lost) {
            self.leave(raw);
            self.field = None;
            self.frame = None;
            self.requested = None;
        }
        let rect = raw.screen_rect.unwrap_or_else(|| ctx.screen_rect());
        for event in &raw.events {
            let Event::Screenshot {
                viewport_id,
                user_data,
                image,
            } = event
            else {
                continue;
            };
            let Some(tag) = user_data
                .data
                .as_ref()
                .and_then(|d| d.downcast_ref::<Capture>())
            else {
                continue;
            };
            self.requested = None;
            if *viewport_id != ViewportId::ROOT
                || !mail.shown
                || tag.generation != mail.generation
                || tag.rect != rect
            {
                continue;
            }
            let [w, h] = image.size;
            if w == 0 || h == 0 || w.checked_mul(h) != Some(image.pixels.len()) {
                continue;
            }
            let scale = (1600. / w as f64).min(1080. / h as f64).min(1.);
            let width = ((w as f64 * scale).round() as usize).max(1);
            let height = ((h as f64 * scale).round() as usize).max(1);
            let mut data = Vec::with_capacity(16 + width * height * 4);
            data.extend(mail.generation.to_le_bytes());
            data.extend((width as u32).to_le_bytes());
            data.extend((height as u32).to_le_bytes());
            for y in 0..height {
                for x in 0..width {
                    data.extend(
                        image.pixels[y * h / height * w + x * w / width].to_srgba_unmultiplied(),
                    );
                }
            }
            mail.frame = Some(data);
            self.frame = Some((width as u32, height as u32, rect));
        }
        if !mail.shown {
            return;
        }
        let changing_focus = raw.events.iter().any(|e| {
            matches!(
                e,
                Event::PointerButton { pressed: true, .. }
                    | Event::Key {
                        key: egui::Key::Tab,
                        pressed: true,
                        ..
                    }
            )
        }) || mail.events.iter().any(|e| e.kind == 2);
        raw.focused = true;
        raw.events
            .retain(|e| !matches!(e, Event::WindowFocused(false)));
        for e in mail.events.drain(..) {
            if e.generation != mail.generation {
                continue;
            }
            if matches!(e.kind, 10 | 11) {
                if let Some((id, request)) = self.field {
                    if request == e.request {
                        self.field = None;
                        if e.kind == 10
                            && !changing_focus
                            && !e.text.is_empty()
                            && ctx.memory(|m| m.focused()) == Some(id)
                        {
                            raw.events.push(Event::Text(e.text));
                        }
                    }
                }
                continue;
            }
            if e.kind == 5 {
                self.leave(raw);
                continue;
            }
            let Some((width, height, shown)) = self.frame else {
                continue;
            };
            if shown != rect || (width, height) != (e.width, e.height) {
                if self.pressed.is_some() {
                    self.leave(raw)
                }
                continue;
            }
            let p = Pos2::new(
                rect.left() + rect.width() * (e.x / width as f32).clamp(0., 1.),
                rect.top() + rect.height() * (e.y / height as f32).clamp(0., 1.),
            );
            match e.kind {
                1 => {
                    raw.events.push(Event::PointerMoved(p));
                    if self.pressed.is_some() {
                        self.pressed = Some(p);
                    }
                }
                2 | 3 => {
                    if e.kind == 3 && self.pressed.is_none() {
                        continue;
                    }
                    raw.events.push(Event::PointerMoved(p));
                    raw.events.push(Event::PointerButton {
                        pos: p,
                        button: PointerButton::Primary,
                        pressed: e.kind == 2,
                        modifiers: Modifiers::NONE,
                    });
                    self.pressed = (e.kind == 2).then_some(p);
                    self.clicked = e.kind == 3;
                }
                4 => {
                    raw.events.push(Event::PointerMoved(p));
                    raw.events.push(Event::MouseWheel {
                        unit: egui::MouseWheelUnit::Line,
                        delta: egui::vec2(0., e.scroll.clamp(-32., 32.)),
                        modifiers: Modifiers::NONE,
                    });
                }
                _ => {}
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn event(kind: u32) -> NativeEvent {
        NativeEvent {
            kind,
            generation: 1,
            request: 0,
            x: 160.,
            y: 100.,
            scroll: 1.,
            width: 320,
            height: 200,
            text: String::new(),
        }
    }
    fn rect() -> Rect {
        Rect::from_min_size(egui::pos2(0., 0.), egui::vec2(640., 400.))
    }
    fn input() -> egui::RawInput {
        egui::RawInput {
            screen_rect: Some(rect()),
            focused: false,
            ..Default::default()
        }
    }
    #[test]
    fn root_only_screenshot_is_bounded_and_geometry_gates_hover_drag_scroll() {
        let ctx = egui::Context::default();
        let mut panel = Panel::default();
        let mut mail = Mail::default();
        mail.receive(1, 7, vec![]);
        let image = egui::ColorImage::new([320, 200], egui::Color32::RED);
        let tag = egui::UserData::new(Capture {
            generation: 1,
            rect: rect(),
        });
        let mut raw = input();
        raw.events.push(Event::Screenshot {
            viewport_id: ViewportId::ROOT,
            user_data: tag.clone(),
            image: image.clone().into(),
        });
        panel.raw(&ctx, &mut raw, Some(&mut mail));
        assert_eq!(mail.frame.take().unwrap().len(), 16 + 320 * 200 * 4);
        mail.receive(1, 7, vec![event(1), event(2), event(4)]);
        let mut raw = input();
        panel.raw(&ctx, &mut raw, Some(&mut mail));
        assert!(raw.focused);
        assert!(raw.events.iter().any(
            |e| matches!(e,Event::PointerButton{pressed:true,pos,..} if *pos==egui::pos2(320.,200.))
        ));
        assert!(matches!(raw.events.last(), Some(Event::MouseWheel { .. })));
        mail.receive(1, 3, vec![]);
        let mut raw = input();
        panel.raw(&ctx, &mut raw, Some(&mut mail));
        assert!(!raw.focused);
        assert!(raw
            .events
            .iter()
            .any(|e| matches!(e, Event::PointerButton { pressed: false, .. })));
        assert!(panel.pressed.is_none());
        mail.clear();
        mail.receive(2, 7, vec![event(2)]);
        let mut raw = input();
        raw.events.push(Event::Screenshot {
            viewport_id: ViewportId::ROOT,
            user_data: tag,
            image: image.into(),
        });
        panel.raw(&ctx, &mut raw, Some(&mut mail));
        assert!(mail.frame.is_none());
        assert!(!raw
            .events
            .iter()
            .any(|e| matches!(e, Event::PointerButton { pressed: true, .. })));
    }
    #[test]
    fn keyboard_accepts_only_the_owned_request_for_the_current_field() {
        let ctx = egui::Context::default();
        let id = egui::Id::new("one");
        ctx.memory_mut(|m| m.request_focus(id));
        let mut panel = Panel::default();
        let mut mail = Mail::default();
        mail.shown = true;
        panel.field = Some((id, 24));
        let key = |request| NativeEvent {
            kind: 10,
            request,
            text: "correct".into(),
            ..event(10)
        };
        mail.receive(1, 7, vec![key(23), key(24), key(24)]);
        let mut raw = input();
        panel.raw(&ctx, &mut raw, Some(&mut mail));
        assert_eq!(
            raw.events
                .iter()
                .filter(|e| matches!(e,Event::Text(s) if s=="correct"))
                .count(),
            1
        );
        panel.field = Some((id, 25));
        ctx.memory_mut(|m| m.request_focus(egui::Id::new("two")));
        mail.receive(1, 7, vec![key(25)]);
        let mut raw = input();
        panel.raw(&ctx, &mut raw, Some(&mut mail));
        assert!(!raw.events.iter().any(|e| matches!(e, Event::Text(_))));
        let (cmd, b) = Keyboard {
            show: true,
            generation: 1,
            request: 26,
            masked: true,
        }
        .packet();
        assert_eq!(cmd, 8);
        assert_eq!(&b[24..], &0u32.to_le_bytes());
    }
    #[test]
    fn offscreen_controller_opens_and_fills_an_actual_egui_editor() {
        let ctx = egui::Context::default();
        let mut panel = Panel::default();
        let mut mail = Mail::default();
        mail.shown = true;
        panel.frame = Some((640, 400, rect()));
        let mut field = String::new();
        let mut bounds = Rect::NOTHING;
        let frame = |ctx: &egui::Context,
                     panel: &mut Panel,
                     mail: &mut Mail,
                     field: &mut String,
                     bounds: &mut Rect| {
            let mut raw = input();
            panel.raw(ctx, &mut raw, Some(mail));
            let _ = ctx.run(raw, |ctx| {
                egui::CentralPanel::default().show(ctx, |ui| {
                    let response = ui.add(
                        egui::TextEdit::singleline(field)
                            .password(true)
                            .id(crate::desktop::vr_password_id(ui)),
                    );
                    *bounds = response.rect;
                });
                panel.keyboard(ctx, mail);
            });
        };
        frame(&ctx, &mut panel, &mut mail, &mut field, &mut bounds);
        for kind in [2, 3] {
            let p = bounds.center();
            let e = NativeEvent {
                kind,
                x: p.x,
                y: p.y,
                width: 640,
                height: 400,
                ..event(kind)
            };
            mail.receive(1, 7, vec![e]);
            frame(&ctx, &mut panel, &mut mail, &mut field, &mut bounds);
        }
        let key = mail.keys.pop_front().unwrap();
        assert!(key.show && key.masked);
        mail.receive(
            1,
            7,
            vec![NativeEvent {
                kind: 10,
                request: key.request,
                text: "fixture line".into(),
                ..event(10)
            }],
        );
        frame(&ctx, &mut panel, &mut mail, &mut field, &mut bounds);
        assert_eq!(field, "fixture line");
    }

    #[test]
    fn malformed_or_oversized_input_is_rejected() {
        fn u32s(n: &[u32]) -> Vec<u8> {
            n.iter().flat_map(|x| x.to_le_bytes()).collect()
        }
        assert!(poll(&u32s(&[7, 257])).is_err());
        assert!(poll(&u32s(&[7, 1])).is_err());
        assert!(poll(&u32s(&[7, 0, 9])).is_err());
        let mut b = u32s(&[7, 1, 1]);
        b.extend(1i64.to_le_bytes());
        b.extend(0i64.to_le_bytes());
        for v in [1f32, 2., 0.] {
            b.extend(v.to_le_bytes());
        }
        b.extend(u32s(&[400, 200, 0]));
        let (flags, es) = poll(&b).unwrap();
        assert_eq!(flags, 7);
        assert_eq!(es[0].width, 400);
        b[31] = 255;
        b[30] = 255;
        assert!(poll(&b).is_err());
    }
}
