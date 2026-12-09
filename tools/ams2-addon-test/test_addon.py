"""
Tests for the PitCrew addon of the AMS2 Dedicated Server (App/Ams2Addon/pitcrew), in real Lua 5.3 (lupa).

    pip install lupa pytest
    python -m pytest App/tools/ams2-addon-test -q

The logic gets a fake env (chat, kick, next attributes, clock). The full addon (pitcrew.lua) is loaded with fake
server globals, the way the server loads it: the three files in order, each with addon_storage as its `...`.
"""
import json
import os
import tempfile

import pytest
from lupa.lua53 import LuaRuntime

ADDON = os.path.join(os.path.dirname(__file__), '..', '..', 'Ams2Addon', 'pitcrew')

CONFIG = {
    'welcome': {'enabled': True, 'message': 'Welcome!'},
    'director': {'enabled': True, 'race_only': True, 'ignore_ai': True, 'impact_min': 3000, 'impact_points': 1,
                 'impact_heavy': 10000, 'impact_heavy_points': 3, 'cut_points': 1, 'warn_at': 4, 'kick_at': 8,
                 'ban_minutes': 5},
    'chat': {'enabled': True, 'commands': ['help', 'rules', 'best', 'points', 'vote', 'next'], 'rules': 'Be nice.'},
    'vote': {'enabled': True, 'tracks': [111, 222, 333], 'open_from': 'Race1'},
}


def decode(pj, text):
    """pitcrew_json.decode as (value, err): Lua returns one value on success, two on failure."""
    r = pj.decode(text)
    return r if isinstance(r, tuple) else (r, None)


def read(name):
    with open(os.path.join(ADDON, name), encoding='utf-8') as f:
        return f.read()


class Harness:
    def __init__(self):
        self.lua = LuaRuntime(unpack_returned_tuples=True)
        self.lua.execute(read('pitcrew_json.lua'))
        self.lua.execute(read('pitcrew_logic.lua'))
        self.sent, self.all, self.kicks, self.next = [], [], [], []
        self.clock = [0]
        h = self
        env = self.lua.table_from({
            'send': lambda refid, text: h.sent.append((refid, text)),
            'send_all': lambda text: h.all.append(text),
            'kick': lambda refid, ban: h.kicks.append((refid, ban)),
            'set_next': lambda attrs: h.next.append(dict(attrs)),
            'now': lambda: h.clock[0],
            'track_name': lambda tid: {111: 'Interlagos', 222: 'Spa', 333: 'Monza'}.get(tid),
        })
        self.logic = self.lua.globals().pitcrew_logic.new(env)
        self.set_config(CONFIG)

    def set_config(self, cfg):
        self.logic.set_config(self.logic, decode(self.lua.globals().pitcrew_json, json.dumps(cfg))[0])

    def __getattr__(self, name):
        # logic.on_x(...) -> Logic:on_x(...)
        method = self.logic[name]
        return lambda *args: method(self.logic, *args)


@pytest.fixture
def h():
    h = Harness()
    h.on_participant(0, 11, 'Dre', True)
    h.on_participant(1, 12, 'Max', True)
    h.on_participant(2, 0, 'AI Bot', False)
    h.on_member_joined(11, 'Dre')
    h.on_member_joined(12, 'Max')
    return h


def test_json_roundtrip_and_rejects_garbage():
    lua = LuaRuntime(unpack_returned_tuples=True)
    lua.execute(read('pitcrew_json.lua'))
    pj = lua.globals().pitcrew_json
    value, err = decode(pj, '{"a": [1, 2.5, -3, true, false, null, "x\\"\\u00e9\\n"], "b": {}}')
    assert err is None
    assert list(value['a'].values())[:5] == [1, 2.5, -3, True, False]
    assert value['a'][6] == 'x"é\n'
    assert json.loads(pj.encode(lua.table_from({'n': 1, 's': 'a"b', 'l': lua.table_from([1, 2])}))) == \
        {'n': 1, 's': 'a"b', 'l': [1, 2]}
    for bad in ['', '{', '{"a":}', '[1,]', 'return os.exit()', '{"a":1} x']:
        v, e = decode(pj, bad)
        assert v is None and e


