use super::ModeChoice;
use pitcrew_core::{
    destruction::StuntFrame,
    drift::{DriftProximity, ProximitySource},
    models::VehicleDamage,
    shared_memory::{
        AcrSharedMemoryReader, BeamNgUdpReader, DirtRally2UdpReader, RallyCodriverSource,
        RallyStageSource, RbrUdpReader, TelemetryReader, VehicleStateSource,
    },
};
use std::any::Any;

#[derive(Clone, Debug)]
pub struct ModeInput {
    pub automatic: ModeChoice,
    pub beamng: bool,
    pub beamng_protocol: i32,
    pub timed: bool,
    pub reports_damage: bool,
    pub proximity: DriftProximity,
    pub stunt: Option<StuntFrame>,
    pub damage: Option<VehicleDamage>,
    pub pacenote: String,
    pub recoveries: i32,
}
impl Default for ModeInput {
    fn default() -> Self {
        Self {
            automatic: ModeChoice::Race,
            beamng: false,
            beamng_protocol: 0,
            timed: false,
            reports_damage: true,
            proximity: DriftProximity::NONE,
            stunt: None,
            damage: None,
            pacenote: String::new(),
            recoveries: 0,
        }
    }
}
pub trait ModeReader: TelemetryReader {
    fn mode_input(&self) -> ModeInput;
    fn udp_error(&self) -> Option<(u16, bool)>;
}
impl<R: TelemetryReader + 'static> ModeReader for R {
    fn udp_error(&self) -> Option<(u16, bool)> {
        let reader = self as &dyn Any;
        if let Some(b) = reader.downcast_ref::<BeamNgUdpReader>() {
            b.last_connect_error().map(|_| (pitcrew_core::shared_memory::beamng::PORT, false))
        } else if let Some(d) = reader.downcast_ref::<DirtRally2UdpReader>() {
            d.last_connect_error().map(|e| (d.port(), e.contains("extradata")))
        } else if let Some(r) = reader.downcast_ref::<RbrUdpReader>() {
            r.last_connect_error().map(|_| (r.port(), false))
        } else {
            None
        }
    }

    fn mode_input(&self) -> ModeInput {
        let reader = self as &dyn Any;
        if let Some(b) = reader.downcast_ref::<BeamNgUdpReader>() {
            let timed = b.times_stages();
            return ModeInput {
                automatic: if timed {
                    ModeChoice::Rally
                } else if b.in_game_race() {
                    ModeChoice::Race
                } else if b.wheel_radius() >= 0.7 {
                    ModeChoice::Destruction
                } else {
                    ModeChoice::Drift
                },
                beamng: true,
                beamng_protocol: b.protocol_version(),
                timed,
                reports_damage: b.reports_damage(),
                proximity: b.proximity(),
                stunt: b.stunt().cloned(),
                damage: b.damage().cloned(),
                pacenote: b.last_pacenote().into(),
                recoveries: b.recoveries(),
            };
        }
        let stage: Option<&dyn RallyStageSource> = reader
            .downcast_ref::<DirtRally2UdpReader>()
            .map(|r| r as _)
            .or_else(|| reader.downcast_ref::<RbrUdpReader>().map(|r| r as _))
            .or_else(|| {
                reader
                    .downcast_ref::<AcrSharedMemoryReader>()
                    .map(|r| r as _)
            });
        if let Some(s) = stage {
            return ModeInput {
                automatic: if s.times_stages() {
                    ModeChoice::Rally
                } else {
                    ModeChoice::Race
                },
                timed: s.times_stages(),
                reports_damage: s.reports_damage(),
                ..Default::default()
            };
        }
        ModeInput::default()
    }
}
