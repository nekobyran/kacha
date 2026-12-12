//! Snapshot-based native accessibility inspection.
//!
//! The same [`Snapshot`] / [`Node`] shape is produced by Windows UI Automation,
//! Linux AT-SPI2 and macOS Accessibility. Only information the platform provider
//! actually exposes is read; no DOM, CSS or screenshot analysis is inferred.

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Rect {
    pub left: i32,
    pub top: i32,
    pub right: i32,
    pub bottom: i32,
}

impl Rect {
    pub fn contains(&self, x: i32, y: i32) -> bool {
        x >= self.left && x < self.right && y >= self.top && y < self.bottom
    }
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct Node {
    pub parent: Option<usize>,
    pub depth: usize,
    pub bounds: Rect,
    pub name: Option<String>,
    pub role: Option<String>,
    pub localized_role: Option<String>,
    pub value: Option<String>,
    pub automation_id: Option<String>,
    pub class_name: Option<String>,
    pub framework_id: Option<String>,
    pub help_text: Option<String>,
    pub aria_role: Option<String>,
    pub aria_properties: Option<String>,
    pub runtime_id: Option<Vec<i32>>,
    pub is_offscreen: Option<bool>,
    pub is_enabled: Option<bool>,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct Snapshot {
    pub nodes: Vec<Node>,
    /// The provider tree exceeded the snapshot node limit.
    pub truncated: bool,
}

impl Snapshot {
    /// Select the deepest visible rectangle at physical screen coordinates.
    ///
    /// When the deepest node is static text and an ancestor is a link, button or
    /// another actionable control, that ancestor is returned so a point on link
    /// text selects the control. Plain text without such an ancestor is returned
    /// unchanged. Equal-depth overlaps select the smallest rectangle; providers
    /// do not expose z-order.
    pub fn hit_test(&self, x: i32, y: i32) -> Option<&Node> {
        let node = self
            .nodes
            .iter()
            .filter(|n| n.is_offscreen != Some(true) && n.bounds.contains(x, y))
            .max_by_key(|n| {
                let width = i64::from(n.bounds.right) - i64::from(n.bounds.left);
                let height = i64::from(n.bounds.bottom) - i64::from(n.bounds.top);
                (n.depth, -(width * height))
            })?;
        Some(self.actionable_ancestor_of_text(node).unwrap_or(node))
    }

    /// Nearest actionable ancestor when `node` only represents static text.
    fn actionable_ancestor_of_text<'a>(&'a self, node: &'a Node) -> Option<&'a Node> {
        if !is_static_text(node.role.as_deref()) {
            return None;
        }
        let mut current = node;
        loop {
            let parent = self.nodes.get(current.parent?)?;
            if parent.depth >= current.depth {
                return None;
            }
            if parent.is_offscreen != Some(true) && is_actionable(parent.role.as_deref()) {
                return Some(parent);
            }
            current = parent;
        }
    }
}

/// Roles that only paint text, across UIA control types, AT-SPI role names and AX roles.
const STATIC_TEXT_ROLES: &[&str] = &[
    "text",
    "label",
    "static",
    "static text",
    "axstatictext",
    "text leaf",
    "paragraph",
    "heading",
    "caption",
];

/// Roles that receive the click when their text is hit.
const ACTIONABLE_ROLES: &[&str] = &[
    "hyperlink",
    "link",
    "axlink",
    "button",
    "push button",
    "axbutton",
    "toggle button",
    "split button",
    "menu item",
    "axmenuitem",
    "menu button",
    "axmenubutton",
    "pop up button",
    "axpopupbutton",
    "check box",
    "axcheckbox",
    "radio button",
    "axradiobutton",
    "page tab",
    "tab item",
];

fn is_static_text(role: Option<&str>) -> bool {
    role.is_some_and(|role| roles_match(role, STATIC_TEXT_ROLES))
}

fn is_actionable(role: Option<&str>) -> bool {
    role.is_some_and(|role| roles_match(role, ACTIONABLE_ROLES))
}

fn roles_match(role: &str, expected: &[&str]) -> bool {
    expected.iter().any(|candidate| role_eq(role, candidate))
}

/// Case-insensitive comparison that ignores spaces, `-` and `_`, so `push button`,
/// `PushButton` and `push_button` are equivalent.
fn role_eq(left: &str, right: &str) -> bool {
    let mut left = left
        .chars()
        .filter(|c| !c.is_whitespace() && *c != '-' && *c != '_');
    let mut right = right
        .chars()
        .filter(|c| !c.is_whitespace() && *c != '-' && *c != '_');
    loop {
        match (left.next(), right.next()) {
            (None, None) => return true,
            (Some(a), Some(b)) if a.eq_ignore_ascii_case(&b) => {}
            _ => return false,
        }
    }
}

#[derive(Debug, PartialEq, Eq)]
pub enum CaptureError {
    Busy,
    Timeout,
    WorkerStopped,
    /// No window matched the requested target.
    NotFound,
    /// The process is not authorized to read accessibility data (macOS).
    PermissionDenied,
    Provider(String),
}

impl std::fmt::Display for CaptureError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::Busy => write!(f, "accessibility worker is busy"),
            Self::Timeout => write!(f, "accessibility capture timed out"),
            Self::WorkerStopped => write!(f, "accessibility worker stopped"),
            Self::NotFound => write!(f, "target window not found"),
            Self::PermissionDenied => write!(f, "accessibility permission was denied"),
            Self::Provider(error) => write!(f, "accessibility provider: {error}"),
        }
    }
}