def test_welcome_after_delay(h):
    h.tick()
    assert h.sent == []
    h.clock[0] = 3000
    h.tick()
    assert sorted(h.sent) == [(11, 'Welcome!'), (12, 'Welcome!')]
    h.tick()
    assert len(h.sent) == 2


def test_director_counts_only_in_race_by_default(h):
    h.on_stage('Qualifying1')
    h.on_impact(0, 1, 20000)
    assert h.kicks == [] and h.logic.points[11] is None
    h.on_stage('Race1')
    h.on_impact(0, 1, 5000)
    assert h.logic.points[11].points == 1 and h.logic.points[12].points == 1


def test_same_collision_reported_twice_counts_once(h):
    h.on_stage('Race1')
    h.on_impact(0, 1, 5000)
    h.clock[0] = 500
    h.on_impact(1, 0, 5200)          # the other car reports it too
    assert h.logic.points[11].points == 1
    h.clock[0] = 5000
    h.on_impact(1, 0, 5200)          # a new touch later
    assert h.logic.points[11].points == 2


def test_light_touch_and_ai_get_nothing(h):
    h.on_stage('Race1')
    h.on_impact(0, 2, 1000)          # below impact_min
    assert h.logic.points[11] is None
    h.on_impact(2, 0, 5000)          # with AI: the player gets the point, the AI nothing
    assert h.logic.points[11].points == 1 and h.logic.points[0] is None


def test_warning_then_kick_with_ban(h):
    h.on_stage('Race1')
    h.on_impact(0, -1, 20000)        # heavy, into the wall: 3
    h.on_cut(0, 50, 20)              # +1 = 4: warning
    assert h.sent[-1][0] == 11 and 'warning, 4 incident points' in h.sent[-1][1] and 'Kick at 8' in h.sent[-1][1]
    h.on_cut(0, 10, 20)              # below the game's threshold: nothing
    assert h.logic.points[11].points == 4
    h.on_impact(0, -1, 20000)        # 7
    assert h.kicks == []
    h.on_cut(0, 50, 20)              # 8: kick, 5 minutes ban
    assert h.kicks == [(11, 300)]
    assert 'Dre removed after 8 incident points' in h.all[-1]
    h.on_cut(0, 50, 20)
    assert len(h.kicks) == 1


def test_kick_off_when_zero(h):
    cfg = json.loads(json.dumps(CONFIG))
    cfg['director']['kick_at'] = 0
    h.set_config(cfg)
    h.on_stage('Race1')
    for _ in range(5):
        h.on_impact(0, -1, 20000)
    assert h.kicks == [] and 'Kick at' not in h.sent[-1][1]


def test_commands(h):
    h.on_chat(11, '!help')
    assert h.sent[-1] == (11, 'Commands: !rules !best !points !vote !next')
    h.on_chat(11, '  !RULES ')
    assert h.sent[-1] == (11, 'Be nice.')
    h.on_chat(11, 'hello !rules')                    # not a command
    assert h.sent[-1] == (11, 'Be nice.') and len(h.sent) == 2
    h.on_chat(11, '!points')
    assert h.sent[-1] == (11, 'Your incident points: 0 (kick at 8)')
    h.on_chat(11, '!best')
    assert h.sent[-1] == (11, 'No laps yet.')


def test_disabled_command_is_silent(h):
    cfg = json.loads(json.dumps(CONFIG))
    cfg['chat']['commands'] = ['help']
    h.set_config(cfg)
    h.on_chat(11, '!rules')
    assert h.sent == []


def test_best_laps(h):
    h.on_stage('Qualifying1')
    h.on_lap(0, 95123, True)
    h.on_lap(1, 94000, True)
    h.on_lap(2, 96000, True)
    h.on_lap(0, 93000, False)        # invalid: ignored
    h.on_lap(3, 97000, True)
    h.on_participant(3, 13, 'Slow', True)
    h.on_chat(13, '!best')
    assert h.sent[-1] == (13, 'Best Qualifying: 1. Max 1:34.000, 2. Dre 1:35.123, 3. AI Bot 1:36.000 | you: P4 1:37.000')


