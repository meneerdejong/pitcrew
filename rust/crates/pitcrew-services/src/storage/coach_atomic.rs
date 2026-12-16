//! Port of `LocalTelemetryStore.CoachAtomic.cs`.

use super::dotnet::{convert_to_i64, debug_line, exec, p, scalar, transaction, DateTime, StoreError, StoreResult};
use super::local_telemetry_store::LocalTelemetryStore;

impl LocalTelemetryStore {
    /// Keep related per-profile coach settings together, including on a process interruption. `values`: (key,
    /// value), saved in this order.
    pub fn save_coach_settings_atomically(&self, values: &[(&str, &str)], durable: bool) -> StoreResult<()> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else {
            return Err(StoreError::InvalidOperation("Profile storage is not initialized.".to_string()));
        };
        let mut previous_synchronous: i64 = -1;
        if durable {
            previous_synchronous = convert_to_i64(scalar(conn, "PRAGMA synchronous", &[])?)?;
            conn.execute_batch("PRAGMA synchronous=FULL")?;
        }
        let saved = transaction(conn, || {
            for (key, value) in values {
                exec(
                    conn,
                    "INSERT INTO coach_settings (setting_key, setting_value, updated_at, synced)
                    VALUES (@key, @value, @now, 0) ON CONFLICT(setting_key) DO UPDATE SET
                    setting_value = @value, updated_at = @now, synced = 0",
                    &p! { "@key" => *key, "@value" => *value, "@now" => DateTime::utc_now().to_o() },
                )?;
            }
            Ok(())
        });
        if (0..=3).contains(&previous_synchronous) {
            if let Err(error) = conn.execute_batch(&format!("PRAGMA synchronous={previous_synchronous}")) {
                debug_line(&format!("Restore SQLite synchronous: {error}"));
            }
        }
        saved
    }
}
