//! No CLI, account, DB or network needed. Inspect the files while the CLI would see them.
use super::*;
use crate::ai::codex_cli::ProcessResult;
use crate::ai::{
    AiChatService, AiModelCatalog, AiTool, DefaultAiHost, McpLaunch, ToolSchema, ToolSet,
};
use std::sync::{Arc, Mutex};

#[derive(Default)]
struct Fake {
    prompts: Mutex<Vec<String>>,
    workspaces: Mutex<Vec<PathBuf>>,
    cleaned: Mutex<Vec<String>>,
}

impl ProcessRunner for Fake {
    fn run(
        &self,
        file: &str,
        args: &[String],
        stdin: &str,
        dir: Option<&str>,
        limit: Duration,
        cancel: Cancel,
    ) -> Result<ProcessResult, ProcessError> {
        if is_cancelled(cancel) {
            return Err(ProcessError::Cancelled);
        }
        let done = |stdout: String| {
            Ok(ProcessResult {
                exit: Some(0),
                stdout,
                stderr: String::new(),
            })
        };
        match args[0].as_str(){
            "usage"=>{
                assert_eq!(args,["usage","--json"]);
                assert_eq!(limit, PROBE);
                return done(r#"{"status":"SUCCESS"}"#.into())
            }
            "models"=>return done("noise\nmodel-a\tModel A\r\nmodel-b\tModel B\nmodel-a\tDuplicate\nbad slug\tOther\n".into()),
            "conversations"=>{
                assert_eq!(args[..3],["conversations","clean","--yes"]);
                assert!(dir.is_none() && stdin.is_empty() && cancel.is_none());
                self.cleaned.lock().unwrap().push(args[3].clone());
                return done(String::new())
            }
            _=>{}
        }
        let work = Path::new(dir.unwrap());
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            let mode = fs::metadata(work.parent().unwrap())
                .unwrap()
                .permissions()
                .mode();
            assert_eq!(mode & 0o077, 0);
        }
        self.workspaces.lock().unwrap().push(work.to_owned());
        assert_eq!(
            args[..5],
            [
                "--input-format",
                "stream-json",
                "--output-format",
                "stream-json",
                "--settings"
            ]
        );
        let settings: Value = serde_json::from_str(&args[5]).unwrap();
        assert_eq!(
            settings["permissions"]["deny"],
            json!([
                "command(*)",
                "write_file(*)",
                "read_file(*)",
                "read_url(*)",
                "execute_url(*)",
                "download_url(*)"
            ])
        );
        assert_eq!(settings["permissions"]["allow"], json!(["mcp(pitcrew/*)"]));
        assert_eq!(settings["toolPermission"], "request-review");
        assert_eq!(args[6..8], ["--disable-slash-commands", "--print-timeout"]);
        assert_eq!(stdin.lines().count(), 1);
        assert!(stdin.ends_with('\n'));
        let event: Value = serde_json::from_str(stdin).unwrap();
        assert_eq!(event["event"], "user");
        let question = event["message"]["content"].as_str().unwrap();
        self.prompts.lock().unwrap().push(question.into());
        if question.starts_with("INSTRUCTIONS:\n") {
            assert_eq!(limit, Duration::from_secs(15));
            assert_eq!(args[8..], ["1s"]);
            assert!(!work.join("AGENTS.md").exists());
            assert!(question.ends_with("\n\nQUESTION:\nNo answer"));
            return Ok(ProcessResult {
                exit: None,
                stdout: r#"{"event":"init","conversation_id":"timeout"}"#.into(),
                stderr: String::new(),
            });
        }
        assert_eq!(limit, Duration::from_secs(195));
        assert_eq!(args[8..], ["180s", "--model", "model-a"]);
        assert!(!fs::read_to_string(work.join("AGENTS.md"))
            .unwrap()
            .is_empty());
        let config = work.join(".agents/mcp_config.json");
        let reply = if question.starts_with("Fuel?") {
            let cfg: Value = serde_json::from_slice(&fs::read(config).unwrap()).unwrap();
            let log = work.parent().unwrap().join("calls.jsonl");
            assert_eq!(
                cfg,
                json!({"mcpServers":{"pitcrew":{"command":file,"args":["--db","A B/data.db","--session","17","--persona","Carlo","--lang","nl","--log",log],"timeoutSeconds":30}}})
            );
            fs::write(
                log,
                r#"{"name":"fuel","arguments":"{}","result":"3.5 L","ms":9,"failed":false}"#,
            )
            .unwrap();
            if question.contains("YOUR FIRST ANSWER:") {
                "3.5 L"
            } else {
                "42.7 L"
            }
        } else {
            assert!(!config.exists());
            if question == "Refused" {
                return done(r#"{"event":"result","result":{"status":"FAILED","error":"unavailable","conversation_id":"failed"}}"#.into());
            }
            " Good line. "
        };
        let result = json!({"event":"result","result":{"status":"SUCCESS","response":reply}});
        done(format!(
            "noise\n{{broken\n{{\"event\":\"init\",\"conversation_id\":\"one\"}}\r\n{result}\n"
        ))
    }
}

fn service(file: &tempfile::NamedTempFile) -> (AiChatService, Arc<Fake>) {
    let fake = Arc::new(Fake::default());
    let service = AiChatService::with(Arc::new(DefaultAiHost), fake.clone());
    service.configure("antigravity", None, None, None, Some("model-a"));
    service.set_antigravity_path(file.path().to_str());
    service.set_mcp_server_path(file.path().to_str());
    (service, fake)
}

#[test]
fn no_key_needed_for_status_models_and_plain_chat() {
    let file = tempfile::NamedTempFile::new().unwrap();
    let (service, fake) = service(&file);
    assert!(service.is_configured() && !service.has_api_key());
    assert_eq!(AiModelCatalog::default_model("antigravity"), "");
    assert_eq!(
        service.cli_status("antigravity", None),
        Some(State {
            installed: true,
            logged_in: true
        })
    );
    assert_eq!(
        service.fetch_models(None, None, None, None).unwrap(),
        ["model-a", "model-b"]
    );
    assert_eq!(
        service.chat("Jack", "Line?\n\"Inside?\"", None, None),
        "Good line."
    );
    assert_eq!(service.chat("Jack", "Again?", None, None), "Good line.");
    let prompts = fake.prompts.lock().unwrap();
    assert_eq!(prompts[0], "Line?\n\"Inside?\"");
    assert!(prompts[1].contains("COACH: Good line.") && prompts[1].ends_with("Again?"));
    assert_eq!(fake.cleaned.lock().unwrap()[..], ["one", "one"]);
    assert!(fake.workspaces.lock().unwrap().iter().all(|d| !d.exists()));
    drop(file);
    assert_eq!(
        service.cli_status("antigravity", None),
        Some(State {
            installed: false,
            logged_in: false
        })
    );
    assert!(service
        .fetch_models(None, None, None, None)
        .unwrap()
        .is_empty());
}

#[test]
fn mcp_results_are_used_to_check_numbers_and_retry_once() {
    let file = tempfile::NamedTempFile::new().unwrap();
    let (service, fake) = service(&file);
    let tools = ToolSet {
        tools: vec![AiTool::new(
            "fuel",
            "Fuel",
            ToolSchema::none(),
            |_| unreachable!(),
        )],
        launch: Some(Arc::new(|| {
            Ok(McpLaunch {
                db_path: "A B/data.db".into(),
                session_id: 17,
                persona: "Carlo".into(),
                lang: "nl".into(),
            })
        })),
    };
    let reply = service
        .chat_with_tools(
            "Carlo",
            "Fuel?",
            &tools,
            600,
            Some("nl"),
            None,
            true,
            None,
            true,
        )
        .unwrap();
    assert_eq!(reply.text, "3.5 L");
    assert!(!reply.failed && reply.unbacked.is_empty());
    assert_eq!((reply.rounds, reply.calls.len()), (2, 2));
    assert_eq!(reply.calls[0].name, "fuel");
    assert_eq!(service.usage().requests(), 2);
    assert_eq!(fake.cleaned.lock().unwrap()[..], ["one", "one"]);
    assert!(fake.workspaces.lock().unwrap().iter().all(|d| !d.exists()));
}

#[test]
fn failed_result_and_timeout_clean_the_right_conversation() {
    let file = tempfile::NamedTempFile::new().unwrap();
    let (service, fake) = service(&file);
    let reply = service
        .chat_with_tools(
            "Carlo",
            "Refused",
            &ToolSet::none(),
            600,
            None,
            None,
            true,
            None,
            true,
        )
        .unwrap();
    assert!(
        reply.failed
            && reply.text.contains("Antigravity")
            && reply.text.contains("FAILED unavailable")
    );
    let request = Request {
        instructions: "é".repeat(10_001),
        prompt: "No answer".into(),
        model: None,
        tools: None,
        time_limit: Duration::ZERO,
    };
    let outcome = AntigravityCli::run(&*fake, &request, "fake", None, None).unwrap();
    assert!(!outcome.ok && outcome.exit_code == -1 && outcome.error.contains("no answer"));
    assert_eq!(fake.cleaned.lock().unwrap()[..], ["failed", "timeout"]);
    assert!(fake.workspaces.lock().unwrap().iter().all(|d| !d.exists()));
}
