use aemeath_core::PetState;

/// 60 FPS Pet Physics Engine matching C# `Engine/PhysicsEngine.cs`:
/// Gravity=800, BounceDamping=0.4, FlySpeed=80, MinBounceVelocity=50,
/// DragSmoothing=0.3, Flying sine bob (amp=0.3, freq=2.0), Friction=0.8.
#[derive(Debug, Clone)]
pub struct PhysicsEngine {
    pub x: f64,
    pub y: f64,
    pub vx: f64,
    pub vy: f64,
    pub sprite_width: f64,
    pub sprite_height: f64,
    pub work_left: f64,
    pub work_top: f64,
    pub work_right: f64,
    pub work_bottom: f64,
    pub elapsed_secs: f64,
    pub perched_window_top: Option<f64>,
}

impl Default for PhysicsEngine {
    fn default() -> Self {
        Self {
            x: 200.0,
            y: 200.0,
            vx: 0.0,
            vy: 0.0,
            sprite_width: 180.0,
            sprite_height: 180.0,
            work_left: 0.0,
            work_top: 0.0,
            work_right: 1920.0,
            work_bottom: 1040.0,
            elapsed_secs: 0.0,
            perched_window_top: None,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum PhysicsEvent {
    None,
    Landed,
    HitLeftEdge,
    HitRightEdge,
}

impl PhysicsEngine {
    pub const GRAVITY: f64 = 800.0;
    pub const BOUNCE_DAMPING: f64 = 0.4;
    pub const FLY_SPEED: f64 = 80.0;
    pub const MIN_BOUNCE_VEL: f64 = 50.0;
    pub const DRAG_SMOOTHING: f64 = 0.3;
    pub const GROUND_FRICTION: f64 = 0.8;
    pub const WINDOW_BAR_DANGLE_OFFSET: f64 = 18.0;
    pub const TASKBAR_PEEK_VISIBLE_RATIO: f64 = 0.55;

    /// Computes clamped Y anchor for `SitWindowBar` / `LieOnWindow` so boots dangle 18px over title bar.
    pub fn window_bar_anchor_y(&self, window_top: f64) -> f64 {
        let max_y = (self.work_bottom - self.sprite_height).max(self.work_top);
        (window_top - self.sprite_height + Self::WINDOW_BAR_DANGLE_OFFSET)
            .clamp(self.work_top, max_y)
    }

    /// Computes Y anchor for `HideTaskbar` (`peek_bottom.gif`) peeking above the taskbar.
    pub fn taskbar_peek_anchor_y(&self) -> f64 {
        (self.work_bottom - self.sprite_height * Self::TASKBAR_PEEK_VISIBLE_RATIO)
            .max(self.work_top)
    }

    /// Anchors Aemeath onto a non-fullscreen window title bar. Returns `false` if `window_top`
    /// belongs to a fullscreen window (`<= work_top + 2.0`).
    pub fn anchor_to_window_bar(&mut self, window_top: f64) -> bool {
        if window_top <= self.work_top + 2.0 {
            return false;
        }
        self.perched_window_top = Some(window_top);
        self.vx = 0.0;
        self.vy = 0.0;
        self.y = self.window_bar_anchor_y(window_top);
        true
    }

    /// Anchors Aemeath to the bottom taskbar peek position (`HideTaskbar`).
    pub fn anchor_to_taskbar(&mut self) {
        self.perched_window_top = None;
        self.vx = 0.0;
        self.vy = 0.0;
        self.y = self.taskbar_peek_anchor_y();
    }

    pub fn clear_window_perch(&mut self) {
        self.perched_window_top = None;
    }

    pub fn update_drag(&mut self, target_x: f64, target_y: f64, dt: f64) {
        let dt_clamped = dt.clamp(0.001, 0.05);
        let nx = self.x + (target_x - self.x) * Self::DRAG_SMOOTHING;
        let ny = self.y + (target_y - self.y) * Self::DRAG_SMOOTHING;
        self.vx = (nx - self.x) / dt_clamped;
        self.vy = (ny - self.y) / dt_clamped;
        self.x = nx;
        self.y = ny;
    }

    pub fn step(&mut self, state: PetState, dt: f64) -> PhysicsEvent {
        let dt = dt.clamp(0.0, 0.05);
        self.elapsed_secs += dt;
        let mut ev = PhysicsEvent::None;

        match state {
            PetState::Drag => return PhysicsEvent::None,
            PetState::SitWindowBar | PetState::LieOnWindow => {
                self.vx = 0.0;
                self.vy = 0.0;
                let max_x = (self.work_right - self.sprite_width).max(self.work_left);
                self.x = self.x.clamp(self.work_left, max_x);
                if let Some(window_top) = self.perched_window_top {
                    self.y = self.window_bar_anchor_y(window_top);
                } else {
                    let max_y = (self.work_bottom - self.sprite_height).max(self.work_top);
                    self.y = self.y.clamp(self.work_top, max_y);
                }
                return PhysicsEvent::None;
            }
            PetState::HideTaskbar => {
                self.vx = 0.0;
                self.vy = 0.0;
                let max_x = (self.work_right - self.sprite_width).max(self.work_left);
                self.x = self.x.clamp(self.work_left, max_x);
                self.y = self.taskbar_peek_anchor_y();
                return PhysicsEvent::None;
            }
            PetState::FlyRight => {
                self.perched_window_top = None;
                self.vx = Self::FLY_SPEED;
                self.vy = (self.elapsed_secs * 2.0 * std::f64::consts::TAU).sin() * 24.0 * 0.3;
                self.x += self.vx * dt;
                self.y += self.vy * dt;
            }
            PetState::FlyLeft => {
                self.perched_window_top = None;
                self.vx = -Self::FLY_SPEED;
                self.vy = (self.elapsed_secs * 2.0 * std::f64::consts::TAU).sin() * 24.0 * 0.3;
                self.x += self.vx * dt;
                self.y += self.vy * dt;
            }
            PetState::Thrown | PetState::Fall => {
                self.perched_window_top = None;
                self.vy += Self::GRAVITY * dt;
                self.x += self.vx * dt;
                self.y += self.vy * dt;
            }
            _ => {
                // Gentle ground friction
                self.vx *= Self::GROUND_FRICTION.powf(dt * 60.0);
                if self.vx.abs() < 1.0 {
                    self.vx = 0.0;
                }
            }
        }

        let max_x = (self.work_right - self.sprite_width).max(self.work_left);
        let max_y = (self.work_bottom - self.sprite_height).max(self.work_top);

        if self.x < self.work_left {
            self.x = self.work_left;
            self.vx = self.vx.abs() * Self::BOUNCE_DAMPING;
            ev = PhysicsEvent::HitLeftEdge;
        } else if self.x > max_x {
            self.x = max_x;
            self.vx = -self.vx.abs() * Self::BOUNCE_DAMPING;
            ev = PhysicsEvent::HitRightEdge;
        }

        if self.y < self.work_top {
            self.y = self.work_top;
            self.vy = self.vy.abs() * Self::BOUNCE_DAMPING;
        } else if self.y >= max_y {
            self.y = max_y;
            if matches!(state, PetState::Thrown | PetState::Fall) {
                if self.vy.abs() > Self::MIN_BOUNCE_VEL {
                    self.vy = -self.vy.abs() * Self::BOUNCE_DAMPING;
                    self.vx *= Self::GROUND_FRICTION;
                } else {
                    self.vy = 0.0;
                    self.vx = 0.0;
                    ev = PhysicsEvent::Landed;
                }
            }
        }

        ev
    }
}
