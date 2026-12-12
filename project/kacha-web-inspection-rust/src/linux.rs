//! Linux AT-SPI2 capture over the accessibility D-Bus.
//!
//! Trees and screen extents are whatever the target toolkit exports. Applications
//! that do not run an AT-SPI bridge, or that are sandboxed away from the a11y bus,
//! are not visible here.

use crate::tree::TreeBuilder;
use crate::worker::Worker;
use crate::{CaptureError, Node, Rect, Snapshot, MAX_NODES};
use atspi::{
    connection::AccessibilityConnection,
    proxy::{
        accessible::{AccessibleProxy, ObjectRefExt},
        component::ComponentProxy,
        text::TextProxy,
        value::ValueProxy,
    },
    zbus::{
        names::{BusName, UniqueName},
        proxy::CacheProperties,
        zvariant::ObjectPath,
        Connection,
    },
    CoordType, Interface, ObjectRefOwned, Role, State, StateSet,
};
use futures_lite::future::block_on;
use std::{collections::VecDeque, time::Duration};

/// Selects a top-level window. Both fields are compared exactly with the strings
/// exposed by AT-SPI. An empty query selects the active window.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct WindowQuery {
    pub application: Option<String>,
    pub title: Option<String>,
}

/// Reuse one inspector for the application lifetime.
pub struct Inspector {
    worker: Worker<WindowQuery>,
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
                let mut connection: Option<AccessibilityConnection> = None;
                move |query| {
                    if connection.is_none() {
                        let connected =
                            block_on(AccessibilityConnection::new()).map_err(|error| {
                                CaptureError::Provider(format!("AT-SPI bus: {error}"))
                            })?;
                        if matches!(
                            block_on(atspi::connection::read_session_accessibility()),
                            Ok(false)
                        ) {
                            return Err(CaptureError::Provider(
                                "AT-SPI is disabled; enable org.a11y.Status IsEnabled".into(),
                            ));
                        }
                        connection = Some(connected);
                    }
                    block_on(capture(connection.as_ref().unwrap(), &query))
                }
            }),
        }
    }

    /// Bounded wait; call before the overlay appears. `Busy` means an earlier
    /// provider call has not returned. A timeout does not cancel that call.
    pub fn capture_window(
        &self,
        query: &WindowQuery,
        timeout: Duration,
    ) -> Result<Snapshot, CaptureError> {
        self.worker.request(query.clone(), timeout)
    }
}

async fn capture(
    connection: &AccessibilityConnection,
    query: &WindowQuery,
) -> Result<Snapshot, CaptureError> {
    let registry = connection
        .root_accessible_on_registry()
        .await
        .map_err(|error| CaptureError::Provider(error.to_string()))?;
    let applications = registry
        .get_children()
        .await
        .map_err(|error| CaptureError::Provider(error.to_string()))?;
    let active_only = query.application.is_none() && query.title.is_none();
    let mut fallback = None;

    for application in applications.into_iter().filter(|app| !app.is_null()) {
        let app = match application
            .as_accessible_proxy(connection.connection())
            .await
        {
            Ok(app) => app,
            Err(_) => continue,
        };
        if let Some(expected) = &query.application {
            if app.name().await.unwrap_or_default() != *expected {
                continue;
            }
        }
        let windows = match app.get_children().await {
            Ok(windows) => windows,
            Err(_) => continue,
        };
        for window in windows.into_iter().filter(|window| !window.is_null()) {
            let frame = match window.as_accessible_proxy(connection.connection()).await {
                Ok(frame) => frame,
                Err(_) => continue,
            };
            if let Some(expected) = &query.title {
                if frame.name().await.unwrap_or_default() != *expected {
                    continue;
                }
            }
            let active = frame
                .get_state()
                .await
                .map(|states| states.contains(State::Active))
                .unwrap_or(false);
            if active {
                return snapshot(connection, &window).await;
            }
            if !active_only && fallback.is_none() {
                fallback = Some(window);
            }
        }
    }

    match fallback {
        Some(window) => snapshot(connection, &window).await,
        None => Err(CaptureError::NotFound),
    }
}

async fn snapshot(
    connection: &AccessibilityConnection,
    window: &ObjectRefOwned,
) -> Result<Snapshot, CaptureError> {
    let mut builder = TreeBuilder::new(MAX_NODES);
    let mut pending = VecDeque::from([(window.clone(), None, 0)]);
    while let Some((object, parent, depth)) = pending.pop_front() {
        let (node, children) = read_node(connection.connection(), &object).await;
        let node = match node {
            Some(node) => node,
            None if parent.is_none() => {
                return Err(CaptureError::Provider(
                    "window is no longer accessible".into(),
                ))
            }
            None => Node::default(),
        };
        let Some(index) = builder.push(node, parent, depth) else {
            break;
        };
        let capacity = builder.child_capacity(pending.len());
        if children.len() > capacity {
            builder.mark_truncated();
        }
        pending.extend(
            children
                .into_iter()
                .take(capacity)
                .map(|child| (child, Some(index), depth + 1)),
        );
    }
    Ok(builder.finish())
}

