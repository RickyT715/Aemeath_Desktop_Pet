use egui::{
    Color32, FontData, FontDefinitions, FontFamily, FontId, Margin, RichText, Rounding, Stroke,
    TextStyle, Visuals,
};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, OnceLock};

/// Active visual theme mode for the Starlight Holo design system.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ThemeMode {
    Dark,
    Light,
}

impl ThemeMode {
    /// Resolves a persisted `AppConfig.theme` string (`"dark" | "light" | "system"`)
    /// using the OS theme hint when set to `"system"` (defaulting to Dark).
    pub fn resolve(setting: &str, system_theme: Option<egui::Theme>) -> Self {
        match setting.trim().to_lowercase().as_str() {
            "light" => Self::Light,
            "system" => match system_theme {
                Some(egui::Theme::Light) => Self::Light,
                _ => Self::Dark,
            },
            _ => Self::Dark,
        }
    }

    pub fn as_str(&self) -> &'static str {
        match self {
            Self::Dark => "dark",
            Self::Light => "light",
        }
    }

    pub fn display_label(&self) -> &'static str {
        match self {
            Self::Dark => "Dark",
            Self::Light => "Light",
        }
    }

    pub fn toggle(&self) -> Self {
        match self {
            Self::Dark => Self::Light,
            Self::Light => Self::Dark,
        }
    }
}

/// Complete Starlight Holo WCAG 2.2 AA verified color token set (`Holo Daylight` Light & `Starlight Night` Dark).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct ThemePalette {
    // Surface & border tokens
    pub surface_canvas: Color32,
    pub surface_rail: Color32,
    pub surface_status: Color32,
    pub surface_card: Color32,
    pub surface_elevated: Color32,
    pub surface_hover: Color32,
    pub surface_selected: Color32,
    pub border_subtle: Color32,
    pub border_interactive: Color32,
    pub border_focus: Color32,
    pub scroll_thumb: Color32,

    // Typography tokens
    pub text_primary: Color32,
    pub text_secondary: Color32,
    pub text_muted: Color32,

    // Primary CTA tokens (Holo Sky Blue)
    pub accent_primary_fill: Color32,
    pub accent_primary_hover: Color32,
    pub accent_primary_pressed: Color32,
    pub text_on_primary: Color32,

    // Semantic text & paired pill fill tokens
    pub accent_cyan_text: Color32,
    pub pill_cyan_bg: Color32,
    pub accent_pink_text: Color32,
    pub pill_pink_bg: Color32,
    pub accent_amber_text: Color32,
    pub pill_amber_bg: Color32,
    pub accent_success_text: Color32,
    pub pill_success_bg: Color32,
    pub accent_danger_text: Color32,
    pub pill_danger_bg: Color32,
    pub accent_incognito_text: Color32,
    pub pill_incognito_bg: Color32,
}

impl ThemePalette {
    pub const fn for_mode(mode: ThemeMode) -> Self {
        match mode {
            ThemeMode::Dark => Self::dark(),
            ThemeMode::Light => Self::light(),
        }
    }

    /// `Starlight Night` (Dark) palette — exact WCAG 2.2 AA verified tokens from spec §2.1.
    pub const fn dark() -> Self {
        Self {
            surface_canvas: Color32::from_rgb(14, 19, 31),
            surface_rail: Color32::from_rgb(18, 25, 41),
            surface_status: Color32::from_rgb(11, 16, 26),
            surface_card: Color32::from_rgb(23, 32, 51),
            surface_elevated: Color32::from_rgb(30, 41, 64),
            surface_hover: Color32::from_rgb(38, 53, 82),
            surface_selected: Color32::from_rgb(43, 62, 99),
            border_subtle: Color32::from_rgb(42, 56, 86),
            border_interactive: Color32::from_rgb(110, 130, 173),
            border_focus: Color32::from_rgb(114, 206, 255),
            scroll_thumb: Color32::from_rgb(102, 122, 163),

            text_primary: Color32::from_rgb(242, 246, 252),
            text_secondary: Color32::from_rgb(198, 210, 232),
            text_muted: Color32::from_rgb(159, 176, 206),

            accent_primary_fill: Color32::from_rgb(114, 206, 255),
            accent_primary_hover: Color32::from_rgb(150, 220, 255),
            accent_primary_pressed: Color32::from_rgb(82, 189, 247),
            text_on_primary: Color32::from_rgb(8, 20, 38),

            accent_cyan_text: Color32::from_rgb(114, 206, 255),
            pill_cyan_bg: Color32::from_rgb(19, 47, 71),
            accent_pink_text: Color32::from_rgb(247, 168, 192),
            pill_pink_bg: Color32::from_rgb(59, 29, 46),
            accent_amber_text: Color32::from_rgb(245, 201, 92),
            pill_amber_bg: Color32::from_rgb(57, 44, 18),
            accent_success_text: Color32::from_rgb(94, 224, 160),
            pill_success_bg: Color32::from_rgb(19, 52, 40),
            accent_danger_text: Color32::from_rgb(255, 138, 158),
            pill_danger_bg: Color32::from_rgb(62, 27, 38),
            accent_incognito_text: Color32::from_rgb(201, 179, 255),
            pill_incognito_bg: Color32::from_rgb(40, 30, 71),
        }
    }

