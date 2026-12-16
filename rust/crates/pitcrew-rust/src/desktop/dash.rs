//! The dashboard drawer above the HUD, laid out as the C# DashboardPanel (MainWindow.xaml, "DASHBOARD PANEL"):
//! the tab row (a WrapPanel), the track-and-car bar below it, then the page of the chosen tab. Every tab has its
//! own file in `dash/`, named after the C# tab.
use super::*;

mod betting;
mod carlo;
mod championship;
mod community;
mod fred;
mod jack;
mod leaderboard;
mod overview;
mod paint;
mod quiz;

/// The C# dashboard tabs in their order (DashTabOverview … DashTabQuiz; the hidden Gallery tab 8 is a Community
/// sub-tab since 7 November 2026).
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub(super) enum DashTab {
    Overview,
    Jack,
    Carlo,
    Fred,
    Community,
    Leaderboard,
    Championship,
    PaintBooth,
    Betting,
    Quiz,
}

impl DashTab {
    pub(super) const ALL: [DashTab; 10] = [
        DashTab::Overview,
        DashTab::Jack,
        DashTab::Carlo,
        DashTab::Fred,
        DashTab::Community,
        DashTab::Leaderboard,
        DashTab::Championship,
        DashTab::PaintBooth,
        DashTab::Betting,
        DashTab::Quiz,
    ];
    fn caption(self) -> String {
        match self {
            DashTab::Overview => L::get("x.overview"),
            DashTab::Jack => "🏎 Jack".into(),
            DashTab::Carlo => "🔧 Carlo".into(),
            DashTab::Fred => L::get("x.fred_ed"),
            DashTab::Community => L::get("x.community"),
            DashTab::Leaderboard => L::get("x.leaderboard"),
            DashTab::Championship => L::get("x.championship"),
            DashTab::PaintBooth => L::get("x.paintbooth"),
            DashTab::Betting => L::get("x.betting"),
            DashTab::Quiz => L::get("x.quiz"),
        }
    }
    /// The session list's page for the four coach tabs.
    pub(super) fn session_page(self) -> Option<Page> {
        match self {
            DashTab::Overview => Some(Page::Overview),
            DashTab::Jack => Some(Page::Jack),
            DashTab::Carlo => Some(Page::Carlo),
            DashTab::Fred => Some(Page::Fred),
            _ => None,
        }
    }
}

impl Desktop {
    /// Tab row and track-and-car bar on #18FFFFFF.
    pub(super) fn dash_header(&mut self, ui: &mut egui::Ui) {
        egui::Frame::new()
            .fill(Color32::from_white_alpha(0x18))
            .show(ui, |ui| {
                ui.set_min_width(ui.available_width());
                ui.horizontal_wrapped(|ui| {
                    ui.spacing_mut().item_spacing = egui::vec2(0., 0.);
                    for tab in DashTab::ALL {
                        let badge = if tab == DashTab::Community { self.community.badge() } else { 0 };
                        if super::drawers::tab(ui, &tab.caption(), badge, self.dash == tab) {
                            self.dash = tab;
                        }
                    }
                });
                self.dash_selection_bar(ui);
            });
    }

    /// DashSelectionBar: which of your sessions Jack, Carlo and Fred talk about (track and car), under a #20FFFFFF line.
    fn dash_selection_bar(&mut self, ui: &mut egui::Ui) {
        let top = ui.cursor().top();
        ui.painter().hline(ui.max_rect().x_range(), top, egui::Stroke::new(1.0_f32, Color32::from_white_alpha(0x20)));
        egui::Frame::new().inner_margin(egui::Margin::symmetric(15, 5)).show(ui, |ui| {
            ui.set_min_width(ui.available_width());
            self.sessions.selection_bar(ui);
        });
    }

    pub(super) fn dash_page(&mut self, ui: &mut egui::Ui, s: &Snapshot) {
        match self.dash {
            DashTab::Overview => self.dash_overview(ui, s),
            DashTab::Jack => self.dash_jack(ui, s),
            DashTab::Carlo => self.dash_carlo(ui, s),
            DashTab::Fred => self.dash_fred(ui, s),
            DashTab::Community => self.dash_community(ui, s),
            DashTab::Leaderboard => self.dash_leaderboard(ui, s),
            DashTab::Championship => self.dash_championship(ui, s),
            DashTab::PaintBooth => self.dash_paint(ui, s),
            DashTab::Betting => self.dash_betting(ui, s),
            DashTab::Quiz => self.dash_quiz(ui, s),
        }
    }

    /// The session list the coach tabs share (Overview's recent sessions, Jack, Carlo and Fred).
    pub(super) fn dash_sessions(&mut self, ui: &mut egui::Ui, s: &Snapshot) {
        let Some(page) = self.dash.session_page() else { return };
        let mut open_jack = false;
        self.sessions.ui(ui, page, &mut self.account, |ui| {
            open_jack = self.first_ride.ui(ui, &self.store, self.speech.as_ref(), s.live.game.is_some(), s.focus);
        });
        if open_jack {
            self.dash = DashTab::Jack;
        }
    }
}
