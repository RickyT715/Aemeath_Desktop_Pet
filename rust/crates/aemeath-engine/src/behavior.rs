use aemeath_core::{AemeathStats, AnimationInfo, PetState};
use chrono::{Local, Timelike};
use rand::Rng;

/// Contextual signals driving ambient weights and safety suppressions
/// (aligned 1-for-1 with C# `Engine/BehaviorEngine.cs` & `TimeAwareness.cs`).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub struct BehaviorContext {
    pub is_coding: bool,
    pub is_gaming: bool,
    pub is_pomodoro_work: bool,
    pub is_pomodoro_break: bool,
    pub near_window_edge: bool,
    pub near_taskbar: bool,
    pub weather_active: bool,
    pub reduce_motion: bool,
    pub enable_black_cat: bool,
    pub is_night: bool,
    pub is_late_night: bool,
    pub is_morning: bool,
    pub is_afternoon: bool,
}

impl BehaviorContext {
    /// Updates time-of-day flags from local wall clock (`Morning 06-08`, `Afternoon/Evening 14-20`,
    /// `Night 21-23`, `LateNight 00-05`).
    pub fn refresh_from_local_clock(&mut self) {
        let hour = Local::now().hour();
        self.is_morning = (6..9).contains(&hour);
        self.is_afternoon = (14..21).contains(&hour);
        self.is_night = (21..24).contains(&hour);
        self.is_late_night = (0..6).contains(&hour);
    }

    pub fn from_local_clock() -> Self {
        let mut ctx = Self::default();
        ctx.refresh_from_local_clock();
        ctx
    }
}

/// 41-state weighted behavior FSM with mood/energy/time-of-day modulation,
/// formal `StatePriority` preemption, rapid-pet `ShyBlush`, and `SleepyNod`/`Sleep` chains
/// matching C# `Engine/BehaviorEngine.cs` & `TimeAwareness.cs`.
pub struct BehaviorEngine {
    pub state: PetState,
    pub previous_state: PetState,
    pub state_elapsed_secs: f64,
    pub state_duration_secs: f64,
    pub suppress_singing: bool,
    pub hover_secs: f64,
    pub context: BehaviorContext,
    recent_pet_times: Vec<f64>,
    last_shy_bonus_secs: Option<f64>,
}

impl Default for BehaviorEngine {
    fn default() -> Self {
        Self {
            state: PetState::Idle,
            previous_state: PetState::Idle,
            state_elapsed_secs: 0.0,
            state_duration_secs: 5.0,
            suppress_singing: false,
            hover_secs: 0.0,
            context: BehaviorContext::default(),
            recent_pet_times: Vec::new(),
            last_shy_bonus_secs: None,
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
                | PetState::Speaking
                | PetState::ScreenComment
                | PetState::WaveGoodbye
        )
    }

    /// Exact parity with C# `TimeAwareness.ShouldSleep(energy)`:
    /// `00:00-05:59` (`is_late_night`) OR `21:00-23:59` (`is_night`) with `energy < 30`.
    /// Never sleeps during daytime.
    pub fn should_sleep(energy: f64, ctx: &BehaviorContext) -> bool {
        ctx.is_late_night || (ctx.is_night && energy < 30.0)
    }

    pub fn set_context(&mut self, context: BehaviorContext) {
        self.context = context;
    }

    /// Returns `AnimationInfo` for `state` applying C#'s `Mood > 80` `laugh_flying.gif` override.
    pub fn animation_info_for_state(state: PetState, stats: &AemeathStats) -> AnimationInfo {
        state.animation_info_for_mood(stats.mood)
    }

    /// Unconditional state transition (used for lifecycle resets, landing, or explicit overrides).
    pub fn transition_to(&mut self, next: PetState, duration_secs: f64) {
        self.previous_state = self.state;
        self.state = next;
        self.state_elapsed_secs = 0.0;
        self.state_duration_secs = duration_secs.max(0.5);
    }

    /// Priority-guarded transition enforcing `StatePriority` preemption (`0..=4`):
    /// lower-priority states cannot clobber higher-priority states unless `override_priority` is true.
    pub fn force_state(&mut self, next: PetState, duration_secs: f64) -> bool {
        self.force_state_with_override(next, duration_secs, false)
    }

    pub fn force_state_with_override(
        &mut self,
        next: PetState,
        duration_secs: f64,
        override_priority: bool,
    ) -> bool {
        if !override_priority && next.priority() < self.state.priority() {
            return false;
        }
        self.transition_to(next, duration_secs);
        true
    }

    /// Called when a one-shot animation reaches its final frame so it returns smoothly to `Idle`
    /// (or `PomodoroFocus` during Pomodoro work) instead of freezing.
    /// `WaveGoodbye` stays held until the caller completes window hide/close.
    pub fn on_animation_completed(&mut self) -> Option<PetState> {
        if self.state == PetState::WaveGoodbye {
            return None;
        }
        if self.state.is_one_shot() {
            let next = if self.context.is_pomodoro_work {
                PetState::PomodoroFocus
            } else {
                PetState::Idle
            };
            let dur = if next == PetState::PomodoroFocus {
                Self::random_range(15.0, 30.0)
            } else {
                Self::random_range(4.0, 10.0)
            };
            self.transition_to(next, dur);
            return Some(next);
        }
        None
    }

