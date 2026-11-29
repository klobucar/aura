# Aura Build System
# Builds the Rust core and generates UniFFI bindings for Swift and C#

.PHONY: all build-core generate-bindings generate-swift generate-csharp clean test-e2e-server test-e2e-desktop test-e2e version set-version release re-release

# Paths
RUST_TARGET_DIR := target/release
SWIFT_OUT_DIR := clients/macos/Aura/Generated
CSHARP_OUT_DIR := clients/desktop/Generated
UDL_FILE := crates/aura-core/src/aura.udl

# Default target
all: build-core generate-bindings

# Build the Rust core library (cdylib + staticlib)
build-core:
	@echo "🔨 Building aura-core..."
	cargo build --release -p aura-core
	@echo "✅ Built: $(RUST_TARGET_DIR)/libaura_core.dylib"
	@echo "✅ Built: $(RUST_TARGET_DIR)/libaura_core.a"

# Generate all bindings
generate-bindings: generate-swift generate-csharp
	@echo "✅ All bindings generated"

# Generate Swift bindings for macOS
generate-swift: build-core
	@echo "🍎 Generating Swift bindings..."
	@mkdir -p $(SWIFT_OUT_DIR)
	cargo run -p aura-core --bin uniffi-bindgen generate \
		--library $(RUST_TARGET_DIR)/libaura_core.dylib \
		--language swift \
		--out-dir $(SWIFT_OUT_DIR)
	@echo "✅ Swift bindings: $(SWIFT_OUT_DIR)/aura_core.swift"
	@echo "✅ Swift header: $(SWIFT_OUT_DIR)/aura_coreFFI.h"

# Generate C# bindings for Windows/Desktop
generate-csharp: build-core
	@echo "🪟 Generating C# bindings..."
	@mkdir -p $(CSHARP_OUT_DIR)
	uniffi-bindgen-cs --library $(RUST_TARGET_DIR)/libaura_core.dylib \
		--out-dir $(CSHARP_OUT_DIR)
	@echo "✅ C# bindings: $(CSHARP_OUT_DIR)/aura_core.cs"
	
	# Copy the dynamic library
	@cp $(RUST_TARGET_DIR)/libaura_core.dylib $(CSHARP_OUT_DIR)/ 2>/dev/null || \
	 cp $(RUST_TARGET_DIR)/aura_core.dll $(CSHARP_OUT_DIR)/ 2>/dev/null || true
	@echo "✅ Library copied to $(CSHARP_OUT_DIR)/"

# Copy libraries to client directories
install-libs:
	@echo "📦 Installing libraries..."
	# macOS: Copy static library and header for Xcode
	@cp $(RUST_TARGET_DIR)/libaura_core.a clients/macos/Aura/ 2>/dev/null || true
	@cp $(SWIFT_OUT_DIR)/aura_coreFFI.h clients/macos/Aura/ 2>/dev/null || true
	
	# Desktop: Copy dynamic library for .NET
	@cp $(RUST_TARGET_DIR)/libaura_core.dylib $(CSHARP_OUT_DIR)/ 2>/dev/null || \
	 cp $(RUST_TARGET_DIR)/aura_core.dll $(CSHARP_OUT_DIR)/ 2>/dev/null || true

# Run tests
test:
	@echo "🧪 Running tests..."
	PROTOC=/opt/homebrew/bin/protoc cargo test --workspace

# Run ACME integration tests (requires docker-compose/Pebble)
test-acme:
	@echo "🧪 Starting Pebble ACME server..."
	docker-compose -f docker-compose.test.yml up -d
	@echo "🧪 Running ACME integration tests..."
	PROTOC=/opt/homebrew/bin/protoc cargo test -p aura-server --test acme_tests -- --nocapture
	@echo "🧹 Cleaning up Pebble..."
	docker-compose -f docker-compose.test.yml down

# Run E2E tests (works on Linux and macOS)
test-e2e-server:
	./scripts/run-e2e.sh server

test-e2e-desktop:
	./scripts/run-e2e.sh desktop

test-e2e:
	./scripts/run-e2e.sh all

# Versions and releases (see scripts/version.sh and scripts/release.sh)
version:
	@./scripts/version.sh check

set-version:
	@test -n "$(V)" || { echo "usage: make set-version V=0.2.0"; exit 2; }
	./scripts/version.sh set $(V)

release:
	@test -n "$(V)" || { echo "usage: make release V=0.2.0 [AT=<rev>]"; exit 2; }
	./scripts/release.sh $(V) $(if $(AT),--at $(AT))

re-release:
	@test -n "$(V)" || { echo "usage: make re-release V=0.2.0 [AT=<rev>]"; exit 2; }
	./scripts/release.sh $(V) --move $(if $(AT),--at $(AT))

# Clean build artifacts
clean:
	@echo "🧹 Cleaning..."
	cargo clean
	rm -rf $(SWIFT_OUT_DIR)
	rm -rf $(CSHARP_OUT_DIR)

# Development: Quick rebuild and generate
dev: build-core generate-bindings
	@echo "🚀 Ready for development"

# Documentation
docs-serve:
	pip install mkdocs-material
	mkdocs serve

docs-build:
	mkdocs build --strict

# Help
help:
	@echo "Aura Build System"
	@echo ""
	@echo "Usage: make [target]"
	@echo ""
	@echo "Targets:"
	@echo "  all              Build core and generate all bindings (default)"
	@echo "  build-core       Build the Rust aura-core library"
	@echo "  generate-swift   Generate Swift bindings for macOS"
	@echo "  generate-csharp  Generate C# bindings for Windows/Desktop"
	@echo "  install-libs     Copy libraries to client directories"
	@echo "  test             Run all tests"
	@echo "  test-e2e-server  Run real-binary aura-server E2E tests"
	@echo "  test-e2e-desktop Run desktop client E2E tests"
	@echo "  test-e2e         Run all E2E tests"
	@echo "  version          Show the version and check every client agrees"
	@echo "  set-version V=x  Set the version everywhere (Cargo, desktop, macOS)"
	@echo "  release V=x      Tag origin/main (or AT=<rev>) as vx; CI drafts the release"
	@echo "  re-release V=x   Move an unpublished vx to origin/main (or AT=<rev>)"
	@echo "  clean            Clean build artifacts"
	@echo "  dev              Quick rebuild for development"
	@echo "  docs-serve       Serve documentation locally"
	@echo "  docs-build       Build static documentation site"
