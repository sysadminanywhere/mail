#!/usr/bin/env bash
set -euo pipefail

publish_dir="$1"
version="$2"
output_dir="$3"
release_build="$4"

[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]
package_version="$version"
if [[ "$release_build" != stable ]]; then
    [[ "$release_build" =~ ^[1-9][0-9]*$ ]]
    package_version="$version~main.$release_build"
fi
test -x "$publish_dir/Mail.App"
test -f "$publish_dir/LICENSE"

stage="$(mktemp -d)"
trap 'rm -rf -- "$stage"' EXIT

install -d "$stage/DEBIAN" "$stage/usr/bin" "$stage/usr/lib/mail-desktop" \
    "$stage/usr/share/applications" "$stage/usr/share/doc/mail-desktop"
cp -a "$publish_dir/." "$stage/usr/lib/mail-desktop/"
install -m 644 "$publish_dir/LICENSE" "$stage/usr/share/doc/mail-desktop/copyright"
ln -s ../lib/mail-desktop/Mail.App "$stage/usr/bin/mail-desktop"

cat > "$stage/DEBIAN/control" <<EOF
Package: mail-desktop
Version: $package_version
Architecture: amd64
Maintainer: SysadminAnywhere
Section: mail
Priority: optional
Depends: libx11-6, libice6, libsm6, libfontconfig1, libwebkit2gtk-4.1-0, libsecret-tools, libicu74 | libicu72 | libicu76 | libicu78, libssl3t64 | libssl3, zlib1g, libstdc++6
Recommends: gnome-keyring | kwalletmanager
Homepage: https://github.com/sysadminanywhere/mail
Description: Desktop email client with a unified inbox
 Mail supports IMAP and SMTP accounts, local search, and message composition.
EOF

cat > "$stage/usr/share/applications/mail-desktop.desktop" <<'EOF'
[Desktop Entry]
Type=Application
Name=Mail
Comment=Read and send email
Exec=mail-desktop
Icon=mail
Terminal=false
Categories=Network;Email;
EOF

mkdir -p "$output_dir"
package="$output_dir/Mail-$version-linux-x64.deb"
dpkg-deb --root-owner-group --build "$stage" "$package"
test "$(dpkg-deb -f "$package" Architecture)" = amd64
test "$(dpkg-deb -f "$package" Version)" = "$package_version"
dpkg-deb -x "$package" "$stage/check"
test -x "$stage/check/usr/bin/mail-desktop"
test -f "$stage/check/usr/share/applications/mail-desktop.desktop"
