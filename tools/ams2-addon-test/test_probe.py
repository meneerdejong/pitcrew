"""
Tests for the PitCrew probe addon (App/Ams2Addon/pitcrew_probe), in real Lua 5.3 (lupa), with the server's trimmed
Lua: what it logs about the server, and the tests its config switches on.

    python -m pytest App/tools/ams2-addon-test -q
"""
import os
import tempfile

from lupa.lua53 import LuaRuntime

PROBE = os.path.join(os.path.dirname(__file__), '..', '..', 'Ams2Addon', 'pitcrew_probe', 'pitcrew_probe.lua')

CALLBACKS = {'Tick': 1, 'EventLogged': 2, 'MemberStateChanged': 3, 'ParticipantAttributesChanged': 4,
             'SessionManagerStateChanged': 5, 'ServerStateChanged': 6}


class ProbeServer:
    """Enough of the server for the probe. KickMember takes only a refid unless kick_takes_ban; session.members
    finds nothing with pairs() (as the stock sms_stats data suggests), lookups by refid work."""

    def __init__(self, tmp, config, kick_takes_ban=False, manager_state='Idle'):
        self.lua = LuaRuntime(unpack_returned_tuples=True)
        self.log_file = os.path.join(tmp, 'probe.log')
        self.chat_all, self.chat, self.kicks, self.next = [], [], [], []
        self.clock = [0]
        self.callback = None
        g = self.lua.globals()
        s = self
        g.print = lambda *a: None
        g.Callback = self.lua.table_from(CALLBACKS)
        g.RegisterCallback = lambda fn: setattr(s, 'callback', fn)
        g.EnableCallback = lambda cb: None
        g.GetServerUptimeMs = lambda: s.clock[0]
        g.py_chat_all = lambda text: s.chat_all.append(text)
        g.py_chat = lambda refid, text: s.chat.append((refid, text))
        g.py_kick = lambda *a: s.kicks.append(tuple(a))
        g.py_next = lambda attrs: s.next.append(dict(attrs))
        g.kick_takes_ban = kick_takes_ban
        # Real Lua functions, like the server's builtins (a Python callable is userdata to Lua).
        self.lua.execute('''
            SendChatToAll = function( text ) py_chat_all( text ) end
            SendChatToMember = function( refid, text ) py_chat( refid, text ) end
            KickMember = function( refid, ban )
                if ban ~= nil and not kick_takes_ban then error( "Invalid number of arguments passed to builtin KickMember" ) end
                if ban ~= nil then py_kick( refid, ban ) else py_kick( refid ) end
            end
            SetNextSessionAttributes = function( attrs )
                py_next( attrs )
                for k, v in pairs( attrs ) do session.next_attributes[ k ] = v end
            end
            server = { state = "Starting" }
            local raw_members = {}
            session = { manager_state = "%s", attributes = { SessionState = "None" }, next_attributes = { TrackId = 1 },
                        members = setmetatable( {}, { __index = raw_members, __newindex = raw_members } ),
                        participants = {} }
            os = { clock = os.clock, date = os.date, difftime = os.difftime, getenv = os.getenv, time = os.time,
                   tmpname = os.tmpname }
        ''' % manager_state)
        with open(PROBE, encoding='utf-8') as f:
            chunk = self.lua.eval('load')(f.read(), '@pitcrew_probe.lua')
        self.lua.execute('load = nil; loadstring = nil; dofile = nil; loadfile = nil; require = nil')
        cfg = dict(config)
        cfg['log_file'] = self.log_file.replace(os.sep, '/')
        chunk(self.lua.table_from({'config': self.lua.table_from(cfg)}))

    def fire(self, *args):
        self.callback(*args)

    def at(self, ms):
        self.clock[0] = ms
        self.fire(CALLBACKS['Tick'])

    def event(self, etype, name, refid=None, pid=None, **attrs):
        ev = self.lua.table_from({'type': etype, 'name': name, 'refid': refid, 'participantid': pid,
                                  'attributes': self.lua.table_from(attrs)})
        self.fire(CALLBACKS['EventLogged'], ev)

    def join(self, refid, name):
        self.lua.execute('session.members[%d] = { refid = %d, name = "%s" }' % (refid, refid, name))
        self.fire(CALLBACKS['MemberStateChanged'], refid, 'Joining', 'Connected')

    def log(self):
        with open(self.log_file, encoding='utf-8') as f:
            return f.read()


def test_reports_what_the_trimmed_lua_has():
    with tempfile.TemporaryDirectory() as tmp:
        srv = ProbeServer(tmp, {'chat_test': False})
        log = srv.log()
        assert 'builtins present:' in log and 'SendChatToAll' in log.split('builtins present:')[1].split('\n')[0]
        assert 'builtins missing:' in log and 'AdvanceSession' in log    # not in this fake server
        assert 'load=no' in log and 'os.execute=no' in log and 'io.open=yes' in log


