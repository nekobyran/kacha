use std::{
    fmt, fs, io,
    path::{Path, PathBuf},
};

use ab_glyph::FontRef;
use image::{imageops, Pixel, Rgba, RgbaImage};
use imageproc::{
    drawing::{
        draw_filled_circle_mut, draw_hollow_circle_mut, draw_line_segment_mut, draw_polygon_mut,
        draw_text_mut, text_size,
    },
    point::Point as PixelPoint,
};

use crate::{
    compose_session_summary, Annotation, AnnotationKind, MarkerNote, Point, Rect, SessionComment,
};

fn color(argb: u32) -> Rgba<u8> {
    Rgba([
        (argb >> 16) as u8,
        (argb >> 8) as u8,
        argb as u8,
        (argb >> 24) as u8,
    ])
}

fn line(image: &mut RgbaImage, start: Point, end: Point, width: i32, color: Rgba<u8>) {
    let dx = end.x - start.x;
    let dy = end.y - start.y;
    let length = dx.hypot(dy);
    if length == 0.0 {
        draw_filled_circle_mut(image, (start.x as i32, start.y as i32), width / 2, color);
        return;
    }
    for offset in -(width / 2)..=(width / 2) {
        let x = -dy / length * offset as f32;
        let y = dx / length * offset as f32;
        draw_line_segment_mut(
            image,
            (start.x + x, start.y + y),
            (end.x + x, end.y + y),
            color,
        );
    }
    draw_filled_circle_mut(image, (start.x as i32, start.y as i32), width / 2, color);
}

fn rectangle(image: &mut RgbaImage, rect: Rect, color: Rgba<u8>, fill_alpha: u8) {
    let x = rect.x.round() as i32;
    let y = rect.y.round() as i32;
    let w = rect.width.round().max(1.0) as u32;
    let h = rect.height.round().max(1.0) as u32;
    let mut fill = color;
    fill.0[3] = fill_alpha;
    for py in y.max(0)..(y + h as i32).min(image.height() as i32) {
        for px in x.max(0)..(x + w as i32).min(image.width() as i32) {
            image.get_pixel_mut(px as u32, py as u32).blend(&fill);
        }
    }
    let a = Point::new(rect.x, rect.y);
    let b = Point::new(rect.x + rect.width, rect.y);
    let c = Point::new(rect.x + rect.width, rect.y + rect.height);
    let d = Point::new(rect.x, rect.y + rect.height);
    for (from, to) in [(a, b), (b, c), (c, d), (d, a)] {
        line(image, from, to, 4, color);
    }
}

fn arrow(image: &mut RgbaImage, start: Point, end: Point, color: Rgba<u8>) {
    line(image, start, end, 5, color);
    let dx = end.x - start.x;
    let dy = end.y - start.y;
    let length = dx.hypot(dy);
    if length > 0.0 {
        let ux = dx / length;
        let uy = dy / length;
        let base = Point::new(end.x - ux * 25.0, end.y - uy * 25.0);
        let points = [
            PixelPoint::new(end.x as i32, end.y as i32),
            PixelPoint::new((base.x - uy * 15.0) as i32, (base.y + ux * 15.0) as i32),
            PixelPoint::new((base.x + uy * 15.0) as i32, (base.y - ux * 15.0) as i32),
        ];
        draw_polygon_mut(image, &points, color);
    }
}

fn badge(image: &mut RgbaImage, point: Point, index: u32, font: &FontRef<'_>, session: bool) {
    let blue = if session {
        Rgba([22, 139, 250, 255])
    } else {
        Rgba([24, 144, 255, 255])
    };
    let label = index.to_string();
    let scale = if session { 15.0 } else { 16.0 };
    let (tw, th) = text_size(scale, font, &label);
    let radius = if session {
        17
    } else {
        (tw.max(th).max(26) as i32 + 2) / 2
    };
    let (x, y) = if session {
        (
            (point.x as i32).clamp(radius, (image.width() as i32 - radius).max(radius)),
            (point.y as i32).clamp(radius, (image.height() as i32 - radius).max(radius)),
        )
    } else {
        (point.x as i32, point.y as i32)
    };
    if session {
        draw_filled_circle_mut(image, (x, y), radius, blue);
        draw_hollow_circle_mut(image, (x, y), radius - 1, Rgba([255, 255, 255, 255]));
        let points = [
            PixelPoint::new(x - 5, y + radius - 3),
            PixelPoint::new(x + 5, y + radius - 3),
            PixelPoint::new(x, y + radius + 7),
        ];
        draw_polygon_mut(image, &points, blue);
    } else {
        for py in (y - radius).max(0)..=(y + radius).min(image.height() as i32 - 1) {
            for px in (x - radius).max(0)..=(x + radius).min(image.width() as i32 - 1) {
                if (px - x).pow(2) + (py - y).pow(2) <= radius.pow(2) {
                    image
                        .get_pixel_mut(px as u32, py as u32)
                        .blend(&Rgba([255, 255, 255, 210]));
                }
            }
        }
        draw_hollow_circle_mut(image, (x, y), radius, blue);
        draw_hollow_circle_mut(image, (x, y), radius - 1, blue);
    }
    let ink = if session {
        Rgba([255, 255, 255, 255])
    } else {
        blue
    };
    draw_text_mut(
        image,
        ink,
        x - tw as i32 / 2,
        y - th as i32 / 2 - 2,
        scale,
        font,
        &label,
    );
}

