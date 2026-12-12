//! macOS Accessibility capture through AXUIElement.
//!
//! Reading another application's tree requires the Accessibility permission
//! (System Settings → Privacy & Security → Accessibility). Browsers expose web
//! content only once their own native accessibility support is active.

use crate::tree::{build_tree, physical_rect};
use crate::worker::Worker;
use crate::{CaptureError, Node, Snapshot, MAX_NODES};
use accessibility::{AXAttribute, AXUIElement, AXUIElementAttributes};
use accessibility_sys::{
    kAXValueTypeCGPoint, kAXValueTypeCGSize, AXIsProcessTrusted, AXValueGetValue,
};
use core_foundation::base::{CFType, TCFType};
use core_foundation::boolean::CFBoolean;
use core_foundation::number::CFNumber;
use core_foundation::string::CFString;
use core_graphics::display::CGDisplay;
use core_graphics::geometry::{CGPoint, CGSize};
use std::{ffi::c_void, time::Duration};

const SECURE_TEXT_SUBROLE: &str = "AXSecureTextField";

#[derive(Clone, Copy)]
enum Target {
    Application(i32),
    Focused,
}

/// Reuse one inspector for the application lifetime.
pub struct Inspector {
    worker: Worker<Target>,
}

impl Default for Inspector {
    fn default() -> Self {
        Self::new()
    }
}

impl Inspector {
    pub fn new() -> Self {
        Self {
            worker: Worker::spawn(|| capture),
        }
    }

    /// Capture the focused window of `pid` (falling back to its main window).
    pub fn capture_window(&self, pid: i32, timeout: Duration) -> Result<Snapshot, CaptureError> {
        self.worker.request(Target::Application(pid), timeout)
    }

    /// Capture the focused window of the frontmost application.
    pub fn capture_focused_window(&self, timeout: Duration) -> Result<Snapshot, CaptureError> {
        self.worker.request(Target::Focused, timeout)
    }
}

fn capture(target: Target) -> Result<Snapshot, CaptureError> {
    if !unsafe { AXIsProcessTrusted() } {
        return Err(CaptureError::PermissionDenied);
    }
    let application = match target {
        Target::Application(pid) => AXUIElement::application(pid),
        Target::Focused => focused_application()?,
    };
    let window = window_of(&application)?;
    let display = display_for(&window);
    Ok(build_tree(
        window,
        MAX_NODES,
        |element| read_node(element, display),
        children,
    ))
}

fn focused_application() -> Result<AXUIElement, CaptureError> {
    let system = AXUIElement::system_wide();
    let value: CFType = system
        .attribute(&AXAttribute::new(&CFString::new("AXFocusedApplication")))
        .map_err(|_| CaptureError::NotFound)?;
    value
        .downcast::<AXUIElement>()
        .ok_or(CaptureError::NotFound)
}

fn window_of(application: &AXUIElement) -> Result<AXUIElement, CaptureError> {
    if let Ok(window) = application.focused_window() {
        return Ok(window);
    }
    if let Ok(window) = application.main_window() {
        return Ok(window);
    }
    if let Ok(windows) = application.windows() {
        if let Some(window) = windows.get(0) {
            return Ok((*window).clone());
        }
    }
    Err(CaptureError::NotFound)
}

fn children(element: &AXUIElement) -> Vec<AXUIElement> {
    element
        .children()
        .map(|children| children.iter().map(|child| (*child).clone()).collect())
        .unwrap_or_default()
}

fn read_node(element: &AXUIElement, display: Display) -> Node {
    let bounds = point_bounds(element)
        .map(|rect| physical_rect(rect, display.origin, display.scale))
        .unwrap_or_default();
    let secure = element
        .subrole()
        .ok()
        .map(|subrole| subrole.to_string())
        .as_deref()
        == Some(SECURE_TEXT_SUBROLE);
    let value = if secure {
        None
    } else {
        element.value().ok().and_then(value_string)
    };
    Node {
        bounds,
        name: string(element.title()),
        role: string(element.role()),
        localized_role: string(element.role_description()),
        value,
        automation_id: string(element.identifier()),
        help_text: string(element.help()),
        is_enabled: element.enabled().ok().map(bool::from),
        ..Default::default()
    }
}

