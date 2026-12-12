use crate::{Point, Rect};
use std::path::PathBuf;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum AnnotationKind {
    Arrow,
    Marker,
}

/// Start and end are physical screen coordinates. Color is 0xAARRGGBB.
#[derive(Clone, Debug, PartialEq)]
pub struct Annotation {
    pub kind: AnnotationKind,
    pub start: Point,
    pub end: Point,
    pub color_argb: u32,
}

#[derive(Clone, Debug, PartialEq)]
pub struct MarkerNote {
    pub index: u32,
    pub position: Point,
    pub text: String,
}

/// Anchor and selection are coordinates in the snapshot image.
#[derive(Clone, Debug, PartialEq)]
pub struct SessionComment {
    pub index: u32,
    pub text: String,
    pub anchor: Point,
    pub selection: Rect,
}

pub fn compose_marker_notes(notes: &[MarkerNote]) -> String {
    notes
        .iter()
        .map(|note| format!("{}. {}", note.index, note.text.trim()))
        .collect::<Vec<_>>()
        .join("\n")
}

pub fn compose_session_summary(paths: &[PathBuf], comments: &[SessionComment]) -> String {
    let mut text = String::from("图片路径：\n");
    for (i, path) in paths.iter().enumerate() {
        text.push_str(&format!("{}：{}\n", i + 1, path.display()));
    }
    text.push_str("\n批注内容：\n");
    for comment in comments {
        text.push_str(&format!("{}：{}\n", comment.index, comment.text.trim()));
    }
    text.trim_end().to_owned()
}
