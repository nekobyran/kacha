use crate::{CaptureError, Snapshot};
use std::{
    sync::{
        atomic::{AtomicBool, Ordering},
        mpsc, Arc,
    },
    time::Duration,
};

type Response = Result<Snapshot, CaptureError>;
type Request<T> = (T, mpsc::Sender<Response>);

/// Runs provider calls on one dedicated thread so the caller can bound its wait.
///
/// A timed-out provider call stays on the worker; no new request starts until it
/// returns. Reuse one worker for the application lifetime.
pub(crate) struct Worker<T> {
    sender: mpsc::SyncSender<Request<T>>,
    busy: Arc<AtomicBool>,
}

impl<T: Send + 'static> Worker<T> {
    pub(crate) fn spawn<F, W>(factory: F) -> Self
    where
        F: FnOnce() -> W + Send + 'static,
        W: FnMut(T) -> Response + 'static,
    {
        let (sender, receiver) = mpsc::sync_channel::<Request<T>>(1);
        let busy = Arc::new(AtomicBool::new(false));
        let worker_busy = busy.clone();
        std::thread::spawn(move || {
            let mut worker = factory();
            while let Ok((target, response)) = receiver.recv() {
                let result = worker(target);
                worker_busy.store(false, Ordering::Release);
                let _ = response.send(result);
            }
        });
        Self { sender, busy }
    }

    /// Bounded wait; call before the overlay appears. `Busy` means an earlier
    /// provider call has not returned. A timeout does not cancel that call.
    pub(crate) fn request(&self, target: T, timeout: Duration) -> Result<Snapshot, CaptureError> {
        if self
            .busy
            .compare_exchange(false, true, Ordering::AcqRel, Ordering::Acquire)
            .is_err()
        {
            return Err(CaptureError::Busy);
        }
        let (sender, receiver) = mpsc::channel();
        if self.sender.send((target, sender)).is_err() {
            self.busy.store(false, Ordering::Release);
            return Err(CaptureError::WorkerStopped);
        }
        match receiver.recv_timeout(timeout) {
            Ok(result) => result,
            Err(mpsc::RecvTimeoutError::Timeout) => Err(CaptureError::Timeout),
            Err(mpsc::RecvTimeoutError::Disconnected) => {
                self.busy.store(false, Ordering::Release);
                Err(CaptureError::WorkerStopped)
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_timeout_keeps_single_worker_busy_until_provider_returns() {
        let (release_tx, release_rx) = mpsc::channel();
        let worker = Worker::spawn(move || {
            move |_| {
                release_rx.recv().unwrap();
                Ok(Snapshot::default())
            }
        });
        assert!(matches!(
            worker.request(1, Duration::from_millis(30)),
            Err(CaptureError::Timeout)
        ));
        assert!(matches!(
            worker.request(1, Duration::from_millis(30)),
            Err(CaptureError::Busy)
        ));
        release_tx.send(()).unwrap();
    }
}
