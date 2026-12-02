use aemeath_core::{AemeathStats, PetState};
use chrono::{Local, Timelike};
use rand::Rng;

/// 26-state weighted behavior FSM with mood/energy/time-of-day modulation
/// matching C# `Engine/BehaviorEngine.cs` & `TimeAwareness.cs`.
pub struct BehaviorEngine {
    pub state: PetState,
    pub state_elapsed_secs: f64,
    pub state_duration_secs: f64,
    pub suppress_singing: bool,
    pub hover_secs: f64,
}

impl Default for BehaviorEngine {
    fn default() -> Self {
        Self {
            state: PetState::Idle,
            state_elapsed_secs: 0.0,
            state_duration_secs: 5.0,
            suppress_singing: false,
            hover_secs: 0.0,
        }
    }
}

impl BehaviorEngine {
    pub fn is_auto_transition_blocked(state: PetState) -> bool {
        matches!(
            state,
            PetState::Drag
                | PetState::Thrown
                | PetState::Fall
                | PetState::Chat
                | PetState::Sleep
                | PetState::Speaking
                | PetState::ScreenComment
        )
    }

    pub fn transition_to(&mut self, next: PetState, duration_secs: f64) {
        self.state = next;
        self.state_elapsed_secs = 0.0;
        self.state_duration_secs = duration_secs.max(1.0);
    }

    /// 2-second mouse hover triggers `PetHappy`.
    pub fn update_hover(&mut self, hovering: bool, dt: f64, stats: &mut AemeathStats) -> bool {
        if hovering && !Self::is_auto_transition_blocked(self.state) {
            self.hover_secs += dt;
            if self.hover_secs >= 2.0 && self.state != PetState::PetHappy {
                self.hover_secs = 0.0;
                stats.record_pet();
                self.transition_to(PetState::PetHappy, 3.0);
                return true;
            }
        } else {
            self.hover_secs = 0.0;
        }
        false
    }

    /// 1-second or frame-level FSM tick. Returns `Some(new_state)` when a transition fires.
    pub fn tick(&mut self, dt: f64, stats: &AemeathStats) -> Option<PetState> {
        self.state_elapsed_secs += dt;
        if Self::is_auto_transition_blocked(self.state) {
            return None;
        }
        if self.state_elapsed_secs < self.state_duration_secs {
            return None;
        }

        let next = self.pick_weighted_idle_state(stats);
        let dur = match next {
            PetState::FlyLeft | PetState::FlyRight => 4.5,
            PetState::Sing => 8.0,
            PetState::Sleep => 14.0,
            PetState::Wave | PetState::PaperPlane | PetState::PetHappy | PetState::Landing => 2.5,
            _ => 5.0,
        };
        self.transition_to(next, dur);
        Some(next)
    }

    fn pick_weighted_idle_state(&self, stats: &AemeathStats) -> PetState {
        let hour = Local::now().hour();
        let is_late_night = !(6..23).contains(&hour);

        let mut weights: Vec<(PetState, u32)> = vec![
            (PetState::FlyRight, 15),
            (PetState::FlyLeft, 15),
            (PetState::Idle, 10),
            (PetState::Sing, if self.suppress_singing { 0 } else { 5 }),
            (PetState::Laugh, if stats.mood >= 60.0 { 5 } else { 2 }),
            (PetState::PlayGame, 4),
            (PetState::Sigh, if stats.mood < 40.0 { 7 } else { 3 }),
            (PetState::PaperPlane, 3),
            (PetState::LookAtUser, 2),
            (PetState::PetCat, 2),
            (
                PetState::Sleep,
                if stats.energy < 25.0 || is_late_night {
                    12
                } else {
                    1
                },
            ),
        ];
        weights.retain(|(_, w)| *w > 0);
        let total: u32 = weights.iter().map(|(_, w)| *w).sum();
        let mut roll = rand::thread_rng().gen_range(0..total.max(1));
        for (st, w) in weights {
            if roll < w {
                return st;
            }
            roll -= w;
        }
        PetState::Idle
    }
}

/// Time-of-day greeting awareness matching C# `TimeAwareness.cs`.
pub fn current_time_greeting() -> &'static str {
    match Local::now().hour() {
        5..=11 => "早安！今天也要元气满满哦~",
        12..=13 => "午休时间到，记得吃午饭休息一下！",
        14..=17 => "下午好，专注之余别忘了喝水伸个懒腰。",
        18..=22 => "晚上好！辛苦了一天，我一直陪着你呢。",
        _ => "夜深啦，注意保护眼睛早点休息哦…",
    }
}
