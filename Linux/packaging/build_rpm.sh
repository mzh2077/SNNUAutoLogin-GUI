#!/usr/bin/env bash
# 打 RPM 包（snnuautologin 与 snnuautologin-desktop）。
#
# 用法：build_rpm.sh VERSION CLI_DIR PYTHON_SRC ICON_ROOT DESKTOP_FILE METAINFO OUTPUT_DIR
#   VERSION     2.1.0 这种
#   CLI_DIR     dotnet publish 出来的自包含后台目录
#   PYTHON_SRC  Linux/DesktopGtk/snnuautologin_desktop（Python 包本身）
#   ICON_ROOT   docs/branding/icons-v2/linux/hicolor
#   DESKTOP_FILE cn.edu.snnu.SNNUAutoLogin.desktop
#   METAINFO    cn.edu.snnu.SNNUAutoLogin.metainfo.xml
#   OUTPUT_DIR  RPM 输出目录
#
# 找不到 rpmbuild 时只打印一句提示就退出（退出码 0），deb 与 AppImage 照出。
set -euo pipefail

version="${1:?用法：build_rpm.sh VERSION CLI_DIR PYTHON_SRC ICON_ROOT DESKTOP_FILE METAINFO OUTPUT_DIR}"
cli="${2:?缺少 CLI_DIR}"
python_src="${3:?缺少 PYTHON_SRC}"
icon_root="${4:?缺少 ICON_ROOT}"
desktop_file="${5:?缺少 DESKTOP_FILE}"
metainfo="${6:?缺少 METAINFO}"
output="${7:?缺少 OUTPUT_DIR}"
[[ -d "$cli" && -f "$python_src/client.py" && -d "$icon_root" ]] || {
    printf 'RPM 打包输入不完整。\n' >&2
    exit 2
}
[[ -f "$desktop_file" && -f "$metainfo" ]] || {
    printf '缺少 desktop 或 metainfo 文件。\n' >&2
    exit 2
}

if ! command -v rpmbuild >/dev/null 2>&1; then
    printf '没有 rpmbuild，跳过 RPM 包。需要的话安装 rpm-build 后重跑。\n' >&2
    exit 0
fi

app_id="cn.edu.snnu.SNNUAutoLogin"
# RPM 版本号不接受 deb 的 ~preview 写法，预览版把 ~ 换成 .（排序上同属 2.1.0）。
rpm_version="${version//\~/\.}"
mkdir -p -- "$output"
output="$(cd -- "$output" && pwd -P)"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
topdir="$work/rpmbuild"
mkdir -p "$topdir"/{BUILD,RPMS,SOURCES,SPECS,SRPMS}
payload="$work/payload"
mkdir -p "$payload/usr/bin" "$payload/usr/lib/snnuautologin/cli" \
         "$payload/usr/lib/snnuautologin/desktop" "$payload/usr/lib/systemd/user" \
         "$payload/usr/share/applications" "$payload/usr/share/metainfo" \
         "$payload/usr/share/icons/hicolor"

cp -a "$cli/." "$payload/usr/lib/snnuautologin/cli/"
ln -s ../lib/snnuautologin/cli/snnuautologin "$payload/usr/bin/snnuautologin"
install -Dm644 "$(dirname -- "$desktop_file")/snnuautologin.service" \
    "$payload/usr/lib/systemd/user/snnuautologin.service"
cp -a "$python_src" "$payload/usr/lib/snnuautologin/desktop/snnuautologin_desktop"
find "$payload" -name '__pycache__' -type d -prune -exec rm -rf {} +
find "$payload/usr/lib/snnuautologin/cli" "$payload/usr/lib/snnuautologin/desktop" -type d -exec chmod 0755 {} +
find "$payload/usr/lib/snnuautologin/cli" "$payload/usr/lib/snnuautologin/desktop" -type f -exec chmod 0644 {} +
chmod 0755 "$payload/usr/lib/snnuautologin/cli/snnuautologin"
[[ -e "$payload/usr/lib/snnuautologin/cli/createdump" ]] && chmod 0755 "$payload/usr/lib/snnuautologin/cli/createdump"

cat > "$payload/usr/bin/snnuautologin-desktop" <<'LAUNCHER'
#!/bin/sh
# 界面是 Python + GTK4/libadwaita，使用系统的 python3-gi，不自带运行时。
PYTHONPATH="/usr/lib/snnuautologin/desktop${PYTHONPATH:+:$PYTHONPATH}" \
    exec /usr/bin/python3 -B -m snnuautologin_desktop "$@"
