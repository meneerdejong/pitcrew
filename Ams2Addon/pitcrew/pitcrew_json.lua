-- Small JSON decoder/encoder for the PitCrew addon.
--
-- The server's Lua has no JSON library, and the settings come from the network: they are parsed as data, never
-- run as code (no load()). Objects become tables, arrays become sequences, null becomes nil.

pitcrew_json = {}

local function decode_error( str, pos, msg )
	error( "pitcrew_json: " .. msg .. " at position " .. pos .. " near '" .. str:sub( pos, pos + 10 ) .. "'", 0 )
end

local function skip_ws( str, pos )
	local _, e = str:find( "^[ \n\r\t]*", pos )
	return e + 1
end

local escapes = { [ '"' ] = '"', [ "\\" ] = "\\", [ "/" ] = "/", b = "\b", f = "\f", n = "\n", r = "\r", t = "\t" }

local function utf8_char( code )
	if code < 0x80 then return string.char( code ) end
	if code < 0x800 then return string.char( 0xC0 | ( code >> 6 ), 0x80 | ( code & 0x3F ) ) end
	return string.char( 0xE0 | ( code >> 12 ), 0x80 | ( ( code >> 6 ) & 0x3F ), 0x80 | ( code & 0x3F ) )
end

local decode_value

local function decode_string( str, pos )
	local out = {}
	local i = pos + 1
	while true do
		local c = str:sub( i, i )
		if c == "" then decode_error( str, pos, "unterminated string" ) end
		if c == '"' then return table.concat( out ), i + 1 end
		if c == "\\" then
			local n = str:sub( i + 1, i + 1 )
			if n == "u" then
				local hex = str:sub( i + 2, i + 5 )
				local code = tonumber( hex, 16 )
				if not code then decode_error( str, i, "bad unicode escape" ) end
				out[ #out + 1 ] = utf8_char( code )
				i = i + 6
			elseif escapes[ n ] then
				out[ #out + 1 ] = escapes[ n ]
				i = i + 2
			else
				decode_error( str, i, "bad escape" )
			end
		else
			out[ #out + 1 ] = c
			i = i + 1
		end
	end
end

local function decode_array( str, pos )
	local result = {}
	pos = skip_ws( str, pos + 1 )
	if str:sub( pos, pos ) == "]" then return result, pos + 1 end
	while true do
		local value
		value, pos = decode_value( str, pos )
		result[ #result + 1 ] = value
		pos = skip_ws( str, pos )
		local c = str:sub( pos, pos )
		if c == "]" then return result, pos + 1 end
		if c ~= "," then decode_error( str, pos, "expected ',' or ']'" ) end
		pos = skip_ws( str, pos + 1 )
	end
end

local function decode_object( str, pos )
	local result = {}
	pos = skip_ws( str, pos + 1 )
	if str:sub( pos, pos ) == "}" then return result, pos + 1 end
	while true do
		if str:sub( pos, pos ) ~= '"' then decode_error( str, pos, "expected key" ) end
		local key
		key, pos = decode_string( str, pos )
		pos = skip_ws( str, pos )
		if str:sub( pos, pos ) ~= ":" then decode_error( str, pos, "expected ':'" ) end
		local value
		value, pos = decode_value( str, skip_ws( str, pos + 1 ) )
		result[ key ] = value
		pos = skip_ws( str, pos )
		local c = str:sub( pos, pos )
		if c == "}" then return result, pos + 1 end
		if c ~= "," then decode_error( str, pos, "expected ',' or '}'" ) end
		pos = skip_ws( str, pos + 1 )
	end
end

decode_value = function( str, pos )
	pos = skip_ws( str, pos )
	local c = str:sub( pos, pos )
	if c == "{" then return decode_object( str, pos ) end
	if c == "[" then return decode_array( str, pos ) end
	if c == '"' then return decode_string( str, pos ) end
	if str:sub( pos, pos + 3 ) == "true" then return true, pos + 4 end
	if str:sub( pos, pos + 4 ) == "false" then return false, pos + 5 end
	if str:sub( pos, pos + 3 ) == "null" then return nil, pos + 4 end
	local num = str:match( "^-?%d+%.?%d*[eE]?[-+]?%d*", pos )
	if num and #num > 0 then
		local n = tonumber( num )
		if n == nil then decode_error( str, pos, "bad number" ) end
		if math.type( n ) == "float" and n == math.floor( n ) and not num:find( "[.eE]" ) then n = math.tointeger( n ) end
		return n, pos + #num
	end
	decode_error( str, pos, "unexpected character" )
end

-- Returns value or nil, error message.
function pitcrew_json.decode( str )
	if type( str ) ~= "string" then return nil, "not a string" end
	local ok, value, pos = pcall( decode_value, str, 1 )
	if not ok then return nil, value end
	pos = skip_ws( str, pos )
	if pos <= #str then return nil, "trailing characters at " .. pos end
	return value
end

local function encode_string( s )
	return '"' .. s:gsub( '[%c"\\]', function( c )
		local map = { [ '"' ] = '\\"', [ "\\" ] = "\\\\", [ "\n" ] = "\\n", [ "\r" ] = "\\r", [ "\t" ] = "\\t" }
		return map[ c ] or string.format( "\\u%04x", c:byte() )
	end ) .. '"'
end

local function is_array( t )
	local n = 0
	for k in pairs( t ) do
		if math.type( k ) ~= "integer" or k < 1 then return false end
		n = n + 1
	end
	for i = 1, n do if t[ i ] == nil then return false end end
	return true, n
end

function pitcrew_json.encode( value )
	local t = type( value )
	if t == "nil" then return "null" end
	if t == "boolean" then return tostring( value ) end
	if t == "number" then
		if value ~= value or value == math.huge or value == -math.huge then return "null" end
		return math.type( value ) == "integer" and tostring( value ) or string.format( "%.14g", value )
	end
	if t == "string" then return encode_string( value ) end
	if t == "table" then
		local arr, n = is_array( value )
		local parts = {}
		if arr and n > 0 then
			for i = 1, n do parts[ i ] = pitcrew_json.encode( value[ i ] ) end
			return "[" .. table.concat( parts, "," ) .. "]"
		end
		local keys = {}
		for k in pairs( value ) do keys[ #keys + 1 ] = tostring( k ) end
		table.sort( keys )
		for _, k in ipairs( keys ) do
			local v = value[ k ]
			if v == nil then v = value[ tonumber( k ) ] end
			parts[ #parts + 1 ] = encode_string( k ) .. ":" .. pitcrew_json.encode( v )
		end
		return "{" .. table.concat( parts, "," ) .. "}"
	end
	return "null"
end
