//! Port of `LocalTelemetryStore.ExperimentSettings.cs`.

use super::dotnet::{exec, p, transaction, DateTime, StoreError, StoreResult};
use super::local_telemetry_store::LocalTelemetryStore;

impl LocalTelemetryStore {
    /// Persist related local preferences together so privacy changes and queued results cannot diverge. `values`:
    /// (key, value), saved in this order.
    pub fn save_experiment_settings_atomically(&self, values: &[(&str, &str)]) -> StoreResult<()> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else {
            return Err(StoreError::InvalidOperation("The profile database is not open".to_string()));
        };
        transaction(conn, || {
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
        })
    }
}
