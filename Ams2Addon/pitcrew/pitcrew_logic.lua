-- PitCrew addon logic: race director, chat commands, track vote, welcome.
--
-- No server builtins in here: everything the logic does to the server goes through `env`, so the same code runs in
-- the server (pitcrew.lua) and in the tests (App/tools/ams2-addon-test). env must provide:
--   env.send( refid, text )           chat to one member
--   env.send_all( text )              chat to everyone in the session
--   env.kick( refid, ban_seconds )
--   env.set_next( attributes )        SetNextSessionAttributes
--   env.now()                         milliseconds, monotonic
--   env.track_name( track_id )        name or nil
-- Chat texts are English: players on the server come from everywhere.

pitcrew_logic = {}

-- AMS2 reports the stages as Practice1, Qualifying1 and Race1 (the stock sms_stats data shows it). "Qualifying" is
-- what the server's own attribute text says and what older settings hold, so it stays as an alias.
local STAGE_ORDER = { Practice1 = 1, Practice2 = 2, Qualifying = 3, Qualifying1 = 3, Warmup = 4, FormationLap = 5,
                      Race1 = 6, Race2 = 7 }
local IMPACT_DEDUPE_MS = 2000
local WELCOME_DELAY_MS = 3000

local Logic = {}
Logic.__index = Logic

function pitcrew_logic.new( env )
	local self = setmetatable( {}, Logic )
	self.env = env
	self.config = nil
	self:reset_session()
	self.members = {}            -- refid -> name
	self.welcome_due = {}        -- refid -> time
	return self
end

