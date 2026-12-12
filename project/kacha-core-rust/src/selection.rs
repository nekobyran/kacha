//! Pixel-scan graphic-card selection.
//!
//! Ported from the legacy `ScreenshotCat/Services/SelectionDetectionService.cs`
//! (`DetectGraphicCard`). The click position is clamped into the image, then
//! each axis is scanned outwards until a pixel differs from the clicked color
//! by more than [`GRAPHIC_CARD_COLOR_DISTANCE`]. A scan also stops at the
//! image margin or after [`GRAPHIC_CARD_MAX_SCAN_STEPS`] pixels, exactly like
//! the original implementation.

use image::{Rgba, RgbaImage};

use crate::{Point, Rect};

/// Maximum summed RGB channel difference treated as the same surface.
pub const GRAPHIC_CARD_COLOR_DISTANCE: u32 = 58;
/// Pixels a single scan may advance before it is capped.
pub const GRAPHIC_CARD_MAX_SCAN_STEPS: u32 = 1600;
/// Candidate rectangles narrower than this are rejected.
pub const GRAPHIC_CARD_MIN_WIDTH: u32 = 80;
/// Candidate rectangles shorter than this are rejected.
pub const GRAPHIC_CARD_MIN_HEIGHT: u32 = 60;

fn color_distance(a: Rgba<u8>, b: Rgba<u8>) -> u32 {
    a.0[..3]
        .iter()
        .zip(&b.0[..3])
        .map(|(a, b)| a.abs_diff(*b) as u32)
        .sum()
}

fn scan(image: &RgbaImage, x: i32, y: i32, dx: i32, dy: i32, base: Rgba<u8>) -> i32 {
    let width = image.width() as i32;
    let height = image.height() as i32;
    let (mut current_x, mut current_y) = (x, y);
    let mut steps = 0;
    while current_x > 1
        && current_y > 1
        && current_x < width - 2
        && current_y < height - 2
        && steps < GRAPHIC_CARD_MAX_SCAN_STEPS
    {
        let color = *image.get_pixel(current_x as u32, current_y as u32);
        if color_distance(color, base) > GRAPHIC_CARD_COLOR_DISTANCE {
            break;
        }

        current_x += dx;
        current_y += dy;
        steps += 1;
    }

    if dx != 0 {
        current_x
    } else {
        current_y
    }
}

/// Detect the card-like region around a point in image pixel coordinates.
///
/// `point` is in the captured image's coordinate space (not screen space).
/// Coordinates are rounded to the nearest pixel before being clamped to the
/// image; non-finite coordinates and captures smaller than three pixels yield
/// `None`. The returned rectangle uses a top-left origin and image pixel units;
/// its right and bottom edges follow the legacy scan semantics, so the first
/// differing pixel is excluded from the rectangle.
pub fn detect_graphic_card(image: &RgbaImage, point: Point) -> Option<Rect> {
    let width = image.width() as i32;
    let height = image.height() as i32;
    if width < 3 || height < 3 || !point.x.is_finite() || !point.y.is_finite() {
        return None;
    }

    let x = (point.x.round() as i32).clamp(0, width - 1);
    let y = (point.y.round() as i32).clamp(0, height - 1);
    let base = *image.get_pixel(x as u32, y as u32);
    let left = scan(image, x, y, -1, 0, base);
    let right = scan(image, x, y, 1, 0, base);
    let top = scan(image, x, y, 0, -1, base);
    let bottom = scan(image, x, y, 0, 1, base);

    let candidate_width = right - left;
    let candidate_height = bottom - top;
    if candidate_width < GRAPHIC_CARD_MIN_WIDTH as i32
        || candidate_height < GRAPHIC_CARD_MIN_HEIGHT as i32
        || candidate_width as f32 > width as f32 * 0.95
        || candidate_height as f32 > height as f32 * 0.95
    {
        return None;
    }

    Some(Rect::new(
        left as f32,
        top as f32,
        candidate_width as f32,
        candidate_height as f32,
    ))
}

#[cfg(test)]
mod tests {
    use super::*;

    const WHITE: Rgba<u8> = Rgba([255, 255, 255, 255]);
    const BLACK: Rgba<u8> = Rgba([0, 0, 0, 255]);

    #[test]
    fn detects_card_inside_uniform_region_and_excludes_first_different_pixel() {
        let mut image = RgbaImage::from_pixel(400, 300, WHITE);
        for y in 80..220 {
            for x in 100..300 {
                image.put_pixel(x, y, BLACK);
            }
        }

        assert_eq!(
            detect_graphic_card(&image, Point::new(200.0, 150.0)),
            Some(Rect::new(99.0, 79.0, 201.0, 141.0))
        );
    }

    #[test]
    fn color_distance_threshold_accepts_exactly_58_and_stops_above_it() {
        const BASE: Rgba<u8> = Rgba([100, 100, 100, 255]);
        const AT_LIMIT: Rgba<u8> = Rgba([120, 119, 119, 255]);
        const OVER_LIMIT: Rgba<u8> = Rgba([120, 120, 120, 255]);
        let mut image = RgbaImage::from_pixel(400, 300, BASE);

        for y in 80..220 {
            image.put_pixel(99, y, AT_LIMIT);
            image.put_pixel(98, y, OVER_LIMIT);
            image.put_pixel(300, y, AT_LIMIT);
            image.put_pixel(301, y, OVER_LIMIT);
        }
        for x in 100..300 {
            image.put_pixel(x, 79, AT_LIMIT);
            image.put_pixel(x, 78, OVER_LIMIT);
            image.put_pixel(x, 220, AT_LIMIT);
            image.put_pixel(x, 221, OVER_LIMIT);
        }

        assert_eq!(
            detect_graphic_card(&image, Point::new(200.0, 150.0)),
            Some(Rect::new(98.0, 78.0, 203.0, 143.0))
        );
    }

    #[test]
    fn rejects_uniform_capture_covering_almost_the_whole_image() {
        let image = RgbaImage::from_pixel(400, 300, WHITE);
        assert_eq!(detect_graphic_card(&image, Point::new(200.0, 150.0)), None);
    }

    #[test]
    fn rejects_small_region_and_points_clamped_to_the_image_margin() {
        let mut image = RgbaImage::from_pixel(400, 300, WHITE);
        for y in 130..170 {
            for x in 180..220 {
                image.put_pixel(x, y, BLACK);
            }
        }

        assert_eq!(detect_graphic_card(&image, Point::new(200.0, 150.0)), None);
        assert_eq!(detect_graphic_card(&image, Point::new(-50.0, -50.0)), None);
        assert_eq!(detect_graphic_card(&image, Point::new(500.0, 500.0)), None);
    }
}
