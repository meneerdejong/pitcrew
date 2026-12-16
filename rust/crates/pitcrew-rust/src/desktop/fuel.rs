//! Readout shared by the desktop, detached and VR instruments.
use pitcrew_core::fuel_model::FuelModel;
use pitcrew_services::phrases::{dotnet, L};

#[derive(Clone, Copy, Default)]
pub(super) struct Fuel {
    pub litres: Option<f32>,
    pub laps: Option<f32>,
    pub seconds: Option<u32>,
}

impl Fuel {
    pub fn new(litres: Option<f32>, model: Option<&FuelModel>) -> Self {
        let Some((amount, model)) = litres.zip(model) else {
            return Self {
                litres,
                ..Self::default()
            };
        };
        let laps = model.laps_till_empty(amount);
        let seconds = model.seconds_till_empty(amount);
        Self {
            litres,
            laps: (laps.is_finite() && laps >= 0.).then_some(laps),
            seconds: (seconds.is_finite() && seconds >= 0.).then_some(seconds as u32),
        }
    }

    fn number(value: Option<f32>) -> String {
        value
            .and_then(|v| dotnet::f32_to_string(v, "F1", L::culture()).ok())
            .unwrap_or_else(|| "—".into())
    }

    pub fn litres_label(self) -> String {
        format!("{} L", Self::number(self.litres))
    }

    pub fn lap_number(self) -> String {
        Self::number(self.laps)
    }

    pub fn laps_label(self) -> String {
        match self.laps {
            Some(laps) => L::get_args("ui.hud.laps_remaining", &[laps.into()]),
            None => L::get("ui.hud.laps_none"),
        }
    }

    pub fn time_label(self) -> String {
        match self.seconds {
            Some(s) => format!("{}:{:02}", s / 60, s % 60),
            None => "--:--".into(),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn missing_or_invalid_tanks_are_not_displayed_as_empty() {
        use crate::drive::Drive;
        use pitcrew_core::models::TelemetryData;
        let mut frame = TelemetryData::default();
        assert_eq!(Drive::fuel_litres(&frame), None);
        frame.fuel_capacity = 40.;
        for unknown in [-1., f32::NAN, f32::INFINITY] {
            frame.fuel_level = unknown;
            assert_eq!(Drive::fuel_litres(&frame), None);
        }
        frame.fuel_level = 0.;
        assert_eq!(Drive::fuel_litres(&frame), Some(0.));
    }

    #[test]
    fn fuel_range_waits_for_a_clean_lap_and_handles_pits_and_missing_data() {
        let mut model = FuelModel::new();
        model.update(26., 0, 0.);
        model.update(25., 1, 86.);
        let first = Fuel::new(Some(25.), Some(&model));
        assert_eq!(first.laps, None);
        assert_eq!(first.time_label(), "--:--");
        model.update(23., 2, 0.);
        let untimed = Fuel::new(Some(22.), Some(&model));
        assert_eq!(untimed.laps, Some(11.));
        assert_eq!(untimed.seconds, None);
        model.update(21., 3, 92.5);
        let range = Fuel::new(Some(21.), Some(&model));
        assert_eq!(range.laps, Some(10.5));
        assert_eq!(range.time_label(), "16:11");
        model.update_in_pit_lane(20.8, 4, 190., true);
        model.update_in_pit_lane(80., 4, 190., true);
        model.update(79., 5, 120.);
        assert_eq!(Fuel::new(Some(79.), Some(&model)).time_label(), "60:53");
        assert_eq!(Fuel::new(Some(0.), Some(&model)).time_label(), "0:00");
        assert_eq!(Fuel::new(None, Some(&model)).laps, None);
        assert_eq!(Fuel::new(Some(10.), None).laps, None);
    }
}
