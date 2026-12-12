mod geometry;
mod model;
mod render;
mod selection;

pub use geometry::{scale_point, scale_rect, Point, Rect, Size};
pub use model::{
    compose_marker_notes, compose_session_summary, Annotation, AnnotationKind, MarkerNote,
    SessionComment,
};
pub use render::{
    render_screenshot, render_session_comment, save_session, SaveSessionError, SessionOutput,
};
pub use selection::{
    detect_graphic_card, GRAPHIC_CARD_COLOR_DISTANCE, GRAPHIC_CARD_MAX_SCAN_STEPS,
    GRAPHIC_CARD_MIN_HEIGHT, GRAPHIC_CARD_MIN_WIDTH,
};

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn scales_each_axis_and_preserves_negative_monitor_coordinates() {
        let p = scale_point(
            Point::new(50.0, 25.0),
            Size::new(100.0, 50.0),
            Size::new(200.0, 150.0),
        );
        assert_eq!(p, Point::new(100.0, 75.0));
        let bounds = Rect::from_points(Point::new(-90.0, 20.0), Point::new(-10.0, 80.0));
        assert_eq!(
            bounds.intersection(Rect::new(-50.0, 0.0, 100.0, 60.0)),
            Some(Rect::new(-50.0, 20.0, 40.0, 40.0))
        );
    }

    #[test]
    fn marker_notes_keep_number_order_and_trim_text() {
        let notes = vec![
            MarkerNote {
                index: 2,
                position: Point::new(0.0, 0.0),
                text: "  first  ".into(),
            },
            MarkerNote {
                index: 5,
                position: Point::new(0.0, 0.0),
                text: "second".into(),
            },
        ];
        assert_eq!(compose_marker_notes(&notes), "2. first\n5. second");
    }

    #[test]
    fn session_summary_preserves_paths_and_numbered_comments() {
        let comments = vec![SessionComment {
            index: 3,
            text: "  内容  ".into(),
            anchor: Point::default(),
            selection: Rect::default(),
        }];
        let summary =
            compose_session_summary(&[std::path::PathBuf::from("annotation-03.png")], &comments);
        assert_eq!(
            summary,
            "图片路径：\n1：annotation-03.png\n\n批注内容：\n3：内容"
        );
    }

    #[test]
    #[cfg(target_os = "windows")]
    fn crops_negative_monitor_coordinates_and_draws_marker() {
        let bytes = std::fs::read("C:/Windows/Fonts/segoeuib.ttf").unwrap();
        let font = ab_glyph::FontRef::try_from_slice(&bytes).unwrap();
        let source = image::RgbaImage::from_pixel(100, 80, image::Rgba([255, 255, 255, 255]));
        let result = render_screenshot(
            &source,
            Point::new(-100.0, 0.0),
            Rect::new(-80.0, 10.0, 40.0, 30.0),
            &[Annotation {
                kind: AnnotationKind::Marker,
                start: Point::new(-75.0, 15.0),
                end: Point::new(-55.0, 30.0),
                color_argb: 0xff168bfa,
            }],
            &[],
            &font,
        );
        assert_eq!(result.dimensions(), (40, 30));
        assert_ne!(result.get_pixel(10, 10), &image::Rgba([255, 255, 255, 255]));
    }
}
