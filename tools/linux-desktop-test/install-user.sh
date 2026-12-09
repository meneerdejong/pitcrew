#!/usr/bin/env sh
# Run explicitly after extracting the archive at its permanent location.
set -eu
case "$0" in
    */*) script_dir=${0%/*}; [ -n "$script_dir" ] || script_dir=/ ;;
    *) script_dir=. ;;
esac
# Keep trailing newlines in the directory name so that they can be rejected.
folder=$(CDPATH= cd -- "$script_dir" && pwd -P && printf '.')
folder=${folder%.}
folder=${folder%?}
newline='
'
carriage_return=$(printf '\r')
case "$folder" in
    *"$newline"*|*"$carriage_return"*)
        printf 'The PitCrew directory must not contain a newline or carriage return.\n' >&2
        exit 1 ;;
esac
data=${XDG_DATA_HOME:-"$HOME/.local/share"}
mkdir -p "$data/applications"
destination="$data/applications/pitcrew.desktop"
temporary=$(mktemp "$data/applications/.pitcrew-desktop.XXXXXXXX")
trap 'rm -f -- "$temporary"' EXIT
trap 'exit 1' HUP INT TERM
# Desktop-entry quoting must escape backslash, quote, dollar, backtick, and percent field codes.
escaped=$(printf '%s' "$folder/pitcrew" | sed 's/\\/\\\\/g; s/"/\\"/g; s/\$/\\$/g; s/`/\\`/g; s/%/%%/g' | sed 's/\\/\\\\/g')
while IFS= read -r line; do
    case "$line" in
        Exec=*) printf 'Exec=/bin/sh "%s"\n' "$escaped" ;;
        *) printf '%s\n' "$line" ;;
    esac
done < "$folder/pitcrew.desktop" > "$temporary"
# Do not overwrite another application or the user's edits. A hard link creates
# the final entry atomically only if it is still absent, including across races.
if [ -L "$destination" ]; then
    printf 'Refusing to replace the linked menu entry: %s\n' "$destination" >&2
    exit 1
fi
if [ -e "$destination" ]; then
    if [ -f "$destination" ] && cmp -s -- "$temporary" "$destination"; then
        printf 'The PitCrew menu entry already matches: %s\n' "$destination"
        exit 0
    fi
    printf 'A different menu entry already exists; move or remove it before installing: %s\n' "$destination" >&2
    exit 1
fi
if ! ln -- "$temporary" "$destination"; then
    printf 'Could not install the menu entry without overwriting an existing file: %s\n' "$destination" >&2
    exit 1
fi
printf 'Installed the launcher in %s/applications/pitcrew.desktop\n' "$data"
# The archive cannot declare a system package. Everything but the PaintBooth demo works without this one.
if ! ldconfig -p 2>/dev/null | grep -q 'libwebkit2gtk-4.1.so.0'; then
    printf 'For the PaintBooth demo, install the system package libwebkit2gtk-4.1-0.\n'
fi