async fn read_node(
    connection: &Connection,
    object: &ObjectRefOwned,
) -> (Option<Node>, Vec<ObjectRefOwned>) {
    let Some((name, path)) = object_names(object) else {
        return (None, Vec::new());
    };
    let Some(accessible) = build_accessible(connection, &name, &path).await else {
        return (None, Vec::new());
    };

    let children = accessible
        .get_children()
        .await
        .unwrap_or_default()
        .into_iter()
        .filter(|child| !child.is_null())
        .collect();
    let states = accessible.get_state().await.ok();
    let interfaces = accessible.get_interfaces().await.unwrap_or_default();
    let role = accessible.get_role().await.ok();
    let attributes = accessible.get_attributes().await.unwrap_or_default();
    let bounds = match interfaces.contains(Interface::Component) {
        true => component_bounds(connection, &name, &path).await,
        false => Rect::default(),
    };
    let password = role == Some(Role::PasswordText);
    let value = if password {
        None
    } else {
        read_value(connection, &name, &path, &interfaces).await
    };

    let node = Node {
        bounds,
        name: nonempty(accessible.name().await.unwrap_or_default()),
        role: role.map(|role| role.name().to_string()),
        localized_role: nonempty(
            accessible
                .get_localized_role_name()
                .await
                .unwrap_or_default(),
        ),
        value,
        automation_id: nonempty(accessible.accessible_id().await.unwrap_or_default()),
        class_name: attributes
            .get("class")
            .and_then(|class| nonempty(class.clone())),
        help_text: nonempty(accessible.help_text().await.unwrap_or_default()),
        aria_role: attributes
            .get("xml-roles")
            .and_then(|roles| nonempty(roles.clone())),
        is_offscreen: states.map(|states| !showing(states)),
        is_enabled: states.map(|states| states.contains(State::Enabled)),
        ..Default::default()
    };
    (Some(node), children)
}

fn showing(states: StateSet) -> bool {
    states.contains(State::Showing) && states.contains(State::Visible)
}

fn nonempty(text: String) -> Option<String> {
    (!text.is_empty()).then_some(text)
}

fn object_names(object: &ObjectRefOwned) -> Option<(BusName<'static>, ObjectPath<'static>)> {
    let name: UniqueName<'static> = object.name()?.clone();
    Some((BusName::Unique(name), object.path().clone()))
}

async fn build_accessible(
    connection: &Connection,
    name: &BusName<'static>,
    path: &ObjectPath<'static>,
) -> Option<AccessibleProxy<'static>> {
    AccessibleProxy::builder(connection)
        .destination(name.clone())
        .ok()?
        .path(path.clone())
        .ok()?
        .cache_properties(CacheProperties::No)
        .build()
        .await
        .ok()
}

async fn component_bounds(
    connection: &Connection,
    name: &BusName<'static>,
    path: &ObjectPath<'static>,
) -> Rect {
    let Ok(component) = ComponentProxy::builder(connection)
        .destination(name.clone())
        .and_then(|builder| builder.path(path.clone()))
        .map(|builder| builder.cache_properties(CacheProperties::No))
    else {
        return Rect::default();
    };
    let Ok(component) = component.build().await else {
        return Rect::default();
    };
    match component.get_extents(CoordType::Screen).await {
        Ok((x, y, width, height)) => Rect {
            left: x,
            top: y,
            right: x.saturating_add(width),
            bottom: y.saturating_add(height),
        },
        Err(_) => Rect::default(),
    }
}

async fn read_value(
    connection: &Connection,
    name: &BusName<'static>,
    path: &ObjectPath<'static>,
    interfaces: &atspi::InterfaceSet,
) -> Option<String> {
    if interfaces.contains(Interface::Text) {
        if let Ok(text) = TextProxy::builder(connection)
            .destination(name.clone())
            .ok()?
            .path(path.clone())
            .ok()?
            .cache_properties(CacheProperties::No)
            .build()
            .await
        {
            if let Ok(count) = text.character_count().await {
                if let Ok(value) = text.get_text(0, count).await {
                    if !value.is_empty() {
                        return Some(value);
                    }
                }
            }
        }
    }
    if interfaces.contains(Interface::Value) {
        if let Ok(value) = ValueProxy::builder(connection)
            .destination(name.clone())
            .ok()?
            .path(path.clone())
            .ok()?
            .cache_properties(CacheProperties::No)
            .build()
            .await
        {
            if let Ok(current) = value.current_value().await {
                return Some(current.to_string());
            }
            if let Ok(text) = value.text().await {
                return nonempty(text);
            }
        }
    }
    None
}
