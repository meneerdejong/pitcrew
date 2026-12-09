# PitCrew DS agent: control of the AMS2 Dedicated Server on this game PC, for the PitCrew admin page (via the API on
# Matrix) and the PitCrew app.
#
# Runs as a scheduled task at logon with highest privileges (installed by scripts\ams2_addon_install.ps1): elevated, so
# it can also stop a server that was started elevated, and it may listen on the network. Windows PowerShell 5.1.
#
# HTTP on port 9001 (config.json), only from the addresses in config.allowed (the firewall rule allows Matrix only),
# every request with header X-PitCrew-Token = config.token:
#   GET  /status                 running, pid, since, who controls the setup, last settings sync, last error
#   POST /start | /stop | /restart
#   GET  /log?lines=N            the end of the server's output (the server runs hidden; its output goes to a file)
#   POST /setup-control          {"server": true|false} -> controlGameSetup in server.cfg, then restart
#   POST /session-attributes     {"attributes": {"TrackId": 123, ...}, "restart": true} -> sessionAttributes in
#                                server.cfg (numbers only), then restart. This is how an empty server gets a new setup:
#                                set_next_attributes over the HTTP API does not change anything while the server is idle
#                                (measured 9 Oct 2026, the addon's state.json showed the old values).
# In the background:
#   - every 30 s the addon settings from the admin page (config.addon_config_url) to lua_output\pitcrew\settings.json:
#     the server's Lua cannot reach the network (no os.execute), the addon reads that file;
#   - keeps the server running when config.keep_running is true and the last command was not "stop" (a crash or a
#     reboot brings it back).
$ErrorActionPreference = 'Stop'
$AgentDir = $PSScriptRoot
$ConfigPath = Join-Path $AgentDir 'config.json'
$StatePath = Join-Path $AgentDir 'state.json'
$AgentLog = Join-Path $AgentDir 'agent.log'

function Log($text) {
    try {
        if ((Test-Path $AgentLog) -and (Get-Item $AgentLog).Length -gt 2MB) { Move-Item $AgentLog "$AgentLog.1" -Force }
        Add-Content -Path $AgentLog -Value ("{0:yyyy-MM-dd HH:mm:ss} {1}" -f (Get-Date), $text) -Encoding UTF8
    } catch { }
}

$config = Get-Content $ConfigPath -Raw | ConvertFrom-Json
$ServerDir = $config.server_dir
$Exe = Join-Path $ServerDir 'DedicatedServerCmd.exe'
$Cfg = Join-Path $ServerDir 'server.cfg'
$OutDir = Join-Path $ServerDir 'output_log'
$SettingsFile = Join-Path $ServerDir 'lua_output\pitcrew\settings.json'
$CurrentLog = Join-Path $OutDir 'ds-current.log'

$state = @{ desired = 'running'; last_sync = $null; last_error = $null; started_by_agent = $null }
if (Test-Path $StatePath) {
    try { $s = Get-Content $StatePath -Raw | ConvertFrom-Json; foreach ($p in $s.PSObject.Properties) { $state[$p.Name] = $p.Value } } catch { }
}
function Save-State { $state | ConvertTo-Json | Set-Content $StatePath -Encoding UTF8 }

# ---------------------------------------------------------------- the server process

function Get-Server { Get-Process DedicatedServerCmd -ErrorAction SilentlyContinue | Select-Object -First 1 }

