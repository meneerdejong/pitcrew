import io
import sys

root = sys.argv[1]
out = sys.argv[2]


def lit(path, marker):
    s = open(root + "/PitCrew.Services/" + path, encoding="utf-8-sig", newline="").read()
    i = s.index(marker)
    i = s.index('@"', i) + 2
    j = s.index('"', i)
    body = s[i:j]
    assert "\r\n" in body, path
    assert "#" not in body
    return body.replace("\r\n", "\n")


items = [
    ("MAIN_SCHEMA", "LocalTelemetryStore.cs", "private void CreateTables()", "CreateTables"),
    ("RATINGS_SCHEMA", "LocalTelemetryStore.cs", "var ratingsSql", "MigrateIfNeeded"),
    ("CUSTOM_RESPONSES_SCHEMA", "LocalTelemetryStore.cs",
     "public List<(string Coach, string TriggerType, string Lang, string Text)> GetCustomResponses", "GetCustomResponses"),
    ("DRIFT_SCHEMA", "LocalTelemetryStore.Drift.cs", "private void EnsureDriftTables()", "EnsureDriftTables"),
    ("MODE_SCHEMA", "LocalTelemetryStore.Modes.cs", "private void EnsureModeTables()", "EnsureModeTables"),
    ("COACH_SCHEMA", "LocalTelemetryStore.Coach.cs", "private void EnsureCoachTables()", "EnsureCoachTables"),
    ("PRACTICE_SCHEMA", "LocalTelemetryStore.Practice.cs", "private void EnsurePracticeTables()", "EnsurePracticeTables"),
    ("MEMORY_SCHEMA", "LocalTelemetryStore.Memory.cs", "private void EnsureMemoryTables()", "EnsureMemoryTables"),
    ("AI_LAP_SCHEMA", "LocalTelemetryStore.AiLaps.cs", "private void EnsureAiLapTables()", "EnsureAiLapTables"),
]
w = io.open(out, "w", encoding="utf-8", newline="\n")
w.write("//! The schema of `telemetry.db`, text for text as the C# has it (`CreateTables` and the `Ensure...Tables` of the\n")
w.write("//! partials). SQLite keeps the text of a `CREATE TABLE` in `sqlite_master`, so the spaces, the comments and the\n")
w.write("//! line ends are part of the file both apps share: written out of the C# sources by a script\n")
w.write("//! (`testdata/extract_schema.py`), not by hand. The C# sources have Windows line ends and a verbatim string keeps\n")
w.write("//! them; Rust reads a line end in a string as `\\n` whatever the file has, so [`crlf`] puts them back.\n\n")
w.write("/// The text with the line ends of the C# source files (CR LF).\n")
w.write("pub fn crlf(sql: &str) -> String {\n    sql.replace('\\n', \"\\r\\n\")\n}\n\n")
for name, path, marker, where in items:
    body = lit(path, marker)
    w.write(f"/// `{path}`, `{where}`.\n")
    w.write(f'pub const {name}: &str = r#"{body}"#;\n\n')
w.close()
