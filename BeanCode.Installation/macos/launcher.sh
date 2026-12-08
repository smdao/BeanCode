#!/bin/sh
# The `@COMMAND@` command, installed by @PRODUCT@.pkg as @INSTALL_DIR@/@COMMAND@ and linked from @BIN_DIR@/@COMMAND@.
# It runs the BeanCode program for this Mac with the same arguments and terminal:
#   - Apple silicon with macOS 26 or later: the Apple Intelligence edition (BeanCode.app), unless BEANCODE_PORTABLE=1
#   - otherwise: the portable program for this Mac's processor
home="${BEANCODE_HOME:-@INSTALL_DIR@}"

# sysctl, not `uname -m`: a terminal running under Rosetta reports x86_64 on Apple silicon, where only osx-arm64 is installed.
if [ "$(sysctl -n hw.optional.arm64 2>/dev/null)" = "1" ]; then rid=osx-arm64; else rid=osx-x64; fi
dir="$home/$rid"

app="$dir/BeanCode.app/Contents/MacOS/BeanCode.Cli"
darwin="$(uname -r | cut -d. -f1)"
if [ "${BEANCODE_PORTABLE:-}" != "1" ] && [ -x "$app" ] && [ "$darwin" -ge 25 ] 2>/dev/null; then
  # PWD tells the app build (which starts inside its bundle) which folder the command was typed in.
  PWD="$(pwd)"
  export PWD
  exec "$app" "$@"
fi

if [ ! -x "$dir/@COMMAND@" ]; then
  echo "@COMMAND@: the BeanCode program for this Mac is missing ($dir/@COMMAND@). Reinstall @PRODUCT@." >&2
  exit 1
fi
exec "$dir/@COMMAND@" "$@"