LAUNCHER
chmod 0755 "$payload/usr/bin/snnuautologin-desktop"

install -Dm644 "$desktop_file" "$payload/usr/share/applications/$app_id.desktop"
install -Dm644 "$metainfo" "$payload/usr/share/metainfo/$app_id.metainfo.xml"

for size in 16x16 22x22 24x24 32x32 48x48 64x64 128x128 256x256 512x512; do
    src="$icon_root/$size/apps/$app_id.png"
    [[ -f "$src" ]] || { printf '缺少图标：%s\n' "$src" >&2; exit 1; }
    install -Dm644 "$src" "$payload/usr/share/icons/hicolor/$size/apps/$app_id.png"
done
install -Dm644 "$icon_root/scalable/apps/$app_id.svg" \
    "$payload/usr/share/icons/hicolor/scalable/apps/$app_id.svg"
for symbolic in "$app_id-symbolic.svg" "$app_id-offline-symbolic.svg" "$app_id-error-symbolic.svg"; do
    install -Dm644 "$icon_root/symbolic/apps/$symbolic" \
        "$payload/usr/share/icons/hicolor/symbolic/apps/$symbolic"
done

tar -C "$payload" -czf "$topdir/SOURCES/payload.tar.gz" .

cat > "$topdir/SPECS/snnuautologin.spec" <<SPEC
Name: snnuautologin
Version: $rpm_version
Release: 1
Summary: SNNU campus network login CLI and user service
License: PolyForm-Noncommercial-1.0.0 AND LicenseRef-NO-CLAUDE
URL: https://github.com/mzh2077/SNNUAutoLogin-GUI
Source0: payload.tar.gz
BuildArch: x86_64
AutoReqProv: no
Requires: libsecret

%description
SNNU campus network login command line client and user service (self-contained .NET runtime).

%package desktop
Summary: Desktop client for SNNU campus network login
Requires: %{name} = %{version}-%{release}
Requires: gtk4 >= 4.12
Requires: libadwaita >= 1.4
Requires: python3-gobject >= 3.42
Requires: libsecret
Recommends: libappindicator-gtk3
Recommends: google-noto-sans-cjk-fonts

%description desktop
GTK4 and libadwaita desktop client for SNNU campus network login.

%prep

%build

%install
rm -rf %{buildroot}
mkdir -p %{buildroot}
tar -xzf %{SOURCE0} -C %{buildroot}

%post
if command -v systemctl >/dev/null 2>&1; then
    systemctl daemon-reload >/dev/null 2>&1 || :
fi

%postun
if command -v systemctl >/dev/null 2>&1; then
    systemctl daemon-reload >/dev/null 2>&1 || :
fi

%post desktop
if command -v gtk-update-icon-cache >/dev/null 2>&1; then
    gtk-update-icon-cache -q -t -f /usr/share/icons/hicolor >/dev/null 2>&1 || :
fi
if command -v update-desktop-database >/dev/null 2>&1; then
    update-desktop-database -q /usr/share/applications >/dev/null 2>&1 || :
fi

%postun desktop
if command -v gtk-update-icon-cache >/dev/null 2>&1; then
    gtk-update-icon-cache -q -t -f /usr/share/icons/hicolor >/dev/null 2>&1 || :
fi
if command -v update-desktop-database >/dev/null 2>&1; then
    update-desktop-database -q /usr/share/applications >/dev/null 2>&1 || :
fi

%files
/usr/bin/snnuautologin
/usr/lib/snnuautologin/cli
/usr/lib/systemd/user/snnuautologin.service

%files desktop
/usr/bin/snnuautologin-desktop
/usr/lib/snnuautologin/desktop
/usr/share/applications/$app_id.desktop
/usr/share/metainfo/$app_id.metainfo.xml
/usr/share/icons/hicolor/*/apps/$app_id.png
/usr/share/icons/hicolor/scalable/apps/$app_id.svg
/usr/share/icons/hicolor/symbolic/apps/$app_id*-symbolic.svg
SPEC

rpmbuild -bb --define "_topdir $topdir" "$topdir/SPECS/snnuautologin.spec" >&2
built=0
for rpm in "$topdir"/RPMS/x86_64/*.rpm; do
    [[ -f "$rpm" ]] || continue
    cp -f "$rpm" "$output/"
    built=$((built + 1))
done
[[ "$built" -ge 2 ]] || {
    printf 'rpmbuild 没有产出预期的两个 RPM 包。\n' >&2
    exit 1
}
printf '已生成 %s 个 RPM 包到 %s\n' "$built" "$output" >&2
