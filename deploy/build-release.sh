#!/bin/sh
# Builds publish/Bakvero-Setup-<version>.exe. Needs the .NET 10 SDK, NSIS 3 and Python 3. Works on Linux and macOS, and in Git Bash on Windows.
set -e
cd "$(dirname "$0")/.."
export AVALONIA_TELEMETRY_OPTOUT=1
version=$(sed -n 's/.*<Version>\(.*\)<.*/\1/p' src/DbBackupService/DbBackupService.csproj)
rm -rf publish && mkdir -p publish
# Both programs share one folder, and so one copy of .NET.
dotnet publish src/DbBackupApp -c Release -r win-x64 --self-contained true -o publish/app -v q
dotnet publish src/DbBackupService -c Release -r win-x64 --self-contained true -o publish/service -v q
cp -r publish/app publish/files && cp -r publish/service/. publish/files/
find publish/files -name '*.pdb' -delete
python3 deploy/notices.py > publish/files/THIRD-PARTY-NOTICES.txt
cp deploy/LICENSE.txt README.md publish/files/
makensis -V2 -DVERSION="$version" -DFILES="$PWD/publish/files" -DOUT="$PWD/publish/Bakvero-Setup-$version.exe" deploy/setup.nsi
