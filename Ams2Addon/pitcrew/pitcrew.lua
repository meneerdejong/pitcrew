-- PitCrew addon for the AMS2 Dedicated Server.
--
-- Hooks the server's callbacks to pitcrew_logic (race director, chat commands, track vote, welcome), reads the
-- settings from the PitCrew admin page and writes state.json for the PitCrew app.
--
-- The server's Lua is trimmed: os has only clock/date/difftime/getenv/time/tmpname (no execute, remove or rename),
-- there is no load(), but io.open works. So the addon cannot reach the network itself: the PitCrew DS agent on
-- this PC (pitcrew_ds_agent.ps1) fetches the settings and writes settings.json, and the addon reads that file every
-- few seconds. The folder is made by the installer (the addon cannot run mkdir).

local addon_storage = ...
local config = addon_storage.config or {}

local output_dir = ( config.output_dir or "lua_output/pitcrew" ):gsub( "\\", "/" )
local settings_file = output_dir .. "/settings.json"
local state_file = output_dir .. "/state.json"

local SETTINGS_INTERVAL_MS = 10000
local STATE_INTERVAL_MS = 5000

local function log( text ) print( "pitcrew: " .. text ) end

local function read_file( path )
	local f = io.open( path, "rb" )
	if not f then return nil end
	local data = f:read( "a" )
	f:close()
	return data
end

local function write_file( path, data )
	local f = io.open( path, "wb" )
	if not f then return false end
	f:write( data )
	f:close()
	return true
end

-- ---------------------------------------------------------------- environment for the logic

local logic   -- made below; send_all needs the members it saw join

-- Chat to everyone: the server's own SendChatToAll. Looping over session.members is no fallback: on AMS2 pairs() on
-- that table seems to return nothing (every count the stock sms_stats builds that way is zero, while lookups by
-- refid work). So without SendChatToAll it goes to each member the addon saw connect.
local function send_all( text )
	if type( SendChatToAll ) == "function" and pcall( SendChatToAll, text ) then return end
	for refid, _ in pairs( logic.members ) do
		SendChatToMember( refid, text )
	end
end

local env = {
	send = function( refid, text ) SendChatToMember( refid, text ) end,
	send_all = send_all,
	kick = function( refid, ban_seconds )
		-- The HTTP API documents a ban length; if this server's KickMember takes only the refid, retry without it.
		if not pcall( KickMember, refid, ban_seconds ) then KickMember( refid ) end
	end,
	set_next = function( attributes ) SetNextSessionAttributes( attributes ) end,
	now = function() return GetServerUptimeMs() end,
	track_name = function( id )
		local t = id_to_track[ id ]
		return t and t.name or nil
	end,
}

logic = pitcrew_logic.new( env )

-- ---------------------------------------------------------------- settings (written by the agent)

local last_settings_text = nil
local next_settings_at = 0

local function check_settings()
	local text = read_file( settings_file )
	if not text or #text == 0 or text == last_settings_text then return end
	last_settings_text = text
	local settings, err = pitcrew_json.decode( text )
	if type( settings ) ~= "table" then
		-- Possibly read while the agent was writing it; the next check reads it again.
		last_settings_text = nil
		log( "settings.json not readable yet: " .. tostring( err ) )
		return
	end
	logic:set_config( settings )
	log( "settings loaded" )
end

check_settings()
if not last_settings_text then
	log( "no settings yet in " .. settings_file .. " (the PitCrew DS agent writes them)" )
end

-- ---------------------------------------------------------------- state for the app

local next_state_at = 0
local last_state_text = nil
local state_write_failed = false

