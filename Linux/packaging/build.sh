#!/usr/bin/env bash
set -euo pipefail
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd -P)"
version="${1:-}"
if [[ ! "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+(~[A-Za-z0-9.]+)?$ ]]; then
    printf '用法：bash Linux/packaging/build.sh VERSION [OUTPUT]\n' >&2
    exit 2
fi
output="${2:-$root/artifacts/linux}"
mkdir -p -- "$output"
output="$(cd -- "$output" && pwd -P)"
stage="$(mktemp -d)"
trap 'rm -rf -- "$stage"' EXIT

cli="snnuautologin_${version}_amd64.deb"
desktop="snnuautologin-desktop_${version}_amd64.deb"
archive="SNNUAutoLogin-${version}-linux-x64.tar.gz"
assembly_version="${version%%~*}"
informational_version="${version//~/-}"
# 给 dotnet 的版本只传纯数字。带 -preview 后缀的 Version 在 SDK 10 上会让
# NuGet 的 restore 直接返回 MSB4181（「RestoreTask returned false」），
# 一个字的原因都不写。预览版的身份靠 deb 的 Version 字段和文件名体现就够了。
publish_cli() {
    dotnet publish "$root/Linux/Agent/SNNUAutoLogin.Linux.csproj" -c Release -r linux-x64 \
        --self-contained true \
        -p:PublishTrimmed=true -p:TrimMode=partial \
        -p:SuppressTrimAnalysisWarnings=true \
        -p:JsonSerializerIsReflectionEnabledByDefault=true \
        -p:DebugType=none -p:DebugSymbols=false \
        "-p:WarningsNotAsErrors=IL2026%3BIL3050" \
        "-p:Version=$assembly_version" \
        "-p:FileVersion=$assembly_version.0" -o "$stage/cli"
    rm -f "$stage/cli/createdump" "$stage/cli"/*.pdb "$stage/cli"/*.dbg
}
# runner 上偶尔会因为下载 runtime pack 失败，清一下 obj 再来一次就够了
if ! publish_cli; then
    printf 'publish 失败，清掉 obj 重试一次\n' >&2
    rm -rf "$root"/Linux/*/obj "$root"/Shared/obj
    publish_cli
fi
# 桌面端不再是 .NET 程序：界面是 Python + GTK4/libadwaita，运行时用系统自带的 python3-gi，
# 所以这里没有 dotnet publish，桌面包从 34MB 掉到几十 KB。

cli_pkg="$stage/cli-pkg"
desktop_pkg="$stage/desktop-pkg"
desktop_src="$root/Linux/DesktopGtk/snnuautologin_desktop"
app_id="cn.edu.snnu.SNNUAutoLogin"
icon_root="$root/docs/branding/icons-v2/linux/hicolor"
desktop_file="$root/Linux/packaging/$app_id.desktop"
metainfo_file="$root/Linux/packaging/$app_id.metainfo.xml"
# 自包含的 .NET 后台运行时用 dlopen 加载系统 ICU；Debian/Ubuntu 的 ICU 包名带主版本号
# （libicu74、libicu76、libicu78……），Depends 里不能写通配符。逐个列出已知版本，
# 末尾用 libicu-dev 兜底：它始终依赖当前发行版的 libicuNN，以后发行版再升 ICU 也不会把安装卡死。
icu='libicu70 | libicu72 | libicu74 | libicu76 | libicu78 | libicu-dev'
common="libc6 (>= 2.35), libgcc-s1, libstdc++6, $icu, libssl3t64, zlib1g"
mkdir -p "$cli_pkg/DEBIAN" "$cli_pkg/usr/lib/snnuautologin/cli" "$cli_pkg/usr/bin"
mkdir -p "$desktop_pkg/DEBIAN" "$desktop_pkg/usr/lib/snnuautologin/desktop" "$desktop_pkg/usr/bin" \
         "$desktop_pkg/usr/share/applications" "$desktop_pkg/usr/share/metainfo"
cp -a "$stage/cli/." "$cli_pkg/usr/lib/snnuautologin/cli/"
cp -a "$desktop_src" "$desktop_pkg/usr/lib/snnuautologin/desktop/"
find "$desktop_pkg" -name '__pycache__' -type d -prune -exec rm -rf {} +
find "$cli_pkg/usr/lib/snnuautologin/cli" "$desktop_pkg/usr/lib/snnuautologin/desktop" -type d -exec chmod 0755 {} +
find "$cli_pkg/usr/lib/snnuautologin/cli" "$desktop_pkg/usr/lib/snnuautologin/desktop" -type f -exec chmod 0644 {} +
chmod 0755 "$cli_pkg/usr/lib/snnuautologin/cli/snnuautologin"
[[ -e "$cli_pkg/usr/lib/snnuautologin/cli/createdump" ]] && chmod 0755 "$cli_pkg/usr/lib/snnuautologin/cli/createdump"
ln -s ../lib/snnuautologin/cli/snnuautologin "$cli_pkg/usr/bin/snnuautologin"
cat > "$desktop_pkg/usr/bin/snnuautologin-desktop" <<'LAUNCHER'
#!/bin/sh
# 界面是 Python + GTK4/libadwaita，用的是系统的 python3-gi，不自带运行时。
PYTHONPATH="/usr/lib/snnuautologin/desktop${PYTHONPATH:+:$PYTHONPATH}" \
    exec /usr/bin/python3 -B -m snnuautologin_desktop "$@"
LAUNCHER
chmod 0755 "$desktop_pkg/usr/bin/snnuautologin-desktop"
install -Dm644 "$root/Linux/packaging/snnuautologin.service" "$cli_pkg/usr/lib/systemd/user/snnuautologin.service"
install -Dm644 "$desktop_file" "$desktop_pkg/usr/share/applications/$app_id.desktop"
install -Dm644 "$metainfo_file" "$desktop_pkg/usr/share/metainfo/$app_id.metainfo.xml"
# 图标全部来自 docs/branding/icons-v2：9 个位图尺寸、scalable 与 3 个 symbolic，
# 文件名与 application_id 一致，装到 hicolor 主题的 apps 与 symbolic/apps。
for size in 16x16 22x22 24x24 32x32 48x48 64x64 128x128 256x256 512x512; do
    src="$icon_root/$size/apps/$app_id.png"
    [[ -f "$src" ]] || { printf '缺少图标：%s\n' "$src" >&2; exit 1; }
    install -Dm644 "$src" "$desktop_pkg/usr/share/icons/hicolor/$size/apps/$app_id.png"
done
install -Dm644 "$icon_root/scalable/apps/$app_id.svg" \
    "$desktop_pkg/usr/share/icons/hicolor/scalable/apps/$app_id.svg"
for symbolic in "$app_id-symbolic.svg" "$app_id-offline-symbolic.svg" "$app_id-error-symbolic.svg"; do
    src="$icon_root/symbolic/apps/$symbolic"
    [[ -f "$src" ]] || { printf '缺少 symbolic 图标：%s\n' "$src" >&2; exit 1; }
    install -Dm644 "$src" "$desktop_pkg/usr/share/icons/hicolor/symbolic/apps/$symbolic"
done
# 装完/卸掉后刷新 hicolor 图标缓存与 desktop 数据库；命令不存在时不影响安装。
cat > "$desktop_pkg/DEBIAN/postinst" <<'POSTINST'
#!/bin/sh
set -e
if command -v gtk-update-icon-cache >/dev/null 2>&1; then
    gtk-update-icon-cache -q -t -f /usr/share/icons/hicolor >/dev/null 2>&1 || true
fi
if command -v update-desktop-database >/dev/null 2>&1; then
    update-desktop-database -q /usr/share/applications >/dev/null 2>&1 || true
fi
POSTINST
chmod 0755 "$desktop_pkg/DEBIAN/postinst"
cp "$desktop_pkg/DEBIAN/postinst" "$desktop_pkg/DEBIAN/postrm"
cat > "$cli_pkg/DEBIAN/control" <<EOF
Package: snnuautologin
Version: $version
Architecture: amd64
Maintainer: SNNUAutoLogin contributors
Section: net
Priority: optional
Depends: $common, iproute2
Recommends: libsecret-tools
Suggests: network-manager
Description: SNNU campus network login command line and user service
EOF
cat > "$desktop_pkg/DEBIAN/control" <<EOF
Package: snnuautologin-desktop
Version: $version
Architecture: amd64
Maintainer: SNNUAutoLogin contributors
Section: net
Priority: optional
Depends: snnuautologin (= $version), python3 (>= 3.10), python3-gi (>= 3.42), gir1.2-gtk-4.0 (>= 4.12), gir1.2-adw-1 (>= 1.4), gir1.2-pango-1.0, librsvg2-common
Recommends: fonts-noto-cjk, libsecret-tools
Suggests: libayatana-appindicator3-1
Description: Desktop client for SNNU campus network login
 GTK4 与 libadwaita 写的桌面客户端，通过 Unix 域套接字与 snnuautologin 用户服务通信。
EOF

dpkg-deb --root-owner-group --build "$cli_pkg" "$output/$cli"
dpkg-deb --root-owner-group --build "$desktop_pkg" "$output/$desktop"
portable="SNNUAutoLogin-${version}-linux-x64"
mkdir -p "$stage/$portable/desktop"
mv "$stage/cli" "$stage/$portable/"
cp -a "$desktop_src" "$stage/$portable/desktop/"
find "$stage/$portable" -name '__pycache__' -type d -prune -exec rm -rf {} +
cat > "$stage/$portable/desktop/snnuautologin-desktop" <<'LAUNCHER'
#!/bin/sh
here="$(cd -- "$(dirname -- "$0")" && pwd -P)"
PYTHONPATH="$here${PYTHONPATH:+:$PYTHONPATH}" exec /usr/bin/python3 -B -m snnuautologin_desktop "$@"
LAUNCHER
chmod 0755 "$stage/$portable/desktop/snnuautologin-desktop"
install -m755 "$root/Linux/packaging/install-user-service.sh" "$stage/$portable/install-user-service.sh"
install -m644 "$root/Linux/README.md" "$stage/$portable/README.md"
tar -C "$stage" -czf "$output/$archive" "$portable"

# AppImage 是绿色版：后台和界面都塞在里面，不装包、双击就能跑。
# 没有 appimagetool 的机器上这一步会自己跳过，deb 和 tar.gz 照样出。
appimage="SNNUAutoLogin-${informational_version}-x86_64.AppImage"
bash "$root/Linux/packaging/build_appimage.sh" "$version" "$stage/$portable/cli" "$desktop_src" \
    "$icon_root" "$output/$appimage"

# rpm 不是目标发行版的主包格式，但 Fedora 40+ 用户可以直接装；没有 rpmbuild 时脚本自己跳过。
bash "$root/Linux/packaging/build_rpm.sh" "$version" "$stage/$portable/cli" "$desktop_src" \
    "$icon_root" "$desktop_file" "$metainfo_file" "$output"

files=("$cli" "$desktop" "$archive")
if [[ -s "$output/$appimage" ]]; then
    files+=("$appimage")
fi
for rpm in "$output"/snnuautologin*.rpm; do
    [[ -s "$rpm" ]] && files+=("$(basename -- "$rpm")")
done
(cd "$output" && sha256sum "${files[@]}" > SHA256SUMS.txt)
