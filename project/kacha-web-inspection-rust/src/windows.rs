use crate::worker::Worker;
use crate::{CaptureError, Node, Rect, Snapshot};
use std::{collections::VecDeque, time::Duration};
use uiautomation::{
    patterns::UIValuePattern,
    types::{Handle, UIProperty},
    UIAutomation, UIElement,
};

const MAX_NODES: usize = 20_000;
type Response = Result<Snapshot, String>;

/// Reuse one inspector for the application lifetime. A timed-out provider call
/// stays on its isolated worker; no new requests start until it returns.
pub struct Inspector {
    worker: Worker<isize>,
}
impl Default for Inspector {
    fn default() -> Self {
        Self::new()
    }
}
impl Inspector {
    pub fn new() -> Self {
        Self {
            worker: Worker::spawn(|| {
                let automation = UIAutomation::new().map_err(|e| e.to_string());
                move |hwnd| match &automation {
                    Ok(automation) => capture(automation, hwnd).map_err(CaptureError::Provider),
                    Err(error) => Err(CaptureError::Provider(error.clone())),
                }
            }),
        }
    }

    /// Bounded wait; call before the overlay appears. `Busy` means an earlier
    /// provider call has not returned. A timeout does not cancel that call.
    pub fn capture_window(&self, hwnd: isize, timeout: Duration) -> Result<Snapshot, CaptureError> {
        self.worker.request(hwnd, timeout)
    }
}

fn capture(automation: &UIAutomation, hwnd: isize) -> Response {
    let root = automation
        .element_from_handle(Handle::from(hwnd))
        .map_err(|e| e.to_string())?;
    let walker = automation
        .get_raw_view_walker()
        .map_err(|e| e.to_string())?;
    let mut pending = VecDeque::from([(root, None, 0)]);
    let mut snapshot = Snapshot::default();
    while let Some((element, parent, depth)) = pending.pop_front() {
        let index = snapshot.nodes.len();
        snapshot.nodes.push(read_node(&element, parent, depth));
        if let Ok(mut child) = walker.get_first_child(&element) {
            loop {
                if snapshot.nodes.len() + pending.len() >= MAX_NODES {
                    snapshot.truncated = true;
                    break;
                }
                pending.push_back((child.clone(), Some(index), depth + 1));
                match walker.get_next_sibling(&child) {
                    Ok(next) => child = next,
                    Err(_) => break,
                }
            }
        }
    }
    Ok(snapshot)
}
fn nonempty(value: Result<String, uiautomation::Error>) -> Option<String> {
    value.ok().filter(|s| !s.is_empty())
}

fn property(element: &UIElement, id: UIProperty) -> Option<String> {
    element
        .get_property_value(id)
        .ok()
        .and_then(|v| v.get_string().ok())
        .filter(|s| !s.is_empty())
}

fn read_node(element: &UIElement, parent: Option<usize>, depth: usize) -> Node {
    let bounds = element
        .get_bounding_rectangle()
        .map(|r| Rect {
            left: r.get_left(),
            top: r.get_top(),
            right: r.get_right(),
            bottom: r.get_bottom(),
        })
        .unwrap_or_default();
    let value = if element.is_password().ok() == Some(false) {
        element
            .get_pattern::<UIValuePattern>()
            .ok()
            .and_then(|p| nonempty(p.get_value()))
    } else {
        None
    };
    Node {
        parent,
        depth,
        bounds,
        name: nonempty(element.get_name()),
        role: element.get_control_type().ok().map(|v| format!("{v:?}")),
        localized_role: nonempty(element.get_localized_control_type()),
        value,
        automation_id: nonempty(element.get_automation_id()),
        class_name: nonempty(element.get_classname()),
        framework_id: nonempty(element.get_framework_id()),
        help_text: nonempty(element.get_help_text()),
        aria_role: property(element, UIProperty::AriaRole),
        aria_properties: property(element, UIProperty::AriaProperties),
        runtime_id: element.get_runtime_id().ok(),
        is_offscreen: element.is_offscreen().ok(),
        is_enabled: element.is_enabled().ok(),
    }
}