impl std::error::Error for CaptureError {}

mod worker;

#[cfg(any(test, target_os = "linux", target_os = "macos"))]
mod tree;

#[cfg(any(target_os = "linux", target_os = "macos"))]
pub(crate) const MAX_NODES: usize = 20_000;

#[cfg(windows)]
mod windows;
#[cfg(windows)]
pub use windows::Inspector;

#[cfg(target_os = "linux")]
mod linux;
#[cfg(target_os = "linux")]
pub use linux::{Inspector, WindowQuery};

#[cfg(target_os = "macos")]
mod macos;
#[cfg(target_os = "macos")]
pub use macos::Inspector;

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_snapshot_hit_returns_deepest_matching_node() {
        let snapshot = Snapshot {
            nodes: vec![
                Node {
                    bounds: Rect {
                        left: 0,
                        top: 0,
                        right: 200,
                        bottom: 200,
                    },
                    depth: 0,
                    ..Default::default()
                },
                Node {
                    bounds: Rect {
                        left: 20,
                        top: 20,
                        right: 100,
                        bottom: 100,
                    },
                    depth: 1,
                    ..Default::default()
                },
                Node {
                    bounds: Rect {
                        left: 30,
                        top: 30,
                        right: 50,
                        bottom: 50,
                    },
                    depth: 2,
                    ..Default::default()
                },
            ],
            ..Default::default()
        };
        assert_eq!(snapshot.hit_test(35, 35).map(|n| n.depth), Some(2));
        assert_eq!(snapshot.hit_test(20, 20).map(|n| n.depth), Some(1));
        assert!(snapshot.hit_test(200, 200).is_none());
    }

    fn chain(roles: &[&str]) -> Snapshot {
        let bounds = Rect {
            left: 0,
            top: 0,
            right: 200,
            bottom: 200,
        };
        Snapshot {
            nodes: roles
                .iter()
                .enumerate()
                .map(|(index, role)| Node {
                    parent: index.checked_sub(1),
                    depth: index,
                    bounds,
                    role: Some((*role).to_string()),
                    ..Default::default()
                })
                .collect(),
            truncated: false,
        }
    }

    fn hit_role(snapshot: &Snapshot) -> Option<&str> {
        snapshot.hit_test(50, 50).and_then(|n| n.role.as_deref())
    }

    #[test]
    fn test_hit_test_promotes_text_to_windows_hyperlink() {
        let snapshot = chain(&["Pane", "Hyperlink", "Text"]);
        assert_eq!(hit_role(&snapshot), Some("Hyperlink"));
    }

    #[test]
    fn test_hit_test_promotes_label_to_linux_button_across_container() {
        let snapshot = chain(&["frame", "toggle button", "panel", "label"]);
        assert_eq!(hit_role(&snapshot), Some("toggle button"));
    }

    #[test]
    fn test_hit_test_promotes_static_text_to_macos_link() {
        let snapshot = chain(&["AXGroup", "AXLink", "AXStaticText"]);
        assert_eq!(hit_role(&snapshot), Some("AXLink"));
    }

    #[test]
    fn test_hit_test_promotes_label_to_check_box() {
        let snapshot = chain(&["frame", "check box", "label"]);
        assert_eq!(hit_role(&snapshot), Some("check box"));
    }

    #[test]
    fn test_hit_test_keeps_plain_text_selectable() {
        let snapshot = chain(&["Pane", "Text"]);
        assert_eq!(hit_role(&snapshot), Some("Text"));
    }

    #[test]
    fn test_hit_test_keeps_non_text_child_of_link() {
        let snapshot = chain(&["AXLink", "AXImage"]);
        assert_eq!(hit_role(&snapshot), Some("AXImage"));
    }

    #[test]
    fn test_hit_test_does_not_promote_to_offscreen_control() {
        let mut snapshot = chain(&["Pane", "Hyperlink", "Text"]);
        snapshot.nodes[1].is_offscreen = Some(true);
        assert_eq!(hit_role(&snapshot), Some("Text"));
    }
}