def test_members_pairs_against_lookup():
    with tempfile.TemporaryDirectory() as tmp:
        srv = ProbeServer(tmp, {'chat_test': False})
        srv.join(11, 'Dre')
        assert 'pairs(session.members) finds 0, lookup by refid works' in srv.log()


def test_chat_test_after_join_and_per_stage():
    with tempfile.TemporaryDirectory() as tmp:
        srv = ProbeServer(tmp, {'chat_test': True})
        srv.join(11, 'Dre')
        srv.at(14000)
        assert srv.chat_all == []
        srv.at(15000)
        assert srv.chat_all == ['PitCrew probe: a message to everyone (SendChatToAll).']
        assert srv.chat == [(11, 'PitCrew probe: a message to you only (SendChatToMember).')]
        srv.event('Session', 'StageChanged', PreviousStage='Practice1', NewStage='Race1')
        srv.event('Session', 'StageChanged', PreviousStage='Race1', NewStage='Race1')     # once per stage
        srv.at(40000)
        assert srv.chat_all[-1] == 'PitCrew probe: chat during Race1.' and len(srv.chat_all) == 2
        assert 'SendChatToAll returned without error' in srv.log()


def test_kick_test_finds_out_whether_a_ban_argument_works():
    with tempfile.TemporaryDirectory() as tmp:
        srv = ProbeServer(tmp, {'chat_test': False, 'kick_test': 'Tester'})
        srv.join(12, 'Someone else')
        srv.join(13, 'Tester')
        srv.at(20000)
        assert srv.kicks == [(13,)]                       # the ban argument failed, kicked without it
        assert 'so it takes no ban argument' in srv.log()
        srv.at(50000)
        srv.join(14, 'Tester')
        assert 'the ban did NOT hold' in srv.log()
    with tempfile.TemporaryDirectory() as tmp:
        srv = ProbeServer(tmp, {'chat_test': False, 'kick_test': 'Tester'}, kick_takes_ban=True)
        srv.join(13, 'Tester')
        srv.at(20000)
        assert srv.kicks == [(13, 60)]
        assert 'KickMember(refid, 60) on \'Tester\' returned without error' in srv.log()


def test_idle_track_is_set_at_load_and_checked_at_the_next_setup():
    with tempfile.TemporaryDirectory() as tmp:
        srv = ProbeServer(tmp, {'chat_test': False, 'idle_track': 777})
        assert srv.next == [{'TrackId': 777, 'ServerControlsTrack': 1}]
        assert 'next_attributes.TrackId now 777' in srv.log()
        srv.event('Session', 'SessionSetup', TrackId=777, GridSize=20, Flags=8)
        assert 'setting the next session while idle WORKS' in srv.log()
    with tempfile.TemporaryDirectory() as tmp:
        srv = ProbeServer(tmp, {'chat_test': False, 'idle_track': 777}, manager_state='Running')
        assert srv.next == [] and 'a session is running, not tried now' in srv.log()
        srv.lua.execute('session.manager_state = "Idle"')
        srv.event('Session', 'SessionDestroyed')
        srv.event('Session', 'SessionSetup', TrackId=5)
        assert srv.next and 'it did not take' in srv.log()


def test_impacts_and_attribute_rate_are_summed_up():
    with tempfile.TemporaryDirectory() as tmp:
        srv = ProbeServer(tmp, {'chat_test': False})
        srv.at(1)                                         # first summary: nothing yet
        for m in (40, 300, 870, 2500):
            srv.event('Participant', 'Impact', pid=1, OtherParticipantId=2, CollisionMagnitude=m)
        srv.event('Participant', 'Impact', pid=1, OtherParticipantId=-1, CollisionMagnitude=120)
        for _ in range(30):
            srv.fire(CALLBACKS['ParticipantAttributesChanged'], 1, srv.lua.table_from(['Speed', 'PositionX']))
        srv.fire(CALLBACKS['ParticipantAttributesChanged'], 2, srv.lua.table_from(['CurrentLap']))
        srv.at(60001)
        log = srv.log()
        assert 'CollisionMagnitude 870' in log and 'with the track' in log
        assert 'impacts so far: 5, highest CollisionMagnitude 2500' in log and '<3000: 1' in log
        assert 'ParticipantAttributesChanged: 31 calls in the last minute' in log and 'for 2 cars' in log
        assert 'Speed 30' in log


def test_stage_and_state_flow_is_logged():
    with tempfile.TemporaryDirectory() as tmp:
        srv = ProbeServer(tmp, {'chat_test': False})
        srv.event('Session', 'StateChanged', PreviousState='Returning', NewState='Lobby')
        srv.event('Session', 'StageChanged', PreviousStage='Race1', NewStage='Practice1')
        log = srv.log()
        assert 'event StateChanged: Returning -> Lobby' in log
        assert 'event StageChanged: Race1 -> Practice1 (session state None)' in log
