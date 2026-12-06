use aemeath_core::CatState;
use rand::Rng;

#[derive(Debug, Clone)]
pub struct Particle {
    pub x: f64,
    pub y: f64,
    pub vx: f64,
    pub vy: f64,
    pub gravity: f64,
    pub glyph: &'static str,
    pub age: f64,
    pub lifetime: f64,
}

/// 20 FPS Ambient Particle System (max 12 particles; upward glyphs `♪ ♥ ✦ Z ♨ ★ ! 🐾 •`
/// plus downward-gravity weather glyphs `❄ 💧`).
#[derive(Default)]
pub struct ParticleSystem {
    pub particles: Vec<Particle>,
}

impl ParticleSystem {
    pub const MAX_PARTICLES: usize = 12;

    pub fn spawn(&mut self, x: f64, y: f64, glyph: &'static str) {
        let downward = matches!(glyph, "❄" | "💧");
        self.spawn_directional(x, y, glyph, downward);
    }

    /// Spawns a directional particle: downward weather (`❄`, `💧`) accelerates with positive gravity,
    /// while upward emotes (`♨`, `★`, `!`, `♪`, `♥`, `✦`, `Z`) float smoothly upward.
    pub fn spawn_directional(&mut self, x: f64, y: f64, glyph: &'static str, downward: bool) {
        if self.particles.len() >= Self::MAX_PARTICLES {
            self.particles.remove(0);
        }
        let mut rng = rand::thread_rng();
        let (vx, vy, gravity, lifetime) = if downward {
            match glyph {
                "💧" => (
                    rng.gen_range(-8.0..8.0),
                    rng.gen_range(50.0..80.0),
                    40.0,
                    rng.gen_range(1.0..1.8),
                ),
                _ => (
                    rng.gen_range(-14.0..14.0),
                    rng.gen_range(25.0..45.0),
                    15.0,
                    rng.gen_range(1.6..2.8),
                ),
            }
        } else {
            match glyph {
                "♨" => (
                    rng.gen_range(-8.0..8.0),
                    rng.gen_range(-28.0..-12.0),
                    0.0,
                    rng.gen_range(1.5..2.6),
                ),
                "★" => (
                    rng.gen_range(-42.0..42.0),
                    rng.gen_range(-58.0..-22.0),
                    0.0,
                    rng.gen_range(1.2..2.2),
                ),
                "!" => (
                    rng.gen_range(-6.0..6.0),
                    rng.gen_range(-36.0..-18.0),
                    0.0,
                    rng.gen_range(0.9..1.5),
                ),
                _ => (
                    rng.gen_range(-18.0..18.0),
                    rng.gen_range(-42.0..-16.0),
                    0.0,
                    rng.gen_range(1.2..2.4),
                ),
            }
        };
        self.particles.push(Particle {
            x,
            y,
            vx,
            vy,
            gravity,
            glyph,
            age: 0.0,
            lifetime,
        });
    }

    pub fn step(&mut self, dt: f64) {
        for p in &mut self.particles {
            p.age += dt;
            p.vy += p.gravity * dt;
            p.x += p.vx * dt;
            p.y += p.vy * dt;
        }
        self.particles.retain(|p| p.age < p.lifetime);
    }
}

/// Paper Plane simulation (gravity 20, sine wobble, spin on click, landing event).
#[derive(Debug, Clone)]
pub struct PaperPlane {
    pub x: f64,
    pub y: f64,
    pub vx: f64,
    pub vy: f64,
    pub age: f64,
    pub active: bool,
}

impl Default for PaperPlane {
    fn default() -> Self {
        Self {
            x: 0.0,
            y: 0.0,
            vx: 0.0,
            vy: 0.0,
            age: 0.0,
            active: false,
        }
    }
}

impl PaperPlane {
    pub fn launch(&mut self, x: f64, y: f64, dir_right: bool) {
        self.x = x;
        self.y = y;
        self.vx = if dir_right { 120.0 } else { -120.0 };
        self.vy = -30.0;
        self.age = 0.0;
        self.active = true;
    }

    pub fn step(&mut self, dt: f64, floor_y: f64) -> bool {
        if !self.active {
            return false;
        }
        self.age += dt;
        self.vy += 20.0 * dt;
        self.x += self.vx * dt;
        self.y += (self.vy + (self.age * 4.0).sin() * 12.0) * dt;
        if self.y >= floor_y || self.age > 12.0 {
            self.active = false;
            return true; // Landed
        }
        false
    }
}

/// Digital-ghost Glitch Effect (opacity flicker + ±6px X-jitter).
#[derive(Debug, Clone)]
pub struct GlitchEffect {
    pub active: bool,
    pub remaining_secs: f64,
    pub x_jitter: f32,
    pub opacity: f32,
    pub rgb_split: bool,
}

impl Default for GlitchEffect {
    fn default() -> Self {
        Self {
            active: false,
            remaining_secs: 0.0,
            x_jitter: 0.0,
            opacity: 1.0,
            rgb_split: false,
        }
    }
}

impl GlitchEffect {
    pub fn trigger(&mut self, duration_secs: f64) {
        self.active = true;
        self.remaining_secs = duration_secs.clamp(0.3, 0.8);
    }

    pub fn step(&mut self, dt: f64) {
        if !self.active {
            self.x_jitter = 0.0;
            self.opacity = 1.0;
            self.rgb_split = false;
            return;
        }
        self.remaining_secs -= dt;
        if self.remaining_secs <= 0.0 {
            self.active = false;
            self.x_jitter = 0.0;
            self.opacity = 1.0;
            self.rgb_split = false;
            return;
        }
        let mut rng = rand::thread_rng();
        self.x_jitter = rng.gen_range(-6.0..=6.0);
        self.opacity = if rng.gen_bool(0.5) { 1.0 } else { 0.4 };
        self.rgb_split = rng.gen_bool(0.5);
    }
}

/// 12-state Black Cat Companion engine (lerp 0.03 following pet at offset).
#[derive(Debug, Clone)]
pub struct CatBehaviorEngine {
    pub state: CatState,
    pub x: f64,
    pub y: f64,
    pub offset_x: f64,
    pub offset_y: f64,
}

impl Default for CatBehaviorEngine {
    fn default() -> Self {
        Self {
            state: CatState::CatIdle,
            x: 260.0,
            y: 220.0,
            offset_x: 60.0,
            offset_y: 20.0,
        }
    }
}

impl CatBehaviorEngine {
    pub fn step_follow(&mut self, pet_x: f64, pet_y: f64) {
        let tx = pet_x + self.offset_x;
        let ty = pet_y + self.offset_y;
        let dx = tx - self.x;
        let dy = ty - self.y;
        self.x += dx * 0.03;
        self.y += dy * 0.03;
        if dx.abs() + dy.abs() > 12.0 {
            self.state = CatState::CatWalk;
        } else if self.state == CatState::CatWalk {
            self.state = CatState::CatIdle;
        }
    }
}