/// Crop a monitor capture using physical screen coordinates and paint its annotations.
/// An empty intersection retains the original full-monitor fallback.
pub fn render_screenshot(
    source: &RgbaImage,
    monitor_origin: Point,
    selection: Rect,
    annotations: &[Annotation],
    notes: &[MarkerNote],
    font: &FontRef<'_>,
) -> RgbaImage {
    let local = Rect::new(
        selection.x - monitor_origin.x,
        selection.y - monitor_origin.y,
        selection.width,
        selection.height,
    );
    let bounds = Rect::new(0.0, 0.0, source.width() as f32, source.height() as f32);
    let crop = local.intersection(bounds).unwrap_or(bounds);
    let x = crop.x as u32;
    let y = crop.y as u32;
    let width = (crop.width as u32).min(source.width() - x);
    let height = (crop.height as u32).min(source.height() - y);
    let mut image = imageops::crop_imm(source, x, y, width, height).to_image();
    let origin = Point::new(monitor_origin.x + x as f32, monitor_origin.y + y as f32);
    for annotation in annotations {
        let start = Point::new(annotation.start.x - origin.x, annotation.start.y - origin.y);
        let end = Point::new(annotation.end.x - origin.x, annotation.end.y - origin.y);
        match annotation.kind {
            AnnotationKind::Arrow => arrow(&mut image, start, end, color(annotation.color_argb)),
            AnnotationKind::Marker => rectangle(
                &mut image,
                Rect::from_points(start, end),
                color(annotation.color_argb),
                52,
            ),
        }
    }
    for note in notes {
        badge(
            &mut image,
            Point::new(note.position.x - origin.x, note.position.y - origin.y),
            note.index,
            font,
            false,
        );
    }
    image
}

/// Render one comment on its original snapshot; each comment gets its own image.
pub fn render_session_comment(
    source: &RgbaImage,
    comment: &SessionComment,
    font: &FontRef<'_>,
) -> RgbaImage {
    let mut image = source.clone();
    let bounds = Rect::new(0.0, 0.0, source.width() as f32, source.height() as f32);
    if let Some(selection) = comment.selection.intersection(bounds) {
        rectangle(&mut image, selection, Rgba([22, 139, 250, 255]), 58);
    }
    badge(&mut image, comment.anchor, comment.index, font, true);
    image
}

#[derive(Debug)]
pub enum SaveSessionError {
    Empty,
    Io(io::Error),
    Image(image::ImageError),
}
impl fmt::Display for SaveSessionError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::Empty => write!(f, "请先添加至少一条批注。"),
            Self::Io(e) => e.fmt(f),
            Self::Image(e) => e.fmt(f),
        }
    }
}
impl std::error::Error for SaveSessionError {}
impl From<io::Error> for SaveSessionError {
    fn from(value: io::Error) -> Self {
        Self::Io(value)
    }
}
impl From<image::ImageError> for SaveSessionError {
    fn from(value: image::ImageError) -> Self {
        Self::Image(value)
    }
}

pub struct SessionOutput {
    pub image_paths: Vec<PathBuf>,
    pub summary: String,
    pub text_path: PathBuf,
}

/// Save a single session into a caller-created session directory.
pub fn save_session(
    source: &RgbaImage,
    comments: &[SessionComment],
    font: &FontRef<'_>,
    directory: &Path,
) -> Result<SessionOutput, SaveSessionError> {
    if comments.is_empty() {
        return Err(SaveSessionError::Empty);
    }
    fs::create_dir_all(directory)?;
    let mut image_paths = Vec::with_capacity(comments.len());
    for comment in comments {
        let path = directory.join(format!("annotation-{:02}.png", comment.index));
        render_session_comment(source, comment, font).save(&path)?;
        image_paths.push(path);
    }
    let summary = compose_session_summary(&image_paths, comments);
    let text_path = directory.join("annotations.txt");
    fs::write(&text_path, &summary)?;
    Ok(SessionOutput {
        image_paths,
        summary,
        text_path,
    })
}
