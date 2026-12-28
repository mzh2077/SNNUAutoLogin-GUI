#!/usr/bin/env bash
# 构建 macOS 应用包：
#   SNNUAutoLogin.app
#     Contents/MacOS/SNNUAutoLogin          SwiftUI 客户端
#     Contents/Resources/agent/snnuautologin .NET 自包含后台（复用 Shared 核心）
#
# 用法：bash Mac/packaging/build_app.sh [VERSION] [OUTPUT_DIR]
# 未指定 VERSION 时读取 Directory.Build.props 里的 <SnnuVersion>。
set -euo pipefail

root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd -P)"
version="${1:-}"
if [[ -z "$version" ]]; then
    version="$(sed -n 's:.*<SnnuVersion>\(.*\)</SnnuVersion>.*:\1:p' "$root/Directory.Build.props" | head -1)"
fi
[[ -n "$version" ]] || { echo "无法确定版本号" >&2; exit 2; }

output="${2:-$root/artifacts/macos}"
mkdir -p "$output"
output="$(cd -- "$output" && pwd -P)"

case "$(uname -m)" in
    arm64) rid="osx-arm64"; arch="arm64" ;;
    x86_64) rid="osx-x64"; arch="x64" ;;
    *) echo "不支持的 CPU 架构：$(uname -m)" >&2; exit 2 ;;
esac

echo "==> Swift 构建 $version ($rid)"
swift build -c release --package-path "$root/Mac/App"
bin_dir="$(swift build -c release --package-path "$root/Mac/App" --show-bin-path)"
swift_bin="$bin_dir/SNNUAutoLoginMac"
[[ -x "$swift_bin" ]] || { echo "找不到 Swift 可执行文件：$swift_bin" >&2; exit 1; }

stage="$(mktemp -d)"
trap 'rm -rf -- "$stage"' EXIT
app="$stage/SNNUAutoLogin.app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources/agent"

cp "$swift_bin" "$app/Contents/MacOS/SNNUAutoLogin"

echo "==> .NET 发布 macOS 后台"
dotnet publish "$root/Mac/Agent/SNNUAutoLogin.Mac.Agent.csproj" -c Release -r "$rid" \
    --self-contained true \
    -p:PublishTrimmed=true -p:TrimMode=partial \
    -p:SuppressTrimAnalysisWarnings=true \
    -p:JsonSerializerIsReflectionEnabledByDefault=true \
    -p:DebugType=none -p:DebugSymbols=false \
    "-p:WarningsNotAsErrors=IL2026%3BIL3050" \
    "-p:Version=$version" -o "$app/Contents/Resources/agent"
rm -f "$app/Contents/Resources/agent/createdump" "$app/Contents/Resources/agent"/*.pdb "$app/Contents/Resources/agent"/*.dbg
chmod 0755 "$app/Contents/Resources/agent/snnuautologin"

sed "s/__VERSION__/$version/g" "$root/Mac/packaging/Info.plist" > "$app/Contents/Info.plist"

# 图标：直接用 docs/branding/icons-v2/macos/AppIcon.iconset 的 10 张苹果命名 PNG，
# 原样交给 iconutil 生成 .icns（不再从 Windows/Assets/app_256.png 缩放拼 iconset）。
iconset_src="$root/docs/branding/icons-v2/macos/AppIcon.iconset"
[[ -d "$iconset_src" ]] || { echo "找不到图标源：$iconset_src" >&2; exit 2; }
if command -v iconutil >/dev/null 2>&1; then
    iconset="$stage/AppIcon.iconset"
    cp -R "$iconset_src" "$iconset"
    iconutil -c icns "$iconset" -o "$app/Contents/Resources/AppIcon.icns"
fi

if command -v codesign >/dev/null 2>&1; then
    codesign --force --deep --sign - "$app" >/dev/null
fi

rm -rf "$output/SNNUAutoLogin.app"
cp -R "$app" "$output/SNNUAutoLogin.app"
archive="$output/SNNUAutoLogin-${version}-macOS-${arch}.zip"
rm -f "$archive"
if command -v ditto >/dev/null 2>&1; then
    ditto -c -k --keepParent "$output/SNNUAutoLogin.app" "$archive"
else
    (cd "$output" && zip -qr "$archive" SNNUAutoLogin.app)
fi
(cd "$output" && shasum -a 256 "$(basename "$archive")" > SHA256SUMS.txt)
echo "==> 完成：$output/SNNUAutoLogin.app"
echo "==> 压缩包：$archive"
