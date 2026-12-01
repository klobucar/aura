#!/bin/bash
# =============================================================================
# Aura iOS Build Script
# Builds Rust core for iOS device & simulator, generates UniFFI bindings,
# and packages libaura_core.a into AuraCoreFFI.xcframework.
# =============================================================================
#
# Usage:
#   ./scripts/build_ios.sh [release|debug]
#
# Environment Variables (optional, e.g. from Xcode):
#   CONFIGURATION - Debug or Release (defaults to release)

set -e  # Exit on any error

# =============================================================================
# Configuration
# =============================================================================

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"

XCODE_PROJECT="$REPO_ROOT/clients/macos"
OUTPUT_DIR="$XCODE_PROJECT/Aura-iOS/Generated"
XCFRAMEWORK_PATH="$XCODE_PROJECT/Aura/Generated/AuraCoreFFI.xcframework"
DEPLOYMENT_TARGET="18.0"

IOS_DEVICE_TARGET="aarch64-apple-ios"
IOS_SIM_TARGET="aarch64-apple-ios-sim"

# Ensure Rust and Homebrew tools (cmake, protoc) are in PATH
export PATH="$HOME/.cargo/bin:/opt/homebrew/bin:/usr/local/bin:$PATH"

echo "Environment Diagnostics:"
echo "  PATH: $PATH"
echo "  SHELL: $SHELL"
echo "  USER: $USER"
echo ""

# Verify tools
if ! command -v cargo &> /dev/null; then
    echo "❌ Error: 'cargo' not found in PATH."
    exit 1
fi

if ! command -v xcodebuild &> /dev/null; then
    echo "❌ Error: 'xcodebuild' not found in PATH."
    exit 1
fi

if ! command -v rustup &> /dev/null; then
    echo "⚠️  Warning: 'rustup' not found in PATH. Automatic target installation will be skipped."
else
    echo "✅ Found rustup: $(command -v rustup)"
fi

echo "✅ Found cargo: $(command -v cargo)"
cargo --version
echo ""

# Build configuration (from Xcode or argument)
if [ -n "$CONFIGURATION" ]; then
    BUILD_CONFIG=$(echo "$CONFIGURATION" | tr '[:upper:]' '[:lower:]')
else
    BUILD_CONFIG="${1:-release}"
fi

if [ "$BUILD_CONFIG" = "debug" ]; then
    RUST_PROFILE="debug"
    CARGO_FLAGS=""
    export RUSTFLAGS="-C embed-bitcode=no -C lto=off"
else
    RUST_PROFILE="release"
    CARGO_FLAGS="--release"
    export RUSTFLAGS="-C embed-bitcode=no"
fi

echo "==========================================="
echo "Aura iOS XCFramework Build"
echo "==========================================="
echo "Config:            $BUILD_CONFIG"
echo "Deployment Target: iOS $DEPLOYMENT_TARGET"
echo "Targets:           $IOS_DEVICE_TARGET, $IOS_SIM_TARGET"
echo "Output:            $XCFRAMEWORK_PATH"
echo "==========================================="

cd "$REPO_ROOT"

# Ensure iOS Rust targets are installed
if command -v rustup &> /dev/null; then
    INSTALLED_TARGETS="$(rustup target list --installed)"
    for TARGET in "$IOS_DEVICE_TARGET" "$IOS_SIM_TARGET"; do
        if ! echo "$INSTALLED_TARGETS" | grep -qx "$TARGET"; then
            echo "🔧 Target $TARGET missing, installing via rustup..."
            rustup target add "$TARGET"
        fi
    done
fi

# =============================================================================
# Step 1: Build Rust aura-core (--no-default-features) for iOS Device & Sim
# =============================================================================

build_ios_slice() {
    local TARGET="$1"
    local SDK_NAME="$2"

    echo ""
    echo "🚀 Building aura-core for $TARGET (SDK: $SDK_NAME)..."

    # Clear Xcode-injected env vars before setting SDKROOT so cc (opus16-sys)
    # and cmake (aws-lc-sys) see a clean, consistent toolchain environment.
    unset SDKROOT DEVELOPER_DIR TOOLCHAINS
    SDKROOT="$(xcrun --sdk "$SDK_NAME" --show-sdk-path)"
    export SDKROOT
    export IPHONEOS_DEPLOYMENT_TARGET="$DEPLOYMENT_TARGET"

    cargo build -p aura-core --no-default-features --target "$TARGET" $CARGO_FLAGS
}

build_ios_slice "$IOS_DEVICE_TARGET" "iphoneos"
build_ios_slice "$IOS_SIM_TARGET" "iphonesimulator"

DEVICE_LIB_A="$REPO_ROOT/target/$IOS_DEVICE_TARGET/$RUST_PROFILE/libaura_core.a"
SIM_LIB_A="$REPO_ROOT/target/$IOS_SIM_TARGET/$RUST_PROFILE/libaura_core.a"

for LIB in "$DEVICE_LIB_A" "$SIM_LIB_A"; do
    if [ ! -f "$LIB" ]; then
        echo "❌ Error: Static library not found at $LIB"
        exit 1
    fi
done

# =============================================================================
# Step 2: Generate UniFFI Bindings (Swift + C Header + Modulemap)
# =============================================================================

echo ""
echo "🔧 Generating UniFFI bindings..."

mkdir -p "$OUTPUT_DIR"

# Run uniffi-bindgen on the host target using the built iOS static library.
unset SDKROOT DEVELOPER_DIR TOOLCHAINS IPHONEOS_DEPLOYMENT_TARGET
SDKROOT="$(xcrun --sdk macosx --show-sdk-path)"
export SDKROOT
HOST_TARGET="$(rustc -vV | sed -n 's/^host: //p')"

cargo run -p aura-core --no-default-features --target "$HOST_TARGET" $CARGO_FLAGS --bin uniffi-bindgen generate \
    --library "$DEVICE_LIB_A" \
    --language swift \
    --out-dir "$OUTPUT_DIR"

echo "✅ Swift bindings generated in $OUTPUT_DIR"

# =============================================================================
# Step 3: Create Module Map & Package AuraCoreFFI.xcframework
# =============================================================================

echo ""
echo "📝 Creating module.modulemap..."

cat > "$OUTPUT_DIR/module.modulemap" << 'EOF'
module aura_coreFFI {
    header "aura_coreFFI.h"
    export *
}
EOF

# Stage only the C header and module.modulemap for xcodebuild -create-xcframework
HEADERS_STAGE_DIR="$(mktemp -d)"
trap 'rm -rf "$HEADERS_STAGE_DIR"' EXIT
cp "$OUTPUT_DIR/aura_coreFFI.h" "$HEADERS_STAGE_DIR/aura_coreFFI.h"
cp "$OUTPUT_DIR/module.modulemap" "$HEADERS_STAGE_DIR/module.modulemap"

echo "📦 Creating $XCFRAMEWORK_PATH..."
rm -rf "$XCFRAMEWORK_PATH"

xcodebuild -create-xcframework \
    -library "$DEVICE_LIB_A" -headers "$HEADERS_STAGE_DIR" \
    -library "$SIM_LIB_A" -headers "$HEADERS_STAGE_DIR" \
    -output "$XCFRAMEWORK_PATH"

echo ""
echo "==========================================="
echo "✅ iOS XCFramework build complete!"
echo "==========================================="
echo "XCFramework: $XCFRAMEWORK_PATH"
ls -la "$XCFRAMEWORK_PATH"
echo ""
