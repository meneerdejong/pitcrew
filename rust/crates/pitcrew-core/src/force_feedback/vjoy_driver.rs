//! Port of `ForceFeedback/VJoyDriver.cs`.

use regex::Regex;
use std::sync::OnceLock;

/// vJoy 2.2.2.0 can take Windows down with a blue screen (10 November 2026, Station; BrunnerInnovation/vJoy issue
/// 12). Its raw device crashes in the create handler when any program opens it, or only asks for its attributes,
/// without the name of a vJoy device behind it: a file search through the device names is enough, and PitCrew does
/// not have to run. PitCrew can not repair the driver. What it can do is see afterwards that it happened (here), and
/// keep the device switched off while the force feedback is off ([`VJoyGuardScripts`]).
pub struct VJoyDriverCrash;

/// A line of the Windows System log, from the source that reports a blue screen after the restart.
/// `time`: seconds since the Unix epoch.
#[derive(Debug, Clone, PartialEq)]
pub struct SystemEvent {
    pub id: i32,
    pub time: f64,
    pub text: String,
}

/// Named: Windows itself names vjoy.sys. Likely (not named): the kind of stop and the place in the driver fit the
/// known fault. `time`: seconds since the Unix epoch.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct Finding {
    pub time: f64,
    pub named: bool,
}

impl VJoyDriverCrash {
    pub const BUGCHECK_EVENT: i32 = 1001;
    pub const RELATED_DRIVER_EVENT: i32 = 1019;

    /// The place of the fault in vjoy.sys 2.2.2.0 is +0x6093. A driver is loaded on a page boundary, so the last
    /// three hex digits of the address survive wherever Windows put it.
    const PAGE_MASK: u64 = 0xFFF;
    const FAULT_IN_PAGE: u64 = 0x093;

    /// The latest blue screen of the vJoy driver in these events, or `None`. Event 1019 names the driver, but only
    /// newer Windows versions write it; without it, event 1001 gives the kind of stop and the address.
    pub fn find<'a>(events: impl IntoIterator<Item = &'a SystemEvent>) -> Option<Finding> {
        static BUGCHECK: OnceLock<Regex> = OnceLock::new();
        let bugcheck = BUGCHECK.get_or_init(|| {
            Regex::new(r"(?i)0x0*3b\s*\(\s*0x0*c0000005\s*,\s*0x([0-9a-f]{1,16})").expect("a valid pattern")
        });

        let mut best: Option<Finding> = None;
        for event in events {
            let found = if event.id == Self::RELATED_DRIVER_EVENT && event.text.to_ascii_lowercase().contains("vjoy.sys") {
                Finding { time: event.time, named: true }
            } else if event.id == Self::BUGCHECK_EVENT
                && bugcheck
                    .captures(&event.text)
                    .and_then(|stop| u64::from_str_radix(&stop[1], 16).ok())
                    .is_some_and(|address| address & Self::PAGE_MASK == Self::FAULT_IN_PAGE)
            {
                Finding { time: event.time, named: false }
            } else {
                continue;
            };
            // The two events of one blue screen are written in the same second: the one that names the driver wins.
            let better = match best {
                None => true,
                Some(best) => found.time > best.time + 60.0 || (found.named && !best.named && found.time >= best.time - 60.0),
            };
            if better {
                best = Some(found);
            }
        }
        best
    }
}

/// The guard that keeps vJoy switched off while PitCrew's force feedback is off. A switched-off device has no raw
/// device to open, so the fault can not be reached. Switching a device needs an administrator, so two Windows tasks
/// do it as the system account; the player agrees once, when they are made. The tasks hold their whole script
/// themselves: there is no file a program could change to run something else as the system. They take nothing from
/// whoever starts them, so all a program can do with them is switch vJoy on or off.
///
///   guard  on demand: vJoy on, wait for the force helper, and off again once it is gone, however it went.
///   off    at every Windows start and on demand: vJoy off unless the force helper runs. So a blue screen, a power
///          cut or a guard that was ended does not leave vJoy on.
pub struct VJoyGuardScripts;