function pitcrew_logic.format_time( ms )
	if not ms or ms <= 0 then return "-" end
	local minutes = ms // 60000
	local rest = ms - minutes * 60000
	return string.format( "%d:%02d.%03d", minutes, rest // 1000, rest % 1000 )
end

-- For chat: "Qualifying1" reads as "Qualifying", "Race1" as "Race"; a second race keeps its number.
function pitcrew_logic.stage_label( stage )
	return ( tostring( stage ):gsub( "1$", "" ) )
end

function Logic:reset_session()
	self.stage = nil
	self.participants = {}       -- participant id -> { refid, name, is_player }
	self.points = {}             -- refid -> { name, points, warned, kicked }
	self.best = {}               -- stage -> participant id -> ms
	self.recent_impacts = {}     -- "a:b" -> time
	self.votes = {}              -- refid -> candidate index
	self.vote_announced = false
	self.vote_done = false
end

function Logic:set_config( config )
	if type( config ) == "table" then self.config = config end
end

function Logic:section( name )
	local c = self.config and self.config[ name ]
	return type( c ) == "table" and c or {}
end

-- ---------------------------------------------------------------- members and participants

function Logic:on_member_joined( refid, name )
	self.members[ refid ] = name
	local w = self:section( "welcome" )
	if w.enabled and type( w.message ) == "string" and w.message ~= "" then
		self.welcome_due[ refid ] = self.env.now() + WELCOME_DELAY_MS
	end
end

function Logic:on_member_left( refid )
	self.members[ refid ] = nil
	self.welcome_due[ refid ] = nil
	self.votes[ refid ] = nil
end

function Logic:on_participant( pid, refid, name, is_player )
	self.participants[ pid ] = { refid = refid, name = name, is_player = is_player and true or false }
end

function Logic:name_of_participant( pid )
	local p = self.participants[ pid ]
	return p and p.name or ( "car " .. tostring( pid ) )
end

-- ---------------------------------------------------------------- session flow

function Logic:on_session_created()
	self:reset_session()
end

function Logic:on_stage( stage )
	self.stage = stage
	self:maybe_announce_vote()
end

function Logic:on_session_state( previous, new )
	if new == "PostRace" then
		self:close_vote()
	elseif new == "Lobby" and previous ~= "None" then
		-- Back in the lobby: a new event starts, with a clean sheet for the race director and a new vote.
		local members = self.members
		self:reset_session()
		self.members = members
	end
end

function Logic:tick()
	local now = self.env.now()
	local w = self:section( "welcome" )
	for refid, due in pairs( self.welcome_due ) do
		if now >= due then
			self.welcome_due[ refid ] = nil
			if w.enabled and self.members[ refid ] then
				self.env.send( refid, w.message )
			end
		end
	end
end

-- ---------------------------------------------------------------- laps

function Logic:on_lap( pid, lap_ms, valid )
	if not valid or not lap_ms or lap_ms <= 0 or not self.stage then return end
	local stage = self.best[ self.stage ]
	if not stage then
		stage = {}
		self.best[ self.stage ] = stage
	end
	if not stage[ pid ] or lap_ms < stage[ pid ] then stage[ pid ] = lap_ms end
end

function Logic:best_list( stage )
	local list = {}
	for pid, ms in pairs( self.best[ stage ] or {} ) do
		list[ #list + 1 ] = { pid = pid, ms = ms }
	end
	table.sort( list, function( a, b ) return a.ms < b.ms end )
	return list
end

-- ---------------------------------------------------------------- race director

function Logic:director_active()
	local d = self:section( "director" )
	if not d.enabled then return false end
	if d.race_only and not ( self.stage and self.stage:find( "^Race" ) ) then return false end
	return true
end

function Logic:add_points( pid, points, reason )
	local d = self:section( "director" )
	local p = self.participants[ pid ]
	if not p or points <= 0 then return end
	if not p.is_player then return end           -- AI: nobody to warn or kick
	local refid = p.refid
	local entry = self.points[ refid ]
	if not entry then
		entry = { name = p.name, points = 0, warned = false, kicked = false }
		self.points[ refid ] = entry
	end
	if entry.kicked then return end
	entry.points = entry.points + points

	local kick_at = tonumber( d.kick_at ) or 0
	local warn_at = tonumber( d.warn_at ) or 0
	if kick_at > 0 and entry.points >= kick_at then
		entry.kicked = true
		self.env.send_all( string.format( "Race director: %s removed after %d incident points.", entry.name, entry.points ) )
		self.env.kick( refid, ( tonumber( d.ban_minutes ) or 0 ) * 60 )
	elseif warn_at > 0 and entry.points >= warn_at and not entry.warned then
		entry.warned = true
		local tail = kick_at > 0 and string.format( " Kick at %d.", kick_at ) or ""
		self.env.send( refid, string.format( "Race director: warning, %d incident points (%s).%s", entry.points, reason, tail ) )
	end
end

function Logic:on_impact( pid, other_pid, magnitude )
	if not self:director_active() then return end
	local d = self:section( "director" )
	local points = 0
	if magnitude >= ( tonumber( d.impact_heavy ) or math.huge ) then
		points = tonumber( d.impact_heavy_points ) or 0
	elseif magnitude >= ( tonumber( d.impact_min ) or math.huge ) then
		points = tonumber( d.impact_points ) or 0
	end
	if points <= 0 then return end
	if other_pid == nil or other_pid < 0 then
		-- Into the wall: only the driver himself.
		self:add_points( pid, points, "contact" )
		return
	end
	-- Both cars report the same collision, slightly differently: count a pair once per couple of seconds.
	local a, b = math.min( pid, other_pid ), math.max( pid, other_pid )
	local key = a .. ":" .. b
	local now = self.env.now()
	if self.recent_impacts[ key ] and now - self.recent_impacts[ key ] < IMPACT_DEDUPE_MS then return end
	self.recent_impacts[ key ] = now
	-- Who caused it is not known (the game says so too), so both get the points, like incident systems elsewhere.
	self:add_points( pid, points, "contact" )
	self:add_points( other_pid, points, "contact" )
end

function Logic:on_cut( pid, penalty_value, penalty_threshold )
	if not self:director_active() then return end
	local d = self:section( "director" )
	if ( penalty_threshold or 0 ) > 0 and ( penalty_value or 0 ) >= penalty_threshold then
		self:add_points( pid, tonumber( d.cut_points ) or 0, "track limits" )
	end
end

-- ---------------------------------------------------------------- vote

function Logic:vote_tracks()
	local v = self:section( "vote" )
	if not v.enabled or type( v.tracks ) ~= "table" or #v.tracks < 2 then return nil end
	return v.tracks
end

function Logic:vote_open()
	local tracks = self:vote_tracks()
	if not tracks or self.vote_done or not self.stage then return false end
	local from = STAGE_ORDER[ self:section( "vote" ).open_from or "Race1" ] or STAGE_ORDER.Race1
	return ( STAGE_ORDER[ self.stage ] or 0 ) >= from
end

function Logic:vote_counts()
	local counts = {}
	for _, choice in pairs( self.votes ) do counts[ choice ] = ( counts[ choice ] or 0 ) + 1 end
	return counts
end

function Logic:vote_line()
	local tracks = self:vote_tracks()
	local counts = self:vote_counts()
	local parts = {}
	for i, id in ipairs( tracks ) do
		parts[ #parts + 1 ] = string.format( "%d %s (%d)", i, self.env.track_name( id ) or tostring( id ), counts[ i ] or 0 )
	end
	return "Vote next track: " .. table.concat( parts, ", " ) .. ". Type !vote <number>."
end

function Logic:maybe_announce_vote()
	if self.vote_announced or not self:vote_open() then return end
	self.vote_announced = true
	self.env.send_all( self:vote_line() )
end

function Logic:close_vote()
	if self.vote_done then return end
	local tracks = self:vote_tracks()
	if not tracks then return end
	self.vote_done = true
	local counts = self:vote_counts()
	local best, best_n = nil, 0
	for i = 1, #tracks do
		if ( counts[ i ] or 0 ) > best_n then best, best_n = i, counts[ i ] end   -- a tie keeps the first in the list
	end
	if not best then return end
	local id = tracks[ best ]
	self.env.set_next( { TrackId = id } )
	self.env.send_all( string.format( "Next track: %s (%d vote%s).", self.env.track_name( id ) or tostring( id ),
		best_n, best_n == 1 and "" or "s" ) )
end

-- ---------------------------------------------------------------- chat commands

function Logic:command_enabled( name )
	local c = self:section( "chat" )
	if not c.enabled or type( c.commands ) ~= "table" then return false end
	for _, x in ipairs( c.commands ) do if x == name then return true end end
	return false
end

function Logic:on_chat( refid, message )
	if type( message ) ~= "string" then return end
	local text = message:match( "^%s*!(.-)%s*$" )
	if not text then return end
	local cmd, arg = text:lower():match( "^(%a+)%s*(.*)$" )
	if not cmd or not self:command_enabled( cmd ) then return end
	local handler = self[ "cmd_" .. cmd ]
	if handler then handler( self, refid, arg ) end
end

function Logic:cmd_help( refid )
	local list = {}
	for _, x in ipairs( self:section( "chat" ).commands or {} ) do
		if x ~= "help" and self[ "cmd_" .. x ] then list[ #list + 1 ] = "!" .. x end
	end
	self.env.send( refid, "Commands: " .. table.concat( list, " " ) )
end

function Logic:cmd_rules( refid )
	local rules = self:section( "chat" ).rules
	self.env.send( refid, ( type( rules ) == "string" and rules ~= "" ) and rules or "Race clean and have fun." )
end

function Logic:cmd_points( refid )
	local d = self:section( "director" )
	local entry = self.points[ refid ]
	local n = entry and entry.points or 0
	local kick_at = tonumber( d.kick_at ) or 0
	self.env.send( refid, string.format( "Your incident points: %d%s", n,
		kick_at > 0 and string.format( " (kick at %d)", kick_at ) or "" ) )
end

function Logic:cmd_best( refid )
	if not self.stage then
		self.env.send( refid, "No laps yet." )
		return
	end
	local list = self:best_list( self.stage )
	if #list == 0 then
		self.env.send( refid, "No valid laps yet in " .. pitcrew_logic.stage_label( self.stage ) .. "." )
		return
	end
	local parts, mine = {}, nil
	for i, e in ipairs( list ) do
		local p = self.participants[ e.pid ]
		if i <= 3 then
			parts[ #parts + 1 ] = string.format( "%d. %s %s", i, self:name_of_participant( e.pid ), pitcrew_logic.format_time( e.ms ) )
		end
		if p and p.refid == refid then mine = { pos = i, ms = e.ms } end
	end
	local line = "Best " .. pitcrew_logic.stage_label( self.stage ) .. ": " .. table.concat( parts, ", " )
	if mine and mine.pos > 3 then
		line = line .. string.format( " | you: P%d %s", mine.pos, pitcrew_logic.format_time( mine.ms ) )
	end
	self.env.send( refid, line )
end

function Logic:cmd_vote( refid, arg )
	local tracks = self:vote_tracks()
	if not tracks then
		self.env.send( refid, "No track vote on this server." )
		return
	end
	if not self:vote_open() then
		local from = self:section( "vote" ).open_from or "Race1"
		self.env.send( refid, self.vote_done and "The vote is closed."
			or ( "Voting opens in " .. pitcrew_logic.stage_label( from ) .. "." ) )
		return
	end
	local n = tonumber( arg )
	if not n then
		self.env.send( refid, self:vote_line() )
		return
	end
	n = math.tointeger( n )
	if not n or n < 1 or n > #tracks then
		self.env.send( refid, string.format( "Pick a number from 1 to %d.", #tracks ) )
		return
	end
	self.votes[ refid ] = n
	self.env.send( refid, "Vote counted: " .. ( self.env.track_name( tracks[ n ] ) or tostring( tracks[ n ] ) ) .. "." )
end

Logic.cmd_next = Logic.cmd_vote

-- ---------------------------------------------------------------- state for the app

function Logic:snapshot()
	local points = {}
	for refid, e in pairs( self.points ) do
		points[ #points + 1 ] = { refid = refid, name = e.name, points = e.points, kicked = e.kicked }
	end
	table.sort( points, function( a, b ) return a.points > b.points end )
	local counts = self:vote_counts()
	local vote = nil
	local tracks = self:vote_tracks()
	if tracks then
		vote = { open = self:vote_open(), done = self.vote_done, tracks = {} }
		for i, id in ipairs( tracks ) do
			vote.tracks[ i ] = { id = id, name = self.env.track_name( id ), votes = counts[ i ] or 0 }
		end
	end
	return { stage = self.stage, points = points, vote = vote }
end
