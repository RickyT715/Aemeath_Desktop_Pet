use aemeath_core::PetState;
use anyhow::Result;
use std::collections::HashMap;
use std::fs::File;
use std::path::{Path, PathBuf};

#[derive(Debug, Clone)]
pub struct DecodedFrame {
    pub width: u32,
    pub height: u32,
    pub rgba: Vec<u8>,
    pub delay_ms: u32,
}

#[derive(Debug, Clone)]
pub struct DecodedGif {
    pub width: u32,
    pub height: u32,
    pub frames: Vec<DecodedFrame>,
}

/// Pure-Rust GIF Sprite Decoder & Animation Frame Cache for all 26 `PetState`s.
pub struct AnimationEngine {
    sprites_dir: Option<PathBuf>,
    cache: HashMap<String, DecodedGif>,
    pub current_state: PetState,
    pub current_frame_idx: usize,
    pub frame_accum_secs: f64,
}

impl AnimationEngine {
    pub fn new(sprites_dir: Option<PathBuf>) -> Self {
        Self {
            sprites_dir,
            cache: HashMap::new(),
            current_state: PetState::Idle,
            current_frame_idx: 0,
            frame_accum_secs: 0.0,
        }
    }

    pub fn set_state(&mut self, state: PetState) {
        if self.current_state != state {
            self.current_state = state;
            self.current_frame_idx = 0;
            self.frame_accum_secs = 0.0;
        }
    }

    /// Decodes a GIF file with full disposal/canvas compositing into RGBA8 frames.
    pub fn decode_gif_file(path: &Path) -> Result<DecodedGif> {
        let file = File::open(path)?;
        let mut opts = gif::DecodeOptions::new();
        opts.set_color_output(gif::ColorOutput::RGBA);
        let mut decoder = opts.read_info(file)?;
        let canvas_w = decoder.width() as u32;
        let canvas_h = decoder.height() as u32;
        let mut canvas = vec![0u8; (canvas_w * canvas_h * 4) as usize];
        let mut frames = Vec::new();

        while let Some(frame) = decoder.read_next_frame()? {
            let prev_canvas = if frame.dispose == gif::DisposalMethod::Previous {
                Some(canvas.clone())
            } else {
                None
            };

            let fw = frame.width as u32;
            let fh = frame.height as u32;
            let left = frame.left as u32;
            let top = frame.top as u32;

            for y in 0..fh {
                let cy = top + y;
                if cy >= canvas_h {
                    continue;
                }
                for x in 0..fw {
                    let cx = left + x;
                    if cx >= canvas_w {
                        continue;
                    }
                    let src_idx = ((y * fw + x) * 4) as usize;
                    let dst_idx = ((cy * canvas_w + cx) * 4) as usize;
                    if src_idx + 3 < frame.buffer.len() && frame.buffer[src_idx + 3] > 0 {
                        canvas[dst_idx..dst_idx + 4]
                            .copy_from_slice(&frame.buffer[src_idx..src_idx + 4]);
                    }
                }
            }

            let delay_ms = (frame.delay as u32 * 10).max(40);
            frames.push(DecodedFrame {
                width: canvas_w,
                height: canvas_h,
                rgba: canvas.clone(),
                delay_ms,
            });

            match frame.dispose {
                gif::DisposalMethod::Background => {
                    for y in 0..fh {
                        let cy = top + y;
                        if cy >= canvas_h {
                            continue;
                        }
                        for x in 0..fw {
                            let cx = left + x;
                            if cx >= canvas_w {
                                continue;
                            }
                            let dst_idx = ((cy * canvas_w + cx) * 4) as usize;
                            canvas[dst_idx..dst_idx + 4].fill(0);
                        }
                    }
                }
                gif::DisposalMethod::Previous => {
                    if let Some(prev) = prev_canvas {
                        canvas = prev;
                    }
                }
                _ => {}
            }
        }

        Ok(DecodedGif {
            width: canvas_w,
            height: canvas_h,
            frames,
        })
    }

    pub fn ensure_loaded(&mut self, gif_name: &str) -> Option<&DecodedGif> {
        if !self.cache.contains_key(gif_name) {
            let dir = self.sprites_dir.as_ref()?;
            let aemeath_path = dir.join("Aemeath").join(gif_name);
            let seal_path = dir.join("Seal").join(gif_name);
            let target = if aemeath_path.is_file() {
                aemeath_path
            } else if seal_path.is_file() {
                seal_path
            } else {
                return None;
            };
            if let Ok(decoded) = Self::decode_gif_file(&target) {
                self.cache.insert(gif_name.to_string(), decoded);
            }
        }
        self.cache.get(gif_name)
    }

    /// Advances the current animation frame clock and returns the active RGBA frame + mirror flag.
    pub fn tick_and_current_frame(&mut self, dt: f64) -> Option<(&DecodedFrame, bool)> {
        let info = self.current_state.animation_info();
        let frame_count = self.ensure_loaded(info.gif_file)?.frames.len();
        if frame_count == 0 {
            return None;
        }
        let frame_step = 1.0 / info.fps.max(1.0);
        self.frame_accum_secs += dt;
        while self.frame_accum_secs >= frame_step {
            self.frame_accum_secs -= frame_step;
            if self.current_frame_idx + 1 < frame_count {
                self.current_frame_idx += 1;
            } else if info.looping {
                self.current_frame_idx = 0;
            }
        }
        let gif = self.cache.get(info.gif_file)?;
        let idx = self.current_frame_idx.min(gif.frames.len() - 1);
        Some((&gif.frames[idx], info.mirror))
    }

    pub fn cached_gif_count(&self) -> usize {
        self.cache.len()
    }
}
