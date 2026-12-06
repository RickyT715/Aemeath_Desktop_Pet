pub mod animation;
pub mod behavior;
pub mod effects;
pub mod physics;

pub use animation::{AnimationEngine, DecodedFrame, DecodedGif};
pub use behavior::{current_time_greeting, BehaviorContext, BehaviorEngine};
pub use effects::{CatBehaviorEngine, GlitchEffect, PaperPlane, Particle, ParticleSystem};
pub use physics::{PhysicsEngine, PhysicsEvent};

#[cfg(test)]
mod tests {
    use super::*;
    use aemeath_core::{resolve_sprites_directory, AemeathStats, PetState};
    use std::collections::HashSet;
    use std::path::PathBuf;

    #[test]
    fn all_41_pet_states_map_and_physics_bounces_cleanly() {
        assert_eq!(PetState::ALL.len(), 41);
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

        // Window-bar perch rejects fullscreen windows (top <= work_top + 2) and clamps non-fullscreen
        assert!(!phys.anchor_to_window_bar(0.0));
        assert!(!phys.anchor_to_window_bar(2.0));
        assert!(phys.anchor_to_window_bar(400.0));
        assert!((phys.y - (400.0 - phys.sprite_height + 18.0)).abs() < 1e-6);
        let _ = phys.step(PetState::SitWindowBar, 0.016);
        assert!((phys.y - (400.0 - phys.sprite_height + 18.0)).abs() < 1e-6);
        let _ = phys.step(PetState::LieOnWindow, 0.016);
        assert!((phys.y - (400.0 - phys.sprite_height + 18.0)).abs() < 1e-6);

        // Taskbar peek anchor clamps to work_bottom - sprite_height * 0.55
        phys.anchor_to_taskbar();
        let expected_peek = phys.work_bottom - phys.sprite_height * 0.55;
        assert!((phys.y - expected_peek).abs() < 1e-6);
        let _ = phys.step(PetState::HideTaskbar, 0.016);
        assert!((phys.y - expected_peek).abs() < 1e-6);
    }

