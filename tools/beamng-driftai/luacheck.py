"""Syntaxcontrole voor de Lua-bestanden van de BeamNG-koppeling, zonder Lua-interpreter.

Op deze pc staat geen Lua, en een fout in pitcrew.lua merk je pas als BeamNG hem laadt: dan
slaat het spel het hele protocol over en komt er geen telemetrie meer binnen. Dit leest de
tokens echt (strings, lange strings, commentaar) en controleert:
  - dat elk blok klopt: function/if/for/while/do/repeat met de juiste end/until, then na if
    en elseif, do na for en while;
  - dat haakjes, blokhaken en accolades in paren gaan;
  - dat elke functie die aangeroepen wordt bestaat (lokaal, een bekende BeamNG-global of
    een standaardfunctie);
  - dat een lokale functie niet gebruikt wordt voordat hij gedefinieerd is (in Lua is hij
    daar dan nil: dat gaat pas mis als die regel draait).

Draaien vanuit App/:
    python tools/beamng-driftai/luacheck.py PitCrew.Services/Integrations/BeamNG/pitcrew.lua
"""
import re
import sys

KEYWORDS = {'and', 'break', 'do', 'else', 'elseif', 'end', 'false', 'for', 'function', 'goto',
            'if', 'in', 'local', 'nil', 'not', 'or', 'repeat', 'return', 'then', 'true', 'until',
            'while'}
# Globals die het spel of Lua zelf levert.
GLOBALS = {'obj', 'input', 'electrics', 'controller', 'beamstate', 'log', 'nop', 'vec3', 'math',
           'string', 'table', 'pairs', 'ipairs', 'type', 'tostring', 'tonumber', 'pcall', 'os',
           'require', 'objectId', 'v', 'ai', 'extensions', 'wheels', 'mapmgr', 'vehiclePath',
           'next', 'select', 'unpack', 'error', 'assert', 'setmetatable', 'getmetatable', 'rawget',
           'rawset', 'print', 'guihooks', 'damageTracker', 'sensors', 'bit', 'ffi', 'dump',
           'dumps', 'clamp', 'tableSize', 'split', 'be', 'powertrain', 'partCondition'}

TOKEN = re.compile(r'''
    (?P<comment_long>--\[(?P<eq1>=*)\[.*?\](?P=eq1)\])
  | (?P<comment>--[^\n]*)
  | (?P<string_long>\[(?P<eq2>=*)\[.*?\](?P=eq2)\])
  | (?P<string>"(?:\\.|[^"\\\n])*"|'(?:\\.|[^'\\\n])*')
  | (?P<number>0[xX][0-9a-fA-F]+|\d+\.?\d*(?:[eE][+-]?\d+)?|\.\d+(?:[eE][+-]?\d+)?)
  | (?P<name>[A-Za-z_][A-Za-z0-9_]*)
  | (?P<op>\.\.\.|\.\.|==|~=|<=|>=|::|[-+*/%^#<>=(){}\[\];:,.])
  | (?P<newline>\n)
  | (?P<space>[ \t\r]+)
  | (?P<bad>.)
''', re.S | re.X)


def tokens(source):
    line = 1
    for m in TOKEN.finditer(source):
        kind = m.lastgroup
        text = m.group(0)
        if kind in ('eq1', 'eq2'):
            kind = 'comment_long' if m.group('comment_long') else 'string_long'
        if kind == 'newline':
            line += 1
            continue
        start_line = line
        line += text.count('\n')
        if kind in ('space', 'comment', 'comment_long'):
            continue
        if kind == 'string_long':
            kind = 'string'
        yield kind, text, start_line