def test_vote_opens_counts_and_sets_next_track(h):
    h.on_stage('Qualifying1')
    h.on_chat(11, '!vote 2')
    assert h.sent[-1] == (11, 'Voting opens in Race.')
    h.on_stage('Race1')
    assert h.all[-1] == 'Vote next track: 1 Interlagos (0), 2 Spa (0), 3 Monza (0). Type !vote <number>.'
    h.on_chat(11, '!vote 2')
    h.on_chat(12, '!next 3')
    h.on_chat(12, '!vote 2')         # changed his mind
    h.on_chat(11, '!vote 9')
    assert h.sent[-1] == (11, 'Pick a number from 1 to 3.')
    h.on_session_state('Race', 'PostRace')
    assert h.next == [{'TrackId': 222}]
    assert h.all[-1] == 'Next track: Spa (2 votes).'
    h.on_chat(11, '!vote 1')
    assert h.sent[-1] == (11, 'The vote is closed.')


def test_no_votes_no_change_and_new_round_resets(h):
    h.on_stage('Race1')
    h.on_session_state('Race', 'PostRace')
    assert h.next == []
    h.on_impact(0, -1, 20000)
    h.on_session_state('Returning', 'Lobby')
    assert h.logic.points[11] is None
    h.on_stage('Race1')
    assert h.all.count('Vote next track: 1 Interlagos (0), 2 Spa (0), 3 Monza (0). Type !vote <number>.') == 2


def test_vote_from_qualifying_opens_in_the_real_stage(h):
    # Settings say "Qualifying" (the admin page's value); AMS2 reports the stage as "Qualifying1".
    cfg = json.loads(json.dumps(CONFIG))
    cfg['vote']['open_from'] = 'Qualifying'
    h.set_config(cfg)
    h.on_stage('Practice1')
    h.on_chat(11, '!vote 1')
    assert h.sent[-1] == (11, 'Voting opens in Qualifying.')
    h.on_stage('Qualifying1')
    assert h.all[-1].startswith('Vote next track:')
    h.on_chat(11, '!vote 1')
    assert h.sent[-1] == (11, 'Vote counted: Interlagos.')


def test_stage_label():
    lua = LuaRuntime(unpack_returned_tuples=True)
    lua.execute(read('pitcrew_logic.lua'))
    label = lua.globals().pitcrew_logic.stage_label
    assert [label(s) for s in ('Practice1', 'Qualifying1', 'Race1', 'Race2', 'Qualifying')] == \
        ['Practice', 'Qualifying', 'Race', 'Race2', 'Qualifying']


def test_vote_needs_two_tracks(h):
    cfg = json.loads(json.dumps(CONFIG))
    cfg['vote']['tracks'] = [111]
    h.set_config(cfg)
    h.on_stage('Race1')
    h.on_chat(11, '!vote')
    assert h.sent[-1] == (11, 'No track vote on this server.')


# ---------------------------------------------------------------------------- the whole addon in a fake server

