//! The settings drawer below the HUD, laid out as the C# SettingsPanel (MainWindow.xaml): the tab row with the
//! version and website link on the right, then the page of the chosen tab. Every tab has its own file in
//! `settings/`, named after the C# tab.
use super::*;

mod account;
mod ai;
mod coaches;
mod general;
mod sound;
mod voices;
mod vr;

/// The C# settings tabs in the order they are shown (TabGeneral, TabAccount, TabCoaches, TabCoachBeheer, TabGeluid,
/// TabAI, TabVR).
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub(super) enum SettingsPage {
    General,
    Account,
    Coaches,
    Voices,
    Sound,
    Ai,
    Vr,
}

impl SettingsPage {
    const ALL: [SettingsPage; 7] = [
        SettingsPage::General,
        SettingsPage::Account,
        SettingsPage::Coaches,
        SettingsPage::Voices,
        SettingsPage::Sound,
        SettingsPage::Ai,
        SettingsPage::Vr,
    ];
    fn caption(self) -> String {
        match self {
            SettingsPage::General => L::get("ui.settings.general"),
            SettingsPage::Account => L::get("x.account_sync"),
            SettingsPage::Coaches => L::get("ui.settings.coaches"),
            SettingsPage::Voices => L::get("ui.settings.voices_texts"),
            SettingsPage::Sound => L::get("x.sound"),
            SettingsPage::Ai => L::get("x.ai"),
            SettingsPage::Vr => "🥽 VR".into(),
        }
    }
}

impl Desktop {
    /// Tab row on #18FFFFFF: the tabs wrap, the version and the website link sit on the right.
    pub(super) fn settings_tabs(&mut self, ui: &mut egui::Ui) {
        egui::Frame::new().fill(Color32::from_white_alpha(0x18)).show(ui, |ui| {
            ui.set_min_width(ui.available_width());
            ui.horizontal(|ui| {
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    ui.add_space(15.);
                    ui.hyperlink_to(
                        RichText::new(L::get("x.website_label")).size(9.).color(Color32::from_rgb(0x4E, 0xCD, 0xC4)),
                        "https://pitcrewdrive.nl",
                    )
                    .on_hover_text(L::get("x.open_website"));
                    ui.add_space(10.);
                    ui.label(RichText::new(format!("{} {}", crate::NAME, env!("CARGO_PKG_VERSION"))).size(9.).color(Color32::from_white_alpha(0x40)));
                    ui.with_layout(egui::Layout::left_to_right(egui::Align::Center).with_main_wrap(true), |ui| {
                        ui.spacing_mut().item_spacing = egui::vec2(0., 0.);
                        for page in SettingsPage::ALL {
                            if super::drawers::tab(ui, &page.caption(), 0, self.settings_page == page) {
                                self.settings_page = page;
                            }
                        }
                    });
                });
            });
        });
    }

    pub(super) fn settings_tab(&mut self, ui: &mut egui::Ui) {
        match self.settings_page {
            SettingsPage::General => self.settings_general(ui),
            SettingsPage::Account => self.settings_account(ui),
            SettingsPage::Coaches => self.settings_coaches(ui),
            SettingsPage::Voices => self.settings_voices(ui),
            SettingsPage::Sound => self.settings_sound(ui),
            SettingsPage::Ai => self.settings_ai(ui),
            SettingsPage::Vr => self.settings_vr(ui),
        }
    }
}
