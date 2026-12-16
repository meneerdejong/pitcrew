//! Port of `Ai/FocusPoint.cs`, here because the store saves and reads it and the AI module is not ported yet. When
//! that module arrives these two types belong there.

use super::dotnet::DateTime;
use pitcrew_core::coaching::{FindingKind, SkillRung};

/// One point of the plan for the next session on a track, made by the AI coach at the end of a debrief
/// (plan_next_session, Docs/PLAN-AI-COACHING.md part 4): a corner and what to work on there. The first point becomes
/// Jack's focus corner for the next session with this car here (coach_focus): he checks it first when the data still
/// points there and opens with it (mem_focus_again). That is the bridge between the AI and the rules: the AI decides
/// what to work on, the rules deliver it on track at the right moment.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct FocusPoint {
    /// The session the debrief was about.
    pub session_id: i32,
    /// The corner, as the corner map numbers it (the circuit's own numbers where known).
    pub corner: i32,
    /// One of [`FocusPoint::ASPECTS`].
    pub aspect: String,
    /// The coach's reason in the driver's language, for the record and the next debrief; never spoken.
    pub why: Option<String>,
}

impl FocusPoint {
    /// What to work on: the rungs of Jack's skill ladder (SkillLadder), lowest first, each with the finding it stands
    /// for in his own focus record (and that finding's name, as `FindingKind.ToString()` writes it).
    pub const ASPECTS: [(&'static str, FindingKind, &'static str, SkillRung); 5] = [
        ("consistency", FindingKind::BrakePointVaries, "BrakePointVaries", SkillRung::Consistency),
        ("minimum_speed", FindingKind::ApexSlow, "ApexSlow", SkillRung::Rotation),
        ("line", FindingKind::LineApexWide, "LineApexWide", SkillRung::Line),
        ("trail_braking", FindingKind::ReleaseTooEarly, "ReleaseTooEarly", SkillRung::TrailBraking),
        ("brake_point", FindingKind::BrakeEarly, "BrakeEarly", SkillRung::BrakePoint),
    ];

    pub fn new(session_id: i32, corner: i32, aspect: &str, why: Option<&str>) -> FocusPoint {
        FocusPoint { session_id, corner, aspect: aspect.to_string(), why: why.map(str::to_string) }
    }

    fn entry(&self) -> Option<&'static (&'static str, FindingKind, &'static str, SkillRung)> {
        Self::ASPECTS.iter().find(|entry| entry.0 == self.aspect)
    }

    /// `Aspects.ContainsKey(Aspect)`.
    pub fn is_known_aspect(&self) -> bool {
        self.entry().is_some()
    }

    /// `None` where the C# throws a `KeyNotFoundException`: an aspect that is none of [`FocusPoint::ASPECTS`].
    pub fn finding(&self) -> Option<FindingKind> {
        self.entry().map(|entry| entry.1)
    }

    /// `Finding.ToString()`.
    pub fn finding_name(&self) -> Option<&'static str> {
        self.entry().map(|entry| entry.2)
    }

    pub fn rung(&self) -> Option<SkillRung> {
        self.entry().map(|entry| entry.3)
    }
}

/// A saved plan: the session the debrief was about, when it was saved, its points in order.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CoachFocusPlan {
    pub session_id: i32,
    pub saved_utc: DateTime,
    pub points: Vec<FocusPoint>,
}