fn string(value: Result<CFString, accessibility::Error>) -> Option<String> {
    let value = value.ok()?.to_string();
    (!value.is_empty()).then_some(value)
}

fn value_string(value: CFType) -> Option<String> {
    if let Some(text) = value.downcast::<CFString>() {
        let text = text.to_string();
        return (!text.is_empty()).then_some(text);
    }
    if let Some(number) = value.downcast::<CFNumber>() {
        if let Some(number) = number.to_f64() {
            return Some(if number.fract() == 0.0 {
                format!("{}", number as i64)
            } else {
                number.to_string()
            });
        }
    }
    if let Some(boolean) = value.downcast::<CFBoolean>() {
        return Some(bool::from(boolean).to_string());
    }
    None
}

fn point_bounds(element: &AXUIElement) -> Option<(f64, f64, f64, f64)> {
    let position = point_attribute(element, "AXPosition")?;
    let size = size_attribute(element, "AXSize")?;
    Some((
        position.x,
        position.y,
        position.x + size.width,
        position.y + size.height,
    ))
}

fn point_attribute(element: &AXUIElement, name: &str) -> Option<CGPoint> {
    let value: CFType = element
        .attribute(&AXAttribute::new(&CFString::new(name)))
        .ok()?;
    let mut point = CGPoint { x: 0.0, y: 0.0 };
    let ok = unsafe {
        AXValueGetValue(
            (value.as_CFTypeRef() as *mut c_void).cast(),
            kAXValueTypeCGPoint,
            (&mut point as *mut CGPoint).cast(),
        )
    };
    ok.then_some(point)
}

fn size_attribute(element: &AXUIElement, name: &str) -> Option<CGSize> {
    let value: CFType = element
        .attribute(&AXAttribute::new(&CFString::new(name)))
        .ok()?;
    let mut size = CGSize {
        width: 0.0,
        height: 0.0,
    };
    let ok = unsafe {
        AXValueGetValue(
            (value.as_CFTypeRef() as *mut c_void).cast(),
            kAXValueTypeCGSize,
            (&mut size as *mut CGSize).cast(),
        )
    };
    ok.then_some(size)
}

/// One display's logical point origin and physical-pixel scale.
#[derive(Clone, Copy, Default)]
struct Display {
    origin: (f64, f64),
    scale: (f64, f64),
    bounds: (f64, f64, f64, f64),
}

fn display_for(window: &AXUIElement) -> Display {
    let displays = active_displays();
    let Some(window_bounds) = point_bounds(window) else {
        return displays.first().copied().unwrap_or_default();
    };
    displays
        .into_iter()
        .max_by(|a, b| {
            overlap(a.bounds, window_bounds).total_cmp(&overlap(b.bounds, window_bounds))
        })
        .unwrap_or_default()
}

fn active_displays() -> Vec<Display> {
    let ids = CGDisplay::active_displays().unwrap_or_default();
    let displays: Vec<_> = ids
        .into_iter()
        .filter_map(|id| display_of(CGDisplay::new(id)))
        .collect();
    if displays.is_empty() {
        return display_of(CGDisplay::main()).into_iter().collect();
    }
    displays
}

fn display_of(display: CGDisplay) -> Option<Display> {
    let bounds = display.bounds();
    let width = bounds.size.width;
    let height = bounds.size.height;
    if width <= 0.0 || height <= 0.0 {
        return None;
    }
    Some(Display {
        origin: (bounds.origin.x, bounds.origin.y),
        scale: (
            display.pixels_wide() as f64 / width,
            display.pixels_high() as f64 / height,
        ),
        bounds: (
            bounds.origin.x,
            bounds.origin.y,
            bounds.origin.x + width,
            bounds.origin.y + height,
        ),
    })
}

fn overlap(a: (f64, f64, f64, f64), b: (f64, f64, f64, f64)) -> f64 {
    let width = a.2.min(b.2) - a.0.max(b.0);
    let height = a.3.min(b.3) - a.1.max(b.1);
    (width.max(0.0) * height.max(0.0)).max(0.0)
}