impl VJoyGuardScripts {
    pub const GUARD_TASK: &'static str = "PitCrew vJoy guard";
    pub const OFF_TASK: &'static str = "PitCrew vJoy off";
    pub const HELPER_PROCESS: &'static str = "PitCrew.FfbHelper";
    /// vJoy's own device under the root, any version: the guard must also switch off a version PitCrew refuses to
    /// use.
    pub const HARDWARE_ID: &'static str = r"root\VID_1234&PID_BEAD";
    pub const WAIT_FOR_HELPER_SECONDS: i32 = 90;

    /// The functions every script starts with: the device, the helper, whether the device is on, and switching it
    /// off.
    fn find() -> String {
        [
            "function Dev { Get-PnpDevice -Class HIDClass -ErrorAction SilentlyContinue | Where-Object { $_.InstanceId -like 'ROOT\\*' -and (@($_.HardwareID) -like '",
            Self::HARDWARE_ID,
            "*') } }\n",
            "function Helper { [bool](Get-Process -Name '",
            Self::HELPER_PROCESS,
            "' -ErrorAction SilentlyContinue) }\n",
            "function IsOn { [bool](Dev | Where-Object { $_.Status -eq 'OK' }) }\n",
            // A game that still holds the virtual wheel can refuse the switch-off: keep trying, and stop if the
            // helper is back.
            "function Off { for ($i = 0; $i -lt 180 -and (IsOn) -and -not (Helper); $i++) { Dev | Disable-PnpDevice -Confirm:$false -ErrorAction SilentlyContinue; if (IsOn) { Start-Sleep -Seconds 10 } } }\n",
        ]
        .concat()
    }

    pub fn guard() -> String {
        [
            Self::find().as_str(),
            "if (-not (Dev)) { exit 2 }\n",
            "do {\n",
            "  Dev | Enable-PnpDevice -Confirm:$false -ErrorAction SilentlyContinue\n",
            "  $until = (Get-Date).AddSeconds(",
            Self::WAIT_FOR_HELPER_SECONDS.to_string().as_str(),
            ")\n",
            "  while (-not (Helper) -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 500 }\n",
            "  while (Helper) { Start-Sleep -Seconds 2 }\n",
            "  Off\n",
            "} while (Helper)\n",
        ]
        .concat()
    }

    pub fn off() -> String {
        Self::find() + "Off\n"
    }

    /// Run once as administrator: makes both tasks, lets every signed-in user start them, and switches vJoy off now.
    pub fn install(powershell_path: &str) -> String {
        [
            "$ErrorActionPreference = 'Stop'\n",
            "$exe = '",
            powershell_path.replace('\'', "''").as_str(),
            "'\n",
            "$who = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest\n",
            "$how = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Seconds 0)\n",
            "$guard = New-ScheduledTaskAction -Execute $exe -Argument '",
            Self::arguments(&Self::guard()).as_str(),
            "'\n",
            "$off = New-ScheduledTaskAction -Execute $exe -Argument '",
            Self::arguments(&Self::off()).as_str(),
            "'\n",
            "Register-ScheduledTask -TaskName '",
            Self::GUARD_TASK,
            "' -Action $guard -Principal $who -Settings $how -Force | Out-Null\n",
            "Register-ScheduledTask -TaskName '",
            Self::OFF_TASK,
            "' -Action $off -Principal $who -Settings $how -Trigger (New-ScheduledTaskTrigger -AtStartup) -Force | Out-Null\n",
            "$service = New-Object -ComObject Schedule.Service\n",
            "$service.Connect()\n",
            "foreach ($name in '",
            Self::GUARD_TASK,
            "', '",
            Self::OFF_TASK,
            "') {\n",
            "  $task = $service.GetFolder('\\').GetTask($name)\n",
            // Read and run for every signed-in user; changing the task stays with administrators.
            "  $task.SetSecurityDescriptor($task.GetSecurityDescriptor(4) + '(A;;GRGX;;;AU)', 0)\n",
            "}\n",
            "Start-ScheduledTask -TaskName '",
            Self::OFF_TASK,
            "'\n",
        ]
        .concat()
    }