function Start-Server {
    if (Get-Server) { return 'already running' }
    New-Item -ItemType Directory -Force $OutDir, (Split-Path $SettingsFile) | Out-Null
    if (Test-Path $CurrentLog) { Move-Item $CurrentLog (Join-Path $OutDir ("ds-{0:yyyyMMdd-HHmmss}.log" -f (Get-Item $CurrentLog).LastWriteTime)) -Force }
    # Old logs: keep the last 10.
    Get-ChildItem $OutDir -Filter 'ds-2*.log' | Sort-Object LastWriteTime -Descending | Select-Object -Skip 10 | Remove-Item -Force
    # cmd /c with 2>&1: the server writes INFO lines to stderr and the addon's print() to stdout; one file, in order.
    Start-Process -FilePath $env:ComSpec -WorkingDirectory $ServerDir -WindowStyle Hidden `
        -ArgumentList '/c', "`"`"$Exe`" > `"$CurrentLog`" 2>&1`""
    $state.started_by_agent = (Get-Date).ToString('o')
    Save-State
    Log 'server started'
    return 'started'
}

function Stop-Server {
    $p = Get-Server
    if (-not $p) { return 'not running' }
    $p | Stop-Process -Force
    for ($i = 0; $i -lt 20 -and (Get-Server); $i++) { Start-Sleep -Milliseconds 250 }
    Log 'server stopped'
    return 'stopped'
}

function Restart-Server {
    Stop-Server | Out-Null
    Start-Sleep -Seconds 2      # Steam lets go of the ports
    return Start-Server
}

# ---------------------------------------------------------------- server.cfg

function Read-Cfg { [IO.File]::ReadAllText($Cfg) }
function Write-Cfg($text) {
    $backupDir = Join-Path $AgentDir 'cfg-backups'
    New-Item -ItemType Directory -Force $backupDir | Out-Null
    Copy-Item $Cfg (Join-Path $backupDir ("server.cfg.{0:yyyyMMdd-HHmmss}" -f (Get-Date))) -Force
    Get-ChildItem $backupDir | Sort-Object LastWriteTime -Descending | Select-Object -Skip 20 | Remove-Item -Force
    [IO.File]::WriteAllText($Cfg, $text)      # server.cfg is ASCII with LF; kept as is
}

function Get-ControlGameSetup {
    $m = [regex]::Match((Read-Cfg), '(?m)^\s*controlGameSetup\s*:\s*(true|false)')
    if ($m.Success) { return $m.Groups[1].Value -eq 'true' } else { return $null }
}

function Set-ControlGameSetup([bool]$server) {
    $value = if ($server) { 'true' } else { 'false' }
    $text = Read-Cfg
    $new = [regex]::Replace($text, '(?m)^(\s*controlGameSetup\s*:\s*)(true|false)', "`${1}$value")
    if ($new -eq $text -and (Get-ControlGameSetup) -ne $server) { throw 'controlGameSetup not found in server.cfg' }
    Write-Cfg $new
}

