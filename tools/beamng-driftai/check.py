"""Snelle controle op pitcrew_driftai.lua, zonder Lua-interpreter.

Er is op deze pc geen Lua om het bestand mee na te kijken, en een fout erin merk je
pas als BeamNG hem draait - daar kostte het een keer een "error loading vehicle".
Deze controle vangt precies dat soort fouten: verwijzingen naar instellingen die niet
(meer) bestaan, en functies die aangeroepen worden maar nergens gedefinieerd zijn.
Die fout ontstond doordat een instelling uit cfg verdween terwijl de functie die hem
gebruikte bleef staan.

Draaien vanuit App/:  python tools/beamng-driftai/check.py
"""
import io
import os
import re
import sys

LUA = os.path.join(os.path.dirname(os.path.abspath(__file__)),
                   '..', '..', 'PitCrew.Services', 'Integrations', 'BeamNG',
                   'pitcrew_driftai.lua')

# Wat het spel zelf levert; daar hoeft niets voor gedefinieerd te zijn.
BEAMNG = {
    'obj', 'input', 'electrics', 'controller', 'beamstate', 'log', 'nop', 'vec3',
    'math', 'string', 'table', 'pairs', 'ipairs', 'type', 'tostring', 'tonumber',
    'pcall', 'os', 'require', 'objectId', 'v', 'ai', 'extensions', 'wheels',
}
LITERALS = {'true', 'false', 'nil'}
# Sleutelwoorden: "pcall(function() ... end)" ziet er anders uit als een aanroep van
# iets dat "function" heet.
KEYWORDS = {'function', 'if', 'elseif', 'while', 'for', 'return', 'and', 'or', 'not',
            'then', 'do', 'end', 'local', 'in', 'repeat', 'until', 'else'}


def strip_comments(text):
    """Commentaar en tekst tussen quotes eruit.

    Anders telt een Nederlands woord als "if" in een uitleg mee, en ook de 'function'
    in bijvoorbeeld type(x) ~= 'function' - die heeft geen bijbehorende end.
    """
    text = re.sub(r'--.*', '', text)
    return re.sub(r'"[^"\n]*"|\'[^\'\n]*\'', '""', text)


def main():
    source = io.open(LUA, encoding='utf-8').read()
    code = strip_comments(source)
    problems = []

    # 1. Elke cfg.X die gebruikt wordt, moet in de cfg-tabel staan.
    block = code.split('local cfg = {', 1)[1].split('\n}', 1)[0]
    defined = set(re.findall(r'^\s*(\w+)\s*=', block, re.M))
    for name in sorted(set(re.findall(r'cfg\.(\w+)', code)) - defined):
        problems.append('cfg.%s wordt gebruikt maar staat niet in de cfg-tabel' % name)

    # 2. Elke functie die aangeroepen wordt, moet bestaan.
    known = set(re.findall(r'local function (\w+)', code))
    known |= set(re.findall(r'local (\w+)\s*=', code))
    called = set(re.findall(r'(?<![\w.:])(\w+)\(', code))
    for name in sorted(called - known - BEAMNG - KEYWORDS):
        problems.append('%s() wordt aangeroepen maar is nergens gedefinieerd' % name)

    # 3. Alles wat via M geexporteerd wordt, moet bestaan.
    for exported, value in re.findall(r'^M\.(\w+)\s*=\s*(\w+)\s*$', code, re.M):
        if value in known or value in BEAMNG or value in LITERALS or value.isdigit():
            continue
        problems.append('M.%s verwijst naar %s, dat niet bestaat' % (exported, value))

    # 4. Grove balans van blokken.
    opens = len(re.findall(r'\b(?:function|if|for|while)\b', code))
    ends = len(re.findall(r'\bend\b', code))
    if opens != ends:
        problems.append('blokken lopen niet gelijk: %d open tegen %d end' % (opens, ends))

    for problem in problems:
        print('FOUT ', problem)
    if not problems:
        print('OK    %d instellingen, %d functies, niets los' % (len(defined), len(known)))
    return 1 if problems else 0


if __name__ == '__main__':
    sys.exit(main())
