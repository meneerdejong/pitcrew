//! Stdio MCP entry point for Codex. The process opens an existing profile read-only.
use pitcrew_services::{
    ai::{
        json::{Encoder, Node},
        CoachTools, ToolJson, ToolSet,
    },
    joins::{analysis_users::StoreAnalysis, texts::AppTexts},
    storage::LocalTelemetryStore,
};
use serde_json::{json, Value};
use std::{
    fs::OpenOptions,
    io::{self, BufRead, Write},
    path::Path,
    sync::Arc,
    time::Instant,
};

pub fn run(args: &[String]) -> Result<(), String> {
    let arg = |key| args.windows(2).find(|a| a[0] == key).map(|p| p[1].as_str());
    let store = Arc::new(
        LocalTelemetryStore::open_for_reading(arg("--db").unwrap_or(""))
            .map_err(|e| e.to_string())?,
    );
    crate::resources::initialize_tool_language(arg("--lang").unwrap_or("en"));
    let analysis = Arc::new(StoreAnalysis::new(store.clone()));
    let coach = CoachTools::new(
        store,
        None,
        analysis.clone(),
        analysis,
        Arc::new(AppTexts),
        None,
    );
    let tools = coach.tools_for(
        arg("--persona").unwrap_or("Jack"),
        arg("--session").and_then(|v| v.parse().ok()).unwrap_or(0),
    );
    let mut log = arg("--log")
        .map(|p| {
            OpenOptions::new()
                .append(true)
                .create(true)
                .open(Path::new(p))
        })
        .transpose()
        .map_err(|e| e.to_string())?;
    serve(
        io::stdin().lock(),
        io::stdout().lock(),
        &tools,
        log.as_mut().map(|l| l as &mut dyn Write),
    )
    .map_err(|e| e.to_string())
}

fn error(id: &Value, code: i32, message: &str) -> Value {
    json!({"jsonrpc":"2.0","id":id,"error":{"code":code,"message":message}})
}

fn serve(
    mut input: impl BufRead,
    mut output: impl Write,
    tools: &ToolSet,
    mut log: Option<&mut dyn Write>,
) -> io::Result<()> {
    use std::io::Read;
    const MAX_REQUEST: u64 = 1024 * 1024;
    let mut line = Vec::new();
    loop {
        line.clear();
        let size = input
            .by_ref()
            .take(MAX_REQUEST + 1)
            .read_until(b'\n', &mut line)?;
        if size == 0 {
            break;
        }
        if size as u64 > MAX_REQUEST {
            return Err(io::Error::new(
                io::ErrorKind::InvalidData,
                "oversize MCP request",
            ));
        }
        if line.iter().all(u8::is_ascii_whitespace) {
            continue;
        }
        let reply = match serde_json::from_slice::<Value>(&line) {
            Err(_) => error(&Value::Null, -32700, "Parse error"),
            Ok(message) => {
                let id = &message["id"];
                if id.is_null() {
                    continue;
                }
                let params = &message["params"];
                let result = match message["method"].as_str().unwrap_or("") {
                    "initialize" => json!({
                        "protocolVersion":params["protocolVersion"].as_str().unwrap_or("2025-06-18"),
                        "capabilities":{"tools":{"listChanged":false}},
                        "serverInfo":{"name":"pitcrew","version":"1.0"},
                        "instructions":"PitCrew's data about the driver's sessions, read-only. Every number you say must come from these tools."
                    }),
                    "ping" => json!({}),
                    "tools/list" => json!({"tools":tools.tools.iter().map(|tool|json!({
                        "name":tool.name,"description":tool.description,"inputSchema":serde_json::from_str::<Value>(&tool.parameters.to_json(Encoder::Default)).expect("tool schema"),
                        "annotations":{"readOnlyHint":true,"openWorldHint":false}
                    })).collect::<Vec<_>>()}),
                    "tools/call" => {
                        let start = Instant::now();
                        let name = params["name"].as_str().unwrap_or("");
                        let arguments = params
                            .get("arguments")
                            .cloned()
                            .unwrap_or_else(|| json!({}))
                            .to_string();
                        let call = tools
                            .find(name)
                            .ok_or_else(|| format!("no tool '{name}'"))
                            .and_then(|tool| {
                                let input = Node::parse(&arguments).map_err(|e| e.to_string())?;
                                (tool.run)(&input)
                            });
                        let failed = call.is_err();
                        let text = call.unwrap_or_else(|e| ToolJson::error(&e));
                        if let Some(writer) = log.as_mut() {
                            writeln!(
                                writer,
                                "{}",
                                json!({"name":name,"arguments":arguments,"result":text,"ms":start.elapsed().as_millis(),"failed":failed})
                            )?;
                            writer.flush()?;
                        }
                        json!({"content":[{"type":"text","text":text}],"isError":failed})
                    }
                    method => {
                        writeln!(
                            output,
                            "{}",
                            error(id, -32601, &format!("Method not found: {method}"))
                        )?;
                        output.flush()?;
                        continue;
                    }
                };
                json!({"jsonrpc":"2.0","id":id,"result":result})
            }
        };
        writeln!(output, "{reply}")?;
        output.flush()?;
    }
    Ok(())
}