local function write_state()
	local snapshot = logic:snapshot()
	snapshot.server_state = server.state
	snapshot.uptime_ms = GetServerUptimeMs()   -- changes every write: shows the addon is alive
	snapshot.session_state = session.attributes and session.attributes.SessionState or nil
	local next_attributes = {}
	if session.next_attributes then
		for _, key in ipairs( { "TrackId", "VehicleClassId", "VehicleModelId", "GridSize", "MaxPlayers",
		                        "PracticeLength", "QualifyLength", "RaceLength", "OpponentDifficulty", "Flags" } ) do
			next_attributes[ key ] = session.next_attributes[ key ]
		end
	end
	snapshot.next_attributes = next_attributes
	local text = pitcrew_json.encode( snapshot )
	if text ~= last_state_text then
		-- No rename in this Lua, so written in place; the readers retry when they catch half a file.
		if write_file( state_file, text ) then
			last_state_text = text
			state_write_failed = false
		elseif not state_write_failed then
			state_write_failed = true
			log( "cannot write " .. state_file .. " (does the folder exist?)" )
		end
	end
end

-- ---------------------------------------------------------------- callbacks

local function tick()
	local now = GetServerUptimeMs()
	logic:tick()
	if now >= next_settings_at then
		next_settings_at = now + SETTINGS_INTERVAL_MS
		check_settings()
	end
	if now >= next_state_at then
		next_state_at = now + STATE_INTERVAL_MS
		write_state()
	end
end

local function remember_participant( pid )
	local p = session.participants[ pid ]
	if p then
		logic:on_participant( pid, p.attributes.RefId, p.attributes.Name, p.attributes.IsPlayer == 1 )
	end
end

local IDENTITY = { Name = true, RefId = true, IsPlayer = true }

local function identity_changed( changed )
	if type( changed ) ~= "table" then return true end
	for _, name in ipairs( changed ) do
		if IDENTITY[ name ] then return true end
	end
	return false
end

local function on_event( event )
	local a = event.attributes or {}
	local name = event.name
	if event.type == "Session" then
		if name == "SessionCreated" then
			logic:on_session_created()
		elseif name == "StageChanged" then
			logic:on_stage( a.NewStage )
		elseif name == "StateChanged" then
			logic:on_session_state( a.PreviousState, a.NewState )
		end
	elseif event.type == "Player" then
		if name == "PlayerChat" then
			logic:on_chat( event.refid, a.Message )
		elseif name == "PlayerLeft" then
			logic:on_member_left( event.refid )
		end
	elseif event.type == "Participant" then
		local pid = event.participantid
		if pid ~= nil and ( name == "ParticipantCreated" or not logic.participants[ pid ] ) then
			remember_participant( pid )
		end
		if name == "Lap" then
			logic:on_lap( pid, a.LapTime, a.CountThisLapTimes ~= 0 )
		elseif name == "Impact" then
			logic:on_impact( pid, a.OtherParticipantId, a.CollisionMagnitude or 0 )
		elseif name == "CutTrackEnd" then
			logic:on_cut( pid, a.PenaltyValue, a.PenaltyThreshold )
		end
	end
end

local function addon_callback( callback, ... )
	if callback == Callback.Tick then
		tick()
	elseif callback == Callback.EventLogged then
		on_event( ... )
	elseif callback == Callback.MemberStateChanged then
		local refid, _, new_state = ...
		if new_state == "Connected" then
			local member = session.members[ refid ]
			logic:on_member_joined( refid, member and member.name or tostring( refid ) )
		end
	elseif callback == Callback.NextSessionAttributesChanged then
		write_state()                       -- at once: the app waits for this to confirm a championship round
	elseif callback == Callback.ParticipantAttributesChanged then
		-- This fires for speed, position and lap changes of every car too; only who drives it matters here.
		local pid, changed = ...
		if not logic.participants[ pid ] or identity_changed( changed ) then remember_participant( pid ) end
	end
end

-- A callback error must not take the server down; log it and carry on.
local function safe_callback( callback, ... )
	local ok, err = pcall( addon_callback, callback, ... )
	if not ok then log( "error: " .. tostring( err ) ) end
end

RegisterCallback( safe_callback )
EnableCallback( Callback.Tick )
EnableCallback( Callback.EventLogged )
EnableCallback( Callback.MemberStateChanged )
EnableCallback( Callback.ParticipantAttributesChanged )
EnableCallback( Callback.NextSessionAttributesChanged )
log( "loaded, settings from " .. settings_file )

-- EOF --