    /// `Holo Daylight` (Light) palette — exact WCAG 2.2 AA verified tokens from spec §2.1.
    pub const fn light() -> Self {
        Self {
            surface_canvas: Color32::from_rgb(243, 248, 254),
            surface_rail: Color32::from_rgb(232, 241, 251),
            surface_status: Color32::from_rgb(226, 238, 250),
            surface_card: Color32::from_rgb(255, 255, 255),
            surface_elevated: Color32::from_rgb(246, 250, 254),
            surface_hover: Color32::from_rgb(225, 238, 249),
            surface_selected: Color32::from_rgb(210, 230, 248),
            border_subtle: Color32::from_rgb(207, 223, 239),
            border_interactive: Color32::from_rgb(103, 125, 150),
            border_focus: Color32::from_rgb(10, 102, 194),
            scroll_thumb: Color32::from_rgb(112, 132, 156),

            text_primary: Color32::from_rgb(13, 27, 42),
            text_secondary: Color32::from_rgb(54, 73, 94),
            text_muted: Color32::from_rgb(80, 98, 120),

            accent_primary_fill: Color32::from_rgb(12, 99, 184),
            accent_primary_hover: Color32::from_rgb(9, 82, 156),
            accent_primary_pressed: Color32::from_rgb(7, 66, 127),
            text_on_primary: Color32::from_rgb(255, 255, 255),

            accent_cyan_text: Color32::from_rgb(10, 92, 153),
            pill_cyan_bg: Color32::from_rgb(223, 240, 253),
            accent_pink_text: Color32::from_rgb(166, 38, 85),
            pill_pink_bg: Color32::from_rgb(252, 230, 239),
            accent_amber_text: Color32::from_rgb(122, 77, 0),
            pill_amber_bg: Color32::from_rgb(255, 242, 212),
            accent_success_text: Color32::from_rgb(20, 105, 62),
            pill_success_bg: Color32::from_rgb(225, 246, 236),
            accent_danger_text: Color32::from_rgb(166, 27, 46),
            pill_danger_bg: Color32::from_rgb(253, 230, 233),
            accent_incognito_text: Color32::from_rgb(91, 52, 166),
            pill_incognito_bg: Color32::from_rgb(239, 232, 253),
        }
    }