class FakeServer:
    """Globals the server gives addons, enough for pitcrew.lua - with the server's trimmed Lua: os has only
    clock/date/difftime/getenv/time/tmpname and there is no load() (measured on the real server, 9 Oct)."""

    def __init__(self, tmp, settings_text=None, chat_to_all=False, proxy_tables=False):
        self.lua = LuaRuntime(unpack_returned_tuples=True)
        self.tmp = tmp.replace(os.sep, '/')
        self.out = os.path.join(tmp, 'out')
        os.makedirs(self.out, exist_ok=True)            # the installer makes it; the addon cannot
        if settings_text is not None:
            self.write_settings(settings_text)
        self.chat, self.next, self.chat_all = [], [], []
        self.clock = [0]
        self.callback = None
        self.participant_reads = 0
        g = self.lua.globals()
        s = self
        g.print = lambda *a: None
        g.Callback = self.lua.table_from({'Tick': 1, 'EventLogged': 2, 'MemberStateChanged': 3,
                                          'ParticipantAttributesChanged': 4, 'NextSessionAttributesChanged': 5})
        g.RegisterCallback = lambda fn: setattr(s, 'callback', fn)
        g.EnableCallback = lambda cb: None
        g.SendChatToMember = lambda refid, text: s.chat.append((refid, text))
        if chat_to_all:
            # A real Lua function, like the server's builtins (a Python callable is userdata to Lua).
            g.py_chat_all = lambda text: s.chat_all.append(text)
            self.lua.execute('SendChatToAll = function( text ) py_chat_all( text ) end')
        g.SetNextSessionAttributes = lambda attrs: s.next.append(dict(attrs))
        g.KickMember = lambda *a: None
        g.GetServerUptimeMs = lambda: s.clock[0]
        g.id_to_track = self.lua.table_from({222: self.lua.table_from({'name': 'Spa'})})
        g.server = self.lua.table_from({'state': 'Running'})
        g.count_participant_read = lambda: setattr(s, 'participant_reads', s.participant_reads + 1)
        self.lua.execute('''
            session = { members = {}, participants = {}, attributes = { SessionState = "Lobby" },
                        next_attributes = { TrackId = 0, RaceLength = 7 } }
            -- Count every read of a participant, to see the addon skip the ones it does not need.
            local raw_participants = session.participants
            session.participants = setmetatable( {}, {
                __index = function( _, pid ) count_participant_read(); return raw_participants[ pid ] end,
                __newindex = raw_participants } )
        ''')
        if proxy_tables:
            # Like the real server (probably): lookups by key work, pairs() finds nothing.
            self.lua.execute('''
                local raw_members = session.members
                session.members = setmetatable( {}, { __index = raw_members, __newindex = raw_members } )
            ''')
        loader = self.lua.eval('load')
        self.lua.execute('''
            os = { clock = os.clock, date = os.date, difftime = os.difftime, getenv = os.getenv, time = os.time,
                   tmpname = os.tmpname }
            load = nil; loadstring = nil; dofile = nil; loadfile = nil
        ''')
        storage = self.lua.table_from({'config': self.lua.table_from({'output_dir': self.tmp + '/out'})})
        for name in ('pitcrew_json.lua', 'pitcrew_logic.lua', 'pitcrew.lua'):
            chunk = loader(read(name), '@' + name)
            chunk(storage)

    def write_settings(self, text):
        with open(os.path.join(self.out, 'settings.json'), 'w', encoding='utf-8') as f:
            f.write(text)

    def fire(self, *args):
        self.callback(*args)

    def event(self, etype, name, refid=None, pid=None, **attrs):
        ev = self.lua.table_from({'type': etype, 'name': name, 'refid': refid, 'participantid': pid,
                                  'attributes': self.lua.table_from(attrs)})
        self.fire(2, ev)

    def state(self):
        with open(os.path.join(self.out, 'state.json'), encoding='utf-8') as f:
            return json.loads(f.read())


def test_full_addon_reads_settings_and_runs():
    with tempfile.TemporaryDirectory() as tmp:
        srv = FakeServer(tmp, json.dumps(CONFIG))       # settings already there at startup
        srv.lua.execute('session.members[11] = { name = "Dre", refid = 11 }')
        srv.lua.execute('session.participants[0] = { id = 0, attributes = { RefId = 11, Name = "Dre", IsPlayer = 1 } }')
        srv.fire(3, 11, 'Joining', 'Connected')
        srv.event('Session', 'StageChanged', NewStage='Race1')
        srv.event('Participant', 'Lap', pid=0, LapTime=95000, CountThisLapTimes=1)
        srv.event('Player', 'PlayerChat', refid=11, Message='!best')
        assert srv.chat[-1] == (11, 'Best Race: 1. Dre 1:35.000')
        srv.event('Player', 'PlayerChat', refid=11, Message='!vote 2')
        srv.event('Session', 'StateChanged', PreviousState='Race', NewState='PostRace')
        assert srv.next == [{'TrackId': 222}]

        srv.clock[0] = 6000
        srv.fire(1)
        st = srv.state()
        assert st['stage'] == 'Race1' and st['next_attributes']['RaceLength'] == 7
        assert st['vote']['tracks'][1] == {'id': 222, 'name': 'Spa', 'votes': 1}
        assert ('Welcome!' in [t for _, t in srv.chat])


