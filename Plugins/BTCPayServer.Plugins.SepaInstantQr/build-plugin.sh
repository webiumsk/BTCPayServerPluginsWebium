#!/bin/bash
# Build and pack SepaInstantQr plugin as an installable BTCPay Server plugin (.btcpay)

set -e

PLUGIN_NAME="BTCPayServer.Plugins.SepaInstantQr"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
PUBLISH_DIR="$SCRIPT_DIR/bin/publish/$PLUGIN_NAME"
OUTPUT_DIR="${1:-$REPO_ROOT/packaged}"

# Use the exact host source pinned by this repository.
bash "$REPO_ROOT/scripts/verify-btcpay-host.sh"
PLUGIN_PACKER="${PLUGIN_PACKER:-$REPO_ROOT/submodules/btcpayserver/BTCPayServer.PluginPacker}"

DOTNET="${DOTNET:-dotnet}"
if ! command -v "$DOTNET" &>/dev/null; then
    if [ -x "$HOME/.dotnet/dotnet" ]; then
        DOTNET="$HOME/.dotnet/dotnet"
    else
        echo "Error: dotnet not found. Install the .NET SDK or set DOTNET path."
        exit 1
    fi
fi

if [ ! -d "$PLUGIN_PACKER" ]; then
    echo "Error: PluginPacker not found at $PLUGIN_PACKER"
    exit 1
fi

echo "Building $PLUGIN_NAME..."
rm -rf "$PUBLISH_DIR"
$DOTNET publish "$SCRIPT_DIR/$PLUGIN_NAME.csproj" -c Release -o "$PUBLISH_DIR"

echo "Packing plugin..."
$DOTNET run --project "$PLUGIN_PACKER" -- "$PUBLISH_DIR" "$PLUGIN_NAME" "$OUTPUT_DIR"

PLUGIN_VERSION=$(ls -1t "$OUTPUT_DIR/$PLUGIN_NAME/" 2>/dev/null | head -1)
echo ""
echo "Done! Installable plugin created at:"
echo "  $OUTPUT_DIR/$PLUGIN_NAME/$PLUGIN_VERSION/$PLUGIN_NAME.btcpay"
echo ""
echo "To install: Upload this file via BTCPay Server > Settings > Plugins"
