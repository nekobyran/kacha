//! WinUI component inspection bridge.
//!
//! The host adds `mod inspect;` to `lib.rs`. `kacha_inspect` accepts one UTF-8
//! JSON request and returns a JSON response. Release the response with the
//! existing `kacha_free` export. One accessibility inspector and its latest
//! snapshot are reused for the process lifetime.

use kacha_web_inspection::{CaptureError, Inspector, Node, Snapshot};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::{
    ffi::{c_char, CStr, CString},
    sync::{Mutex, OnceLock, TryLockError},
    time::Duration,
};

const DEFAULT_TIMEOUT_MS: u64 = 10_000;
const MAX_TIMEOUT_MS: u64 = 30_000;

struct InspectionState {
    inspector: Inspector,
    snapshot: Option<Snapshot>,
    target: Option<isize>,
}

fn state() -> &'static Mutex<InspectionState> {
    static STATE: OnceLock<Mutex<InspectionState>> = OnceLock::new();
    STATE.get_or_init(|| {
        Mutex::new(InspectionState {
            inspector: Inspector::new(),
            snapshot: None,
            target: None,
        })
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Request {
    action: String,
    hwnd: Option<i64>,
    timeout_ms: Option<u64>,
    x: Option<i32>,
    y: Option<i32>,
}

#[derive(Serialize)]
struct BoundsView {
    left: i32,
    top: i32,
    right: i32,
    bottom: i32,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct NodeView<'a> {
    index: usize,
    depth: usize,
    parent: Option<usize>,
    bounds: BoundsView,
    #[serde(skip_serializing_if = "Option::is_none")]
    name: Option<&'a str>,
    #[serde(skip_serializing_if = "Option::is_none")]
    role: Option<&'a str>,
    #[serde(skip_serializing_if = "Option::is_none")]
    localized_role: Option<&'a str>,
    #[serde(skip_serializing_if = "Option::is_none")]
    value: Option<&'a str>,
    value_hidden: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    automation_id: Option<&'a str>,
    #[serde(skip_serializing_if = "Option::is_none")]
    class_name: Option<&'a str>,
    #[serde(skip_serializing_if = "Option::is_none")]
    framework_id: Option<&'a str>,
    #[serde(skip_serializing_if = "Option::is_none")]
    help_text: Option<&'a str>,
    #[serde(skip_serializing_if = "Option::is_none")]
    aria_role: Option<&'a str>,
    #[serde(skip_serializing_if = "Option::is_none")]
    aria_properties: Option<&'a str>,
    aria_properties_hidden: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    runtime_id: Option<&'a [i32]>,
    #[serde(skip_serializing_if = "Option::is_none")]
    is_offscreen: Option<bool>,
    #[serde(skip_serializing_if = "Option::is_none")]
    is_enabled: Option<bool>,
}

impl<'a> NodeView<'a> {
    fn from_node(index: usize, node: &'a Node) -> Self {
        let sensitive = is_sensitive(node);
        let value_hidden = sensitive && node.value.is_some();
        let aria_properties_hidden = sensitive && node.aria_properties.is_some();
        Self {
            index,
            depth: node.depth,
            parent: node.parent,
            bounds: BoundsView {
                left: node.bounds.left,
                top: node.bounds.top,
                right: node.bounds.right,
                bottom: node.bounds.bottom,
            },
            name: nonempty(&node.name),
            role: nonempty(&node.role),
            localized_role: nonempty(&node.localized_role),
            value: if sensitive {
                None
            } else {
                nonempty(&node.value)
            },
            value_hidden,
            automation_id: nonempty(&node.automation_id),
            class_name: nonempty(&node.class_name),
            framework_id: nonempty(&node.framework_id),
            help_text: nonempty(&node.help_text),
            aria_role: nonempty(&node.aria_role),
            aria_properties: if sensitive {
                None
            } else {
                nonempty(&node.aria_properties)
            },
            aria_properties_hidden,
            runtime_id: node.runtime_id.as_deref(),
            is_offscreen: node.is_offscreen,
            is_enabled: node.is_enabled,
        }
    }
}

fn nonempty(value: &Option<String>) -> Option<&str> {
    value.as_deref().filter(|text| !text.trim().is_empty())
}

fn is_sensitive(node: &Node) -> bool {
    [
        node.role.as_deref(),
        node.aria_role.as_deref(),
        node.aria_properties.as_deref(),
    ]
    .into_iter()
    .flatten()
    .any(|field| {
        let normalized = field
            .chars()
            .filter(|ch| ch.is_alphanumeric())
            .flat_map(|ch| ch.to_lowercase())
            .collect::<String>();
        normalized.contains("password")
            || normalized.contains("passwd")
            || normalized.contains("securetext")
            || normalized.contains("protected")
    })
}

fn error(message: impl Into<String>) -> Value {
    json!({
        "ok": false,
        "error": message.into(),
    })
}

fn capture_error(error: CaptureError) -> String {
    match error {
        CaptureError::Busy => "上一轮组件读取尚未结束，请稍后重试".into(),
        CaptureError::Timeout => "读取组件树超时，目标窗口可能未响应".into(),
        CaptureError::WorkerStopped => "组件读取线程已停止".into(),
        CaptureError::NotFound => "没有找到目标窗口".into(),
        CaptureError::PermissionDenied => "系统拒绝读取该窗口的无障碍信息".into(),
        CaptureError::Provider(message) => format!("系统无障碍接口返回错误：{message}"),
    }
}

fn capture(request: &Request) -> Value {
    let Some(hwnd) = request.hwnd.filter(|hwnd| *hwnd != 0) else {
        return error("缺少目标窗口句柄");
    };
    let timeout = Duration::from_millis(
        request
            .timeout_ms
            .unwrap_or(DEFAULT_TIMEOUT_MS)
            .clamp(1, MAX_TIMEOUT_MS),
    );
    let target = hwnd as isize;
    let mut current = match state().lock() {
        Ok(current) => current,
        Err(_) => return error("组件检查状态不可用"),
    };
    current.snapshot = None;
    current.target = Some(target);
    let snapshot = match current.inspector.capture_window(target, timeout) {
        Ok(snapshot) => snapshot,
        Err(capture_failure) => return error(capture_error(capture_failure)),
    };
    let node_count = snapshot.nodes.len();
    let truncated = snapshot.truncated;
    current.snapshot = Some(snapshot);
    json!({
        "ok": true,
        "target": hwnd,
        "nodeCount": node_count,
        "truncated": truncated,
    })
}

fn hit_test(request: &Request) -> Value {
    let (Some(x), Some(y)) = (request.x, request.y) else {
        return error("缺少命中的屏幕坐标");
    };
    let current = match state().lock() {
        Ok(current) => current,
        Err(_) => return error("组件检查状态不可用"),
    };
    let Some(snapshot) = current.snapshot.as_ref() else {
        return error("尚未读取组件树");
    };
    let Some(node) = snapshot.hit_test(x, y) else {
        return json!({
            "ok": true,
            "target": current.target,
            "node": Value::Null,
            "truncated": snapshot.truncated,
        });
    };
    let Some(index) = snapshot
        .nodes
        .iter()
        .position(|candidate| std::ptr::eq(candidate, node))
    else {
        return error("无法定位命中的组件");
    };
    json!({
        "ok": true,
        "target": current.target,
        "node": NodeView::from_node(index, node),
        "truncated": snapshot.truncated,
    })
}

fn clear_snapshot() -> Value {
    match state().try_lock() {
        Ok(mut current) => {
            current.snapshot = None;
            current.target = None;
            json!({ "ok": true })
        }
        Err(TryLockError::WouldBlock) => json!({ "ok": true, "busy": true }),
        Err(TryLockError::Poisoned(_)) => error("组件检查状态不可用"),
    }
}

fn handle(data: &[u8]) -> Value {
    let request: Request = match serde_json::from_slice(data) {
        Ok(request) => request,
        Err(parse_failure) => {
            return error(format!("组件检查请求格式错误：{parse_failure}"));
        }
    };
    match request.action.as_str() {
        "capture" => capture(&request),
        "hit" => hit_test(&request),
        "clear" => clear_snapshot(),
        _ => error("未知的组件检查操作"),
    }
}

/// # Safety
/// `data` must point to a NUL-terminated UTF-8 JSON request. The returned
/// string must be released once with `kacha_free`.
#[no_mangle]
pub unsafe extern "C" fn kacha_inspect(data: *const c_char) -> *mut c_char {
    let response = match std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        if data.is_null() {
            return error("缺少组件检查请求");
        }
        handle(CStr::from_ptr(data).to_bytes())
    })) {
        Ok(response) => response,
        Err(_) => error("组件检查发生异常"),
    };
    CString::new(response.to_string().replace('\0', " "))
        .map(|value| value.into_raw())
        .unwrap_or(std::ptr::null_mut())
}