def test_settings_written_later_by_the_agent_are_picked_up():
    with tempfile.TemporaryDirectory() as tmp:
        srv = FakeServer(tmp)                           # no settings at startup
        srv.event('Player', 'PlayerChat', refid=11, Message='!rules')
        assert srv.chat == []
        srv.write_settings(json.dumps(CONFIG))
        srv.clock[0] = 10000
        srv.fire(1)
        srv.event('Player', 'PlayerChat', refid=11, Message='!rules')
        assert srv.chat == [(11, 'Be nice.')]
        changed = json.loads(json.dumps(CONFIG))
        changed['chat']['rules'] = 'Changed.'
        srv.write_settings(json.dumps(changed))
        srv.clock[0] = 15000
        srv.fire(1)                                     # within 10 s: not read yet
        srv.clock[0] = 20000
        srv.fire(1)
        srv.event('Player', 'PlayerChat', refid=11, Message='!rules')
        assert srv.chat[-1] == (11, 'Changed.')


def kick_config():
    cfg = json.loads(json.dumps(CONFIG))
    cfg['director'].update({'race_only': False, 'warn_at': 1, 'kick_at': 1})
    return json.dumps(cfg)


def test_broadcast_uses_send_chat_to_all():
    with tempfile.TemporaryDirectory() as tmp:
        srv = FakeServer(tmp, kick_config(), chat_to_all=True, proxy_tables=True)
        srv.lua.execute('session.members[11] = { name = "Dre", refid = 11 }')
        srv.lua.execute('session.participants[0] = { id = 0, attributes = { RefId = 11, Name = "Dre", IsPlayer = 1 } }')
        srv.fire(3, 11, 'Joining', 'Connected')
        srv.event('Participant', 'Impact', pid=0, OtherParticipantId=-1, CollisionMagnitude=20000)
        assert srv.chat_all == ['Race director: Dre removed after 3 incident points.']
        assert all('removed' not in t for _, t in srv.chat)


def test_broadcast_without_send_chat_to_all_reaches_members_seen_joining():
    # pairs(session.members) finds nobody here, as on the real server; the members the addon saw connect still hear it.
    with tempfile.TemporaryDirectory() as tmp:
        srv = FakeServer(tmp, kick_config(), proxy_tables=True)
        srv.lua.execute('session.members[11] = { name = "Dre", refid = 11 }')
        srv.lua.execute('session.members[12] = { name = "Max", refid = 12 }')
        srv.lua.execute('session.participants[0] = { id = 0, attributes = { RefId = 11, Name = "Dre", IsPlayer = 1 } }')
        srv.fire(3, 11, 'Joining', 'Connected')
        srv.fire(3, 12, 'Joining', 'Connected')
        srv.event('Participant', 'Impact', pid=0, OtherParticipantId=-1, CollisionMagnitude=20000)
        told = sorted(r for r, t in srv.chat if 'removed' in t)
        assert told == [11, 12]


def test_participant_changes_only_reread_on_identity():
    with tempfile.TemporaryDirectory() as tmp:
        srv = FakeServer(tmp, json.dumps(CONFIG))
        srv.lua.execute('session.participants[0] = { id = 0, attributes = { RefId = 11, Name = "Dre", IsPlayer = 1 } }')
        srv.fire(4, 0, srv.lua.table_from(['Name', 'RefId']))      # new car: read
        reads = srv.participant_reads
        assert reads >= 1
        for _ in range(50):
            srv.fire(4, 0, srv.lua.table_from(['Speed', 'PositionX', 'PositionY', 'PositionZ']))
        assert srv.participant_reads == reads                       # live data: not read again
        srv.fire(4, 0, srv.lua.table_from(['Name']))                # driver swap / rename: read
        assert srv.participant_reads > reads


def test_full_addon_survives_bad_settings_and_callback_errors():
    with tempfile.TemporaryDirectory() as tmp:
        srv = FakeServer(tmp, 'this is not json')
        srv.fire(1)
        srv.event('Player', 'PlayerChat', refid=99, Message='!help')    # no settings: silent, no crash
        srv.fire(2, None)                                               # broken event: caught by safe_callback
        assert srv.chat == []