    /// Tracks rapid left-click petting within a rolling 10-second window.
    /// `>= 3` clicks within `10s` at `affection >= 50` triggers `ShyBlush` (with 15s bonus-stat cooldown);
    /// otherwise triggers `Wave`. Respects `StatePriority` preemption.
    pub fn record_pet_click(&mut self, now_secs: f64, stats: &mut AemeathStats) -> PetState {
        self.recent_pet_times
            .retain(|&t| now_secs >= t && (now_secs - t) <= 10.0);
        self.recent_pet_times.push(now_secs);

        if self.recent_pet_times.len() >= 3 && stats.affection >= 50.0 {
            if self.force_state(PetState::ShyBlush, 2.0) {
                stats.total_pets += 1;
                stats.last_interaction_utc = chrono::Utc::now().to_rfc3339();
                let cooldown_ok = self
                    .last_shy_bonus_secs
                    .is_none_or(|last| now_secs >= last && (now_secs - last) >= 15.0);
                if cooldown_ok {
                    stats.mood += 4.0;
                    stats.affection += 5.0;
                    stats.clamp();
                    self.last_shy_bonus_secs = Some(now_secs);
                }
            }
            return self.state;
        }

        if self.force_state(PetState::Wave, 1.5) {
            stats.record_pet();
        }
        self.state
    }

    /// Restores `+2 Energy / min` while Aemeath is sleeping.
    pub fn apply_sleep_energy_regen(&self, dt: f64, stats: &mut AemeathStats) {
        if self.state == PetState::Sleep && dt > 0.0 {
            stats.energy = (stats.energy + (2.0 / 60.0) * dt).min(100.0);
        }
    }

