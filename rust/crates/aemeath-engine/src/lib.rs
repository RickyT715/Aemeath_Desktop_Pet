pub mod animation;
pub mod behavior;
pub mod effects;
pub mod physics;

pub use animation::{AnimationEngine, DecodedFrame, DecodedGif};
pub use behavior::{current_time_greeting, BehaviorEngine};
pub use effects::{CatBehaviorEngine, GlitchEffect, PaperPlane, Particle, ParticleSystem};
pub use physics::{PhysicsEngine, PhysicsEvent};

#[cfg(test)]
mod tests {
    use super::*;
    use aemeath_core::{resolve_sprites_directory, AemeathStats, PetState};

    #[test]
    fn all_26_pet_states_map_and_physics_bounces_cleanly() {
        assert_eq!(PetState::ALL.len(), 26);
        let mut phys = PhysicsEngine {
            y: 500.0,
            vy: 200.0,
            ..Default::default()
        };
        let mut landed = false;
        for _ in 0..400 {
            if phys.step(PetState::Thrown, 0.016) == PhysicsEvent::Landed {
                landed = true;
                break;
            }
        }
        assert!(landed, "Thrown pet should bounce and land cleanly");
        assert!((phys.y - (phys.work_bottom - phys.sprite_height)).abs() < 1.0);
    }

    #[test]
    fn behavior_hover_and_effects_work() {
        let mut beh = BehaviorEngine::default();
        let mut stats = AemeathStats::default();
        assert!(!beh.update_hover(true, 1.0, &mut stats));
        assert!(beh.update_hover(true, 1.1, &mut stats));
        assert_eq!(beh.state, PetState::PetHappy);
        assert_eq!(stats.total_pets, 1);

        let mut particles = ParticleSystem::default();
        for _ in 0..20 {
            particles.spawn(100.0, 100.0, "♥");
        }
        assert_eq!(particles.particles.len(), ParticleSystem::MAX_PARTICLES);
        particles.step(3.0);
        assert!(particles.particles.is_empty());

        let mut plane = PaperPlane::default();
        plane.launch(100.0, 100.0, true);
        let mut plane_landed = false;
        for _ in 0..1000 {
            if plane.step(0.033, 500.0) {
                plane_landed = true;
                break;
            }
        }
        assert!(plane_landed);

        let mut cat = CatBehaviorEngine::default();
        cat.step_follow(500.0, 500.0);
        assert!(cat.x > 260.0);
    }

    #[test]
    fn decodes_real_aemeath_gif_sprites() {
        if let Some(dir) = resolve_sprites_directory() {
            let mut anim = AnimationEngine::new(Some(dir));
            anim.set_state(PetState::Idle);
            let (frame, mirror) = anim
                .tick_and_current_frame(0.016)
                .expect("Should decode normal.gif");
            assert!(frame.width > 0 && frame.height > 0);
            assert!(!mirror);

            anim.set_state(PetState::FlyLeft);
            let (_, mirror_left) = anim
                .tick_and_current_frame(0.016)
                .expect("Should decode normal_flying.gif");
            assert!(mirror_left);
        }
    }
}
