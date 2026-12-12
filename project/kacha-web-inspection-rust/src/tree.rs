#[cfg(any(test, target_os = "macos"))]
use crate::Rect;
use crate::{Node, Snapshot};
#[cfg(any(test, target_os = "macos"))]
use std::collections::VecDeque;

/// Incrementally assembles a breadth-first snapshot while enforcing the node cap.
pub(crate) struct TreeBuilder {
    limit: usize,
    snapshot: Snapshot,
}

impl TreeBuilder {
    pub(crate) fn new(limit: usize) -> Self {
        Self {
            limit,
            snapshot: Snapshot::default(),
        }
    }

    /// Appends a node; `None` means the cap was reached and the tree is truncated.
    pub(crate) fn push(
        &mut self,
        mut node: Node,
        parent: Option<usize>,
        depth: usize,
    ) -> Option<usize> {
        if self.snapshot.nodes.len() >= self.limit {
            self.snapshot.truncated = true;
            return None;
        }
        node.parent = parent;
        node.depth = depth;
        let index = self.snapshot.nodes.len();
        self.snapshot.nodes.push(node);
        Some(index)
    }

    /// Child slots left after the nodes already queued for later visits.
    pub(crate) fn child_capacity(&self, pending: usize) -> usize {
        self.limit
            .saturating_sub(self.snapshot.nodes.len() + pending)
    }

    pub(crate) fn mark_truncated(&mut self) {
        self.snapshot.truncated = true;
    }

    pub(crate) fn finish(self) -> Snapshot {
        self.snapshot
    }
}

/// Breadth-first traversal for providers whose children can be listed eagerly.
#[cfg(any(test, target_os = "macos"))]
pub(crate) fn build_tree<T>(
    root: T,
    limit: usize,
    mut read: impl FnMut(&T) -> Node,
    mut children: impl FnMut(&T) -> Vec<T>,
) -> Snapshot {
    let mut builder = TreeBuilder::new(limit);
    let mut pending = VecDeque::from([(root, None, 0)]);
    while let Some((item, parent, depth)) = pending.pop_front() {
        let Some(index) = builder.push(read(&item), parent, depth) else {
            break;
        };
        let children = children(&item);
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
    builder.finish()
}

/// Convert a provider rectangle to physical pixels using one display's origin and scale.
///
/// Offsets between nodes of the same capture and its window stay exact. On mixed-DPI
/// desktops the absolute origin can differ from a composited desktop screenshot.
#[cfg(any(test, target_os = "macos"))]
pub(crate) fn physical_rect(
    rect: (f64, f64, f64, f64),
    origin: (f64, f64),
    scale: (f64, f64),
) -> Rect {
    let (left, top, right, bottom) = rect;
    let (origin_x, origin_y) = origin;
    let (scale_x, scale_y) = scale;
    Rect {
        left: ((left - origin_x) * scale_x).round() as i32,
        top: ((top - origin_y) * scale_y).round() as i32,
        right: ((right - origin_x) * scale_x).round() as i32,
        bottom: ((bottom - origin_y) * scale_y).round() as i32,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[derive(Clone)]
    struct TestNode(&'static str, Vec<TestNode>);

    fn node(name: &'static str, children: Vec<TestNode>) -> TestNode {
        TestNode(name, children)
    }

    fn sample_tree() -> TestNode {
        // a -> [b, e], b -> [c, d]
        node(
            "a",
            vec![
                node("b", vec![node("c", vec![]), node("d", vec![])]),
                node("e", vec![]),
            ],
        )
    }

    #[test]
    fn test_build_tree_sets_breadth_first_parents_and_depths() {
        let snapshot = build_tree(
            sample_tree(),
            100,
            |TestNode(name, _)| Node {
                name: Some((*name).to_string()),
                ..Default::default()
            },
            |TestNode(_, children)| children.clone(),
        );
        let order: Vec<_> = snapshot
            .nodes
            .iter()
            .map(|n| n.name.as_deref().unwrap())
            .collect();
        assert_eq!(order, ["a", "b", "e", "c", "d"]);
        let parents: Vec<_> = snapshot.nodes.iter().map(|n| n.parent).collect();
        assert_eq!(parents, [None, Some(0), Some(0), Some(1), Some(1)]);
        let depths: Vec<_> = snapshot.nodes.iter().map(|n| n.depth).collect();
        assert_eq!(depths, [0, 1, 1, 2, 2]);
        assert!(!snapshot.truncated);
    }

    #[test]
    fn test_build_tree_marks_truncated_when_cap_is_exceeded() {
        let snapshot = build_tree(
            sample_tree(),
            4,
            |_| Node::default(),
            |TestNode(_, children)| children.clone(),
        );
        assert_eq!(snapshot.nodes.len(), 4);
        assert!(snapshot.truncated);
    }

    #[test]
    fn test_build_tree_exact_cap_is_not_truncated() {
        let snapshot = build_tree(
            node("a", vec![node("b", vec![node("c", vec![])])]),
            3,
            |_| Node::default(),
            |TestNode(_, children)| children.clone(),
        );
        assert_eq!(snapshot.nodes.len(), 3);
        assert!(!snapshot.truncated);
    }

    #[test]
    fn test_physical_rect_applies_display_origin_and_scale() {
        assert_eq!(
            physical_rect((10.0, 20.0, 110.0, 220.0), (0.0, 0.0), (2.0, 2.0)),
            Rect {
                left: 20,
                top: 40,
                right: 220,
                bottom: 440,
            }
        );
        assert_eq!(
            physical_rect((100.0, 50.0, 200.0, 150.0), (100.0, 50.0), (1.5, 1.5)),
            Rect {
                left: 0,
                top: 0,
                right: 150,
                bottom: 150,
            }
        );
    }
}
