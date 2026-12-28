#!/bin/sh
# Makes a signed update manifest.
# Create a key once, and keep update-key.pem private:
#   openssl ecparam -name prime256v1 -genkey -noout -out update-key.pem
#   openssl ec -in update-key.pem -pubout -out update-key.pub     (paste this into Settings)
# Usage: make-update.sh <version> <setup.exe> <download url> <update-key.pem>  > update.json
# The setup program is run silently by the service.
set -e
sha=$(sha256sum "$2" | cut -d' ' -f1)
sig=$(printf '%s\n%s\n%s' "$1" "$3" "$sha" | openssl dgst -sha256 -sign "$4" -binary | base64 -w0)
printf '{"version":"%s","url":"%s","sha256":"%s","signature":"%s"}\n' "$1" "$3" "$sha" "$sig"
