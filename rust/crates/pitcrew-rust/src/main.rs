//! PitCrew RUST desktop and recorded-session tools.
mod account;
mod broadcast;
mod ai_panel;
mod betting;
mod championship;
mod community;
mod cloud_voice;
mod coach_controls;
mod coach_mcp;
mod coaching_reports;
mod coach_management;
mod delta_sim;
mod desktop;
mod drive;
mod engineering;
mod experiments;
mod lap_view;
mod integrations;
mod garage;
mod game_window;
mod live;
mod measurements;
mod modes;
mod paint;
mod profile_sync;
mod reference;
mod resources;
mod reports;
mod sessions;
mod sound;
mod voice;
mod voice_lab;
mod updates;

use std::process::ExitCode;

const NAME: &str = "PitCrew RUST";

fn main() -> ExitCode {
    if std::env::args_os().nth(1).is_some_and(|arg| arg == "--paint-host") {
        paint::embedded::helper();
        return ExitCode::SUCCESS;
    }
    pitcrew_services::ai::CodexCli::use_native_mcp();
    let args: Vec<String> = std::env::args().skip(1).collect();
    let result = match args.first().map(String::as_str) {
        None => { reports::install_crash_handler(); desktop::run() },
        Some("--package-identity")=>{println!("{}",updates::identity());Ok(())},
        #[cfg(debug_assertions)]
        Some("--hud-demo") => desktop::hud_demo(&args[1..]),
        Some("--coach-mcp") => coach_mcp::run(&args[1..]),
        Some("delta-sim") => delta_sim::run(&args[1..]),
        Some("--version" | "version") => {
            println!("{NAME} {}", env!("CARGO_PKG_VERSION"));
            Ok(())
        }
        Some("--help" | "-h" | "help") => {
            println!("{NAME} {}\n\n  pitcrew-rust\n  pitcrew-rust delta-sim <export file> [--laps]\n  pitcrew-rust version", env!("CARGO_PKG_VERSION"));
            #[cfg(debug_assertions)]
            println!("  pitcrew-rust --hud-demo [--full] [race|drift|destruction|rally]");
            Ok(())
        }
        Some(name) => Err(format!("Unknown command {name:?}; see --help")),
    };
    match result {
        Ok(()) => ExitCode::SUCCESS,
        Err(message) => {
            eprintln!("{NAME}: {message}");
            ExitCode::FAILURE
        }
    }
}