    /// Run once as administrator: everything back as vJoy's own installation left it.
    pub fn remove() -> String {
        [
            Self::find().as_str(),
            "foreach ($name in '",
            Self::GUARD_TASK,
            "', '",
            Self::OFF_TASK,
            "') {\n",
            "  Stop-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue\n",
            "  Unregister-ScheduledTask -TaskName $name -Confirm:$false -ErrorAction SilentlyContinue\n",
            "}\n",
            "Dev | Enable-PnpDevice -Confirm:$false -ErrorAction SilentlyContinue\n",
            "if (Get-ScheduledTask -TaskName '",
            Self::GUARD_TASK,
            "' -ErrorAction SilentlyContinue) { exit 1 }\n",
        ]
        .concat()
    }

    /// PowerShell's own way to take a script on the command line whatever it holds: UTF-16, base64.
    pub fn encoded(script: &str) -> String {
        let bytes: Vec<u8> = script.encode_utf16().flat_map(u16::to_le_bytes).collect();
        base64(&bytes)
    }

    pub fn arguments(script: &str) -> String {
        format!("-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand {}", Self::encoded(script))
    }
}

/// Standard base64 with padding (the C# `Convert.ToBase64String`).
fn base64(bytes: &[u8]) -> String {
    const ALPHABET: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    let mut out = String::with_capacity(bytes.len().div_ceil(3) * 4);
    for chunk in bytes.chunks(3) {
        let group = (chunk[0] as u32) << 16 | (*chunk.get(1).unwrap_or(&0) as u32) << 8 | *chunk.get(2).unwrap_or(&0) as u32;
        out.push(ALPHABET[(group >> 18) as usize & 63] as char);
        out.push(ALPHABET[(group >> 12) as usize & 63] as char);
        out.push(if chunk.len() > 1 { ALPHABET[(group >> 6) as usize & 63] as char } else { '=' });
        out.push(if chunk.len() > 2 { ALPHABET[group as usize & 63] as char } else { '=' });
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    fn event(id: i32, time: f64, text: &str) -> SystemEvent {
        SystemEvent { id, time, text: text.to_owned() }
    }

    /// The text Windows writes for a blue screen of this kind, with the faulting address.
    fn bugcheck(address: &str) -> String {
        format!(
            "The computer has rebooted from a bugcheck.  The bugcheck was: 0x0000003b (0x00000000c0000005, {address}, \
             0xffffd00a1b2c3d40, 0x0000000000000000). A dump was saved in: C:\\WINDOWS\\MEMORY.DMP."
        )
    }

    #[test]
    fn the_blue_screen_of_vjoy_is_recognised_by_name_or_by_place() {
        // Named by Windows.
        let named = [event(1019, 1000.0, "The driver \\Driver\\vjoy caused a problem: VJOY.SYS")];
        assert_eq!(VJoyDriverCrash::find(&named), Some(Finding { time: 1000.0, named: true }));
        // Not named: the stop 0x3b with an access violation at +0x...093 in a page.
        let likely = [event(1001, 2000.0, &bugcheck("0xfffff80312346093"))];
        assert_eq!(VJoyDriverCrash::find(&likely), Some(Finding { time: 2000.0, named: false }));
        let upper = [event(1001, 2000.0, "bugcheck was: 0X3B (0XC0000005,0XFFFFF80312346093")];
        assert!(VJoyDriverCrash::find(&upper).is_some());

        // Another place, another stop, another event, another driver: not vJoy's.
        let others = [
            event(1001, 1.0, &bugcheck("0xfffff80312346094")),
            event(1001, 2.0, &bugcheck("0xfffff80312346093").replace("0x0000003b", "0x0000000a")),
            event(1001, 3.0, &bugcheck("0xfffff80312346093").replace("c0000005", "c0000006")),
            event(41, 4.0, &bugcheck("0xfffff80312346093")),
            event(1019, 5.0, "The driver nvlddmkm.sys caused a problem"),
            event(1001, 6.0, "vjoy.sys"),
        ];
        assert_eq!(VJoyDriverCrash::find(&others), None);
        assert_eq!(VJoyDriverCrash::find(&[]), None);
    }

    #[test]
    fn the_latest_blue_screen_counts_and_the_naming_event_wins_within_it() {
        let stop = bugcheck("0xfffff80312346093");
        // The two events of one blue screen, in either order: the one that names the driver.
        let pair = [event(1001, 5000.0, &stop), event(1019, 4999.0, "vjoy.sys")];
        assert_eq!(VJoyDriverCrash::find(&pair), Some(Finding { time: 4999.0, named: true }));
        let pair = [event(1019, 4999.0, "vjoy.sys"), event(1001, 5000.0, &stop)];
        assert_eq!(VJoyDriverCrash::find(&pair), Some(Finding { time: 4999.0, named: true }));

        // A later blue screen replaces an earlier one, named or not; an earlier one never replaces a later one.
        let two = [event(1019, 1000.0, "vjoy.sys"), event(1001, 9000.0, &stop)];
        assert_eq!(VJoyDriverCrash::find(&two), Some(Finding { time: 9000.0, named: false }));
        let two = [event(1001, 9000.0, &stop), event(1019, 1000.0, "vjoy.sys"), event(1001, 500.0, &stop)];
        assert_eq!(VJoyDriverCrash::find(&two), Some(Finding { time: 9000.0, named: false }));
        // Exactly a minute apart is still the same blue screen for the naming event, not for a later unnamed one.
        let edge = [event(1001, 1060.0, &stop), event(1019, 1000.0, "vjoy.sys")];
        assert_eq!(VJoyDriverCrash::find(&edge), Some(Finding { time: 1000.0, named: true }));
        let edge = [event(1001, 1000.0, &stop), event(1001, 1060.0, &stop)];
        assert_eq!(VJoyDriverCrash::find(&edge), Some(Finding { time: 1000.0, named: false }));
    }

    #[test]
    fn base64_is_what_dotnet_gives() {
        assert_eq!(base64(b""), "");
        assert_eq!(base64(b"f"), "Zg==");
        assert_eq!(base64(b"fo"), "Zm8=");
        assert_eq!(base64(b"foo"), "Zm9v");
        assert_eq!(base64(b"foobar"), "Zm9vYmFy");
        assert_eq!(base64(&[0xFB, 0xFF, 0xFE]), "+//+");
        // Convert.ToBase64String(Encoding.Unicode.GetBytes(...)) on Station, 30 November 2026.
        assert_eq!(VJoyGuardScripts::encoded("Off\n"), "TwBmAGYACgA=");
        assert_eq!(VJoyGuardScripts::encoded("é€ x"), "6QCsICAAeAA=");
        assert_eq!(
            VJoyGuardScripts::arguments("Off\n"),
            "-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand TwBmAGYACgA="
        );
    }

    #[test]
    fn the_scripts_are_the_ones_of_the_csharp() {
        let find = "function Dev { Get-PnpDevice -Class HIDClass -ErrorAction SilentlyContinue | Where-Object { $_.InstanceId -like 'ROOT\\*' -and (@($_.HardwareID) -like 'root\\VID_1234&PID_BEAD*') } }\n\
                    function Helper { [bool](Get-Process -Name 'PitCrew.FfbHelper' -ErrorAction SilentlyContinue) }\n\
                    function IsOn { [bool](Dev | Where-Object { $_.Status -eq 'OK' }) }\n\
                    function Off { for ($i = 0; $i -lt 180 -and (IsOn) -and -not (Helper); $i++) { Dev | Disable-PnpDevice -Confirm:$false -ErrorAction SilentlyContinue; if (IsOn) { Start-Sleep -Seconds 10 } } }\n";
        assert_eq!(VJoyGuardScripts::off(), format!("{find}Off\n"));
        assert_eq!(
            VJoyGuardScripts::guard(),
            format!(
                "{find}if (-not (Dev)) {{ exit 2 }}\n\
                 do {{\n  Dev | Enable-PnpDevice -Confirm:$false -ErrorAction SilentlyContinue\n  \
                 $until = (Get-Date).AddSeconds(90)\n  \
                 while (-not (Helper) -and (Get-Date) -lt $until) {{ Start-Sleep -Milliseconds 500 }}\n  \
                 while (Helper) {{ Start-Sleep -Seconds 2 }}\n  Off\n}} while (Helper)\n"
            )
        );
        assert_eq!(
            VJoyGuardScripts::remove(),
            format!(
                "{find}foreach ($name in 'PitCrew vJoy guard', 'PitCrew vJoy off') {{\n  \
                 Stop-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue\n  \
                 Unregister-ScheduledTask -TaskName $name -Confirm:$false -ErrorAction SilentlyContinue\n}}\n\
                 Dev | Enable-PnpDevice -Confirm:$false -ErrorAction SilentlyContinue\n\
                 if (Get-ScheduledTask -TaskName 'PitCrew vJoy guard' -ErrorAction SilentlyContinue) {{ exit 1 }}\n"
            )
        );

        // The installation: a quote in the path is doubled, and each task carries its whole script, encoded.
        let install = VJoyGuardScripts::install(r"C:\Program Files\Bob's\powershell.exe");
        let lines: Vec<&str> = install.lines().collect();
        assert_eq!(lines.len(), 15);
        assert_eq!(lines[0], "$ErrorActionPreference = 'Stop'");
        assert_eq!(lines[1], r"$exe = 'C:\Program Files\Bob''s\powershell.exe'");
        assert_eq!(lines[2], "$who = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest");
        assert_eq!(
            lines[3],
            "$how = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Seconds 0)"
        );
        assert_eq!(
            lines[4],
            format!("$guard = New-ScheduledTaskAction -Execute $exe -Argument '{}'", VJoyGuardScripts::arguments(&VJoyGuardScripts::guard()))
        );
        assert_eq!(
            lines[5],
            format!("$off = New-ScheduledTaskAction -Execute $exe -Argument '{}'", VJoyGuardScripts::arguments(&VJoyGuardScripts::off()))
        );
        assert_eq!(lines[6], "Register-ScheduledTask -TaskName 'PitCrew vJoy guard' -Action $guard -Principal $who -Settings $how -Force | Out-Null");
        assert_eq!(
            lines[7],
            "Register-ScheduledTask -TaskName 'PitCrew vJoy off' -Action $off -Principal $who -Settings $how -Trigger (New-ScheduledTaskTrigger -AtStartup) -Force | Out-Null"
        );
        assert_eq!(lines[8], "$service = New-Object -ComObject Schedule.Service");
        assert_eq!(lines[9], "$service.Connect()");
        assert_eq!(lines[10], "foreach ($name in 'PitCrew vJoy guard', 'PitCrew vJoy off') {");
        assert_eq!(lines[11], r"  $task = $service.GetFolder('\').GetTask($name)");
        assert_eq!(lines[12], "  $task.SetSecurityDescriptor($task.GetSecurityDescriptor(4) + '(A;;GRGX;;;AU)', 0)");
        assert_eq!(lines[13], "}");
        assert_eq!(lines[14], "Start-ScheduledTask -TaskName 'PitCrew vJoy off'");
        assert!(install.ends_with('\n'));
    }
}
