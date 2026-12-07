#!/usr/bin/env bash
set -euo pipefail

apple="$(cd "$(dirname "$0")/.." && pwd)"
repo="$(dirname "$apple")"
generated="$apple/.generated"
assets="$generated/Common"
go="${BIU_GO:-go}"

if [[ "$(uname -s)" != Darwin ]]; then
    printf '%s\n' 'The Apple build requires macOS and Xcode.' >&2
    exit 1
fi
command -v "$go" >/dev/null
command -v xcodegen >/dev/null
mkdir -p "$assets" "$generated/Headers" "$generated/Library"
cp "$repo/rules/ikerRule.yaml" "$assets/ikerRule.yaml"
cp "$apple/Engine/BiuCore.h" "$apple/Engine/module.modulemap" "$generated/Headers/"

geo_revision=b1c616a56980f95ff38f7a87f632a20e2811c1ca
geo() {
    local target="$1" original="$2" checksum="$3" override="$4"
    if [[ -n "$override" ]]; then
        cp "$override" "$assets/$target"
        return
    fi
    if ! (cd "$assets" && printf '%s  %s\n' "$checksum" "$target" | shasum -a 256 -c - >/dev/null 2>&1); then
        curl --fail --silent --show-error --location --retry 2 --proto '=https' \
            "https://raw.githubusercontent.com/MetaCubeX/meta-rules-dat/$geo_revision/$original" -o "$assets/$target.tmp"
        (cd "$assets" && printf '%s  %s\n' "$checksum" "$target.tmp" | shasum -a 256 -c -)
        mv "$assets/$target.tmp" "$assets/$target"
    fi
}
geo GeoIP.dat geoip.dat 9dc8e7de8db8300ce27b606f4a30632265713d2f33bcc568c0d2c44c825c8687 "${BIU_GEOIP:-}"
geo GeoSite.dat geosite.dat b17bad0a2b2a46d9cab7de45327a73e81aca9e362faf7c44c1430704acba86e3 "${BIU_GEOSITE:-}"

xcrun swift "$apple/scripts/icons.swift" "$repo/assets/PersonalTunnelIcon.png" "$generated"
(
    cd "$apple/Engine"
    for arch in arm64 amd64; do
        GOOS=darwin GOARCH="$arch" CGO_ENABLED=0 "$go" build -mod=readonly -tags=with_gvisor -trimpath \
            -ldflags='-s -w -X github.com/metacubex/mihomo/constant.Version=v1.19.34' \
            -o "$generated/Library/mihomo-$arch" github.com/metacubex/mihomo
    done
    xcrun lipo -create "$generated/Library/mihomo-arm64" "$generated/Library/mihomo-amd64" -output "$generated/mihomo"
    chmod 755 "$generated/mihomo"

    native() {
        local sdk="$1" arch="$2" target="$3" file="$4" compiler sysroot
        compiler="$(xcrun --sdk "$sdk" --find clang)"
        sysroot="$(xcrun --sdk "$sdk" --show-sdk-path)"
        GOOS=ios GOARCH="$arch" CGO_ENABLED=1 CC="$compiler" \
            CGO_CFLAGS="-target $target -isysroot $sysroot" CGO_LDFLAGS="-target $target -isysroot $sysroot" \
            "$go" build -mod=readonly -tags=with_gvisor -trimpath -buildmode=c-archive -o "$file" .
    }
    native iphoneos arm64 arm64-apple-ios16.0 "$generated/Library/libBiuDevice.a"
    native iphonesimulator arm64 arm64-apple-ios16.0-simulator "$generated/Library/libBiuSimArm.a"
    native iphonesimulator amd64 x86_64-apple-ios16.0-simulator "$generated/Library/libBiuSimIntel.a"
    xcrun lipo -create "$generated/Library/libBiuSimArm.a" "$generated/Library/libBiuSimIntel.a" \
        -output "$generated/Library/libBiuSimulator.a"
)

output="$generated/BiuCore.xcframework"
next="$(mktemp -d "$generated/xcframework.XXXXXX")"
trap 'rm -rf "$next"' EXIT
xcodebuild -create-xcframework \
    -library "$generated/Library/libBiuDevice.a" -headers "$generated/Headers" \
    -library "$generated/Library/libBiuSimulator.a" -headers "$generated/Headers" \
    -output "$next/BiuCore.xcframework"
if [[ -d "$output" ]]; then mv "$output" "$next/previous"; fi
mv "$next/BiuCore.xcframework" "$output"
xcodegen generate --spec "$apple/project.yml" --project "$apple"