function Set-SessionAttributes($attributes) {
    $text = Read-Cfg
    $start = $text.IndexOf('sessionAttributes')
    if ($start -lt 0) { throw 'sessionAttributes not found in server.cfg' }
    $end = $text.IndexOf("`n}", $start)
    if ($end -lt 0) { throw 'sessionAttributes is not closed in server.cfg' }
    $body = $text.Substring($start, $end - $start)
    foreach ($p in $attributes.PSObject.Properties) {
        $name = [string]$p.Name
        if ($name -notmatch '^[A-Za-z][A-Za-z0-9]{0,63}$') { throw "bad attribute name $name" }
        $value = 0L
        if (-not [long]::TryParse([string]$p.Value, [ref]$value)) { throw "attribute $name must be a number (server.cfg takes no names)" }
        $pattern = '(?m)^(\s*"' + $name + '"\s*:\s*)[^\r\n]*$'
        if ([regex]::IsMatch($body, $pattern)) {
            $body = [regex]::Replace($body, $pattern, "`${1}$value,")
        } else {
            $body = $body.TrimEnd() + "`n    `"$name`" : $value,"
        }
    }
    Write-Cfg ($text.Substring(0, $start) + $body + $text.Substring($end))
}

# ---------------------------------------------------------------- background work

$nextSync = Get-Date
$nextWatch = (Get-Date).AddSeconds(5)

function Sync-Settings {
    try {
        $r = Invoke-WebRequest -Uri $config.addon_config_url -UseBasicParsing -TimeoutSec 10
        $text = $r.Content
        $old = if (Test-Path $SettingsFile) { [IO.File]::ReadAllText($SettingsFile) } else { '' }
        if ($text -ne $old) {
            New-Item -ItemType Directory -Force (Split-Path $SettingsFile) | Out-Null
            [IO.File]::WriteAllText($SettingsFile, $text)
            Log 'addon settings updated'
        }
        $state.last_sync = (Get-Date).ToString('o')
    } catch {
        $state.last_error = "settings sync: $($_.Exception.Message)"
    }
}

function Watch-Server {
    if ($config.keep_running -and $state.desired -eq 'running' -and -not (Get-Server)) {
        Log 'server not running while it should: starting'
        Start-Server | Out-Null
    }
}

# ---------------------------------------------------------------- HTTP

function Send($ctx, [int]$code, $obj) {
    $json = $obj | ConvertTo-Json -Depth 6 -Compress
    $bytes = [Text.Encoding]::UTF8.GetBytes($json)
    $ctx.Response.StatusCode = $code
    $ctx.Response.ContentType = 'application/json; charset=utf-8'
    $ctx.Response.ContentLength64 = $bytes.Length
    $ctx.Response.OutputStream.Write($bytes, 0, $bytes.Length)
    $ctx.Response.Close()
}

function Read-Body($ctx) {
    if ($ctx.Request.ContentLength64 -gt 65536) { throw 'body too large' }
    $reader = New-Object IO.StreamReader($ctx.Request.InputStream, [Text.Encoding]::UTF8)
    $text = $reader.ReadToEnd()
    if ([string]::IsNullOrWhiteSpace($text)) { return New-Object PSObject }
    return $text | ConvertFrom-Json
}

function Status {
    $p = Get-Server
    $since = $null
    if ($p) { try { $since = $p.StartTime.ToString('o') } catch { } }
    return [ordered]@{
        success = $true
        running = [bool]$p
        pid = if ($p) { $p.Id } else { $null }
        since = $since
        desired = $state.desired
        keep_running = [bool]$config.keep_running
        server_controls_setup = Get-ControlGameSetup
        last_settings_sync = $state.last_sync
        last_error = $state.last_error
        agent_version = 1
    }
}

function Handle($ctx) {
    $req = $ctx.Request
    $remote = $req.RemoteEndPoint.Address
    if ($remote.IsIPv4MappedToIPv6) { $remote = $remote.MapToIPv4() }
    if (@($config.allowed) -notcontains $remote.ToString()) { Send $ctx 403 @{ success = $false; error = 'not allowed' }; return }
    if ($req.Headers['X-PitCrew-Token'] -ne $config.token) { Send $ctx 401 @{ success = $false; error = 'bad token' }; return }

    $path = $req.Url.AbsolutePath.TrimEnd('/')
    $method = $req.HttpMethod
    try {
        switch ("$method $path") {
            'GET /status' { Send $ctx 200 (Status); return }
            'POST /start' { $state.desired = 'running'; Save-State; $r = Start-Server; Send $ctx 200 @{ success = $true; result = $r }; return }
            'POST /stop' { $state.desired = 'stopped'; Save-State; $r = Stop-Server; Send $ctx 200 @{ success = $true; result = $r }; return }
            'POST /restart' { $state.desired = 'running'; Save-State; $r = Restart-Server; Send $ctx 200 @{ success = $true; result = $r }; return }
            'GET /log' {
                $lines = 100
                [int]::TryParse($req.QueryString['lines'], [ref]$lines) | Out-Null
                $lines = [Math]::Min([Math]::Max($lines, 1), 1000)
                # [string]: Get-Content adds PSPath and friends to each line, which ConvertTo-Json would send along.
                $tail = if (Test-Path $CurrentLog) { @(Get-Content $CurrentLog -Tail $lines | ForEach-Object { [string]$_ }) } else { @() }
                Send $ctx 200 @{ success = $true; lines = $tail }
                return
            }
            'POST /setup-control' {
                $body = Read-Body $ctx
                Set-ControlGameSetup ([bool]$body.server)
                $state.desired = 'running'; Save-State
                $r = Restart-Server
                Log "controlGameSetup = $([bool]$body.server)"
                Send $ctx 200 @{ success = $true; result = $r; server_controls_setup = Get-ControlGameSetup }
                return
            }
            'POST /session-attributes' {
                $body = Read-Body $ctx
                if (-not $body.attributes) { throw 'attributes missing' }
                Set-SessionAttributes $body.attributes
                Log ('sessionAttributes: ' + ($body.attributes | ConvertTo-Json -Compress))
                $r = 'saved'
                if ($body.restart) { $state.desired = 'running'; Save-State; $r = Restart-Server }
                Send $ctx 200 @{ success = $true; result = $r }
                return
            }
            default { Send $ctx 404 @{ success = $false; error = "unknown: $method $path" } }
        }
    } catch {
        $state.last_error = $_.Exception.Message
        Log "error: $($_.Exception.Message)"
        try { Send $ctx 500 @{ success = $false; error = $_.Exception.Message } } catch { }
    }
}

# ---------------------------------------------------------------- main loop

$listener = New-Object Net.HttpListener
# "+" = every interface (needs the elevated task). A test copy can use "localhost", which needs no rights.
$listenHost = if ($config.listen_host) { $config.listen_host } else { '+' }
$listener.Prefixes.Add("http://$($listenHost):$($config.port)/")
$listener.Start()
Log "agent listening on port $($config.port)"

$pending = $listener.GetContextAsync()
while ($listener.IsListening) {
    try {
        if ($pending.Wait(1000)) {
            $ctx = $pending.Result
            $pending = $listener.GetContextAsync()
            Handle $ctx
        }
        $now = Get-Date
        if ($now -ge $nextSync) { $nextSync = $now.AddSeconds(30); Sync-Settings; Save-State }
        if ($now -ge $nextWatch) { $nextWatch = $now.AddSeconds(15); Watch-Server }
    } catch {
        Log "loop: $($_.Exception.Message)"
        Start-Sleep -Seconds 1
        if ($pending.IsFaulted -or $pending.IsCanceled) { $pending = $listener.GetContextAsync() }
    }
}
