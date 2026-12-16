//! Port of `ApiRateLimiter.cs`: a per-provider rate limiter with a sliding window, concurrency control, and
//! exponential backoff retry on 429 responses.
//!
//! The C# awaits; this blocks the calling thread. Its action throws an `HttpRequestException` with a status code;
//! here the action hands back an error that says whether it is a 429 ([`RateLimitError`]).

use std::collections::{HashMap, VecDeque};
use std::sync::{Arc, Condvar, Mutex};
use std::time::{Duration, Instant};

use super::host::{check, sleep, Cancel, Cancelled};

#[derive(Clone, Copy)]
struct ProviderLimits {
    requests_per_minute: i32,
    max_concurrent: usize,
    max_retries: i32,
}

fn limits_of(provider: &str) -> ProviderLimits {
    let (requests_per_minute, max_concurrent, max_retries) = match provider {
        "openai" => (40, 2, 3),
        "anthropic" => (40, 2, 3),
        "gemini" => (14, 2, 3),     // Gemini free tier: 15/min, keep margin
        "openrouter" => (40, 2, 3), // ":free" models are limited to ~20/min upstream; the 429 retry covers that
        "ollama" => (i32::MAX, 2, 0),
        _ => (20, 2, 3),
    };
    ProviderLimits { requests_per_minute, max_concurrent, max_retries }
}

/// An error of the action that can say it was the server's "too many requests" (HTTP 429).
pub trait RateLimitError {
    fn is_too_many_requests(&self) -> bool;
}

/// Why [`ApiRateLimiter::execute`] gave no result.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Limited<E> {
    Cancelled,
    Failed(E),
}

impl<E> From<Cancelled> for Limited<E> {
    fn from(_: Cancelled) -> Self {
        Limited::Cancelled
    }
}

/// `SemaphoreSlim`.
struct Semaphore {
    free: Mutex<usize>,
    released: Condvar,
}

impl Semaphore {
    fn wait(&self, cancel: Cancel) -> Result<(), Cancelled> {
        let mut free = self.free.lock().unwrap_or_else(|e| e.into_inner());
        loop {
            check(cancel)?;
            if *free > 0 {
                *free -= 1;
                return Ok(());
            }
            free = self.released.wait_timeout(free, Duration::from_millis(25)).unwrap_or_else(|e| e.into_inner()).0;
        }
    }

    fn release(&self) {
        *self.free.lock().unwrap_or_else(|e| e.into_inner()) += 1;
        self.released.notify_one();
    }
}

#[derive(Default)]
struct Books {
    semaphores: HashMap<String, Arc<Semaphore>>,
    request_log: HashMap<String, VecDeque<Instant>>,
}

#[derive(Default)]
pub struct ApiRateLimiter {
    books: Mutex<Books>,
    /// The retry waits are divided by this in tests (1: the real seconds).
    #[cfg(test)]
    haste: u32,
}

const MINUTE: Duration = Duration::from_secs(60);

impl ApiRateLimiter {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn execute<T, E: RateLimitError>(&self, provider: &str, mut action: impl FnMut() -> Result<T, E>, cancel: Cancel) -> Result<T, Limited<E>> {
        let limits = limits_of(provider);
        let semaphore = self.get_semaphore(provider, limits.max_concurrent);

        semaphore.wait(cancel)?;
        let result = (|| {
            self.wait_for_rate_window(provider, limits.requests_per_minute, cancel)?;
            self.record_request(provider);
            self.execute_with_retry(&mut action, limits.max_retries, cancel)
        })();
        semaphore.release();
        result
    }

