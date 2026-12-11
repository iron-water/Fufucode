#!/bin/sh
# Install or remove an extracted FuFuCode Linux package for the current user. No root needed.
#   ./install.sh [--prefix DIR]     install (or replace) into DIR, default ~/.local/lib/fufucode
#   ./install.sh --uninstall [--prefix DIR]
# User data (FUFUCODE_DATA_ROOT, default ~/.local/share/FuFuCode) is never touched here.
set -eu
src=$(dirname "$(readlink -f "$0")")
prefix=${FUFUCODE_INSTALL_DIR:-$HOME/.local/lib/fufucode}
mode=install
while [ "$#" -gt 0 ]; do
    case "$1" in
        --prefix) [ "$#" -ge 2 ] || { echo "--prefix needs a directory" >&2; exit 2; }; prefix=$2; shift 2 ;;
        --uninstall) mode=uninstall; shift ;;
        -h|--help) sed -n '2,5p' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
        *) echo "Unknown option: $1" >&2; exit 2 ;;
    esac
done
case "$prefix" in /*) ;; *) prefix=$(pwd)/$prefix ;; esac
prefix=${prefix%/}
data_home=${XDG_DATA_HOME:-$HOME/.local/share}
data_root=${FUFUCODE_DATA_ROOT:-$data_home/FuFuCode}
bin_dir=$HOME/.local/bin
desktop=$data_home/applications/fufucode.desktop
icon=$data_home/icons/hicolor/256x256/apps/fufucode.png

# Only a directory this installer created may be replaced or removed.
ours() { [ -f "$1/integrity-native.sha256.json" ] && [ -f "$1/bin/fufucode" ] && [ -f "$1/app/FuFuCode.App" ]; }

unlink_ours() {
    for name in fufucode ffc fui; do
        link=$bin_dir/$name
        if [ -L "$link" ] && [ "$(readlink "$link")" = "$prefix/bin/$name" ]; then rm -f "$link"; fi
    done
}

if [ "$mode" = uninstall ]; then
    unlink_ours
    rm -f "$desktop" "$icon"
    if [ -d "$prefix" ]; then
        ours "$prefix" || { echo "Refusing to remove $prefix: it is not a FuFuCode installation." >&2; exit 1; }
        rm -rf "$prefix"
    fi
    echo "Removed FuFuCode from $prefix. Data kept in $data_root."
    exit 0
fi

ours "$src" || { echo "Run install.sh from an extracted FuFuCode package." >&2; exit 1; }
case "$prefix/" in "${data_root%/}/"*) echo "The install directory must not be inside the data directory." >&2; exit 1 ;; esac
if [ "$src" != "$prefix" ]; then
    if [ -e "$prefix" ] && ! ours "$prefix"; then
        echo "Refusing to replace $prefix: it exists and is not a FuFuCode installation." >&2; exit 1
    fi
    mkdir -p "$(dirname "$prefix")"
    staging=$prefix.new.$$
    cp -a "$src" "$staging"
    # A running app keeps its open files; the directory swap only changes what the next launch uses.
    if [ -e "$prefix" ]; then mv "$prefix" "$prefix.old.$$"; fi
    mv "$staging" "$prefix"
    rm -rf "$prefix.old.$$"
fi
chmod +x "$prefix/bin/fufucode" "$prefix/bin/ffc" "$prefix/bin/fui" "$prefix/app/FuFuCode.App" "$prefix/cli/FuFuCode.Cli" "$prefix/fui/fui" "$prefix/host/FumoHost"

mkdir -p "$bin_dir" "$(dirname "$desktop")" "$(dirname "$icon")"
for name in fufucode ffc fui; do
    link=$bin_dir/$name
    if [ -e "$link" ] && [ ! -L "$link" ]; then echo "Skipped $link: a file that is not a link already exists." >&2; continue; fi
    ln -sfn "$prefix/bin/$name" "$link"
done
cp "$prefix/share/fufucode.png" "$icon"
cat > "$desktop" <<EOF
[Desktop Entry]
Type=Application
Name=FuFuCode
Exec="$prefix/bin/fufucode"
Icon=fufucode
Terminal=false
Categories=Development;IDE;
StartupWMClass=FuFuCode.App
EOF
command -v update-desktop-database >/dev/null 2>&1 && update-desktop-database "$(dirname "$desktop")" >/dev/null 2>&1 || true

echo "Installed FuFuCode $(sed -n 's/.*"version": *"\([^"]*\)".*/\1/p' "$prefix/app/build-info.json" | head -1) to $prefix"
case ":$PATH:" in *":$bin_dir:"*) ;; *) echo "Add $bin_dir to PATH to run fufucode, ffc and fui from a terminal." ;; esac