    /// 2-second continuous mouse hover triggers `PetHappy` (priority-safe).
    pub fn update_hover(&mut self, hovering: bool, dt: f64, stats: &mut AemeathStats) -> bool {
        if hovering
            && !Self::is_auto_transition_blocked(self.state)
            && self.state.priority() <= PetState::PetHappy.priority()
        {
            self.hover_secs += dt;
            if self.hover_secs >= 2.0 && self.state != PetState::PetHappy {
                self.hover_secs = 0.0;
                if self.force_state(PetState::PetHappy, 1.5) {
                    stats.record_pet();
                    return true;
                }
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

        // Auto-wake from Sleep into StretchYawn once rested or morning/daytime arrives
        if self.state == PetState::Sleep {
            if stats.energy >= 80.0
                || self.context.is_morning
                || !Self::should_sleep(stats.energy, &self.context)
            {
                self.transition_to(PetState::StretchYawn, 1.4);
                return Some(PetState::StretchYawn);
            }
            self.state_elapsed_secs = 0.0;
            return None;
        }

        // SleepyNod chains into Sleep (50% during sleep hours) or shakes awake via StretchYawn
        if self.state == PetState::SleepyNod {
            let (next, dur) = if Self::should_sleep(stats.energy, &self.context)
                && rand::thread_rng().gen_bool(0.5)
            {
                (PetState::Sleep, Self::random_range(30.0, 120.0))
            } else {
                (PetState::StretchYawn, 1.4)
            };
            self.transition_to(next, dur);
            return Some(next);
        }

        // IdolDance finishes with a short bow/wave
        if self.state == PetState::IdolDance {
            self.transition_to(PetState::Wave, 1.0);
            return Some(PetState::Wave);
        }

        // One-shot failsafe return if animation callback was not invoked externally
        if self.state.is_one_shot() {
            return self.on_animation_completed();
        }

        let (next, min_dur, max_dur) = self.pick_weighted_idle_state(stats);
        let dur = Self::random_range(min_dur, max_dur);
        self.transition_to(next, dur);
        Some(next)
    }

    /// Computes adjusted `(state, weight, min_dur, max_dur)` candidates matching C# `BehaviorEngine.cs`.
    pub fn compute_idle_weights(&self, stats: &AemeathStats) -> Vec<(PetState, u32, f64, f64)> {
        let ctx = &self.context;
        let suppress_noisy = ctx.is_pomodoro_work || ctx.reduce_motion;
        let fly_weight = if ctx.is_pomodoro_work {
            3
        } else if ctx.reduce_motion {
            2
        } else {
            15
        };

        let sing_weight = if stats.energy < 15.0
            || stats.mood < 20.0
            || self.suppress_singing
            || suppress_noisy
        {
            0
        } else {
            5
        };

        let laugh_weight = if stats.mood > 70.0 {
            7 // (5 * 1.5) truncated to int, exact C# parity
        } else if stats.mood < 30.0 {
            1
        } else {
            5
        };

        let sigh_weight = if stats.mood < 50.0 {
            6 // 3 * 2, exact C# parity
        } else if stats.mood > 70.0 {
            1
        } else {
            3
        };

        let play_game_weight = if stats.energy < 20.0 || suppress_noisy {
            0
        } else if ctx.is_gaming {
            14
        } else {
            4
        };

        let paper_plane_weight = if suppress_noisy { 0 } else { 3 };
        let pet_cat_weight = if ctx.enable_black_cat { 2 } else { 0 };

        let sleep_weight = if Self::should_sleep(stats.energy, ctx) {
            if stats.energy < 30.0 {
                5
            } else {
                2
            }
        } else {
            0
        };

        let mut stretch_weight = if ctx.is_morning || stats.energy < 45.0 {
            8
        } else {
            4
        };
        if ctx.is_pomodoro_work {
            stretch_weight = (stretch_weight / 2).max(1);
        }

        let read_book_weight = if stats.energy < 20.0 {
            0
        } else if ctx.is_coding || ctx.is_pomodoro_work {
            9
        } else {
            4
        };

        let type_laptop_weight = if ctx.is_coding {
            18
        } else if ctx.is_pomodoro_work {
            8
        } else {
            0
        };

        let sip_drink_weight = if ctx.is_afternoon || ctx.is_pomodoro_break {
            8
        } else if self.previous_state == PetState::TypeOnLaptop {
            7
        } else {
            3
        };

        let idol_dance_weight = if suppress_noisy
            || self.suppress_singing
            || stats.mood < 70.0
            || stats.energy < 50.0
        {
            0
        } else if stats.mood >= 85.0 {
            7
        } else {
            3
        };

        let hologram_hack_weight = if stats.energy >= 35.0 { 2 } else { 0 };
        let pomo_focus_weight = if ctx.is_pomodoro_work { 25 } else { 0 };
        let pomo_break_weight = if ctx.is_pomodoro_break { 20 } else { 0 };
        let weather_weight = if ctx.weather_active { 6 } else { 0 };

        let sleepy_nod_weight = if ctx.is_late_night {
            14
        } else if ctx.is_night || stats.energy < 35.0 {
            10
        } else {
            0
        };

        let perch_weight = if ctx.near_window_edge && !ctx.reduce_motion {
            14
        } else {
            0
        };
        let hide_taskbar_weight = if ctx.near_taskbar && !ctx.reduce_motion {
            8
        } else {
            0
        };

        let mut weights = vec![
            (PetState::FlyRight, fly_weight, 3.0, 8.0),
            (PetState::FlyLeft, fly_weight, 3.0, 8.0),
            (PetState::Idle, 10, 4.0, 10.0),
            (PetState::Sing, sing_weight, 5.0, 15.0),
            (PetState::Laugh, laugh_weight, 2.0, 4.0),
            (PetState::PlayGame, play_game_weight, 8.0, 16.0),
            (PetState::Sigh, sigh_weight, 3.0, 6.0),
            (PetState::PaperPlane, paper_plane_weight, 1.5, 2.0),
            (PetState::LookAtUser, 2, 3.0, 6.0),
            (PetState::PetCat, pet_cat_weight, 1.5, 2.0),
            (PetState::Sleep, sleep_weight, 30.0, 120.0),
            (PetState::StretchYawn, stretch_weight, 1.4, 1.6),
            (PetState::ReadBook, read_book_weight, 8.0, 16.0),
            (PetState::TypeOnLaptop, type_laptop_weight, 10.0, 22.0),
            (PetState::SipDrink, sip_drink_weight, 6.0, 12.0),
            (PetState::IdolDance, idol_dance_weight, 6.0, 14.0),
            (PetState::HologramHack, hologram_hack_weight, 3.0, 8.0),
            (PetState::PomodoroFocus, pomo_focus_weight, 15.0, 30.0),
            (PetState::PomodoroBreak, pomo_break_weight, 10.0, 20.0),
            (PetState::WeatherReact, weather_weight, 7.0, 14.0),
            (PetState::SleepyNod, sleepy_nod_weight, 6.0, 12.0),
            (PetState::SitWindowBar, perch_weight, 12.0, 30.0),
            (PetState::LieOnWindow, perch_weight, 12.0, 25.0),
            (PetState::HideTaskbar, hide_taskbar_weight, 8.0, 18.0),
        ];
        weights.retain(|(_, w, _, _)| *w > 0);
        weights
    }

    fn pick_weighted_idle_state(&self, stats: &AemeathStats) -> (PetState, f64, f64) {
        let weights = self.compute_idle_weights(stats);
        let total: u32 = weights.iter().map(|(_, w, _, _)| *w).sum();
        if total == 0 {
            return (PetState::Idle, 4.0, 10.0);
        }
        let mut roll = rand::thread_rng().gen_range(0..total);
        for (st, w, min_d, max_d) in weights {
            if roll < w {
                return (st, min_d, max_d);
            }
            roll -= w;
        }
        (PetState::Idle, 4.0, 10.0)
    }

    fn random_range(min: f64, max: f64) -> f64 {
        if max <= min {
            return min;
        }
        rand::thread_rng().gen_range(min..=max)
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
