//! The main window as in the C# MainWindow (MainWindow.xaml, AdjustWindowHeight, SettingsFit.cs): a see-through window
//! with the HUD bar, the dashboard drawer above the HUD and the settings drawer below it. The window is exactly as tall
//! as what is open, no taller than the screen, and opening or closing the dashboard moves the window so the HUD stays
//! at the same place on the screen.
use eframe::egui::{Color32, CornerRadius, Frame, Margin, Stroke};

/// Premultiplied colours. The HUD bar: #E8101014 with a #40FFFFFF edge (MainHudBorder).
pub(super) const HUD_FILL: Color32 = Color32::from_rgba_premultiplied(15, 15, 18, 0xE8);
/// Both drawers: #F0101014 with a #40FFFFFF edge (DashboardPanel, SettingsPanel).
const DRAWER_FILL: Color32 = Color32::from_rgba_premultiplied(15, 15, 19, 0xF0);
pub(super) const EDGE: Color32 = Color32::from_rgba_premultiplied(0x40, 0x40, 0x40, 0x40);
/// DefaultDashboardHeight and DefaultSettingsHeight in the C#, before the text size.
pub(super) const DASHBOARD: f32 = 700.;
pub(super) const SETTINGS: f32 = 350.;
/// The dashboard keeps at least this much when the settings drawer needs room (MinDashboardWithSettings).
const MIN_DASHBOARD_WITH_SETTINGS: f32 = 250.;

/// Rounded corners of the HUD bar: only the sides without a drawer against them (UpdateHudCornerRadius).
pub(super) fn hud_corners(dashboard: bool, settings: bool) -> CornerRadius {
    let top = if dashboard { 0 } else { 12 };
    let bottom = if settings { 0 } else { 12 };
    CornerRadius { nw: top, ne: top, sw: bottom, se: bottom }
}

pub(super) fn drawer(above: bool) -> Frame {
    Frame::new()
        .fill(DRAWER_FILL)
        .stroke(Stroke::new(1_f32, EDGE))
        .inner_margin(Margin::same(8))
        .corner_radius(if above {
            CornerRadius { nw: 12, ne: 12, sw: 0, se: 0 }
        } else {
            CornerRadius { nw: 0, ne: 0, sw: 12, se: 12 }
        })
}

/// What is open, in points (text and HUD size already applied).
pub(super) struct Need {
    pub hud: f32,
    pub dashboard: Option<f32>,
    /// The smallest height of the settings drawer and the height its page wants.
    pub settings: Option<(f32, f32)>,
    pub screen: Option<f32>,
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub(super) struct Plan {
    pub dashboard: f32,
    pub settings: f32,
    pub height: f32,
}

pub(super) fn plan(n: &Need) -> Plan {
    let screen = n.screen.filter(|s| *s > n.hud).unwrap_or(f32::MAX);
    let settings = match n.settings {
        None => 0.,
        Some((least, wants)) => {
            let room = screen - n.hud - if n.dashboard.is_some() { MIN_DASHBOARD_WITH_SETTINGS } else { 0. };
            wants.max(least).min(room.max(least))
        }
    };
    let dashboard = n
        .dashboard
        .map_or(0., |d| d.min((screen - n.hud - settings).max(MIN_DASHBOARD_WITH_SETTINGS)));
    Plan { dashboard, settings, height: n.hud + dashboard + settings }
}

/// The new top of the window: the HUD keeps its place, and the window stays on the screen (0 to `screen`).
pub(super) fn top(old_top: f32, old: Option<Plan>, new: Plan, screen: Option<f32>) -> f32 {
    let mut top = old_top + old.map_or(0., |o| o.dashboard) - new.dashboard;
    if let Some(screen) = screen {
        if top + new.height > screen {
            top = screen - new.height;
        }
        top = top.max(0.);
    }
    top
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_window_is_as_tall_as_what_is_open() {
        let p = |dashboard, settings| plan(&Need { hud: 105., dashboard, settings, screen: Some(1080.) });
        assert_eq!(p(None, None).height, 105.);
        assert_eq!(p(Some(700.), None), Plan { dashboard: 700., settings: 0., height: 805. });
        // The settings page wants more than the least height and gets it.
        assert_eq!(p(None, Some((350., 500.))), Plan { dashboard: 0., settings: 500., height: 605. });
        // Both open on a 1080 screen: the window fills the screen, the settings keep what they need.
        let both = p(Some(700.), Some((350., 400.)));
        assert_eq!((both.settings, both.dashboard, both.height), (400., 575., 1080.));
        // A settings page taller than the screen scrolls inside its drawer.
        assert_eq!(p(None, Some((350., 5000.))).height, 1080.);
    }

    #[test]
    fn the_hud_stays_where_it_is_when_the_dashboard_opens_and_closes() {
        let closed = Plan { dashboard: 0., settings: 0., height: 105. };
        let open = Plan { dashboard: 700., settings: 0., height: 805. };
        assert_eq!(top(900., Some(closed), open, None), 200.);
        assert_eq!(top(200., Some(open), closed, None), 900.);
        // Near the top of the screen the window stops at the top edge, as in the C#.
        assert_eq!(top(100., Some(closed), open, Some(1080.)), 0.);
        // The settings drawer grows downwards and pulls the window up when it would leave the screen.
        let settings = Plan { dashboard: 0., settings: 350., height: 455. };
        assert_eq!(top(900., Some(closed), settings, Some(1080.)), 625.);
    }

    #[test]
    fn the_hud_rounds_only_its_free_sides() {
        assert_eq!(hud_corners(false, false), CornerRadius::same(12));
        assert_eq!(hud_corners(true, true), CornerRadius::ZERO);
        assert_eq!(hud_corners(true, false), CornerRadius { nw: 0, ne: 0, sw: 12, se: 12 });
    }
}