    fn books(&self) -> std::sync::MutexGuard<'_, Books> {
        self.books.lock().unwrap_or_else(|e| e.into_inner())
    }

    fn get_semaphore(&self, provider: &str, max: usize) -> Arc<Semaphore> {
        let mut books = self.books();
        if let Some(semaphore) = books.semaphores.get(provider) {
            return semaphore.clone();
        }
        let semaphore = Arc::new(Semaphore { free: Mutex::new(max), released: Condvar::new() });
        books.semaphores.insert(provider.to_string(), semaphore.clone());
        books.request_log.insert(provider.to_string(), VecDeque::new());
        semaphore
    }

    fn wait_for_rate_window(&self, provider: &str, max_per_minute: i32, cancel: Cancel) -> Result<(), Cancelled> {
        if max_per_minute == i32::MAX {
            return Ok(());
        }
        loop {
            let delay = {
                let mut books = self.books();
                let log = books.request_log.entry(provider.to_string()).or_default();
                let now = Instant::now();
                while log.front().is_some_and(|first| now.duration_since(*first) > MINUTE) {
                    log.pop_front();
                }
                if (log.len() as i64) < i64::from(max_per_minute) {
                    return Ok(()); // Within limit
                }
                // Wait until the oldest request falls off the 1-minute window
                let Some(first) = log.front() else { return Ok(()) };
                let delay = (*first + MINUTE).saturating_duration_since(Instant::now());
                if delay.is_zero() {
                    return Ok(());
                }
                delay
            };
            sleep(delay, cancel)?;
        }
    }

    fn record_request(&self, provider: &str) {
        self.books().request_log.entry(provider.to_string()).or_default().push_back(Instant::now());
    }

    fn execute_with_retry<T, E: RateLimitError>(
        &self, action: &mut impl FnMut() -> Result<T, E>, max_retries: i32, cancel: Cancel,
    ) -> Result<T, Limited<E>> {
        let mut attempt = 0;
        loop {
            match action() {
                Ok(value) => return Ok(value),
                Err(error) if attempt < max_retries && error.is_too_many_requests() => {
                    attempt += 1;
                    let backoff_seconds = 2f64.powi(attempt).min(30.0);
                    sleep(self.backoff(backoff_seconds), cancel)?;
                }
                Err(error) => return Err(Limited::Failed(error)),
            }
        }
    }

    #[cfg(not(test))]
    fn backoff(&self, seconds: f64) -> Duration {
        Duration::from_secs_f64(seconds)
    }

    #[cfg(test)]
    fn backoff(&self, seconds: f64) -> Duration {
        Duration::from_secs_f64(seconds / f64::from(self.haste.max(1)))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};

    #[derive(Debug, PartialEq)]
    struct Status(u16);

    impl RateLimitError for Status {
        fn is_too_many_requests(&self) -> bool {
            self.0 == 429
        }
    }

    fn fast() -> ApiRateLimiter {
        ApiRateLimiter { haste: 1000, ..Default::default() }
    }

    #[test]
    fn a_429_is_retried_three_times_and_another_error_not() {
        let limiter = fast();
        let mut calls = 0;
        let result = limiter.execute(
            "openai",
            || {
                calls += 1;
                if calls < 3 { Err(Status(429)) } else { Ok(calls) }
            },
            None,
        );
        assert_eq!(result, Ok(3));

        let mut calls = 0;
        let result: Result<(), _> = limiter.execute(
            "openai",
            || {
                calls += 1;
                Err(Status(429))
            },
            None,
        );
        assert_eq!(result, Err(Limited::Failed(Status(429))));
        assert_eq!(calls, 4, "the first try and three retries");

        let mut calls = 0;
        let result: Result<(), _> = limiter.execute(
            "openai",
            || {
                calls += 1;
                Err(Status(500))
            },
            None,
        );
        assert_eq!(result, Err(Limited::Failed(Status(500))));
        assert_eq!(calls, 1);

        // Ollama: no retries
        let mut calls = 0;
        let result: Result<(), _> = limiter.execute(
            "ollama",
            || {
                calls += 1;
                Err(Status(429))
            },
            None,
        );
        assert!(result.is_err());
        assert_eq!(calls, 1);
    }

    #[test]
    fn a_full_window_waits_and_can_be_cancelled() {
        let limiter = fast();
        // An unknown provider: 20 a minute
        for _ in 0..20 {
            assert_eq!(limiter.execute("other", || Ok::<_, Status>(1), None), Ok(1));
        }
        let cancel = AtomicBool::new(true);
        let ran = AtomicUsize::new(0);
        let result = limiter.execute(
            "other",
            || {
                ran.fetch_add(1, Ordering::SeqCst);
                Ok::<_, Status>(1)
            },
            Some(&cancel),
        );
        assert_eq!(result, Err(Limited::Cancelled));
        assert_eq!(ran.load(Ordering::SeqCst), 0);
        // The place in the queue is given back: both of the two at a time are free again
        let books = limiter.books();
        assert_eq!(*books.semaphores["other"].free.lock().unwrap(), 2);
        assert_eq!(books.request_log["other"].len(), 20);
    }
}