    #[test]
    fn behavior_hover_and_directional_effects_work() {
        let mut beh = BehaviorEngine::default();
        let mut stats = AemeathStats::default();
        assert!(!beh.update_hover(true, 1.0, &mut stats));
        assert!(beh.update_hover(true, 1.1, &mut stats));
        assert_eq!(beh.state, PetState::PetHappy);
        assert_eq!(stats.total_pets, 1);

        // Upward emote particles
        let mut particles = ParticleSystem::default();
        for glyph in ["♥", "♨", "★", "!"] {
            particles.spawn(100.0, 100.0, glyph);
        }
        particles.step(0.2);
        assert_eq!(particles.particles.len(), 4);
        for p in &particles.particles {
            assert!(
                p.y < 100.0,
                "Upward particle '{}' should move upward (y={})",
                p.glyph,
                p.y
            );
        }

        // Downward gravity weather particles
        let mut weather_particles = ParticleSystem::default();
        weather_particles.spawn(100.0, 50.0, "❄");
        weather_particles.spawn(100.0, 50.0, "💧");
        weather_particles.step(0.2);
        assert_eq!(weather_particles.particles.len(), 2);
        for p in &weather_particles.particles {
            assert!(
                p.y > 50.0 && p.vy > 0.0 && p.gravity > 0.0,
                "Downward particle '{}' should fall with positive gravity (y={}, vy={}, g={})",
                p.glyph,
                p.y,
                p.vy,
                p.gravity
            );
        }

        // Capacity cap and expiry
        let mut cap_particles = ParticleSystem::default();
        for _ in 0..20 {
            cap_particles.spawn(100.0, 100.0, "♥");
        }
        assert_eq!(cap_particles.particles.len(), ParticleSystem::MAX_PARTICLES);
        cap_particles.step(3.0);
        assert!(cap_particles.particles.is_empty());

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
    fn one_shot_animations_signal_completion_and_return_to_idle() {
        let dir = resolve_sprites_directory();
        let mut anim = AnimationEngine::new(dir);

        // Verify fallback to normal.gif if a GIF name is absent on disk
        if anim.ensure_loaded_exact("normal.gif").is_some() {
            assert!(
                anim.ensure_loaded("definitely_missing_sprite_404.gif")
                    .is_some(),
                "Missing GIF should gracefully fall back to normal.gif"
            );
        }

        let one_shot_return_states = [
            PetState::Wave,
            PetState::PetHappy,
            PetState::Landing,
            PetState::PaperPlane,
            PetState::PetCat,
            PetState::StretchYawn,
            PetState::Celebrate,
            PetState::ShyBlush,
            PetState::ReactNotification,
        ];

        for state in one_shot_return_states {
            assert!(
                state.is_one_shot(),
                "{} must be marked one-shot",
                state.as_str()
            );
            let mut beh = BehaviorEngine::default();
            beh.transition_to(state, 5.0);
            anim.play_state(state, true);
            assert!(!anim.is_finished());

            let mut finished = false;
            for _ in 0..60 {
                if let Some((_, _, done)) = anim.tick_frame_with_status(0.1) {
                    if done {
                        finished = true;
                        break;
                    }
                }
            }
            assert!(
                finished && anim.is_finished(),
                "One-shot state {} should finish without freezing",
                state.as_str()
            );
            let next = beh.on_animation_completed();
            assert_eq!(next, Some(PetState::Idle));
            assert_eq!(beh.state, PetState::Idle);
        }

        // WaveGoodbye signals completion on final frame and holds until caller hides/closes
        let mut beh_bye = BehaviorEngine::default();
        beh_bye.transition_to(PetState::WaveGoodbye, 1.2);
        anim.play_state(PetState::WaveGoodbye, true);
        for _ in 0..60 {
            let _ = anim.tick_and_current_frame(0.1);
            if anim.is_finished() {
                break;
            }
        }
        assert!(anim.is_finished());
        assert_eq!(beh_bye.on_animation_completed(), None);
        assert_eq!(beh_bye.state, PetState::WaveGoodbye);
    }

    #[test]
    fn pomodoro_and_work_mode_suppress_noisy_states() {
        let stats = AemeathStats {
            mood: 90.0,
            energy: 90.0,
            affection: 80.0,
            ..Default::default()
        };

        // 1. Pomodoro work mode suppresses Sing, IdolDance, PlayGame, PaperPlane and selects PomodoroFocus
        let mut beh = BehaviorEngine::default();
        beh.context.is_pomodoro_work = true;
        beh.context.enable_black_cat = false;
        let mut seen_pomo_focus = false;
        for _ in 0..500 {
            beh.transition_to(PetState::Idle, 1.0);
            if let Some(next) = beh.tick(1.5, &stats) {
                assert!(
                    !matches!(
                        next,
                        PetState::Sing
                            | PetState::IdolDance
                            | PetState::PlayGame
                            | PetState::PaperPlane
                            | PetState::PetCat
                            | PetState::Sleep
                    ),
                    "Forbidden state {:?} selected during Pomodoro work",
                    next
                );
                if next == PetState::PomodoroFocus {
                    seen_pomo_focus = true;
                }
            }
        }
        assert!(
            seen_pomo_focus,
            "PomodoroFocus must be selected during Pomodoro work"
        );

        // 2. ReduceMotion suppresses noisy states and window/taskbar perching
        let mut beh_rm = BehaviorEngine::default();
        beh_rm.context.reduce_motion = true;
        beh_rm.context.near_window_edge = true;
        beh_rm.context.near_taskbar = true;
        for _ in 0..500 {
            beh_rm.transition_to(PetState::Idle, 1.0);
            if let Some(next) = beh_rm.tick(1.5, &stats) {
                assert!(
                    !matches!(
                        next,
                        PetState::Sing
                            | PetState::IdolDance
                            | PetState::PlayGame
                            | PetState::PaperPlane
                            | PetState::SitWindowBar
                            | PetState::LieOnWindow
                            | PetState::HideTaskbar
                    ),
                    "Forbidden state {:?} selected under reduce_motion",
                    next
                );
            }
        }

        // 3. C# parity thresholds: Laugh/Sigh weights, no daytime Sleep, SleepyNod & Sleep auto-wake
        let high_mood = AemeathStats {
            mood: 75.0,
            energy: 80.0,
            ..Default::default()
        };
        let low_mood = AemeathStats {
            mood: 25.0,
            energy: 80.0,
            ..Default::default()
        };
        let day_beh = BehaviorEngine::default();
        let w_high = day_beh.compute_idle_weights(&high_mood);
        assert_eq!(
            w_high
                .iter()
                .find(|(s, _, _, _)| *s == PetState::Laugh)
                .map(|x| x.1),
            Some(7)
        );
        assert_eq!(
            w_high
                .iter()
                .find(|(s, _, _, _)| *s == PetState::Sigh)
                .map(|x| x.1),
            Some(1)
        );
        assert!(
            w_high.iter().all(|(s, _, _, _)| *s != PetState::Sleep),
            "Sleep must have weight 0 during daytime"
        );
        let w_low = day_beh.compute_idle_weights(&low_mood);
        assert_eq!(
            w_low
                .iter()
                .find(|(s, _, _, _)| *s == PetState::Laugh)
                .map(|x| x.1),
            Some(1)
        );
        assert_eq!(
            w_low
                .iter()
                .find(|(s, _, _, _)| *s == PetState::Sigh)
                .map(|x| x.1),
            Some(6)
        );

        // SleepyNod chains into Sleep or StretchYawn; Sleep auto-wakes into StretchYawn
        let mut sleep_beh = BehaviorEngine::default();
        sleep_beh.context.is_late_night = true;
        sleep_beh.transition_to(PetState::SleepyNod, 1.0);
        let nod_next = sleep_beh.tick(1.5, &low_mood).unwrap();
        assert!(matches!(nod_next, PetState::Sleep | PetState::StretchYawn));

        let mut wake_beh = BehaviorEngine::default();
        wake_beh.context.is_morning = true;
        wake_beh.transition_to(PetState::Sleep, 1.0);
        let mut wake_stats = AemeathStats {
            energy: 60.0,
            ..Default::default()
        };
        wake_beh.apply_sleep_energy_regen(60.0, &mut wake_stats);
        assert!((wake_stats.energy - 62.0).abs() < 1e-6);
        assert_eq!(wake_beh.tick(1.5, &wake_stats), Some(PetState::StretchYawn));
    }

    #[test]
    fn priority_preemption_and_rapid_pet_shy_blush() {
        let mut beh = BehaviorEngine::default();

        // P0 -> P1 -> P2 -> P3 -> P4 preemption ladder
        assert!(beh.force_state(PetState::Celebrate, 2.0)); // P1 > P0
        assert!(!beh.force_state(PetState::ReadBook, 5.0)); // P0 < P1 blocked
        assert_eq!(beh.state, PetState::Celebrate);

        assert!(beh.force_state(PetState::Chat, 30.0)); // P2 > P1
        assert!(!beh.force_state(PetState::Wave, 1.5)); // P1 < P2 blocked
        assert_eq!(beh.state, PetState::Chat);

        assert!(beh.force_state(PetState::Drag, 1.0)); // P3 > P2
        assert!(!beh.force_state(PetState::Chat, 30.0)); // P2 < P3 blocked
        assert_eq!(beh.state, PetState::Drag);

        assert!(beh.force_state(PetState::WaveGoodbye, 1.2)); // P4 > P3
        assert!(!beh.force_state(PetState::Drag, 1.0)); // P3 < P4 blocked
        assert!(!beh.force_state(PetState::Celebrate, 2.0)); // P1 < P4 blocked
        assert_eq!(beh.state, PetState::WaveGoodbye);

        // Rapid pet clicks: >= 3 clicks within 10s at affection >= 50 triggers ShyBlush
        let mut pet_beh = BehaviorEngine::default();
        let mut stats = AemeathStats {
            affection: 55.0,
            mood: 70.0,
            ..Default::default()
        };
        assert_eq!(pet_beh.record_pet_click(1.0, &mut stats), PetState::Wave);
        assert_eq!(pet_beh.record_pet_click(4.0, &mut stats), PetState::Wave);
        assert_eq!(
            pet_beh.record_pet_click(8.0, &mut stats),
            PetState::ShyBlush
        );
        assert_eq!(pet_beh.state, PetState::ShyBlush);

        // Low affection (< 50) stays Wave even on rapid clicks
        let mut low_aff_beh = BehaviorEngine::default();
        let mut low_stats = AemeathStats {
            affection: 20.0,
            ..Default::default()
        };
        assert_eq!(
            low_aff_beh.record_pet_click(1.0, &mut low_stats),
            PetState::Wave
        );
        assert_eq!(
            low_aff_beh.record_pet_click(2.0, &mut low_stats),
            PetState::Wave
        );
        assert_eq!(
            low_aff_beh.record_pet_click(3.0, &mut low_stats),
            PetState::Wave
        );
    }

    #[test]
    fn decodes_real_aemeath_gif_sprites_and_all_19_new_gifs() {
        let staging_dir = PathBuf::from(
            r"C:\Users\Ricky\.gemini\antigravity\brain\2c3ab747-1fb3-4e0f-bf87-92f7ba879d5f\scratch\aemeath_art_staging\gifs",
        );

        let new_19_gifs = [
            "stretch_yawn.gif",
            "read_book.gif",
            "type_laptop.gif",
            "sip_drink.gif",
            "idol_dance.gif",
            "hologram_hack.gif",
            "wave_goodbye.gif",
            "celebrate.gif",
            "pomodoro_focus.gif",
            "pomodoro_break.gif",
            "weather_react.gif",
            "shy_blush.gif",
            "sleepy_nod.gif",
            "sit_window_bar.gif",
            "react_notification.gif",
            "peek_bottom.gif",
            "play_game.gif",
            "sleep_curl.gif",
            "lie_on_window.gif",
        ];

        if let Some(dir) = resolve_sprites_directory() {
            let mut anim = AnimationEngine::new(Some(dir.clone()));
            anim.set_state(PetState::Idle);
            let (frame, mirror) = anim
                .tick_and_current_frame(0.016)
                .expect("Should decode normal.gif");
            assert!(frame.width > 0 && frame.height > 0);
            assert!(!mirror);

            // Verify high-mood laugh_flying.gif override decodes cleanly
            anim.set_mood(90.0);
            anim.set_state(PetState::FlyLeft);
            assert_eq!(anim.active_animation_info().gif_file, "laugh_flying.gif");
            let (_, mirror_left) = anim
                .tick_and_current_frame(0.016)
                .expect("Should decode laugh_flying.gif");
            assert!(mirror_left);

            // Verify Seal/seal.gif resolves and decodes cleanly
            assert!(
                anim.ensure_loaded_exact("seal.gif").is_some(),
                "Should decode Seal/seal.gif"
            );

            // Verify Effects/ subdirectory lookup works in ensure_loaded()
            let tmp_sprites = tempfile::tempdir().unwrap();
            let effects_dir = tmp_sprites.path().join("Effects");
            std::fs::create_dir_all(&effects_dir).unwrap();
            std::fs::copy(
                dir.join("Aemeath").join("normal.gif"),
                effects_dir.join("test_fx.gif"),
            )
            .unwrap();
            let mut fx_anim = AnimationEngine::new(Some(tmp_sprites.path().to_path_buf()));
            assert!(
                fx_anim.ensure_loaded_exact("test_fx.gif").is_some(),
                "Should resolve and decode Effects/test_fx.gif"
            );

            // Check whether all 19 new GIFs are already merged into Resources/Sprites/Aemeath/
            let all_merged_in_repo = new_19_gifs
                .iter()
                .all(|g| dir.join("Aemeath").join(g).is_file());

            // Decode every GIF mapped across all 41 PetState variants
            let mut checked = HashSet::new();
            for state in PetState::ALL {
                let gif_name = state.animation_info().gif_file;
                if !checked.insert(gif_name) {
                    continue;
                }
                if all_merged_in_repo || !new_19_gifs.contains(&gif_name) {
                    let decoded = anim
                        .ensure_loaded_exact(gif_name)
                        .unwrap_or_else(|| panic!("Expected {gif_name} in Resources/Sprites/"));
                    assert!(!decoded.frames.is_empty(), "{gif_name} had 0 frames");
                    assert!(decoded.width > 0 && decoded.height > 0);
                    assert_eq!(
                        decoded.frames[0].rgba.len(),
                        (decoded.width * decoded.height * 4) as usize
                    );
                } else if staging_dir.is_dir() {
                    let staged = staging_dir.join(gif_name);
                    let decoded = AnimationEngine::decode_gif_file(&staged)
                        .unwrap_or_else(|e| panic!("Failed to decode staged {gif_name}: {e}"));
                    assert!(!decoded.frames.is_empty(), "Staged {gif_name} had 0 frames");
                    assert_eq!(decoded.width, 200, "Staged {gif_name} width must be 200");
                    assert_eq!(decoded.height, 200, "Staged {gif_name} height must be 200");
                    assert_eq!(decoded.frames[0].rgba.len(), 200 * 200 * 4);
                }
            }
        } else if staging_dir.is_dir() {
            for gif_name in new_19_gifs {
                let decoded = AnimationEngine::decode_gif_file(&staging_dir.join(gif_name))
                    .unwrap_or_else(|e| panic!("Failed to decode staged {gif_name}: {e}"));
                assert!(!decoded.frames.is_empty());
                assert_eq!(decoded.width, 200);
                assert_eq!(decoded.height, 200);
            }
        }
    }
}