    /// Returns all 7 primary surface tokens for exhaustive WCAG verification.
    pub const fn all_surfaces(&self) -> [(&'static str, Color32); 7] {
        [
            ("SurfaceCanvas", self.surface_canvas),
            ("SurfaceRail", self.surface_rail),
            ("SurfaceStatus", self.surface_status),
            ("SurfaceCard", self.surface_card),
            ("SurfaceElevated", self.surface_elevated),
            ("SurfaceHover", self.surface_hover),
            ("SurfaceSelected", self.surface_selected),
        ]
    }
}

/// Computes WCAG 2.2 relative luminance `L` in `[0.0, 1.0]` for an opaque sRGB `Color32`.
pub fn relative_luminance(c: Color32) -> f32 {
    fn linearize(channel: u8) -> f32 {
        let s = f32::from(channel) / 255.0;
        if s <= 0.04045 {
            s / 12.92
        } else {
            ((s + 0.055) / 1.055).powf(2.4)
        }
    }
    0.2126 * linearize(c.r()) + 0.7152 * linearize(c.g()) + 0.0722 * linearize(c.b())
}

/// Computes the WCAG 2.2 contrast ratio `(L1 + 0.05) / (L2 + 0.05)` in `[1.0, 21.0]`.
pub fn contrast_ratio(fg: Color32, bg: Color32) -> f32 {
    let l1 = relative_luminance(fg);
    let l2 = relative_luminance(bg);
    let (hi, lo) = if l1 >= l2 { (l1, l2) } else { (l2, l1) };
    (hi + 0.05) / (lo + 0.05)
}

/// Validates that every text/surface pair (`>= 4.5:1`) and interactive non-text pair (`>= 3.0:1`)
/// in the given palette meets WCAG 2.2 AA.
pub fn palette_passes_wcag_aa(p: ThemePalette) -> bool {
    let surfaces = p.all_surfaces();
    let text_tokens = [
        p.text_primary,
        p.text_secondary,
        p.text_muted,
        p.accent_cyan_text,
        p.accent_pink_text,
        p.accent_amber_text,
        p.accent_success_text,
        p.accent_danger_text,
        p.accent_incognito_text,
    ];
    for fg in text_tokens {
        for (_, bg) in surfaces {
            if contrast_ratio(fg, bg) < 4.5 {
                return false;
            }
        }
    }
    for (fg, bg) in [
        (p.accent_cyan_text, p.pill_cyan_bg),
        (p.accent_pink_text, p.pill_pink_bg),
        (p.accent_amber_text, p.pill_amber_bg),
        (p.accent_success_text, p.pill_success_bg),
        (p.accent_danger_text, p.pill_danger_bg),
        (p.accent_incognito_text, p.pill_incognito_bg),
        (p.text_on_primary, p.accent_primary_fill),
        (p.text_on_primary, p.accent_primary_hover),
        (p.text_on_primary, p.accent_primary_pressed),
    ] {
        if contrast_ratio(fg, bg) < 4.5 {
            return false;
        }
    }
    for fg in [p.border_interactive, p.border_focus, p.scroll_thumb] {
        if contrast_ratio(fg, p.surface_card) < 3.0 {
            return false;
        }
    }
    true
}

/// Applies the full Starlight Holo `egui::Visuals`, `Style::spacing`, and `Style::text_styles`
/// (with strict `>= 11.5px` minimum font size for crisp CJK rendering).
pub fn apply_aemeath_theme(ctx: &egui::Context, mode: ThemeMode) {
    let p = ThemePalette::for_mode(mode);

    let mut style = (*ctx.style()).clone();
    style.spacing.item_spacing = egui::vec2(8.0, 8.0);
    style.spacing.button_padding = egui::vec2(12.0, 6.0);
    style.spacing.window_margin = Margin::same(16.0);
    style.spacing.interact_size = egui::vec2(40.0, 30.0);

    style.text_styles.insert(
        TextStyle::Heading,
        FontId::new(19.0, FontFamily::Proportional),
    );
    style
        .text_styles
        .insert(TextStyle::Body, FontId::new(13.5, FontFamily::Proportional));
    style.text_styles.insert(
        TextStyle::Button,
        FontId::new(13.0, FontFamily::Proportional),
    );
    style.text_styles.insert(
        TextStyle::Small,
        FontId::new(11.5, FontFamily::Proportional),
    );
    style.text_styles.insert(
        TextStyle::Monospace,
        FontId::new(12.0, FontFamily::Monospace),
    );

    let mut visuals = match mode {
        ThemeMode::Dark => Visuals::dark(),
        ThemeMode::Light => Visuals::light(),
    };
    visuals.dark_mode = matches!(mode, ThemeMode::Dark);
    visuals.window_fill = p.surface_canvas;
    visuals.panel_fill = p.surface_rail;
    visuals.extreme_bg_color = p.surface_elevated;
    visuals.faint_bg_color = p.surface_card;
    visuals.override_text_color = Some(p.text_primary);
    visuals.hyperlink_color = p.accent_cyan_text;
    visuals.warn_fg_color = p.accent_amber_text;
    visuals.error_fg_color = p.accent_danger_text;
    visuals.window_rounding = Rounding::same(12.0);
    visuals.menu_rounding = Rounding::same(8.0);
    visuals.window_stroke = Stroke::new(1.0_f32, p.border_subtle);

    visuals.widgets.noninteractive.bg_fill = p.surface_card;
    visuals.widgets.noninteractive.weak_bg_fill = p.surface_card;
    visuals.widgets.noninteractive.bg_stroke = Stroke::new(1.0_f32, p.border_subtle);
    visuals.widgets.noninteractive.fg_stroke = Stroke::new(1.0_f32, p.text_primary);
    visuals.widgets.noninteractive.rounding = Rounding::same(8.0);
    visuals.widgets.noninteractive.expansion = 0.0;

    visuals.widgets.inactive.bg_fill = p.surface_elevated;
    visuals.widgets.inactive.weak_bg_fill = p.surface_elevated;
    visuals.widgets.inactive.bg_stroke = Stroke::new(1.0_f32, p.border_interactive);
    visuals.widgets.inactive.fg_stroke = Stroke::new(1.0_f32, p.text_primary);
    visuals.widgets.inactive.rounding = Rounding::same(8.0);
    visuals.widgets.inactive.expansion = 0.0;

    visuals.widgets.hovered.bg_fill = p.surface_hover;
    visuals.widgets.hovered.weak_bg_fill = p.surface_hover;
    visuals.widgets.hovered.bg_stroke = Stroke::new(1.0_f32, p.border_focus);
    visuals.widgets.hovered.fg_stroke = Stroke::new(1.0_f32, p.text_primary);
    visuals.widgets.hovered.rounding = Rounding::same(8.0);
    visuals.widgets.hovered.expansion = 0.0;

    visuals.widgets.active.bg_fill = p.surface_selected;
    visuals.widgets.active.weak_bg_fill = p.surface_selected;
    visuals.widgets.active.bg_stroke = Stroke::new(1.5_f32, p.border_focus);
    visuals.widgets.active.fg_stroke = Stroke::new(1.0_f32, p.text_primary);
    visuals.widgets.active.rounding = Rounding::same(8.0);
    visuals.widgets.active.expansion = 0.0;

    visuals.widgets.open.bg_fill = p.surface_selected;
    visuals.widgets.open.weak_bg_fill = p.surface_selected;
    visuals.widgets.open.bg_stroke = Stroke::new(1.0_f32, p.border_focus);
    visuals.widgets.open.fg_stroke = Stroke::new(1.0_f32, p.text_primary);
    visuals.widgets.open.rounding = Rounding::same(8.0);
    visuals.widgets.open.expansion = 0.0;

    visuals.selection.bg_fill = p.accent_primary_fill;
    visuals.selection.stroke = Stroke::new(1.0_f32, p.text_on_primary);

    style.visuals = visuals;
    ctx.set_style(style);
}

static SEGOE_BYTES: OnceLock<Option<Arc<[u8]>>> = OnceLock::new();
static FLUENT_BYTES: OnceLock<Option<Arc<[u8]>>> = OnceLock::new();
static CJK_BYTES: OnceLock<Option<Arc<[u8]>>> = OnceLock::new();
static CJK_LOADER_STARTED: AtomicBool = AtomicBool::new(false);
static HAS_FLUENT_ICONS: AtomicBool = AtomicBool::new(false);

fn read_first_font(candidates: &[&str]) -> Option<Arc<[u8]>> {
    for path in candidates {
        if let Ok(bytes) = std::fs::read(path) {
            return Some(Arc::from(bytes));
        }
    }
    None
}

fn build_font_definitions(
    segoe: Option<&Arc<[u8]>>,
    fluent: Option<&Arc<[u8]>>,
    cjk: Option<&Arc<[u8]>>,
) -> FontDefinitions {
    let mut fonts = FontDefinitions::default();

    if let Some(bytes) = segoe {
        fonts.font_data.insert(
            "segoe_ui".to_owned(),
            FontData::from_owned(bytes.as_ref().to_vec()),
        );
        fonts
            .families
            .entry(FontFamily::Proportional)
            .or_default()
            .insert(0, "segoe_ui".to_owned());
    }

    if let Some(bytes) = cjk {
        let mut data = FontData::from_owned(bytes.as_ref().to_vec());
        data.index = 0;
        fonts.font_data.insert("cjk_system".to_owned(), data);
        let prop = fonts.families.entry(FontFamily::Proportional).or_default();
        let insert_idx = usize::from(segoe.is_some()).min(prop.len());
        prop.insert(insert_idx, "cjk_system".to_owned());
        fonts
            .families
            .entry(FontFamily::Monospace)
            .or_default()
            .push("cjk_system".to_owned());
    }

    let prop_fallback = fonts
        .families
        .get(&FontFamily::Proportional)
        .cloned()
        .unwrap_or_default();
    if let Some(bytes) = fluent {
        fonts.font_data.insert(
            "fluent_icons".to_owned(),
            FontData::from_owned(bytes.as_ref().to_vec()),
        );
        let mut fluent_family = Vec::with_capacity(1 + prop_fallback.len());
        fluent_family.push("fluent_icons".to_owned());
        fluent_family.extend(prop_fallback);
        fonts
            .families
            .insert(FontFamily::Name("fluent".into()), fluent_family);
        HAS_FLUENT_ICONS.store(true, Ordering::Relaxed);
    } else {
        fonts
            .families
            .insert(FontFamily::Name("fluent".into()), prop_fallback);
    }

    fonts
}

/// Installs `SegUIVar.ttf`/`segoeui.ttf`, `SegoeIcons.ttf`/`segmdl2.ttf`, and `msyh.ttc` (CJK).
/// Loads small Latin + icon faces immediately (cached in `OnceLock`) and loads the ~19.7 MB CJK
/// font collection asynchronously on a background thread so cold startup never blocks.
pub fn install_fonts(ctx: &egui::Context) {
    let segoe = SEGOE_BYTES
        .get_or_init(|| {
            read_first_font(&[
                r"C:\Windows\Fonts\SegUIVar.ttf",
                r"C:\Windows\Fonts\segoeui.ttf",
            ])
        })
        .as_ref();
    let fluent = FLUENT_BYTES
        .get_or_init(|| {
            read_first_font(&[
                r"C:\Windows\Fonts\SegoeIcons.ttf",
                r"C:\Windows\Fonts\segmdl2.ttf",
            ])
        })
        .as_ref();

    let cached_cjk = CJK_BYTES.get().and_then(|opt| opt.as_ref());
    ctx.set_fonts(build_font_definitions(segoe, fluent, cached_cjk));

    if CJK_BYTES.get().is_none()
        && CJK_LOADER_STARTED
            .compare_exchange(false, true, Ordering::AcqRel, Ordering::Acquire)
            .is_ok()
    {
        let ctx_clone = ctx.clone();
        let _ = std::thread::Builder::new()
            .name("aemeath-cjk-font-loader".to_owned())
            .spawn(move || {
                let loaded = read_first_font(&[
                    r"C:\Windows\Fonts\msyh.ttc",
                    r"C:\Windows\Fonts\msyh.ttf",
                    r"C:\Windows\Fonts\simhei.ttf",
                ]);
                let _ = CJK_BYTES.set(loaded);
                if let Some(Some(cjk_arc)) = CJK_BYTES.get() {
                    let segoe_ref = SEGOE_BYTES.get().and_then(|o| o.as_ref());
                    let fluent_ref = FLUENT_BYTES.get().and_then(|o| o.as_ref());
                    ctx_clone.set_fonts(build_font_definitions(
                        segoe_ref,
                        fluent_ref,
                        Some(cjk_arc),
                    ));
                    ctx_clone.request_repaint();
                }
            });
    }
}

/// Renders a Fluent vector glyph when `SegoeIcons.ttf`/`segmdl2.ttf` is loaded,
/// or a crisp Unicode/ASCII fallback otherwise (zero tofu boxes on headless systems).
pub fn icon_text(glyph: &str, fallback: &str, size: f32, color: Color32) -> RichText {
    if HAS_FLUENT_ICONS.load(Ordering::Relaxed) {
        RichText::new(glyph)
            .family(FontFamily::Name("fluent".into()))
            .size(size)
            .color(color)
    } else {
        RichText::new(fallback).size(size).color(color)
    }
}

pub fn card_frame(p: &ThemePalette) -> egui::Frame {
    egui::Frame::none()
        .fill(p.surface_card)
        .stroke(Stroke::new(1.0_f32, p.border_subtle))
        .rounding(Rounding::same(12.0))
        .inner_margin(Margin::same(14.0))
}

pub fn accent_card_frame(p: &ThemePalette, accent_border: Color32) -> egui::Frame {
    egui::Frame::none()
        .fill(p.surface_card)
        .stroke(Stroke::new(1.0_f32, accent_border))
        .rounding(Rounding::same(12.0))
        .inner_margin(Margin::same(14.0))
}

pub fn empty_state_frame(p: &ThemePalette) -> egui::Frame {
    egui::Frame::none()
        .fill(p.surface_elevated)
        .stroke(Stroke::new(1.0_f32, p.border_subtle))
        .rounding(Rounding::same(8.0))
        .inner_margin(Margin::symmetric(12.0, 10.0))
}

pub fn banner_frame(bg: Color32, border: Color32) -> egui::Frame {
    egui::Frame::none()
        .fill(bg)
        .stroke(Stroke::new(1.0_f32, border))
        .rounding(Rounding::same(8.0))
        .inner_margin(Margin::symmetric(10.0, 6.0))
}

pub fn primary_button(label: impl Into<String>, p: &ThemePalette) -> egui::Button<'static> {
    egui::Button::new(
        RichText::new(label.into())
            .color(p.text_on_primary)
            .strong(),
    )
    .fill(p.accent_primary_fill)
    .stroke(Stroke::new(1.0_f32, p.accent_primary_fill))
    .rounding(Rounding::same(8.0))
}

