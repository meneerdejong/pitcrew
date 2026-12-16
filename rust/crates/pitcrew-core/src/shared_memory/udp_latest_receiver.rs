//! Port of `SharedMemory/UdpLatestReceiver.cs`.

use std::io::ErrorKind;
use std::net::{Ipv4Addr, SocketAddr, UdpSocket};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex, MutexGuard};
use std::thread::JoinHandle;
use std::time::{Duration, Instant};

/// The largest UDP datagram there is.
const MAX_DATAGRAM: usize = 65_535;
/// How long the receive thread waits for a packet before it looks whether it should stop.
const RECEIVE_TIMEOUT: Duration = Duration::from_millis(250);

#[derive(Default)]
struct Shared {
    latest: Option<Arc<[u8]>>,
    latest_at: Option<Instant>,
    short_packets: u64,
    packets_received: u64,
}

/// Listens on a UDP port of this computer and keeps only the last packet: the app reads 20 times a second, the game
/// sends more often, and only the newest state counts. For the games that send their telemetry this way: BeamNG (via
/// the PitCrew link), DiRT Rally 2.0 and Richard Burns Rally.
///
/// Only packets from this computer itself (loopback) are taken.
pub struct UdpLatestReceiver {
    port: u16,
    min_size: usize,
    name: String,
    last_error: Option<String>,
    shared: Arc<Mutex<Shared>>,
    receiving: Arc<AtomicBool>,
    socket: Option<UdpSocket>,
    thread: Option<JoinHandle<()>>,
}

impl UdpLatestReceiver {
    /// `min_size`: a packet smaller than this is counted in [`short_packets`](Self::short_packets) and dropped.
    /// `name`: the game, for the receive thread's name ("<name> UDP").
    pub fn new(port: u16, min_size: usize, name: &str) -> Self {
        Self {
            port,
            min_size,
            name: name.to_owned(),
            last_error: None,
            shared: Arc::default(),
            receiving: Arc::default(),
            socket: None,
            thread: None,
        }
    }

    pub fn port(&self) -> u16 {
        self.port
    }

    /// Why the port could not be opened (taken by another program), otherwise `None`.
    pub fn last_error(&self) -> Option<&str> {
        self.last_error.as_deref()
    }

    /// Packets that were too small (for example another format set in the game).
    pub fn short_packets(&self) -> u64 {
        self.lock().short_packets
    }

    pub fn packets_received(&self) -> u64 {
        self.lock().packets_received
    }

    pub fn is_open(&self) -> bool {
        self.socket.is_some()
    }

    /// Opens the port and starts receiving, when that has not been done yet. `false` when the port is not available;
    /// [`last_error`](Self::last_error) then says why.
    pub fn ensure_open(&mut self) -> bool {
        if self.socket.is_some() {
            return true;
        }
        match self.open() {
            Ok(()) => {
                self.last_error = None;
                true
            }
            Err(error) => {
                self.last_error = Some(format!("Poort {} is niet beschikbaar ({})", self.port, socket_error_code(error.kind())));
                false
            }
        }
    }

    fn open(&mut self) -> std::io::Result<()> {
        let socket = UdpSocket::bind((Ipv4Addr::LOCALHOST, self.port))?;
        let receiver = socket.try_clone()?;
        receiver.set_read_timeout(Some(RECEIVE_TIMEOUT))?;
        self.receiving.store(true, Ordering::SeqCst);
        let (shared, receiving, min_size) = (self.shared.clone(), self.receiving.clone(), self.min_size);
        let thread = std::thread::Builder::new()
            .name(format!("{} UDP", self.name))
            .spawn(move || receive_loop(receiver, shared, receiving, min_size));
        match thread {
            Ok(thread) => {
                self.thread = Some(thread);
                self.socket = Some(socket);
                Ok(())
            }
            Err(error) => {
                self.receiving.store(false, Ordering::SeqCst);
                Err(error)
            }
        }
    }

    /// The last packet and how old it is (ms); `None` (and `i64::MAX`) when nothing came yet.
    pub fn latest(&self) -> (Option<Arc<[u8]>>, i64) {
        let shared = self.lock();
        match (&shared.latest, shared.latest_at) {
            (Some(data), Some(at)) => (Some(data.clone()), at.elapsed().as_millis().min(i64::MAX as u128) as i64),
            _ => (None, i64::MAX),
        }
    }

    /// Stops receiving and frees the port. The receiver can be opened again.
    pub fn close(&mut self) {
        self.receiving.store(false, Ordering::SeqCst);
        if let Some(socket) = self.socket.take() {
            // The receive thread waits in a blocking receive on its own handle of the socket: a packet to ourselves
            // wakes it at once (it stops by itself within the receive timeout anyway), and the port is free when it
            // has ended.
            if let Ok(address) = socket.local_addr() {
                let _ = socket.send_to(&[], SocketAddr::from((Ipv4Addr::LOCALHOST, address.port())));
            }
        }
        if let Some(thread) = self.thread.take() {
            let _ = thread.join();
        }
        let mut shared = self.lock();
        shared.latest = None;
        shared.latest_at = None;
        shared.packets_received = 0;
    }

