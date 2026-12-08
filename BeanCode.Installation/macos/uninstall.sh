#!/bin/sh
# Removes what @PRODUCT@.pkg installed. Settings and history in ~/.beancode are kept.
#   sudo @INSTALL_DIR@/uninstall.sh
set -e
if [ "$(id -u)" != "0" ]; then
  exec sudo "$0" "$@"
fi

link="@BIN_DIR@/@COMMAND@"
if [ -L "$link" ] && [ "$(readlink "$link")" = "@INSTALL_DIR@/@COMMAND@" ]; then
  rm -f "$link"
fi
case "@INSTALL_DIR@" in
  */beancode) rm -rf "@INSTALL_DIR@" ;;
esac
for package in core cli-arm64 cli-x64; do
  pkgutil --forget "@IDENTIFIER@.$package" >/dev/null 2>&1 || true
done
echo "@PRODUCT@ has been removed. Your settings in ~/.beancode were kept."
