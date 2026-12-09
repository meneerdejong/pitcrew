-- PitCrew probe for the AMS2 Dedicated Server: answers the open questions about this server in one test evening.
-- Not for normal use. Switch it on with scripts/ams2_probe.ps1 -On, drive, read lua_output/pitcrew/probe.log,
-- then switch it off with -Off. See Docs/AMS2-PROBE-EVENING.md.
--
-- It only logs, unless its config (lua_config/pitcrew_probe_config.json after the first start) switches a test on:
--   at load       which builtins and standard functions exist (the server's Lua is trimmed)
--   joins         how many members pairs(session.members) finds, against a lookup by refid
--   chat_test     SendChatToAll and SendChatToMember after a join, and SendChatToAll in every stage
--   kick_test     KickMember(refid, 60) on the member with that name, and whether a rejoin comes back in
--   idle_track    SetNextSessionAttributes with that TrackId while no session runs, then what the next weekend loads
--   events        session, state and stage changes in order; every impact's CollisionMagnitude (spread and max)
--   every minute  how often ParticipantAttributesChanged fired, and for which attributes

local addon_storage = ...
local config = addon_storage.config or {}

local LOG_FILE = ( config.log_file or "lua_output/pitcrew/probe.log" ):gsub( "\\", "/" )
local CHAT_DELAY_MS = 15000
local STAGE_CHAT_DELAY_MS = 20000
local KICK_DELAY_MS = 20000
local SUMMARY_MS = 60000
local IMPACT_LINES = 40

local function now() return GetServerUptimeMs() end

local function log( text )
	local line = os.date( "%Y-%m-%d %H:%M:%S" ) .. "  " .. text
	print( "pitcrew_probe: " .. text )
	local f = io.open( LOG_FILE, "ab" )
	if f then
		f:write( line .. "\n" )
		f:close()
	end
end

-- ---------------------------------------------------------------- what this Lua has

local BUILTINS = { "GetBuildVersion", "GetProtocolVersion", "GetApiVersion", "GetAddonVersion", "RegisterCallback",
	"UnregisterCallback", "EnableCallback", "DisableCallback", "SavePersistentData", "GetUtcUnixTime",
	"GetServerUptimeMs", "SendChatToAll", "SendChatToMember", "KickMember", "StopSession", "ServerRestart",
	"AdvanceSession", "SetSessionAttributes", "SetNextSessionAttributes", "SetSessionAndNextAttributes",
	"GetEventLogInfo", "GetEventLogRange", "LuaLog" }

local function report_environment()
	log( "---- probe loaded, " .. tostring( _VERSION ) )
	local missing, present = {}, {}
	for _, name in ipairs( BUILTINS ) do
		if type( _ENV[ name ] ) == "function" then present[ #present + 1 ] = name else missing[ #missing + 1 ] = name end
	end
	log( "builtins present: " .. table.concat( present, " " ) )
	log( "builtins missing: " .. ( #missing > 0 and table.concat( missing, " " ) or "none" ) )
	for _, name in ipairs( { "GetBuildVersion", "GetProtocolVersion", "GetApiVersion" } ) do
		if type( _ENV[ name ] ) == "function" then
			local ok, value = pcall( _ENV[ name ] )
			log( name .. "() = " .. tostring( value ) .. ( ok and "" or " (error)" ) )
		end
	end
	local checks = {
		{ "io.open", io and io.open }, { "io.popen", io and io.popen }, { "os.execute", os and os.execute },
		{ "os.remove", os and os.remove }, { "os.rename", os and os.rename }, { "os.date", os and os.date },
		{ "os.time", os and os.time }, { "load", load }, { "require", require }, { "dofile", dofile },
		{ "coroutine", coroutine }, { "rawget", rawget }, { "rawset", rawset }, { "debug", debug },
		{ "utf8", utf8 }, { "string.pack", string and string.pack }, { "table.move", table and table.move },
	}
	local parts = {}
	for _, c in ipairs( checks ) do parts[ #parts + 1 ] = c[ 1 ] .. "=" .. ( c[ 2 ] and "yes" or "no" ) end
	log( "standard functions: " .. table.concat( parts, " " ) )
	log( "server state " .. tostring( server and server.state ) .. ", session manager "
		.. tostring( session and session.manager_state ) )
	log( "config: chat_test=" .. tostring( config.chat_test ) .. " kick_test='" .. tostring( config.kick_test or "" )
		.. "' idle_track=" .. tostring( config.idle_track or 0 ) )
end

-- ---------------------------------------------------------------- members

local function count_pairs( t )
	local n = 0
	local ok = pcall( function() for _ in pairs( t ) do n = n + 1 end end )
	return ok and n or -1
end

local function member_report( refid, why )
	local by_pairs = count_pairs( session.members )
	local found = session.members[ refid ] ~= nil
	local ok_len, len = pcall( function() return #session.members end )
	log( string.format( "%s: refid %s; pairs(session.members) finds %d, lookup by refid %s, # gives %s; "
		.. "pairs(session.participants) finds %d", why, tostring( refid ), by_pairs, found and "works" or "finds nothing",
		ok_len and tostring( len ) or "error", count_pairs( session.participants ) ) )
end

-- ---------------------------------------------------------------- scheduled tests

local due = {}            -- list of { at, fn }

local function later( ms, fn ) due[ #due + 1 ] = { at = now() + ms, fn = fn } end

local function chat_all( text, why )
	if type( SendChatToAll ) ~= "function" then
		log( "chat test (" .. why .. "): SendChatToAll does not exist" )
		return
	end
	local ok, err = pcall( SendChatToAll, text )
	log( "chat test (" .. why .. "): SendChatToAll " .. ( ok and "returned without error" or ( "failed: " .. tostring( err ) ) )
		.. " - did everyone see: \"" .. text .. "\"?" )
end

local kicked_at = {}      -- name -> uptime ms of the probe's kick
local stage_chat_done = {}

local function on_connected( refid )
	member_report( refid, "member connected" )
	local member = session.members[ refid ]
	local name = member and member.name or nil
	if config.chat_test then
		later( CHAT_DELAY_MS, function()
			chat_all( "PitCrew probe: a message to everyone (SendChatToAll).", "after a join" )
			local ok, err = pcall( SendChatToMember, refid, "PitCrew probe: a message to you only (SendChatToMember)." )
			log( "chat test: SendChatToMember to refid " .. tostring( refid ) .. ( ok and " returned without error" or
				( " failed: " .. tostring( err ) ) ) )
		end )
	end
	local target = config.kick_test
	if type( target ) == "string" and target ~= "" and name == target then
		if kicked_at[ name ] then
			log( string.format( "kick test: '%s' is back %.0f s after the kick with a 60 s ban%s", name,
				( now() - kicked_at[ name ] ) / 1000,
				( now() - kicked_at[ name ] < 60000 ) and " - the ban did NOT hold" or "" ) )
		else
			later( KICK_DELAY_MS, function()
				kicked_at[ name ] = now()
				local ok, err = pcall( KickMember, refid, 60 )
				log( "kick test: KickMember(refid, 60) on '" .. name .. "' " .. ( ok and "returned without error" or
					( "failed: " .. tostring( err ) .. " (so it takes no ban argument)" ) )
					.. ". Rejoin at once: refused for 60 s means the ban works." )
				if not ok then pcall( KickMember, refid ) end
			end )
		end
	end
end

-- ---------------------------------------------------------------- next session while idle

local idle_asked = nil

local function try_idle_track( why )
	local track = tonumber( config.idle_track ) or 0
	if track == 0 then return end
	if session.manager_state == "Running" then
		log( "idle test (" .. why .. "): a session is running, not tried now" )
		return
	end
	local ok, err = pcall( SetNextSessionAttributes, { TrackId = track, ServerControlsTrack = 1 } )
	idle_asked = track
	local next_track = session.next_attributes and session.next_attributes.TrackId
	log( string.format( "idle test (%s): SetNextSessionAttributes TrackId=%s %s; next_attributes.TrackId now %s",
		why, tostring( track ), ok and "returned without error" or ( "failed: " .. tostring( err ) ), tostring( next_track ) ) )
end

-- ---------------------------------------------------------------- events

local impacts = { n = 0, max = 0, lines = 0, buckets = {} }
local BUCKETS = { 100, 250, 500, 1000, 3000, 10000 }

local function bucket_of( m )
	for _, top in ipairs( BUCKETS ) do if m < top then return "<" .. top end end
	return ">=10000"
end

local function on_event( event )
	local a = event.attributes or {}
	local name = event.name
	if event.type == "Session" then
		if name == "SessionSetup" then
			log( "event SessionSetup: TrackId " .. tostring( a.TrackId ) .. ", GridSize " .. tostring( a.GridSize )
				.. ", Flags " .. tostring( a.Flags ) )
			if idle_asked then
				log( "idle test: asked TrackId " .. idle_asked .. ", this weekend loads " .. tostring( a.TrackId )
					.. ( a.TrackId == idle_asked and " - setting the next session while idle WORKS" or " - it did not take" ) )
				idle_asked = nil
			end
		elseif name == "StageChanged" then
			log( "event StageChanged: " .. tostring( a.PreviousStage ) .. " -> " .. tostring( a.NewStage )
				.. " (session state " .. tostring( session.attributes and session.attributes.SessionState ) .. ")" )
			local stage = tostring( a.NewStage )
			if config.chat_test and not stage_chat_done[ stage ] then
				stage_chat_done[ stage ] = true
				later( STAGE_CHAT_DELAY_MS, function()
					chat_all( "PitCrew probe: chat during " .. stage .. ".", "in " .. stage )
				end )
			end
		elseif name == "StateChanged" then
			log( "event StateChanged: " .. tostring( a.PreviousState ) .. " -> " .. tostring( a.NewState ) )
			if a.NewState == "Lobby" then stage_chat_done = {} end
		elseif name == "SessionDestroyed" then
			log( "event SessionDestroyed" )
			try_idle_track( "after SessionDestroyed" )
		else
			log( "event " .. tostring( name ) )
		end
	elseif event.type == "Participant" and name == "Impact" then
		local m = tonumber( a.CollisionMagnitude ) or 0
		impacts.n = impacts.n + 1
		if m > impacts.max then impacts.max = m end
		local b = bucket_of( m )
		impacts.buckets[ b ] = ( impacts.buckets[ b ] or 0 ) + 1
		if impacts.lines < IMPACT_LINES then
			impacts.lines = impacts.lines + 1
			log( string.format( "impact: car %s with %s, CollisionMagnitude %s", tostring( event.participantid ),
				( a.OtherParticipantId == -1 ) and "the track" or ( "car " .. tostring( a.OtherParticipantId ) ), tostring( m ) ) )
		end
	elseif event.type == "Player" and name == "PlayerLeft" then
		log( "event PlayerLeft: refid " .. tostring( event.refid ) .. ", reason " .. tostring( a.Reason )
			.. ", GameReasonId " .. tostring( a.GameReasonId ) )
	end
end

-- ---------------------------------------------------------------- live attribute rate

local rate = { calls = 0, cars = {}, names = {} }
local next_summary = 0

local function count_attributes( pid, changed )
	rate.calls = rate.calls + 1
	rate.cars[ pid ] = true
	if type( changed ) == "table" then
		for _, n in ipairs( changed ) do rate.names[ n ] = ( rate.names[ n ] or 0 ) + 1 end
	end
end

local function summary()
	if rate.calls > 0 then
		local list = {}
		for n, c in pairs( rate.names ) do list[ #list + 1 ] = { n = n, c = c } end
		table.sort( list, function( x, y ) return x.c > y.c end )
		local top = {}
		for i = 1, math.min( 8, #list ) do top[ #top + 1 ] = list[ i ].n .. " " .. list[ i ].c end
		log( string.format( "ParticipantAttributesChanged: %d calls in the last minute (%.1f per second) for %d cars; "
			.. "most: %s", rate.calls, rate.calls / ( SUMMARY_MS / 1000 ), count_pairs( rate.cars ), table.concat( top, ", " ) ) )
	end
	if impacts.n > 0 then
		local parts = {}
		for _, top in ipairs( BUCKETS ) do
			local b = "<" .. top
			if impacts.buckets[ b ] then parts[ #parts + 1 ] = b .. ": " .. impacts.buckets[ b ] end
		end
		if impacts.buckets[ ">=10000" ] then parts[ #parts + 1 ] = ">=10000: " .. impacts.buckets[ ">=10000" ] end
		log( string.format( "impacts so far: %d, highest CollisionMagnitude %s; spread %s", impacts.n, tostring( impacts.max ),
			table.concat( parts, ", " ) ) )
	end
	rate = { calls = 0, cars = {}, names = {} }
end

-- ---------------------------------------------------------------- callbacks

local function tick()
	local t = now()
	local i = 1
	while i <= #due do
		if t >= due[ i ].at then
			local job = table.remove( due, i )
			local ok, err = pcall( job.fn )
			if not ok then log( "error in a scheduled test: " .. tostring( err ) ) end
		else
			i = i + 1
		end
	end
	if t >= next_summary then
		next_summary = t + SUMMARY_MS
		summary()
	end
end

local function callback( cb, ... )
	if cb == Callback.Tick then
		tick()
	elseif cb == Callback.EventLogged then
		on_event( ... )
	elseif cb == Callback.MemberStateChanged then
		local refid, previous, new = ...
		if new == "Connected" then on_connected( refid ) end
	elseif cb == Callback.ParticipantAttributesChanged then
		count_attributes( ... )
	elseif cb == Callback.SessionManagerStateChanged then
		local previous, new = ...
		log( "session manager: " .. tostring( previous ) .. " -> " .. tostring( new ) )
	elseif cb == Callback.ServerStateChanged then
		local previous, new = ...
		log( "server: " .. tostring( previous ) .. " -> " .. tostring( new ) )
	end
end

RegisterCallback( function( cb, ... )
	local ok, err = pcall( callback, cb, ... )
	if not ok then log( "error: " .. tostring( err ) ) end
end )
for _, name in ipairs( { "Tick", "EventLogged", "MemberStateChanged", "ParticipantAttributesChanged",
                         "SessionManagerStateChanged", "ServerStateChanged" } ) do
	if Callback[ name ] then EnableCallback( Callback[ name ] ) end
end

report_environment()
try_idle_track( "at load" )

-- EOF --