def check(path):
    source = open(path, encoding='utf-8').read()
    toks = list(tokens(source))
    problems = []

    for kind, text, line in toks:
        if kind == 'bad':
            problems.append(f'regel {line}: onverwacht teken {text!r} (niet afgesloten string?)')

    # Blokken en haakjes.
    stack = []  # (soort, regel)
    pairs_open = {'(': ')', '[': ']', '{': '}'}
    closers = {')': '(', ']': '[', '}': '{'}
    expect = []  # 'then' of 'do' dat nog moet komen, met regel
    prev = None
    for i, (kind, text, line) in enumerate(toks):
        if kind == 'op':
            if text in pairs_open:
                stack.append((text, line))
            elif text in closers:
                if not stack or stack[-1][0] != closers[text]:
                    problems.append(f'regel {line}: {text} zonder bijbehorende {closers[text]}')
                else:
                    stack.pop()
        elif kind == 'name' and text in KEYWORDS:
            if text in ('function', 'repeat'):
                stack.append((text, line))
            elif text == 'if':
                stack.append(('if', line))
                expect.append(('then', line))
            elif text in ('while', 'for'):
                stack.append((text, line))
                expect.append(('do', line))
            elif text == 'do':
                if expect and expect[-1][0] == 'do':
                    expect.pop()  # hoort bij for/while
                else:
                    stack.append(('do', line))
            elif text == 'then':
                if not expect or expect[-1][0] != 'then':
                    problems.append(f'regel {line}: then zonder if/elseif')
                else:
                    expect.pop()
            elif text == 'elseif':
                if not stack or stack[-1][0] != 'if':
                    problems.append(f'regel {line}: elseif buiten een if')
                expect.append(('then', line))
            elif text == 'else':
                if not stack or stack[-1][0] != 'if':
                    problems.append(f'regel {line}: else buiten een if')
            elif text == 'end':
                while stack and stack[-1][0] in pairs_open:
                    problems.append(f'regel {stack[-1][1]}: {stack[-1][0]} niet gesloten voor end op regel {line}')
                    stack.pop()
                if not stack:
                    problems.append(f'regel {line}: end zonder blok')
                elif stack[-1][0] == 'repeat':
                    problems.append(f'regel {line}: end sluit een repeat (moet until zijn)')
                    stack.pop()
                else:
                    stack.pop()
            elif text == 'until':
                if not stack or stack[-1][0] != 'repeat':
                    problems.append(f'regel {line}: until zonder repeat')
                else:
                    stack.pop()
        prev = (kind, text)
    for what, line in stack:
        problems.append(f'regel {line}: {what} wordt nooit gesloten')
    for what, line in expect:
        problems.append(f'regel {line}: {what} ontbreekt')

    # Namen: wat aangeroepen wordt moet bestaan, en lokale functies moeten eerder staan.
    defined_at = {}
    for i, (kind, text, line) in enumerate(toks):
        if kind != 'name':
            continue
        before = toks[i - 1][1] if i > 0 else ''
        before2 = toks[i - 2][1] if i > 1 else ''
        if before == 'function' and before2 == 'local':
            defined_at.setdefault(text, line)
        elif before == 'local':
            defined_at.setdefault(text, line)
        elif before == ',' and any(t[1] == 'local' for t in toks[max(0, i - 12):i]):
            defined_at.setdefault(text, line)
    params = set()
    for i, (kind, text, line) in enumerate(toks):
        # parameters en for-variabelen tellen als bekend
        if kind == 'name' and i > 0 and toks[i - 1][1] in ('(', ',') and text not in KEYWORDS:
            j = i
            while j > 0 and toks[j][1] != '(':
                j -= 1
            if j > 0 and (toks[j - 1][1] == 'function' or (j > 1 and toks[j - 2][1] == 'function')):
                params.add(text)
        if kind == 'name' and i > 0 and toks[i - 1][1] in ('for', ','):
            k = i
            while k < len(toks) and toks[k][1] not in ('=', 'in', 'do'):
                k += 1
            if k < len(toks) and toks[k][1] in ('=', 'in'):
                params.add(text)
    for i, (kind, text, line) in enumerate(toks):
        if kind != 'name' or text in KEYWORDS:
            continue
        nxt = toks[i + 1][1] if i + 1 < len(toks) else ''
        before = toks[i - 1][1] if i > 0 else ''
        if nxt != '(' or before in ('.', ':', 'function'):
            continue
        if text in GLOBALS or text in params:
            continue
        if text not in defined_at:
            problems.append(f'regel {line}: {text}() wordt aangeroepen maar is nergens gedefinieerd')
        elif defined_at[text] > line and not _inside_function_defined_later(toks, i, defined_at[text]):
            problems.append(f'regel {line}: {text}() wordt gebruikt voor de definitie op regel {defined_at[text]}')
    return problems


def _inside_function_defined_later(toks, i, def_line):
    # Een aanroep in een functie die zelf pas na de definitie draait, is geen probleem; wat
    # we kunnen zien is alleen of de aanroep binnen een functielichaam staat. Op het hoogste
    # niveau (bij het laden) is een latere definitie wel fout; in een functie meestal niet
    # als die functie pas later wordt aangeroepen - maar lokale functies zijn dan nil. Daarom
    # streng: altijd een fout, behalve bij M.x = x-achtige toewijzingen onderaan.
    return False


def main():
    paths = sys.argv[1:]
    if not paths:
        print(__doc__)
        return 2
    failed = False
    for path in paths:
        problems = check(path)
        for p in problems:
            print(f'FOUT  {path}: {p}')
        if problems:
            failed = True
        else:
            print(f'OK    {path}')
    return 1 if failed else 0


if __name__ == '__main__':
    sys.exit(main())
