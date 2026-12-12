mod inspect;
use ab_glyph::FontRef;
use kacha_core::{
    detect_graphic_card, render_screenshot, render_session_comment, Annotation, AnnotationKind,
    MarkerNote, Point, Rect, SessionComment,
};
use serde::Deserialize;
use std::{
    error::Error,
    ffi::{c_char, CStr, CString},
    fs,
    path::PathBuf,
};

#[derive(Deserialize)]
struct Job {
    source: PathBuf,
    output: Option<PathBuf>,
    font: Option<PathBuf>,
    point: [f32; 2],
    rect: Option<[f32; 4]>,
    index: Option<u32>,
    shapes: Vec<(bool, f32, f32, f32, f32, i32)>,
    notes: Vec<(u32, f32, f32)>,
}

fn run(data: &[u8]) -> Result<String, Box<dyn Error>> {
    let job: Job = serde_json::from_slice(data)?;
    let image = image::open(job.source)?.into_rgba8();
    let point = Point::new(job.point[0], job.point[1]);
    let Some(output) = job.output else {
        return Ok(match detect_graphic_card(&image, point) {
            Some(r) => format!(
                "{},{},{},{}",
                r.x as i32, r.y as i32, r.width as i32, r.height as i32
            ),
            None => String::new(),
        });
    };
    let bytes = fs::read(job.font.ok_or("missing label font")?)?;
    let font = FontRef::try_from_slice(&bytes)?;
    let [x, y, w, h] = job.rect.ok_or("missing selection")?;
    let selection = Rect::new(x, y, w, h);
    let result = if let Some(index) = job.index {
        let comment = SessionComment {
            index,
            text: String::new(),
            anchor: point,
            selection,
        };
        render_session_comment(&image, &comment, &font)
    } else {
        let shapes = job
            .shapes
            .into_iter()
            .map(|(arrow, x, y, x2, y2, color)| Annotation {
                kind: if arrow {
                    AnnotationKind::Arrow
                } else {
                    AnnotationKind::Marker
                },
                start: Point::new(x, y),
                end: Point::new(x2, y2),
                color_argb: color as u32,
            })
            .collect::<Vec<_>>();
        let notes = job
            .notes
            .into_iter()
            .map(|(index, x, y)| MarkerNote {
                index,
                position: Point::new(x, y),
                text: String::new(),
            })
            .collect::<Vec<_>>();
        render_screenshot(&image, point, selection, &shapes, &notes, &font)
    };
    result.save(output)?;
    Ok(String::new())
}

/// # Safety
/// The caller supplies a NUL-terminated UTF-8 job and releases the result once via kacha_free.
#[no_mangle]
pub unsafe extern "C" fn kacha_render(data: *const c_char) -> *mut c_char {
    let message = match std::panic::catch_unwind(|| run(CStr::from_ptr(data).to_bytes())) {
        Ok(Ok(text)) => text,
        Ok(Err(err)) => format!("!{err}"),
        Err(_) => "!Rust 图像处理异常".to_owned(),
    };
    CString::new(message.replace('\0', " ")).unwrap().into_raw()
}

/// # Safety
/// The argument must be an outstanding result of kacha_render.
#[no_mangle]
pub unsafe extern "C" fn kacha_free(result: *mut c_char) {
    drop(CString::from_raw(result));
}