    fn lock(&self) -> MutexGuard<'_, Shared> {
        self.shared.lock().unwrap_or_else(|poisoned| poisoned.into_inner())
    }
}

impl Drop for UdpLatestReceiver {
    fn drop(&mut self) {
        self.close();
    }
}

fn receive_loop(socket: UdpSocket, shared: Arc<Mutex<Shared>>, receiving: Arc<AtomicBool>, min_size: usize) {
    let mut buffer = vec![0u8; MAX_DATAGRAM];
    while receiving.load(Ordering::SeqCst) {
        match socket.recv_from(&mut buffer) {
            Ok((length, from)) => {
                if !receiving.load(Ordering::SeqCst) {
                    break;
                }
                if !from.ip().is_loopback() {
                    continue;
                }
                let mut shared = shared.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
                if length < min_size {
                    shared.short_packets += 1;
                    continue;
                }
                shared.latest = Some(Arc::from(&buffer[..length]));
                shared.latest_at = Some(Instant::now());
                shared.packets_received += 1;
            }
            // No packet within the timeout: look whether to stop, and wait again.
            Err(error) if matches!(error.kind(), ErrorKind::WouldBlock | ErrorKind::TimedOut) => {}
            // Windows reports an earlier ICMP message at the next receive; ignore.
            Err(error) if error.kind() == ErrorKind::ConnectionReset => {}
            Err(_) => {
                if !receiving.load(Ordering::SeqCst) {
                    break;
                }
                // A socket that keeps failing must not spin a core.
                std::thread::sleep(Duration::from_millis(10));
            }
        }
    }
}

/// The name .NET's `SocketError` has for this failure, as the C# puts it in the message.
fn socket_error_code(kind: ErrorKind) -> String {
    match kind {
        ErrorKind::AddrInUse => "AddressAlreadyInUse".to_owned(),
        ErrorKind::PermissionDenied => "AccessDenied".to_owned(),
        ErrorKind::AddrNotAvailable => "AddressNotAvailable".to_owned(),
        other => format!("{other:?}"),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Waits (at most two seconds) until `done` holds.
    fn wait_for(done: impl Fn() -> bool) -> bool {
        for _ in 0..200 {
            if done() {
                return true;
            }
            std::thread::sleep(Duration::from_millis(10));
        }
        done()
    }

    /// A receiver on a port the system picked as free.
    fn open_receiver(min_size: usize) -> UdpLatestReceiver {
        for _ in 0..20 {
            let port = UdpSocket::bind((Ipv4Addr::LOCALHOST, 0)).unwrap().local_addr().unwrap().port();
            let mut receiver = UdpLatestReceiver::new(port, min_size, "Test");
            if receiver.ensure_open() {
                return receiver;
            }
        }
        panic!("no free UDP port");
    }

    #[test]
    fn keeps_the_last_packet_and_counts_short_ones() {
        let mut receiver = open_receiver(4);
        assert!(receiver.is_open() && receiver.ensure_open() && receiver.last_error().is_none());
        assert_eq!(receiver.latest(), (None, i64::MAX));

        let sender = UdpSocket::bind((Ipv4Addr::LOCALHOST, 0)).unwrap();
        let to = (Ipv4Addr::LOCALHOST, receiver.port());
        sender.send_to(&[1, 2, 3], to).unwrap();
        assert!(wait_for(|| receiver.short_packets() == 1));
        assert_eq!(receiver.packets_received(), 0);

        sender.send_to(&[1, 2, 3, 4], to).unwrap();
        assert!(wait_for(|| receiver.packets_received() == 1));
        sender.send_to(&[5, 6, 7, 8, 9], to).unwrap();
        assert!(wait_for(|| receiver.packets_received() == 2));
        let (data, age_ms) = receiver.latest();
        assert_eq!(&*data.unwrap(), &[5, 6, 7, 8, 9]);
        assert!((0..2000).contains(&age_ms));

        receiver.close();
        assert!(!receiver.is_open());
        assert_eq!(receiver.latest(), (None, i64::MAX));
        assert_eq!((receiver.packets_received(), receiver.short_packets()), (0, 1));
    }

    #[test]
    fn a_taken_port_is_reported_and_free_again_after_close() {
        let mut first = open_receiver(1);
        let mut second = UdpLatestReceiver::new(first.port(), 1, "Test");
        assert!(!second.ensure_open());
        assert!(!second.is_open());
        let error = second.last_error().unwrap().to_owned();
        assert!(error.starts_with(&format!("Poort {} is niet beschikbaar (", first.port())), "{error}");

        first.close();
        assert!(second.ensure_open(), "{:?}", second.last_error());
        assert!(second.last_error().is_none());
    }
}