pub fn danger_button(label: impl Into<String>, p: &ThemePalette) -> egui::Button<'static> {
    egui::Button::new(
        RichText::new(label.into())
            .color(p.accent_danger_text)
            .strong(),
    )
    .fill(p.pill_danger_bg)
    .stroke(Stroke::new(1.0_f32, p.accent_danger_text))
    .rounding(Rounding::same(8.0))
}

pub fn subtle_danger_button(label: impl Into<String>, p: &ThemePalette) -> egui::Button<'static> {
    egui::Button::new(RichText::new(label.into()).color(p.text_secondary))
        .fill(p.surface_elevated)
        .stroke(Stroke::new(1.0_f32, p.border_subtle))
        .rounding(Rounding::same(8.0))
}

pub fn pill_button(
    label: impl Into<String>,
    bg: Color32,
    fg: Color32,
    border: Color32,
) -> egui::Button<'static> {
    egui::Button::new(RichText::new(label.into()).size(11.5).color(fg).strong())
        .fill(bg)
        .stroke(Stroke::new(1.0_f32, border))
        .rounding(Rounding::same(12.0))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn assert_palette_wcag_aa(name: &str, p: ThemePalette) {
        let surfaces = p.all_surfaces();

        // 1. All primary, secondary, muted, and semantic text tokens MUST pass >= 4.5:1 across all 7 surfaces
        let text_tokens = [
            ("TextPrimary", p.text_primary),
            ("TextSecondary", p.text_secondary),
            ("TextMuted", p.text_muted),
            ("AccentCyanText", p.accent_cyan_text),
            ("AccentPinkText", p.accent_pink_text),
            ("AccentAmberText", p.accent_amber_text),
            ("AccentSuccessText", p.accent_success_text),
            ("AccentDangerText", p.accent_danger_text),
            ("AccentIncognitoText", p.accent_incognito_text),
        ];
        for (tname, fg) in text_tokens {
            for (sname, bg) in surfaces {
                let ratio = contrast_ratio(fg, bg);
                assert!(
                    ratio >= 4.5,
                    "{name}: {tname} on {sname} contrast {ratio:.2}:1 failed WCAG 2.2 AA (>= 4.5:1)"
                );
            }
        }

        // 2. Semantic text tokens on their paired Pill*Bg fills MUST pass >= 4.5:1
        let pill_pairs = [
            (
                "AccentCyanText/PillCyanBg",
                p.accent_cyan_text,
                p.pill_cyan_bg,
            ),
            (
                "AccentPinkText/PillPinkBg",
                p.accent_pink_text,
                p.pill_pink_bg,
            ),
            (
                "AccentAmberText/PillAmberBg",
                p.accent_amber_text,
                p.pill_amber_bg,
            ),
            (
                "AccentSuccessText/PillSuccessBg",
                p.accent_success_text,
                p.pill_success_bg,
            ),
            (
                "AccentDangerText/PillDangerBg",
                p.accent_danger_text,
                p.pill_danger_bg,
            ),
            (
                "AccentIncognitoText/PillIncognitoBg",
                p.accent_incognito_text,
                p.pill_incognito_bg,
            ),
        ];
        for (pair, fg, bg) in pill_pairs {
            let ratio = contrast_ratio(fg, bg);
            assert!(
                ratio >= 4.5,
                "{name}: {pair} contrast {ratio:.2}:1 failed WCAG 2.2 AA (>= 4.5:1)"
            );
        }

        // 3. Primary CTA ink on fill / hover / pressed MUST pass >= 4.5:1
        for (state, bg) in [
            ("AccentPrimaryFill", p.accent_primary_fill),
            ("AccentPrimaryHover", p.accent_primary_hover),
            ("AccentPrimaryPressed", p.accent_primary_pressed),
        ] {
            let ratio = contrast_ratio(p.text_on_primary, bg);
            assert!(
                ratio >= 4.5,
                "{name}: TextOnPrimary on {state} contrast {ratio:.2}:1 failed WCAG 2.2 AA (>= 4.5:1)"
            );
        }

        // 4. WCAG 1.4.11 non-text contrast (>= 3.0:1) for interactive borders, focus ring & scrollbar thumb
        for (tok, fg) in [
            ("BorderInteractive", p.border_interactive),
            ("BorderFocus", p.border_focus),
            ("ScrollThumb", p.scroll_thumb),
        ] {
            let ratio = contrast_ratio(fg, p.surface_card);
            assert!(
                ratio >= 3.0,
                "{name}: {tok} on SurfaceCard contrast {ratio:.2}:1 failed WCAG 1.4.11 (>= 3.0:1)"
            );
        }
    }

    #[test]
    fn theme_palettes_pass_wcag_aa() {
        assert_palette_wcag_aa("Starlight Night (Dark)", ThemePalette::dark());
        assert_palette_wcag_aa("Holo Daylight (Light)", ThemePalette::light());
    }

    #[test]
    fn apply_aemeath_theme_configures_visuals_and_min_text_size() {
        let ctx = egui::Context::default();
        for mode in [ThemeMode::Dark, ThemeMode::Light] {
            apply_aemeath_theme(&ctx, mode);
            let p = ThemePalette::for_mode(mode);
            let style = ctx.style();
            assert_eq!(style.visuals.dark_mode, matches!(mode, ThemeMode::Dark));
            assert_eq!(style.visuals.window_fill, p.surface_canvas);
            assert_eq!(style.visuals.panel_fill, p.surface_rail);
            assert_eq!(style.visuals.extreme_bg_color, p.surface_elevated);
            assert_eq!(style.visuals.faint_bg_color, p.surface_card);
            assert_eq!(style.visuals.selection.bg_fill, p.accent_primary_fill);
            for (ts, font_id) in &style.text_styles {
                assert!(
                    font_id.size >= 11.5,
                    "TextStyle {ts:?} has size {} < 11.5px CJK minimum!",
                    font_id.size
                );
            }
        }
    }

    #[test]
    fn theme_mode_resolve_respects_explicit_and_system_settings() {
        assert_eq!(ThemeMode::resolve("dark", None), ThemeMode::Dark);
        assert_eq!(ThemeMode::resolve("light", None), ThemeMode::Light);
        assert_eq!(
            ThemeMode::resolve("system", Some(egui::Theme::Light)),
            ThemeMode::Light
        );
        assert_eq!(
            ThemeMode::resolve("system", Some(egui::Theme::Dark)),
            ThemeMode::Dark
        );
        assert_eq!(ThemeMode::resolve("default", None), ThemeMode::Dark);
    }
}
