#!/usr/bin/env bash
# 构建 macOS 应用包：
#   SNNUAutoLogin.app
#     Contents/MacOS/SNNUAutoLogin          SwiftUI 客户端
#     Contents/Resources/agent/snnuautologin .NET 自包含后台（复用 Shared 核心）
#
# 用法：bash Mac/packaging/build_app.sh [VERSION] [OUTPUT_DIR]
# 未指定 VERSION 时读取 Windows/SNNUAutoLogin.csproj 里的 <Version>。
set -euo pipefail

root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd -P)"
version="${1:-}"
if [[ -z "$version" ]]; then
    version="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$root/Windows/SNNUAutoLogin.csproj" | head -1)"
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
    --self-contained true "-p:Version=$version" -o "$app/Contents/Resources/agent"
chmod 0755 "$app/Contents/Resources/agent/snnuautologin"

sed "s/__VERSION__/$version/g" "$root/Mac/packaging/Info.plist" > "$app/Contents/Info.plist"

# 图标：用现有的 256px PNG 生成 iconset（没有 iconutil 就跳过，不影响运行）
if [[ -f "$root/Windows/Assets/app_256.png" ]] && command -v iconutil >/dev/null 2>&1; then
    iconset="$stage/AppIcon.iconset"
    mkdir -p "$iconset"
    for spec in "16:16x16" "32:16x16@2x" "32:32x32" "64:32x32@2x" \
                "128:128x128" "256:128x128@2x" "256:256x256" "512:256x256@2x" \
                "512:512x512" "1024:512x512@2x"; do
        size="${spec%%:*}"
        name="${spec#*:}"
        sips -z "$size" "$size" "$root/Windows/Assets/app_256.png" \
            --out "$iconset/icon_${name}.png" >/dev/null
    done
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
